using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The tools of the running game, as far as one goes without a game: what they promise, what they refuse
    /// and the logic of their conditions. The game itself is in <see cref="PlayModeToolsTests"/>.
    /// </summary>
    public class PlayToolsTests
    {
        private ToolContext _context;

        [SetUp]
        public void SetUp()
        {
            var objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _context = new ToolContext("r1", objects, null, new TypeResolver(), null, null, default, new MemberAccessor(objects));
            RuntimeErrors.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            RuntimeErrors.Reset();
            StepDriver.Install(null);
        }

        // ----- registration -----

        [TestCase("pause_game", AccessLevel.SceneWrite)]
        [TestCase("resume_game", AccessLevel.SceneWrite)]
        [TestCase("step_frames", AccessLevel.SceneWrite)]
        [TestCase("set_time_scale", AccessLevel.SceneWrite)]
        [TestCase("wait_game_time", AccessLevel.ReadOnly)]
        [TestCase("set_runtime_value", AccessLevel.SceneWrite)]
        [TestCase("wait_until", AccessLevel.ReadOnly)]
        [TestCase("get_runtime_values", AccessLevel.ReadOnly)]
        [TestCase("get_runtime_errors", AccessLevel.ReadOnly)]
        [TestCase("simulate_input", AccessLevel.SceneWrite)]
        [TestCase("list_interactive_ui", AccessLevel.ReadOnly)]
        [TestCase("click_ui", AccessLevel.SceneWrite)]
        public void Tool_works_only_in_play_mode_and_has_the_access_that_it_needs(string name, AccessLevel access)
        {
            var registry = ToolRegistry.Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));

            Assert.That(registry.TryGet(name, out var tool), Is.True);
            Assert.That(tool.Access, Is.EqualTo(access));
            Assert.That(tool.Modes, Is.EqualTo(ToolModes.Play));
            Assert.That(tool.UsesUndo, Is.False);
            var refusal = Assert.Throws<ToolException>(() => ToolInvoker.CheckMode(tool, false));
            Assert.That(refusal.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refusal.Hint, Does.Contain("enter_play_mode"));
            Assert.That(() => ToolInvoker.CheckMode(tool, true), Throws.Nothing);
        }

        [Test]
        public void Wait_until_needs_a_target_a_member_and_an_operator_and_names_the_operators()
        {
            var registry = ToolRegistry.Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));
            registry.TryGet("wait_until", out var tool);

            var schema = tool.InputSchema;

            Assert.That(((JArray)schema["required"]).Select(r => (string)r), Is.EquivalentTo(new[] { "target", "member", "op" }));
            Assert.That(((JArray)schema["properties"]["op"]["enum"]).Select(o => ((string)o).ToLowerInvariant()),
                Is.EqualTo(new[] { "eq", "ne", "gt", "lt", "contains", "exists" }));
        }

        [Test]
        public void Arguments_are_bound_the_way_an_agent_writes_them()
        {
            var registry = ToolRegistry.Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));
            registry.TryGet("wait_until", out var wait);
            registry.TryGet("set_runtime_value", out var set);
            registry.TryGet("get_runtime_values", out var get);
            registry.TryGet("step_frames", out var step);

            var waitArguments = Bind(wait, "{\"target\":\"/Probe\",\"member\":\"score\",\"op\":\"gt\",\"value\":5,\"timeoutMs\":2500}");
            var absent = Bind(wait, "{\"target\":\"/Probe\",\"member\":\"score\",\"op\":\"exists\"}");
            var vector = Bind(set, "{\"target\":\"/Probe\",\"member\":\"offset\",\"value\":{\"x\":1,\"y\":2,\"z\":3}}");
            var cleared = Bind(set, "{\"target\":\"/Probe\",\"member\":\"friend\",\"value\":null}");
            var members = Bind(get, "{\"target\":\"/Probe\",\"members\":[\"score\",\"inventory.items[0]\"]}");

            Assert.That(waitArguments["op"], Is.EqualTo(WaitOperator.Gt));
            Assert.That((int)(JToken)waitArguments["value"], Is.EqualTo(5));
            Assert.That(waitArguments["timeoutMs"], Is.EqualTo(2500));
            Assert.That(absent["op"], Is.EqualTo(WaitOperator.Exists));
            Assert.That(absent["value"], Is.Null);
            Assert.That(absent["timeoutMs"], Is.EqualTo(10000));
            Assert.That(((JToken)vector["value"])["z"].Value<int>(), Is.EqualTo(3));
            Assert.That(((JToken)cleared["value"]).Type, Is.EqualTo(JTokenType.Null), "Null is a value that is written.");
            Assert.That((string[])members["members"], Is.EqualTo(new[] { "score", "inventory.items[0]" }));
            Assert.That(Assert.Throws<ToolException>(() => Bind(wait, "{\"target\":\"/Probe\",\"member\":\"score\",\"op\":\"equals\"}")).Message, Does.Contain("op"));
            Assert.That(Assert.Throws<ToolException>(() => Bind(set, "{\"target\":\"/Probe\",\"member\":\"score\"}")).Message, Does.Contain("value"));
            Assert.That(Bind(step, "{}")["count"], Is.EqualTo(1));
        }

        private static Dictionary<string, object> Bind(ToolDefinition tool, string json)
        {
            var values = ArgumentBinder.Bind(tool, JObject.Parse(json));
            return tool.Parameters.Select((p, i) => (p.Name, values[i])).ToDictionary(p => p.Name, p => p.Item2);
        }

        [Test]
        public void Tools_refuse_to_work_when_the_game_does_not_run()
        {
            var calls = new Dictionary<string, TestDelegate>
            {
                ["pause_game"] = () => PlayControlTools.PauseGame(),
                ["resume_game"] = () => PlayControlTools.ResumeGame(),
                ["step_frames"] = () => PlayControlTools.StepFrames(_context, 1),
                ["set_time_scale"] = () => PlayControlTools.SetTimeScale(1),
                ["wait_game_time"] = () => PlayControlTools.WaitGameTime(1),
                ["wait_until"] = () => RuntimeStateTools.WaitUntil(_context, "/A", "b", WaitOperator.Exists),
                ["get_runtime_values"] = () => RuntimeStateTools.GetRuntimeValues(_context, "/A", new[] { "b" }),
                ["set_runtime_value"] = () => RuntimeStateTools.SetRuntimeValue(_context, "/A", "b", 1),
                ["get_runtime_errors"] = () => RuntimeStateTools.GetRuntimeErrors()
            };

            foreach (var call in calls)
            {
                var error = Assert.Throws<ToolException>(call.Value, call.Key);
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState), call.Key);
                Assert.That(error.Message, Does.Contain(call.Key).And.Contain("Edit Mode"));
                Assert.That(error.Hint, Does.Contain("enter_play_mode"));
            }
        }

        // ----- conditions -----

        [TestCase(WaitOperator.Eq, "5", "5", true)]
        [TestCase(WaitOperator.Eq, "5", "5.0", true)]
        [TestCase(WaitOperator.Eq, "0.1", "0.10000000149011612", true)]
        [TestCase(WaitOperator.Eq, "100000", "100001", false)]
        [TestCase(WaitOperator.Eq, "5", "\"5\"", true)]
        [TestCase(WaitOperator.Eq, "\"5\"", "5", true)]
        [TestCase(WaitOperator.Eq, "\"Game Over\"", "\"Game Over\"", true)]
        [TestCase(WaitOperator.Eq, "\"Game Over\"", "\"game over\"", false)]
        [TestCase(WaitOperator.Eq, "true", "true", true)]
        [TestCase(WaitOperator.Eq, "true", "\"true\"", true)]
        [TestCase(WaitOperator.Eq, "true", "false", false)]
        [TestCase(WaitOperator.Eq, "\"Calm\"", "\"Angry\"", false)]
        [TestCase(WaitOperator.Eq, "null", "null", true)]
        [TestCase(WaitOperator.Eq, "null", null, true)]
        [TestCase(WaitOperator.Eq, "null", "0", false)]
        [TestCase(WaitOperator.Eq, "{\"destroyed\":true,\"type\":\"GameObject\"}", "null", true)]
        [TestCase(WaitOperator.Eq, "{\"id\":\"a:1\",\"name\":\"Panel\",\"type\":\"GameObject\"}", "\"Panel\"", true)]
        [TestCase(WaitOperator.Eq, "{\"id\":\"a:1\",\"name\":\"Panel\",\"type\":\"GameObject\"}", "\"a:1\"", true)]
        [TestCase(WaitOperator.Eq, "{\"id\":\"a:1\",\"name\":\"Panel\",\"type\":\"GameObject\"}", "\"Other\"", false)]
        [TestCase(WaitOperator.Eq, "{\"x\":1.0,\"y\":2.0}", "{\"x\":1,\"y\":2}", true)]
        [TestCase(WaitOperator.Eq, "{\"x\":1.0,\"y\":2.0}", "{\"x\":1,\"y\":3}", false)]
        [TestCase(WaitOperator.Eq, "[1,2,3]", "[1,2,3.0]", true)]
        [TestCase(WaitOperator.Eq, "[1,2,3]", "[1,2]", false)]
        [TestCase(WaitOperator.Ne, "5", "6", true)]
        [TestCase(WaitOperator.Ne, "5", "5", false)]
        [TestCase(WaitOperator.Ne, "null", "null", false)]
        [TestCase(WaitOperator.Ne, "3", "null", true)]
        [TestCase(WaitOperator.Gt, "5", "4", true)]
        [TestCase(WaitOperator.Gt, "5", "5", false)]
        [TestCase(WaitOperator.Gt, "5.5", "5", true)]
        [TestCase(WaitOperator.Gt, "\"Infinity\"", "5", true)]
        [TestCase(WaitOperator.Gt, "\"text\"", "5", false)]
        [TestCase(WaitOperator.Lt, "5", "6", true)]
        [TestCase(WaitOperator.Lt, "5", "5", false)]
        [TestCase(WaitOperator.Lt, "-1", "0", true)]
        [TestCase(WaitOperator.Lt, "true", "5", false)]
        [TestCase(WaitOperator.Contains, "\"You win!\"", "\"win\"", true)]
        [TestCase(WaitOperator.Contains, "\"You win!\"", "\"Win\"", false)]
        [TestCase(WaitOperator.Contains, "[1,2,3]", "2", true)]
        [TestCase(WaitOperator.Contains, "[1,2,3]", "4", false)]
        [TestCase(WaitOperator.Contains, "[\"a\",\"b\"]", "\"b\"", true)]
        [TestCase(WaitOperator.Contains, "{\"head\":1}", "\"head\"", true)]
        [TestCase(WaitOperator.Contains, "{\"head\":1}", "\"hand\"", false)]
        [TestCase(WaitOperator.Contains, "5", "5", false)]
        [TestCase(WaitOperator.Exists, "5", null, true)]
        [TestCase(WaitOperator.Exists, "0", null, true)]
        [TestCase(WaitOperator.Exists, "\"\"", null, true)]
        [TestCase(WaitOperator.Exists, "null", null, false)]
        [TestCase(WaitOperator.Exists, "{\"destroyed\":true,\"type\":\"Button\"}", null, false)]
        [TestCase(WaitOperator.Exists, "{\"id\":\"a:1\",\"name\":\"Panel\",\"type\":\"GameObject\"}", null, true)]
        public void Condition_compares_what_the_game_has_with_what_the_agent_wants(WaitOperator op, string actual, string expected, bool met)
        {
            var result = WaitCondition.Matches(op, JToken.Parse(actual), expected == null ? null : JToken.Parse(expected));

            Assert.That(result, Is.EqualTo(met));
        }

        [Test]
        public void Answers_keep_the_members_as_they_were_asked_and_null_values()
        {
            var values = new RuntimeValues
            {
                Id = "a:1", Type = "Probe", Frame = 4,
                Values = new Dictionary<string, JToken>
                {
                    ["Inventory.Items[0].count"] = 3, ["empty"] = JValue.CreateNull(), ["Boom"] = new JObject { ["error"] = "InvalidOperationException: boom" }
                }
            };
            var timedOut = new WaitResult { Met = false, LastValue = JValue.CreateNull(), WaitedMs = 300, Frame = 9 };

            var valuesJson = ToolJson.ToToken(values);
            var timedOutJson = ToolJson.ToToken(timedOut);

            Assert.That((int)valuesJson["values"]["Inventory.Items[0].count"], Is.EqualTo(3), "Keys are not turned into camelCase.");
            Assert.That(valuesJson["values"]["empty"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That((string)valuesJson["values"]["Boom"]["error"], Does.Contain("boom"));
            Assert.That(valuesJson["truncated"], Is.Null);
            Assert.That((bool)timedOutJson["met"], Is.False);
            Assert.That(timedOutJson["lastValue"]?.Type, Is.EqualTo(JTokenType.Null), "A null value is told, not left out.");
        }

        [Test]
        public void Wait_spec_comes_back_from_the_state_of_the_operation()
        {
            var state = (JObject)ToolJson.ToToken(new { Target = "/A", Component = (string)null, Member = "b.c[0]", Op = "Gt", Value = (JToken)5 });

            var spec = WaitSpec.From(state);

            Assert.That((spec.Target, spec.Component, spec.Member, spec.Op), Is.EqualTo(("/A", (string)null, "b.c[0]", WaitOperator.Gt)));
            Assert.That((int)spec.Value, Is.EqualTo(5));
            Assert.That(WaitSpec.From((JObject)ToolJson.ToToken(new { Target = "/A", Member = "b", Op = "eq" })).Value, Is.Null);
        }

        // ----- steps -----

        [Test]
        public void Stepping_that_has_run_all_frames_ends_with_the_clock_of_the_game()
        {
            StepDriver.Install(new StepJob { Id = "r1", Total = 3, Remaining = 0, Done = true });
            var completion = new StepFramesCompletion();
            var state = new JObject { ["requestId"] = "r1" };

            Assert.That(completion.TryComplete(_context, state, out var result), Is.True);

            var clock = (GameClock)result.Data;
            Assert.That(clock.Stepped, Is.EqualTo(3));
            Assert.That(StepDriver.Current, Is.Null, "The next step may begin.");
        }

        [Test]
        public void Stepping_that_is_going_on_is_waited_for()
        {
            StepDriver.Install(new StepJob { Id = "r1", Total = 3, Remaining = 2 });

            Assert.That(new StepFramesCompletion().TryComplete(_context, new JObject { ["requestId"] = "r1" }, out var result), Is.False);
            Assert.That(result, Is.Null);
            Assert.That(StepDriver.Current, Is.Not.Null);
        }

        [Test]
        public void Stepping_that_the_game_cut_short_is_a_failure_with_the_number_of_frames()
        {
            StepDriver.Install(new StepJob { Id = "r1", Total = 10, Remaining = 4, Failure = "The game ended before the frames were stepped." });

            var error = Assert.Throws<ToolException>(
                () => new StepFramesCompletion().TryComplete(_context, new JObject { ["requestId"] = "r1" }, out _));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("The game ended").And.Contain("6 of 10"));
            Assert.That(StepDriver.Current, Is.Null);
        }

        [TestCase(null)]
        [TestCase("r2")]
        public void Stepping_of_another_request_or_none_is_not_the_one_that_waits(string installed)
        {
            StepDriver.Install(installed == null ? null : new StepJob { Id = installed, Total = 1, Done = true });

            var error = Assert.Throws<ToolException>(
                () => new StepFramesCompletion().TryComplete(_context, new JObject { ["requestId"] = "r1" }, out _));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Hint, Does.Contain("step_frames"));
            Assert.That(StepDriver.Current?.Id, Is.EqualTo(installed), "A job of another request is left alone.");
        }

        [Test]
        public void Cancelled_stepping_is_forgotten_but_that_of_another_request_is_not()
        {
            StepDriver.Install(new StepJob { Id = "r1", Total = 3, Remaining = 2 });

            new StepFramesCompletion().Cancel(new JObject { ["requestId"] = "r2" });
            Assert.That(StepDriver.Current, Is.Not.Null);

            new StepFramesCompletion().Cancel(new JObject { ["requestId"] = "r1" });
            Assert.That(StepDriver.Current, Is.Null);
        }

        [Test]
        public void Stepping_survives_a_reload_of_scripts_in_SessionState()
        {
            StepDriver.Install(new StepJob { Id = "r1", Total = 7, Remaining = 5, IssuedAt = 12 });

            var text = SessionState.GetString("UnityAiBridge.step", "");

            Assert.That(JToken.DeepEquals(JObject.Parse(text), JObject.Parse("{\"Id\":\"r1\",\"Total\":7,\"Remaining\":5,\"IssuedAt\":12,\"Done\":false,\"Failure\":null}")), Is.True, text);
            StepDriver.Install(null);
            Assert.That(SessionState.GetString("UnityAiBridge.step", ""), Is.Empty);
        }

        // ----- errors of the game -----

        [Test]
        public void Errors_are_kept_in_order_and_equal_ones_in_a_row_are_counted()
        {
            RuntimeErrors.Record(LogType.Log, "not an error", "");
            RuntimeErrors.Record(LogType.Warning, "not an error", "");
            RuntimeErrors.Record(LogType.Error, "first", "at A");
            RuntimeErrors.Record(LogType.Error, "again", "at A");
            RuntimeErrors.Record(LogType.Error, "again", "at A");
            RuntimeErrors.Record(LogType.Error, "again", "at B");
            RuntimeErrors.Record(LogType.Exception, "again", "at B");
            RuntimeErrors.Record(LogType.Assert, "last", "");

            var errors = RuntimeErrors.Snapshot(false);

            Assert.That(errors.Select(e => (e.Type, e.Message, e.StackTrace, e.Count)), Is.EqualTo(new[]
            {
                ("Error", "first", "at A", 1), ("Error", "again", "at A", 2), ("Error", "again", "at B", 1),
                ("Exception", "again", "at B", 1), ("Assert", "last", "", 1)
            }));
        }

        [Test]
        public void Errors_of_the_game_start_where_the_game_started()
        {
            RuntimeErrors.Record(LogType.Error, "before", "");
            RuntimeErrors.MarkPlayStart();
            RuntimeErrors.Record(LogType.Error, "during", "");

            Assert.That(RuntimeErrors.Snapshot(true).Select(e => e.Message), Is.EqualTo(new[] { "during" }));
            Assert.That(RuntimeErrors.Snapshot(false).Select(e => e.Message), Is.EqualTo(new[] { "before", "during" }));

            RuntimeErrors.MarkPlayStart();
            Assert.That(RuntimeErrors.Snapshot(true), Is.Empty, "The next game has its own.");
        }

        [Test]
        public void Error_of_the_game_that_is_equal_to_the_last_one_before_it_belongs_to_the_game()
        {
            RuntimeErrors.Record(LogType.Exception, "same", "at A");
            RuntimeErrors.MarkPlayStart();

            RuntimeErrors.Record(LogType.Exception, "same", "at A");
            RuntimeErrors.Record(LogType.Exception, "same", "at A");

            Assert.That(RuntimeErrors.Snapshot(true).Select(e => (e.Message, e.Count)), Is.EqualTo(new[] { ("same", 2) }));
            Assert.That(RuntimeErrors.Snapshot(false).Select(e => e.Count), Is.EqualTo(new[] { 1, 2 }));
        }

        [Test]
        public void Before_a_game_the_last_errors_are_kept()
        {
            for (var i = 0; i < 300; i++)
            {
                RuntimeErrors.Record(LogType.Error, "error " + i, "");
            }

            var all = RuntimeErrors.Snapshot(false);
            Assert.That((all.Count, all[0].Message, RuntimeErrors.Dropped), Is.EqualTo((200, "error 100", 0)));
        }

        [Test]
        public void Of_many_errors_of_a_game_the_first_are_kept_and_the_later_are_counted()
        {
            RuntimeErrors.Record(LogType.Error, "old", "");
            RuntimeErrors.MarkPlayStart();
            var mark = 0L;
            for (var i = 0; i < 300; i++)
            {
                mark = i == 298 ? RuntimeErrors.Mark : mark;
                RuntimeErrors.Record(LogType.Error, "error " + i, "");
            }

            RuntimeErrors.Record(LogType.Error, "error 299", "");

            var game = RuntimeErrors.Snapshot(true);
            Assert.That((game.Count, game[0].Message, game[199].Message), Is.EqualTo((200, "error 0", "error 199")));
            Assert.That(RuntimeErrors.Dropped, Is.EqualTo(101));
            Assert.That(RuntimeErrors.Snapshot(false)[0].Message, Is.EqualTo("old"));
            Assert.That(
                RuntimeErrors.Since(mark).Select(e => (e.Message, e.Count)), Is.EqualTo(new[] { ("error 298", 1), ("error 299", 2) }),
                "An input scenario still gets its own errors.");

            RuntimeErrors.Save();
            RuntimeErrors.Reset();
            RuntimeErrors.Load();
            Assert.That((RuntimeErrors.Snapshot(true).Count, RuntimeErrors.Dropped), Is.EqualTo((200, 101)), "Also after a reload of scripts.");

            RuntimeErrors.MarkPlayStart();
            Assert.That((RuntimeErrors.Snapshot(true).Count, RuntimeErrors.Dropped), Is.EqualTo((0, 0)));
            Assert.That(RuntimeErrors.Snapshot(false).Last().Message, Is.EqualTo("error 299"));
        }

        [Test]
        public void Long_texts_of_errors_are_cut()
        {
            RuntimeErrors.Record(LogType.Error, new string('x', 5000), new string('y', 5000));

            var error = RuntimeErrors.Snapshot(false).Single();

            Assert.That(error.Message.Length, Is.EqualTo(1503));
            Assert.That(error.StackTrace.Length, Is.EqualTo(1503));
        }

        [Test]
        public void Errors_come_back_after_a_reload_of_scripts()
        {
            RuntimeErrors.Record(LogType.Error, "before", "");
            RuntimeErrors.MarkPlayStart();
            RuntimeErrors.Record(LogType.Exception, "during", "at A");
            RuntimeErrors.Record(LogType.Exception, "during", "at A");

            RuntimeErrors.Save();
            RuntimeErrors.Reset();
            Assert.That(RuntimeErrors.Snapshot(false), Is.Empty);
            RuntimeErrors.Load();

            var game = RuntimeErrors.Snapshot(true);
            Assert.That(game.Select(e => (e.Message, e.Count)), Is.EqualTo(new[] { ("during", 2) }));
            Assert.That(RuntimeErrors.Snapshot(false).Count, Is.EqualTo(2));
            Assert.That(SessionState.GetString("UnityAiBridge.runtimeErrors", ""), Is.Empty, "Read once.");
        }

        [Test]
        public void Errors_that_the_editor_logs_are_recorded_from_any_thread()
        {
            LogAssert.Expect(LogType.Error, "recorded by the hook");
            Debug.LogError("recorded by the hook");

            Assert.That(RuntimeErrors.Snapshot(false).Select(e => e.Message), Does.Contain("recorded by the hook"));
        }
    }
}
