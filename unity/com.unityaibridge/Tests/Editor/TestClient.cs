using System;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The server's side of a connection. Reads block, but not longer than the time limit.</summary>
    internal sealed class TestClient : IDisposable
    {
        private const int TimeoutMs = 5000;

        private readonly TcpClient _client = new TcpClient { NoDelay = true, ReceiveTimeout = TimeoutMs, SendTimeout = TimeoutMs };
        private readonly FrameDecoder _decoder = new FrameDecoder();
        private readonly byte[] _buffer = new byte[64 * 1024];

        public TestClient(int port)
        {
            _client.Connect(IPAddress.Loopback, port);
        }

        /// <summary>Connects and passes the handshake.</summary>
        public static TestClient Enter(int port, string token)
        {
            var client = new TestClient(port);
            client.Hello(token);
            Assert.That(client.Receive(), Is.InstanceOf<WelcomeMessage>());
            return client;
        }

        public void Hello(string token, int version = ProtocolConstants.Version)
        {
            Send(new HelloMessage { ProtocolVersion = version, Token = token, SessionId = "s1", ClientName = "test" });
        }

        public void Send(BridgeMessage message)
        {
            SendBytes(FrameCodec.Encode(message));
        }

        public void SendBytes(byte[] bytes)
        {
            _client.GetStream().Write(bytes, 0, bytes.Length);
        }

        /// <summary>Null when the editor has closed the connection.</summary>
        public BridgeMessage Receive()
        {
            BridgeMessage message;
            while (!_decoder.TryRead(out message))
            {
                var count = _client.GetStream().Read(_buffer, 0, _buffer.Length);
                if (count == 0)
                {
                    return null;
                }

                _decoder.Append(_buffer, 0, count);
            }

            return message;
        }

        /// <summary>Skips messages of other types, such as events.</summary>
        public T Receive<T>()
            where T : BridgeMessage
        {
            while (true)
            {
                var message = Receive();
                Assert.That(message, Is.Not.Null, $"The connection was closed before {typeof(T).Name} came.");
                if (message is T expected)
                {
                    return expected;
                }
            }
        }

        public void Dispose()
        {
            _client.Close();
        }
    }
}
