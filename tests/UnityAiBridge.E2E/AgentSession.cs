using System.Diagnostics;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;

namespace UnityAiBridge.E2E;

/// <summary>What an agent sees after a call.</summary>
/// <param name="Data">The data of the tool, or the description of the error.</param>
/// <param name="Details">The block after the description of an error: the data that the tool has sent with it. Null when there is none.</param>
/// <param name="About">The last block: request id and Play Mode. Null when the tool changes nothing.</param>
public sealed record Answer(bool IsError, JObject Data, JObject? Details, JObject? About, byte[]? Image)
{
    public string RequestId => (string?)About?["requestId"] ?? throw new InvalidOperationException($"No request id: {Data}");
}

/// <summary>A server process with an MCP client, as one session of Claude Code has it.</summary>
public sealed class AgentSession(McpClient client) : IAsyncDisposable
{
    public McpClient Client => client;

    public ValueTask DisposeAsync()
    {
        return client.DisposeAsync();
    }

    /// <param name="arguments">An anonymous object with the arguments, or null.</param>
    public async Task<Answer> CallAsync(string tool, object? arguments = null, CancellationToken cancellationToken = default)
    {
        var given = arguments?.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(arguments));
        var result = await client.CallToolAsync(tool, given, cancellationToken: cancellationToken);
        var texts = result.Content.OfType<TextContentBlock>().Select(b => JObject.Parse(b.Text)).ToList();
        // A tool without data answers with the last block only.
        var about = texts.LastOrDefault(t => t["requestId"] != null && t["playMode"] != null);
        var blocks = texts.Where(t => t != about).ToList();
        return new Answer(
            result.IsError == true,
            blocks.FirstOrDefault() ?? [],
            result.IsError == true ? blocks.ElementAtOrDefault(1) : null,
            about,
            result.Content.OfType<ImageContentBlock>().FirstOrDefault()?.DecodedData.ToArray());
    }

    /// <summary>A call that has to succeed.</summary>
    public async Task<Answer> DoAsync(string tool, object? arguments = null)
    {
        var answer = await CallAsync(tool, arguments);
        Assert.False(answer.IsError, $"{tool}: {answer.Data}");
        Assert.True(answer.About == null || (string?)answer.About["tool"] == tool, $"{tool}: {answer.About}");
        return answer;
    }

    /// <summary>A call that has to be refused with this code.</summary>
    public async Task<JObject> RefuseAsync(string code, string tool, object? arguments = null)
    {
        var answer = await CallAsync(tool, arguments);
        Assert.True(answer.IsError, $"{tool} succeeded: {answer.Data}");
        Assert.Equal(code, (string?)answer.Data["code"]);
        return answer.Data;
    }

    /// <summary>The names of the objects in the open scene.</summary>
    public async Task<List<string>> NamesAsync()
    {
        var hierarchy = (await DoAsync("get_scene_hierarchy", new { limit = 500 })).Data;
        return hierarchy["nodes"]!.Select(n => (string)n["name"]!).ToList();
    }

    /// <summary>The user starts the game, not the agent: it must keep the settings of the project.</summary>
    public async Task PlayAsUserAsync()
    {
        await DoAsync("e2e_user_play");
        var watch = Stopwatch.StartNew();
        while (true)
        {
            // Refused while the scripts are reloaded.
            var state = await CallAsync("e2e_state");
            if (!state.IsError && (bool)state.Data["isPlaying"]!)
            {
                Assert.False((bool)state.Data["runInBackground"]!, "The game of the user does not have the settings of the project.");
                break;
            }

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), "The game of the user does not start.");
            await Task.Delay(100);
        }

        await DoAsync("exit_play_mode");
    }
}
