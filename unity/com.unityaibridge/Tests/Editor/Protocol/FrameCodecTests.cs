using System;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Tests.Protocol
{
    // The full set runs in UnityAiBridge.Server.Tests. These repeat the main cases on Unity's own runtime.
    public class FrameCodecTests
    {
        [Test]
        public void Call_survives_a_round_trip_byte_by_byte()
        {
            var args = new JObject { ["$type"] = "Game.Sword", ["date"] = "2026-12-17T10:00:00+03:00", ["имя"] = null };
            var frame = FrameCodec.Encode(new CallMessage { RequestId = "r", Tool = "t", Args = args, TimeoutMs = 5 });
            var decoder = new FrameDecoder();
            for (var i = 0; i < frame.Length - 1; i++)
            {
                decoder.Append(frame, i, 1);
                Assert.That(decoder.TryRead(out _), Is.False);
            }

            decoder.Append(frame, frame.Length - 1, 1);

            Assert.That(decoder.TryRead(out var message), Is.True);
            var call = (CallMessage)message;
            Assert.That(call.TimeoutMs, Is.EqualTo(5));
            Assert.That(JToken.DeepEquals(args, call.Args), Is.True, call.Args.ToString());
        }

        [Test]
        public void Two_frames_in_one_read_come_out_in_order()
        {
            var bytes = FrameCodec.Encode(new PongMessage { State = EditorState.PlayMode })
                .Concat(FrameCodec.Encode(new PingMessage())).ToArray();
            var decoder = new FrameDecoder();
            decoder.Append(bytes, 0, bytes.Length);

            Assert.That(decoder.TryRead(out var first), Is.True);
            Assert.That(((PongMessage)first).State, Is.EqualTo(EditorState.PlayMode));
            Assert.That(decoder.TryRead(out var second), Is.True);
            Assert.That(second, Is.InstanceOf<PingMessage>());
            Assert.That(decoder.IsEmpty, Is.True);
        }

        [Test]
        public void Length_over_the_limit_is_rejected()
        {
            var decoder = new FrameDecoder();
            decoder.Append(BitConverter.GetBytes(ProtocolConstants.MaxFrameBytes + 1), 0, 4);

            var error = Assert.Throws<ProtocolException>(() => decoder.TryRead(out _));

            Assert.That(error.Error, Is.EqualTo(ProtocolError.FrameTooLarge));
        }

        [Test]
        public void Broken_json_is_reported()
        {
            var body = Encoding.UTF8.GetBytes("{\"kind\":");
            var decoder = new FrameDecoder();
            decoder.Append(BitConverter.GetBytes(body.Length), 0, 4);
            decoder.Append(body, 0, body.Length);

            var error = Assert.Throws<ProtocolException>(() => decoder.TryRead(out _));

            Assert.That(error.Error, Is.EqualTo(ProtocolError.InvalidJson));
        }
    }
}
