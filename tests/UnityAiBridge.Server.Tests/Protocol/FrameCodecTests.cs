using System.Text;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Tests.Protocol;

public class FrameCodecTests
{
    public static TheoryData<string, BridgeMessage, string> WireFormat => new()
    {
        { "hello", new HelloMessage { ProtocolVersion = 2, Token = "t", SessionId = "s", ClientName = "c" }, """{"kind":"hello","protocolVersion":2,"token":"t","sessionId":"s","clientName":"c"}""" },
        { "welcome", new WelcomeMessage { InstanceId = "i", UnityVersion = "6000.3", State = EditorState.PlayMode, EditorSessionId = "e" }, """{"kind":"welcome","instanceId":"i","unityVersion":"6000.3","state":"PlayMode","editorSessionId":"e"}""" },
        { "listTools", new ListToolsMessage(), """{"kind":"listTools"}""" },
        { "toolList", new ToolListMessage { Tools = { new ToolDescriptor { Name = "n", Description = "d", InputSchema = new JObject { ["type"] = "object" }, Category = "c", Access = "ReadOnly", Modes = "Any", Destructive = true, SupportsDryRun = true, Version = "1" } } }, """{"kind":"toolList","tools":[{"name":"n","description":"d","inputSchema":{"type":"object"},"category":"c","access":"ReadOnly","modes":"Any","destructive":true,"supportsDryRun":true,"version":"1"}]}""" },
        { "call", new CallMessage { RequestId = "r", Tool = "t", Args = new JObject { ["PascalKey"] = 1 }, DryRun = true, TimeoutMs = 5000 }, """{"kind":"call","requestId":"r","tool":"t","args":{"PascalKey":1},"dryRun":true,"timeoutMs":5000}""" },
        { "progress", new ProgressMessage { RequestId = "r", Value = 0.5f, Message = "half" }, """{"kind":"progress","requestId":"r","value":0.5,"message":"half"}""" },
        { "result", new ResultMessage { RequestId = "r", Ok = true, Data = new JArray(1, 2), Images = [new ImageData { MimeType = "image/png", Base64 = "AA==" }], PlayMode = true }, """{"kind":"result","requestId":"r","ok":true,"data":[1,2],"images":[{"mimeType":"image/png","base64":"AA=="}],"playMode":true,"persistent":false,"dryRun":false}""" },
        { "error", new ResultMessage { RequestId = "r", Error = new ErrorInfo { Code = ErrorCodes.Timeout, Message = "m", Hint = "h" } }, """{"kind":"result","requestId":"r","ok":false,"error":{"code":"TIMEOUT","message":"m","hint":"h"},"playMode":false,"persistent":false,"dryRun":false}""" },
        { "cancel", new CancelMessage { RequestId = "r" }, """{"kind":"cancel","requestId":"r"}""" },
        { "query", new QueryMessage { RequestId = "r" }, """{"kind":"query","requestId":"r"}""" },
        { "queryResult", new QueryResultMessage { RequestId = "r", Status = CommandStatus.Succeeded, Result = new ResultMessage { RequestId = "r", Ok = true } }, """{"kind":"queryResult","requestId":"r","status":"Succeeded","result":{"kind":"result","requestId":"r","ok":true,"playMode":false,"persistent":false,"dryRun":false}}""" },
        { "event", new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Compiling }, """{"kind":"event","type":"stateChanged","state":"Compiling"}""" },
        { "ping", new PingMessage(), """{"kind":"ping"}""" },
        { "pong", new PongMessage { State = EditorState.Ready, MainThreadLagMs = 12 }, """{"kind":"pong","state":"Ready","mainThreadLagMs":12}""" },
    };

    [Theory]
    [MemberData(nameof(WireFormat))]
    public void Message_has_the_documented_form_and_survives_a_round_trip(string name, BridgeMessage message, string json)
    {
        var frame = FrameCodec.Encode(message);

        Assert.True(JToken.DeepEquals(JObject.Parse(json), JObject.Parse(BodyOf(frame))), $"{name}: {BodyOf(frame)}");

        var decoded = Assert.Single(Decode(frame));
        Assert.IsType(message.GetType(), decoded);
        Assert.Equal(frame, FrameCodec.Encode(decoded));
    }

    [Fact]
    public void Length_is_little_endian_and_counts_bytes_not_characters()
    {
        var frame = FrameCodec.Encode(new CancelMessage { RequestId = "Привет" + new string('x', 300) });

        Assert.Equal(frame.Length - 4, BitConverter.ToInt32(frame, 0));
        Assert.Equal("Привет" + new string('x', 300), Assert.IsType<CancelMessage>(Assert.Single(Decode(frame))).RequestId);
    }

    [Fact]
    public void Tool_data_is_not_reinterpreted()
    {
        var args = new JObject
        {
            ["$type"] = "Game.Sword, Game",
            ["$ref"] = "1",
            ["date"] = "2026-12-17T10:00:00+03:00",
            ["nothing"] = null,
            ["long"] = long.MaxValue,
        };

        var decoded = Assert.IsType<CallMessage>(Assert.Single(Decode(FrameCodec.Encode(new CallMessage { RequestId = "r", Tool = "t", Args = args }))));

        Assert.True(JToken.DeepEquals(args, decoded.Args), decoded.Args.ToString());
    }

    [Fact]
    public void Deep_data_survives_a_round_trip()
    {
        JToken deep = 1;
        for (var i = 0; i < 100; i++)
        {
            deep = i % 2 == 0 ? new JArray(deep) : new JObject { ["child"] = deep };
        }

        var call = Assert.IsType<CallMessage>(Assert.Single(Decode(FrameCodec.Encode(
            new CallMessage { RequestId = "r", Tool = "t", Args = new JObject { ["value"] = deep } }))));
        var result = Assert.IsType<ResultMessage>(Assert.Single(Decode(FrameCodec.Encode(
            new ResultMessage { RequestId = "r", Ok = true, Data = deep }))));

        Assert.True(JToken.DeepEquals(deep, call.Args["value"]));
        Assert.True(JToken.DeepEquals(deep, result.Data));
    }

    [Fact]
    public void Frame_arriving_byte_by_byte_is_read_once_complete()
    {
        var frame = FrameCodec.Encode(new CancelMessage { RequestId = "Привет" });
        var decoder = new FrameDecoder();

        for (var i = 0; i < frame.Length - 1; i++)
        {
            decoder.Append(frame, i, 1);
            Assert.False(decoder.TryRead(out _));
        }

        Assert.False(decoder.IsEmpty);
        decoder.Append(frame, frame.Length - 1, 1);

        Assert.True(decoder.TryRead(out var message));
        Assert.Equal("Привет", Assert.IsType<CancelMessage>(message).RequestId);
        Assert.True(decoder.IsEmpty);
    }

    [Fact]
    public void Two_frames_in_one_read_come_out_in_order()
    {
        var messages = Decode(Join(
            FrameCodec.Encode(new CancelMessage { RequestId = "1" }),
            FrameCodec.Encode(new QueryMessage { RequestId = "2" })));

        Assert.Collection(
            messages,
            m => Assert.Equal("1", Assert.IsType<CancelMessage>(m).RequestId),
            m => Assert.Equal("2", Assert.IsType<QueryMessage>(m).RequestId));
    }

    [Fact]
    public void Many_frames_cut_at_odd_places_are_all_read()
    {
        var stream = Join([.. Enumerable.Range(0, 200).Select(i => FrameCodec.Encode(new CancelMessage { RequestId = i + new string('x', i * 7) }))]);
        var decoder = new FrameDecoder();
        var ids = new List<string>();

        for (var offset = 0; offset < stream.Length; offset += 1013)
        {
            decoder.Append(stream, offset, Math.Min(1013, stream.Length - offset));
            while (decoder.TryRead(out var message))
            {
                ids.Add(((CancelMessage)message!).RequestId);
            }
        }

        Assert.Equal(Enumerable.Range(0, 200).Select(i => i + new string('x', i * 7)), ids);
        Assert.True(decoder.IsEmpty);
    }

    [Theory]
    [InlineData(ProtocolConstants.MaxFrameBytes + 1)]
    [InlineData(-1)]
    public void Announced_length_over_the_limit_is_rejected_from_the_header_alone(int length)
    {
        var decoder = new FrameDecoder();
        decoder.Append(BitConverter.GetBytes(length), 0, 4);

        var error = Assert.Throws<ProtocolException>(() => decoder.TryRead(out _));

        Assert.Equal(ProtocolError.FrameTooLarge, error.Error);
    }

    [Fact]
    public void Body_of_exactly_the_limit_passes_and_one_byte_more_is_not_encoded()
    {
        var overhead = FrameCodec.Encode(new CancelMessage { RequestId = "x" }).Length - 4 - 1;
        var largest = new string('x', ProtocolConstants.MaxFrameBytes - overhead);

        var decoded = Assert.Single(Decode(FrameCodec.Encode(new CancelMessage { RequestId = largest })));
        Assert.Equal(largest.Length, Assert.IsType<CancelMessage>(decoded).RequestId.Length);

        var error = Assert.Throws<ProtocolException>(() => FrameCodec.Encode(new CancelMessage { RequestId = largest + "x" }));
        Assert.Equal(ProtocolError.FrameTooLarge, error.Error);
    }

    [Theory]
    [InlineData("", ProtocolError.InvalidJson)]
    [InlineData("{\"kind\":\"ping\"", ProtocolError.InvalidJson)]
    [InlineData("[1]", ProtocolError.InvalidJson)]
    [InlineData("{\"kind\":\"ping\"} {}", ProtocolError.InvalidJson)]
    [InlineData("{}", ProtocolError.InvalidMessage)]
    [InlineData("{\"kind\":5}", ProtocolError.InvalidMessage)]
    [InlineData("{\"kind\":\"nope\"}", ProtocolError.InvalidMessage)]
    [InlineData("{\"kind\":\"cancel\"}", ProtocolError.InvalidMessage)]
    [InlineData("{\"kind\":\"pong\",\"state\":\"Nope\"}", ProtocolError.InvalidMessage)]
    public void Bad_body_is_reported_and_the_next_frame_is_still_read(string body, ProtocolError expected)
    {
        AssertSkipped(Encoding.UTF8.GetBytes(body), expected);
    }

    [Fact]
    public void Invalid_utf8_is_reported_as_invalid_json()
    {
        AssertSkipped([(byte)'"', 0xFF, (byte)'"'], ProtocolError.InvalidJson);
    }

    private static void AssertSkipped(byte[] body, ProtocolError expected)
    {
        var stream = Join(BitConverter.GetBytes(body.Length), body, FrameCodec.Encode(new PingMessage()));
        var decoder = new FrameDecoder();
        decoder.Append(stream, 0, stream.Length);

        var error = Assert.Throws<ProtocolException>(() => decoder.TryRead(out _));

        Assert.Equal(expected, error.Error);
        Assert.True(decoder.TryRead(out var next));
        Assert.IsType<PingMessage>(next);
    }

    private static List<BridgeMessage> Decode(byte[] bytes)
    {
        var decoder = new FrameDecoder();
        decoder.Append(bytes, 0, bytes.Length);
        var messages = new List<BridgeMessage>();
        while (decoder.TryRead(out var message))
        {
            messages.Add(message!);
        }

        return messages;
    }

    private static string BodyOf(byte[] frame) => Encoding.UTF8.GetString(frame, 4, frame.Length - 4);

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];
}
