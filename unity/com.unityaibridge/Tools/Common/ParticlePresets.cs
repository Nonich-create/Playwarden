#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>The shapes from which create_particle_effect lets particles start.</summary>
    internal enum EffectShape
    {
        Cone,
        Sphere,
        Box,
        Circle,
        Edge
    }

    /// <summary>The values of the modules of a ParticleSystem that an effect is made of; a new one has those of a new ParticleSystem of Unity.</summary>
    internal sealed class ParticlePreset
    {
        public float Duration { get; set; } = 5;

        public bool Loop { get; set; } = true;

        /// <summary>Particles per second.</summary>
        public float Rate { get; set; } = 10;

        /// <summary>Particles all at once at the start of each cycle; 0 is none.</summary>
        public int Burst { get; set; }

        /// <summary>Seconds; a particle gets a random value between the two.</summary>
        public (float Min, float Max) Lifetime { get; set; } = (5, 5);

        /// <summary>Metres per second.</summary>
        public (float Min, float Max) Speed { get; set; } = (5, 5);

        /// <summary>Metres.</summary>
        public (float Min, float Max) Size { get; set; } = (1, 1);

        /// <summary>The colour over the lifetime of a particle, evenly spread; one colour is the same for the whole life.</summary>
        public Color[] Colors { get; set; } = { Color.white };

        public EffectShape Shape { get; set; } = EffectShape.Cone;

        /// <summary>Of a cone, degrees.</summary>
        public float Angle { get; set; } = 25;

        /// <summary>Of a cone, sphere, circle and edge.</summary>
        public float Radius { get; set; } = 1;

        /// <summary>Of a box.</summary>
        public Vector3 BoxSize { get; set; } = Vector3.one;

        /// <summary>Of the shape, Euler angles in degrees: the way a cone or a box sends particles. Default: up, as in a ParticleSystem from the menu of Unity.</summary>
        public Vector3 Rotation { get; set; } = new Vector3(-90, 0, 0);

        /// <summary>A share of the gravity of the physics: 1 falls as an object, below 0 rises.</summary>
        public float Gravity { get; set; }

        public int MaxParticles { get; set; } = 1000;

        /// <summary>How big a particle is at the end of its life against its start; 1 keeps the size.</summary>
        public float EndSize { get; set; } = 1;

        /// <summary>Particles start turned at random: smoke, dust.</summary>
        public bool RandomRotation { get; set; }

        /// <summary>Particles are drawn stretched along their way: sparks, rain.</summary>
        public bool Stretched { get; set; }

        /// <summary>Particles stay where they were born when the object moves.</summary>
        public bool World { get; set; }

        public ParticlePreset Copy()
        {
            var copy = (ParticlePreset)MemberwiseClone();
            copy.Colors = (Color[])Colors.Clone();
            return copy;
        }
    }

    /// <summary>The effects that create_particle_effect makes by name.</summary>
    internal static class ParticlePresets
    {
        private static readonly Dictionary<string, ParticlePreset> All = new Dictionary<string, ParticlePreset>(StringComparer.OrdinalIgnoreCase)
        {
            ["sparks"] = new ParticlePreset
            {
                Duration = 1, Rate = 40, Lifetime = (0.3f, 0.6f), Speed = (4, 8), Size = (0.05f, 0.1f),
                Colors = new[] { Rgba("#FFF4C0FF"), Rgba("#FFA020FF"), Rgba("#FF400000") },
                Shape = EffectShape.Cone, Angle = 25, Radius = 0.05f, Gravity = 1, MaxParticles = 200, EndSize = 0.5f, Stretched = true, World = true
            },
            ["smoke"] = new ParticlePreset
            {
                Duration = 5, Rate = 8, Lifetime = (3, 5), Speed = (0.4f, 1), Size = (0.8f, 1.2f),
                Colors = new[] { Rgba("#80808000"), Rgba("#808080A0"), Rgba("#60606000") },
                Shape = EffectShape.Cone, Angle = 15, Radius = 0.3f, Gravity = -0.05f, MaxParticles = 100, EndSize = 3, RandomRotation = true, World = true
            },
            ["fire"] = new ParticlePreset
            {
                Duration = 2, Rate = 30, Lifetime = (0.6f, 1), Speed = (1, 2), Size = (0.4f, 0.7f),
                Colors = new[] { Rgba("#FFE080FF"), Rgba("#FF7020FF"), Rgba("#C0200000") },
                Shape = EffectShape.Cone, Angle = 10, Radius = 0.25f, Gravity = -0.2f, MaxParticles = 100, EndSize = 0.2f, RandomRotation = true, World = true
            },
            ["dust"] = new ParticlePreset
            {
                Duration = 5, Rate = 6, Lifetime = (4, 6), Speed = (0.05f, 0.2f), Size = (0.05f, 0.15f),
                Colors = new[] { Rgba("#D8C8A000"), Rgba("#D8C8A0B0"), Rgba("#D8C8A000") },
                // The box is turned up with the shape: 4 by 4 metres on the ground and 2 high.
                Shape = EffectShape.Box, BoxSize = new Vector3(4, 4, 2), MaxParticles = 100, RandomRotation = true
            },
            ["explosion"] = new ParticlePreset
            {
                Duration = 1, Loop = false, Rate = 0, Burst = 60, Lifetime = (0.5f, 1), Speed = (4, 10), Size = (0.3f, 0.8f),
                Colors = new[] { Rgba("#FFFFE0FF"), Rgba("#FF8020FF"), Rgba("#40404000") },
                Shape = EffectShape.Sphere, Radius = 0.2f, Gravity = 0.3f, MaxParticles = 100, EndSize = 1.5f, RandomRotation = true, World = true
            },
            ["magic"] = new ParticlePreset
            {
                Duration = 2, Rate = 20, Lifetime = (1, 2), Speed = (0.3f, 1), Size = (0.05f, 0.15f),
                Colors = new[] { Rgba("#80FFFFFF"), Rgba("#A060FFFF"), Rgba("#FF40FF00") },
                Shape = EffectShape.Circle, Radius = 0.5f, Gravity = -0.1f, MaxParticles = 150, EndSize = 0.3f, World = true
            },
            ["rain"] = new ParticlePreset
            {
                // A flat box high up that sends the drops down.
                Duration = 1, Rate = 300, Lifetime = (1, 1.5f), Speed = (8, 10), Size = (0.02f, 0.04f),
                Colors = new[] { Rgba("#A0C0FFA0"), Rgba("#A0C0FF60") },
                Shape = EffectShape.Box, BoxSize = new Vector3(10, 10, 0.1f), Rotation = new Vector3(90, 0, 0), Gravity = 1, MaxParticles = 1000, Stretched = true, World = true
            }
        };

        /// <returns>A copy to change; null for a name that is not a preset.</returns>
        public static ParticlePreset? Find(string name)
        {
            return All.TryGetValue(name.Trim(), out var preset) ? preset.Copy() : null;
        }

        private static Color Rgba(string html)
        {
            return ColorUtility.TryParseHtmlString(html, out var color) ? color : throw new ArgumentException(html);
        }

        /// <summary>For texts: the names of the presets.</summary>
        public static string List()
        {
            return string.Join(", ", All.Keys);
        }
    }
}
