using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityAiBridge.Tools.InputBackend;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>What simulate_input checks before it plays anything: needs no game.</summary>
    public class InputStepsTests
    {
        [TestCase("[]", "from 1 to 100 steps")]
        [TestCase("[{'kind':'key'}]", "Step 1 (key): 'key' is missing")]
        [TestCase("[{'kind':'wait','durationMs':5},{'kind':'wait'}]", "Step 2 (wait): 'durationMs' is missing")]
        [TestCase("[{'kind':'key','key':'W','x':5}]", "has no 'x'. It takes key, durationMs")]
        [TestCase("[{'kind':'key','key':'W','durationMs':60001}]", "from 0 to 60000")]
        [TestCase("[{'kind':'key','key':'W','durationMs':-1}]", "from 0 to 60000")]
        [TestCase("[{'kind':'mouseClick'}]", "the point is missing")]
        [TestCase("[{'kind':'mouseClick','x':5}]", "go together")]
        [TestCase("[{'kind':'mouseClick','x':5,'y':5,'target':'/A'}]", "not both")]
        [TestCase("[{'kind':'drag','from':{'x':1,'y':1}}]", "'to.x'")]
        [TestCase("[{'kind':'scroll'}]", "both 0")]
        [TestCase("[{'kind':'scroll','dy':101}]", "from -100 to 100")]
        [TestCase("[{'kind':'text','text':''}]", "'text' is missing")]
        [TestCase("[{'kind':'gamepad'}]", "'control' is missing")]
        [TestCase("[{'kind':'touch','phase':'moved','x':1,'y':1}]", "finger 1 is not down")]
        [TestCase("[{'kind':'touch','phase':'began','x':1,'y':1},{'kind':'touch','x':1,'y':1}]", "Step 2 (touch): finger 1 is down already")]
        [TestCase("[{'kind':'touch','phase':'began','id':0,'x':1,'y':1}]", "from 1 to 10")]
        [TestCase("[{'kind':'touch','phase':'began'}]", "the point is missing")]
        public void Steps_with_a_mistake_are_refused(string json, string message)
        {
            var error = Assert.Throws<ToolException>(() => InputSteps.Check(Parse(json)));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(message));
        }

        [Test]
        public void Steps_that_take_too_long_together_are_refused()
        {
            var minute = new InputStep { Kind = InputStepKind.Wait, DurationMs = 60000 };

            Assert.That(() => InputSteps.Check(Enumerable.Repeat(minute, 5).ToList()), Throws.Nothing);
            Assert.That(() => InputSteps.Check(Enumerable.Repeat(minute, 6).ToList()), Throws.TypeOf<ToolException>());
            Assert.That(
                () => InputSteps.Check(new[] { new InputStep { Kind = InputStepKind.Text, Text = new string('a', 501) } }), Throws.TypeOf<ToolException>());
        }

        [Test]
        public void Frames_that_a_step_needs_count_as_its_time()
        {
            var text = new InputStep { Kind = InputStepKind.Text, Text = new string('a', 480) };
            var scroll = new InputStep { Kind = InputStepKind.Scroll, Dy = -60 };

            Assert.That(InputSteps.PlannedMsOf(text), Is.EqualTo(8000), "A character per frame, 60 frames per second.");
            Assert.That(InputSteps.PlannedMsOf(scroll), Is.EqualTo(1000));
            Assert.That(InputSteps.PlannedMsOf(new InputStep { Kind = InputStepKind.Key, Key = "W" }), Is.EqualTo(100));
            Assert.That(() => InputSteps.Check(Enumerable.Repeat(text, 30).ToList()), Throws.Nothing);
            var error = Assert.Throws<ToolException>(() => InputSteps.Check(Enumerable.Repeat(text, 40).ToList()));
            Assert.That(error.Message, Does.Contain("at least 320000 ms").And.Contain("a frame each"));
        }

        [TestCase("w", Key.W)]
        [TestCase("1", Key.Digit1)]
        [TestCase("space", Key.Space)]
        [TestCase("Esc", Key.Escape)]
        [TestCase("Return", Key.Enter)]
        [TestCase("Left", Key.LeftArrow)]
        [TestCase("Ctrl + Shift + S", Key.LeftCtrl, Key.LeftShift, Key.S)]
        [TestCase("W+w", Key.W)]
        public void Keys_are_known_by_their_names(string text, params Key[] expected)
        {
            Assert.That(ControlNames.ParseKeys(text, "Step 1"), Is.EqualTo(expected));
        }

        [TestCase("")]
        [TestCase("W+")]
        [TestCase("17")]
        [TestCase("None")]
        [TestCase("Jump")]
        public void Unknown_key_is_refused_with_the_names(string text)
        {
            var error = Assert.Throws<ToolException>(() => ControlNames.ParseKeys(text, "Step 1"));

            Assert.That(error.Hint, Does.Contain("LeftArrow"));
        }

        [TestCase(Key.A, KeyCode.A)]
        [TestCase(Key.Digit3, KeyCode.Alpha3)]
        [TestCase(Key.Numpad3, KeyCode.Keypad3)]
        [TestCase(Key.NumpadEnter, KeyCode.KeypadEnter)]
        [TestCase(Key.Enter, KeyCode.Return)]
        [TestCase(Key.LeftCtrl, KeyCode.LeftControl)]
        [TestCase(Key.Backspace, KeyCode.Backspace)]
        public void Text_fields_get_the_same_key(Key key, KeyCode expected)
        {
            Assert.That(ControlNames.KeyCodeOf(key), Is.EqualTo(expected));
        }

        [TestCase("leftStick", null, "needs 'value' as {x, y}")]
        [TestCase("leftStick", "{'x':2,'y':0}", "'value.x' must be a number from -1 to 1")]
        [TestCase("rightTrigger", "'hard'", "from 0 to 1")]
        [TestCase("buttonSouth", "0", "a button takes no 'value'")]
        [TestCase("wheel", null, "has no 'wheel'")]
        public void Gamepad_value_that_does_not_fit_is_refused(string control, string value, string message)
        {
            var token = value == null ? null : JToken.Parse(value);

            var error = Assert.Throws<ToolException>(() => ControlNames.ParseGamepad(control, token, "Step 1"));

            Assert.That(error.Message, Does.Contain(message));
        }

        [Test]
        public void Point_of_an_object_goes_through_the_camera_that_shows_it()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.transform.position = new Vector3(0, 0, -10);
            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = camera;
            var label = new GameObject("Label", typeof(RectTransform));
            label.transform.SetParent(canvas.transform, false);
            // The pivot is in a corner: a click there would miss the neighbour by a pixel.
            var rect = (RectTransform)label.transform;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = new Vector2(2, 2);
            rect.position = new Vector3(-1, -1, 0);
            var objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            var context = new ToolContext("r1", objects, null, new TypeResolver(), null, null, default, new MemberAccessor(objects));

            var byPath = ScreenPoints.Locate(context, new InputPoint { Target = "/Canvas/Label" });
            var byComponent = ScreenPoints.Locate(context, new InputPoint { Target = objects.GetId(rect) });
            var middle = camera.pixelRect.center;
            camera.cullingMask = 0;
            canvas.worldCamera = null;
            var unseen = Assert.Throws<ToolException>(() => ScreenPoints.Locate(context, new InputPoint { Target = "/Canvas/Label" }));

            // Without a game the camera may still have the size of the last one, and not that of the window.
            Assert.That(Vector2.Distance(byPath, middle), Is.LessThan(1.5f));
            Assert.That(byComponent, Is.EqualTo(byPath));
            Assert.That(unseen.Message, Does.Contain("No active camera"));
        }

        private static InputStep[] Parse(string json)
        {
            return JArray.Parse(json).ToObject<InputStep[]>();
        }
    }
}
