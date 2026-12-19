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
            for (var i = 0; i < 5; i++)
            {
                yield return null;
            }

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
            for (var i = 0; i < 5; i++)
            {
                yield return null;
            }

            Assert.That(EventSystem.current.currentInputModule, Is.InstanceOf<InputSystemUIInputModule>());

            var dropdown = At<TMP_Dropdown>("UI/Quality");
            yield return Click("/UI/Quality");
            var items = At("UI/Quality/Dropdown List").GetComponentsInChildren<Toggle>();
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
