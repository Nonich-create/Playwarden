#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>One command that has not finished, as the window of the bridge shows it.</summary>
    internal sealed class CommandInfo
    {
        public CommandInfo(string requestId, string tool, string client, CommandStatus status, AccessLevel access, DateTime since, bool cancelRequested)
        {
            RequestId = requestId;
            Tool = tool;
            Client = client;
            Status = status;
            Access = access;
            Since = since;
            CancelRequested = cancelRequested;
        }

        public string RequestId { get; }

        public string Tool { get; }

        /// <summary>The name and the session of the client; empty when it is not known.</summary>
        public string Client { get; }

        public CommandStatus Status { get; }

        public AccessLevel Access { get; }

        /// <summary>UTC. Since when it waits in the queue, or runs, or waits for its completion.</summary>
        public DateTime Since { get; }

        /// <summary>It was asked to stop and has not done so yet.</summary>
        public bool CancelRequested { get; }
    }

    /// <summary>What the dispatcher has on its hands.</summary>
    internal sealed class DispatcherSnapshot
    {
        public DispatcherSnapshot(CommandInfo? running, IReadOnlyList<CommandInfo> queued, IReadOnlyList<CommandInfo> waiting)
        {
            Running = running;
            Queued = queued;
            Waiting = waiting;
        }

        /// <summary>The command that the main thread is busy with; null when there is none.</summary>
        public CommandInfo? Running { get; }

        /// <summary>In the order of their turns.</summary>
        public IReadOnlyList<CommandInfo> Queued { get; }

        /// <summary>Operations that go on after their tool has returned.</summary>
        public IReadOnlyList<CommandInfo> Waiting { get; }

        public int Count => (Running == null ? 0 : 1) + Queued.Count + Waiting.Count;
    }
}
