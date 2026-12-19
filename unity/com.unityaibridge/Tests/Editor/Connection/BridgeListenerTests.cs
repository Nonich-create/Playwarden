using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Protocol;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Connection
{
    public class BridgeListenerTests
    {
        private BridgeListener _listener;

        [SetUp]
        public void SetUp()
        {
            _listener = new BridgeListener(
                () => new WelcomeMessage { InstanceId = "abc", UnityVersion = "6000.3", State = EditorState.Ready, EditorSessionId = "e1" },
                Handle);
            _listener.Start();
        }

        [TearDown]
        public void TearDown()
        {
            _listener.Stop(100);
        }

        [Test]
        public void Client_with_the_token_is_welcomed()
        {
            using var client = new TestClient(_listener.Port);

            client.Hello(_listener.Token);

            var welcome = (WelcomeMessage)client.Receive();
            Assert.That(welcome.InstanceId, Is.EqualTo("abc"));
            Assert.That(welcome.EditorSessionId, Is.EqualTo("e1"));
        }

        [TestCase("")]
        [TestCase("wrong")]
        public void Wrong_token_is_refused(string token)
        {
            LogAssert.Expect(LogType.Error, "[AI Bridge] A client was refused: The token is wrong.");
            using var client = new TestClient(_listener.Port);

            client.Hello(token);
            // Data after the refused greeting must not destroy the refusal on its way.
            client.Send(new ListToolsMessage());

            AssertRefused(client, ErrorCodes.AccessDenied, "token is wrong");
        }

        [TestCase(-1, "update the server")]
        [TestCase(1, "update the package")]
        public void Other_protocol_version_is_refused_with_both_versions_and_the_side_to_update(int difference, string advice)
        {
            const int own = ProtocolConstants.Version;
            var other = own + difference;
            LogAssert.Expect(LogType.Error, new Regex($"refused: The editor speaks version {own} .* version {other}"));
            using var client = new TestClient(_listener.Port);

            client.Hello(_listener.Token, other);

            AssertRefused(client, ErrorCodes.ProtocolMismatch, $"version {other}", advice);
        }

        [Test]
        public void Nothing_is_answered_before_the_greeting()
        {
            LogAssert.Expect(LogType.Error, new Regex("refused: The first message must be 'hello', not 'ping'"));
            using var client = new TestClient(_listener.Port);

            client.Send(new PingMessage());

            AssertRefused(client, ErrorCodes.ProtocolMismatch, "'hello'");
        }

        [Test]
        public void Http_request_of_a_browser_is_refused()
        {
            LogAssert.Expect(LogType.Error, new Regex("A client was refused: Frame of"));
            using var client = new TestClient(_listener.Port);

            client.SendBytes(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n\r\n"));

            AssertRefused(client, ErrorCodes.ProtocolMismatch, "exceeds the limit");
        }

        [Test]
        public void Large_greeting_is_refused_before_it_is_complete()
        {
            LogAssert.Expect(LogType.Error, new Regex("A client was refused: The client did not introduce itself"));
            using var client = new TestClient(_listener.Port);

            var bytes = new byte[200 * 1024];
            BitConverter.GetBytes(1024 * 1024).CopyTo(bytes, 0);
            client.SendBytes(bytes);

            AssertRefused(client, ErrorCodes.ProtocolMismatch, "introduce itself");
        }

        [TestCase(0)]
        [TestCase(3)]
        public void Client_that_does_not_introduce_itself_in_time_is_dropped_without_an_answer(int sentBytes)
        {
            const int limitMs = 200;
            var listener = new BridgeListener(() => new WelcomeMessage(), Handle, limitMs);
            listener.Start();
            try
            {
                using var client = new TestClient(listener.Port);
                var clock = Stopwatch.StartNew();
                client.SendBytes(new byte[sentBytes]);

                Assert.That(client.Receive(), Is.Null);
                Assert.That(clock.ElapsedMilliseconds, Is.InRange(limitMs / 2, 3000));
                using var next = TestClient.Enter(listener.Port, listener.Token);
            }
            finally
            {
                listener.Stop(100);
            }

            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void Time_limit_of_the_greeting_does_not_concern_a_client_that_was_welcomed()
        {
            var listener = new BridgeListener(() => new WelcomeMessage(), Handle, 200);
            listener.Start();
            try
            {
                using var client = TestClient.Enter(listener.Port, listener.Token);
                Thread.Sleep(500);
                client.Send(new QueryMessage { RequestId = "a" });

                Assert.That(client.Receive<QueryResultMessage>().RequestId, Is.EqualTo("a"));
            }
            finally
            {
                listener.Stop(100);
            }
        }

        [Test]
        public void Handler_is_told_the_name_and_the_session_of_the_client()
        {
            var names = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var listener = new BridgeListener(
                () => new WelcomeMessage(),
                (message, send, client) =>
                {
                    names.Enqueue(client);
                    send(new QueryResultMessage { RequestId = "a" });
                });
            listener.Start();
            try
            {
                using var client = TestClient.Enter(listener.Port, listener.Token);
                client.Send(new QueryMessage { RequestId = "a" });

                client.Receive<QueryResultMessage>();

                Assert.That(names, Is.EqualTo(new[] { "test s1" }));
            }
            finally
            {
                listener.Stop(100);
            }
        }

        [Test]
        public void Frame_over_the_limit_ends_only_the_session_that_has_sent_it()
        {
            LogAssert.Expect(LogType.Error, new Regex("Client 'test s1' is disconnected: Frame of .* exceeds the limit"));
            using var staying = TestClient.Enter(_listener.Port, _listener.Token);
            using var client = TestClient.Enter(_listener.Port, _listener.Token);

            client.SendBytes(BitConverter.GetBytes(ProtocolConstants.MaxFrameBytes + 1));

            Assert.That(client.Receive(), Is.Null);
            staying.Send(new QueryMessage { RequestId = "a" });
            Assert.That(staying.Receive<QueryResultMessage>().RequestId, Is.EqualTo("a"));
        }

        [Test]
        public void Two_clients_get_their_own_answers_and_common_events()
        {
            using var first = TestClient.Enter(_listener.Port, _listener.Token);
            using var second = TestClient.Enter(_listener.Port, _listener.Token);

            first.Send(new QueryMessage { RequestId = "a" });
            second.Send(new QueryMessage { RequestId = "b" });
            Assert.That(first.Receive<QueryResultMessage>().RequestId, Is.EqualTo("a"));
            Assert.That(second.Receive<QueryResultMessage>().RequestId, Is.EqualTo("b"));

            _listener.Broadcast(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Compiling });
            Assert.That(first.Receive<EventMessage>().State, Is.EqualTo(EditorState.Compiling));
            Assert.That(second.Receive<EventMessage>().State, Is.EqualTo(EditorState.Compiling));
        }

        [Test]
        public void Client_that_leaves_does_not_disturb_the_other()
        {
            using var staying = TestClient.Enter(_listener.Port, _listener.Token);
            var leaving = TestClient.Enter(_listener.Port, _listener.Token);
            leaving.Dispose();

            for (var i = 0; i < 10; i++)
            {
                _listener.Broadcast(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Ready });
            }

            for (var i = 0; i < 10; i++)
            {
                staying.Receive<EventMessage>();
            }
        }

        [Test]
        public void Unreadable_message_is_skipped()
        {
            LogAssert.Expect(LogType.Error, new Regex("A message of client 'test s1' is skipped: Unknown message kind 'dance'"));
            using var client = TestClient.Enter(_listener.Port, _listener.Token);

            var body = Encoding.UTF8.GetBytes("{\"kind\":\"dance\"}");
            client.SendBytes(BitConverter.GetBytes(body.Length).Concat(body).ToArray());
            client.Send(new QueryMessage { RequestId = "a" });

            Assert.That(client.Receive<QueryResultMessage>().RequestId, Is.EqualTo("a"));
        }

        [Test]
        public void Failure_of_the_handler_does_not_end_the_session()
        {
            LogAssert.Expect(LogType.Error, new Regex("Message 'cancel' of client 'test s1' was not handled"));
            using var client = TestClient.Enter(_listener.Port, _listener.Token);

            client.Send(new CancelMessage { RequestId = "a" });
            client.Send(new QueryMessage { RequestId = "b" });

            Assert.That(client.Receive<QueryResultMessage>().RequestId, Is.EqualTo("b"));
        }

        [Test]
        public void Result_that_is_too_large_is_replaced_by_an_error()
        {
            using var client = TestClient.Enter(_listener.Port, _listener.Token);

            client.Send(new CallMessage { RequestId = "big", Tool = "t", TimeoutMs = 1 });

            var result = client.Receive<ResultMessage>();
            Assert.That(result.RequestId, Is.EqualTo("big"));
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.ToolFailed));
            Assert.That(result.Error.Message, Does.Contain("was executed").And.Contain("exceeds the limit"));
            Assert.That(result.Persistent, Is.True);
        }

        [Test]
        public void Stop_closes_connections_with_a_pending_read_at_once()
        {
            using var idle = TestClient.Enter(_listener.Port, _listener.Token);
            // Connected, but still silent: the editor waits for its greeting.
            using var silent = new TestClient(_listener.Port);

            var clock = Stopwatch.StartNew();
            _listener.Stop(1000);

            Assert.That(clock.ElapsedMilliseconds, Is.LessThan(900));
            Assert.That(idle.Receive(), Is.Null);
            Assert.Throws<SocketException>(() => new TestClient(_listener.Port));
        }

        [Test]
        public void Stop_sends_what_is_queued()
        {
            using var client = TestClient.Enter(_listener.Port, _listener.Token);

            for (var i = 0; i < 100; i++)
            {
                _listener.Broadcast(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Reloading });
            }

            _listener.Stop(1000);

            Assert.That(Enumerable.Range(0, 100).All(_ => client.Receive() is EventMessage));
            Assert.That(client.Receive(), Is.Null);
        }

        [Test]
        public void Stop_does_not_wait_for_a_client_that_does_not_read()
        {
            using var client = TestClient.Enter(_listener.Port, _listener.Token);
            var big = new ResultMessage { RequestId = "a", Ok = true, Data = new string('x', 8 * 1024 * 1024) };
            for (var i = 0; i < 4; i++)
            {
                _listener.Broadcast(big);
            }

            var clock = Stopwatch.StartNew();
            _listener.Stop(200);

            Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1200));
        }

        // Background thread.
        private static void Handle(BridgeMessage message, Action<BridgeMessage> send)
        {
            switch (message)
            {
                case QueryMessage query:
                    send(new QueryResultMessage { RequestId = query.RequestId, Status = CommandStatus.Queued });
                    break;
                case CallMessage call:
                    var data = new string('x', ProtocolConstants.MaxFrameBytes);
                    send(new ResultMessage { RequestId = call.RequestId, Ok = true, Data = new JValue(data), Persistent = true });
                    break;
                default:
                    throw new InvalidOperationException("boom");
            }
        }

        private static void AssertRefused(TestClient client, string code, string text, string hint = "")
        {
            var refusal = (ResultMessage)client.Receive();
            Assert.That(refusal.RequestId, Is.Empty);
            Assert.That(refusal.Ok, Is.False);
            Assert.That(refusal.Error.Code, Is.EqualTo(code));
            Assert.That(refusal.Error.Message, Does.Contain(text));
            Assert.That(refusal.Error.Hint ?? "", Does.Contain(hint));
            Assert.That(client.Receive(), Is.Null);
        }
    }
}
