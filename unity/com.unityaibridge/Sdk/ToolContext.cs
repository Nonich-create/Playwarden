#nullable enable

using System;
using System.Threading;

namespace UnityAiBridge.Sdk
{
    /// <summary>The current call. A tool gets it by declaring a parameter of this type.</summary>
    public sealed class ToolContext
    {
        private readonly Action<float, string?>? _progress;
        private readonly Action<AccessLevel>? _demand;
        private readonly IMemberAccessor? _members;
        private readonly Action<string, string?, string?>? _report;

        internal ToolContext(
            string requestId,
            IObjectResolver objects,
            IPropertyAccessor properties,
            ITypeResolver types,
            IFileJournal files,
            Action<float, string?>? progress,
            CancellationToken cancellationToken)
            : this(requestId, objects, properties, types, files, progress, cancellationToken, (Action<AccessLevel>?)null)
        {
        }

        internal ToolContext(
            string requestId,
            IObjectResolver objects,
            IPropertyAccessor properties,
            ITypeResolver types,
            IFileJournal files,
            Action<float, string?>? progress,
            CancellationToken cancellationToken,
            IMemberAccessor members)
            : this(requestId, objects, properties, types, files, progress, cancellationToken, null, null, members)
        {
        }

        internal ToolContext(
            string requestId,
            IObjectResolver objects,
            IPropertyAccessor properties,
            ITypeResolver types,
            IFileJournal files,
            Action<float, string?>? progress,
            CancellationToken cancellationToken,
            Action<AccessLevel>? demand,
            IPrefabEditor? prefabs = null,
            IMemberAccessor? members = null,
            Action<string, string?, string?>? report = null,
            bool isDryRun = false,
            object? host = null)
        {
            IsDryRun = isDryRun;
            Host = host;
            _members = members;
            _report = report;
            RequestId = requestId;
            Objects = objects;
            Properties = properties;
            Types = types;
            Files = files;
            _progress = progress;
            CancellationToken = cancellationToken;
            _demand = demand;
            Prefabs = prefabs ?? new NoPrefabEditor();
        }

        public string RequestId { get; }

        /// <summary>
        /// The bridge reverts everything that this call does, and the agent knows it. Only for tools with
        /// <see cref="BridgeToolAttribute.SupportsDryRun"/>; most of them need not look at it.
        /// </summary>
        public bool IsDryRun { get; }

        /// <summary>What runs the steps of a batch in the place of this call; the assembly of the bridge knows its class.</summary>
        internal object? Host { get; }

        /// <summary>
        /// Cancelled from a background thread. A callback registered here may use Unity API only when it is registered
        /// with <c>useSynchronizationContext: true</c>; code after <c>await</c> is on the main thread anyway.
        /// </summary>
        public CancellationToken CancellationToken { get; }

        public IObjectResolver Objects { get; }

        public IPropertyAccessor Properties { get; }

        public ITypeResolver Types { get; }

        public IFileJournal Files { get; }

        public IPrefabEditor Prefabs { get; }

        /// <summary>Members of live objects, for tools of the game in Play Mode.</summary>
        public IMemberAccessor Members =>
            _members ?? throw new InvalidOperationException("This call has no member accessor.");

        /// <summary>
        /// Makes sure that the user allows more than the level of the tool, for a call that needs it only with some
        /// arguments, such as one that writes a script. Call it before the first change, on the main thread.
        /// The undo of the call will need the same level. Not for a tool that is declared <see cref="AccessLevel.ReadOnly"/>.
        /// </summary>
        /// <exception cref="ToolException">The level is turned off; the message names the switch.</exception>
        public void Demand(AccessLevel level)
        {
            _demand?.Invoke(level);
        }

        /// <summary>
        /// Tells the history of the bridge what the call has done to an object, for what Unity does not show by itself: a deleted
        /// object has no name any more. Call it on the main thread before the change, once for each object. The history lists the object with
        /// these two texts next to the changes that it has recorded itself.
        /// </summary>
        /// <param name="target">The scene path or the asset path of the object, as an agent would write it.</param>
        /// <param name="before">How the object was; null when it did not exist, so that the object is listed as created.</param>
        /// <param name="after">How the object is now; null when it does not exist any more, so that the object is listed as deleted.</param>
        public void ReportChange(string target, string? before, string? after)
        {
            _report?.Invoke(target, before, after);
        }

        /// <param name="value">Done part of the work, from 0 to 1.</param>
        /// <param name="message">What is being done now.</param>
        public void ReportProgress(float value, string? message = null)
        {
            _progress?.Invoke(value, message);
        }
    }
}