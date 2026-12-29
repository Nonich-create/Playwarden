using System.Diagnostics;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace Playwarden.E2E;

/// <summary>A real MCP client, the real server and a real Unity editor with a window.</summary>
[Collection(EditorCollection.Name)]
public sealed class MvpScenarioTests(EditorFixture editor, ITestOutputHelper output) : IAsyncLifetime
{
    private AgentSession Agent => editor.Session;

    public async Task InitializeAsync()
    {
        // A test that has failed half-way must not break the next one.
        await Agent.DoAsync("e2e_restore_access");
        await Agent.DoAsync("exit_play_mode");
    }

    public Task DisposeAsync()
    {
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Fourteen_steps_of_the_mvp_scenario()
    {
        await Agent.DoAsync("e2e_new_scene");
        EditorFixture.WriteAsset(EditorFixture.AssetPath("Reporter.cs"), """
            using UnityEngine;
            public class Reporter : MonoBehaviour
            {
                public int health = 10;
                private void Start()
                {
                    Debug.LogWarning("Low health: " + health);
                    Debug.LogError("No weapon");
                }
            }
            """);
        var compiled = (await Agent.DoAsync("recompile")).Data;
        Assert.True((bool)compiled["succeeded"]!, compiled.ToString());

        // 1. Connect.
        var status = (await Agent.DoAsync("get_editor_status")).Data;
        Assert.Equal("Ready", (string?)status["state"]);

        // 2. The project.
        var project = (await Agent.DoAsync("get_project_info")).Data;
        Assert.Equal("TestProject", (string?)project["name"]);
        Assert.StartsWith("6000.3", (string?)project["unityVersion"]);

        // 3. The hierarchy.
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());

        // 4. - 7. Objects, transforms, components, properties.
        var first = await BuildAsync();
        Assert.Equal(["Main Camera", "Directional Light", "Floor", "Hero"], await Agent.NamesAsync());

        // 8. Pictures: the hero must be in them.
        await CheckPicturesAsync();

        // 9. Play Mode.
        var playing = await Agent.DoAsync("enter_play_mode");
        Assert.True((bool)playing.Data["playing"]!);
        Assert.Equal("PlayMode", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
        if ((bool)playing.Data["paused"]!)
        {
            // Error Pause is a switch of the user in the Console window, and the script of this test reports an error.
            Assert.Contains("Error Pause", (string?)playing.Data["note"]);
            await Agent.DoAsync("e2e_resume");
        }

        await WorkInPlayModeAsync();

        // 10. Errors and warnings.
        var logs = (await Agent.DoAsync("get_console_logs", new { types = new[] { "Error", "Warning" }, stackTrace = true })).Data;
        var messages = logs["messages"]!.ToDictionary(m => (string)m["message"]!, m => m);
        Assert.Equal("Warning", (string?)messages["Low health: 25"]["type"]);
        Assert.Equal("Error", (string?)messages["No weapon"]["type"]);
        Assert.Contains("Reporter:Start", (string?)messages["No weapon"]["stackTrace"]);
        Assert.EndsWith("Reporter.cs", (string?)messages["No weapon"]["file"]);

        // 11. Back to Edit Mode: what was done in Play Mode is gone.
        var stopped = await Agent.DoAsync("exit_play_mode");
        Assert.False((bool)stopped.Data["playing"]!);
        Assert.False((bool)(await Agent.DoAsync("e2e_state")).Data["runInBackground"]!);
        Assert.Equal(["Main Camera", "Directional Light", "Floor", "Hero"], await Agent.NamesAsync());

        // 12. Undo everything, from the first command on.
        var refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "undo_operation", new { requestId = first });
        Assert.Contains("set_component_property", (string?)refusal["message"]);
        var undone = (await Agent.DoAsync("undo_operation", new { requestId = first, includeLater = true })).Data;
        Assert.Equal(6, undone["undone"]!.Count());
        Assert.Null(undone["otherChanges"]);
        Assert.Null(undone["problems"]);
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());

        // 13. Make the changes again.
        await BuildAsync();

        // 14. Save.
        var path = EditorFixture.AssetPath("Mvp.unity");
        await Agent.DoAsync("save_scene", new { path });
        var saved = await File.ReadAllTextAsync(EditorFixture.FullPath(path));
        Assert.Contains("m_Name: Hero", saved);
        Assert.Contains("health: 25", saved);
        Assert.False((bool)(await Agent.DoAsync("e2e_state")).Data["sceneDirty"]!);
    }

    [Fact]
    public async Task Compile_error_is_reported_and_keeps_the_game_from_starting_until_it_is_fixed()
    {
        var script = EditorFixture.AssetPath("Broken.cs");
        EditorFixture.WriteAsset(script, "public class Broken\n{\n    private int x = \"text\";\n}\n");
        try
        {
            var failed = (await Agent.DoAsync("recompile")).Data;
            Assert.False((bool)failed["succeeded"]!);
            var error = Assert.Single(failed["issues"]!);
            Assert.Equal((script, 3), ((string?)error["file"], (int)error["line"]!));
            Assert.StartsWith("CS0029", (string?)error["message"]);

            // Nothing has changed since then: the errors must not be lost.
            Assert.Equal(1, (int)(await Agent.DoAsync("recompile")).Data["errorCount"]!);
            Assert.Equal(1, (int)(await Agent.DoAsync("get_compilation_status")).Data["errorCount"]!);
            var refusal = await Agent.RefuseAsync("WRONG_EDITOR_STATE", "enter_play_mode");
            Assert.Contains("Broken.cs(3,", (string?)refusal["message"]);
            Assert.Contains("CS0029", (string?)refusal["message"]);

            // A changed file is noticed also when recompile is forgotten.
            EditorFixture.WriteAsset(script, "public class Broken\n{\n    public int x = 1;\n}\n");
            refusal = await Agent.RefuseAsync("WRONG_EDITOR_STATE", "enter_play_mode");
            Assert.Contains("recompile", (string?)refusal["hint"]);
        }
        finally
        {
            EditorFixture.WriteAsset(script, "public class Broken\n{\n    public int y = 1;\n}\n");
            var recompiled = (await Agent.DoAsync("recompile")).Data;
            Assert.True((bool)recompiled["succeeded"]!, recompiled.ToString());
        }

        // The same session goes on after the reload.
        Assert.True((bool?)(await Agent.DoAsync("recompile")).Data["upToDate"]);
        Assert.Equal(0, (int)(await Agent.DoAsync("get_compilation_status")).Data["errorCount"]!);
    }

    [Fact]
    public async Task Changes_and_a_saved_file_are_undone_after_play_mode()
    {
        var path = EditorFixture.AssetPath("Undo.unity");
        var file = EditorFixture.FullPath(path);
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path });
        var before = await File.ReadAllTextAsync(file);
        var created = await Agent.DoAsync("create_game_object", new { name = "Late", primitive = "Cube" });
        var save = await Agent.DoAsync("save_scene");
        Assert.NotEqual(before, await File.ReadAllTextAsync(file));

        await Agent.DoAsync("enter_play_mode");
        var refusal = await Agent.RefuseAsync("WRONG_EDITOR_STATE", "undo_operation", new { requestId = created.RequestId, includeLater = true });
        Assert.Contains("exit_play_mode", (string?)refusal["hint"]);
        var temporary = await Agent.DoAsync("create_game_object", new { name = "Temporary" });
        Assert.False((bool)temporary.About!["persistent"]!);
        await Agent.DoAsync("exit_play_mode");

        // Ids of objects stay valid after Play Mode, also in a saved scene.
        await Agent.DoAsync("get_game_object", new { target = (string)created.Data["id"]! });

        // The object of Play Mode is gone and is not in the way.
        refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "undo_operation", new { requestId = temporary.RequestId });
        Assert.Contains("Play Mode", (string?)refusal["message"]);
        refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "undo_operation", new { requestId = created.RequestId });
        Assert.Contains(save.RequestId, (string?)refusal["message"]);
        Assert.DoesNotContain(temporary.RequestId, (string?)refusal["message"]);

        var undone = (await Agent.DoAsync("undo_operation", new { requestId = created.RequestId, includeLater = true })).Data;

        Assert.Equal([save.RequestId, created.RequestId], undone["undone"]!.Select(o => (string)o["requestId"]!));
        Assert.Equal([path], undone["restoredFiles"]!.Select(f => (string)f!));
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        Assert.DoesNotContain("Late", await Agent.NamesAsync());

        await CheckNoModalWindowAsync();
        await Agent.DoAsync("save_scene");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task File_of_an_open_scene_comes_back_after_a_failed_tool(bool throughUnity)
    {
        var path = EditorFixture.AssetPath("Failed.unity");
        var file = EditorFixture.FullPath(path);
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path });
        var before = await File.ReadAllTextAsync(file);
        var meta = await File.ReadAllTextAsync(file + ".meta");

        var error = await Agent.RefuseAsync("TOOL_FAILED", "e2e_fail_after_write", new { throughUnity });

        Assert.DoesNotContain("not restored", (string?)error["message"]);
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        Assert.Equal(meta, await File.ReadAllTextAsync(file + ".meta"));
        await CheckNoModalWindowAsync();
        await Agent.DoAsync("save_scene");
    }

    [Fact]
    public async Task Access_level_that_is_turned_off_is_named_in_the_refusal()
    {
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("e2e_set_access", new { level = "SceneWrite", enabled = false });
        try
        {
            await RefusedAsync();

            // Reading goes on, and a reload does not turn the level on again.
            Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
            EditorFixture.WriteAsset(EditorFixture.AssetPath("Access.cs"), "public class Access { }\n");
            Assert.True((bool)(await Agent.DoAsync("recompile")).Data["succeeded"]!);
            await RefusedAsync();
        }
        finally
        {
            await Agent.DoAsync("e2e_restore_access");
        }

        await Agent.DoAsync("create_game_object", new { name = "Allowed" });
        Assert.Contains("Allowed", await Agent.NamesAsync());

        async Task RefusedAsync()
        {
            var refusal = await Agent.RefuseAsync("ACCESS_DENIED", "create_game_object", new { name = "Refused" });
            Assert.Contains("access level 'SceneWrite' is turned off", (string?)refusal["message"]);
            Assert.Contains("Preferences > Playwarden > SceneWrite", (string?)refusal["hint"]);
        }
    }

    [Fact]
    public async Task Work_of_the_user_is_undone_only_with_permission()
    {
        await Agent.DoAsync("e2e_new_scene");
        var created = await Agent.DoAsync("create_game_object", new { name = "Mine" });
        await Agent.DoAsync("e2e_user_change", new { name = "Theirs" });

        var refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "undo_operation", new { requestId = created.RequestId });

        Assert.Contains("Create Theirs", (string?)refusal["message"]);
        Assert.Contains("Theirs", await Agent.NamesAsync());
        var undone = (await Agent.DoAsync("undo_operation", new { requestId = created.RequestId, includeLater = true })).Data;
        Assert.Equal("Create Theirs", (string?)Assert.Single(undone["otherChanges"]!));
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
    }

    [Fact]
    public async Task Tool_of_the_sample_appears_after_a_compilation()
    {
        Assert.DoesNotContain(await Agent.Client.ListToolsAsync(), t => t.Name == "generate_forest");
        await Agent.DoAsync("e2e_new_scene");
        var sample = Path.Combine(EditorFixture.Root, "unity", "com.nonichcreate.playwarden", "Samples~", "CustomTool");
        foreach (var file in Directory.GetFiles(sample))
        {
            EditorFixture.WriteAsset(EditorFixture.AssetPath("Forest/" + Path.GetFileName(file)), await File.ReadAllTextAsync(file));
        }

        await Agent.DoAsync("recompile");

        var tool = Assert.Single(await Agent.Client.ListToolsAsync(), t => t.Name == "generate_forest");
        Assert.True(tool.JsonSchema.GetProperty("properties").TryGetProperty("treeCount", out _));
        var forest = await Agent.DoAsync("generate_forest", new { treeCount = 30, radius = 8 });
        Assert.Equal(30, (int)forest.Data["trees"]!);
        var hierarchy = (await Agent.DoAsync("get_game_object", new { target = (string)forest.Data["id"]! })).Data;
        Assert.Equal(30, (int)hierarchy["childCount"]!);
        await Save("forest", await Agent.DoAsync("get_scene_screenshot", new { view = "Object", target = "/Forest" }));
        await Agent.RefuseAsync("INVALID_ARGUMENTS", "generate_forest", new { treeCount = 0, radius = 8 });
        await Agent.DoAsync("undo_operation", new { requestId = forest.RequestId });
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());

        await CheckForestsAsync();
    }

    [Fact]
    public async Task Two_sessions_work_with_one_editor_at_once()
    {
        const int count = 15;
        await Agent.DoAsync("e2e_new_scene");
        await using var other = await EditorFixture.ConnectAsync();
        await WaitUntilConnectedAsync(other);

        async Task<List<Answer>> CreateAsync(AgentSession agent, string name)
        {
            return [.. await Task.WhenAll(Enumerable.Range(0, count).Select(i => agent.DoAsync("create_game_object", new { name = name + i })))];
        }

        var created = await Task.WhenAll(CreateAsync(Agent, "A"), CreateAsync(other, "B"));

        var names = await other.NamesAsync();
        Assert.Equal(2 + 2 * count, names.Count);
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal(2 * count, created.SelectMany(c => c).Select(a => a.RequestId).Distinct().Count());

        // An id from one session works in the other, and both survive a reload.
        var (ofAgent, ofOther) = ((string)created[0][0].Data["id"]!, (string)created[1][0].Data["id"]!);
        await other.DoAsync("set_transform", new { target = ofAgent, position = new { x = 1, y = 2, z = 3 } });
        await Agent.DoAsync("e2e_user_change", new { name = "Between" });
        var domain = await DomainAsync();
        EditorFixture.WriteAsset(EditorFixture.AssetPath("TwoSessions.cs"), $"public class TwoSessions {{ public int c{Guid.NewGuid():N}; }}\n");
        var results = await Task.WhenAll(Agent.DoAsync("recompile"), other.DoAsync("recompile"));
        Assert.All(results, r => Assert.True((bool)r.Data["succeeded"]!));
        // The second one may find nothing left to do.
        Assert.Contains(results, r => r.Data["upToDate"] == null);
        Assert.NotEqual(domain, await DomainAsync());

        Assert.Equal(await Agent.NamesAsync(), await other.NamesAsync());
        foreach (var agent in new[] { Agent, other })
        {
            Assert.Equal("A0", (string?)(await agent.DoAsync("get_game_object", new { target = ofAgent })).Data["name"]);
            Assert.Equal("B0", (string?)(await agent.DoAsync("get_game_object", new { target = ofOther })).Data["name"]);
        }

        await Agent.DoAsync("set_transform", new { target = ofOther, name = "B0 moved by A" });
        await other.DoAsync("set_transform", new { target = ofAgent, name = "A0 moved by B" });
        names = await Agent.NamesAsync();
        Assert.Contains("B0 moved by A", names);
        Assert.Contains("A0 moved by B", names);
    }

    [Fact]
    public async Task Command_interrupted_by_a_reload_runs_once_and_its_fate_is_known()
    {
        var before = (int)(await Agent.DoAsync("e2e_state")).Data["interrupted"]!;

        var error = await Agent.RefuseAsync("OUTCOME_UNKNOWN", "e2e_interrupted");

        var requestId = (string?)error["requestId"];
        Assert.NotNull(requestId);
        Assert.Equal(before + 1, (int)(await Agent.DoAsync("e2e_state")).Data["interrupted"]!);
        var fate = (await Agent.DoAsync("get_operation", new { requestId })).Data;
        Assert.Equal("Interrupted", (string?)fate["status"]);
        await Task.Delay(1000);
        Assert.Equal(before + 1, (int)(await Agent.DoAsync("e2e_state")).Data["interrupted"]!);
    }

    [Fact]
    public async Task Waiting_for_the_editor_leaves_no_undo_steps()
    {
        await Agent.DoAsync("e2e_new_scene");
        var created = await Agent.DoAsync("create_game_object", new { name = "Before" });
        var group = await UndoGroupAsync();
        var first = group;

        foreach (var tool in new[] { "enter_play_mode", "exit_play_mode", "recompile", "clear_console" })
        {
            if (tool == "recompile")
            {
                EditorFixture.WriteAsset(EditorFixture.AssetPath("Waiting.cs"), $"public class Waiting {{ public int c{Guid.NewGuid():N}; }}\n");
            }

            var answer = await Agent.DoAsync(tool);
            Assert.Null(answer.Data["upToDate"]);
            var now = await UndoGroupAsync();
            output.WriteLine($"{tool}: {now - group} new Undo groups");
            group = now;
        }

        // Unity and the user open groups too, a few at most. The editor is asked ten times a second whether it is ready,
        // and a group for every question would give dozens.
        Assert.InRange(group - first, 0, 10);
        // None of it is in the way of the command before.
        await Agent.DoAsync("undo_operation", new { requestId = created.RequestId });
        Assert.DoesNotContain("Before", await Agent.NamesAsync());
    }

    [Fact]
    public async Task Idle_editor_without_focus_answers_soon()
    {
        var focused = true;
        for (var i = 0; i < 10 && focused; i++)
        {
            await Agent.DoAsync("e2e_lose_focus");
            await Task.Delay(300);
            focused = (bool)(await Agent.DoAsync("e2e_state")).Data["focused"]!;
        }

        Assert.False(focused, "Nothing is measured: Windows does not take the focus away from the Unity window. Run the test again.");
        var slowest = 0L;
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(1500);
            var time = Stopwatch.StartNew();
            var state = (await Agent.DoAsync("e2e_state")).Data;
            slowest = Math.Max(slowest, time.ElapsedMilliseconds);
            output.WriteLine($"{time.ElapsedMilliseconds} ms, the editor has focus: {state["focused"]}");
            Assert.False(
                (bool)state["focused"]!, "Nothing is measured: the Unity window has got the focus. Do not click it while the test runs.");
        }

        Assert.True(slowest < 2000, $"The slowest answer took {slowest} ms.");
    }

    [Theory]
    [InlineData("Scene", null)]
    [InlineData("Game", null)]
    [InlineData("Camera", null)]
    [InlineData("Object", "/Painting")]
    public async Task Picture_is_whole_upright_and_not_mirrored(string view, string? target)
    {
        await Agent.DoAsync("e2e_painting");

        var answer = await Agent.DoAsync("get_scene_screenshot", new { view, target, yaw = 0, pitch = 0, maxSize = 500 });

        Assert.Null(answer.Data["note"]);
        CheckPainting(await Save("painting-" + view.ToLowerInvariant(), answer));
    }

    [Fact]
    public async Task Objects_that_outlive_scenes_are_seen_and_changed_in_play_mode()
    {
        const string sceneName = "DontDestroyOnLoad";
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("create_game_object", new { name = "Twin" });
        await Agent.DoAsync("enter_play_mode");
        await Agent.DoAsync("e2e_keep_object", new { name = "Keeper", child = "Part" });
        await Agent.DoAsync("e2e_keep_object", new { name = "Twin", child = "Part" });

        var hierarchy = (await Agent.DoAsync("get_scene_hierarchy", new { limit = 500 })).Data;
        Assert.Contains(hierarchy["scenes"]!, s => (string?)s["name"] == sceneName);
        var keeper = Assert.Single(hierarchy["nodes"]!, n => (string?)n["name"] == "Keeper");
        Assert.Equal(("/Keeper", sceneName), ((string?)keeper["path"], (string?)keeper["scene"]));
        Assert.Contains(hierarchy["nodes"]!, n => (string?)n["path"] == "/Keeper/Part");
        var found = (await Agent.DoAsync("find_game_objects", new { name = "Part", scene = sceneName })).Data;
        Assert.Equal(["/Keeper/Part", "/Twin[1]/Part"], found["objects"]!.Select(o => (string)o["path"]!));
        Assert.All(found["objects"]!, o => Assert.Equal(sceneName, (string?)o["scene"]));
        await Agent.RefuseAsync("AMBIGUOUS_OBJECT", "get_game_object", new { target = "/Twin" });
        Assert.Equal(sceneName, (string?)(await Agent.DoAsync("get_game_object", new { target = "/Twin[1]" })).Data["scene"]);

        // Every tool that changes objects.
        await Agent.DoAsync("set_transform", new { target = "/Keeper/Part", position = new { x = 1, y = 2, z = 3 }, name = "Moved" });
        await Agent.DoAsync("add_component", new { target = "/Keeper", type = "Light" });
        await Agent.DoAsync("set_component_property", new
        {
            target = "/Keeper",
            component = "Light",
            properties = new Dictionary<string, object> { ["m_Intensity"] = 3 }
        });
        await Agent.DoAsync("remove_component", new { target = "/Keeper", component = "Light" });
        var child = (await Agent.DoAsync("create_game_object", new { name = "Child", parent = "/Keeper" })).Data;
        Assert.Equal(("/Keeper/Child", sceneName), ((string?)child["path"], (string?)child["scene"]));
        var root = (await Agent.DoAsync("create_game_object", new { name = "Root", scene = sceneName })).Data;
        Assert.Equal(sceneName, (string?)root["scene"]);
        var adopted = (await Agent.DoAsync("set_transform", new { target = "/Main Camera", parent = "/Keeper" })).Data;
        Assert.Equal(("/Keeper/Main Camera", sceneName), ((string?)adopted["path"], (string?)adopted["scene"]));
        var freed = (await Agent.DoAsync("set_transform", new { target = "/Keeper/Moved", unparent = true })).Data;
        Assert.Equal(("/Moved", sceneName), ((string?)freed["path"], (string?)freed["scene"]));
        var deleted = await Agent.DoAsync("delete_game_object", new { target = "/Keeper" });
        Assert.Equal("/Keeper", (string?)deleted.Data["path"]);

        // Looking around has left no steps of its own.
        await Agent.NamesAsync();
        await Agent.DoAsync("undo_operation", new { requestId = deleted.RequestId });
        var names = await Agent.NamesAsync();
        Assert.Contains("Keeper", names);
        Assert.DoesNotContain(names, n => n.Contains("Probe"));
        Assert.Equal(0, (int)(await Agent.DoAsync("find_game_objects", new { name = "Playwarden" })).Data["total"]!);

        await Agent.DoAsync("exit_play_mode");
        hierarchy = (await Agent.DoAsync("get_scene_hierarchy")).Data;
        Assert.Single(hierarchy["scenes"]!);
        Assert.Equal(["Main Camera", "Directional Light", "Twin"], await Agent.NamesAsync());
    }

    [Fact]
    public async Task File_changed_by_someone_else_is_undone_only_with_permission_and_is_kept()
    {
        var path = EditorFixture.AssetPath("Edited.unity");
        var file = EditorFixture.FullPath(path);
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path });
        var before = await File.ReadAllTextAsync(file);
        await Agent.DoAsync("create_game_object", new { name = "Saved" });
        var save = await Agent.DoAsync("save_scene");
        // Closed, because Unity asks the user about an open scene whose file has changed.
        await Agent.DoAsync("e2e_new_scene");
        await File.AppendAllTextAsync(file, "# written by someone else\n");
        var theirs = await File.ReadAllTextAsync(file);

        var refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "undo_operation", new { requestId = save.RequestId });
        Assert.Contains(path, (string?)refusal["message"]);
        Assert.Equal(theirs, await File.ReadAllTextAsync(file));

        var undone = (await Agent.DoAsync("undo_operation", new { requestId = save.RequestId, includeLater = true })).Data;
        Assert.Equal([path], undone["restoredFiles"]!.Select(f => (string)f!));
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        var replaced = Assert.Single(undone["replacedFiles"]!);
        Assert.Equal(path, (string?)replaced["path"]);
        Assert.Equal(theirs, await File.ReadAllTextAsync((string)replaced["keptIn"]!));
        await CheckNoModalWindowAsync();
    }

    [Fact]
    public async Task Files_are_not_undone_when_their_access_level_is_turned_off()
    {
        var path = EditorFixture.AssetPath("Denied.unity");
        await Agent.DoAsync("e2e_new_scene");
        var save = await Agent.DoAsync("save_scene", new { path });
        await Agent.DoAsync("e2e_set_access", new { level = "AssetWrite", enabled = false });
        try
        {
            var refusal = await Agent.RefuseAsync("ACCESS_DENIED", "undo_operation", new { requestId = save.RequestId });
            Assert.Contains("'AssetWrite' is turned off", (string?)refusal["message"]);
            Assert.True(File.Exists(EditorFixture.FullPath(path)));
        }
        finally
        {
            await Agent.DoAsync("e2e_restore_access");
        }

        await Agent.DoAsync("undo_operation", new { requestId = save.RequestId });
        Assert.False(File.Exists(EditorFixture.FullPath(path)));
    }

    [Theory]
    [InlineData(false, 50)] // while Unity prepares the start: the next update is already in another domain
    [InlineData(true, 0)]
    public async Task Cancelled_start_of_the_game_ends_in_edit_mode(bool duringReload, int delayMs)
    {
        await Agent.DoAsync("e2e_new_scene");
        var domain = await DomainAsync();
        using var cancellation = new CancellationTokenSource();
        var start = Agent.CallAsync("enter_play_mode", cancellationToken: cancellation.Token);
        var watch = Stopwatch.StartNew();
        while (duringReload && (string?)(await Agent.DoAsync("get_editor_status")).Data["state"] != "Reloading")
        {
            Assert.False(start.IsCompleted, "The game has started before the test could cancel it.");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The scripts are not reloaded.");
            await Task.Delay(10);
        }

        await Task.Delay(delayMs);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        // Not playing for a while: the game may be starting still.
        watch.Restart();
        for (var quiet = 0; quiet < 12;)
        {
            // Refused while the scripts are reloaded.
            var state = await Agent.CallAsync("e2e_state");
            quiet = state.IsError || (bool)state.Data["isPlaying"]! ? 0 : quiet + 1;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), "The game goes on although its start was cancelled.");
            await Task.Delay(250);
        }

        output.WriteLine($"Reloaded: {domain != await DomainAsync()}");
        Assert.True(!duringReload || domain != await DomainAsync(), "The game has not begun to start.");
        Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
        await Agent.PlayAsUserAsync();
    }

    [Fact]
    public async Task Scene_saved_to_other_files_comes_back_from_there_and_loses_nothing()
    {
        var (own, free, taken) = (EditorFixture.AssetPath("Own.unity"), EditorFixture.AssetPath("Free.unity"), EditorFixture.AssetPath("Taken.unity"));
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("create_game_object", new { name = "Theirs" });
        await Agent.DoAsync("save_scene", new { path = taken });
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("create_game_object", new { name = "Mine" });
        await Agent.DoAsync("save_scene", new { path = own });
        var before = await ReadAsync();
        await Agent.DoAsync("create_game_object", new { name = "Later" });

        var toFree = await Agent.DoAsync("save_scene", new { path = free });
        Assert.True((bool)toFree.Data["created"]!);
        Assert.Equal(free, await ScenePathAsync());
        var ofFree = await File.ReadAllTextAsync(EditorFixture.FullPath(free));
        Assert.Contains("m_Name: Later", ofFree);
        var toTaken = await Agent.DoAsync("save_scene", new { path = taken });
        Assert.False((bool)toTaken.Data["created"]!);
        Assert.Equal(taken, await ScenePathAsync());
        var after = await ReadAsync();
        // The file from before stays as it was: this is "save as", not a move.
        Assert.Equal((before.Own, before.OwnMeta), (after.Own, after.OwnMeta));
        Assert.Contains("m_Name: Later", after.Taken);
        Assert.DoesNotContain("Theirs", after.Taken);

        var undone = (await Agent.DoAsync("undo_operation", new { requestId = toTaken.RequestId })).Data;
        Assert.Equal([taken], undone["restoredFiles"]!.Select(f => (string)f!));
        Assert.Null(undone["problems"]);
        Assert.Equal(before, await ReadAsync());
        Assert.Equal(ofFree, await File.ReadAllTextAsync(EditorFixture.FullPath(free)));
        // Unity cannot give the open scene its old file back, so the next save would write over the restored one.
        Assert.Equal(taken, await ScenePathAsync());
        Assert.Contains(taken, (string?)Assert.Single(undone["notes"]!));

        undone = (await Agent.DoAsync("undo_operation", new { requestId = toFree.RequestId })).Data;
        Assert.Null(undone["notes"]);
        Assert.False(File.Exists(EditorFixture.FullPath(free)));
        Assert.False(File.Exists(EditorFixture.FullPath(free) + ".meta"));
        Assert.Equal(before, await ReadAsync());
        await CheckNoModalWindowAsync();
        // What was not saved anywhere else is still open.
        Assert.Equal(["Main Camera", "Directional Light", "Mine", "Later"], await Agent.NamesAsync());

        async Task<string> ScenePathAsync() => (string)(await Agent.DoAsync("e2e_state")).Data["scenePath"]!;

        async Task<(string Own, string OwnMeta, string Taken, string TakenMeta)> ReadAsync()
        {
            return (await File.ReadAllTextAsync(EditorFixture.FullPath(own)), await File.ReadAllTextAsync(EditorFixture.FullPath(own) + ".meta"),
                await File.ReadAllTextAsync(EditorFixture.FullPath(taken)), await File.ReadAllTextAsync(EditorFixture.FullPath(taken) + ".meta"));
        }
    }

    [Fact]
    public async Task Changed_comment_is_compiled_and_the_answer_comes()
    {
        var script = EditorFixture.AssetPath("Comment.cs");
        EditorFixture.WriteAsset(script, "// one\npublic class Comment { }\n");
        Assert.True((bool)(await Agent.DoAsync("recompile")).Data["succeeded"]!);
        var domain = await DomainAsync();
        EditorFixture.WriteAsset(script, "// two\npublic class Comment { }\n");
        var watch = Stopwatch.StartNew();

        var answer = (await Agent.DoAsync("recompile")).Data;

        output.WriteLine($"{watch.ElapsedMilliseconds} ms, reloaded: {domain != await DomainAsync()}, {answer}");
        Assert.True((bool)answer["succeeded"]!);
        Assert.Null(answer["upToDate"]);
        Assert.Equal(0, (int)answer["errorCount"]!);
        Assert.True((bool?)(await Agent.DoAsync("recompile")).Data["upToDate"]);

        // What a command does after the reload that it waits for is its work too, and the history tells it.
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path = EditorFixture.AssetPath("Walk.unity") });
        var walker = EditorFixture.AssetPath("Walker.cs");
        EditorFixture.WriteAsset(walker, "public class Walker : UnityEngine.MonoBehaviour { }\n");
        domain = await DomainAsync();
        // Unity has not seen the file yet: the tool imports it itself.
        var attached = await Agent.DoAsync("attach_script", new { target = "/Main Camera", script = walker });
        Assert.NotEqual(domain, await DomainAsync());
        JToken? entry = null;
        for (var i = 0; i < 30 && entry?["changedObjects"] == null; i++)
        {
            // Unity tells what has changed some frames after the answer.
            await Task.Delay(100);
            entry = (await Agent.DoAsync("get_operation_history", new { tool = "attach_script", limit = 1 })).Data["operations"]![0]!;
        }

        Assert.Equal(attached.RequestId, (string?)entry!["requestId"]);
        Assert.Contains(entry["changedObjects"] ?? new JArray(), o => ((string)o["target"]!).Contains("Main Camera"));
    }

    [Fact]
    public async Task Build_is_announced_before_it_holds_the_editor()
    {
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path = EditorFixture.AssetPath("Build.unity") });
        var release = Path.Combine(EditorFixture.Root, "artifacts", "e2e-signal");
        File.Delete(release);

        var build = Agent.CallAsync("e2e_build", new { file = release });
        var states = new HashSet<string>();
        var watch = Stopwatch.StartNew();
        while (!build.IsCompleted && !states.Contains("Building") && watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            states.Add((string)(await Agent.DoAsync("get_editor_status")).Data["state"]!);
            await Task.Delay(50);
        }

        await File.WriteAllTextAsync(release, "");
        var answer = await build;
        File.Delete(release);

        output.WriteLine($"{string.Join(", ", states)}; {answer.Data}");
        Assert.False(answer.IsError, answer.Data.ToString());
        Assert.True((bool)answer.Data["reached"]!, "The build was not prepared.");
        Assert.Contains("Building", states);
        // No build was made, and the editor is free again.
        Assert.NotEqual("Succeeded", (string?)answer.Data["result"]);
        Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
    }

    // Unity asks in a modal window about an open scene whose file has changed, and answers nobody until it is closed.
    private async Task CheckNoModalWindowAsync()
    {
        await Task.Delay(2000);
        var status = (await Agent.DoAsync("get_editor_status")).Data;
        Assert.True((int)status["mainThreadLagMs"]! < 1000, status.ToString());
    }

    private async Task<string> DomainAsync()
    {
        return (string)(await Agent.DoAsync("e2e_state")).Data["domain"]!;
    }

    private async Task<int> UndoGroupAsync()
    {
        return (int)(await Agent.DoAsync("e2e_state")).Data["undoGroup"]!;
    }

    // Four commands and two more for the hero. Returns the request id of the first one.
    private async Task<string> BuildAsync()
    {
        var floor = await Agent.DoAsync("create_game_object", new { name = "Floor", primitive = "Plane" });
        var hero = await Agent.DoAsync("create_game_object", new { name = "Hero", primitive = "Capsule" });
        var target = (string)hero.Data["id"]!;
        var moved = await Agent.DoAsync("set_transform", new { target, position = new { x = 0, y = 2, z = 0 }, scale = new { x = 1, y = 1.5, z = 1 } });
        Assert.Equal(2, (float)moved.Data["transform"]!["localPosition"]!["y"]!);
        await Agent.DoAsync("add_component", new { target, type = "Rigidbody" });
        await Agent.DoAsync("add_component", new { target, type = "Reporter" });
        var changed = await Agent.DoAsync(
            "set_component_property", new { target, component = "Reporter", properties = new Dictionary<string, object> { ["health"] = 25 } });
        Assert.Equal(10, (int)changed.Data["changes"]!["health"]!["before"]!);
        Assert.Equal(25, (int)changed.Data["changes"]!["health"]!["after"]!);
        return floor.RequestId;
    }

    private async Task WorkInPlayModeAsync()
    {
        Assert.True((bool)(await Agent.DoAsync("e2e_state")).Data["runInBackground"]!);
        await Save("play", await Agent.DoAsync("get_scene_screenshot", new { view = "Game" }));

        // The hero falls to the floor, also while nobody looks at the window.
        var height = await HeightAsync();
        for (var i = 0; i < 20 && height > 1.9f; i++)
        {
            await Task.Delay(250);
            height = await HeightAsync();
        }

        Assert.True(height < 1.95f, $"The game stands still: the hero is at {height}.");

        var helper = await Agent.DoAsync("create_game_object", new { name = "Helper" });
        Assert.True((bool)helper.About!["playMode"]!);
        Assert.False((bool)helper.About["persistent"]!);
        await Agent.DoAsync("add_component", new { target = "/Helper", type = "Light" });
        await Agent.DoAsync("set_component_property", new
        {
            target = "/Helper",
            component = "Light",
            properties = new Dictionary<string, object> { ["m_Intensity"] = 3 }
        });
        var light = (await Agent.DoAsync("get_component_properties", new { target = "/Helper", component = "Light", path = "m_Intensity" })).Data;
        Assert.Equal(3, (int)light["value"]!);
        await Agent.DoAsync("remove_component", new { target = "/Helper", component = "Light" });
        var removed = await Agent.DoAsync("delete_game_object", new { target = "/Helper" });
        await Agent.DoAsync("undo_operation", new { requestId = removed.RequestId });
        Assert.Contains("Helper", await Agent.NamesAsync());
        await Agent.RefuseAsync("WRONG_EDITOR_STATE", "save_scene", new { path = EditorFixture.AssetPath("No.unity") });
        await Agent.RefuseAsync("WRONG_EDITOR_STATE", "recompile");
    }

    private async Task<float> HeightAsync()
    {
        return (float)(await Agent.DoAsync("get_game_object", new { target = "/Hero" })).Data["transform"]!["worldPosition"]!["y"]!;
    }

    private async Task CheckPicturesAsync()
    {
        var scene = await Save("scene", await Agent.DoAsync("get_scene_screenshot"));
        Assert.Equal(1024, Math.Max(scene.Width, scene.Height));
        var camera = await Save("camera", await Agent.DoAsync("get_scene_screenshot", new { view = "Camera", maxSize = 400 }));
        Assert.Equal(400, Math.Max(camera.Width, camera.Height));
        await Save("game", await Agent.DoAsync("get_scene_screenshot", new { view = "Game", maxSize = 600 }));
        var hero = await Save("object", await Agent.DoAsync(
            "get_scene_screenshot", new { view = "Object", target = "/Hero", yaw = 0, pitch = 10, maxSize = 300 }));
        Assert.Equal((300, 225), (hero.Width, hero.Height));
    }

    // Keeps the picture for people.
    private async Task<Picture> Save(string name, Answer answer)
    {
        var png = answer.Image;
        Assert.NotNull(png);
        var picture = new Picture(png);
        var path = Path.Combine(EditorFixture.Root, "artifacts", $"e2e-{name}.png");
        await File.WriteAllBytesAsync(path, png);
        output.WriteLine($"{path}: {answer.Data.ToString(Newtonsoft.Json.Formatting.None)}");
        Assert.Equal(((int)answer.Data["width"]!, (int)answer.Data["height"]!), (picture.Width, picture.Height));
        return picture;
    }

    // The painting of e2e_painting: whole, upright and not mirrored.
    private static void CheckPainting(Picture picture)
    {
        int left = picture.Width, top = picture.Height, right = -1, bottom = -1;
        for (var y = 0; y < picture.Height; y++)
        {
            for (var x = 0; x < picture.Width; x++)
            {
                if (ColorAt(x, y) != "other")
                {
                    (left, right) = (Math.Min(left, x), Math.Max(right, x));
                    (top, bottom) = (Math.Min(top, y), Math.Max(bottom, y));
                }
            }
        }

        Assert.True(right - left > picture.Width / 5 && bottom - top > picture.Height / 5, $"The painting is at {left}-{right}, {top}-{bottom}.");
        Assert.True(left > 0 && top > 0 && right < picture.Width - 1 && bottom < picture.Height - 1, "The painting is cut off.");
        Assert.Equal("red", Inside(0.5, 0.1));
        Assert.Equal("red", Inside(0.95, 0.4));
        Assert.Equal("blue", Inside(0.5, 0.9));
        Assert.Equal("blue", Inside(0.95, 0.6));
        Assert.Equal("green", Inside(0.05, 0.1));
        Assert.Equal("green", Inside(0.05, 0.9));

        string Inside(double x, double y) => ColorAt(left + (int)((right - left) * x), top + (int)((bottom - top) * y));

        string ColorAt(int x, int y) => picture[x, y] switch
        {
            ( > 180, < 80, < 80) => "red",
            ( < 80, > 180, < 80) => "green",
            ( < 80, < 80, > 180) => "blue",
            _ => "other"
        };
    }

    private async Task CheckForestsAsync()
    {
        // Without a terrain the trees stand at the height of the center.
        var flat = await PlantAsync(new { treeCount = 40, radius = 8, center = new { x = 100, y = 7, z = -50 } });
        Assert.Equal(40, flat.Count);
        Assert.All(flat, t => Assert.Equal(7, (float)t["y"]!, 0.001f));
        Assert.All(flat, t => Assert.InRange(DistanceTo(t, 100, -50), 0, 8.001));
        // Not all in one place.
        Assert.True(flat.Max(t => DistanceTo(t, 100, -50)) > 5);

        await Agent.DoAsync("e2e_terrain", new { corner = new { x = 70, y = 3, z = -80 } });
        var arguments = new { treeCount = 40, radius = 20, center = new { x = 100, y = 7, z = -50 }, seed = 5 };
        var hills = await PlantAsync(arguments);
        Assert.All(hills, t => Assert.Equal((float)t["ground"]!, (float)t["y"]!, 0.01f));
        Assert.True(hills.Max(t => (float)t["y"]!) - hills.Min(t => (float)t["y"]!) > 2, "The ground is not flat.");
        Assert.True(JToken.DeepEquals(new JArray(hills), new JArray(await PlantAsync(arguments))), "The same seed gives the same forest.");
        var another = await PlantAsync(new { arguments.treeCount, arguments.radius, arguments.center, seed = 6 });
        Assert.False(JToken.DeepEquals(new JArray(hills), new JArray(another)));

        // Trees beyond the terrain stay at the height of the center.
        var edge = await PlantAsync(new { treeCount = 60, radius = 20, center = new { x = 70, y = 7, z = -50 } });
        Assert.Contains(edge, t => (float)t["x"]! < 70);
        Assert.Contains(edge, t => (float)t["x"]! > 70);
        Assert.All(edge, t => Assert.Equal((float)t["x"]! < 70 ? 7 : (float)t["ground"]!, (float)t["y"]!, 0.01f));

        var error = await Agent.RefuseAsync("TOOL_FAILED", "e2e_cancelled_forest");
        Assert.Contains("cancelled, begun: True", (string?)error["message"]);
        Assert.DoesNotContain("Forest", await Agent.NamesAsync());
    }

    [Fact]
    public async Task Csharp_is_refused_while_its_level_is_off_and_returns_a_value_when_the_user_turns_it_on()
    {
        // The level is off by default. Only the test tool turns it on, as the user does in Preferences: no tool of the bridge can.
        await Agent.DoAsync("e2e_set_access", new { level = "CodeExecution", enabled = false });
        var refusal = await Agent.RefuseAsync("ACCESS_DENIED", "execute_csharp", new { code = "return 6 * 7;" });
        Assert.Contains("CodeExecution", (string?)refusal["message"]);
        Assert.Contains("Preferences > Playwarden > CodeExecution", (string?)refusal["hint"]);

        await Agent.DoAsync("e2e_set_access", new { level = "CodeExecution", enabled = true });
        try
        {
            var answer = (await Agent.DoAsync("execute_csharp", new { code = "return 6 * 7;" })).Data;
            Assert.Equal(42, (int)answer["result"]!);

            // An error in the code is reported with the line of the code, and nothing runs.
            var failed = await Agent.CallAsync("execute_csharp", new { code = "var x = 1;\nreturn x + y;" });
            Assert.True(failed.IsError);
            Assert.Equal("COMPILATION_FAILED", (string?)failed.Data["code"]);
            Assert.Equal(2, (int)failed.Details!["diagnostics"]![0]!["line"]!);
        }
        finally
        {
            await Agent.DoAsync("e2e_restore_access");
        }

        await Agent.RefuseAsync("ACCESS_DENIED", "execute_csharp", new { code = "return 1;" });
    }

    [Fact]
    public async Task Batch_of_ten_objects_uses_a_result_of_a_step_and_is_undone_by_one_call()
    {
        await Agent.DoAsync("e2e_new_scene");
        var steps = new List<object> { new { tool = "create_game_object", args = new { name = "BatchRoot" } } };
        steps.AddRange(Enumerable.Range(1, 9).Select(i => (object)new
        {
            tool = "create_game_object",
            args = new { name = $"Part{i}", parent = "$steps[0].id" }
        }));

        var batch = await Agent.DoAsync("execute_batch", new { steps });

        Assert.False((bool?)batch.Data["rolledBack"] ?? false);
        var answers = batch.Data["steps"]!.ToList();
        Assert.Equal(10, answers.Count);
        Assert.All(answers, s => Assert.True((bool)s["ok"]!, s.ToString()));
        // The parent was found through the reference.
        Assert.Equal("/BatchRoot/Part9", (string?)answers[9]["data"]!["path"]);
        Assert.Contains("BatchRoot", await Agent.NamesAsync());

        var undone = (await Agent.DoAsync("undo_operation", new { requestId = batch.RequestId })).Data;

        Assert.Single(undone["undone"]!);
        Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
    }

    [Fact]
    public async Task Checkpoint_brings_back_a_changed_file_and_removes_a_new_one()
    {
        var scene = EditorFixture.AssetPath("Checkpoint.unity");
        var kept = EditorFixture.AssetPath("Checkpoint/Kept.txt");
        var added = EditorFixture.AssetPath("Checkpoint/Added.txt");
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path = scene });
        EditorFixture.WriteAsset(kept, "before");
        Assert.True((bool)(await Agent.DoAsync("recompile")).Data["succeeded"]!);
        // Restoring needs the level Administrative, which is off by default.
        await Agent.DoAsync("e2e_set_access", new { level = "Administrative", enabled = true });
        try
        {
            var created = (await Agent.DoAsync("create_checkpoint", new { name = "E2E before the change" })).Data;
            var id = (string)created["checkpoint"]!["id"]!;
            Assert.Contains(id, (await Agent.DoAsync("list_checkpoints")).Data["checkpoints"]!.Select(c => (string)c["id"]!));
            EditorFixture.WriteAsset(kept, "after");
            EditorFixture.WriteAsset(added, "new");

            var restored = await Agent.DoAsync("restore_checkpoint", new { id });

            Assert.Equal("before", await File.ReadAllTextAsync(EditorFixture.FullPath(kept)));
            Assert.False(File.Exists(EditorFixture.FullPath(added)), restored.Data.ToString());
            // The scene that was open is open again.
            Assert.Equal(["Main Camera", "Directional Light"], await Agent.NamesAsync());
        }
        finally
        {
            await Agent.DoAsync("e2e_restore_access");
        }
    }

    [Fact]
    public async Task Terrain_is_made_and_shaped_and_an_undo_brings_the_flat_ground_back()
    {
        var path = EditorFixture.AssetPath("Island.asset");
        await Agent.DoAsync("e2e_new_scene");
        var created = await Agent.DoAsync("create_terrain", new { path, size = new { x = 200, y = 100, z = 200 }, heightmapResolution = 129 });
        var terrain = (string)created.Data["path"]!;
        var flat = await File.ReadAllBytesAsync(EditorFixture.FullPath(path));

        var sculpted = await Agent.DoAsync("sculpt_terrain", new
        {
            terrain,
            seed = 1,
            operations = new[] { new { kind = "Mountain", center = new { x = 100, z = 100 }, radius = 60, height = 40 } }
        });

        Assert.InRange(await TopAsync(), 30, 50);
        Assert.NotEqual(flat, await File.ReadAllBytesAsync(EditorFixture.FullPath(path)));

        var undone = (await Agent.DoAsync("undo_operation", new { requestId = sculpted.RequestId })).Data;

        Assert.Equal([path], undone["restoredFiles"]!.Select(f => (string)f!));
        Assert.Equal(0, await TopAsync(), 0.1);
        Assert.Equal(flat, await File.ReadAllBytesAsync(EditorFixture.FullPath(path)));
        await Agent.DoAsync("undo_operation", new { requestId = created.RequestId });
        Assert.False(File.Exists(EditorFixture.FullPath(path)));

        async Task<double> TopAsync()
        {
            return (double)(await Agent.DoAsync("analyze_terrain", new { terrain })).Data["maxHeight"]!;
        }
    }

    private static double DistanceTo(JToken tree, double x, double z)
    {
        return Math.Sqrt(Math.Pow((double)tree["x"]! - x, 2) + Math.Pow((double)tree["z"]! - z, 2));
    }

    // Plants a forest, looks at its trees and removes it.
    private async Task<List<JToken>> PlantAsync(object arguments)
    {
        var forest = await Agent.DoAsync("generate_forest", arguments);
        var trees = (await Agent.DoAsync("e2e_trees", new { target = (string)forest.Data["id"]! })).Data["trees"]!.ToList();
        await Agent.DoAsync("undo_operation", new { requestId = forest.RequestId });
        return trees;
    }

    private static async Task WaitUntilConnectedAsync(AgentSession agent)
    {
        for (var i = 0; i < 40; i++)
        {
            if ((string?)(await agent.DoAsync("get_editor_status")).Data["state"] == "Ready")
            {
                return;
            }

            await Task.Delay(250);
        }

        Assert.Fail("The second session is not connected.");
    }
}
