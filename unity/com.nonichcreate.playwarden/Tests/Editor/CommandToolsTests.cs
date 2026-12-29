using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.BuiltinTools;
using Playwarden.Editor.Commands;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Sdk;
using Playwarden.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Playwarden.Editor.Tests
{
    public class CommandToolsTests
    {
        private const string PrefsKey = "Playwarden.tests.commands";

        private DispatcherHarness _bridge;
        private Dictionary<string, List<JToken>> _commands;

        // Marked in an assembly of the editor: the bridge lists it and refuses it.
        [AgentCommand("editorOnlyProbe")]
        private static void EditorOnly()
        {
        }

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(CommandTools))
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools);
            _bridge.Enqueue("r1", "list_game_commands");
            _bridge.Update(3);
            var answer = _bridge.Results.Single();
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            _commands = answer.Data["commands"].GroupBy(c => (string)c["name"]).ToDictionary(g => g.Key, g => g.ToList());
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [Test]
        public void A_name_and_a_description_come_from_the_attribute()
        {
            var command = Command("giveGold");

            Assert.That((string)command["type"], Is.EqualTo(typeof(CommandProbe).FullName));
            Assert.That((string)command["method"], Is.EqualTo("Give"));
            Assert.That((bool)command["isStatic"], Is.False);
            Assert.That((string)command["description"], Is.EqualTo("Adds gold to the player."));
            var parameter = command["parameters"].Single();
            Assert.That(((string)parameter["name"], (string)parameter["type"], (bool)parameter["optional"]), Is.EqualTo(("amount", "int", false)));
            Assert.That(parameter["default"], Is.Null);
            Assert.That(command["unsupported"], Is.Null);
            Assert.That(command["conflict"], Is.Null);
        }

        [Test]
        public void A_command_without_a_name_has_the_name_of_its_method()
        {
            var command = Command("ResetProbe");

            Assert.That((bool)command["isStatic"], Is.True);
            Assert.That(command["description"], Is.Null);
            Assert.That(command["parameters"], Is.Empty);
        }

        [Test]
        public void Optional_parameters_are_told_with_their_defaults()
        {
            var parameters = Command("spawnProbeItem")["parameters"].ToList();

            Assert.That(parameters.Select(p => (string)p["type"]), Is.EqualTo(new[] { "ProbeItem", "Vector3", "int?", "string" }));
            Assert.That(parameters.Select(p => (bool)p["optional"]), Is.All.True);
            Assert.That((string)parameters[0]["default"], Is.EqualTo("Shield"));
            Assert.That((int)parameters[2]["default"], Is.EqualTo(3));
            Assert.That(parameters[3]["default"], Is.Null);
        }

        [Test]
        public void Types_are_told_as_in_the_code()
        {
            var parameters = Command("equipProbe")["parameters"].ToList();

            Assert.That(parameters.Select(p => (string)p["type"]), Is.EqualTo(new[] { "GameObject", "ProbeOrder", "ProbeItem?", "List<int>", "int[]" }));
            Assert.That(parameters.Select(p => (bool)p["optional"]), Is.EqualTo(new[] { false, true, true, true, true }));
            Assert.That((string)parameters[2]["default"], Is.EqualTo("Shield"), "By name, not by number.");
        }

        [Test]
        public void A_command_of_a_game_is_found_in_its_own_assembly_by_its_own_attribute()
        {
            // From unity/TestProject/Assets/Game: an assembly of the player like that of a game, which the bridge knows nothing about.
            var command = Command("DoubleProbe");

            Assert.That((string)command["type"], Is.EqualTo("Playwarden.TestProject.Game.GameRules"));
            Assert.That(command["unsupported"], Is.Null);
            Assert.That(command["description"], Is.Null, "Its attribute has none.");
        }

        [Test]
        public void A_description_that_fails_is_left_out()
        {
            var command = Command("BrokenDescriptionProbe");

            Assert.That(command["description"], Is.Null);
            Assert.That(command["unsupported"], Is.Null);
        }

        [Test]
        public void Commands_with_the_same_name_are_marked_as_a_conflict()
        {
            Assert.That(_commands["twiceProbe"].Select(c => (bool?)c["conflict"]), Is.EqualTo(new bool?[] { true, true }));
        }

        [TestCase("taskProbe", "returns a task")]
        [TestCase("valueTaskProbe", "returns a task")]
        [TestCase("asyncVoidProbe", "async method")]
        [TestCase("asyncSequenceProbe", "returns an asynchronous sequence")]
        [TestCase("refReturnProbe", "returns a reference or a pointer")]
        [TestCase("coroutineProbe", "returns a coroutine")]
        [TestCase("outProbe", "ref, out or pointer parameter 'value'")]
        [TestCase("refProbe", "ref, out or pointer parameter 'value'")]
        [TestCase("pointerProbe", "ref, out or pointer parameter 'value'")]
        [TestCase("genericProbe", "generic method or class")]
        [TestCase("editorOnlyProbe", "editor assembly")]
        public void A_command_that_cannot_be_called_says_why(string name, string reason)
        {
            Assert.That((string)Command(name)["unsupported"], Is.EqualTo(reason));
        }

        [Test]
        public void A_method_without_the_attribute_is_not_a_command()
        {
            Assert.That(_commands.Values.SelectMany(c => c).Select(c => (string)c["method"]), Has.No.Member("NotMarkedProbe"));
        }

        [Test]
        public void Instances_are_not_counted_in_Edit_Mode()
        {
            Assert.That(Command("giveGold")["instances"], Is.Null);
        }

        [Test]
        public void A_command_is_not_called_in_Edit_Mode()
        {
            var probe = new GameObject("Probe").AddComponent<CommandProbe>();
            _bridge.Enqueue("r2", "run_game_command", JObject.Parse("{\"name\":\"giveGold\",\"args\":{\"amount\":5}}"));
            _bridge.Update(3);

            var answer = _bridge.Results.Last();
            Assert.That((answer.RequestId, answer.Error?.Code), Is.EqualTo(("r2", ToolErrorCodes.WrongEditorState)));
            Assert.That(answer.Error.Hint, Does.Contain("enter_play_mode"));
            Assert.That(probe.gold, Is.Zero);
            Assert.That(_bridge.Invoker.Find("run_game_command").Access, Is.EqualTo(AccessLevel.SceneWrite), "The ordinary level is enough.");
        }

        [Test]
        public void Instances_are_the_active_objects_that_are_not_hidden()
        {
            var active = new GameObject("Active").AddComponent<CommandProbe>();
            var off = new GameObject("Off").AddComponent<CommandProbe>();
            off.gameObject.SetActive(false);
            var hidden = new GameObject("Hidden") { hideFlags = HideFlags.HideAndDontSave };
            hidden.AddComponent<CommandProbe>();
            try
            {
                Assert.That(GameCommands.Instances(typeof(CommandProbe)), Is.EqualTo(new Object[] { active }));
                Assert.That(GameCommands.Instances(typeof(CommandToolsTests)), Is.Empty, "not a kind of object of Unity");
            }
            finally
            {
                Object.DestroyImmediate(hidden);
            }
        }

        private JToken Command(string name)
        {
            Assert.That(_commands.Keys, Does.Contain(name));
            return _commands[name].Single();
        }
    }
}
