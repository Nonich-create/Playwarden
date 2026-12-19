using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Editor.UI;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Tests.UI
{
    /// <summary>The window of the bridge, with a real bridge behind it: what it shows, and what its buttons do.</summary>
    public class BridgePanelTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.panel";
        private const string CompletionsKey = "UnityAiBridge.tests.panel.completions";
        private const string Folder = "Assets/AiBridgePanelTests";
        private const string Scene = Folder + "/Level.unity";

        private string _directory;
        private AccessPolicy _policy;
        private BridgeHost _host;
        private bool _hostStopped;
        private bool _present;
        private EditorWindow _window;
        private BridgePanel _panel;
        private int _number;
        private Func<CheckpointService> _previousService;
        private string _question;
        private bool _agrees;

        private VisualElement Root => _window.rootVisualElement;

        [SetUp]
        public void SetUp()
        {
            Clean();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            BridgeLog.Clear();
            _directory = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            _policy = new AccessPolicy(PrefsKey);
            _host = CreateHost();
            _host.Start();
            _hostStopped = false;
            _present = true;
            _number = 0;
            _previousService = CheckpointTools.Service;
            CheckpointTools.Service = () => _host.Checkpoints;
            // In the test runner a compilation may wait until the last test has ended.
            _host.Checkpoints.IsBusy = () => false;
            _question = null;
            _agrees = true;
            Show();
        }

        [TearDown]
        public void TearDown()
        {
            _window.Close();
            CheckpointTools.Service = _previousService;
            if (!_hostStopped)
            {
                _host.Stop(EditorState.ShuttingDown);
            }

            Directory.Delete(_directory, true);
            Clean();
            Undo.ClearAll();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            BridgeLog.Clear();
        }

        private static void Clean()
        {
            EditorPrefs.DeleteKey(PrefsKey);
            EditorPrefs.DeleteKey(PrefsKey + ".stopped");
            SessionState.EraseString(CompletionsKey);
            SessionState.EraseBool(CompletionsKey + ".disconnected");
        }

        [Test]
        public void Window_has_every_button_of_the_plan_with_a_tip_that_says_what_it_does_not_do()
        {
            var texts = new[]
            {
                ("button-start", "Start"), ("button-connect", "Connect"), ("button-disconnect", "Disconnect"), ("button-reconnect", "Reconnect"),
                ("button-cancel-current", "Cancel Current"), ("button-cancel-all", "Cancel All"), ("button-emergency-stop", "Emergency Stop"),
                ("button-clear-logs", "Clear Logs"), ("button-refresh-tools", "Refresh Tools")
            };

            foreach (var (name, text) in texts)
            {
                Assert.That(Root.Q<Button>(name).text, Is.EqualTo(text), name);
                Assert.That(Root.Q<Button>(name).tooltip, Is.Not.Empty, name);
            }

            // The user must know what is not stopped.
            Assert.That(Root.Q<Button>("button-emergency-stop").tooltip, Does.Contain("cannot interrupt a tool that holds the editor")
                .And.Contain("Code that already started goes on: update handlers, threads").And.Contain("restart the editor"));
            Assert.That(Root.Q<Button>("button-disconnect").tooltip, Does.Contain("drops the commands that have not started").And.Contain("Cancel All"));
            Assert.That(Root.Q<Button>("button-cancel-current").tooltip, Does.Contain("cannot be interrupted"));
            Assert.That(Root.Q<Button>("button-connect").tooltip, Does.Contain("does not lift the Emergency Stop"));
        }

        [Test]
        public void Window_without_agents_shows_a_working_bridge_with_nothing_to_do()
        {
            var info = ReadFile();

            Assert.That(Rows("connection-rows"), Does.Contain("Bridge: Running").And.Contain("Connection: Connected").And.Contain($"Address: 127.0.0.1:{info.Port}"));
            Assert.That(Rows("connection-rows"), Does.Contain($"Instance: {ProjectIdentity.InstanceId}"));
            Assert.That(Texts("agents-list"), Is.EqualTo(new[] { "No agent is connected." }));
            Assert.That(Texts("current-list"), Is.EqualTo(new[] { "Nothing runs." }));
            Assert.That(Texts("queue-list"), Is.EqualTo(new[] { "The queue is empty." }));
            Assert.That(Texts("log-list"), Is.EqualTo(new[] { "Nothing to report." }));
            Assert.That(Root.Q("banner").style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(Enabled(), Is.EquivalentTo(new[] { "button-disconnect", "button-reconnect", "button-emergency-stop", "button-refresh-tools" }));
        }

        [Test]
        public void Agents_and_their_commands_are_listed_and_their_words_are_plain_text()
        {
            var info = ReadFile();
            using var client = new TestClient(info.Port);
            client.Send(new HelloMessage { ProtocolVersion = ProtocolConstants.Version, Token = info.Token, SessionId = "s1", ClientName = "<color=red>" + new string('x', 300) });
            client.Receive<WelcomeMessage>();
            client.Send(Call("r1", "Look"));
            client.Send(Call("r2", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();

            _panel.Refresh();

            var agent = Root.Q("agents-list").Query<Label>().ToList().Single();
            Assert.That(agent.text, Does.StartWith("<color=red>xxx"), "Shown as it is.");
            Assert.That(agent.enableRichText, Is.False);
            Assert.That(agent.text.Length, Is.LessThan(200), "A long name is cut.");
            Assert.That(agent.text, Does.Contain("2 commands"));
            Assert.That(Texts("queue-list").Select(t => t.Substring(0, 8)), Is.EqualTo(new[] { "1. Look ", "2. Look " }));
            Assert.That(Texts("queue-list")[0], Does.Contain("<color=red>").And.Contain("waits for its turn"));
            Assert.That(Root.Q<Button>("button-cancel-all").enabledSelf, Is.True);
            Assert.That(Root.Q<Button>("button-cancel-current").enabledSelf, Is.False, "Nothing runs, the commands wait.");
        }

        [Test]
        public void Emergency_stop_button_stops_everything_tells_what_it_did_and_start_lets_go()
        {
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r1", "Look"));
            client.Send(Call("r2", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();

            Press("button-emergency-stop");

            Assert.That(_host.IsStopped, Is.True);
            Assert.That(client.Receive<ResultMessage>().Error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
            Assert.That(client.Receive<ResultMessage>().Error.Code, Is.EqualTo(ErrorCodes.AgentStopped), "The queue is dropped.");
            Assert.That(Root.Q("banner").style.display.value, Is.EqualTo(DisplayStyle.Flex));
            Assert.That(Root.Q<Label>("banner-title").text, Is.EqualTo("The agents are stopped"));
            Assert.That(Root.Q<Label>("banner-text").text, Does.Contain("Emergency Stop").And.Contain("AGENT_STOPPED").And.Contain("until you press Start").And.Contain("cannot be interrupted").And.Contain("update handlers"));
            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("2 commands").And.Contain("until you press Start"));
            Assert.That(Rows("connection-rows"), Does.Contain("Connection: Stopped by you"));
            Assert.That(Enabled(), Does.Contain("button-start"));
            Assert.That(Enabled(), Does.Not.Contain("button-emergency-stop"));

            Press("button-start");

            Assert.That(_host.IsStopped, Is.False);
            Assert.That(Root.Q("banner").style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(Enabled(), Does.Not.Contain("button-start"));
            Assert.That(Enabled(), Does.Contain("button-emergency-stop"));
            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("may work"));
        }

        [Test]
        public void Stop_that_was_made_before_the_window_opened_is_shown_when_it_opens()
        {
            _host.EmergencyStop("test");
            _window.Close();

            Show();

            Assert.That(Root.Q<Label>("banner-title").text, Is.EqualTo("The agents are stopped"));
            Assert.That(Enabled(), Does.Contain("button-start"));
        }

        [Test]
        public void Disconnect_and_connect_buttons_close_and_open_the_port_and_the_banner_says_so()
        {
            Press("button-disconnect");

            Assert.That(_host.IsConnected, Is.False);
            Assert.That(Root.Q<Label>("banner-title").text, Is.EqualTo("The port is closed"));
            Assert.That(Rows("connection-rows"), Does.Contain("Address: The port is closed"));
            Assert.That(Enabled(), Is.EquivalentTo(new[] { "button-start", "button-connect", "button-reconnect", "button-emergency-stop", "button-refresh-tools" }));

            Press("button-connect");

            Assert.That(_host.IsConnected, Is.True);
            Assert.That(Root.Q("banner").style.display.value, Is.EqualTo(DisplayStyle.None));

            var token = ReadFile().Token;
            Press("button-reconnect");
            Assert.That(ReadFile().Token, Is.Not.EqualTo(token));
        }

        [Test]
        public void Disconnect_drops_the_commands_that_have_not_started_and_says_so_and_reconnect_keeps_them()
        {
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r1", "Look"));
            client.Send(Call("r2", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();

            Press("button-reconnect");
            Assert.That(_host.Snapshot().Commands.Queued.Count, Is.EqualTo(2));

            Press("button-disconnect");

            Assert.That(_host.Snapshot().Commands.Count, Is.Zero);
            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("2 commands of the queue were dropped"));
            _host.Update();
            Assert.That(_host.Journal.Entries, Is.Empty, "None of them ran.");
        }

        [Test]
        public void Agent_learns_that_its_queued_command_was_dropped_before_the_connection_is_closed()
        {
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r1", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();

            Press("button-disconnect");

            var answer = client.Receive<ResultMessage>();
            Assert.That(answer.Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            Assert.That(answer.Error.Message, Does.Contain("closed the connection").And.Contain("Nothing was changed"));
        }

        [Test]
        public void Window_without_a_bridge_says_so_and_start_tries_again()
        {
            _present = false;
            _panel.Refresh();

            Assert.That(Root.Q<Label>("banner-title").text, Is.EqualTo("The bridge is not running"));
            Assert.That(Rows("connection-rows"), Is.EqualTo(new[] { "Bridge: Not running" }));
            Assert.That(Enabled(), Is.EquivalentTo(new[] { "button-start" }));
            _panel.Select(BridgePanel.HistoryPage);
            Assert.That(Texts("history-list"), Is.EqualTo(new[] { "The bridge is not running, so there is no history." }));
            _panel.Select(BridgePanel.ToolsPage);
            Assert.That(Root.Q<Toggle>("ReadOnly"), Is.Not.Null, "The switches work without a bridge: they are the settings of the project.");

            Press("button-start");

            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("could not start").And.Contain("[AI Bridge]"));

            _begin = () =>
            {
                _present = true;
                return _host;
            };
            Press("button-start");

            Assert.That(Root.Q("banner").style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("may work"));
        }

        [Test]
        public void Refused_calls_and_errors_are_listed_as_plain_text_and_clear_logs_empties_the_list()
        {
            BridgeLog.Notice("A client: 'x' was refused, ACCESS_DENIED: <b>level</b> is off.");

            _panel.Refresh();

            var lines = Root.Q("log-list").Query<Label>().ToList();
            Assert.That(lines.Single().text, Does.Contain("<b>level</b>"));
            Assert.That(lines.Single().enableRichText, Is.False);

            Press("button-clear-logs");

            Assert.That(Texts("log-list"), Is.EqualTo(new[] { "Nothing to report." }));
        }

        [Test]
        public void Switch_of_a_level_in_the_window_changes_the_policy_and_a_change_elsewhere_shows_up_in_the_window()
        {
            Press("tab-tools");
            Assert.That(_panel.Page, Is.EqualTo(BridgePanel.ToolsPage));

            var level = Root.Q<Toggle>("AssetWrite");
            Assert.That(level.value, Is.True);
            level.value = false;
            Assert.That(_policy.IsLevelEnabled(AccessLevel.AssetWrite), Is.False);

            _policy.SetLevel(AccessLevel.BuildExecution, true);
            _policy.SetTool("Double", false);
            _panel.Refresh();

            Assert.That(Root.Q<Toggle>("BuildExecution").value, Is.True, "The page in Preferences works on the same settings.");
            Assert.That(Root.Q<Toggle>("Double").value, Is.False);
            Assert.That(Root.Q<Toggle>("CodeExecution").text, Is.EqualTo("CodeExecution"));
        }

        [Test]
        public void Tools_are_found_by_the_search_and_looked_for_again_by_the_button()
        {
            _panel.Select(BridgePanel.ToolsPage);
            Assert.That(Root.Q("tools-list").Query<Toggle>().ToList().Select(t => t.name), Does.Contain("Double").And.Contain("Look"));

            Root.Q<UnityEditor.UIElements.ToolbarSearchField>("tools-search").value = "dou";

            Assert.That(Root.Q("tools-list").Query<Toggle>().ToList().Select(t => t.name), Does.Contain("Double").And.Not.Contain("Look"));

            Press("button-refresh-tools");

            Assert.That(Root.Q<Label>("status-line").text, Does.Contain("tools found"));
            Assert.That(_host.Registry.Tools.Select(t => t.Name), Does.Contain("get_operation_history").And.Not.Contain("Double"), "Now the tools are those of the project.");
            Root.Q<UnityEditor.UIElements.ToolbarSearchField>("tools-search").value = "get_operation_hist";
            Assert.That(Root.Q("tools-list").Query<Toggle>().ToList().Select(t => t.name), Does.Contain("get_operation_history"));
        }

        [UnityTest]
        public IEnumerator History_lists_what_a_command_has_changed_and_undo_takes_it_back_and_says_so()
        {
            yield return Run("Mark");
            var id = _last;
            _panel.Select(BridgePanel.HistoryPage);

            var item = Root.Q("history-" + id);
            Assert.That(item, Is.Not.Null);
            Assert.That(item.Q<Label>(className: "history-title").text, Does.Contain("Mark").And.Contain("Succeeded"));
            Assert.That(item.Q<Label>(className: "history-summary").text, Is.EqualTo("Created 1 object."));
            Assert.That(item.Q<Foldout>().text, Is.EqualTo("1 object, 0 files"));
            Assert.That(item.Q<Foldout>().Query<Label>().ToList().Select(l => l.text), Does.Contain("created /Marker"));
            Assert.That(item.Q<Label>(className: "muted").text, Does.Contain("test s1").And.Contain(id));
            Assert.That(GameObject.Find("/Marker"), Is.Not.Null);

            Press("undo-" + id);

            Assert.That(GameObject.Find("/Marker"), Is.Null);
            Assert.That(Root.Q<Label>("history-note").text, Does.StartWith("Undone: Mark."));
            var button = Root.Q<Button>("undo-" + id);
            Assert.That(button.enabledSelf, Is.False);
            Assert.That(button.tooltip, Is.EqualTo("It is undone already."));
            Assert.That(Root.Q("history-" + id).Q<Label>(className: "history-title").text, Does.Contain("undone"));
        }

        [UnityTest]
        public IEnumerator Undo_of_a_command_that_is_not_the_last_asks_for_a_second_click_that_undoes_the_later_ones_too()
        {
            yield return Run("Mark");
            var first = _last;
            yield return Run("Mark");
            var second = _last;
            _panel.Select(BridgePanel.HistoryPage);

            Press("undo-" + first);

            Assert.That(GameObject.FindObjectsByType<GameObject>(FindObjectsSortMode.None).Length, Is.EqualTo(2), "Nothing was undone.");
            Assert.That(Root.Q<Label>("history-note").text, Does.Contain("is not the last change").And.Contain(second).And.Contain("Press the red button"));
            Assert.That(Root.Q<Label>("history-note").text, Does.Not.Contain("includeLater"), "That is for an agent.");
            var later = Root.Q<Button>("history-undo-later");
            Assert.That(later.style.display.value, Is.EqualTo(DisplayStyle.Flex));

            Press("history-undo-later");

            Assert.That(GameObject.FindObjectsByType<GameObject>(FindObjectsSortMode.None), Is.Empty);
            Assert.That(later.style.display.value, Is.EqualTo(DisplayStyle.None));
            Assert.That(Root.Q<Label>("history-note").text, Does.StartWith("Undone: Mark, Mark."));
        }

        [UnityTest]
        public IEnumerator Commands_that_only_read_are_hidden_by_default_and_cannot_be_undone()
        {
            yield return Run("Look");
            var read = _last;
            _panel.Select(BridgePanel.HistoryPage);
            Assert.That(Root.Q("history-" + read), Is.Null);
            Assert.That(Texts("history-list"), Is.EqualTo(new[] { "No command is known to have changed anything, and none that may have has run." }));

            Root.Q<Toggle>("history-only-changes").value = false;

            var button = Root.Q<Button>("undo-" + read);
            Assert.That(button.enabledSelf, Is.False);
            Assert.That(button.tooltip, Is.EqualTo("It only read, there is nothing to undo."));
        }

        [UnityTest]
        public IEnumerator Undo_is_not_offered_while_a_command_runs_and_cancel_current_ends_it()
        {
            yield return Run("Mark");
            var done = _last;
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r-wait", "Wait"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();
            for (var i = 0; i < 10 && _host.Snapshot().Commands.Running == null; i++)
            {
                _host.Update();
                yield return null;
            }

            Assert.That(_host.Snapshot().Commands.Running.RequestId, Is.EqualTo("r-wait"));
            _panel.Refresh();
            Assert.That(Texts("current-list").Single(), Does.StartWith("Wait of test s1 runs for"));
            Assert.That(Enabled(), Does.Contain("button-cancel-current").And.Contain("button-cancel-all"));
            _panel.Select(BridgePanel.HistoryPage);
            var button = Root.Q<Button>("undo-" + done);
            Assert.That(button.enabledSelf, Is.False);
            Assert.That(button.tooltip, Does.Contain("A command is running"));

            Press("button-cancel-current");
            for (var i = 0; i < 100 && _host.Snapshot().Commands.Running != null; i++)
            {
                _host.Update();
                yield return null;
            }

            Assert.That(client.Receive<ResultMessage>().Error.Code, Is.EqualTo(ErrorCodes.Cancelled));
            _panel.Refresh();
            Assert.That(Root.Q<Button>("undo-" + done).enabledSelf, Is.True, "Nothing runs any more.");
        }

        [UnityTest]
        public IEnumerator Commands_with_effects_that_nobody_sees_are_listed_as_possible_changes()
        {
            _policy.SetLevel(AccessLevel.Administrative, true);
            yield return Run("Menu");

            _panel.Select(BridgePanel.HistoryPage);

            var item = Root.Q("history-" + _last);
            Assert.That(item, Is.Not.Null);
            var summary = item.Q<Label>(className: "history-summary");
            Assert.That(summary.text, Does.Contain("does not see everything"));
            Assert.That(summary.ClassListContains("warn"), Is.True);
        }

        [UnityTest]
        public IEnumerator Code_that_has_run_can_be_read_in_the_history_as_plain_text()
        {
            _policy.SetLevel(AccessLevel.CodeExecution, true);
            var source = "var a = \"<b>1</b>\";\n    return a;\n// " + new string('x', 12000) + "END";
            yield return Run("Code", new JObject { ["source"] = source });
            _panel.Select(BridgePanel.HistoryPage);
            var foldout = Root.Q<Foldout>("code-" + _last);
            Assert.That(foldout.value, Is.False);

            foldout.value = true;

            var text = foldout.Q<Label>(className: "code");
            Assert.That(text.text, Does.StartWith("var a = \"<b>1</b>\";\n    return a;\n"));
            Assert.That(text.enableRichText, Is.False);
            Assert.That(text.text, Does.Not.Contain("END"));
            Assert.That(foldout.Query<Label>(className: "muted").ToList().Select(l => l.text), Has.Some.StartsWith("Cut: "));
            var clipboard = EditorGUIUtility.systemCopyBuffer;
            try
            {
                Press("copy-" + _last);
                Assert.That(EditorGUIUtility.systemCopyBuffer, Is.EqualTo(source));
            }
            finally
            {
                EditorGUIUtility.systemCopyBuffer = clipboard;
            }
        }

        [Test]
        public void Command_of_play_mode_is_marked_and_one_thing_is_not_told_as_many()
        {
            _host.Journal.Start("p1", "Mark", null, true, 1, AccessLevel.SceneWrite);
            _host.Journal.Finish("p1", CommandStatus.Succeeded, new ResultMessage { RequestId = "p1", Ok = true }, false);
            _host.Journal.SetChanges("p1", new ChangeSet
            {
                Summary = "Changed.", Objects = { new ChangedObject { Target = "/A", Change = "changed" }, new ChangedObject { Target = "/B", Change = "changed" } },
                Files = { new ChangedFile { Path = "Assets/a.txt", Change = "created" } }
            });

            _panel.Select(BridgePanel.HistoryPage);

            Assert.That(Root.Q("history-p1").Q<Label>(className: "history-title").text, Does.EndWith("in Play Mode"));
            Assert.That(Root.Q<Foldout>("changes-p1").text, Is.EqualTo("2 objects, 1 file"));
        }

        [UnityTest]
        public IEnumerator History_stays_as_the_user_has_opened_it_while_time_passes_and_commands_come()
        {
            yield return Run("Mark");
            var first = _last;
            _panel.Select(BridgePanel.HistoryPage);
            var item = Root.Q("history-" + first);
            var foldout = item.Q<Foldout>();
            foldout.value = true;

            // The clock ticks while the agents are stopped.
            _host.EmergencyStop("test");
            _panel.Refresh();
            var drawn = _panel.Redraws;
            Thread.Sleep(1100);
            _panel.Poll();
            Assert.That(_panel.Redraws, Is.EqualTo(drawn + 1));
            Assert.That(Root.Q("history-" + first), Is.SameAs(item));
            _host.Resume();

            yield return Run("Mark");
            Assert.That(Root.Q("history-" + _last), Is.Not.Null);
            Assert.That(Root.Q("history-list").IndexOf(item), Is.EqualTo(1), "Below the new one.");
            Assert.That(Root.Q("history-" + first), Is.SameAs(item), "The same element: a click on its button is not lost.");
            Assert.That(foldout.value, Is.True);

            // An entry that has changed itself is another element, as open as before.
            Press("undo-" + _last);
            Press("undo-" + first);
            Assert.That(Root.Q("history-" + first), Is.Not.SameAs(item));
            Assert.That(Root.Q<Foldout>("changes-" + first).value, Is.True);
        }

        [UnityTest]
        public IEnumerator User_undoes_with_the_level_off_and_while_the_agents_are_stopped()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgePanelTests");
            yield return Run("WriteFile");
            Assert.That(File.Exists(Folder + "/note.txt"), Is.True);
            _policy.SetLevel(AccessLevel.AssetWrite, false);
            _host.EmergencyStop("test");
            _panel.Select(BridgePanel.HistoryPage);

            Press("undo-" + _last);

            Assert.That(Root.Q<Label>("history-note").text, Does.StartWith("Undone: WriteFile."));
            Assert.That(File.Exists(Folder + "/note.txt"), Is.False);
        }

        [Test]
        public void User_undoes_a_change_of_packages_that_the_end_of_the_editor_has_cut_off_and_nothing_else_of_that_session()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgePanelTests");
            _window.Close();
            _host.Stop(EditorState.ShuttingDown);
            var data = Path.Combine(_directory, "data");
            using (var journal = new CommandJournal(data, "an-earlier-session"))
            {
                journal.Start("cut", "change_packages", null, false, null, AccessLevel.PackageManagement);
                new FileBackupService(ProjectIdentity.ProjectPath, Path.Combine(data, "backups")).For("cut").RegisterCreated(Folder + "/half.txt");
                File.WriteAllText(Folder + "/half.txt", "half");
                journal.Start("scene", "Mark", null, false, 5, AccessLevel.SceneWrite);
            }

            _host = CreateHost();
            _host.Start();
            Show();
            _panel.Select(BridgePanel.HistoryPage);

            Assert.That(Root.Q<Button>("undo-scene").enabledSelf, Is.False);
            Assert.That(Root.Q<Button>("undo-scene").tooltip, Does.Contain("before the last start"));
            Press("undo-cut");

            Assert.That(Root.Q<Label>("history-note").text, Does.StartWith("Undone: change_packages."));
            Assert.That(Root.Q<Label>("history-note").text, Does.Contain("is kept: " + Folder + "/half.txt in "), "Nobody knows whether the user has changed it after the crash.");
            Assert.That(File.Exists(Folder + "/half.txt"), Is.False);
        }

        // ----- checkpoints -----

        [UnityTest]
        public IEnumerator User_makes_a_checkpoint_and_returns_to_it_also_when_the_agents_are_stopped_and_the_levels_are_off()
        {
            SaveLevel();
            _policy.SetLevel(AccessLevel.AssetWrite, false);
            Assert.That(_policy.IsLevelEnabled(AccessLevel.Administrative), Is.False);
            _host.EmergencyStop("test");
            _panel.Select(BridgePanel.CheckpointsPage);
            Assert.That(Texts("checkpoints-list"), Is.EqualTo(new[] { "There is no checkpoint yet." }));

            Root.Q<TextField>("checkpoint-name").value = "<b>good</b>";
            Press("checkpoint-create");
            yield return Finish();

            Assert.That(Root.Q<Label>("checkpoints-note").text, Does.StartWith("Made: '<b>good</b>'."));
            var checkpoint = _host.Checkpoints.List().Checkpoints.Single();
            var title = Root.Q("checkpoint-" + checkpoint.Id).Q<Label>(className: "history-title");
            Assert.That(title.text, Does.Contain("<b>good</b>"));
            Assert.That(title.enableRichText, Is.False);

            new GameObject("Later");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            File.WriteAllText(Folder + "/later.txt", "x");
            _agrees = false;
            Press("restore-" + checkpoint.Id);
            Assert.That(_question, Does.Contain("also your own work").And.Contain("<b>good</b>"));
            Assert.That(_host.Snapshot().Commands.Count, Is.Zero, "The user said no.");

            _agrees = true;
            Press("restore-" + checkpoint.Id);
            Assert.That(Root.Q<Button>("restore-" + checkpoint.Id).enabledSelf, Is.False, "One at a time.");
            yield return Finish();

            Assert.That(GameObject.Find("/Later"), Is.Null);
            Assert.That(File.Exists(Folder + "/later.txt"), Is.False);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Scene));
            Assert.That(Root.Q<Label>("checkpoints-note").text, Does.StartWith("Restored: '<b>good</b>'.").And.Contain("Saved first: " + Scene));
            var automatic = _host.Checkpoints.List().Checkpoints.Single(c => c.Automatic == true);
            Assert.That(Root.Q<Button>("restore-" + automatic.Id).enabledSelf, Is.True, "The way back is in the list.");
            Assert.That(Root.Q("checkpoint-" + automatic.Id).Q<Label>(className: "history-title").text, Does.EndWith("(automatic)"));

            var entry = _host.Journal.Entries.Last();
            Assert.That(entry.Tool, Is.EqualTo("restore_checkpoint"));
            Assert.That(entry.Client, Is.EqualTo(BridgeHost.UserClient), "The history does not tell it as the work of an agent.");
            Assert.That(_host.IsStopped, Is.True);

            // The scripts may have been reloaded meanwhile: a new window finds the answer in the journal.
            _window.Close();
            Show();
            _panel.Select(BridgePanel.CheckpointsPage);
            Assert.That(Root.Q<Label>("checkpoints-note").text, Does.StartWith("Restored: "));
        }

        [Test]
        public void Agent_does_not_get_round_the_stop_by_the_way_of_the_user()
        {
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            _host.EmergencyStop("test");

            client.Send(Call("user-1", "create_checkpoint", new JObject { ["name"] = "x" }));

            Assert.That(client.Receive<ResultMessage>().Error.Code, Is.EqualTo(ErrorCodes.AgentStopped));
        }

        [Test]
        public void Checkpoint_is_refused_while_a_command_waits_and_a_failure_is_told()
        {
            _panel.Select(BridgePanel.CheckpointsPage);
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r1", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();

            // The window was drawn before the command came.
            Press("checkpoint-create");

            Assert.That(Root.Q<Label>("checkpoints-note").text, Does.StartWith("A command is running or waiting. Nothing was started."));
            Assert.That(Root.Q<Button>("checkpoint-create").enabledSelf, Is.False);
            Assert.That(_host.Snapshot().Commands.Queued.Single().RequestId, Is.EqualTo("r1"));
            _host.Update();
            _panel.Refresh();

            new GameObject("Never saved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Press("checkpoint-create");
            _host.Update();
            _panel.Refresh();

            Assert.That(Root.Q<Label>("checkpoints-note").text, Does.Contain("has never been saved").And.Contain("No checkpoint was made"));
            Assert.That(Root.Q<Label>("checkpoints-note").ClassListContains("bad"), Is.True);
        }

        [Test]
        public void Restore_that_stopped_half_way_is_shown_on_every_page()
        {
            Assert.That(Root.Q("restore-banner").style.display.value, Is.EqualTo(DisplayStyle.None));
            var folder = Path.Combine(_directory, "data", "checkpoints");
            Directory.CreateDirectory(folder);
            new CheckpointStore(ProjectIdentity.ProjectPath, folder).WriteState(new RestoreState
            {
                Checkpoint = "c-target", Name = "<i>good</i>", Automatic = "c-before", RequestId = "gone", Started = DateTime.UtcNow, Phase = RestorePhase.Changing
            });
            _window.Close();
            _host.Stop(EditorState.ShuttingDown);
            SessionState.EraseBool("UnityAiBridge.unfinishedRestore.gone");
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("stopped half-way"));
            _host = CreateHost();
            _host.Start();

            Show();

            foreach (var page in new[] { BridgePanel.StatePage, BridgePanel.HistoryPage, BridgePanel.ToolsPage })
            {
                _panel.Select(page);
                Assert.That(Root.Q("restore-banner").style.display.value, Is.EqualTo(DisplayStyle.Flex));
            }

            var text = Root.Q<Label>("restore-banner-text");
            Assert.That(text.text, Does.Contain("<i>good</i>").And.Contain("c-before").And.Contain("c-target").And.Contain("page Checkpoints"));
            Assert.That(text.enableRichText, Is.False);
        }

        [Test]
        public void Window_that_is_not_seen_is_not_drawn_and_one_that_nothing_happens_to_is_not_drawn_again()
        {
            // What an earlier test has left, such as a connection that is closing, may still report.
            Thread.Sleep(300);
            _panel.Refresh();
            var drawn = _panel.Redraws;

            _panel.Poll();
            Assert.That(_panel.Redraws, Is.EqualTo(drawn), "Nothing has happened.");

            _panel.Visible = false;
            BridgeActivity.Touch();
            Thread.Sleep(200);
            _panel.Poll();
            Assert.That(_panel.Redraws, Is.EqualTo(drawn), "A tab that is hidden does not cost anything.");

            _panel.Visible = true;
            Assert.That(_panel.Redraws, Is.EqualTo(drawn + 1), "It is drawn at once when it is seen again.");

            BridgeActivity.Touch();
            Thread.Sleep(200);
            _panel.Poll();
            Assert.That(_panel.Redraws, Is.EqualTo(drawn + 2));
        }

        [Test]
        public void Times_on_the_screen_move_only_while_something_waits_or_runs()
        {
            Thread.Sleep(300);
            _panel.Refresh();
            var drawn = _panel.Redraws;
            Thread.Sleep(1100);
            _panel.Poll();
            Assert.That(_panel.Redraws, Is.EqualTo(drawn), "An idle bridge needs no clock.");

            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call("r1", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();
            _panel.Refresh();
            drawn = _panel.Redraws;
            Thread.Sleep(1100);
            _panel.Poll();

            Assert.That(_panel.Redraws, Is.EqualTo(drawn + 1));
        }

        [Test]
        public void Window_takes_the_colors_of_the_skin_it_is_in_and_the_styles_have_both()
        {
            Assert.That(Root.ClassListContains("bridge-dark"), Is.EqualTo(EditorGUIUtility.isProSkin));
            Assert.That(Root.ClassListContains("bridge-light"), Is.EqualTo(!EditorGUIUtility.isProSkin));

            var uss = File.ReadAllText(Path.GetFullPath("Packages/com.unityaibridge/Editor/UI/BridgeWindow.uss"));
            foreach (var selector in new[] { ".card", ".banner-stopped", ".banner-closed", ".good", ".bad", ".warn", ".tab.selected" })
            {
                Assert.That(uss, Does.Contain(".bridge-dark " + selector).And.Contain(".bridge-light " + selector), selector);
            }
        }

        [Test]
        public void Files_of_the_window_are_where_the_code_looks_for_them()
        {
            Assert.That(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(BridgeWindow.UxmlPath), Is.Not.Null);
            Assert.That(AssetDatabase.LoadAssetAtPath<StyleSheet>(BridgeWindow.UssPath), Is.Not.Null);
        }

        // Pictures of the window for the one who looks at it: only in a window of the editor, and only where UAB_PICTURES names a folder.
        [UnityTest]
        public IEnumerator Pictures_of_the_pages()
        {
            var folder = Environment.GetEnvironmentVariable("UAB_PICTURES");
            if (Application.isBatchMode || string.IsNullOrEmpty(folder))
            {
                Assert.Ignore("Needs a window of the editor and UAB_PICTURES.");
            }

            SaveLevel();
            yield return Run("Mark");
            _policy.SetLevel(AccessLevel.CodeExecution, true);
            yield return Run("Code", new JObject { ["source"] = "var count = 0;\nforeach (var light in Object.FindObjectsByType<Light>(FindObjectsSortMode.None))\n{\n    light.intensity *= 2;\n    count++;\n}\n\nreturn count;" });
            _panel.Select(BridgePanel.CheckpointsPage);
            Root.Q<TextField>("checkpoint-name").value = "before the new enemies";
            Press("checkpoint-create");
            yield return Finish();
            Press("restore-" + _host.Checkpoints.List().Checkpoints.Single().Id);
            yield return Finish();
            new GameObject("Enemy");
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene());
            Press("restore-" + _host.Checkpoints.List().Checkpoints.Single().Id);
            yield return Finish();
            var info = ReadFile();
            using var client = new TestClient(info.Port);
            client.Send(new HelloMessage { ProtocolVersion = ProtocolConstants.Version, Token = info.Token, SessionId = "s1", ClientName = "claude-code 2.1" });
            client.Receive<WelcomeMessage>();
            client.Send(Call("r-wait", "Wait"));
            client.Send(Call("r-late", "Look"));
            client.Send(new PingMessage());
            client.Receive<PongMessage>();
            BridgeLog.Notice("Agent 'claude-code 2.1' was refused: ACCESS_DENIED, level CodeExecution is off.");
            _window.position = new Rect(120, 120, 900, 720);
            for (var i = 0; i < 10; i++)
            {
                _host.Update();
                yield return null;
            }

            Directory.CreateDirectory(folder);
            var skin = EditorGUIUtility.isProSkin ? "dark" : "light";
            foreach (var page in new[] { BridgePanel.StatePage, BridgePanel.HistoryPage, BridgePanel.CheckpointsPage, BridgePanel.ToolsPage })
            {
                _panel.Select(page);
                _panel.Refresh();
                if (page == BridgePanel.HistoryPage)
                {
                    Root.Q("history-list").Query<Foldout>().ForEach(f => f.value = true);
                }
                yield return null;
                yield return null;
                Save(Path.Combine(folder, $"window_{skin}_{page}.png"));
            }

            Press("button-emergency-stop");
            _panel.Select(BridgePanel.StatePage);
            yield return null;
            yield return null;
            Save(Path.Combine(folder, $"window_{skin}_stopped.png"));
        }

        private void Save(string path)
        {
            // What Unity has drawn for this window itself. Never the screen: other programs of the user may be in front of it.
            const BindingFlags Inner = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var view = typeof(EditorWindow).GetField("m_Parent", Inner)?.GetValue(_window);
            var repaint = view?.GetType().GetMethod("RepaintImmediately", Inner, null, Type.EmptyTypes, null);
            var grab = view?.GetType().GetMethod("GrabPixels", Inner, null, new[] { typeof(RenderTexture), typeof(Rect) }, null);
            Assert.That(repaint != null && grab != null, Is.True, "Unity has another way to draw its windows now.");
            var size = _window.position.size * EditorGUIUtility.pixelsPerPoint;
            var (width, height) = ((int)size.x, (int)size.y);
            var drawn = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
            var active = RenderTexture.active;
            try
            {
                repaint.Invoke(view, null);
                grab.Invoke(view, new object[] { drawn, new Rect(0, 0, width, height) });
                RenderTexture.active = drawn;
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                var pixels = picture.GetPixels32();
                // The first row of the window is the first one here, and the last one in a picture of Unity.
                picture.SetPixels32(Enumerable.Range(0, height).SelectMany(y => new ArraySegment<Color32>(pixels, (height - 1 - y) * width, width)).ToArray());
                File.WriteAllBytes(path, picture.EncodeToPNG());
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(drawn);
                UnityEngine.Object.DestroyImmediate(picture);
            }
        }

        // ----- helpers -----

        private Func<BridgeHost> _begin = () => null;
        private string _last;

        private void Show()
        {
            _window = ScriptableObject.CreateInstance<EditorWindow>();
            _window.Show();
            Assert.That(BridgeWindow.Load(Root), Is.True);
            _panel = new BridgePanel(Root, _policy, () => _present ? _host : null, () => _begin(), () => ToolRegistry.Current)
            {
                Confirm = (title, text, yes) =>
                {
                    _question = text;
                    return _agrees;
                }
            };
        }

        private static void SaveLevel()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgePanelTests");
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Scene), Is.True);
        }

        // The command that the user has started.
        private IEnumerator Finish()
        {
            for (var i = 0; i < 1000 && _host.Snapshot().Commands.Count > 0; i++)
            {
                _host.Update();
                yield return null;
            }

            Assert.That(_host.Snapshot().Commands.Count, Is.Zero);
            for (var i = 0; i < 20; i++)
            {
                yield return null;
                _host.Update();
            }

            _panel.Refresh();
        }

        // Frames have to pass: Unity tells what has changed once a frame.
        private IEnumerator Run(string tool, JObject args = null)
        {
            var id = "r" + ++_number;
            _last = id;
            var info = ReadFile();
            using var client = TestClient.Enter(info.Port, info.Token);
            client.Send(Call(id, tool, args));
            client.Send(new PingMessage());
            client.Receive<PongMessage>(); // the command before it is in the queue by now
            for (var i = 0; i < 100 && !(_host.Journal.TryGet(id, out var entry) && entry.IsFinished); i++)
            {
                _host.Update();
                yield return null;
            }

            Assert.That(client.Receive<ResultMessage>().Ok, Is.True);
            for (var i = 0; i < 20; i++)
            {
                yield return null;
                _host.Update();
            }

            _panel.Refresh();
        }

        private void Press(string name)
        {
            var button = Root.Q<Button>(name);
            Assert.That(button, Is.Not.Null, name);
            Assert.That(button.enabledInHierarchy, Is.True, $"{name} is disabled.");
            button.SendNavigationSubmit();
        }

        // Clear Logs is always on.
        private string[] Enabled()
        {
            return Root.Q("toolbar").Query<Button>().ToList().Where(b => b.enabledSelf && b.name != "button-clear-logs").Select(b => b.name).ToArray();
        }

        private string[] Texts(string container)
        {
            return Root.Q(container).Query<Label>().ToList().Select(l => l.text).ToArray();
        }

        // "key: value" of every row.
        private string[] Rows(string container)
        {
            return Root.Q(container).Query(className: "row").ToList().Select(r => string.Join(": ", r.Query<Label>().ToList().Select(l => l.text))).ToArray();
        }

        private InstanceInfo ReadFile()
        {
            return InstanceInfo.FromJson(File.ReadAllText(Path.Combine(_directory, ProjectIdentity.InstanceId + ".json")));
        }

        private static CallMessage Call(string requestId, string tool, JObject args = null)
        {
            return new CallMessage { RequestId = requestId, Tool = tool, Args = args ?? new JObject(), TimeoutMs = 10000 };
        }

        private BridgeHost CreateHost()
        {
            var tools = new[] { nameof(Methods.Double), nameof(Methods.Mark), nameof(Methods.Wait) }
                .Select(name => ToolTestHelper.Candidate(typeof(Methods), name))
                .Append(Candidate(nameof(Methods.Look), AccessLevel.ReadOnly))
                .Append(Candidate(nameof(Methods.Menu), AccessLevel.Administrative))
                .Append(Candidate(nameof(Methods.Code), AccessLevel.CodeExecution))
                .Append(Candidate(nameof(Methods.WriteFile), AccessLevel.AssetWrite))
                .Concat(BatchTests.AllTools().Where(t => t.Item1.DeclaringType == typeof(CheckpointTools)));
            return new BridgeHost(
                ToolRegistry.Build(tools), _policy, new InstanceFile(_directory, ProjectIdentity.InstanceId),
                Path.Combine(_directory, "data"), CompletionsKey, null);
        }

        private static (System.Reflection.MethodInfo, BridgeToolAttribute) Candidate(string name, AccessLevel access)
        {
            return ToolTestHelper.Candidate(typeof(Methods), name, new BridgeToolAttribute(name, "Test tool") { Access = access });
        }

        private static class Methods
        {
            public static ToolResult Menu() => ToolResult.Ok();

            public static ToolResult Code(string source) => ToolResult.Ok(new { source.Length });

            public static ToolResult WriteFile(ToolContext context)
            {
                const string path = Folder + "/note.txt";
                File.WriteAllText(path, "text");
                context.Files.RegisterCreated(path);
                return ToolResult.Ok();
            }
            public static object Double(int value) => new { Value = value * 2 };

            public static ToolResult Look() => ToolResult.Ok();

            public static ToolResult Mark()
            {
                Undo.RegisterCreatedObjectUndo(new GameObject("Marker"), "Create");
                return ToolResult.Ok();
            }

            public static async Task<ToolResult> Wait(CancellationToken token)
            {
                await Task.Delay(Timeout.Infinite, token);
                return ToolResult.Ok();
            }
        }
    }

    internal static class ButtonExtensions
    {
        /// <summary>What a click of the keyboard or of the mouse comes to for a button.</summary>
        public static void SendNavigationSubmit(this VisualElement element)
        {
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = element;
                element.SendEvent(submit);
            }
        }
    }
}
