#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Sdk
{
    /// <summary>
    /// The document that the user has open in UI Builder. When one of its files is imported again and it has unsaved changes, and when
    /// its UXML is deleted, Unity asks the user in a modal window: until the answer the editor does nothing for the agent, and the
    /// answer may throw the work of the user away. Every tool that writes, imports, moves or deletes such files asks here first.
    /// Main thread only.
    /// </summary>
    /// <remarks>Unity keeps all of this internal, so it is read by reflection.</remarks>
    internal static class OpenUiDocuments
    {
        private const string BuilderNamespace = "Unity.UI.Builder";
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly string[] Extensions = { ".uxml", ".uss", ".tss" };

        /// <summary>What is open now, or null when UI Builder is closed. Tests replace it: they must not open a document with unsaved changes.</summary>
        internal static Func<State?> Source { get; set; } = Read;

        /// <summary>For tools that write, import, copy or move files, and for the undo.</summary>
        /// <param name="paths">Assets and folders.</param>
        /// <param name="reason">Why the changes stand in the way.</param>
        /// <param name="outcome">What the caller has done so far.</param>
        /// <exception cref="ToolException">The open document has unsaved changes and uses one of the files, or it is not known whether it does.</exception>
        public static void RequireSaved(IEnumerable<string> paths, string reason, string outcome = "Nothing was changed.")
        {
            var given = paths.ToList();
            var state = Look(given, outcome);
            if (state != null && state.Unsaved && Match(given, state.Files) is { } path)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"'{path}' belongs to the document that is open in UI Builder with unsaved changes, and {reason}. {outcome}",
                    "Ask the user to save the document in UI Builder, or to discard the changes by closing the window, then call again.");
            }
        }

        /// <summary>For a tool that closes the editor: Unity asks about every document that has unsaved changes.</summary>
        /// <param name="reason">Why the changes stand in the way.</param>
        /// <exception cref="ToolException">A document has unsaved changes, or it is not known whether one has.</exception>
        public static void RequireNoneUnsaved(string reason)
        {
            State? state;
            try
            {
                state = Source();
            }
            catch (Exception e)
            {
                state = new State { Problem = $"{e.GetType().Name}: {e.Message}" };
            }

            if (state?.Problem != null)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"UI Builder is open, and it cannot be told whether it has unsaved changes ({state.Problem}), and {reason}. Nothing was changed.",
                    "Ask the user to save the document and to close the UI Builder window, then call again.");
            }

            if (state is { Unsaved: true })
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The document that is open in UI Builder ({string.Join(", ", state.Documents.Take(3))}) has unsaved changes, and {reason}. Nothing was changed.",
                    "Ask the user to save the document in UI Builder, or to discard the changes by closing the window, then call again.");
            }
        }

        /// <summary>For tools that delete files: Unity asks about a UXML of the open document also when everything is saved.</summary>
        /// <param name="paths">Assets and folders.</param>
        /// <param name="outcome">What the caller has done so far.</param>
        /// <exception cref="ToolException">One of the files is in use, or it is not known whether it is.</exception>
        public static void RequireClosed(IEnumerable<string> paths, string outcome = "Nothing was deleted.")
        {
            var given = paths.ToList();
            RequireSaved(given, "they would be lost with the file", outcome);
            if (Look(given, outcome) is { } state && Match(given, state.Documents) is { } path)
            {
                throw new ToolException(
                    ToolErrorCodes.AssetInUse,
                    $"'{path}' is open in UI Builder, or the document that is open there uses it. {outcome}",
                    "Ask the user to close the UI Builder window, or to open another document in it, then call again.");
            }
        }

        /// <param name="document">The BuilderDocument of Unity.</param>
        internal static State Describe(Object document)
        {
            var state = new State { Unsaved = (bool)Get(document, "hasUnsavedChanges") };
            foreach (var open in (IEnumerable)Get(document, "openUXMLFiles"))
            {
                // The old path is the one from which the document was loaded: Unity loads it again when a file comes back there.
                var own = new List<string?> { (string?)Find(open, "uxmlPath"), (string?)Find(open, "uxmlOldPath") };
                state.Documents.UnionWith(Paths(own));
                foreach (var sheet in (IEnumerable)Get(open, "openUSSFiles"))
                {
                    own.Add((string?)Find(sheet, "assetPath"));
                    own.Add((string?)Find(sheet, "oldPath"));
                }

                state.Files.UnionWith(Paths(own));
                // What is added in the window and not saved is not among the dependencies of the file yet.
                AddTemplates((VisualTreeAsset?)Find(open, "visualTreeAsset"), state, new HashSet<VisualTreeAsset>());
            }

            // Unity imports a document again after everything it is made of, such as a template or a picture.
            foreach (var path in state.Documents.ToList())
            {
                var used = AssetDatabase.GetDependencies(path, true);
                state.Files.UnionWith(used);
                state.Documents.UnionWith(used.Where(p => HasExtension(p, ".uxml")));
            }

            state.Files.UnionWith(state.Documents);
            return state;
        }

        private static State? Look(List<string> paths, string outcome)
        {
            State? state;
            try
            {
                state = Source();
            }
            catch (Exception e)
            {
                state = new State { Problem = $"{e.GetType().Name}: {e.Message}" };
            }

            // Other files are not worth a refusal when nothing is known.
            if (state?.Problem == null || !paths.Any(p => AssetDatabase.IsValidFolder(p) || Extensions.Any(e => HasExtension(p, e))))
            {
                return state?.Problem == null ? state : null;
            }

            Debug.LogWarning($"[AI Bridge] UI Builder is open, and what is open in it cannot be read in this version of Unity: {state.Problem}");
            throw new ToolException(
                ToolErrorCodes.SceneDirty,
                $"UI Builder is open, and it cannot be told whether it has unsaved changes of these files ({state.Problem}). {outcome}",
                "Ask the user to save the document and to close the UI Builder window, then call again.");
        }

        private static State? Read()
        {
            var window = Resources.FindObjectsOfTypeAll<EditorWindow>().FirstOrDefault(w => w.GetType().Namespace == BuilderNamespace);
            if (window == null)
            {
                return null;
            }

            var type = window.GetType().Assembly.GetType(BuilderNamespace + ".BuilderDocument") ?? throw new MissingMemberException("no class BuilderDocument");
            var documents = Resources.FindObjectsOfTypeAll(type);
            return documents.Length == 0 ? null : Describe(documents[0]);
        }

        private static void AddTemplates(VisualTreeAsset? tree, State state, HashSet<VisualTreeAsset> seen)
        {
            if (tree == null || !seen.Add(tree))
            {
                return;
            }

            state.Documents.UnionWith(Paths(new[] { AssetDatabase.GetAssetPath(tree) }));
            state.Files.UnionWith(Paths(tree.stylesheets.Where(s => s != null).Select(AssetDatabase.GetAssetPath)));
            foreach (var template in tree.templateDependencies)
            {
                AddTemplates(template, state, seen);
            }
        }

        private static IEnumerable<string> Paths(IEnumerable<string?> paths)
        {
            return paths.Where(p => !string.IsNullOrEmpty(p)).Select(p => p!);
        }

        private static string? Match(List<string> paths, HashSet<string> open)
        {
            return open.FirstOrDefault(
                o => paths.Any(p => string.Equals(o, p, StringComparison.OrdinalIgnoreCase) || o.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)));
        }

        private static bool HasExtension(string path, string extension)
        {
            return path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        }

        private static object Get(object owner, string name)
        {
            return Find(owner, name) ?? throw new MissingMemberException($"{owner.GetType().Name}.{name} is empty");
        }

        private static object? Find(object owner, string name)
        {
            var property = owner.GetType().GetProperty(name, Any) ?? throw new MissingMemberException($"{owner.GetType().Name} has no {name}");
            return property.GetValue(owner);
        }

        internal sealed class State
        {
            /// <summary>Why nothing is known although the window is open.</summary>
            public string? Problem { get; set; }

            public bool Unsaved { get; set; }

            /// <summary>The UXML that is open, and the templates in it.</summary>
            public HashSet<string> Documents { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Every file whose import makes Unity load the document again.</summary>
            public HashSet<string> Files { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
