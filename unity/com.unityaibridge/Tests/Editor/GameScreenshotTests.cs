using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// The pictures of a running game. The part that needs the Game window runs only in an editor with a window
    /// (tools/test-unity.ps1 -Platform EditMode -Windowed): without one nothing is drawn on the screen, and the other ways are tested.
    /// The game is entered by the test itself, with the domain kept, as in PlayModeToolsTests.
    /// </summary>
    public class GameScreenshotTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private ObjectResolver _objects;
        private int _requests;
        private bool _hadGameWindow;
        private Image _corner;

        private static Type GameViewType => typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _hadGameWindow = GameWindows().Length > 0;
            GameShots.IgnoreGameViewTexture = false;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (!Application.isBatchMode && !_hadGameWindow)
            {
                EditorWindow.GetWindow(GameViewType);
            }
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            GameShots.IgnoreGameViewTexture = false;
            if (EditorApplication.isPlaying)
            {
                Time.timeScale = 1;
                yield return new ExitPlayMode();
            }

            // A test that closed the window leaves the editor as it found it.
            if (!Application.isBatchMode && GameWindows().Length == 0)
            {
                EditorWindow.GetWindow(GameViewType);
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        // ----- one picture -----

        [Test]
        public void Pictures_of_the_game_are_refused_outside_Play_Mode()
        {
            var one = Assert.Throws<ToolException>(() => GameScreenshotTools.GetGameScreenshot(Context()));
            var many = Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context()));

            Assert.That(one.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(one.Hint, Does.Contain("enter_play_mode"));
            Assert.That(many.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(GameSequence.Current, Is.Null);
        }

        [UnityTest]
        public IEnumerator Picture_has_the_UI_over_the_screen_upright_and_in_the_colors_of_the_game()
        {
            RequireGameWindow();
            yield return new EnterPlayMode(false);
            yield return Settle();

            var result = GameScreenshotTools.GetGameScreenshot(Context(), 400);

            var info = (GameScreenshotInfo)result.Data;
            Assert.That(info.Source, Is.EqualTo(GameScreenshotSource.GameView), info.Note);
            Assert.That(info.Note, Is.Null);
            Assert.That(info.Frame, Is.EqualTo(Time.frameCount));
            Assert.That(info.Paused, Is.False);
            var picture = Load(result);
            Assert.That((picture.width, picture.height), Is.EqualTo((info.Width, info.Height)));
            Assert.That(Mathf.Max(picture.width, picture.height), Is.LessThanOrEqualTo(400));
            // The red square of the UI is at the top left, the blue one at the top right, the camera draws the green one at the bottom.
            AssertColor(picture, 0.05f, 0.95f, 255, 0, 0, "UI at the top left");
            AssertColor(picture, 0.95f, 0.95f, 0, 0, 255, "UI at the top right");
            AssertColor(picture, 0.5f, 0.15f, 0, 255, 0, "camera at the bottom");
            AssertColor(picture, 0.5f, 0.6f, 128, 128, 128, "background of the camera", 6);
            Object.DestroyImmediate(picture);
        }

        [UnityTest]
        public IEnumerator Picture_of_a_paused_game_is_the_screen_as_it_stands_until_a_step_draws_a_new_one()
        {
            RequireGameWindow();
            yield return new EnterPlayMode(false);
            yield return Settle();
            PlayControlTools.PauseGame();
            yield return Updates(3);
            var frame = Time.frameCount;
            _corner.color = new Color(1, 1, 0);

            var paused = GameScreenshotTools.GetGameScreenshot(Context(), 300);
            yield return Updates(3);

            var info = (GameScreenshotInfo)paused.Data;
            Assert.That((info.Source, info.Paused, info.Frame), Is.EqualTo((GameScreenshotSource.GameView, true, frame)));
            Assert.That(info.Note, Does.Contain("paused").And.Contain("step_frames"));
            Assert.That(Time.frameCount, Is.EqualTo(frame), "The picture does not step the game.");
            Assert.That(EditorApplication.isPaused, Is.True);
            var picture = Load(paused);
            AssertColor(picture, 0.5f, 0.15f, 0, 255, 0, "The screen is whole");
            Object.DestroyImmediate(picture);

            var context = Context();
            var outcome = new Outcome();
            yield return Complete(PlayControlTools.StepFrames(context, 1), context, outcome);
            Assert.That(outcome.Error, Is.Null);
            var stepped = GameScreenshotTools.GetGameScreenshot(Context(), 300);

            picture = Load(stepped);
            AssertColor(picture, 0.05f, 0.95f, 255, 255, 0, "The step has drawn the change");
            Assert.That(((GameScreenshotInfo)stepped.Data).Frame, Is.EqualTo(frame + 1));
            Object.DestroyImmediate(picture);
        }

        [UnityTest]
        public IEnumerator Picture_without_the_Game_window_is_from_the_camera_and_says_so()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            yield return CloseGameWindows();

            var result = GameScreenshotTools.GetGameScreenshot(Context(), 300);

            var info = (GameScreenshotInfo)result.Data;
            Assert.That((info.Source, info.Camera), Is.EqualTo((GameScreenshotSource.Camera, "Eye")));
            Assert.That(info.Note, Does.Contain("Game window is not open").And.Contain("without the UI"));
            var picture = Load(result);
            AssertColor(picture, 0.5f, 0.15f, 0, 255, 0, "camera at the bottom");
            AssertColor(picture, 0.05f, 0.95f, 128, 128, 128, "no UI at the top left", 6);
            Object.DestroyImmediate(picture);
        }

        [UnityTest]
        public IEnumerator Screen_at_the_end_of_the_frame_is_the_second_way_to_get_the_picture()
        {
            RequireGameWindow();
            yield return new EnterPlayMode(false);
            yield return Settle();
            // As if this Unity did not give the texture of the Game window.
            GameShots.IgnoreGameViewTexture = true;
            var context = Context();

            var pending = GameScreenshotTools.GetGameScreenshot(context, 300);
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            Assert.That(pending.Completion, Is.Not.Null, "The picture comes at the end of a frame, not at once.");
            Assert.That(outcome.Error, Is.Null);
            var info = (GameScreenshotInfo)outcome.Result.Data;
            Assert.That(info.Source, Is.EqualTo(GameScreenshotSource.ScreenCapture), info.Note);
            Assert.That(Mathf.Max(info.Width, info.Height), Is.LessThanOrEqualTo(300));
            var picture = Load(outcome.Result);
            AssertColor(picture, 0.05f, 0.95f, 255, 0, 0, "UI at the top left");
            AssertColor(picture, 0.5f, 0.15f, 0, 255, 0, "camera at the bottom");
            Object.DestroyImmediate(picture);
            Assert.That(EndOfFrame.IsWaiting(context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Screen_that_does_not_come_in_time_gives_the_camera_picture()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            GameShots.IgnoreGameViewTexture = true;
            var context = Context();
            // The game is paused: no frame ends, and the request would wait for ever.
            var state = (JObject)JObject.FromObject(new { requestId = context.RequestId, maxSize = 200, startedAt = DateTime.UtcNow.AddSeconds(-10).Ticks, why = "Test." });
            PlayControlTools.PauseGame();
            GameShots.RequestScreenCapture(context.RequestId, 200);

            var done = new GameScreenCompletion().TryComplete(context, state, out var result);

            Assert.That(done, Is.True);
            var info = (GameScreenshotInfo)result.Data;
            Assert.That(info.Source, Is.EqualTo(GameScreenshotSource.Camera));
            Assert.That(info.Note, Does.Contain("Test.").And.Contain("did not come"));
            Assert.That(EndOfFrame.IsWaiting(context.RequestId), Is.False, "The request is taken back.");
        }

        [UnityTest]
        public IEnumerator Picture_without_a_camera_and_without_the_Game_window_is_refused()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            yield return CloseGameWindows();
            Object.Destroy(GameObject.Find("Eye"));
            yield return Updates(2);

            var error = Assert.Throws<ToolException>(() => GameScreenshotTools.GetGameScreenshot(Context()));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [UnityTest]
        public IEnumerator Wrong_size_of_a_picture_is_refused()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();

            foreach (var size in new[] { 63, 2049, 0, -5 })
            {
                var error = Assert.Throws<ToolException>(() => GameScreenshotTools.GetGameScreenshot(Context(), size));
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), size.ToString());
                Assert.That(error.Message, Does.Contain("maxSize"));
            }
        }

        // ----- a sequence -----

        [UnityTest]
        public IEnumerator Nine_frames_are_one_grid_and_each_frame_has_its_number_frame_and_time()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            var context = Context();
            var outcome = new Outcome();
            var interval = 40;

            var pending = GameScreenshotTools.CaptureSequence(context, 9, interval, 900);
            Assert.That(GameSequence.Current?.Id, Is.EqualTo(context.RequestId));
            yield return Complete(pending, context, outcome);

            Assert.That(outcome.Error, Is.Null);
            var info = (GameSequenceInfo)outcome.Result.Data;
            var expectedSource = SceneRenderer.HasGameView() ? GameScreenshotSource.GameView : GameScreenshotSource.Camera;
            Assert.That(info.Source, Is.EqualTo(expectedSource), info.Note);
            Assert.That((info.Columns, info.Rows, info.Frames.Count), Is.EqualTo((3, 3, 9)));
            Assert.That(info.Frames.Select(f => f.Index), Is.EqualTo(Enumerable.Range(1, 9)));
            Assert.That(info.Frames.Select(f => f.Frame), Is.Ordered.Ascending.And.Unique, "One frame of the game at most for one picture.");
            Assert.That(info.Frames[0].ElapsedMs, Is.LessThan(interval));
            for (var i = 1; i < 9; i++)
            {
                Assert.That(info.Frames[i].ElapsedMs, Is.GreaterThanOrEqualTo(i * interval - 1), $"Frame {i + 1} is taken in time.");
                Assert.That(info.Frames[i].GameTime, Is.GreaterThan(info.Frames[i - 1].GameTime));
            }

            Assert.That(info.Frames[0].GameTime, Is.Zero);
            Assert.That(GameSequence.Current, Is.Null, "The sequence is over.");
            Assert.That(FrameWatcher.IsWatching("sequence:" + context.RequestId), Is.False);

            var grid = Load(outcome.Result);
            Assert.That((grid.width, grid.height), Is.EqualTo((info.Width, info.Height)));
            Assert.That(Mathf.Max(grid.width, grid.height), Is.LessThanOrEqualTo(900));
            var tileWidth = grid.width / 3;
            var tileHeight = grid.height / 3;
            Assert.That(tileWidth * 3, Is.EqualTo(grid.width));
            for (var i = 0; i < 9; i++)
            {
                var (column, row) = (i % 3, i / 3);
                var label = GameSequence.LabelOf(i + 1, new SequenceTile(info.Frames[i].Frame, info.Frames[i].GameTime, 0, null));
                AssertLabel(grid, column * tileWidth, (2 - row) * tileHeight, tileWidth, tileHeight, label);
                var middle = grid.GetPixel(column * tileWidth + tileWidth / 2, (2 - row) * tileHeight + (int)(tileHeight * 0.15f));
                Assert.That((Color32)middle, Is.EqualTo(new Color32(0, 255, 0, 255)).Using(Near(8)), $"Green of frame {i + 1}");
                var background = grid.GetPixel(column * tileWidth + tileWidth / 2, (2 - row) * tileHeight + (int)(tileHeight * 0.6f));
                Assert.That((Color32)background, Is.EqualTo(new Color32(128, 128, 128, 255)).Using(Near(8)), $"Background of frame {i + 1}");
            }

            Object.DestroyImmediate(grid);
        }

        [UnityTest]
        public IEnumerator Sequence_has_the_grid_of_its_size_and_a_single_frame_is_a_picture_of_its_own()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            var seen = new List<(int Columns, int Rows)>();

            foreach (var count in new[] { 1, 2, 5 })
            {
                var context = Context();
                var outcome = new Outcome();
                var pending = GameScreenshotTools.CaptureSequence(context, count, 0, 600);
                yield return Complete(pending, context, outcome);

                Assert.That(outcome.Error, Is.Null);
                var info = (GameSequenceInfo)outcome.Result.Data;
                Assert.That(info.Frames.Count, Is.EqualTo(count));
                seen.Add((info.Columns, info.Rows));
                var grid = Load(outcome.Result);
                Assert.That(grid.width, Is.EqualTo(info.Width));
                Assert.That(Mathf.Max(grid.width, grid.height), Is.LessThanOrEqualTo(600));
                Object.DestroyImmediate(grid);
            }

            Assert.That(seen, Is.EqualTo(new[] { (1, 1), (2, 1), (3, 2) }));
        }

        [UnityTest]
        public IEnumerator Ten_frames_and_other_wrong_requests_for_a_sequence_are_refused()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();

            foreach (var count in new[] { 10, 0, -1 })
            {
                var error = Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context(), count));
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), count.ToString());
                Assert.That(error.Message, Does.Contain("'count'").And.Contain("1 to 9"));
            }

            foreach (var interval in new[] { -1, 10001 })
            {
                Assert.That(Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context(), 3, interval)).Message, Does.Contain("intervalMs"));
            }

            foreach (var size in new[] { 63, 2049 })
            {
                Assert.That(Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context(), 3, 100, size)).Message, Does.Contain("maxSize"));
            }

            Assert.That(GameSequence.Current, Is.Null, "A refused call starts nothing.");
        }

        [UnityTest]
        public IEnumerator Sequence_of_a_paused_game_is_refused_and_a_pause_stops_a_sequence_that_goes_on()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            PlayControlTools.PauseGame();
            var refused = Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context()));
            PlayControlTools.ResumeGame();
            yield return Updates(2);
            var context = Context();
            var pending = GameScreenshotTools.CaptureSequence(context, 9, 2000);
            yield return Updates(3);
            PlayControlTools.PauseGame();
            var outcome = new Outcome();

            yield return Complete(pending, context, outcome);

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(refused.Hint, Does.Contain("resume_game"));
            Assert.That(outcome.Error, Is.TypeOf<ToolException>());
            var error = (ToolException)outcome.Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("paused").And.Contain("1 of 9 frames"));
            Assert.That(GameSequence.Current, Is.Null);
            Assert.That(FrameWatcher.IsWatching("sequence:" + context.RequestId), Is.False);
        }

        [UnityTest]
        public IEnumerator Second_sequence_is_refused_while_the_first_goes_on_and_a_cancelled_one_makes_room()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            var first = Context();
            var pending = GameScreenshotTools.CaptureSequence(first, 9, 5000);
            yield return Updates(3);

            var second = Assert.Throws<ToolException>(() => GameScreenshotTools.CaptureSequence(Context(), 2));
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            completion.Cancel((JObject)ToolJson.ToToken(pending.Completion.State));
            var third = Context();
            var again = GameScreenshotTools.CaptureSequence(third, 2, 0);

            Assert.That(second.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(second.Message, Does.Contain(first.RequestId).And.Contain("of 9 frames"));
            Assert.That(again.Completion, Is.Not.Null);
            Assert.That(GameSequence.Current?.Id, Is.EqualTo(third.RequestId));
            Assert.That(FrameWatcher.IsWatching("sequence:" + first.RequestId), Is.False);
            var outcome = new Outcome();
            yield return Complete(again, third, outcome);
            Assert.That(outcome.Error, Is.Null);
        }

        [UnityTest]
        public IEnumerator Sequence_fails_when_the_game_ends_and_when_the_game_is_another_one()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            var context = Context();
            var pending = GameScreenshotTools.CaptureSequence(context, 9, 5000);
            yield return Updates(2);

            yield return new ExitPlayMode();
            var outcome = new Outcome();
            yield return Complete(pending, context, outcome);

            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(outcome.Error.Message, Does.Contain("The game ended"));
            Assert.That(GameSequence.Current, Is.Null);

            // A sequence that is not there any more, such as one lost with the scripts.
            yield return new EnterPlayMode(false);
            var lost = new Outcome();
            yield return Complete(pending, context, lost);
            Assert.That(((ToolException)lost.Error).Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(lost.Error.Message, Does.Contain("lost"));
        }

        [UnityTest]
        public IEnumerator Sequence_without_a_camera_and_without_the_Game_window_fails_clearly()
        {
            yield return new EnterPlayMode(false);
            yield return Settle();
            yield return CloseGameWindows();
            Object.DestroyImmediate(GameObject.Find("Eye"));
            var context = Context();
            var pending = GameScreenshotTools.CaptureSequence(context, 3, 0);
            var outcome = new Outcome();

            yield return Complete(pending, context, outcome);

            Assert.That(((ToolException)outcome.Error).Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(outcome.Error.Message, Does.Contain("0 of 3 frames"));
            Assert.That(GameSequence.Current, Is.Null);
        }

        // ----- parts -----

        [TestCase(1, 1, 1)]
        [TestCase(2, 2, 1)]
        [TestCase(3, 2, 2)]
        [TestCase(4, 2, 2)]
        [TestCase(5, 3, 2)]
        [TestCase(6, 3, 2)]
        [TestCase(7, 3, 3)]
        [TestCase(9, 3, 3)]
        public void Grid_has_room_for_all_frames_and_few_empty_places(int count, int columns, int rows)
        {
            var layout = GameSequence.Layout(count);

            Assert.That((layout.x, layout.y), Is.EqualTo((columns, rows)));
            Assert.That(layout.x * layout.y, Is.InRange(count, count + 2));
        }

        [TestCase(1, 1920, 1080, 900)]
        [TestCase(4, 1920, 1080, 900)]
        [TestCase(9, 1920, 1080, 2048)]
        [TestCase(9, 600, 400, 2048)]
        [TestCase(9, 1080, 1920, 900)]
        [TestCase(2, 400, 300, 64)]
        public void Frame_of_a_grid_keeps_its_proportions_and_the_grid_fits_the_limit(int count, int width, int height, int maxSize)
        {
            var layout = GameSequence.Layout(count);

            var tile = GameSequence.TileSize(count, width, height, maxSize);

            Assert.That(Mathf.Max(tile.x * layout.x, tile.y * layout.y), Is.LessThanOrEqualTo(Mathf.Max(maxSize, 16 * 3)));
            Assert.That(tile.x / (float)tile.y, Is.EqualTo(width / (float)height).Within(0.1f));
            Assert.That(tile.x, Is.LessThanOrEqualTo(width), "A small game is not blown up.");
        }

        [Test]
        public void Label_font_has_every_character_that_a_label_uses()
        {
            var label = GameSequence.LabelOf(9, new SequenceTile(1234567890, 3600.99f, 0, null));

            Assert.That(label, Is.EqualTo("#9 f1234567890 t=3600.99s"));
            Assert.That(label.Where(c => !PixelFont.Has(c)), Is.Empty);
            Assert.That(GameSequence.LabelOf(1, new SequenceTile(5, 0.5f, 0, null)), Is.EqualTo("#1 f5 t=0.50s"));
        }

        [TestCase(20, 12, 1)]
        [TestCase(1, 1, 3)]
        [TestCase(300, 200, 4)]
        public void Label_is_drawn_on_the_top_left_and_what_does_not_fit_is_cut_off(int width, int height, int scale)
        {
            var pixels = Enumerable.Repeat(new Color32(200, 100, 50, 255), width * height).ToArray();

            PixelFont.DrawLabel(pixels, width, height, "#1 f20 t=1.00s", scale);

            Assert.That(pixels.Length, Is.EqualTo(width * height));
            // The rows go from the bottom up, so the top left corner is in the last row.
            Assert.That(pixels[(height - 1) * width], Is.EqualTo(new Color32(50, 25, 12, 255)), "The top left corner is on the box, darkened.");
            if (height > PixelFont.SizeOf("#1 f20 t=1.00s", scale).y)
            {
                Assert.That(pixels[width - 1], Is.EqualTo(new Color32(200, 100, 50, 255)), "The bottom row is not on the box.");
            }

            if (width >= 100)
            {
                Assert.That(pixels.Count(p => p.r == 255 && p.g == 255 && p.b == 255), Is.GreaterThan(30), "The letters are white.");
            }
        }

        // ----- the game -----

        // After the start of the game, which the test itself must ask for: the test runner takes it only from the method of the test.
        private IEnumerator Settle()
        {
            yield return Updates(3);
            Build();
            yield return Updates(3);
        }

        // Made in the game: what the scene would keep from the editor does not matter. All sizes are shares of the picture,
        // so that they do not depend on the size of the Game window.
        private void Build()
        {
            var camera = new GameObject("Eye") { tag = "MainCamera" }.AddComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = 5;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.5f, 0.5f, 0.5f);
            camera.transform.position = new Vector3(0, 0, -10);

            // Green, 2 by 2 units, in the middle at the bottom: 0.2 of the height, from 0.05 to 0.25.
            var texture = new Texture2D(4, 4);
            texture.SetPixels(Enumerable.Repeat(Color.white, 16).ToArray());
            texture.Apply();
            var square = new GameObject("Square").AddComponent<SpriteRenderer>();
            square.sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 2);
            square.color = Color.green;
            square.transform.position = new Vector3(0, -3.5f, 0);

            var canvas = new GameObject("Canvas").AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _corner = Square(canvas, "Corner", 0, Color.red);
            Square(canvas, "Other corner", 0.8f, Color.blue);
        }

        private static Image Square(Canvas canvas, string name, float left, Color color)
        {
            var image = new GameObject(name).AddComponent<Image>();
            image.transform.SetParent(canvas.transform, false);
            image.color = color;
            var rect = image.rectTransform;
            rect.anchorMin = new Vector2(left, 0.8f);
            rect.anchorMax = new Vector2(left + 0.2f, 1);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return image;
        }

        // Unity opens the Game window by itself when a game starts, so it is closed in the game.
        private static IEnumerator CloseGameWindows()
        {
            foreach (var window in GameWindows())
            {
                window.Close();
            }

            yield return Updates(3);
            Assert.That(GameWindows(), Is.Empty);
        }

        private static EditorWindow[] GameWindows()
        {
            return GameViewType == null ? new EditorWindow[0] : Resources.FindObjectsOfTypeAll(GameViewType).OfType<EditorWindow>().ToArray();
        }

        private static void RequireGameWindow()
        {
            if (Application.isBatchMode)
            {
                Assert.Ignore("The Game window is drawn only in an editor with a window: run tools/test-unity.ps1 -Platform EditMode -Windowed.");
            }
        }

        private ToolContext Context()
        {
            return new ToolContext(
                "g" + ++_requests, _objects, null, new TypeResolver(), null, null, default, new MemberAccessor(_objects));
        }

        private static IEnumerator Updates(int count)
        {
            for (var i = 0; i < count; i++)
            {
                yield return null;
            }
        }

        private static Texture2D Load(ToolResult result)
        {
            var texture = new Texture2D(2, 2);
            Assert.That(texture.LoadImage(result.Png), Is.True);
            return texture;
        }

        // x and y are shares of the picture, y from the bottom.
        private static void AssertColor(Texture2D picture, float x, float y, int r, int g, int b, string what, int tolerance = 3)
        {
            var color = (Color32)picture.GetPixel(Mathf.RoundToInt(x * (picture.width - 1)), Mathf.RoundToInt(y * (picture.height - 1)));
            Assert.That(color, Is.EqualTo(new Color32((byte)r, (byte)g, (byte)b, 255)).Using(Near(tolerance)), what);
        }

        private static IComparer<Color32> Near(int tolerance)
        {
            return Comparer<Color32>.Create((a, b) =>
                Mathf.Max(Mathf.Abs(a.r - b.r), Mathf.Abs(a.g - b.g), Mathf.Abs(a.b - b.b)) <= tolerance ? 0 : 1);
        }

        // The label as the font draws it is on the frame, and the rest of its box is dark.
        private static void AssertLabel(Texture2D grid, int left, int bottom, int tileWidth, int tileHeight, string label)
        {
            var expected = new Color32[tileWidth * tileHeight];
            var scale = Mathf.Clamp(tileWidth / 256, 1, 4);
            PixelFont.DrawLabel(expected, tileWidth, tileHeight, label, scale);
            var box = PixelFont.SizeOf(label, scale);
            var actual = grid.GetPixels(left, bottom, tileWidth, tileHeight).Select(c => (Color32)c).ToArray();
            var wrong = 0;
            for (var y = 0; y < box.y && y < tileHeight; y++)
            {
                for (var x = 0; x < box.x && x < tileWidth; x++)
                {
                    var at = ((tileHeight - 1 - y) * tileWidth) + x;
                    var white = expected[at].r == 255;
                    if (white ? actual[at].r != 255 || actual[at].g != 255 || actual[at].b != 255 : actual[at].r > 64 || actual[at].g > 64 || actual[at].b > 64)
                    {
                        wrong++;
                    }
                }
            }

            Assert.That(wrong, Is.Zero, $"The label '{label}' is not as drawn at {left},{bottom}: {wrong} pixels differ.");
        }

        private sealed class Outcome
        {
            public ToolResult Result;
            public Exception Error;
        }

        // Does what the bridge does: asks the completion once per update of the editor until it has an answer.
        private static IEnumerator Complete(ToolResult pending, ToolContext context, Outcome outcome, int maxUpdates = 3000)
        {
            var completion = (IResumableCompletion)Activator.CreateInstance(pending.Completion.Type);
            var state = (JObject)ToolJson.ToToken(pending.Completion.State);
            for (var i = 0; i < maxUpdates; i++)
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

            outcome.Error = new TimeoutException($"{pending.Completion.Type.Name} did not end in {maxUpdates} updates.");
        }
    }
}
