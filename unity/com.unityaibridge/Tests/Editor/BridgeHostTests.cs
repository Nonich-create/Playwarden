using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The whole way of a command: from the instance file through the port to the tool and back.</summary>
    public class BridgeHostTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.host";
        private const string CompletionsKey = "UnityAiBridge.tests.host.completions";

        private string _directory;
        private BridgeHost _host;
        private bool _stopped;

        [SetUp]
        public void SetUp()
        {
            EditorPrefs.DeleteKey(PrefsKey);
            SessionState.EraseString(CompletionsKey);
            GateCompletion.Reset();
            _directory = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            _host = CreateHost();
            _host.Start();
            _stopped = false;
            Methods.Started = new ManualResetEventSlim();
            Methods.Release = new ManualResetEventSlim();
        }

        [TearDown]
        public void TearDown()
        {
            if (!_stopped)
            {
                _host.Stop(EditorState.ShuttingDown);
            }

            Directory.Delete(_directory, true);
            EditorPrefs.DeleteKey(PrefsKey);
            SessionState.EraseString(CompletionsKey);
            GateCompletion.Reset();
        }

        [Test]
        public void Instance_file_describes_this_editor()
        {
            var info = ReadFile();

            Assert.That(info.InstanceId, Is.EqualTo(ProjectIdentity.InstanceId));
            Assert.That(Directory.Exists(Path.Combine(info.ProjectPath, "Assets")), Is.True);
            Assert.That(info.Pid, Is.EqualTo(Process.GetCurrentProcess().Id));
            Assert.That(info.State, Is.EqualTo(EditorState.Ready));
            Assert.That(info.Token.Length, Is.EqualTo(64));
        }

        [Test]
        public async Task Client_lists_tools_and_calls_one()
        {
            await RunClient(client =>
            {
                client.Send(new ListToolsMessage());
                var tools = client.Receive<ToolListMessage>().Tools;
                Assert.That(tools.Select(t => t.Name), Is.EqualTo(new[] { "Begin", "Block", "Double" }));

                client.Send(Call("r1", "Double", new JObject { ["value"] = 21 }));
                var result = client.Receive<ResultMessage>();
                Assert.That(result.RequestId, Is.EqualTo("r1"));
                Assert.That((int)result.Data["value"], Is.EqualTo(42));
            });
        }

        [Test]
        public async Task Two_clients_work_at_the_same_time()
        {
            await Task.WhenAll(Enumerable.Range(1, 2).Select(number => RunClient(client =>
            {
                for (var i = 0; i < 20; i++)
                {
                    var id = $"c{number}-{i}";
                    client.Send(Call(id, "Double", new JObject { ["value"] = number * i }));
                    var result = client.Receive<ResultMessage>();
                    Assert.That(result.RequestId, Is.EqualTo(id));
                    Assert.That((int)result.Data["value"], Is.EqualTo(2 * number * i));
                }
            })));
        }

        [Test]
        public async Task Ping_is_answered_while_a_tool_blocks_the_main_thread()
        {
            await RunClient(client =>
            {
                client.Send(Call("r1", "Block"));
                Assert.That(Methods.Started.Wait(5000), Is.True);
                client.Send(new PingMessage());
                client.Receive<PongMessage>();
                Thread.Sleep(150);
                client.Send(new PingMessage());
                var pong = client.Receive<PongMessage>();
                Methods.Release.Set();

                Assert.That(pong.State, Is.EqualTo(EditorState.Executing));
                Assert.That(pong.MainThreadLagMs, Is.GreaterThanOrEqualTo(100));
                Assert.That(client.Receive<ResultMessage>().Ok, Is.True);
            });
        }

        [Test]
        public async Task Bad_calls_are_refused_without_the_queue()
        {
            await RunClient(client =>
            {
                foreach (var call in new[]
                {
                    Call("../r1", "Double", new JObject { ["value"] = 1 }),
                    Call("r2", "Double", new JObject { ["value"] = 1 }, 0),
                    Call("r3", "Doble"),
                    Call("r4", "Double", new JObject { ["value"] = "many" })
                })
                {
                    client.Send(call);
                    var result = client.Receive<ResultMessage>();
                    Assert.That(result.RequestId, Is.EqualTo(call.RequestId));
                    Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments), call.RequestId);
                }
            });
        }

        [Test]
        public void Reload_answers_everything_and_closes_the_port()
        {
            var before = ReadFile();
            using var client = TestClient.Enter(before.Port, before.Token);
            client.Send(Call("r1", "Double", new JObject { ["value"] = 1 }));
            client.Send(new PingMessage());
            client.Receive<PongMessage>(); // the command before it is in the queue by now

            Stop(EditorState.Reloading);

            var info = ReadFile();
            Assert.That(info.State, Is.EqualTo(EditorState.Reloading));
            Assert.That(info.Port, Is.Zero);
            Assert.That(info.Token, Is.Empty);
            Assert.That(client.Receive<EventMessage>().State, Is.EqualTo(EditorState.Reloading));
            Assert.That(client.Receive<ResultMessage>().Error.Code, Is.EqualTo(ErrorCodes.WrongEditorState));
            Assert.That(client.Receive(), Is.Null);
        }

        [Test]
        public void New_start_has_another_token()
        {
            var before = ReadFile();
            Stop(EditorState.Reloading);
            _host = CreateHost();
            _host.Start();
            _stopped = false;

            var after = ReadFile();
            Assert.That(after.State, Is.EqualTo(EditorState.Ready));
            Assert.That(after.Token, Is.Not.EqualTo(before.Token));
            TestClient.Enter(after.Port, after.Token).Dispose();
        }

        [Test]
        public void Closing_the_editor_removes_the_file()
        {
            Stop(EditorState.ShuttingDown);

            Assert.That(Directory.GetFiles(_directory), Is.Empty);
        }

        [Test]
        public void Start_fails_when_servers_cannot_learn_the_port()
        {
            var file = Path.Combine(_directory, "file");
            File.WriteAllText(file, "");

            Assert.That(() => CreateHost(file, Path.Combine(_directory, "other data")).Start(), Throws.InstanceOf<IOException>());
        }

        [Test]
        public void Failed_start_after_a_reload_removes_the_file_that_promises_the_bridge()
        {
            Stop(EditorState.Reloading);
            Assert.That(ReadFile().State, Is.EqualTo(EditorState.Reloading));
            var file = Path.Combine(_directory, "file");
            File.WriteAllText(file, "");
            LogAssert.Expect(LogType.Error, new Regex("The bridge did not start"));

            // The journal cannot be opened in a folder that is a file.
            var host = BridgeBootstrap.TryStart(() => CreateHost(data: file), new InstanceFile(_directory, ProjectIdentity.InstanceId));

            Assert.That(host, Is.Null);
            Assert.That(File.Exists(Path.Combine(_directory, ProjectIdentity.InstanceId + ".json")), Is.False);
        }

        [Test]
        public void Successful_start_goes_through_the_same_way_and_keeps_the_file()
        {
            Stop(EditorState.Reloading);

            _host = BridgeBootstrap.TryStart(() => CreateHost(), new InstanceFile(_directory, ProjectIdentity.InstanceId));
            _stopped = false;

            Assert.That(ReadFile().State, Is.EqualTo(EditorState.Ready));
        }

        [Test]
        public async Task Client_asks_about_its_commands_and_a_used_id_is_not_run_again()
        {
            await RunClient(client =>
            {
                client.Send(new QueryMessage { RequestId = "r1" });
                Assert.That(client.Receive<QueryResultMessage>().Status, Is.EqualTo(CommandStatus.NotReceived));

                client.Send(Call("r1", "Double", new JObject { ["value"] = 21 }));
                Assert.That((int)client.Receive<ResultMessage>().Data["value"], Is.EqualTo(42));
                // Nothing of a call with a used id is looked at, not even its tool.
                client.Send(Call("r1", "Doble", new JObject { ["value"] = "many" }, 0));
                Assert.That((int)client.Receive<ResultMessage>().Data["value"], Is.EqualTo(42));

                client.Send(new QueryMessage { RequestId = "r1" });
                var fate = client.Receive<QueryResultMessage>();
                Assert.That(fate.RequestId, Is.EqualTo("r1"));
                Assert.That(fate.Status, Is.EqualTo(CommandStatus.Succeeded));
                Assert.That((int)fate.Result.Data["value"], Is.EqualTo(42));
            });

            var entry = _host.Journal.Entries.Single();
            Assert.That(entry.RequestId, Is.EqualTo("r1"));
            Assert.That(entry.EditorSessionId, Is.EqualTo(EditorSession.Id));
            Assert.That(File.Exists(Path.Combine(_directory, "data", "journal.jsonl")), Is.True);
        }

        [Test]
        public async Task Operation_goes_on_over_a_reload_and_whoever_asks_gets_its_result()
        {
            var before = ReadFile();
            using (var client = TestClient.Enter(before.Port, before.Token))
            {
                client.Send(Call("r1", "Begin"));
                client.Send(new PingMessage());
                client.Receive<PongMessage>(); // the command before it is in the queue by now
                _host.Update();
                _host.Update();

                Stop(EditorState.Reloading);

                var last = new List<BridgeMessage>();
                for (var message = client.Receive(); message != null; message = client.Receive())
                {
                    last.Add(message);
                }

                Assert.That(last.OfType<ResultMessage>(), Is.Empty, "The operation goes on, so the client is told nothing about it.");
                Assert.That(last.OfType<EventMessage>().Last().State, Is.EqualTo(EditorState.Reloading));
            }

            _host = CreateHost();
            _host.Start();
            _stopped = false;

            await RunClient(client =>
            {
                client.Send(new QueryMessage { RequestId = "r1" });
                Assert.That(client.Receive<QueryResultMessage>().Status, Is.EqualTo(CommandStatus.Waiting));

                GateCompletion.Open = true;
                var result = client.Receive<ResultMessage>();
                Assert.That(result.RequestId, Is.EqualTo("r1"));
                Assert.That((string)result.Data["label"], Is.EqualTo("host"));

                client.Send(new QueryMessage { RequestId = "r1" });
                Assert.That(client.Receive<QueryResultMessage>().Status, Is.EqualTo(CommandStatus.Succeeded));
            });
        }

        [Test]
        public async Task Client_cancels_a_waiting_operation()
        {
            await RunClient(client =>
            {
                client.Send(Call("r1", "Begin"));
                client.Send(new QueryMessage { RequestId = "r1" });
                while (client.Receive<QueryResultMessage>().Status != CommandStatus.Waiting)
                {
                    client.Send(new QueryMessage { RequestId = "r1" });
                }

                client.Send(new CancelMessage { RequestId = "r1" });

                var result = client.Receive<ResultMessage>();
                Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
                Assert.That(GateCompletion.Cancelled, Is.EqualTo(new[] { "host" }));
            });
        }

        [Test]
        public void Start_puts_back_interrupted_files_and_removes_the_copies_of_forgotten_commands()
        {
            Stop(EditorState.Reloading);
            // Unity does not import a folder with such a name.
            const string folder = "Assets/AiBridgeHostTests~";
            var file = Path.Combine(ProjectIdentity.ProjectPath, folder, "a.txt");
            var copies = Path.Combine(_directory, "data", "backups", "r1");
            Directory.CreateDirectory(copies);
            File.WriteAllText(Path.Combine(copies, "manifest.json"), $"[{{\"path\":\"{folder}/a.txt\",\"existed\":true}}]");
            File.WriteAllText(Path.Combine(copies, "0.current"), "set aside");
            try
            {
                _host = CreateHost();
                _stopped = false;

                Assert.That(File.ReadAllText(file), Is.EqualTo("set aside"));
                Assert.That(Directory.Exists(copies), Is.False, "The journal does not know the command.");
            }
            finally
            {
                if (Directory.Exists(Path.GetDirectoryName(file)))
                {
                    Directory.Delete(Path.GetDirectoryName(file), true);
                }
            }
        }

        [Test]
        public void Copies_of_a_command_are_removed_when_a_rotation_forgets_it()
        {
            // Nothing is there, and nothing is made.
            _host.Files.For("r1").RegisterCreated("Assets/AiBridgeHostTests.txt");
            var copies = Path.Combine(_directory, "data", "backups", "r1");
            AddRecord("r1", 10);
            AddRecord("r2", 3000000);
            Assert.That(Directory.Exists(copies), Is.True);

            AddRecord("r3", 3000000);
            AddRecord("r4", 3000000);

            Assert.That(_host.Journal.Contains("r1"), Is.False);
            Assert.That(Directory.Exists(copies), Is.False);

            void AddRecord(string requestId, int size)
            {
                _host.Journal.Start(requestId, "look", null, false, null, AccessLevel.ReadOnly);
                var data = new JObject { ["text"] = new string('x', size) };
                _host.Journal.Finish(requestId, CommandStatus.Succeeded, new ResultMessage { RequestId = requestId, Ok = true, Data = data }, false);
            }
        }

        [TestCase(false, false, null, true)]
        [TestCase(false, true, null, false)]
        [TestCase(false, true, "0", false)]
        [TestCase(false, true, "1", true)]
        [TestCase(true, false, null, false)]
        [TestCase(true, true, "1", false)]
        public void Bridge_runs_only_in_the_main_editor(bool helper, bool batchMode, string variable, bool expected)
        {
            Assert.That(BridgeBootstrap.ShouldRun(helper, batchMode, variable), Is.EqualTo(expected));
        }

        /// <param name="data">Two working hosts cannot share the folder of the journal.</param>
        private BridgeHost CreateHost(string directory = null, string data = null)
        {
            var tools = new[] { nameof(Methods.Double), nameof(Methods.Block), nameof(Methods.Begin) }
                .Select(name => ToolTestHelper.Candidate(typeof(Methods), name));
            return new BridgeHost(
                ToolRegistry.Build(tools), new AccessPolicy(PrefsKey),
                new InstanceFile(directory ?? _directory, ProjectIdentity.InstanceId),
                data ?? Path.Combine(_directory, "data"), CompletionsKey, null);
        }

        /// <summary>Plays the server on a background thread while this one plays the editor.</summary>
        private async Task RunClient(Action<TestClient> play)
        {
            var info = ReadFile();
            var client = Task.Run(() =>
            {
                using var connection = TestClient.Enter(info.Port, info.Token);
                play(connection);
            });
            while (!client.IsCompleted)
            {
                _host.Update();
                await Task.Yield();
            }

            await client;
        }

        private void Stop(EditorState reason)
        {
            _host.Stop(reason);
            _stopped = true;
        }

        private InstanceInfo ReadFile()
        {
            return InstanceInfo.FromJson(File.ReadAllText(Path.Combine(_directory, ProjectIdentity.InstanceId + ".json")));
        }

        private static CallMessage Call(string requestId, string tool, JObject args = null, int timeoutMs = 10000)
        {
            return new CallMessage { RequestId = requestId, Tool = tool, Args = args ?? new JObject(), TimeoutMs = timeoutMs };
        }

        private static class Methods
        {
            public static ManualResetEventSlim Started;
            public static ManualResetEventSlim Release;

            public static object Double(int value) => new { Value = value * 2 };

            public static ToolResult Block()
            {
                Started.Set();
                Release.Wait(5000);
                return ToolResult.Ok();
            }

            public static ToolResult Begin()
            {
                return ToolResult.CompleteWhen<GateCompletion>(new { Label = "host" }, TimeSpan.FromSeconds(60));
            }
        }
    }
}
