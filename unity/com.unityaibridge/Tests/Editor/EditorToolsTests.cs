using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using PlayMode = UnityAiBridge.Tools.PlayMode;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The console, compilation, Play Mode and pictures, as far as one domain goes.
    /// What needs a reload, Play Mode or a window is in tests/UnityAiBridge.E2E.
    /// </summary>
    public class EditorToolsTests
    {
        private const string SceneFolder = "Assets/AiBridgeEditorTests";

        private ToolContext _context;
        private string _marker;
        private string _backups;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _context = new ToolContext("r1", new ObjectResolver("0123456789abcdef0123456789abcdef"), null, new TypeResolver(), null, null, default);
            _marker = "marker " + Guid.NewGuid().ToString("N");
            _backups = Path.Combine(Path.GetTempPath(), "UnityAiBridgeTests-" + Path.GetRandomFileName());
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(SceneFolder))
            {
                AssetDatabase.DeleteAsset(SceneFolder);
            }

            if (Directory.Exists(_backups))
            {
                Directory.Delete(_backups, true);
            }

            Undo.ClearAll();
        }

        // ----- registration -----

        [TestCase("get_console_logs", AccessLevel.ReadOnly, false)]
        [TestCase("clear_console", AccessLevel.SceneWrite, false)]
        [TestCase("get_compilation_status", AccessLevel.ReadOnly, false)]
        [TestCase("recompile", AccessLevel.ScriptWrite, false)]
        [TestCase("enter_play_mode", AccessLevel.SceneWrite, false)]
        [TestCase("exit_play_mode", AccessLevel.SceneWrite, false)]
        [TestCase("get_scene_screenshot", AccessLevel.ReadOnly, false)]
        [TestCase("undo_operation", AccessLevel.SceneWrite, true)]
        public void Tool_is_registered_with_its_access_and_without_undo(string name, AccessLevel access, bool destructive)
        {
            var registry = ToolRegistry.Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));

            Assert.That(registry.TryGet(name, out var tool), Is.True);
            Assert.That(tool.Access, Is.EqualTo(access));
            Assert.That(tool.ToDescriptor().Destructive, Is.EqualTo(destructive));
            Assert.That(tool.UsesUndo, Is.False);
        }

        // ----- the console -----

        [Test]
        public void Console_gives_the_newest_messages_first_and_counts_equal_ones()
        {
            Debug.Log(_marker + " one");
            Debug.LogWarning(_marker + " two");
            for (var i = 0; i < 3; i++)
            {
                Debug.Log(_marker + " same");
            }

            var logs = ConsoleTools.GetConsoleLogs(text: _marker.ToUpperInvariant());

            Assert.That(logs.Messages.Select(m => m.Message), Is.EqualTo(new[] { _marker + " same", _marker + " two", _marker + " one" }));
            Assert.That(logs.Messages.Select(m => m.Count), Is.EqualTo(new int?[] { 3, null, null }));
            Assert.That(logs.Messages.Select(m => m.StackTrace), Is.All.Null);
            Assert.That(logs.Total, Is.EqualTo(3));
            Assert.That((logs.ErrorCount, logs.WarningCount, logs.LogCount), Is.EqualTo((0, 1, 4)));
        }

        [Test]
        public void Console_is_filtered_by_type()
        {
            LogAssert.Expect(LogType.Error, _marker + " e");
            LogAssert.Expect(LogType.Exception, "InvalidOperationException: " + _marker + " x");
            Debug.LogError(_marker + " e");
            Debug.LogException(new InvalidOperationException(_marker + " x"));
            Debug.LogWarning(_marker + " w");
            Debug.Log(_marker + " l");

            var errors = ConsoleTools.GetConsoleLogs(new[] { ConsoleMessageType.Error }, _marker);
            var rest = ConsoleTools.GetConsoleLogs(new[] { ConsoleMessageType.Warning, ConsoleMessageType.Log }, _marker);

            Assert.That(errors.Messages.Count, Is.EqualTo(2));
            Assert.That(errors.Messages.Select(m => m.Type), Is.All.EqualTo(ConsoleMessageType.Error));
            Assert.That(errors.WarningCount, Is.EqualTo(1), "The counts tell about the types that are left out.");
            Assert.That(rest.Messages.Select(m => m.Type), Is.EqualTo(new[] { ConsoleMessageType.Log, ConsoleMessageType.Warning }));
        }

        [Test]
        public void Console_gives_stack_and_time_on_request()
        {
            Debug.LogWarning(_marker);

            var message = ConsoleTools.GetConsoleLogs(text: _marker, sinceSeconds: 60, stackTrace: true).Messages.Single();

            Assert.That(message.StackTrace, Does.Contain(nameof(Console_gives_stack_and_time_on_request)));
            Assert.That(message.Message, Is.EqualTo(_marker));
            Assert.That(message.File, Does.EndWith("EditorToolsTests.cs"));
            Assert.That(message.Line, Is.GreaterThan(1));
            Assert.That(Math.Abs((DateTime.Parse(message.Time) - DateTime.Now).TotalSeconds), Is.LessThan(30));
            Assert.Throws<ToolException>(() => ConsoleTools.GetConsoleLogs(sinceSeconds: 0));
        }

        [Test]
        public void Console_leaves_out_messages_that_are_too_old()
        {
            Debug.Log(_marker + " old");
            // The console keeps whole seconds, so one second is given on top of the asked one.
            Thread.Sleep(3200);
            Debug.Log(_marker + " new");

            var recent = ConsoleTools.GetConsoleLogs(text: _marker, sinceSeconds: 1);
            var all = ConsoleTools.GetConsoleLogs(text: _marker, sinceSeconds: 60);

            Assert.That(recent.Messages.Select(m => m.Message), Is.EqualTo(new[] { _marker + " new" }));
            Assert.That(recent.LogCount, Is.EqualTo(1));
            Assert.That(all.Total, Is.EqualTo(2));
        }

        [Test]
        public void Reading_the_console_ignores_the_filters_of_the_user_and_keeps_them()
        {
            const int collapse = 1;
            const int logLevel = 0x80;
            const BindingFlags any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var entries = typeof(EditorWindow).Assembly.GetType("UnityEditor.LogEntries");
            var flags = entries.GetProperty("consoleFlags", any);
            var getText = entries.GetMethod("GetFilteringText", any);
            var setText = entries.GetMethod("SetFilteringText", any);
            var oldFlags = (int)flags.GetValue(null);
            var oldText = (string)getText.Invoke(null, null) ?? "";
            try
            {
                for (var i = 0; i < 2; i++)
                {
                    Debug.Log(_marker);
                }

                flags.SetValue(null, (oldFlags | collapse) & ~logLevel);
                setText.Invoke(null, new object[] { "text of the user" });
                var usersFlags = (int)flags.GetValue(null);
                Assert.That(usersFlags & (collapse | logLevel), Is.EqualTo(collapse), "The console takes the switches.");

                var message = ConsoleTools.GetConsoleLogs(text: _marker).Messages.Single();

                Assert.That(message.Count, Is.EqualTo(2));
                Assert.That((int)flags.GetValue(null), Is.EqualTo(usersFlags));
                Assert.That((string)getText.Invoke(null, null), Is.EqualTo("text of the user"));
            }
            finally
            {
                flags.SetValue(null, oldFlags);
                setText.Invoke(null, new object[] { oldText });
            }
        }

        [Test]
        public void Long_message_is_cut_and_tells_its_length()
        {
            var text = _marker + new string('x', 3000);
            Debug.Log(text);

            var message = ConsoleTools.GetConsoleLogs(text: _marker).Messages.Single().Message;

            Assert.That(message, Is.EqualTo(text.Substring(0, 2000) + $"... [{text.Length} characters]"));
        }

        [Test]
        public void Console_is_read_in_pages()
        {
            for (var i = 0; i < 5; i++)
            {
                Debug.Log(_marker + i);
            }

            var first = ConsoleTools.GetConsoleLogs(text: _marker, limit: 3);
            var second = ConsoleTools.GetConsoleLogs(text: _marker, limit: 3, cursor: first.NextCursor);

            Assert.That(first.Messages.Concat(second.Messages).Select(m => m.Message), Is.EqualTo(new[] { 4, 3, 2, 1, 0 }.Select(i => _marker + i)));
            Assert.That(second.NextCursor, Is.Null);
        }

        [Test]
        public void Cleared_console_has_no_messages()
        {
            Debug.Log(_marker);

            var cleared = ConsoleTools.ClearConsole();

            Assert.That(cleared.Cleared, Is.True);
            Assert.That(ConsoleTools.GetConsoleLogs(text: _marker).Total, Is.Zero);
        }

        [TestCase(0x1, ConsoleMessageType.Error)]
        [TestCase(0x100, ConsoleMessageType.Error)]
        [TestCase(0x800, ConsoleMessageType.Error)]
        [TestCase(0x20000, ConsoleMessageType.Error)]
        [TestCase(0x200, ConsoleMessageType.Warning)]
        [TestCase(0x1000, ConsoleMessageType.Warning)]
        [TestCase(0x400, ConsoleMessageType.Log)]
        [TestCase(0, ConsoleMessageType.Log)]
        public void Mode_of_an_entry_gives_its_type(int mode, ConsoleMessageType expected)
        {
            Assert.That(ConsoleEntries.TypeOf(mode), Is.EqualTo(expected));
        }

        [TestCase("[12:30:15] Text", "2026-12-18 12:30:15")]
        [TestCase("[12:00:40] A little out of order", "2026-12-18 12:00:40")]
        [TestCase("[23:59:58] Before midnight", "2026-12-17 23:59:58")]
        [TestCase("[12:99:15] Text", null)]
        [TestCase("Text without a time", null)]
        [TestCase("", null)]
        [TestCase(null, null)]
        public void Time_of_an_entry_gets_its_day(string text, string expected)
        {
            var next = expected == "2026-12-18 12:30:15" ? new DateTime(2026, 12, 18, 12, 31, 0) : new DateTime(2026, 12, 18, 12, 0, 0);

            Assert.That(ConsoleEntries.ParseTime(text, next), Is.EqualTo(expected == null ? (DateTime?)null : DateTime.Parse(expected)));
        }

        // ----- compilation -----

        [Test]
        public void Compiler_message_is_taken_apart()
        {
            var issue = CompilationLog.Describe(
                new CompilerMessage
                {
                    type = CompilerMessageType.Error, file = "Assets\\A\\B.cs", line = 3, column = 7,
                    message = "Assets\\A\\B.cs(3,7): error CS0029: Cannot convert (1,2): error in text"
                },
                "Library/ScriptAssemblies/Game.dll");

            Assert.That(issue.IsError, Is.True);
            Assert.That((issue.File, issue.Line, issue.Column), Is.EqualTo(("Assets/A/B.cs", (int?)3, (int?)7)));
            Assert.That(issue.Message, Is.EqualTo("CS0029: Cannot convert (1,2): error in text"));
            Assert.That(issue.Assembly, Is.EqualTo("Game"));
        }

        [Test]
        public void Compiler_message_without_a_file_is_kept_whole()
        {
            var issue = CompilationLog.Describe(
                new CompilerMessage { type = CompilerMessageType.Warning, message = "Something is wrong" }, "Game.dll");

            Assert.That(issue.IsError, Is.False);
            Assert.That((issue.File, issue.Line, issue.Column), Is.EqualTo(((string)null, (int?)null, (int?)null)));
            Assert.That(issue.Message, Is.EqualTo("Something is wrong"));
        }

        [Test]
        public void Errors_come_before_warnings_and_warnings_only_on_request()
        {
            var record = CompilationLog.Summarize(new[] { Issue(false, "w1"), Issue(true, "e1"), Issue(false, "w2"), Issue(true, "e2") }, 5, DateTime.UtcNow);

            var errors = EditorTools.Describe(record, false, Paging.Parse(1, null));
            var all = EditorTools.Describe(record, true, Paging.Parse(10, null));

            Assert.That((record.Number, record.ErrorCount, record.WarningCount), Is.EqualTo((5, 2, 2)));
            Assert.That((errors.ErrorCount, errors.WarningCount, errors.Total), Is.EqualTo((2, 2, 2)));
            Assert.That(errors.Issues.Single().Message, Is.EqualTo("e1"));
            Assert.That(errors.NextCursor, Is.Not.Null);
            Assert.That(all.Issues.Select(i => i.Message), Is.EqualTo(new[] { "e1", "e2", "w1", "w2" }));
        }

        [Test]
        public void Too_many_issues_are_cut_but_counted()
        {
            var record = CompilationLog.Summarize(Enumerable.Range(0, 1500).Select(i => Issue(true, "e" + i)).ToList(), 1, DateTime.UtcNow);

            Assert.That(record.ErrorCount, Is.EqualTo(1500));
            Assert.That(record.Issues.Count, Is.EqualTo(1000));
        }

        [Test]
        public void Project_without_a_compilation_has_a_status()
        {
            var status = EditorTools.Describe(null, true, Paging.Parse(10, null));

            Assert.That(status.LastCompiled, Is.Null);
            Assert.That(status.Issues, Is.Empty);
            Assert.That(status.Succeeded, Is.True);
        }

        [Test]
        public void Refused_game_lists_the_errors()
        {
            var issues = Enumerable.Range(1, 25).Select(i => Issue(true, "CS" + i)).ToList();

            var refusal = EditorTools.RefusePlay(CompilationLog.Summarize(issues, 1, DateTime.UtcNow));

            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refusal.Message, Does.Contain("25 errors").And.Contain("Assets/A.cs(3,7): CS1\n").And.Contain("and 5 more"));
            Assert.That(refusal.Message, Does.Not.Contain("CS21"));
            Assert.That(EditorTools.RefusePlay(null).Hint, Does.Contain("recompile"));
        }

        [Test]
        public void Recompile_ends_when_the_domain_is_another_one()
        {
            var state = new JObject { ["number"] = int.MaxValue, ["domain"] = "another" };

            Assert.That(new RecompileCompletion().TryComplete(_context, state, out var result), Is.True);
            Assert.That(result, Is.Not.Null);
        }

        [Test]
        public void Recompile_waits_and_fails_when_nothing_happens()
        {
            var state = new JObject { ["number"] = int.MaxValue, ["domain"] = CompilationLog.DomainId };
            var completion = new RecompileCompletion();

            Assert.That(completion.TryComplete(_context, state, out _), Is.False);
            Assert.That(state["idleSince"], Is.Not.Null);

            state["idleSince"] = DateTime.UtcNow.AddMinutes(-1).Ticks;
            Assert.That(
                Assert.Throws<ToolException>(() => completion.TryComplete(_context, state, out _)).Message, Does.Contain("did not start"));
        }

        [Test]
        public void Recompile_ends_without_a_reload_when_the_new_assemblies_are_equal_to_the_old_ones()
        {
            var saved = SessionState.GetString(CompilationLog.Key, "");
            try
            {
                SessionState.SetString(CompilationLog.Key, "{\"Number\":7,\"Finished\":\"2026-12-18T12:00:00Z\",\"WarningCount\":2}");
                var state = new JObject { ["number"] = 6, ["domain"] = CompilationLog.DomainId };
                var completion = new RecompileCompletion();

                Assert.That(completion.TryComplete(_context, state, out var result), Is.False, "The reload may still come.");
                Assert.That(result, Is.Null);
                state["idleSince"] = DateTime.UtcNow.AddSeconds(-5).Ticks;
                Assert.That(completion.TryComplete(_context, state, out _), Is.False);
                state["idleSince"] = DateTime.UtcNow.AddSeconds(-11).Ticks;
                Assert.That(completion.TryComplete(_context, state, out result), Is.True);

                var status = (CompilationStatus)result.Data;
                Assert.That((status.Succeeded, status.UpToDate, status.ErrorCount, status.WarningCount), Is.EqualTo((true, (bool?)null, 0, 2)));
            }
            finally
            {
                SessionState.SetString(CompilationLog.Key, saved);
            }
        }

        // ----- Play Mode -----

        [Test]
        public void Game_that_does_not_start_is_reported()
        {
            var completion = new PlayModeCompletion();
            var state = new JObject { ["play"] = true, ["requestedAt"] = DateTime.UtcNow.Ticks };

            Assert.That(completion.TryComplete(_context, state, out _), Is.False, "The change starts in a later update.");

            state["requestedAt"] = DateTime.UtcNow.AddMinutes(-1).Ticks;
            var error = Assert.Throws<ToolException>(() => completion.TryComplete(_context, state, out _));
            Assert.That(error.Hint, Does.Contain("get_console_logs"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Start_that_comes_to_nothing_leaves_the_next_game_to_the_settings_of_the_project(bool cancelled)
        {
            var state = new JObject { ["play"] = true, ["requestedAt"] = DateTime.UtcNow.AddMinutes(-1).Ticks };
            PlayMode.RunInBackground();
            Assert.That(PlayMode.WillRunInBackground, Is.True);

            if (cancelled)
            {
                new PlayModeCompletion().Cancel(state);
            }
            else
            {
                Assert.Throws<ToolException>(() => new PlayModeCompletion().TryComplete(_context, state, out _));
            }

            Assert.That(PlayMode.WillRunInBackground, Is.False);
        }

        [Test]
        public void Leaving_Play_Mode_in_Edit_Mode_changes_nothing()
        {
            var status = (PlayModeStatus)EditorTools.ExitPlayMode().Data;

            Assert.That((status.Playing, status.Changed), Is.EqualTo((false, false)));
            Assert.That(status.Note, Is.Null);
            var state = new JObject { ["play"] = false, ["requestedAt"] = DateTime.UtcNow.Ticks };
            Assert.That(new PlayModeCompletion().TryComplete(_context, state, out _), Is.True);
        }

        [Test]
        public void Reason_of_a_pause_is_named()
        {
            Assert.That(PlayMode.DescribePause(true), Does.Contain("Error Pause").And.Contain("get_console_logs").And.Contain("resume_game"));
            Assert.That(PlayMode.DescribePause(false), Does.Not.Contain("Error Pause"));
            Assert.That(PlayMode.DescribePause(false), Does.Contain("resume_game").And.Contain("step_frames").And.Not.Contain("Ask the user"));
        }

        [Test]
        public void End_of_the_frame_is_found_again_after_the_game_has_put_its_own_player_loop()
        {
            var loop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            try
            {
                EndOfFrame.Request("test", () => { });
                Assert.That(EndOfFrame.IsIn(UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop()), Is.True);
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(UnityEngine.LowLevel.PlayerLoop.GetDefaultPlayerLoop());

                EndOfFrame.Request("test", () => { });

                Assert.That(EndOfFrame.IsIn(UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop()), Is.True);
            }
            finally
            {
                EndOfFrame.Cancel("test");
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(loop);
            }
        }

        // ----- the package -----

        [Test]
        public void Package_declares_the_modules_of_Unity_that_it_uses()
        {
            // A project may have switched a module off, and without it the package does not compile there.
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(PlayMode).Assembly);
            var used = new[] { typeof(UnityAiBridge.Protocol.ErrorCodes), typeof(ToolContext), typeof(ObjectResolver), typeof(PlayMode) }
                .SelectMany(t => t.Assembly.GetReferencedAssemblies())
                .Where(a => a.Name.StartsWith("UnityEngine.") && a.Name.EndsWith("Module"))
                .Select(a => "com.unity.modules." + a.Name.Substring(12, a.Name.Length - 18).ToLowerInvariant())
                .Distinct()
                // The core is in no package.
                .Where(m => Directory.Exists(Path.Combine(EditorApplication.applicationContentsPath, "Resources/PackageManager/BuiltInPackages", m)))
                .ToList();

            Assert.That(used, Does.Contain("com.unity.modules.uielements"));
            Assert.That(used.Except(package.dependencies.Select(d => d.name)), Is.Empty);
        }

        // ----- the test harness -----

        [Test]
        public void Script_attach_and_compilation_tests_are_left_out_of_a_quick_run_together()
        {
            // tools/test-unity.ps1 -Quick leaves out the category Slow; one of these two without the other can break a run.
            foreach (var fixture in new[] { typeof(ScriptAttachTests), typeof(ScriptCompilationTests) })
            {
                var categories = fixture.GetCustomAttributes(typeof(CategoryAttribute), true).Cast<CategoryAttribute>().Select(c => c.Name);
                Assert.That(categories, Does.Contain("Slow"), fixture.Name);
            }
        }

        // ----- pictures -----

        [TestCase(ScreenshotView.Scene, null, 45f, 30f, 63, "maxSize")]
        [TestCase(ScreenshotView.Scene, null, 45f, 30f, 2049, "maxSize")]
        [TestCase(ScreenshotView.Object, "/A", 45f, 91f, 100, "pitch")]
        [TestCase(ScreenshotView.Object, "/A", 45f, float.NaN, 100, "pitch")]
        [TestCase(ScreenshotView.Object, "/A", float.PositiveInfinity, 0f, 100, "yaw")]
        [TestCase(ScreenshotView.Game, "/A", 45f, 30f, 100, "target")]
        [TestCase(ScreenshotView.Object, null, 45f, 30f, 100, "target")]
        [TestCase(ScreenshotView.Camera, "/A", 45f, 30f, 100, "no camera")]
        public void Wrong_request_for_a_picture_is_refused(ScreenshotView view, string target, float yaw, float pitch, int maxSize, string expected)
        {
            RequireGraphics();
            new GameObject("A");

            var error = Assert.Throws<ToolException>(() => ScreenshotTools.GetSceneScreenshot(_context, view, target, yaw, pitch, maxSize));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(expected));
        }

        [Test]
        public void Picture_without_a_camera_is_refused()
        {
            RequireGraphics();

            var error = Assert.Throws<ToolException>(() => ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Camera));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [Test]
        public void Object_is_in_the_middle_of_its_picture_also_behind_a_wall()
        {
            RequireGraphics();
            Paint("Ball", PrimitiveType.Sphere, new Vector3(5, 0, 0), Vector3.one, Color.red);
            Paint("Wall", PrimitiveType.Cube, new Vector3(5, 0, -3), new Vector3(20, 20, 0.1f), Color.green);
            var before = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects().Length;
            var group = Undo.GetCurrentGroup();

            var result = ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Object, "/Ball", 0, 0, 200);

            var info = (ScreenshotInfo)result.Data;
            Assert.That((info.Width, info.Height), Is.EqualTo((200, 150)));
            Assert.That(info.CameraPosition.Value.x, Is.EqualTo(5).Within(0.01));
            Assert.That(info.CameraPosition.Value.z, Is.LessThan(-0.5f));
            Assert.That(info.Note, Is.Null);
            var picture = Load(result);
            Assert.That((picture.width, picture.height), Is.EqualTo((200, 150)));
            var middle = picture.GetPixel(100, 75);
            Assert.That(middle.r, Is.GreaterThan(middle.g + 0.3f), middle.ToString());
            UnityEngine.Object.DestroyImmediate(picture);
            Assert.That(UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects().Length, Is.EqualTo(before));
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(group));
        }

        [Test]
        public void Camera_is_not_changed_by_its_picture()
        {
            RequireGraphics();
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.backgroundColor = Color.blue;
            camera.clearFlags = CameraClearFlags.SolidColor;

            var result = ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Camera, "/Eye", maxSize: 100);

            var picture = Load(result);
            Assert.That(picture.GetPixel(5, 5).b, Is.GreaterThan(0.9f));
            UnityEngine.Object.DestroyImmediate(picture);
            Assert.That(((ScreenshotInfo)result.Data).Camera, Is.EqualTo("Eye"));
            Assert.That(camera.targetTexture, Is.Null);
        }

        [Test]
        public void Object_without_a_shape_gets_a_note()
        {
            RequireGraphics();
            new GameObject("Empty").transform.position = new Vector3(0, 50, 0);

            var info = (ScreenshotInfo)ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Object, "/Empty", maxSize: 64).Data;

            Assert.That(info.Note, Does.Contain("nothing to draw"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Object_that_is_off_gets_a_note_and_the_picture_shows_its_place(bool throughParent)
        {
            RequireGraphics();
            var parent = new GameObject("Parent");
            parent.transform.position = new Vector3(5, 0, 0);
            Paint("Ball", PrimitiveType.Sphere, new Vector3(8, 0, 0), Vector3.one * 2, Color.red);
            GameObject.Find("Ball").transform.SetParent(parent.transform);
            var shown = InfoOf("/Parent/Ball");
            (throughParent ? parent : parent.transform.GetChild(0).gameObject).SetActive(false);

            var info = InfoOf("/Parent/Ball");

            Assert.That(shown.Note, Is.Null);
            Assert.That(info.Note, Does.Contain("The object is not active"));
            Assert.That(info.CameraPosition, Is.EqualTo(shown.CameraPosition), "The picture is of the same place.");
            // The parent shows nothing itself: what it would show is its child.
            Assert.That(InfoOf("/Parent").Note, Does.Contain("not active").And.Not.Contain("nothing to draw"));
            Assert.That(InfoOf("/Parent").CameraPosition, Is.EqualTo(shown.CameraPosition));
        }

        [Test]
        public void Parts_that_are_off_do_not_count_while_others_are_shown()
        {
            RequireGraphics();
            Paint("Ball", PrimitiveType.Sphere, Vector3.zero, Vector3.one, Color.red);
            var shown = InfoOf("/Ball");
            Paint("Far", PrimitiveType.Sphere, new Vector3(100, 0, 0), Vector3.one, Color.red);
            var far = GameObject.Find("Far");
            far.transform.SetParent(GameObject.Find("Ball").transform);
            far.SetActive(false);

            var info = InfoOf("/Ball");

            Assert.That(info.Note, Is.Null);
            Assert.That(info.CameraPosition, Is.EqualTo(shown.CameraPosition));
        }

        [Test]
        public void Terrain_counts_with_its_size_and_place()
        {
            var data = new TerrainData { heightmapResolution = 33, size = new Vector3(100, 20, 60) };
            try
            {
                var heights = new float[33, 33];
                heights[5, 5] = 0.5f;
                data.SetHeights(0, 0, heights);
                var terrain = Terrain.CreateTerrainGameObject(data);
                terrain.transform.position = new Vector3(1000, 5, -200);

                var bounds = SceneRenderer.BoundsOf(terrain).Value;

                Assert.That(Vector3.Distance(bounds.min, new Vector3(1000, 5, -200)), Is.LessThan(0.01), bounds.ToString());
                Assert.That(Vector3.Distance(bounds.max, new Vector3(1100, 15, -140)), Is.LessThan(0.01), bounds.ToString());

                Paint("Ball", PrimitiveType.Sphere, new Vector3(1200, 10, -170), Vector3.one * 2, Color.red);
                bounds = SceneRenderer.BoundsOf(terrain, GameObject.Find("Ball")).Value;
                Assert.That(bounds.max.x, Is.EqualTo(1201).Within(0.01), "Together with what is drawn otherwise.");
                terrain.GetComponent<Terrain>().enabled = false;
                Assert.That(SceneRenderer.BoundsOf(terrain), Is.Null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(data);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Scene_window_that_was_not_drawn_since_its_view_changed_gives_the_right_picture(bool orthographic)
        {
            if (SceneView.lastActiveSceneView != null)
            {
                Assert.Ignore("There is a Scene window. Run the test without one: tools/test-unity.ps1 -Platform EditMode, without -Windowed.");
            }

            RequireGraphics();
            var window = ScriptableObject.CreateInstance<SceneView>();
            try
            {
                // Such a window is behind another tab: its camera still has the old values.
                window.LookAt(new Vector3(1, 2, 3), Quaternion.identity, 6, orthographic, true);
                window.camera.orthographic = !orthographic;
                Assert.That(SceneView.lastActiveSceneView, Is.SameAs(window));

                Paint("Wall", PrimitiveType.Cube, new Vector3(1, 2, 3), new Vector3(6, 6, 1), Color.red);

                var result = ScreenshotTools.GetSceneScreenshot(_context, maxSize: 200);

                var info = (ScreenshotInfo)result.Data;
                Assert.That(info.Note, Is.Null);
                Assert.That(info.CameraPosition.Value.z, Is.InRange(3f - 6 * 10, 3f - 6));
                AssertRedInTheMiddle(result);
                // The window shows twelve units, in both directions at least, and the wall has six.
                var rows = 0.5f * Mathf.Min(1, info.Width / (float)info.Height);
                Assert.That(RedRows(result), Is.EqualTo(rows).Within(0.05f));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void Scene_picture_without_a_window_shows_the_whole_scene()
        {
            RequireGraphics();
            if (SceneView.lastActiveSceneView != null)
            {
                Assert.Ignore("There is a Scene window. Run the test without one: tools/test-unity.ps1 -Platform EditMode, without -Windowed.");
            }

            var empty = ScreenshotTools.GetSceneScreenshot(_context, maxSize: 64);
            Paint("Far", PrimitiveType.Sphere, new Vector3(500, 0, 0), Vector3.one * 20, Color.red);
            var result = ScreenshotTools.GetSceneScreenshot(_context, maxSize: 200);

            Assert.That(((ScreenshotInfo)empty.Data).Note, Does.Contain("no Scene window").And.Contain("nothing to draw"));
            var info = (ScreenshotInfo)result.Data;
            Assert.That(info.Note, Does.Contain("no Scene window").And.Contain("whole scene"));
            Assert.That(info.View, Is.EqualTo(ScreenshotView.Scene));
            AssertRedInTheMiddle(result);
        }

        [Test]
        public void Game_picture_without_a_window_is_from_the_main_camera()
        {
            RequireGraphics();
            if (Resources.FindObjectsOfTypeAll(typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView")).Length > 0)
            {
                Assert.Ignore("There is a Game window. Run the test without one: tools/test-unity.ps1 -Platform EditMode, without -Windowed.");
            }

            var error = Assert.Throws<ToolException>(() => ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Game));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));

            new GameObject("Eye") { tag = "MainCamera" }.AddComponent<Camera>();
            Paint("Ball", PrimitiveType.Sphere, new Vector3(0, 0, 5), Vector3.one, Color.red);
            var result = ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Game, maxSize: 200);

            var info = (ScreenshotInfo)result.Data;
            Assert.That(info.Note, Does.Contain("Game window is not available"));
            Assert.That((info.View, info.Camera), Is.EqualTo((ScreenshotView.Game, "Eye")));
            AssertRedInTheMiddle(result);
        }

        // ----- files of open scenes -----

        [Test]
        public void File_of_an_open_scene_is_restored_and_the_scene_stays_open()
        {
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(SceneFolder));
            var path = SceneFolder + "/Open.unity";
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            EditorSceneManager.SaveScene(scene, path);
            var before = File.ReadAllText(path);
            var meta = File.ReadAllText(path + ".meta");
            var open = new OpenSceneFiles();
            var files = new FileBackupService(Path.GetDirectoryName(Application.dataPath), _backups, open);
            files.For("r1").Backup(path);
            new GameObject("Kept");
            EditorSceneManager.SaveScene(scene, path);
            Assert.That(File.ReadAllText(path), Is.Not.EqualTo(before));
            Assert.That(open.GetPaths(), Does.Contain(path));

            files.Restore("r1");
            AssetDatabase.Refresh();

            Assert.That(File.ReadAllText(path), Is.EqualTo(before));
            Assert.That(File.ReadAllText(path + ".meta"), Is.EqualTo(meta));
            Assert.That(GameObject.Find("Kept"), Is.Not.Null, "The scene itself stays open.");
        }

        private ScreenshotInfo InfoOf(string target)
        {
            return (ScreenshotInfo)ScreenshotTools.GetSceneScreenshot(_context, ScreenshotView.Object, target, maxSize: 64).Data;
        }

        private static CompilerIssue Issue(bool isError, string message)
        {
            return new CompilerIssue { IsError = isError, Message = message, File = "Assets/A.cs", Line = 3, Column = 7, Assembly = "Game" };
        }

        private static void RequireGraphics()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Assert.Ignore("The editor runs without graphics.");
            }
        }

        private static void Paint(string name, PrimitiveType type, Vector3 position, Vector3 scale, Color color)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.position = position;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = color };
        }

        private static void AssertRedInTheMiddle(ToolResult result)
        {
            var picture = Load(result);
            var middle = picture.GetPixel(picture.width / 2, picture.height / 2);
            UnityEngine.Object.DestroyImmediate(picture);
            Assert.That(middle.r, Is.GreaterThan(middle.g + 0.3f), middle.ToString());
        }

        // The part of the middle column that is red.
        private static float RedRows(ToolResult result)
        {
            var picture = Load(result);
            var red = Enumerable.Range(0, picture.height).Select(y => picture.GetPixel(picture.width / 2, y)).Count(c => c.r > c.g + 0.3f);
            var part = red / (float)picture.height;
            UnityEngine.Object.DestroyImmediate(picture);
            return part;
        }

        private static Texture2D Load(ToolResult result)
        {
            var texture = new Texture2D(2, 2);
            Assert.That(texture.LoadImage(result.Png), Is.True);
            return texture;
        }
    }
}
