using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.CodeExecution;
using UnityAiBridge.Server.Connection;

namespace UnityAiBridge.Server.Mcp;

/// <summary>
/// execute_csharp: the server compiles, the editor runs. The editor is asked first, so that nothing is compiled while the user
/// does not allow it, and it checks the access level again when the code comes.
/// </summary>
internal sealed class CodeTool
{
    internal const string Name = "execute_csharp";
    internal const string ReferencesPart = "get_compile_references";
    internal const string RunPart = "run_compiled_code";
    internal const int MaxCodeLength = 50_000;
    internal const int MaxDiagnostics = 20;

    private const int DefaultTimeoutMs = 60_000;
    private const int MinTimeoutMs = 1000;
    private const int MaxTimeoutMs = 600_000;

    private const string Description =
        "Runs C# code in the Unity editor, for what no other tool can do. The user has to turn on the access level CodeExecution for it, which is off by default. "
        + "'code' is the body of a method. It may begin with using directives and end with declarations of types; 'return' gives the result, and 'ctx' is the ToolContext "
        + "of the bridge, with ctx.Objects.Resolve<T>(id or path), ctx.Objects.GetId(object), ctx.Files.Backup(path), ctx.Files.RegisterCreated(path) and ctx.ReportChange. "
        + "System, System.Collections.Generic, System.Linq, UnityEngine, UnityEditor and UnityAiBridge.Sdk are imported, Object and Random are those of UnityEngine. "
        + "It is C# 9 without await. It runs on the main thread, in Edit and in Play Mode, with all rights of the editor: the other access levels do not limit it. "
        + "undo_operation, and the rollback after an exception, reach only what the code records with the class Undo (such as Undo.RegisterCreatedObjectUndo, Undo.RecordObject, "
        + "Undo.DestroyObjectImmediate) and files that it has passed to ctx.Files before the change. "
        + "An endless loop hangs the editor, and so does a modal window: nothing but the user can end them. "
        + "The answer has 'result', without it the code has returned null. Objects of Unity are given as id, name and type; long results are cut. "
        + "COMPILATION_FAILED gives 'diagnostics' with the lines of your code, and nothing was run then.";

    private readonly EditorConnection _connection;
    private readonly ScriptCompiler _compiler;
    private readonly ILogger _logger;

    // The last ones that an editor has sent.
    private volatile CompileReferences? _references;

    public CodeTool(EditorConnection connection, ScriptCompiler compiler, ILogger<CodeTool> logger)
    {
        _connection = connection;
        _compiler = compiler;
        _logger = logger;
    }

    public McpServerTool Create()
    {
        return McpServerTool.Create(ExecuteAsync, new McpServerToolCreateOptions
        {
            Name = Name,
            Description = Description,
            ReadOnly = false,
            Destructive = true,
            // The code can reach whatever the user can.
            OpenWorld = true
        });
    }

    private async Task<CallToolResult> ExecuteAsync(
        [Description("C# statements, up to 50000 characters")] string code,
        CancellationToken cancellationToken,
        [Description("How long to wait for the result, 1000 to 600000. The code is not stopped when the time is up: the answer is OUTCOME_UNKNOWN then")]
        int timeoutMs = DefaultTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > MaxCodeLength)
        {
            return Refuse($"'code' must have 1 to {MaxCodeLength} characters, got {code?.Length ?? 0}.", "Put a long program into a script of the project.");
        }

        if (timeoutMs is < MinTimeoutMs or > MaxTimeoutMs)
        {
            return Refuse($"'timeoutMs' must be from {MinTimeoutMs} to {MaxTimeoutMs}, got {timeoutMs}.", null);
        }

        var timeout = TimeSpan.FromMilliseconds(timeoutMs);
        var (references, refusal) = await GetReferencesAsync(timeout, cancellationToken);
        if (references == null)
        {
            return ToolResults.FromError(refusal!);
        }

        var clock = Stopwatch.StartNew();
        // Not on the thread that reads the messages of the client: it must hear a cancellation.
        var script = await Task.Run(() => _compiler.Compile(code, references, cancellationToken), cancellationToken);
        _logger.LogInformation(
            "C# code of {Length} characters is compiled with {References} assemblies in {Elapsed} ms: {Errors} errors",
            code.Length, references.Files.Count, clock.ElapsedMilliseconds, script.Errors.Count);
        if (script.Assembly == null)
        {
            return DescribeErrors(script.Errors);
        }

        var result = await _connection.CallAsync(
            RunPart,
            new JObject { ["assemblyBase64"] = Convert.ToBase64String(script.Assembly), ["source"] = code, ["version"] = references.Version },
            null, cancellationToken, timeout: timeout);
        if (result.Error?.Code == ErrorCodes.OutcomeUnknown)
        {
            result.Error.Hint = (result.Error.Hint == null ? "" : result.Error.Hint + " ")
                                + "get_editor_status tells whether the main thread responds. If it does not because the code never ends, only the user can end it, by closing the Unity process.";
        }

        return ToolResults.FromEditor(result, true, false, Name);
    }

    private async Task<(CompileReferences? References, ErrorInfo? Refusal)> GetReferencesAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var known = _references;
        var args = known == null ? new JObject() : new JObject { ["known"] = known.Version };
        var answer = await _connection.CallAsync(ReferencesPart, args, null, cancellationToken, timeout: timeout);
        if (!answer.Ok)
        {
            // Only a question was asked, and its request id leads to nothing that the agent has done.
            return (null, answer.Error?.Code is ErrorCodes.OutcomeUnknown or ErrorCodes.Timeout
                ? new ErrorInfo
                {
                    Code = ErrorCodes.Timeout,
                    Message = "The editor has not answered in time. The code was not run, nothing was changed.",
                    Hint = "Another command or a modal window may hold the editor: check get_editor_status."
                }
                : answer.Error);
        }

        var version = (string?)answer.Data?["version"] ?? "";
        if (answer.Data?["files"] is JArray files)
        {
            known = new CompileReferences(
                version, (string?)answer.Data["languageVersion"] ?? "", Strings(files), Strings(answer.Data["defines"] as JArray));
            _references = known;
        }

        return known?.Version == version
            ? (known, null)
            : (null, new ErrorInfo { Code = ErrorCodes.ToolFailed, Message = "The editor gave no list of its assemblies. The code was not run." });
    }

    private static List<string> Strings(JArray? array)
    {
        return array?.Select(t => (string?)t ?? "").Where(s => s.Length > 0).ToList() ?? [];
    }

    private static CallToolResult DescribeErrors(IReadOnlyList<CodeDiagnostic> errors)
    {
        var data = new JObject
        {
            ["diagnostics"] = new JArray(errors.Take(MaxDiagnostics).Select(e =>
            {
                var error = new JObject();
                if (e.Line != null)
                {
                    error["line"] = e.Line;
                    error["column"] = e.Column;
                }

                error["message"] = e.Message;
                return error;
            }))
        };
        if (errors.Count > MaxDiagnostics)
        {
            data["notShown"] = errors.Count - MaxDiagnostics;
        }

        return ToolResults.FromError(
            new ErrorInfo
            {
                Code = ErrorCodes.CompilationFailed,
                Message = $"The code has {errors.Count} {(errors.Count == 1 ? "error" : "errors")}. It was not run, nothing was changed."
            },
            data);
    }

    private static CallToolResult Refuse(string message, string? hint)
    {
        return ToolResults.FromError(new ErrorInfo { Code = ErrorCodes.InvalidArguments, Message = message + " Nothing was run.", Hint = hint });
    }
}
