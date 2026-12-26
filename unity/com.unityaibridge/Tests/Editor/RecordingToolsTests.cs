using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The kept recordings of input, through the real dispatcher, in a folder of the test.</summary>
    public class RecordingToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.recordings";
        private const string ListTool = "list_input_recordings";
        private const string DeleteTool = "delete_input_recording";

        private DispatcherHarness _bridge;
        private string _root;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "uab-recordings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            InputRecordings.RootOverride = _root;
            _bridge = new DispatcherHarness(PrefsKey, TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(RecordingTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            InputRecordings.RootOverride = null;
            Directory.Delete(_root, true);
        }

        [TestCase("..")]
        [TestCase("../run")]
        [TestCase("a/b")]
        [TestCase("a\\b")]
        [TestCase("my run")]
        [TestCase("run\n")]
        [TestCase("")]
        [TestCase("12345678901234567890123456789012345678901234567890123456789012345")]
        [TestCase("CON")]
        [TestCase("nul")]
        [TestCase("Com1")]
        [TestCase("LPT9")]
        public void A_name_that_is_not_a_plain_one_is_refused(string name)
        {
            var error = Fails(DeleteTool, new { name }, ToolErrorCodes.InvalidArguments);

            Assert.That(error.Message, Does.Contain("is not a name of a recording"));
            Assert.That(Assert.Throws<ToolException>(() => InputRecordings.RequireFree(name)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Directory.Exists(_root), Is.True);
        }

        [Test]
        public void The_longest_name_and_all_kinds_of_characters_are_taken()
        {
            var name = "Ab_9-" + new string('x', 59);

            InputRecordings.RequireFree(name);
            Save(name, 1);

            Assert.That(InputRecordings.Require(name).Seconds, Is.EqualTo(12.5));
            Assert.That(Assert.Throws<ToolException>(() => InputRecordings.RequireFree(name)).Message, Does.Contain("already"));
        }

        [Test]
        public void Meta_is_kept_as_json_with_camel_case_names()
        {
            InputRecordings.Save("lap", new RecordingMeta
            {
                Kind = RecordingMeta.Events, State = RecordingMeta.Truncated, StopReason = "playModeExited", Scene = "Assets/Race.unity",
                Screen = new RecordingScreen { W = 800, H = 600 }, Seconds = 3.5, Created = Day(2), UnityVersion = "6000.0",
                Devices = new List<string> { "Keyboard" }
            });

            var json = JObject.Parse(File.ReadAllText(Path.Combine(InputRecordings.FolderOf("lap"), InputRecordings.MetaFile)));
            Assert.That(json.Properties().Select(p => p.Name), Is.EquivalentTo(
                new[] { "kind", "state", "stopReason", "scene", "screen", "seconds", "created", "unityVersion", "devices" }));
            Assert.That((int)json["screen"]["w"], Is.EqualTo(800));

            var read = InputRecordings.Require("lap");
            Assert.That((read.State, read.StopReason, read.Screen.H, read.Devices.Single()), Is.EqualTo(("truncated", "playModeExited", 600, "Keyboard")));
            Assert.That(read.Created, Is.EqualTo(Day(2)));
        }

        [Test]
        public void List_is_empty_before_the_first_recording()
        {
            var data = Ok(ListTool, new { });

            Assert.That((int)data["total"], Is.Zero);
            Assert.That(data["recordings"], Is.Empty);
            Assert.That(data["broken"], Is.Null);
        }

        [Test]
        public void List_goes_by_date_with_the_newest_first_in_pages()
        {
            Save("b_old", 1);
            Save("a_new", 3);
            Save("c_middle", 2);

            var first = Ok(ListTool, new { limit = 2 });
            var second = Ok(ListTool, new { limit = 2, cursor = (string)first["nextCursor"] });

            Assert.That(first["recordings"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "a_new", "c_middle" }));
            Assert.That(second["recordings"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "b_old" }));
            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That(second["nextCursor"], Is.Null);
            var row = first["recordings"][0];
            Assert.That(((string)row["kind"], (double)row["seconds"], (string)row["scene"]), Is.EqualTo(("steps", 12.5, "Assets/Level.unity")));
            Assert.That(row["created"].ToObject<DateTime>(), Is.EqualTo(Day(3)));
        }

        [Test]
        public void A_recording_that_cannot_be_read_is_skipped_and_named()
        {
            Save("good", 1);
            Break("not_json", "{ half");
            Break("empty", "");
            Break("no_kind", "{}");
            Directory.CreateDirectory(InputRecordings.FolderOf("no_meta"));

            var data = Ok(ListTool, new { });

            Assert.That(data["recordings"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "good" }));
            Assert.That((int)data["total"], Is.EqualTo(1));
            Assert.That(data["broken"].Select(b => (string)b), Is.EqualTo(new[] { "empty", "no_kind", "no_meta", "not_json" }));
            Assert.That(Assert.Throws<ToolException>(() => InputRecordings.Require("not_json")).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
        }

        [Test]
        public void Delete_removes_one_recording_with_its_data_and_a_broken_one_too()
        {
            Save("first", 1);
            Save("second", 2);
            File.WriteAllText(Path.Combine(InputRecordings.FolderOf("first"), InputRecordings.StepsFile), "[]");
            Break("bad", "{ half");

            var data = Ok(DeleteTool, new { name = "first" });
            Ok(DeleteTool, new { name = "bad" });

            Assert.That((string)data["name"], Is.EqualTo("first"));
            Assert.That(Directory.Exists(InputRecordings.FolderOf("first")), Is.False);
            var list = Ok(ListTool, new { });
            Assert.That(list["recordings"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "second" }));
            Assert.That(list["broken"], Is.Null);
        }

        [Test]
        public void Delete_of_an_unknown_name_is_not_found()
        {
            Assert.That(Fails(DeleteTool, new { name = "nothing" }, ToolErrorCodes.ObjectNotFound).Message, Does.Contain("'nothing'"));
        }

        [Test]
        public void Deleting_needs_the_level_of_assets_and_is_marked_destructive()
        {
            var delete = typeof(RecordingTools).GetMethod(nameof(RecordingTools.DeleteInputRecording));
            var attribute = (BridgeToolAttribute)Attribute.GetCustomAttribute(delete, typeof(BridgeToolAttribute));

            Assert.That((attribute.Access, attribute.Destructive, attribute.UsesUndo), Is.EqualTo((AccessLevel.AssetWrite, true, false)));
        }

        [Test]
        public void Recording_of_the_real_devices_works_only_in_the_game()
        {
            Assert.That(Fails("start_input_recording", new { name = "lap" }, ToolErrorCodes.WrongEditorState).Hint, Does.Contain("enter_play_mode"));
            Fails("stop_input_recording", new { }, ToolErrorCodes.WrongEditorState);

            foreach (var tool in new[] { nameof(RecordingTools.StartInputRecording), nameof(RecordingTools.StopInputRecording) })
            {
                var attribute = (BridgeToolAttribute)Attribute.GetCustomAttribute(typeof(RecordingTools).GetMethod(tool), typeof(BridgeToolAttribute));
                Assert.That((attribute.Access, attribute.Modes, attribute.UsesUndo), Is.EqualTo((AccessLevel.ReadOnly, ToolModes.Play, false)), tool);
            }

            Assert.That(Directory.GetDirectories(_root), Is.Empty);
        }

        [Test]
        public void Replay_works_only_in_the_game_and_is_not_for_a_batch()
        {
            Save("route", 1);

            Assert.That(Fails("replay_input", new { name = "route" }, ToolErrorCodes.WrongEditorState).Hint, Does.Contain("enter_play_mode"));

            var attribute = (BridgeToolAttribute)Attribute.GetCustomAttribute(
                typeof(RecordingTools).GetMethod(nameof(RecordingTools.ReplayInput)), typeof(BridgeToolAttribute));
            Assert.That((attribute.Modes, attribute.UsesUndo, attribute.AllowInBatch), Is.EqualTo((ToolModes.Play, false, false)));
            Assert.That(attribute.Access, Is.EqualTo(new BridgeToolAttribute("x", "x").Access), "It drives the game as simulate_input does.");
        }

        [TestCase(0)]
        [TestCase(1801)]
        public void Length_of_a_recording_out_of_its_range_is_refused(int maxSeconds)
        {
            var error = Assert.Throws<ToolException>(() => RecordingTools.StartInputRecording(null, "lap", maxSeconds));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain("1 to 1800"));
        }

        [Test]
        public void Recording_that_nobody_makes_any_more_becomes_truncated_with_what_it_has()
        {
            InputRecordings.Save("lost", new RecordingMeta { Kind = RecordingMeta.Events, State = RecordingMeta.Recording, Seconds = 4.5, Created = Day(1) });
            InputRecordings.Save("kept", new RecordingMeta
            {
                Kind = RecordingMeta.Events, State = RecordingMeta.Done, StopReason = RecordingMeta.TimeLimit, Created = Day(3)
            });
            Save("steps", 4);

            var changed = InputRecordings.TruncateAbandoned();

            Assert.That(changed, Is.EqualTo(new[] { "lost" }));
            var lost = InputRecordings.Require("lost");
            Assert.That((lost.State, lost.StopReason, lost.Seconds), Is.EqualTo((RecordingMeta.Truncated, RecordingMeta.Interrupted, 4.5)));
            Assert.That(InputRecordings.Require("kept").StopReason, Is.EqualTo(RecordingMeta.TimeLimit));
            Assert.That(InputRecordings.TruncateAbandoned(), Is.Empty);
        }

        [TestCase("[]")]
        [TestCase("[null]")]
        [TestCase("{")]
        [TestCase("{\"kind\": \"key\"}")]
        public void Steps_that_cannot_be_played_are_told_as_broken(string steps)
        {
            Save("route", 1);
            File.WriteAllText(Path.Combine(InputRecordings.FolderOf("route"), InputRecordings.StepsFile), steps);

            var error = Assert.Throws<ToolException>(() => InputRecordings.LoadSteps("route"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("missing or broken"));
        }

        [Test]
        public void Steps_are_read_back_with_their_kinds_and_texts()
        {
            Save("route", 1);
            File.WriteAllText(
                Path.Combine(InputRecordings.FolderOf("route"), InputRecordings.StepsFile),
                "[{\"kind\": \"text\", \"text\": \"2026-01-01T10:00:00Z\"}, {\"kind\": \"Wait\", \"durationMs\": 300}]");

            var steps = InputRecordings.LoadSteps("route");

            Assert.That(steps.Select(s => s.Kind), Is.EqualTo(new[] { InputStepKind.Text, InputStepKind.Wait }));
            Assert.That((steps[0].Text, steps[1].DurationMs), Is.EqualTo(("2026-01-01T10:00:00Z", (int?)300)), "A text that looks like a date stays a text.");
        }

        private static DateTime Day(int day)
        {
            return new DateTime(2026, 1, day, 10, 0, 0, DateTimeKind.Utc);
        }

        private static void Save(string name, int day)
        {
            InputRecordings.Save(name, new RecordingMeta
            {
                Kind = RecordingMeta.Steps, State = RecordingMeta.Done, Scene = "Assets/Level.unity", Seconds = 12.5, Created = Day(day)
            });
        }

        private static void Break(string name, string meta)
        {
            Directory.CreateDirectory(InputRecordings.FolderOf(name));
            File.WriteAllText(Path.Combine(InputRecordings.FolderOf(name), InputRecordings.MetaFile), meta);
        }

        private ResultMessage Run(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private JToken Ok(string tool, object args)
        {
            var result = Run(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.Data;
        }

        private ErrorInfo Fails(string tool, object args, string code)
        {
            var result = Run(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            return result.Error;
        }
    }
}
