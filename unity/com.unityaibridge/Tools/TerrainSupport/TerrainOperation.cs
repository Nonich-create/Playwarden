#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools
{
    public enum TerrainOperationKind
    {
        Noise,
        Mountain,
        Valley,
        Plateau,
        Flatten,
        Smooth,
        Terrace
    }

    /// <summary>A place on the ground, in world metres.</summary>
    public sealed class TerrainPoint
    {
        [JsonRequired]
        [ToolParam("World x, metres.")]
        public float X { get; set; }

        [JsonRequired]
        [ToolParam("World z, metres.")]
        public float Z { get; set; }
    }

    /// <summary>One step in the shaping of a terrain. Which members belong to which kind is in <see cref="TerrainOperations"/>.</summary>
    public sealed class TerrainOperation
    {
        [JsonRequired]
        [ToolParam("Noise: hills all over {scale, octaves?, amplitude}. Mountain: raises the present ground {center, radius, height, roughness?}. "
                   + "Valley: lowers the present ground along a line {points, width, depth}. Plateau: a round flat place {center, radius, height, falloff?}. "
                   + "Flatten: a rectangular flat place, such as a building site {rect, height?, falloff?}. Smooth {strength?, iterations?}. Terrace: steps {steps}.")]
        public TerrainOperationKind Kind { get; set; }

        [ToolParam("Noise: the distance between hills, metres.")]
        public float? Scale { get; set; }

        [ToolParam("Noise: layers of ever finer detail, 1 to 8. Default: 4.")]
        public int? Octaves { get; set; }

        [ToolParam("Noise: the ground goes up and down by at most this, metres.")]
        public float? Amplitude { get; set; }

        [ToolParam("Mountain, Plateau: the middle.")]
        public TerrainPoint? Center { get; set; }

        [ToolParam("Mountain: where its foot ends. Plateau: the radius of the flat part. Metres.")]
        public float? Radius { get; set; }

        [ToolParam("Mountain: how far the peak rises above the ground that is there, metres. Plateau, Flatten: the world height (y) of the flat part; "
                   + "Flatten without it takes the average height of the rectangle.")]
        public float? Height { get; set; }

        [ToolParam("Mountain: 0 is a smooth dome, 1 has deep gullies and ridges. Default: 0.5.")]
        public float? Roughness { get; set; }

        [ToolParam("Valley: the line of its bottom, 1 to 100 points. One point makes a round hollow.")]
        public List<TerrainPoint>? Points { get; set; }

        [ToolParam("Valley: from edge to edge, metres.")]
        public float? Width { get; set; }

        [ToolParam("Valley: how far the bottom lies below the ground that is there, metres.")]
        public float? Depth { get; set; }

        [ToolParam("Plateau, Flatten: the width of the slope around the flat part, metres; 0 is a cliff. Default: 30% of the radius, or of the shorter side of the rectangle.")]
        public float? Falloff { get; set; }

        [ToolParam("Flatten: the flat part.")]
        public TerrainRegion? Rect { get; set; }

        [ToolParam("Smooth: from above 0 to 1. Default: 0.5.")]
        public float? Strength { get; set; }

        [ToolParam("Smooth: how many times, 1 to 50. Default: 5.")]
        public int? Iterations { get; set; }

        [ToolParam("Terrace: the number of steps between the lowest and the highest ground, 2 to 100.")]
        public int? Steps { get; set; }
    }

    /// <summary>What a list of operations has to look like. Nothing here needs a terrain.</summary>
    internal static class TerrainOperations
    {
        public const int MaxOperations = 50;
        public const int MaxPoints = 100;
        public const int MaxOctaves = 8;
        public const int MaxIterations = 50;
        public const int MaxSteps = 100;

        /// <summary>Coordinates and lengths beyond this lose their precision, and noise would repeat wrongly.</summary>
        public const float MaxLength = 1000000;

        private const float MinScale = 0.1f;

        // The rest of the members is a mistake of the agent: it would be left out silently.
        private static readonly Dictionary<TerrainOperationKind, string[]> Members = new Dictionary<TerrainOperationKind, string[]>
        {
            [TerrainOperationKind.Noise] = new[] { "scale", "octaves", "amplitude" },
            [TerrainOperationKind.Mountain] = new[] { "center", "radius", "height", "roughness" },
            [TerrainOperationKind.Valley] = new[] { "points", "width", "depth" },
            [TerrainOperationKind.Plateau] = new[] { "center", "radius", "height", "falloff" },
            [TerrainOperationKind.Flatten] = new[] { "rect", "height", "falloff" },
            [TerrainOperationKind.Smooth] = new[] { "strength", "iterations" },
            [TerrainOperationKind.Terrace] = new[] { "steps" }
        };

        /// <summary>The name of an operation for messages, from 1.</summary>
        public static string NameOf(int index, TerrainOperationKind kind)
        {
            return $"Operation {index} ({kind.ToString().ToLowerInvariant()})";
        }

        /// <exception cref="ToolException">An operation lacks something, has something that does not belong to it, or a value is out of range.</exception>
        public static void Check(IReadOnlyList<TerrainOperation?>? operations)
        {
            if (operations == null || operations.Count == 0 || operations.Count > MaxOperations)
            {
                throw Invalid($"'operations' must have from 1 to {MaxOperations} operations, got {operations?.Count ?? 0}.");
            }

            for (var i = 0; i < operations.Count; i++)
            {
                var operation = operations[i] ?? throw Invalid($"Operation {i + 1} is null.");
                if (ProblemOf(operation) is { } problem)
                {
                    throw Invalid($"{NameOf(i + 1, operation.Kind)}: {problem}");
                }
            }
        }

        private static string? ProblemOf(TerrainOperation o)
        {
            var members = Members[o.Kind];
            var foreign = GivenIn(o).Where(g => !members.Contains(g)).ToList();
            if (foreign.Count > 0)
            {
                return $"it has no '{string.Join("', '", foreign)}'. It takes {string.Join(", ", members)}.";
            }

            switch (o.Kind)
            {
                case TerrainOperationKind.Noise:
                    return Required("scale", o.Scale, MinScale, MaxLength) ?? Positive("amplitude", o.Amplitude) ?? Within("octaves", o.Octaves, 1, MaxOctaves);
                case TerrainOperationKind.Mountain:
                    return Point("center", o.Center) ?? Positive("radius", o.Radius) ?? Positive("height", o.Height) ?? Within("roughness", o.Roughness, 0, 1);
                case TerrainOperationKind.Valley:
                    return o.Points == null || o.Points.Count == 0 ? "'points' is missing: the line of the bottom."
                        : o.Points.Count > MaxPoints ? $"'points' has {o.Points.Count} points, and the limit is {MaxPoints}."
                        : o.Points.Select((p, i) => Point($"points[{i}]", p)).FirstOrDefault(p => p != null) ?? Positive("width", o.Width) ?? Positive("depth", o.Depth);
                case TerrainOperationKind.Plateau:
                    return Point("center", o.Center) ?? Positive("radius", o.Radius) ?? Required("height", o.Height, -MaxLength, MaxLength)
                        ?? Within("falloff", o.Falloff, 0, MaxLength);
                case TerrainOperationKind.Flatten:
                    return (o.Rect == null ? "'rect' is missing: {x, z, width, length}." : o.Rect.ProblemOf("rect"))
                        ?? Within("height", o.Height, -MaxLength, MaxLength) ?? Within("falloff", o.Falloff, 0, MaxLength);
                case TerrainOperationKind.Smooth:
                    return o.Strength == 0 ? "'strength' must be above 0." : Within("strength", o.Strength, 0, 1) ?? Within("iterations", o.Iterations, 1, MaxIterations);
                case TerrainOperationKind.Terrace:
                    return Required("steps", o.Steps, 2, MaxSteps);
                default:
                    return null;
            }
        }

        private static IEnumerable<string> GivenIn(TerrainOperation o)
        {
            return new (string Name, object? Value)[]
            {
                ("scale", o.Scale), ("octaves", o.Octaves), ("amplitude", o.Amplitude), ("center", o.Center), ("radius", o.Radius), ("height", o.Height),
                ("roughness", o.Roughness), ("points", o.Points), ("width", o.Width), ("depth", o.Depth), ("falloff", o.Falloff), ("rect", o.Rect),
                ("strength", o.Strength), ("iterations", o.Iterations), ("steps", o.Steps)
            }.Where(m => m.Value != null).Select(m => m.Name);
        }

        private static string? Point(string name, TerrainPoint? point)
        {
            return point == null ? $"'{name}' is missing: a point {{x, z}}."
                : Within(name + ".x", point.X, -MaxLength, MaxLength) ?? Within(name + ".z", point.Z, -MaxLength, MaxLength);
        }

        private static string? Positive(string name, float? value)
        {
            return value == null ? $"'{name}' is missing."
                : value > 0 && value <= MaxLength ? null
                : FormattableString.Invariant($"'{name}' must be above 0 and at most {MaxLength}, got {value}.");
        }

        private static string? Required(string name, float? value, float min, float max)
        {
            return value == null ? $"'{name}' is missing." : Within(name, value, min, max);
        }

        // Also refuses NaN, which no comparison holds for.
        private static string? Within(string name, float? value, float min, float max)
        {
            return value == null || (value >= min && value <= max) ? null : FormattableString.Invariant($"'{name}' must be from {min} to {max}, got {value}.");
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }
    }
}
