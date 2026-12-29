#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Playwarden.Sdk;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    public sealed class SpriteAtlasResult
    {
        public string Path { get; set; } = "";

        /// <summary>How many sprites the packables hold now.</summary>
        public int Sprites { get; set; }

        public string PackerMode { get; set; } = "";

        public bool Packed { get; set; }

        /// <summary>Why the atlas was not packed, or what was not stored.</summary>
        public string? Note { get; set; }
    }

    public static class SpriteAtlasTools
    {
        private const string Category = "Asset";
        private const string Extension = ".spriteatlasv2";

        private const string OldExtension = ".spriteatlas";
        private const int MaxListed = 3;

        // The number of SpriteAtlasV2 in SpritePackerMode, as set_settings takes it.
        private const string EnableHint = "set_settings with name \"Editor\" and values {\"m_SpritePackerMode\": 5} switches Sprite Atlas V2 on.";

        [BridgeTool(
            "create_sprite_atlas",
            "Creates a Sprite Atlas (.spriteatlasv2) from folders, pictures and sprites and packs it at once. A folder stands for all sprites in it, also those "
            + "added later; a picture for all of its sprites; one sprite is referred to as Assets/Art/Hero.png#Hero_0. Needs the sprite packer of the project in a V2 mode: "
            + "with a V1 mode the call is refused; while packing is disabled the atlas is created but not packed.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static SpriteAtlasResult CreateSpriteAtlas(
            ToolContext context,
            [ToolParam("The path of the new file, such as Assets/Art/Hero.spriteatlasv2; the folder must exist.")] string path,
            [ToolParam("What goes into the atlas: paths or guids of folders and pictures, and sprites such as Assets/Art/Hero.png#Hero_0.")] string[] packables,
            [ToolParam("Pixels between the sprites in the atlas: 2, 4 or 8. Default: that of Unity.")] int? padding = null,
            [ToolParam("True: sprites may be turned to save room; turn it off for sprites of a user interface. Default: that of Unity.")] bool? rotation = null,
            [ToolParam("True: pack by the outlines of the sprites instead of their rectangles. Default: that of Unity.")] bool? tightPacking = null)
        {
            var mode = EditorSettings.spritePackerMode;
            var disabled = mode == SpritePackerMode.Disabled;
            if (!disabled && mode != SpritePackerMode.SpriteAtlasV2 && mode != SpritePackerMode.SpriteAtlasV2Build)
            {
                throw Invalid(
                    $"The sprite packer of the project is in the mode {mode}, which does not use {Extension} files. Nothing was created.", HowToEnable());
            }

            if (padding is { } pixels && pixels != 2 && pixels != 4 && pixels != 8)
            {
                throw Invalid($"'padding' must be 2, 4 or 8, got {pixels}.");
            }

            if (packables == null || packables.Length == 0)
            {
                throw Invalid("'packables' is empty.", "Give folders, pictures or sprites.");
            }

            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"The file of a sprite atlas must have the extension '{Extension}', but the path is '{path}'. Nothing was created.");
            }

            var objects = new List<Object>();
            var sprites = new HashSet<Object>();
            foreach (var reference in packables)
            {
                var found = Packable(context, reference, sprites);
                if (!objects.Contains(found))
                {
                    objects.Add(found);
                }
            }

            context.Files.RegisterCreated(target);
            var asset = new SpriteAtlasAsset();
            try
            {
                asset.Add(objects.ToArray());
                SpriteAtlasAsset.Save(asset, target);
            }
            finally
            {
                if (!EditorUtility.IsPersistent(asset))
                {
                    Object.DestroyImmediate(asset);
                }
            }

            AssetDatabase.ImportAsset(target);
            var notes = new List<string>();
            var settingsGiven = padding != null || rotation != null || tightPacking != null;
            if (AssetImporter.GetAtPath(target) is SpriteAtlasImporter importer)
            {
                if (settingsGiven)
                {
                    var settings = importer.packingSettings;
                    settings.padding = padding ?? settings.padding;
                    settings.enableRotation = rotation ?? settings.enableRotation;
                    settings.enableTightPacking = tightPacking ?? settings.enableTightPacking;
                    importer.packingSettings = settings;
                    importer.SaveAndReimport();
                }
            }
            else if (!disabled)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not import '{target}' as a sprite atlas.", "The reason may be in the Unity console.");
            }
            else if (settingsGiven)
            {
                notes.Add("'padding', 'rotation' and 'tightPacking' were not stored: Unity does not import atlases while packing is disabled.");
            }

            var packed = false;
            if (disabled)
            {
                notes.Add($"Not packed: the sprite packer of the project is disabled. {HowToEnable()} To pack it then, delete this file and call create_sprite_atlas again.");
            }
            else
            {
                var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(target);
                if (atlas == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity made no sprite atlas of '{target}'.", "The reason may be in the Unity console.");
                }

                if (sprites.Count == 0)
                {
                    notes.Add("Not packed: there are no sprites in 'packables' yet.");
                }
                else
                {
                    SpriteAtlasUtility.PackAtlases(new[] { atlas }, EditorUserBuildSettings.activeBuildTarget, false);
                    packed = true;
                    if (atlas.spriteCount < sprites.Count)
                    {
                        notes.Add($"Unity reports only {atlas.spriteCount} of the {sprites.Count} sprites in the atlas; the reason may be in the Unity console.");
                    }
                }
            }

            ToolLog.Trace($"create_sprite_atlas '{target}': {objects.Count} packables ({ToolLog.Short(string.Join(", ", packables))}), "
                          + $"{sprites.Count} sprites, packer mode {mode}, packed {packed}.");
            return new SpriteAtlasResult
            {
                Path = target,
                Sprites = sprites.Count,
                PackerMode = mode.ToString(),
                Packed = packed,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null
            };
        }

        // Unity converts atlases of the old format when the user switches the mode in the Project Settings window, and not when the value is written.
        private static string HowToEnable()
        {
            var old = AssetDatabase.FindAssets("t:SpriteAtlas", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(OldExtension, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            return old.Count == 0
                ? EnableHint
                : $"The project has {old.Count} atlases of the old format ({string.Join(", ", old.Take(MaxListed))}{(old.Count > MaxListed ? ", ..." : "")}). "
                  + "Ask the user to choose Sprite Atlas V2 in Project Settings > Editor: Unity converts them there and replaces their files. set_settings does not convert them.";
        }

        // A folder, a picture that has sprites, or one sprite; 'sprites' gets what it stands for.
        private static Object Packable(ToolContext context, string reference, HashSet<Object> sprites)
        {
            var text = (reference ?? "").Trim();
            if (text.Length == 0)
            {
                throw Invalid("'packables' has an empty entry.", "Give folders, pictures or sprites.");
            }

            // A folder has no objects inside of it that ResolveObject could find.
            var named = text.IndexOf('#') >= 0 && !AssetDatabase.AssetPathExists(text);
            if (!named && (text.StartsWith("Assets", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages", StringComparison.OrdinalIgnoreCase)
                           || (text.Length == 32 && text.All(Uri.IsHexDigit))))
            {
                var folder = AssetQueryTools.ResolvePath(context, text);
                if (AssetDatabase.IsValidFolder(folder))
                {
                    foreach (var guid in AssetDatabase.FindAssets("t:Sprite", new[] { folder }))
                    {
                        sprites.UnionWith(SpritesAt(AssetDatabase.GUIDToAssetPath(guid)));
                    }

                    return AssetDatabase.LoadAssetAtPath<DefaultAsset>(folder);
                }
            }

            var found = ClipBuilder.ResolveObject(context, text, typeof(Object), out var path);
            var inProject = path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal);
            if (inProject && found is Sprite)
            {
                sprites.Add(found);
                return found;
            }

            if (inProject && found is Texture2D && AssetDatabase.IsMainAsset(found))
            {
                var own = SpritesAt(path).ToList();
                if (own.Count == 0)
                {
                    throw Invalid(
                        $"The picture '{path}' has no sprites: it is not imported as a Sprite. Nothing was created.",
                        "Cut it with slice_sprite_sheet, or set textureType to 8 with set_import_settings.");
                }

                sprites.UnionWith(own);
                return found;
            }

            throw Invalid($"'{text}' is not a folder, a picture or a sprite of the project: it is a {found.GetType().Name}. Nothing was created.");
        }

        private static IEnumerable<Object> SpritesAt(string path)
        {
            return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>();
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }
    }
}
