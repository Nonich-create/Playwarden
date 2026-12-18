#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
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

        private const string BackupsFolder = "backups";

        private readonly InstanceFile _file;
        private readonly EditorStateTracker _state;
        private readonly MainThreadDispatcher _dispatcher;
        private readonly BridgeListener _listener;
        private readonly CommandJournal _journal;
        private readonly FileBackupService _files;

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
            _state = new EditorStateTracker(signalTick);
            var invoker = new ToolInvoker(registry, policy);
            _journal = new CommandJournal(dataDirectory, _editorSessionId);
            try
            {
                _files = new FileBackupService(ProjectIdentity.ProjectPath, Path.Combine(dataDirectory, BackupsFolder));
                _files.PutBackInterrupted();
                // The copies live as long as the journal remembers their command.
                _journal.Rotated += () => _files.Prune(_journal.Contains);
                _files.Prune(_journal.Contains);
                _dispatcher = new MainThreadDispatcher(
                    invoker, _state, _journal, new CompletionRunner(completionsKey), _files, takeOverGraceMs: TakeOverGraceMs);
                _listener = new BridgeListener(CreateWelcome, new RequestRouter(registry, invoker, _dispatcher, _state).Handle);
            }
            catch
            {
                // An open file would stand in the way of the next attempt.
                _journal.Dispose();
                throw;
            }

            _state.Changed += state => _listener.Broadcast(new EventMessage { Type = EventTypes.StateChanged, State = state });
        }

        /// <summary>Every command that was started, also in earlier runs of the editor.</summary>
        public CommandJournal Journal => _journal;

        /// <summary>The copies of files that commands have changed.</summary>
        public FileBackupService Files => _files;

        /// <summary>Opens the port and tells servers about it.</summary>
        public void Start()
        {
            _state.Refresh();
            _listener.Start();
            try
            {
                WriteFile(EditorState.Ready, _listener.Port, _listener.Token);
            }
            catch
            {
                _listener.Stop(0);
                _journal.Dispose();
                throw;
            }

            BridgeLog.Trace($"Listening on 127.0.0.1:{_listener.Port}, instance {_instanceId}, editor session {_editorSessionId}.");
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

            try
            {
                _state.Finish(reason);
                _dispatcher.Stop(reason);
                _listener.Stop(FlushMs);
            }
            finally
            {
                // After the clients are gone: until then they may ask about their commands.
                // And in any case: the next domain opens the same file.
                _journal.Dispose();
            }

            BridgeLog.Trace($"The bridge is stopped: {reason}.");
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
