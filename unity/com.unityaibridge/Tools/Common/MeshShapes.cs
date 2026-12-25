#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Simple meshes built from their sizes: a wedge (ramp), a ribbon along points (road, track) and a cylinder. Flat faces have their own
    /// vertices, so that each has one normal; texture coordinates are in meters divided by the meters of one repeat. Front faces are those
    /// whose corners go clockwise seen from outside, as Unity draws them. No assets and no scene objects here.
    /// </summary>
    internal sealed class MeshShapes
    {
        /// <summary>More vertices than this need 32-bit indices.</summary>
        public const int MaxShortIndex = 65535;

        // The squared length of the sum of two directions to the right below which the path turns back.
        private const float TurnsBack = 0.03f;

        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<Vector3> _normals = new List<Vector3>();
        private readonly List<Vector2> _uv = new List<Vector2>();
        private readonly List<int> _triangles = new List<int>();
        private readonly float _uvMeters;

        private MeshShapes(float uvMeters)
        {
            _uvMeters = uvMeters;
        }

        /// <summary>
        /// A ramp: x across, centred; it rises along z from height 0 at z = 0 to size.y at z = size.z, where a wall goes down to the ground.
        /// Five faces: the slope, the bottom, the back wall and two sides.
        /// </summary>
        public static Mesh Wedge(Vector3 size, float uvMeters)
        {
            var shape = new MeshShapes(uvMeters);
            float w = size.x / 2, h = size.y, l = size.z;
            var leftFront = new Vector3(-w, 0, 0);
            var rightFront = new Vector3(w, 0, 0);
            var leftBack = new Vector3(-w, 0, l);
            var rightBack = new Vector3(w, 0, l);
            var leftTop = new Vector3(-w, h, l);
            var rightTop = new Vector3(w, h, l);
            var slopeLength = Mathf.Sqrt(h * h + l * l);

            // The slope: texture along it in meters of its own length.
            shape.Quad(
                new[] { leftFront, rightFront, rightTop, leftTop },
                new Vector3(0, l, -h).normalized,
                new[] { new Vector2(0, 0), new Vector2(size.x, 0), new Vector2(size.x, slopeLength), new Vector2(0, slopeLength) });
            shape.Quad(
                new[] { leftFront, rightFront, rightBack, leftBack },
                Vector3.down,
                new[] { new Vector2(0, 0), new Vector2(size.x, 0), new Vector2(size.x, l), new Vector2(0, l) });
            shape.Quad(
                new[] { leftBack, rightBack, rightTop, leftTop },
                Vector3.forward,
                new[] { new Vector2(0, 0), new Vector2(size.x, 0), new Vector2(size.x, h), new Vector2(0, h) });
            shape.Triangle(new[] { leftFront, leftBack, leftTop }, Vector3.left, new[] { new Vector2(0, 0), new Vector2(l, 0), new Vector2(l, h) });
            shape.Triangle(new[] { rightFront, rightBack, rightTop }, Vector3.right, new[] { new Vector2(0, 0), new Vector2(l, 0), new Vector2(l, h) });
            return shape.Build("Wedge");
        }

        /// <summary>
        /// A cylinder standing on the plane XZ: the centre of its bottom is at the origin, size.x is the diameter and size.y the height.
        /// The side is smooth; the top and the bottom are flat. size.z is not used.
        /// </summary>
        public static Mesh Cylinder(Vector3 size, int segments, float uvMeters)
        {
            var shape = new MeshShapes(uvMeters);
            var radius = size.x / 2;
            var height = size.y;
            var around = 2 * Mathf.PI * radius;

            // The side: one more column of vertices than faces, so that the texture has a seam instead of running back.
            var first = shape._vertices.Count;
            for (var i = 0; i <= segments; i++)
            {
                var angle = 2 * Mathf.PI * i / segments;
                var normal = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
                var u = around * i / segments;
                shape.Vertex(normal * radius, normal, new Vector2(u, 0));
                shape.Vertex(normal * radius + Vector3.up * height, normal, new Vector2(u, height));
            }

            for (var i = 0; i < segments; i++)
            {
                var a = first + 2 * i;
                var outward = shape._normals[a] + shape._normals[a + 2];
                shape.Face(a, a + 2, a + 3, outward);
                shape.Face(a, a + 3, a + 1, outward);
            }

            shape.Cap(radius, 0, segments, Vector3.down);
            shape.Cap(radius, height, segments, Vector3.up);
            return shape.Build("Cylinder");
        }

        /// <summary>
        /// A flat strip through the points, 'width' wide, its face upwards (+Y): a road or a track. The points keep their heights; across, the strip
        /// is level. At a corner the edges meet (miter), at most twice as far out as half the width; where the path
        /// turns back by more than about 170 degrees, each part keeps its own end. 'strips' splits it along its length.
        /// The texture runs along the strip: v is the distance from the first point, u the distance from the left edge.
        /// </summary>
        /// <param name="points">At least 2 different points after <see cref="PathCurve.Clean"/>, and 3 for a closed strip.</param>
        public static Mesh Ribbon(IReadOnlyList<Vector3> points, float width, bool closed, int strips, float uvMeters)
        {
            if (points.Count < (closed ? 3 : 2))
            {
                throw new ArgumentException("A ribbon needs at least 2 different points, and 3 when it is closed.", nameof(points));
            }

            var shape = new MeshShapes(uvMeters);
            var (arriving, leaving) = Rights(points, closed);
            var rows = closed ? points.Count + 1 : points.Count;
            var columns = strips + 1;
            var distance = 0f;

            void Row(int index, Vector3 right)
            {
                for (var column = 0; column <= strips; column++)
                {
                    var across = width * column / strips;
                    shape.Vertex(points[index] + right * (across - width / 2), Vector3.up, new Vector2(across, distance));
                }
            }

            Row(0, leaving[0]);
            for (var row = 1; row < rows; row++)
            {
                var index = row % points.Count;
                distance += Vector3.Distance(points[row - 1], points[index]);
                var before = shape._vertices.Count - columns;
                Row(index, arriving[index]);
                for (var column = 0; column < strips; column++)
                {
                    var a = before + column;
                    var b = a + 1;
                    var c = a + columns;
                    var d = c + 1;
                    shape.Face(a, c, d, Vector3.up);
                    shape.Face(a, d, b, Vector3.up);
                }

                // Where the path turns back, the next part has its own row: one row for both would twist a part.
                if (row + 1 < rows && arriving[index] != leaving[index])
                {
                    Row(index, leaving[index]);
                }
            }

            return shape.Build("Ribbon");
        }

        // Horizontal directions to the right at each point, longer at a corner so that both edges keep the width. A vertical part keeps the
        // direction of the part before; one that is all vertical goes along +X. The directions of the part that ends at a point and of the
        // part that begins there differ only where the path turns back.
        private static (Vector3[] Arriving, Vector3[] Leaving) Rights(IReadOnlyList<Vector3> points, bool closed)
        {
            var count = points.Count;
            var parts = closed ? count : count - 1;
            var partRights = new Vector3?[parts];
            for (var i = 0; i < parts; i++)
            {
                var level = points[(i + 1) % count] - points[i];
                level.y = 0;
                partRights[i] = level.magnitude > 1e-4f ? Vector3.Cross(Vector3.up, level.normalized) : (Vector3?)null;
            }

            var known = Array.Find(partRights, r => r != null) ?? Vector3.right;
            for (var i = 0; i < parts; i++)
            {
                known = partRights[i] ?? known;
                partRights[i] = known;
            }

            var arriving = new Vector3[count];
            var leaving = new Vector3[count];
            for (var i = 0; i < count; i++)
            {
                var before = i > 0 ? partRights[i - 1]!.Value : closed ? partRights[parts - 1]!.Value : partRights[0]!.Value;
                var after = i < parts ? partRights[i]!.Value : before;
                var middle = before + after;
                if (middle.sqrMagnitude < TurnsBack)
                {
                    // The path turns back on itself, by more than about 170 degrees: the edges cannot meet.
                    arriving[i] = before;
                    leaving[i] = after;
                    continue;
                }

                middle.Normalize();
                arriving[i] = leaving[i] = middle / Mathf.Max(Vector3.Dot(middle, after), 0.5f);
            }

            return (arriving, leaving);
        }

        private void Cap(float radius, float height, int segments, Vector3 normal)
        {
            var centre = _vertices.Count;
            Vertex(Vector3.up * height, normal, Vector2.zero);
            for (var i = 0; i <= segments; i++)
            {
                var angle = 2 * Mathf.PI * i / segments;
                var point = new Vector3(Mathf.Cos(angle) * radius, height, Mathf.Sin(angle) * radius);
                Vertex(point, normal, new Vector2(point.x, point.z));
            }

            for (var i = 0; i < segments; i++)
            {
                Face(centre, centre + 1 + i, centre + 2 + i, normal);
            }
        }

        private void Quad(Vector3[] corners, Vector3 normal, Vector2[] uv)
        {
            var first = _vertices.Count;
            for (var i = 0; i < 4; i++)
            {
                Vertex(corners[i], normal, uv[i]);
            }

            Face(first, first + 1, first + 2, normal);
            Face(first, first + 2, first + 3, normal);
        }

        private void Triangle(Vector3[] corners, Vector3 normal, Vector2[] uv)
        {
            var first = _vertices.Count;
            for (var i = 0; i < 3; i++)
            {
                Vertex(corners[i], normal, uv[i]);
            }

            Face(first, first + 1, first + 2, normal);
        }

        private void Vertex(Vector3 position, Vector3 normal, Vector2 meters)
        {
            _vertices.Add(position);
            _normals.Add(normal);
            _uv.Add(meters / _uvMeters);
        }

        // The order of the corners is chosen so that the face looks along 'outward'.
        private void Face(int a, int b, int c, Vector3 outward)
        {
            var cross = Vector3.Cross(_vertices[b] - _vertices[a], _vertices[c] - _vertices[a]);
            _triangles.Add(a);
            if (Vector3.Dot(cross, outward) >= 0)
            {
                _triangles.Add(b);
                _triangles.Add(c);
            }
            else
            {
                _triangles.Add(c);
                _triangles.Add(b);
            }
        }

        private Mesh Build(string name)
        {
            var mesh = new Mesh { name = name, indexFormat = _vertices.Count > MaxShortIndex ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.SetVertices(_vertices);
            mesh.SetNormals(_normals);
            mesh.SetUVs(0, _uv);
            mesh.SetTriangles(_triangles, 0, true);
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
