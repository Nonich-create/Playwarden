using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Sdk;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Playwarden.Tools.UGui.Tests
{
    public class UiBuilderTests : UiTestBase
    {
        private const string Menu = @"{
            'type': 'canvas', 'name': 'Menu', 'children': [
                {'type': 'panel', 'name': 'Window', 'anchor': 'center', 'size': [600, 700], 'children': [
                    {'type': 'text', 'name': 'Title', 'anchor': 'stretchTop', 'offset': {'left': 20, 'top': 10, 'right': 20}, 'size': [null, 80], 'text': 'Main menu',
                        'style': {'fontSize': 48, 'fontStyle': 'bold', 'alignment': 'center', 'color': '#FFCC00'}},
                    {'type': 'button', 'name': 'Play', 'anchor': 'topCenter', 'offset': [0, -120], 'size': [300, 70], 'text': 'Play', 'style': {'color': '#203040'}},
                    {'type': 'button', 'name': 'Options', 'anchor': 'topCenter', 'offset': [0, -200], 'size': [300, 70], 'text': 'Options'},
                    {'type': 'button', 'name': 'Quit', 'anchor': 'topCenter', 'offset': [0, -280], 'size': [300, 70], 'text': 'Quit'},
                    {'type': 'list', 'name': 'News', 'anchor': 'stretchBottom', 'size': [null, 250], 'layout': {'type': 'vertical', 'spacing': 5}, 'children': [
                        {'type': 'text', 'name': 'First', 'size': [null, 40], 'text': 'One'},
                        {'type': 'text', 'name': 'Second', 'size': [null, 40], 'text': 'Two'}
                    ]}
                ]}
            ]}";

        // A panel of a known size: the canvas has the size of the screen, which is different everywhere.
        private const string Frame = @"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Frame', 'size': [1000, 600], 'children': [CHILDREN]}]}";

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        [Test]
        public void Menu_is_made_by_one_call_and_goes_with_one_undo()
        {
            var id = Ok("build_ui", Arguments(Menu, null, false), out var data);

            Assert.That((int)data["createdCount"], Is.EqualTo(9));
            Assert.That((int)data["updatedCount"], Is.Zero);
            Assert.That(data["elements"].Select(e => (string)e["path"]), Is.EqualTo(new[]
            {
                "/Menu", "/Menu/Window", "/Menu/Window/Title", "/Menu/Window/Play", "/Menu/Window/Options", "/Menu/Window/Quit", "/Menu/Window/News",
                "/Menu/Window/News/Viewport/Content/First", "/Menu/Window/News/Viewport/Content/Second"
            }));
            Assert.That(data["elements"].Select(e => (string)e["type"]).Distinct(), Is.EqualTo(new[] { "canvas", "panel", "text", "button", "list" }));
            Assert.That(data["notes"], Is.Null);
            var title = At<TextMeshProUGUI>("Menu/Window/Title");
            Assert.That(title.text, Is.EqualTo("Main menu"));
            Assert.That(title.fontSize, Is.EqualTo(48));
            Assert.That(title.fontStyle, Is.EqualTo(FontStyles.Bold));
            Assert.That(title.alignment, Is.EqualTo(TextAlignmentOptions.Center));
            Assert.That(ColorUtility.ToHtmlStringRGB(title.color), Is.EqualTo("FFCC00"));
            Assert.That(title.font, Is.Not.Null);
            Assert.That(title.rectTransform.rect.size, Is.EqualTo(new Vector2(560, 80)));
            Assert.That(At<TextMeshProUGUI>("Menu/Window/Play/Label").color, Is.EqualTo(Color.white), "A light label on a dark button.");
            Assert.That(At<TextMeshProUGUI>("Menu/Window/Quit/Label").color.grayscale, Is.LessThan(0.5f), "A dark label on a light button.");
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);

            Revert(id);

            Assert.That(RootCount(), Is.Zero);
        }

        [Test]
        public void Every_type_has_its_components_and_its_parts_are_connected()
        {
            Build(Frame.Replace("CHILDREN", @"
                {'type': 'canvas', 'name': 'Inner'}, {'type': 'panel', 'name': 'Panel'}, {'type': 'image', 'name': 'Image'}, {'type': 'text', 'name': 'Text', 'text': 'A'},
                {'type': 'button', 'name': 'Button', 'text': 'B'}, {'type': 'button', 'name': 'Icon'}, {'type': 'toggle', 'name': 'Toggle', 'text': 'C'},
                {'type': 'slider', 'name': 'Slider'}, {'type': 'inputField', 'name': 'Input', 'text': 'Your name'},
                {'type': 'dropdown', 'name': 'Dropdown', 'text': 'Low\nMiddle\n\nHigh'}, {'type': 'scrollView', 'name': 'Scroll', 'size': [300, 200]}, {'type': 'list', 'name': 'List'},
                {'type': 'empty', 'name': 'Empty'}"));

            Assert.That(At("UI/Frame/Inner").GetComponent<CanvasScaler>(), Is.Null);
            Assert.That(At<Canvas>("UI/Frame/Inner").GetComponent<GraphicRaycaster>(), Is.Not.Null);
            Assert.That(At<Image>("UI/Frame/Panel").color.a, Is.GreaterThan(0));
            Assert.That(At<RectTransform>("UI/Frame/Panel").rect.size, Is.EqualTo(new Vector2(1000, 600)), "A panel without a size fills its parent.");
            Assert.That(At<Image>("UI/Frame/Image").sprite, Is.Null);
            Assert.That(At<TextMeshProUGUI>("UI/Frame/Text").raycastTarget, Is.False);
            Assert.That(At<Button>("UI/Frame/Button").targetGraphic, Is.SameAs(At<Image>("UI/Frame/Button")));
            Assert.That(At<TMP_Text>("UI/Frame/Button/Label").text, Is.EqualTo("B"));
            Assert.That(At("UI/Frame/Icon").childCount, Is.Zero);

            var toggle = At<Toggle>("UI/Frame/Toggle");
            Assert.That(toggle.targetGraphic, Is.SameAs(At<Image>("UI/Frame/Toggle/Background")));
            Assert.That(toggle.graphic, Is.SameAs(At<Image>("UI/Frame/Toggle/Background/Checkmark")));
            Assert.That(At<TMP_Text>("UI/Frame/Toggle/Label").text, Is.EqualTo("C"));

            var slider = At<Slider>("UI/Frame/Slider");
            Assert.That(slider.fillRect, Is.SameAs(At("UI/Frame/Slider/Fill Area/Fill")));
            Assert.That(slider.handleRect, Is.SameAs(At("UI/Frame/Slider/Handle Slide Area/Handle")));
            slider.value = 0.5f;
            Assert.That(slider.fillRect.anchorMax.x, Is.EqualTo(0.5f));

            var input = At<TMP_InputField>("UI/Frame/Input");
            Assert.That(((TMP_Text)input.placeholder).text, Is.EqualTo("Your name"));
            Assert.That(input.textComponent, Is.SameAs(At<TMP_Text>("UI/Frame/Input/Text Area/Text")));
            Assert.That(input.textViewport, Is.SameAs(At("UI/Frame/Input/Text Area")));

            var dropdown = At<TMP_Dropdown>("UI/Frame/Dropdown");
            Assert.That(dropdown.options.Select(o => o.text), Is.EqualTo(new[] { "Low", "Middle", "High" }));
            Assert.That(dropdown.captionText.text, Is.EqualTo("Low"));
            Assert.That(dropdown.template.gameObject.activeSelf, Is.False);
            Assert.That(dropdown.template.GetComponentInChildren<Toggle>(true), Is.Not.Null, "Without an item the list does not open.");

            var scroll = At<ScrollRect>("UI/Frame/Scroll");
            Assert.That(scroll.content, Is.SameAs(At("UI/Frame/Scroll/Viewport/Content")));
            Assert.That(scroll.content.rect.size, Is.EqualTo(new Vector2(300, 200)), "The content is as big as the view until it gets a size.");
            Assert.That(At<ScrollRect>("UI/Frame/List").content.GetComponent<VerticalLayoutGroup>(), Is.Not.Null);
            Assert.That(At("UI/Frame/Empty").GetComponents<Component>().Length, Is.EqualTo(1));
        }

        // Every type must also be recognized again, or updateExisting would refuse it.
        [Test]
        public void The_same_description_applied_again_changes_nothing()
        {
            var screen = Frame.Replace("CHILDREN", @"
                {'type': 'canvas', 'name': 'Inner'}, {'type': 'panel', 'name': 'Panel', 'style': {'color': '#11223344'}}, {'type': 'image', 'name': 'Image', 'anchor': 'topRight', 'offset': [-5, -5]},
                {'type': 'text', 'name': 'Text', 'text': 'A', 'style': {'fontSize': 20, 'alignment': 'bottomRight'}}, {'type': 'button', 'name': 'Button', 'text': 'B', 'style': {'fontSize': 20, 'color': '#000000'}},
                {'type': 'toggle', 'name': 'Toggle', 'text': 'C', 'style': {'color': '#FF0000'}}, {'type': 'slider', 'name': 'Slider', 'style': {'color': '#00FF00'}},
                {'type': 'inputField', 'name': 'Input', 'text': 'Your name', 'style': {'fontSize': 20}}, {'type': 'dropdown', 'name': 'Dropdown', 'text': 'Low\nHigh'},
                {'type': 'scrollView', 'name': 'Scroll', 'size': [300, 200]}, {'type': 'list', 'name': 'List', 'children': [{'type': 'button', 'name': 'Item', 'size': [100, 40], 'text': 'D'}]},
                {'type': 'empty', 'name': 'Row', 'layout': {'type': 'horizontal', 'spacing': 3, 'padding': 4, 'childAlignment': 'center', 'fit': 'expand'},
                    'children': [{'type': 'image', 'name': 'Cell', 'size': [50, 60]}]},
                {'type': 'empty', 'name': 'Grid', 'layout': {'type': 'grid', 'spacing': [1, 2]}, 'children': [{'type': 'image', 'name': 'Cell', 'size': [50, 60]}]}");
            Build(screen);
            var before = Snapshot();

            var data = Build(screen, null, true);

            Assert.That((int)data["createdCount"], Is.Zero);
            Assert.That((int)data["updatedCount"], Is.EqualTo(data["elements"].Count()));
            Assert.That((bool)data["eventSystem"]["created"], Is.False);
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        // ----- The canvas and the EventSystem -----

        [Test]
        public void Root_canvas_scales_and_gets_an_event_system_with_the_module_for_the_input()
        {
            var data = Build("{'type': 'canvas', 'name': 'UI'}");

            var scaler = At<CanvasScaler>("UI");
            Assert.That(scaler.uiScaleMode, Is.EqualTo(CanvasScaler.ScaleMode.ScaleWithScreenSize));
            Assert.That(scaler.referenceResolution, Is.EqualTo(new Vector2(1920, 1080)));
            Assert.That(At<Canvas>("UI").renderMode, Is.EqualTo(RenderMode.ScreenSpaceOverlay));
            Assert.That(scaler.GetComponent<GraphicRaycaster>(), Is.Not.Null);
            Assert.That((bool)data["eventSystem"]["created"], Is.True);
            Assert.That((string)data["eventSystem"]["module"], Is.EqualTo(nameof(InputSystemUIInputModule)));
            var module = Object.FindAnyObjectByType<EventSystem>().GetComponent<InputSystemUIInputModule>();
            Assert.That(module.actionsAsset, Is.Not.Null, "Without the actions the module gets no clicks.");
            Assert.That(module.leftClick, Is.Not.Null);
        }

        [Test]
        public void Second_event_system_is_not_created()
        {
            Build("{'type': 'canvas', 'name': 'One'}");
            var data = Build("{'type': 'canvas', 'name': 'Two'}");

            Assert.That((bool)data["eventSystem"]["created"], Is.False);
            Assert.That(Object.FindObjectsByType<EventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length, Is.EqualTo(1));

            Object.FindAnyObjectByType<EventSystem>().gameObject.SetActive(false);
            data = Build("{'type': 'canvas', 'name': 'Three'}");

            Assert.That((bool)data["eventSystem"]["created"], Is.False);
            Assert.That((string)data["notes"][0], Does.Contain("switched off"));
            Assert.That(Object.FindObjectsByType<EventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None).Length, Is.EqualTo(1));
        }

        [Test]
        public void Event_system_without_a_module_is_told()
        {
            new GameObject("Events", typeof(EventSystem));

            var data = Build("{'type': 'canvas', 'name': 'UI'}");

            Assert.That((string)data["notes"][0], Does.Contain("'Events' has no input module"));
        }

        // ----- Errors before the first change -----

        [Test]
        public void Error_in_a_nested_element_names_its_place_and_nothing_is_created()
        {
            var message = Refuse(
                @"{'type': 'canvas', 'name': 'UI', 'children': [
                    {'type': 'panel', 'name': 'Window', 'children': [
                        {'type': 'text', 'name': 'Title', 'text': 'Hello', 'style': {'fontSize': 'big'}},
                        {'type': 'knob', 'name': 'Volume'},
                        {'type': 'image', 'name': 'Logo', 'anchor': 'stretchTop', 'size': [100, 50], 'colour': 'red'}]}]}",
                ToolErrorCodes.InvalidArguments, null, false,
                "root.children[0].children[0] 'Title': 'style.fontSize' must be a number above 0, got \"big\"",
                "root.children[0].children[1] 'Volume': 'type' must be one of canvas, panel",
                "root.children[0].children[2] 'Logo': 'colour' is unknown",
                "root.children[0].children[2] 'Logo': it is stretched horizontally, so its width follows from the parent",
                "Nothing was changed");

            Assert.That(message, Does.Contain("anchor, offset, size"));
            AssertNothingHappened();
        }

        [TestCase("{'type': 'panel', 'name': 'A'}", "must be of the type canvas")]
        [TestCase("{'type': 'canvas', 'anchor': 'center'}", "always covers the whole screen")]
        [TestCase("{'type': 'canvas', 'text': 'A'}", "'text' is not for the type canvas")]
        [TestCase("{'type': 'canvas', 'style': {'color': 'red'}}", "shows nothing")]
        [TestCase("{'type': 'canvas', 'sprite': 'Assets/A.png'}", "'sprite' is not for the type canvas")]
        [TestCase("{'type': 'canvas', 'layout': {'type': 'vertical', 'fit': 'content'}}", "not for the root canvas")]
        [TestCase("{'type': 'canvas', 'layout': 'diagonal'}", "'layout.type' must be one of vertical, horizontal, grid")]
        [TestCase("{'type': 'canvas', 'layout': {'type': 'grid', 'fit': 'expand'}}", "not for a grid")]
        [TestCase("{'type': 'canvas', 'name': 'A/B'}", "has a '/'")]
        [TestCase("{'type': 'canvas', 'children': {}}", "must be an array")]
        [TestCase("{'type': 'canvas', 'children': [5]}", "root.children[0]: an element must be an object")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'anchor': {'min': [0, 0.5], 'max': [1, 0.2]}}]}", "min not above max")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'offset': [1, 2, 3]}]}", "'offset' must be [x, y]")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'size': [-1, 5]}]}", "not negative")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'pivot': 'left'}]}", "'pivot' must be")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'style': {'fontSize': 5}}]}", "not for the type image")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'image', 'style': {'color': '5'}}]}", "'style.color' must be")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'text', 'style': {'fontStyle': 'bold, 1'}}]}", "'style.fontStyle' must be")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'slider', 'style': {'raycastTarget': true}}]}", "not for the type slider")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'button', 'style': {'fontSize': 5}}]}", "no label to style")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'button', 'layout': 'vertical'}]}", "'layout' is not for the type button")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'panel', 'layout': {'type': 'vertical', 'fit': 'content'}, 'anchor': 'stretch'}]}", "not stretched in both directions")]
        [TestCase("{'type': 'canvas', 'layout': 'vertical', 'children': [{'type': 'image', 'anchor': 'topLeft'}]}", "leave out 'anchor' and 'offset'")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'list', 'children': [{'type': 'image', 'offset': [1, 1]}]}]}", "leave out 'anchor' and 'offset'")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'button', 'text': 'A', 'children': [{'type': 'image', 'name': 'Label'}]}]}", "of the type text, not image")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'button', 'text': 'A', 'children': [{'type': 'text', 'name': 'Label', 'size': [1, 1]}]}]}", "need 'anchor' too")]
        [TestCase("{'type': 'canvas', 'children': [{'type': 'toggle', 'children': [{'type': 'image', 'name': 'Background', 'children': [{'type': 'image'}]}]}]}", "in the same call")]
        public void Wrong_description_is_refused_before_anything_is_created(string root, string part)
        {
            Refuse(root, ToolErrorCodes.InvalidArguments, null, false, part);
            AssertNothingHappened();
        }

        [Test]
        public void Too_many_and_too_deep_elements_are_refused()
        {
            Refuse(
                "{'type': 'canvas', 'children': [" + string.Join(",", Enumerable.Repeat("{'type': 'empty'}", UiNode.MaxNodes)) + "]}",
                ToolErrorCodes.InvalidArguments, null, false, "more than 500 elements");
            var deep = "{'type': 'empty'}";
            for (var i = 0; i < 25; i++)
            {
                deep = "{'type': 'empty', 'children': [" + deep + "]}";
            }

            Refuse("{'type': 'canvas', 'children': [" + deep + "]}", ToolErrorCodes.InvalidArguments, null, false, "deeper than");
            AssertNothingHappened();
        }

        [Test]
        public void Parent_must_be_a_part_of_a_ui()
        {
            new GameObject("Plain");
            new GameObject("Loose", typeof(RectTransform));

            Refuse("{'type': 'image'}", ToolErrorCodes.InvalidArguments, "/Plain", false, "has no RectTransform");
            Refuse("{'type': 'image'}", ToolErrorCodes.InvalidArguments, "/Loose", false, "not below a Canvas");
            Build("{'type': 'canvas', 'name': 'UI'}", "/Plain");

            Assert.That(GameObject.Find("Plain").transform.Find("UI").GetComponent<CanvasScaler>(), Is.Not.Null, "It is not inside of another canvas.");
        }

        // ----- updateExisting -----

        [Test]
        public void Update_changes_only_what_is_given()
        {
            Build(Menu);
            var play = At("Menu/Window/Play");
            play.gameObject.AddComponent<Shadow>().effectDistance = new Vector2(7, 7);
            play.GetComponent<Button>().interactable = false;
            play.anchoredPosition = new Vector2(33, -44);
            var label = At<TMP_Text>("Menu/Window/Play/Label");
            label.fontSize = 17;
            var others = Snapshot("/Menu/Window/Play");
            var button = EditorJsonUtility.ToJson(play.GetComponent<Button>());

            var id = Ok("build_ui", Arguments(
                @"{'type': 'canvas', 'name': 'Menu', 'children': [{'type': 'panel', 'name': 'Window', 'children': [
                    {'type': 'button', 'name': 'Play', 'size': [310, null], 'text': 'Start', 'style': {'color': '#FF0000'}},
                    {'type': 'text', 'name': 'Version', 'anchor': 'bottomRight', 'text': '1.0'}]}]}", null, true), out var data);

            Assert.That((int)data["createdCount"], Is.EqualTo(1));
            Assert.That((int)data["updatedCount"], Is.EqualTo(3));
            Assert.That((string)data["elements"].Single(e => (bool)e["created"])["path"], Is.EqualTo("/Menu/Window/Version"));
            Assert.That(play.sizeDelta, Is.EqualTo(new Vector2(310, 70)));
            Assert.That(play.anchoredPosition, Is.EqualTo(new Vector2(33, -44)));
            Assert.That(label.text, Is.EqualTo("Start"));
            Assert.That(label.fontSize, Is.EqualTo(17));
            Assert.That(label.color, Is.EqualTo(Color.white));
            Assert.That(play.GetComponent<Image>().color, Is.EqualTo(Color.red));
            Assert.That(play.GetComponent<Shadow>().effectDistance, Is.EqualTo(new Vector2(7, 7)));
            Assert.That(EditorJsonUtility.ToJson(play.GetComponent<Button>()), Is.EqualTo(button));
            Assert.That(Snapshot("/Menu/Window/Play", "/Menu/Window/Version"), Is.EqualTo(others));

            Revert(id);

            Assert.That(label.text, Is.EqualTo("Play"));
            Assert.That(play.sizeDelta, Is.EqualTo(new Vector2(300, 70)));
            Assert.That(At("Menu/Window").Find("Version"), Is.Null);
            Assert.That(Snapshot("/Menu/Window/Play"), Is.EqualTo(others));
        }

        [Test]
        public void Update_below_a_parent_finds_the_children_of_a_list_in_its_content()
        {
            Build(Menu);

            var data = Build("{'type': 'text', 'name': 'First', 'text': 'New'}", "/Menu/Window/News", true);

            Assert.That((int)data["updatedCount"], Is.EqualTo(1));
            Assert.That(data["eventSystem"], Is.Null);
            Assert.That(At<TMP_Text>("Menu/Window/News/Viewport/Content/First").text, Is.EqualTo("New"));
        }

        [Test]
        public void Update_gives_a_label_and_a_layout_to_an_element_without()
        {
            Build(Frame.Replace("CHILDREN", "{'type': 'button', 'name': 'Icon'}, {'type': 'empty', 'name': 'Row', 'children': [{'type': 'image', 'name': 'A', 'size': [10, 20]}]}"));
            var before = Snapshot();

            var id = Ok("build_ui", Arguments(
                @"{'type': 'empty', 'name': 'Frame', 'children': [
                    {'type': 'button', 'name': 'Icon', 'text': 'Go', 'children': [{'type': 'text', 'name': 'Label', 'style': {'fontSize': 11}}]},
                    {'type': 'empty', 'name': 'Row', 'layout': {'type': 'horizontal', 'spacing': 9}}]}", "/UI", true), out _);

            Assert.That(At("UI/Frame/Icon").childCount, Is.EqualTo(1));
            Assert.That(At<TMP_Text>("UI/Frame/Icon/Label").text, Is.EqualTo("Go"));
            Assert.That(At<TMP_Text>("UI/Frame/Icon/Label").fontSize, Is.EqualTo(11));
            Assert.That(At<HorizontalLayoutGroup>("UI/Frame/Row").spacing, Is.EqualTo(9));

            Revert(id);

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Other_kind_of_layout_takes_over_what_both_have()
        {
            Build(Frame.Replace("CHILDREN", "{'type': 'empty', 'name': 'Row', 'layout': {'type': 'vertical', 'padding': {'left': 3, 'top': 4}, 'childAlignment': 'bottomRight'}}"));

            Build("{'type': 'empty', 'name': 'Row', 'layout': {'type': 'horizontal', 'padding': {'top': 5}}}", "/UI/Frame", true);

            var group = At<HorizontalLayoutGroup>("UI/Frame/Row");
            Assert.That(group.GetComponents<LayoutGroup>().Length, Is.EqualTo(1));
            Assert.That(new[] { group.padding.left, group.padding.top, group.padding.right }, Is.EqualTo(new[] { 3, 5, 0 }));
            Assert.That(group.childAlignment, Is.EqualTo(TextAnchor.LowerRight));
        }

        [Test]
        public void Same_names_are_ambiguous_before_anything_changes()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'old'}, {'type': 'image', 'name': 'B'}]}");
            Object.Instantiate(At("UI/B").gameObject, At("UI")).name = "B";
            var before = Snapshot();

            Refuse(
                "{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'new'}, {'type': 'image', 'name': 'B', 'style': {'color': 'red'}}]}",
                ToolErrorCodes.AmbiguousObject, null, true, "root.children[1] 'B': 2 objects have this name");
            Refuse(
                "{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'new'}, {'type': 'text', 'name': 'A'}]}",
                ToolErrorCodes.AmbiguousObject, null, true, "root.children[1] 'A': another element of the same parent");
            Refuse(
                "{'type': 'canvas', 'name': 'New', 'children': [{'type': 'empty', 'name': 'A'}, {'type': 'empty', 'name': 'A'}]}",
                ToolErrorCodes.AmbiguousObject, null, false, "root.children[1] 'A'");

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Other_type_is_refused_before_anything_changes()
        {
            Build(Menu);
            var before = Snapshot();

            Refuse(
                @"{'type': 'canvas', 'name': 'Menu', 'children': [{'type': 'panel', 'name': 'Window', 'children': [
                    {'type': 'text', 'name': 'Title', 'text': 'new'}, {'type': 'toggle', 'name': 'Play'}, {'type': 'empty', 'name': 'Quit'}]}]}",
                ToolErrorCodes.InvalidArguments, null, true,
                "root.children[0].children[1] 'Play': the present element is of the type button, and its type cannot be changed to toggle",
                "root.children[0].children[2] 'Quit'");

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Update_needs_names_and_a_new_screen_next_to_one_with_the_same_name_is_told()
        {
            Build("{'type': 'canvas', 'children': [{'type': 'image'}, {'type': 'image'}, {'type': 'image', 'name': 'Image (1)'}]}");
            Assert.That(SceneAccess.ChildrenOf(At("Canvas")).Select(t => t.name), Is.EqualTo(new[] { "Image", "Image (2)", "Image (1)" }));

            Refuse("{'type': 'canvas', 'name': 'Canvas', 'children': [{'type': 'image'}]}", ToolErrorCodes.InvalidArguments, null, true, "root.children[0]: 'name' is missing");
            var data = Build("{'type': 'canvas', 'name': 'Canvas'}");

            Assert.That((string)data["notes"][0], Does.Contain("updateExisting: true"));
            Assert.That((string)data["elements"][0]["path"], Does.StartWith("/Canvas["));
        }

        [Test]
        public void Canvas_in_the_world_can_get_a_size()
        {
            Build("{'type': 'canvas', 'name': 'UI'}");
            At<Canvas>("UI").renderMode = RenderMode.WorldSpace;

            Build("{'type': 'canvas', 'name': 'UI', 'size': [320, 240]}", null, true);

            Assert.That(At("UI").sizeDelta, Is.EqualTo(new Vector2(320, 240)));
        }

        [Test]
        public void New_text_of_a_dropdown_keeps_the_pictures_of_its_options_and_can_be_undone()
        {
            Build(Frame.Replace("CHILDREN", "{'type': 'dropdown', 'name': 'Quality', 'text': 'Low\nMiddle\nHigh'}, {'type': 'image', 'name': 'Shown'}, {'type': 'image', 'name': 'Hint'}"));
            var dropdown = At<TMP_Dropdown>("UI/Frame/Quality");
            var sprites = new[] { "UISprite", "Knob", "Checkmark" }.Select(n => AssetDatabase.GetBuiltinExtraResource<Sprite>($"UI/Skin/{n}.psd")).ToArray();
            for (var i = 0; i < 3; i++)
            {
                dropdown.options[i].image = sprites[i];
                dropdown.options[i].color = new Color(i / 4f, 0, 0);
            }

            dropdown.captionImage = At<Image>("UI/Frame/Shown");
            dropdown.placeholder = At<Image>("UI/Frame/Hint");
            dropdown.SetValueWithoutNotify(2);
            dropdown.RefreshShownValue();
            Undo.ClearAll();
            var before = Snapshot();

            // The first one is new under another name, and the last one has moved.
            var id = Ok("build_ui", Arguments("{'type': 'dropdown', 'name': 'Quality', 'text': 'Lowest\nHigh\nMiddle\nBest'}", "/UI/Frame", true), out _);

            Assert.That(dropdown.options.Select(o => o.text), Is.EqualTo(new[] { "Lowest", "High", "Middle", "Best" }));
            Assert.That(dropdown.options.Select(o => o.image), Is.EqualTo(new[] { sprites[0], sprites[2], sprites[1], null }));
            Assert.That(dropdown.options[1].color.r, Is.EqualTo(0.5f));
            Assert.That(dropdown.captionImage.sprite, Is.SameAs(sprites[1]));
            Assert.That(dropdown.captionImage.enabled, Is.True);

            Revert(id);

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void New_sprite_keeps_the_way_in_which_a_present_image_is_drawn()
        {
            var flat = MakePicture("Flat", SpriteImportMode.Single);
            var button = "UI/Skin/UISprite.psd";
            Build(Frame.Replace("CHILDREN", "{'type': 'image', 'name': 'Health'}, {'type': 'image', 'name': 'Floor'}, {'type': 'panel', 'name': 'Back'}, {'type': 'image', 'name': 'Plain'}"));
            At<Image>("UI/Frame/Health").type = Image.Type.Filled;
            At<Image>("UI/Frame/Floor").type = Image.Type.Tiled;
            Assert.That(At<Image>("UI/Frame/Back").type, Is.EqualTo(Image.Type.Sliced));
            var sliced = new Editor.Objects.ObjectResolver(Editor.EditorSession.Id).GetId(AssetDatabase.GetBuiltinExtraResource<Sprite>(button));

            Build($@"{{'type': 'empty', 'name': 'Frame', 'children': [{{'type': 'image', 'name': 'Health', 'sprite': '{flat}'}}, {{'type': 'image', 'name': 'Floor', 'sprite': '{sliced}'}},
                {{'type': 'image', 'name': 'Back', 'sprite': '{flat}'}}, {{'type': 'image', 'name': 'Plain', 'sprite': '{sliced}'}}]}}", "/UI", true);

            Assert.That(At<Image>("UI/Frame/Health").type, Is.EqualTo(Image.Type.Filled), "A bar would be full for ever.");
            Assert.That(At<Image>("UI/Frame/Floor").type, Is.EqualTo(Image.Type.Tiled));
            Assert.That(At<Image>("UI/Frame/Back").type, Is.EqualTo(Image.Type.Simple));
            Assert.That(At<Image>("UI/Frame/Plain").type, Is.EqualTo(Image.Type.Sliced));
        }

        // ----- Roots in several scenes -----

        [Test]
        public void Root_is_looked_for_in_the_active_scene_only()
        {
            var first = SceneManager.GetActiveScene();
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'first'}]}");
            var canvas = At("UI").gameObject;
            EditorSceneManager.SaveScene(first, Folder + "/First.unity");
            var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            EditorSceneManager.SaveScene(second, Folder + "/Second.unity");
            SceneManager.SetActiveScene(second);

            var hint = Refuse(
                "{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'new'}]}",
                ToolErrorCodes.InvalidArguments, null, true, "root 'UI': ", "no root with this name in the active scene 'Second'", "'First'");
            Assert.That(hint, Does.Contain("set_active_scene"));
            Assert.That(canvas.GetComponentInChildren<TMP_Text>().text, Is.EqualTo("first"));
            Assert.That(second.rootCount, Is.Zero);

            // One in each scene is not ambiguous.
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'second'}]}");
            var data = Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'new'}]}", null, true);

            Assert.That((int)data["createdCount"], Is.Zero);
            Assert.That(At<TMP_Text>("UI/A").text, Is.EqualTo("new"));
            Assert.That(canvas.GetComponentInChildren<TMP_Text>().text, Is.EqualTo("first"));
        }

        [Test]
        public void Two_roots_with_one_name_can_be_told_apart_only_by_what_is_in_them()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'A', 'text': 'old'}]}");
            Object.Instantiate(At("UI").gameObject).name = "UI";

            var hint = Refuse("{'type': 'canvas', 'name': 'UI'}", ToolErrorCodes.AmbiguousObject, null, true, "root 'UI': 2 objects have this name");

            // As 'parent' the right one would get the canvas as a child.
            Assert.That(hint, Does.Contain("Rename").And.Contain("what is inside"));
        }

        // ----- The content of something that scrolls -----

        [Test]
        public void Content_of_a_scroll_view_without_a_layout_reaches_to_the_last_child()
        {
            Build(Frame.Replace("CHILDREN", @"{'type': 'scrollView', 'name': 'Scroll', 'size': [300, 200], 'children': [
                {'type': 'image', 'name': 'Top', 'anchor': 'topCenter', 'size': [100, 50]},
                {'type': 'image', 'name': 'Low', 'anchor': 'topLeft', 'offset': [10, -700], 'size': [100, 50]}]}"));
            var scroll = At<ScrollRect>("UI/Frame/Scroll");
            Assert.That(scroll.content.rect.size, Is.EqualTo(new Vector2(300, 750)));

            // From the middle it goes down as the content grows.
            Undo.ClearAll();
            var before = Snapshot();
            var id = Ok("build_ui", Arguments("{'type': 'scrollView', 'name': 'Scroll', 'children': [{'type': 'image', 'name': 'Center', 'anchor': 'center', 'offset': [0, -500], 'size': [40, 40]}]}", "/UI/Frame", true), out _);
            Assert.That(scroll.content.rect.height, Is.EqualTo(1040));
            AssertInside(scroll.content);
            Revert(id);
            Assert.That(Snapshot(), Is.EqualTo(before));

            Build("{'type': 'image', 'name': 'Last', 'anchor': 'topLeft', 'offset': [0, -900], 'size': [40, 40]}", "/UI/Frame/Scroll");
            Assert.That(scroll.content.rect.height, Is.EqualTo(940), "Also when the scroll view is given as the parent.");

            // What somebody has made longer stays.
            scroll.content.sizeDelta = new Vector2(0, 5000);
            Build("{'type': 'scrollView', 'name': 'Scroll', 'children': [{'type': 'image', 'name': 'Top', 'style': {'color': 'red'}}]}", "/UI/Frame", true);
            Assert.That(scroll.content.rect.height, Is.EqualTo(5000));
        }

        [Test]
        public void Content_grows_to_the_side_where_the_view_scrolls_and_counts_what_a_child_grows_to()
        {
            Build(Frame.Replace("CHILDREN", "{'type': 'scrollView', 'name': 'Scroll', 'size': [300, 200]}"));
            var scroll = At<ScrollRect>("UI/Frame/Scroll");
            scroll.horizontal = true;

            Build(@"{'type': 'scrollView', 'name': 'Scroll', 'children': [{'type': 'panel', 'name': 'Column', 'anchor': 'topLeft', 'offset': [400, 0],
                'layout': {'type': 'vertical', 'fit': 'content'}, 'children': [{'type': 'image', 'name': 'A', 'size': [100, 450]}, {'type': 'image', 'name': 'B', 'size': [100, 50]}]}]}", "/UI/Frame", true);

            Assert.That(scroll.content.rect.size, Is.EqualTo(new Vector2(500, 500)));
        }

        [Test]
        public void Scroll_view_without_a_content_is_refused_before_anything_changes()
        {
            Build(Frame.Replace("CHILDREN", "{'type': 'scrollView', 'name': 'Scroll'}, {'type': 'text', 'name': 'A', 'text': 'old'}"));
            At<ScrollRect>("UI/Frame/Scroll").content = null;
            var before = Snapshot();

            foreach (var member in new[] { "'layout': 'vertical'", "'children': [{'type': 'image', 'name': 'B'}]" })
            {
                Refuse(
                    $"{{'type': 'empty', 'name': 'Frame', 'children': [{{'type': 'text', 'name': 'A', 'text': 'new'}}, {{'type': 'scrollView', 'name': 'Scroll', {member}}}]}}",
                    ToolErrorCodes.InvalidArguments, "/UI", true, "root.children[1] 'Scroll': ", "has no content");
            }

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void New_list_has_a_small_padding_unless_one_is_given()
        {
            Build(Frame.Replace("CHILDREN", @"{'type': 'list', 'name': 'Plain', 'children': [{'type': 'image', 'name': 'A', 'size': [10, 20]}]},
                {'type': 'list', 'name': 'None', 'layout': {'type': 'vertical', 'padding': 0}}, {'type': 'list', 'name': 'Own', 'layout': {'type': 'vertical', 'padding': {'left': 3}}},
                {'type': 'list', 'name': 'Spaced', 'layout': {'type': 'vertical', 'spacing': 4}}, {'type': 'scrollView', 'name': 'View', 'layout': 'vertical'}"));

            Assert.That(Paddings(), Is.EqualTo(new[] { "Plain 8 8 8 8", "None 0 0 0 0", "Own 3 0 0 0", "Spaced 8 8 8 8", "View 0 0 0 0" }));

            var padding = At<ScrollRect>("UI/Frame/Plain").content.GetComponent<LayoutGroup>();
            padding.padding = new RectOffset(1, 1, 1, 1);
            Build("{'type': 'list', 'name': 'Plain', 'layout': {'type': 'vertical', 'spacing': 2}}", "/UI/Frame", true);
            Assert.That(Paddings()[0], Is.EqualTo("Plain 1 1 1 1"), "That of a list that is there stays.");

            static string[] Paddings()
            {
                return SceneAccess.ChildrenOf(At("UI/Frame")).Select(t => (t.name, p: t.GetComponent<ScrollRect>().content.GetComponent<LayoutGroup>().padding))
                    .Select(x => $"{x.name} {x.p.left} {x.p.top} {x.p.right} {x.p.bottom}").ToArray();
            }
        }

        // ----- Parts, sprites, layouts, prefabs -----

        [Test]
        public void Part_of_a_new_element_is_described_as_a_child()
        {
            var data = Build(Frame.Replace("CHILDREN", @"
                {'type': 'button', 'name': 'Play', 'text': 'Play', 'style': {'color': '#FFFFFF'}, 'children': [
                    {'type': 'text', 'name': 'Label', 'style': {'color': '#00FF00', 'alignment': 'topLeft'}},
                    {'type': 'image', 'name': 'Icon', 'anchor': 'middleLeft', 'size': [40, 40]}]}"));

            Assert.That(At("UI/Frame/Play").childCount, Is.EqualTo(2));
            var label = At<TMP_Text>("UI/Frame/Play/Label");
            Assert.That(label.color, Is.EqualTo(Color.green));
            Assert.That(label.text, Is.EqualTo("Play"));
            Assert.That(label.alignment, Is.EqualTo(TextAlignmentOptions.TopLeft));
            Assert.That(label.rectTransform.anchorMax, Is.EqualTo(Vector2.one), "Its place stays.");
            Assert.That((int)data["createdCount"], Is.EqualTo(4));
        }

        [Test]
        public void Sprite_is_found_by_the_path_of_its_picture()
        {
            var one = MakePicture("One", SpriteImportMode.Single);
            var none = MakePicture("None", null);
            var two = MakePicture("Two", SpriteImportMode.Multiple);

            Build(Frame.Replace("CHILDREN", $"{{'type': 'image', 'name': 'A', 'sprite': '{one}'}}, {{'type': 'panel', 'name': 'B', 'sprite': '{one}'}}"));

            Assert.That(AssetDatabase.GetAssetPath(At<Image>("UI/Frame/A").sprite), Is.EqualTo(one));
            Assert.That(At<Image>("UI/Frame/B").color, Is.EqualTo(Color.white), "The picture is not darkened.");

            var hint = Refuse($"{{'type': 'image', 'sprite': '{none}'}}", ToolErrorCodes.InvalidArguments, "/UI", false, "root 'Image': ", "has no Sprite");
            Assert.That(hint, Does.Contain("set_import_settings"));
            var message = Refuse($"{{'type': 'image', 'sprite': '{two}'}}", ToolErrorCodes.AmbiguousObject, "/UI", false, "has 2 sprites", "left", "right");
            var id = message.Substring(message.IndexOf("right (") + 7).Split(')')[0];
            Build($"{{'type': 'image', 'name': 'C', 'sprite': '{id}'}}", "/UI");
            Assert.That(At<Image>("UI/C").sprite.name, Is.EqualTo("right"));
            Refuse($"{{'type': 'image', 'sprite': '{Folder}/No.png'}}", ToolErrorCodes.ObjectNotFound, "/UI", false, "There is no asset");
            Refuse($"{{'type': 'text', 'style': {{'font': '{one}'}}}}", ToolErrorCodes.InvalidArguments, "/UI", false, "not a TMP_FontAsset");
        }

        [Test]
        public void Fit_decides_whether_the_children_or_the_container_give_the_size()
        {
            const string children = "'children': [{'type': 'image', 'name': 'A', 'size': [100, 40]}, {'type': 'image', 'name': 'B', 'size': [200, 60]}]";
            Build(Frame.Replace("CHILDREN", $@"
                {{'type': 'panel', 'name': 'None', 'size': [500, 300], 'layout': {{'type': 'vertical', 'spacing': 10, 'padding': 5}}, {children}}},
                {{'type': 'panel', 'name': 'Content', 'layout': {{'type': 'vertical', 'spacing': 10, 'padding': 5, 'fit': 'content'}}, {children}}},
                {{'type': 'panel', 'name': 'Expand', 'size': [500, 300], 'layout': {{'type': 'vertical', 'spacing': 10, 'padding': 5, 'fit': 'expand'}}, {children}}},
                {{'type': 'panel', 'name': 'Grid', 'size': [500, 300], 'layout': 'grid', {children}}},
                {{'type': 'list', 'name': 'List', 'size': [500, 80], 'layout': {{'type': 'vertical', 'padding': 0}}, {children}}}"));
            foreach (var group in At("UI").GetComponentsInChildren<LayoutGroup>())
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)group.transform);
            }

            AssertSizes("None", new Vector2(500, 300), new Vector2(100, 40), new Vector2(200, 60));
            AssertSizes("Content", new Vector2(210, 120), new Vector2(100, 40), new Vector2(200, 60));
            AssertSizes("Grid", new Vector2(500, 300), new Vector2(200, 60), new Vector2(200, 60));
            // 280 are left for both: what they prefer, and the rest in equal parts.
            AssertSizes("Expand", new Vector2(500, 300), new Vector2(490, 130), new Vector2(490, 150));

            var content = At<ScrollRect>("UI/Frame/List").content;
            Assert.That(content.rect.size, Is.EqualTo(new Vector2(500, 100)), "The content of a list is as long as its items.");
            Assert.That(((RectTransform)content.Find("A")).rect.size, Is.EqualTo(new Vector2(500, 40)), "An item is as wide as the list and keeps its height.");
        }

        [Test]
        public void Horizontal_scroll_view_grows_to_the_side()
        {
            Build(Frame.Replace("CHILDREN", @"{'type': 'scrollView', 'name': 'Row', 'size': [300, 100], 'layout': {'type': 'horizontal', 'fit': 'expand'},
                'children': [{'type': 'image', 'name': 'A', 'size': [250, 40]}, {'type': 'image', 'name': 'B', 'size': [250, 40]}]}"));
            var scroll = At<ScrollRect>("UI/Frame/Row");
            LayoutRebuilder.ForceRebuildLayoutImmediate(scroll.content);

            Assert.That(scroll.horizontal && !scroll.vertical, Is.True);
            Assert.That(scroll.content.rect.size, Is.EqualTo(new Vector2(500, 100)));
            Assert.That(((RectTransform)scroll.content.Find("A")).rect.size, Is.EqualTo(new Vector2(250, 100)));
        }

        [Test]
        public void Elements_can_be_built_inside_of_a_prefab_file()
        {
            var path = Folder + "/Window.prefab";
            var source = new GameObject("Window", typeof(RectTransform));
            PrefabUtility.SaveAsPrefabAsset(source, path);
            Object.DestroyImmediate(source);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Empty.unity");

            var id = Ok("build_ui", Arguments("{'type': 'button', 'name': 'Close', 'text': 'X'}", path + "#/Window", false), out var data);

            Assert.That(data["eventSystem"], Is.Null);
            Assert.That((string)data["elements"][0]["id"], Is.EqualTo(path + "#/Window/Close"));
            var label = AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Close/Label").GetComponent<TMP_Text>();
            Assert.That(label.text, Is.EqualTo("X"));
            Assert.That(label.font, Is.Not.Null);
            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects().Select(g => g.name), Is.Empty);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);

            Build("{'type': 'button', 'name': 'Close', 'text': 'Y'}", path + "#/Window", true);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Close/Label").GetComponent<TMP_Text>().text, Is.EqualTo("Y"));

            var report = new Editor.Journal.OperationUndo(Bridge.Store.Journal, Bridge.Store.Files, Bridge.Policy).Revert(id, true, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.childCount, Is.Zero);
        }

        [Test]
        public void Tools_have_their_levels_and_work_only_in_edit_mode()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools["build_ui"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tools["import_tmp_resources"].Access, Is.EqualTo(AccessLevel.AssetWrite));
            Assert.That(tools["check_font_glyphs"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools.Values.Where(t => t.Access != AccessLevel.ReadOnly).Select(t => t.Modes), Is.All.EqualTo(ToolModes.Edit));
        }

        private static void AssertSizes(string name, Vector2 container, Vector2 first, Vector2 second)
        {
            var rect = At("UI/Frame/" + name);
            Assert.That(rect.rect.size, Is.EqualTo(container), name);
            Assert.That(((RectTransform)rect.Find("A")).rect.size, Is.EqualTo(first), name);
            Assert.That(((RectTransform)rect.Find("B")).rect.size, Is.EqualTo(second), name);
        }

        private static void AssertInside(RectTransform content)
        {
            foreach (RectTransform child in content)
            {
                var low = child.anchorMin.y * content.rect.height + child.offsetMin.y;
                var high = child.anchorMax.y * content.rect.height + child.offsetMax.y;
                Assert.That(low >= -0.01f && high <= content.rect.height + 0.01f, Is.True, $"{child.name}: {low} - {high} of {content.rect.height}");
            }
        }

        private static void AssertNothingHappened()
        {
            Assert.That(RootCount(), Is.Zero);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        // Everything that is serialized, by the paths of the objects. Those that start with one of the given paths are left out.
        private static string[] Snapshot(params string[] without)
        {
            // Unity does this at the next frame, and it must not look like a change made by a tool.
            foreach (var group in Object.FindObjectsByType<LayoutGroup>(FindObjectsSortMode.None))
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)group.transform);
            }

            foreach (var text in Object.FindObjectsByType<TMP_Text>(FindObjectsSortMode.None))
            {
                text.ForceMeshUpdate();
            }

            Canvas.ForceUpdateCanvases();
            var all = new Dictionary<string, string>();
            foreach (var transform in SceneManager.GetActiveScene().GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Transform>(true)))
            {
                var path = ScenePaths.Of(transform);
                if (without.Any(path.StartsWith))
                {
                    continue;
                }

                // The list of children is in the transform, and some of them may be left out.
                all[path] = string.Join("\n", transform.GetComponents<Component>().Select(
                    c => c is Transform t && without.Length > 0 ? t.name + (t as RectTransform)?.rect : EditorJsonUtility.ToJson(c)));
            }

            return all.Select(p => p.Key + ": " + p.Value).OrderBy(p => p, System.StringComparer.Ordinal).ToArray();
        }

        private static string MakePicture(string name, SpriteImportMode? mode)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(8, 4);
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            if (mode == null)
            {
                return path;
            }

            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = mode.Value;
            if (mode == SpriteImportMode.Multiple)
            {
#pragma warning disable CS0618 // The new way needs the package 2D Sprite.
                importer.spritesheet = new[]
                {
                    new SpriteMetaData { name = "left", rect = new Rect(0, 0, 4, 4) }, new SpriteMetaData { name = "right", rect = new Rect(4, 0, 4, 4) }
                };
#pragma warning restore CS0618
            }

            importer.SaveAndReimport();
            return path;
        }
    }
}
