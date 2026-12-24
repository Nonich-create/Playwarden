#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityAiBridge.Tools
{
    /// <summary>How a surface looks, in words that mean the same in every Render Pipeline. What is not given stays as it is.</summary>
    public sealed class SurfaceSpec
    {
        [ToolParam("The colour, \"#3366FF80\" or {r, g, b, a} from 0 to 1; it multiplies the texture. Its alpha shows only with 'transparent' or 'alphaClip'.")]
        public JToken? Color { get; set; }

        [ToolParam("The main texture: an asset path or a guid.")]
        public string? Texture { get; set; }

        [ToolParam("From 0, not a metal, to 1, a metal.")]
        public float? Metallic { get; set; }

        [ToolParam("From 0, rough, to 1, a mirror.")]
        public float? Smoothness { get; set; }

        [ToolParam("The normal map: an asset path or a guid of a texture that is imported as a normal map.")]
        public string? NormalMap { get; set; }

        [ToolParam("The colour that the surface gives off by itself, in the form of 'color', as it should be seen; black turns it off. It does not light other objects until light is baked.")]
        public JToken? Emission { get; set; }

        [ToolParam("How many times brighter than 'emission' the light is; above 1 it can glow with a bloom effect. Default: 1. Only together with 'emission'.")]
        public float? EmissionIntensity { get; set; }

        [ToolParam("True: the alpha of the colour and the texture makes it see-through. False: opaque.")]
        public bool? Transparent { get; set; }

        [ToolParam("Cuts out the pixels whose alpha is below this, from 0 to 1, as for leaves or a fence; 0 turns it off.")]
        public float? AlphaClip { get; set; }

        [ToolParam("How many times the main texture repeats along {x, y}.")]
        public Vector2? Tiling { get; set; }
    }

    /// <summary>
    /// Translates <see cref="SurfaceSpec"/> and exact shader properties into one change of a material. Everything is checked when it is made.
    /// Keywords, blending and queues follow from the properties: the Inspector class of the shader sets them, as when the user changes the
    /// material, so that they stay when it looks at the material again.
    /// </summary>
    internal sealed class SurfaceMapper
    {
        private const string StandardMode = "_Mode";
        private const int FirstTransparentQueue = 2501;
        private const int CutoutQueue = (int)RenderQueue.AlphaTest;

        // The modes of the Standard shaders.
        private const int Opaque = 0;
        private const int Cutout = 1;
        private const int Transparent = 3;

        private static readonly string[] EmissionNames = { "_EmissionColor", "_EmissiveColor" };
        private static readonly string[] CutoffNames = { "_AlphaCutoff", "_Cutoff" };
        private static readonly string[] ClipNames = { "_AlphaCutoffEnable", "_AlphaClip" };

        private readonly Shader _shader;
        private readonly List<ShaderWrite> _writes = new List<ShaderWrite>();
        private readonly HashSet<string> _exact = new HashSet<string>(StringComparer.Ordinal);
        private string? _tiledTexture;
        private Vector2 _tiling;
        private int? _queue;

        private SurfaceMapper(Shader shader)
        {
            _shader = shader;
        }

        public bool IsEmpty => _writes.Count == 0 && _tiledTexture == null;

        /// <summary>What the agent should know of the values, although they are possible.</summary>
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>Which words of <see cref="SurfaceSpec"/> the shader understands, with the property that each of them sets.</summary>
        public static Dictionary<string, string> WordsOf(Shader shader)
        {
            var words = new Dictionary<string, string>();
            void Add(string word, string? property)
            {
                if (property != null)
                {
                    words[word] = property;
                }
            }

            var mode = First(shader, "_Surface", "_SurfaceType", StandardMode);
            var isCutout = shader.renderQueue >= CutoutQueue && shader.renderQueue < FirstTransparentQueue;
            Add("color", Marked(shader, ShaderPropertyFlags.MainColor) ?? First(shader, "_BaseColor", "_UnlitColor", "_Color", "_TintColor"));
            Add("texture", Marked(shader, ShaderPropertyFlags.MainTexture) ?? First(shader, "_BaseMap", "_BaseColorMap", "_UnlitColorMap", "_MainTex"));
            Add("metallic", First(shader, "_Metallic"));
            Add("smoothness", First(shader, "_Smoothness", "_Glossiness"));
            Add("normalMap", First(shader, "_BumpMap", "_NormalMap"));
            Add("emission", First(shader, EmissionNames));
            Add("transparent", mode);
            Add("alphaClip", First(shader, ClipNames) ?? (mode == StandardMode || isCutout ? First(shader, CutoffNames) : null));
            Add("tiling", words.TryGetValue("texture", out var texture) ? texture : null);
            return words;
        }

        /// <param name="material">The material as it is. It is not changed.</param>
        /// <exception cref="ToolException">A value is wrong, or the shader has no property for it.</exception>
        public static SurfaceMapper Plan(
            ToolContext context, Material material, SurfaceSpec? surface, Dictionary<string, JToken?>? properties, string litShader, ColorSpace colorSpace)
        {
            var plan = new SurfaceMapper(material.shader);
            if (surface != null)
            {
                plan.AddSurface(context, material, surface, litShader, colorSpace);
            }

            if (properties != null)
            {
                foreach (var write in ShaderProperties.Parse(context, material.shader, properties))
                {
                    // The exact name wins over the word.
                    plan._writes.RemoveAll(w => w.Name == write.Name);
                    plan._writes.Add(write);
                    plan._exact.Add(write.Name);
                }
            }

            return plan;
        }

        /// <returns>What came out differently than it was asked for.</returns>
        public List<string> Apply(Material material)
        {
            _writes.ForEach(w => w.Apply(material));
            if (_tiledTexture != null)
            {
                material.SetTextureScale(_tiledTexture, _tiling);
            }

            if (_queue is { } queue)
            {
                material.renderQueue = queue;
            }

            foreach (var write in _writes.Where(w => Array.IndexOf(EmissionNames, w.Name) >= 0))
            {
                // The Inspector classes turn the emission off as long as the material says that it gives no light.
                var present = material.globalIlluminationFlags & MaterialGlobalIlluminationFlags.AnyEmissive;
                material.globalIlluminationFlags = ((Color)write.Value!).maxColorComponent <= 0 ? MaterialGlobalIlluminationFlags.EmissiveIsBlack
                    : present != 0 ? present
                    : MaterialGlobalIlluminationFlags.BakedEmissive;
            }

            var asked = _exact.ToDictionary(name => name, name => ShaderProperties.Read(material, _shader.FindPropertyIndex(name)));
            Validate(material);
            return asked.Where(a => !JToken.DeepEquals(a.Value, ShaderProperties.Read(material, _shader.FindPropertyIndex(a.Key))))
                .Select(a => $"'{a.Key}' does not have the given value: the Inspector class of the shader derives it from other properties, as it would on the next change by the user. "
                             + "Use 'surface' or those other properties.")
                .ToList();
        }

        /// <summary>Derives keywords, blending, queue and passes from the properties, as the Inspector does after each change.</summary>
        public static void Validate(Material material)
        {
            // The switches that a shader declares with [Toggle] and the like.
            MaterialEditor.ApplyMaterialPropertyDrawers(material);
            var editor = (MaterialEditor)UnityEditor.Editor.CreateEditor(material, typeof(MaterialEditor));
            try
            {
                // Null for a shader without a class of its own: its properties are all that there is.
                editor.customShaderGUI?.ValidateMaterial(material);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(editor);
            }
        }

        private void AddSurface(ToolContext context, Material material, SurfaceSpec surface, string litShader, ColorSpace colorSpace)
        {
            CheckValues(surface);
            var color = ColorValue("color", surface.Color, null);
            var emission = ColorValue("emission", surface.Emission, "Use 'emissionIntensity' for a brighter light.");
            var words = WordsOf(_shader);
            var missing = new List<string>();
            string? Property(string word, bool isGiven)
            {
                if (!isGiven)
                {
                    return null;
                }

                if (words.TryGetValue(word, out var property))
                {
                    return property;
                }

                missing.Add(word);
                return null;
            }

            if (Property("color", color != null) is { } colored)
            {
                _writes.Add(new ShaderWrite(colored, ShaderPropertyType.Color, color!.Value));
            }

            if (Property("texture", surface.Texture != null) is { } texture)
            {
                _writes.Add(TextureWrite(context, texture, surface.Texture!, "texture"));
                if (_shader.name.IndexOf("sprite", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Warnings.Add("A SpriteRenderer shows the picture of its own sprite instead of 'texture'.");
                }
            }

            if (Property("metallic", surface.Metallic != null) is { } metallic)
            {
                AddNumber(metallic, surface.Metallic!.Value);
                foreach (var map in new[] { "_MetallicGlossMap", "_MaskMap" }.Where(m => material.HasTexture(m) && material.GetTexture(m) != null))
                {
                    Warnings.Add($"The material has a texture in '{map}', which the shader uses instead of 'metallic'. Set that property to null to use the number.");
                }
            }

            if (Property("smoothness", surface.Smoothness != null) is { } smoothness)
            {
                AddNumber(smoothness, surface.Smoothness!.Value);
                if (smoothness == "_Glossiness" && First(_shader, "_GlossMapScale") is { } scale)
                {
                    // What the Standard shaders use when the metallic texture is set.
                    AddNumber(scale, surface.Smoothness.Value);
                }
            }

            if (Property("normalMap", surface.NormalMap != null) is { } normal)
            {
                var write = TextureWrite(context, normal, surface.NormalMap!, "normalMap");
                _writes.Add(write);
                var path = AssetDatabase.GetAssetPath((Texture)write.Value!);
                if (AssetImporter.GetAtPath(path) is TextureImporter importer && importer.textureType != TextureImporterType.NormalMap)
                {
                    Warnings.Add($"The texture '{path}' is not imported as a normal map, so the surface will look wrong. Change it with set_import_settings.");
                }
            }

            if (Property("emission", emission != null) is { } shining)
            {
                _writes.Add(new ShaderWrite(shining, ShaderPropertyType.Color, EmissionValue(shining, emission!.Value, surface.EmissionIntensity ?? 1, colorSpace)));
                if (First(_shader, "_UseEmissiveIntensity") is { } separate)
                {
                    // Otherwise HDRP makes the colour from two other properties.
                    AddNumber(separate, 0);
                }
            }

            if (Property("tiling", surface.Tiling != null) is { } tiled)
            {
                _tiledTexture = tiled;
                _tiling = surface.Tiling!.Value;
            }

            if (words.TryGetValue("transparent", out var mode) && mode == StandardMode)
            {
                AddStandardMode(material, surface);
            }
            else if (surface.Transparent is { } transparent)
            {
                if (mode != null)
                {
                    AddNumber(mode, transparent ? 1 : 0);
                }
                else if (transparent != _shader.renderQueue >= FirstTransparentQueue)
                {
                    // Shaders such as those of sprites are always the one or the other.
                    missing.Add("transparent");
                }
            }

            if (Property("alphaClip", surface.AlphaClip != null) is { } clip)
            {
                var isSwitch = Array.IndexOf(ClipNames, clip) >= 0;
                if (isSwitch)
                {
                    AddNumber(clip, surface.AlphaClip > 0 ? 1 : 0);
                }

                // Turned off by a switch or a mode, the threshold may stay for the next time.
                if ((surface.AlphaClip > 0 || (!isSwitch && mode != StandardMode)) && First(_shader, CutoffNames) is { } cutoff)
                {
                    AddNumber(cutoff, surface.AlphaClip!.Value);
                }
            }

            if (missing.Count > 0)
            {
                throw ShaderProperties.Missing(
                    _shader, $"no property for {string.Join(", ", missing.Select(m => $"'{m}'"))} of 'surface'",
                    (words.Count > 0 ? $"Of 'surface' it has: {string.Join(", ", words.Keys)}. " : "") + (_shader.name != litShader ? $"'{litShader}' has all of them." : ""));
            }
        }

        private void AddStandardMode(Material material, SurfaceSpec surface)
        {
            if (surface.Transparent == true && surface.AlphaClip > 0)
            {
                throw Invalid($"The shader '{_shader.name}' can be either transparent or cut out, not both.", "Give only one of 'transparent' and 'alphaClip'.");
            }

            var now = Mathf.RoundToInt(material.GetFloat(StandardMode));
            var wanted = surface.AlphaClip > 0 ? Cutout
                : surface.Transparent == true ? (now > Cutout ? now : Transparent)
                : surface.AlphaClip != null && now == Cutout ? Opaque
                : surface.Transparent == false && now != Cutout ? Opaque
                : now;
            if (wanted != now)
            {
                AddNumber(StandardMode, wanted);
                // The class of the shader keeps a queue that the user may have chosen, but this one was for the old mode.
                _queue = wanted == Opaque ? -1 : wanted == Cutout ? CutoutQueue : (int)RenderQueue.Transparent;
            }
        }

        private static void CheckValues(SurfaceSpec surface)
        {
            foreach (var (name, value) in new[] { ("metallic", surface.Metallic), ("smoothness", surface.Smoothness), ("alphaClip", surface.AlphaClip) })
            {
                if (value is { } number && !(number >= 0 && number <= 1))
                {
                    throw Invalid(FormattableString.Invariant($"'{name}' must be from 0 to 1, got {number}."));
                }
            }

            if (surface.EmissionIntensity is { } intensity)
            {
                if (surface.Emission == null || surface.Emission.Type == JTokenType.Null)
                {
                    throw Invalid("'emissionIntensity' needs 'emission'.");
                }

                if (!(intensity >= 0) || float.IsInfinity(intensity))
                {
                    throw Invalid(FormattableString.Invariant($"'emissionIntensity' must be 0 or more, got {intensity}."));
                }
            }

            if (surface.Tiling is { } tiling && (float.IsNaN(tiling.x + tiling.y) || float.IsInfinity(tiling.x + tiling.y)))
            {
                throw Invalid("'tiling' must be two numbers.");
            }
        }

        private static Color? ColorValue(string word, JToken? value, string? hint)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            var color = ShaderProperties.ParseColor(word, value);
            return Enumerable.Range(0, 4).All(i => color[i] >= 0 && color[i] <= 1) ? color : throw Invalid($"The parts of '{word}' must be from 0 to 1.", hint);
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.", hint);
        }

        private ShaderWrite TextureWrite(ToolContext context, string property, string reference, string word)
        {
            return new ShaderWrite(
                property, ShaderPropertyType.Texture, ShaderProperties.LoadTexture(context, _shader, _shader.FindPropertyIndex(property), reference, $"'{word}'"));
        }

        private void AddNumber(string property, float value)
        {
            var type = _shader.GetPropertyType(_shader.FindPropertyIndex(property));
            _writes.Add(new ShaderWrite(property, type, type == ShaderPropertyType.Int ? Mathf.RoundToInt(value) : (object)value));
        }

        // Unity converts a colour for a project with Linear colours, except in a property that is marked as HDR.
        private Color EmissionValue(string property, Color seen, float intensity, ColorSpace colorSpace)
        {
            var isHdr = (_shader.GetPropertyFlags(_shader.FindPropertyIndex(property)) & ShaderPropertyFlags.HDR) != 0;
            var color = (isHdr && colorSpace == ColorSpace.Linear ? seen.linear : seen) * intensity;
            color.a = 1;
            return color;
        }

        private static string? Marked(Shader shader, ShaderPropertyFlags flag)
        {
            return Enumerable.Range(0, shader.GetPropertyCount()).Where(i => (shader.GetPropertyFlags(i) & flag) != 0).Select(shader.GetPropertyName).FirstOrDefault();
        }

        private static string? First(Shader shader, params string[] names)
        {
            return names.FirstOrDefault(n => shader.FindPropertyIndex(n) >= 0);
        }
    }
}
