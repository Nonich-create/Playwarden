#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public enum CameraProjectionKind
    {
        Perspective,
        Orthographic
    }

    public sealed class ClippingSpec
    {
        [ToolParam("The nearest distance that is drawn, above 0.")]
        public float? Near { get; set; }

        [ToolParam("The farthest distance that is drawn, above 'near'.")]
        public float? Far { get; set; }
    }

    public sealed class CameraResult
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        public bool Created { get; set; }

        public string Projection { get; set; } = "";

        public float FieldOfView { get; set; }

        public float OrthographicSize { get; set; }

        public float Near { get; set; }

        public float Far { get; set; }

        public Vector3 Position { get; set; }

        public Vector3 Rotation { get; set; }

        /// <summary>The colour behind everything, or Skybox.</summary>
        public string Background { get; set; } = "";

        /// <summary>The names of the layers that the camera draws.</summary>
        public List<string> CullingMask { get; set; } = new List<string>();

        public float Aspect { get; set; }

        /// <summary>With 'frame': whether everything that was asked for is in the picture now; checked against the camera as it is.</summary>
        public bool? Framed { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Cameras.</summary>
    public static class CameraTools
    {
        private const string Category = "Rendering";
        private const float Margin = 1.1f;
        private const float Default2DSize = 5;

        [BridgeTool(
            "set_camera",
            "Changes a camera, or makes a new one when 'target' is left out: projection, field of view or size, clipping, background and the layers that it draws; "
            + "it can look at an object or move so that objects fill the picture ('frame'). Gives what the camera is now. What is left out stays as it is. "
            + "With the 2D renderer a new camera is orthographic. get_scene_screenshot or get_game_screenshot shows the result.",
            Category = Category, SupportsDryRun = true)]
        public static CameraResult SetCamera(
            ToolContext context,
            [ToolParam("Id or scene path of the object with the camera, or of the camera. An object without one gets one. Default: a new object is made.")] string? target = null,
            [ToolParam("The name of a new object. Default: Camera.")] string? name = null,
            [ToolParam("Perspective or Orthographic. Default for a new camera: Orthographic with the 2D renderer, otherwise Perspective.")] CameraProjectionKind? projection = null,
            [ToolParam("The vertical field of view of a perspective camera, degrees from 1 to 179.")] float? fov = null,
            [ToolParam("Half of the height of the picture of an orthographic camera, in units, above 0.")] float? orthographicSize = null,
            [ToolParam("The nearest and the farthest distance that are drawn.")] ClippingSpec? clipping = null,
            [ToolParam("The colour behind everything, \"#101820\" or {r, g, b, a} from 0 to 1; \"skybox\" draws the skybox of the scene.")] JToken? background = null,
            [ToolParam("The names of the layers that the camera draws, such as [\"Default\", \"UI\"]; [\"Everything\"] draws all of them, [] none.")] string[]? cullingMask = null,
            [ToolParam("World position. Default for a new camera: 0, 1, -10 (3D) or 0, 0, -10 (2D).")] Vector3? position = null,
            [ToolParam("World rotation in Euler angles.")] Vector3? rotation = null,
            [ToolParam("Id or scene path of an object to look at; the camera turns, it does not move.")] string? lookAt = null,
            [ToolParam("Ids or scene paths of objects, with everything below them, that must be in the picture. The camera moves along its view direction (a new 3D camera looks from above and behind), "
                + "keeps its angle and is made wide enough to take all of them.")] string[]? frame = null)
        {
            var pipeline = PipelineInfo.Current();
            Require(fov == null || (fov >= 1 && fov <= 179), "'fov' must be from 1 to 179.");
            Require(orthographicSize == null || (orthographicSize > 0 && !float.IsInfinity(orthographicSize.Value)), "'orthographicSize' must be above 0.");
            Require(clipping?.Near == null || clipping.Near > 0, "'clipping.near' must be above 0.");
            Require(clipping?.Far == null || clipping.Far > 0, "'clipping.far' must be above 0.");
            Color? solid = null;
            var skybox = background is { Type: JTokenType.String } && string.Equals((string)background!, "skybox", StringComparison.OrdinalIgnoreCase);
            if (background != null && background.Type != JTokenType.Null && !skybox)
            {
                solid = ViewTarget.Color("background", background);
            }

            var mask = cullingMask != null ? MaskOf(cullingMask) : (int?)null;
            Require(frame == null || frame.Length > 0, "'frame' is empty.");
            var lookAtBounds = lookAt != null ? BoundsOf(context, new[] { lookAt }, "lookAt") : (Bounds?)null;
            var frameBounds = frame != null ? BoundsOf(context, frame, "frame") : (Bounds?)null;
            var go = ViewTarget.Existing(context, target);
            var existing = go != null && go.TryGetComponent<Camera>(out var found) ? found : null;

            var created = go == null;
            var is2D = pipeline.Is2D;
            var finalOrthographic = projection != null ? projection == CameraProjectionKind.Orthographic : existing != null ? existing.orthographic : is2D;
            Require(fov == null || !finalOrthographic, "'fov' is for a perspective camera; this one is orthographic.");
            Require(orthographicSize == null || finalOrthographic, "'orthographicSize' is for an orthographic camera; this one is perspective.");
            // Not "?.": Unity gives a placeholder for a missing component, which is not null for C#.
            var near = clipping?.Near ?? (existing != null ? existing.nearClipPlane : 0.3f);
            var far = clipping?.Far ?? (existing != null ? existing.farClipPlane : 1000f);
            Require(far > near, $"'clipping.far' ({far}) must be above 'clipping.near' ({near}).");

            var warnings = new List<string>();
            if (created)
            {
                var defaultPosition = is2D ? new Vector3(0, 0, -10) : new Vector3(0, 1, -10);
                go = ViewTarget.Create(name ?? "Camera", position ?? defaultPosition, rotation);
            }
            else
            {
                if (name != null)
                {
                    Undo.RecordObject(go!, "Rename");
                    go!.name = name;
                }

                Undo.RecordObject(go!.transform, "Move camera");
                if (position != null)
                {
                    go.transform.position = position.Value;
                }

                if (rotation != null)
                {
                    go.transform.eulerAngles = rotation.Value;
                }
            }

            Camera camera;
            if (existing != null)
            {
                camera = existing;
                Undo.RecordObject(camera, "Set camera");
            }
            else
            {
                camera = (Camera)ComponentAccess.Add(context, go!, typeof(Camera));
                if (Camera.main == null || Camera.main == camera)
                {
                    Undo.RecordObject(go!, "Tag camera");
                    go!.tag = "MainCamera";
                }

                if (created && is2D && solid == null && !skybox)
                {
                    // As the menu of Unity makes a camera for a 2D project.
                    camera.clearFlags = CameraClearFlags.SolidColor;
                    camera.backgroundColor = new Color(0.19f, 0.30f, 0.47f, 0);
                }
            }

            camera.orthographic = finalOrthographic;
            if (created && finalOrthographic && orthographicSize == null)
            {
                camera.orthographicSize = Default2DSize;
            }

            if (fov != null)
            {
                camera.fieldOfView = fov.Value;
            }

            if (orthographicSize != null)
            {
                camera.orthographicSize = orthographicSize.Value;
            }

            camera.nearClipPlane = near;
            camera.farClipPlane = far;
            if (solid != null)
            {
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = solid.Value;
            }
            else if (skybox)
            {
                camera.clearFlags = CameraClearFlags.Skybox;
            }

            if (mask != null)
            {
                camera.cullingMask = mask.Value;
            }

            if (lookAtBounds != null)
            {
                Aim(camera.transform, lookAtBounds.Value.center);
            }

            bool? framed = null;
            if (frameBounds != null)
            {
                if (created && rotation == null && lookAt == null)
                {
                    // A new 3D camera looks at the objects from above and behind; a 2D one straight at them.
                    camera.transform.rotation = finalOrthographic ? Quaternion.identity : Quaternion.Euler(20, 0, 0);
                }

                framed = Frame(camera, frameBounds.Value, warnings);
            }

            if (created && !finalOrthographic && is2D)
            {
                warnings.Add("The 2D renderer draws sprites best with an orthographic camera.");
            }

            ToolLog.Trace($"set_camera: {(created ? "new " : "")}camera '{go!.name}', {(camera.orthographic ? "orthographic" : "perspective")}, in the {pipeline.Label}"
                + (frame != null ? $", framed {frame.Length} objects: {framed}" : "") + ".");
            SceneAccess.MarkDirty(go);
            return new CameraResult
            {
                Object = new ObjectRef { Id = context.Objects.GetId(go), Name = go.name },
                Path = ScenePaths.Of(go.transform),
                Created = created,
                Projection = camera.orthographic ? "Orthographic" : "Perspective",
                FieldOfView = camera.fieldOfView,
                OrthographicSize = camera.orthographicSize,
                Near = camera.nearClipPlane,
                Far = camera.farClipPlane,
                Position = go.transform.position,
                Rotation = go.transform.eulerAngles,
                Background = camera.clearFlags == CameraClearFlags.Skybox ? "Skybox" : camera.clearFlags == CameraClearFlags.SolidColor ? ViewTarget.ColorText(camera.backgroundColor) : camera.clearFlags.ToString(),
                CullingMask = LayersOf(camera.cullingMask),
                Aspect = camera.aspect,
                Framed = framed,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.", hint);
        }

        private static void Require(bool ok, string message)
        {
            if (!ok)
            {
                throw Invalid(message);
            }
        }

        private static void Aim(Transform camera, Vector3 point)
        {
            var direction = point - camera.position;
            // Looking at where it stands has no direction.
            if (direction.sqrMagnitude > 1e-8f)
            {
                camera.rotation = Quaternion.LookRotation(direction);
            }
        }

        internal static int MaskOf(string[] names)
        {
            var mask = 0;
            foreach (var name in names)
            {
                if (string.Equals(name, "Everything", StringComparison.OrdinalIgnoreCase))
                {
                    mask = ~0;
                    continue;
                }

                mask |= 1 << NamedValues.Layer(name);
            }

            return mask;
        }

        private static List<string> LayersOf(int mask)
        {
            if (mask == ~0)
            {
                return new List<string> { "Everything" };
            }

            return Enumerable.Range(0, 32).Where(i => (mask & (1 << i)) != 0).Select(i => NamedValues.LayerName(i)).ToList();
        }

        /// <summary>The box around the drawn parts of the objects and everything below them; an object that draws nothing counts as a point.</summary>
        private static Bounds BoundsOf(ToolContext context, string[] references, string parameter)
        {
            Bounds? total = null;
            foreach (var reference in references)
            {
                var found = context.Objects.Resolve<Object>(reference);
                var go = found as GameObject ?? (found as Component)?.gameObject
                    ?? throw Invalid($"'{reference}' in '{parameter}' is a {found.GetType().Name}, not an object of a scene.");
                var parts = go.GetComponentsInChildren<Renderer>().Where(r => r.enabled).Select(r => r.bounds).ToList();
                if (parts.Count == 0)
                {
                    parts = go.GetComponentsInChildren<Collider>().Select(c => c.bounds).Concat(go.GetComponentsInChildren<Collider2D>().Select(c => c.bounds)).ToList();
                }

                if (parts.Count == 0)
                {
                    parts.Add(new Bounds(go.transform.position, Vector3.zero));
                }

                foreach (var part in parts)
                {
                    if (total == null)
                    {
                        total = part;
                    }
                    else
                    {
                        var box = total.Value;
                        box.Encapsulate(part);
                        total = box;
                    }
                }
            }

            return total!.Value;
        }

        /// <summary>Moves the camera back along its view direction until the box is inside the picture.</summary>
        private static bool Frame(Camera camera, Bounds bounds, List<string> warnings)
        {
            var transform = camera.transform;
            var forward = transform.forward;
            var radius = Mathf.Max(bounds.extents.magnitude, 0.05f) * Margin;
            float distance;
            if (camera.orthographic)
            {
                // Seen from the camera: how far the box reaches to the sides and up.
                var inverse = Quaternion.Inverse(transform.rotation);
                var corners = Corners(bounds).Select(c => inverse * (c - bounds.center)).ToList();
                var halfHeight = corners.Max(c => Mathf.Abs(c.y));
                var halfWidth = corners.Max(c => Mathf.Abs(c.x));
                camera.orthographicSize = Mathf.Max(halfHeight, halfWidth / Mathf.Max(camera.aspect, 0.01f), 0.01f) * Margin;
                distance = radius + camera.nearClipPlane;
            }
            else
            {
                var vertical = camera.fieldOfView * Mathf.Deg2Rad / 2;
                var horizontal = Mathf.Atan(Mathf.Tan(vertical) * camera.aspect);
                // A sphere around the box is inside a pyramid of sight when it is inside the narrower of its two angles.
                distance = Mathf.Max(radius / Mathf.Sin(Mathf.Min(vertical, horizontal)), radius + camera.nearClipPlane * 2);
            }

            transform.position = bounds.center - forward * distance;
            if (camera.farClipPlane < distance + radius)
            {
                camera.farClipPlane = distance + radius * 2;
                warnings.Add($"The far clipping plane was too near for the objects; it is {camera.farClipPlane:0.#} now.");
            }

            return Corners(bounds).All(c =>
            {
                var view = camera.WorldToViewportPoint(c);
                return view.z > camera.nearClipPlane && view.x >= -0.001f && view.x <= 1.001f && view.y >= -0.001f && view.y <= 1.001f;
            });
        }

        private static IEnumerable<Vector3> Corners(Bounds bounds)
        {
            for (var i = 0; i < 8; i++)
            {
                yield return bounds.center + Vector3.Scale(bounds.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            }
        }
    }
}
