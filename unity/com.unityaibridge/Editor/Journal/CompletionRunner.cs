#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// An operation that goes on after its tool has returned. Everything needed to finish it is here,
    /// because the domain may be reloaded before it ends.
    /// </summary>
    internal sealed class PendingOperation
    {
        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Tool { get; set; } = "";

        /// <summary>Of the tool. The tool itself may be gone after a reload.</summary>
        public AccessLevel Access { get; set; }

        /// <summary>Every attempt to finish the operation gets an Undo group.</summary>
        public bool UsesUndo { get; set; }

        /// <summary>The tool was called in Play Mode.</summary>
        public bool PlayMode { get; set; }

        /// <summary>The class that implements <see cref="IResumableCompletion"/>: full name, then the assembly.</summary>
        [JsonProperty(Required = Required.Always)]
        public string CompletionType { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public JObject State { get; set; } = new JObject();

        /// <summary>UTC. A clock that counts from the start of the domain would not survive the reload.</summary>
        public DateTime Deadline { get; set; }

        public long TimeoutMs { get; set; }

        /// <summary>The agent has cancelled it right before a reload, and the completion does not know yet.</summary>
        public bool CancelRequested { get; set; }
    }

    /// <summary>
    /// Keeps the operations that wait for their completion in SessionState, which survives domain reloads
    /// but not a restart of the editor, and asks their completions for the result. Main thread only.
    /// </summary>
    internal sealed class CompletionRunner
    {
        public const string DefaultKey = "UnityAiBridge.completions";

        private readonly string _key;
        private readonly Func<DateTime> _utcNow;
        private readonly Dictionary<string, PendingOperation> _pending;

        // Created once per domain, as the contract of IResumableCompletion says.
        private readonly Dictionary<string, IResumableCompletion> _completions =
            new Dictionary<string, IResumableCompletion>(StringComparer.Ordinal);

        /// <param name="sessionKey">The SessionState key of the list.</param>
        /// <param name="utcNow">The clock of the deadlines; the system one by default.</param>
        public CompletionRunner(string sessionKey, Func<DateTime>? utcNow = null)
        {
            _key = sessionKey;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _pending = Load();
        }

        /// <summary>The operations that wait, including those left by the domain before this one.</summary>
        public IReadOnlyList<PendingOperation> Pending => _pending.Values.ToList();

        /// <summary>The name by which <see cref="PendingOperation.CompletionType"/> finds the class after a reload.</summary>
        public static string NameOf(Type completionType)
        {
            // Without the version of the assembly: every compilation is free to change it.
            return $"{completionType.FullName}, {completionType.Assembly.GetName().Name}";
        }

        /// <summary>Starts waiting for the completion that a tool has returned.</summary>
        /// <exception cref="ToolException">The state is not a JSON object.</exception>
        /// <exception cref="JsonException">The state cannot be written as JSON.</exception>
        public PendingOperation Add(string requestId, string tool, AccessLevel access, bool usesUndo, bool playMode, PendingCompletion completion)
        {
            var state = ToolJson.ToToken(completion.State) as JObject
                        ?? throw new ToolException(
                            ErrorCodes.ToolFailed,
                            $"Tool '{tool}' gave CompleteWhen a state that is not an object: {completion.State.GetType().Name}.");
            var now = _utcNow();
            var operation = new PendingOperation
            {
                RequestId = requestId,
                Tool = tool,
                Access = access,
                UsesUndo = usesUndo,
                PlayMode = playMode,
                CompletionType = NameOf(completion.Type),
                State = state,
                Deadline = completion.Timeout < DateTime.MaxValue - now ? now + completion.Timeout : DateTime.MaxValue,
                TimeoutMs = (long)Math.Min(completion.Timeout.TotalMilliseconds, long.MaxValue / 2)
            };
            _pending[requestId] = operation;
            Save();
            return operation;
        }

        /// <summary>Lets the next domain cancel the operation.</summary>
        public void RememberCancel(PendingOperation operation)
        {
            operation.CancelRequested = true;
            Save();
        }

        /// <summary>Forgets the operation. Call when its outcome is in the journal.</summary>
        public void Remove(string requestId)
        {
            _completions.Remove(requestId);
            if (_pending.Remove(requestId))
            {
                Save();
            }
        }

        /// <summary>
        /// Asks the completion once, or cancels it. Every attempt has its own Undo group; a failed attempt is
        /// reverted, and what the attempts before it have changed stays.
        /// </summary>
        /// <param name="cancel">The agent has cancelled the operation.</param>
        /// <param name="result">Set when the operation has succeeded.</param>
        /// <param name="error">Set when it has failed, was cancelled or has run out of time.</param>
        /// <returns>False while the operation is still going on.</returns>
        public bool TryFinish(PendingOperation operation, ToolContext context, bool cancel, out ToolResult? result, out Exception? error)
        {
            result = null;
            error = null;
            IResumableCompletion completion;
            try
            {
                completion = GetCompletion(operation);
            }
            catch (ToolException e)
            {
                error = e;
                return true;
            }

            // Null in a context that is not of a command.
            using var prefabs = context.Prefabs as PrefabScope;
            // Only when the tool needs it: every new group ends the Undo step that the user is in.
            var scope = operation.UsesUndo ? UndoScope.Open(operation.Tool) : null;
            if (cancel)
            {
                error = Cancel(operation, completion, scope);
                return true;
            }

            try
            {
                var before = operation.State.ToString(Formatting.None);
                var finished = completion.TryComplete(context, operation.State, out result);
                // The contents are loaded for one attempt only: nobody knows when the next one comes.
                prefabs?.Save();
                prefabs?.Dispose();
                if (!finished)
                {
                    result = null;
                    scope?.Complete();
                    if (_utcNow() < operation.Deadline)
                    {
                        if (operation.State.ToString(Formatting.None) != before)
                        {
                            // The completion keeps its notes in the state. They must not be lost in a reload.
                            Save();
                        }

                        return false;
                    }

                    error = GiveUp(operation, completion);
                    return true;
                }

                result ??= ToolResult.Ok();
                if (result.Completion != null)
                {
                    throw new InvalidOperationException(
                        $"{completion.GetType().Name}.TryComplete returned CompleteWhen. A completion must return the final result.");
                }

                scope?.Complete();
            }
            catch (Exception e)
            {
                scope?.Rollback();
                result = null;
                error = e;
            }

            return true;
        }

        // Nobody asks the completion again, and cancel_operation does not know the operation any more. So it has to stop now
        // what it has begun: otherwise it would hold its place for ever, and the next call would be refused.
        private static ToolException GiveUp(PendingOperation operation, IResumableCompletion completion)
        {
            var failure = "";
            // A group of its own: what the attempts have changed stays also when the cancel fails.
            var scope = operation.UsesUndo ? UndoScope.Open(operation.Tool) : null;
            try
            {
                completion.Cancel(operation.State);
                scope?.Complete();
            }
            catch (ToolException e)
            {
                scope?.Complete();
                failure = " " + e.Message;
            }
            catch (Exception e)
            {
                scope?.Rollback();
                BridgeLog.Error($"Tool '{operation.Tool}' failed while it was being stopped after its time limit, request {operation.RequestId}.", e);
                failure = $" It could not stop its operation: {e.GetType().Name}: {e.Message}";
            }

            return new ToolException(
                ErrorCodes.ToolFailed,
                $"Tool '{operation.Tool}' did not finish in {operation.TimeoutMs / 1000} s, was told to stop and is not waited for any more.{failure} "
                + "What cannot be stopped, such as a compilation, may still be going on in the editor.",
                "Check the state of the editor with get_editor_status before you repeat the command.");
        }

        private static ToolException Cancel(PendingOperation operation, IResumableCompletion completion, UndoScope? scope)
        {
            try
            {
                completion.Cancel(operation.State);
                scope?.Complete();
                return new ToolException(ErrorCodes.Cancelled, $"Tool '{operation.Tool}' was cancelled.");
            }
            catch (ToolException e)
            {
                scope?.Complete();
                return new ToolException(ErrorCodes.Cancelled, $"Tool '{operation.Tool}' was cancelled. {e.Message}", e.Hint);
            }
            catch (Exception e)
            {
                scope?.Rollback();
                BridgeLog.Error($"Tool '{operation.Tool}' failed while it was being cancelled, request {operation.RequestId}.", e);
                return new ToolException(
                    ErrorCodes.Cancelled,
                    $"Tool '{operation.Tool}' was cancelled, but it could not stop its operation: {e.GetType().Name}: {e.Message}",
                    "The operation may still be going on in the editor. The stack trace is in the Unity console.");
            }
        }

        /// <exception cref="ToolException">The class is gone or cannot be used.</exception>
        private IResumableCompletion GetCompletion(PendingOperation operation)
        {
            if (_completions.TryGetValue(operation.RequestId, out var completion))
            {
                return completion;
            }

            var type = FindType(operation.CompletionType);
            try
            {
                completion = type != null && typeof(IResumableCompletion).IsAssignableFrom(type)
                    ? (IResumableCompletion)Activator.CreateInstance(type)
                    : null;
            }
            catch (Exception failure)
            {
                // The wrapper says nothing about the reason.
                var e = failure is TargetInvocationException { InnerException: { } inner } ? inner : failure;
                throw new ToolException(
                    ErrorCodes.ToolFailed,
                    $"Tool '{operation.Tool}' cannot be finished: {operation.CompletionType} was not created. {e.GetType().Name}: {e.Message}");
            }

            _completions[operation.RequestId] = completion ?? throw new ToolException(
                ErrorCodes.ToolFailed,
                $"Tool '{operation.Tool}' cannot be finished: its completion {operation.CompletionType} is gone after the script reload.",
                "The operation itself may have been done. Check the result in the editor.");
            return completion;
        }

        private static Type? FindType(string name)
        {
            var separator = name.LastIndexOf(", ", StringComparison.Ordinal);
            if (separator < 0)
            {
                return null;
            }

            // Not Type.GetType: it would look for the assembly on the disk, and script assemblies are not
            // where it looks.
            var typeName = name.Substring(0, separator);
            var assemblyName = name.Substring(separator + 2);
            return AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name == assemblyName)
                .Select(a => a.GetType(typeName, false))
                .FirstOrDefault(t => t != null);
        }

        private Dictionary<string, PendingOperation> Load()
        {
            var text = SessionState.GetString(_key, "");
            var pending = new Dictionary<string, PendingOperation>(StringComparer.Ordinal);
            if (text.Length == 0)
            {
                return pending;
            }

            try
            {
                var operations = JournalJson.Read<List<PendingOperation>>(text) ?? new List<PendingOperation>();
                if (operations.Contains(null!))
                {
                    throw new JsonSerializationException("An operation is null.");
                }

                foreach (var operation in operations)
                {
                    pending[operation.RequestId] = operation;
                }
            }
            catch (JsonException e)
            {
                // The journal still knows the commands, and they will count as interrupted.
                BridgeLog.Error($"The list of waiting operations in SessionState '{_key}' cannot be read and is dropped.", e);
                SessionState.EraseString(_key);
            }

            return pending;
        }

        private void Save()
        {
            if (_pending.Count == 0)
            {
                SessionState.EraseString(_key);
            }
            else
            {
                SessionState.SetString(_key, JournalJson.ToText(_pending.Values.ToList()));
            }
        }
    }
}
