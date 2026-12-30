#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    public enum RenderPipelineKind
    {
        BuiltIn,
        URP,
        HDRP,

        /// <summary>A pipeline that the project has written itself.</summary>
        Custom
    }

    /// <summary>
    /// The Render Pipeline that draws now, and which shaders it can draw. The packages of the pipelines are optional, so they are known
    /// only by what the core of Unity says about them: the tag of their shaders and the serialized fields of their asset. Main thread only.
    /// </summary>
    internal sealed class PipelineInfo
    {
        private const string UrpTag = "UniversalPipeline";
        private const string HdrpTag = "HDRenderPipeline";
        private const string BuiltInParticleMaterial = "Default-ParticleSystem.mat";
        private const string UrpParticleMaterial = "Packages/com.unity.render-pipelines.universal/Runtime/Materials/ParticlesUnlit.mat";

        // The names of the passes that each pipeline draws, in lower case: Unity changes the case of some of them.
        private static readonly string[] BuiltInPasses = { "", "always", "forwardbase", "deferred", "prepassbase", "vertex", "vertexlm", "vertexlmrgbm" };
        private static readonly string[] UrpPasses = { "", "srpdefaultunlit", "universalforward", "universalforwardonly" };
        private static readonly string[] Urp2DPasses = { "", "srpdefaultunlit", "universal2d" };
        private static readonly string[] HdrpPasses = { "", "srpdefaultunlit", "forward", "forwardonly", "gbuffer" };

        private static readonly ShaderTagId PipelineTag = new ShaderTagId("RenderPipeline");
        private static readonly ShaderTagId LightModeTag = new ShaderTagId("LightMode");

        private readonly string _tag;

        private PipelineInfo(RenderPipelineKind kind, RenderPipelineAsset? asset, string tag, Object? rendererData, ColorSpace colorSpace)
        {
            Kind = kind;
            Asset = asset;
            _tag = tag;
            RendererData = rendererData;
            Renderer = rendererData != null ? RendererName(rendererData) : null;
            ColorSpace = colorSpace;
        }

        public RenderPipelineKind Kind { get; }

        public RenderPipelineAsset? Asset { get; }

        /// <summary>The class of the default renderer of URP without 'Data', such as UniversalRenderer or Renderer2D; null for other pipelines.</summary>
        public string? Renderer { get; }

        /// <summary>The asset of that renderer.</summary>
        public Object? RendererData { get; }

        public ColorSpace ColorSpace { get; }

        public bool Is2D => Renderer == "Renderer2D";

        /// <summary>For texts: URP with Renderer2D.</summary>
        public string Label => Kind == RenderPipelineKind.BuiltIn ? "Built-in Render Pipeline" : Renderer == null ? Kind.ToString() : $"{Kind} with {Renderer}";

        public string LitName => Kind switch
        {
            RenderPipelineKind.URP => "Universal Render Pipeline/Lit",
            RenderPipelineKind.HDRP => "HDRP/Lit",
            _ => "Standard"
        };

        public string SpriteName => Kind == RenderPipelineKind.URP ? "Universal Render Pipeline/2D/Sprite-Lit-Default" : "Sprites/Default";

        /// <summary>The asset of the quality level goes before that of the Graphics settings, as Unity itself decides.</summary>
        public static PipelineInfo Current()
        {
            var asset = GraphicsSettings.currentRenderPipeline;
            if (asset == null)
            {
                return new PipelineInfo(RenderPipelineKind.BuiltIn, null, "", null, PlayerSettings.colorSpace);
            }

            var tag = asset.renderPipelineShaderTag ?? "";
            var kind = tag == UrpTag ? RenderPipelineKind.URP : tag == HdrpTag ? RenderPipelineKind.HDRP : RenderPipelineKind.Custom;
            return new PipelineInfo(kind, asset, tag, kind == RenderPipelineKind.URP ? RendererDataOf(asset) : null, PlayerSettings.colorSpace);
        }

        public string UnlitName(bool hasTexture = false, bool isTransparent = false)
        {
            return Kind switch
            {
                RenderPipelineKind.URP => "Universal Render Pipeline/Unlit",
                RenderPipelineKind.HDRP => "HDRP/Unlit",
                // Each of these shaders can do one thing only.
                _ => !hasTexture ? "Unlit/Color" : isTransparent ? "Unlit/Transparent" : "Unlit/Texture"
            };
        }

        /// <summary>The shader for a material when none is named: for sprites in a 2D project, otherwise that of the pipeline.</summary>
        public Shader DefaultShader()
        {
            var own = Asset != null && !Is2D ? Asset.defaultShader : null;
            return own != null ? own : Find(Is2D ? SpriteName : LitName);
        }

        /// <summary>
        /// The material that the pipeline has for particles: an asset, so a prefab keeps it, which a material made in memory would not.
        /// </summary>
        /// <exception cref="ToolException">The pipeline has none, or cannot draw it. Nothing was changed.</exception>
        public Material ParticleMaterial()
        {
            // Renderer2D names its material for sprites, which has no picture of a particle, but draws the one that URP has for its other renderers.
            var own = Is2D ? AssetDatabase.LoadAssetAtPath<Material>(UrpParticleMaterial) : null;
            return RequireParticleMaterial(
                own != null ? own : Asset != null ? Asset.defaultParticleMaterial : AssetDatabase.GetBuiltinExtraResource<Material>(BuiltInParticleMaterial));
        }

        /// <summary>The checks of <see cref="ParticleMaterial"/> on the material that the pipeline gave.</summary>
        /// <exception cref="ToolException">There is none, or the pipeline cannot draw it.</exception>
        internal Material RequireParticleMaterial(Material? material)
        {
            const string Hint = "Make the effect by hand: create_game_object, add_component ParticleSystem, then set_component_property on 'm_Materials' of its "
                + "ParticleSystemRenderer with a material for particles of the project.";
            if (material == null || material.shader == null)
            {
                throw new ToolException(ToolErrorCodes.WrongPipelineShader, $"The {Label} has no default material for particles. Nothing was changed.", Hint);
            }

            if (ParticleObjection(material.shader) is { } objection)
            {
                throw new ToolException(ToolErrorCodes.WrongPipelineShader, $"The default material for particles '{material.name}': {objection} Nothing was changed.", Hint);
            }

            return material;
        }

        /// <returns>Why particles with the shader would not be drawn as particles of this pipeline; null when they would.</returns>
        public string? ParticleObjection(Shader shader)
        {
            if (ShaderUtil.ShaderHasError(shader))
            {
                return $"the shader '{shader.name}' does not compile, so particles with it would be magenta.";
            }

            if (Objection(shader) is { } objection)
            {
                return objection;
            }

            // The shaders for particles of Unity and of the pipelines all have it in their names, such as Particles/Standard Unlit.
            return shader.name.IndexOf("Particle", StringComparison.OrdinalIgnoreCase) < 0 ? $"the shader '{shader.name}' is not one for particles." : null;
        }

        /// <exception cref="ToolException">The package of the pipeline has no such shader.</exception>
        public Shader Find(string name)
        {
            var shader = Shader.Find(name);
            return shader != null
                ? shader
                : throw new ToolException(
                    ToolErrorCodes.ObjectNotFound, $"The shader '{name}' of the {Label} is not in the project.", "Name another shader; find_assets with type Shader lists those of the project.");
        }

        /// <exception cref="ToolException">The shader is broken, or the pipeline would draw it in magenta.</exception>
        public void RequireFits(Shader shader)
        {
            if (ShaderUtil.ShaderHasError(shader))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The shader '{shader.name}' does not compile, so everything with it is drawn in magenta. Nothing was changed.", "Its errors are in its Inspector. Choose another shader.");
            }

            if (Objection(shader) is { } objection)
            {
                throw new ToolException(ToolErrorCodes.WrongPipelineShader, objection + " Nothing was changed.", $"Use '{Counterpart(shader)}', or leave 'shader' out.");
            }
        }

        /// <summary>The shader of this pipeline for the same kind of surface.</summary>
        public string Counterpart(Shader shader)
        {
            return shader.name.IndexOf("sprite", StringComparison.OrdinalIgnoreCase) >= 0 ? SpriteName
                : shader.name.IndexOf("unlit", StringComparison.OrdinalIgnoreCase) >= 0 ? UnlitName()
                : LitName;
        }

        /// <returns>Why the pipeline cannot draw the shader; null when it can.</returns>
        public string? Objection(Shader shader)
        {
            if (Chosen(shader) is { } chosen && (chosen.IsTagged || chosen.Modes.Any(Drawn().Contains)))
            {
                return null;
            }

            return $"The project uses the {Label}, which cannot draw the shader '{shader.name}'{MadeFor(shader)}: objects with it would be magenta.";
        }

        /// <returns>What the 2D renderer does with a shader that URP can draw in general; null when there is nothing to say.</returns>
        public string? Remark(Shader shader)
        {
            if (!Is2D || !(Chosen(shader) is { } chosen))
            {
                return null;
            }

            return !chosen.Modes.Any(Urp2DPasses.Contains) ? $"The 2D renderer of the project does not draw the shader '{shader.name}': it has no pass for it. Use '{SpriteName}'."
                : chosen.Modes.Contains("universalforward") && !chosen.Modes.Contains("normalsrendering")
                    ? $"The 2D renderer of the project draws the shader '{shader.name}' flat, without any light: metallic, smoothness, normal map and emission do not show. Light2D lights only materials such as '{SpriteName}'."
                : null;
        }

        private string[] Drawn()
        {
            return Kind switch
            {
                RenderPipelineKind.BuiltIn => BuiltInPasses,
                RenderPipelineKind.URP => UrpPasses.Concat(Urp2DPasses).ToArray(),
                RenderPipelineKind.HDRP => HdrpPasses,
                _ => new[] { "", "srpdefaultunlit" }
            };
        }

        // The subshader that the pipeline takes: the first one that is made for it, or for no pipeline in particular.
        private (bool IsTagged, List<string> Modes)? Chosen(Shader shader)
        {
            using var serialized = new SerializedObject(shader);
            var own = serialized.FindProperty("m_ParsedForm.m_SubShaders")?.arraySize ?? shader.subshaderCount;
            var fallback = serialized.FindProperty("m_ParsedForm.m_FallbackName")?.stringValue ?? "";
            for (var i = 0; i < shader.subshaderCount; i++)
            {
                // The shaders of URP and HDRP end with one that draws magenta in any pipeline.
                if (i >= own && fallback.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    break;
                }

                var tag = shader.FindSubshaderTagValue(i, PipelineTag).name ?? "";
                if (tag.Length == 0 || string.Equals(tag, _tag, StringComparison.OrdinalIgnoreCase))
                {
                    var index = i;
                    var modes = Enumerable.Range(0, shader.GetPassCountInSubshader(i))
                        .Select(pass => (shader.FindPassTagValue(index, pass, LightModeTag).name ?? "").ToLowerInvariant()).ToList();
                    return (tag.Length > 0, modes);
                }
            }

            return null;
        }

        private static string MadeFor(Shader shader)
        {
            var tags = Enumerable.Range(0, shader.subshaderCount).Select(i => shader.FindSubshaderTagValue(i, PipelineTag).name ?? "").Where(t => t.Length > 0)
                .Select(t => string.Equals(t, UrpTag, StringComparison.OrdinalIgnoreCase) ? "URP" : string.Equals(t, HdrpTag, StringComparison.OrdinalIgnoreCase) ? "HDRP" : t)
                .Distinct().ToList();
            return tags.Count > 0 ? $" (it is made for {string.Join(", ", tags)})" : " (it is made for the Built-in Render Pipeline)";
        }

        private static Object? RendererDataOf(RenderPipelineAsset asset)
        {
            using var serialized = new SerializedObject(asset);
            var renderers = serialized.FindProperty("m_RendererDataList");
            var index = serialized.FindProperty("m_DefaultRendererIndex")?.intValue ?? 0;
            return renderers != null && index >= 0 && index < renderers.arraySize ? renderers.GetArrayElementAtIndex(index).objectReferenceValue : null;
        }

        private static string RendererName(Object data)
        {
            var name = data.GetType().Name;
            return name.EndsWith("Data", StringComparison.Ordinal) ? name.Substring(0, name.Length - 4) : name;
        }
    }
}
