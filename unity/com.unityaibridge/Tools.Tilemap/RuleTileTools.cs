#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Rule = UnityEngine.RuleTile.TilingRule;

namespace UnityAiBridge.Tools.RuleTiles
{
    public sealed class RuleTileRule
    {
        /// <summary>outerCorner, edge, innerCorner or center.</summary>
        public string Role { get; set; } = "";

        public string Sprite { get; set; } = "";

        /// <summary>True when the rule also fits the three other sides, with the sprite turned.</summary>
        public bool Rotated { get; set; }
    }

    public sealed class RuleTileResult
    {
        /// <summary>The Rule Tile file.</summary>
        public string Path { get; set; } = "";

        /// <summary>The rules in the order Unity tries them: the first that fits a cell gives its sprite.</summary>
        public List<RuleTileRule> Rules { get; set; } = new List<RuleTileRule>();

        /// <summary>The sprite of cells that fit no rule.</summary>
        public string Default { get; set; } = "";

        /// <summary>Which cells get the default sprite.</summary>
        public string Note { get; set; } = "";
    }

    /// <summary>Rule Tiles of the package com.unity.2d.tilemap.extras; this assembly exists only where it is installed.</summary>
    public static class RuleTileTools
    {
        private const string Category = "Tilemap";
        private const int This = RuleTile.TilingRuleOutput.Neighbor.This;
        private const int NotThis = RuleTile.TilingRuleOutput.Neighbor.NotThis;
        private const int Any = 0;

        // In the order of the neighbours of a new rule: up left, up, up right, left, right, down left, down, down right.
        private static readonly int[] OuterCorner = { Any, NotThis, Any, NotThis, This, Any, This, Any };
        private static readonly int[] Edge = { Any, NotThis, Any, This, This, Any, This, Any };
        private static readonly int[] InnerCorner = { NotThis, This, Any, This, This, Any, This, Any };
        private static readonly int[] Center = { Any, This, Any, This, This, Any, This, Any };

        [BridgeTool(
            "create_rule_tile",
            "Creates a Rule Tile: a tile that picks its sprite by its neighbours, so that a painted area gets its edges and corners by itself. "
            + "Each sprite is drawn for one side, the top edge and the top left corners, and Unity turns it for the other three. "
            + "Cells that fit no rule, such as a lone tile or a row one tile thick, show 'fallback', or 'center' without it. "
            + "A neighbour is a cell with this same tile: other tiles count as empty. "
            + "Paint it with paint_tiles like any other tile. Needs the package com.unity.2d.tilemap.extras.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static RuleTileResult CreateRuleTile(
            ToolContext context,
            [ToolParam("Path of the new file, such as Assets/Tiles/Ground.asset; the folder must exist.")] string path,
            [ToolParam("Sprite of the cells with neighbours on all four sides: an asset path of a picture imported as a sprite, path#name, a guid or an id.")]
            string center,
            [ToolParam("Sprite of the top edge: nothing above, neighbours left, right and below. Default: edges show 'fallback'.")] string? edges = null,
            [ToolParam("Sprite of the top left outer corner: nothing above and to the left, neighbours right and below. Default: corners show 'fallback'.")]
            string? outerCorners = null,
            [ToolParam("Sprite of the top left inner corner: neighbours on all four sides, only the cell up and to the left is empty. Default: such cells show 'center'.")]
            string? innerCorners = null,
            [ToolParam("Sprite of the cells that fit no rule. Default: 'center'.")] string? fallback = null)
        {
            // Everything is checked before the file is made.
            var text = (path ?? "").Trim();
            if (!text.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{text}' must end with .asset.", "Such as Assets/Tiles/Ground.asset.");
            }

            var file = AssetPaths.ResolveNew(text);
            var middle = TilemapTools.FindSprite(context, center, out var centerSource);
            // In the order Unity tries the rules: the corners before the edges, the inner corners before the center.
            var outer = Find(context, outerCorners, "outerCorner", OuterCorner);
            var edge = Find(context, edges, "edge", Edge);
            var inner = Find(context, innerCorners, "innerCorner", InnerCorner);
            var otherwise = fallback != null ? TilemapTools.FindSprite(context, fallback, out _) : null;
            var roles = new[] { outer, edge, inner }.Where(r => r != null).Select(r => r!)
                .Append(new SpriteRole("center", middle, centerSource, Center, false)).ToList();

            var tile = ScriptableObject.CreateInstance<RuleTile>();
            tile.m_DefaultSprite = otherwise != null ? otherwise : middle;
            for (var i = 0; i < roles.Count; i++)
            {
                tile.m_TilingRules.Add(new Rule
                {
                    m_Id = i,
                    m_Sprites = new[] { roles[i].Sprite },
                    m_Neighbors = roles[i].Neighbors.ToList(),
                    m_RuleTransform = roles[i].Rotated ? RuleTile.TilingRuleOutput.Transform.Rotated : RuleTile.TilingRuleOutput.Transform.Fixed
                });
            }

            context.Files.RegisterCreated(file);
            AssetDatabase.CreateAsset(tile, file);
            if (!AssetDatabase.Contains(tile))
            {
                Object.DestroyImmediate(tile);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{file}'.", "The reason is in the Unity console.");
            }

            var shown = otherwise != null ? ClipBuilder.ReferenceTo(context, otherwise)! : centerSource;
            var missing = new List<string>();
            if (outer == null)
            {
                missing.Add("outer corners");
            }

            if (edge == null)
            {
                missing.Add("edges");
            }

            var note = $"Cells that fit no rule show {shown}: {(missing.Count > 0 ? string.Join(" and ", missing) + ", " : "")}lone tiles, rows and columns one tile thick, the ends of such rows.";
            if (inner == null)
            {
                note += " Inner corners show the center sprite.";
            }

            ToolLog.Trace($"create_rule_tile: '{ToolLog.Short(file)}', {roles.Count} rules, default {(otherwise != null ? "fallback" : "center")}, request {context.RequestId}");
            return new RuleTileResult
            {
                Path = file,
                Rules = roles.Select(r => new RuleTileRule { Role = r.Role, Sprite = r.Source, Rotated = r.Rotated }).ToList(),
                Default = shown,
                Note = note
            };
        }

        // A role of the sides, which Unity turns for the other three.
        private static SpriteRole? Find(ToolContext context, string? reference, string role, int[] neighbors)
        {
            if (reference == null)
            {
                return null;
            }

            var sprite = TilemapTools.FindSprite(context, reference, out var source);
            return new SpriteRole(role, sprite, source, neighbors, true);
        }

        private sealed class SpriteRole
        {
            public SpriteRole(string role, Sprite sprite, string source, int[] neighbors, bool rotated)
            {
                Role = role;
                Sprite = sprite;
                Source = source;
                Neighbors = neighbors;
                Rotated = rotated;
            }

            public string Role { get; }

            public Sprite Sprite { get; }

            public string Source { get; }

            public int[] Neighbors { get; }

            public bool Rotated { get; }
        }
    }
}
