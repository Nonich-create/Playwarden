using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace UnityAiBridge.Tools.UGui.Tests
{
    public class AnchorPresetsTests
    {
        private static readonly Vector2 ParentSize = new Vector2(1000, 600);

        private GameObject _parent;
        private RectTransform _rect;

        [SetUp]
        public void SetUp()
        {
            _parent = new GameObject("Parent", typeof(RectTransform));
            _parent.GetComponent<RectTransform>().sizeDelta = ParentSize;
            _rect = new GameObject("Child", typeof(RectTransform)).GetComponent<RectTransform>();
            _rect.SetParent(_parent.transform, false);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_parent);
        }

        // The edges from the bottom left corner of the parent: left, bottom, right, top.
        [TestCase("topLeft", 0, 500, 200, 600)]
        [TestCase("topCenter", 400, 500, 600, 600)]
        [TestCase("topRight", 800, 500, 1000, 600)]
        [TestCase("middleLeft", 0, 250, 200, 350)]
        [TestCase("center", 400, 250, 600, 350)]
        [TestCase("middleRight", 800, 250, 1000, 350)]
        [TestCase("bottomLeft", 0, 0, 200, 100)]
        [TestCase("bottomCenter", 400, 0, 600, 100)]
        [TestCase("bottomRight", 800, 0, 1000, 100)]
        [TestCase("stretch", 0, 0, 1000, 600)]
        [TestCase("stretchTop", 0, 500, 1000, 600)]
        [TestCase("stretchBottom", 0, 0, 1000, 100)]
        [TestCase("stretchLeft", 0, 0, 200, 600)]
        [TestCase("stretchRight", 800, 0, 1000, 600)]
        public void Preset_puts_an_element_to_its_edge(string name, float left, float bottom, float right, float top)
        {
            Assert.That(AnchorPresets.TryAnchor(name.ToUpperInvariant(), out var anchor), Is.True);

            AnchorPresets.Place(new UiRect { Anchor = anchor }, anchor, null, default, new Vector2(200, 100)).WriteTo(_rect);

            AssertEdges(left, bottom, right, top);
            Assert.That(AnchorPresets.Names.Split(',').Select(n => n.Trim()), Does.Contain(name));
        }

        [Test]
        public void Every_name_of_the_texts_is_known()
        {
            foreach (var name in AnchorPresets.Names.Split(','))
            {
                Assert.That(AnchorPresets.TryAnchor(name, out _), Is.True, name);
            }

            Assert.That(AnchorPresets.TryAnchor("stretchMiddle", out _), Is.False);
        }

        [Test]
        public void Margins_and_position_count_from_the_anchor()
        {
            Place("stretch", new UiRect { Left = 10, Top = 20, Right = 30, Bottom = 40 });
            AssertEdges(10, 40, 970, 580);

            Place("stretchTop", new UiRect { Left = 10, Right = 30, Height = 80, Position = new Vector2(0, -5) });
            AssertEdges(10, 515, 970, 595);

            Place("stretchTop", new UiRect { Top = 25, Height = 80 });
            AssertEdges(0, 495, 1000, 575);

            Place("bottomRight", new UiRect { Right = 25, Bottom = 15, Width = 100, Height = 50 });
            AssertEdges(875, 15, 975, 65);

            Place("topLeft", new UiRect { Position = new Vector2(20, -30), Width = 100, Height = 50 });
            AssertEdges(20, 520, 120, 570);

            // A margin is that of the edge, whatever the pivot is.
            Place("topLeft", new UiRect { Left = 20, Top = 30, Width = 100, Height = 50, Pivot = new Vector2(0.5f, 0.2f) });
            AssertEdges(20, 520, 120, 570);

            Place("stretch", new UiRect { Left = 10, Top = 20, Right = 30, Bottom = 40, Pivot = new Vector2(0.1f, 0.9f) });
            AssertEdges(10, 40, 970, 580);
        }

        [TestCase("topLeft", "bottom")]
        [TestCase("center", "left")]
        [TestCase("middleLeft", "right")]
        [TestCase("stretchTop", "bottom")]
        public void Margin_at_an_edge_without_the_anchor_is_a_problem(string name, string margin)
        {
            var wanted = new UiRect();
            typeof(UiRect).GetProperty(char.ToUpperInvariant(margin[0]) + margin.Substring(1)).SetValue(wanted, 5f);

            Assert.That(Problems(name, wanted), Does.Contain($"'{margin}' in 'offset' needs"));
        }

        [Test]
        public void What_has_no_meaning_for_a_stretched_element_is_a_problem()
        {
            Assert.That(Problems("stretchTop", new UiRect { Width = 100 }), Does.Contain("width follows from the parent"));
            Assert.That(Problems("stretch", new UiRect { Position = new Vector2(5, 0) }), Does.Contain("x of 'offset' must be 0"));
            Assert.That(Problems("topLeft", new UiRect { Left = 1, Right = 1 }), Does.Contain("both 'left' and 'right'"));
            Assert.That(Problems("stretchTop", new UiRect { Width = 0, Height = 50, Left = 5, Top = 5, Position = new Vector2(0, 5) }), Is.Empty);
        }

        [Test]
        public void With_the_same_anchors_only_what_is_given_changes()
        {
            Place("stretch", new UiRect { Left = 10, Top = 20, Right = 30, Bottom = 40, Pivot = new Vector2(0.2f, 0.2f) });
            Update("stretch", new UiRect { Left = 50 });
            AssertEdges(50, 40, 970, 580);
            Assert.That(_rect.pivot, Is.EqualTo(new Vector2(0.2f, 0.2f)));

            Place("topLeft", new UiRect { Position = new Vector2(20, -30), Width = 100, Height = 50 });
            Update("topLeft", new UiRect { Width = 200 });
            AssertEdges(20, 520, 220, 570);

            Update("topLeft", new UiRect { Pivot = new Vector2(1, 0) });
            AssertEdges(20, 520, 220, 570);
        }

        [Test]
        public void With_other_anchors_an_element_is_placed_as_a_new_one_and_keeps_its_size()
        {
            Place("topLeft", new UiRect { Position = new Vector2(20, -30), Width = 100, Height = 50 });
            Update("bottomRight", new UiRect());
            AssertEdges(900, 0, 1000, 50);

            Update("stretchTop", new UiRect());
            AssertEdges(0, 550, 1000, 600);

            // The width that it had on the screen.
            Update("topRight", new UiRect());
            AssertEdges(0, 550, 1000, 600);
        }

        private void Place(string name, UiRect wanted)
        {
            AnchorPresets.TryAnchor(name, out var anchor);
            Assert.That(Problems(name, wanted), Is.Empty);
            AnchorPresets.Place(wanted, anchor, null, default, new Vector2(200, 100)).WriteTo(_rect);
        }

        private void Update(string name, UiRect wanted)
        {
            AnchorPresets.TryAnchor(name, out var anchor);
            AnchorPresets.Place(wanted, anchor, RectValues.Of(_rect), _rect.rect.size, new Vector2(1, 1)).WriteTo(_rect);
        }

        private static string Problems(string name, UiRect wanted)
        {
            AnchorPresets.TryAnchor(name, out var anchor);
            return string.Join("; ", AnchorPresets.Check(wanted, anchor));
        }

        private void AssertEdges(float left, float bottom, float right, float top)
        {
            var min = (Vector2)_rect.localPosition + _rect.rect.min + ParentSize / 2;
            var max = (Vector2)_rect.localPosition + _rect.rect.max + ParentSize / 2;
            var actual = new[] { min.x, min.y, max.x, max.y };
            Assert.That(actual, Is.EqualTo(new[] { left, bottom, right, top }).Within(0.01f));
        }
    }
}
