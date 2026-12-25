using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The tools of the build through the real dispatcher. A build of a real game takes minutes and fills the disk, so Unity's build system is played by
    /// a client of the test, with a project folder of its own for the output; the real one is checked by a build that cannot start, by a real build
    /// of an empty scene, and by the end-to-end tests (BuildTests). Every test puts the build settings back as they were.
    /// </summary>
    [Category("Slow")]
    public class BuildToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.build";
        private const string SettingsFile = "ProjectSettings/EditorBuildSettings.asset";
        private const string Folder = "Assets/AiBridgeBuildTests";
        private const string FakeScene = "Assets/Fake/Main.unity";

        private DispatcherHarness _bridge;
        private FakeBuild _build;
        private byte[] _settings;
        private EditorBuildSettingsScene[] _scenes;
        private Func<bool> _isBusy;
        private Func<bool> _hasErrors;
        private string _root;
        private bool _busy;
        private int _number;
        private readonly string _run = Guid.NewGuid().ToString("N").Substring(0, 8);

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            _settings = File.ReadAllBytes(Full(SettingsFile));
            _scenes = EditorBuildSettings.scenes;
            _isBusy = ScriptTools.IsBusy;
            _hasErrors = ScriptTools.HasErrors;
            _busy = false;
            ScriptTools.IsBusy = () => _busy;
            ScriptTools.HasErrors = () => false;
            _build = new FakeBuild();
            BuildClients.Current = _build;
            BuildClients.Settle = TimeSpan.Zero;
            BuildClients.Quiet = TimeSpan.Zero;
            BuildClients.Grace = TimeSpan.Zero;
            ProjectActivity.Override = () => null;
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(BuildTools)), ProjectRoot());
            _bridge.Policy.SetLevel(AccessLevel.BuildExecution, true);
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            BuildClients.Reset();
            ScriptTools.IsBusy = _isBusy;
            ScriptTools.HasErrors = _hasErrors;
            EditorBuildSettings.scenes = _scenes;
            if (!File.ReadAllBytes(Full(SettingsFile)).SequenceEqual(_settings))
            {
                File.WriteAllBytes(Full(SettingsFile), _settings);
                SettingsMemory.Reload(ProjectRoot(), new[] { SettingsFile });
            }

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            var reports = Full("Library/UnityAiBridge/Builds");
            if (Directory.Exists(reports))
            {
                foreach (var report in Directory.GetFiles(reports, _run + "*.json"))
                {
                    File.Delete(report);
                }
            }

            if (_root != null && Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }

            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_and_say_what_a_build_that_has_begun_cannot_do()
        {
            var tools = Candidates(typeof(BuildTools)).Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "get_build_settings", "set_build_scenes", "switch_build_target", "build_player", "get_build_report" }));
            Assert.That(tools["get_build_settings"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["get_build_report"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["set_build_scenes"].Access, Is.EqualTo(AccessLevel.BuildExecution));
            Assert.That(tools["set_build_scenes"].Description, Does.Contain("level of the project settings"));
            foreach (var name in new[] { "switch_build_target", "build_player" })
            {
                Assert.That(tools[name].Access, Is.EqualTo(AccessLevel.BuildExecution), name);
                Assert.That(tools[name].Modes, Is.EqualTo(ToolModes.Edit), name);
                Assert.That(tools[name].UsesUndo, Is.False, name);
                Assert.That(tools[name].AllowInBatch, Is.False, name);
            }

            var build = tools["build_player"].Description;
            Assert.That(build, Does.Contain("cannot be stopped by cancel_operation or by Emergency Stop").And.Contain("Builds").And.Contain("never overwritten or deleted"));
            Assert.That(tools["switch_build_target"].Description, Does.Contain("tens of minutes").And.Contain("tell the user"));
        }

        // ----- get_build_settings, set_build_scenes -----

        [Test]
        public void Settings_show_the_platforms_the_scenes_and_where_a_build_goes()
        {
            UseTempProject();

            Ok("get_build_settings", new { }, out var data);

            Assert.That((string)data["activeTarget"], Is.EqualTo("StandaloneWindows64"));
            Assert.That(data["targets"].Single(t => (string)t["name"] == "StandaloneWindows64")["installed"].Value<bool>(), Is.True);
            Assert.That(data["targets"].Single(t => (string)t["name"] == "StandaloneWindows64")["active"].Value<bool>(), Is.True);
            Assert.That(data["targets"].Single(t => (string)t["name"] == "WebGL")["active"].Value<bool>(), Is.False);
            Assert.That(data["targets"].Single(t => (string)t["name"] == "StandaloneOSX")["installed"].Value<bool>(), Is.False);
            Assert.That(data["scenes"].Single()["path"].Value<string>(), Is.EqualTo(FakeScene));
            Assert.That(data["scenes"].Single()["exists"].Value<bool>(), Is.True);
            Assert.That((string)data["defaultOutputPath"], Is.EqualTo("Builds/StandaloneWindows64/MyGame.exe"));
            Assert.That(data["profile"], Is.Null);

            _build.Profile = ("Release", "Assets/Settings/Build Profiles/Release.asset");
            Ok("get_build_settings", new { }, out var withProfile);

            Assert.That((string)withProfile["profile"]["name"], Is.EqualTo("Release"));
            Assert.That((string)withProfile["note"], Does.Contain("Release"));
        }

        [Test]
        public void Scenes_are_replaced_in_the_file_and_in_the_editor_and_undo_brings_them_back()
        {
            var (a, b) = MakeScenes();
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(a, true) };

            var id = Ok("set_build_scenes", new { scenes = new[] { b, a }, disabled = new[] { a } }, out var data);

            Assert.That(data["before"].Select(s => (string)s["path"]), Is.EqualTo(new[] { a }));
            Assert.That(data["after"].Select(s => (string)s["path"]), Is.EqualTo(new[] { b, a }));
            Assert.That(data["after"].Select(s => s["enabled"].Value<bool>()), Is.EqualTo(new[] { true, false }));
            Assert.That(EditorBuildSettings.scenes.Select(s => s.path), Is.EqualTo(new[] { b, a }));
            Assert.That(File.ReadAllText(Full(SettingsFile)), Does.Contain(b), "The file is written, not only the memory.");

            Revert(id);

            // The list that the editor had was not yet in the file when the call came: it is saved before the copy, so the undo keeps it.
            Assert.That(File.ReadAllText(Full(SettingsFile)), Does.Contain(a).And.Not.Contain(b));
            Assert.That(EditorBuildSettings.scenes.Select(s => s.path), Is.EqualTo(new[] { a }), "The editor holds what the file holds.");
            Assert.That(EditorBuildSettings.scenes.Single().enabled, Is.True);
        }

        [Test]
        public void A_list_that_is_wrong_is_refused_and_changes_nothing()
        {
            var (a, b) = MakeScenes();
            File.WriteAllText(Full(Folder + "/Note.txt"), "text");
            AssetDatabase.ImportAsset(Folder + "/Note.txt");
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(a, true) };
            var file = File.ReadAllBytes(Full(SettingsFile));

            Fails("set_build_scenes", new { scenes = new string[0] }, ToolErrorCodes.InvalidArguments, "'scenes' is empty");
            Fails("set_build_scenes", new { scenes = new[] { Folder + "/Nope.unity" } }, ToolErrorCodes.ObjectNotFound, "Nope.unity");
            Fails("set_build_scenes", new { scenes = new[] { Folder + "/Note.txt" } }, ToolErrorCodes.InvalidArguments, "is not a scene");
            Fails("set_build_scenes", new { scenes = new[] { a, b, a } }, ToolErrorCodes.InvalidArguments, "twice");
            Fails("set_build_scenes", new { scenes = new[] { a }, disabled = new[] { b } }, ToolErrorCodes.InvalidArguments, "not in 'scenes'");
            Fails("set_build_scenes", new { scenes = new[] { a, b }, disabled = new[] { a, b } }, ToolErrorCodes.InvalidArguments, "no scene");
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, false);
            Fails("set_build_scenes", new { scenes = new[] { b } }, ToolErrorCodes.AccessDenied, "ProjectSettingsWrite");

            Assert.That(File.ReadAllBytes(Full(SettingsFile)), Is.EqualTo(file));
            Assert.That(EditorBuildSettings.scenes.Select(s => s.path), Is.EqualTo(new[] { a }));
        }

        // ----- build_player: what is refused before anything is built -----

        [Test]
        public void A_platform_that_is_not_installed_or_not_active_is_refused_and_a_name_that_is_wrong_too()
        {
            UseTempProject();

            var missing = Fails("build_player", new { target = "macos" }, ToolErrorCodes.BuildTargetNotInstalled, "StandaloneOSX");
            var inactive = Fails("build_player", new { target = "WebGL" }, ToolErrorCodes.BuildTargetNotActive, "StandaloneWindows64");
            Fails("build_player", new { target = "playstation" }, ToolErrorCodes.InvalidArguments, "not a platform");
            Fails("switch_build_target", new { target = "macos" }, ToolErrorCodes.BuildTargetNotInstalled, "not installed");

            Assert.That(missing.Hint, Does.Contain("Unity Hub").And.Contain("StandaloneWindows64"));
            Assert.That(inactive.Hint, Does.Contain("switch_build_target").And.Contain("tell the user"));
            AssertNothingBuilt();
        }

        [Test]
        public void A_path_outside_Builds_is_refused()
        {
            UseTempProject();
            var outside = Path.Combine(Path.GetTempPath(), "uab-outside", "Game.exe");
            var cases = new (string Path, string Text)[]
            {
                ("../Outside/Game.exe", "not inside Builds"),
                (outside, "not inside Builds"),
                ("Assets/Game.exe", "not inside Builds"),
                ("Builds", "not inside Builds"),
                ("Builds/../Assets/Game.exe", "not inside Builds"),
                ("Builds/Game.exe", "straight into Builds"),
                ("Builds/Windows/Game.txt", "must end with .exe"),
                ("Builds/Windows/", "not a name")
            };

            foreach (var (path, text) in cases)
            {
                Fails("build_player", new { outputPath = path }, ToolErrorCodes.InvalidArguments, text);
            }

            AssertNothingBuilt();
            Assert.That(Directory.Exists(Path.GetDirectoryName(outside)), Is.False);
        }

        [Test]
        public void Unsaved_scenes_compile_errors_tests_and_a_busy_editor_are_refused()
        {
            UseTempProject();
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.MarkSceneDirty(scene);
            var dirty = Fails("build_player", new { }, ToolErrorCodes.SceneDirty, "unsaved changes");
            Assert.That(dirty.Hint, Does.Contain("save_scene"));
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            ScriptTools.HasErrors = () => true;
            Fails("build_player", new { }, ToolErrorCodes.WrongEditorState, "scripts do not compile");
            ScriptTools.HasErrors = () => false;

            _busy = true;
            Fails("build_player", new { }, ToolErrorCodes.WrongEditorState, "compiling scripts or importing");
            _busy = false;

            ProjectActivity.Override = () => "tests are running, started by request t1";
            Fails("build_player", new { }, ToolErrorCodes.WrongEditorState, "tests are running");
            Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.WrongEditorState, "tests are running");
            ProjectActivity.Override = () => "the game is being built";
            Fails("build_player", new { }, ToolErrorCodes.WrongEditorState, "being built");

            AssertNothingBuilt();
        }

        [Test]
        public void A_build_without_a_scene_or_with_a_scene_that_has_no_file_is_refused()
        {
            UseTempProject();

            EditorBuildSettings.scenes = new EditorBuildSettingsScene[0];
            var none = Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "no scenes");
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(FakeScene, false) };
            Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "No scene is switched on");
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene("Assets/Fake/Gone.unity", true) };
            Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "Gone.unity");

            Assert.That(none.Hint, Does.Contain("set_build_scenes"));
            AssertNothingBuilt();
        }

        [Test]
        public void Files_that_no_build_of_the_bridge_made_are_never_overwritten()
        {
            UseTempProject();
            var folder = Path.Combine(_root, "Builds", "StandaloneWindows64");
            Directory.CreateDirectory(folder);
            var foreign = Path.Combine(folder, "notes.txt");
            File.WriteAllText(foreign, "the user's");

            var error = Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "no build of the bridge put there");

            Assert.That(error.Message, Does.Contain("notes.txt"));
            Assert.That(File.ReadAllText(foreign), Is.EqualTo("the user's"));
            Assert.That(Directory.GetFileSystemEntries(folder).Length, Is.EqualTo(1), "Not even a marker was added.");
            AssertNothingBuilt();

            // A folder with a marker is the bridge's own, but a file that the user added to it afterwards is not.
            File.Delete(foreign);
            Ok("build_player", new { }, out _);
            File.WriteAllText(foreign, "added later");
            Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "notes.txt");

            Assert.That(File.ReadAllText(foreign), Is.EqualTo("added later"));
            Assert.That(_build.Builds.Count, Is.EqualTo(1));
        }

        [Test]
        public void File_of_the_user_in_a_subfolder_of_an_earlier_build_and_a_changed_file_are_kept()
        {
            UseTempProject();
            Ok("build_player", new { }, out _);
            Ok("build_player", new { }, out _);
            var folder = Path.Combine(_root, "Builds", "StandaloneWindows64");
            var added = Path.Combine(folder, "Game_Data", "StreamingAssets", "levels.json");
            Directory.CreateDirectory(Path.GetDirectoryName(added));
            File.WriteAllText(added, "the user's");

            Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "Game_Data/StreamingAssets/levels.json");
            Assert.That(File.ReadAllText(added), Is.EqualTo("the user's"));

            File.Delete(added);
            var changed = Path.Combine(folder, "Game_Data", "big.assets");
            File.WriteAllText(changed, "edited");
            Fails("build_player", new { }, ToolErrorCodes.InvalidArguments, "big.assets (changed since)");
            Assert.That(File.ReadAllText(changed), Is.EqualTo("edited"));
            Assert.That(_build.Builds.Count, Is.EqualTo(2));
        }

        [Test]
        public void Folder_of_a_build_that_crashed_the_editor_is_used_again()
        {
            UseTempProject();
            var folder = Path.Combine(_root, "Builds", "StandaloneWindows64");
            BuildPaths.Prepare(new BuildDestination { Folder = folder }, "crashed");
            Directory.CreateDirectory(Path.Combine(folder, "Game_Data"));
            File.WriteAllText(Path.Combine(folder, "Game_Data", "half"), "half");

            Ok("build_player", new { }, out _);

            Assert.That(_build.Builds.Count, Is.EqualTo(1));
        }

        // ----- build_player: the build -----

        [Test]
        public void Build_is_made_after_the_call_has_returned_and_its_result_is_kept()
        {
            UseTempProject();

            _bridge.Enqueue(Id("k1"), "build_player", new JObject());
            _bridge.Update(2);
            Assert.That(_build.Builds, Is.Empty, "The call only checks; the build begins in a later update, after the clients were told.");
            Assert.That(_bridge.Answers.OfType<ProgressMessage>().Select(p => p.Message), Has.Some.Contain("starts"));
            var result = Finish(Id("k1"));

            Assert.That(_build.Builds.Count, Is.EqualTo(1));
            var request = _build.Builds.Single();
            Assert.That(request.Target, Is.EqualTo(BuildTarget.StandaloneWindows64));
            Assert.That(request.Scenes, Is.EqualTo(new[] { FakeScene }));
            Assert.That(request.OutputPath.Replace('\\', '/'), Does.EndWith("/Builds/StandaloneWindows64/MyGame.exe"));
            Assert.That(request.Development, Is.False);
            Assert.That((string)result["result"], Is.EqualTo("Succeeded"));
            Assert.That((string)result["requestId"], Is.EqualTo(Id("k1")));
            Assert.That((string)result["target"], Is.EqualTo("StandaloneWindows64"));
            Assert.That((string)result["outputPath"], Is.EqualTo("Builds/StandaloneWindows64/MyGame.exe"));
            Assert.That((long)result["sizeBytes"], Is.EqualTo(6000));
            Assert.That((int)result["warningCount"], Is.EqualTo(2));
            Assert.That(result["largestFiles"].Select(f => (string)f["path"]), Is.EqualTo(new[] { "Game_Data/big.assets", "MyGame.exe" }));
            Assert.That(File.Exists(Path.Combine(_root, "Builds", "StandaloneWindows64", "MyGame.exe")), Is.True);
            Assert.That(File.Exists(Path.Combine(_root, "Builds", "StandaloneWindows64", BuildPaths.Marker)), Is.True);

            Ok("get_build_report", new { }, out var last);
            Ok("get_build_report", new { requestId = Id("k1") }, out var byId);
            Assert.That(last["requestId"].ToString(), Is.EqualTo(Id("k1")));
            Assert.That(byId["result"].ToString(), Is.EqualTo("Succeeded"));
            Assert.That((long)byId["sizeBytes"], Is.EqualTo(6000));
            Assert.That(byId["startedAt"], Is.Not.Null);
            Fails("get_build_report", new { requestId = "nothing" }, ToolErrorCodes.ObjectNotFound, "nothing");
        }

        [Test]
        public void Reports_are_asked_for_before_any_build_and_the_last_ten_are_kept()
        {
            UseTempProject();
            Fails("get_build_report", new { }, ToolErrorCodes.ObjectNotFound, "No build has been made");

            for (var i = 0; i < 12; i++)
            {
                BuildReports.Save(new BuildReportInfo { RequestId = "old" + i, Target = "WebGL", Result = "Succeeded" });
                File.SetLastWriteTimeUtc(Path.Combine(_root, "Library", "UnityAiBridge", "Builds", "old" + i + ".json"), DateTime.UtcNow.AddMinutes(i - 20));
            }

            var kept = Directory.GetFiles(Path.Combine(_root, "Library", "UnityAiBridge", "Builds"), "*.json").Select(Path.GetFileNameWithoutExtension).ToList();
            Assert.That(kept.Count, Is.LessThanOrEqualTo(10));
            Assert.That(kept, Does.Contain("old11").And.Not.Contain("old0"));
        }

        [Test]
        public void A_second_build_goes_into_the_same_folder_and_another_path_and_a_folder_platform_are_taken()
        {
            UseTempProject();
            Ok("build_player", new { development = true }, out var first);
            Ok("build_player", new { }, out var second);
            Ok("build_player", new { outputPath = "Builds\\Custom\\Run.exe" }, out var custom);
            Ok("build_player", new { outputPath = Path.Combine(_root, "Builds", "Absolute", "Run.exe") }, out var absolute);
            _build.Active = BuildTarget.WebGL;
            Ok("build_player", new { target = "webgl" }, out var web);

            Assert.That(_build.Builds.Select(b => b.Development), Is.EqualTo(new[] { true, false, false, false, false }));
            Assert.That((bool)first["development"], Is.True);
            Assert.That((string)second["result"], Is.EqualTo("Succeeded"));
            Assert.That((string)custom["outputPath"], Is.EqualTo("Builds/Custom/Run.exe"));
            Assert.That((string)absolute["outputPath"], Is.EqualTo("Builds/Absolute/Run.exe"));
            Assert.That((string)web["outputPath"], Is.EqualTo("Builds/WebGL"));
            Assert.That(File.Exists(Path.Combine(_root, "Builds", "WebGL", "index.html")), Is.True);
            Assert.That(_build.Development, Is.False, "The flag of the build settings is not the argument of the call.");
        }

        [Test]
        public void A_failed_build_ends_with_the_messages_of_unity_and_the_report_has_them()
        {
            UseTempProject();
            _build.OnBuild = request =>
            {
                var outcome = new BuildOutcome { Result = "Failed" };
                outcome.Errors.Add("Assets/Game.cs(3,9): error CS0246: The type or namespace name 'Foo' could not be found");
                outcome.Errors.Add("Build failed: 1 error");
                return outcome;
            };

            var error = Fails("build_player", new { }, ToolErrorCodes.ToolFailed, "The build of StandaloneWindows64 failed");

            Assert.That(error.Message, Does.Contain("error CS0246").And.Contain("data of the project"));
            Assert.That(error.Hint, Does.Contain("get_build_report").And.Contain("get_compilation_status"));
            Ok("get_build_report", new { }, out var report);
            Assert.That((string)report["result"], Is.EqualTo("Failed"));
            Assert.That(report["errors"].Count(), Is.EqualTo(2));
            Assert.That(report["errors"][0].ToString(), Does.Contain("CS0246"));
            Assert.That((long)report["sizeBytes"], Is.Zero);
            _build.OnBuild = null;
            Ok("build_player", new { }, out var again);
            Assert.That((string)again["result"], Is.EqualTo("Succeeded"), "A failed build does not block the next one.");
        }

        [Test]
        public void A_client_that_throws_ends_as_a_failed_build_and_not_as_a_build_that_is_still_running()
        {
            UseTempProject();
            _build.OnBuild = request => throw new InvalidOperationException("the player exploded");

            var error = Fails("build_player", new { }, ToolErrorCodes.ToolFailed, "the player exploded");

            Assert.That(error.Message, Does.Contain("failed"));
            Ok("get_build_report", new { }, out var report);
            Assert.That((string)report["result"], Is.EqualTo("Failed"));
        }

        [Test]
        public void The_build_leaves_the_project_as_it_was()
        {
            UseTempProject();
            _build.OnBuild = request =>
            {
                // What a script of the project that runs in a build may do.
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(FakeScene, true), new EditorBuildSettingsScene("Assets/Fake/Other.unity", true) };
                _build.Development = true;
                _build.Defines = "CHANGED";
                return FakeBuild.Succeed(request);
            };

            Ok("build_player", new { }, out var data);

            Assert.That(EditorBuildSettings.scenes.Select(s => s.path), Is.EqualTo(new[] { FakeScene }));
            Assert.That(_build.Development, Is.False);
            Assert.That(_build.Defines, Is.Empty);
            var notes = data["notes"].Select(n => (string)n).ToList();
            Assert.That(notes.Count, Is.EqualTo(3));
            Assert.That(notes.Any(n => n.Contains("list of scenes")), Is.True);
            Assert.That(notes.Any(n => n.Contains("Development Build")), Is.True);
            Assert.That(notes.Any(n => n.Contains("scripting defines")), Is.True);
        }

        [Test]
        public void A_build_that_was_cancelled_or_stopped_before_it_began_does_not_begin()
        {
            UseTempProject();

            _bridge.Enqueue(Id("k2"), "build_player", new JObject());
            _bridge.Update();
            _bridge.Dispatcher.Cancel(Id("k2"));
            _bridge.Update(4);
            var cancelled = _bridge.Results.Single(r => r.RequestId == Id("k2"));

            _bridge.Enqueue(Id("k3"), "build_player", new JObject());
            _bridge.Update();
            _bridge.Policy.Stop("test");
            _bridge.Dispatcher.CancelAll("by the user", true);
            _bridge.Update(4);
            var stopped = _bridge.Results.Single(r => r.RequestId == Id("k3"));

            Assert.That(cancelled.Ok, Is.False);
            Assert.That(cancelled.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(stopped.Ok, Is.False);
            AssertNothingBuilt();
            Assert.That(BuildReports.Exists(Id("k2")) || BuildReports.Exists(Id("k3")), Is.False);
        }

        [Test]
        public void A_build_that_has_begun_is_never_run_a_second_time()
        {
            UseTempProject();
            // The editor was closed in the middle of the build of request b1: the report that was written before it is all that is left.
            BuildReports.Save(new BuildReportInfo { RequestId = Id("k1"), Target = "StandaloneWindows64", Result = BuildReports.Running, OutputPath = "Builds/StandaloneWindows64/MyGame.exe" });

            var error = Fails("build_player", new { }, ToolErrorCodes.ToolFailed, "broken off", Id("k1"));

            Assert.That(error.Hint, Does.Contain("not repeated by itself"));
            AssertNothingBuilt();
            Ok("get_build_report", new { requestId = Id("k1") }, out var report);
            Assert.That((string)report["result"], Is.EqualTo("Interrupted"));
            Assert.That((string)report["notes"][0], Does.Contain("crashed"));
        }

        [Test]
        public void Active_profile_with_its_own_scenes_is_the_one_that_is_changed_and_undo_brings_its_list_back()
        {
            var (a, b) = MakeScenes();
            // Only the client tells that the profile is active: a real switch to one makes Unity compile, which the test runner holds back for the tests after it.
            Assert.That(new UnityBuildClient().SceneOwner, Is.Null);
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            var path = Folder + "/Release.asset";
            var make = typeof(UnityEditor.Build.Profile.BuildProfile).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Single(m => m.Name == "CreateInstance" && m.ReturnType == typeof(UnityEditor.Build.Profile.BuildProfile) && m.GetParameters().Length == 2);
            var profile = (UnityEditor.Build.Profile.BuildProfile)make.Invoke(null, new object[] { EditorUserBuildSettings.activeBuildTarget, StandaloneBuildSubtarget.Player });
            AssetDatabase.CreateAsset(profile, path);
            profile.overrideGlobalScenes = true;
            profile.scenes = new[] { new EditorBuildSettingsScene(a, true) };
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssetIfDirty(profile);
            var global = EditorBuildSettings.globalScenes.Select(s => s.path).ToArray();
            var file = File.ReadAllBytes(Full(SettingsFile));
            _build.SceneOwner = profile;
            Ok("get_build_settings", new { }, out var settings);

            var id = Ok("set_build_scenes", new { scenes = new[] { b, a } }, out var data);

            Assert.That((string)settings["scenesFile"], Is.EqualTo(path));
            Assert.That(settings["scenes"].Select(s => (string)s["path"]), Is.EqualTo(new[] { a }));
            Assert.That((string)data["file"], Is.EqualTo(path));
            Assert.That(data["after"].Select(s => (string)s["path"]), Is.EqualTo(new[] { b, a }));
            Assert.That(File.ReadAllText(Full(path)), Does.Contain(b));
            Assert.That(EditorBuildSettings.globalScenes.Select(s => s.path), Is.EqualTo(global), "The list of the build settings stays.");
            Assert.That(File.ReadAllBytes(Full(SettingsFile)), Is.EqualTo(file));

            Revert(id);
            Assert.That(File.ReadAllText(Full(path)), Does.Contain(a).And.Not.Contain(b));
            Assert.That(AssetDatabase.LoadAssetAtPath<UnityEditor.Build.Profile.BuildProfile>(path).scenes.Select(s => s.path), Is.EqualTo(new[] { a }));
        }

        // ----- switch_build_target -----

        [Test]
        public void Switch_after_which_the_scripts_do_not_compile_tells_the_errors_and_holds_the_project_until_then()
        {
            var view = PackageEnvironment.View;
            var failed = false;
            PackageEnvironment.View = () => new EditorView
            {
                Failed = failed, Errors = failed ? new List<CompilerIssue> { new CompilerIssue { IsError = true, File = "Assets/Web.cs", Line = 4, Message = "error CS0246: no Win32" } } : new List<CompilerIssue>()
            };
            try
            {
                _build.OnSwitch = t =>
                {
                    Assert.That(ProjectChange.Describe(), Does.Contain("the platform is being switched"));
                    _build.Active = t;
                    failed = true;
                };
                Ok("switch_build_target", new { target = "WebGL" }, out var data);

                Assert.That(data["compileErrors"].Select(e => (string)e), Is.EqualTo(new[] { "Assets/Web.cs(4): error CS0246: no Win32" }));
                Assert.That((string)data["note"], Does.Contain("do not compile").And.Contain("StandaloneWindows64").And.Not.Contain("before the switch"));
                Assert.That(ProjectChange.Describe(), Is.Null);

                _build.RefuseSwitch = true;
                _build.Active = BuildTarget.StandaloneWindows64;
                Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.ToolFailed, "refused");
                Assert.That(ProjectChange.Describe(), Is.Null);
            }
            finally
            {
                PackageEnvironment.View = view;
            }
        }


        [Test]
        public void The_active_platform_is_not_switched_to_again_and_a_state_that_is_not_free_refuses_it()
        {
            UseTempProject();

            Ok("switch_build_target", new { target = "windows" }, out var same);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.MarkSceneDirty(scene);
            Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.SceneDirty, "unsaved changes");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _busy = true;
            Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.WrongEditorState, "importing");
            _busy = false;
            _build.RefuseSwitch = true;
            Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.ToolFailed, "refused");

            Assert.That((string)same["note"], Does.Contain("active platform already"));
            Assert.That(_build.Switches, Is.EqualTo(new[] { BuildTarget.WebGL }), "Only the last call got as far as asking Unity.");
        }

        [Test]
        public void The_switch_waits_for_the_import_and_ends_when_the_editor_is_quiet()
        {
            UseTempProject();
            _build.OnSwitch = target =>
            {
                _build.Active = target;
                _busy = true;
            };

            _bridge.Enqueue(Id("k4"), "switch_build_target", new JObject { ["target"] = "WebGL" });
            _bridge.Update(4);
            Assert.That(_bridge.Results.Where(r => r.RequestId == Id("k4")), Is.Empty, "Unity is importing.");
            _busy = false;
            var data = Finish(Id("k4"));

            Assert.That((string)data["target"], Is.EqualTo("WebGL"));
            Assert.That((string)data["previous"], Is.EqualTo("StandaloneWindows64"));
            Assert.That(_build.Switches, Is.EqualTo(new[] { BuildTarget.WebGL }));
            Ok("get_build_settings", new { }, out var settings);
            Assert.That((string)settings["activeTarget"], Is.EqualTo("WebGL"));
        }

        [Test]
        public void A_switch_that_Unity_never_makes_fails_and_one_that_is_waiting_survives_a_reload()
        {
            UseTempProject();

            var error = Fails("switch_build_target", new { target = "WebGL" }, ToolErrorCodes.ToolFailed, "has not switched");
            Assert.That(error.Message, Does.Contain("StandaloneWindows64"));

            _build.OnSwitch = target => _busy = true;
            _bridge.Enqueue(Id("k5"), "switch_build_target", new JObject { ["target"] = "WebGL" });
            _bridge.Update(3);
            Assert.That(_bridge.Results.Where(r => r.RequestId == Id("k5")), Is.Empty);

            // The reload: the state of the operation is read again, and the platform is the new one when the editor is back.
            _bridge.Reload();
            _build.Active = BuildTarget.WebGL;
            _busy = false;
            for (var i = 0; i < 20; i++)
            {
                _bridge.Update();
            }

            var answer = _bridge.Query(Id("k5")).Result;
            Assert.That(answer?.Ok, Is.True, answer?.Error?.Message);
            Assert.That((string)answer.Data["target"], Is.EqualTo("WebGL"));
        }

        // ----- the real build system of Unity -----

        [Test]
        public void The_real_client_knows_the_platform_of_this_editor_and_a_build_that_cannot_start_returns_the_message_of_unity()
        {
            var client = new UnityBuildClient();
            Assert.That(client.ActiveTarget, Is.EqualTo(EditorUserBuildSettings.activeBuildTarget));
            Assert.That(client.IsInstalled(client.ActiveTarget), Is.True);
            var target = BuildTargets.Of(client.ActiveTarget);
            var output = Full("Builds/BuildToolsTests/Game" + target.Extension);
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            try
            {
                // Unity's own console says that it cannot build; the test does not take that for an error of its own.
                LogAssert.ignoreFailingMessages = true;
                var outcome = client.Build(new BuildRequest { Target = client.ActiveTarget, Scenes = new[] { Folder + "/Missing.unity" }, OutputPath = output });

                Assert.That(outcome.Result, Is.Not.EqualTo("Succeeded"));
                Assert.That(outcome.Errors, Is.Not.Empty);
                Assert.That(File.Exists(output), Is.False);
                Assert.That(BuildPipeline.isBuildingPlayer, Is.False);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
                CleanBuilds("Builds/BuildToolsTests");
            }
        }

        [Test]
        public void A_real_build_of_an_empty_scene_makes_the_player()
        {
            BuildClients.Current = new UnityBuildClient();
            var target = BuildTargets.Of(EditorUserBuildSettings.activeBuildTarget);
            Assume.That(target.Target, Is.EqualTo(BuildTarget.StandaloneWindows64), "The test runs the player.");
            var (a, _) = MakeScenes();
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(a, true) };
            var development = EditorUserBuildSettings.development;
            try
            {
                Ok("build_player", new { outputPath = "Builds/BuildToolsTests/Game.exe" }, out var data);

                Assert.That((string)data["result"], Is.EqualTo("Succeeded"));
                Assert.That(File.Exists(Full("Builds/BuildToolsTests/Game.exe")), Is.True);
                Assert.That((long)data["sizeBytes"], Is.GreaterThan(1000000));
                Assert.That(data["largestFiles"].Count(), Is.GreaterThan(0));
                Assert.That(data["scenes"].Select(s => (string)s), Is.EqualTo(new[] { a }));
                Assert.That(EditorUserBuildSettings.development, Is.EqualTo(development));
            }
            finally
            {
                CleanBuilds("Builds/BuildToolsTests");
            }
        }

        // ----- helpers -----

        // A project folder of its own for the output and the reports, with a scene file that the build settings name.
        private void UseTempProject()
        {
            _root = Path.Combine(Path.GetTempPath(), "uab-build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "Assets", "Fake"));
            File.WriteAllText(Path.Combine(_root, FakeScene), "scene");
            BuildPaths.RootOverride = _root;
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(FakeScene, true) };
        }

        private (string A, string B) MakeScenes()
        {
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeBuildTests");
            var paths = new[] { Folder + "/A.unity", Folder + "/B.unity" };
            foreach (var path in paths)
            {
                EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), path);
            }

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            return (paths[0], paths[1]);
        }

        private static void CleanBuilds(string relative)
        {
            var folder = Full(relative);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }

            var builds = Full("Builds");
            if (Directory.Exists(builds) && !Directory.EnumerateFileSystemEntries(builds).Any())
            {
                Directory.Delete(builds);
            }
        }

        private void AssertNothingBuilt()
        {
            Assert.That(_build.Builds, Is.Empty, "No build was made.");
            var builds = Path.Combine(BuildPaths.Root, "Builds");
            Assert.That(!Directory.Exists(builds) || Directory.GetFiles(builds, "*", SearchOption.AllDirectories).All(f => Path.GetFileName(f) == "notes.txt"), Is.True, "No file was written.");
        }

        // The reports of the real project outlive the tests, and a request id that has a report is not built again.
        private string Id(string name)
        {
            return _run + name;
        }

        private ResultMessage Call(string tool, object args, string id = null)
        {
            id ??= Id("b" + ++_number);
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            return Await(id);
        }

        private ResultMessage Await(string id)
        {
            for (var i = 0; i < 40 && _bridge.Results.All(r => r.RequestId != id); i++)
            {
                _bridge.Update();
            }

            var result = _bridge.Results.SingleOrDefault(r => r.RequestId == id);
            Assert.That(result, Is.Not.Null, "No answer.");
            return result;
        }

        private JToken Finish(string id)
        {
            var result = Await(id);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.Data;
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text, string id = null)
        {
            var result = Call(tool, args, id);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }

        private sealed class FakeBuild : IBuildClient
        {
            public BuildTarget Active { get; set; } = BuildTarget.StandaloneWindows64;

            public HashSet<BuildTarget> Installed { get; } = new HashSet<BuildTarget> { BuildTarget.StandaloneWindows64, BuildTarget.WebGL };

            public string Name { get; set; } = "My Game!";

            public (string Name, string Path)? Profile { get; set; }

            public bool Development { get; set; }

            public string Defines { get; set; } = "";

            public List<BuildRequest> Builds { get; } = new List<BuildRequest>();

            public List<BuildTarget> Switches { get; } = new List<BuildTarget>();

            public bool RefuseSwitch { get; set; }

            public Action<BuildTarget> OnSwitch { get; set; }

            public Func<BuildRequest, BuildOutcome> OnBuild { get; set; }

            BuildTarget IBuildClient.ActiveTarget => Active;

            string IBuildClient.ProductName => Name;

            (string Name, string Path)? IBuildClient.ActiveProfile => Profile;

            public UnityEditor.Build.Profile.BuildProfile SceneOwner { get; set; }

            public bool IsInstalled(BuildTarget target)
            {
                return Installed.Contains(target);
            }

            public bool BeginSwitch(BuildTarget target)
            {
                Switches.Add(target);
                if (RefuseSwitch)
                {
                    return false;
                }

                OnSwitch?.Invoke(target);
                return true;
            }

            public BuildOutcome Build(BuildRequest request)
            {
                Builds.Add(request);
                return (OnBuild ?? Succeed)(request);
            }

            // What a build of the platform leaves: a file and its data, or a folder.
            public static BuildOutcome Succeed(BuildRequest request)
            {
                var outcome = new BuildOutcome { Result = "Succeeded", SizeBytes = 6000, Warnings = 2 };
                if (request.Target == BuildTarget.WebGL)
                {
                    Directory.CreateDirectory(Path.Combine(request.OutputPath, "Build"));
                    File.WriteAllBytes(Path.Combine(request.OutputPath, "index.html"), new byte[100]);
                    File.WriteAllBytes(Path.Combine(request.OutputPath, "Build", "game.wasm"), new byte[5900]);
                    outcome.Files.Add(new BuiltFile { Path = "Build/game.wasm", SizeBytes = 5900 });
                    return outcome;
                }

                var folder = Path.GetDirectoryName(request.OutputPath);
                Directory.CreateDirectory(Path.Combine(folder, "Game_Data"));
                File.WriteAllBytes(request.OutputPath, new byte[1000]);
                File.WriteAllBytes(Path.Combine(folder, "Game_Data", "big.assets"), new byte[5000]);
                outcome.Files.Add(new BuiltFile { Path = "Game_Data/big.assets", SizeBytes = 5000 });
                outcome.Files.Add(new BuiltFile { Path = Path.GetFileName(request.OutputPath), SizeBytes = 1000 });
                return outcome;
            }
        }
    }
}
