using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Mcp;

namespace UnityAiBridge.Server.Tests.Mcp;

public class ToolResultsTests
{
    [Fact]
    public void Reading_tool_returns_only_its_data()
    {
        var result = ToolResults.FromEditor(FakeEditor.Ok("r1", new JObject { ["a"] = 1 }), false, false);

        Assert.Equal("""{"a":1}""", Text(Assert.Single(result.Content)));
        Assert.False(result.IsError);
    }

    [Fact]
    public void Changing_tool_also_returns_the_request_id()
    {
        var result = ToolResults.FromEditor(FakeEditor.Ok("r1", 1), true, false, "save_scene");

        Assert.Equal(["1", """{"tool":"save_scene","requestId":"r1","playMode":false,"persistent":true}"""], result.Content.Select(Text));
    }

    [Fact]
    public void Change_that_play_mode_will_discard_is_marked()
    {
        var message = new ResultMessage { RequestId = "r1", Ok = true, PlayMode = true };

        var about = JObject.Parse(Text(Assert.Single(ToolResults.FromEditor(message, true, false).Content)));

        Assert.Equal(false, about["persistent"]);
        Assert.Contains("lost", (string?)about["note"]);
    }

    [Fact]
    public void Reading_tool_tells_in_play_mode_where_its_data_come_from()
    {
        var message = new ResultMessage { RequestId = "r1", Ok = true, Data = 1, PlayMode = true };

        var result = ToolResults.FromEditor(message, false, false, "get_game_object");

        Assert.Equal(["1", """{"tool":"get_game_object","requestId":"r1","playMode":true}"""], result.Content.Select(Text));
    }

    [Fact]
    public void Error_has_the_code_the_hint_and_the_request_id()
    {
        var message = new ResultMessage { RequestId = "r1", Error = new ErrorInfo { Code = "TIMEOUT", Message = "m", Hint = "h" } };

        var result = ToolResults.FromEditor(message, true, false);

        Assert.True(result.IsError);
        Assert.Equal("""{"code":"TIMEOUT","message":"m","hint":"h","requestId":"r1"}""", Text(Assert.Single(result.Content)));
    }

    [Theory]
    [InlineData(true, "cursor")]
    [InlineData(false, "narrow")]
    public void Long_text_is_cut_with_advice(bool paged, string advice)
    {
        var data = new string('x', ToolResults.MaxTextLength - 2) + "\U0001F600 and more";

        var result = ToolResults.FromEditor(FakeEditor.Ok("r1", data), true, paged);

        var text = Text(result.Content[0]);
        Assert.Contains(advice, text);
        Assert.InRange(text.Length, ToolResults.MaxTextLength, ToolResults.MaxTextLength + 300);
        // The character at the border is not torn.
        Assert.DoesNotContain(text, c => char.IsSurrogate(c));
        Assert.Contains("r1", Text(result.Content[1]));
    }

    [Fact]
    public void Text_of_the_allowed_length_stays_whole()
    {
        var data = new string('x', ToolResults.MaxTextLength - 2);

        Assert.Equal(ToolResults.MaxTextLength, Text(ToolResults.FromEditor(FakeEditor.Ok("r1", data), false, false).Content[0]).Length);
    }

    [Fact]
    public void Image_without_content_is_replaced_by_a_note()
    {
        var message = FakeEditor.Ok("r1");
        message.Images = [new ImageData { MimeType = "image/png", Base64 = "" }];

        Assert.Contains("not kept", Text(Assert.Single(ToolResults.FromEditor(message, false, false).Content)));
    }

    private static string Text(ContentBlock block)
    {
        return Assert.IsType<TextContentBlock>(block).Text;
    }
}
