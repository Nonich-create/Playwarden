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

namespace UnityAiBridge.Tools.UGui.Tests
{
    public class UiRectTests : UiTestBase
    {
        private static readonly string[] Presets = AnchorPresets.Names.Split(',').Select(n => n.Trim()).ToArray();

        // The canvas has the size of the screen, which is different everywhere: the elements are measured in a frame of a known size.
        private const string Frame = @"{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'empty', 'name': 'Frame', 'size': [1000, 600], 'children': [CHILDREN]}]}";

        private const string Box = "{'type': 'panel', 'name': 'Box', 'anchor': 'topLeft', 'offset': [30, -20], 'size': [200, 100]}";

        private void Make(string root)
        {
            Build(root);
            UsePixels();
        }

        private static string FrameOf(string children)
        {
            return Frame.Replace("CHILDREN", children);
        }

        private JToken Set(string target, object arguments, out string id)
        {
            var args = JObject.FromObject(arguments);
            args["target"] = target;
            id = Ok("set_rect_transform", args, out var data);
            return data;
        }

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        // ----- The maths: no scene -----

        [Test]
        public void Reanchor_keeps_the_edges_for_every_pair_of_anchors()
        {
            var parent = new GameObject("Parent", typeof(RectTransform)).GetComponent<RectTransform>();
            parent.sizeDelta = new Vector2(1000, 600);
            var child = new GameObject("Child", typeof(RectTransform)).GetComponent<RectTransform>();
            child.SetParent(parent, false);
            try
            {
                foreach (var from in Presets)
                {
                    foreach (var to in Presets)
                    {
                        AnchorPresets.TryAnchor(from, out var start);
                        AnchorPresets.TryAnchor(to, out var end);
                        child.anchorMin = start.Min;
                        child.anchorMax = start.Max;
                        child.pivot = new Vector2(0.3f, 0.7f);
                        child.sizeDelta = new Vector2(start.Min.x != start.Max.x ? -240 : 200, start.Min.y != start.Max.y ? -110 : 100);
                        child.anchoredPosition = new Vector2(7, -13);
                        var before = Corners(child);

                        UiRectEditor.Reanchor(RectValues.Of(child), end, parent.rect.size).WriteTo(child);

                        Assert.That(child.anchorMin, Is.EqualTo(end.Min), $"{from} to {to}");
                        Assert.That(child.anchorMax, Is.EqualTo(end.Max), $"{from} to {to}");
                        var after = Corners(child);
                        for (var i = 0; i < 4; i++)
                        {
                            Assert.That(Vector3.Distance(after[i], before[i]), Is.LessThan(0.01f), $"{from} to {to}, corner {i}");
                        }
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(parent.gameObject);
            }
        }

        private static Vector3[] Corners(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            return corners;
        }

        // ----- The tool -----

        [TestCase("center")]
        [TestCase("bottomRight")]
        [TestCase("stretch")]
        [TestCase("stretchBottom")]
        [TestCase("stretchLeft")]
        public void New_anchors_without_an_offset_keep_the_place_on_the_screen(string anchor)
        {
            Make(FrameOf(Box));
            var before = InFrame(Layout("/UI"), "/UI/Frame/Box");

            var data = Set("/UI/Frame/Box", new { anchor }, out _);

            AssertSame(InFrame(Layout("/UI"), "/UI/Frame/Box"), before);
            AnchorPresets.TryAnchor(anchor, out var expected);
            Assert.That(At("UI/Frame/Box").anchorMin, Is.EqualTo(expected.Min));
            Assert.That(At("UI/Frame/Box").anchorMax, Is.EqualTo(expected.Max));
            Assert.That((string)data["path"], Is.EqualTo("/UI/Frame/Box"));
            Assert.That((float)data["size"]["x"], Is.GreaterThan(0));
        }

        [Test]
        public void Anchor_with_an_offset_places_the_element_as_build_ui_does()
        {
            Make(FrameOf(Box + ", {'type': 'panel', 'name': 'Twin', 'anchor': 'bottomRight', 'offset': [-10, 15], 'size': [50, 60]}"));

            Set("/UI/Frame/Box", new { anchor = "bottomRight", offset = new[] { -10, 15 }, size = new[] { 50, 60 } }, out _);

            var layout = Layout("/UI");
            Assert.That(InFrame(layout, "/UI/Frame/Box"), Is.EqualTo(InFrame(layout, "/UI/Frame/Twin")));
            // The frame and the element are rounded to pixels each: when the frame stands at half a pixel, the difference may be one more.
            AssertSame(InFrame(layout, "/UI/Frame/Box"), new RectInt(1000 - 10 - 50, 15, 50, 60));
        }

        [Test]
        public void Margins_stretch_the_element_between_the_edges_of_the_parent()
        {
            Make(FrameOf(Box));

            Set("/UI/Frame/Box", new { anchor = "stretch", offset = new { left = 10, top = 20, right = 30, bottom = 40 } }, out _);

            AssertSame(InFrame(Layout("/UI"), "/UI/Frame/Box"), new RectInt(10, 40, 1000 - 10 - 30, 600 - 20 - 40));
        }

        [Test]
        public void What_is_not_given_stays_as_it_is()
        {
            Make(FrameOf(Box));
            var before = InFrame(Layout("/UI"), "/UI/Frame/Box");

            Set("/UI/Frame/Box", new { size = new[] { 300, 100 } }, out _);
            var resized = InFrame(Layout("/UI"), "/UI/Frame/Box");
            // The pivot is the top left corner: it stays, and the element grows to the right.
            Assert.That(resized, Is.EqualTo(new RectInt(before.x, before.y, 300, 100)));

            Set("/UI/Frame/Box", new { pivot = new[] { 0.5f, 0.5f } }, out _);
            // Another pivot does not move the element.
            Assert.That(InFrame(Layout("/UI"), "/UI/Frame/Box"), Is.EqualTo(resized));
            Assert.That(At("UI/Frame/Box").pivot, Is.EqualTo(new Vector2(0.5f, 0.5f)));
        }

        [Test]
        public void Element_of_a_layout_changes_its_size_and_the_layout_moves_the_others()
        {
            Make(FrameOf(@"{'type': 'panel', 'name': 'Column', 'anchor': 'topLeft', 'size': [300, 400], 'layout': {'type': 'vertical', 'spacing': 10},
                'children': [{'type': 'empty', 'name': 'A', 'size': [100, 50]}, {'type': 'empty', 'name': 'B', 'size': [100, 50]}]}"));
            var before = Layout("/UI");
            var topOfB = InFrame(before, "/UI/Frame/Column/B").y;
            Assert.That(InFrame(before, "/UI/Frame/Column/A").height, Is.EqualTo(50));

            Set("/UI/Frame/Column/A", new { size = new[] { 100, 80 } }, out _);

            var after = Layout("/UI");
            Assert.That(InFrame(after, "/UI/Frame/Column/A").height, Is.EqualTo(80));
            Assert.That(InFrame(after, "/UI/Frame/Column/B").y, Is.EqualTo(topOfB - 30));
        }

        [Test]
        public void Element_of_a_layout_has_no_anchor_and_offset()
        {
            Make(FrameOf(@"{'type': 'panel', 'name': 'Column', 'size': [300, 400], 'layout': 'vertical',
                'children': [{'type': 'empty', 'name': 'A', 'size': [100, 50]}]}"));
            var before = RectValues.Of(At("UI/Frame/Column/A"));

            Fails("set_rect_transform", new JObject { ["target"] = "/UI/Frame/Column/A", ["anchor"] = "center", ["size"] = new JArray(10, 10) }, ToolErrorCodes.InvalidArguments, "layout of its parent");
            Fails("set_rect_transform", new JObject { ["target"] = "/UI/Frame/Column/A", ["offset"] = new JArray(1, 1) }, ToolErrorCodes.InvalidArguments, "layout of its parent");

            Assert.That(RectValues.Of(At("UI/Frame/Column/A")).SizeDelta, Is.EqualTo(before.SizeDelta));
        }

        [Test]
        public void Wrong_arguments_are_refused_and_nothing_changes()
        {
            Make(FrameOf(Box));
            var before = RectValues.Of(At("UI/Frame/Box"));
            var plain = new GameObject("Plain");
            Undo.RegisterCreatedObjectUndo(plain, "test");

            Fails("set_rect_transform", new { target = "/UI/Frame/Box" }, ToolErrorCodes.InvalidArguments, "Nothing to change");
            Fails("set_rect_transform", new { target = "/UI/Frame/Box", anchor = "nowhere" }, ToolErrorCodes.InvalidArguments, "arguments", "anchor");
            Fails("set_rect_transform", new { target = "/UI/Frame/Box", anchor = "stretch", offset = new[] { 5, 0 } }, ToolErrorCodes.InvalidArguments, "stretched", "margins");
            Fails("set_rect_transform", new { target = "/UI/Frame/Box", size = new[] { -1, 5 } }, ToolErrorCodes.InvalidArguments, "size");
            Fails("set_rect_transform", new { target = "/UI", size = new[] { 5, 5 } }, ToolErrorCodes.InvalidArguments, "no parent");
            Fails("set_rect_transform", new { target = "/Plain", size = new[] { 5, 5 } }, ToolErrorCodes.InvalidArguments, "no element of a UI");
            Fails("set_rect_transform", new { target = "/Nothing", size = new[] { 5, 5 } }, ToolErrorCodes.ObjectNotFound);

            var after = RectValues.Of(At("UI/Frame/Box"));
            Assert.That((after.Anchor.Min, after.Anchor.Max, after.Position, after.SizeDelta), Is.EqualTo((before.Anchor.Min, before.Anchor.Max, before.Position, before.SizeDelta)));
        }

        [Test]
        public void Error_of_one_member_names_all_of_them()
        {
            Make(FrameOf(Box));

            var text = Fails(
                "set_rect_transform",
                new { target = "/UI/Frame/Box", anchor = "nowhere", pivot = "middle" },
                ToolErrorCodes.InvalidArguments,
                "'anchor'",
                "'pivot'");

            Assert.That(text, Does.Contain("Nothing was changed"));
        }

        [Test]
        public void Change_goes_back_with_one_undo()
        {
            Make(FrameOf(Box));
            var before = RectValues.Of(At("UI/Frame/Box"));

            Set("/UI/Frame/Box", new { anchor = "center", size = new[] { 10, 10 } }, out var id);
            Assert.That(At("UI/Frame/Box").sizeDelta, Is.EqualTo(new Vector2(10, 10)));
            Revert(id);

            var after = RectValues.Of(At("UI/Frame/Box"));
            Assert.That((after.Anchor.Min, after.Position, after.SizeDelta), Is.EqualTo((before.Anchor.Min, before.Position, before.SizeDelta)));
        }

        [Test]
        public void Element_inside_of_a_prefab_file_can_be_placed()
        {
            var path = Folder + "/Window.prefab";
            var source = new GameObject("Window", typeof(RectTransform));
            source.GetComponent<RectTransform>().sizeDelta = new Vector2(400, 300);
            PrefabUtility.SaveAsPrefabAsset(source, path);
            Object.DestroyImmediate(source);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Empty.unity");
            Build("{'type': 'panel', 'name': 'Close', 'anchor': 'topLeft', 'size': [40, 40]}", path + "#/Window");

            Set(path + "#/Window/Close", new { anchor = "bottomRight", offset = new[] { -5, 5 } }, out _);

            var close = (RectTransform)AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.Find("Close");
            Assert.That(close.anchorMin, Is.EqualTo(Vector2.right));
            Assert.That(close.anchoredPosition, Is.EqualTo(new Vector2(-5, 5)));
            // The offset is counted as for a new element: from the corner of the anchor to the same corner of the element.
            Assert.That(close.pivot, Is.EqualTo(Vector2.right));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void Tool_has_its_level_and_works_only_in_edit_mode()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools["set_rect_transform"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tools["set_rect_transform"].Modes, Is.EqualTo(ToolModes.Edit));
        }
    }
}
