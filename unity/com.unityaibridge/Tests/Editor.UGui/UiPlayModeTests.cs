using System.Collections;
using System.Linq;
using NUnit.Framework;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace UnityAiBridge.Tools.UGui.Tests
{
    /// <summary>What build_ui makes has to work in the game, not only to have the right components.</summary>
    public class UiPlayModeTests : UiTestBase
    {
        private EnterPlayModeOptions _options;
        private bool _optionsEnabled;
        private int _clicks;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            // A script that an earlier test has left or removed still waits for its reload: it would come in the middle of the game and break the run.
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            yield return TmpTestResources.Import();
        }

        [TearDown]
        public void TearDown()
        {
            // The game, which the base class ends after this, has started already.
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
        }

        [UnityTest]
        public IEnumerator Listener_of_a_button_calls_its_method_when_the_button_is_pressed()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [
                {'type': 'button', 'name': 'Play', 'anchor': 'bottomLeft', 'text': 'Play'},
                {'type': 'slider', 'name': 'Volume', 'anchor': 'topLeft', 'size': [200, 20]}]}");
            new GameObject("Probe").AddComponent<UnityAiBridge.Tests.Components.UiListenerProbe>();
            foreach (var (method, argument) in new (string, object)[] { ("Click", null), ("SetCount", 5), ("Say", "hi") })
            {
                var args = new Newtonsoft.Json.Linq.JObject { ["target"] = "/UI/Play", ["event"] = "onClick", ["listener"] = "/Probe", ["method"] = method };
                if (argument != null)
                {
                    args["argument"] = Newtonsoft.Json.Linq.JToken.FromObject(argument);
                }

                Ok("add_ui_listener", args, out _);
            }

            Ok("add_ui_listener", Newtonsoft.Json.Linq.JObject.FromObject(new { target = "/UI/Volume", @event = "onValueChanged", listener = "/Probe", method = "SetValue" }), out _);

            yield return new EnterPlayMode(false);
            yield return WaitForInputModule();

            var probe = Object.FindFirstObjectByType<UnityAiBridge.Tests.Components.UiListenerProbe>();
            yield return Click("/UI/Play");
            Assert.That(probe.Clicks, Is.EqualTo(1));
            Assert.That(probe.LastCount, Is.EqualTo(5));
            Assert.That(probe.LastText, Is.EqualTo("hi"));

            // A click into the middle of a slider puts its handle there.
            yield return Click("/UI/Volume");
            Assert.That(At<Slider>("UI/Volume").value, Is.EqualTo(0.5f).Within(0.02f));
            Assert.That(probe.LastValue, Is.EqualTo(At<Slider>("UI/Volume").value));
        }

        [UnityTest]
        public IEnumerator Built_elements_work_in_the_game()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [
                {'type': 'dropdown', 'name': 'Quality', 'anchor': 'topLeft', 'text': 'Low\nMiddle\nHigh'},
                {'type': 'button', 'name': 'Play', 'anchor': 'bottomLeft', 'text': 'Play'}]}");

            yield return new EnterPlayMode(false);
            yield return WaitForInputModule();

            Assert.That(EventSystem.current.currentInputModule, Is.InstanceOf<InputSystemUIInputModule>());

            var dropdown = At<TMP_Dropdown>("UI/Quality");
            yield return Click("/UI/Quality");
            yield return WaitFor(() => ListItems("UI/Quality").Length == 3, "The list of the dropdown has not opened", () => $"{ListItems("UI/Quality").Length} items.");
            var items = ListItems("UI/Quality");
            Assert.That(items.Select(i => i.GetComponentInChildren<TMP_Text>().text), Is.EqualTo(new[] { "Low", "Middle", "High" }));
            yield return Click("/UI/Quality/Dropdown List/Viewport/Content/" + items[2].name);
            Assert.That(dropdown.value, Is.EqualTo(2));
            Assert.That(dropdown.captionText.text, Is.EqualTo("High"));

            var clicks = 0;
            var button = At<Button>("UI/Play");
            button.onClick.AddListener(() => clicks++);
            yield return Click("/UI/Play");
            Assert.That(clicks, Is.EqualTo(1));
        }

        // The event system takes its input module in its first update, which may come some frames after the game has started.
        private static IEnumerator WaitForInputModule()
        {
            yield return WaitFor(
                () => EventSystem.current != null && EventSystem.current.currentInputModule != null && EventSystem.current.currentInputModule.isActiveAndEnabled,
                "The game has no event system with an active input module",
                () => EventSystem.current == null
                    ? "EventSystem.current is null."
                    : $"EventSystem '{EventSystem.current.name}', module: {(EventSystem.current.currentInputModule == null ? "none" : EventSystem.current.currentInputModule.GetType().Name)}.");
        }

        // Game frames, not seconds or steps of the test: a busy machine is slow, and an editor update does not always move the game on.
        // The time limit is for a game that does not move at all.
        private static IEnumerator WaitFor(System.Func<bool> condition, string what, System.Func<string> state)
        {
            const int frames = 120;
            var first = Time.frameCount;
            var end = System.DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                var passed = Time.frameCount - first;
                if (passed >= frames || System.DateTime.UtcNow >= end)
                {
                    Assert.Fail($"{what} after {passed} frames of the game. {state()}");
                }

                yield return null;
            }
        }

        // The items of the open list of a dropdown; none while it is closed. The template item is inactive and not counted.
        private static Toggle[] ListItems(string dropdown)
        {
            var list = At(dropdown).Find("Dropdown List");
            return list == null ? new Toggle[0] : list.GetComponentsInChildren<Toggle>();
        }

        // Through the virtual mouse, the input module and the raycaster, as the player does it.
        private IEnumerator Click(string path)
        {
            var id = "click-" + ++_clicks;
            Bridge.Enqueue(id, "click_ui", Newtonsoft.Json.Linq.JObject.FromObject(new { target = path }));
            for (var end = System.DateTime.UtcNow.AddSeconds(20); Bridge.Results.All(r => r.RequestId != id) && System.DateTime.UtcNow < end;)
            {
                Bridge.Update();
                yield return null;
            }

            var result = Bridge.Results.Single(r => r.RequestId == id);
            Assert.That(result.Ok, Is.True, path + ": " + result.Error?.Message);
            Assert.That((bool)result.Data["clicked"], Is.True, result.Data.ToString());
        }
    }
}
