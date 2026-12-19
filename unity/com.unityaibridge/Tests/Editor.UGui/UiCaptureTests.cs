using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui.Tests
{
    /// <summary>capture_ui for uGUI: the picture is right, and nothing is left of taking it.</summary>
    public class UiCaptureTests : UiTestBase
    {
        private const string Menu = @"{'type': 'canvas', 'name': 'UI', 'children': [
            {'type': 'image', 'name': 'Back', 'anchor': 'stretch', 'style': {'color': '#203040'}},
            {'type': 'text', 'name': 'Title', 'anchor': 'topCenter', 'offset': [0, -100], 'size': [800, 120], 'text': 'Main menu', 'style': {'fontSize': 80, 'alignment': 'center'}},
            {'type': 'image', 'name': 'Mark', 'anchor': 'bottomRight', 'size': [100, 100], 'style': {'color': '#FF8000'}}]}";

        private static readonly Color32 Back = new Color32(0x20, 0x30, 0x40, 255);
        private static readonly Color32 Mark = new Color32(0xFF, 0x80, 0x00, 255);
        private static readonly Color32 Ground = UiScreens.Background;

        private readonly List<Texture2D> _pictures = new List<Texture2D>();

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        [TearDown]
        public void Forget()
        {
            UGuiCopy.Made = null;
            _pictures.ForEach(Object.DestroyImmediate);
            _pictures.Clear();
        }

        [Test]
        public void One_screen_is_drawn_for_a_wide_and_for_a_tall_screen()
        {
            Build(Menu);

            var wide = Capture("/UI", 1920, 1080, out var info);
            var tall = Capture("/UI", 1080, 2400, out _);

            Assert.That((string)info["system"], Is.EqualTo("ugui"));
            Assert.That((string)info["root"], Is.EqualTo("/UI"));
            Assert.That(((int)info["width"], (int)info["height"]), Is.EqualTo((1920, 1080)));
            Assert.That(info["note"], Is.Null);
            foreach (var (picture, width, height) in new[] { (wide, 1920, 1080), (tall, 1080, 2400) })
            {
                Assert.That((picture.width, picture.height), Is.EqualTo((width, height)));
                foreach (var (x, y) in new[] { (2, 2), (2, height - 3), (width - 3, height - 3), (width / 2, height / 2) })
                {
                    AssertColor(picture, x, y, Back);
                }

                // The canvas has 1920x1080 units, and its scale is the middle of both directions.
                var scale = Mathf.Sqrt(width / 1920f * (height / 1080f));
                AssertColor(picture, width - 3, 3, Mark);
                AssertColor(picture, width - (int)(98 * scale), (int)(98 * scale), Mark);
                AssertColor(picture, width - (int)(103 * scale), (int)(98 * scale), Back);
                AssertColor(picture, width - (int)(98 * scale), (int)(103 * scale), Back);

                var title = new RectInt((int)((width / 2) - (250 * scale)), (int)(height - (220 * scale)), (int)(500 * scale), (int)(120 * scale));
                Assert.That(CountOf(picture, title, Color.white), Is.GreaterThan(2000 * scale * scale), "The letters are drawn.");
                Assert.That(CountOf(picture, new RectInt(0, 0, width, (int)(height - (230 * scale))), Color.white), Is.Zero, "And only in their place.");
            }
        }

        [Test]
        public void Place_without_ui_is_grey_and_a_transparent_element_lets_it_through()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'image', 'name': 'Half', 'anchor': 'stretchLeft', 'size': [960, null], 'style': {'color': '#FFFFFF80'}}]}");

            var picture = Capture("/UI", 320, 180, out _);

            AssertColor(picture, 300, 90, Ground);
            // The game mixes them in its own color space.
            var isLinear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var mixed = isLinear ? Color.Lerp(((Color)Ground).linear, Color.white, 128 / 255f).gamma : Color.Lerp(Ground, Color.white, 128 / 255f);
            AssertColor(picture, 20, 90, mixed);
        }

        [Test]
        public void Sizes_under_a_layout_are_those_of_the_screen()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Row', 'anchor': 'stretchTop', 'size': [null, 100],
                'layout': {'type': 'horizontal', 'fit': 'expand'}, 'children': [
                    {'type': 'image', 'name': 'A', 'style': {'color': '#FF0000'}}, {'type': 'image', 'name': 'B', 'style': {'color': '#0000FF'}}]}]}");
            UsePixels();

            var picture = Capture("/UI", 1000, 400, out _);

            AssertColor(picture, 495, 395, Color.red);
            AssertColor(picture, 505, 395, Color.blue);
            AssertColor(picture, 995, 305, Color.blue);
            AssertColor(picture, 995, 295, Ground);
        }

        [Test]
        public void Controls_look_as_they_do_in_the_game()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'toggle', 'name': 'On', 'anchor': 'topLeft'}, {'type': 'toggle', 'name': 'Off', 'anchor': 'topRight'},
                {'type': 'button', 'name': 'Play', 'anchor': 'bottomLeft', 'size': [200, 100], 'style': {'color': '#FFFFFF'}}]}");
            UsePixels();
            At<Toggle>("UI/Off").isOn = false;
            At<Image>("UI/Play").sprite = null;
            var colors = At<Button>("UI/Play").colors;
            colors.normalColor = new Color32(0, 255, 0, 255);
            At<Button>("UI/Play").colors = colors;

            var picture = Capture("/UI", 600, 400, out _);

            AssertColor(picture, 100, 50, Color.green);
            // The check mark is dark, the box is light.
            Assert.That(DarkIn(picture, new RectInt(6, 366, 28, 28)), Is.GreaterThan(3));
            Assert.That(DarkIn(picture, new RectInt(366, 366, 28, 28)), Is.Zero);
        }

        [Test]
        public void Canvas_of_a_camera_is_drawn_for_the_given_screen_too()
        {
            Build(Menu);
            var camera = new GameObject("Camera").AddComponent<Camera>();
            var canvas = At<Canvas>("UI");
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = camera;

            var picture = Capture("/UI", 640, 360, out _);

            AssertColor(picture, 637, 3, Mark);
            AssertColor(picture, 3, 357, Back);
            Assert.That(canvas.worldCamera, Is.SameAs(camera));
            Assert.That(camera.targetTexture, Is.Null);
        }

        [Test]
        public void Nothing_in_the_editor_changes()
        {
            Build(Menu);
            var other = new GameObject("Other");
            Selection.activeGameObject = other;
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");
            var before = Trace();
            var undo = Undo.GetCurrentGroup();

            Capture("/UI", 1080, 2400, out _);
            Forget();

            Assert.That(Trace(), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(Selection.activeGameObject, Is.SameAs(other));
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undo));
            Assert.That(At<Canvas>("UI").renderMode, Is.EqualTo(RenderMode.ScreenSpaceOverlay));
            Assert.That(RenderTexture.active, Is.Null);
        }

        [Test]
        public void Nothing_is_left_when_the_picture_fails_and_the_next_one_works()
        {
            Build(Menu);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");
            var before = Trace();
            UGuiCopy.Made = copy => throw new InvalidOperationException("The graphics card is on fire.");
            LogAssert.Expect(LogType.Error, new Regex("capture_ui.*failed"));

            Fails("capture_ui", new { root = "/UI", width = 320, height = 180 }, ToolErrorCodes.ToolFailed, "on fire");

            Assert.That(Trace(), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            UGuiCopy.Made = null;
            AssertColor(Capture("/UI", 320, 180, out _), 3, 3, Back);
        }

        [Test]
        public void Scripts_of_the_game_do_not_run_and_the_note_says_what_is_missing()
        {
            Build(Menu);
            var probe = At("UI/Title").gameObject.AddComponent<UiScriptProbe>();
            var own = new GameObject("Own", typeof(RectTransform)).AddComponent<UiImageProbe>();
            own.transform.SetParent(At("UI"), false);
            own.color = Color.green;
            var shape = new GameObject("Shape", typeof(RectTransform)).AddComponent<UiShapeProbe>();
            shape.transform.SetParent(At("UI"), false);
            shape.rectTransform.anchoredPosition = new Vector2(400, 0);
            Canvas.ForceUpdateCanvases();
            UiScriptProbe.Calls = UiImageProbe.Calls = UiShapeProbe.Calls = 0;

            var picture = Capture("/UI", 1920, 1080, out var info);

            Assert.That((UiScriptProbe.Calls, UiImageProbe.Calls, UiShapeProbe.Calls), Is.EqualTo((0, 0, 0)));
            Assert.That(probe, Is.Not.Null);
            AssertColor(picture, 960, 540, Color.green);
            AssertColor(picture, 1360, 540, Back);
            Assert.That((string)info["note"], Does.Contain("3 scripts").And.Contain("UiShapeProbe").And.Contain("UiImageProbe"));
        }

        [Test]
        public void Copy_does_not_reach_the_objects_of_the_scene()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'toggle', 'name': 'A'}, {'type': 'slider', 'name': 'Volume', 'anchor': 'topLeft'}]}");
            // The group is not below the canvas. A toggle that wakes up in it with a tick takes the tick from the others.
            var group = new GameObject("Group").AddComponent<ToggleGroup>();
            var toggle = At<Toggle>("UI/A");
            toggle.group = group;
            var probe = new GameObject("Probe").AddComponent<UiScriptProbe>();
            UnityEventTools.AddVoidPersistentListener(toggle.onValueChanged, probe.Click);
            toggle.onValueChanged.SetPersistentListenerState(0, UnityEventCallState.EditorAndRuntime);
            UiScriptProbe.Calls = 0;
            using var copy = UGuiCopy.Make(At<Canvas>("UI"), At("UI").gameObject, 320, 180);

            var copied = copy.Root.Find("A").GetComponent<Toggle>();
            var slider = copy.Root.Find("Volume").GetComponent<Slider>();
            copied.isOn = false;

            Assert.That(copied.group, Is.Null);
            Assert.That(group.ActiveToggles(), Is.EqualTo(new[] { toggle }));
            Assert.That(toggle.isOn, Is.True);
            Assert.That(UiScriptProbe.Calls, Is.Zero, "The listener belongs to the scene.");
            Assert.That(slider.fillRect.IsChildOf(copy.Root), Is.True, "A reference inside of the canvas leads to the copy.");
            Assert.That(copied.targetGraphic.transform.IsChildOf(copy.Root), Is.True);
        }

        [Test]
        public void Element_that_is_switched_off_is_shown_when_it_is_asked_for()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Windows', 'anchor': 'stretch', 'children': [
                {'type': 'image', 'name': 'Shop', 'anchor': 'stretch', 'style': {'color': '#FF0000'}}, {'type': 'image', 'name': 'Help', 'anchor': 'stretch', 'style': {'color': '#0000FF'}}]}]}");
            foreach (var path in new[] { "UI/Windows/Shop", "UI/Windows/Help", "UI/Windows" })
            {
                At(path).gameObject.SetActive(false);
            }

            AssertColor(Capture("/UI", 64, 64, out var all), 32, 32, Ground);
            AssertColor(Capture("/UI/Windows/Shop", 64, 64, out var shop), 32, 32, Color.red);

            Assert.That(all["note"], Is.Null);
            Assert.That((string)shop["root"], Is.EqualTo("/UI"));
            Assert.That((string)shop["note"], Does.Contain("'Shop' is switched off"));
            Assert.That(At("UI/Windows").gameObject.activeSelf, Is.False);
        }

        [TestCase(15, 100)]
        [TestCase(100, 15)]
        [TestCase(4097, 100)]
        [TestCase(100, 4097)]
        public void Sizes_out_of_range_are_refused(int width, int height)
        {
            Build("{'type': 'canvas', 'name': 'UI'}");

            Fails("capture_ui", new { root = "/UI", width, height }, ToolErrorCodes.InvalidArguments, "from 16 to 4096", $"{width}x{height}");
        }

        [Test]
        public void Smallest_and_longest_screens_are_drawn()
        {
            Build(Menu);

            Assert.That(Capture("/UI", 16, 16, out _).width, Is.EqualTo(16));
            Assert.That(Capture("/UI", 4096, 16, out _).width, Is.EqualTo(4096));
        }

        [Test]
        public void Other_screens_of_the_display_are_named()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'image', 'name': 'A', 'anchor': 'stretch', 'style': {'color': '#FF0000'}}]}");
            Build("{'type': 'canvas', 'name': 'Popup', 'children': [{'type': 'image', 'name': 'B', 'anchor': 'stretch', 'style': {'color': '#0000FF'}}]}");
            At<Canvas>("Popup").sortingOrder = 5;

            AssertColor(Capture("/UI", 64, 64, out var info), 32, 32, Color.red);
            Ok("validate_ui", new { root = "/UI", resolutions = new[] { new { width = 640, height = 360 } } }, out var checkedUi);

            foreach (var note in new[] { (string)info["note"], (string)checkedUi["note"] })
            {
                Assert.That(note, Does.Contain("Canvas '/Popup' (sorting order 5)").And.Contain("'UI' has the sorting order 0"));
            }

            At("Popup").gameObject.SetActive(false);
            Capture("/UI", 64, 64, out info);
            Assert.That(info["note"], Is.Null);
        }

        [Test]
        public void Rows_of_a_list_are_cut_at_the_edge_of_its_view()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'list', 'name': 'List', 'anchor': 'bottomLeft', 'size': [200, 100], 'layout': {'type': 'vertical', 'padding': 0, 'spacing': 0}, 'children': [
                {'type': 'image', 'name': 'A', 'size': [150, 60], 'style': {'color': '#FF0000'}}, {'type': 'image', 'name': 'B', 'size': [150, 60], 'style': {'color': '#0000FF'}},
                {'type': 'image', 'name': 'C', 'size': [150, 60], 'style': {'color': '#00FF00'}}]}]}");
            UsePixels();

            var picture = Capture("/UI", 400, 300, out _);

            AssertColor(picture, 50, 70, Color.red);
            AssertColor(picture, 50, 20, Color.blue);
            Assert.That(CountOf(picture, new RectInt(0, 0, 400, 300), Color.green), Is.Zero);
            Assert.That(CountOf(picture, new RectInt(0, 101, 400, 199), Ground), Is.EqualTo(400 * 199));

            // Scrolled to the end.
            At<ScrollRect>("UI/List").content.anchoredPosition = new Vector2(0, 80);
            picture = Capture("/UI", 400, 300, out _);
            AssertColor(picture, 50, 70, Color.blue);
            AssertColor(picture, 50, 20, Color.green);
            Assert.That(CountOf(picture, new RectInt(0, 0, 400, 300), Color.red), Is.Zero);
        }

        [Test]
        public void Group_that_is_half_transparent_lets_what_is_behind_it_through()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'image', 'name': 'Back', 'anchor': 'stretch', 'style': {'color': '#0000FF'}},
                {'type': 'empty', 'name': 'Group', 'anchor': 'stretch', 'children': [{'type': 'image', 'name': 'Front', 'anchor': 'stretch', 'style': {'color': '#FF0000'}}]}]}");
            var group = At("UI/Group").gameObject.AddComponent<CanvasGroup>();
            group.alpha = 0.5f;

            var picture = Capture("/UI", 64, 64, out _);

            var mixed = QualitySettings.activeColorSpace == ColorSpace.Linear ? Color.Lerp(Color.blue.linear, Color.red.linear, 0.5f).gamma : Color.Lerp(Color.blue, Color.red, 0.5f);
            AssertColor(picture, 32, 32, mixed, 3);
            group.alpha = 0;
            AssertColor(Capture("/UI", 64, 64, out _), 32, 32, Color.blue);
        }

        [Test]
        public void Nested_canvas_with_an_order_of_its_own_is_drawn_above_or_below()
        {
            Build(@"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Own', 'anchor': 'stretch', 'children': [
                    {'type': 'image', 'name': 'A', 'anchor': 'stretch', 'style': {'color': '#FF0000'}}]},
                {'type': 'image', 'name': 'B', 'anchor': 'stretch', 'style': {'color': '#0000FF'}}]}");
            AssertColor(Capture("/UI", 64, 64, out _), 32, 32, Color.blue);
            var own = At("UI/Own").gameObject.AddComponent<Canvas>();
            own.overrideSorting = true;

            foreach (var (order, color) in new[] { (1, Color.red), (-1, Color.blue) })
            {
                own.sortingOrder = order;
                AssertColor(Capture("/UI", 64, 64, out _), 32, 32, color);
            }
        }

        [Test]
        public void Objects_that_are_on_no_screen_are_refused()
        {
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'image', 'name': 'A'}]}");
            At<Canvas>("UI").renderMode = RenderMode.WorldSpace;
            new GameObject("Plain");
            var prefab = Folder + "/Window.prefab";
            PrefabUtility.SaveAsPrefabAsset(At("UI").gameObject, prefab);

            Fails("capture_ui", new { root = "/UI/A" }, ToolErrorCodes.InvalidArguments, "World Space");
            Fails("capture_ui", new { root = "/Plain" }, ToolErrorCodes.InvalidArguments, "shows no UI");
            Fails("capture_ui", new { root = prefab }, ToolErrorCodes.InvalidArguments, "asset");
            Fails("capture_ui", new { root = "/Nothing" }, ToolErrorCodes.ObjectNotFound);
        }

        [Test]
        public void Picture_too_big_for_a_message_is_made_smaller()
        {
            var noise = new Texture2D(256, 128, TextureFormat.RGB24, false);
            _pictures.Add(noise);
            var random = new System.Random(1);
            noise.SetPixels32(Enumerable.Range(0, 256 * 128).Select(_ => new Color32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), 255)).ToArray());
            noise.Apply();
            var info = new UiCaptureInfo();

            var result = UiScreens.Answer(noise, info, new[] { "Other." }, 40000);

            Assert.That(result.Png.Length, Is.LessThanOrEqualTo(40000));
            Assert.That(info.Note, Does.Contain("128x64").And.Contain("256x128").And.EndWith("Other."));
        }

        private Texture2D Capture(string root, int width, int height, out JToken info)
        {
            var result = Call("capture_ui", new { root, width, height });
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            info = result.Data;
            var picture = new Texture2D(1, 1);
            _pictures.Add(picture);
            picture.LoadImage(Convert.FromBase64String(result.Images.Single().Base64));
            return picture;
        }

        // Everything that a picture could leave behind.
        private static string Trace()
        {
            var objects = Resources.FindObjectsOfTypeAll<GameObject>().Where(g => !EditorUtility.IsPersistent(g)).Select(g => g.name).OrderBy(n => n, StringComparer.Ordinal);
            var files = Directory.GetFiles("Assets", "*", SearchOption.AllDirectories).OrderBy(n => n, StringComparer.Ordinal);
            return $"{EditorSceneManager.previewSceneCount} previews; textures {Resources.FindObjectsOfTypeAll<Texture2D>().Length}; {string.Join(", ", objects)}; {string.Join(", ", files)}";
        }

        private static void AssertColor(Texture2D picture, int x, int y, Color32 expected, int tolerance = 2)
        {
            Color32 actual = picture.GetPixel(x, y);
            Assert.That(Near(actual, expected, tolerance), Is.True, $"({x}, {y}) is {actual}, not {expected}");
        }

        private static bool Near(Color32 a, Color32 b, int tolerance)
        {
            return Mathf.Abs(a.r - b.r) <= tolerance && Mathf.Abs(a.g - b.g) <= tolerance && Mathf.Abs(a.b - b.b) <= tolerance;
        }

        private static int CountOf(Texture2D picture, RectInt box, Color32 color)
        {
            return picture.GetPixels(box.x, box.y, box.width, box.height).Count(p => Near(p, color, 3));
        }

        private static int DarkIn(Texture2D picture, RectInt box)
        {
            return picture.GetPixels(box.x, box.y, box.width, box.height).Count(p => p.grayscale < 0.4f);
        }
    }
}
