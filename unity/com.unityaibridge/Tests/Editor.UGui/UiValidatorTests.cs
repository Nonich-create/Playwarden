using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TMPro;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Sdk;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using UnityEngine.UIElements;
using Image = UnityEngine.UI.Image;

namespace UnityAiBridge.Tools.UGui.Tests
{
    /// <summary>Every code of validate_ui, and above all what must not be reported. One unit of the canvas is one pixel.</summary>
    public class UiValidatorTests : UiTestBase
    {
        private static readonly (int Width, int Height) Wide = (1920, 1080);
        private static readonly (int Width, int Height) Tall = (1080, 2400);

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        // ----- a good screen -----

        [Test]
        public void Screen_with_every_kind_of_element_has_no_findings()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [
                {'type': 'image', 'name': 'Back', 'anchor': 'stretch', 'offset': {'left': -50, 'top': -50, 'right': -50, 'bottom': -50}},
                {'type': 'text', 'name': 'Title', 'anchor': 'topCenter', 'offset': [0, -120], 'size': [800, 100], 'text': 'Главное меню', 'style': {'fontSize': 72, 'alignment': 'center'}},
                {'type': 'empty', 'name': 'Menu', 'size': [400, 500], 'layout': {'type': 'vertical', 'spacing': 10}, 'children': [
                    {'type': 'button', 'name': 'Play', 'text': 'Play'}, {'type': 'toggle', 'name': 'Sound', 'text': 'Sound'}, {'type': 'slider', 'name': 'Volume'},
                    {'type': 'inputField', 'name': 'Name', 'text': 'Your name'}, {'type': 'dropdown', 'name': 'Quality', 'text': 'Low\nHigh'}]},
                {'type': 'list', 'name': 'List', 'anchor': 'bottomCenter', 'offset': [0, 40], 'size': [500, 200], 'children': [
                    {'type': 'button', 'name': 'A', 'text': 'A'}, {'type': 'button', 'name': 'B', 'text': 'B'}, {'type': 'button', 'name': 'C', 'text': 'C'},
                    {'type': 'button', 'name': 'D', 'text': 'D'}, {'type': 'button', 'name': 'E', 'text': 'E'}, {'type': 'button', 'name': 'F', 'text': 'F'}]}]}");

            var result = Validate("/UI", Wide, Tall);

            Assert.That(Describe(result), Is.Empty);
            Assert.That((int)result["total"], Is.Zero);
            Assert.That((int)result["checked"], Is.GreaterThan(20));
            Assert.That((string)result["canvas"], Is.EqualTo("/UI"));
            Assert.That(result["note"], Is.Null);
        }

        [Test]
        public void Scene_is_not_changed()
        {
            Make("{'type': 'button', 'name': 'Play', 'anchor': 'topLeft', 'offset': [-100, 0]}");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");
            var objects = Resources.FindObjectsOfTypeAll<GameObject>().Length;
            var previews = EditorSceneManager.previewSceneCount;

            Assert.That(Describe(Validate("/UI", Wide, Tall)), Is.Not.Empty);

            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(previews));
            Assert.That(Resources.FindObjectsOfTypeAll<GameObject>().Length, Is.EqualTo(objects));
        }

        // ----- OFF_SCREEN -----

        [Test]
        public void Button_over_the_edge_is_found_with_its_side_and_only_where_it_happens()
        {
            Make("{'type': 'button', 'name': 'Play', 'anchor': 'topLeft', 'offset': [1000, -10], 'size': [200, 60], 'text': 'Play'}");

            var result = Validate("/UI", Wide, Tall, (1150, 800));

            var finding = result["findings"].Single();
            Assert.That((string)finding["code"], Is.EqualTo("OFF_SCREEN"));
            Assert.That((string)finding["path"], Is.EqualTo("/UI/Play"));
            Assert.That((string)finding["id"], Is.Not.Empty);
            Assert.That((string)finding["message"], Does.Contain("120 pixels at the right"));
            Assert.That(finding["resolutions"].Select(r => (string)r), Is.EqualTo(new[] { "1080x2400", "1150x800" }), "One entry for all of them.");
        }

        [Test]
        public void Elements_entirely_outside_are_found_pictures_too_but_not_a_picture_that_is_only_bigger()
        {
            Make(@"{'type': 'image', 'name': 'Lost', 'anchor': 'topRight', 'offset': [150, 0]},
                {'type': 'image', 'name': 'Wallpaper', 'size': [5000, 5000]},
                {'type': 'panel', 'name': 'Window', 'anchor': 'bottomLeft', 'offset': [0, -500], 'size': [400, 400], 'children': [{'type': 'button', 'name': 'Close', 'text': 'Close'}]}");

            var found = Describe(Validate("/UI", Wide));

            Assert.That(found, Is.EquivalentTo(new[] { "OFF_SCREEN /UI/Lost", "OFF_SCREEN /UI/Window" }), "Not the parts of the window one by one.");
        }

        [Test]
        public void Wide_element_of_a_text_may_stick_out_but_not_its_letters()
        {
            Make(@"{'type': 'text', 'name': 'Fine', 'anchor': 'topCenter', 'size': [3000, 60], 'text': 'Short', 'style': {'alignment': 'center'}},
                {'type': 'text', 'name': 'Cut', 'anchor': 'bottomRight', 'offset': [200, 0], 'size': [300, 60], 'text': 'A long text at the edge', 'style': {'fontSize': 24}}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OFF_SCREEN /UI/Cut" }));
        }

        [Test]
        public void Items_of_a_list_that_are_scrolled_away_are_on_no_screen_on_purpose()
        {
            Make("{'type': 'list', 'name': 'List', 'anchor': 'stretchBottom', 'size': [null, 200], 'children': [" + string.Join(", ", Enumerable.Range(0, 20).Select(i => $"{{'type': 'button', 'name': 'B{i}', 'text': 'Item {i}'}}")) + "]}");

            Assert.That(Describe(Validate("/UI", Wide, Tall)), Is.Empty);
        }

        [Test]
        public void Thin_line_just_outside_of_the_screen_is_found_like_anything_else()
        {
            Make("{'type': 'image', 'name': 'Line', 'anchor': 'stretchLeft', 'offset': {'left': -1}, 'size': [1, null]}, {'type': 'button', 'name': 'Edge', 'anchor': 'topRight', 'offset': [2, 0], 'size': [2, 50]}");

            var result = Validate("/UI", Wide);

            Assert.That(Describe(result), Is.EqualTo(new[] { "OFF_SCREEN /UI/Line", "OFF_SCREEN /UI/Edge" }));
            Assert.That((string)result["findings"][0]["message"], Does.Contain("beyond the left edge"));
        }

        [Test]
        public void What_no_scrolling_can_reach_is_found()
        {
            Make(@"{'type': 'scrollView', 'name': 'View', 'size': [400, 300], 'children': [{'type': 'button', 'name': 'Top', 'anchor': 'topCenter', 'size': [300, 60]},
                {'type': 'button', 'name': 'Low', 'anchor': 'topCenter', 'offset': [0, -900], 'size': [300, 60]}]}");
            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty, "The content is long enough.");

            At("UI/View/Viewport/Content").sizeDelta = new Vector2(0, 930);
            var result = Validate("/UI", Wide);
            Assert.That(Describe(result), Is.EqualTo(new[] { "OFF_SCREEN /UI/View/Viewport/Content/Low" }));
            Assert.That((string)result["findings"][0]["message"], Does.Contain("30 pixels at the bottom").And.Contain("'View'").And.Contain("scroll"));

            At("UI/View/Viewport/Content").sizeDelta = new Vector2(0, 960);
            At<ScrollRect>("UI/View").vertical = false;
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OFF_SCREEN /UI/View/Viewport/Content/Low" }), "It does not scroll that way.");
        }

        // ----- OVERLAP -----

        [Test]
        public void Elements_that_run_into_each_other_on_a_narrow_screen_are_found_there()
        {
            Make(@"{'type': 'button', 'name': 'Left', 'anchor': 'topLeft', 'size': [700, 80], 'text': 'Left'},
                {'type': 'button', 'name': 'Right', 'anchor': 'topRight', 'size': [700, 80], 'text': 'Right'}");

            var result = Validate("/UI", Wide, Tall);

            var finding = result["findings"].Single();
            Assert.That((string)finding["code"], Is.EqualTo("OVERLAP"));
            Assert.That((string)finding["path"], Is.EqualTo("/UI/Right"));
            Assert.That((string)finding["other"], Is.EqualTo("/UI/Left"));
            Assert.That((string)finding["message"], Does.Contain("320x80"));
            Assert.That(finding["resolutions"].Select(r => (string)r), Is.EqualTo(new[] { "1080x2400" }));
        }

        [Test]
        public void Hidden_and_transparent_elements_do_not_overlap()
        {
            Make(string.Join(", ", new[] { "Seen", "Off", "Faint", "Closed", "Shrunk", "Disabled" }.Select(n => $"{{'type': 'button', 'name': '{n}', 'size': [300, 80]}}")));
            At("UI/Off").gameObject.SetActive(false);
            At<Image>("UI/Faint").color = Color.clear;
            At("UI/Closed").gameObject.AddComponent<CanvasGroup>().alpha = 0;
            At("UI/Shrunk").localScale = Vector3.zero;
            At<Image>("UI/Disabled").enabled = false;

            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);

            At<Image>("UI/Faint").color = Color.white;
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Faint /UI/Seen" }));
        }

        [Test]
        public void What_lies_over_another_on_purpose_is_not_reported()
        {
            Make(@"{'type': 'button', 'name': 'Card', 'anchor': 'topLeft', 'size': [400, 400]},
                {'type': 'text', 'name': 'Caption', 'anchor': 'topLeft', 'offset': [20, -20], 'size': [360, 60], 'text': 'On the card'},
                {'type': 'button', 'name': 'Cross', 'anchor': 'topLeft', 'offset': [340, -10], 'size': [50, 50]},
                {'type': 'button', 'name': 'Behind', 'size': [300, 80], 'text': 'Behind the window'},
                {'type': 'panel', 'name': 'Window', 'size': [600, 400], 'children': [{'type': 'button', 'name': 'Yes', 'size': [200, 60], 'text': 'Yes'}]},
                {'type': 'button', 'name': 'Below', 'anchor': 'bottomLeft', 'size': [300, 80]},
                {'type': 'button', 'name': 'Above', 'anchor': 'bottomLeft', 'offset': [0, 78], 'size': [300, 80]}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);
        }

        [Test]
        public void Panels_that_collide_are_found_by_what_is_on_them()
        {
            Make(@"{'type': 'panel', 'name': 'Left', 'anchor': 'topLeft', 'size': [800, 400], 'children': [{'type': 'button', 'name': 'A', 'anchor': 'topRight', 'size': [300, 80]}]},
                {'type': 'panel', 'name': 'Right', 'anchor': 'topRight', 'size': [800, 400], 'children': [{'type': 'button', 'name': 'B', 'anchor': 'topLeft', 'size': [300, 80]}]}");

            Assert.That(Describe(Validate("/UI", Wide, Tall)), Is.EqualTo(new[] { "OVERLAP /UI/Right/B /UI/Left/A" }));
        }

        [Test]
        public void List_over_a_slider_is_one_finding_and_not_one_for_every_item()
        {
            Make(@"{'type': 'slider', 'name': 'Volume', 'anchor': 'bottomRight', 'size': [400, 40]},
                {'type': 'list', 'name': 'List', 'anchor': 'bottomRight', 'offset': [-300, 0], 'size': [500, 300], 'children': [{'type': 'button', 'name': 'A', 'size': [null, 250]}, {'type': 'button', 'name': 'B', 'size': [null, 250]}]}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/List /UI/Volume" }));
        }

        [Test]
        public void Popup_over_a_menu_with_a_dimmer_beside_it_is_not_reported()
        {
            Make(@"{'type': 'panel', 'name': 'Menu', 'size': [500, 600], 'children': [{'type': 'button', 'name': 'Play', 'size': [400, 80], 'text': 'Play'}, {'type': 'text', 'name': 'Hint', 'anchor': 'bottomCenter', 'size': [400, 60], 'text': 'Press any key'}]},
                {'type': 'image', 'name': 'Dimmer', 'anchor': 'stretch', 'style': {'color': '#00000080'}},
                {'type': 'empty', 'name': 'Popup', 'size': [700, 300], 'children': [{'type': 'button', 'name': 'Yes', 'anchor': 'middleRight', 'size': [300, 60]}]}");

            Assert.That(Describe(Validate("/UI", Wide, Tall)), Is.Empty);

            At<Image>("UI/Dimmer").color = new Color(0, 0, 0, 0.1f);
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Popup/Yes /UI/Menu/Play" }), "Hardly seen, it divides nothing.");

            At<Image>("UI/Dimmer").color = new Color(0, 0, 0, 0.5f);
            At("UI/Dimmer").SetAsFirstSibling();
            Assert.That(Describe(Validate("/UI", Wide)), Is.Not.Empty, "Behind both.");
        }

        [Test]
        public void Window_that_hides_a_part_of_a_menu_is_not_reported_but_one_to_look_through_is()
        {
            Make(@"{'type': 'panel', 'name': 'Menu', 'anchor': 'middleLeft', 'size': [700, 600], 'children': [{'type': 'button', 'name': 'Play', 'size': [600, 80], 'text': 'Play'}]},
                {'type': 'image', 'name': 'Window', 'size': [1000, 400], 'style': {'color': '#FFFFFF'}, 'children': [{'type': 'button', 'name': 'Yes', 'anchor': 'middleLeft', 'size': [300, 60]}]}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);

            At<Image>("UI/Window").color = new Color(0, 0, 0, 0.6f);
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Window/Yes /UI/Menu/Play" }));
        }

        [Test]
        public void Panels_of_both_sides_that_collide_are_found_although_nothing_shines_through()
        {
            Make(@"{'type': 'panel', 'name': 'Left', 'anchor': 'topLeft', 'size': [800, 400], 'style': {'color': '#FFFFFF'}, 'children': [{'type': 'button', 'name': 'A', 'anchor': 'topRight', 'size': [300, 80]}]},
                {'type': 'panel', 'name': 'Right', 'anchor': 'topRight', 'size': [800, 400], 'style': {'color': '#FFFFFF'}, 'children': [{'type': 'button', 'name': 'B', 'anchor': 'topLeft', 'size': [300, 80]}]}");

            Assert.That(Describe(Validate("/UI", Wide, Tall)), Is.EqualTo(new[] { "OVERLAP /UI/Right/B /UI/Left/A" }));
        }

        [Test]
        public void Number_on_a_bar_is_not_reported_at_the_default_sizes()
        {
            Make(@"{'type': 'slider', 'name': 'Health', 'anchor': 'topLeft', 'offset': [50, -50]}, {'type': 'text', 'name': 'Number', 'anchor': 'topLeft', 'offset': [50, -40], 'size': [320, 50], 'text': '75 / 100', 'style': {'alignment': 'center'}},
                {'type': 'slider', 'name': 'Volume', 'anchor': 'bottomLeft', 'offset': [50, 50]}, {'type': 'text', 'name': 'Low', 'anchor': 'bottomLeft', 'offset': [50, 25], 'size': [320, 50], 'text': 'Volume'}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Low /UI/Volume" }), "That one sticks out below.");
        }

        [Test]
        public void Canvas_with_an_order_of_its_own_lies_above_or_below_what_the_hierarchy_says()
        {
            Make(@"{'type': 'canvas', 'name': 'Popup', 'children': [{'type': 'image', 'name': 'Back', 'anchor': 'stretch'}, {'type': 'button', 'name': 'Yes', 'anchor': 'center', 'size': [200, 60]}]},
                {'type': 'button', 'name': 'Play', 'size': [400, 80]}");
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Play /UI/Popup/Yes" }));

            var popup = At<Canvas>("UI/Popup");
            popup.overrideSorting = true;
            popup.sortingOrder = 5;
            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty, "Its background hides the button.");

            At<Image>("UI/Popup/Back").enabled = false;
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OVERLAP /UI/Popup/Yes /UI/Play" }));
        }

        [Test]
        public void Canvas_with_an_order_of_its_own_is_not_cut_by_the_masks_above_it()
        {
            Make(@"{'type': 'empty', 'name': 'Cut', 'anchor': 'topLeft', 'size': [100, 100], 'children': [{'type': 'canvas', 'name': 'Hint', 'anchor': 'topLeft', 'offset': [-300, 0], 'size': [200, 60], 'children': [{'type': 'button', 'name': 'Yes', 'size': [200, 60]}]}]}");
            At("UI/Cut").gameObject.AddComponent<RectMask2D>();
            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);

            At<Canvas>("UI/Cut/Hint").overrideSorting = true;

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OFF_SCREEN /UI/Cut/Hint/Yes" }));
        }

        // ----- TEXT_OVERFLOW -----

        [Test]
        public void Text_that_does_not_fit_is_found_also_in_a_row_that_is_scrolled_away()
        {
            Make("{'type': 'list', 'name': 'List', 'size': [300, 200], 'children': ["
                 + string.Join(", ", Enumerable.Range(0, 10).Select(i => $"{{'type': 'text', 'name': 'T{i}', 'size': [null, 40], 'text': '{(i == 8 ? "A row that is much too long for the width of this small list" : "Row")}'}}")) + "]}");

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "TEXT_OVERFLOW /UI/List/Viewport/Content/T8" }));

            // What another mask cuts away is hidden on purpose.
            At("UI/List").gameObject.AddComponent<RectMask2D>();
            var page = At("UI/List/Viewport/Content/T8");
            page.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            Object.DestroyImmediate(At<ScrollRect>("UI/List"));
            page.anchoredPosition = new Vector2(0, -2000);
            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);
        }

        [Test]
        public void Text_that_does_not_fit_is_found_with_the_size_it_needs()
        {
            Make(@"{'type': 'text', 'name': 'Story', 'anchor': 'topLeft', 'offset': [100, -100], 'size': [200, 40], 'text': 'This story is much too long for such a small box', 'style': {'fontSize': 30}},
                {'type': 'text', 'name': 'Fits', 'anchor': 'bottomLeft', 'offset': [100, 100], 'size': [900, 40], 'text': 'This story is not too long for a wide box', 'style': {'fontSize': 30}},
                {'type': 'button', 'name': 'Buy', 'anchor': 'center', 'size': [120, 60], 'text': 'Buy everything now'}");
            At<TMP_Text>("UI/Buy/Label").textWrappingMode = TextWrappingModes.NoWrap;

            var result = Validate("/UI", Wide);

            Assert.That(Describe(result), Is.EquivalentTo(new[] { "TEXT_OVERFLOW /UI/Story", "TEXT_OVERFLOW /UI/Buy/Label" }));
            var story = (string)result["findings"].Single(f => (string)f["path"] == "/UI/Story")["message"];
            Assert.That(story, Does.Contain("This story is much too long").And.Contain("has 200x40"));
        }

        [TestCase(TextOverflowModes.Ellipsis, "dots")]
        [TestCase(TextOverflowModes.Truncate, "not drawn")]
        public void Text_that_is_cut_is_found_too(TextOverflowModes mode, string how)
        {
            Make("{'type': 'text', 'name': 'Name', 'size': [200, 50], 'text': 'A very long name of a hero', 'style': {'fontSize': 30}}");
            At<TMP_Text>("UI/Name").overflowMode = mode;
            At<TMP_Text>("UI/Name").textWrappingMode = TextWrappingModes.NoWrap;

            var finding = Validate("/UI", Wide)["findings"].Single();

            Assert.That((string)finding["code"], Is.EqualTo("TEXT_OVERFLOW"));
            Assert.That((string)finding["message"], Does.Contain(how));
        }

        [Test]
        public void Old_text_is_checked_too()
        {
            Make("");
            foreach (var (name, words, y) in new[] { ("Long", "A text that needs several lines but has only one", 100), ("Short", "Short", -100) })
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.transform.SetParent(At("UI"), false);
                var text = go.AddComponent<Text>();
                text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                text.fontSize = 24;
                text.text = words;
                text.rectTransform.sizeDelta = new Vector2(200, 30);
                text.rectTransform.anchoredPosition = new Vector2(0, y);
            }

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "TEXT_OVERFLOW /UI/Long" }));

            At<Text>("UI/Short").font = null;
            Assert.That(Describe(Validate("/UI", Wide)), Does.Contain("MISSING_FONT /UI/Short"));
        }

        // ----- the input -----

        [Test]
        public void Screen_without_an_event_system_is_found_only_when_there_is_something_to_click()
        {
            Make("{'type': 'button', 'name': 'Play'}");
            var system = Object.FindFirstObjectByType<EventSystem>();
            system.gameObject.SetActive(false);

            var finding = Validate("/UI", Wide, Tall)["findings"].Single();
            Assert.That((string)finding["code"], Is.EqualTo("NO_EVENT_SYSTEM"));
            Assert.That((string)finding["path"], Is.EqualTo("/UI"));
            Assert.That((string)finding["message"], Does.Contain("switched off"));
            Assert.That(finding["resolutions"], Is.Null);

            Object.DestroyImmediate(system.gameObject);
            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "NO_EVENT_SYSTEM /UI" }));

            Object.DestroyImmediate(At("UI/Play").gameObject);
            Assert.That(Describe(Validate("/UI", Wide)), Is.Empty);
        }

        [Test]
        public void Event_system_without_a_module_is_found()
        {
            Make("{'type': 'button', 'name': 'Play'}");
            var system = Object.FindFirstObjectByType<EventSystem>();
            Object.DestroyImmediate(system.GetComponent<BaseInputModule>());

            var finding = Validate("/UI", Wide)["findings"].Single();

            Assert.That((string)finding["code"], Is.EqualTo("WRONG_INPUT_MODULE"));
            Assert.That((string)finding["path"], Is.EqualTo("/EventSystem"));
            Assert.That((string)finding["message"], Does.Contain("InputSystemUIInputModule"));
        }

        // ----- MISSING_FONT -----

        [Test]
        public void Letters_that_the_font_does_not_have_are_found_and_those_of_a_fallback_are_not()
        {
            Make(@"{'type': 'text', 'name': 'Chinese', 'anchor': 'topLeft', 'size': [600, 60], 'text': '<b>開始</b> Start'},
                {'type': 'text', 'name': 'Russian', 'anchor': 'bottomLeft', 'size': [600, 60], 'text': 'Начать\nигру'}");
            At("UI/Russian").sizeDelta = new Vector2(600, 100);

            var finding = Validate("/UI", Wide, Tall)["findings"].Single();

            Assert.That((string)finding["code"], Is.EqualTo("MISSING_FONT"));
            Assert.That((string)finding["path"], Is.EqualTo("/UI/Chinese"));
            Assert.That((string)finding["message"], Does.Contain("U+958B").And.Contain("U+59CB").And.Not.Contain("U+0053"));
        }

        [Test]
        public void Without_the_resources_of_text_mesh_pro_no_text_is_copied_and_each_is_found()
        {
            Make("{'type': 'text', 'name': 'Title', 'text': 'Title'}, {'type': 'button', 'name': 'Play', 'anchor': 'topLeft', 'text': 'Play'}");
            // A text in a project without them opens a window, so the real case cannot be tried here.
            UiValidationResult result;
            var texts = -1;
            UGuiCopy.Made = copy => texts = copy.Root.GetComponentsInChildren<TMP_Text>(true).Length;
            try
            {
                result = UiValidator.Validate(new ToolContext("v1", new ObjectResolver("0123456789abcdef0123456789abcdef"), null, null, null, null, default), At("UI").gameObject, "/UI", new[] { new Vector2Int(1920, 1080) }, 50, null, false);
            }
            finally
            {
                UGuiCopy.Made = null;
            }

            Assert.That(texts, Is.Zero);
            Assert.That(result.Findings.Select(f => f.Code + " " + f.Path), Is.EqualTo(new[] { "MISSING_FONT /UI/Title", "MISSING_FONT /UI/Play/Label" }));
            Assert.That(result.Findings[0].Message, Does.Contain("import_tmp_resources"));
            Assert.That(result.Note, Does.Contain("not known"));
        }

        // ----- ZERO_SIZE -----

        [Test]
        public void Elements_without_a_size_are_found_once_and_empty_containers_are_not()
        {
            Make(@"{'type': 'button', 'name': 'Flat', 'anchor': 'topLeft', 'size': [300, 0], 'text': 'Flat'},
                {'type': 'image', 'name': 'Squeezed', 'anchor': 'stretch', 'offset': {'left': 1000, 'top': 0, 'right': 1000, 'bottom': 0}},
                {'type': 'empty', 'name': 'Point', 'size': [0, 0]},
                {'type': 'slider', 'name': 'Volume', 'anchor': 'bottomLeft'}");
            At<UnityEngine.UI.Slider>("UI/Volume").fillRect.sizeDelta = Vector2.zero;

            var result = Validate("/UI", Wide);

            Assert.That(Describe(result), Is.EqualTo(new[] { "ZERO_SIZE /UI/Flat", "ZERO_SIZE /UI/Squeezed" }));
            Assert.That((string)result["findings"][0]["message"], Does.Contain("300x0"));
            Assert.That((string)result["findings"][1]["message"], Does.Contain("-80x1080").And.Contain("bigger than the parent"));
        }

        // ----- the call -----

        [Test]
        public void Only_the_element_that_was_asked_for_is_checked_also_when_it_is_switched_off()
        {
            Make(@"{'type': 'button', 'name': 'Out', 'anchor': 'topLeft', 'offset': [-50, 0]},
                {'type': 'panel', 'name': 'Window', 'children': [{'type': 'button', 'name': 'Close', 'anchor': 'topRight', 'offset': [2000, 0]}]}");
            At("UI/Window").gameObject.SetActive(false);

            Assert.That(Describe(Validate("/UI", Wide)), Is.EqualTo(new[] { "OFF_SCREEN /UI/Out" }));
            var window = Validate("/UI/Window", Wide);
            Assert.That(Describe(window), Is.EqualTo(new[] { "OFF_SCREEN /UI/Window/Close" }));
            Assert.That((string)window["note"], Does.Contain("'Window' is switched off"));
        }

        [Test]
        public void Findings_are_paged()
        {
            Make(string.Join(", ", Enumerable.Range(0, 5).Select(i => $"{{'type': 'image', 'name': 'I{i}', 'anchor': 'topLeft', 'offset': [-500, 0]}}")));

            Ok("validate_ui", Arguments("/UI", 2, null, Wide), out var first);
            Ok("validate_ui", Arguments("/UI", 10, (string)first["nextCursor"], Wide), out var second);

            Assert.That((int)first["total"], Is.EqualTo(5));
            Assert.That(Describe(first).Concat(Describe(second)), Is.EqualTo(Enumerable.Range(0, 5).Select(i => $"OFF_SCREEN /UI/I{i}")));
        }

        [Test]
        public void Wrong_arguments_are_refused()
        {
            Make("");
            new GameObject("Document", typeof(UIDocument));

            Fails("validate_ui", Arguments("/UI", 50, null), ToolErrorCodes.InvalidArguments, "from 1 to 10");
            Fails("validate_ui", Arguments("/UI", 50, null, Enumerable.Repeat(Wide, 11).ToArray()), ToolErrorCodes.InvalidArguments, "got 11");
            Fails("validate_ui", Arguments("/UI", 50, null, Wide, (10, 500)), ToolErrorCodes.InvalidArguments, "resolutions[1]", "10x500");
            var half = new JObject { ["root"] = "/UI", ["resolutions"] = new JArray(new JObject { ["width"] = 100 }) };
            Assert.That(Assert.Throws<ToolException>(() => Call("validate_ui", half)).Message, Does.Contain("'resolutions[0].height' is required"));
            Fails("validate_ui", Arguments("/Document", 50, null, Wide), ToolErrorCodes.InvalidArguments, "UI Toolkit", "validate_ui reads uGUI only");
            At<Canvas>("UI").renderMode = RenderMode.WorldSpace;
            Fails("validate_ui", Arguments("/UI", 50, null, Wide), ToolErrorCodes.InvalidArguments, "World Space");
        }

        [Test]
        public void Tools_are_read_only_and_work_only_in_edit_mode()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            foreach (var name in new[] { "validate_ui", "capture_ui" })
            {
                Assert.That(tools[name].Access, Is.EqualTo(AccessLevel.ReadOnly));
                Assert.That(tools[name].Modes, Is.EqualTo(ToolModes.Edit));
                Assert.That(tools[name].UsesUndo, Is.False);
            }
        }

        private void Make(string children)
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [" + children + "]}");
            UsePixels();
        }

        private JToken Validate(string root, params (int, int)[] resolutions)
        {
            Ok("validate_ui", Arguments(root, 500, null, resolutions), out var data);
            return data;
        }

        private static JObject Arguments(string root, int limit, string cursor, params (int, int)[] resolutions)
        {
            return new JObject
            {
                ["root"] = root, ["limit"] = limit, ["cursor"] = cursor,
                ["resolutions"] = new JArray(resolutions.Select(r => new JObject { ["width"] = r.Item1, ["height"] = r.Item2 }))
            };
        }

        private static List<string> Describe(JToken result)
        {
            return result["findings"].Select(f => $"{f["code"]} {f["path"]}{(f["other"] != null ? " " + f["other"] : "")}").ToList();
        }
    }
}
