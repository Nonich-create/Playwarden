#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>A UXML document, and the style sheet that was written with it, as they are after the call.</summary>
    public sealed class UiDocumentWritten
    {
        public AssetEntry Uxml { get; set; } = new AssetEntry();

        /// <summary>The file was new; false when it replaced one.</summary>
        public bool UxmlCreated { get; set; }

        /// <summary>Null when no style sheet was given.</summary>
        public AssetEntry? Uss { get; set; }

        public bool? UssCreated { get; set; }

        /// <summary>What the importers of Unity report without failing, and doubts of the bridge about the document, with their lines.</summary>
        public List<string>? Warnings { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>The size that a panel is made for.</summary>
    public sealed class ScreenSize
    {
        public int Width { get; set; }

        public int Height { get; set; }
    }

    public sealed class PanelSettingsCreated
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        public ScreenSize ReferenceResolution { get; set; } = new ScreenSize();

        /// <summary>The theme style sheet of the panel.</summary>
        public string? Theme { get; set; }

        /// <summary>Folders and files that Unity made with the asset, such as the default theme.</summary>
        public List<string>? Created { get; set; }
    }

    public sealed class UiDocumentAdded
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public ComponentInfo Document { get; set; } = new ComponentInfo();

        public string Uxml { get; set; } = "";

        public string PanelSettings { get; set; } = "";

        /// <summary>The call has made the PanelSettings asset, because none was given or found.</summary>
        public bool PanelSettingsCreated { get; set; }

        /// <summary>The object had a UIDocument already: it shows the new document now, and no second one was added.</summary>
        public bool Replaced { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Screens of UI Toolkit: documents written as UXML and USS, the panels that draw them, and the objects that show them.</summary>
    public static class UiToolkitTools
    {
        private const string Category = "UI";
        private const int MaxListed = 10;
        private const string UxmlExtension = ".uxml";
        private const string UssExtension = ".uss";

        [BridgeTool(
            "write_ui_document",
            "Writes a UI Toolkit document: UXML, and optionally USS, the style sheet. A file at the path is replaced. Unity imports the files, and when it reports an error "
            + "(XML that is not well formed, a style sheet or a template that does not exist, a rule that cannot be read) the call fails with UXML_INVALID and the lines of the errors, "
            + "and the files are as they were: new ones are removed. Problems that do not stop the import, such as an unknown USS property or an element that Unity does not know, "
            + "come back as warnings with their lines. The style sheet is written next to the document under the same name with the extension .uss, "
            + "and the document must name it: <Style src=\"Menu.uss\"/> under the root, with the root <ui:UXML xmlns:ui=\"UnityEngine.UIElements\">. "
            + "An element is written with its prefix: <ui:VisualElement>, <ui:Label text=\"Play\"/>, <ui:Button name=\"play\"/>. "
            + "Files of a document that the user has open in UI Builder with unsaved changes are not written: the call fails with SCENE_DIRTY. "
            + "add_ui_document shows the document in a scene, and capture_ui then gives a picture of it.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static UiDocumentWritten WriteUiDocument(
            ToolContext context,
            [ToolParam("The path of the UXML file, such as Assets/UI/Menu.uxml. The folder must exist.")] string path,
            [ToolParam("The whole text of the UXML document.")] string uxml,
            [ToolParam("The whole text of the USS style sheet, for Assets/UI/Menu.uss in the example of 'path'. Leave it out to keep the style sheet that is there.")] string? uss = null)
        {
            var uxmlPath = DocumentPath(path);
            if (string.IsNullOrWhiteSpace(uxml))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'uxml' is empty.", "Give the whole text of the document: a root <ui:UXML> with the elements in it.");
            }

            var ussPath = uss != null ? Path.ChangeExtension(uxmlPath, UssExtension).Replace('\\', '/') : null;
            var uxmlExists = CheckTarget(uxmlPath);
            var ussExists = ussPath != null && CheckTarget(ussPath);
            OpenUiDocuments.RequireSaved(new[] { uxmlPath, ussPath }.Where(f => f != null).Select(f => f!), "Unity would ask the user which version to keep");

            foreach (var (file, exists) in new[] { (uxmlPath, uxmlExists), (ussPath, ussExists) })
            {
                if (file == null)
                {
                    continue;
                }

                if (exists)
                {
                    context.Files.Backup(file);
                }
                else
                {
                    context.Files.RegisterCreated(file);
                }
            }

            if (ussPath != null)
            {
                Write(ussPath, uss!);
            }

            Write(uxmlPath, uxml);

            // The style sheet first: the document is imported with it.
            var problems = new List<ImportProblem>();
            foreach (var file in new[] { ussPath, uxmlPath }.Where(f => f != null))
            {
                AssetDatabase.ImportAsset(file!, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                problems.AddRange(ImportProblems.Of(file!));
            }

            var errors = problems.Where(p => p.IsError).ToList();
            var unmade = ussPath != null && !(AssetDatabase.LoadMainAssetAtPath(ussPath) is StyleSheet) ? ussPath
                : !(AssetDatabase.LoadMainAssetAtPath(uxmlPath) is VisualTreeAsset) ? uxmlPath
                : null;
            if (errors.Count > 0 || unmade != null)
            {
                var found = errors.Count > 0
                    ? $"Messages of the importer, {errors.Count} in all: {string.Join(" | ", errors.Take(MaxListed))}"
                    : $"The importer has made no {(unmade == ussPath ? "style sheet" : "document")} of '{unmade}'";
                ToolLog.Trace($"write_ui_document {uxmlPath}: not kept, {errors.Count} errors: {ToolLog.Short(errors.FirstOrDefault()?.ToString() ?? found)}");
                throw new ToolException(
                    ToolErrorCodes.UxmlInvalid,
                    $"Unity could not import '{uxmlPath}'. {found}. The files are as they were before the call.",
                    "Correct the lines that are named and call write_ui_document again with the whole text. UXML is XML: every element is closed, "
                    + "and every element has the prefix of a namespace that the root declares. In USS a rule is selector { property: value; }.");
            }

            var warnings = problems.Select(p => p.ToString())
                .Concat(UxmlScan.Check(uxml, ussPath != null ? Path.GetFileName(ussPath) : null).Select(w => $"{uxmlPath}: {w}"))
                .ToList();
            ToolLog.Trace($"write_ui_document {uxmlPath}: {(uxmlExists ? "replaced" : "created")}"
                          + (ussPath != null ? $", {ussPath} {(ussExists ? "replaced" : "created")}" : "") + $", {warnings.Count} warnings");
            return new UiDocumentWritten
            {
                Uxml = AssetQueryTools.Describe(uxmlPath),
                UxmlCreated = !uxmlExists,
                Uss = ussPath != null ? AssetQueryTools.Describe(ussPath) : null,
                UssCreated = ussPath != null ? !ussExists : (bool?)null,
                Warnings = warnings.Count == 0 ? null : Shorten(warnings),
                Note = warnings.Count > 0 ? "The files are written. Correct what the warnings name and write them again." : null
            };
        }

        [BridgeTool(
            "create_panel_settings",
            "Creates a PanelSettings asset, which a UIDocument needs to be drawn: it scales the screen of the document with the real screen from a reference resolution, "
            + "and names the theme style sheet that gives the elements their look. Unity gives it the first theme of the project, or writes its default theme "
            + "into Assets/UI Toolkit/UnityThemes when the project has none; the answer names the files it made. add_ui_document makes one itself when there is none.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static PanelSettingsCreated CreatePanelSettings(
            ToolContext context,
            [ToolParam("The path of the new file, such as Assets/UI/PanelSettings.asset; the folder must exist.")] string path,
            [ToolParam("The size of the screen that the layout is made for, in pixels: {x: 1920, y: 1080}, the default.")] Vector2? referenceResolution = null,
            [ToolParam("How the scale follows the real screen: 0 by its width, 1 by its height, in between by both. Default 0.5.")] float match = PanelSettingsFactory.DefaultMatch)
        {
            var (width, height) = PanelSettingsFactory.CheckSize(referenceResolution, match);
            var target = AssetPaths.ResolveNew(path);
            if (!target.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The file of a PanelSettings must have the extension '.asset', but the path is '{path}'.");
            }

            var made = PanelSettingsFactory.Create(context, target, width, height, match);
            return new PanelSettingsCreated
            {
                Asset = AssetQueryTools.Describe(target),
                ReferenceResolution = new ScreenSize { Width = width, Height = height },
                Theme = made.Theme.Length > 0 ? made.Theme : null,
                Created = made.Created.Count > 0 ? made.Created : null
            };
        }

        [BridgeTool(
            "add_ui_document",
            "Shows a UXML document in the scene: adds a UIDocument component to an object and gives it the document and the PanelSettings. "
            + "An object that has a UIDocument gets the new document in it: an object holds only one. Without 'panelSettings' it keeps the panel of the UIDocument, "
            + "or takes the only PanelSettings asset of the project, or makes Assets/UI Toolkit/PanelSettings.asset (the AssetWrite level is needed for that). "
            + "write_ui_document makes the document. Look at the screen with capture_ui, at every resolution that the game has.",
            Category = Category, Modes = ToolModes.Edit)]
        public static UiDocumentAdded AddUiDocument(
            ToolContext context,
            [ToolParam("Id or scene path of the object, or of a UIDocument it has; also an object inside of a prefab file.")] string target,
            [ToolParam("The UXML asset: path or guid.")] string uxml,
            [ToolParam("The PanelSettings asset: path or guid. Default: see the description of the tool.")] string? panelSettings = null)
        {
            var found = context.Objects.Resolve<Object>(target);
            var go = found as GameObject ?? (found as Component)?.gameObject
                     ?? throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is a {found.GetType().Name}, not a game object or a component.");
            var document = LoadDocument(context, uxml, out var uxmlPath);
            var present = go.GetComponent<UIDocument>();

            string? settingsPath;
            PanelSettings? settings = null;
            if (panelSettings != null)
            {
                settings = LoadSettings(context, panelSettings, out settingsPath);
            }
            else if (present != null && present.panelSettings != null)
            {
                settings = present.panelSettings;
                settingsPath = AssetDatabase.GetAssetPath(settings);
            }
            else
            {
                var all = PanelSettingsFactory.Existing();
                if (all.Count > 1)
                {
                    throw new ToolException(
                        ToolErrorCodes.AmbiguousObject,
                        $"The project has {all.Count} PanelSettings assets: {string.Join(", ", all.Take(MaxListed))}{(all.Count > MaxListed ? ", ..." : "")}.",
                        "Give the one to use in 'panelSettings'.");
                }

                settingsPath = all.Count == 1 ? all[0] : null;
                if (settingsPath != null)
                {
                    settings = AssetDatabase.LoadAssetAtPath<PanelSettings>(settingsPath);
                }
                else
                {
                    context.Demand(AccessLevel.AssetWrite);
                    AssetPaths.RequireFree(PanelSettingsFactory.DefaultPath);
                }
            }

            go = SceneAccess.Editable(context, go, target);
            var created = settings == null;
            if (created)
            {
                PanelSettingsFactory.EnsureDefaultFolder(context);
                settings = PanelSettingsFactory.Create(
                    context, PanelSettingsFactory.DefaultPath, PanelSettingsFactory.DefaultWidth, PanelSettingsFactory.DefaultHeight, PanelSettingsFactory.DefaultMatch).Settings;
                settingsPath = PanelSettingsFactory.DefaultPath;
            }

            var replaced = go.TryGetComponent<UIDocument>(out var existing);
            var component = replaced ? existing : (UIDocument)ComponentAccess.Add(context, go, typeof(UIDocument));
            var serialized = new SerializedObject(component);
            serialized.FindProperty("sourceAsset").objectReferenceValue = document;
            serialized.FindProperty("m_PanelSettings").objectReferenceValue = settings;
            serialized.ApplyModifiedProperties();
            SceneAccess.MarkDirty(go);
            ToolLog.Trace($"add_ui_document {ToolLog.Short(target)}: {uxmlPath} with {settingsPath}{(created ? " (made)" : "")}{(replaced ? ", replaced the document of the component" : "")}");
            return new UiDocumentAdded
            {
                GameObject = ComponentTools.RefOf(context, go),
                Document = ComponentTools.InfoOf(context, component),
                Uxml = uxmlPath,
                PanelSettings = settingsPath!,
                PanelSettingsCreated = created,
                Replaced = replaced,
                Note = !SceneAccess.IsActive(go) ? $"'{go.name}' is not active, so nothing is shown until it is." : null
            };
        }

        // ----- paths and files -----

        private static string DocumentPath(string path)
        {
            var normalized = AssetPaths.Normalize(path);
            if (!normalized.EndsWith(UxmlExtension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The path of a UXML document ends with '{UxmlExtension}', but it is '{path}'.",
                    "The style sheet is not named: it goes next to the document under the same name with the extension .uss.");
            }

            return normalized;
        }

        /// <returns>True when a file is there and is replaced.</returns>
        private static bool CheckTarget(string path)
        {
            var slash = path.LastIndexOf('/');
            var folder = path.Substring(0, slash);
            if (!AssetDatabase.IsValidFolder(folder))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The folder '{folder}' does not exist{(Directory.Exists(AssetPaths.FullPath(folder)) ? " in the asset database of Unity" : "")}.",
                    "Create it with create_folder first.");
            }

            AssetPaths.RequireInProject(folder, path);
            var full = AssetPaths.FullPath(path);
            if (File.Exists(full))
            {
                AssetPaths.RequireWritable(path);
                return true;
            }

            AssetPaths.RequireFree(path);
            return false;
        }

        private static void Write(string path, string text)
        {
            try
            {
                File.WriteAllText(AssetPaths.FullPath(path), text, new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{path}' could not be written: {e.Message}");
            }
        }

        private static List<string> Shorten(List<string> warnings)
        {
            return warnings.Count <= MaxListed
                ? warnings
                : warnings.Take(MaxListed).Append($"{warnings.Count - MaxListed} more warnings are not listed.").ToList();
        }

        // ----- assets of a document -----

        private static VisualTreeAsset LoadDocument(ToolContext context, string reference, out string path)
        {
            path = AssetQueryTools.ResolvePath(context, reference);
            var document = AssetDatabase.LoadMainAssetAtPath(path) as VisualTreeAsset;
            if (document == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{path}' is {Describe(AssetDatabase.GetMainAssetTypeAtPath(path))}, not a UXML document.",
                    "write_ui_document makes one.");
            }

            if (new SerializedObject(document).FindProperty("m_ImportedWithErrors")?.boolValue == true)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"Unity imported '{path}' with errors, so it would show nothing right.",
                    "Write it again with write_ui_document; the call names the errors.");
            }

            return document;
        }

        private static PanelSettings LoadSettings(ToolContext context, string reference, out string path)
        {
            path = AssetQueryTools.ResolvePath(context, reference);
            return AssetDatabase.LoadMainAssetAtPath(path) as PanelSettings
                   ?? throw new ToolException(
                       ToolErrorCodes.InvalidArguments,
                       $"'{path}' is {Describe(AssetDatabase.GetMainAssetTypeAtPath(path))}, not a PanelSettings asset.",
                       "create_panel_settings makes one.");
        }

        private static string Describe(Type? type)
        {
            return type == null ? "not an asset that Unity can load" : $"a {type.Name}";
        }
    }
}
