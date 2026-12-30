#nullable enable

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    /// <summary>A rectangle of the world, seen along z.</summary>
    public sealed class WorldArea
    {
        [JsonRequired]
        [ToolParam("The corner with the lowest x and y in the world, {x, y}.")]
        public Vector2 Min { get; set; }

        [JsonRequired]
        [ToolParam("The corner with the highest x and y in the world, {x, y}.")]
        public Vector2 Max { get; set; }
    }

    /// <summary>The SortingGroup that takes the place of its renderers in the order.</summary>
    public sealed class DrawOrderGroup
    {
        public string Id { get; set; } = "";

        public string? Path { get; set; }

        /// <summary>The sorting layer of the group.</summary>
        public string Layer { get; set; } = "";

        public int Order { get; set; }
    }

    public sealed class DepthRange
    {
        public float Min { get; set; }

        public float Max { get; set; }
    }

    /// <summary>One tile of a tile map: its cell and the name of its tile asset.</summary>
    public sealed class DrawOrderTile
    {
        public int X { get; set; }

        public int Y { get; set; }

        /// <summary>The layer of cells.</summary>
        public int Z { get; set; }

        public string Name { get; set; } = "";
    }

    public sealed class DrawOrderItem
    {
        /// <summary>The object of the renderer.</summary>
        public string Id { get; set; } = "";

        public string? Path { get; set; }

        /// <summary>With an area, for a tile map that sorts each tile by itself: the tile that this item is.</summary>
        public DrawOrderTile? Tile { get; set; }

        /// <summary>The sorting layer of the renderer itself. Inside of a group it decides only among the renderers of the group.</summary>
        public string Layer { get; set; } = "";

        /// <summary>The order in the layer of the renderer itself.</summary>
        public int Order { get; set; }

        /// <summary>The group whose layer, order and place count against the renderers outside of it; null without one. Of nested groups, the outer one.</summary>
        public DrawOrderGroup? Group { get; set; }

        /// <summary>The render queue of the material, compared after layer and order; null for the usual 3000.</summary>
        public int? Queue { get; set; }

        /// <summary>Compared last: the farther one is drawn first. In a group it is the depth of the group.</summary>
        public float Depth { get; set; }

        /// <summary>
        /// For a tile map that sorts each tile by itself, when it is one item: about the depths of its tiles. Other renderers with such a depth are drawn
        /// between them.
        /// </summary>
        public DepthRange? TileDepths { get; set; }

        /// <summary>True when nothing decides between this one and the item before it: Unity may draw either on top.</summary>
        public bool? Tied { get; set; }
    }

    public sealed class DrawOrder
    {
        /// <summary>The transparency sort mode that is set: default, perspective, orthographic or customAxis.</summary>
        public string SortMode { get; set; } = "";

        /// <summary>The axis that depth is measured along; null when it is the distance from a perspective camera.</summary>
        public Vector3? SortAxis { get; set; }

        /// <summary>Where the mode and the axis are set: GraphicsSettings or the path of the Renderer2DData asset.</summary>
        public string Source { get; set; } = "";

        /// <summary>The camera that depth is measured from; null for customAxis, and when the scene has none: then depth is along z.</summary>
        public ObjectRef? Camera { get; set; }

        /// <summary>The sorting layers of the project, the lowest first.</summary>
        public List<string> Layers { get; set; } = new List<string>();

        /// <summary>From the lowest one, which is drawn first, to the one on top.</summary>
        public List<DrawOrderItem> Items { get; set; } = new List<DrawOrderItem>();

        public int Total { get; set; }

        public string? NextCursor { get; set; }
    }

    /// <summary>Which sprite, tile map or effect is drawn over which.</summary>
    public static class SortingTools
    {
        private const int TransparentQueue = 3000;

        // Up to it a material is opaque: the depth buffer decides, not the order.
        private const int LastOpaqueQueue = 2500;

        [BridgeTool(
            "get_draw_order",
            "Tells which sprite is drawn over which: the sprites, tile maps and other transparent renderers of the open scenes, from the lowest to the one on top, "
            + "with what decides it: sorting layer, order in the layer, render queue, then depth. Except with the 2D Renderer of URP, one with an opaque material "
            + "('queue' up to 2500) is below all others, whatever its layer. A SortingGroup stands in the order as one renderer, at the place of its object. "
            + "A tile map that sorts each tile by itself is one item with 'tileDepths'; with 'area' it gives an item for each tile there, so that a sprite can be compared with it. "
            + "The order is worked out from the rules of Unity. 'source' tells where the transparency sort mode and axis are set: for GraphicsSettings change "
            + "m_TransparencySortMode (3 is CustomAxis) and m_TransparencySortAxis with set_settings in the section Graphics, for the path of an asset change the same two "
            + "with set_asset_properties. Only renderers that are switched on; not the UI of a Canvas.",
            Category = "Rendering", Access = AccessLevel.ReadOnly)]
        public static DrawOrder GetDrawOrder(
            ToolContext context,
            [ToolParam("Ids or paths of objects: only their renderers and those of their children. Default: all of the open scenes.")] List<string>? targets = null,
            [ToolParam("Only renderers whose bounds touch this rectangle of the world, {min: {x, y}, max: {x, y}}, such as the place where two sprites overlap; "
                       + "of tile maps, only those with a tile there.")]
            WorldArea? area = null,
            [ToolParam("The most items to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            if (area != null && !(area.Max.x >= area.Min.x && area.Max.y >= area.Min.y))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'area' must have 'max' not below 'min' in x and y.");
            }

            var renderers = targets == null
                ? SceneAccess.AllRoots().SelectMany(r => r.GetComponentsInChildren<Renderer>()).Where(IsSorted)
                : OfTargets(context, targets);
            var pipeline = PipelineInfo.Current();
            var sort = TransparencySort.Of(pipeline);
            var scene = new SortedScene(sort, pipeline.Is2D);

            // Of a tile map the tiles are looked at: the picture of a tile can reach over the bounds of the map.
            var entries = renderers.Where(r => area == null || r is TilemapRenderer || Touches(r.bounds, area)).SelectMany(r => scene.Add(r, area)).ToList();
            entries.Sort(SortedScene.Compare);

            var layers = SortingLayer.layers.Select(l => l.name).ToList();
            var items = Paging.Slice(entries, page, out var next).Select((e, i) => Describe(context, e, sort)).ToList();
            for (var i = 0; i < items.Count; i++)
            {
                var place = page.Offset + i;
                items[i].Tied = place > 0 && SortedScene.IsTied(entries[place - 1], entries[place]) ? true : (bool?)null;
            }

            ToolLog.Trace(string.Format(
                CultureInfo.InvariantCulture,
                "get_draw_order: {0} items, sort mode {1} along {2} from {3}, camera '{4}', targets {5}, area {6}, request {7}",
                entries.Count, sort.Mode, sort.Axis?.ToString() ?? "distance", ToolLog.Short(sort.Source), sort.Camera != null ? ToolLog.Short(sort.Camera.name) : "none",
                targets != null ? targets.Count.ToString(CultureInfo.InvariantCulture) : "all", area != null ? $"{area.Min} to {area.Max}" : "all", context.RequestId));
            return new DrawOrder
            {
                SortMode = char.ToLowerInvariant(sort.Mode.ToString()[0]) + sort.Mode.ToString().Substring(1),
                SortAxis = sort.Axis,
                Source = sort.Source,
                Camera = sort.Camera != null ? new ObjectRef { Id = context.Objects.GetId(sort.Camera.gameObject), Name = sort.Camera.name } : null,
                Layers = layers,
                Items = items,
                Total = entries.Count,
                NextCursor = next
            };
        }

        /// <exception cref="ToolException">The list is empty, or an object draws nothing that is sorted.</exception>
        private static IEnumerable<Renderer> OfTargets(ToolContext context, List<string> targets)
        {
            if (targets.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'targets' is empty.", "Give at least one object, or leave it out for the open scenes.");
            }

            var found = new List<Renderer>();
            foreach (var target in targets)
            {
                var go = context.Objects.Resolve<GameObject>(target);
                SceneAccess.RequireSceneObject(go, target);
                var own = go.GetComponentsInChildren<Renderer>().Where(IsSorted).ToList();
                if (own.Count == 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{target}' has no renderer that is drawn in this order, also not in its children.",
                        "It needs an active object with an enabled SpriteRenderer that has a sprite, a TilemapRenderer or another renderer with a transparent material. "
                        + "Opaque objects cover each other by their distance, and the UI of a Canvas is drawn by itself.");
                }

                found.AddRange(own);
            }

            return found.Distinct();
        }

        // Unity takes this renderer into the order: it draws something, and it is made for 2D or has a transparent material.
        private static bool IsSorted(Renderer renderer)
        {
            return renderer.gameObject.activeInHierarchy && renderer.enabled && !renderer.forceRenderingOff
                && (renderer is SpriteRenderer sprite ? sprite.sprite != null
                    : renderer is TilemapRenderer
                      // By name: these are in modules of Unity that the package does not need.
                      || renderer.GetType().Name == "SpriteShapeRenderer"
                      || (renderer.GetType().Name != "SpriteMask" && renderer.sharedMaterials.Any(m => m != null && m.renderQueue > LastOpaqueQueue)));
        }

        private static bool Touches(Bounds bounds, WorldArea area)
        {
            return bounds.min.x <= area.Max.x && bounds.max.x >= area.Min.x && bounds.min.y <= area.Max.y && bounds.max.y >= area.Min.y;
        }

        // The tiles with a picture in the area, in the order in which the map draws those of equal depth.
        private static List<PlacedTile> TilesIn(Tilemap map, TilemapRenderer.SortOrder order, WorldArea area)
        {
            var found = new List<PlacedTile>();
            var toWorld = map.transform.localToWorldMatrix;
            var corners = new Dictionary<Sprite, Vector3[]>();
            foreach (var (cell, tile) in TileScan.Occupied(map))
            {
                var sprite = map.GetSprite(cell);
                if (sprite == null)
                {
                    continue;
                }

                if (!corners.TryGetValue(sprite, out var ofSprite))
                {
                    ofSprite = Corners(sprite.bounds);
                    corners.Add(sprite, ofSprite);
                }

                var matrix = toWorld * Matrix4x4.Translate(map.CellToLocalInterpolated(cell + map.tileAnchor)) * map.orientationMatrix * map.GetTransformMatrix(cell);
                if (Touches(GeometryUtility.CalculateBounds(ofSprite, matrix), area))
                {
                    found.Add(new PlacedTile(cell, tile.name, matrix.MultiplyPoint3x4(Vector3.zero)));
                }
            }

            var y = order == TilemapRenderer.SortOrder.TopLeft || order == TilemapRenderer.SortOrder.TopRight ? -1 : 1;
            var x = order == TilemapRenderer.SortOrder.TopRight || order == TilemapRenderer.SortOrder.BottomRight ? -1 : 1;
            return found.OrderBy(t => t.Cell.z).ThenBy(t => y * t.Cell.y).ThenBy(t => x * t.Cell.x).ToList();
        }

        private static Vector3[] Corners(Bounds bounds)
        {
            return Enumerable.Range(0, 8).Select(i => new Vector3(
                (i & 1) == 0 ? bounds.min.x : bounds.max.x, (i & 2) == 0 ? bounds.min.y : bounds.max.y, (i & 4) == 0 ? bounds.min.z : bounds.max.z)).ToArray();
        }

        private static DrawOrderItem Describe(ToolContext context, SortedRenderer entry, TransparencySort sort)
        {
            var renderer = entry.Renderer;
            var group = entry.Nodes[0].Group;
            return new DrawOrderItem
            {
                Id = context.Objects.GetId(renderer.gameObject),
                Path = ScenePaths.Of(renderer.transform),
                Tile = entry.Tile is { } tile ? new DrawOrderTile { X = tile.Cell.x, Y = tile.Cell.y, Z = tile.Cell.z, Name = tile.Name } : null,
                Layer = SortingLayer.IDToName(renderer.sortingLayerID),
                Order = renderer.sortingOrder,
                Group = group != null
                    ? new DrawOrderGroup
                    {
                        Id = context.Objects.GetId(group.gameObject),
                        Path = ScenePaths.Of(group.transform),
                        Layer = SortingLayer.IDToName(group.sortingLayerID),
                        Order = group.sortingOrder
                    }
                    : null,
                Queue = entry.Queue != TransparentQueue ? entry.Queue : (int?)null,
                Depth = entry.Depth,
                TileDepths = group == null && entry.Tile == null && renderer is TilemapRenderer map && SortsTiles(map) ? DepthsOf(renderer.bounds, sort) : null
            };
        }

        // Only Individual: a map in the SRPBatch mode is sorted as a whole, like one of chunks, in the Built-in pipeline and in URP.
        private static bool SortsTiles(TilemapRenderer renderer)
        {
            return renderer.mode == TilemapRenderer.Mode.Individual;
        }

        private static DepthRange DepthsOf(Bounds bounds, TransparencySort sort)
        {
            var depths = Corners(bounds).Select(sort.DepthOf).ToList();
            return new DepthRange { Min = depths.Min(), Max = depths.Max() };
        }

        /// <summary>How the project measures the depth of transparent objects.</summary>
        private sealed class TransparencySort
        {
            private readonly Vector3 _eye;

            private TransparencySort(TransparencySortMode mode, Vector3 customAxis, string source)
            {
                Mode = mode;
                Source = source;
                if (mode == TransparencySortMode.CustomAxis)
                {
                    Axis = customAxis;
                    return;
                }

                Camera = Camera.main != null ? Camera.main : Camera.allCameras.FirstOrDefault();
                var isPerspective = Camera != null && (mode == TransparencySortMode.Perspective || (mode == TransparencySortMode.Default && !Camera.orthographic));
                _eye = Camera != null ? Camera.transform.position : Vector3.zero;
                Axis = isPerspective ? (Vector3?)null : Camera != null ? Camera.transform.forward : Vector3.forward;
            }

            public TransparencySortMode Mode { get; }

            public Vector3? Axis { get; }

            public string Source { get; }

            public Camera? Camera { get; }

            /// <summary>The 2D Renderer of URP has a mode and an axis of its own and does not look at those of the Graphics settings.</summary>
            public static TransparencySort Of(PipelineInfo pipeline)
            {
                if (!pipeline.Is2D)
                {
                    return new TransparencySort(GraphicsSettings.transparencySortMode, GraphicsSettings.transparencySortAxis, "GraphicsSettings");
                }

                var data = pipeline.RendererData!;
                using var serialized = new SerializedObject(data);
                var mode = serialized.FindProperty("m_TransparencySortMode");
                var axis = serialized.FindProperty("m_TransparencySortAxis");
                if (mode == null || axis == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, "The 2D Renderer of this URP keeps its transparency sort in another form than expected, so the order cannot be worked out.");
                }

                var path = AssetDatabase.GetAssetPath(data);
                return new TransparencySort((TransparencySortMode)mode.intValue, axis.vector3Value, string.IsNullOrEmpty(path) ? data.GetType().Name : path);
            }

            public float DepthOf(Vector3 point)
            {
                return Axis is { } axis ? Vector3.Dot(point - _eye, axis) : Vector3.Distance(point, _eye);
            }
        }

        /// <summary>A group or a renderer among those that it is sorted with.</summary>
        private sealed class SortNode
        {
            public SortNode(SortingGroup? group, int layerId, int order, int index)
            {
                Group = group;
                Layer = SortingLayer.GetLayerValueFromID(layerId);
                Order = order;
                Index = index;
            }

            /// <summary>Null for a renderer.</summary>
            public SortingGroup? Group { get; }

            public int Layer { get; }

            public int Order { get; }

            /// <summary>The place in the Hierarchy, so that a tie always reads the same.</summary>
            public int Index { get; }
        }

        /// <summary>A tile of a map that sorts each tile by itself; Position is its place in the world.</summary>
        private sealed class PlacedTile
        {
            public PlacedTile(Vector3Int cell, string name, Vector3 position)
            {
                Cell = cell;
                Name = name;
                Position = position;
            }

            public Vector3Int Cell { get; }

            public string Name { get; }

            public Vector3 Position { get; }
        }

        private sealed class SortedRenderer
        {
            public SortedRenderer(Renderer renderer, PlacedTile? tile, SortNode[] nodes, int queue, bool isOpaque, float depth)
            {
                Renderer = renderer;
                Tile = tile;
                Nodes = nodes;
                Queue = queue;
                IsOpaque = isOpaque;
                Depth = depth;
            }

            public Renderer Renderer { get; }

            /// <summary>Null when the renderer is sorted as a whole.</summary>
            public PlacedTile? Tile { get; }

            /// <summary>The groups from the outer one, then the renderer.</summary>
            public SortNode[] Nodes { get; }

            public int Queue { get; }

            /// <summary>Drawn before all transparent ones, whatever its layer.</summary>
            public bool IsOpaque { get; }

            public float Depth { get; }
        }

        /// <summary>
        /// The rules of Unity: sorting layer, order in the layer, render queue, depth. For renderers in a SortingGroup the layer, the order and the depth
        /// are those of the group; among themselves they are sorted by their own layer and order, and their depth does not count.
        /// </summary>
        private sealed class SortedScene
        {
            private readonly TransparencySort _sort;
            private readonly bool _is2D;
            private readonly Dictionary<Transform, SortNode[]> _groups = new Dictionary<Transform, SortNode[]>();
            private int _count;

            public SortedScene(TransparencySort sort, bool is2D)
            {
                _sort = sort;
                _is2D = is2D;
            }

            /// <summary>One entry; with an area none for a tile map without a tile there, and one for each tile there of a map that sorts each tile by itself.</summary>
            public IEnumerable<SortedRenderer> Add(Renderer renderer, WorldArea? area)
            {
                var isGrouped = GroupsOf(renderer.transform).Length > 0;
                if (area != null && renderer is TilemapRenderer tiles && renderer.TryGetComponent<Tilemap>(out var map))
                {
                    var shown = TilesIn(map, tiles.sortOrder, area);
                    if (shown.Count == 0 || (!isGrouped && SortsTiles(tiles)))
                    {
                        var tileQueue = QueueOf(renderer);
                        return shown.Select(t => Entry(renderer, t, tileQueue)).ToList();
                    }
                }

                return new[] { Entry(renderer, null, QueueOf(renderer)) };
            }

            private static int QueueOf(Renderer renderer)
            {
                var materials = renderer.sharedMaterials.Where(m => m != null).ToList();
                var material = materials.FirstOrDefault(m => m.renderQueue > LastOpaqueQueue) ?? materials.FirstOrDefault();
                return material != null ? material.renderQueue : TransparentQueue;
            }

            private SortedRenderer Entry(Renderer renderer, PlacedTile? tile, int queue)
            {
                var nodes = GroupsOf(renderer.transform).Append(new SortNode(null, renderer.sortingLayerID, renderer.sortingOrder, _count++)).ToArray();
                var group = nodes[0].Group;
                var place = group != null ? group.transform.position
                    : tile != null ? tile.Position
                    : renderer is SpriteRenderer { spriteSortPoint: SpriteSortPoint.Pivot } ? renderer.transform.position
                    : renderer.bounds.center;

                // An effect can be set to count as farther than it is.
                var bias = group == null && renderer is ParticleSystemRenderer particles ? particles.sortingFudge : 0;

                // The 2D Renderer of URP draws layer after layer; the others draw everything opaque first.
                return new SortedRenderer(renderer, tile, nodes, queue, !_is2D && queue <= LastOpaqueQueue, _sort.DepthOf(place) + bias);
            }

            public static int Compare(SortedRenderer a, SortedRenderer b)
            {
                var decided = Decide(a, b, out var first, out var second);
                return decided != 0 ? decided : first.Index.CompareTo(second.Index);
            }

            public static bool IsTied(SortedRenderer a, SortedRenderer b)
            {
                // Tiles of one layer of a map follow the sort order of the map.
                var isOneLayer = a.Renderer == b.Renderer && a.Tile?.Cell.z == b.Tile?.Cell.z;
                return !isOneLayer && Decide(a, b, out _, out _) == 0;
            }

            // Zero when the rules say nothing; the two nodes are those that differ.
            private static int Decide(SortedRenderer a, SortedRenderer b, out SortNode first, out SortNode second)
            {
                (first, second) = (a.Nodes[0], b.Nodes[0]);
                var result = b.IsOpaque.CompareTo(a.IsOpaque);
                result = result != 0 ? result : ByLayer(first, second);
                result = result != 0 ? result : a.Queue.CompareTo(b.Queue);
                result = result != 0 ? result : b.Depth.CompareTo(a.Depth);
                for (var level = 1; result == 0 && first == second && level < a.Nodes.Length && level < b.Nodes.Length; level++)
                {
                    (first, second) = (a.Nodes[level], b.Nodes[level]);
                    result = ByLayer(first, second);
                }

                return result;
            }

            private static int ByLayer(SortNode a, SortNode b)
            {
                return a.Layer != b.Layer ? a.Layer.CompareTo(b.Layer) : a.Order.CompareTo(b.Order);
            }

            // The groups around an object, the outer one first.
            private SortNode[] GroupsOf(Transform? transform)
            {
                if (transform == null)
                {
                    return System.Array.Empty<SortNode>();
                }

                if (!_groups.TryGetValue(transform, out var groups))
                {
                    groups = GroupsOf(transform.parent);
                    if (transform.TryGetComponent<SortingGroup>(out var own) && own.enabled)
                    {
                        var node = new SortNode(own, own.sortingLayerID, own.sortingOrder, _count++);
                        groups = own.sortAtRoot ? new[] { node } : groups.Append(node).ToArray();
                    }

                    _groups[transform] = groups;
                }

                return groups;
            }
        }
    }
}
