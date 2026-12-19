#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Editor
{
    /// <summary>
    /// The working bridge: the port, the queue of commands, their journal and the instance file. Main thread only.
    /// </summary>
    internal sealed class BridgeHost
    {
        // The last answers leave within a few milliseconds. The limit is for a client that does not read them.
        private const int FlushMs = 1000;

        // A server looks for the editor twice a second.
        private const int TakeOverGraceMs = 2000;

        /// <summary>Who the history says has sent a command of a button of the window.</summary>
        public const string UserClient = "you, in the window of the bridge";

        private const string BackupsFolder = "backups";
        private const string CheckpointsFolder = "checkpoints";

        private readonly InstanceFile _file;
        private readonly AccessPolicy _policy;
        private readonly ToolInvoker _invoker;
        private readonly EditorStateTracker _state;
        private readonly MainThreadDispatcher _dispatcher;
        private readonly RequestRouter _router;
        private readonly CommandJournal _journal;
        private readonly FileBackupService _files;
        private readonly ChangeRecorder? _changes;
        private readonly ChangeFeed? _feed;
        private readonly string _disconnectedKey;

        // Null while the port is closed.
        private BridgeListener? _listener;
        private bool _publishedStopped;

        // The last command of the user. The answer may come on any thread.
        private string? _userRequest;
        private volatile ResultMessage? _userAnswer;

        // Read once here: background threads must not call Unity.
        private readonly string _instanceId = ProjectIdentity.InstanceId;
        private readonly string _unityVersion = Application.unityVersion;
        private readonly string _editorSessionId = EditorSession.Id;

        /// <param name="dataDirectory">Where the journal and the file copies are kept: Library/UnityAiBridge of the project.</param>
        /// <param name="completionsKey">The SessionState key of the operations that outlive a domain reload.</param>
        /// <exception cref="IOException">The command journal cannot be opened.</exception>
        public BridgeHost(
            ToolRegistry registry, AccessPolicy policy, InstanceFile file, string dataDirectory, string completionsKey, Action? signalTick)
        {
            _file = file;
            _policy = policy;
            _disconnectedKey = completionsKey + ".disconnected";
            _state = new EditorStateTracker(signalTick);
            _state.SetStopped(policy.IsStopped);
            _invoker = new ToolInvoker(registry, policy);
            _journal = new CommandJournal(dataDirectory, _editorSessionId);
            try
            {
                _files = new FileBackupService(ProjectIdentity.ProjectPath, Path.Combine(dataDirectory, BackupsFolder));
                _files.PutBackInterrupted();
                // The copies live as long as the journal remembers their command.
                _journal.Rotated += () => _files.Prune(_journal.Contains);
                _files.Prune(_journal.Contains);
                var labels = new ObjectLabels();
                _changes = new ChangeRecorder(_journal, _files, labels);
                _feed = new ChangeFeed(_changes, labels);
                _dispatcher = new MainThreadDispatcher(
                    _invoker, _state, _journal, new CompletionRunner(completionsKey), _files, takeOverGraceMs: TakeOverGraceMs, changes: _changes);
                // After the dispatcher, which finds out what has become of the commands of the domain before this one.
                Checkpoints = new CheckpointService(
                    new CheckpointStore(ProjectIdentity.ProjectPath, Path.Combine(dataDirectory, CheckpointsFolder), CheckpointService.FindBridgeFolder), _journal);
                Checkpoints.ReportUnfinished();
                _router = new RequestRouter(registry, _invoker, _dispatcher, _state);
            }
            catch
            {
                // An open file would stand in the way of the next attempt.
                _feed?.Dispose();
                _changes?.Dispose();
                _journal.Dispose();
                throw;
            }

            _state.Changed += state => _listener?.Broadcast(new EventMessage { Type = EventTypes.StateChanged, State = state });
        }

        /// <summary>Every command that was started, also in earlier runs of the editor.</summary>
        public CommandJournal Journal => _journal;

        /// <summary>The copies of files that commands have changed.</summary>
        public FileBackupService Files => _files;

        /// <summary>What has changed in the project, by revision.</summary>
        public ChangeFeed? Feed => _feed;

        /// <summary>The states of the project that can be restored.</summary>
        public CheckpointService Checkpoints { get; }

        /// <summary>The tools that calls are matched with.</summary>
        public ToolRegistry Registry => _invoker.Registry;

        /// <summary>The port is open: servers can find this editor.</summary>
        public bool IsConnected => _listener != null;

        /// <summary>The user has stopped the agents.</summary>
        public bool IsStopped => _policy.IsStopped;

        /// <summary>
        /// Opens the port and tells servers about it, unless the user has closed it and the editor has only reloaded its scripts since.
        /// </summary>
        public void Start()
        {
            _state.Refresh();
            try
            {
                if (SessionState.GetBool(_disconnectedKey, false))
                {
                    // It is from before the reload and says that the bridge is about to come back.
                    _file.Delete();
                    BridgeLog.Trace("The port stays closed: the user has closed it. Connect or Start in the window of the bridge opens it.");
                }
                else
                {
                    OpenPort();
                }
            }
            catch
            {
                _listener?.Stop(0);
                _listener = null;
                _feed?.Dispose();
                _journal.Dispose();
                throw;
            }

            // Not before: a bridge that has not started must not answer to the switches of the user.
            _policy.Changed += OnPolicyChanged;
            BridgeActivity.Touch();
        }

        /// <summary>Opens the port again, with a new token, after <see cref="Disconnect"/>. Main thread.</summary>
        /// <exception cref="IOException">Servers cannot be told about the port, and it is closed again.</exception>
        public void Connect()
        {
            if (_listener != null)
            {
                return;
            }

            try
            {
                OpenPort();
            }
            catch
            {
                _listener?.Stop(0);
                _listener = null;
                throw;
            }

            SessionState.EraseBool(_disconnectedKey);
            BridgeLog.Info("The user opened the port of the bridge.");
            BridgeActivity.Touch();
        }

        /// <summary>
        /// Closes the sessions of all clients and the port, and takes the file away from servers. Commands in the queue are dropped: whoever
        /// sends the agents away does not expect their work to begin afterwards. Commands that have started go on, and their results can be
        /// asked for after the next connection. It stays closed over script reloads. Main thread.
        /// </summary>
        /// <returns>How many commands of the queue were dropped.</returns>
        public int Disconnect()
        {
            return Close(true);
        }

        private int Close(bool dropQueue)
        {
            var listener = _listener;
            if (listener == null)
            {
                return 0;
            }

            _listener = null;
            SessionState.SetBool(_disconnectedKey, true);
            try
            {
                _file.Delete();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Error("The instance file was not deleted, servers go on looking for this editor.", e);
            }

            // Before the connections are closed, so that the agents learn it, and after that for what came in between.
            var dropped = dropQueue ? _dispatcher.DropQueue("by the user, who closed the connection,") : 0;
            listener.Stop(FlushMs);
            dropped += dropQueue ? _dispatcher.DropQueue("by the user, who closed the connection,") : 0;
            BridgeLog.Info($"The user closed the port of the bridge and all connections. Commands of the queue that were dropped: {dropped}.");
            BridgeActivity.Touch();
            return dropped;
        }

        /// <summary>Closes the port and the sessions and opens a new port: servers connect again. The queue stays. Main thread.</summary>
        public void Reconnect()
        {
            Close(false);
            Connect();
        }

        /// <summary>
        /// The user's Emergency Stop: from now on every call is refused with AGENT_STOPPED until <see cref="Resume"/>; the commands in
        /// the queue are dropped, the running one is asked to stop and the operations that wait are cancelled. A tool that holds the main
        /// thread without looking at its token cannot be reached. Connections stay open to give that answer. Main thread.
        /// </summary>
        /// <returns>How many commands there were.</returns>
        public int EmergencyStop(string reason)
        {
            // First: nothing new may start while the others are being stopped.
            _policy.Stop(reason);
            var count = _dispatcher.CancelAll("by the user", true);
            AgentSignals.RaiseStopped();
            BridgeLog.Info($"Emergency stop: {count} commands were running, waiting or in the queue and were stopped or dropped.");
            return count;
        }

        /// <summary>The user's Start: agents work again, and the port is opened when it is closed. Main thread.</summary>
        public void Resume()
        {
            _policy.Resume();
            Connect();
        }

        public int CancelCurrent()
        {
            return _dispatcher.CancelCurrent("by the user") ? 1 : 0;
        }

        /// <returns>How many commands there were.</returns>
        public int CancelAll()
        {
            return _dispatcher.CancelAll("by the user", false);
        }

        /// <summary>Looks for the tools again and tells the servers to read the list. Main thread.</summary>
        /// <param name="build">Finds the tools; by default those of the loaded assemblies.</param>
        /// <returns>How many tools the editor offers.</returns>
        public int RefreshTools(Func<ToolRegistry>? build = null)
        {
            var registry = (build ?? ToolRegistry.Rebuild)();
            _invoker.Use(registry);
            _router.Use(registry);
            _listener?.Broadcast(new EventMessage { Type = EventTypes.ToolsChanged });
            var count = registry.Tools.Count(t => !t.IsServerPart);
            BridgeLog.Info($"The tools were looked for again: {count} tools. Connected servers read the list again.");
            BridgeActivity.Touch();
            return count;
        }

        /// <summary>
        /// Starts a tool for a button of the window, as a command of its own: it is in the history, and no command of an agent runs at the same
        /// time. Neither the levels nor the Emergency Stop limit the user. <see cref="UserAnswer"/> tells how it ended. Main thread.
        /// </summary>
        /// <exception cref="ToolException">It was not started: a command runs, waits or is in the queue.</exception>
        public void RunForUser(string tool, JObject args)
        {
            var call = _invoker.PrepareForUser(tool, args);
            if (_dispatcher.Snapshot().Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "A command is running or waiting. Nothing was started.", "Wait until it ends, or press Cancel All.");
            }

            var requestId = "user-" + Guid.NewGuid().ToString("N");
            _userRequest = requestId;
            _userAnswer = null;
            _dispatcher.Enqueue(
                requestId, call, int.MaxValue, message =>
                {
                    if (message is ResultMessage result)
                    {
                        _userAnswer = result;
                        BridgeActivity.Touch();
                    }
                },
                UserClient);
        }

        /// <summary>
        /// How the last command of the user ended, also when the scripts were reloaded meanwhile; null when there was none since the start of the
        /// editor or it is not finished. Main thread.
        /// </summary>
        /// <param name="tool">The command, to tell what the answer is about.</param>
        public ResultMessage? UserAnswer(out string tool)
        {
            var last = _journal.Entries.LastOrDefault(
                e => _userRequest != null ? e.RequestId == _userRequest : e.Client == UserClient && e.EditorSessionId == _editorSessionId);
            tool = last?.Tool ?? "";
            if (_userAnswer == null && last?.IsFinished == true)
            {
                _userAnswer = _journal.ReadResult(last.RequestId);
            }

            return _userAnswer;
        }

        /// <summary>Reverts a command at the wish of the user, as undo_operation does for an agent: here no level is needed. Main thread.</summary>
        /// <exception cref="ToolException">Nothing was reverted: the message tells why.</exception>
        public UndoReport Undo(string requestId, bool includeLater)
        {
            if (_dispatcher.Snapshot().Running != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "A command is running, and Unity undoes only in the reverse order. Nothing was undone.",
                    "Wait until it ends, or press Cancel Current.");
            }

            var report = new OperationUndo(_journal, _files, null).Revert(requestId, includeLater, UnityEditor.EditorApplication.isPlaying);
            if (report.RestoredFiles != null || report.Problems != null)
            {
                UnityEditor.AssetDatabase.Refresh();
            }

            BridgeLog.Info($"The user undid request {requestId}: {report.Undone.Count} commands.");
            BridgeActivity.Touch();
            return report;
        }

        /// <summary>What the window shows. Main thread.</summary>
        public BridgeSnapshot Snapshot()
        {
            var listener = _listener;
            return new BridgeSnapshot(
                listener != null, listener?.Port ?? 0, _instanceId, ProjectIdentity.ProjectPath, _unityVersion, _editorSessionId,
                _state.State, _state.MainThreadLagMs, _policy.IsStopped, _policy.StoppedAt, _policy.StopReason ?? "",
                _policy.RefusedWhileStopped, listener?.Clients() ?? new List<ClientInfo>(), _dispatcher.Snapshot());
        }

        /// <summary>Call in every editor update.</summary>
        public void Update()
        {
            _state.Refresh();
            _dispatcher.Update();
        }

        /// <summary>Publishes the state at once, for work that will hold the main thread.</summary>
        public void RefreshState()
        {
            _state.Refresh();
        }

        /// <summary>Answers all commands and closes everything that would hold the domain.</summary>
        /// <param name="reason"><see cref="EditorState.Reloading"/> or <see cref="EditorState.ShuttingDown"/>.</param>
        public void Stop(EditorState reason)
        {
            // The file goes first: a server that has lost the connection must not try the closed port,
            // which another program may already have taken.
            try
            {
                if (reason == EditorState.Reloading)
                {
                    WriteFile(reason, 0, "");
                }
                else
                {
                    _file.Delete();
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Error($"The instance file was not updated, state {reason}.", e);
            }

            _policy.Changed -= OnPolicyChanged;
            try
            {
                _state.Finish(reason);
                _dispatcher.Stop(reason);
                _listener?.Stop(FlushMs);
                _listener = null;
            }
            finally
            {
                // After the clients are gone: until then they may ask about their commands.
                // And in any case: the next domain opens the same file.
                _feed?.Dispose();
                _journal.Dispose();
            }

            BridgeLog.Trace($"The bridge is stopped: {reason}.");
        }

        private void OpenPort()
        {
            var listener = new BridgeListener(CreateWelcome, _router.Handle);
            listener.Start();
            _listener = listener;
            _state.Refresh();
            try
            {
                PublishFile();
            }
            catch
            {
                listener.Stop(0);
                _listener = null;
                throw;
            }

            BridgeLog.Trace($"Listening on 127.0.0.1:{listener.Port}, instance {_instanceId}, editor session {_editorSessionId}.");
        }

        // What servers find out from the file: where to connect, and whether the agents are stopped.
        private void PublishFile()
        {
            var listener = _listener!;
            _publishedStopped = _policy.IsStopped;
            WriteFile(_publishedStopped ? EditorState.Stopped : EditorState.Ready, listener.Port, listener.Token);
        }

        private void OnPolicyChanged()
        {
            _state.SetStopped(_policy.IsStopped);
            if (_listener == null || _publishedStopped == _policy.IsStopped)
            {
                return;
            }

            try
            {
                PublishFile();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Error("The instance file was not updated, servers do not learn that the agents are stopped or let go.", e);
            }
        }

        private WelcomeMessage CreateWelcome()
        {
            return new WelcomeMessage
            {
                InstanceId = _instanceId,
                UnityVersion = _unityVersion,
                State = _state.State,
                EditorSessionId = _editorSessionId
            };
        }

        private void WriteFile(EditorState state, int port, string token)
        {
            using (var process = Process.GetCurrentProcess())
            {
                _file.Write(new InstanceInfo
                {
                    InstanceId = _instanceId,
                    ProjectPath = ProjectIdentity.ProjectPath,
                    UnityVersion = _unityVersion,
                    Pid = process.Id,
                    Port = port,
                    Token = token,
                    State = state
                });
            }
        }
    }
}
