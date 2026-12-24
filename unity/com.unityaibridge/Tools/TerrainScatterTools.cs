#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>Where plants may grow. Every rule that is given must be met; the soft edges of the ranges thin the plants out.</summary>
    public sealed class TerrainScatterRules
    {
        [ToolParam("Only at these world heights (y), metres. Default: at any height.")]
        public TerrainRange? Height { get; set; }

        [ToolParam("Only at these slopes, degrees: 0 is flat ground, 90 a wall. Default: at any slope.")]
        public TerrainRange? Slope { get; set; }

        [ToolParam("Patches that thin the plants out, so that they grow in groups. Default: none.")]
        public TerrainNoise? Noise { get; set; }

        [ToolParam("Only where these texture layers show, as indices in the layers of the terrain; where they are painted in part, the plants are as thin. Default: on every layer.")]
        public List<int>? Layers { get; set; }

        [ToolParam("Rectangles where nothing grows, such as a flattened building site. Up to 100.")]
        public List<TerrainRegion>? Exclude { get; set; }

        /// <returns>Null when the rules can be used on a terrain with this many texture layers.</returns>
        internal string? Problem(int layers)
        {
            const int MaxExclude = 100;
            var excluded = Exclude ?? new List<TerrainRegion>();
            if (SplatRules.RangeProblem(Height, "rules.height") is { } height)
            {
                return height;
            }

            if (SplatRules.RangeProblem(Slope, "rules.slope") is { } slope)
            {
                return slope;
            }

            if (SplatRules.NoiseProblem(Noise) is { } noise)
            {
                return noise.Replace("'noise", "'rules.noise");
            }

            if (excluded.Count > MaxExclude)
            {
                return $"'rules.exclude' may have up to {MaxExclude} rectangles, got {excluded.Count}.";
            }

            for (var i = 0; i < excluded.Count; i++)
            {
                if (excluded[i] == null)
                {
                    return $"'rules.exclude[{i}]' is empty.";
                }

                if (excluded[i].ProblemOf($"rules.exclude[{i}]") is { } region)
                {
                    return region;
                }
            }

            if (Layers != null && Layers.Count > 0)
            {
                if (layers == 0)
                {
                    return "'rules.layers' is given, but the terrain has no texture layers.";
                }

                if (Layers.Any(l => l < 0 || l >= layers))
                {
                    return $"'rules.layers' must be from 0 to {layers - 1}, the terrain has {layers} layers, got {Layers.First(l => l < 0 || l >= layers)}.";
                }
            }

            return null;
        }
    }

    public sealed class TreeSpec
    {
        [JsonRequired]
        [ToolParam("The tree prefab: an asset path such as Assets/Trees/Pine.prefab, or a guid. A prefab with a LODGroup is best: without one Unity cannot turn the tree.")]
        public string Prefab { get; set; } = "";

        [ToolParam("How often this tree is chosen, compared with the others in the list. Default: 1.")]
        public float? Weight { get; set; }

        [ToolParam("The smallest scale of a tree, 1 is as the prefab. Default: 0.8.")]
        public float? MinScale { get; set; }

        [ToolParam("The largest scale of a tree. Default: 1.2.")]
        public float? MaxScale { get; set; }
    }

    public sealed class TreeUse
    {
        public string Prefab { get; set; } = "";

        /// <summary>The index of the tree among the tree prototypes of the terrain.</summary>
        public int Prototype { get; set; }

        /// <summary>True when the prefab was new to the terrain, false when its prototype was there already.</summary>
        public bool Added { get; set; }

        public int Placed { get; set; }
    }

    /// <summary>Why some of the places that were tried got no plant.</summary>
    public sealed class ScatterRejections
    {
        /// <summary>The rules did not take the place: its height, slope, noise or layers.</summary>
        public int Rules { get; set; }

        /// <summary>Another tree was nearer than 'minDistance'.</summary>
        public int Distance { get; set; }

        /// <summary>The place was in a rectangle of 'exclude'.</summary>
        public int Excluded { get; set; }
    }

    public sealed class ScatteredTrees
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        /// <summary>The same arguments with this seed on the same ground give the same trees.</summary>
        public int Seed { get; set; }

        /// <summary>The ground that was planted: 'region' without what lies outside of the terrain, or the whole terrain.</summary>
        public TerrainRegion Region { get; set; } = new TerrainRegion();

        /// <summary>How many places were tried: one in each square of a net that the density asks for.</summary>
        public int Candidates { get; set; }

        public int Placed { get; set; }

        /// <summary>All trees of the terrain now, the user's included.</summary>
        public int TreesTotal { get; set; }

        public List<TreeUse> Trees { get; set; } = new List<TreeUse>();

        public ScatterRejections Rejected { get; set; } = new ScatterRejections();

        public long CalculationMs { get; set; }

        public long WriteMs { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class ScatteredDetails
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        public int Seed { get; set; }

        /// <summary>What was planted: the cells of the detail map that lie in 'region', or the whole terrain.</summary>
        public TerrainRegion Region { get; set; } = new TerrainRegion();

        /// <summary>The index of the grass among the detail prototypes of the terrain; -1 when nothing grew and the terrain was not changed.</summary>
        public int Prototype { get; set; }

        /// <summary>True when the grass was new to the terrain.</summary>
        public bool Added { get; set; }

        public int Cells { get; set; }

        /// <summary>The cells that got some grass.</summary>
        public int PlantedCells { get; set; }

        public long CalculationMs { get; set; }

        public long WriteMs { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class ClearedVegetation
    {
        public ObjectRef Terrain { get; set; } = new ObjectRef();

        public string Asset { get; set; } = "";

        public int TreesRemoved { get; set; }

        public int TreesLeft { get; set; }

        /// <summary>The cells of the detail map that had grass of some kind and have none now.</summary>
        public int GrassCellsCleared { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class PlacedObject
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string Terrain { get; set; } = "";

        public Vector3 From { get; set; }

        public Vector3 To { get; set; }

        /// <summary>The slope of the ground under the object, degrees.</summary>
        public float Slope { get; set; }
    }

    public sealed class PlacedOnTerrain
    {
        public List<PlacedObject> Placed { get; set; } = new List<PlacedObject>();
    }

    /// <summary>Trees, grass and the objects that stand on the ground of a terrain.</summary>
    public static class TerrainScatterTools
    {
        private const string Category = "Terrain";
        private const int MaxPrefabs = 20;
        private const int MaxPlaced = 1000;
        private const int WarnTrees = 20000;
        private const float MaxDensity = 10_000_000;
        private const long MaxCells = 64_000_000;
        // Clearing holds the editor for as long as it works.
        private const long MaxCleared = 32_000_000;

        [BridgeTool(
            "scatter_trees",
            "Plants trees on a terrain by rules on height, slope, noise and painted layers, such as pines on gentle ground below the snow. The trees are part of the terrain data. "
            + "'density' is how many trees to the hectare (100 x 100 m) grow where the rules apply in full; they stand in an even spread, not in rows, at least 'minDistance' apart, "
            + "also from the trees that are there already. The trees that are there already are never removed or changed: clear_vegetation does that. "
            + "A prefab that is new to the terrain becomes a tree prototype once. One call tries at most 50000 places: plant a big terrain in parts, with 'region'. "
            + "The answer has the seed, the number of trees and why places were left empty; with the same arguments, seed and ground the forest repeats. "
            + "When the user changes the terrain meanwhile, the command is refused and the work of the user stays.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static async Task<ScatteredTrees> ScatterTrees(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The trees, 1 to 20. Each place gets one of them by chance, by its weight.")] List<TreeSpec> prefabs,
            [ToolParam("Trees to the hectare (100 x 100 m) where the rules apply in full: 10 is a sparse wood, 500 a dense forest.")] float density,
            [ToolParam("Where the trees may grow. Default: everywhere.")] TerrainScatterRules? rules = null,
            [ToolParam("The least distance between two trees, metres, also to the trees that are there already. 0: no limit. Default: 0.")] float minDistance = 0,
            [ToolParam("Decides the places, the trees and the noise of the rules. Default: a random one, which is in the answer.")] int? seed = null,
            [ToolParam("Only this rectangle is planted, as far as it is over the terrain. Default: the whole terrain.")] TerrainRegion? region = null)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            var data = target.Data;
            var specs = CheckTrees(prefabs);
            CheckDensity(density, minDistance);
            if (rules?.Problem(data.terrainLayers.Length) is { } problem)
            {
                throw Invalid(problem);
            }

            var area = ScatterArea.Of(region, target.Position, target.Size);
            RequireWithinLimit(area, density);
            var warnings = new List<string>();
            var loaded = specs.Select(s => LoadTree(context, s, warnings)).ToList();
            for (var i = 0; i < loaded.Count; i++)
            {
                if (loaded.IndexOf(loaded[i]) != i)
                {
                    throw Invalid($"The prefab '{AssetDatabase.GetAssetPath(loaded[i])}' is in the list twice. Give it once, with its weight.");
                }
            }

            var chosenSeed = seed ?? new System.Random().Next();
            AssetEditTools.SavePending(target.Path);
            var snapshot = Snapshot.Of(target, area, rules?.Layers, true, null, null);
            var surface = new SplatSurface(snapshot.Heights, snapshot.Window, target.Resolution, target.Position, target.Size);
            var field = new ScatterField(surface, rules, chosenSeed, snapshot.Share);
            var position = target.Position;
            var size = target.Size;
            var present = snapshot.Trees!;
            var existing = present.Select(t => ((double)position.x + (double)t.position.x * size.x, (double)position.z + (double)t.position.z * size.z)).ToList();
            var token = context.CancellationToken;
            context.ReportProgress(0.05f, "Calculating the places of the trees");
            var watch = Stopwatch.StartNew();
            var outcome = await Task.Run(() => ScatterSampler.Sample(area, density, minDistance, chosenSeed, field.IsExcluded, field.Weight, existing, token), token);
            var calculationMs = watch.ElapsedMilliseconds;

            watch.Restart();
            token.ThrowIfCancellationRequested();
            target.RequireSame();
            RequireUnchanged(snapshot, Snapshot.Of(target, area, rules?.Layers, true, null, null));
            var prototypes = snapshot.TreePrototypes.ToList();
            var uses = ChooseTrees(specs, loaded, outcome.Points, prototypes);
            var instances = BuildTrees(specs, uses, outcome.Points, surface, target);
            var all = new TreeInstance[present.Length + instances.Count];
            Array.Copy(present, all, present.Length);
            instances.CopyTo(all, present.Length);
            if (instances.Count > 0)
            {
                context.ReportChange(
                    ScenePaths.Of(target.Terrain.transform) ?? target.Path, $"{present.Length} trees", $"{all.Length} trees, {instances.Count} planted by seed {chosenSeed}");
                AssetEditTools.SavePending(target.Path);
                context.Files.Backup(target.Path);
                try
                {
                    if (prototypes.Count != snapshot.TreePrototypes.Length)
                    {
                        data.treePrototypes = prototypes.ToArray();
                    }

                    data.SetTreeInstances(all, false);
                    AssetEditTools.Save(data, target.Path);
                }
                catch (Exception e)
                {
                    ToolLog.Trace($"Terrain {target.Path}, request {context.RequestId}: the trees are taken back: {ToolLog.Short(e.Message)}");
                    data.SetTreeInstances(present, false);
                    data.treePrototypes = snapshot.TreePrototypes;
                    EditorUtility.ClearDirty(data);
                    throw;
                }
            }

            AddTreeWarnings(warnings, outcome, all.Length);
            target.WarnOfOthers(warnings);
            ToolLog.Trace(
                $"Terrain {target.Path} planted, request {context.RequestId}: seed {chosenSeed}, density {density}/ha, minDistance {minDistance}, {loaded.Count} prefabs, {outcome.Candidates} places tried, "
                + $"{instances.Count} trees placed, rejected by rules {outcome.ByRules}, distance {outcome.ByDistance}, exclude {outcome.ByExclusion}, {present.Length} there before, "
                + $"calculated in {calculationMs} ms, written in {watch.ElapsedMilliseconds} ms.");
            return new ScatteredTrees
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                Seed = chosenSeed,
                Region = area.ToRegion(),
                Candidates = outcome.Candidates,
                Placed = instances.Count,
                TreesTotal = all.Length,
                Trees = uses.Select(u => new TreeUse { Prefab = AssetDatabase.GetAssetPath(u.Prefab), Prototype = u.Prototype, Added = u.Added, Placed = u.Placed }).ToList(),
                Rejected = new ScatterRejections { Rules = outcome.ByRules, Distance = outcome.ByDistance, Excluded = outcome.ByExclusion },
                CalculationMs = calculationMs,
                WriteMs = watch.ElapsedMilliseconds,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        [BridgeTool(
            "scatter_details",
            "Grows grass, flowers or small meshes on a terrain by the same rules as scatter_trees: height, slope, noise, painted layers and excluded rectangles. "
            + "Give a texture for grass that is drawn as flat pictures, or a prefab with a mesh for stones or bushes. The detail is a prototype of the terrain that is added once; "
            + "the cells of its layer inside of 'region' are written again, the other cells and the other details stay. 'density' is from above 0 to 1, how thick the grass stands where the rules apply in full. "
            + "Thin grass stands in some of the cells, chosen by the seed. The answer has the seed and the number of cells with grass; with the same arguments, seed and ground the grass repeats. "
            + "When the user changes the terrain meanwhile, the command is refused and the work of the user stays.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static async Task<ScatteredDetails> ScatterDetails(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("A texture (a path or guid) for grass, or a prefab with a mesh.")] string prefabOrTexture,
            [ToolParam("Where the grass may grow. Default: everywhere.")] TerrainScatterRules? rules = null,
            [ToolParam("From above 0 to 1: how thick the grass stands where the rules apply in full, 1 is the most that a cell of the detail map can hold. Default: 0.5.")] float density = 0.5f,
            [ToolParam("Only this rectangle is planted, as far as the cells of the detail map reach; the rest stays. Default: the whole terrain.")] TerrainRegion? region = null,
            [ToolParam("Decides the noise of the rules and the cells of thin grass. Default: a random one, which is in the answer.")] int? seed = null)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            var data = target.Data;
            if (!(density > 0 && density <= 1))
            {
                throw Invalid(FormattableString.Invariant($"'density' must be above 0 and at most 1, got {density}."));
            }

            if (rules?.Problem(data.terrainLayers.Length) is { } problem)
            {
                throw Invalid(problem);
            }

            var detailResolution = data.detailResolution;
            if (detailResolution <= 0)
            {
                throw Invalid("The terrain has no detail map, so it cannot hold grass.");
            }

            var cells = SplatRules.Cells(region, target.Position, target.Size, detailResolution, "detail map");
            if ((long)cells.Columns * cells.Rows > MaxCells)
            {
                throw Invalid($"{cells.Columns} x {cells.Rows} cells are too many for one call. Plant the terrain in parts, with 'region'.");
            }

            var warnings = new List<string>();
            var kind = LoadDetail(context, prefabOrTexture);
            var covered = SplatRules.ToRegion(cells, target.Position, target.Size, detailResolution);
            var area = ScatterArea.Of(covered, target.Position, target.Size);
            var chosenSeed = seed ?? new System.Random().Next();
            AssetEditTools.SavePending(target.Path);
            var prototypes = data.detailPrototypes;
            var there = IndexOf(prototypes, kind);
            var snapshot = Snapshot.Of(target, area, rules?.Layers, false, cells, there >= 0 ? there : (int?)null);
            var surface = new SplatSurface(snapshot.Heights, snapshot.Window, target.Resolution, target.Position, target.Size);
            var field = new ScatterField(surface, rules, chosenSeed, snapshot.Share);
            var position = target.Position;
            var size = target.Size;
            // 255 or 16, by the scatter mode of the terrain.
            var most = data.maxDetailScatterPerRes;
            var token = context.CancellationToken;
            context.ReportProgress(0.05f, "Calculating the grass");
            var watch = Stopwatch.StartNew();
            var calculated = await Task.Run(() => ScatterSampler.DetailCounts(field, cells, detailResolution, position, size, density, most, chosenSeed, token), token);
            var calculationMs = watch.ElapsedMilliseconds;

            watch.Restart();
            token.ThrowIfCancellationRequested();
            target.RequireSame();
            RequireUnchanged(snapshot, Snapshot.Of(target, area, rules?.Layers, false, cells, there >= 0 ? there : (int?)null));
            var layer = there >= 0 ? there : prototypes.Length;
            // Grass that is not there is no reason to add a prototype for it.
            var isWritten = calculated.Planted > 0 || there >= 0;
            if (isWritten)
            {
                context.ReportChange(
                    ScenePaths.Of(target.Terrain.transform) ?? target.Path, "grass of " + cells.Columns + " x " + cells.Rows + " cells", $"{calculated.Planted} cells with grass, seed {chosenSeed}");
                AssetEditTools.SavePending(target.Path);
                context.Files.Backup(target.Path);
                try
                {
                    if (there < 0)
                    {
                        data.detailPrototypes = prototypes.Concat(new[] { kind.NewPrototype() }).ToArray();
                    }

                    data.SetDetailLayer(cells.Column, cells.Row, layer, calculated.Counts);
                    AssetEditTools.Save(data, target.Path);
                }
                catch (Exception e)
                {
                    ToolLog.Trace($"Terrain {target.Path}, request {context.RequestId}: the grass is taken back: {ToolLog.Short(e.Message)}");
                    if (there < 0)
                    {
                        data.detailPrototypes = prototypes;
                    }
                    else if (snapshot.Grass != null)
                    {
                        data.SetDetailLayer(cells.Column, cells.Row, layer, snapshot.Grass);
                    }

                    EditorUtility.ClearDirty(data);
                    throw;
                }
            }

            if (calculated.Planted == 0)
            {
                var outcome = isWritten ? "The grass that was in the region is gone. " : "The terrain was not changed. ";
                warnings.Add(
                    calculated.Reached > 0
                        ? $"No cell got any grass: the rules take {calculated.Reached} cells, but with so low a 'density' not one of them was chosen. {outcome}Give a higher 'density' or a bigger region."
                        : "No cell got any grass: no cell of the region has a height, a slope and a noise that the rules take, or all of it is in 'exclude'. "
                          + outcome + "Look at the relief of the terrain, then change the rules.");
            }

            target.WarnOfOthers(warnings);

            ToolLog.Trace(
                $"Terrain {target.Path} grown with grass, request {context.RequestId}: seed {chosenSeed}, density {density}, {kind.Name}, prototype {layer} ({(there < 0 ? "new" : "there already")}), "
                + $"{cells.Columns}x{cells.Rows} cells from {cells.Column},{cells.Row}, {calculated.Planted} with grass, calculated in {calculationMs} ms, written in {watch.ElapsedMilliseconds} ms.");
            return new ScatteredDetails
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                Seed = chosenSeed,
                Region = covered,
                Prototype = isWritten ? layer : -1,
                Added = isWritten && there < 0,
                Cells = cells.Columns * cells.Rows,
                PlantedCells = calculated.Planted,
                CalculationMs = calculationMs,
                WriteMs = watch.ElapsedMilliseconds,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        [BridgeTool(
            "clear_vegetation",
            "Removes the trees and the grass of a terrain inside of a rectangle, the user's too. The prototypes (the kinds of tree and grass) stay, so that scatter_trees and scatter_details can plant again. "
            + "Trees count by their place; grass by the cells of the detail map whose centre is in the rectangle. Without 'region' the whole terrain is cleared. The answer says how many trees and cells were removed.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false, Destructive = true)]
        public static ClearedVegetation ClearVegetation(
            ToolContext context,
            [ToolParam(TerrainTools.TerrainText)] string terrain,
            [ToolParam("The rectangle to clear. Default: the whole terrain.")] TerrainRegion? region = null,
            [ToolParam("Remove the trees. Default: true.")] bool trees = true,
            [ToolParam("Remove the grass and the other details. Default: true.")] bool details = true)
        {
            var target = TerrainAccess.FindEditable(context, terrain);
            var data = target.Data;
            if (!trees && !details)
            {
                throw Invalid("'trees' and 'details' are both false, so there is nothing to clear.");
            }

            if (region?.ProblemOf("region") is { } problem)
            {
                throw Invalid(problem);
            }

            AssetEditTools.SavePending(target.Path);
            var present = data.treeInstances;
            var kept = trees ? Array.FindAll(present, t => !Covers(region, target, t)) : present;
            var removed = present.Length - kept.Length;
            var grass = details ? GrassIn(data, region, target) : new GrassCells(null, new List<(int, int[,])>(), 0);
            var cleared = grass.Covered;
            var warnings = new List<string>();
            if (removed == 0 && grass.Layers.Count == 0)
            {
                warnings.Add("There were no trees and no grass in the region. Nothing was changed.");
            }
            else
            {
                context.ReportChange(
                    ScenePaths.Of(target.Terrain.transform) ?? target.Path, $"{present.Length} trees, {cleared} cells with grass", $"{kept.Length} trees, no grass in the region");
                context.Files.Backup(target.Path);
                try
                {
                    if (removed > 0)
                    {
                        data.SetTreeInstances(kept, false);
                    }

                    var nothing = grass.Layers.Count == 0 ? null : new int[grass.Cells!.Value.Rows, grass.Cells.Value.Columns];
                    foreach (var (layer, _) in grass.Layers)
                    {
                        data.SetDetailLayer(grass.Cells!.Value.Column, grass.Cells.Value.Row, layer, nothing);
                    }

                    AssetEditTools.Save(data, target.Path);
                }
                catch (Exception e)
                {
                    ToolLog.Trace($"Terrain {target.Path}, request {context.RequestId}: the vegetation is taken back: {ToolLog.Short(e.Message)}");
                    data.SetTreeInstances(present, false);
                    foreach (var (layer, counts) in grass.Layers)
                    {
                        data.SetDetailLayer(grass.Cells!.Value.Column, grass.Cells.Value.Row, layer, counts);
                    }

                    EditorUtility.ClearDirty(data);
                    throw;
                }
            }

            target.WarnOfOthers(warnings);
            ToolLog.Trace(
                $"Terrain {target.Path} cleared, request {context.RequestId}: region {(region == null ? "whole" : FormattableString.Invariant($"{region.X},{region.Z} {region.Width}x{region.Length}"))}, "
                + $"{removed} trees removed, {kept.Length} left, {cleared} cells of {grass.Layers.Count} grass layers cleared.");
            return new ClearedVegetation
            {
                Terrain = ComponentTools.RefOf(context, target.Terrain.gameObject),
                Asset = target.Path,
                TreesRemoved = removed,
                TreesLeft = kept.Length,
                GrassCellsCleared = cleared,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        [BridgeTool(
            "place_on_terrain",
            "Puts objects of the open scenes on the ground: each object keeps its x and z, and its position goes to the surface of the terrain below it, plus 'offset' metres up. "
            + "With 'alignToNormal' the object is also tilted so that its up direction follows the ground, and keeps its heading as far as it can. "
            + "The terrain is the one that has the object over it; where two terrains overlap, the higher one. An object that is over no terrain stops the call, and nothing is moved. "
            + "The pivot of the object is put on the ground, so an object whose pivot is in its middle needs an 'offset'. An object that is not named moves with its parent; one that is named gets its own place on the ground. The move is one step of Undo.",
            Category = Category)]
        public static PlacedOnTerrain PlaceOnTerrain(
            ToolContext context,
            [ToolParam("The objects: ids or scene paths. 1 to 1000, each once. A terrain cannot be put on a terrain.")] List<string> targets,
            [ToolParam("Tilt the objects so that they stand on the slope. Default: false, they stay upright.")] bool alignToNormal = false,
            [ToolParam("Metres above the ground, straight up; may be below 0 to sink the object. Default: 0.")] float offset = 0)
        {
            if (targets == null || targets.Count == 0 || targets.Count > MaxPlaced)
            {
                throw Invalid($"'targets' must have from 1 to {MaxPlaced} objects, got {targets?.Count ?? 0}.");
            }

            if (!(Math.Abs(offset) <= TerrainOperations.MaxLength))
            {
                throw Invalid(FormattableString.Invariant($"'offset' must be from {-TerrainOperations.MaxLength} to {TerrainOperations.MaxLength}, got {offset}."));
            }

            var terrains = SceneAccess.AllRoots().SelectMany(r => r.GetComponentsInChildren<Terrain>(false)).Where(t => t.terrainData != null).ToList();
            if (terrains.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The open scenes have no active terrain. Nothing was changed.", "create_terrain makes one.");
            }

            terrains.ForEach(t => TerrainTarget.Sync(t.terrainData));
            var plans = new List<Placement>();
            foreach (var reference in targets)
            {
                var go = context.Objects.Resolve<GameObject>(reference);
                SceneAccess.RequireSceneObject(go, reference);
                if (plans.Any(p => p.Go == go))
                {
                    throw Invalid($"'{reference}' is given twice. Name each object once.");
                }

                if (go.GetComponent<Terrain>() != null)
                {
                    throw Invalid($"'{reference}' is a terrain, which cannot be put on a terrain.");
                }

                plans.Add(Plan(go, reference, terrains, alignToNormal, offset));
            }

            // Parents first: they take their children along.
            foreach (var plan in plans.OrderBy(p => p.Go.transform.GetComponentsInParent<Transform>(true).Length))
            {
                Undo.RecordObject(plan.Go.transform, "Place " + plan.Go.name);
                plan.Go.transform.position = plan.To;
                if (alignToNormal)
                {
                    plan.Go.transform.rotation = plan.Rotation;
                }

                SceneAccess.MarkDirty(plan.Go);
            }

            plans.ForEach(p => p.To = p.Go.transform.position);

            ToolLog.Trace(
                $"Placed on terrain, request {context.RequestId}: {plans.Count} objects, alignToNormal {alignToNormal}, offset {offset.ToString(CultureInfo.InvariantCulture)}, "
                + $"moved by {plans.Max(p => (p.To - p.From).magnitude).ToString("0.##", CultureInfo.InvariantCulture)} m at most.");
            return new PlacedOnTerrain
            {
                Placed = plans.Select(p => new PlacedObject
                {
                    Object = ComponentTools.RefOf(context, p.Go), Terrain = ScenePaths.Of(p.Terrain.transform) ?? p.Terrain.name, From = p.From, To = p.To, Slope = p.Slope
                }).ToList()
            };
        }

        // ----- trees -----

        private static List<TreeSpec> CheckTrees(List<TreeSpec>? prefabs)
        {
            if (prefabs == null || prefabs.Count == 0 || prefabs.Count > MaxPrefabs)
            {
                throw Invalid($"'prefabs' must have from 1 to {MaxPrefabs} trees, got {prefabs?.Count ?? 0}.");
            }

            for (var i = 0; i < prefabs.Count; i++)
            {
                var spec = prefabs[i];
                var name = $"prefabs[{i}]";
                var min = spec?.MinScale ?? 0.8f;
                var max = spec?.MaxScale ?? 1.2f;
                var problem = spec == null ? name + " is empty."
                    : string.IsNullOrWhiteSpace(spec.Prefab) ? name + ": 'prefab' is empty."
                    : !(spec.Weight == null || (spec.Weight > 0 && spec.Weight <= 1000)) ? FormattableString.Invariant($"{name}: 'weight' must be above 0 and at most 1000, got {spec.Weight}.")
                    : !(min > 0 && min <= 100 && max > 0 && max <= 100) ? FormattableString.Invariant($"{name}: 'minScale' and 'maxScale' must be above 0 and at most 100, got {min} and {max}.")
                    : min > max ? FormattableString.Invariant($"{name}: 'minScale' ({min}) is above 'maxScale' ({max}).")
                    : null;
                if (problem != null)
                {
                    throw Invalid(problem);
                }
            }

            return prefabs;
        }

        private static void CheckDensity(float density, float minDistance)
        {
            if (!(density > 0 && density <= MaxDensity))
            {
                throw Invalid(FormattableString.Invariant($"'density' must be above 0 and at most {MaxDensity}, got {density}."));
            }

            if (!(minDistance >= 0 && minDistance <= TerrainOperations.MaxLength))
            {
                throw Invalid(FormattableString.Invariant($"'minDistance' must be from 0 to {TerrainOperations.MaxLength}, got {minDistance}."));
            }
        }

        private static void RequireWithinLimit(ScatterArea area, float density)
        {
            var places = ScatterSampler.CandidateCount(area, density);
            if (places > ScatterSampler.MaxCandidates)
            {
                throw new ToolException(
                    ToolErrorCodes.TerrainLimitExceeded,
                    FormattableString.Invariant($"This would try about {places:0} places for trees, and one call may try at most {ScatterSampler.MaxCandidates}. Nothing was changed."),
                    FormattableString.Invariant($"The area is {area.Width:0.#} x {area.Length:0.#} m. Lower 'density', or plant a part of the terrain with 'region' and repeat for the other parts."));
            }
        }

        private static GameObject LoadTree(ToolContext context, TreeSpec spec, List<string> warnings)
        {
            var path = AssetQueryTools.ResolvePath(context, spec.Prefab);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null || !EditorUtility.IsPersistent(prefab))
            {
                throw Invalid($"'{spec.Prefab}' is '{path}', which is not a prefab or a model.");
            }

            if (prefab.GetComponentInChildren<LODGroup>(true) == null)
            {
                warnings.Add(
                    prefab.GetComponent<MeshRenderer>() == null
                        ? $"The tree '{path}' has no LODGroup and no MeshRenderer on its root, so Unity draws nothing of it. Give it a LODGroup."
                        : $"The tree '{path}' has no LODGroup: Unity draws only the MeshRenderer of its root and cannot turn the tree. Give it a LODGroup for varied trees.");
            }

            return prefab;
        }

        // For each spec that has trees, which prototype they use; the ones that are new are put on the list.
        private static List<Use> ChooseTrees(List<TreeSpec> specs, List<GameObject> prefabs, List<ScatterPoint> points, List<TreePrototype> prototypes)
        {
            var total = specs.Sum(s => (double)(s.Weight ?? 1));
            var counts = new int[specs.Count];
            foreach (var point in points)
            {
                counts[Pick(specs, point.Pick, total)]++;
            }

            var uses = new List<Use>();
            for (var i = 0; i < specs.Count; i++)
            {
                if (counts[i] == 0)
                {
                    continue;
                }

                var index = prototypes.FindIndex(p => p != null && p.prefab == prefabs[i]);
                var isNew = index < 0;
                if (isNew)
                {
                    index = prototypes.Count;
                    prototypes.Add(new TreePrototype { prefab = prefabs[i] });
                }

                uses.Add(new Use { Spec = i, Prefab = prefabs[i], Prototype = index, Added = isNew, Placed = counts[i] });
            }

            return uses;
        }

        private static List<TreeInstance> BuildTrees(List<TreeSpec> specs, List<Use> uses, List<ScatterPoint> points, SplatSurface surface, TerrainTarget target)
        {
            var total = specs.Sum(s => (double)(s.Weight ?? 1));
            var prototypeOf = uses.ToDictionary(u => u.Spec, u => u.Prototype);
            var trees = new List<TreeInstance>(points.Count);
            foreach (var point in points)
            {
                var spec = Pick(specs, point.Pick, total);
                var min = specs[spec].MinScale ?? 0.8f;
                var scale = (float)(min + ((specs[spec].MaxScale ?? 1.2f) - min) * point.Size);
                var height = (surface.Height(point.X, point.Z) - target.Position.y) / target.Size.y;
                trees.Add(new TreeInstance
                {
                    position = new Vector3((float)((point.X - target.Position.x) / target.Size.x), Mathf.Clamp01(height), (float)((point.Z - target.Position.z) / target.Size.z)),
                    prototypeIndex = prototypeOf[spec],
                    widthScale = scale,
                    heightScale = scale,
                    rotation = (float)(point.Turn * 2 * Math.PI),
                    // Without colours Unity draws the tree black.
                    color = Color.white,
                    lightmapColor = Color.white
                });
            }

            return trees;
        }

        // The tree is chosen by its share of the weights.
        private static int Pick(List<TreeSpec> specs, double pick, double total)
        {
            var wanted = pick * total;
            double sum = 0;
            for (var i = 0; i < specs.Count; i++)
            {
                sum += specs[i].Weight ?? 1;
                if (wanted < sum)
                {
                    return i;
                }
            }

            return specs.Count - 1;
        }

        private static void AddTreeWarnings(List<string> warnings, ScatterOutcome outcome, int total)
        {
            if (outcome.Points.Count == 0)
            {
                warnings.Add(
                    $"No tree was placed: of {outcome.Candidates} places the rules took away {outcome.ByRules}, 'exclude' {outcome.ByExclusion} and 'minDistance' {outcome.ByDistance}. "
                    + "Look at the relief of the terrain, then change the rules.");
            }
            else if (outcome.ByDistance * 5 > outcome.Candidates)
            {
                warnings.Add(
                    $"'minDistance' held back {outcome.ByDistance} of {outcome.Candidates} places, so there are fewer trees than 'density' asks for. Lower 'minDistance', or lower 'density' to plant fewer.");
            }

            if (total > WarnTrees)
            {
                warnings.Add($"The terrain has {total} trees now. More than {WarnTrees} can lower the frame rate; make some less dense, or give them LOD groups.");
            }
        }

        // ----- details -----

        private static DetailKind LoadDetail(ToolContext context, string reference)
        {
            var path = AssetQueryTools.ResolvePath(context, reference);
            // Not LoadAssetAtPath: a texture may be inside of a bigger file.
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset is Texture2D texture)
            {
                return new DetailKind(path, texture, null);
            }

            if (asset is GameObject prefab)
            {
                var filter = prefab.GetComponentInChildren<MeshFilter>(true);
                if (filter == null || filter.sharedMesh == null || prefab.GetComponentInChildren<MeshRenderer>(true) == null)
                {
                    throw Invalid($"The prefab '{path}' has no MeshFilter with a mesh and a MeshRenderer, so it cannot be a detail.");
                }

                return new DetailKind(path, null, prefab);
            }

            throw Invalid($"'{reference}' is '{path}', which is neither a texture nor a prefab.");
        }

        private static int IndexOf(DetailPrototype[] prototypes, DetailKind kind)
        {
            for (var i = 0; i < prototypes.Length; i++)
            {
                if (kind.Is(prototypes[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        // ----- clearing -----

        private static bool Covers(TerrainRegion? region, TerrainTarget target, TreeInstance tree)
        {
            if (region == null)
            {
                return true;
            }

            var x = target.Position.x + (double)tree.position.x * target.Size.x;
            var z = target.Position.z + (double)tree.position.z * target.Size.z;
            return x >= region.X && x <= (double)region.X + region.Width && z >= region.Z && z <= (double)region.Z + region.Length;
        }

        // The layers of the detail map that have grass in the cells whose centres are in the region.
        private static GrassCells GrassIn(TerrainData data, TerrainRegion? region, TerrainTarget target)
        {
            var layers = new List<(int Layer, int[,] Counts)>();
            var resolution = data.detailResolution;
            var kinds = data.detailPrototypes.Length;
            // No cell lies in a small region, so there is no grass to clear in it.
            var cells = kinds == 0 || resolution <= 0 ? null : SplatRules.FindCells(region, target.Position, target.Size, resolution);
            if (cells == null)
            {
                return new GrassCells(null, layers, 0);
            }

            var c = cells.Value;
            if ((long)c.Columns * c.Rows * kinds > MaxCleared)
            {
                throw Invalid($"{c.Columns} x {c.Rows} cells of the detail map with {kinds} kinds of grass are too many for one call. Clear the terrain in parts, with 'region'.");
            }

            // The cells that have grass of any kind.
            var covered = new bool[c.Rows, c.Columns];
            var count = 0;
            for (var layer = 0; layer < kinds; layer++)
            {
                var counts = data.GetDetailLayer(c.Column, c.Row, c.Columns, c.Rows, layer);
                var isEmpty = true;
                for (var row = 0; row < c.Rows; row++)
                {
                    for (var column = 0; column < c.Columns; column++)
                    {
                        if (counts[row, column] == 0)
                        {
                            continue;
                        }

                        isEmpty = false;
                        count += covered[row, column] ? 0 : 1;
                        covered[row, column] = true;
                    }
                }

                if (!isEmpty)
                {
                    layers.Add((layer, counts));
                }
            }

            return new GrassCells(c, layers, count);
        }

        // ----- placing -----

        private static Placement Plan(GameObject go, string reference, List<Terrain> terrains, bool alignToNormal, float offset)
        {
            var from = go.transform.position;
            Terrain? best = null;
            var surface = float.MinValue;
            foreach (var terrain in terrains)
            {
                var origin = terrain.transform.position;
                var size = terrain.terrainData.size;
                if (from.x < origin.x || from.x > origin.x + size.x || from.z < origin.z || from.z > origin.z + size.z)
                {
                    continue;
                }

                // Unity counts the height from the terrain's own y.
                var height = terrain.SampleHeight(from) + origin.y;
                if (height > surface)
                {
                    best = terrain;
                    surface = height;
                }
            }

            if (best == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    FormattableString.Invariant($"'{reference}' is at x {from.x:0.##}, z {from.z:0.##}, which is over no terrain. Nothing was moved."),
                    "Terrains of the open scenes: " + string.Join(", ", terrains.Select(Extent)) + ".");
            }

            var data = best.terrainData;
            var normal = data.GetInterpolatedNormal((from.x - best.transform.position.x) / data.size.x, (from.z - best.transform.position.z) / data.size.z);
            return new Placement
            {
                Go = go,
                Terrain = best,
                From = from,
                To = new Vector3(from.x, surface + offset, from.z),
                Rotation = alignToNormal ? Quaternion.FromToRotation(go.transform.up, normal) * go.transform.rotation : go.transform.rotation,
                Slope = Vector3.Angle(Vector3.up, normal)
            };
        }

        private static string Extent(Terrain terrain)
        {
            var origin = terrain.transform.position;
            var size = terrain.terrainData.size;
            return FormattableString.Invariant($"{ScenePaths.Of(terrain.transform) ?? terrain.name} (x {origin.x:0.#} to {origin.x + size.x:0.#}, z {origin.z:0.#} to {origin.z + size.z:0.#})");
        }

        // ----- shared -----

        private static void RequireUnchanged(Snapshot before, Snapshot now)
        {
            if (!before.Equals(now))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The heights, the textures, the trees or the grass of the terrain were changed in the editor, such as by the user with a brush, while the command was calculating. Nothing was changed, and the change is kept.",
                    "Look at the terrain again, then repeat the command when nobody works on it.");
            }
        }

        private static ToolException Invalid(string message)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.");
        }

        private sealed class Use
        {
            public int Spec { get; set; }

            public GameObject Prefab { get; set; } = null!;

            public int Prototype { get; set; }

            public bool Added { get; set; }

            public int Placed { get; set; }
        }

        private sealed class Placement
        {
            public GameObject Go { get; set; } = null!;

            public Terrain Terrain { get; set; } = null!;

            public Vector3 From { get; set; }

            public Vector3 To { get; set; }

            public Quaternion Rotation { get; set; }

            public float Slope { get; set; }
        }

        private sealed class GrassCells
        {
            public GrassCells(SampleRect? cells, List<(int Layer, int[,] Counts)> layers, int covered)
            {
                Cells = cells;
                Layers = layers;
                Covered = covered;
            }

            public SampleRect? Cells { get; }

            public List<(int Layer, int[,] Counts)> Layers { get; }

            public int Covered { get; }
        }

        /// <summary>The grass that scatter_details was asked for: a texture or a mesh prefab.</summary>
        private sealed class DetailKind
        {
            public DetailKind(string path, Texture2D? texture, GameObject? prefab)
            {
                Path = path;
                Texture = texture;
                Prefab = prefab;
            }

            public string Path { get; }

            public Texture2D? Texture { get; }

            public GameObject? Prefab { get; }

            public string Name => (Prefab != null ? "mesh " : "texture ") + Path;

            public bool Is(DetailPrototype prototype)
            {
                return Prefab != null ? prototype.usePrototypeMesh && prototype.prototype == Prefab : !prototype.usePrototypeMesh && prototype.prototypeTexture == Texture;
            }

            // As Unity's own dialog makes it: one to two metres, and a texture is drawn as a billboard.
            public DetailPrototype NewPrototype()
            {
                var prototype = new DetailPrototype { minWidth = 1, maxWidth = 2, minHeight = 1, maxHeight = 2 };
                if (Prefab != null)
                {
                    prototype.usePrototypeMesh = true;
                    prototype.prototype = Prefab;
                    prototype.renderMode = DetailRenderMode.VertexLit;
                    prototype.useInstancing = true;
                }
                else
                {
                    prototype.usePrototypeMesh = false;
                    prototype.prototypeTexture = Texture;
                    prototype.renderMode = DetailRenderMode.GrassBillboard;
                }

                return prototype;
            }
        }

        /// <summary>What the calculation relies on, as it was when it began, to see whether someone has changed it since.</summary>
        private sealed class Snapshot
        {
            public SampleRect Window { get; private set; }

            public float[,] Heights { get; private set; } = new float[0, 0];

            public LayerShareMap? Share { get; private set; }

            public TreeInstance[]? Trees { get; private set; }

            public TreePrototype[] TreePrototypes { get; private set; } = new TreePrototype[0];

            public object?[] Details { get; private set; } = new object?[0];

            /// <summary>The cells of the layer that is written, as they were.</summary>
            public int[,]? Grass { get; private set; }

            /// <param name="cells">The cells of the detail map that are written, for grass.</param>
            /// <param name="detailLayer">The layer of the grass when its prototype is there already.</param>
            public static Snapshot Of(TerrainTarget target, ScatterArea area, IReadOnlyList<int>? layers, bool withTrees, SampleRect? cells, int? detailLayer)
            {
                var data = target.Data;
                var window = area.Samples(target.Position, target.Size, target.Resolution);
                var snapshot = new Snapshot
                {
                    Window = window,
                    Heights = data.GetHeights(window.Column, window.Row, window.Columns, window.Rows),
                    Share = layers == null || layers.Count == 0 ? null : ShareOf(target, area, layers),
                    TreePrototypes = data.treePrototypes
                };
                if (withTrees)
                {
                    snapshot.Trees = data.treeInstances;
                }

                if (cells != null)
                {
                    snapshot.Details = data.detailPrototypes.Select(p => p.usePrototypeMesh ? (object?)p.prototype : p.prototypeTexture).ToArray();
                    if (detailLayer != null)
                    {
                        var c = cells.Value;
                        snapshot.Grass = data.GetDetailLayer(c.Column, c.Row, c.Columns, c.Rows, detailLayer.Value);
                    }
                }

                return snapshot;
            }

            public bool Equals(Snapshot other)
            {
                return FloatArrays.Same(Heights, other.Heights)
                       && (Share == null || FloatArrays.Same(Share.Share, other.Share!.Share))
                       && TreePrototypes.Select(p => p.prefab).SequenceEqual(other.TreePrototypes.Select(p => p.prefab))
                       && (Trees == null || SameTrees(Trees, other.Trees!))
                       && Details.SequenceEqual(other.Details)
                       && (Grass == null || SameCounts(Grass, other.Grass));
            }

            private static LayerShareMap ShareOf(TerrainTarget target, ScatterArea area, IReadOnlyList<int> layers)
            {
                var data = target.Data;
                var resolution = data.alphamapResolution;
                var window = area.Cells(target.Position, target.Size, resolution);
                if (data.alphamapLayers != data.terrainLayers.Length)
                {
                    throw Invalid("The texture map of the terrain does not match its layers. set_terrain_layers with the same layers makes it right.");
                }

                if ((long)window.Columns * window.Rows * data.alphamapLayers > MaxCells)
                {
                    throw Invalid("The texture map of the area is too big for rules on layers. Plant the terrain in parts, with 'region'.");
                }

                var weights = data.GetAlphamaps(window.Column, window.Row, window.Columns, window.Rows);
                var chosen = layers.Distinct().ToArray();
                var share = new float[window.Rows, window.Columns];
                for (var row = 0; row < window.Rows; row++)
                {
                    for (var column = 0; column < window.Columns; column++)
                    {
                        float sum = 0;
                        foreach (var layer in chosen)
                        {
                            sum += weights[row, column, layer];
                        }

                        share[row, column] = Math.Min(sum, 1);
                    }
                }

                return new LayerShareMap(share, window, resolution, target.Position, target.Size);
            }

            private static bool SameTrees(TreeInstance[] a, TreeInstance[] b)
            {
                if (a.Length != b.Length)
                {
                    return false;
                }

                for (var i = 0; i < a.Length; i++)
                {
                    if (a[i].position != b[i].position || a[i].prototypeIndex != b[i].prototypeIndex || a[i].widthScale != b[i].widthScale || a[i].heightScale != b[i].heightScale
                        || a[i].rotation != b[i].rotation || (Color)a[i].color != (Color)b[i].color || (Color)a[i].lightmapColor != (Color)b[i].lightmapColor)
                    {
                        return false;
                    }
                }

                return true;
            }

            private static bool SameCounts(int[,] a, int[,]? b)
            {
                if (b == null || a.GetLength(0) != b.GetLength(0) || a.GetLength(1) != b.GetLength(1))
                {
                    return false;
                }

                for (var row = 0; row < a.GetLength(0); row++)
                {
                    for (var column = 0; column < a.GetLength(1); column++)
                    {
                        if (a[row, column] != b[row, column])
                        {
                            return false;
                        }
                    }
                }

                return true;
            }
        }
    }
}
