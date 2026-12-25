#nullable enable

using System;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public enum MeshShape
    {
        Wedge,
        Ribbon,
        Cylinder
    }

    public sealed class MeshBounds
    {
        public Vector3 Center { get; set; }

        public Vector3 Size { get; set; }

        public Vector3 Min { get; set; }

        public Vector3 Max { get; set; }
    }

    public sealed class MeshObject
    {
        public string Id { get; set; } = "";

        /// <summary>Null when no path leads to the object, because it or a parent has '/' in the name.</summary>
        public string? Path { get; set; }

        public string? Material { get; set; }
    }

    public sealed class CreatedMesh
    {
        public string Asset { get; set; } = "";

        public int Vertices { get; set; }

        public int Triangles { get; set; }

        /// <summary>In the space of the mesh itself.</summary>
        public MeshBounds Bounds { get; set; } = new MeshBounds();

        /// <summary>The object that shows the mesh and collides with it, when one was asked for.</summary>
        public MeshObject? Object { get; set; }
    }

    /// <summary>Simple meshes for levels, made from their sizes and kept as assets: ramps, roads, pillars.</summary>
    public static class MeshTools
    {
        public const int MaxPoints = 1000;
        public const int MinSegments = 3;
        public const int MaxSegments = 256;
        public const float MaxSize = 10000;

        private const string Category = "Asset";
        private const string Extension = ".asset";
        private const int DefaultSegments = 16;

        [BridgeTool(
            "create_mesh",
            "Creates a simple mesh and saves it as an asset (.asset): 'wedge' is a ramp, 'ribbon' a flat strip along points such as a road, 'cylinder' a pillar or a wheel. "
            + "Normals face outwards (those of a ribbon straight up), texture coordinates are in meters divided by 'uvMeters'. With 'createObject' it also puts an object "
            + "with MeshFilter, MeshRenderer (default material of the Render Pipeline) and MeshCollider into the scene, which needs SceneWrite too. "
            + "undo_operation removes the file and the object.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static CreatedMesh CreateMesh(
            ToolContext context,
            [ToolParam("The new file, such as Assets/Meshes/Ramp.asset; the folder must exist.")] string path,
            [ToolParam("Wedge: x is the width, centred; it rises along z from height 0 at z = 0 to y at z = size.z. Ribbon: a strip through 'points', its face upwards. "
                       + "Cylinder: stands on its bottom at the origin, along Y.")] MeshShape shape,
            [ToolParam("Meters. Wedge: x width, y height, z length. Cylinder: x diameter, y height; z is not used. Not for a ribbon. Default: 1, 1, 1.")] Vector3? size = null,
            [ToolParam("Ribbon only: points in the space of the mesh, at least 2 and up to 1000; it keeps their heights and is level across. A point closer than 1 mm to the one before is dropped.")]
            Vector3[]? points = null,
            [ToolParam("Ribbon only, and needed for it: meters across the strip.")] float? width = null,
            [ToolParam("Cylinder: faces around it, from 3 to 256; default 16. Ribbon: strips along it, from 1 to 256; default 1.")] int? segments = null,
            [ToolParam("Ribbon only: the strip goes on from the last point back to the first. A last point equal to the first is dropped.")] bool closed = false,
            [ToolParam("Meters of one repeat of a texture.")] float uvMeters = 1,
            [ToolParam("True: also an object in the scene that shows the mesh and collides with it.")] bool createObject = false,
            [ToolParam("With 'createObject': the name of the object. Default: the name of the file.")] string? name = null,
            [ToolParam("With 'createObject': id or path of the parent. Default: a root of the active scene.")] string? parent = null,
            [ToolParam("With 'createObject': the world position of the object. Default: 0, 0, 0.")] Vector3? position = null)
        {
            // Everything that can be wrong is found before anything is created.
            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"The file of a mesh must have the extension '{Extension}', but the path is '{path}'.", "Give a path such as Assets/Meshes/Ramp.asset.");
            }

            if (!(uvMeters > 0 && uvMeters <= MaxSize))
            {
                throw Invalid(Text($"'uvMeters' is {uvMeters}, and it must be more than 0 and up to {MaxSize}."));
            }

            if (!createObject && (name != null || parent != null || position != null))
            {
                throw Invalid("'name', 'parent' and 'position' are only for the object, and 'createObject' is false.", "Set 'createObject' to true, or leave them out.");
            }

            if (name != null && (string.IsNullOrWhiteSpace(name) || name.Contains("/")))
            {
                throw Invalid($"'{name}' cannot be the name of an object.", "Give a name without '/'.");
            }

            if (position is { } at && !(IsFinite(at.x) && IsFinite(at.y) && IsFinite(at.z)))
            {
                throw Invalid("'position' is not a finite position.");
            }

            var mesh = Build(shape, size, points, width, segments, closed, uvMeters, out var described);
            GameObject? parentObject = null;
            try
            {
                var found = parent != null ? context.Objects.Resolve<GameObject>(parent) : null;
                if (createObject && (found == null || !EditorUtility.IsPersistent(found)))
                {
                    // The object goes into a scene, not into a prefab file.
                    context.Demand(AccessLevel.SceneWrite);
                }

                // Last: a parent in a prefab file is opened for the change.
                parentObject = found != null ? SceneAccess.Editable(context, found, parent!) : null;
                mesh.name = Path.GetFileNameWithoutExtension(target);
                context.Files.RegisterCreated(target);
                AssetDatabase.CreateAsset(mesh, target);
                if (!AssetDatabase.Contains(mesh))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{target}'.", "The reason is in the Unity console.");
                }

                AssetDatabase.SaveAssetIfDirty(mesh);
            }
            finally
            {
                if (!AssetDatabase.Contains(mesh))
                {
                    Object.DestroyImmediate(mesh);
                }
            }

            var bounds = mesh.bounds;
            var result = new CreatedMesh
            {
                Asset = target,
                Vertices = mesh.vertexCount,
                Triangles = (int)(mesh.GetIndexCount(0) / 3),
                Bounds = new MeshBounds { Center = bounds.center, Size = bounds.size, Min = bounds.min, Max = bounds.max },
                Object = createObject ? MakeObject(context, mesh, name ?? mesh.name, parentObject, position ?? Vector3.zero) : null
            };
            ToolLog.Trace(Text(
                $"create_mesh {context.RequestId}: {shape} {described} written to {target}, {result.Vertices} vertices, {result.Triangles} triangles, {mesh.indexFormat}, ")
                + Text($"bounds {bounds.size}{(result.Object != null ? $", object {result.Object.Path ?? result.Object.Id} with material {result.Object.Material ?? "none"}" : "")}."));
            return result;
        }

        private static Mesh Build(MeshShape shape, Vector3? size, Vector3[]? points, float? width, int? segments, bool closed, float uvMeters, out string described)
        {
            if (shape != MeshShape.Ribbon)
            {
                if (points != null || width != null || closed)
                {
                    throw Invalid($"'points', 'width' and 'closed' are only for a ribbon, and the shape is {shape}.", "Give 'size' instead.");
                }

                var extent = size ?? Vector3.one;
                var used = shape == MeshShape.Cylinder ? new[] { extent.x, extent.y } : new[] { extent.x, extent.y, extent.z };
                if (!used.All(v => v > 0 && v <= MaxSize))
                {
                    throw Invalid(Text($"'size' is {extent}, and each of its used parts must be more than 0 and up to {MaxSize} m."));
                }

                if (shape == MeshShape.Wedge)
                {
                    if (segments != null)
                    {
                        throw Invalid("'segments' is not for a wedge.", "Leave it out.");
                    }

                    described = Text($"{extent.x} x {extent.y} x {extent.z} m");
                    return MeshShapes.Wedge(extent, uvMeters);
                }

                var faces = segments ?? DefaultSegments;
                if (faces < MinSegments || faces > MaxSegments)
                {
                    throw Invalid($"'segments' is {faces}, and a cylinder takes from {MinSegments} to {MaxSegments}.");
                }

                described = Text($"diameter {extent.x} m, height {extent.y} m, {faces} faces");
                return MeshShapes.Cylinder(extent, faces, uvMeters);
            }

            if (size != null)
            {
                throw Invalid("'size' is not for a ribbon.", "Give 'points' and 'width'.");
            }

            var clean = PathCurve.Checked(points, closed, MaxPoints, "ribbon");

            if (width == null || !(width > 0 && width <= MaxSize))
            {
                throw Invalid(Text($"A ribbon needs 'width', more than 0 and up to {MaxSize} m; it is {(object?)width ?? "missing"}."), "Give the meters across the strip.");
            }

            var strips = segments ?? 1;
            if (strips < 1 || strips > MaxSegments)
            {
                throw Invalid($"'segments' is {strips}, and a ribbon takes from 1 to {MaxSegments}.");
            }

            described = Text($"through {clean.Count} points{(closed ? ", closed" : "")}, {width} m wide, {strips} strips");
            return MeshShapes.Ribbon(clean, width.Value, closed, strips, uvMeters);
        }

        private static MeshObject MakeObject(ToolContext context, Mesh mesh, string name, GameObject? parent, Vector3 position)
        {
            var go = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
            if (parent != null && SceneAccess.IsInPrefab(parent))
            {
                // Before Undo learns of it: the open scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, parent.scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create " + go.name);
            if (parent != null)
            {
                go.transform.SetParent(parent.transform, false);
            }

            go.transform.position = position;
            go.GetComponent<MeshFilter>().sharedMesh = mesh;
            go.GetComponent<MeshCollider>().sharedMesh = mesh;
            var material = DefaultMaterial();
            go.GetComponent<MeshRenderer>().sharedMaterial = material;
            SceneAccess.MarkDirty(go);
            return new MeshObject { Id = context.Objects.GetId(go), Path = ScenePaths.Of(go.transform), Material = material != null ? material.name : null };
        }

        /// <summary>The material that Unity gives a new primitive in the Render Pipeline that draws now.</summary>
        internal static Material? DefaultMaterial()
        {
            var pipeline = GraphicsSettings.currentRenderPipeline;
            return pipeline != null ? pipeline.defaultMaterial : AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }

        private static string Text(FormattableString text)
        {
            return FormattableString.Invariant(text);
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
