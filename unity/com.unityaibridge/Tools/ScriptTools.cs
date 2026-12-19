#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>One replacement of <c>edit_script</c>.</summary>
    public sealed class ScriptEdit
    {
        /// <summary>The text to replace. It must occur exactly once in the file, as it is after the edits before this one.</summary>
        [JsonRequired]
        public string Old { get; set; } = "";

        /// <summary>The new text; empty to delete.</summary>
        [JsonRequired]
        public string New { get; set; } = "";
    }

    public sealed class ScriptWriteResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        public int Lines { get; set; }

        /// <summary>The line of each replacement in the new file, in the order of the edits.</summary>
        public List<int>? EditedLines { get; set; }

        public List<string>? Warnings { get; set; }

        public string Note { get; set; } = "";
    }

    public sealed class AttachedScript
    {
        /// <summary>The path of the script file.</summary>
        public string Script { get; set; } = "";

        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public ComponentInfo Added { get; set; } = new ComponentInfo();

        /// <summary>What Unity has added along with it, because the class requires it.</summary>
        public List<ComponentInfo>? AlsoAdded { get; set; }
    }

    /// <summary>
    /// C# files of the project, written by the tools directly on the disk and then imported, so that they get their guids.
    /// Nothing here compiles: <c>recompile</c> does, and <c>attach_script</c> waits for it.
    /// </summary>
    public static class ScriptTools
    {
        private const string Category = "Script";
        private const int MaxBytes = 2 * 1024 * 1024;
        private const int MaxErrorsInMessage = 20;
        private static readonly TimeSpan CompilationTimeout = TimeSpan.FromMinutes(30);

        // Only files that Unity reads as text and that decide what is compiled.
        private static readonly string[] TextExtensions = { ".cs", ".asmdef", ".asmref", ".rsp" };

        private static readonly Regex ClassDeclaration = new Regex(
            @"(?m)^\s*(?:\[[^\]\r\n]*\]\s*)*(?:(?:public|internal|protected|private|sealed|abstract|static|partial)\s+)*class\s+([A-Za-z_]\w*)\s*(?::\s*([^\r\n{]*))?");

        [BridgeTool(
            "create_script",
            "Writes a new C# file into Assets or into a package of the project, and imports it so that it has a guid. It does not compile: call recompile, "
            + "which waits for the compilation and gives its errors. A component must be in a file named as its class, such as Health.cs for class Health. "
            + "The folder must exist. undo_operation removes the file.",
            Category = Category, Access = AccessLevel.ScriptWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static ScriptWriteResult CreateScript(
            ToolContext context,
            [ToolParam("The path of the new file with the extension .cs, such as Assets/Scripts/Health.cs.")] string path,
            [ToolParam("The whole text of the file.")] string content)
        {
            var normalized = AssetPaths.Normalize(path);
            if (!normalized.EndsWith(".cs", StringComparison.Ordinal))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{path}' is not a C# file: the extension must be .cs, in lower case.", "Give a path such as Assets/Scripts/Health.cs.");
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'content' is empty.", "Give the text of the script.");
            }

            RequireSize(content);
            var target = AssetPaths.ResolveNew(path);
            var warnings = ClassWarnings(target, content);

            context.Files.RegisterCreated(target);
            Write(AssetPaths.FullPath(target), content, false, target);
            Import(target);
            return Describe(target, content, null, warnings);
        }

        [BridgeTool(
            "edit_script",
            "Replaces text in a C# file of the project (or in an .asmdef, .asmref or .rsp file), as the exact strings that you give: each 'old' must occur once in the file, "
            + "as it is after the edits before it. If any of them does not, nothing is changed. Line endings of the file are kept. "
            + "It does not compile: call recompile, which gives the errors. undo_operation brings the old text back.",
            Category = Category, Access = AccessLevel.ScriptWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static ScriptWriteResult EditScript(
            ToolContext context,
            [ToolParam("The path of the file, or its guid.")] string path,
            [ToolParam("The replacements, applied in this order; each is {\"old\": \"text in the file\", \"new\": \"its replacement\"}.")] ScriptEdit[] edits)
        {
            if (edits == null || edits.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'edits' is empty.", "Give at least one {old, new}.");
            }

            var asset = AssetPaths.ResolveEditable(context, path);
            if (!TextExtensions.Any(e => asset.EndsWith(e, StringComparison.Ordinal)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{asset}' is not a file that this tool changes: it takes {string.Join(", ", TextExtensions)}.",
                    "Other assets are changed with set_asset_properties or set_import_settings.");
            }

            AssetPaths.RequireWritable(asset);
            var full = AssetPaths.FullPath(asset);
            var bytes = File.ReadAllBytes(full);
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string original;
            try
            {
                original = new UTF8Encoding(false, true).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            }
            catch (ArgumentException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{asset}' is not UTF-8 text, and is not changed.");
            }

            // A file of Windows line endings only: the agent writes '\n', and the file gets its own endings back.
            var crlf = original.Contains("\r\n") && !Regex.IsMatch(original, "(?<!\r)\n");
            var text = crlf ? original.Replace("\r\n", "\n") : original;
            var lines = new List<int>();
            for (var i = 0; i < edits.Length; i++)
            {
                text = Apply(text, edits[i], i + 1, crlf, lines);
            }

            var result = crlf ? text.Replace("\n", "\r\n") : text;
            if (result == original)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The edits do not change the file.", "'old' and 'new' are the same.");
            }

            RequireSize(result);
            context.Files.Backup(asset);
            Write(full, result, hasBom, asset);
            Import(asset);
            return Describe(asset, result, lines, asset.EndsWith(".cs", StringComparison.Ordinal) ? ClassWarnings(asset, result) : null);
        }

        [BridgeTool(
            "attach_script",
            "Adds the component of a script file to an object, also in a prefab file (Assets/Enemy.prefab#/Enemy/Weapon). A file that Unity does not know yet, "
            + "because it was written with other tools, is imported first. When the script has not been compiled yet, it starts the compilation, "
            + "which needs the ScriptWrite access level, and waits for it, also across the reload of the scripts, then adds the component; "
            + "when the code does not compile, it fails with the errors. The class must be a MonoBehaviour in a file of the same name. "
            + "undo_operation removes the component.",
            Category = Category, Modes = ToolModes.Edit, AllowInBatch = false)]
        public static ToolResult AttachScript(
            ToolContext context,
            [ToolParam("Id or scene path of the object, or its place inside of a prefab file.")] string target,
            [ToolParam("The path of the script file, such as Assets/Scripts/Health.cs, or its guid.")] string script)
        {
            var found = context.Objects.Resolve<GameObject>(target);
            var file = FindNotImported(script);
            if (file != null)
            {
                // Everything is checked before. The import itself is nothing to undo: Unity would do it at its next look at the disk.
                SceneAccess.RequireEditable(context, found, target);
                context.Demand(AccessLevel.ScriptWrite);
                Import(file);
            }

            var path = ResolveScript(context, script);
            var type = ScriptClass(path);
            // The errors that keep the class away may be fixed by now, in any file. A copied file may be older than the last compilation.
            var compile = file != null || IsOutdated(path) || (type == null && HasErrors());
            if (!compile && !IsBusy())
            {
                return type == null ? throw NoClass(path)
                    : !IsComponent(type) ? throw NotComponent(path, type)
                    : ToolResult.Ok(Attach(context, SceneAccess.Editable(context, found, target), type, path));
            }

            if (compile)
            {
                context.Demand(AccessLevel.ScriptWrite);
            }

            // Only a check: until the component is added, the user may work on the prefab, and that work must be in the copy for the undo.
            SceneAccess.RequireEditable(context, found, target);
            var state = new
            {
                Target = context.Objects.GetId(found),
                Guid = AssetDatabase.AssetPathToGUID(path),
                Number = CompilationLog.Last?.Number ?? 0,
                Domain = CompilationLog.DomainId,
                Requested = compile ? DateTime.UtcNow.Ticks : (long?)null
            };
            if (compile)
            {
                // Unity reads the file again if it has changed since the last import.
                AssetDatabase.ImportAsset(path);
                // Also when it compiles already: it stops and starts again with the present files.
                RequestCompilation();
            }

            return ToolResult.CompleteWhen<AttachScriptCompletion>(state, CompilationTimeout);
        }

        /// <summary>Whether Unity compiles or imports. Replaced by tests, which cannot compile.</summary>
        internal static Func<bool> IsBusy { get; set; } = () => EditorApplication.isCompiling || EditorApplication.isUpdating;

        /// <summary>Whether the last compilation has failed. Replaced by tests, which cannot compile.</summary>
        internal static Func<bool> HasErrors { get; set; } = () => EditorUtility.scriptCompilationFailed;

        /// <summary>Asks Unity to compile what has changed. Replaced by tests, which cannot compile.</summary>
        internal static Action RequestCompilation { get; set; } = UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation;

        /// <summary>How long the editor may look idle between a request to compile and its start, or after the end of a compilation, before the wait is over.</summary>
        internal static TimeSpan IdleLimit { get; set; } = TimeSpan.FromSeconds(10);

        // ----- files -----

        private static void RequireSize(string content)
        {
            if (Encoding.UTF8.GetByteCount(content) > MaxBytes)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The file would be larger than {MaxBytes / 1024 / 1024} MB.", "Split the code into several files.");
            }
        }

        private static void Write(string full, string content, bool bom, string path)
        {
            try
            {
                File.WriteAllText(full, content, new UTF8Encoding(bom));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{path}' could not be written: {e.Message}");
            }
        }

        private static void Import(string path)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            if (AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets).Length == 0)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not import '{path}'.", "The reason is in the Unity console.");
            }
        }

        private static ScriptWriteResult Describe(string path, string content, List<int>? lines, List<string>? warnings)
        {
            return new ScriptWriteResult
            {
                Asset = AssetQueryTools.Describe(path),
                Lines = content.Length == 0 ? 0 : content.Count(c => c == '\n') + (content.EndsWith("\n", StringComparison.Ordinal) ? 0 : 1),
                EditedLines = lines,
                Warnings = warnings is { Count: > 0 } ? warnings : null,
                Note = AssetEditTools.ScriptNote
            };
        }

        private static string Apply(string text, ScriptEdit edit, int number, bool crlf, List<int> lines)
        {
            var old = (edit?.Old ?? "").Replace("\r\n", "\n");
            var replacement = (edit?.New ?? "").Replace("\r\n", "\n");
            if (old.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'old' of edit {number} is empty.", "Give the text to replace; to add code, name a line next to it.");
            }

            var at = new List<int>();
            for (var i = text.IndexOf(old, StringComparison.Ordinal); i >= 0; i = text.IndexOf(old, i + old.Length, StringComparison.Ordinal))
            {
                at.Add(i);
            }

            if (at.Count == 0)
            {
                var close = Regex.Replace(text, @"\s+", " ").Contains(Regex.Replace(old, @"\s+", " ").Trim());
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'old' of edit {number} is not in the file{(number > 1 ? " as the edits before it have left it" : "")}. Nothing was changed.",
                    close
                        ? "A text like it is there with other spaces, tabs or line breaks. Copy it exactly from the file."
                        : "Read the file again and copy the text exactly" + (crlf ? "; its lines end with CRLF, and '\\n' in 'old' matches that." : "."));
            }

            if (at.Count > 1)
            {
                var where = string.Join(", ", at.Take(5).Select(i => LineOf(text, i)));
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'old' of edit {number} occurs {at.Count} times (lines {where}{(at.Count > 5 ? ", ..." : "")}). Nothing was changed.",
                    "Add the lines around it, so that it occurs once.");
            }

            lines.Add(LineOf(text, at[0]));
            return text.Substring(0, at[0]) + replacement + text.Substring(at[0] + old.Length);
        }

        private static int LineOf(string text, int index)
        {
            var line = 1;
            for (var i = 0; i < index; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                }
            }

            return line;
        }

        // A component whose class has another name than its file is the mistake that is made most often, and Unity only reports it late.
        private static List<string>? ClassWarnings(string path, string content)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var classes = ClassDeclaration.Matches(content).Cast<Match>().ToList();
            if (classes.Count == 0 || classes.Any(c => c.Groups[1].Value == stem))
            {
                return null;
            }

            var behaviour = classes.FirstOrDefault(c => Regex.IsMatch(c.Groups[2].Value, @"\b(MonoBehaviour|ScriptableObject|StateMachineBehaviour)\b"));
            return behaviour == null
                ? null
                : new List<string>
                {
                    $"The class {behaviour.Groups[1].Value} is in {Path.GetFileName(path)}. Unity makes a component or an asset of a class only when the file is named as the class."
                };
        }

        // ----- attach_script -----

        private static string ResolveScript(ToolContext context, string script)
        {
            var path = AssetQueryTools.ResolvePath(context, script);
            if (!path.EndsWith(".cs", StringComparison.Ordinal) || AssetDatabase.LoadAssetAtPath<MonoScript>(path) == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{script}' is not a C# script of the project.",
                    "Give the path of a .cs file, such as Assets/Scripts/Health.cs. create_script makes one.");
            }

            return path;
        }

        // A script that an agent has written with other tools than those of the bridge is on the disk, and Unity learns of it only when it looks there.
        // Null when Unity knows the file, or when there is none that it would import.
        private static string? FindNotImported(string script)
        {
            var text = (script ?? "").Trim().Replace('\\', '/');
            if ((!text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                || !text.EndsWith(".cs", StringComparison.Ordinal)
                || AssetDatabase.AssetPathToGUID(text, AssetPathToGUIDOptions.OnlyExistingAssets).Length > 0)
            {
                return null;
            }

            var path = AssetPaths.Normalize(text);
            return AssetPaths.IsInProject(path) && File.Exists(AssetPaths.FullPath(path)) ? path : null;
        }

        /// <summary>The assembly of the file is older than the file: it was changed, or never compiled. After a failed compilation it stays old.</summary>
        private static bool IsOutdated(string path)
        {
            var assembly = UnityEditor.Compilation.CompilationPipeline.GetAssemblyNameFromScriptPath(path);
            if (string.IsNullOrEmpty(assembly))
            {
                return false;
            }

            var dll = Path.Combine(ReferenceIndex.ProjectRoot(), "Library", "ScriptAssemblies", assembly.EndsWith(".dll", StringComparison.Ordinal) ? assembly : assembly + ".dll");
            return !File.Exists(dll) || File.GetLastWriteTimeUtc(AssetPaths.FullPath(path)) > File.GetLastWriteTimeUtc(dll);
        }

        /// <returns>The class of the file as Unity knows it; null when Unity finds none.</returns>
        internal static Type? ScriptClass(string path)
        {
            return AssetDatabase.LoadAssetAtPath<MonoScript>(path)?.GetClass();
        }

        internal static bool IsComponent(Type type)
        {
            return typeof(MonoBehaviour).IsAssignableFrom(type) && !type.IsAbstract && !type.ContainsGenericParameters;
        }

        internal static ToolException NotComponent(string path, Type type)
        {
            var why = typeof(MonoBehaviour).IsAssignableFrom(type)
                ? type.IsAbstract ? "abstract" : "generic"
                : $"not a MonoBehaviour (it derives from {type.BaseType?.Name ?? "nothing"})";
            return new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The class {type.FullName} in '{path}' is {why}, so it cannot be a component.",
                "Attach a class that derives from MonoBehaviour and is not abstract.");
        }

        internal static ToolException NoClass(string path)
        {
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"Unity finds no component class in '{path}'.",
                "The file must have a class that derives from MonoBehaviour and is named as the file, such as class Health in Health.cs. "
                + "Check the errors with get_compilation_status.");
        }

        internal static ToolException CompileErrors(CompilationRecord last)
        {
            var errors = last.Issues.Where(i => i.IsError).ToList();
            var list = string.Join("\n", errors.Take(MaxErrorsInMessage)
                .Select(e => e.File != null ? $"{e.File}({e.Line},{e.Column}): {e.Message}" : e.Message));
            return new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The scripts do not compile, so the component was not added. {last.ErrorCount} errors (the text comes from the compiler):\n{list}"
                + (last.ErrorCount > MaxErrorsInMessage ? $"\n... and {last.ErrorCount - MaxErrorsInMessage} more, see get_compilation_status." : ""),
                "Fix the code with edit_script and call attach_script again.");
        }

        internal static AttachedScript Attach(ToolContext context, GameObject go, Type type, string path)
        {
            var added = ComponentTools.AddTo(context, go, type);
            return new AttachedScript { Script = path, GameObject = added.GameObject, Added = added.Added, AlsoAdded = added.AlsoAdded };
        }
    }

    /// <summary>Waits for the compilation of a script and for the reload after it, then adds the component.</summary>
    internal sealed class AttachScriptCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            if (ScriptTools.IsBusy())
            {
                state.Remove("idleSince");
                return false;
            }

            var path = AssetDatabase.GUIDToAssetPath((string)state["guid"]!);
            if (path.Length == 0 || !AssetDatabase.AssetPathExists(path))
            {
                throw new ToolException(ToolErrorCodes.ObjectNotFound, "The script was deleted while the compilation went on.");
            }

            // A compilation that began before the request may have read older files: neither its errors nor its classes count.
            var requested = (long?)state["requested"];
            var last = CompilationLog.Last;
            var compiled = last != null && last.Number > (int)state["number"]! && (requested == null || last.Started.Ticks >= requested);
            if (compiled && last!.ErrorCount > 0)
            {
                throw ScriptTools.CompileErrors(last);
            }

            if (requested != null && !compiled)
            {
                return IsIdleTooLong(state)
                    ? throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        "The compilation did not start, or it was stopped. The component was not added.",
                        "Call recompile, then attach_script again.")
                    : false;
            }

            // A finished compilation is followed by a reload, and until then Unity knows only the class from before it. Without
            // a reload for a while, Unity has found the new assemblies equal to the old ones.
            if ((string?)state["domain"] == CompilationLog.DomainId && !IsIdleTooLong(state))
            {
                return false;
            }

            var type = ScriptTools.ScriptClass(path) ?? throw ScriptTools.NoClass(path);
            if (!ScriptTools.IsComponent(type))
            {
                throw ScriptTools.NotComponent(path, type);
            }

            var target = (string)state["target"]!;
            var go = SceneAccess.Editable(ctx, ctx.Objects.Resolve<GameObject>(target), target);
            result = ToolResult.Ok(ScriptTools.Attach(ctx, go, type, path));
            return true;
        }

        public void Cancel(JObject state)
        {
            // Unity cannot stop a compilation. It goes on, and nothing is added.
        }

        private static bool IsIdleTooLong(JObject state)
        {
            var now = DateTime.UtcNow;
            if (state["idleSince"] == null)
            {
                state["idleSince"] = now.Ticks;
            }

            return now.Ticks - (long)state["idleSince"]! > ScriptTools.IdleLimit.Ticks;
        }
    }
}
