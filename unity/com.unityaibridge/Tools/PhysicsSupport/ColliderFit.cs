#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public enum ColliderShape
    {
        Auto,
        Box,
        Sphere,
        Capsule,
        Mesh,
        ConvexMesh,
        Box2D,
        Circle2D,
        Polygon2D
    }

    /// <summary>
    /// The collider that fits what an object shows: its mesh, its sprite, or everything that is drawn below it. The shape is judged as big as the
    /// object is in the scene, because a ball that is stretched is no ball for the physics. Values are in the space of the object.
    /// </summary>
    internal sealed class ColliderFit
    {
        private const float Tolerance = 0.03f;
        private const float RoundTolerance2D = 0.1f;
        private const float FullShare = 0.95f;
        private const float RoundShare = 0.8f;
        private const float FlatShare = 0.001f;
        private const float Smallest = 1e-6f;
        private const float Thinnest = 0.01f;
        private const int SmallestRound = 12;
        private const int SmallestRound2D = 8;

        // Vertices times triangles.
        private const long ConvexCheckLimit = 4000000;

        private ColliderFit(ColliderShape shape, string reason)
        {
            Shape = shape;
            Reason = reason;
        }

        public ColliderShape Shape { get; }

        /// <summary>What the shape was chosen or measured by.</summary>
        public string Reason { get; }

        public Vector3 Center { get; private set; }

        public Vector3 Size { get; private set; }

        public float Radius { get; private set; }

        public float Height { get; private set; }

        /// <summary>The axis of a capsule: 0 for X, 1 for Y, 2 for Z.</summary>
        public int Axis { get; private set; }

        public Mesh? Mesh { get; private set; }

        public List<Vector2[]>? Paths { get; private set; }

        public static bool Is2D(ColliderShape shape)
        {
            return shape >= ColliderShape.Box2D;
        }

        /// <param name="solid">The collider has to be convex: it is a trigger, or a body moves it.</param>
        /// <exception cref="ToolException">Nothing tells the shape, or the object cannot have it. Nothing was changed.</exception>
        public static ColliderFit Of(GameObject go, ColliderShape asked, bool solid, string reference)
        {
            var scale = go.transform.lossyScale;
            scale = new Vector3(Math.Max(Mathf.Abs(scale.x), Smallest), Math.Max(Mathf.Abs(scale.y), Smallest), Math.Max(Mathf.Abs(scale.z), Smallest));
            if (go.TryGetComponent<SpriteRenderer>(out var sprite) && sprite.sprite != null)
            {
                return OfSprite(sprite, asked, scale, reference);
            }

            if (MeshOf(go, out var points, out var triangles) is { } mesh)
            {
                return OfMesh(mesh, points, triangles, asked, scale, solid, reference);
            }

            return OfChildren(go, asked, scale, reference);
        }

        // ----- sprites -----

        private static ColliderFit OfSprite(SpriteRenderer renderer, ColliderShape asked, Vector3 scale, string reference)
        {
            var sprite = renderer.sprite;
            var simple = renderer.drawMode == SpriteDrawMode.Simple;
            var paths = simple ? PathsOf(renderer) : new List<Vector2[]>();
            var what = $"the sprite '{sprite.name}'";
            var bounds = simple ? Flip(sprite.bounds, renderer) : renderer.localBounds;
            switch (asked)
            {
                case ColliderShape.Auto:
                    if (paths.Count == 0)
                    {
                        return Box(ColliderShape.Box2D, bounds, scale, simple ? $"{what} has no physics shape, so its rectangle is taken" : $"{what} is drawn {renderer.drawMode}, so its rectangle is taken");
                    }

                    if (paths.Count == 1)
                    {
                        var points = paths[0].Select(p => new Vector3(p.x, p.y)).ToArray();
                        var box = BoundsOf(points);
                        var area = Area(paths[0]);
                        if (area >= FullShare * box.size.x * box.size.y)
                        {
                            return Box(ColliderShape.Box2D, box, scale, $"the outline of {what} is a rectangle");
                        }

                        // Unity draws the outline of a round picture with few corners that are outside of it, but not outside of the picture: the area tells the size of the outline, the box that of the circle.
                        var radius = Mathf.Sqrt(area * scale.x * scale.y / Mathf.PI);
                        if (points.Length >= SmallestRound2D && points.All(p => Mathf.Abs(Vector2.Scale(p - box.center, scale).magnitude - radius) <= RoundTolerance2D * radius))
                        {
                            return Circle(box, scale, $"the outline of {what} is round");
                        }
                    }

                    return new ColliderFit(ColliderShape.Polygon2D, $"the outline of {what}: {paths.Count} paths, {paths.Sum(p => p.Length)} points") { Paths = paths };
                case ColliderShape.Polygon2D:
                    return paths.Count > 0
                        ? new ColliderFit(asked, $"the outline of {what}") { Paths = paths }
                        : throw Refuse(
                            $"{Capital(what)} of '{reference}' {(simple ? "has no physics shape" : "is drawn " + renderer.drawMode)}, so there is no outline for a polygon.",
                            "Use box2D, or give the sprite a physics shape in the Sprite Editor.");
                case ColliderShape.Circle2D:
                    return Circle(bounds, scale, $"the bounds of {what}");
                case ColliderShape.Box2D:
                    return Box(asked, bounds, scale, $"the bounds of {what}");
                case ColliderShape.Mesh:
                case ColliderShape.ConvexMesh:
                    throw Refuse($"'{reference}' shows a sprite and has no mesh.", "Use polygon2D for the outline of the sprite.");
                default:
                    return Solid(asked, Thick(bounds, scale), scale, $"the bounds of {what}");
            }
        }

        // Unity draws a turned sprite, but its physics shape stays as it is in the file.
        private static List<Vector2[]> PathsOf(SpriteRenderer renderer)
        {
            var paths = new List<Vector2[]>();
            var path = new List<Vector2>();
            for (var i = 0; i < renderer.sprite.GetPhysicsShapeCount(); i++)
            {
                renderer.sprite.GetPhysicsShape(i, path);
                if (path.Count >= 3)
                {
                    paths.Add(path.Select(p => new Vector2(renderer.flipX ? -p.x : p.x, renderer.flipY ? -p.y : p.y)).ToArray());
                }
            }

            return paths;
        }

        private static Bounds Flip(Bounds bounds, SpriteRenderer renderer)
        {
            bounds.center = new Vector3(renderer.flipX ? -bounds.center.x : bounds.center.x, renderer.flipY ? -bounds.center.y : bounds.center.y, bounds.center.z);
            return bounds;
        }

        private static float Area(Vector2[] path)
        {
            var sum = 0f;
            for (var i = 0; i < path.Length; i++)
            {
                var next = path[(i + 1) % path.Length];
                sum += (path[i].x * next.y) - (next.x * path[i].y);
            }

            return Mathf.Abs(sum) / 2;
        }

        // ----- meshes -----

        private static Mesh? MeshOf(GameObject go, out Vector3[] points, out int[] triangles)
        {
            points = Array.Empty<Vector3>();
            triangles = Array.Empty<int>();
            if (go.TryGetComponent<SkinnedMeshRenderer>(out var skinned) && skinned.sharedMesh != null)
            {
                // As the figure stands now; its mesh is in the pose and the size that it was made in.
                var baked = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    skinned.BakeMesh(baked, true);
                    Read(baked, out points, out triangles);
                }
                finally
                {
                    Object.DestroyImmediate(baked);
                }

                return points.Length > 0 ? skinned.sharedMesh : null;
            }

            if (!go.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null)
            {
                return null;
            }

            Read(filter.sharedMesh, out points, out triangles);
            return points.Length > 0 ? filter.sharedMesh : null;
        }

        // Through the editor: a mesh without Read/Write gives its vertices only this way.
        private static void Read(Mesh mesh, out Vector3[] points, out int[] triangles)
        {
            using var array = MeshUtility.AcquireReadOnlyMeshData(mesh);
            var data = array[0];
            using var vertices = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
            data.GetVertices(vertices);
            points = vertices.ToArray();
            var all = new List<int>();
            for (var part = 0; part < data.subMeshCount; part++)
            {
                var sub = data.GetSubMesh(part);
                if (sub.topology != MeshTopology.Triangles)
                {
                    continue;
                }

                using var indices = new NativeArray<int>(sub.indexCount, Allocator.Temp);
                data.GetIndices(indices, part);
                all.AddRange(indices);
            }

            triangles = all.ToArray();
        }

        private static ColliderFit OfMesh(Mesh mesh, Vector3[] points, int[] triangles, ColliderShape asked, Vector3 scale, bool solid, string reference)
        {
            var bounds = BoundsOf(points);
            var what = $"the mesh '{mesh.name}'";
            if (asked != ColliderShape.Auto)
            {
                switch (asked)
                {
                    case ColliderShape.Mesh:
                    case ColliderShape.ConvexMesh:
                        return new ColliderFit(asked, Capital(what)) { Mesh = mesh };
                    case ColliderShape.Polygon2D:
                        throw Refuse($"'{reference}' shows a mesh, and only a sprite has an outline for polygon2D.", "Use box2D or circle2D.");
                    default:
                        return Is2D(asked) ? Flat(asked, bounds, scale, "the bounds of " + what) : Solid(asked, Thick(bounds, scale), scale, "the bounds of " + what);
                }
            }

            var size = Vector3.Scale(bounds.size, scale);
            var longest = Math.Max(size.x, Math.Max(size.y, size.z));
            if (Math.Min(size.x, Math.Min(size.y, size.z)) < FlatShare * longest)
            {
                return solid
                    ? Solid(ColliderShape.Box, Thick(bounds, scale), scale, $"{what} is flat, and what moves or is a trigger needs a thickness")
                    : new ColliderFit(ColliderShape.Mesh, $"{what} is flat") { Mesh = mesh };
            }

            var scaled = points.Select(p => Vector3.Scale(p - bounds.center, scale)).ToArray();
            var volume = Volume(scaled, triangles);
            if (volume >= FullShare * size.x * size.y * size.z)
            {
                return Solid(ColliderShape.Box, bounds, scale, $"{what} fills its box");
            }

            if (points.Length >= SmallestRound)
            {
                var round = Solid(ColliderShape.Sphere, bounds, scale, $"{what} is round");
                if (IsCapsule(scaled, volume, longest / 2, 0, 1))
                {
                    return round;
                }

                var capsule = Solid(ColliderShape.Capsule, bounds, scale, $"{what} is a capsule");
                var axis = capsule.Axis;
                var radius = Math.Max(size[(axis + 1) % 3], size[(axis + 2) % 3]) / 2;
                if (IsCapsule(scaled, volume, radius, Math.Max(0, (size[axis] / 2) - radius), axis))
                {
                    return capsule;
                }
            }

            if (IsConvex(scaled, triangles))
            {
                return new ColliderFit(ColliderShape.ConvexMesh, $"{what} has no hollows") { Mesh = mesh };
            }

            return solid
                ? new ColliderFit(ColliderShape.ConvexMesh, $"{what} has hollows, which are closed: what moves or is a trigger has to be convex") { Mesh = mesh }
                : new ColliderFit(ColliderShape.Mesh, $"{what} has hollows, and it stands still") { Mesh = mesh };
        }

        // A ball is a capsule whose middle part has no length.
        private static bool IsCapsule(Vector3[] points, float volume, float radius, float half, int axis)
        {
            var full = (4f / 3 * Mathf.PI * radius * radius * radius) + (Mathf.PI * radius * radius * half * 2);
            return volume >= RoundShare * full && points.All(p =>
            {
                var along = Mathf.Clamp(p[axis], -half, half);
                p[axis] -= along;
                return Mathf.Abs(p.magnitude - radius) <= Tolerance * radius;
            });
        }

        private static float Volume(Vector3[] points, int[] triangles)
        {
            var sum = 0.0;
            for (var i = 0; i + 2 < triangles.Length; i += 3)
            {
                sum += Vector3.Dot(points[triangles[i]], Vector3.Cross(points[triangles[i + 1]], points[triangles[i + 2]]));
            }

            return (float)Math.Abs(sum / 6);
        }

        private static bool IsConvex(Vector3[] points, int[] triangles)
        {
            if (triangles.Length < 12 || (long)points.Length * (triangles.Length / 3) > ConvexCheckLimit)
            {
                return false;
            }

            var size = BoundsOf(points).size.magnitude;
            var side = 0;
            for (var i = 0; i + 2 < triangles.Length; i += 3)
            {
                var a = points[triangles[i]];
                var normal = Vector3.Cross(points[triangles[i + 1]] - a, points[triangles[i + 2]] - a);
                if (normal.sqrMagnitude < Smallest * Smallest)
                {
                    continue;
                }

                normal.Normalize();
                foreach (var point in points)
                {
                    var distance = Vector3.Dot(point - a, normal);
                    if (Mathf.Abs(distance) <= Tolerance * 0.1f * size)
                    {
                        continue;
                    }

                    // A mesh that is turned inside out has everything on the other side of its triangles.
                    if (side == 0)
                    {
                        side = Math.Sign(distance);
                    }
                    else if (side != Math.Sign(distance))
                    {
                        return false;
                    }
                }
            }

            return side != 0;
        }

        // ----- objects that show nothing themselves -----

        private static ColliderFit OfChildren(GameObject go, ColliderShape asked, Vector3 scale, string reference)
        {
            var drawn = go.GetComponentsInChildren<Renderer>().Where(r => r.enabled && (r is MeshRenderer || r is SkinnedMeshRenderer || r is SpriteRenderer)).ToList();
            if (drawn.Count == 0)
            {
                throw Refuse(
                    $"'{reference}' shows no mesh and no sprite, and nothing below it does, so there is nothing to take the size from.",
                    "Add the collider with add_component and give its size with set_component_property.");
            }

            if (asked == ColliderShape.Mesh || asked == ColliderShape.ConvexMesh || asked == ColliderShape.Polygon2D)
            {
                throw Refuse($"'{reference}' has no mesh and no sprite of its own; {drawn.Count} objects below it are drawn.", "Give those objects as targets, or use a box, a sphere or a capsule around all of them.");
            }

            var matrix = go.transform.worldToLocalMatrix;
            var corners = drawn.SelectMany(r => CornersOf(r.localBounds).Select(c => matrix.MultiplyPoint3x4(r.transform.TransformPoint(c)))).ToArray();
            var bounds = BoundsOf(corners);
            var what = $"everything that is drawn below it ({drawn.Count} objects)";
            var shape = asked != ColliderShape.Auto ? asked : drawn.All(r => r is SpriteRenderer) ? ColliderShape.Box2D : ColliderShape.Box;
            return Is2D(shape) ? Flat(shape, bounds, scale, what) : Solid(shape, Thick(bounds, scale), scale, what);
        }

        private static IEnumerable<Vector3> CornersOf(Bounds bounds)
        {
            for (var i = 0; i < 8; i++)
            {
                yield return bounds.center + Vector3.Scale(bounds.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            }
        }

        // ----- measures -----

        private static ColliderFit Solid(ColliderShape shape, Bounds bounds, Vector3 scale, string reason)
        {
            var size = Vector3.Scale(bounds.size, scale);
            switch (shape)
            {
                case ColliderShape.Sphere:
                    // Unity takes the largest scale of the object for the radius.
                    return new ColliderFit(shape, reason)
                    {
                        Center = bounds.center,
                        Radius = Math.Max(size.x, Math.Max(size.y, size.z)) / 2 / Math.Max(scale.x, Math.Max(scale.y, scale.z))
                    };
                case ColliderShape.Capsule:
                    var axis = size.y >= size.x && size.y >= size.z ? 1 : size.x >= size.z ? 0 : 2;
                    int one = (axis + 1) % 3, two = (axis + 2) % 3;
                    return new ColliderFit(shape, reason)
                    {
                        Center = bounds.center, Axis = axis, Height = bounds.size[axis], Radius = Math.Max(size[one], size[two]) / 2 / Math.Max(scale[one], scale[two])
                    };
                default:
                    return Box(shape, bounds, scale, reason);
            }
        }

        private static ColliderFit Flat(ColliderShape shape, Bounds bounds, Vector3 scale, string reason)
        {
            return shape == ColliderShape.Circle2D ? Circle(bounds, scale, reason) : Box(shape, bounds, scale, reason);
        }

        private static ColliderFit Box(ColliderShape shape, Bounds bounds, Vector3 scale, string reason)
        {
            return new ColliderFit(shape, reason) { Center = bounds.center, Size = bounds.size };
        }

        private static ColliderFit Circle(Bounds bounds, Vector3 scale, string reason)
        {
            return new ColliderFit(ColliderShape.Circle2D, reason)
            {
                Center = bounds.center, Radius = Math.Max(bounds.extents.x * scale.x, bounds.extents.y * scale.y) / Math.Max(scale.x, scale.y)
            };
        }

        // A box without a thickness stops nothing.
        private static Bounds Thick(Bounds bounds, Vector3 scale)
        {
            bounds.size = new Vector3(Math.Max(bounds.size.x, Thinnest / scale.x), Math.Max(bounds.size.y, Thinnest / scale.y), Math.Max(bounds.size.z, Thinnest / scale.z));
            return bounds;
        }

        private static Bounds BoundsOf(IReadOnlyList<Vector3> points)
        {
            var bounds = new Bounds(points[0], Vector3.zero);
            for (var i = 1; i < points.Count; i++)
            {
                bounds.Encapsulate(points[i]);
            }

            return bounds;
        }

        private static string Capital(string text)
        {
            return char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        private static ToolException Refuse(string message, string hint)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.", hint);
        }
    }
}
