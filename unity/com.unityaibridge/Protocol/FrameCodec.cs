#nullable enable

using System;
using System.IO;

namespace UnityAiBridge.Protocol
{
    /// <summary>
    /// Frame format: 4 bytes of little-endian body length, then the body as UTF-8 JSON.
    /// </summary>
    public static class FrameCodec
    {
        internal const int HeaderBytes = 4;

        /// <summary>Returns a complete frame, ready to be sent.</summary>
        /// <exception cref="ProtocolException">The message is larger than the limit.</exception>
        public static byte[] Encode(BridgeMessage message)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            using (var stream = new MemoryStream())
            {
                stream.SetLength(HeaderBytes);
                stream.Position = HeaderBytes;
                MessageSerializer.Write(stream, message);

                var length = stream.Length - HeaderBytes;
                if (length > ProtocolConstants.MaxFrameBytes)
                {
                    throw TooLarge(length);
                }

                var frame = stream.ToArray();
                frame[0] = (byte)length;
                frame[1] = (byte)(length >> 8);
                frame[2] = (byte)(length >> 16);
                frame[3] = (byte)(length >> 24);
                return frame;
            }
        }

        internal static ProtocolException TooLarge(long length)
        {
            return new ProtocolException(
                ProtocolError.FrameTooLarge,
                $"Frame of {length} bytes exceeds the limit of {ProtocolConstants.MaxFrameBytes} bytes.");
        }
    }

    /// <summary>
    /// Collects bytes as they arrive and cuts them into messages. Does no I/O. Not thread-safe.
    /// </summary>
    public sealed class FrameDecoder
    {
        private byte[] _buffer = new byte[4096];
        private int _start;
        private int _end;

        /// <summary>True when the stream may end here without losing a frame.</summary>
        public bool IsEmpty => _start == _end;

        public void Append(byte[] data, int offset, int count)
        {
            EnsureSpace(count);
            Buffer.BlockCopy(data, offset, _buffer, _end, count);
            _end += count;
        }

        /// <summary>Takes the next message; false when its bytes have not all arrived yet.</summary>
        /// <exception cref="ProtocolException">
        /// After <see cref="ProtocolError.FrameTooLarge"/> the connection must be closed.
        /// After other errors the bad frame is skipped and reading can go on.
        /// </exception>
        public bool TryRead(out BridgeMessage? message)
        {
            message = null;
            var available = _end - _start;
            if (available < FrameCodec.HeaderBytes)
            {
                return false;
            }

            var length = (uint)(_buffer[_start]
                                | (_buffer[_start + 1] << 8)
                                | (_buffer[_start + 2] << 16)
                                | (_buffer[_start + 3] << 24));
            if (length > ProtocolConstants.MaxFrameBytes)
            {
                throw FrameCodec.TooLarge(length);
            }

            if (available - FrameCodec.HeaderBytes < length)
            {
                return false;
            }

            var body = _start + FrameCodec.HeaderBytes;
            _start = body + (int)length;
            message = MessageSerializer.Read(_buffer, body, (int)length);
            return true;
        }

        // Grows with the bytes received, not with the announced length:
        // a peer without a token must not be able to reserve 32 MB with four bytes.
        private void EnsureSpace(int count)
        {
            if (_buffer.Length - _end >= count)
            {
                return;
            }

            var used = _end - _start;
            var target = _buffer;
            if (used + count > _buffer.Length)
            {
                target = new byte[Math.Max(used + count, _buffer.Length * 2)];
            }

            Buffer.BlockCopy(_buffer, _start, target, 0, used);
            _buffer = target;
            _start = 0;
            _end = used;
        }
    }
}
