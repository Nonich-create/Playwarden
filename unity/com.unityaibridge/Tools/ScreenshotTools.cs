#nullable enable

using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityAiBridge.Tools
{
    public enum ScreenshotView
    {
        /// <summary>From where the user looks in the Scene window; the whole scene when there is no such window.</summary>
        Scene,

        /// <summary>What the player sees, with the UI.</summary>
        Game,

        /// <summary>One camera of the scene.</summary>
        Camera,

        /// <summary>One object from the given side.</summary>
        Object
    }

    public sealed class ScreenshotInfo
    {
        public ScreenshotView View { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>The camera of the scene, when the picture is from one.</summary>
        public string? Camera { get; set; }

        public Vector3? CameraPosition { get; set; }

        /// <summary>Euler angles, degrees.</summary>
        public Vector3? CameraRotation { get; set; }

        /// <summary>Why the picture is not quite what was asked for.</summary>
        public string? Note { get; set; }
    }

    /// <summary>Pictures of the scene.</summary>
    public static class ScreenshotTools
    {
        private const int DefaultSize = 1024;
        private const int MinSize = 64;
        private const int MaxSize = 2048;
        private const float DefaultAspect = 4f / 3f;
        private const float DefaultYaw = 45;
        private const float DefaultPitch = 30;

        [BridgeTool(
            "get_scene_screenshot",
            "Takes a picture, to check with your own eyes what a change looks like. Views: Scene - from where the user looks in the Scene window; "
            + "Game - what the player sees, with the UI (in a running game get_game_screenshot does the same and also works as a sequence); Camera - from a camera of the scene; "
            + "Object - an object from the side given by yaw and pitch, with everything before it cut away.",
            Category = "Scene", Access = AccessLevel.ReadOnly)]
        public static ToolResult GetSceneScreenshot(
            ToolContext context,
            [ToolParam("What to show.")] ScreenshotView view = ScreenshotView.Scene,
            [ToolParam("Id or scene path. For Object: the object, required. For Camera: the camera, by default the main one.")]
            string? target = null,
            [ToolParam("For Object: the direction of the look around the vertical axis in degrees. 0 looks along +Z, 90 along +X.")]
            float yaw = DefaultYaw,
            [ToolParam("For Object: how steeply to look down, from -90 (from below) to 90 (from above).")]
            float pitch = DefaultPitch,
            [ToolParam("The longer side of the picture in pixels, from 64 to 2048.")] int maxSize = DefaultSize)
        {
            CheckSize(maxSize);

            // Also refuses NaN.
            if (!(pitch >= -90 && pitch <= 90) || float.IsNaN(yaw) || float.IsInfinity(yaw))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'pitch' must be from -90 to 90, and 'yaw' a number of degrees.");
            }

            if (target != null && view != ScreenshotView.Object && view != ScreenshotView.Camera)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'target' means nothing for the view {view}.",
                    "Use view Object to see one object, or Camera for one camera.");
            }

            RequireGraphics();

            return view switch
            {
                ScreenshotView.Object => OfObject(context, target, yaw, pitch, maxSize),
                ScreenshotView.Camera => OfCamera(view, FindCamera(context, target), maxSize, null),
                ScreenshotView.Game => OfGame(context, maxSize),
                _ => OfScene(maxSize)
            };
        }

        /// <exception cref="ToolException">The size is out of range.</exception>
        internal static void CheckSize(int maxSize)
        {
            if (maxSize < MinSize || maxSize > MaxSize)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'maxSize' must be from {MinSize} to {MaxSize}, got {maxSize}.");
            }
        }

        /// <exception cref="ToolException">The editor cannot draw.</exception>
        internal static void RequireGraphics()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "The editor was started without graphics (-nographics) and cannot draw.");
            }
        }

        private static ToolResult OfObject(ToolContext context, string? target, float yaw, float pitch, int maxSize)
        {
            if (string.IsNullOrEmpty(target))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The view Object needs 'target'.", "Give the id or the path of an object.");
            }

            var go = context.Objects.Resolve<GameObject>(target!);
            SceneAccess.RequireSceneObject(go, target!);
            var visible = go.activeInHierarchy ? SceneRenderer.BoundsOf(go) : null;
            var bounds = visible ?? SceneRenderer.BoundsOf(true, go);
            var note = bounds == null ? "The object has nothing to draw. The picture shows the place where it is."
                : !go.activeInHierarchy ? "The object is not active and therefore not in the picture."
                : visible == null ? "The parts of the object that could be drawn are not active and therefore not in the picture."
                : null;
            return FromOutside(
                ScreenshotView.Object, bounds ?? new Bounds(go.transform.position, Vector3.one * 2), yaw, pitch, bounds != null, maxSize, note);
        }

        private static ToolResult OfScene(int maxSize)
        {
            var window = SceneView.lastActiveSceneView;
            if (window != null && window.camera != null)
            {
                return SceneRenderer.WithCamera(camera =>
                {
                    camera.CopyFrom(window.camera);
                    // As a game camera: otherwise the aids of the window, such as its own light, would be mixed in.
                    camera.cameraType = CameraType.Game;
                    camera.targetTexture = null;
                    var size = SceneRenderer.Size(window.position.width / Mathf.Max(1, window.position.height), maxSize);
                    SceneRenderer.LookAs(camera, window, size.x / (float)size.y);
                    return Take(ScreenshotView.Scene, camera, size, null, null);
                });
            }

            var bounds = SceneRenderer.BoundsOf(SceneAccess.AllRoots().Select(t => t.gameObject).ToArray());
            return FromOutside(
                ScreenshotView.Scene, bounds ?? new Bounds(Vector3.zero, Vector3.one * 10), DefaultYaw, DefaultPitch, false, maxSize,
                bounds != null
                    ? "There is no Scene window, so the picture shows the whole scene."
                    : "There is no Scene window, and the scene has nothing to draw. The picture shows its origin.");
        }

        private static ToolResult OfGame(ToolContext context, int maxSize)
        {
            var png = SceneRenderer.RenderGameView(maxSize, out var size);
            return png != null
                ? ToolResult.Image(png, new ScreenshotInfo { View = ScreenshotView.Game, Width = size.x, Height = size.y })
                : OfCamera(
                    ScreenshotView.Game, FindCamera(context, null), maxSize,
                    "The Game window is not available, so the picture is from the main camera, without the UI drawn over the screen.");
        }

        private static ToolResult OfCamera(ScreenshotView view, Camera camera, int maxSize, string? note)
        {
            return Take(view, camera, SceneRenderer.Size(camera.aspect, maxSize), camera.name, note);
        }

        private static ToolResult FromOutside(
            ScreenshotView view, Bounds bounds, float yaw, float pitch, bool hideFront, int maxSize, string? note)
        {
            return SceneRenderer.WithCamera(camera =>
            {
                SceneRenderer.Frame(camera, bounds, yaw, pitch, DefaultAspect, hideFront);
                return Take(view, camera, SceneRenderer.Size(DefaultAspect, maxSize), null, note);
            });
        }

        private static ToolResult Take(ScreenshotView view, Camera camera, Vector2Int size, string? name, string? note)
        {
            var png = SceneRenderer.Render(camera, size.x, size.y);
            return ToolResult.Image(png, new ScreenshotInfo
            {
                View = view,
                Width = size.x,
                Height = size.y,
                Camera = name,
                CameraPosition = camera.transform.position,
                CameraRotation = camera.transform.eulerAngles,
                Note = note
            });
        }

        internal static Camera FindCamera(ToolContext context, string? target)
        {
            if (target != null)
            {
                var go = context.Objects.Resolve<GameObject>(target);
                SceneAccess.RequireSceneObject(go, target);
                return go.TryGetComponent<Camera>(out var found)
                    ? found
                    : throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' has no camera.", CameraHint(context));
            }

            var camera = Camera.main != null ? Camera.main : Camera.allCameras.OrderByDescending(c => c.depth).FirstOrDefault();
            return camera != null
                ? camera
                : throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    "The open scenes have no active camera.",
                    "Use view Scene or Object, or create an object with the component Camera.");
        }

        private static string CameraHint(ToolContext context)
        {
            var names = Camera.allCameras.Select(c => ScenePaths.Of(c.transform) ?? context.Objects.GetId(c.gameObject)).ToList();
            return names.Count > 0 ? $"Active cameras: {string.Join(", ", names)}." : "The open scenes have no active camera.";
        }
    }
}
