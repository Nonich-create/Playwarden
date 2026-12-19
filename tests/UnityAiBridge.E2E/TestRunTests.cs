using System.Diagnostics;
using Newtonsoft.Json.Linq;
using Xunit.Abstractions;

namespace UnityAiBridge.E2E;

/// <summary>The tests of the project in the real test runner of Unity: a run in Play Mode reloads the scripts and closes the scene of the user.</summary>
[Collection(EditorCollection.Name)]
public sealed class TestRunTests(EditorFixture editor, ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly string ScenePath = EditorFixture.AssetPath("Tested.unity");

    private AgentSession Agent => editor.Session;

    public async Task InitializeAsync()
    {
        await Agent.DoAsync("exit_play_mode");
        EditorFixture.WriteAsset(EditorFixture.AssetPath("PlayTests/E2E.PlayTests.asmdef"), """
            {
              "name": "E2E.PlayTests",
              "references": ["UnityEngine.TestRunner", "UnityEditor.TestRunner"],
              "overrideReferences": true,
              "precompiledReferences": ["nunit.framework.dll"],
              "autoReferenced": false,
              "defineConstraints": ["UNITY_INCLUDE_TESTS"]
            }
            """);
        EditorFixture.WriteAsset(EditorFixture.AssetPath("PlayTests/GameSamples.cs"), """
            using System.Collections;
            using NUnit.Framework;
            using UnityEngine;
            using UnityEngine.TestTools;

            public class GameSamples
            {
                [UnityTest]
                public IEnumerator Frames_pass()
                {
                    var frame = Time.frameCount;
                    yield return null;
                    yield return null;
                    Assert.That(Time.frameCount, Is.GreaterThan(frame));
                }

                [Test]
                public void Health_is_wrong()
                {
                    Assert.AreEqual(100, 90, "health");
                }

                [Test, Category("Smoke")]
                public void Game_runs()
                {
                    Assert.That(Application.isPlaying, Is.True);
                }

                [UnityTest, Explicit]
                public IEnumerator Never_ends()
                {
                    while (true)
                    {
                        yield return null;
                    }
                }
            }
            """);
        EditorFixture.WriteAsset(EditorFixture.AssetPath("EditTests/E2E.EditTests.asmdef"), """
            {
              "name": "E2E.EditTests",
              "references": ["UnityEngine.TestRunner", "UnityEditor.TestRunner"],
              "includePlatforms": ["Editor"],
              "overrideReferences": true,
              "precompiledReferences": ["nunit.framework.dll"],
              "autoReferenced": false,
              "defineConstraints": ["UNITY_INCLUDE_TESTS"]
            }
            """);
        EditorFixture.WriteAsset(EditorFixture.AssetPath("EditTests/EditorSamples.cs"), """
            using System.Collections;
            using NUnit.Framework;
            using UnityEngine;
            using UnityEngine.TestTools;

            public class EditorSamples
            {
                [Test]
                public void Adds()
                {
                    Assert.That(1 + 1, Is.EqualTo(2));
                }

                [Test, Category("Broken")]
                public void Adds_wrong()
                {
                    Assert.That(1 + 1, Is.EqualTo(3));
                }

                [Test, Ignore("Not ready")]
                public void Waits_for_its_feature()
                {
                }

                [UnityTest, Category("Reload")]
                public IEnumerator Reloads_the_scripts()
                {
                    yield return new EnterPlayMode();
                    Assert.That(Application.isPlaying, Is.True);
                    yield return new ExitPlayMode();
                }
            }
            """);
        Assert.Equal(0, (int)(await Agent.DoAsync("recompile")).Data["errorCount"]!);
        await Agent.DoAsync("e2e_new_scene");
        await Agent.DoAsync("create_game_object", new { name = "Keep" });
        await Agent.DoAsync("save_scene", new { path = ScenePath });
    }

    public async Task DisposeAsync()
    {
        await Agent.DoAsync("exit_play_mode");
        File.Delete(EditorFixture.FullPath(EditorFixture.AssetPath("PlayTests/Broken.cs")));
        File.Delete(EditorFixture.FullPath(EditorFixture.AssetPath("PlayTests/Broken.cs.meta")));
        // The next test may start a game, which needs scripts that compile.
        await Agent.DoAsync("recompile");
    }

    [Fact]
    public async Task Tests_of_the_game_give_their_results_over_a_reload_and_the_scene_comes_back()
    {
        var before = (await Agent.DoAsync("e2e_state")).Data;

        var result = (await Agent.DoAsync("run_tests", new { platform = "PlayMode", assemblies = new[] { "E2E.PlayTests" } })).Data;

        Assert.Equal([2, 1, 1], Counts(result));
        var failure = Assert.Single(result["failures"]!);
        Assert.Equal("GameSamples.Health_is_wrong", (string?)failure["name"]);
        Assert.Contains("Expected: 100", (string?)failure["message"]);
        Assert.Contains("GameSamples.cs", (string?)failure["stackTrace"]);
        Assert.Null(result["passedTests"]);
        var after = (await Agent.DoAsync("e2e_state")).Data;
        Assert.NotEqual((string?)before["domain"], (string?)after["domain"]);
        Assert.Equal((bool)before["runInBackground"]!, (bool)after["runInBackground"]!);
        await CheckSceneAsync();

        // The same again, with fewer tests: nothing of the first run is left in the second.
        result = (await Agent.DoAsync("run_tests", new { platform = "PlayMode", categories = new[] { "Smoke" }, includePassed = true })).Data;
        Assert.Equal([1, 0, 0], Counts(result));
        Assert.Equal("GameSamples.Game_runs", (string?)Assert.Single(result["passedTests"]!));
        await CheckSceneAsync();
    }

    [Fact]
    public async Task Tests_of_the_editor_may_start_the_game_themselves()
    {
        var tests = (await Agent.DoAsync("list_tests", new { platform = "EditMode", query = "E2E.EditTests" })).Data;
        Assert.Equal(4, (int)tests["total"]!);
        Assert.Equal("Ignored", (string?)tests["tests"]!.Single(t => (string?)t["name"] == "EditorSamples.Waits_for_its_feature")["state"]);

        var result = (await Agent.DoAsync("run_tests", new { platform = "EditMode", names = new[] { "EditorSamples" } })).Data;

        Assert.Equal([2, 1, 1], Counts(result));
        Assert.Equal("EditorSamples.Adds_wrong", (string?)Assert.Single(result["failures"]!)["name"]);
        await CheckSceneAsync();
        result = (await Agent.DoAsync("run_tests", new { platform = "EditMode", names = new[] { "EditorSamples" }, categories = new[] { "Broken" } })).Data;
        Assert.Equal([0, 1, 0], Counts(result));
    }

    [Fact]
    public async Task Unsaved_work_and_wrong_filters_and_broken_scripts_stop_a_run_before_it_begins()
    {
        await Agent.DoAsync("create_game_object", new { name = "Unsaved" });
        var error = await Agent.RefuseAsync("SCENE_DIRTY", "run_tests", new { platform = "PlayMode", categories = new[] { "Smoke" } });
        Assert.Contains(ScenePath, (string?)error["message"]);
        Assert.Contains("Unsaved", await Agent.NamesAsync());
        Assert.True((bool)(await Agent.DoAsync("e2e_state")).Data["sceneDirty"]!);
        await Agent.DoAsync("save_scene");

        error = await Agent.RefuseAsync("INVALID_ARGUMENTS", "run_tests", new { platform = "PlayMode", names = new[] { "GameSamples.Game_run" } });
        Assert.Contains("GameSamples.Game_runs", (string?)error["hint"]);

        EditorFixture.WriteAsset(EditorFixture.AssetPath("PlayTests/Broken.cs"), "public class Broken { int x = \"\"; }\n");
        Assert.Equal(1, (int)(await Agent.DoAsync("recompile")).Data["errorCount"]!);
        error = await Agent.RefuseAsync("WRONG_EDITOR_STATE", "run_tests", new { platform = "PlayMode", categories = new[] { "Smoke" } });
        Assert.Contains("do not compile", (string?)error["message"]);
    }

    [Fact]
    public async Task Cancelled_run_leaves_the_scene_and_the_way_for_the_next_run()
    {
        var (run, requestId) = await StartEndlessAsync();
        var error = await Agent.RefuseAsync("TESTS_ALREADY_RUNNING", "run_tests", new { platform = "PlayMode" });
        Assert.Contains(requestId, (string?)error["message"]);

        await Agent.DoAsync("cancel_operation", new { requestId });

        var answer = await run;
        Assert.True(answer.IsError, answer.Data.ToString());
        Assert.Equal("CANCELLED", (string?)answer.Data["code"]);
        await RunSmokeAsync();
        await CheckSceneAsync();
    }

    [Fact]
    public async Task Game_that_is_stopped_in_the_middle_of_a_run_ends_it()
    {
        var (run, _) = await StartEndlessAsync();

        await Agent.DoAsync("exit_play_mode");

        var answer = await run;
        Assert.True(answer.IsError, answer.Data.ToString());
        Assert.Equal("TOOL_FAILED", (string?)answer.Data["code"]);
        Assert.Contains("Play Mode was stopped", (string?)answer.Data["message"]);
        await RunSmokeAsync();
        await CheckSceneAsync();
    }

    // The runner waits for a game that does not come for ever.
    [Fact]
    public async Task Run_of_the_user_whose_game_is_stopped_before_the_first_test_does_not_block_the_project()
    {
        await Agent.DoAsync("e2e_refuse_next_play");
        await Agent.DoAsync("e2e_user_tests", new { assembly = "E2E.PlayTests" });
        var error = await Agent.RefuseAsync("TESTS_ALREADY_RUNNING", "run_tests", new { platform = "PlayMode" });
        Assert.Contains("not by run_tests", (string?)error["message"]);

        await RunSmokeAsync();
        await CheckSceneAsync();
    }

    private static int[] Counts(JObject result)
    {
        return [(int)result["passed"]!, (int)result["failed"]!, (int)result["skipped"]!];
    }

    private async Task CheckSceneAsync()
    {
        var state = (await Agent.DoAsync("e2e_state")).Data;
        Assert.Equal(ScenePath, (string?)state["scenePath"]);
        Assert.False((bool)state["sceneDirty"]!);
        Assert.Contains("Keep", await Agent.NamesAsync());
        Assert.Empty(Directory.GetFiles(EditorFixture.FullPath("Assets"), "InitTestScene*"));
    }

    // A run whose only test goes on until somebody stops it. Returns when the test runs.
    private async Task<(Task<Answer> Run, string RequestId)> StartEndlessAsync()
    {
        var run = Agent.CallAsync("run_tests", new { platform = "PlayMode", names = new[] { "GameSamples.Never_ends" } });
        await UntilAsync(async () =>
        {
            Assert.False(run.IsCompleted, "The run has ended by itself.");
            // Refused while the scripts are reloaded.
            var state = await Agent.CallAsync("e2e_state");
            return !state.IsError && (bool)state.Data["isPlaying"]!;
        }, "The tests do not start the game.");
        var status = (await Agent.DoAsync("get_editor_status")).Data;
        return (run, (string)Assert.Single(status["unfinishedCommands"]!)["requestId"]!);
    }

    // The editor may still be cleaning up after the run before.
    private async Task RunSmokeAsync()
    {
        await UntilAsync(async () =>
        {
            var answer = await Agent.CallAsync("run_tests", new { platform = "PlayMode", categories = new[] { "Smoke" } });
            if (!answer.IsError)
            {
                Assert.Equal([1, 0, 0], Counts(answer.Data));
                return true;
            }

            Assert.Contains((string?)answer.Data["code"], (string?[])["TESTS_ALREADY_RUNNING", "WRONG_EDITOR_STATE"]);
            return false;
        }, "The next run is not accepted.");
    }

    private async Task UntilAsync(Func<Task<bool>> condition, string otherwise)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), otherwise);
            await Task.Delay(100);
        }

        output.WriteLine($"{watch.ElapsedMilliseconds} ms until: not \"{otherwise}\"");
    }
}
