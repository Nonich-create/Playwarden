#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playwarden.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    /// <summary>Two values; a particle gets a random one between them.</summary>
    public sealed class ValueRange
    {
        public float Min { get; set; }

        public float Max { get; set; }
    }

    public sealed class ParticleEffectResult
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        /// <summary>Null when the effect was made without one.</summary>
        public string? Preset { get; set; }

        public string Material { get; set; } = "";

        public string Shader { get; set; } = "";

        public float Duration { get; set; }

        public bool Loop { get; set; }

        public float Rate { get; set; }

        public int Burst { get; set; }

        public ValueRange Lifetime { get; set; } = new ValueRange();

        public ValueRange Speed { get; set; } = new ValueRange();

        public ValueRange Size { get; set; } = new ValueRange();

        /// <summary>Over the lifetime of a particle, "#RRGGBBAA".</summary>
        public List<string> Colors { get; set; } = new List<string>();

        public string Shape { get; set; } = "";

        public float Gravity { get; set; }

        public int MaxParticles { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class ParticleMoment
    {
        /// <summary>The number on the picture, from 1.</summary>
        public int Index { get; set; }

        public float Time { get; set; }

        /// <summary>Particles alive at this moment in the effect and its children.</summary>
        public int Particles { get; set; }
    }

    public sealed class ParticleCaptureInfo
    {
        public ObjectRef Target { get; set; } = new ObjectRef();

        /// <summary>The moments in the order of the pictures, left to right and top down.</summary>
        public List<ParticleMoment> Moments { get; set; } = new List<ParticleMoment>();

        /// <summary>The particle systems of the effect: the object and its children.</summary>
        public int Systems { get; set; }

        public int Columns { get; set; }

        public int Rows { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>The camera of the scene whose view the pictures have; null for the temporary one.</summary>
        public string? Camera { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Effects of particles.</summary>
    public static class ParticleTools
    {
        private const string Category = "Rendering";
        private const int MaxColors = 8;
        private const float MaxSeconds = 1000;
        private const float MaxMeters = 1000;

        // Each moment is simulated from the start in fixed steps on the main thread, twice with the temporary camera.
        private const float MaxMoment = 60;
        private const int MaxCount = 100000;

        // Unity refuses a shorter cycle.
        private const float MinDuration = 0.05f;

        // How far a stretched particle reaches for each metre per second of its speed.
        private const float StretchPerSpeed = 0.05f;

        private const int DefaultSize = 1024;
        private const float DefaultAspect = 4f / 3f;
        private const float DefaultPitch = 15;
        private static readonly float[] DefaultTimes = { 0.1f, 0.5f, 1 };
        private static readonly Color Background = new Color(0.19f, 0.19f, 0.19f, 1);

        /// <summary>For tests: called with the number of the moment after the copy is simulated and before its picture is taken.</summary>
        internal static Action<int>? AfterSimulate { get; set; }

        [BridgeTool(
            "create_particle_effect",
            "Creates an object with a ParticleSystem from a preset and a short description: sparks, smoke, fire, dust, explosion, magic or rain, "
            + "and any of the values below over it. Without a preset the values start as those of a new ParticleSystem of Unity. "
            + "The material for particles is the one of the Render Pipeline of the project, so the effect is not magenta, and a prefab made from it keeps it. "
            + "Other modules of the ParticleSystem: set_component_property. Gives the values the effect has.",
            Category = Category, Modes = ToolModes.Edit, SupportsDryRun = true)]
        public static ParticleEffectResult CreateParticleEffect(
            ToolContext context,
            [ToolParam("Name of the new object.")] string name,
            [ToolParam("sparks, smoke, fire, dust, explosion, magic or rain. Default: none.")] string? preset = null,
            [ToolParam("Id or path of the parent; inside of a prefab file: Assets/Car.prefab#/Car. Default: the object is a root of the active scene.")] string? parent = null,
            [ToolParam("World position. Default: that of the parent, or 0, 0, 0.")] Vector3? position = null,
            [ToolParam("Seconds of one cycle of the effect, from 0.05 to 1000.")] float? duration = null,
            [ToolParam("Whether the cycle starts again when it ends.")] bool? loop = null,
            [ToolParam("Particles per second, 0 or more.")] float? rate = null,
            [ToolParam("Particles all at once at the start of each cycle, 0 or more.")] int? burst = null,
            [ToolParam("Seconds that a particle lives: a number, or [min, max] for a random one between them.")] JToken? lifetime = null,
            [ToolParam("Metres per second at the start: a number, or [min, max].")] JToken? speed = null,
            [ToolParam("Metres across a particle at the start: a number, or [min, max].")] JToken? size = null,
            [ToolParam("1 to 8 colours that a particle goes through over its life, \"#FF8000\", \"#FF800000\" with alpha, or {r, g, b, a} from 0 to 1.")] JToken? colors = null,
            [ToolParam("Where particles start: cone, sphere, box, circle or edge. A circle lies flat on the ground; with the 2D renderer it faces the camera.")] string? shape = null,
            [ToolParam("Share of the gravity of the physics, from -100 to 100: 1 falls like an object, below 0 rises.")] float? gravity = null,
            [ToolParam("The most particles alive at once, from 1 to 100000.")] int? maxParticles = null)
        {
            // Everything that can be wrong is found before anything is created.
            Require(!string.IsNullOrWhiteSpace(name), "'name' must not be empty.");
            ParticlePreset values;
            if (preset != null)
            {
                values = ParticlePresets.Find(preset)
                    ?? throw Invalid($"There is no preset '{preset}'.", $"Use one of: {ParticlePresets.List()}; or leave 'preset' out and give the values.");
            }
            else
            {
                values = new ParticlePreset();
            }

            Require(duration == null || (duration >= MinDuration && duration <= MaxSeconds), Text($"'duration' must be from {MinDuration} to {MaxSeconds} seconds."));
            Require(rate == null || (rate >= 0 && rate <= MaxCount), Text($"'rate' must be from 0 to {MaxCount}."));
            Require(burst == null || (burst >= 0 && burst <= MaxCount), Text($"'burst' must be from 0 to {MaxCount}."));
            Require(gravity == null || (gravity >= -100 && gravity <= 100), "'gravity' must be from -100 to 100.");
            Require(maxParticles == null || (maxParticles >= 1 && maxParticles <= MaxCount), Text($"'maxParticles' must be from 1 to {MaxCount}."));
            var lifetimes = Range("lifetime", lifetime, false, MaxSeconds);
            var speeds = Range("speed", speed, true, MaxMeters);
            var sizes = Range("size", size, false, MaxMeters);
            var gradient = Colors(colors);
            var form = shape != null ? Shape(shape) : (EffectShape?)null;
            var pipeline = PipelineInfo.Current();
            var material = pipeline.ParticleMaterial();

            values.Duration = duration ?? values.Duration;
            values.Loop = loop ?? values.Loop;
            values.Rate = rate ?? values.Rate;
            values.Burst = burst ?? values.Burst;
            values.Lifetime = lifetimes ?? values.Lifetime;
            values.Speed = speeds ?? values.Speed;
            values.Size = sizes ?? values.Size;
            values.Colors = gradient ?? values.Colors;
            values.Shape = form ?? values.Shape;
            if (pipeline.Is2D && values.Shape == EffectShape.Circle)
            {
                // Flat on the ground it is a line for the camera of a 2D game.
                values.Rotation = Vector3.zero;
            }

            values.Gravity = gravity ?? values.Gravity;
            values.MaxParticles = maxParticles ?? values.MaxParticles;
            Require(
                values.Rate > 0 || values.Burst > 0,
                "With 'rate' and 'burst' both 0 the effect sends no particles.", "Give 'rate' for a stream or 'burst' for particles all at once.");

            // Last: a parent in a prefab file is opened for the change.
            var parentObject = parent != null ? SceneAccess.Editable(context, context.Objects.Resolve<GameObject>(parent), parent) : null;

            var go = new GameObject(name, typeof(ParticleSystem));
            if (parentObject != null && SceneAccess.IsInPrefab(parentObject))
            {
                // Before Undo learns of it: the open scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, parentObject.scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create " + go.name);
            if (parentObject != null)
            {
                go.transform.SetParent(parentObject.transform, false);
            }

            if (position != null)
            {
                go.transform.position = position.Value;
            }

            Apply(go.GetComponent<ParticleSystem>(), values);
            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.sharedMaterial = material;
            if (values.Stretched)
            {
                renderer.renderMode = ParticleSystemRenderMode.Stretch;
                renderer.velocityScale = StretchPerSpeed;
                renderer.lengthScale = 1;
            }

            SceneAccess.MarkDirty(go);

            var warnings = new List<string>();
            var alive = values.Rate * values.Lifetime.Max + values.Burst;
            if (values.Burst > values.MaxParticles)
            {
                warnings.Add(Text($"'burst' ({values.Burst}) is above 'maxParticles' ({values.MaxParticles}): only {values.MaxParticles} of the burst are made."));
            }
            else if (alive > values.MaxParticles)
            {
                warnings.Add(Text($"The effect would keep up to {Math.Ceiling(alive)} particles alive, above 'maxParticles' ({values.MaxParticles}): then it sends fewer than 'rate'."));
            }

            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "create_particle_effect: '{0}' from preset {1}, shape {2}, rate {3}, burst {4}, material '{5}' ({6}) in the {7}, request {8}",
                ToolLog.Short(name), preset ?? "none", values.Shape, values.Rate, values.Burst, material.name, material.shader.name, pipeline.Label, context.RequestId));
            return new ParticleEffectResult
            {
                Object = new ObjectRef { Id = context.Objects.GetId(go), Name = go.name },
                Path = ScenePaths.Of(go.transform),
                Preset = preset?.Trim().ToLowerInvariant(),
                Material = material.name,
                Shader = material.shader.name,
                Duration = values.Duration,
                Loop = values.Loop,
                Rate = values.Rate,
                Burst = values.Burst,
                Lifetime = new ValueRange { Min = values.Lifetime.Min, Max = values.Lifetime.Max },
                Speed = new ValueRange { Min = values.Speed.Min, Max = values.Speed.Max },
                Size = new ValueRange { Min = values.Size.Min, Max = values.Size.Max },
                Colors = values.Colors.Select(ViewTarget.ColorText).ToList(),
                Shape = values.Shape.ToString().ToLowerInvariant(),
                Gravity = values.Gravity,
                MaxParticles = values.MaxParticles,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        [BridgeTool(
            "capture_particles",
            "Shows a particle effect as a grid of pictures, one for each moment of its time since it started, without starting the game. "
            + "The effect is simulated on a copy in a scene of its own, with a fixed random seed, so the scene, the effect and Undo are not changed and all moments show the same run. "
            + "Only the particle systems of the object and its children are copied: the pictures show nothing else of the scene, and references to other objects of the scene, "
            + "such as a mesh for the shape or planes for collisions, are left out. Without 'camera' a temporary camera frames the particles of all the moments and does not move between them; "
            + "'camera' gives the view of a camera of the scene. Tells how many particles are alive at each moment.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Edit)]
        public static ToolResult CaptureParticles(
            ToolContext context,
            [ToolParam("The object with a ParticleSystem, or one whose children have one. An object of an open scene.")] string target,
            [ToolParam("The moments in seconds since the effect started, from 1 to 9, each from 0 to 60. Default: [0.1, 0.5, 1].")] List<float>? times = null,
            [ToolParam("A camera of the scene, by id or scene path, for its view. Default: a temporary camera that frames the particles.")] string? camera = null,
            [ToolParam("The longer side of the whole picture in pixels, from 64 to 2048.")] int maxSize = DefaultSize)
        {
            ScreenshotTools.CheckSize(maxSize);
            ScreenshotTools.RequireGraphics();
            var root = context.Objects.Resolve<GameObject>(target);
            SceneAccess.RequireSceneObject(root, target);
            var moments = Moments(times);
            if (root.GetComponentsInChildren<ParticleSystem>(true).Length == 0)
            {
                throw Invalid($"'{target}' has no ParticleSystem, nor do its children.", "Give an object of an effect, or make one with create_particle_effect.");
            }

            var viewpoint = camera == null ? null : ScreenshotTools.FindCamera(context, camera);
            var aspect = viewpoint != null ? viewpoint.aspect : DefaultAspect;
            var full = SceneRenderer.Size(aspect, maxSize);
            var tile = GameSequence.TileSize(moments.Count, full.x, full.y, maxSize);
            var tiles = new List<(Color32[] Pixels, string Label)>();
            var counts = new List<int>();
            string? note = null;
            int systems;
            int dropped;

            // Whatever happens, the copy and its scene are gone at the end.
            using (var copy = ParticleCopy.Make(root))
            {
                systems = copy.Systems.Count;
                dropped = copy.Dropped;
                SceneRenderer.WithCamera(own =>
                {
                    if (viewpoint != null)
                    {
                        own.CopyFrom(viewpoint);
                        own.enabled = false;
                    }
                    else
                    {
                        Frame(own, copy, moments, aspect);
                    }

                    own.scene = copy.Scene;
                    for (var i = 0; i < moments.Count; i++)
                    {
                        counts.Add(copy.Simulate(moments[i]));
                        AfterSimulate?.Invoke(i);
                        var picture = SceneRenderer.Capture(own, tile.x, tile.y);
                        try
                        {
                            tiles.Add((picture.GetPixels32(), $"#{i + 1} t={moments[i].ToString("F2", CultureInfo.InvariantCulture)}s n={counts[i]}"));
                        }
                        finally
                        {
                            Object.DestroyImmediate(picture);
                        }
                    }

                    return 0;
                });
            }

            if (dropped > 0)
            {
                note = Text($"{dropped} references of the effect to other objects of the scene were left out of the copy: what they do is not in the pictures. ") + note;
            }

            if (counts.All(c => c == 0))
            {
                note += "No particle is alive at any of the moments: check 'rate', 'burst' and the lifetime of the particles.";
            }

            var png = GameSequence.ComposeGrid(tiles, tile.x, tile.y, out var size);
            var layout = GameSequence.Layout(moments.Count);
            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "capture_particles: '{0}', {1} systems, moments {2}, particles {3}, camera {4}, {5}x{6}, {7} references left out, request {8}",
                ToolLog.Short(root.name), systems, string.Join(" ", moments.Select(t => t.ToString("0.###", CultureInfo.InvariantCulture))), string.Join(" ", counts),
                viewpoint != null ? "'" + viewpoint.name + "'" : "temporary", size.x, size.y, dropped, context.RequestId));
            return ToolResult.Image(png, new ParticleCaptureInfo
            {
                Target = new ObjectRef { Id = context.Objects.GetId(root), Name = root.name },
                Moments = moments.Select((t, i) => new ParticleMoment { Index = i + 1, Time = t, Particles = counts[i] }).ToList(),
                Systems = systems,
                Columns = layout.x,
                Rows = layout.y,
                Width = size.x,
                Height = size.y,
                Camera = viewpoint != null ? viewpoint.name : null,
                Note = string.IsNullOrEmpty(note) ? null : note!.Trim()
            });
        }

        private static List<float> Moments(List<float>? times)
        {
            if (times == null || times.Count == 0)
            {
                return DefaultTimes.ToList();
            }

            Require(
                times.Count <= GameSequence.MaxCount,
                Text($"'times' has {times.Count} moments, and at most {GameSequence.MaxCount} fit into one picture."), "Call again for the other moments.");
            foreach (var time in times)
            {
                Require(
                    Finite(time) && time >= 0 && time <= MaxMoment,
                    Text($"The moment {time} s is outside of 0 to {MaxMoment} seconds."));
            }

            return times;
        }

        // The camera stays where it is for all the moments, and has the particles of each of them in the picture.
        private static void Frame(Camera own, ParticleCopy copy, List<float> moments, float aspect)
        {
            Bounds? all = null;
            foreach (var time in moments)
            {
                copy.Simulate(time);
                if (copy.Bounds() is { } bounds)
                {
                    all = ParticleCopy.Union(all, bounds);
                }
            }

            own.clearFlags = CameraClearFlags.SolidColor;
            own.backgroundColor = Background;
            SceneRenderer.Frame(own, all ?? new Bounds(copy.Root.transform.position, Vector3.one * 2), 0, DefaultPitch, aspect, false);
        }

        /// <summary>Writes the values into the modules of a new ParticleSystem.</summary>
        internal static void Apply(ParticleSystem system, ParticlePreset values)
        {
            // Unity changes the duration only of a stopped system.
            system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = system.main;
            main.duration = values.Duration;
            main.loop = values.Loop;
            main.startLifetime = Curve(values.Lifetime);
            main.startSpeed = Curve(values.Speed);
            main.startSize = Curve(values.Size);
            main.startColor = Color.white;
            main.gravityModifier = values.Gravity;
            main.maxParticles = values.MaxParticles;
            main.simulationSpace = values.World ? ParticleSystemSimulationSpace.World : ParticleSystemSimulationSpace.Local;
            main.startRotation = values.RandomRotation ? new ParticleSystem.MinMaxCurve(0, 2 * Mathf.PI) : new ParticleSystem.MinMaxCurve(0);

            var emission = system.emission;
            emission.enabled = true;
            emission.rateOverTime = values.Rate;
            emission.SetBursts(values.Burst > 0
                ? new[] { new ParticleSystem.Burst(0, new ParticleSystem.MinMaxCurve(values.Burst)) }
                : Array.Empty<ParticleSystem.Burst>());

            var shape = system.shape;
            shape.enabled = true;
            shape.shapeType = values.Shape switch
            {
                EffectShape.Sphere => ParticleSystemShapeType.Sphere,
                EffectShape.Box => ParticleSystemShapeType.Box,
                EffectShape.Circle => ParticleSystemShapeType.Circle,
                EffectShape.Edge => ParticleSystemShapeType.SingleSidedEdge,
                _ => ParticleSystemShapeType.Cone
            };
            shape.angle = values.Angle;
            shape.radius = values.Radius;
            shape.scale = values.BoxSize;
            // An edge already sends particles up, and a sphere all around.
            shape.rotation = values.Shape == EffectShape.Edge || values.Shape == EffectShape.Sphere ? Vector3.zero : values.Rotation;

            var colors = system.colorOverLifetime;
            colors.enabled = true;
            colors.color = new ParticleSystem.MinMaxGradient(Gradient(values.Colors));

            var sizes = system.sizeOverLifetime;
            sizes.enabled = !Mathf.Approximately(values.EndSize, 1);
            sizes.size = new ParticleSystem.MinMaxCurve(1, AnimationCurve.Linear(0, 1, 1, values.EndSize));
        }

        private static Gradient Gradient(Color[] colors)
        {
            var last = Math.Max(colors.Length - 1, 1);
            var gradient = new Gradient();
            gradient.SetKeys(
                colors.Select((c, i) => new GradientColorKey(c, (float)i / last)).ToArray(),
                colors.Select((c, i) => new GradientAlphaKey(c.a, (float)i / last)).ToArray());
            return gradient;
        }

        private static ParticleSystem.MinMaxCurve Curve((float Min, float Max) range)
        {
            return Mathf.Approximately(range.Min, range.Max) ? new ParticleSystem.MinMaxCurve(range.Min) : new ParticleSystem.MinMaxCurve(range.Min, range.Max);
        }

        /// <param name="zero">Whether 0 is allowed; otherwise the values must be above it.</param>
        /// <exception cref="ToolException">Not a number nor two of them in order.</exception>
        private static (float Min, float Max)? Range(string name, JToken? value, bool zero, float most)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            static bool IsNumber(JToken token) => token.Type == JTokenType.Integer || token.Type == JTokenType.Float;
            float min, max;
            if (IsNumber(value))
            {
                min = max = (float)value;
            }
            else if (value is JArray pair && pair.Count == 2 && pair.All(IsNumber))
            {
                min = (float)pair[0];
                max = (float)pair[1];
            }
            else
            {
                throw Invalid($"'{name}' must be a number or two numbers [min, max], got {ToolLog.Short(value.ToString(Formatting.None))}.");
            }

            var low = zero ? min >= 0 : min > 0;
            Require(
                low && max <= most && min <= max,
                Text($"'{name}' must be {(zero ? "from 0" : "above 0")} up to {most}, with min not above max; got {value.ToString(Formatting.None)}."));
            return (min, max);
        }

        /// <exception cref="ToolException">Not 1 to 8 colours.</exception>
        private static Color[]? Colors(JToken? value)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            if (!(value is JArray list) || list.Count < 1 || list.Count > MaxColors)
            {
                throw Invalid(
                    $"'colors' must be a list of 1 to {MaxColors} colours, got {ToolLog.Short(value.ToString(Formatting.None))}.",
                    "Such as [\"#FFE080\", \"#FF6000\", \"#40000000\"]: the last one with alpha 0 fades out.");
            }

            return list.Select((c, i) => ViewTarget.Color($"colors[{i}]", c)).ToArray();
        }

        // Not Enum.TryParse: it takes numbers and lists such as "cone, sphere".
        private static EffectShape Shape(string text)
        {
            foreach (EffectShape shape in Enum.GetValues(typeof(EffectShape)))
            {
                if (string.Equals(shape.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return shape;
                }
            }

            throw Invalid($"There is no shape '{text}'.", "Use cone, sphere, box, circle or edge.");
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static string Text(FormattableString text)
        {
            return FormattableString.Invariant(text);
        }

        private static void Require(bool condition, string message, string? hint = null)
        {
            if (!condition)
            {
                throw Invalid(message, hint);
            }
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }
    }

    /// <summary>
    /// The particle systems of an object and its children, copied into a preview scene of their own, where only the copy is simulated: the seed, the particles
    /// and the play state of the effect, Undo and the unsaved marks of the scenes stay as they are, whatever happens. No script is copied. Main thread only.
    /// </summary>
    internal sealed class ParticleCopy : IDisposable
    {
        private readonly Dictionary<Object, Object> _copies = new Dictionary<Object, Object>();
        private readonly List<ParticleSystem> _tops = new List<ParticleSystem>();
        private GameObject? _holder;

        private ParticleCopy()
        {
        }

        public Scene Scene { get; private set; }

        public GameObject Root { get; private set; } = null!;

        public List<ParticleSystem> Systems { get; } = new List<ParticleSystem>();

        /// <summary>References to objects of the scene that the copy does not have, and that are empty in it.</summary>
        public int Dropped { get; private set; }

        public static ParticleCopy Make(GameObject source)
        {
            var copy = new ParticleCopy();
            try
            {
                copy.Build(source);
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        /// <summary>Starts the copy anew and runs it on to the moment.</summary>
        /// <returns>The particles alive then.</returns>
        public int Simulate(float time)
        {
            foreach (var system in _tops)
            {
                system.Simulate(time, true, true, true);
            }

            return Systems.Sum(s => s.particleCount);
        }

        /// <summary>Where the particles are now, with their size; null when none is alive.</summary>
        public Bounds? Bounds()
        {
            Bounds? all = null;
            foreach (var system in Systems)
            {
                if (system.particleCount == 0)
                {
                    continue;
                }

                var particles = new ParticleSystem.Particle[system.particleCount];
                var count = system.GetParticles(particles);
                var main = system.main;
                var space = main.simulationSpace == ParticleSystemSimulationSpace.World ? Matrix4x4.identity
                    : main.simulationSpace == ParticleSystemSimulationSpace.Custom && main.customSimulationSpace != null ? main.customSimulationSpace.localToWorldMatrix
                    : LocalSpace(system);
                for (var i = 0; i < count; i++)
                {
                    var place = space.MultiplyPoint3x4(particles[i].position);
                    all = Union(all, new Bounds(place, particles[i].GetCurrentSize3D(system)));
                }
            }

            return all;
        }

        // Where Unity draws the particles of a system that simulates in its local space: which scales count depends on its scaling mode.
        private static Matrix4x4 LocalSpace(ParticleSystem system)
        {
            var transform = system.transform;
            var mode = system.main.scalingMode;
            return mode == ParticleSystemScalingMode.Hierarchy
                ? transform.localToWorldMatrix
                : Matrix4x4.TRS(transform.position, transform.rotation, mode == ParticleSystemScalingMode.Local ? transform.localScale : Vector3.one);
        }

        public static Bounds Union(Bounds? all, Bounds next)
        {
            if (all is { } sum)
            {
                sum.Encapsulate(next);
                return sum;
            }

            return next;
        }

        public void Dispose()
        {
            if (_holder != null)
            {
                Object.DestroyImmediate(_holder);
            }

            if (Scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(Scene);
            }
        }

        private void Build(GameObject source)
        {
            Scene = EditorSceneManager.NewPreviewScene();

            // Nothing starts below an inactive object, so the copy is complete when it wakes up.
            _holder = NewObject("Playwarden Particles", null);
            _holder.SetActive(false);
            // The parents as one object: the copy keeps its own transform, so that each scaling mode takes the same scales as in the scene.
            var parents = NewObject("Parents", _holder.transform).transform;
            if (source.transform.parent is { } above && above != null)
            {
                parents.SetPositionAndRotation(above.position, above.rotation);
                parents.localScale = above.lossyScale;
            }

            Root = CopyTree(source.transform, parents).gameObject;
            Root.SetActive(true);

            foreach (var copy in Systems)
            {
                Redirect(copy);
                Redirect(copy.GetComponent<ParticleSystemRenderer>());

                // The same run at every moment, and the seed of the effect is not touched.
                copy.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                copy.useAutoRandomSeed = false;
            }

            _tops.AddRange(Systems.Where(s => s.transform == Root.transform || s.transform.parent.GetComponentInParent<ParticleSystem>(true) == null));
            _holder.SetActive(true);
        }

        private GameObject NewObject(string name, Transform? parent)
        {
            // Created this way it is in no open scene, not even for a moment.
            var go = EditorUtility.CreateGameObjectWithHideFlags(name, HideFlags.HideAndDontSave);
            SceneManager.MoveGameObjectToScene(go, Scene);
            if (parent != null)
            {
                go.transform.SetParent(parent, false);
            }

            return go;
        }

        private Transform CopyTree(Transform source, Transform parent)
        {
            var go = NewObject(source.name, parent);
            go.layer = source.gameObject.layer;
            go.SetActive(source.gameObject.activeSelf);
            var copy = go.transform;
            copy.localPosition = source.localPosition;
            copy.localRotation = source.localRotation;
            copy.localScale = source.localScale;
            _copies[source] = copy;
            _copies[source.gameObject] = go;
            if (source.TryGetComponent<ParticleSystem>(out var system))
            {
                var made = go.AddComponent<ParticleSystem>();
                EditorUtility.CopySerialized(system, made);
                _copies[system] = made;
                Systems.Add(made);
                if (source.TryGetComponent<ParticleSystemRenderer>(out var renderer))
                {
                    var drawn = go.GetComponent<ParticleSystemRenderer>();
                    EditorUtility.CopySerialized(renderer, drawn);
                    _copies[renderer] = drawn;
                }
            }

            foreach (Transform child in source)
            {
                CopyTree(child, copy);
            }

            return copy;
        }

        // A sub-emitter of the copy is the copy of the other system, never the system in the scene, which would be simulated too.
        private void Redirect(Object? copy)
        {
            if (copy == null)
            {
                return;
            }

            using var serialized = new SerializedObject(copy);
            var property = serialized.GetIterator();
            while (property.Next(true))
            {
                if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_GameObject"
                    || !(property.objectReferenceValue is { } value) || value == null || EditorUtility.IsPersistent(value) || !(value is Component || value is GameObject))
                {
                    continue;
                }

                if (_copies.TryGetValue(value, out var other))
                {
                    property.objectReferenceValue = other;
                }
                else
                {
                    property.objectReferenceValue = null;
                    Dropped++;
                }
            }

            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
