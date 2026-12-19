using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Mcp;

/// <summary>Turns results into what the agent reads.</summary>
internal static class ToolResults
{
    /// <summary>The agent pays for every character of the context.</summary>
    internal const int MaxTextLength = 40_000;

    /// <param name="changes">The tool may change something: the agent gets the request id, which undoing needs.</param>
    /// <param name="paged">The tool gives its data in pages.</param>
    /// <param name="tool">Named next to the request id: agents that make many calls mix the ids up.</param>
    public static CallToolResult FromEditor(ResultMessage result, bool changes, bool paged, string? tool = null)
    {
        var content = new List<ContentBlock>();
        if (result.Ok)
        {
            if (result.Data != null)
            {
                content.Add(Text(Cut(result.Data, paged, result.DryRun || !changes)));
            }

            foreach (var image in result.Images ?? [])
            {
                content.Add(ToBlock(image));
            }
        }
        else
        {
            content.Add(Text(Write(Describe(result.Error, result.RequestId))));
            if (result.Data != null)
            {
                // Such as the steps of a batch.
                content.Add(Text(Cut(result.Data, paged, result.DryRun || !changes)));
            }
        }

        if (result.Ok && (changes || result.PlayMode))
        {
            // A block of its own, so that cutting the data never removes it.
            var about = new JObject();
            if (tool != null)
            {
                about["tool"] = tool;
            }

            about["requestId"] = result.RequestId;
            about["playMode"] = result.PlayMode;
            if (changes)
            {
                about["persistent"] = result.Persistent;
                if (result.DryRun)
                {
                    about["dryRun"] = true;
                    about["note"] = "This was a dry run: everything is reverted and nothing was changed. Ids of objects that it made lead to nothing.";
                }
                else if (result is { PlayMode: true, Persistent: false })
                {
                    about["note"] = "The change is lost when Play Mode ends.";
                }
            }

            content.Add(Text(Write(about)));
        }

        if (content.Count == 0)
        {
            content.Add(Text("{}"));
        }

        return new CallToolResult { Content = content, IsError = !result.Ok };
    }

    public static CallToolResult FromJson(JObject value)
    {
        return new CallToolResult { Content = [Text(Write(value))] };
    }

    /// <param name="data">What else is known about the failure, in a block of its own.</param>
    public static CallToolResult FromError(ErrorInfo error, JObject? data = null)
    {
        var result = new CallToolResult { Content = [Text(Write(Describe(error, null)))], IsError = true };
        if (data != null)
        {
            result.Content.Add(Text(Write(data)));
        }

        return result;
    }

    public static JObject Describe(ErrorInfo? error, string? requestId)
    {
        var description = new JObject
        {
            ["code"] = error?.Code ?? ErrorCodes.ToolFailed,
            ["message"] = error?.Message ?? "The editor gave no reason."
        };
        if (error?.Hint != null)
        {
            description["hint"] = error.Hint;
        }

        if (requestId != null)
        {
            description["requestId"] = requestId;
        }

        return description;
    }

    private static string Cut(JToken data, bool paged, bool repeatable)
    {
        var text = Write(data);
        if (text.Length <= MaxTextLength)
        {
            return text;
        }

        // Not between the halves of a character.
        var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        var advice = paged
            ? "Repeat the call with a smaller 'limit' and go on with 'cursor' from 'nextCursor' of each answer."
            : repeatable
                ? "Repeat the call with arguments that narrow the answer."
                : "Do not repeat a call that changes something to see the rest: read it with a tool that only reads.";
        return $"{text[..length]}\n[Cut: {length} of {text.Length} characters are shown, so this is not complete JSON. {advice}]";
    }

    private static ContentBlock ToBlock(ImageData image)
    {
        return image.Base64.Length == 0
            ? Text("[The image is not kept in the history of commands. Call the tool again to get a new one.]")
            : ImageContentBlock.FromBytes(Convert.FromBase64String(image.Base64), image.MimeType);
    }

    private static TextContentBlock Text(string text)
    {
        return new TextContentBlock { Text = text };
    }

    private static string Write(JToken value)
    {
        return value.ToString(Formatting.None);
    }
}
