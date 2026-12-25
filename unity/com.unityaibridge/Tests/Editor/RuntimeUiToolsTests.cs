using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TMPro;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityAiBridge.Tools.InputBackend;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// list_interactive_ui and click_ui against a real game, entered by the test as in <see cref="InputToolsTests"/>. The clicks go through
    /// the virtual mouse, so what the tests count is what a button of a game would count.
    /// </summary>
    [Category("Slow")]
    public class RuntimeUiToolsTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private IInputBackend _backend;
        private Func<InputDevice, bool> _isReal;
        private string _settings;
        private int _requests;
        private readonly List<Object> _made = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _backend = InputBackends.Current;
            _isReal = InputTakeover.IsReal;
            _settings = Settings();
            _requests = 0;
            RuntimeErrors.Reset();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Probe").AddComponent<InputProbe>();
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.transform.position = new Vector3(0, 0, -10);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                Time.timeScale = 1;
                yield return new ExitPlayMode();
            }

            foreach (var made in _made.Where(m => m != null))
            {
                Object.DestroyImmediate(made);
            }

            _made.Clear();
            InputBackends.Register(_backend);
            InputTakeover.IsReal = _isReal;
            RuntimeErrors.Reset();
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(Settings(), Is.EqualTo(_settings), "The settings of the Input System are as before the game.");
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("AIBridge")), Is.Empty);
            Assert.That(InputTakeover.Active, Is.False);
            Assert.That(InputScenario.Current, Is.Null);
        }

        // ----- uGUI: what the player sees -----

        [UnityTest]
        public IEnumerator List_describes_a_button_the_way_the_player_sees_it()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "  Play\n now ", new Vector2(80, -60), new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context());

            var size = Handles.GetMainGameViewSize();
            var element = list.Elements.Single();
            Assert.That((element.Path, element.System, element.Kind, element.Text), Is.EqualTo(("/Canvas/Play", "ugui", "button", "Play now")));
            Assert.That((element.Interactable, element.Clickable), Is.EqualTo((true, true)));
            Assert.That((element.BlockedBy, element.Note), Is.EqualTo(((string)null, (string)null)));
            Assert.That(element.Id, Is.Not.Empty);
            Assert.That(element.Rect.X, Is.EqualTo(size.x / 2 + 80 - 80).Within(1));
            Assert.That(element.Rect.Y, Is.EqualTo(size.y / 2 - 60 - 15).Within(1));
            Assert.That((element.Rect.Width, element.Rect.Height), Is.EqualTo((160, 30)));
            Assert.That((list.Total, list.ClicksWork, list.Note), Is.EqualTo((1, true, (string)null)));
            Assert.That((list.EventSystem.EventSystem, list.EventSystem.Module, list.EventSystem.InputSystem), Is.EqualTo(("Events", "InputSystemUIInputModule", true)));
            Assert.That((list.ScreenWidth, list.ScreenHeight), Is.EqualTo((Mathf.RoundToInt(size.x), Mathf.RoundToInt(size.y))));
        }

        [UnityTest]
        public IEnumerator Kinds_and_labels_of_the_elements_come_from_their_class_and_their_text()
        {
            var canvas = CanvasWithEvents();
            AddSelectable<Toggle>(canvas, "Sound", new Vector2(0, 100));
            AddSelectable<Slider>(canvas, "Volume", new Vector2(0, 50));
            var field = AddSelectable<InputField>(canvas, "Name", new Vector2(0, 0));
            var fieldText = new GameObject("Text", typeof(RectTransform), typeof(Text));
            fieldText.transform.SetParent(field.transform, false);
            field.GetComponent<InputField>().textComponent = fieldText.GetComponent<Text>();
            var custom = AddButton(canvas, "Custom", "", new Vector2(0, -50), new Vector2(160, 30));
            var mesh = new GameObject("Mesh", typeof(RectTransform));
            mesh.transform.SetParent(custom.transform, false);
            Stretch((RectTransform)mesh.transform);
            mesh.AddComponent<FakeTextMeshProUGUI>().text = "<b>Mesh</b>  Pro";
            AddSelectable<Selectable>(canvas, "Plain", new Vector2(0, -100));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context());

            var kinds = list.Elements.ToDictionary(e => e.Path, e => (e.Kind, e.Text));
            Assert.That(kinds["/Canvas/Sound"].Kind, Is.EqualTo("toggle"));
            Assert.That(kinds["/Canvas/Volume"].Kind, Is.EqualTo("slider"));
            Assert.That(kinds["/Canvas/Name"].Kind, Is.EqualTo("inputField"));
            Assert.That(kinds["/Canvas/Plain"].Kind, Is.EqualTo("selectable"));
            Assert.That(kinds["/Canvas/Custom"], Is.EqualTo(("button", "<b>Mesh</b> Pro")), "The text of TextMesh Pro is read by the name of its class.");
        }

        [UnityTest]
        public IEnumerator Click_presses_the_button_with_the_virtual_mouse_in_the_middle_of_it()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", new Vector2(80, -60), new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);
            var probe = GameObject.Find("Probe").GetComponent<InputProbe>();
            var outcome = new Outcome();

            yield return Click(outcome, "/Canvas/Play");

            Assert.That(outcome.Error, Is.Null);
            var result = outcome.Click;
            var size = Handles.GetMainGameViewSize();
            Assert.That((result.Clicked, result.Stopped, result.Path, result.Kind, result.Text), Is.EqualTo((true, (string)null, "/Canvas/Play", "button", "Play")));
            Assert.That(clicks, Is.EqualTo(1));
            Assert.That(result.X, Is.EqualTo(size.x / 2 + 80).Within(1));
            Assert.That(result.Y, Is.EqualTo(size.y / 2 - 60).Within(1));
            Assert.That(probe.mouse.Count, Is.EqualTo(2), "A press and a release of a mouse that is not the real one.");
            Assert.That(probe.pointer, Is.EqualTo(new Vector2(result.X, result.Y)));
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.Frame, Is.GreaterThan(0));
        }

        [UnityTest]
        public IEnumerator Second_click_at_the_same_place_arrives_although_the_user_has_moved_the_mouse_in_between()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            InputTakeover.IsReal = device => device.name.StartsWith("Real");
            var mouse = InputSystem.AddDevice<Mouse>("RealMouse");
            try
            {
                yield return new EnterPlayMode(false);
                var clicks = 0;
                GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);
                yield return Updates(3);
                yield return Click(new Outcome(), "/Canvas/Play");
                InputTakeover.WithFocus(() =>
                {
                    InputSystem.QueueStateEvent(mouse, new UnityEngine.InputSystem.LowLevel.MouseState { position = new Vector2(3, 3) });
                    InputSystem.Update();
                });
                yield return Updates(3);

                var second = new Outcome();
                yield return Click(second, "/Canvas/Play");

                Assert.That(second.Click.Clicked, Is.True, second.Click.Stopped);
                Assert.That(clicks, Is.EqualTo(2));
            }
            finally
            {
                InputSystem.RemoveDevice(mouse);
            }
        }

        [UnityTest]
        public IEnumerator Click_takes_the_id_of_the_object_and_a_label_of_the_button_reaches_the_button()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            var button = GameObject.Find("Play");
            button.GetComponent<Button>().onClick.AddListener(() => clicks++);
            var id = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single().Id;
            var outcome = new Outcome();

            yield return Click(outcome, id);
            var label = new Outcome();
            yield return Click(label, "/Canvas/Play/Label");

            Assert.That(outcome.Error, Is.Null);
            Assert.That(label.Error, Is.Null);
            Assert.That(clicks, Is.EqualTo(2));
            Assert.That(label.Click.Kind, Is.EqualTo("element"), "The label is not a Selectable, but it is a part of the button.");
        }

        [UnityTest]
        public IEnumerator Button_under_a_transparent_panel_is_blocked_and_the_click_names_the_panel()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            var dim = new GameObject("Dim", typeof(RectTransform), typeof(Image));
            dim.transform.SetParent(canvas.transform, false);
            Stretch((RectTransform)dim.transform);
            dim.GetComponent<Image>().color = new Color(0, 0, 0, 0);
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);

            var listed = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();
            var refused = Refused("/Canvas/Play");

            Assert.That((listed.Clickable, listed.Interactable, listed.BlockedBy), Is.EqualTo((false, true, "/Canvas/Dim")));
            Assert.That(listed.Note, Does.Contain("covered by '/Canvas/Dim'"));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(refused.Message, Does.Contain("'/Canvas/Play'").And.Contain("/Canvas/Dim"));
            Assert.That(refused.Hint, Does.Contain("list_interactive_ui"));
            Assert.That(RuntimeUiTools.ListInteractiveUi(Context(), clickableOnly: true).Elements, Is.Empty);
            Assert.That(InputScenario.Current, Is.Null, "Nothing was started.");

            // The refusal is not a false alarm: a click that is played anyway really does not reach the button.
            var forced = new Outcome();
            var context = Context();
            yield return Complete(
                InputTools.SimulateInput(context, new[] { new InputStep { Kind = InputStepKind.MouseClick, Target = "/Canvas/Play" } }), context, forced);
            Assert.That(forced.Error, Is.Null);
            Assert.That(clicks, Is.Zero, "The transparent panel took the click.");

            // The panel that does not take clicks is no cover: the same click now reaches the button.
            dim.GetComponent<Image>().raycastTarget = false;
            var outcome = new Outcome();
            yield return Click(outcome, "/Canvas/Play");

            Assert.That(outcome.Error, Is.Null);
            Assert.That(clicks, Is.EqualTo(1));
            Assert.That(RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single().BlockedBy, Is.Null);
        }

        [UnityTest]
        public IEnumerator Button_in_front_of_another_one_covers_it_and_a_sibling_beside_it_does_not()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Back", "Back", Vector2.zero, new Vector2(160, 60));
            AddButton(canvas, "Front", "Front", Vector2.zero, new Vector2(60, 30));
            AddButton(canvas, "Beside", "Beside", new Vector2(0, -100), new Vector2(60, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context()).Elements.ToDictionary(e => e.Path);

            Assert.That(list["/Canvas/Back"].BlockedBy, Is.EqualTo("/Canvas/Front/Label"));
            Assert.That(list["/Canvas/Front"].Clickable, Is.True);
            Assert.That(list["/Canvas/Beside"].Clickable, Is.True);
        }

        [UnityTest]
        public IEnumerator Disabled_button_and_button_in_an_inactive_parent_are_refused_and_say_why()
        {
            var canvas = CanvasWithEvents();
            var disabled = AddButton(canvas, "Disabled", "Off", new Vector2(0, 100), new Vector2(160, 30));
            disabled.GetComponent<Button>().interactable = false;
            var grouped = AddButton(canvas, "Grouped", "Group", new Vector2(0, 50), new Vector2(160, 30));
            grouped.AddComponent<CanvasGroup>().interactable = false;
            var hidden = AddButton(canvas, "Hidden", "Hidden", new Vector2(0, 0), new Vector2(160, 30));
            hidden.SetActive(false);
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context()).Elements.ToDictionary(e => e.Path);
            var off = Refused("/Canvas/Disabled");
            var group = Refused("/Canvas/Grouped");

            Assert.That(list.Keys, Is.EquivalentTo(new[] { "/Canvas/Disabled", "/Canvas/Grouped" }), "What the player does not see is not listed.");
            Assert.That((list["/Canvas/Disabled"].Interactable, list["/Canvas/Disabled"].Clickable), Is.EqualTo((false, false)));
            Assert.That(off.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(off.Message, Does.Contain("not interactable"));
            Assert.That(group.Message, Does.Contain("not interactable"));
            var inactive = Refused("/Canvas/Hidden");
            Assert.That(inactive.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(inactive.Message, Does.Contain("not active"));
        }

        [UnityTest]
        public IEnumerator Button_clipped_by_a_mask_or_off_the_screen_cannot_be_clicked()
        {
            var canvas = CanvasWithEvents();
            var clip = new GameObject("Clip", typeof(RectTransform), typeof(RectMask2D));
            clip.transform.SetParent(canvas.transform, false);
            var clipRect = (RectTransform)clip.transform;
            clipRect.sizeDelta = new Vector2(200, 60);
            clipRect.anchoredPosition = new Vector2(0, 100);
            AddButton(clip.GetComponent<RectTransform>(), "Scrolled", "Scrolled", new Vector2(0, -150), new Vector2(160, 30));
            AddButton(canvas, "Far", "Far", new Vector2(10000, 0), new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context()).Elements.ToDictionary(e => e.Path);
            var clipped = Refused("/Canvas/Clip/Scrolled");
            var far = Refused("/Canvas/Far");

            Assert.That(list.Keys, Is.EqualTo(new[] { "/Canvas/Clip/Scrolled" }), "A button outside the screen is not listed.");
            Assert.That(list["/Canvas/Clip/Scrolled"].Clickable, Is.False);
            Assert.That(list["/Canvas/Clip/Scrolled"].Note, Does.Contain("clipped"));
            Assert.That((clipped.Code, far.Code), Is.EqualTo((ToolErrorCodes.UiBlocked, ToolErrorCodes.UiBlocked)));
            Assert.That(clipped.Message, Does.Contain("clipped"));
            Assert.That(far.Message, Does.Contain("not on the screen"));
        }

        [UnityTest]
        public IEnumerator Long_lists_are_paged_and_can_be_filtered_by_text()
        {
            var canvas = CanvasWithEvents();
            for (var i = 0; i < 60; i++)
            {
                AddButton(canvas, "Level " + i, "Level " + i, new Vector2(((i % 10) - 5) * 6, ((i / 10) - 3) * 6), new Vector2(4, 4));
            }

            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var first = RuntimeUiTools.ListInteractiveUi(Context());
            var second = RuntimeUiTools.ListInteractiveUi(Context(), cursor: first.NextCursor);
            var found = RuntimeUiTools.ListInteractiveUi(Context(), filter: "level 5");
            var ordered = first.Elements.Concat(second.Elements).Select(e => e.Text).ToList();

            Assert.That((first.Total, first.Elements.Count, first.NextCursor), Is.EqualTo((60, 50, "50")));
            Assert.That((second.Elements.Count, second.NextCursor), Is.EqualTo((10, (string)null)));
            Assert.That(ordered, Is.EqualTo(Enumerable.Range(0, 60).Select(i => "Level " + i)), "In the order of the hierarchy, which is stable.");
            Assert.That(found.Elements.Select(e => e.Text), Is.EqualTo(new[] { "Level 5" }.Concat(Enumerable.Range(50, 10).Select(i => "Level " + i))));
            Assert.That(Assert.Throws<ToolException>(() => RuntimeUiTools.ListInteractiveUi(Context(), limit: 0)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- what the project has -----

        [UnityTest]
        public IEnumerator Scene_without_an_EventSystem_cannot_be_clicked_and_the_list_says_so()
        {
            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.gameObject.AddComponent<GraphicRaycaster>();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context());
            var refused = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play"));

            Assert.That((list.ClicksWork, list.EventSystem), Is.EqualTo((false, (UiModuleInfo)null)));
            Assert.That(list.Note, Does.Contain("ugui").And.Contain("no EventSystem"));
            Assert.That(list.Elements.Single().Note, Does.Contain("no EventSystem"));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.InputBackendUnsupported));
            Assert.That(refused.Message, Does.Contain("no EventSystem"));
            Assert.That(refused.Hint, Does.Contain("Event System").And.Contain("InputSystemUIInputModule"));
            Assert.That(InputScenario.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Standalone_input_module_is_refused_by_name_with_the_way_to_replace_it()
        {
            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.gameObject.AddComponent<GraphicRaycaster>();
            new GameObject("Arcanum Events", typeof(EventSystem), typeof(StandaloneInputModule));
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);

            var list = RuntimeUiTools.ListInteractiveUi(Context());
            var refused = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play"));

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.InputBackendUnsupported));
            Assert.That(refused.Message, Does.Contain("StandaloneInputModule").And.Contain("'Arcanum Events'"));
            Assert.That(refused.Hint, Does.Contain("Replace with InputSystemUIInputModule"));
            Assert.That((list.EventSystem.Module, list.EventSystem.InputSystem, list.ClicksWork), Is.EqualTo(("StandaloneInputModule", false, false)));
            Assert.That(list.Note, Does.Contain("StandaloneInputModule"));
            Assert.That(list.Elements.Single().Clickable, Is.True, "The element itself is fine: it is the module that does not see the mouse.");
            Assert.That(clicks, Is.Zero);
            Assert.That(InputScenario.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Project_without_an_input_backend_is_told_what_to_do_before_the_element_is_looked_at()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            InputBackends.Register(null);

            var refused = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play"));
            var list = RuntimeUiTools.ListInteractiveUi(Context());

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.InputBackendUnsupported));
            Assert.That(refused.Message, Does.Contain("no Input System"));
            Assert.That(list.ClicksWork, Is.False);
        }

        [UnityTest]
        public IEnumerator Wrong_targets_and_states_are_refused_with_the_right_code()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            GameObject.CreatePrimitive(PrimitiveType.Cube).name = "Cube";
            Assert.That(
                Assert.Throws<ToolException>(() => RuntimeUiTools.ListInteractiveUi(Context())).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            Assert.That(Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Nowhere")).Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), " ")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            var cube = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Cube"));
            Assert.That(cube.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(cube.Message, Does.Contain("not a part of a UI"));
            Assert.That(
                Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play::x")).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));

            EditorApplication.isPaused = true;
            yield return null;
            var paused = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play"));
            Assert.That(paused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(paused.Hint, Does.Contain("resume_game"));
            Assert.That(RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single().Clickable, Is.True, "The list also works in a paused game.");
        }

        [UnityTest]
        public IEnumerator Second_click_while_one_is_played_is_refused_with_the_first_request()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var first = Context();
            var pending = RuntimeUiTools.ClickUi(first, "/Canvas/Play");

            var refused = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Canvas/Play"));
            var outcome = new Outcome();
            yield return Complete(pending, first, outcome);

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refused.Message, Does.Contain(first.RequestId));
            Assert.That(outcome.Click.Clicked, Is.True);
        }

        // ----- UI Toolkit -----

        [UnityTest]
        public IEnumerator Element_of_UI_Toolkit_is_listed_by_its_name_and_clicked_through_the_panel()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var document = Document("Hud");
            var clicks = 0;
            var play = new UnityEngine.UIElements.Button { name = "play-button", text = "Start game" };
            Place(play, 100, 100, 200, 40);
            play.clicked += () => clicks++;
            document.rootVisualElement.Add(play);
            yield return Updates(4);

            var list = RuntimeUiTools.ListInteractiveUi(Context());
            var outcome = new Outcome();
            yield return Click(outcome, "/Hud::play-button");

            var size = Handles.GetMainGameViewSize();
            var scale = document.rootVisualElement.panel.scaledPixelsPerPoint;
            var element = list.Elements.Single(e => e.System == "uitoolkit");
            Assert.That((element.Path, element.Kind, element.Text), Is.EqualTo(("/Hud::play-button", "button", "Start game")));
            Assert.That((element.Clickable, element.Interactable), Is.EqualTo((true, true)));
            Assert.That((element.BlockedBy, element.Note), Is.EqualTo(((string)null, (string)null)));
            // The panel may be drawn larger than its points: the rect is in pixels of the screen, as everywhere else.
            Assert.That(element.Rect.X, Is.EqualTo(100 * scale).Within(2));
            Assert.That(element.Rect.Y, Is.EqualTo(size.y - 140 * scale).Within(2), "The rect is from the bottom of the screen.");
            Assert.That(element.Rect.Width, Is.EqualTo(200 * scale).Within(2));
            Assert.That(element.Rect.Height, Is.EqualTo(40 * scale).Within(2));
            Assert.That(outcome.Error, Is.Null);
            Assert.That(outcome.Click.Clicked, Is.True, outcome.Click.Stopped);
            Assert.That(outcome.Click.X, Is.EqualTo(200 * scale).Within(1));
            Assert.That(outcome.Click.Y, Is.EqualTo(size.y - 120 * scale).Within(1));
            Assert.That(clicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Element_of_UI_Toolkit_is_clicked_also_while_another_window_has_the_focus()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var document = Document("Hud");
            var clicks = 0;
            var play = new UnityEngine.UIElements.Button { name = "play-button" };
            Place(play, 100, 100, 200, 40);
            play.clicked += () => clicks++;
            document.rootVisualElement.Add(play);
            var window = ScriptableObject.CreateInstance<SmallWindow>();
            _made.Add(window);
            window.Show();
            window.Focus();
            yield return Updates(4);

            // The scene has no EventSystem: the one of UI Toolkit sleeps without the focus and would take the click only when the user comes back.
            Assert.That(Application.isFocused, Is.False);
            var outcome = new Outcome();
            yield return Click(outcome, "/Hud::play-button");

            Assert.That(outcome.Click.Clicked, Is.True, outcome.Click.Stopped);
            Assert.That(clicks, Is.EqualTo(1));
            Assert.That(Application.isFocused, Is.False);
        }

        [UnityTest]
        public IEnumerator Element_of_UI_Toolkit_under_another_one_is_blocked_by_it()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var document = Document("Hud");
            var clicks = 0;
            var play = new UnityEngine.UIElements.Button { name = "play-button", text = "Start game" };
            Place(play, 100, 100, 200, 40);
            play.clicked += () => clicks++;
            var menu = new UnityEngine.UIElements.VisualElement { name = "menu" };
            var veil = new UnityEngine.UIElements.VisualElement { name = "veil" };
            Place(veil, 0, 0, 4000, 4000);
            menu.Add(veil);
            document.rootVisualElement.Add(play);
            document.rootVisualElement.Add(menu);
            yield return Updates(4);

            var listed = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single(e => e.System == "uitoolkit");
            var refused = Refused("/Hud::play-button");

            Assert.That((listed.Clickable, listed.BlockedBy), Is.EqualTo((false, "/Hud::menu/veil")));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(refused.Message, Does.Contain("/Hud::menu/veil"));
            Assert.That(clicks, Is.Zero);

            veil.RemoveFromHierarchy();
            yield return Updates(2);
            Assert.That(RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single(e => e.System == "uitoolkit").Clickable, Is.True);
        }

        [UnityTest]
        public IEnumerator Element_of_UI_Toolkit_under_the_panel_of_another_document_is_blocked_by_it([Values(false, true)] bool withEventSystem)
        {
            if (withEventSystem)
            {
                CanvasWithEvents();
            }

            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var below = Document("Hud");
            var above = Document("Dialog");
            above.panelSettings.sortingOrder = 5;
            var (belowClicks, aboveClicks) = (0, 0);
            var play = new UnityEngine.UIElements.Button { name = "play-button" };
            Place(play, 100, 100, 200, 40);
            play.clicked += () => belowClicks++;
            below.rootVisualElement.Add(play);
            var veil = new UnityEngine.UIElements.Button { name = "veil" };
            Place(veil, 0, 0, 4000, 4000);
            veil.clicked += () => aboveClicks++;
            above.rootVisualElement.Add(veil);
            yield return Updates(4);

            var listed = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single(e => e.Path == "/Hud::play-button");
            var refused = Refused("/Hud::play-button");
            // What the engine itself does with a click there.
            var center = play.worldBound.center * play.panel.scaledPixelsPerPoint;
            yield return ClickAt(new Vector2(center.x, Handles.GetMainGameViewSize().y - center.y));

            Assert.That((listed.Clickable, listed.BlockedBy), Is.EqualTo((false, "/Dialog::veil")));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(refused.Message, Does.Contain("'/Dialog::veil'"));
            Assert.That((belowClicks, aboveClicks), Is.EqualTo((0, 1)));

            below.panelSettings.sortingOrder = 9;
            yield return Updates(3);
            var outcome = new Outcome();
            yield return Click(outcome, "/Hud::play-button");
            Assert.That(outcome.Click.Clicked, Is.True);
            Assert.That((belowClicks, aboveClicks), Is.EqualTo((1, 1)), "The order decides, not the order of creation.");
        }

        [UnityTest]
        public IEnumerator Canvas_and_panel_of_UI_Toolkit_cover_each_other_by_their_order()
        {
            var canvas = CanvasWithEvents();
            canvas.sortingOrder = 3;
            AddButton(canvas, "Shop", "Shop", Vector2.zero, new Vector2(200, 100));
            yield return new EnterPlayMode(false);
            var clicks = new List<string>();
            GameObject.Find("Shop").GetComponent<Button>().onClick.AddListener(() => clicks.Add("canvas"));
            yield return Updates(2);
            var document = Document("Hud");
            var play = new UnityEngine.UIElements.Button { name = "play-button" };
            play.clicked += () => clicks.Add("panel");
            document.rootVisualElement.Add(play);
            yield return Updates(2);
            var center = Handles.GetMainGameViewSize() / 2;
            var inPanel = center / play.panel.scaledPixelsPerPoint;
            Place(play, inPanel.x - 40, inPanel.y - 20, 80, 40);
            yield return Updates(4);

            var canvasAbove = RuntimeUiTools.ListInteractiveUi(Context()).Elements.ToDictionary(e => e.Path);
            var refusedPanel = Refused("/Hud::play-button");
            yield return ClickAt(center);
            document.panelSettings.sortingOrder = 4;
            yield return Updates(3);
            var panelAbove = RuntimeUiTools.ListInteractiveUi(Context()).Elements.ToDictionary(e => e.Path);
            var refusedCanvas = Refused("/Canvas/Shop");
            yield return ClickAt(center);

            Assert.That(canvasAbove["/Canvas/Shop"].Clickable, Is.True, canvasAbove["/Canvas/Shop"].Note);
            Assert.That(canvasAbove["/Hud::play-button"].BlockedBy, Does.StartWith("/Canvas/Shop"));
            Assert.That((refusedPanel.Code, refusedCanvas.Code), Is.EqualTo((ToolErrorCodes.UiBlocked, ToolErrorCodes.UiBlocked)));
            Assert.That(refusedCanvas.Message, Does.Contain("covered by '/Hud::play-button'"));
            Assert.That(panelAbove["/Canvas/Shop"].BlockedBy, Is.EqualTo("/Hud::play-button"));
            Assert.That(panelAbove["/Hud::play-button"].Clickable, Is.True, panelAbove["/Hud::play-button"].Note);
            Assert.That(clicks, Is.EqualTo(new[] { "canvas", "panel" }), "The engine sends the clicks the same way.");
        }

        [UnityTest]
        public IEnumerator Places_in_a_panel_do_not_depend_on_the_window_that_is_being_drawn()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var document = Document("Hud");
            var play = new UnityEngine.UIElements.Button { name = "play-button" };
            Place(play, 10, 10, 40, 20);
            document.rootVisualElement.Add(play);
            yield return Updates(4);
            var before = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();

            var window = ScriptableObject.CreateInstance<SmallWindow>();
            window.Work = () => window.Seen = (Screen.height, RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single());
            window.position = new Rect(50, 50, 200, 120);
            try
            {
                window.Show();
                window.Repaint();
                yield return Updates(10);

                Assert.That(window.Seen.Element, Is.Not.Null, "The window was drawn.");
                Assert.That(window.Seen.Height, Is.Not.EqualTo(Mathf.FloorToInt(Handles.GetMainGameViewSize().y)), "Unity gives the size of that window there.");
                Assert.That((window.Seen.Element.Rect.Y, window.Seen.Element.Clickable), Is.EqualTo((before.Rect.Y, true)));
            }
            finally
            {
                window.Close();
            }
        }

        [UnityTest]
        public IEnumerator Disabled_element_of_UI_Toolkit_and_a_wrong_path_are_refused()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(2);
            var document = Document("Hud");
            var play = new UnityEngine.UIElements.Button { name = "play-button", text = "Start game" };
            Place(play, 100, 100, 200, 40);
            play.SetEnabled(false);
            document.rootVisualElement.Add(play);
            yield return Updates(4);

            var disabled = Refused("/Hud::play-button");
            var missing = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Hud::nothing"));
            var noDocument = Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), "/Probe::play-button"));

            Assert.That(disabled.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(disabled.Message, Does.Contain("disabled"));
            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(noDocument.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- the rest -----

        private static string Settings()
        {
            var settings = InputSystem.settings;
            return $"{settings.backgroundBehavior} {settings.editorInputBehaviorInPlayMode} {settings.updateMode}";
        }

        // ----- canvases that a camera draws, and TextMesh Pro -----

        [UnityTest]
        public IEnumerator Canvas_that_a_camera_draws_is_listed_where_the_player_sees_it_and_clicked()
        {
            var canvas = CanvasWithEvents();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = GameObject.Find("Eye").GetComponent<Camera>();
            canvas.planeDistance = 5;
            AddButton(canvas, "Play", "Play", new Vector2(80, -60), new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);

            var element = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();
            var outcome = new Outcome();
            yield return Click(outcome, "/Canvas/Play");

            var pixels = canvas.worldCamera.pixelRect;
            Assert.That((element.Clickable, element.BlockedBy), Is.EqualTo((true, (string)null)), element.Note);
            Assert.That(element.Rect.X + element.Rect.Width / 2, Is.EqualTo(pixels.center.x + 80).Within(2));
            Assert.That(element.Rect.Y + element.Rect.Height / 2, Is.EqualTo(pixels.center.y - 60).Within(2));
            Assert.That(element.Rect.Width, Is.EqualTo(160).Within(2));
            Assert.That(element.Rect.Height, Is.EqualTo(30).Within(2));
            Assert.That(outcome.Error, Is.Null);
            Assert.That(clicks, Is.EqualTo(1), "The click reached the button through the camera of the canvas.");
        }

        [UnityTest]
        public IEnumerator Button_under_a_panel_of_a_canvas_that_a_camera_draws_is_blocked()
        {
            var canvas = CanvasWithEvents();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = GameObject.Find("Eye").GetComponent<Camera>();
            canvas.planeDistance = 5;
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            var dim = new GameObject("Dim", typeof(RectTransform), typeof(Image));
            dim.transform.SetParent(canvas.transform, false);
            Stretch((RectTransform)dim.transform);
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var listed = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();
            var refused = Refused("/Canvas/Play");

            Assert.That((listed.Clickable, listed.BlockedBy), Is.EqualTo((false, "/Canvas/Dim")));
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.UiBlocked));
            Assert.That(refused.Message, Does.Contain("/Canvas/Dim"));
        }

        [UnityTest]
        public IEnumerator Canvas_in_the_world_is_seen_through_the_camera_and_clicked_where_it_stands()
        {
            var canvas = CanvasWithEvents();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = GameObject.Find("Eye").GetComponent<Camera>();
            var rect = (RectTransform)canvas.transform;
            rect.sizeDelta = new Vector2(400, 200);
            rect.localScale = Vector3.one * 0.01f;
            rect.position = Vector3.zero;
            AddButton(canvas, "Play", "Play", new Vector2(80, -60), new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);

            var element = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();
            var outcome = new Outcome();
            yield return Click(outcome, "/Canvas/Play");

            var pixels = canvas.worldCamera.pixelRect;
            Assert.That(element.Clickable, Is.True, element.Note);
            var middle = new Vector2(element.Rect.X + element.Rect.Width / 2, element.Rect.Y + element.Rect.Height / 2);
            Assert.That(middle.x, Is.GreaterThan(pixels.center.x), "The button is to the right of the middle of the canvas.");
            Assert.That(middle.y, Is.LessThan(pixels.center.y), "And below it.");
            Assert.That(element.Rect.Width, Is.GreaterThan(10));
            Assert.That(outcome.Error, Is.Null);
            Assert.That(outcome.Click.X, Is.EqualTo(middle.x).Within(2));
            Assert.That(outcome.Click.Y, Is.EqualTo(middle.y).Within(2));
            Assert.That(clicks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator Canvas_in_the_world_that_the_camera_does_not_see_is_not_listed_and_cannot_be_clicked()
        {
            var canvas = CanvasWithEvents();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = GameObject.Find("Eye").GetComponent<Camera>();
            var rect = (RectTransform)canvas.transform;
            rect.sizeDelta = new Vector2(400, 200);
            rect.localScale = Vector3.one * 0.01f;
            rect.position = new Vector3(100, 0, 0);
            AddButton(canvas, "Play", "Play", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);

            var list = RuntimeUiTools.ListInteractiveUi(Context());
            var refused = Refused("/Canvas/Play");

            Assert.That(list.Elements, Is.Empty);
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.UiBlocked), "As for a button outside the screen of an overlay.");
            Assert.That(refused.Message, Does.Contain("not on the screen"));
        }

        [UnityTest]
        public IEnumerator Real_TextMesh_Pro_label_is_the_text_of_the_button_and_the_button_is_clicked()
        {
            var canvas = CanvasWithEvents();
            AddButton(canvas, "Play", "", Vector2.zero, new Vector2(160, 30));
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var label = new GameObject("Tmp");
            label.SetActive(false);
            label.transform.SetParent(GameObject.Find("Play").transform, false);
            var tmp = label.AddComponent<TextMeshProUGUI>();
            // TMP Essentials are not in the test project: the font asset is made from the font of Unity.
            var font = TMP_FontAsset.CreateFontAsset(Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"));
            _made.Add(font);
            tmp.font = font;
            tmp.text = "Start game";
            label.SetActive(true);
            yield return Updates(2);
            var clicks = 0;
            GameObject.Find("Play").GetComponent<Button>().onClick.AddListener(() => clicks++);

            var element = RuntimeUiTools.ListInteractiveUi(Context()).Elements.Single();
            var outcome = new Outcome();
            yield return Click(outcome, "/Canvas/Play");

            Assert.That(tmp.GetType().Assembly.GetName().Name, Is.EqualTo("Unity.TextMeshPro"), "A real label, not the stand-in of the tests.");
            Assert.That((element.Kind, element.Text, element.Clickable), Is.EqualTo(("button", "Start game", true)), element.Note);
            Assert.That(outcome.Error, Is.Null);
            Assert.That(clicks, Is.EqualTo(1));
        }

        private Canvas CanvasWithEvents()
        {
            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.gameObject.AddComponent<GraphicRaycaster>();
            new GameObject("Events", typeof(EventSystem), typeof(InputSystemUIInputModule));
            return canvas;
        }

        private static GameObject AddButton(Component parent, string name, string label, Vector2 at, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
            Put(go, parent, at, size);
            var text = new GameObject("Label", typeof(RectTransform), typeof(Text));
            text.transform.SetParent(go.transform, false);
            Stretch((RectTransform)text.transform);
            text.GetComponent<Text>().text = label;
            return go;
        }

        private static GameObject AddSelectable<T>(Component parent, string name, Vector2 at)
            where T : Component
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(T));
            Put(go, parent, at, new Vector2(160, 30));
            return go;
        }

        private static void Put(GameObject go, Component parent, Vector2 at, Vector2 size)
        {
            go.transform.SetParent(parent.transform, false);
            var rect = (RectTransform)go.transform;
            rect.anchoredPosition = at;
            rect.sizeDelta = size;
        }

        private static void Stretch(RectTransform rect)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private static void Place(UnityEngine.UIElements.VisualElement element, float left, float top, float width, float height)
        {
            element.style.position = UnityEngine.UIElements.Position.Absolute;
            element.style.left = left;
            element.style.top = top;
            element.style.width = width;
            element.style.height = height;
        }

        private UnityEngine.UIElements.UIDocument Document(string name)
        {
            var holder = new GameObject(name);
            holder.SetActive(false);
            var document = holder.AddComponent<UnityEngine.UIElements.UIDocument>();
            var panel = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            var theme = ScriptableObject.CreateInstance<UnityEngine.UIElements.ThemeStyleSheet>();
            panel.themeStyleSheet = theme;
            _made.Add(panel);
            _made.Add(theme);
            document.panelSettings = panel;
            holder.SetActive(true);
            return document;
        }

        private ToolException Refused(string target)
        {
            return Assert.Throws<ToolException>(() => RuntimeUiTools.ClickUi(Context(), target));
        }

        private IEnumerator ClickAt(Vector2 point)
        {
            var context = Context();
            var step = new InputStep { Kind = InputStepKind.MouseClick, X = point.x, Y = point.y };
            var outcome = new Outcome();
            yield return Complete(InputTools.SimulateInput(context, new[] { step }), context, outcome);
            Assert.That(outcome.Error, Is.Null);
        }

        private sealed class SmallWindow : EditorWindow
        {
            public Action Work;
            public (int Height, UiElement Element) Seen;

            private void OnGUI()
            {
                Work?.Invoke();
            }
        }

        private IEnumerator Click(Outcome outcome, string target)
        {
            var context = Context();
            return Complete(RuntimeUiTools.ClickUi(context, target), context, outcome);
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "u" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }

        private sealed class Outcome
        {
            public ToolResult Result;
            public Exception Error;

            public ClickUiResult Click => Result != null ? (ClickUiResult)Result.Data : throw new AssertionException("No result: " + Error);
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Complete(ToolResult pending, ToolContext context, Outcome outcome)
        {
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            var state = (JObject)ToolJson.ToToken(pending.Completion.State);
            var until = Time.realtimeSinceStartupAsDouble + 30;
            while (Time.realtimeSinceStartupAsDouble < until)
            {
                bool done;
                try
                {
                    done = completion.TryComplete(context, state, out outcome.Result);
                }
                catch (Exception e)
                {
                    outcome.Error = e;
                    done = true;
                }

                if (done)
                {
                    yield break;
                }

                yield return null;
            }

            outcome.Error = new TimeoutException($"{pending.Completion.Type.Name} did not end.");
        }
    }
}
