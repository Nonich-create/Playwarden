#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A place on a path: where it is, where the path goes, and which way is to its right in the plane XZ.</summary>
    internal readonly struct PathFrame
    {
        public PathFrame(Vector3 position, Vector3 tangent, Vector3 right)
        {
            Position = position;
            Tangent = tangent;
            Right = right;
        }

        public Vector3 Position { get; }

        /// <summary>Unit direction of the path.</summary>
        public Vector3 Tangent { get; }

        /// <summary>Unit and horizontal; on a vertical part of the path that of the part before.</summary>
        public Vector3 Right { get; }

        /// <summary>Turns +Z along the path and +Y away from it, upwards where the path is level.</summary>
        public Quaternion Rotation => Quaternion.LookRotation(Tangent, Vector3.Cross(Tangent, Right));
    }

    /// <summary>
    /// A broken line or a centripetal Catmull-Rom curve through points, measured along its length. The curve is kept as a fine
    /// broken line, so that a place is found by its distance from the start. Pure: no Unity objects.
    /// </summary>
    internal sealed class PathCurve
    {
        /// <summary>Points closer to the one before are one point.</summary>
        public const float MergeDistance = 0.001f;

        /// <summary>Meters from the origin that a point may be at most: farther, float distances lose their meaning or overflow.</summary>
        public const float MaxCoordinate = 1000000f;

        private const float SampleLength = 0.05f;
        private const int MinSamples = 8;
        private const int MaxSamples = 64;

        // A tangent with less than this in the plane XZ counts as vertical.
        private const float Vertical = 0.001f;

        private readonly List<Vector3> _line = new List<Vector3>();
        private readonly List<float> _distances = new List<float>();

        private PathCurve(bool closed)
        {
            Closed = closed;
        }

        public bool Closed { get; }

        public float Length => _distances[_distances.Count - 1];

        /// <summary>The points of a call after all their checks, cleaned as by <see cref="Clean"/>.</summary>
        /// <param name="what">What the points make, for the messages: "path", "ribbon".</param>
        /// <exception cref="ToolException">Too many points, a point that is not a number or too far away, or too few different points.</exception>
        public static List<Vector3> Checked(Vector3[]? points, bool closed, int max, string what)
        {
            var needed = closed ? 3 : 2;
            if (points == null || points.Length > max)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'points' has {points?.Length ?? 0} points, and a {what} takes from {needed} to {max}.", "Split a longer one into several calls.");
            }

            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i];
                if (!(Near(p.x) && Near(p.y) && Near(p.z)))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        FormattableString.Invariant($"'points[{i}]' is not a position within {MaxCoordinate:0} m of the origin."),
                        "Give numbers for x, y and z.");
                }
            }

            var clean = Clean(points, closed);
            if (clean.Count < needed)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"{(closed ? "A closed" : "A")} {what} needs at least {needed} different points, and 'points' has {clean.Count}.",
                    FormattableString.Invariant($"Points closer than {MergeDistance * 1000:0} mm are one point."));
            }

            return clean;
        }

        private static bool Near(float value)
        {
            return !float.IsNaN(value) && Math.Abs(value) <= MaxCoordinate;
        }

        /// <summary>The points without those that repeat the one before; on a closed path also without a last one that repeats the first.</summary>
        public static List<Vector3> Clean(IReadOnlyList<Vector3> points, bool closed)
        {
            var clean = new List<Vector3>();
            foreach (var point in points)
            {
                if (clean.Count == 0 || Vector3.Distance(clean[clean.Count - 1], point) >= MergeDistance)
                {
                    clean.Add(point);
                }
            }

            while (closed && clean.Count > 1 && Vector3.Distance(clean[clean.Count - 1], clean[0]) < MergeDistance)
            {
                clean.RemoveAt(clean.Count - 1);
            }

            return clean;
        }

        /// <param name="points">Points after <see cref="Clean"/>: at least 2, and 3 for a closed path.</param>
        public static PathCurve Build(IReadOnlyList<Vector3> points, bool closed, bool smooth)
        {
            if (points.Count < (closed ? 3 : 2))
            {
                throw new ArgumentException($"A {(closed ? "closed" : "open")} path needs at least {(closed ? 3 : 2)} different points.", nameof(points));
            }

            var curve = new PathCurve(closed);
            var segments = closed ? points.Count : points.Count - 1;
            curve.Add(points[0]);
            for (var i = 0; i < segments; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                if (!smooth)
                {
                    curve.Add(b);
                    continue;
                }

                var before = closed || i > 0 ? points[(i - 1 + points.Count) % points.Count] : 2 * a - b;
                var after = closed || i + 2 < points.Count ? points[(i + 2) % points.Count] : 2 * b - a;
                var samples = Mathf.Clamp(Mathf.CeilToInt(Vector3.Distance(a, b) / SampleLength), MinSamples, MaxSamples);
                for (var s = 1; s < samples; s++)
                {
                    curve.Add(CatmullRom(before, a, b, after, (float)s / samples));
                }

                curve.Add(b);
            }

            return curve;
        }

        /// <summary>Frames at the given distances from the start, in their order. The direction to the right of a vertical part is that of the part before.</summary>
        public List<PathFrame> Frames(IEnumerable<float> distances)
        {
            var frames = new List<PathFrame>();
            var right = FirstRight();
            foreach (var distance in distances)
            {
                var (position, tangent) = At(distance);
                var level = new Vector3(tangent.x, 0, tangent.z);
                if (level.magnitude >= Vertical)
                {
                    right = Vector3.Cross(Vector3.up, level.normalized).normalized;
                }

                frames.Add(new PathFrame(position, tangent, right));
            }

            return frames;
        }

        /// <summary>The place and the direction at a distance from the start. A place at a corner of a broken line takes the direction of the part after it.</summary>
        public (Vector3 Position, Vector3 Tangent) At(float distance)
        {
            distance = Mathf.Clamp(distance, 0, Length);
            // The last part whose start is not beyond the distance; at the very end, the last part.
            int low = 0, high = _distances.Count - 2;
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (_distances[middle] <= distance)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            var from = _line[low];
            var to = _line[low + 1];
            var part = _distances[low + 1] - _distances[low];
            var t = part > 0 ? (distance - _distances[low]) / part : 0;
            return (Vector3.Lerp(from, to, t), (to - from).normalized);
        }

        private Vector3 FirstRight()
        {
            for (var i = 1; i < _line.Count; i++)
            {
                var level = _line[i] - _line[i - 1];
                level.y = 0;
                if (level.magnitude >= Vertical * (_distances[i] - _distances[i - 1]))
                {
                    return Vector3.Cross(Vector3.up, level.normalized).normalized;
                }
            }

            // All of it goes straight up or down.
            return Vector3.right;
        }

        private void Add(Vector3 point)
        {
            if (_line.Count == 0)
            {
                _line.Add(point);
                _distances.Add(0);
                return;
            }

            var step = Vector3.Distance(_line[_line.Count - 1], point);
            if (step <= 0)
            {
                return;
            }

            _line.Add(point);
            _distances.Add(_distances[_distances.Count - 1] + step);
        }

        // Centripetal (alpha 0.5): no loops and no cusps between points that are close together.
        private static Vector3 CatmullRom(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u)
        {
            var t0 = 0f;
            var t1 = t0 + Knot(p0, p1);
            var t2 = t1 + Knot(p1, p2);
            var t3 = t2 + Knot(p2, p3);
            var t = Mathf.Lerp(t1, t2, u);
            var a1 = Mix(p0, p1, t0, t1, t);
            var a2 = Mix(p1, p2, t1, t2, t);
            var a3 = Mix(p2, p3, t2, t3, t);
            var b1 = Mix(a1, a2, t0, t2, t);
            var b2 = Mix(a2, a3, t1, t3, t);
            return Mix(b1, b2, t1, t2, t);
        }

        private static float Knot(Vector3 a, Vector3 b)
        {
            return Mathf.Max(Mathf.Sqrt(Vector3.Distance(a, b)), 1e-4f);
        }

        private static Vector3 Mix(Vector3 a, Vector3 b, float ta, float tb, float t)
        {
            return (tb - t) / (tb - ta) * a + (t - ta) / (tb - ta) * b;
        }
    }
}
