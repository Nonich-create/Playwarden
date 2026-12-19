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
    /// <summary>One asset of the project in a list.</summary>
    public sealed class AssetEntry
    {
        public string Path { get; set; } = "";

        public string Guid { get; set; } = "";

        /// <summary>The class of the main object of the asset, such as Material; Folder for a folder.</summary>
        public string Type { get; set; } = "";

        /// <summary>The size of the file in bytes; null for a folder and for what has no file.</summary>
        public long? Size { get; set; }
    }

    public sealed class FindAssetsResult
    {
        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<AssetEntry> Assets { get; set; } = new List<AssetEntry>();
    }

    public sealed class SubAssetInfo
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public string Type { get; set; } = "";
    }

    public sealed class ImporterInfo
    {
        public string Type { get; set; } = "";

        /// <summary>The import settings in the form of the property tools: value, type, and what is left out.</summary>
        public JObject? Settings { get; set; }

        /// <summary>Set when the settings could not be read.</summary>
        public string? Problem { get; set; }
    }

    public sealed class AssetDetails
    {
        public string Path { get; set; } = "";

        public string Guid { get; set; } = "";

        /// <summary>The id of the main object, for the tools that take an object.</summary>
        public string? Id { get; set; }

        public string Type { get; set; } = "";

        public long? Size { get; set; }

        public bool IsFolder { get; set; }

        public List<string> Labels { get; set; } = new List<string>();

        /// <summary>The other objects of the asset file, such as the sprites of a texture; at most 50.</summary>
        public List<SubAssetInfo> SubAssets { get; set; } = new List<SubAssetInfo>();

        public int SubAssetTotal { get; set; }

        /// <summary>The serialized properties of the main object, in the form of get_component_properties; null for a folder.</summary>
        public JObject? Properties { get; set; }

        /// <summary>Set when the properties could not be read.</summary>
        public string? PropertiesProblem { get; set; }

        public ImporterInfo? Importer { get; set; }
    }

    public sealed class AssetDependenciesResult
    {
        public string Asset { get; set; } = "";

        public bool Recursive { get; set; }

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<AssetEntry> Dependencies { get; set; } = new List<AssetEntry>();
    }

    public sealed class ReferenceEntry
    {
        /// <summary>An asset path, a file of ProjectSettings, or the name of an open scene that has never been saved.</summary>
        public string Path { get; set; } = "";

        /// <summary>asset, projectSettings, buildSettings, unsavedScene, or unsavedAsset for a reference that is not in the file of the asset yet.</summary>
        public string Kind { get; set; } = "";

        /// <summary>The class of the asset; empty for what is not an asset.</summary>
        public string Type { get; set; } = "";
    }

    public sealed class IndexSummary
    {
        public int Assets { get; set; }

        /// <summary>True when this call read all dependencies; false when the result of an earlier call was used.</summary>
        public bool BuiltNow { get; set; }

        public long BuildMs { get; set; }
    }

    public sealed class AssetReferencesResult
    {
        public string Asset { get; set; } = "";

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<ReferenceEntry> References { get; set; } = new List<ReferenceEntry>();

        public IndexSummary Index { get; set; } = new IndexSummary();

        public string Warning { get; set; } = "";
    }

    public sealed class UnusedAssetsResult
    {
        public string Folder { get; set; } = "";

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<AssetEntry> Assets { get; set; } = new List<AssetEntry>();

        public string Warning { get; set; } = "";
    }

    /// <summary>Looking at the assets of the project: what there is, what is in it, who uses it.</summary>
    public static class AssetQueryTools
    {
        private const string Category = "Asset";
        private const int MaxSubAssets = 50;

        private const string ApproximateWarning =
            "The answer is approximate: an asset that code loads by name (Resources.Load, Addressables, AssetDatabase.LoadAssetAtPath) "
            + "or that only editor code uses is not seen. Of the packages only those in the Packages folder of the project and local ones (file:) are searched for references.";

        [BridgeTool(
            "find_assets",
            "Finds assets of the project with the search syntax of the Project window: words of the name, 't:Material', 'l:Label', 'ref:...' and so on. "
            + "Gives path, guid, type and size. Folders are found too.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static FindAssetsResult FindAssets(
            ToolContext context,
            [ToolParam("The filter of AssetDatabase.FindAssets, such as 'Player t:Prefab'. Empty: everything in the folder.")]
            string? query = null,
            [ToolParam("A class name such as Material, Texture2D, Sprite, Prefab, SceneAsset or ScriptableObject; the same as 't:' in the query.")]
            string? type = null,
            [ToolParam("The folder to search, such as Assets/Prefabs, with the folders below it. Default: Assets. Use Packages for the packages.")]
            string? folder = null,
            [ToolParam("The most assets to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var scope = NormalizeFolder(folder);
            var filter = (query ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(type))
            {
                if (type!.Any(char.IsWhiteSpace))
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{type}' is not a class name.", "Give one name, such as Material.");
                }

                filter = (filter + " t:" + type.Trim()).Trim();
            }

            // A file with several objects, such as a sprite sheet, is found once.
            var paths = AssetDatabase.FindAssets(filter, new[] { scope })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.Length > 0)
                .Distinct()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            var part = Paging.Slice(paths, page, out var next);
            return new FindAssetsResult { Total = paths.Count, NextCursor = next, Assets = part.Select(Describe).ToList() };
        }

        [BridgeTool(
            "get_asset",
            "Describes one asset: type, size, labels, the objects inside the file (such as the sprites of a texture), "
            + "the serialized properties of the asset and its import settings. Properties are in the form of get_component_properties, "
            + "and set_asset_properties takes them back.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static AssetDetails GetAsset(
            ToolContext context,
            [ToolParam("Asset path such as Assets/Materials/Wood.mat, the guid of the asset, or an id of an object of the asset.")] string asset,
            [ToolParam("How many levels of nested objects to show below the first one, in the properties and the import settings.")] int depth = 1)
        {
            var path = ResolvePath(context, asset);
            var isFolder = AssetDatabase.IsValidFolder(path);
            var details = new AssetDetails
            {
                Path = path,
                Guid = AssetDatabase.AssetPathToGUID(path),
                Type = TypeOf(path),
                Size = isFolder ? null : SizeOf(path),
                IsFolder = isFolder
            };
            if (isFolder)
            {
                return details;
            }

            var main = AssetDatabase.LoadMainAssetAtPath(path);
            if (main != null)
            {
                details.Id = context.Objects.GetId(main);
                details.Labels = AssetDatabase.GetLabels(main).ToList();
                try
                {
                    details.Properties = context.Properties.Read(main, "", depth);
                }
                catch (ToolException e)
                {
                    details.PropertiesProblem = e.Message;
                }
            }

            var subAssets = AssetDatabase.LoadAllAssetRepresentationsAtPath(path).Where(o => o != null).ToList();
            details.SubAssetTotal = subAssets.Count;
            details.SubAssets = subAssets.Take(MaxSubAssets)
                .Select(o => new SubAssetInfo { Id = context.Objects.GetId(o), Name = o.name, Type = o.GetType().Name }).ToList();

            var importer = AssetImporter.GetAtPath(path);
            if (importer != null)
            {
                details.Importer = new ImporterInfo { Type = importer.GetType().Name };
                try
                {
                    details.Importer.Settings = context.Properties.Read(importer, "", depth);
                }
                catch (ToolException e)
                {
                    details.Importer.Problem = e.Message;
                }
            }

            return details;
        }

        [BridgeTool(
            "get_asset_dependencies",
            "Lists the assets that an asset needs: the materials and textures of a prefab, the prefabs of a scene. Without 'recursive' only the direct ones.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static AssetDependenciesResult GetAssetDependencies(
            ToolContext context,
            [ToolParam("Asset path, guid or id of an object of the asset.")] string asset,
            [ToolParam("True: also what the dependencies need, and so on.")] bool recursive = false,
            [ToolParam("The most assets to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var path = ResolvePath(context, asset);
            var paths = AssetDatabase.GetDependencies(path, recursive).Where(p => p != path).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var part = Paging.Slice(paths, page, out var next);
            return new AssetDependenciesResult
            {
                Asset = path,
                Recursive = recursive,
                Total = paths.Count,
                NextCursor = next,
                Dependencies = part.Select(Describe).ToList()
            };
        }

        [BridgeTool(
            "get_asset_references",
            "Lists the places that use an asset: the assets in Assets and in embedded and local packages that refer to it, the list of scenes of the build, "
            + "the files of ProjectSettings. Open scenes, assets and prefabs with unsaved changes are looked at too; of these also the uses through other assets are given. "
            + "For a folder: the places outside it that use anything in it. "
            + "The first call in a project reads the dependencies of all assets and can take long; later calls are fast until assets change.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static AssetReferencesResult GetAssetReferences(
            ToolContext context,
            [ToolParam("Asset path, guid or id of an object of the asset.")] string asset,
            [ToolParam("The most places to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var path = ResolvePath(context, asset);
            var stats = ReferenceIndex.Ensure(context.ReportProgress, context.CancellationToken);
            var found = ReferenceIndex.ReferencesTo(PathsOf(path));
            var part = Paging.Slice(found, page, out var next);
            return new AssetReferencesResult
            {
                Asset = path,
                Total = found.Count,
                NextCursor = next,
                References = part.Select(Describe).ToList(),
                Index = new IndexSummary { Assets = stats.Assets, BuiltNow = stats.BuiltNow, BuildMs = stats.BuildMs },
                Warning = ApproximateWarning
            };
        }

        [BridgeTool(
            "find_unused_assets",
            "Lists the assets of a folder in Assets that no scene of the build uses, directly or through other assets, and that are not in Resources, "
            + "StreamingAssets or used by ProjectSettings or by the Resources of embedded and local packages. Scripts are not listed. "
            + "The answer is approximate; read the warning in it before deleting anything.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static UnusedAssetsResult FindUnusedAssets(
            ToolContext context,
            [ToolParam("The folder to look in, such as Assets/Art. Default: Assets.")] string? folder = null,
            [ToolParam("The most assets to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var scope = NormalizeFolder(folder);
            if (!scope.StartsWith("Assets", StringComparison.Ordinal))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{scope}' is not in Assets.", "Only the assets of the project are checked.");
            }

            context.ReportProgress(0f, "Following the dependencies of the scenes of the build.");
            var reachable = ReferenceIndex.ReachableFromBuild();
            context.CancellationToken.ThrowIfCancellationRequested();
            var prefix = scope + "/";
            var unused = AssetDatabase.GetAllAssetPaths()
                .Where(p => (p.StartsWith(prefix, StringComparison.Ordinal) || p == scope)
                            && !ReferenceIndex.IsScriptLike(p)
                            && !reachable.Contains(p)
                            && !AssetDatabase.IsValidFolder(p))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            var part = Paging.Slice(unused, page, out var next);
            return new UnusedAssetsResult
            {
                Folder = scope,
                Total = unused.Count,
                NextCursor = next,
                Assets = part.Select(Describe).ToList(),
                Warning = ApproximateWarning
                          + " A scene that is not in the build is listed as unused, and so is what only it uses. Changes that are not saved are not seen."
            };
        }

        /// <summary>The path of the asset that a reference means. Shared by the tools of assets.</summary>
        /// <exception cref="ToolException">There is no such asset, or the reference is an object of a scene.</exception>
        internal static string ResolvePath(ToolContext context, string reference)
        {
            var text = (reference ?? "").Trim();
            if (text.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The asset is empty.", "Give an asset path such as Assets/Materials/Wood.mat.");
            }

            string path;
            if (text.Length == 32 && text.All(Uri.IsHexDigit))
            {
                // Unity remembers the guids of deleted assets too.
                path = AssetDatabase.GUIDToAssetPath(text.ToLowerInvariant());
                if (path.Length == 0 || !AssetDatabase.AssetPathExists(path))
                {
                    throw new ToolException(ToolErrorCodes.ObjectNotFound, $"There is no asset with guid '{text}'.");
                }

                return path;
            }

            var isPath = text.StartsWith("Assets", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages", StringComparison.OrdinalIgnoreCase);
            // With "#/" it is the id of an object inside of a prefab, unless a folder has '#' in its name.
            if (isPath && (text.IndexOf("#/", StringComparison.Ordinal) < 0 || AssetDatabase.AssetPathExists(text)))
            {
                path = text.Replace('\\', '/').TrimEnd('/');
                var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (guid.Length == 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.ObjectNotFound,
                        $"There is no asset at '{path}'.",
                        "Asset paths start with Assets/ or Packages/ and include the file extension. Find it with find_assets.");
                }

                // The same case as in the project: references are looked up by the exact path.
                return AssetDatabase.GUIDToAssetPath(guid);
            }

            var found = context.Objects.Resolve<Object>(text);
            path = EditorUtility.IsPersistent(found) ? AssetDatabase.GetAssetPath(found) : "";
            return path.Length > 0
                ? path
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{text}' is an object of a scene, not an asset.", "Give the path of an asset file, or an id of an object that is in one.");
        }

        /// <summary>An asset, or everything in a folder with the folder itself.</summary>
        internal static List<string> PathsOf(string path)
        {
            var paths = new List<string> { path };
            if (AssetDatabase.IsValidFolder(path))
            {
                paths.AddRange(AssetDatabase.FindAssets("", new[] { path }).Select(AssetDatabase.GUIDToAssetPath).Where(p => p.Length > 0));
            }

            return paths;
        }

        internal static AssetEntry Describe(string path)
        {
            var isFolder = AssetDatabase.IsValidFolder(path);
            return new AssetEntry
            {
                Path = path,
                Guid = AssetDatabase.AssetPathToGUID(path),
                Type = TypeOf(path),
                Size = isFolder ? null : SizeOf(path)
            };
        }

        internal static ReferenceEntry Describe(Referrer referrer)
        {
            return new ReferenceEntry
            {
                Path = referrer.Path,
                Kind = referrer.Kind,
                Type = AssetDatabase.AssetPathToGUID(referrer.Path).Length > 0 ? TypeOf(referrer.Path) : ""
            };
        }

        private static string TypeOf(string path)
        {
            if (AssetDatabase.IsValidFolder(path))
            {
                return "Folder";
            }

            return AssetDatabase.GetMainAssetTypeAtPath(path)?.Name ?? "";
        }

        private static long? SizeOf(string path)
        {
            var full = AssetPaths.FullPath(path);
            return File.Exists(full) ? new FileInfo(full).Length : (long?)null;
        }

        private static string NormalizeFolder(string? folder)
        {
            var text = string.IsNullOrWhiteSpace(folder) ? "Assets" : folder!.Trim().Replace('\\', '/').TrimEnd('/');
            // The two roots are folders for Unity, but IsValidFolder does not say so.
            return text == "Assets" || text == "Packages" || AssetDatabase.IsValidFolder(text)
                ? text
                : throw new ToolException(
                    ToolErrorCodes.ObjectNotFound, $"There is no folder '{text}'.", "A folder path starts with Assets or Packages, such as Assets/Prefabs.");
        }
    }
}
