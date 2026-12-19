using System;
using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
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

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The tools of the plan together, in the order in which an agent uses them to check a game: look at the screen, press a button of the menu,
    /// wait for the answer of the game, stop the time and step it, play keys, read the errors. One scene, one game, no tool is called twice in the same way.
    /// </summary>
    public class PlaytestScenarioTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private IInputBackend _backend;
        private string _settings;
        private int _requests;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _backend = InputBackends.Current;
            var settings = InputSystem.settings;
            _settings = $"{settings.backgroundBehavior} {settings.editorInputBehaviorInPlayMode} {settings.updateMode}";
            _requests = 0;
            RuntimeErrors.Reset();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var camera = new GameObject("Eye").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.transform.position = new Vector3(0, 0, -10);
            var game = new GameObject("Probe");
            game.AddComponent<InputProbe>().failOnE = true;
            game.AddComponent<RuntimeProbe>();

            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.gameObject.AddComponent<GraphicRaycaster>();
            new GameObject("Events", typeof(EventSystem), typeof(InputSystemUIInputModule));
            var start = new GameObject("Start", typeof(RectTransform), typeof(Image), typeof(Button));
            start.transform.SetParent(canvas.transform, false);
            ((RectTransform)start.transform).sizeDelta = new Vector2(200, 60);
            var text = new GameObject("Label", typeof(RectTransform), typeof(Text));
            text.transform.SetParent(start.transform, false);
            text.GetComponent<Text>().text = "Start";
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            EditorApplication.pauseStateChanged -= GoOn;
            LogAssert.ignoreFailingMessages = false;
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = false;
                Time.timeScale = 1;
                yield return new ExitPlayMode();
            }

            InputBackends.Register(_backend);
            RuntimeErrors.Reset();
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var settings = InputSystem.settings;
            Assert.That($"{settings.backgroundBehavior} {settings.editorInputBehaviorInPlayMode} {settings.updateMode}", Is.EqualTo(_settings));
            Assert.That(InputSystem.devices.Where(d => d.name.StartsWith("AIBridge")), Is.Empty, "The virtual devices are gone with the game.");
            Assert.That(InputScenario.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Agent_checks_a_game_from_the_menu_to_the_error_with_the_tools_of_the_plan()
        {
            yield return new EnterPlayMode(false);
            yield return Updates(3);
            var game = GameObject.Find("Probe").GetComponent<RuntimeProbe>();
            GameObject.Find("Start").GetComponent<Button>().onClick.AddListener(() => game.score += 10);
            // Expect would want the error in the same frame; Error Pause of the Console is a setting of the user.
            LogAssert.ignoreFailingMessages = true;

            // 1. The state before anything: get_runtime_values.
            var before = RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "score" }, "RuntimeProbe");
            Assert.That((int)before.Values["score"], Is.EqualTo(5));

            // 2. The screen of the player: list_interactive_ui sees the button of the menu and what a click on it would reach.
            var list = RuntimeUiTools.ListInteractiveUi(Context());
            var element = list.Elements.Single();
            Assert.That((element.Path, element.Text, element.Clickable), Is.EqualTo(("/Canvas/Start", "Start", true)), element.Note);

            // 3. click_ui plays a click of a virtual mouse, wait_until sees the answer of the game.
            var click = new Outcome();
            var context = Context();
            yield return Complete(RuntimeUiTools.ClickUi(context, element.Path), context, click);
            Assert.That(click.Error, Is.Null);
            Assert.That(((ClickUiResult)click.Result.Data).Clicked, Is.True);
            var waited = new Outcome();
            yield return Resolve(RuntimeStateTools.WaitUntil(Context(), "/Probe", "score", WaitOperator.Eq, 15, "RuntimeProbe", 5000), waited);
            Assert.That(waited.Error, Is.Null);
            Assert.That(((WaitResult)waited.Result.Data).Met, Is.True);

            // 4. pause_game and step_frames: exactly three updates, and the game stands still after them.
            Assert.That(PlayControlTools.PauseGame().Paused, Is.True);
            var updates = (int)RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "updates" }, "RuntimeProbe").Values["updates"];
            var step = new Outcome();
            context = Context();
            yield return Complete(PlayControlTools.StepFrames(context, 3), context, step);
            Assert.That(step.Error, Is.Null);
            yield return Updates(3);
            var after = (int)RuntimeStateTools.GetRuntimeValues(Context(), "/Probe", new[] { "updates" }, "RuntimeProbe").Values["updates"];
            Assert.That(after, Is.EqualTo(updates + 3));

            // 5. get_game_screenshot of the paused game: a picture that can be read.
            var shot = new Outcome();
            yield return Resolve(GameScreenshotTools.GetGameScreenshot(Context(), 300), shot);
            Assert.That(shot.Error, Is.Null);
            var picture = new Texture2D(2, 2);
            Assert.That(picture.LoadImage(shot.Result.Png), Is.True);
            Assert.That(Mathf.Max(picture.width, picture.height), Is.InRange(2, 300));
            UnityEngine.Object.DestroyImmediate(picture);
            PlayControlTools.ResumeGame();
            EditorApplication.pauseStateChanged += GoOn;

            // 6. simulate_input: W is held, E makes the game log an error. The answer has both.
            var input = new Outcome();
            context = Context();
            var steps = new[]
            {
                new InputStep { Kind = InputStepKind.Key, Key = "W", DurationMs = 200 },
                new InputStep { Kind = InputStepKind.Key, Key = "E" }
            };
            var watch = new[] { new RuntimeWatch { Target = "/Probe", Component = "InputProbe", Member = "presses" } };
            yield return Complete(InputTools.SimulateInput(context, steps, watch), context, input);
            Assert.That(input.Error, Is.Null);
            var played = (InputResult)input.Result.Data;
            Assert.That(played.Completed, Is.True, played.Stopped);
            Assert.That(played.Steps.Count, Is.EqualTo(2));
            Assert.That(played.Watch[0].Changes.Select(c => (int)c.Value), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(played.Errors.Select(e => e.Message), Is.EqualTo(new[] { "The game does not like this key." }));

            // 7. get_runtime_errors says the same, and it is the only error since the game started.
            var errors = RuntimeStateTools.GetRuntimeErrors();
            Assert.That(errors.Errors.Select(e => e.Message), Is.EqualTo(new[] { "The game does not like this key." }));
            Assert.That(InputScenario.Current, Is.Null.Or.Property("Ended").True);
        }

        // A tool that answers at once or later, the way the bridge answers.
        private IEnumerator Resolve(ToolResult result, Outcome outcome)
        {
            if (result.Completion == null)
            {
                outcome.Result = result;
                return Updates(0);
            }

            return Complete(result, Context(), outcome);
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "p" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }

        private static void GoOn(PauseState state)
        {
            EditorApplication.isPaused = false;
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
        }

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
