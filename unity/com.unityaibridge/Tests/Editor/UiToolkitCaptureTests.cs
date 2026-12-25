using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>capture_ui for UI Toolkit: Unity draws the panel after the call, and whatever happens meanwhile, nothing is left.</summary>
    [Category("Slow")]
    public class UiToolkitCaptureTests
    {
        private const string Folder = UiToolkitToolsTests.Folder;
        private const string PrefsKey = "UnityAiBridge.tests.uitoolkit.capture";
        private const string Uxml = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n    <Style src=\"Menu.uss\"/>\n    <ui:VisualElement class=\"box\"/>\n"
                                    + "    <ui:Label text=\"Main menu\" class=\"title\"/>\n    <ui:VisualElement class=\"corner\"/>\n</ui:UXML>\n";
        private const string Uss = ".box { width: 400px; height: 100px; background-color: rgb(128, 64, 32); }\n"
                                   + ".title { height: 100px; font-size: 64px; color: rgb(255, 255, 255); }\n"
                                   + ".corner { position: absolute; right: 0; bottom: 0; width: 100px; height: 100px; background-color: rgb(255, 128, 0); }\n";

        private static readonly Color32 Box = new Color32(128, 64, 32, 255);
        private static readonly Color32 Corner = new Color32(255, 128, 0, 255);

        private readonly List<Texture2D> _pictures = new List<Texture2D>();
        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(UiToolkitToolsTests.DefaultFolder);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeUiToolkitTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(UiToolkitTools) || m.DeclaringType == typeof(CaptureUiTool))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            UiToolkitCapture.Looking = null;
            UiToolkitCapture.MethodOf = UiToolkitCapture.FindMethod;
            UiToolkitCapture.EndAll();
            _pictures.ForEach(Object.DestroyImmediate);
            _pictures.Clear();
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.DeleteAsset(UiToolkitToolsTests.DefaultFolder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Document_made_by_the_tools_is_drawn_for_a_wide_and_for_a_tall_screen()
        {
            MakeScreen();
            foreach (var (width, height) in new[] { (1920, 1080), (1080, 2400) })
            {
                var id = Send("/Screen", width, height);
                yield return Wait(id);

                var picture = Picture(id, out var info);
                Assert.That((string)info["system"], Is.EqualTo("uitoolkit"));
                Assert.That((string)info["root"], Is.EqualTo("/Screen"));
                Assert.That(((int)info["width"], (int)info["height"]), Is.EqualTo((width, height)));
                Assert.That(info["note"], Is.Null);
                Assert.That((picture.width, picture.height), Is.EqualTo((width, height)));
                var scale = ((width / 1920f) + (height / 1080f)) / 2;
                AssertColor(picture, 3, height - 3, Box);
                AssertColor(picture, (int)(395 * scale), height - (int)(95 * scale), Box);
                AssertColor(picture, (int)(405 * scale), height - (int)(95 * scale), UiScreens.Background);
                AssertColor(picture, width - 3, 3, Corner);
                AssertColor(picture, width - (int)(105 * scale), 3, UiScreens.Background);
                var title = picture.GetPixels(0, height - (int)(200 * scale), (int)(400 * scale), (int)(100 * scale));
                Assert.That(title.Count(p => p.grayscale > 0.95f), Is.GreaterThan(500), "The letters are drawn.");
            }
        }

        [UnityTest]
        public IEnumerator Nothing_in_the_project_changes()
        {
            MakeScreen();
            var other = new GameObject("Other");
            Selection.activeGameObject = other;
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");
            var settings = Object.FindFirstObjectByType<UIDocument>().panelSettings;
            // No theme either: that is when Unity likes to write one into the project.
            settings.themeStyleSheet = null;
            AssetDatabase.DeleteAsset("Assets/UI Toolkit/UnityThemes");
            AssetDatabase.SaveAssets();
            var before = Trace();

            var id = Send("/Screen", 320, 180);
            Assert.That(UiToolkitCapture.Count, Is.EqualTo(1));
            yield return Wait(id);
            Picture(id, out var info);

            AssertNothingLeft();
            AssetDatabase.Refresh();
            Assert.That(Trace(), Is.EqualTo(before));
            Assert.That((string)info["note"], Does.Contain("no theme"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(EditorUtility.IsDirty(settings), Is.False);
            Assert.That(settings.targetTexture, Is.Null);
            Assert.That(Selection.activeGameObject, Is.SameAs(other));
        }

        [UnityTest]
        public IEnumerator Nothing_is_left_when_the_picture_fails()
        {
            MakeScreen();
            UiToolkitCapture.Looking = () => throw new InvalidOperationException("The graphics card is on fire.");
            LogAssert.Expect(LogType.Error, new Regex("capture_ui.*failed"));

            var id = Send("/Screen", 320, 180);
            yield return Wait(id);

            Assert.That(Result(id).Error.Message, Does.Contain("on fire"));
            AssertNothingLeft();
        }

        [Test]
        public void Nothing_is_left_when_the_call_is_cancelled()
        {
            MakeScreen();
            var id = Send("/Screen", 320, 180);
            Assert.That(UiToolkitCapture.Count, Is.EqualTo(1));

            _bridge.Dispatcher.Cancel(id);
            _bridge.Update(3);

            Assert.That(Result(id).Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            AssertNothingLeft();
        }

        [UnityTest]
        public IEnumerator Picture_is_taken_anew_after_a_reload_of_the_scripts()
        {
            MakeScreen();
            var id = Send("/Screen", 320, 180);

            // What the reload does: the event before it, and a dispatcher that knows only what is stored.
            UiToolkitCapture.EndAll();
            AssertNothingLeft();
            _bridge.Reload();
            var inbox = new List<BridgeMessage>();
            _bridge.Query(id, inbox);
            for (var end = DateTime.UtcNow.AddSeconds(20); !inbox.OfType<ResultMessage>().Any() && DateTime.UtcNow < end;)
            {
                yield return null;
                _bridge.Update();
            }

            AssertColor(Picture(inbox.OfType<ResultMessage>().Single(), out _), 317, 3, Corner);
            AssertNothingLeft();
        }

        [UnityTest]
        public IEnumerator Real_reload_leaves_no_objects()
        {
            MakeScreen();
            Send("/Screen", 320, 180);
            Assert.That(Leftovers(), Is.Not.Empty);

            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            Assert.That(Leftovers(), Is.Empty);
            SetUp();
        }

        [Test]
        public void Panel_is_drawn_by_the_bridge_when_unity_does_not_do_it()
        {
            MakeScreen();
            var document = Object.FindFirstObjectByType<UIDocument>();
            UiToolkitCapture.Start("own", document, "/Screen", 320, 180);
            var shot = UiToolkitCapture.Find("own");

            // No update of the editor comes between these looks.
            var looks = 0;
            while (!shot.Look() && looks < 50)
            {
                looks++;
            }

            Assert.That(looks, Is.GreaterThan(3).And.LessThan(20));
            var picture = shot.Read();
            _pictures.Add(picture);
            AssertColor(picture, 317, 3, Corner);
            AssertColor(picture, 3, 177, Box);
            UiToolkitCapture.End("own");
            AssertNothingLeft();
        }

        [UnityTest]
        public IEnumerator Nested_documents_are_in_the_picture_and_one_that_is_switched_off_is_not()
        {
            MakeScreen();
            foreach (var (name, color) in new[] { ("Shown", "rgb(0, 255, 0)"), ("Hidden", "rgb(0, 0, 255)") })
            {
                Ok("write_ui_document", new
                {
                    path = $"{Folder}/{name}.uxml",
                    uxml = $"<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:VisualElement style=\"width: 50px; height: 50px; background-color: {color};\"/></ui:UXML>"
                });
                var go = new GameObject(name);
                go.transform.SetParent(GameObject.Find("Screen").transform);
                Ok("add_ui_document", new { target = "/Screen/" + name, uxml = $"{Folder}/{name}.uxml" });
                go.SetActive(name == "Shown");
            }

            var id = Send("/Screen", 1920, 1080);
            yield return Wait(id);

            var pixels = Picture(id, out _).GetPixels32();
            Assert.That(pixels.Count(p => p.g > 250 && p.r < 5 && p.b < 5), Is.InRange(2400, 2600));
            Assert.That(pixels.Count(p => p.b > 250 && p.r < 5 && p.g < 5), Is.Zero);
        }

        [UnityTest]
        public IEnumerator Nested_documents_of_a_document_that_is_switched_off_are_in_its_picture()
        {
            MakeScreen();
            var screen = GameObject.Find("Screen").transform;
            AddDocument("Shown", "0, 255, 0", 50, screen);
            var hidden = AddDocument("Hidden", "0, 0, 255", 100, screen);
            hidden.sortingOrder = -1;
            hidden.gameObject.SetActive(false);
            screen.gameObject.SetActive(false);
            var group = new GameObject("Group");
            screen.SetParent(group.transform);
            group.SetActive(false);

            foreach (var root in new[] { "/Group/Screen", "/Group/Screen/Shown", "/Group/Screen/Hidden" })
            {
                var id = Send(root, 1920, 1080);
                yield return Wait(id);

                var picture = Picture(id, out var info);
                Assert.That((string)info["note"], Does.Contain("switched off"));
                Assert.That(CountOf(picture, Color.green), Is.InRange(2400, 2600), root);
                Assert.That(CountOf(picture, Color.blue), root == "/Group/Screen/Hidden" ? Is.InRange(7400, 7600) : Is.Zero, root);
                AssertColor(picture, 1917, 3, Corner);
            }
        }

        [UnityTest]
        public IEnumerator All_documents_of_a_panel_are_in_the_picture_in_their_order()
        {
            MakeScreen();
            var screen = GameObject.Find("Screen").GetComponent<UIDocument>();
            screen.sortingOrder = 2;
            AddDocument("Below", "0, 255, 0", 600).sortingOrder = 1;
            AddDocument("Above", "0, 0, 255", 50).sortingOrder = 3;
            AddDocument("Off", "255, 0, 255", 700).gameObject.SetActive(false);

            foreach (var root in new[] { "/Screen", "/Below" })
            {
                var id = Send(root, 1920, 1080);
                yield return Wait(id);

                var picture = Picture(id, out var info);
                AssertColor(picture, 20, 1060, Color.blue);
                AssertColor(picture, 300, 1060, Box);
                AssertColor(picture, 300, 700, Color.green);
                AssertColor(picture, 1917, 3, Corner);
                Assert.That(CountOf(picture, Color.magenta), Is.Zero);
                Assert.That((string)info["root"], Is.EqualTo(root));
                Assert.That((string)info["note"], Does.Contain("together").And.Contain("'/Below' (sorting order 1), '/Screen' (sorting order 2), '/Above' (sorting order 3)").And.Not.Contain("/Off"));
            }
        }

        [UnityTest]
        public IEnumerator Documents_with_the_same_order_lie_in_the_picture_as_in_the_panel()
        {
            MakeScreen();
            var screen = GameObject.Find("Screen").transform;
            var colors = new Dictionary<UIDocument, Color>
            {
                { AddDocument("A", "0, 255, 0", 50, screen), Color.green }, { AddDocument("B", "0, 0, 255", 50, screen), Color.blue },
                { AddDocument("C", "255, 0, 0", 50), Color.red }, { AddDocument("D", "255, 0, 255", 50), Color.magenta }
            };
            foreach (var off in new[] { null, "A", "B", "C", "D" })
            {
                // Switched off and on again, a document can get another place.
                foreach (var document in colors.Keys.Where(d => d.name == off))
                {
                    document.enabled = false;
                    document.enabled = true;
                }

                yield return null;
                var all = new[] { screen.GetComponent<UIDocument>() }.Concat(colors.Keys).ToList();
                var top = all.Where(d => d.transform.parent == null).OrderBy(Place).Last();
                top = all.Where(d => d.transform.parent == top.transform).OrderBy(Place).LastOrDefault() ?? top;
                var id = Send("/Screen", 1920, 1080);
                yield return Wait(id);

                AssertColor(Picture(id, out _), 20, 1060, colors.TryGetValue(top, out var color) ? color : (Color)Box);
            }

            static int Place(UIDocument document)
            {
                return document.rootVisualElement.parent.IndexOf(document.rootVisualElement);
            }
        }

        [UnityTest]
        public IEnumerator Note_names_the_other_screens_that_the_player_sees()
        {
            MakeScreen();
            var other = AddDocument("Map", "0, 0, 255", 50);
            var settings = Object.Instantiate(other.panelSettings);
            AssetDatabase.CreateAsset(settings, Folder + "/Map.asset");
            settings.sortingOrder = 4;
            other.panelSettings = settings;
            AddCanvas("Hud", 7);
            AddCanvas("World", 8).renderMode = RenderMode.WorldSpace;
            AddCanvas("Second", 9).targetDisplay = 1;
            AddCanvas("Off", 10).enabled = false;
            Object.DestroyImmediate(AddCanvas("Empty", 11).transform.GetChild(0).gameObject);

            var id = Send("/Screen", 320, 180);
            yield return Wait(id);

            Assert.That(CountOf(Picture(id, out var info), Color.blue), Is.Zero);
            Assert.That(
                (string)info["note"],
                Does.Contain("Canvas '/Hud' (sorting order 7)").And.Contain("UI Toolkit panel 'Map' of '/Map' (sorting order 4)").And.Contain("has the sorting order 0"));
            foreach (var name in new[] { "/World", "/Second", "/Off", "/Empty" })
            {
                Assert.That((string)info["note"], Does.Not.Contain(name));
            }
        }

        [UnityTest]
        public IEnumerator Picture_fails_at_once_when_unity_has_no_way_to_draw_the_panel()
        {
            MakeScreen();
            UiToolkitCapture.MethodOf = (type, name, parameters) => name == "Repaint" ? null : UiToolkitCapture.FindMethod(type, name, parameters);
            // Else Unity can draw it first.
            UiToolkitCapture.Looking = () => UiToolkitCapture.Find("c" + _number)?.Empty();
            LogAssert.Expect(LogType.Warning, new Regex("\\[AI Bridge\\].*Repaint"));
            var start = DateTime.UtcNow;

            var id = Send("/Screen", 320, 180);
            yield return Wait(id);

            Assert.That((DateTime.UtcNow - start).TotalSeconds, Is.LessThan(10));
            Assert.That(Result(id).Error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(Result(id).Error.Message, Does.Contain("Repaint").And.Contain(Application.unityVersion));
            AssertNothingLeft();
        }

        [UnityTest]
        public IEnumerator Document_that_is_switched_off_is_shown_when_it_is_asked_for()
        {
            MakeScreen();
            var screen = GameObject.Find("Screen");
            screen.SetActive(false);

            var id = Send("/Screen", 320, 180);
            yield return Wait(id);

            AssertColor(Picture(id, out var info), 317, 3, Corner);
            Assert.That((string)info["note"], Does.Contain("switched off"));
            Assert.That(screen.activeSelf, Is.False);
        }

        [Test]
        public void Documents_that_show_nothing_are_refused()
        {
            MakeScreen();
            var document = new GameObject("Empty").AddComponent<UIDocument>();

            Fails("/Empty", "no UXML document");
            document.visualTreeAsset = Object.FindObjectsByType<UIDocument>(FindObjectsSortMode.None).Single(d => d.name == "Screen").visualTreeAsset;
            Fails("/Empty", "no PanelSettings");
            var world = Object.Instantiate(GameObject.Find("Screen").GetComponent<UIDocument>().panelSettings);
            AssetDatabase.CreateAsset(world, Folder + "/World.asset");
            var serialized = new SerializedObject(world);
            serialized.FindProperty("m_RenderMode").intValue = 1;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            document.panelSettings = world;
            Fails("/Empty", "3D world");
            AssertNothingLeft();
        }

        private void MakeScreen()
        {
            Ok("write_ui_document", new { path = Folder + "/Menu.uxml", uxml = Uxml, uss = Uss });
            _ = new GameObject("Screen");
            Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml" });
        }

        private UIDocument AddDocument(string name, string color, int size, Transform parent = null)
        {
            Ok("write_ui_document", new
            {
                path = $"{Folder}/{name}.uxml",
                uxml = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:VisualElement style=\"position: absolute; left: 0; top: 0; "
                       + $"width: {size}px; height: {size}px; background-color: rgb({color});\"/></ui:UXML>"
            });
            var go = new GameObject(name);
            go.transform.SetParent(parent);
            Ok("add_ui_document", new { target = (parent != null ? "/" + parent.name : "") + "/" + name, uxml = $"{Folder}/{name}.uxml" });
            return go.GetComponent<UIDocument>();
        }

        private static Canvas AddCanvas(string name, int order)
        {
            var canvas = new GameObject(name).AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = order;
            new GameObject("Image", typeof(RectTransform), typeof(UnityEngine.UI.Image)).transform.SetParent(canvas.transform, false);
            return canvas;
        }

        private static int CountOf(Texture2D picture, Color color)
        {
            return picture.GetPixels().Count(p => Mathf.Abs(p.r - color.r) < 0.02f && Mathf.Abs(p.g - color.g) < 0.02f && Mathf.Abs(p.b - color.b) < 0.02f);
        }

        private void Fails(string root, string part)
        {
            var result = Result(Send(root, 320, 180));
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(part));
        }

        private void Ok(string tool, object args)
        {
            var id = "c" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(Result(id).Ok, Is.True, Result(id).Error?.Message);
        }

        private string Send(string root, int width, int height)
        {
            var id = "c" + ++_number;
            _bridge.Enqueue(id, "capture_ui", JObject.FromObject(new { root, width, height }));
            _bridge.Update();
            return id;
        }

        private IEnumerator Wait(string id)
        {
            for (var end = DateTime.UtcNow.AddSeconds(20); _bridge.Results.All(r => r.RequestId != id) && DateTime.UtcNow < end;)
            {
                yield return null;
                _bridge.Update();
            }
        }

        private ResultMessage Result(string id)
        {
            return _bridge.Results.Single(r => r.RequestId == id);
        }

        private Texture2D Picture(string id, out JToken info)
        {
            return Picture(Result(id), out info);
        }

        private Texture2D Picture(ResultMessage result, out JToken info)
        {
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            info = result.Data;
            var picture = new Texture2D(1, 1);
            _pictures.Add(picture);
            picture.LoadImage(Convert.FromBase64String(result.Images.Single().Base64));
            return picture;
        }

        private static void AssertNothingLeft()
        {
            Assert.That(UiToolkitCapture.Count, Is.Zero);
            Assert.That(Leftovers(), Is.Empty);
        }

        private static List<Object> Leftovers()
        {
            return Resources.FindObjectsOfTypeAll<Object>().Where(o => o.name.StartsWith("AI Bridge UI", StringComparison.Ordinal)).ToList();
        }

        private static string Trace()
        {
            return string.Join("\n", Directory.GetFiles("Assets", "*", SearchOption.AllDirectories).OrderBy(n => n, StringComparer.Ordinal)
                .Select(f => f + " " + Convert.ToBase64String(System.Security.Cryptography.MD5.Create().ComputeHash(File.ReadAllBytes(f)))));
        }

        private static void AssertColor(Texture2D picture, int x, int y, Color32 expected)
        {
            Color32 actual = picture.GetPixel(x, y);
            Assert.That(
                Mathf.Abs(actual.r - expected.r) <= 1 && Mathf.Abs(actual.g - expected.g) <= 1 && Mathf.Abs(actual.b - expected.b) <= 1,
                $"({x}, {y}) is {actual}, not {expected}");
        }
    }
}
