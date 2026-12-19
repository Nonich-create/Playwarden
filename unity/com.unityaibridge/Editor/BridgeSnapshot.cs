#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor
{
    /// <summary>What the window of the bridge shows about the running bridge.</summary>
    internal sealed class BridgeSnapshot
    {
        public BridgeSnapshot(
            bool connected, int port, string instanceId, string projectPath, string unityVersion, string editorSessionId,
            EditorState state, long mainThreadLagMs, bool stopped, DateTime? stoppedAt, string stopReason, int refusedWhileStopped,
            IReadOnlyList<ClientInfo> clients, DispatcherSnapshot commands)
        {
            Connected = connected;
            Port = port;
            InstanceId = instanceId;
            ProjectPath = projectPath;
            UnityVersion = unityVersion;
            EditorSessionId = editorSessionId;
            State = state;
            MainThreadLagMs = mainThreadLagMs;
            Stopped = stopped;
            StoppedAt = stoppedAt;
            StopReason = stopReason;
            RefusedWhileStopped = refusedWhileStopped;
            Clients = clients;
            Commands = commands;
        }

        /// <summary>The port is open: servers can find this editor.</summary>
        public bool Connected { get; }

        /// <summary>0 while the port is closed.</summary>
        public int Port { get; }

        /// <summary>Where servers connect to; empty while the port is closed.</summary>
        public string Address => Connected ? $"127.0.0.1:{Port}" : "";

        public string InstanceId { get; }

        public string ProjectPath { get; }

        public string UnityVersion { get; }

        public string EditorSessionId { get; }

        public EditorState State { get; }

        /// <summary>How long the main thread has not answered a wake-up; 0 when it is fine.</summary>
        public long MainThreadLagMs { get; }

        /// <summary>The user has stopped the agents.</summary>
        public bool Stopped { get; }

        public DateTime? StoppedAt { get; }

        public string StopReason { get; }

        /// <summary>How many calls have been refused because of the stop since it was made.</summary>
        public int RefusedWhileStopped { get; }

        public IReadOnlyList<ClientInfo> Clients { get; }

        public DispatcherSnapshot Commands { get; }
    }
}
