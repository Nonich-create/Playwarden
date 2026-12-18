using System.Diagnostics;
using Xunit.Abstractions;

namespace UnityAiBridge.E2E;

/// <summary>Starts of the game under the settings that projects use, and starts that come to nothing.</summary>
[Collection(EditorCollection.Name)]
public sealed class PlayModeTests(EditorFixture editor, ITestOutputHelper output) : IAsyncLifetime
{
    private const string SceneNames = "Main Camera, Directional Light, Starter";

    private AgentSession Agent => editor.Session;

    public async Task InitializeAsync()
    {
        // A test that has failed half-way must not break the next one.
        await Agent.DoAsync("exit_play_mode");
        await Agent.DoAsync("e2e_restore_play_options");
    }

    public async Task DisposeAsync()
    {
        await Agent.DoAsync("exit_play_mode");
        await Agent.DoAsync("e2e_restore_play_options");
        NewSignal();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Game_that_starts_without_a_reload_of_scripts(bool reloadScene)
    {
        await Agent.DoAsync("e2e_new_scene");
        // The number of the start is in a static field: it grows only while the scripts are not reloaded.
        EditorFixture.WriteAsset(EditorFixture.AssetPath("Starter.cs"), """
            using UnityEngine;
            public class Starter : MonoBehaviour
            {
                private static int starts;
                private void Start()
                {
                    Debug.LogWarning("Start " + ++starts);
                }
            }
            """);
        await Agent.DoAsync("recompile");
        var starter = await Agent.DoAsync("create_game_object", new { name = "Starter", components = new[] { "Starter" } });
        var created = await Agent.DoAsync("create_game_object", new { name = "Before" });
        await Agent.DoAsync("e2e_set_play_options", new { reloadDomain = false, reloadScene });
        var before = (await Agent.DoAsync("e2e_state")).Data;
        var first = await StartsAsync();

        for (var round = 1; round <= 3; round++)
        {
            var playing = (await Agent.DoAsync("enter_play_mode")).Data;

            Assert.True((bool)playing["playing"]!);
            Assert.True((bool)playing["changed"]!);
            // The answer comes after the first frame.
            Assert.Equal(first + round, await StartsAsync());
            Assert.Equal("PlayMode", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
            var state = (await Agent.DoAsync("e2e_state")).Data;
            Assert.Equal((string?)before["domain"], (string?)state["domain"]);
            Assert.True((bool)state["runInBackground"]!);
            Assert.False((bool)(await Agent.DoAsync("enter_play_mode")).Data["changed"]!);

            await WorkInTheGameAsync(created.RequestId, round);

            var stopped = (await Agent.DoAsync("exit_play_mode")).Data;

            Assert.False((bool)stopped["playing"]!);
            Assert.True((bool)stopped["changed"]!);
            state = (await Agent.DoAsync("e2e_state")).Data;
            Assert.Equal((string?)before["domain"], (string?)state["domain"]);
            Assert.False((bool)state["runInBackground"]!);
            Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
            Assert.Equal(SceneNames + ", Before", string.Join(", ", await Agent.NamesAsync()));
            Assert.Single((await Agent.DoAsync("get_scene_hierarchy")).Data["scenes"]!);
        }

        // Ids and the Undo steps from before the games are still good, and the games are not in the way.
        await Agent.DoAsync("get_game_object", new { target = (string)created.Data["id"]! });
        await Agent.DoAsync("undo_operation", new { requestId = created.RequestId });
        Assert.Equal(SceneNames, string.Join(", ", await Agent.NamesAsync()));

        // The agent's wish does not stay for a game of the user.
        await Agent.PlayAsUserAsync();

        // And the log of compilations has not missed anything.
        EditorFixture.WriteAsset(EditorFixture.AssetPath("AfterGame.cs"), "public class AfterGame { int x = \"\"; }\n");
        Assert.Equal(1, (int)(await Agent.DoAsync("recompile")).Data["errorCount"]!);
        await Agent.RefuseAsync("WRONG_EDITOR_STATE", "enter_play_mode");
        EditorFixture.WriteAsset(EditorFixture.AssetPath("AfterGame.cs"), "public class AfterGame { }\n");
        Assert.Equal(0, (int)(await Agent.DoAsync("recompile")).Data["errorCount"]!);
        await Agent.DoAsync("undo_operation", new { requestId = starter.RequestId });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_start_without_a_reload_of_scripts_ends_in_edit_mode(bool reloadScene)
    {
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("e2e_set_play_options", new { reloadDomain = false, reloadScene });
        // Such a start takes less than a second. The editor is held in it, so that the cancellation surely comes before its end.
        var release = NewSignal();
        await Agent.DoAsync("e2e_hold_next_play", new { file = release });
        var start = Agent.CallAsync("enter_play_mode");
        await UntilAsync(() => Task.FromResult(File.Exists(release + ".held")), "The game does not start.");
        var status = (await Agent.DoAsync("get_editor_status")).Data;
        var requestId = (string?)Assert.Single(status["unfinishedCommands"]!)["requestId"];

        var asked = (await Agent.DoAsync("cancel_operation", new { requestId })).Data;

        // Unity holds already in the request to start, so the tool itself is still running.
        Assert.Equal("Running", (string?)asked["status"]);
        await File.WriteAllTextAsync(release, "");
        var answer = await start;
        Assert.True(answer.IsError, answer.Data.ToString());
        Assert.Equal("CANCELLED", (string?)answer.Data["code"]);
        // The command ends right after the request to stop the game, and the stop itself takes a few updates.
        await UntilAsync(
            async () => !(bool)(await Agent.DoAsync("e2e_state")).Data["isPlaying"]!, "The game goes on although its start was cancelled.");
        await Agent.DoAsync("exit_play_mode");
        Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
        await Agent.PlayAsUserAsync();
        // The agent can start it again.
        Assert.True((bool)(await Agent.DoAsync("enter_play_mode")).Data["changed"]!);
        Assert.True((bool)(await Agent.DoAsync("e2e_state")).Data["runInBackground"]!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_refused_by_a_script_fails_and_the_next_game_of_the_user_keeps_the_settings(bool reloadDomain)
    {
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("e2e_set_play_options", new { reloadDomain, reloadScene = true });
        await Agent.DoAsync("e2e_refuse_next_play");

        var error = await Agent.RefuseAsync("TOOL_FAILED", "enter_play_mode");

        Assert.Contains("did not start the game", (string?)error["message"]);
        Assert.False((bool)(await Agent.DoAsync("e2e_state")).Data["isPlaying"]!);
        await Agent.PlayAsUserAsync();
    }

    private async Task WorkInTheGameAsync(string editCommand, int round)
    {
        // The scene of such objects is another one in every game.
        var keeper = "Keeper " + round;
        await Agent.DoAsync("e2e_keep_object", new { name = keeper, child = "Part" });
        var kept = (await Agent.DoAsync("set_transform", new { target = $"/{keeper}/Part", position = new { x = round, y = 0, z = 0 } })).Data;
        Assert.Equal("DontDestroyOnLoad", (string?)kept["scene"]);
        var temporary = await Agent.DoAsync("create_game_object", new { name = "Temporary" });
        Assert.False((bool)temporary.About!["persistent"]!);
        var refusal = await Agent.RefuseAsync("WRONG_EDITOR_STATE", "undo_operation", new { requestId = editCommand, includeLater = true });
        Assert.Contains("exit_play_mode", (string?)refusal["hint"]);
        var mistake = await Agent.DoAsync("create_game_object", new { name = "Mistake" });
        await Agent.DoAsync("undo_operation", new { requestId = mistake.RequestId });
        var names = await Agent.NamesAsync();
        Assert.Contains("Temporary", names);
        Assert.Contains(keeper, names);
        Assert.DoesNotContain("Mistake", names);
        Assert.DoesNotContain("Keeper " + (round - 1), names);
    }

    // The newest number that the script Starter has written.
    private async Task<int> StartsAsync()
    {
        var logs = (await Agent.DoAsync("get_console_logs", new { text = "Start ", types = new[] { "Warning" } })).Data;
        var message = (string?)logs["messages"]!.FirstOrDefault()?["message"];
        return message == null ? 0 : int.Parse(message["Start ".Length..]);
    }

    private static string NewSignal()
    {
        var path = Path.Combine(EditorFixture.Root, "artifacts", "e2e-signal");
        File.Delete(path);
        File.Delete(path + ".held");
        return path;
    }

    private async Task UntilAsync(Func<Task<bool>> condition, string otherwise)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), otherwise);
            await Task.Delay(50);
        }

        output.WriteLine($"{watch.ElapsedMilliseconds} ms until: not \"{otherwise}\"");
    }
}
