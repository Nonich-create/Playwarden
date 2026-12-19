using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using UnityEngine.UIElements;

namespace UnityAiBridge.Tools.UGui.Tests
{
    public class UiLayoutTests : UiTestBase
    {
        private const string Frame = @"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Frame', 'size': [1000, 600], 'children': [CHILDREN]}]}";

        private void Make(string root)
        {
            Build(root);
            UsePixels();
        }

        private static string FrameOf(string children)
        {
            return Frame.Replace("CHILDREN", children);
        }

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        [Test]
        public void Elements_are_listed_in_the_order_of_the_hierarchy_with_kind_text_and_place()
        {
            Make(FrameOf(@"{'type': 'text', 'name': 'Title', 'anchor': 'topCenter', 'offset': [0, -10], 'size': [400, 50], 'text': 'Main menu'},
                {'type': 'button', 'name': 'Play', 'anchor': 'bottomLeft', 'offset': [20, 30], 'size': [300, 70], 'text': 'Play'},
                {'type': 'image', 'name': 'Logo', 'anchor': 'center', 'size': [64, 64]}"));

            var layout = Layout("/UI");

            var elements = layout["elements"];
            Assert.That(elements.Select(e => (string)e["path"]).Take(5), Is.EqualTo(new[] { "/UI", "/UI/Frame", "/UI/Frame/Title", "/UI/Frame/Play", "/UI/Frame/Play/Label" }));
            Assert.That(elements.Select(e => (string)e["kind"]).Take(5), Is.EqualTo(new[] { "canvas", "empty", "text", "button", "text" }));
            Assert.That((string)elements[2]["text"], Is.EqualTo("Main menu"));
            Assert.That((string)elements[3]["text"], Is.EqualTo("Play"));
            Assert.That((string)elements.Single(e => (string)e["path"] == "/UI/Frame/Logo")["kind"], Is.EqualTo("image"));
            Assert.That(InFrame(layout, "/UI/Frame/Title"), Is.EqualTo(new RectInt(300, 600 - 10 - 50, 400, 50)));
            Assert.That(InFrame(layout, "/UI/Frame/Play"), Is.EqualTo(new RectInt(20, 30, 300, 70)));
            Assert.That(InFrame(layout, "/UI/Frame/Logo"), Is.EqualTo(new RectInt(468, 268, 64, 64)));
            Assert.That((int)layout["total"], Is.EqualTo(elements.Count()));
            Assert.That((int)layout["screenWidth"], Is.GreaterThan(0));
            Assert.That(elements.All(e => (bool)e["active"]), Is.True);
        }

        [Test]
        public void Layout_is_counted_anew_before_the_places_are_read()
        {
            Make(FrameOf(@"{'type': 'panel', 'name': 'Column', 'anchor': 'topLeft', 'size': [300, 400], 'layout': {'type': 'vertical', 'spacing': 10},
                'children': [{'type': 'empty', 'name': 'A', 'size': [100, 50]}, {'type': 'empty', 'name': 'B', 'size': [100, 50]}]}"));
            var group = At<VerticalLayoutGroup>("UI/Frame/Column");
            group.childControlHeight = true;
            group.childForceExpandHeight = false;
            foreach (var name in new[] { "A", "B" })
            {
                At("UI/Frame/Column/" + name).gameObject.AddComponent<LayoutElement>().preferredHeight = 50;
            }

            var first = InFrame(Layout("/UI"), "/UI/Frame/Column/B");

            // Nothing counts the layout between this change and the call.
            At<LayoutElement>("UI/Frame/Column/A").preferredHeight = 120;

            var second = InFrame(Layout("/UI"), "/UI/Frame/Column/B");
            Assert.That(second.y, Is.EqualTo(first.y - 70));
            Assert.That(InFrame(Layout("/UI"), "/UI/Frame/Column/A").height, Is.EqualTo(120));
        }

        [Test]
        public void Part_of_the_screen_can_be_asked_for_and_switched_off_elements_say_so()
        {
            Make(FrameOf(@"{'type': 'panel', 'name': 'Window', 'size': [500, 300], 'children': [{'type': 'empty', 'name': 'Hidden', 'size': [10, 10]}]},
                {'type': 'empty', 'name': 'Other', 'size': [10, 10]}"));
            At("UI/Frame/Window/Hidden").gameObject.SetActive(false);

            var layout = Layout("/UI/Frame/Window");

            Assert.That(layout["elements"].Select(e => (string)e["path"]), Is.EqualTo(new[] { "/UI/Frame/Window", "/UI/Frame/Window/Hidden" }));
            Assert.That((bool)layout["elements"][0]["active"], Is.True);
            Assert.That((bool)layout["elements"][1]["active"], Is.False);
        }

        [Test]
        public void Places_that_a_layout_does_not_count_for_switched_off_elements_are_marked_as_old()
        {
            Make(FrameOf(@"{'type': 'empty', 'name': 'Column', 'anchor': 'topLeft', 'size': [300, 400], 'layout': 'vertical', 'children': [
                    {'type': 'empty', 'name': 'A', 'size': [100, 50]}, {'type': 'empty', 'name': 'B', 'size': [100, 50], 'children': [{'type': 'empty', 'name': 'In', 'size': [10, 10]}]}]},
                {'type': 'scrollView', 'name': 'Scroll', 'size': [100, 100]}, {'type': 'empty', 'name': 'Free', 'size': [10, 10]}"));
            var old = InFrame(Layout("/UI"), "/UI/Frame/Column/B");
            foreach (var name in new[] { "Column/B", "Free", "Scroll" })
            {
                At("UI/Frame/" + name).gameObject.SetActive(false);
            }

            // B would be lower now, but nobody tells it.
            At<LayoutGroup>("UI/Frame/Column").padding = new RectOffset(0, 0, 100, 0);
            var layout = Layout("/UI");

            Assert.That(InFrame(layout, "/UI/Frame/Column/B"), Is.EqualTo(old), "The old place.");
            Assert.That(Outdated(layout), Is.EqualTo(new[] { "/UI/Frame/Column/B", "/UI/Frame/Column/B/In" }));
            Assert.That((string)layout["note"], Does.StartWith("2 of the elements").And.Contain("capture_ui"));
            Assert.That(Outdated(Layout("/UI/Frame/Column/B/In")), Is.EqualTo(new[] { "/UI/Frame/Column/B/In" }));

            At("UI/Frame/Column/B").gameObject.SetActive(true);
            layout = Layout("/UI");
            Assert.That(InFrame(layout, "/UI/Frame/Column/B").y, Is.LessThan(old.y));
            Assert.That(Outdated(layout), Is.Empty);
            Assert.That(layout["note"], Is.Null);

            static string[] Outdated(JToken layout)
            {
                return layout["elements"].Where(e => (bool?)e["outdated"] == true).Select(e => (string)e["path"]).ToArray();
            }
        }

        [Test]
        public void Long_list_is_paged()
        {
            Make(FrameOf(string.Join(",", Enumerable.Range(0, 5).Select(i => $"{{'type': 'empty', 'name': 'E{i}', 'size': [10, 10]}}"))));

            Ok("get_ui_layout", new JObject { ["root"] = "/UI", ["limit"] = 3 }, out var first);
            Ok("get_ui_layout", new JObject { ["root"] = "/UI", ["limit"] = 3, ["cursor"] = (string)first["nextCursor"] }, out var second);

            Assert.That((int)first["total"], Is.EqualTo(7));
            Assert.That(first["elements"].Count(), Is.EqualTo(3));
            Assert.That(second["elements"].Count(), Is.EqualTo(3));
            Assert.That((string)second["elements"][0]["path"], Is.EqualTo("/UI/Frame/E1"));
            Fails("get_ui_layout", new JObject { ["root"] = "/UI", ["limit"] = 0 }, ToolErrorCodes.InvalidArguments, "limit");
        }

        [Test]
        public void Reading_does_not_mark_the_scene_as_changed()
        {
            Make(FrameOf(@"{'type': 'panel', 'name': 'Column', 'size': [300, 400], 'layout': 'vertical', 'children': [{'type': 'empty', 'name': 'A', 'size': [100, 50]}]}"));
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Main.unity");

            Layout("/UI");

            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void Refused_roots()
        {
            Make(FrameOf(Box()));
            var plain = new GameObject("Plain");
            var document = new GameObject("Document", typeof(UIDocument));
            var prefab = Folder + "/Window.prefab";
            PrefabUtility.SaveAsPrefabAsset(new GameObject("Window", typeof(RectTransform)), prefab);

            Fails("get_ui_layout", new { root = "/Plain" }, ToolErrorCodes.InvalidArguments, "not a part of a UI");
            Fails("get_ui_layout", new { root = "/Document" }, ToolErrorCodes.InvalidArguments, "UI Toolkit", "uGUI only");
            Fails("get_ui_layout", new { root = prefab + "#/Window" }, ToolErrorCodes.InvalidArguments, "asset");
            Fails("get_ui_layout", new { root = "/Nothing" }, ToolErrorCodes.ObjectNotFound);
            Object.DestroyImmediate(plain);
            Object.DestroyImmediate(document);
        }

        [Test]
        public void Tool_is_read_only_and_works_only_in_edit_mode()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools["get_ui_layout"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["get_ui_layout"].Modes, Is.EqualTo(ToolModes.Edit));
        }

        private static string Box()
        {
            return "{'type': 'panel', 'name': 'Box', 'size': [10, 10]}";
        }
    }
}
