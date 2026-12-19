using System.Diagnostics;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace UnityAiBridge.E2E;

/// <summary>
/// The build tools with the real build system of Unity. The build settings of the test project are as before when the tests end, and so is the folder Builds.
/// The platform must be Windows, the only one of which a build is made here; other platforms are only refused.
/// </summary>
[Collection(EditorCollection.Name)]
public sealed class BuildTests(EditorFixture editor, ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly string BuildsPath = Path.Combine(EditorFixture.Project, "Builds");
    private static readonly string TestBuilds = Path.Combine(BuildsPath, "E2E");

    private AgentSession Agent => editor.Session;

    public async Task InitializeAsync()
    {
        // A test that has failed half-way must not break the next one.
        await Agent.DoAsync("e2e_restore_access");
        await Agent.DoAsync("exit_play_mode");
        await Agent.DoAsync("e2e_fail_next_build", new { message = "" });
        await Agent.DoAsync("e2e_set_access", new { level = "BuildExecution", enabled = true });
        await Agent.DoAsync("e2e_set_access", new { level = "ProjectSettingsWrite", enabled = true });
        DeleteBuilds();
    }

    public async Task DisposeAsync()
    {
        await Agent.DoAsync("e2e_fail_next_build", new { message = "" });
        await Agent.DoAsync("e2e_restore_access");
        DeleteBuilds();
    }

    [Fact]
    public async Task Build_settings_are_read_and_the_list_of_scenes_is_changed_and_undone()
    {
        var before = (await Agent.DoAsync("get_build_settings")).Data;
        Assert.False(string.IsNullOrEmpty((string?)before["activeTarget"]));
        Assert.Contains(before["targets"]!, t => (bool)t["installed"]! && (bool)t["active"]!);
        Assert.Equal("Builds", (string?)before["buildFolder"]);
        await SaveSceneAsync("Build1.unity");
        var scene = EditorFixture.AssetPath("Build1.unity");

        await Agent.RefuseAsync("INVALID_ARGUMENTS", "set_build_scenes", new { scenes = Array.Empty<string>() });
        await Agent.RefuseAsync("OBJECT_NOT_FOUND", "set_build_scenes", new { scenes = new[] { EditorFixture.AssetPath("Nothing.unity") } });
        var changed = await Agent.DoAsync("set_build_scenes", new { scenes = new[] { scene } });
        try
        {
            Assert.Equal([scene], changed.Data["after"]!.Select(s => (string?)s["path"]));
            var now = (await Agent.DoAsync("get_build_settings")).Data;
            Assert.Equal([scene], now["scenes"]!.Select(s => (string?)s["path"]));
            Assert.True((bool)now["scenes"]![0]!["exists"]!);
        }
        finally
        {
            await Agent.DoAsync("undo_operation", new { requestId = changed.RequestId });
        }

        var after = (await Agent.DoAsync("get_build_settings")).Data;
        Assert.Equal(before["scenes"]!.Select(s => (string?)s["path"]), after["scenes"]!.Select(s => (string?)s["path"]));
    }

    [Fact]
    public async Task A_build_is_refused_before_it_begins_when_the_state_the_platform_or_the_path_is_wrong()
    {
        var settings = (await Agent.DoAsync("get_build_settings")).Data;
        var active = (string)settings["activeTarget"]!;

        var outside = await Agent.RefuseAsync("INVALID_ARGUMENTS", "build_player", new { outputPath = "../Outside/Game.exe" });
        Assert.Contains("Builds", (string?)outside["message"]);
        await Agent.RefuseAsync("INVALID_ARGUMENTS", "build_player", new { outputPath = "Assets/Game.exe" });
        var same = await Agent.DoAsync("switch_build_target", new { target = active });
        Assert.Contains("active platform already", (string?)same.Data["note"]);

        var missing = settings["targets"]!.FirstOrDefault(t => !(bool)t["installed"]!);
        if (missing != null)
        {
            await Agent.RefuseAsync("BUILD_TARGET_NOT_INSTALLED", "build_player", new { target = (string?)missing["name"] });
            await Agent.RefuseAsync("BUILD_TARGET_NOT_INSTALLED", "switch_build_target", new { target = (string?)missing["name"] });
        }

        var other = settings["targets"]!.FirstOrDefault(t => (bool)t["installed"]! && !(bool)t["active"]!);
        if (other != null)
        {
            var refusal = await Agent.RefuseAsync("BUILD_TARGET_NOT_ACTIVE", "build_player", new { target = (string?)other["name"] });
            Assert.Contains("switch_build_target", (string?)refusal["hint"]);
        }

        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("create_game_object", new { name = "Unsaved" });
        var dirty = await Agent.RefuseAsync("SCENE_DIRTY", "build_player");
        Assert.Contains("save_scene", (string?)dirty["hint"]);
        if (other != null)
        {
            await Agent.RefuseAsync("SCENE_DIRTY", "switch_build_target", new { target = (string?)other["name"] });
        }

        await Agent.DoAsync("e2e_new_scene");

        Assert.False(Directory.Exists(TestBuilds));
        Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
    }

    [Fact]
    public async Task A_build_that_fails_returns_the_messages_and_the_report_has_them()
    {
        if (!await IsWindowsAsync())
        {
            return;
        }

        await SaveSceneAsync("Build2.unity");
        var scene = EditorFixture.AssetPath("Build2.unity");
        var set = await Agent.DoAsync("set_build_scenes", new { scenes = new[] { scene } });
        try
        {
            await Agent.DoAsync("e2e_fail_next_build", new { message = "stopped by the end-to-end tests" });

            var failure = await Agent.RefuseAsync("TOOL_FAILED", "build_player", new { outputPath = "Builds/E2E/Fail/Game.exe" });

            output.WriteLine((string?)failure["message"]);
            Assert.Contains("The build of StandaloneWindows64", (string?)failure["message"]);
            var report = (await Agent.DoAsync("get_build_report")).Data;
            Assert.NotEqual("Succeeded", (string?)report["result"]);
            Assert.NotEmpty(report["errors"]!);
            Assert.False(File.Exists(Path.Combine(TestBuilds, "Fail", "Game.exe")));
            Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);
        }
        finally
        {
            await Agent.DoAsync("e2e_fail_next_build", new { message = "" });
            await Agent.DoAsync("undo_operation", new { requestId = set.RequestId });
        }
    }

    [Fact]
    public async Task A_windows_build_makes_the_player_and_the_editor_says_it_is_building()
    {
        if (!await IsWindowsAsync())
        {
            return;
        }

        await SaveSceneAsync("Build3.unity");
        var scene = EditorFixture.AssetPath("Build3.unity");
        var set = await Agent.DoAsync("set_build_scenes", new { scenes = new[] { scene } });
        try
        {
            var build = Agent.CallAsync("build_player", new { outputPath = "Builds/E2E/Win/Game.exe" });
            var states = new HashSet<string>();
            var watch = Stopwatch.StartNew();
            while (!build.IsCompleted && watch.Elapsed < TimeSpan.FromMinutes(10))
            {
                // The editor answers a state while it builds, and nothing else.
                var state = await Agent.CallAsync("get_editor_status");
                if (!state.IsError)
                {
                    states.Add((string)state.Data["state"]!);
                }

                await Task.Delay(200);
            }

            var answer = await build;

            output.WriteLine($"{string.Join(", ", states)}; {answer.Data}");
            Assert.False(answer.IsError, answer.Data.ToString());
            Assert.Equal("Succeeded", (string?)answer.Data["result"]);
            Assert.Contains("Building", states);
            Assert.Equal("Builds/E2E/Win/Game.exe", (string?)answer.Data["outputPath"]);
            Assert.True(File.Exists(Path.Combine(TestBuilds, "Win", "Game.exe")), "The player was not made.");
            Assert.True(Directory.Exists(Path.Combine(TestBuilds, "Win", "Game_Data")));
            Assert.True((long)answer.Data["sizeBytes"]! > 1_000_000);
            Assert.NotEmpty(answer.Data["largestFiles"]!);
            Assert.Equal("Ready", (string?)(await Agent.DoAsync("get_editor_status")).Data["state"]);

            var report = (await Agent.DoAsync("get_build_report", new { requestId = answer.RequestId })).Data;
            Assert.Equal("Succeeded", (string?)report["result"]);
            Assert.Equal((long)answer.Data["sizeBytes"]!, (long)report["sizeBytes"]!);

            // Its own folder: another build goes there again, and a file of the user's in it stops the build.
            await File.WriteAllTextAsync(Path.Combine(TestBuilds, "Win", "notes.txt"), "the user's");
            var refusal = await Agent.RefuseAsync("INVALID_ARGUMENTS", "build_player", new { outputPath = "Builds/E2E/Win/Game.exe" });
            Assert.Contains("notes.txt", (string?)refusal["message"]);
            Assert.Equal("the user's", await File.ReadAllTextAsync(Path.Combine(TestBuilds, "Win", "notes.txt")));
        }
        finally
        {
            await Agent.DoAsync("undo_operation", new { requestId = set.RequestId });
        }
    }

    private async Task<bool> IsWindowsAsync()
    {
        var active = (string?)(await Agent.DoAsync("get_build_settings")).Data["activeTarget"];
        output.WriteLine("Active platform: " + active);
        return active == "StandaloneWindows64";
    }

    private async Task SaveSceneAsync(string name)
    {
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("save_scene", new { path = EditorFixture.AssetPath(name) });
    }

    private static void DeleteBuilds()
    {
        if (Directory.Exists(TestBuilds))
        {
            Directory.Delete(TestBuilds, true);
        }

        if (Directory.Exists(BuildsPath) && !Directory.EnumerateFileSystemEntries(BuildsPath).Any())
        {
            Directory.Delete(BuildsPath);
        }
    }
}
