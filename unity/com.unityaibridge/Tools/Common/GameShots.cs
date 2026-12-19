#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>Where the picture of the game came from.</summary>
    public enum GameScreenshotSource
    {
        /// <summary>The Game window: everything the player sees, with the UI drawn over the screen.</summary>
        GameView,

        /// <summary>The screen as Unity gives it at the end of a frame.</summary>
        ScreenCapture,

        /// <summary>The main camera, drawn by the bridge: without the UI that is drawn over the screen.</summary>
        Camera
    }

    /// <summary>A picture of the game and where it came from.</summary>
    internal sealed class GameShot
    {
        public GameShot(byte[] png, Vector2Int size, GameScreenshotSource source, string? camera = null, string? note = null)
        {
            Png = png;
            Size = size;
            Source = source;
            Camera = camera;
            Note = note;
        }

        public byte[] Png { get; }

        public Vector2Int Size { get; }

        public GameScreenshotSource Source { get; }

        public string? Camera { get; }

        public string? Note { get; }
    }

    /// <summary>The ways to get a picture of the running game. Main thread only.</summary>
    internal static class GameShots
    {
        // A picture of the end of a frame, by the request that asked for it. A null picture: the screen gave nothing.
        private static readonly Dictionary<string, ScreenCaptured> Captured = new Dictionary<string, ScreenCaptured>(StringComparer.Ordinal);

        /// <summary>Makes the Game window skip its own texture, so that the other ways are used. For tests.</summary>
        internal static bool IgnoreGameViewTexture { get; set; }

        /// <summary>Whether the screen can be taken at the end of a frame: the Game window draws it, and the frames come.</summary>
        public static bool CanCaptureScreen =>
            !Application.isBatchMode && EditorApplication.isPlaying && !EditorApplication.isPaused && SceneRenderer.HasGameView();

        public static GameShot? FromGameViewTexture(int maxSize)
        {
            if (IgnoreGameViewTexture)
            {
                return null;
            }

            var png = SceneRenderer.RenderGameView(maxSize, out var size);
            return png == null ? null : new GameShot(png, size, GameScreenshotSource.GameView);
        }

        /// <summary>Why <see cref="FromGameViewTexture"/> gave nothing.</summary>
        public static string WhyNoGameViewTexture()
        {
            return IgnoreGameViewTexture ? "The texture of the Game window is not used."
                : SceneRenderer.HasGameView() ? "This version of Unity does not give the picture of the Game window."
                : "The Game window is not open (Window > General > Game).";
        }

        /// <summary>The main camera, without the UI that is drawn over the screen.</summary>
        /// <exception cref="ToolException">There is no camera.</exception>
        public static GameShot FromCamera(ToolContext context, int maxSize, string why)
        {
            var camera = ScreenshotTools.FindCamera(context, null);
            var size = SceneRenderer.Size(camera.aspect, maxSize);
            var png = SceneRenderer.Render(camera, size.x, size.y);
            ToolLog.Trace($"Picture of the game from the camera '{camera.name}', request {context.RequestId}: {why}");
            return new GameShot(
                png, size, GameScreenshotSource.Camera, camera.name,
                why + " The picture is from the main camera, without the UI that is drawn over the screen.");
        }

        /// <summary>Asks for the picture of the screen at the end of the next frame. See <see cref="TakeScreenCapture"/>.</summary>
        public static void RequestScreenCapture(string key, int maxSize)
        {
            Captured.Remove(key);
            EndOfFrame.Request(key, () => Captured[key] = CaptureScreen(maxSize));
        }

        /// <summary>The result of the request, once; null while the frame has not ended.</summary>
        public static ScreenCaptured? TakeScreenCapture(string key)
        {
            if (!Captured.TryGetValue(key, out var captured))
            {
                return null;
            }

            Captured.Remove(key);
            return captured;
        }

        public static void ForgetScreenCapture(string key)
        {
            Captured.Remove(key);
            EndOfFrame.Cancel(key);
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.EnteredEditMode)
                {
                    Captured.Clear();
                }
            };
        }

        // In the player loop: no exception may leave.
        private static ScreenCaptured CaptureScreen(int maxSize)
        {
            Texture2D? screen = null;
            try
            {
                screen = ScreenCapture.CaptureScreenshotAsTexture();
                if (screen == null)
                {
                    return new ScreenCaptured(null, default, "Unity gave no picture of the screen.");
                }

                var pixels = screen.GetPixels32();
                if (IsOneColor(pixels))
                {
                    // Without a Game window nothing is drawn, and the screen is empty.
                    return new ScreenCaptured(null, default, "The screen is of one color: nothing is drawn on it.");
                }

                var size = SceneRenderer.Fit(screen.width, screen.height, maxSize);
                if (size.x == screen.width && size.y == screen.height)
                {
                    return new ScreenCaptured(screen.EncodeToPNG(), size, null);
                }

                var small = SceneRenderer.Resize(screen, size.x, size.y);
                try
                {
                    return new ScreenCaptured(small.EncodeToPNG(), size, null);
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(small);
                }
            }
            catch (Exception e)
            {
                ToolLog.Trace($"The picture of the screen failed: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                return new ScreenCaptured(null, default, $"Unity could not take the picture of the screen: {e.Message}");
            }
            finally
            {
                if (screen != null)
                {
                    UnityEngine.Object.DestroyImmediate(screen);
                }
            }
        }

        private static bool IsOneColor(Color32[] pixels)
        {
            for (var i = 1; i < pixels.Length; i++)
            {
                if (pixels[i].r != pixels[0].r || pixels[i].g != pixels[0].g || pixels[i].b != pixels[0].b)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>What the screen gave at the end of a frame.</summary>
    internal sealed class ScreenCaptured
    {
        public ScreenCaptured(byte[]? png, Vector2Int size, string? failure)
        {
            Png = png;
            Size = size;
            Failure = failure;
        }

        /// <summary>Null when the screen gave nothing, and <see cref="Failure"/> says why.</summary>
        public byte[]? Png { get; }

        public Vector2Int Size { get; }

        public string? Failure { get; }
    }
}
