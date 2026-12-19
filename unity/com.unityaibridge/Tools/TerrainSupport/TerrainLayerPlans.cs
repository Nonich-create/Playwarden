#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One layer as set_terrain_layers will set it.</summary>
    internal sealed class TerrainLayerPlan
    {
        /// <summary>The place that it has now among the layers of the terrain: its painting comes along. -1 for a layer that is new to the terrain.</summary>
        public int Source { get; set; } = -1;

        /// <summary>A file that is there already and is used as it is; null when one is to be made of <see cref="Draft"/>.</summary>
        public TerrainLayer? Layer { get; set; }

        /// <summary>What to save in a new file. No file that is there is ever changed: another terrain may use it.</summary>
        public TerrainLayer? Draft { get; set; }

        public TerrainLayer Look => Layer != null ? Layer : Draft!;
    }

    /// <summary>Finds for every described layer the one that is there, so that nothing of it is lost: its painting, its tint, its mask and the rest. Main thread only.</summary>
    internal static class TerrainLayerPlans
    {
        public const string Extension = ".terrainlayer";

        /// <exception cref="ToolException">A layer cannot be made. Nothing is created.</exception>
        public static List<TerrainLayerPlan> Make(ToolContext context, TerrainTarget target, TerrainLayer[] present, IReadOnlyList<TerrainLayerSpec> specs, List<string> warnings)
        {
            var wishes = specs.Select((spec, index) => Read(context, present, spec, index, warnings)).ToList();
            RequireDifferent(wishes);
            FindByTexture(present, wishes);

            var folder = Path.GetDirectoryName(target.Path)!.Replace('\\', '/');
            var beside = AssetDatabase.FindAssets("t:TerrainLayer", new[] { folder }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(p)!.Replace('\\', '/') == folder)
                .Select(AssetDatabase.LoadAssetAtPath<TerrainLayer>).ToList();
            var plans = wishes.Select(w => new TerrainLayerPlan { Source = w.Source, Layer = w.Base != null && !w.ChangesBase() ? w.Base : null }).ToList();
            try
            {
                for (var i = 0; i < plans.Count; i++)
                {
                    var plan = plans[i];
                    if (plan.Layer != null)
                    {
                        continue;
                    }

                    plan.Draft = wishes[i].Draw();
                    var looks = LookOf(plan.Draft);
                    var isNew = wishes[i].Base == null;
                    plan.Layer = beside.FirstOrDefault(b => plans.All(p => p.Layer != b) && (isNew ? HasSame(b, plan.Draft) : LookOf(b) == looks));
                    for (var j = 0; j < plans.Count; j++)
                    {
                        if (j != i && plan.Layer == null && (plans[j].Layer != null || plans[j].Draft != null) && LookOf(plans[j].Look) == looks)
                        {
                            throw Invalid($"Layers {Math.Min(i, j)} and {Math.Max(i, j)} have the same textures and tile size.");
                        }
                    }
                }

                return plans;
            }
            catch
            {
                Discard(plans);
                throw;
            }
        }

        /// <summary>Deletes what is in memory only. Call it when the plans are done with, whatever the outcome.</summary>
        public static void Discard(IEnumerable<TerrainLayerPlan> plans)
        {
            foreach (var plan in plans)
            {
                if (plan.Draft != null && !EditorUtility.IsPersistent(plan.Draft))
                {
                    Object.DestroyImmediate(plan.Draft);
                }
            }
        }

        private static Wish Read(ToolContext context, TerrainLayer[] present, TerrainLayerSpec spec, int index, List<string> warnings)
        {
            var name = "Layer " + index;
            var wish = new Wish
            {
                Diffuse = spec.Diffuse == null ? null : LoadTexture(context, spec.Diffuse, name + ": 'diffuse'"),
                Normal = string.IsNullOrWhiteSpace(spec.Normal) ? null : LoadTexture(context, spec.Normal!, name + ": 'normal'"),
                HasNormal = spec.Normal != null,
                TileSize = spec.TileSize
            };
            if (wish.Normal != null && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(wish.Normal)) is TextureImporter importer && importer.textureType != TextureImporterType.NormalMap)
            {
                warnings.Add($"{name}: the texture '{AssetDatabase.GetAssetPath(wish.Normal)}' is not imported as a normal map, so the layer will look wrong. Change it with set_import_settings.");
            }

            if (spec.Index is { } at)
            {
                if (at < 0 || at >= present.Length)
                {
                    throw Invalid(present.Length == 0 ? $"{name}: 'index' is given, but the terrain has no layers." : $"{name}: 'index' must be from 0 to {present.Length - 1}, the terrain has {present.Length} layers, got {at}.");
                }

                wish.Source = at;
                wish.Base = present[at];
                if (wish.Base == null && wish.Diffuse == null)
                {
                    throw Invalid($"{name}: the layer {at} of the terrain has lost its file. Give 'diffuse' too, and a new file takes its place and its ground.");
                }
            }
            else if (spec.Asset != null)
            {
                var path = AssetQueryTools.ResolvePath(context, spec.Asset);
                wish.Base = AssetDatabase.LoadMainAssetAtPath(path) as TerrainLayer;
                if (wish.Base == null)
                {
                    throw Invalid($"{name}: 'asset' is '{path}', which is not a TerrainLayer.");
                }

                wish.Source = Array.IndexOf(present, wish.Base);
            }

            return wish;
        }

        private static Texture2D LoadTexture(ToolContext context, string reference, string what)
        {
            var path = AssetQueryTools.ResolvePath(context, reference);
            // Not LoadAssetAtPath: a terrain has textures inside of its file.
            var texture = AssetDatabase.LoadMainAssetAtPath(path) as Texture2D;
            return texture != null ? texture : throw Invalid($"{what} is '{path}', which is not a texture.");
        }

        // The painting of one layer cannot go to two.
        private static void RequireDifferent(List<Wish> wishes)
        {
            for (var i = 0; i < wishes.Count; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if ((wishes[i].Source >= 0 && wishes[i].Source == wishes[j].Source) || (wishes[i].Base != null && wishes[i].Base == wishes[j].Base))
                    {
                        throw Invalid($"Layers {j} and {i} are the same layer.");
                    }
                }
            }
        }

        // For the specs with a texture alone: first the layer that is as described, then one that only has the same texture.
        private static void FindByTexture(TerrainLayer[] present, List<Wish> wishes)
        {
            // Who says more chooses first.
            var open = wishes.Where(w => w.Source < 0 && w.Base == null).OrderByDescending(w => (w.HasNormal ? 1 : 0) + (w.TileSize != null ? 1 : 0)).ToList();
            foreach (var isExact in new[] { true, false })
            {
                foreach (var wish in open.Where(w => w.Source < 0))
                {
                    var found = Enumerable.Range(0, present.Length)
                        .Where(i => present[i] != null && present[i].diffuseTexture == wish.Diffuse && wishes.All(w => w.Source != i && w.Base != present[i]) && (!isExact || !wish.Changes(present[i])))
                        .OrderBy(i => IsPlain(present[i]) ? 0 : 1).Select(i => (int?)i).FirstOrDefault();
                    if (found != null)
                    {
                        wish.Source = found.Value;
                        wish.Base = present[found.Value];
                    }
                }
            }
        }

        private static bool IsPlain(TerrainLayer layer)
        {
            return layer.normalMapTexture == null && IsSize(layer, SplatRules.DefaultTileSize);
        }

        private static bool IsSize(TerrainLayer layer, float size)
        {
            return Mathf.Approximately(layer.tileSize.x, size) && Mathf.Approximately(layer.tileSize.y, size);
        }

        private static bool HasSame(TerrainLayer a, TerrainLayer b)
        {
            return a.diffuseTexture == b.diffuseTexture && a.normalMapTexture == b.normalMapTexture && Mathf.Approximately(a.tileSize.x, b.tileSize.x) && Mathf.Approximately(a.tileSize.y, b.tileSize.y);
        }

        // Everything but the name.
        private static string LookOf(TerrainLayer layer)
        {
            var json = JObject.Parse(EditorJsonUtility.ToJson(layer));
            json.Descendants().OfType<JProperty>().Where(p => p.Name == "m_Name").ToList().ForEach(p => p.Remove());
            return json.ToString();
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }

        private sealed class Wish
        {
            public Texture2D? Diffuse { get; set; }

            public Texture2D? Normal { get; set; }

            public bool HasNormal { get; set; }

            public float? TileSize { get; set; }

            public int Source { get; set; } = -1;

            /// <summary>The layer that it begins with; null for a new one.</summary>
            public TerrainLayer? Base { get; set; }

            public bool ChangesBase()
            {
                return Changes(Base!);
            }

            public bool Changes(TerrainLayer layer)
            {
                return (Diffuse != null && layer.diffuseTexture != Diffuse) || (HasNormal && layer.normalMapTexture != Normal) || (TileSize != null && !IsSize(layer, TileSize.Value));
            }

            public TerrainLayer Draw()
            {
                var layer = Base != null ? Object.Instantiate(Base) : new TerrainLayer { tileSize = new Vector2(SplatRules.DefaultTileSize, SplatRules.DefaultTileSize) };
                if (Diffuse != null)
                {
                    layer.diffuseTexture = Diffuse;
                }

                if (HasNormal)
                {
                    layer.normalMapTexture = Normal;
                }

                if (TileSize != null)
                {
                    layer.tileSize = new Vector2(TileSize.Value, TileSize.Value);
                }

                return layer;
            }
        }
    }
}
