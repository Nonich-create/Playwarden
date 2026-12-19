#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>
    /// Runs commands on the main thread, one at a time and in the order of their arrival, and sees to it
    /// that a request id is executed at most once and its outcome is kept.
    /// </summary>
    /// <remarks>
    /// The main thread never waits for a background one here, and the other way round. Time limits work
    /// while the main thread is busy. Every command gets exactly one answer.
    /// A command is in the journal from the moment before its tool is called. A tool that returns
    /// <see cref="ToolResult.CompleteWhen{T}"/> frees the queue: its operation is asked for the result
    /// in later updates, also after a domain reload.
    /// </remarks>
    internal sealed class MainThreadDispatcher
    {
        // While there is work, the editor is woken this often: the code of a tool after "await"
        // also waits for an update, and without focus the editor may not run one by itself.
        private const int PulseMs = 100;

        // A tool may report progress from a tight loop.
        private const int ProgressIntervalMs = 100;

        private readonly ToolInvoker _invoker;
        private readonly EditorStateTracker _state;
        private readonly CommandJournal _journal;
        private readonly CompletionRunner _completions;
        private readonly FileBackupService _files;
        private readonly IObjectResolver _objects;
        private readonly ITypeResolver _types = new TypeResolver();
        private readonly IPropertyAccessor _properties;
        private readonly IMemberAccessor _members;
        private readonly int _pollIntervalMs;
        private readonly int _takeOverGraceMs;
        private readonly Timer _pulse;

        // Guards the fields below and the answers: they are sent under it, so nothing follows the result of a command.
        private readonly object _gate = new object();
        private readonly List<Command> _queue = new List<Command>();

        // Commands that wait in the queue, run, or wait for their completion, by request id.
        private readonly Dictionary<string, Command> _live = new Dictionary<string, Command>(StringComparer.Ordinal);
        private bool _stopped;

        // Main thread only.
        private readonly List<Command> _waiting = new List<Command>();
        private readonly Stopwatch _sincePoll = new Stopwatch();
        private readonly Stopwatch _sinceTakeOver = new Stopwatch();
        private Command? _current;
        private bool _updating;

        /// <summary>Main thread. Takes over the commands that the domain before this one has left unfinished.</summary>
        /// <param name="pollIntervalMs">How often operations that outlive their tools are asked for the result.</param>
        /// <param name="takeOverGraceMs">
        /// How long an operation left by the domain before this one waits for somebody to ask about it before it may end.
        /// The client that has cancelled it during the reload must get the chance to say so.
        /// </param>
        public MainThreadDispatcher(
            ToolInvoker invoker,
            EditorStateTracker state,
            CommandJournal journal,
            CompletionRunner completions,
            FileBackupService files,
            int pollIntervalMs = PulseMs,
            int takeOverGraceMs = 0)
        {
            _invoker = invoker;
            _state = state;
            _journal = journal;
            _completions = completions;
            _files = files;
            _objects = new ObjectResolver(EditorSession.Id);
            _properties = new PropertyAccessor(_objects, _types);
            _members = new MemberAccessor(_objects);
            _pollIntervalMs = pollIntervalMs;
            _takeOverGraceMs = takeOverGraceMs;
            _pulse = new Timer(_ => _state.Wake(), null, Timeout.Infinite, Timeout.Infinite);
            TakeOver();
        }

        /// <summary>
        /// Any thread. Answers a call whose request id has been used before, whatever the call asks for now:
        /// an id stands for one execution.
        /// </summary>
        /// <returns>False when the id is new.</returns>
        public bool TryRepeat(string requestId, Action<BridgeMessage> send)
        {
            JournalEntry? saved;
            lock (_gate)
            {
                if (!IsRepeated(requestId, send, out saved))
                {
                    return false;
                }
            }

            if (saved != null)
            {
                send(Saved(saved));
            }

            return true;
        }

        /// <summary>Any thread.</summary>
        /// <param name="timeoutMs">Time for waiting and execution together.</param>
        /// <param name="send">Gets the progress and the answer on any thread, must not block.</param>
        public void Enqueue(string requestId, PreparedCall call, int timeoutMs, Action<BridgeMessage> send)
        {
            JournalEntry? saved;
            lock (_gate)
            {
                // Once more, under the lock: the command with this id may have finished since TryRepeat.
                if (!IsRepeated(requestId, send, out saved))
                {
                    var command = new Command(requestId, call, timeoutMs, send);
                    if (_stopped)
                    {
                        Answer(command, NotExecuted(_state.State));
                        return;
                    }

                    _live.Add(requestId, command);
                    _queue.Add(command);
                    command.Deadline = new Timer(_ => Expire(command), null, timeoutMs, Timeout.Infinite);
                    _pulse.Change(PulseMs, PulseMs);
                }
            }

            if (saved != null)
            {
                send(Saved(saved));
            }
            else
            {
                _state.Wake();
            }
        }

        /// <summary>
        /// Any thread. A command in the queue is dropped; a running one is asked to stop and decides itself;
        /// an operation that outlives its tool is cancelled through its completion in the next update.
        /// </summary>
        public void Cancel(string requestId)
        {
            Command? command;
            lock (_gate)
            {
                if (!_live.TryGetValue(requestId, out command))
                {
                    BridgeLog.Trace($"Request {requestId} is not cancelled: it neither waits nor runs.");
                    return;
                }

                if (_queue.Remove(command))
                {
                    Forget(command);
                    Answer(command, new ToolException(
                        ErrorCodes.Cancelled, $"Tool '{command.ToolName}' was cancelled before it started. Nothing was changed."));
                    return;
                }

                // Also for a running tool: it may be about to return a completion.
                command.CancelRequested = true;
            }

            BridgeLog.Trace($"Request {requestId} ('{command.ToolName}') is asked to stop.");
            // Cancelling runs callbacks that the tool has registered. They must not hold the thread
            // that reads the messages of the client.
            Task.Run(() => CancelExecution(command));
            _state.Wake();
        }

        /// <summary>
        /// Any thread. Tells what has become of a command. Whoever asks about a command that is not finished
        /// also gets its result when there is one, as if the command were theirs.
        /// </summary>
        public void Query(string requestId, Action<BridgeMessage> send)
        {
            JournalEntry? entry;
            lock (_gate)
            {
                if (_live.TryGetValue(requestId, out var command))
                {
                    send(new QueryResultMessage { RequestId = requestId, Status = command.Status });
                    if (command.Send == null || !command.Send.GetInvocationList().Contains(send))
                    {
                        command.Send += send;
                    }

                    return;
                }

                if (!_journal.TryGet(requestId, out entry))
                {
                    send(new QueryResultMessage { RequestId = requestId, Status = CommandStatus.NotReceived });
                    return;
                }
            }

            // Reading the journal is file I/O and stays out of the lock.
            send(new QueryResultMessage
            {
                RequestId = requestId,
                Status = entry.Status,
                Result = entry.IsFinished ? _journal.ReadResult(requestId) ?? Unreadable(entry) : null
            });
        }

        /// <summary>Call in every editor update.</summary>
        public void Update()
        {
            if (_updating)
            {
                // The tool itself runs editor updates, for example while it shows a modal window.
                return;
            }

            _updating = true;
            try
            {
                if (_current == null)
                {
                    // Not while a tool is in the middle of its work: an attempt has an Undo group of its own.
                    PollWaiting();
                }

                var command = _current ?? TakeNext();
                if (command == null || (command.Execution == null && !Start(command)))
                {
                    return;
                }

                // A tool that closes the editor has already caused Stop.
                if (_current != null && command.Execution!.IsCompleted)
                {
                    Finish(command);
                }
            }
            finally
            {
                _updating = false;
            }
        }

        /// <summary>
        /// Main thread, before the domain is unloaded. Tells the senders what has become of their commands.
        /// </summary>
        /// <param name="state">Why it stops: <see cref="EditorState.Reloading"/> or <see cref="EditorState.ShuttingDown"/>.</param>
        public void Stop(EditorState state)
        {
            var interrupted = _current;
            _current = null;
            var waiting = _waiting.ToList();
            _waiting.Clear();
            lock (_gate)
            {
                _stopped = true;
                _pulse.Dispose();
                if (interrupted != null)
                {
                    Answer(interrupted, Interrupted(interrupted, state));
                }

                foreach (var command in _queue)
                {
                    Answer(command, NotExecuted(state));
                }

                foreach (var command in waiting)
                {
                    command.Deadline?.Dispose();
                    if (state != EditorState.Reloading)
                    {
                        // The list of waiting operations does not outlive the editor.
                        Answer(command, Interrupted(command, state));
                    }

                    // Before a reload nothing is sent: the operation goes on in the next domain,
                    // and the client learns its fate there.
                    else if (command.CancelRequested)
                    {
                        // There was no update to do it in, and the client will not say it again.
                        _completions.RememberCancel(command.Pending!);
                    }
                }

                _queue.Clear();
                _live.Clear();
            }

            if (waiting.Count > 0)
            {
                BridgeLog.Trace($"{waiting.Count} operations were waiting for their completion: {Describe(state)}.");
            }

            if (interrupted != null)
            {
                // The journal keeps it as "Running", and the next domain turns that into "Interrupted".
                BridgeLog.Trace($"Request {interrupted.RequestId} ('{interrupted.ToolName}') is interrupted: {Describe(state)}.");
                // Background work that goes on would hold the domain.
                CancelExecution(interrupted);
                // Half of the work is not saved. Unloaded contents do not stay behind in the next domain.
                interrupted.Prefabs?.Dispose();
                // Its tool will not write any more, and after the reload the user may have written.
                _files.RecordOutcome(interrupted.RequestId);
            }
        }

        // What the domain before this one, or the editor before this one, has left unfinished.
        private void TakeOver()
        {
            var pending = _completions.Pending.ToDictionary(p => p.RequestId, StringComparer.Ordinal);
            var interrupted = new List<string>();
            foreach (var entry in _journal.Entries.Where(e => !e.IsFinished))
            {
                if (pending.TryGetValue(entry.RequestId, out var operation))
                {
                    pending.Remove(entry.RequestId);
                    var command = new Command(operation);
                    _waiting.Add(command);
                    lock (_gate)
                    {
                        _live.Add(command.RequestId, command);
                    }

                    continue;
                }

                // The tool was running when the domain was unloaded, or the editor was closed while the operation
                // was waiting. Nothing can tell how far it got.
                var reason = entry.EditorSessionId == _journal.EditorSessionId
                    ? "by a script reload"
                    : "when the editor was closed or crashed";
                var error = new ToolException(
                    ErrorCodes.OutcomeUnknown,
                    $"Tool '{entry.Tool}' was interrupted {reason}. A part of its work may be done.",
                    "Check what the command has changed before you repeat it.");
                _journal.Finish(
                    entry.RequestId, CommandStatus.Interrupted,
                    ResultMessages.Failure(entry.RequestId, entry.Tool, entry.PlayMode, error, default), false);
                interrupted.Add(entry.RequestId);
            }

            foreach (var requestId in pending.Keys)
            {
                // The journal does not know it, or knows it as finished.
                _completions.Remove(requestId);
            }

            if (_waiting.Count > 0)
            {
                _pulse.Change(PulseMs, PulseMs);
            }

            if (interrupted.Count > 0 || _waiting.Count > 0 || pending.Count > 0)
            {
                BridgeLog.Trace(
                    "Unfinished commands of the previous domain. "
                    + $"Go on waiting for their completion: {List(_waiting.Select(c => c.RequestId))}. "
                    + $"Interrupted: {List(interrupted)}. "
                    + $"Waiting operations dropped because the journal does not know them as unfinished: {List(pending.Keys)}.");
            }
        }

        private static string List(IEnumerable<string> requestIds)
        {
            var text = string.Join(", ", requestIds);
            return text.Length == 0 ? "none" : text;
        }

        // Needs the lock. True when the id has been used: the sender is served here, or "saved" is set
        // and the answer has to be read from the journal without the lock.
        private bool IsRepeated(string requestId, Action<BridgeMessage> send, out JournalEntry? saved)
        {
            saved = null;
            if (!_live.TryGetValue(requestId, out var same))
            {
                return _journal.TryGet(requestId, out saved);
            }

            // The second sender gets the result of the first one.
            if (same.Expired)
            {
                send(Failure(same, StillRunning(same)));
            }
            else
            {
                same.Send += send;
            }

            return true;
        }

        // Does file I/O: call it without the lock.
        private ResultMessage Saved(JournalEntry entry)
        {
            BridgeLog.Trace($"Request {entry.RequestId} ('{entry.Tool}') is repeated and not executed again: it is {entry.Status}.");
            if (entry.IsFinished)
            {
                return _journal.ReadResult(entry.RequestId) ?? Unreadable(entry);
            }

            // The journal knows it and this dispatcher does not: the bridge was stopped while the command was going on.
            return ResultMessages.Failure(
                entry.RequestId, entry.Tool, entry.PlayMode,
                new ToolException(
                    ErrorCodes.OutcomeUnknown,
                    $"Tool '{entry.Tool}' has started, and its result is not known yet.",
                    $"Do not repeat the command. Ask for its result with get_operation, request {entry.RequestId}."),
                default);
        }

        private static ResultMessage Unreadable(JournalEntry entry)
        {
            return ResultMessages.Failure(
                entry.RequestId, entry.Tool, entry.PlayMode,
                new ToolException(
                    ErrorCodes.OutcomeUnknown,
                    $"Tool '{entry.Tool}' has finished as {entry.Status}, but its result cannot be read from the journal.",
                    "Do not repeat a command that changes something. Check its result in the editor."),
                default);
        }

        private Command? TakeNext()
        {
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    return null;
                }

                var command = _queue[0];
                _queue.RemoveAt(0);
                command.Status = CommandStatus.Running;
                return command;
            }
        }

        // False when the tool was not called.
        private bool Start(Command command)
        {
            var tool = command.Call!.Tool;
            _current = command;
            _state.SetExecuting(true);
            command.PlayMode = _state.IsPlaying;

            // A tool that changes nothing gets no group: agents read often, and every new group ends
            // the Undo step that the user is in.
            command.Scope = tool.UsesUndo ? UndoScope.Open(tool.Name) : null;
            try
            {
                // On the disk before the call: whatever happens to the editor from here on,
                // the id is known as used.
                _journal.Start(command.RequestId, tool.Name, command.Call.Args, command.PlayMode, command.Scope?.Group, tool.Access);
            }
            catch (Exception e)
            {
                // Whatever the reason: without the record the tool is not called.
                CloseScope(command);
                BridgeLog.Error($"Tool '{tool.Name}' was not started, request {command.RequestId}: the command journal {_journal.FilePath} cannot be written.", e);
                Refuse(command, new ToolException(
                    ErrorCodes.ToolFailed,
                    $"Tool '{tool.Name}' was not started: the command journal of the bridge cannot be written. {e.Message} Nothing was changed.",
                    "Check the free disk space and the access to the Library folder of the project, then repeat the command."));
                return false;
            }

            command.Execution = _invoker.InvokeAsync(command.Call, CreateContext(command));
            if (!command.Execution.IsCompleted)
            {
                command.Scope?.Share();
            }

            return true;
        }

        private ToolContext CreateContext(Command command)
        {
            var files = _files.For(command.RequestId);
            command.Prefabs = new PrefabScope(command.RequestId, files, level => Demand(command, level));
            return new ToolContext(
                command.RequestId, _objects, _properties, _types, files,
                (value, text) => ReportProgress(command, value, text),
                command.Cancellation.Token,
                level => Demand(command, level),
                command.Prefabs,
                _members);
        }

        private void Demand(Command command, AccessLevel level)
        {
            if (command.Access == AccessLevel.ReadOnly && level != AccessLevel.ReadOnly)
            {
                // Its changes would not be reverted after a failure, and the agent was told that there are none.
                throw new InvalidOperationException($"Tool '{command.ToolName}' is declared ReadOnly and cannot demand the access level '{level}'.");
            }

            _invoker.Demand(command.ToolName, level);
            _journal.AddDemanded(command.RequestId, level);
        }

        // The tool has returned.
        private void Finish(Command command)
        {
            ToolResult? result = null;
            Exception? error = null;
            try
            {
                result = command.Execution!.GetAwaiter().GetResult();
                command.Prefabs!.Save();
                command.Prefabs.Dispose();
            }
            catch (Exception e)
            {
                error = e;
            }

            if (result?.Completion != null)
            {
                try
                {
                    BeginWaiting(command, result.Completion);
                    return;
                }
                catch (Exception e)
                {
                    error = e;
                }
            }

            var message = error == null ? TryDescribe(command, result!, out error) : null;
            var rolledBack = false;
            var filesRestored = false;
            if (message == null)
            {
                message = ResultMessages.Failure(
                    command.RequestId, command.ToolName, command.PlayMode, error!, command.Cancellation.Token);
                rolledBack = Revert(command, message.Error!, out filesRestored);
                // After the rollback, which works on the contents too.
                command.Prefabs!.Dispose();
            }
            else
            {
                CloseScope(command);
            }

            Conclude(command, message, rolledBack);
            if (filesRestored)
            {
                // The editor must learn that the files are back, and without focus it does not look by itself.
                AssetDatabase.Refresh();
            }
        }

        // Null and the error when the result cannot be written as JSON.
        private static ResultMessage? TryDescribe(Command command, ToolResult result, out Exception? error)
        {
            try
            {
                error = null;
                return ResultMessages.Success(command.RequestId, command.Access, command.UsesUndo, command.PlayMode, result);
            }
            catch (Exception e)
            {
                error = e;
                return null;
            }
        }

        // Brings the editor back to where it was before a failed tool, as far as that is possible.
        // True when the changes that the tool has recorded are reverted.
        private bool Revert(Command command, ErrorInfo error, out bool filesRestored)
        {
            filesRestored = false;
            if (command.Access == AccessLevel.ReadOnly)
            {
                return false;
            }

            if (command.Scope != null && !command.Scope.Rollback())
            {
                BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') failed and is not rolled back: "
                                + $"other changes were recorded after Undo group {command.Scope.Group} was opened.");
                TellKept(error, command.RequestId,
                    "The changes that the tool made before the failure are kept: other changes were made "
                    + "in the editor at the same time, and undoing the tool would undo them too.");
                return false;
            }

            try
            {
                filesRestored = _files.Restore(command.RequestId).Count > 0;
                return true;
            }
            catch (Exception e)
            {
                // Whatever it is: the command has to end, and its sender has to learn what is left.
                // Some of the files may be back all the same.
                filesRestored = true;
                BridgeLog.Error($"Files changed by tool '{command.ToolName}' were not restored after its failure, request {command.RequestId}.", e);
                error.Message += " Files that the tool has changed are not restored. "
                                 + (e is IOException ? e.Message : $"{e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        // The operation has failed, has run out of time or was cancelled after its tool had returned. Nothing is reverted:
        // others may have worked in the editor meanwhile.
        private void TellEarlierChanges(Command command, ErrorInfo error)
        {
            if (command.Access == AccessLevel.ReadOnly)
            {
                return;
            }

            bool kept;
            try
            {
                kept = OperationUndo.HasChanges(_journal, _files, command.RequestId);
            }
            catch (Exception e)
            {
                // Whatever it is: the command has to end. Something is there when its list cannot be read.
                BridgeLog.Error($"The changes of tool '{command.ToolName}' cannot be listed, request {command.RequestId}.", e);
                kept = true;
            }

            if (kept)
            {
                TellKept(error, command.RequestId, "What the tool had changed before that is kept.");
            }
        }

        private static void TellKept(ErrorInfo error, string requestId, string what)
        {
            error.Message += " " + what;
            error.Hint = (error.Hint == null ? "" : error.Hint + " ")
                         + $"Check the scene. undo_operation for request {requestId} reverts what is kept "
                         + "together with everything that was done after it.";
        }

        private static void CloseScope(Command command)
        {
            try
            {
                command.Scope?.Complete();
            }
            catch (Exception e)
            {
                // The tool has done its work; a fault of the Undo system must not turn that into a failure.
                BridgeLog.Error($"The Undo group of tool '{command.ToolName}' was not closed, request {command.RequestId}.", e);
            }
        }

        // The tool has returned, and its operation goes on.
        private void BeginWaiting(Command command, PendingCompletion completion)
        {
            var pending = _completions.Add(command.RequestId, command.ToolName, command.Access, command.UsesUndo, command.PlayMode, completion);
            CloseScope(command);
            _journal.Wait(command.RequestId, pending.CompletionType, pending.Deadline);
            _waiting.Add(command);
            lock (_gate)
            {
                command.Pending = pending;
                command.Status = CommandStatus.Waiting;
            }

            ReleaseCurrent();
            BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') waits for {pending.CompletionType} "
                            + $"until {pending.Deadline:O}.");
            _state.Wake();
        }

        private void PollWaiting()
        {
            if (_waiting.Count == 0 || (_sincePoll.IsRunning && _sincePoll.ElapsedMilliseconds < _pollIntervalMs))
            {
                return;
            }

            _sincePoll.Restart();
            _sinceTakeOver.Start();
            foreach (var command in _waiting.ToArray())
            {
                bool cancel;
                bool isAwaited;
                lock (_gate)
                {
                    cancel = command.CancelRequested;
                    isAwaited = command.Call != null || command.Send != null;
                }

                if (!cancel && !isAwaited && _sinceTakeOver.ElapsedMilliseconds < _takeOverGraceMs)
                {
                    continue;
                }

                if (!_completions.TryFinish(command.Pending!, CreateContext(command), cancel, out var result, out var error))
                {
                    continue;
                }

                if (_stopped)
                {
                    // The completion itself has stopped the bridge, for example by closing the editor.
                    return;
                }

                var message = error == null ? TryDescribe(command, result!, out error) : null;
                if (message == null)
                {
                    message = ResultMessages.Failure(
                        command.RequestId, command.ToolName, command.PlayMode, error!, command.Cancellation.Token);
                    TellEarlierChanges(command, message.Error!);
                }

                _waiting.Remove(command);
                Conclude(command, message, false);
            }
        }

        // The one place where a started command ends: its outcome goes to the journal and to those who wait for it.
        private void Conclude(Command command, ResultMessage message, bool rolledBack)
        {
            var status = message.Ok ? CommandStatus.Succeeded
                : message.Error?.Code == ErrorCodes.Cancelled ? CommandStatus.Cancelled
                : CommandStatus.Failed;

            // After a rollback there are no files left to look at.
            _files.RecordOutcome(command.RequestId);

            // The journal before the answer: once the id is forgotten here, only the journal stands between
            // a repeated request and a second execution.
            _journal.Finish(command.RequestId, status, message, rolledBack);
            if (command.Pending != null)
            {
                _completions.Remove(command.RequestId);
            }

            if (_current == command)
            {
                // Before the answer: whoever has got it may ask for the state at once.
                ReleaseCurrent();
            }

            bool heard;
            lock (_gate)
            {
                Forget(command);
                heard = command.Send != null;
                Answer(command, message);
            }

            if (!heard)
            {
                // Its sender has the "still running" answer or is gone. The result is in the journal.
                BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') finished with nobody waiting for the answer: {status}.");
            }

            // For the next command, and for what the tool has left to the next update, such as a change of the play mode.
            _state.Wake();
        }

        // The next command may start. The editor counts as executing while there is one.
        private void ReleaseCurrent()
        {
            _current = null;
            bool more;
            lock (_gate)
            {
                more = _queue.Count > 0;
            }

            _state.SetExecuting(more);
        }

        // The tool was not called.
        private void Refuse(Command command, ToolException error)
        {
            ReleaseCurrent();
            lock (_gate)
            {
                Forget(command);
                Answer(command, error);
            }

            _state.Wake();
        }

        private void ReportProgress(Command command, float value, string? text)
        {
            lock (_gate)
            {
                // Nobody waits any more: never after the answer.
                if (command.Send == null
                    || (command.SinceProgress != null && command.SinceProgress.ElapsedMilliseconds < ProgressIntervalMs))
                {
                    return;
                }

                command.SinceProgress = Stopwatch.StartNew();
                command.Send(new ProgressMessage { RequestId = command.RequestId, Value = value, Message = text });
            }
        }

        // Runs on a background thread, so it works while the main thread is busy.
        private void Expire(Command command)
        {
            lock (_gate)
            {
                // The timer may fire while the command is being answered.
                if (command.Expired || !_live.TryGetValue(command.RequestId, out var live) || live != command)
                {
                    return;
                }

                command.Expired = true;
                if (_queue.Remove(command))
                {
                    Forget(command);
                    Answer(command, new ToolException(
                        ErrorCodes.Timeout,
                        $"Tool '{command.ToolName}' waited for {command.TimeoutMs} ms and was not started. Nothing was changed.",
                        "Another command or a modal window may hold the editor: check get_editor_status."));
                }
                else
                {
                    Answer(command, StillRunning(command));
                }
            }

            BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') did not finish in {command.TimeoutMs} ms, "
                            + $"the main thread has been busy for {_state.MainThreadLagMs} ms.");
        }

        // Needs the lock.
        private void Answer(Command command, ToolException error)
        {
            Answer(command, Failure(command, error));
        }

        // Needs the lock. Does nothing when nobody waits for the answer.
        private static void Answer(Command command, ResultMessage message)
        {
            command.Deadline?.Dispose();
            var send = command.Send;
            command.Send = null;
            send?.Invoke(message);
        }

        private ResultMessage Failure(Command command, ToolException error)
        {
            return ResultMessages.Failure(command.RequestId, command.ToolName, _state.IsPlaying, error, CancellationToken.None);
        }

        // Needs the lock.
        private void Forget(Command command)
        {
            _live.Remove(command.RequestId);
            if (_live.Count == 0 && !_stopped)
            {
                _pulse.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private static void CancelExecution(Command command)
        {
            try
            {
                command.Cancellation.Cancel();
            }
            catch (Exception e)
            {
                BridgeLog.Error($"Tool '{command.ToolName}' failed while it was being cancelled, request {command.RequestId}.", e);
            }
        }

        private static ToolException StillRunning(Command command)
        {
            return new ToolException(
                ErrorCodes.OutcomeUnknown,
                command.TimeoutMs > 0
                    ? $"Tool '{command.ToolName}' started but did not finish in {command.TimeoutMs} ms. It is still running."
                    : $"Tool '{command.ToolName}' has started and is still running.",
                $"Do not repeat the command. Ask for its result with get_operation, request {command.RequestId}.");
        }

        private static ToolException Interrupted(Command command, EditorState state)
        {
            return new ToolException(
                ErrorCodes.OutcomeUnknown,
                $"Tool '{command.ToolName}' was interrupted: {Describe(state)}. A part of its work may be done.",
                "Check the result before you repeat the command.");
        }

        private static ToolException NotExecuted(EditorState state)
        {
            return new ToolException(
                ErrorCodes.WrongEditorState,
                $"The command was not started: {Describe(state)}. Nothing was changed.",
                state == EditorState.Reloading ? "Repeat the command, it will wait for the editor." : null);
        }

        private static string Describe(EditorState state)
        {
            return state == EditorState.Reloading ? "the editor reloads scripts" : "the editor is closing";
        }

        private sealed class Command
        {
            public Command(string requestId, PreparedCall call, int timeoutMs, Action<BridgeMessage> send)
            {
                RequestId = requestId;
                Call = call;
                ToolName = call.Tool.Name;
                Access = call.Tool.Access;
                UsesUndo = call.Tool.UsesUndo;
                TimeoutMs = timeoutMs;
                Send = send;
            }

            /// <summary>An operation that the domain before this one has left waiting for its completion.</summary>
            public Command(PendingOperation pending)
            {
                RequestId = pending.RequestId;
                ToolName = pending.Tool;
                Access = pending.Access;
                UsesUndo = pending.UsesUndo;
                PlayMode = pending.PlayMode;
                Pending = pending;
                Status = CommandStatus.Waiting;
                CancelRequested = pending.CancelRequested;
                // Whoever sent it is gone, and so is the time limit of the call.
                Expired = true;
            }

            public string RequestId { get; }

            /// <summary>Null for an operation taken over from the domain before this one: its tool may be gone.</summary>
            public PreparedCall? Call { get; }

            public string ToolName { get; }

            public AccessLevel Access { get; }

            public bool UsesUndo { get; }

            /// <summary>The time limit of the call, 0 when it is not known any more.</summary>
            public int TimeoutMs { get; }

            // Never disposed: it has no timer, and a late cancellation must not fail.
            public CancellationTokenSource Cancellation { get; } = new CancellationTokenSource();

            /// <summary>Those who wait for the answer; null when there is nobody. Needs the lock.</summary>
            public Action<BridgeMessage>? Send { get; set; }

            public Timer? Deadline { get; set; }

            /// <summary>
            /// The time limit of the call has passed, and its sender has the "still running" answer. Needs the lock.
            /// </summary>
            public bool Expired { get; set; }

            /// <summary>Needs the lock.</summary>
            public bool CancelRequested { get; set; }

            /// <summary>Queued, Running or Waiting. Needs the lock.</summary>
            public CommandStatus Status { get; set; } = CommandStatus.Queued;

            /// <summary>Time since the last progress message, null before the first one.</summary>
            public Stopwatch? SinceProgress { get; set; }

            public bool PlayMode { get; set; }

            public Task<ToolResult>? Execution { get; set; }

            /// <summary>The Undo group of the call; null for a tool that records nothing for Undo.</summary>
            public UndoScope? Scope { get; set; }

            /// <summary>The prefab files that the running tool, or the present attempt to finish its operation, changes.</summary>
            public PrefabScope? Prefabs { get; set; }

            /// <summary>Set when the tool has returned and its operation goes on.</summary>
            public PendingOperation? Pending { get; set; }
        }
    }
}
