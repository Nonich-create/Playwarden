#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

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
        private readonly ChangeRecorder? _changes;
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
        private readonly Stopwatch _sinceTakeOver = new Stopwatch();
        private Command? _current;
        private bool _updating;

        // The last command or attempt with changes to record was an attempt to finish an operation.
        private bool _attemptWasLast;

        /// <summary>Main thread. Takes over the commands that the domain before this one has left unfinished.</summary>
        /// <param name="pollIntervalMs">How often operations that outlive their tools are asked for the result.</param>
        /// <param name="takeOverGraceMs">
        /// How long an operation left by the domain before this one waits for somebody to ask about it before it may end.
        /// The client that has cancelled it during the reload must get the chance to say so.
        /// </param>
        /// <param name="changes">
        /// Writes what the commands have changed into the journal. A command that changes something does not start while the record
        /// of the one before it waits for the events of Unity. Null: nothing is recorded.
        /// </param>
        public MainThreadDispatcher(
            ToolInvoker invoker,
            EditorStateTracker state,
            CommandJournal journal,
            CompletionRunner completions,
            FileBackupService files,
            int pollIntervalMs = PulseMs,
            int takeOverGraceMs = 0,
            ChangeRecorder? changes = null)
        {
            _invoker = invoker;
            _state = state;
            _journal = journal;
            _completions = completions;
            _files = files;
            _changes = changes;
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
        /// <param name="client">Who sent the command, for the history; empty when it is not known.</param>
        public void Enqueue(string requestId, PreparedCall call, int timeoutMs, Action<BridgeMessage> send, string client = "")
        {
            JournalEntry? saved;
            lock (_gate)
            {
                // Once more, under the lock: the command with this id may have finished since TryRepeat.
                if (!IsRepeated(requestId, send, out saved))
                {
                    var command = new Command(requestId, call, timeoutMs, send, client);
                    if (_stopped)
                    {
                        Answer(command, NotExecuted(_state.State));
                        return;
                    }

                    if (_invoker.IsStopped && !call.ByUser)
                    {
                        // The user pressed the button after the call was checked and before it was queued.
                        Answer(command, StoppedByUser());
                        return;
                    }

                    _live.Add(requestId, command);
                    _queue.Add(command);
                    command.Deadline = new Timer(_ => Expire(command), null, timeoutMs, Timeout.Infinite);
                    _pulse.Change(PulseMs, PulseMs);
                    BridgeActivity.Touch();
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
        /// <param name="by">Who cancels, for the text of the answer: "by the user"; empty for the client itself.</param>
        public void Cancel(string requestId, string by = "")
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
                        ErrorCodes.Cancelled,
                        $"Tool '{command.ToolName}' was cancelled {(by.Length == 0 ? "" : by + " ")}before it started. Nothing was changed."));
                    BridgeActivity.Touch();
                    return;
                }

                // Also for a running tool: it may be about to return a completion.
                command.CancelRequested = true;
            }

            BridgeLog.Trace($"Request {requestId} ('{command.ToolName}') is asked to stop{(by.Length == 0 ? "" : " " + by)}.");
            // Cancelling runs callbacks that the tool has registered. They must not hold the thread
            // that reads the messages of the client.
            Task.Run(() => CancelExecution(command));
            _state.Wake();
        }

        /// <summary>
        /// Any thread. Asks the running command to stop: the tool decides itself, and one that holds the main thread in a loop
        /// without a look at its token cannot be reached. A command that waits for its completion is not meant.
        /// </summary>
        /// <returns>False when no command runs.</returns>
        public bool CancelCurrent(string by)
        {
            string? requestId;
            lock (_gate)
            {
                requestId = _live.Values.FirstOrDefault(c => c.Status == CommandStatus.Running)?.RequestId;
            }

            if (requestId == null)
            {
                return false;
            }

            Cancel(requestId, by);
            return true;
        }

        /// <summary>
        /// Any thread. Drops the queue, asks the running command to stop, and cancels the operations that wait for their completion.
        /// </summary>
        /// <param name="by">Who does it, for the texts: "by the user".</param>
        /// <param name="stopped">The agents are stopped: the commands of the queue are answered with the error of the stop.</param>
        /// <returns>How many commands there were.</returns>
        public int CancelAll(string by, bool stopped)
        {
            int dropped;
            List<string> others;
            lock (_gate)
            {
                // The queue first: nothing new starts while the others are being stopped.
                dropped = DropQueued(by, stopped);
                others = _live.Keys.ToList();
            }

            foreach (var requestId in others)
            {
                Cancel(requestId, by);
            }

            BridgeLog.Trace($"{dropped} queued commands dropped and {others.Count} running or waiting ones asked to stop {by}.");
            BridgeActivity.Touch();
            return dropped + others.Count;
        }

        /// <summary>Any thread. Drops the commands that have not started. The running one and the operations that wait go on.</summary>
        /// <param name="by">Who does it, for the texts: "by the user".</param>
        /// <returns>How many there were.</returns>
        public int DropQueue(string by)
        {
            int dropped;
            lock (_gate)
            {
                dropped = DropQueued(by, false);
            }

            if (dropped > 0)
            {
                BridgeLog.Trace($"{dropped} queued commands dropped {by}.");
                BridgeActivity.Touch();
            }

            return dropped;
        }

        // Needs the lock.
        private int DropQueued(string by, bool stopped)
        {
            var queued = _queue.ToList();
            foreach (var command in queued)
            {
                _queue.Remove(command);
                Forget(command);
                Answer(command, stopped
                    ? StoppedByUser()
                    : new ToolException(
                        ErrorCodes.Cancelled, $"Tool '{command.ToolName}' was cancelled {by} before it started. Nothing was changed."));
            }

            return queued.Count;
        }

        /// <summary>Any thread.</summary>
        public DispatcherSnapshot Snapshot()
        {
            lock (_gate)
            {
                var queued = _queue.Select(Describe).ToList();
                var running = _live.Values.Where(c => c.Status == CommandStatus.Running).Select(Describe).FirstOrDefault();
                var waiting = _live.Values.Where(c => c.Status == CommandStatus.Waiting).OrderBy(c => c.Since).Select(Describe).ToList();
                return new DispatcherSnapshot(running, queued, waiting);
            }
        }

        // Needs the lock.
        private static CommandInfo Describe(Command command)
        {
            return new CommandInfo(
                command.RequestId, command.ToolName, command.Client, command.Status, command.Access, command.Since, command.CancelRequested);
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
                _changes?.Tick();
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
            // Before the journal is closed by the caller.
            _changes?.Shutdown();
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
                interrupted.Batch?.Dispose();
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
                if (command.Access != AccessLevel.ReadOnly && _changes?.IsClosing == true)
                {
                    // The events of Unity that are still to come belong to the command before it.
                    return null;
                }

                _queue.RemoveAt(0);
                command.Status = CommandStatus.Running;
                command.Since = DateTime.UtcNow;
                return command;
            }
        }

        // False when the tool was not called.
        private bool Start(Command command)
        {
            var tool = command.Call!.Tool;
            _current = command;
            _state.SetExecuting(true);
            try
            {
                // Once more, on the main thread, right before the tool: the button may have been pressed after the call was queued.
                if (!command.Call.ByUser)
                {
                    _invoker.CheckNotStopped();
                }
            }
            catch (ToolException e)
            {
                BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') was not started: {e.Code}.");
                Refuse(command, e);
                return false;
            }

            command.PlayMode = _state.IsPlaying;
            if (command.Call.DryRun)
            {
                try
                {
                    command.DryRun = DryRunGuard.Begin(command.PlayMode);
                }
                catch (ToolException e)
                {
                    BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}'), a dry run, was not started: {e.Message}");
                    Refuse(command, e);
                    return false;
                }
            }

            // A tool that changes nothing gets no group: agents read often, and every new group ends
            // the Undo step that the user is in.
            command.Scope = tool.UsesUndo ? UndoScope.Open(command.ToolName) : null;
            try
            {
                // On the disk before the call: whatever happens to the editor from here on,
                // the id is known as used.
                _journal.Start(
                    command.RequestId, command.ToolName, command.Call.Args, command.PlayMode, command.Scope?.Group, tool.Access, command.Client, command.Call.DryRun);
            }
            catch (Exception e)
            {
                // Whatever the reason: without the record the tool is not called.
                CloseScope(command);
                BridgeLog.Error($"Tool '{command.ToolName}' was not started, request {command.RequestId}: the command journal {_journal.FilePath} cannot be written.", e);
                Refuse(command, new ToolException(
                    ErrorCodes.ToolFailed,
                    $"Tool '{command.ToolName}' was not started: the command journal of the bridge cannot be written. {e.Message} Nothing was changed.",
                    "Check the free disk space and the access to the Library folder of the project, then repeat the command."));
                return false;
            }

            if (tool.Access != AccessLevel.ReadOnly)
            {
                _attemptWasLast = false;
                _changes?.Begin(command.RequestId, command.ToolName, tool.UsesUndo);
            }

            command.Execution = _invoker.InvokeAsync(command.Call, CreateContext(command));
            if (!command.Execution.IsCompleted)
            {
                command.Scope?.Share();
            }

            BridgeActivity.Touch();
            return true;
        }

        private ToolContext CreateContext(Command command)
        {
            return CreateContext(command, FilesOf(command));
        }

        private ToolContext CreateContext(Command command, IFileJournal files)
        {
            command.Prefabs = new PrefabScope(command.RequestId, files, level => Demand(command, level), command.DryRun != null);
            command.Batch = new BatchRunner(
                command.RequestId, command.DryRun != null, command.Scope?.Group, _invoker, _files, command.Cancellation.Token,
                (tool, progress) => CreateStepContext(command, tool, progress),
                level => _journal.AddDemanded(command.RequestId, level),
                (value, text) => ReportProgress(command, value, text));
            return CreateContext(
                command, files, command.Prefabs,
                (value, text) => ReportProgress(command, value, text),
                level => Demand(command, level),
                (target, before, after) => _changes?.Report(command.RequestId, target, before, after),
                command.Batch);
        }

        private ToolContext CreateContext(
            Command command, IFileJournal files, PrefabScope prefabs, Action<float, string?> progress, Action<AccessLevel> demand,
            Action<string, string?, string?> report, BatchRunner? batch)
        {
            return new ToolContext(
                command.RequestId, _objects, _properties, _types, files, progress, command.Cancellation.Token, demand, prefabs, _members, report,
                command.DryRun != null, batch);
        }

        // A step of a batch works for the command of the batch, but with the name and the level of its own tool.
        private StepContext CreateStepContext(Command command, ToolDefinition tool, Action<float, string?> progress)
        {
            var files = new StepFiles(FilesOf(command), _files.Normalize);
            var reports = new List<(string Target, string? Before, string? After)>();
            void DemandForStep(AccessLevel level) => Demand(command, tool.Name, tool.Access, level);
            var prefabs = new PrefabScope(command.RequestId, files, DemandForStep, command.DryRun != null);
            var context = CreateContext(
                command, files, prefabs, progress, DemandForStep, (target, before, after) => reports.Add((target, before, after)), null);
            return new StepContext(
                context, prefabs, files.Paths, reports, (target, before, after) => _changes?.Report(command.RequestId, target, before, after));
        }

        private IFileJournal FilesOf(Command command)
        {
            return command.DryRun != null ? new NoFiles() : _files.For(command.RequestId);
        }

        private void Demand(Command command, AccessLevel level)
        {
            Demand(command, command.ToolName, command.Access, level);
        }

        private void Demand(Command command, string tool, AccessLevel access, AccessLevel level)
        {
            if (access == AccessLevel.ReadOnly && level != AccessLevel.ReadOnly)
            {
                // Its changes would not be reverted after a failure, and the agent was told that there are none.
                throw new InvalidOperationException($"Tool '{tool}' is declared ReadOnly and cannot demand the access level '{level}'.");
            }

            if (command.Call?.ByUser != true)
            {
                _invoker.Demand(tool, level);
            }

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

            if (result?.Completion != null && command.DryRun != null)
            {
                BatchRunner.StopCompletion(command.ToolName, command.RequestId, result.Completion);
                error = new ToolException(
                    ErrorCodes.ToolFailed, $"Tool '{command.ToolName}' goes on after its call has returned, and a dry run cannot wait for it. It was told to stop.");
            }
            else if (result?.Completion != null)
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
                var replaced = new List<ReplacedFile>();
                rolledBack = Revert(command, message.Error!, replaced, out filesRestored);
                // After the rollback, which works on the contents too.
                command.Prefabs!.Dispose();
                if (command.Batch!.HasRun)
                {
                    message.Error!.Message += command.Batch.TellStop(rolledBack, replaced);
                    message.Data = ToolJson.ToToken(command.Batch.DescribeStop(rolledBack));
                    // What is left is not to be hidden as reverted, neither in the history nor from an undo.
                    rolledBack = rolledBack && !command.Batch.UndoCleared;
                }

                command.Batch.Dispose();
            }
            else if (command.DryRun != null)
            {
                // The answer is taken already: it describes what is gone now.
                // It has run without a pause, so everything on the Undo stack since its start is its own.
                rolledBack = command.Scope!.Rollback(true);
            }
            else
            {
                CloseScope(command);
            }

            if (command.DryRun != null)
            {
                command.DryRun.Restore(command.RequestId);
                message.DryRun = true;
                message.Persistent = false;
                BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') was a dry run and is reverted.");
            }

            // After the scope is closed: its last flush hands the changes of the tool to Undo.
            _changes?.Complete(command.RequestId, rolledBack);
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
                // A batch has the lowest level itself; what its steps have changed may be more than a scene.
                var onlyScene = command.UsesUndo && command.Batch?.OutlivesPlayMode != true;
                return ResultMessages.Success(command.RequestId, command.Access, onlyScene, command.PlayMode, result);
            }
            catch (Exception e)
            {
                error = e;
                return null;
            }
        }

        // Brings the editor back to where it was before a failed tool, as far as that is possible.
        // True when the changes that the tool has recorded are reverted.
        private bool Revert(Command command, ErrorInfo error, List<ReplacedFile> replaced, out bool filesRestored)
        {
            filesRestored = false;
            if (command.Access == AccessLevel.ReadOnly)
            {
                return false;
            }

            if (command.Scope != null && !command.Scope.Rollback(command.DryRun != null))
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
                if (command.Batch!.HasRun)
                {
                    // A step may have saved a scene with the work of the user, and a later one has failed.
                    _files.RecordOutcome(command.RequestId);
                    var restored = _files.Restore(command.RequestId, replaced);
                    filesRestored = restored.Count > 0;
                    MarkUnsaved(restored);
                }
                else
                {
                    filesRestored = _files.Restore(command.RequestId).Count > 0;
                }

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

        // An open scene whose file is back to an older state has what the file has not.
        private static void MarkUnsaved(IReadOnlyCollection<string> restored)
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && !EditorApplication.isPlaying && restored.Contains(scene.path, StringComparer.OrdinalIgnoreCase))
                {
                    EditorSceneManager.MarkSceneDirty(scene);
                }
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
            _changes?.Complete(command.RequestId, false, true);
            _journal.Wait(command.RequestId, pending.CompletionType, pending.Deadline);
            _waiting.Add(command);
            lock (_gate)
            {
                command.Pending = pending;
                command.Status = CommandStatus.Waiting;
                command.Since = DateTime.UtcNow;
            }

            BridgeActivity.Touch();

            ReleaseCurrent();
            BridgeLog.Trace($"Request {command.RequestId} ('{command.ToolName}') waits for {pending.CompletionType} "
                            + $"until {pending.Deadline:O}.");
            _state.Wake();
        }

        private void PollWaiting()
        {
            if (_waiting.Count == 0)
            {
                return;
            }

            // They take turns: an operation that changes something at every attempt would keep the next command waiting until its end, and many
            // commands would keep the operation waiting.
            var givesWay = _attemptWasLast && IsChangeNext();
            _sinceTakeOver.Start();
            foreach (var command in _waiting.ToArray())
            {
                if (_changes?.IsActive == true)
                {
                    // The events of Unity that are still to come belong to another command, or to the attempt before this one. The others are asked
                    // in the next updates.
                    return;
                }

                var records = command.Access != AccessLevel.ReadOnly ? _changes : null;
                if (command.SinceAttempt?.ElapsedMilliseconds < _pollIntervalMs || (records != null && givesWay))
                {
                    continue;
                }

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

                var files = new StepFiles(FilesOf(command), _files.Normalize);
                records?.BeginAttempt(command.RequestId, command.ToolName, command.UsesUndo);
                var finished = _completions.TryFinish(command.Pending!, CreateContext(command, files), cancel, out var result, out var error);
                records?.EndAttempt(command.RequestId, files.Paths, finished, error != null);
                // From its end: a slow attempt must leave the editor some time before the next one.
                command.SinceAttempt = Stopwatch.StartNew();
                if (_changes?.IsActive == true)
                {
                    _attemptWasLast = true;
                }

                if (!finished)
                {
                    if (_changes?.IsActive == true)
                    {
                        // The others come first the next time.
                        _waiting.Remove(command);
                        _waiting.Add(command);
                    }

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

        // The command that has waited longest may change something.
        private bool IsChangeNext()
        {
            lock (_gate)
            {
                return _queue.Count > 0 && _queue[0].Access != AccessLevel.ReadOnly;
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

            // The sender may ask for the state at once, and a build that has just ended in this poll left its own.
            _state.Refresh();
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
            BridgeActivity.Touch();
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
            BridgeActivity.Touch();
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

        private ToolException StoppedByUser()
        {
            try
            {
                _invoker.CheckNotStopped();
            }
            catch (ToolException e)
            {
                return e;
            }

            // Lifted in the meantime.
            return new ToolException(ErrorCodes.AgentStopped, "The agents were stopped by the user. Nothing was changed.");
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
            public Command(string requestId, PreparedCall call, int timeoutMs, Action<BridgeMessage> send, string client)
            {
                RequestId = requestId;
                Client = client;
                Call = call;
                ToolName = call.Tool.PublicName;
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

            /// <summary>UTC. When the command was queued, or taken over; moves to when it started and when it began to wait.</summary>
            public DateTime Since { get; set; } = DateTime.UtcNow;

            /// <summary>Who sent the command; empty when it is not known.</summary>
            public string Client { get; } = "";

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

            /// <summary>Time since the end of the last attempt to finish its operation, null before the first one.</summary>
            public Stopwatch? SinceAttempt { get; set; }

            public bool PlayMode { get; set; }

            public Task<ToolResult>? Execution { get; set; }

            /// <summary>The Undo group of the call; null for a tool that records nothing for Undo.</summary>
            public UndoScope? Scope { get; set; }

            /// <summary>The prefab files that the running tool, or the present attempt to finish its operation, changes.</summary>
            public PrefabScope? Prefabs { get; set; }

            /// <summary>Runs the steps when the tool asks for it.</summary>
            public BatchRunner? Batch { get; set; }

            /// <summary>Set for a call that is only tried: what has to be as before when it is reverted.</summary>
            public DryRunGuard? DryRun { get; set; }

            /// <summary>Set when the tool has returned and its operation goes on.</summary>
            public PendingOperation? Pending { get; set; }
        }
    }
}
