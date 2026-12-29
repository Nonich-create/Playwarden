#nullable enable

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using Playwarden.Protocol;

namespace Playwarden.Editor.Connection
{
    /// <summary>What the window shows about a connected client.</summary>
    internal sealed class ClientInfo
    {
        public ClientInfo(string name, DateTime connectedAt, DateTime lastMessageAt, int calls)
        {
            Name = name;
            ConnectedAt = connectedAt;
            LastMessageAt = lastMessageAt;
            Calls = calls;
        }

        /// <summary>What the client called itself, and its session.</summary>
        public string Name { get; }

        /// <summary>UTC.</summary>
        public DateTime ConnectedAt { get; }

        /// <summary>UTC.</summary>
        public DateTime LastMessageAt { get; }

        /// <summary>How many commands it has sent.</summary>
        public int Calls { get; }
    }

    /// <summary>
    /// One connected client. It has a thread that reads and a thread that writes, and neither ever waits
    /// for the main thread: the client gets its answers also while the editor is busy.
    /// </summary>
    internal sealed class ClientSession
    {
        public const int DefaultHandshakeTimeoutMs = 5000;

        // A peer that has not shown the token must not make the editor store megabytes.
        private const int MaxHandshakeBytes = 64 * 1024;

        // Answers for a client that has stopped reading must not pile up in memory.
        private const int SendTimeoutMs = 10000;

        // How long the client may take to read why it was refused.
        private const int RefusalTimeoutMs = 1000;

        private readonly Socket _socket;
        private readonly string _token;
        private readonly Func<WelcomeMessage> _welcome;
        private readonly Action<BridgeMessage, Action<BridgeMessage>, string> _handle;
        private readonly Action<ClientSession> _closed;
        private readonly int _handshakeTimeoutMs;
        private readonly Thread _reader;
        private readonly Thread _writer;
        private readonly BlockingCollection<BridgeMessage> _outgoing = new BlockingCollection<BridgeMessage>();

        // Guards additions to _outgoing and _ready.
        private readonly object _gate = new object();
        private bool _ready;

        private string _name = "unknown";
        private long _connectedAt;
        private long _lastMessageAt;
        private int _calls;

        /// <param name="socket">The session closes it.</param>
        /// <param name="token">What the client must send in <c>hello</c>.</param>
        /// <param name="welcome">Called on a background thread.</param>
        /// <param name="handle">
        /// Gets messages, the way to answer them and the name of this client (its name and session) on a background thread
        /// and must not block it.
        /// </param>
        /// <param name="closed">Called once on a background thread.</param>
        /// <param name="handshakeTimeoutMs">How long the client may take to send <c>hello</c>.</param>
        public ClientSession(
            Socket socket,
            string token,
            Func<WelcomeMessage> welcome,
            Action<BridgeMessage, Action<BridgeMessage>, string> handle,
            Action<ClientSession> closed,
            int handshakeTimeoutMs)
        {
            _socket = socket;
            _socket.NoDelay = true;
            _socket.SendTimeout = SendTimeoutMs;
            _token = token;
            _welcome = welcome;
            _handle = handle;
            _closed = closed;
            _handshakeTimeoutMs = handshakeTimeoutMs;
            _reader = new Thread(Read) { IsBackground = true, Name = "Playwarden reader" };
            _writer = new Thread(Write) { IsBackground = true, Name = "Playwarden writer" };
        }

        public void Start()
        {
            _writer.Start();
            _reader.Start();
        }

        /// <summary>Any thread. Null before the handshake and after the end of the session.</summary>
        public ClientInfo? Describe()
        {
            lock (_gate)
            {
                return _ready && !_outgoing.IsAddingCompleted
                    ? new ClientInfo(_name, new DateTime(Interlocked.Read(ref _connectedAt), DateTimeKind.Utc),
                        new DateTime(Interlocked.Read(ref _lastMessageAt), DateTimeKind.Utc), Volatile.Read(ref _calls))
                    : null;
            }
        }

        /// <summary>Any thread, never blocks. Does nothing before the handshake and after the end of the session.</summary>
        public void Send(BridgeMessage message)
        {
            lock (_gate)
            {
                if (_ready && !_outgoing.IsAddingCompleted)
                {
                    _outgoing.Add(message);
                }
            }
        }

        /// <summary>Lets the session send what is already queued and takes nothing more.</summary>
        public void CompleteSending()
        {
            lock (_gate)
            {
                _outgoing.CompleteAdding();
            }
        }

        /// <summary>Closes the connection, also in the middle of a read or a write.</summary>
        /// <param name="flushMs">Time for the queued messages to leave.</param>
        /// <returns>False when a thread of the session is still running.</returns>
        public bool Close(int flushMs)
        {
            const int exitMs = 500;

            CompleteSending();
            _writer.Join(flushMs);
            _socket.Close();
            return _reader.Join(exitMs) && _writer.Join(exitMs);
        }

        private void Read()
        {
            var decoder = new FrameDecoder();
            var buffer = new byte[64 * 1024];
            try
            {
                if (!Authenticate(decoder, buffer))
                {
                    return;
                }

                BridgeLog.Trace($"Client '{_name}' connected.");
                do
                {
                    HandleReceived(decoder);
                }
                while (Receive(decoder, buffer) > 0);

                BridgeLog.Trace($"Client '{_name}' disconnected.");
            }
            catch (Exception e) when (e is SocketException || e is ObjectDisposedException)
            {
                BridgeLog.Trace($"Connection with client '{_name}' is closed: {e.Message}");
            }
            catch (ProtocolException e)
            {
                BridgeLog.Error($"Client '{_name}' is disconnected: {e.Message}");
            }
            finally
            {
                CompleteSending();
                _socket.Close();
                _closed(this);
                BridgeActivity.Touch();
            }
        }

        private bool Authenticate(FrameDecoder decoder, byte[] buffer)
        {
            BridgeMessage? first;
            var clock = Stopwatch.StartNew();
            var received = 0;
            try
            {
                while (!decoder.TryRead(out first))
                {
                    if (received > MaxHandshakeBytes)
                    {
                        return Refuse(buffer, ErrorCodes.ProtocolMismatch, "The client did not introduce itself.");
                    }

                    var left = _handshakeTimeoutMs - (int)clock.ElapsedMilliseconds;
                    if (left <= 0)
                    {
                        return GiveUp();
                    }

                    _socket.ReceiveTimeout = left;
                    var count = Receive(decoder, buffer);
                    if (count == 0)
                    {
                        return false;
                    }

                    received += count;
                }
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut || e.SocketErrorCode == SocketError.WouldBlock)
            {
                return GiveUp();
            }
            catch (ProtocolException e)
            {
                return Refuse(buffer, ErrorCodes.ProtocolMismatch, e.Message);
            }

            if (!(first is HelloMessage hello))
            {
                return Refuse(buffer, ErrorCodes.ProtocolMismatch, $"The first message must be 'hello', not '{first!.Kind}'.");
            }

            if (!IsSame(hello.Token, _token))
            {
                return Refuse(
                    buffer, ErrorCodes.AccessDenied, "The token is wrong.",
                    "Read the instance file again: the port and the token change after every script reload.");
            }

            if (hello.ProtocolVersion != ProtocolConstants.Version)
            {
                return Refuse(
                    buffer, ErrorCodes.ProtocolMismatch,
                    $"The editor speaks version {ProtocolConstants.Version} of the protocol, the client speaks version {hello.ProtocolVersion}.",
                    (hello.ProtocolVersion < ProtocolConstants.Version
                        ? "The server Playwarden.Server is older than the Unity package com.nonichcreate.playwarden in this project: update the server and start it again."
                        : "The Unity package com.nonichcreate.playwarden in this project is older than the server: update the package.")
                    + " The two are released together and must have the same version.");
            }

            _socket.ReceiveTimeout = 0;
            _name = $"{hello.ClientName} {hello.SessionId}";
            lock (_gate)
            {
                if (_outgoing.IsAddingCompleted)
                {
                    return false;
                }

                // Under the lock: a change of the state is either in the welcome or sent after it.
                _outgoing.Add(_welcome());
                Interlocked.Exchange(ref _connectedAt, DateTime.UtcNow.Ticks);
                Interlocked.Exchange(ref _lastMessageAt, DateTime.UtcNow.Ticks);
                _ready = true;
            }

            BridgeActivity.Touch();
            return true;
        }

        // Being slow is not a conflict of versions: an answer would keep a server from trying again.
        private static bool GiveUp()
        {
            BridgeLog.Trace("A client did not introduce itself in time, its connection is closed.");
            return false;
        }

        /// <summary>The protocol has no message for a refusal: it is a failed result without a request id.</summary>
        private bool Refuse(byte[] buffer, string code, string message, string? hint = null)
        {
            BridgeLog.Error($"A client was refused: {message}");
            lock (_gate)
            {
                if (_outgoing.IsAddingCompleted)
                {
                    return false;
                }

                _outgoing.Add(new ResultMessage
                {
                    RequestId = "",
                    Ok = false,
                    Error = new ErrorInfo { Code = code, Message = message, Hint = hint }
                });
                _outgoing.CompleteAdding();
            }

            // Closing with unread data resets the connection, and the client would never see the answer.
            _writer.Join(RefusalTimeoutMs);
            try
            {
                var clock = Stopwatch.StartNew();
                _socket.ReceiveTimeout = RefusalTimeoutMs;
                while (clock.ElapsedMilliseconds < RefusalTimeoutMs && _socket.Receive(buffer) > 0)
                {
                }
            }
            catch (SocketException)
            {
                // The client is silent or gone. The refusal itself is already in the log.
            }

            return false;
        }

        private int Receive(FrameDecoder decoder, byte[] buffer)
        {
            var count = _socket.Receive(buffer);
            decoder.Append(buffer, 0, count);
            return count;
        }

        private void HandleReceived(FrameDecoder decoder)
        {
            while (true)
            {
                BridgeMessage? message;
                try
                {
                    if (!decoder.TryRead(out message))
                    {
                        return;
                    }
                }
                catch (ProtocolException e) when (e.Error != ProtocolError.FrameTooLarge)
                {
                    BridgeLog.Error($"A message of client '{_name}' is skipped: {e.Message}");
                    continue;
                }

                // Pings arrive every few seconds and are not a reason to redraw anything.
                Interlocked.Exchange(ref _lastMessageAt, DateTime.UtcNow.Ticks);
                if (message is CallMessage)
                {
                    Interlocked.Increment(ref _calls);
                }

                try
                {
                    _handle(message!, Send, _name);
                }
                catch (Exception e) when (!(e is ThreadAbortException))
                {
                    BridgeLog.Error($"Message '{message!.Kind}' of client '{_name}' was not handled.", e);
                }
            }
        }

        private void Write()
        {
            try
            {
                foreach (var message in _outgoing.GetConsumingEnumerable())
                {
                    var frame = Encode(message);
                    for (var sent = 0; sent < frame.Length;)
                    {
                        sent += _socket.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                    }
                }

                _socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception e) when (!(e is ThreadAbortException))
            {
                if (!(e is SocketException || e is ObjectDisposedException))
                {
                    BridgeLog.Error($"Sending to client '{_name}' failed.", e);
                }

                // Ends the reader too, and it reports the end of the session.
                _socket.Close();
            }
        }

        private static byte[] Encode(BridgeMessage message)
        {
            try
            {
                return FrameCodec.Encode(message);
            }
            catch (ProtocolException e) when (message is ResultMessage)
            {
                // The client waits for this request, so it must get an answer.
                var result = (ResultMessage)message;
                return FrameCodec.Encode(new ResultMessage
                {
                    RequestId = result.RequestId,
                    Ok = false,
                    Error = new ErrorInfo
                    {
                        Code = ErrorCodes.ToolFailed,
                        Message = $"The command was executed, but its result cannot be sent. {e.Message}",
                        Hint = "Do not repeat a command that changes something. Ask for less data."
                    },
                    PlayMode = result.PlayMode,
                    Persistent = result.Persistent,
                    DryRun = result.DryRun
                });
            }
        }

        // Takes the same time wherever the first difference is.
        private static bool IsSame(string given, string expected)
        {
            var difference = given.Length ^ expected.Length;
            for (var i = 0; i < given.Length && i < expected.Length; i++)
            {
                difference |= given[i] ^ expected[i];
            }

            return difference == 0;
        }
    }
}
