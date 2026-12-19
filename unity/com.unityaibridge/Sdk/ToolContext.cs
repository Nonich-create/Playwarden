#nullable enable

using System;
using System.Threading;

namespace UnityAiBridge.Sdk
{
    /// <summary>The current call. A tool gets it by declaring a parameter of this type.</summary>
    public sealed class ToolContext
    {
        private readonly Action<float, string?>? _progress;
        private readonly IMemberAccessor? _members;

        internal ToolContext(
            string requestId,
            IObjectResolver objects,
            IPropertyAccessor properties,
            ITypeResolver types,
            IFileJournal files,
            Action<float, string?>? progress,
            CancellationToken cancellationToken)
            : this(requestId, objects, properties, types, files, progress, cancellationToken, null)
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
            IMemberAccessor? members)
        {
            _members = members;
            RequestId = requestId;
            Objects = objects;
            Properties = properties;
            Types = types;
            Files = files;
            _progress = progress;
            CancellationToken = cancellationToken;
        }

        public string RequestId { get; }

        /// <summary>
        /// Cancelled from a background thread. A callback registered here may use Unity API only when it is registered
        /// with <c>useSynchronizationContext: true</c>; code after <c>await</c> is on the main thread anyway.
        /// </summary>
        public CancellationToken CancellationToken { get; }

        public IObjectResolver Objects { get; }

        public IPropertyAccessor Properties { get; }

        public ITypeResolver Types { get; }

        public IFileJournal Files { get; }

        /// <summary>Members of live objects, for tools of the game in Play Mode.</summary>
        public IMemberAccessor Members =>
            _members ?? throw new InvalidOperationException("This call has no member accessor.");

        /// <param name="value">Done part of the work, from 0 to 1.</param>
        /// <param name="message">What is being done now.</param>
        public void ReportProgress(float value, string? message = null)
        {
            _progress?.Invoke(value, message);
        }
    }
}
