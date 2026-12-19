#nullable enable

using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>Where things are on the screen of the game, in pixels of the Game window from the bottom left.</summary>
    internal static class ScreenPoints
    {
        /// <summary>The size of the screen of the game. Screen.width would give the window that is being drawn, which may be another one.</summary>
        public static Vector2 Size => Handles.GetMainGameViewSize();

        /// <exception cref="ToolException">The point, or the middle of the object, is not on the screen; or there is no such object.</exception>
        public static Vector2 Locate(ToolContext context, InputPoint point)
        {
            if (point.Target == null)
            {
                var given = new Vector2(point.X!.Value, point.Y!.Value);
                return IsOnScreen(given)
                    ? given
                    : throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The point {Describe(given)} is not on the screen of the game, which is {DescribeSize()}.",
                        "x goes from the left and y from the bottom. Take the size from here, not from a screenshot: that one may be smaller.");
            }

            var found = context.Objects.Resolve<Object>(point.Target);
            var go = found is Component component ? component.gameObject : found as GameObject;
            if (go == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{point.Target}' is a {found.GetType().Name}, not an object of the scene.");
            }

            SceneAccess.RequireSceneObject(go, point.Target);
            if (!go.activeInHierarchy)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{point.Target}' is not active: the player does not see it.",
                    "Do first what makes it appear in the game, or wait for it with wait_until.");
            }

            return Locate(go, point.Target);
        }

        /// <param name="go">An active object of a scene.</param>
        /// <param name="name">What to call it in messages.</param>
        /// <exception cref="ToolException">Its middle is not on the screen.</exception>
        public static Vector2 Locate(GameObject go, string name)
        {
            if (go.transform is RectTransform rect && go.GetComponentInParent<Canvas>() is { } canvas)
            {
                var root = canvas.rootCanvas;
                var middle = rect.TransformPoint(rect.rect.center);
                // Without a camera Unity draws a Screen Space - Camera canvas as an overlay.
                var overlay = root.renderMode == RenderMode.ScreenSpaceOverlay
                              || (root.renderMode == RenderMode.ScreenSpaceCamera && root.worldCamera == null);
                return overlay ? OnScreen(middle, name) : Through(root.worldCamera, go, middle, name);
            }

            return Through(null, go, SceneRenderer.BoundsOf(go)?.center ?? go.transform.position, name);
        }

        /// <summary>The box that a UI element covers on the screen, in pixels from the bottom left. Not cut to the screen.</summary>
        public static Rect RectOf(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            var root = rect.GetComponentInParent<Canvas>()?.rootCanvas;
            var overlay = root == null || root.renderMode == RenderMode.ScreenSpaceOverlay
                          || (root.renderMode == RenderMode.ScreenSpaceCamera && root.worldCamera == null);
            var camera = overlay ? null : root!.worldCamera != null ? root.worldCamera : Camera.main;
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            foreach (var corner in corners)
            {
                Vector2 point = camera != null ? camera.WorldToScreenPoint(corner) : corner;
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
            }

            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        public static bool IsOnScreen(Vector2 point)
        {
            var size = Size;
            return point.x >= 0 && point.y >= 0 && point.x < size.x && point.y < size.y;
        }

        private static string Describe(Vector2 point)
        {
            return $"({Mathf.RoundToInt(point.x)}, {Mathf.RoundToInt(point.y)})";
        }

        private static string DescribeSize()
        {
            var size = Size;
            return $"{Mathf.RoundToInt(size.x)}x{Mathf.RoundToInt(size.y)} pixels";
        }

        private static Vector2 OnScreen(Vector2 point, string name)
        {
            return IsOnScreen(point)
                ? point
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The middle of '{name}' is not on the screen: it is at {Describe(point)}, and the screen is {DescribeSize()}.",
                    "Scroll or move the game so that the object is seen, or give x and y of a part that is.");
        }

        private static Vector2 Through(Camera? camera, GameObject go, Vector3 position, string name)
        {
            var cameras = camera != null ? new List<Camera> { camera } : CamerasThatDraw(go);
            if (cameras.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"No active camera draws '{name}' on the screen.", "Give x and y instead.");
            }

            foreach (var candidate in cameras)
            {
                var point = candidate.WorldToScreenPoint(position);
                if (point.z > 0 && IsOnScreen(point) && candidate.pixelRect.Contains(point))
                {
                    return point;
                }
            }

            var seen = cameras[0].WorldToScreenPoint(position);
            return seen.z > 0 && !IsOnScreen(seen)
                ? OnScreen(seen, name)
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{name}' is not in view of the camera '{cameras[0].name}'.",
                    "Move the camera in the game so that the object is seen.");
        }

        private static List<Camera> CamerasThatDraw(GameObject go)
        {
            return Camera.allCameras
                .Where(c => c.targetTexture == null && (c.cullingMask & (1 << go.layer)) != 0)
                .OrderByDescending(c => c == Camera.main)
                .ThenByDescending(c => c.depth)
                .ToList();
        }
    }
}
