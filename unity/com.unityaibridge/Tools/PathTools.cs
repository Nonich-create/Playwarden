#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Tools
{
    public sealed class PathPiece
    {
        public string Id { get; set; } = "";

        /// <summary>Null when no path leads to the object, because it or a parent has '/' in the name.</summary>
        public string? Path { get; set; }

        public Vector3 Position { get; set; }
    }

    public sealed class PlaceAlongPathResult
    {
        /// <summary>The first objects, in the order along the path.</summary>
        public List<PathPiece> Created { get; set; } = new List<PathPiece>();

        public int Count { get; set; }

        /// <summary>Length of the path in meters, with the way back to the first point when it is closed.</summary>
        public float Length { get; set; }

        /// <summary>Meters between neighbours along the path; on a closed path the asked spacing rounded so that the objects are spread evenly.</summary>
        public float Spacing { get; set; }

        /// <summary>The object that holds the new ones: the given parent, or an empty object made for them.</summary>
        public ObjectRef Parent { get; set; } = new ObjectRef();
    }

    /// <summary>Objects placed in a row along a path given by points: fences, kerbs, lamps, markers of a track.</summary>
    public static class PathTools
    {
        public const int MaxPoints = 1000;
        public const int MaxLimit = 1000;
        public const float MinSpacing = 0.1f;
        public const float MaxSpacing = 1000f;

        private const string Category = "Scene";
        private const int Listed = 50;

        [BridgeTool(
            "place_along_path",
            "Places copies of a prefab, or primitives, along a path through points in world space: one every 'spacing' meters, each turned with its Z axis along the path. "
            + "The path is a broken line through the points, or a smooth curve with 'smooth'; a closed path spreads the objects evenly, without a double at the seam. "
            + "'side' moves them to the right of the path and 'up' upwards. They go below 'parent', or below a new empty object. "
            + "Everything is checked before the first object is made, and the whole call is one undo step.",
            Category = Category, Modes = ToolModes.Edit, SupportsDryRun = true)]
        public static PlaceAlongPathResult PlaceAlongPath(
            ToolContext context,
            [ToolParam("Points of the path in world space: at least 2, and 3 for a closed path; up to 1000. A point closer than 1 mm to the one before is dropped.")] Vector3[] points,
            [ToolParam("Meters between the objects along the path, from 0.1 to 1000. On a closed path it is rounded so that the objects are spread evenly.")] float spacing,
            [ToolParam("True: the path goes on from the last point back to the first. A last point equal to the first is dropped.")] bool closed = false,
            [ToolParam("True: a smooth curve through the points (Catmull-Rom); false: straight parts between them.")] bool smooth = false,
            [ToolParam("Asset path of the prefab or model to place; its instances stay connected to it. Give this or 'primitive'.")] string? prefab = null,
            [ToolParam("Primitive to place: Cube, Cylinder, Sphere, Capsule, Plane or Quad. Give this or 'prefab'.")] PrimitiveType? primitive = null,
            [ToolParam("Scale of each primitive; a Cube of scale 1 is 1 m wide. Only with 'primitive'. Default: 1, 1, 1.")] Vector3? size = null,
            [ToolParam("Id or path of the object to put them below; inside of a prefab file: Assets/Track.prefab#/Track. Default: a new empty object at the root of the active scene.")]
            string? parent = null,
            [ToolParam("Name of the objects; each gets its number along the path: Piece 1, Piece 2.")] string name = "Piece",
            [ToolParam("Meters to the right of the path, in the plane XZ; negative goes to the left.")] float side = 0,
            [ToolParam("Meters upwards, along the world Y axis.")] float up = 0,
            [ToolParam("True: the Z axis of each object follows the path; at a corner of a broken line it follows the part that begins there. False: the rotation of the prefab.")]
            bool align = true,
            [ToolParam("The most objects to place, up to 1000. A path that needs more is refused.")] int limit = 500)
        {
            // Everything that can be wrong is found before anything is created.
            var curve = Curve(points, closed, smooth);
            if (!(spacing >= MinSpacing && spacing <= MaxSpacing))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, Text($"'spacing' is {spacing}, and it must be from {MinSpacing} to {MaxSpacing} m."), "Give the meters between two objects.");
            }

            if (limit < 1 || limit > MaxLimit)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'limit' is {limit}, and it must be from 1 to {MaxLimit}.", "Split a longer row into several calls.");
            }

            if ((prefab == null) == (primitive == null))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "Give exactly one of 'prefab' and 'primitive'.", "Find a prefab with find_assets, or place a primitive such as Cube.");
            }

            if (size != null && primitive == null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'size' is only for primitives; a prefab keeps its own scale.", "Leave out 'size', or scale the prefab itself.");
            }

            if (string.IsNullOrWhiteSpace(name) || name.Contains("/"))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{name}' cannot be the name of the objects.", "Give a name without '/'.");
            }

            if (!(Within(side) && Within(up)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, Text($"'side' and 'up' must be within {PathCurve.MaxCoordinate:0} m, but they are {side} and {up}."));
            }

            if (size is { } scale && !(Positive(scale.x) && Positive(scale.y) && Positive(scale.z)))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, Text($"'size' is {scale}, and each of its parts must be more than 0."), "Give a scale such as {\"x\": 1, \"y\": 1, \"z\": 1}.");
            }

            var asset = prefab != null ? PrefabTools.PrefabOf(context, prefab) : null;
            var count = Count(curve, spacing, out var step);
            if (count > limit)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    Text($"The path is {curve.Length:0.##} m long and needs {count} objects with a spacing of {spacing} m, more than 'limit' {limit}."),
                    count <= MaxLimit ? $"Raise 'limit' to {count}, or make 'spacing' larger." : "Make 'spacing' larger, or split the path into several calls.");
            }

            // Last: a parent in a prefab file is opened for the change.
            var parentObject = parent != null ? SceneAccess.Editable(context, context.Objects.Resolve<GameObject>(parent), parent) : null;

            var frames = curve.Frames(Distances(curve, count, step));
            var baseRotation = asset != null ? asset.transform.localRotation : Quaternion.identity;
            var holder = parentObject ?? MakeHolder(name);
            var result = new PlaceAlongPathResult { Length = curve.Length, Spacing = step, Count = frames.Count, Parent = new ObjectRef { Id = context.Objects.GetId(holder), Name = holder.name } };
            for (var i = 0; i < frames.Count; i++)
            {
                var go = asset != null ? Instance(asset, holder, prefab!) : Primitive(primitive!.Value, holder);
                go.name = name + " " + (i + 1);
                var frame = frames[i];
                var position = frame.Position + frame.Right * side + Vector3.up * up;
                go.transform.SetPositionAndRotation(position, align ? frame.Rotation * baseRotation : baseRotation);
                if (size != null)
                {
                    go.transform.localScale = size.Value;
                }

                if (i < Listed)
                {
                    result.Created.Add(new PathPiece { Id = context.Objects.GetId(go), Path = ScenePaths.Of(go.transform), Position = position });
                }
            }

            SceneAccess.MarkDirty(holder);
            ToolLog.Trace(Text(
                $"place_along_path {context.RequestId}: {frames.Count} x {(asset != null ? AssetDatabase.GetAssetPath(asset) : primitive.ToString())} below '{ToolLog.Short(holder.name)}', path {curve.Length:0.###} m through {points.Length} points{(closed ? ", closed" : "")}{(smooth ? ", smooth" : "")}, step {step:0.###} m{(context.IsDryRun ? ", dry run" : "")}."));
            return result;
        }

        private static PathCurve Curve(Vector3[] points, bool closed, bool smooth)
        {
            return PathCurve.Build(PathCurve.Checked(points, closed, MaxPoints, "path"), closed, smooth);
        }

        private static string Text(FormattableString text)
        {
            return FormattableString.Invariant(text);
        }

        private static bool Within(float value)
        {
            return !float.IsNaN(value) && Math.Abs(value) <= PathCurve.MaxCoordinate;
        }

        private static bool Positive(float value)
        {
            return value > 0 && !float.IsInfinity(value);
        }

        /// <summary>How many objects the path needs: from the start every 'spacing' meters up to the end; on a closed path evenly, the end being the start again.</summary>
        internal static long Count(PathCurve curve, float spacing, out float step)
        {
            var length = (double)curve.Length;
            if (curve.Closed)
            {
                var count = Math.Max(1, (long)Math.Round(length / spacing, MidpointRounding.AwayFromZero));
                step = (float)(length / count);
                return count;
            }

            step = spacing;
            // A little more than the end still counts as the end, whatever the rounding.
            return (long)Math.Floor(length / spacing + 1e-4) + 1;
        }

        internal static List<float> Distances(PathCurve curve, long count, float step)
        {
            var distances = new List<float>();
            for (var i = 0L; i < count; i++)
            {
                distances.Add(Math.Min((float)(i * (double)step), curve.Length));
            }

            return distances;
        }

        private static GameObject MakeHolder(string name)
        {
            var holder = new GameObject(name + " Path");
            Undo.RegisterCreatedObjectUndo(holder, "Create " + holder.name);
            return holder;
        }

        private static GameObject Instance(GameObject asset, GameObject holder, string reference)
        {
            GameObject? instance = null;
            var reason = ComponentAccess.ReasonOf(() => instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, holder.transform));
            if (instance == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not make an instance of '{reference}'{reason}");
            }

            Undo.RegisterCreatedObjectUndo(instance, "Place " + instance.name);
            return instance;
        }

        private static GameObject Primitive(PrimitiveType type, GameObject holder)
        {
            var go = GameObject.CreatePrimitive(type);
            if (SceneAccess.IsInPrefab(holder))
            {
                // Before Undo learns of it: the open scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, holder.scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create " + go.name);
            go.transform.SetParent(holder.transform, false);
            return go;
        }
    }
}
