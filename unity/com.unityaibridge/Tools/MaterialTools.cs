#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public sealed class RenderPipelineResult
    {
        public RenderPipelineKind Kind { get; set; }

        /// <summary>The settings asset of the pipeline; null for the Built-in Render Pipeline.</summary>
        public string? Asset { get; set; }

        /// <summary>Where the project names it: the quality level goes before the Graphics settings.</summary>
        public string? AssetFrom { get; set; }

        /// <summary>The default renderer of URP, such as UniversalRenderer or Renderer2D.</summary>
        public string? Renderer { get; set; }

        public ColorSpace ColorSpace { get; set; }

        public string DefaultShader { get; set; } = "";

        public string? Note { get; set; }
    }

    public sealed class ShaderPropertyEntry
    {
        public string Name { get; set; } = "";

        public string Description { get; set; } = "";

        public ShaderPropertyType Type { get; set; }

        public float? Min { get; set; }

        public float? Max { get; set; }

        /// <summary>For a texture the name of the built-in one that stands in for it, such as white.</summary>
        public JToken? Default { get; set; }

        /// <summary>The value in the material, when one was asked for.</summary>
        public JToken? Value { get; set; }

        /// <summary>The Inspector does not show it; often the shader sets it by itself.</summary>
        public bool? Hidden { get; set; }
    }

    public sealed class ShaderPropertiesResult
    {
        public string Shader { get; set; } = "";

        public string? Path { get; set; }

        /// <summary>Why the Render Pipeline of the project cannot draw the shader as it should; null when it can.</summary>
        public string? Problem { get; set; }

        /// <summary>The words of 'surface' that the shader understands, with the property that each sets.</summary>
        public Dictionary<string, string> Surface { get; set; } = new Dictionary<string, string>();

        public int Total { get; set; }

        /// <summary>How many properties the Inspector does not show.</summary>
        public int HiddenTotal { get; set; }

        public string? NextCursor { get; set; }

        public List<ShaderPropertyEntry> Properties { get; set; } = new List<ShaderPropertyEntry>();
    }

    public sealed class ShaderValueChange
    {
        public JToken? Before { get; set; }

        public JToken? After { get; set; }
    }

    public sealed class MaterialResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        public string Shader { get; set; } = "";

        public RenderPipelineKind Pipeline { get; set; }

        /// <summary>The properties that have changed, by their names in the shader; for a new material against the defaults of the shader.</summary>
        public Dictionary<string, ShaderValueChange> Changes { get; set; } = new Dictionary<string, ShaderValueChange>();

        public int RenderQueue { get; set; }

        public string[] Keywords { get; set; } = Array.Empty<string>();

        /// <summary>How many objects in the open scenes show the change.</summary>
        public int? UsedByObjects { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class AssignedMaterial
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public int Slot { get; set; }

        /// <summary>How many slots the renderer has.</summary>
        public int Slots { get; set; }

        /// <summary>The path of the material that was there; its name when it is in no file.</summary>
        public string? Before { get; set; }
    }

    public sealed class AssignMaterialResult
    {
        public string Material { get; set; } = "";

        public string Shader { get; set; } = "";

        public List<AssignedMaterial> Assigned { get; set; } = new List<AssignedMaterial>();

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Materials in words that do not depend on the Render Pipeline of the project.</summary>
    public static class MaterialTools
    {
        private const string Category = "Rendering";
        private const string Extension = ".mat";
        private const int MaxListed = 10;
        private const int SaveAttempts = 3;

        private const string ShaderText =
            "Lit, Unlit or Sprite for the shader of the current pipeline; or a name such as \"Universal Render Pipeline/Lit\"; or the asset path or guid of a shader";

        private const string SurfaceText = "How it looks: color, texture, metallic, smoothness, normalMap, emission, emissionIntensity, transparent, alphaClip, tiling. Give only what matters.";

        private const string PropertiesText =
            "Exact properties of the shader by name, such as {\"_BumpScale\": 0.5}; get_shader_properties lists them. Numbers, true or false for switches, colours and vectors, "
            + "the path of a texture, null to remove one. They win over 'surface'.";

        [BridgeTool(
            "get_render_pipeline",
            "Tells which Render Pipeline the project uses (BuiltIn, URP, HDRP or Custom), its asset and renderer, the colour space, and the shader that a new material gets.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static RenderPipelineResult GetRenderPipeline()
        {
            var pipeline = PipelineInfo.Current();
            var asset = pipeline.Asset;
            return new RenderPipelineResult
            {
                Kind = pipeline.Kind,
                Asset = asset == null ? null : NameOf(asset),
                AssetFrom = asset == null ? null
                    : QualitySettings.renderPipeline != null ? $"quality level '{QualitySettings.names[QualitySettings.GetQualityLevel()]}'"
                    : "Graphics settings",
                Renderer = pipeline.Renderer,
                ColorSpace = pipeline.ColorSpace,
                DefaultShader = pipeline.DefaultShader().name,
                Note = pipeline.Is2D
                    ? "The 2D renderer lights sprites with Light2D, not with Light. Materials of 3D objects are drawn without light."
                    : null
            };
        }

        [BridgeTool(
            "get_shader_properties",
            "Lists the properties of a shader: exact names, types, ranges and defaults, and which words of 'surface' in create_material and set_material it understands. "
            + "For a material also its values.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static ShaderPropertiesResult GetShaderProperties(
            ToolContext context,
            [ToolParam(ShaderText + ", or of a material.")] string shader,
            [ToolParam("True: also the properties that the Inspector does not show.")] bool includeHidden = false,
            [ToolParam("The most properties to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var pipeline = PipelineInfo.Current();
            var found = ShaderProperties.Resolve(context, shader, pipeline, null, out var material);
            var all = Enumerable.Range(0, found.GetPropertyCount()).ToList();
            var shown = all.Where(i => includeHidden || !ShaderProperties.IsHidden(found, i)).ToList();
            return new ShaderPropertiesResult
            {
                Shader = found.name,
                Path = AssetDatabase.GetAssetPath(found),
                Problem = pipeline.Objection(found) ?? pipeline.Remark(found),
                Surface = SurfaceMapper.WordsOf(found),
                Total = shown.Count,
                HiddenTotal = all.Count(i => ShaderProperties.IsHidden(found, i)),
                Properties = Paging.Slice(shown, page, out var next).Select(i => EntryOf(found, i, material)).ToList(),
                NextCursor = next
            };
        }

        [BridgeTool(
            "create_material",
            "Creates a material (.mat) that the Render Pipeline of the project can draw. 'surface' says how it looks in words that are the same for every pipeline. "
            + "Use assign_material to put it on objects. Refuses a shader of another pipeline and a property that the shader does not have.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static MaterialResult CreateMaterial(
            ToolContext context,
            [ToolParam("The path of the new file, such as Assets/Materials/Glass.mat; the folder must exist.")] string path,
            [ToolParam(ShaderText + ". Default: that of the pipeline; with the 2D renderer that of sprites.")] string? shader = null,
            [ToolParam(SurfaceText)] SurfaceSpec? surface = null,
            [ToolParam(PropertiesText)] Dictionary<string, JToken?>? properties = null)
        {
            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The file of a material must have the extension '{Extension}', but the path is '{path}'.");
            }

            var pipeline = PipelineInfo.Current();
            var chosen = shader == null ? pipeline.DefaultShader() : ShaderProperties.Resolve(context, shader, pipeline, surface, out _);
            pipeline.RequireFits(chosen);

            var material = new Material(chosen);
            try
            {
                var before = ShaderProperties.ReadAll(material);
                var plan = SurfaceMapper.Plan(context, material, surface, properties, pipeline.LitName, pipeline.ColorSpace);
                var warnings = plan.Apply(material);
                context.Files.RegisterCreated(target);
                AssetDatabase.CreateAsset(material, target);
                if (!AssetDatabase.Contains(material))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{target}'.", "The reason is in the Unity console.");
                }

                Save(target);
                return ResultOf(context, material, target, before, plan.Warnings.Concat(warnings), pipeline);
            }
            finally
            {
                if (!AssetDatabase.Contains(material))
                {
                    Object.DestroyImmediate(material);
                }
            }
        }

        [BridgeTool(
            "set_material",
            "Changes a material file: how it looks with 'surface', or exact shader properties with 'properties'. Every object that uses the material changes. "
            + "When more than one object in the open scenes or more than one file uses it, the call is refused and names them, until 'changeShared' is set. "
            + "If a name or a value is wrong, nothing is changed. Gives the values before and after.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static MaterialResult SetMaterial(
            ToolContext context,
            [ToolParam("The material: its asset path or guid, or an id.")] string material,
            [ToolParam(SurfaceText)] SurfaceSpec? surface = null,
            [ToolParam(PropertiesText)] Dictionary<string, JToken?>? properties = null,
            [ToolParam("True: change the material although several objects or files use it.")] bool changeShared = false)
        {
            var target = Find(context, material, out var path);
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The material '{target.name}' is built into Unity and cannot be changed.", "Make one with create_material and put it on the objects with assign_material.");
            }

            if (!AssetDatabase.IsNativeAsset(target))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The material '{target.name}' is made by the importer of '{path}' and cannot be changed.", "Make one with create_material and put it on the objects with assign_material.");
            }

            AssetPaths.RequireInProject(path, path);
            var pipeline = PipelineInfo.Current();
            var plan = SurfaceMapper.Plan(context, target, surface, properties, pipeline.LitName, pipeline.ColorSpace);
            if (plan.IsEmpty)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, "There is nothing to change: 'surface' and 'properties' are empty, or ask only for what the material already is.", "Give the values that should be different.");
            }

            AssetPaths.RequireWritable(path);
            var users = UsersOf(target);
            if (!changeShared)
            {
                RequireOneUser(context, path, users);
            }

            AssetEditTools.SavePending(path);
            context.Files.Backup(path);
            var before = ShaderProperties.ReadAll(target);
            Undo.RecordObject(target, "Set material");
            var warnings = plan.Apply(target);
            EditorUtility.SetDirty(target);
            Save(path);

            var result = ResultOf(context, target, path, before, plan.Warnings.Concat(warnings), pipeline);
            result.UsedByObjects = users.Count;
            return result;
        }

        [BridgeTool(
            "assign_material",
            "Puts a material on objects: into one slot of the MeshRenderer, SpriteRenderer or other Renderer of each. The objects share the material file, no copies are made. "
            + "Works for objects of open scenes and inside of prefab files.",
            Category = Category, SupportsDryRun = true)]
        public static AssignMaterialResult AssignMaterial(
            ToolContext context,
            [ToolParam("The objects: ids or scene paths, or places inside of prefab files such as Assets/Enemy.prefab#/Enemy/Body.")] string[] targets,
            [ToolParam("The material: its asset path or guid, or an id.")] string material,
            [ToolParam("Which of the materials of the renderer to replace, from 0: a mesh with several parts has one for each.")] int slot = 0)
        {
            if (targets.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'targets' is empty.", "Give at least one object.");
            }

            var asset = Find(context, material, out var path);
            var found = targets.Select(t => (Reference: t, Renderer: RendererOf(context, t, slot))).GroupBy(f => f.Renderer).Select(g => g.First()).ToList();
            if (found.Select(f => EditorUtility.IsPersistent(f.Renderer)).Distinct().Count() > 1)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'targets' has objects of a scene and of a prefab file. Nothing was changed.", "Use one call for the scene and another one for the prefabs.");
            }

            // All of them before the first change.
            var editable = found.Select(f => SceneAccess.Editable(context, f.Renderer, f.Reference)).ToList();
            var assigned = new List<AssignedMaterial>();
            foreach (var renderer in editable)
            {
                // Never 'materials': in the editor it leaves copies in the scene.
                var materials = renderer.sharedMaterials;
                var before = slot < materials.Length ? materials[slot] : null;
                if (slot >= materials.Length)
                {
                    Array.Resize(ref materials, slot + 1);
                }

                materials[slot] = asset;
                Undo.RecordObject(renderer, "Assign material");
                renderer.sharedMaterials = materials;
                SceneAccess.MarkDirty(renderer.gameObject);
                assigned.Add(new AssignedMaterial
                {
                    Object = ComponentTools.RefOf(context, renderer.gameObject), Slot = slot, Slots = materials.Length, Before = before == null ? null : NameOf(before)
                });
            }

            var pipeline = PipelineInfo.Current();
            ToolLog.Trace($"Material {path} assigned, request {context.RequestId}: {assigned.Count} renderers, slot {slot}, shader '{asset.shader.name}', {pipeline.Label}.");
            return new AssignMaterialResult
            {
                Material = NameOf(asset), Shader = asset.shader.name, Assigned = assigned,
                Warnings = (pipeline.Objection(asset.shader) ?? pipeline.Remark(asset.shader)) is { } warning ? new List<string> { warning } : null
            };
        }

        // ----- checks -----

        private static Material Find(ToolContext context, string reference, out string path)
        {
            var found = (Material)ClipBuilder.ResolveObject(context, reference, typeof(Material), out path);
            return path.Length > 0
                ? found
                : throw new ToolException(ToolErrorCodes.InvalidArguments, $"The material '{found.name}' is in no file: something has made it for one scene.", "Make a file with create_material and use that.");
        }

        private static Renderer RendererOf(ToolContext context, string reference, int slot)
        {
            var target = context.Objects.Resolve<Object>(reference);
            var go = target as GameObject;
            var renderer = target as Renderer;
            if (renderer == null)
            {
                go = go != null ? go : target is Component component ? component.gameObject
                    : throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{reference}' is a {target.GetType().Name}, not an object of a scene or a prefab.");
                renderer = go.GetComponent<Renderer>();
            }

            if (renderer == null)
            {
                var below = go!.GetComponentsInChildren<Renderer>(true);
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' has no Renderer. Nothing was changed.",
                    below.Length > 0
                        ? $"Objects below it have one, {below.Length} in all: {string.Join(", ", below.Take(MaxListed).Select(r => $"{r.name} ({context.Objects.GetId(r.gameObject)})"))}."
                        : "Only objects with a MeshRenderer, a SpriteRenderer or another Renderer take a material this way. For a UI element set m_Material with set_component_property.");
            }

            // A new renderer may have no slot yet, and a mesh may have more parts than the renderer has materials.
            var filled = renderer.sharedMaterials.Length;
            return slot >= 0 && (slot < filled || (slot == filled && slot < Math.Max(1, PartsOf(renderer))))
                ? renderer
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{reference}' has {filled} material slots, so 'slot' cannot be {slot}. Nothing was changed.", "Slots are counted from 0; fill them in their order.");
        }

        private static int PartsOf(Renderer renderer)
        {
            var mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : renderer.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
            return mesh != null ? mesh.subMeshCount : 0;
        }

        private static List<Renderer> UsersOf(Material material)
        {
            return Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(r => r.sharedMaterials.Contains(material)).ToList();
        }

        private static void RequireOneUser(ToolContext context, string path, List<Renderer> users)
        {
            ReferenceIndex.Ensure(context.ReportProgress, context.CancellationToken);
            var files = ReferenceIndex.ReferencesTo(new[] { path });
            if (users.Count <= 1 && files.Count <= 1)
            {
                return;
            }

            var parts = new List<string>();
            if (users.Count > 0)
            {
                parts.Add($"{users.Count} objects of the open scenes ({Some(users.Select(u => ScenePaths.Of(u.transform) ?? u.name), users.Count)})");
            }

            if (files.Count > 0)
            {
                parts.Add($"{files.Count} files or scenes ({Some(files.Select(f => f.Path), files.Count)})");
            }

            throw new ToolException(
                ToolErrorCodes.AssetInUse,
                $"The material '{path}' is used by {string.Join(" and ", parts)}, and the change would show on all of them. Nothing was changed.",
                "Repeat with changeShared: true to change it for all of them. To change one object only, make a copy with copy_asset, change the copy and put it on the object with assign_material.");
        }

        private static string Some(IEnumerable<string> names, int count)
        {
            return string.Join(", ", names.Take(MaxListed)) + (count > MaxListed ? ", ..." : "");
        }

        // ----- changes -----

        // URP adds an object with its version to the file of a material when the file is imported, and leaves it unsaved. Saved later, it would look
        // like a change by somebody else.
        private static void Save(string path)
        {
            var guid = new GUID(AssetDatabase.AssetPathToGUID(path));
            for (var i = 0; i < SaveAttempts; i++)
            {
                AssetDatabase.SaveAssetIfDirty(guid);
                if (UnsavedAssets.Find(p => p == path).Count == 0)
                {
                    return;
                }
            }

            throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not save '{path}'.", "Version control or a script of the project may have refused it; the reason may be in the Unity console.");
        }

        // ----- answers -----

        private static MaterialResult ResultOf(
            ToolContext context, Material material, string path, Dictionary<string, JToken> before, IEnumerable<string> notes, PipelineInfo pipeline)
        {
            var warnings = notes.ToList();
            if ((pipeline.Objection(material.shader) ?? pipeline.Remark(material.shader)) is { } problem)
            {
                warnings.Add(problem);
            }

            AddAlphaWarning(material, warnings);
            var after = ShaderProperties.ReadAll(material);
            var shader = material.shader;
            var changes = after.Where(a => !JToken.DeepEquals(a.Value, before[a.Key]))
                .ToDictionary(a => a.Key, a => new ShaderValueChange { Before = before[a.Key], After = a.Value });
            ToolLog.Trace(
                $"Material {path} written, request {context.RequestId}: shader '{shader.name}', {pipeline.Label}, {pipeline.ColorSpace}, queue {material.renderQueue}, "
                + $"keywords {string.Join(" ", material.shaderKeywords)}, changed {string.Join(" ", changes.Keys)}.");
            return new MaterialResult
            {
                Asset = AssetQueryTools.Describe(path),
                Shader = shader.name,
                Pipeline = pipeline.Kind,
                Changes = changes,
                RenderQueue = material.renderQueue,
                Keywords = material.shaderKeywords,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        private static void AddAlphaWarning(Material material, List<string> warnings)
        {
            var words = SurfaceMapper.WordsOf(material.shader);
            if (!words.TryGetValue("color", out var color) || !words.ContainsKey("transparent"))
            {
                return;
            }

            var alpha = material.GetColor(color).a;
            var isTransparent = material.renderQueue > (int)RenderQueue.GeometryLast;
            if (isTransparent && alpha >= 1 && words.TryGetValue("texture", out var texture) && material.GetTexture(texture) == null)
            {
                warnings.Add("The material is transparent, but the alpha of its colour is 1 and it has no texture: nothing shows through it.");
            }
            else if (!isTransparent && alpha < 1 && material.renderQueue < (int)RenderQueue.AlphaTest)
            {
                warnings.Add("The colour has an alpha below 1, but the material is opaque and does not use it. Set 'transparent' to make it see-through.");
            }
        }

        private static ShaderPropertyEntry EntryOf(Shader shader, int index, Material? material)
        {
            var type = shader.GetPropertyType(index);
            var range = type == ShaderPropertyType.Range ? shader.GetPropertyRangeLimits(index) : (Vector2?)null;
            return new ShaderPropertyEntry
            {
                Name = shader.GetPropertyName(index),
                Description = shader.GetPropertyDescription(index),
                Type = type,
                Min = range?.x,
                Max = range?.y,
                Default = ShaderProperties.DefaultOf(shader, index),
                Value = material != null ? ShaderProperties.Read(material, index) : null,
                Hidden = ShaderProperties.IsHidden(shader, index) ? true : (bool?)null
            };
        }

        private static string NameOf(Object target)
        {
            var path = AssetDatabase.GetAssetPath(target);
            return path.Length > 0 ? path : target.name;
        }
    }
}
