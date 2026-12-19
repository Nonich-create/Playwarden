#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Editor.BuiltinTools
{
    /// <summary>What the server needs to compile code for this editor.</summary>
    internal sealed class CompileReferences
    {
        /// <summary>Changes with every script reload and with every further assembly.</summary>
        public string Version { get; set; } = "";

        /// <summary>The C# version of this Unity.</summary>
        public string? LanguageVersion { get; set; }

        /// <summary>Full paths of assemblies; null, as the other lists, when the server has them already.</summary>
        public IReadOnlyList<string>? Files { get; set; }

        /// <summary>The symbols with which Unity compiles the scripts of the editor.</summary>
        public IReadOnlyList<string>? Defines { get; set; }
    }

    internal sealed class CodeAnswer
    {
        /// <summary>What the code has returned; left out for null.</summary>
        public JToken? Result { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>
    /// The part of the editor in execute_csharp: the server compiles the code and the editor runs it. Nothing here keeps the code from
    /// anything: it works with all rights of the editor, and the only guard is the access level, which is off until the user turns it on.
    /// </summary>
    internal static class CodeTools
    {
        public const string ServerTool = "execute_csharp";

        /// <summary>The server gives the code this name, and stack traces show it.</summary>
        public const string FileName = "execute_csharp.cs";

        /// <summary>The class and the method into which the server puts the code.</summary>
        public const string ClassName = "AgentCode";

        public const string MethodName = "Run";

        /// <summary>
        /// The longest text, in characters: the limit of the server. A longer one would be replaced by a note in the journal, and the user could not
        /// read what has run.
        /// </summary>
        public const int MaxSource = 50_000;

        // Unity 6 compiles scripts as C# 9.
        private const string Language = "9.0";

        // What scripts of a project can use too. The folder of Mono has much more, and some of it hides types of the packages.
        private static readonly string[] Framework =
        {
            "Microsoft.CSharp", "System", "System.ComponentModel.Composition", "System.Core", "System.Data", "System.Drawing", "System.IO.Compression",
            "System.IO.Compression.FileSystem", "System.Net.Http", "System.Numerics", "System.Numerics.Vectors", "System.Runtime.Serialization",
            "System.Transactions", "System.Xml", "System.Xml.Linq"
        };

        private const int MaxItems = 1000;
        private const int MaxDepth = 4;
        private const int MaxCauses = 3;
        private const int MaxMessage = 4000;

        // Loaded code refers to this domain and not to the next one.
        private static readonly string Domain = Guid.NewGuid().ToString("N");

        [BridgeTool(
            "get_compile_references",
            "The assemblies and the settings with which the server compiles C# code for this editor.",
            Category = "Code", Access = AccessLevel.ReadOnly, AllowInBatch = false)]
        [ServerPart(ServerTool, AccessLevel.CodeExecution)]
        public static CompileReferences GetCompileReferences(
            [ToolParam("The version that the server has: the lists are left out when it is the present one.")] string? known = null)
        {
            var files = FindAssemblies();
            var defines = EditorUserBuildSettings.activeScriptCompilationDefines;
            var version = $"{Domain}:{Hash(files.Concat(defines))}";
            return version == known
                ? new CompileReferences { Version = version }
                : new CompileReferences { Version = version, LanguageVersion = Language, Files = files, Defines = defines };
        }

        [BridgeTool(
            "run_compiled_code",
            "Runs C# code that the server has compiled for this editor.",
            Category = "Code", Access = AccessLevel.CodeExecution, Destructive = true, AllowInBatch = false)]
        [ServerPart(ServerTool, AccessLevel.CodeExecution)]
        public static CodeAnswer RunCompiledCode(
            ToolContext context,
            [NotInJournal, ToolParam("The assembly with the class and the method that the server makes.")] string assemblyBase64,
            [ToolParam("The text of the code, for the journal and the log.")] string source,
            [ToolParam("The version of the references with which it was compiled.")] string? version = null)
        {
            if (string.IsNullOrWhiteSpace(source) || source.Length > MaxSource)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    string.IsNullOrWhiteSpace(source)
                        ? "The text of the code is missing, so the user could not see what runs. The code was not run, nothing was changed."
                        : $"The code has {source.Length} characters, the most is {MaxSource}: a longer text is not kept for the user. The code was not run, nothing was changed.",
                    "Run it in several smaller calls.");
            }

            if (version != null && !version.StartsWith(Domain + ":", StringComparison.Ordinal))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The editor has reloaded its scripts since the code was compiled. The code was not run, nothing was changed.",
                    "Repeat the call: the code is compiled anew.");
            }

            var run = Load(assemblyBase64);
            // The text is in the journal too. Here it is readable as it is, next to the messages of Unity.
            BridgeLog.Trace($"Request {context.RequestId} runs C# code in {(EditorApplication.isPlaying ? "Play" : "Edit")} Mode:\n{source}");
            var clock = Stopwatch.StartNew();
            try
            {
                var value = run(context);
                // Inside too: a query of Linq runs only when it is read.
                var json = new MemberJson(context.Objects, MaxItems, MemberJson.MaxLength, "Return only what you need.");
                var answer = new CodeAnswer { Result = value == null ? null : json.Convert(value, MaxDepth), Note = json.Notes };
                if (EditorApplication.isPlaying)
                {
                    answer.Note = (answer.Note == null ? "" : answer.Note + " ")
                                  + "The code ran in Play Mode: what it changed in the scene is lost when Play Mode ends, files and assets keep their changes.";
                }

                BridgeLog.Trace($"Request {context.RequestId}: the C# code has ended in {clock.ElapsedMilliseconds} ms and returned "
                                + $"{(value == null ? "null" : value.GetType().FullName)}.");
                return answer;
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // Whatever the code has done wrong.
                BridgeLog.Trace($"Request {context.RequestId}: the C# code has failed after {clock.ElapsedMilliseconds} ms.\n{e}");
                throw Describe(e);
            }
        }

        /// <summary>
        /// The assemblies that this domain has loaded from files, one for a name. Assemblies of the framework that are not loaded yet
        /// are there too: the loaded ones refer to them.
        /// </summary>
        internal static IReadOnlyList<string> FindAssemblies()
        {
            var byName = new SortedDictionary<string, (Version? Version, string Path)>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                // Code of earlier calls has no file.
                if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location) || !File.Exists(assembly.Location))
                {
                    continue;
                }

                var name = assembly.GetName();
                if (!byName.TryGetValue(name.Name, out var same) || same.Version < name.Version)
                {
                    byName[name.Name] = (name.Version, Path.GetFullPath(assembly.Location));
                }
            }

            var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            var facades = Path.Combine(framework, "Facades");
            foreach (var file in Framework.Select(n => Path.Combine(framework, n + ".dll"))
                         .Concat(Directory.Exists(facades) ? Directory.GetFiles(facades, "*.dll") : Array.Empty<string>()))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!byName.ContainsKey(name) && File.Exists(file))
                {
                    byName.Add(name, (null, file));
                }
            }

            return byName.Values.Select(f => f.Path).ToList();
        }

        private static Func<ToolContext, object?> Load(string assemblyBase64)
        {
            try
            {
                var method = Assembly.Load(Convert.FromBase64String(assemblyBase64)).GetType(ClassName, true)
                                 .GetMethod(MethodName, BindingFlags.Static | BindingFlags.Public)
                             ?? throw new MissingMethodException(ClassName, MethodName);
                return (Func<ToolContext, object?>)Delegate.CreateDelegate(typeof(Func<ToolContext, object?>), method);
            }
            catch (Exception e) when (e is FormatException || e is BadImageFormatException || e is TypeLoadException || e is MissingMethodException
                                      || e is TargetParameterCountException || e is ArgumentException || e is IOException)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The compiled code cannot be loaded: {e.Message} It was not run, nothing was changed.");
            }
        }

        private static ToolException Describe(Exception e)
        {
            var line = LineOf(e);
            var place = line != null ? $"The code failed at line {line}" : "The code failed";
            const string hint = "Undo reverts only what the code has recorded with the class Undo, and files only after ctx.Files.Backup or RegisterCreated. "
                                + "Whatever else it had changed stays: look at the project before you run it again.";
            if (e is ToolException refused)
            {
                return new ToolException(refused.Code, $"{place}: {refused.Message}", refused.Hint == null ? hint : refused.Hint + " " + hint);
            }

            var causes = new List<string>();
            for (Exception? cause = e; cause != null && causes.Count < MaxCauses; cause = cause.InnerException)
            {
                causes.Add($"{cause.GetType().Name}: {cause.Message}");
            }

            var message = string.Join(" ---> ", causes);
            return new ToolException(
                ToolErrorCodes.ToolFailed, $"{place}: {(message.Length > MaxMessage ? message.Substring(0, MaxMessage) + "..." : message)}", hint);
        }

        // The innermost place in the code of the agent; null when the failure is not in it, such as a member that does not exist.
        private static int? LineOf(Exception e)
        {
            for (Exception? cause = e; cause != null; cause = cause.InnerException)
            {
                var frame = new StackTrace(cause, true).GetFrames()?.FirstOrDefault(f => f.GetFileName()?.EndsWith(FileName, StringComparison.Ordinal) == true);
                if (frame != null && frame.GetFileLineNumber() > 0)
                {
                    return frame.GetFileLineNumber();
                }
            }

            return null;
        }

        private static string Hash(IEnumerable<string> lines)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", lines))), 0, 8).Replace("-", "");
            }
        }
    }
}
