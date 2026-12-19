#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Connection
{
    /// <summary>Accepts clients on a random port of this machine and keeps their sessions.</summary>
    internal sealed class BridgeListener
    {
        private readonly Func<WelcomeMessage> _welcome;
        private readonly Action<BridgeMessage, Action<BridgeMessage>, string> _handle;
        private readonly int _handshakeTimeoutMs;
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Thread _accepting;

        // Guards _sessions and _stopped.
        private readonly object _gate = new object();
        private readonly HashSet<ClientSession> _sessions = new HashSet<ClientSession>();
        private bool _stopped;

        /// <param name="welcome">Describes the editor to a new client. Called on a background thread.</param>
        /// <param name="handle">Gets messages and the way to answer them on background threads and must not block them.</param>
        /// <param name="handshakeTimeoutMs">How long a client may take to send <c>hello</c>.</param>
        public BridgeListener(
            Func<WelcomeMessage> welcome,
            Action<BridgeMessage, Action<BridgeMessage>> handle,
            int handshakeTimeoutMs = ClientSession.DefaultHandshakeTimeoutMs)
            : this(welcome, (message, send, _) => handle(message, send), handshakeTimeoutMs)
        {
        }

        /// <param name="welcome">Describes the editor to a new client. Called on a background thread.</param>
        /// <param name="handle">
        /// Gets messages, the way to answer them and the name of the client on background threads and must not block them.
        /// </param>
        /// <param name="handshakeTimeoutMs">How long a client may take to send <c>hello</c>.</param>
        public BridgeListener(
            Func<WelcomeMessage> welcome,
            Action<BridgeMessage, Action<BridgeMessage>, string> handle,
            int handshakeTimeoutMs = ClientSession.DefaultHandshakeTimeoutMs)
        {
            _welcome = welcome;
            _handle = handle;
            _handshakeTimeoutMs = handshakeTimeoutMs;
            _accepting = new Thread(Accept) { IsBackground = true, Name = "AI Bridge listener" };
        }

        /// <summary>The secret that clients must know. Never goes to the log.</summary>
        public string Token { get; } = CreateToken();

        public int Port { get; private set; }

        public void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting.Start();
        }

        /// <summary>The clients that have introduced themselves, the oldest first. Any thread.</summary>
        public IReadOnlyList<ClientInfo> Clients()
        {
            return GetSessions().Select(s => s.Describe()).Where(c => c != null).Select(c => c!).OrderBy(c => c.ConnectedAt).ToList();
        }

        /// <summary>Any thread, never blocks.</summary>
        public void Broadcast(BridgeMessage message)
        {
            foreach (var session in GetSessions())
            {
                session.Send(message);
            }
        }

        /// <summary>
        /// Closes the port and all sessions. Waits for the threads to end, because a thread that still runs
        /// would hold the domain reload.
        /// </summary>
        /// <param name="flushMs">Time for the queued messages of all clients to leave.</param>
        public void Stop(int flushMs)
        {
            lock (_gate)
            {
                _stopped = true;
            }

            _listener.Stop();
            var sessions = GetSessions();
            foreach (var session in sessions)
            {
                session.CompleteSending();
            }

            var clock = Stopwatch.StartNew();
            var ended = true;
            foreach (var session in sessions)
            {
                ended &= session.Close(Math.Max(0, flushMs - (int)clock.ElapsedMilliseconds));
            }

            ended &= !_accepting.IsAlive || _accepting.Join(500);
            if (!ended)
            {
                BridgeLog.Error("Network threads did not end in time. The next script reload may take long.");
            }
        }

        private List<ClientSession> GetSessions()
        {
            lock (_gate)
            {
                return _sessions.ToList();
            }
        }

        private void Accept()
        {
            while (true)
            {
                try
                {
                    Add(_listener.AcceptSocket());
                }
                catch (Exception e) when (!(e is ThreadAbortException))
                {
                    lock (_gate)
                    {
                        if (_stopped)
                        {
                            return;
                        }
                    }

                    BridgeLog.Trace($"A connection was not accepted: {e.Message}");
                    // The fault may stay for a while, and the loop must not take a whole processor core.
                    Thread.Sleep(100);
                }
            }
        }

        private void Add(Socket socket)
        {
            var session = new ClientSession(socket, Token, _welcome, _handle, Remove, _handshakeTimeoutMs);
            lock (_gate)
            {
                if (_stopped)
                {
                    socket.Close();
                    return;
                }

                _sessions.Add(session);
                session.Start();
            }
        }

        private void Remove(ClientSession session)
        {
            lock (_gate)
            {
                _sessions.Remove(session);
            }
        }

        private static string CreateToken()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create())
            {
                random.GetBytes(bytes);
            }

            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }
    }
}
