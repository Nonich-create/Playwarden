#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>An asset that was created, copied, moved or imported.</summary>
    public sealed class AssetChangeResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>Where it came from: the old path, the original, or the imported file.</summary>
        public string? Source { get; set; }

        /// <summary>The folders that were created, the outermost first.</summary>
        public List<string>? Created { get; set; }

        /// <summary>What the importer has reported without failing.</summary>
        public List<string>? Warnings { get; set; }

        public string? Note { get; set; }
    }

    public sealed class AssetPropertyChanges
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>The class of the object that was changed: that of the asset, of an object in it, or of its importer.</summary>
        public string Object { get; set; } = "";

        /// <summary>By the paths that were given.</summary>
        public Dictionary<string, PropertyChange> Changes { get; set; } = new Dictionary<string, PropertyChange>();

        /// <summary>What the importer has reported without failing, and errors that it had reported before the change too.</summary>
        public List<string>? Warnings { get; set; }

        public string? Note { get; set; }
    }

    public sealed class DeleteAssetsResult
    {
        public List<AssetEntry> Deleted { get; set; } = new List<AssetEntry>();

        /// <summary>The places that still use what was deleted, at most 50; only with 'force'.</summary>
        public List<ReferenceEntry>? BrokenReferences { get; set; }

        public int? BrokenReferenceTotal { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>
    /// Changing of asset files through the editor, so that guids and references stay. Unity's Undo does not cover files:
    /// every tool first checks everything, then keeps copies with <see cref="IFileJournal"/>, and only then changes.
    /// </summary>
    public static class AssetEditTools
    {
        private const string Category = "Asset";
        private const int MaxListed = 10;
        private const int MaxBrokenReferences = 50;

        private const string AssetText = "Asset path such as Assets/Materials/Wood.mat, the guid of the asset, or an id of an object of the asset.";

        private const string DestinationText =
            "The new path with the file name and extension; the folder must exist. With a '/' at the end: the folder to put it into under its present name.";

        internal const string ScriptNote = "Unity has not compiled this yet. Call recompile to compile it and to see the errors.";

        private const string ScriptLevelText = " Scripts, libraries and assembly definitions need the ScriptWrite access level.";

        [BridgeTool(
            "create_folder",
            "Creates a folder for assets, with the folders above it that do not exist.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static AssetChangeResult CreateFolder(
            ToolContext context,
            [ToolParam("The folder to create, such as Assets/Art/Trees.")] string path)
        {
            var normalized = AssetPaths.Normalize(path);
            AssetPaths.RequireFree(normalized);
            var missing = new Stack<string>();
            var existing = normalized;
            while (!AssetDatabase.IsValidFolder(existing))
            {
                missing.Push(existing);
                existing = existing.LastIndexOf('/') is var slash && slash > 0
                    ? existing.Substring(0, slash)
                    : throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{normalized}' would be a new package.", "Create the folder in Assets, or in a package of the project.");
            }

            AssetPaths.RequireInProject(existing, normalized);

            var created = new List<string>();
            while (missing.Count > 0)
            {
                var folder = missing.Pop();
                context.Files.RegisterCreated(folder);
                var name = folder.Substring(folder.LastIndexOf('/') + 1);
                var made = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(existing, name));
                if (!string.Equals(made, existing + "/" + name, StringComparison.OrdinalIgnoreCase))
                {
                    if (made.Length > 0)
                    {
                        context.Files.RegisterCreated(made);
                    }

                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create the folder '{folder}'.", "The reason is in the Unity console.");
                }

                created.Add(made);
                existing = made;
            }

            return new AssetChangeResult { Asset = AssetQueryTools.Describe(existing), Created = created };
        }

        [BridgeTool(
            "import_asset",
            "Copies a file from the disk into Assets and imports it: a picture, a model, a sound, a font, a script. "
            + "When the importer reports an error, the call fails and the copy is removed." + ScriptLevelText,
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static AssetChangeResult ImportAsset(
            ToolContext context,
            [ToolParam("Full path of one file outside of the project, such as C:/Downloads/wood.png.")] string sourcePath,
            [ToolParam(DestinationText)] string destination)
        {
            var source = ResolveSource(sourcePath);
            var path = AssetPaths.ResolveNew(destination, Path.GetFileName(source));
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is not in Assets.", "Files are imported only into Assets.");
            }

            AssetPaths.DemandAccess(context, path);
            context.Files.RegisterCreated(path);
            var full = AssetPaths.FullPath(path);
            try
            {
                File.Copy(source, full);
                // Otherwise neither Unity nor an undo could change it.
                File.SetAttributes(full, File.GetAttributes(full) & ~FileAttributes.ReadOnly);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{sourcePath}' could not be copied to '{path}': {e.Message}");
            }

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return new AssetChangeResult
            {
                Warnings = CheckImport(path, new HashSet<string>(), false),
                Asset = AssetQueryTools.Describe(path),
                Source = source,
                Note = NoteFor(path)
            };
        }

        [BridgeTool(
            "create_asset",
            "Creates an asset file: an object of a ScriptableObject class of the project (.asset), a Material (.mat) or a PhysicsMaterial (.physicMaterial).",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static AssetPropertyChanges CreateAsset(
            ToolContext context,
            [ToolParam("Material, PhysicsMaterial, or the short or full name of a ScriptableObject class.")] string type,
            [ToolParam("The path of the new file; the folder must exist.")] string path,
            [ToolParam("Serialized properties to set, by path, such as {\"health\": 10}; the values are as in set_component_property.")]
            Dictionary<string, JToken?>? values = null)
        {
            var assetType = TypeToCreate(context, type, out var extension);
            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The file of a {assetType.Name} must have the extension '{extension}', but the path is '{path}'.");
            }

            var asset = Instantiate(assetType);
            context.Files.RegisterCreated(target);
            AssetDatabase.CreateAsset(asset, target);
            if (!AssetDatabase.Contains(asset))
            {
                Object.DestroyImmediate(asset);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{target}'.", "The reason is in the Unity console.");
            }

            // After the creation: only now the object counts as an asset, which must not refer to objects of a scene.
            var changes = values == null || values.Count == 0
                ? new Dictionary<string, PropertyChange>()
                : WriteProperties(context, asset, values);
            Save(asset, target);
            return new AssetPropertyChanges { Asset = AssetQueryTools.Describe(target), Object = assetType.FullName ?? assetType.Name, Changes = changes };
        }

        [BridgeTool(
            "copy_asset",
            "Copies an asset or a folder with everything in it. The copies get new guids: what refers to the original does not refer to the copy, "
            + "and files copied together still refer to the originals of each other." + ScriptLevelText,
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static AssetChangeResult CopyAsset(
            ToolContext context,
            [ToolParam(AssetText)] string asset,
            [ToolParam(DestinationText)] string destination)
        {
            var path = AssetQueryTools.ResolvePath(context, asset);
            var isFolder = AssetDatabase.IsValidFolder(path);
            var target = ResolveTarget(path, destination, isFolder);
            AssetPaths.DemandAccess(context, path, target);
            PrefabMode.RequireSaved(new[] { path }, "the copy would not have them");
            OpenUiDocuments.RequireSaved(new[] { path }, "the copy would not have them");
            var unsaved = OpenScenes(path).Where(s => s.isDirty).Select(s => s.path).ToList();
            if (unsaved.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty, $"These scenes have unsaved changes, which the copy would not have: {string.Join(", ", unsaved)}.", "Call save_scene first.");
            }

            if (!path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                SavePending(path);
            }

            context.Files.RegisterCopy(AssetPaths.FullPath(path), target);
            if (!AssetDatabase.CopyAsset(path, target))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not copy '{path}' to '{target}'.", "The reason is in the Unity console.");
            }

            return new AssetChangeResult { Asset = AssetQueryTools.Describe(target), Source = path, Note = NoteFor(target) };
        }

        [BridgeTool(
            "move_asset",
            "Moves or renames an asset or a folder. The guid stays, so nothing that refers to it breaks; "
            + "code that loads it by its path or name does." + ScriptLevelText,
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static AssetChangeResult MoveAsset(
            ToolContext context,
            [ToolParam(AssetText)] string asset,
            [ToolParam(DestinationText)] string destination)
        {
            var path = AssetPaths.ResolveEditable(context, asset);
            var target = ResolveTarget(path, destination, AssetDatabase.IsValidFolder(path));
            AssetPaths.DemandAccess(context, path, target);
            AssetPaths.RequireWritable(path);
            PrefabMode.RequireSaved(new[] { path }, "an undo of the move would lose them");
            OpenUiDocuments.RequireSaved(new[] { path }, "Unity would ask the user which version to keep");
            var refusal = AssetDatabase.ValidateMoveAsset(path, target);
            if (!string.IsNullOrEmpty(refusal))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"Unity refuses to move '{path}' to '{target}': {refusal} Nothing was changed.");
            }

            SavePending(path);
            context.Files.Backup(path);
            context.Files.RegisterCopy(path, target);
            var failure = AssetDatabase.MoveAsset(path, target);
            if (!string.IsNullOrEmpty(failure))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not move '{path}' to '{target}': {failure}");
            }

            return new AssetChangeResult { Asset = AssetQueryTools.Describe(target), Source = path, Note = NoteFor(target) };
        }

        [BridgeTool(
            "delete_assets",
            "Deletes assets and folders. First looks for the places that use any of them, as get_asset_references does, and refuses when there are some, "
            + "unless 'force' is set. undo_operation brings the files back with their guids. The check is approximate: it does not see assets that code loads by name, "
            + "and of the packages it searches only the embedded and the local ones."
            + ScriptLevelText,
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false, Destructive = true)]
        public static DeleteAssetsResult DeleteAssets(
            ToolContext context,
            [ToolParam("The assets: paths, guids or ids of objects of them. A folder is deleted with everything in it.")] string[] assets,
            [ToolParam("True: delete them although something uses them; those references break.")] bool force = false)
        {
            if (assets.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'assets' is empty.", "Give at least one asset.");
            }

            var given = assets.Select(a => AssetPaths.ResolveEditable(context, a)).Distinct().ToList();
            // What is in another given folder goes with it.
            var paths = given.Where(p => !given.Any(f => p.StartsWith(f + "/", StringComparison.Ordinal))).ToList();
            AssetPaths.DemandAccess(context, paths.ToArray());
            paths.ForEach(AssetPaths.RequireWritable);
            PrefabMode.RequireSaved(paths, "they would be lost with the file");
            OpenUiDocuments.RequireClosed(paths);
            var open = paths.SelectMany(OpenScenes).Select(s => s.path).ToList();
            if (open.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.AssetInUse, $"These scenes are open in the editor: {string.Join(", ", open)}. Nothing was deleted.", "Close them with close_scene or open another scene first.");
            }

            ReferenceIndex.Ensure(context.ReportProgress, context.CancellationToken);
            var references = ReferenceIndex.ReferencesTo(paths.SelectMany(AssetQueryTools.PathsOf).ToList());
            if (references.Count > 0 && !force)
            {
                throw new ToolException(
                    ToolErrorCodes.AssetInUse,
                    $"{references.Count} places use {(paths.Count == 1 ? $"'{paths[0]}'" : "these assets")}: "
                    + $"{string.Join(", ", references.Take(MaxListed).Select(Label))}{(references.Count > MaxListed ? ", ..." : "")}. Nothing was deleted.",
                    "get_asset_references lists all of them. Change them first, or repeat with force: true to break these references.");
            }

            context.CancellationToken.ThrowIfCancellationRequested();
            var deleted = paths.Select(AssetQueryTools.Describe).ToList();
            var hasScripts = paths.Any(AssetPaths.HasScripts);
            // All of them before the first copy: one whose changes cannot be saved stops the whole call.
            SavePending(paths.ToArray());
            paths.ForEach(context.Files.Backup);

            var failed = new List<string>();
            if (!AssetDatabase.DeleteAssets(paths.ToArray(), failed) || failed.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"Unity could not delete {string.Join(", ", failed.Take(MaxListed))}.", "The reason is in the Unity console.");
            }

            return new DeleteAssetsResult
            {
                Deleted = deleted,
                BrokenReferences = references.Count == 0 ? null : references.Take(MaxBrokenReferences).Select(AssetQueryTools.Describe).ToList(),
                BrokenReferenceTotal = references.Count == 0 ? (int?)null : references.Count,
                Note = hasScripts ? ScriptNote : null
            };
        }

        [BridgeTool(
            "set_asset_properties",
            "Writes serialized properties of an asset and saves it: a ScriptableObject, a Material and other assets that Unity keeps in its own format. "
            + "get_asset shows the paths. If a path or a value is wrong, nothing is changed. Gives the values before and after. "
            + "For pictures, models and sounds use set_import_settings.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static AssetPropertyChanges SetAssetProperties(
            ToolContext context,
            [ToolParam("Asset path or guid; or an id of an object in the asset file, to change that object.")] string asset,
            [ToolParam("The new values by path, such as {\"health\": 10, \"items[0].name\": \"Sword\"}; the values are as in set_component_property.")]
            Dictionary<string, JToken?> values)
        {
            var path = AssetPaths.ResolveEditable(context, asset);
            AssetPaths.DemandAccess(context, path);
            var target = ObjectToChange(context, asset, path);
            AssetPaths.RequireWritable(path);
            PropertyWrites.Read(context, target, values, "values");

            SavePending(path);
            context.Files.Backup(path);
            var changes = WriteProperties(context, target, values);
            Save(target, path);
            return new AssetPropertyChanges
            {
                Asset = AssetQueryTools.Describe(path), Object = target.GetType().FullName ?? target.GetType().Name, Changes = changes
            };
        }

        [BridgeTool(
            "set_import_settings",
            "Writes import settings of an asset and imports it again, once for all values. get_asset shows the settings with their paths in 'importer', "
            + "such as m_IsReadable of a texture. If a path or a value is wrong, or the importer reports a new error, the settings stay as they were." + ScriptLevelText,
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static AssetPropertyChanges SetImportSettings(
            ToolContext context,
            [ToolParam(AssetText)] string asset,
            [ToolParam("The new values by path, such as {\"m_IsReadable\": 1}; the values are as in set_component_property.")]
            Dictionary<string, JToken?> values)
        {
            var path = AssetPaths.ResolveEditable(context, asset);
            AssetPaths.DemandAccess(context, path);
            AssetPaths.RequireWritable(path);
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' has no import settings.");
            }

            OpenUiDocuments.RequireSaved(new[] { path }, "the import makes Unity ask the user which version to keep");

            var before = PropertyWrites.Read(context, importer, values, "values");
            var known = new HashSet<string>(Messages(path, ImportLogFlags.Error));
            var wasBroken = IsBroken(path);

            SavePending(path);
            context.Files.Backup(path);
            PropertyWrites.Write(context, importer, values);
            importer.SaveAndReimport();
            var warnings = CheckImport(path, known, wasBroken);
            importer = AssetImporter.GetAtPath(path);
            return new AssetPropertyChanges
            {
                Asset = AssetQueryTools.Describe(path),
                Object = importer.GetType().FullName ?? importer.GetType().Name,
                Changes = PropertyWrites.Compare(context, importer, before),
                Warnings = warnings,
                Note = NoteFor(path)
            };
        }

        // ----- checks -----

        private static string ResolveSource(string sourcePath)
        {
            var text = (sourcePath ?? "").Trim();
            string full;
            try
            {
                full = Path.IsPathRooted(text)
                    ? Path.GetFullPath(text)
                    : throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{sourcePath}' is not a full path.", "Give the path from the root of the disk.");
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{sourcePath}' is not a path: {e.Message}");
            }

            if (!File.Exists(full))
            {
                throw new ToolException(
                    Directory.Exists(full) ? ToolErrorCodes.InvalidArguments : ToolErrorCodes.ObjectNotFound,
                    Directory.Exists(full) ? $"'{sourcePath}' is a folder." : $"There is no file '{sourcePath}'.",
                    "Give the full path of one file.");
            }

            var assets = Path.GetFullPath(Application.dataPath) + Path.DirectorySeparatorChar;
            return full.StartsWith(assets, StringComparison.OrdinalIgnoreCase)
                ? throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{sourcePath}' is already in Assets.", "Use copy_asset or move_asset.")
                : full;
        }

        // Where a copy or a move may go.
        private static string ResolveTarget(string path, string destination, bool isFolder)
        {
            var name = path.Substring(path.LastIndexOf('/') + 1);
            var normalized = AssetPaths.Normalize(destination, name);
            if (!string.Equals(normalized, path, StringComparison.Ordinal) && string.Equals(normalized, path, StringComparison.OrdinalIgnoreCase)
                && (File.Exists(AssetPaths.FullPath(normalized)) || Directory.Exists(AssetPaths.FullPath(normalized))))
            {
                throw new ToolException(
                    ToolErrorCodes.AssetExists,
                    $"'{normalized}' differs from '{path}' only in the case of letters, and this disk takes them for the same file. Nothing was changed.",
                    "Move it to another name first, then to this one.");
            }

            var target = AssetPaths.ResolveNew(destination, name);
            if (isFolder && target.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is inside of '{path}' itself.");
            }

            if (!isFolder && !string.Equals(Path.GetExtension(path), Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The new path '{target}' must keep the extension '{Path.GetExtension(path)}': Unity chooses the importer by it.",
                    "Give the full file name, or end the destination with '/' to name only the folder.");
            }

            return target;
        }

        private static List<Scene> OpenScenes(string path)
        {
            return SceneAccess.Loaded().Where(s => s.path == path || s.path.StartsWith(path + "/", StringComparison.Ordinal)).ToList();
        }

        private static string Label(Referrer referrer)
        {
            return referrer.Kind switch
            {
                ReferenceKinds.UnsavedScene => $"{referrer.Path} (open, with unsaved changes)",
                ReferenceKinds.UnsavedAsset => $"{referrer.Path} (with unsaved changes)",
                _ => referrer.Path
            };
        }

        private static Type TypeToCreate(ToolContext context, string type, out string extension)
        {
            var name = (type ?? "").Trim();
            foreach (var (known, itsExtension) in new[] { (typeof(Material), ".mat"), (typeof(PhysicsMaterial), ".physicMaterial") })
            {
                if (string.Equals(name, known.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(name, known.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    extension = itsExtension;
                    return known;
                }
            }

            const string Possible = "create_asset makes objects of ScriptableObject classes, Material and PhysicsMaterial.";
            Type found;
            try
            {
                found = context.Types.Resolve(name, typeof(ScriptableObject));
            }
            catch (ToolException e) when (e.Code == ToolErrorCodes.InvalidArguments)
            {
                throw new ToolException(e.Code, $"{e.Message} {Possible}", e.Hint);
            }

            if (found.IsAbstract || found.ContainsGenericParameters || typeof(EditorWindow).IsAssignableFrom(found) || typeof(UnityEditor.Editor).IsAssignableFrom(found))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"There can be no asset of the class {found.FullName}. {Possible}", "Choose a class that is not abstract and is made for assets.");
            }

            extension = ".asset";
            return found;
        }

        private static Object ObjectToChange(ToolContext context, string reference, string path)
        {
            // A path or a guid means the main object, an id the object itself.
            var text = reference.Trim();
            var byPath = text.IndexOf('/') >= 0 || (text.Length == 32 && text.All(Uri.IsHexDigit));
            var target = byPath ? AssetDatabase.LoadMainAssetAtPath(path) : context.Objects.Resolve<Object>(text);
            if (target is GameObject || target is Component)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is a prefab or a model, whose objects have properties of their own.",
                    $"Use set_component_property with a target inside of it, such as {path}#/Name/Child.");
            }

            if (target == null || AssetDatabase.IsValidFolder(path) || target is SceneAsset || !AssetDatabase.IsNativeAsset(target))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{path}' has no properties of its own that could be saved{(target == null ? "" : $": a {target.GetType().Name} is made by its importer from the file")}.",
                    "Use set_import_settings, or change the file itself.");
            }

            return target;
        }

        // ----- changes -----

        /// <summary>
        /// Writes what is changed only in the memory of the editor, such as by the user in the Inspector. Otherwise the copies
        /// for the undo would not have it, and a restored file would take it away. Scenes are not saved.
        /// </summary>
        /// <exception cref="ToolException">Unity has not saved one of them. Call this before the first copy and the first change.</exception>
        internal static void SavePending(params string[] paths)
        {
            var assets = new HashSet<string>(paths.SelectMany(AssetQueryTools.PathsOf)
                .Where(p => !AssetDatabase.IsValidFolder(p)));
            foreach (var asset in assets)
            {
                if (AssetDatabase.IsMainAssetAtPathLoaded(asset) && !asset.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    AssetDatabase.SaveAssetIfDirty(new GUID(AssetDatabase.AssetPathToGUID(asset)));
                }

                AssetDatabase.WriteImportSettingsIfDirty(asset);
            }

            // Unity does not say that a save was refused: the objects just stay dirty.
            var unsaved = Resources.FindObjectsOfTypeAll<Object>().Where(o => EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o) && CanBeSaved(o))
                .Select(AssetDatabase.GetAssetPath).Where(assets.Contains).Distinct().ToList();
            if (unsaved.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"These files have changes made in the editor that are not saved, and Unity did not save them now: {string.Join(", ", unsaved.Take(MaxListed))}"
                    + $"{(unsaved.Count > MaxListed ? $" and {unsaved.Count - MaxListed} more" : "")}. Going on would lose them, so nothing was changed.",
                    "Version control or a script of the project may have refused the save; the reason may be in the Unity console. Ask the user to save or to discard these changes.");
            }
        }

        // What an importer has made is never written into its file, so a change of it in the memory is nobody's work that could be kept.
        private static bool CanBeSaved(Object target)
        {
            return target is AssetImporter || AssetDatabase.IsNativeAsset(target)
                   || AssetDatabase.GetAssetPath(target).EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        }

        private static Object Instantiate(Type type)
        {
            if (type == typeof(Material))
            {
                var pipeline = GraphicsSettings.currentRenderPipeline;
                var shader = pipeline != null && pipeline.defaultShader != null ? pipeline.defaultShader : Shader.Find("Standard");
                return new Material(shader);
            }

            if (type == typeof(PhysicsMaterial))
            {
                return new PhysicsMaterial();
            }

            var instance = ScriptableObject.CreateInstance(type);
            if (instance == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create an object of the class {type.FullName}.", "The reason is in the Unity console.");
            }

            if (MonoScript.FromScriptableObject(instance) == null)
            {
                Object.DestroyImmediate(instance);
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"Unity finds no script file for the class {type.FullName}, so its asset could not be loaded again.",
                    "The class must be in a file with the same name.");
            }

            return instance;
        }

        private static Dictionary<string, PropertyChange> WriteProperties(ToolContext context, Object target, Dictionary<string, JToken?> values)
        {
            var before = PropertyWrites.Read(context, target, values, "values");
            PropertyWrites.Write(context, target, values);
            return PropertyWrites.Compare(context, target, before);
        }

        internal static void Save(Object target, string path)
        {
            AssetDatabase.SaveAssetIfDirty(target);
            if (EditorUtility.IsDirty(target))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not save '{path}'.", "The reason is in the Unity console.");
            }
        }

        // ----- after an import -----

        /// <returns>The warnings and the known errors; null when there are none.</returns>
        /// <exception cref="ToolException">The importer has reported an error that is not among the known ones, or has made nothing.</exception>
        private static List<string>? CheckImport(string path, ICollection<string> known, bool wasBroken)
        {
            var errors = Messages(path, ImportLogFlags.Error);
            var news = errors.Where(e => !known.Contains(e)).ToList();
            if (news.Count > 0 || (!wasBroken && IsBroken(path)))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity could not import '{path}'" + (news.Count > 0
                        ? $". Messages of the importer, {news.Count} in all: {string.Join(" | ", news.Take(MaxListed))}"
                        : ": the importer has made no asset of it."),
                    "The file may be damaged or have the wrong extension.");
            }

            var warnings = errors.Concat(Messages(path, ImportLogFlags.Warning)).Take(MaxListed).ToList();
            return warnings.Count > 0 ? warnings : null;
        }

        // Files in Unity's own format fail without a message in the log of the import.
        private static bool IsBroken(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            return asset == null || asset is BrokenPrefabAsset;
        }

        private static List<string> Messages(string path, ImportLogFlags severity)
        {
            var log = AssetImporter.GetImportLog(path);
            return log == null
                ? new List<string>()
                : log.logEntries.Where(e => (e.flags & severity) != 0).Select(e => e.message.Trim()).Distinct().ToList();
        }

        private static string? NoteFor(string path)
        {
            return AssetPaths.HasScripts(path) ? ScriptNote : null;
        }
    }
}
