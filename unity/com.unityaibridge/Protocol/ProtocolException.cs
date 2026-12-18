#nullable enable

using System;

namespace UnityAiBridge.Protocol
{
    public enum ProtocolError
    {
        /// <summary>The frame exceeds the limit. The stream cannot be read any further.</summary>
        FrameTooLarge,

        /// <summary>The frame body is not valid JSON. The next frame can still be read.</summary>
        InvalidJson,

        /// <summary>Valid JSON, but not a known message. The next frame can still be read.</summary>
        InvalidMessage
    }

    public sealed class ProtocolException : Exception
    {
        public ProtocolException(ProtocolError error, string message, Exception? inner = null)
            : base(message, inner)
        {
            Error = error;
        }

        public ProtocolError Error { get; }
    }
}
