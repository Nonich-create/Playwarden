#nullable enable

using System;
using System.Collections.Generic;

namespace UnityAiBridge.Sdk
{
    /// <summary>What a tool returns to the agent.</summary>
    public sealed class ToolResult
    {
        private ToolResult(object? data, byte[]? png, PendingCompletion? completion)
        {
            Data = data;
            Png = png;
            Completion = completion;
        }

        internal object? Data { get; }

        internal byte[]? Png { get; }

        /// <summary>The pictures of several calls, in their order; null for a result of one call.</summary>
        internal IReadOnlyList<byte[]>? Pictures { get; private set; }

        /// <summary>Set when the operation goes on after the tool method has returned.</summary>
        internal PendingCompletion? Completion { get; }

        /// <param name="data">Any object that serializes to JSON; null members are left out.</param>
        public static ToolResult Ok(object? data = null)
        {
            return new ToolResult(data, null, null);
        }

        public static ToolResult Image(byte[] png, object? data = null)
        {
            if (png == null || png.Length == 0)
            {
                throw new ArgumentException("The image is empty.", nameof(png));
            }

            return new ToolResult(data, png, null);
        }

        /// <summary>The answer of a batch, with the pictures that its steps have returned.</summary>
        internal static ToolResult Several(object data, IReadOnlyList<byte[]> pictures)
        {
            return new ToolResult(data, null, null) { Pictures = pictures };
        }

        /// <summary>
        /// Keeps the operation open until <typeparamref name="T"/> reports its result, also across domain reloads.
        /// </summary>
        /// <param name="state">Data for <typeparamref name="T"/>; it is stored as a JSON object.</param>
        /// <param name="timeout">Time after which the operation is given up.</param>
        /// <typeparam name="T">A class with a public parameterless constructor.</typeparam>
        public static ToolResult CompleteWhen<T>(object state, TimeSpan timeout)
            where T : IResumableCompletion
        {
            // Checked here and not by a constraint, so that the mistake is reported to the author of the tool
            // at once and not after the reload, when the object has to be created again.
            if (typeof(T).IsAbstract || typeof(T).GetConstructor(Type.EmptyTypes) == null)
            {
                throw new ArgumentException($"{typeof(T).Name} must be a class with a public parameterless constructor.");
            }

            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be positive.");
            }

            return new ToolResult(null, null, new PendingCompletion(
                typeof(T), state ?? throw new ArgumentNullException(nameof(state)), timeout));
        }
    }

    internal sealed class PendingCompletion
    {
        public PendingCompletion(Type type, object state, TimeSpan timeout)
        {
            Type = type;
            State = state;
            Timeout = timeout;
        }

        /// <summary>Implements <see cref="IResumableCompletion"/>.</summary>
        public Type Type { get; }

        public object State { get; }

        public TimeSpan Timeout { get; }
    }
}
