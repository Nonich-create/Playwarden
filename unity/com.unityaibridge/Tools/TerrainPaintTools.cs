#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One texture layer of a terrain, as it is after set_terrain_layers.</summary>
    public sealed class TerrainLayerInfo
    {
        public int Index { get; set; }

        /// <summary>The TerrainLayer file.</summary>
        public string Asset { get; set; } = "";

        public string Diffuse { get; set; } = "";

        public string? Normal { get; set; }

        public float TileSize { get; set; }

        /// <summary>True when a layer that was there already is used again, false when its file is new.</summary>
        public bool Reused { get; set; }

        /// <summary>The share of the ground that the layer takes now, from 0 to 1.</summary>
        public double Share { get; set; }
    }

    public sealed class TerrainLayersSet
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        public List<TerrainLayerInfo> Layers { get; set; } = new List<TerrainLayerInfo>();

        public List<string>? Warnings { get; set; }
    }

    public sealed class LayerShare
    {
        public int Index { get; set; }

        public string Name { get; set; } = "";

        /// <summary>The share of the painted region that the layer takes, from 0 to 1.</summary>
        public double Share { get; set; }
    }

    public sealed class PaintedTerrain
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        /// <summary>The same rules with this seed, on the same relief, give the same painting.</summary>
        public int Seed { get; set; }

        /// <summary>What was painted: the cells of the texture map that lie in 'region', or the whole terrain.</summary>
        public TerrainRegion Region { get; set; } = new TerrainRegion();

        public int Cells { get; set; }

        /// <summary>The cells whose weights are not what they were.</summary>
        public int ChangedCells { get; set; }

        public List<LayerShare> Layers { get; set; } = new List<LayerShare>();

        public long CalculationMs { get; set; }

        public long WriteMs { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>The textures of a terrain.</summary>
    public static class TerrainPaintTools
    {
        private const string Category = "Terrain";
        private const string LayerExtension = ".terrainlayer";

        // A float is 4 bytes; so many weights take 256 MB, and the copies for the comparison and for taking back come on top.
        private const long MaxWeights = 64_000_000;

        [BridgeTool(
            "set_terrain_layers",
            "Sets the texture layers of a terrain, in order. Layer 0 is the one that paint_terrain starts with. Each layer is a TerrainLayer file in the folder of the terrain data, made from the textures; "
            + "a layer that has the same textures and the same tile size as one that is there is used again, not copied. The layers that stay keep their place on the ground. "
            + "What a removed layer had goes to the others, and a new layer has none until paint_terrain puts it on. A terrain without layers gets layer 0 everywhere. "
            + "The answer has the share of the ground of each layer.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static TerrainLayersSet SetTerrainLayers(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The layers in their order, 1 to 16. Two layers with the same textures and tile size are refused.")] List<TerrainLayerSpec> layers)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            if (SplatRules.LayersProblem(layers) is { } problem)
            {
                throw Invalid(problem);
            }

            var data = target.Data;
            var present = data.terrainLayers;
            var warnings = new List<string>();
            var plans = layers.Select((spec, index) => Plan(context, target, present, spec, index, warnings)).ToList();
            for (var i = 0; i < plans.Count; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if (plans[i].SameAs(plans[j]))
                    {
                        throw Invalid($"Layers {j} and {i} have the same textures and tile size.");
                    }
                }
            }

            var resolution = data.alphamapResolution;
            if ((long)resolution * resolution * (Math.Max(present.Length, plans.Count) + plans.Count) > MaxWeights)
            {
                throw Invalid($"The texture map of the terrain, {resolution} x {resolution} cells, is too big to change its layers in one call.");
            }

            AssetEditTools.SavePending(target.Path);
            context.Files.Backup(target.Path);
            var watch = Stopwatch.StartNew();
            var existing = present.Length > 0 && data.alphamapLayers > 0 ? data.GetAlphamaps(0, 0, resolution, resolution) : null;
            var created = new List<string>();
            try
            {
                var folder = Path.GetDirectoryName(target.Path)!.Replace('\\', '/');
                var chosen = plans.Select(p => p.Layer ?? Create(context, folder, Path.GetFileNameWithoutExtension(target.Path), p, created)).ToArray();
                var map = chosen.Select(layer => Array.IndexOf(present, layer)).Select(i => existing != null && i < existing.GetLength(2) ? i : -1).ToList();
                var isSame = existing != null && existing.GetLength(2) == chosen.Length && map.SequenceEqual(Enumerable.Range(0, chosen.Length));
                var weights = existing == null ? OnFirstLayer(resolution, chosen.Length) : isSame ? existing : SplatRules.Remap(existing, map);
                context.ReportChange(ScenePaths.Of(target.Terrain.transform) ?? target.Path, LayersText(present), LayersText(chosen));
                data.terrainLayers = chosen;
                if (!isSame)
                {
                    data.SetAlphamaps(0, 0, weights);
                }

                AssetEditTools.Save(data, target.Path);
                var shares = SplatRules.Shares(weights);
                if (existing != null)
                {
                    var before = SplatRules.Shares(existing);
                    for (var i = 0; i < before.Length; i++)
                    {
                        if (before[i] >= 0.005 && !map.Contains(i))
                        {
                            warnings.Add($"The old layer {i} ({(i < present.Length && present[i] != null ? present[i].name : "no file")}) had {Percent(before[i])} of the ground. That went to the other layers.");
                        }
                    }
                }

                ToolLog.Trace(
                    $"Terrain {target.Path} got {chosen.Length} layers, request {context.RequestId}: {created.Count} new files, {chosen.Length - created.Count} used again, "
                    + $"{(isSame ? "weights kept" : "weights written")}, {watch.ElapsedMilliseconds} ms.");
                return new TerrainLayersSet
                {
                    Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                    Asset = target.Path,
                    Layers = chosen.Select((layer, i) => Describe(layer, i, !created.Contains(AssetDatabase.GetAssetPath(layer)), shares[i])).ToList(),
                    Warnings = warnings.Count > 0 ? warnings : null
                };
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Terrain {target.Path}, request {context.RequestId}: the layers are taken back: {ToolLog.Short(e.Message)}");
                data.terrainLayers = present;
                if (existing != null && existing.GetLength(2) == present.Length)
                {
                    data.SetAlphamaps(0, 0, existing);
                }

                // Nothing of the user was unsaved when the command began.
                EditorUtility.ClearDirty(data);
                throw;
            }
        }

        [BridgeTool(
            "paint_terrain",
            "Paints the textures of a terrain by rules on height, slope and noise, such as grass on gentle ground and rock on steep slopes. The terrain needs its layers: set_terrain_layers. "
            + "Rules work one after the other, and a later rule lies over the earlier ones where it applies; at the soft edge of a rule the layers blend. "
            + "Height is the world height (y) in metres, slope is in degrees: 0 is flat, 90 is a wall. Without keepExisting the region starts with layer 0 and what no rule reaches stays layer 0; "
            + "with it the rules paint over what is there. The answer has the seed and the share of each layer in the region; with the same rules, seed and relief the painting repeats. "
            + "When the user changes the terrain meanwhile, the command is refused and the work of the user stays.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static async Task<PaintedTerrain> PaintTerrain(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The rules in their order, 1 to 50. A rule without height, slope and noise applies everywhere.")] List<TerrainPaintRule> rules,
            [ToolParam("Only this rectangle is painted, as far as the cells of the texture map reach; the rest stays. Default: the whole terrain.")] TerrainRegion? region = null,
            [ToolParam("Decides where the noise of the rules has its patches. Default: a random one, which is in the answer.")] int? seed = null,
            [ToolParam("True: the rules paint over the present painting. False: the region starts with layer 0.")] bool keepExisting = false)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            var data = target.Data;
            var layers = data.terrainLayers;
            if (layers.Length == 0 || layers.Any(l => l == null))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    layers.Length == 0 ? "The terrain has no texture layers. Nothing was changed." : "A texture layer of the terrain has lost its file. Nothing was changed.",
                    "set_terrain_layers gives the terrain its layers.");
            }

            SplatRules.Check(rules, layers.Length);
            var resolution = data.alphamapResolution;
            var cells = SplatRules.Cells(region, target.Position, target.Size, resolution);
            if ((long)cells.Columns * cells.Rows * layers.Length > MaxWeights)
            {
                throw Invalid($"{cells.Columns} x {cells.Rows} cells with {layers.Length} layers are too many for one call. Paint the terrain in parts, with 'region'.");
            }

            var chosenSeed = seed ?? new System.Random().Next();
            var window = SplatSurface.WindowFor(cells, resolution, target.Resolution);
            AssetEditTools.SavePending(target.Path);
            var snapshot = Snapshot.Of(data, window, cells, layers);
            if (data.alphamapLayers != layers.Length)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, "The texture map of the terrain does not match its layers. Nothing was changed.", "set_terrain_layers with the same layers makes it right.");
            }

            var surface = new SplatSurface(snapshot.Heights, window, target.Resolution, target.Position, target.Size);
            var position = target.Position;
            var size = target.Size;
            var token = context.CancellationToken;
            context.ReportProgress(0.05f, "Calculating the painting");
            var watch = Stopwatch.StartNew();
            var result = await Task.Run(
                () => SplatRules.Calculate(surface, cells, resolution, position, size, rules, layers.Length, chosenSeed, keepExisting ? snapshot.Alphamaps : null, token), token);
            var calculationMs = watch.ElapsedMilliseconds;

            watch.Restart();
            token.ThrowIfCancellationRequested();
            target.RequireSame();
            if (!snapshot.Equals(Snapshot.Of(data, window, cells, data.terrainLayers)))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The layers, the heights or the textures of the terrain were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.",
                    "Look at the terrain again, then repeat the command when nobody works on it.");
            }

            var shares = SplatRules.Shares(result.Weights);
            var changed = ChangedCells(snapshot.Alphamaps, result.Weights);
            context.ReportChange(
                ScenePaths.Of(target.Terrain.transform) ?? target.Path, "textures of " + cells.Columns + " x " + cells.Rows + " cells", $"painted by {rules.Count} rules, {changed} cells changed");
            AssetEditTools.SavePending(target.Path);
            context.Files.Backup(target.Path);
            try
            {
                data.SetAlphamaps(cells.Column, cells.Row, result.Weights);
                AssetEditTools.Save(data, target.Path);
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Terrain {target.Path}, request {context.RequestId}: the painting is taken back: {ToolLog.Short(e.Message)}");
                data.SetAlphamaps(cells.Column, cells.Row, snapshot.Alphamaps);
                EditorUtility.ClearDirty(data);
                throw;
            }

            var warnings = new List<string>();
            for (var i = 0; i < rules.Count; i++)
            {
                if (result.RuleCells[i] == 0)
                {
                    warnings.Add($"Rule {i + 1} applied nowhere in the region: no cell has a height, a slope and a noise that it takes. Look at the relief with the heights of the terrain, then change the rule.");
                }
            }

            ToolLog.Trace(
                $"Terrain {target.Path} painted, request {context.RequestId}: seed {chosenSeed}, {rules.Count} rules, keepExisting {keepExisting}, {cells.Columns}x{cells.Rows} cells from {cells.Column},{cells.Row}, "
                + $"{changed} changed, shares {string.Join(" ", shares.Select(s => Percent(s)))}, calculated in {calculationMs} ms, written in {watch.ElapsedMilliseconds} ms.");
            return new PaintedTerrain
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                Seed = chosenSeed,
                Region = SplatRules.ToRegion(cells, target.Position, target.Size, resolution),
                Cells = cells.Columns * cells.Rows,
                ChangedCells = changed,
                Layers = layers.Select((layer, i) => new LayerShare { Index = i, Name = layer.name, Share = Math.Round(shares[i], 4) }).ToList(),
                CalculationMs = calculationMs,
                WriteMs = watch.ElapsedMilliseconds,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        // ----- layers -----

        private static LayerPlan Plan(ToolContext context, TerrainTarget target, TerrainLayer[] present, TerrainLayerSpec spec, int index, List<string> warnings)
        {
            var diffuse = LoadTexture(context, spec.Diffuse, $"Layer {index}: 'diffuse'");
            var normal = string.IsNullOrWhiteSpace(spec.Normal) ? null : LoadTexture(context, spec.Normal!, $"Layer {index}: 'normal'");
            if (normal != null && AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(normal)) is TextureImporter importer && importer.textureType != TextureImporterType.NormalMap)
            {
                warnings.Add($"Layer {index}: the texture '{AssetDatabase.GetAssetPath(normal)}' is not imported as a normal map, so the layer will look wrong. Change it with set_import_settings.");
            }

            var plan = new LayerPlan(diffuse, normal, spec.TileSize ?? SplatRules.DefaultTileSize);
            var folder = Path.GetDirectoryName(target.Path)!.Replace('\\', '/');
            var beside = AssetDatabase.FindAssets("t:TerrainLayer", new[] { folder }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(LayerExtension, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(p)!.Replace('\\', '/') == folder)
                .Select(AssetDatabase.LoadAssetAtPath<TerrainLayer>);
            plan.Layer = present.Concat(beside).FirstOrDefault(plan.Fits);
            return plan;
        }

        private static Texture2D LoadTexture(ToolContext context, string reference, string what)
        {
            var path = AssetQueryTools.ResolvePath(context, reference);
            // Not LoadAssetAtPath: a terrain has textures inside of its file.
            var texture = AssetDatabase.LoadMainAssetAtPath(path) as Texture2D;
            if (texture == null)
            {
                throw Invalid($"{what} is '{path}', which is not a texture.");
            }

            return texture;
        }

        private static TerrainLayer Create(ToolContext context, string folder, string terrainName, LayerPlan plan, List<string> created)
        {
            var layer = new TerrainLayer { diffuseTexture = plan.Diffuse, normalMapTexture = plan.Normal, tileSize = new Vector2(plan.TileSize, plan.TileSize) };
            var path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{terrainName}_{plan.Diffuse.name}{LayerExtension}");
            context.Files.RegisterCreated(path);
            AssetDatabase.CreateAsset(layer, path);
            if (!AssetDatabase.Contains(layer))
            {
                Object.DestroyImmediate(layer);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{path}'.", "The reason is in the Unity console.");
            }

            created.Add(path);
            return layer;
        }

        private static TerrainLayerInfo Describe(TerrainLayer layer, int index, bool reused, double share)
        {
            return new TerrainLayerInfo
            {
                Index = index,
                Asset = AssetDatabase.GetAssetPath(layer),
                Diffuse = AssetDatabase.GetAssetPath(layer.diffuseTexture),
                Normal = layer.normalMapTexture == null ? null : AssetDatabase.GetAssetPath(layer.normalMapTexture),
                TileSize = layer.tileSize.x,
                Reused = reused,
                Share = Math.Round(share, 4)
            };
        }

        private static float[,,] OnFirstLayer(int resolution, int layers)
        {
            var weights = new float[resolution, resolution, layers];
            for (var row = 0; row < resolution; row++)
            {
                for (var column = 0; column < resolution; column++)
                {
                    weights[row, column, 0] = 1;
                }
            }

            return weights;
        }

        private static string LayersText(IEnumerable<TerrainLayer> layers)
        {
            var names = layers.Select(l => l == null ? "(no file)" : l.name).ToList();
            return names.Count == 0 ? "no layers" : string.Join(", ", names);
        }

        // ----- painting -----

        private static int ChangedCells(float[,,] before, float[,,] after)
        {
            // Unity keeps a weight in 8 bits.
            const float Visible = 1f / 255;
            var changed = 0;
            for (var row = 0; row < after.GetLength(0); row++)
            {
                for (var column = 0; column < after.GetLength(1); column++)
                {
                    for (var layer = 0; layer < after.GetLength(2); layer++)
                    {
                        if (Math.Abs(before[row, column, layer] - after[row, column, layer]) >= Visible)
                        {
                            changed++;
                            break;
                        }
                    }
                }
            }

            return changed;
        }

        private static string Percent(double share)
        {
            return (share * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }

        private sealed class LayerPlan
        {
            public LayerPlan(Texture2D diffuse, Texture2D? normal, float tileSize)
            {
                Diffuse = diffuse;
                Normal = normal;
                TileSize = tileSize;
            }

            public Texture2D Diffuse { get; }

            public Texture2D? Normal { get; }

            public float TileSize { get; }

            /// <summary>A layer that is there already and has these textures and this tile size; null when a file is to be made.</summary>
            public TerrainLayer? Layer { get; set; }

            public bool Fits(TerrainLayer? layer)
            {
                return layer != null && layer.diffuseTexture == Diffuse && layer.normalMapTexture == Normal && Mathf.Approximately(layer.tileSize.x, TileSize)
                       && Mathf.Approximately(layer.tileSize.y, TileSize);
            }

            public bool SameAs(LayerPlan other)
            {
                return Diffuse == other.Diffuse && Normal == other.Normal && Mathf.Approximately(TileSize, other.TileSize);
            }
        }

        /// <summary>What the calculation relies on, as it was when it began, to see whether someone has changed it since.</summary>
        private sealed class Snapshot
        {
            public float[,] Heights { get; private set; } = new float[0, 0];

            public float[,,] Alphamaps { get; private set; } = new float[0, 0, 0];

            public TerrainLayer[] Layers { get; private set; } = new TerrainLayer[0];

            public static Snapshot Of(TerrainData data, SampleRect window, SampleRect cells, TerrainLayer[] layers)
            {
                return new Snapshot
                {
                    Heights = data.GetHeights(window.Column, window.Row, window.Columns, window.Rows),
                    Alphamaps = data.alphamapLayers == 0 ? new float[0, 0, 0] : data.GetAlphamaps(cells.Column, cells.Row, cells.Columns, cells.Rows),
                    Layers = (TerrainLayer[])layers.Clone()
                };
            }

            public bool Equals(Snapshot other)
            {
                return Layers.SequenceEqual(other.Layers) && FloatArrays.Same(Heights, other.Heights) && FloatArrays.Same(Alphamaps, other.Alphamaps);
            }
        }
    }
}
