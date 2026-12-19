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

namespace UnityAiBridge.Tools
{
    /// <summary>One texture layer of a terrain, as it is after set_terrain_layers.</summary>
    public sealed class TerrainLayerInfo
    {
        public int Index { get; set; }

        /// <summary>The TerrainLayer file.</summary>
        public string Asset { get; set; } = "";

        /// <summary>Null when the layer has no texture.</summary>
        public string? Diffuse { get; set; }

        public string? Normal { get; set; }

        /// <summary>Metres that one copy of the texture covers along x.</summary>
        public float TileSize { get; set; }

        /// <summary>The same along z.</summary>
        public float TileSizeZ { get; set; }

        /// <summary>The index that the layer had before: its painting came along. Null for a layer that is new to the terrain.</summary>
        public int? PreviousIndex { get; set; }

        /// <summary>True when the file was there already and is used as it is, false when it is new.</summary>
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

        // A float is 4 bytes: so many weights take 128 MB, and painting holds them twice, as they were and as they will be.
        private const long MaxPainted = 32_000_000;
        private const long MaxWeights = 64_000_000;
        private const int StripRows = 128;

        [BridgeTool(
            "set_terrain_layers",
            "Sets the texture layers of a terrain, in order; the list replaces the present one. Layer 0 is the one that paint_terrain starts with. "
            + "Name a layer that is there by 'index' (get_terrain_info shows them) or by its texture: it keeps its place on the ground and all its settings, also when its texture, normal map or tile size changes. "
            + "A changed or new layer gets a TerrainLayer file of its own in the folder of the terrain data; a file that is there is never changed. "
            + "A layer that is left out goes. When it holds ground, the call is refused unless 'removePainted' is true; its ground then goes to the other layers. "
            + "A new layer has no ground until paint_terrain puts it on. A terrain without layers gets layer 0 everywhere. The answer has the share of the ground of each layer.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static TerrainLayersSet SetTerrainLayers(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("All layers in their new order, 1 to 16, those that stay too. Two layers with the same textures and tile size are refused.")] List<TerrainLayerSpec> layers,
            [ToolParam("True: layers that are left out lose the ground that they hold. Default: false, the call is refused then.")] bool removePainted = false)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            if (SplatRules.LayersProblem(layers) is { } problem)
            {
                throw Invalid(problem);
            }

            var data = target.Data;
            var present = data.terrainLayers;
            var warnings = new List<string>();
            var plans = TerrainLayerPlans.Make(context, target, present, layers, warnings);
            try
            {
                return SetLayers(context, target, present, plans, warnings, removePainted);
            }
            finally
            {
                TerrainLayerPlans.Discard(plans);
            }
        }

        private static TerrainLayersSet SetLayers(ToolContext context, TerrainTarget target, TerrainLayer[] present, List<TerrainLayerPlan> plans, List<string> warnings, bool removePainted)
        {
            var data = target.Data;
            var resolution = data.alphamapResolution;
            if ((long)resolution * resolution * (Math.Max(present.Length, plans.Count) + plans.Count) > MaxWeights)
            {
                throw Invalid($"The texture map of the terrain, {resolution} x {resolution} cells, is too big to change its layers in one call.");
            }

            var watch = Stopwatch.StartNew();
            var existing = present.Length > 0 && data.alphamapLayers > 0 ? data.GetAlphamaps(0, 0, resolution, resolution) : null;
            var removed = existing == null ? new List<(string Name, string Share)>() : RemovedOf(existing, present, plans);
            if (removed.Count > 0 && !removePainted)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'layers' leaves out {string.Join(" and ", removed.Select(r => $"{r.Name} with {r.Share} of the ground"))}. Nothing was changed.",
                    "To keep a layer with its painting, name it too, such as {\"index\": 1}. With removePainted true the ground goes to the other layers.");
            }

            AssetEditTools.SavePending(target.Path);
            context.Files.Backup(target.Path);
            var created = new List<string>();
            try
            {
                var chosen = plans.Select(p => p.Layer != null ? p.Layer : Create(context, target.Path, p.Draft!, created)).ToArray();
                var map = plans.Select(p => existing != null && p.Source < existing.GetLength(2) ? p.Source : -1).ToList();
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
                warnings.AddRange(removed.Select(r => $"The old {r.Name} had {r.Share} of the ground. That went to the other layers."));
                target.WarnOfOthers(warnings);

                ToolLog.Trace(
                    $"Terrain {target.Path} got {chosen.Length} layers, request {context.RequestId}: {created.Count} new files, {chosen.Length - created.Count} used again, "
                    + $"{(isSame ? "weights kept" : "weights written")}, {watch.ElapsedMilliseconds} ms.");
                return new TerrainLayersSet
                {
                    Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                    Asset = target.Path,
                    Layers = chosen.Select((layer, i) => Describe(layer, i, plans[i].Source, !created.Contains(AssetDatabase.GetAssetPath(layer)), shares[i])).ToList(),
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
            if ((long)cells.Columns * cells.Rows * layers.Length > MaxPainted)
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
            var (result, shares, changed) = await Task.Run(
                () =>
                {
                    var painted = SplatRules.Calculate(surface, cells, resolution, position, size, rules, layers.Length, chosenSeed, keepExisting ? snapshot.Alphamaps : null, token);
                    return (painted, SplatRules.Shares(painted.Weights), ChangedCells(snapshot.Alphamaps, painted.Weights));
                },
                token);
            var calculationMs = watch.ElapsedMilliseconds;

            watch.Restart();
            token.ThrowIfCancellationRequested();
            target.RequireSame();
            if (!snapshot.IsStillIn(data, window, cells))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The layers, the heights or the textures of the terrain were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.",
                    "Look at the terrain again, then repeat the command when nobody works on it.");
            }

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

            var writeMs = watch.ElapsedMilliseconds;
            var warnings = new List<string>();
            for (var i = 0; i < rules.Count; i++)
            {
                if (result.RuleCells[i] == 0)
                {
                    warnings.Add($"Rule {i + 1} applied nowhere in the region: no cell has a height, a slope and a noise that it takes. Look at the relief with the heights of the terrain, then change the rule.");
                }
            }

            target.WarnOfOthers(warnings);
            ToolLog.Trace(
                $"Terrain {target.Path} painted, request {context.RequestId}: seed {chosenSeed}, {rules.Count} rules, keepExisting {keepExisting}, {cells.Columns}x{cells.Rows} cells from {cells.Column},{cells.Row}, "
                + $"{changed} changed, shares {string.Join(" ", shares.Select(s => Percent(s)))}, calculated in {calculationMs} ms, written in {writeMs} ms.");
            var answer = new PaintedTerrain
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                Seed = chosenSeed,
                Region = SplatRules.ToRegion(cells, target.Position, target.Size, resolution),
                Cells = cells.Columns * cells.Rows,
                ChangedCells = changed,
                Layers = layers.Select((layer, i) => new LayerShare { Index = i, Name = layer.name, Share = Math.Round(shares[i], 4) }).ToList(),
                CalculationMs = calculationMs,
                WriteMs = writeMs,
                Warnings = warnings.Count > 0 ? warnings : null
            };
            // The dispatcher reads the file now, which takes its time too. The terrain may be gone after this; the painting is saved.
            await TerrainWriter.NextUpdate();
            return answer;
        }

        // ----- layers -----

        // The layers that hold ground and are not in the plans, each with its share.
        private static List<(string Name, string Share)> RemovedOf(float[,,] weights, TerrainLayer[] present, List<TerrainLayerPlan> plans)
        {
            var cells = SplatRules.CellsOfLayers(weights);
            var shares = SplatRules.Shares(weights);
            return Enumerable.Range(0, cells.Length).Where(i => cells[i] > 0 && plans.All(plan => plan.Source != i))
                .Select(i => ($"layer {i} ({(i < present.Length && present[i] != null ? present[i].name : "no file")})", shares[i] < 0.001 ? "less than 0.1%" : Percent(shares[i]))).ToList();
        }

        private static TerrainLayer Create(ToolContext context, string terrainPath, TerrainLayer layer, List<string> created)
        {
            var folder = Path.GetDirectoryName(terrainPath)!.Replace('\\', '/');
            var name = layer.diffuseTexture != null ? layer.diffuseTexture.name : "Layer";
            var path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{Path.GetFileNameWithoutExtension(terrainPath)}_{name}{TerrainLayerPlans.Extension}");
            context.Files.RegisterCreated(path);
            AssetDatabase.CreateAsset(layer, path);
            if (!AssetDatabase.Contains(layer))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{path}'.", "The reason is in the Unity console.");
            }

            created.Add(path);
            return layer;
        }

        private static TerrainLayerInfo Describe(TerrainLayer layer, int index, int source, bool reused, double share)
        {
            return new TerrainLayerInfo
            {
                Index = index,
                Asset = AssetDatabase.GetAssetPath(layer),
                Diffuse = layer.diffuseTexture == null ? null : AssetDatabase.GetAssetPath(layer.diffuseTexture),
                Normal = layer.normalMapTexture == null ? null : AssetDatabase.GetAssetPath(layer.normalMapTexture),
                TileSize = layer.tileSize.x,
                TileSizeZ = layer.tileSize.y,
                PreviousIndex = source < 0 ? (int?)null : source,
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

            // The texture map in strips: a second copy of the whole could take 128 MB.
            public bool IsStillIn(TerrainData data, SampleRect window, SampleRect cells)
            {
                if (!Layers.SequenceEqual(data.terrainLayers) || data.alphamapLayers != Alphamaps.GetLength(2)
                    || !FloatArrays.Same(Heights, data.GetHeights(window.Column, window.Row, window.Columns, window.Rows)))
                {
                    return false;
                }

                for (var first = 0; first < cells.Rows; first += StripRows)
                {
                    var rows = Math.Min(StripRows, cells.Rows - first);
                    if (!FloatArrays.HasPart(Alphamaps, first * cells.Columns * Layers.Length, data.GetAlphamaps(cells.Column, cells.Row + first, cells.Columns, rows)))
                    {
                        return false;
                    }
                }

                return true;
            }
        }
    }
}
