using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace UnityAiBridge.Tools.UGui.Tests
{
    public class UiListenerTests : UiTestBase
    {
        private const string Screen = @"{'type': 'canvas', 'name': 'UI', 'children': [
            {'type': 'button', 'name': 'Play', 'anchor': 'topLeft', 'size': [200, 60], 'text': 'Play'},
            {'type': 'slider', 'name': 'Volume', 'anchor': 'center', 'size': [300, 30]},
            {'type': 'toggle', 'name': 'Sound', 'anchor': 'bottomLeft', 'text': 'Sound'},
            {'type': 'inputField', 'name': 'Name', 'anchor': 'bottomRight', 'text': 'Name'},
            {'type': 'dropdown', 'name': 'Quality', 'anchor': 'topRight', 'text': 'Low\nHigh'}]}";

        private UiListenerProbe _probe;

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        [SetUp]
        public void BuildScreen()
        {
            // SetUpBridge of the base class has made a new scene already.
            _probe = new GameObject("Probe").AddComponent<UiListenerProbe>();
        }

        private string Add(string target, string eventName, string method, object argument = null, string listener = "/Probe")
        {
            var args = new JObject { ["target"] = target, ["event"] = eventName, ["listener"] = listener, ["method"] = method };
            if (argument != null)
            {
                args["argument"] = JToken.FromObject(argument);
            }

            var id = Ok("add_ui_listener", args, out var data);
            LastResult = data;
            return id;
        }

        private JToken LastResult { get; set; }

        private string Refuse(string target, string eventName, string method, object argument, string code, params string[] parts)
        {
            var args = new JObject { ["target"] = target, ["event"] = eventName, ["listener"] = "/Probe", ["method"] = method };
            if (argument != null)
            {
                args["argument"] = JToken.FromObject(argument);
            }

            return Fails("add_ui_listener", args, code, parts);
        }

        private static (int Mode, string Method, Object Target) Stored(UnityEventBase ev, int index)
        {
            return (-1, ev.GetPersistentMethodName(index), ev.GetPersistentTarget(index));
        }

        // The mode, as the Inspector stores it: 0 for the value of the event, 1 for nothing, 2 to 6 for a fixed value.
        private static int ModeOf(Component owner, string property, int index)
        {
            var calls = new SerializedObject(owner).FindProperty(property).FindPropertyRelative("m_PersistentCalls.m_Calls");
            return calls.GetArrayElementAtIndex(index).FindPropertyRelative("m_Mode").intValue;
        }

        private static SerializedProperty ArgumentsOf(Component owner, string property, int index)
        {
            return new SerializedObject(owner).FindProperty(property).FindPropertyRelative("m_PersistentCalls.m_Calls").GetArrayElementAtIndex(index).FindPropertyRelative("m_Arguments");
        }

        [Test]
        public void Button_gets_a_call_without_a_value()
        {
            Build(Screen);

            var id = Add("/UI/Play", "onClick", "Click");

            var button = At<Button>("UI/Play");
            Assert.That(button.onClick.GetPersistentEventCount(), Is.EqualTo(1));
            Assert.That(Stored(button.onClick, 0).Target, Is.EqualTo(_probe));
            Assert.That(Stored(button.onClick, 0).Method, Is.EqualTo("Click"));
            Assert.That(ModeOf(button, "m_OnClick", 0), Is.EqualTo(1));
            Assert.That((bool)LastResult["alreadyExists"], Is.False);
            Assert.That((int)LastResult["listenerCount"], Is.EqualTo(1));
            Assert.That((string)LastResult["arguments"], Is.EqualTo("none"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            Assert.That(id, Is.Not.Null);
        }

        [Test]
        public void Method_with_the_type_of_the_event_gets_its_value()
        {
            Build(Screen);

            Add("/UI/Volume", "onValueChanged", "SetValue");
            Add("/UI/Sound", "onValueChanged", "SetFlag");

            var slider = At<Slider>("UI/Volume");
            Assert.That(slider.onValueChanged.GetPersistentMethodName(0), Is.EqualTo("SetValue"));
            Assert.That(ModeOf(slider, "m_OnValueChanged", 0), Is.EqualTo(0));
            Assert.That(At<Toggle>("UI/Sound").onValueChanged.GetPersistentMethodName(0), Is.EqualTo("SetFlag"));
            Assert.That((string)LastResult["arguments"], Is.EqualTo("event"));
        }

        [Test]
        public void Fixed_values_of_every_type_are_stored_with_their_mode()
        {
            Build(Screen);
            var button = At<Button>("UI/Play");

            Add("/UI/Play", "onClick", "SetCount", 5);
            Add("/UI/Play", "onClick", "Say", "hello");
            Add("/UI/Play", "onClick", "SetFlag", true);
            Add("/UI/Play", "onClick", "SetValue", 2.5);
            Add("/UI/Play", "onClick", "Show", "/UI");

            Assert.That(Enumerable.Range(0, 5).Select(i => ModeOf(button, "m_OnClick", i)), Is.EqualTo(new[] { 3, 5, 6, 4, 2 }));
            Assert.That(ArgumentsOf(button, "m_OnClick", 0).FindPropertyRelative("m_IntArgument").intValue, Is.EqualTo(5));
            Assert.That(ArgumentsOf(button, "m_OnClick", 1).FindPropertyRelative("m_StringArgument").stringValue, Is.EqualTo("hello"));
            Assert.That(ArgumentsOf(button, "m_OnClick", 2).FindPropertyRelative("m_BoolArgument").boolValue, Is.True);
            Assert.That(ArgumentsOf(button, "m_OnClick", 3).FindPropertyRelative("m_FloatArgument").floatValue, Is.EqualTo(2.5f));
            Assert.That(ArgumentsOf(button, "m_OnClick", 4).FindPropertyRelative("m_ObjectArgument").objectReferenceValue, Is.EqualTo(At("UI").gameObject));
        }

        [Test]
        public void Same_call_is_not_added_twice_but_another_value_is()
        {
            Build(Screen);
            var button = At<Button>("UI/Play");
            Add("/UI/Play", "onClick", "SetCount", 5);

            Add("/UI/Play", "onClick", "SetCount", 5);
            Assert.That((bool)LastResult["alreadyExists"], Is.True);
            Assert.That((int)LastResult["listenerCount"], Is.EqualTo(1));
            Assert.That(button.onClick.GetPersistentEventCount(), Is.EqualTo(1));

            Add("/UI/Play", "onClick", "SetCount", 6);
            Assert.That((bool)LastResult["alreadyExists"], Is.False);
            Assert.That(button.onClick.GetPersistentEventCount(), Is.EqualTo(2));

            Add("/UI/Play", "onClick", "Click");
            Add("/UI/Play", "onClick", "Click");
            Assert.That((bool)LastResult["alreadyExists"], Is.True);
            Assert.That(button.onClick.GetPersistentEventCount(), Is.EqualTo(3));
        }

        [Test]
        public void Duplicate_call_changes_nothing_and_is_not_marked_as_a_change()
        {
            Build(Screen);
            Add("/UI/Play", "onClick", "Click");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");

            Add("/UI/Play", "onClick", "Click");

            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void Overloads_are_chosen_by_the_type_of_the_value()
        {
            Build(Screen);
            var button = At<Button>("UI/Play");

            Add("/UI/Play", "onClick", "Overload", 3);
            Add("/UI/Play", "onClick", "Overload", 3.5);

            Assert.That(ModeOf(button, "m_OnClick", 0), Is.EqualTo(3));
            Assert.That(ModeOf(button, "m_OnClick", 1), Is.EqualTo(4));
        }

        [Test]
        public void Overload_that_takes_the_value_of_the_event_is_preferred()
        {
            Build(Screen);

            Add("/UI/Volume", "onValueChanged", "Refresh");
            Assert.That((string)LastResult["arguments"], Is.EqualTo("event"));
            Assert.That(ModeOf(At<Slider>("UI/Volume"), "m_OnValueChanged", 0), Is.EqualTo(0));

            Add("/UI/Play", "onClick", "Refresh");
            Assert.That((string)LastResult["arguments"], Is.EqualTo("none"), "A click has no value.");

            // Both take what the path leads to.
            var hint = Refuse("/UI/Play", "onClick", "Pick", "/UI", ToolErrorCodes.AmbiguousObject, "Pick(GameObject)", "Pick(Transform)");
            Assert.That(hint, Does.Contain("another name").And.Not.Contain("'listener'"));
        }

        [Test]
        public void Event_that_is_saved_under_another_name_gets_its_listener_once()
        {
            Build(Screen);
            var owner = _probe.gameObject.AddComponent<UiEventProbe>();
            foreach (var (name, property) in new[] { ("Hit", "_whenHit"), ("Healed", "_group.First") })
            {
                Add("/Probe", name, "Click");
                Assert.That((bool)LastResult["alreadyExists"], Is.False, name);
                Assert.That(ModeOf(owner, property, 0), Is.EqualTo(1));

                Add("/Probe", name, "Click");
                Assert.That((bool)LastResult["alreadyExists"], Is.True, name);
                Assert.That((int)LastResult["listenerCount"], Is.EqualTo(1));
            }
        }

        [Test]
        public void Event_that_Unity_does_not_save_is_refused()
        {
            Build(Screen);
            var owner = _probe.gameObject.AddComponent<UiEventProbe>();
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");

            // The same listener in an event that is saved must not be taken for it.
            for (var i = 0; i < 2; i++)
            {
                var hint = Refuse("/Probe", "Lost", "Click", null, ToolErrorCodes.InvalidArguments, "'Lost'", "not saved", "Nothing was changed");
                Assert.That(hint, Does.Contain("SerializeField").And.Contain("AddListener"));
                Assert.That(owner.Lost.GetPersistentEventCount(), Is.Zero);
                Assert.That(SceneManager.GetActiveScene().isDirty, Is.EqualTo(i > 0));
                Add("/Probe", "Hit", "Click");
            }
        }

        [Test]
        public void Listener_that_is_switched_off_in_the_inspector_is_told()
        {
            Build(Screen);
            Add("/UI/Play", "onClick", "Click");
            Assert.That(LastResult["note"], Is.Null);
            var button = At<Button>("UI/Play");
            button.onClick.SetPersistentListenerState(0, UnityEventCallState.Off);

            Add("/UI/Play", "onClick", "Click");

            Assert.That((bool)LastResult["alreadyExists"], Is.True);
            var note = (string)LastResult["note"];
            Assert.That(note, Does.Contain("Off").And.Contain("'m_OnClick.m_PersistentCalls.m_Calls[0].m_CallState'"));
        }

        [Test]
        public void Property_is_set_by_its_name()
        {
            Build(Screen);

            Add("/UI/Play", "onClick", "Caption", "Go");

            Assert.That(At<Button>("UI/Play").onClick.GetPersistentMethodName(0), Is.EqualTo("set_Caption"));
        }

        [Test]
        public void Methods_of_the_game_object_itself_can_be_called()
        {
            Build(Screen);

            Add("/UI/Play", "onClick", "SetActive", false, "/UI/Volume");

            var button = At<Button>("UI/Play");
            Assert.That(button.onClick.GetPersistentTarget(0), Is.EqualTo(At("UI/Volume").gameObject));
            Assert.That(button.onClick.GetPersistentMethodName(0), Is.EqualTo("SetActive"));
        }

        [Test]
        public void Target_can_be_the_component_and_other_events_are_found_by_name()
        {
            Build(Screen);
            var field = At<TMPro.TMP_InputField>("UI/Name");
            var dropdown = At<TMPro.TMP_Dropdown>("UI/Quality");

            Add("/UI/Name", "onEndEdit", "Say");
            Add(Component_Id(dropdown), "ONVALUECHANGED", "SetCount");

            Assert.That(field.onEndEdit.GetPersistentMethodName(0), Is.EqualTo("Say"));
            Assert.That(dropdown.onValueChanged.GetPersistentMethodName(0), Is.EqualTo("SetCount"));
        }

        private string Component_Id(Component component)
        {
            return new UnityAiBridge.Editor.Objects.ObjectResolver(UnityAiBridge.Editor.EditorSession.Id).GetId(component);
        }

        [Test]
        public void Wrong_calls_are_refused_with_the_reason_and_nothing_changes()
        {
            Build(Screen);
            var button = At<Button>("UI/Play");

            Refuse("/UI/Play", "onClick", "SetCount", null, ToolErrorCodes.InvalidArguments, "needs a value", "'argument'");
            Refuse("/UI/Play", "onClick", "SetCount", "five", ToolErrorCodes.InvalidArguments, "whole number");
            Refuse("/UI/Play", "onClick", "SetCount", 2.5, ToolErrorCodes.InvalidArguments, "whole number");
            Refuse("/UI/Play", "onClick", "Click", 5, ToolErrorCodes.InvalidArguments, "takes nothing");
            Refuse("/UI/Play", "onClick", "TwoValues", 5, ToolErrorCodes.InvalidArguments, "one parameter");
            Refuse("/UI/Play", "onClick", "Returns", null, ToolErrorCodes.InvalidArguments, "returns Int32");
            Refuse("/UI/Play", "onClick", "SetValue", null, ToolErrorCodes.InvalidArguments, "needs a value");
            var material = Folder + "/Wall.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("UI/Default")), material);
            Refuse("/UI/Play", "onClick", "Show", material, ToolErrorCodes.InvalidArguments, "not an object of the type GameObject");
            Assert.That(
                Refuse("/UI/Play", "onClick", "Static", null, ToolErrorCodes.ObjectNotFound, "no public method"),
                Does.Contain("Some of its methods").And.Contain("UiListenerProbe.Click"));
            Refuse("/UI/Play", "onClick", "Missing", null, ToolErrorCodes.ObjectNotFound, "no public method 'Missing'");
            Assert.That(Refuse("/UI/Play", "onClouck", "Click", null, ToolErrorCodes.ObjectNotFound, "no event"), Does.Contain("Button.onClick"));
            Refuse("/UI/Volume", "onValueChanged", "SetCount", null, ToolErrorCodes.InvalidArguments, "event passes Single");
            Refuse("/Probe", "onClick", "Click", null, ToolErrorCodes.ObjectNotFound, "no event");
            Refuse("/Nothing", "onClick", "Click", null, ToolErrorCodes.ObjectNotFound);

            Assert.That(button.onClick.GetPersistentEventCount(), Is.Zero);
            Assert.That(At<Slider>("UI/Volume").onValueChanged.GetPersistentEventCount(), Is.Zero);
        }

        [Test]
        public void Two_components_with_the_method_are_ambiguous_until_one_is_named()
        {
            Build(Screen);
            var second = _probe.gameObject.AddComponent<UiListenerProbe>();

            Refuse("/UI/Play", "onClick", "Click", null, ToolErrorCodes.AmbiguousObject, "fits more than once");
            Add("/UI/Play", "onClick", "Click", null, Component_Id(second));

            Assert.That(At<Button>("UI/Play").onClick.GetPersistentTarget(0), Is.EqualTo(second));
        }

        [Test]
        public void Listener_in_another_scene_is_refused()
        {
            Build(Screen);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");
            var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            new GameObject("OtherProbe").AddComponent<UiListenerProbe>();
            SceneManager.SetActiveScene(SceneManager.GetSceneAt(0));

            Fails("add_ui_listener", new JObject { ["target"] = "/UI/Play", ["event"] = "onClick", ["listener"] = "/OtherProbe", ["method"] = "Click" }, ToolErrorCodes.InvalidArguments, "another scene");

            Assert.That(At<Button>("UI/Play").onClick.GetPersistentEventCount(), Is.Zero);
            EditorSceneManager.CloseScene(other, true);
        }

        [Test]
        public void Listener_goes_back_with_one_undo()
        {
            Build(Screen);

            var id = Add("/UI/Play", "onClick", "SetCount", 5);
            Assert.That(At<Button>("UI/Play").onClick.GetPersistentEventCount(), Is.EqualTo(1));
            Revert(id);

            Assert.That(At<Button>("UI/Play").onClick.GetPersistentEventCount(), Is.Zero);
        }

        [Test]
        public void Listener_can_be_added_inside_of_a_prefab_file()
        {
            var path = Folder + "/Window.prefab";
            var source = new GameObject("Window", typeof(RectTransform), typeof(UiListenerProbe));
            PrefabUtility.SaveAsPrefabAsset(source, path);
            Object.DestroyImmediate(source);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Empty.unity");
            Build("{'type': 'button', 'name': 'Close', 'text': 'X'}", path + "#/Window");

            Add(path + "#/Window/Close", "onClick", "SetCount", 7, path + "#/Window");

            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var button = asset.transform.Find("Close").GetComponent<Button>();
            Assert.That(button.onClick.GetPersistentEventCount(), Is.EqualTo(1));
            Assert.That(button.onClick.GetPersistentTarget(0), Is.EqualTo(asset.GetComponent<UiListenerProbe>()));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void Tool_changes_the_scene_and_works_only_in_edit_mode()
        {
            var tool = Candidates().Select(c => c.Item2).Single(t => t.Name == "add_ui_listener");

            Assert.That(tool.Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit));
        }
    }
}
