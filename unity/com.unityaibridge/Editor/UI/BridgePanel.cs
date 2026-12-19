#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.UI
{
    /// <summary>
    /// What the window of the bridge shows and does, without the window: the elements come from the UXML, and the bridge comes from a function.
    /// It changes nothing by itself; every change is a click of the user on a button. An element that the user may be using, such as an opened
    /// foldout or a button under the mouse, is made again only when what it shows has changed. Main thread.
    /// </summary>
    /// <remarks>
    /// Text that an agent or the project has written, such as names of tools, clients, objects and paths, is shown as plain text
    /// (never as rich text) and cut.
    /// </remarks>
    internal sealed class BridgePanel
    {
        public const string StatePage = "state";
        public const string HistoryPage = "history";
        public const string CheckpointsPage = "checkpoints";
        public const string ToolsPage = "tools";

        private static readonly string[] Pages = { StatePage, HistoryPage, CheckpointsPage, ToolsPage };

        // Emergency Stop refuses calls; it has no hold on code that an agent has already brought into the editor.
        private const string NotStopped =
            "Code that already started goes on: update handlers, threads and the scripts of the project. To end it, take the scripts out with Undo or a checkpoint "
            + "and let Unity compile, or restart the editor.";

        private const int HistoryStep = 50;
        private const int CutLength = 160;
        private const int MaxDetails = 12;
        private const int MaxLogLines = 50;

        // A label of UI Toolkit cannot have much more.
        private const int MaxCodeShown = 10_000;

        // A burst of changes is drawn once.
        private const int MinGapMs = 150;

        // While something runs, the times on the screen move.
        private const int TickMs = 1000;

        private readonly VisualElement _root;
        private readonly Func<BridgeHost?> _host;
        private readonly Func<BridgeHost?> _begin;
        private readonly Func<ToolRegistry?> _registry;
        private readonly AccessView _access;
        private readonly CheckpointsView _checkpoints;

        // The entries on the page History: what they were made of, and the foldouts that the user has opened.
        private readonly Dictionary<string, (string Content, VisualElement Item)> _items = new Dictionary<string, (string, VisualElement)>(StringComparer.Ordinal);
        private readonly HashSet<string> _opened = new HashSet<string>(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private int _seenVersion = -1;
        private long _drawnAt = -TickMs;
        private bool _moving;
        private bool _visible = true;
        private string _page = StatePage;
        private int _historyLimit = HistoryStep;
        private bool _onlyChanges = true;
        private string? _undoLater;
        private ToolRegistry? _listed;
        private string _listedFilter = "";
        private bool _levelsAdded;

        /// <param name="root">The cloned UXML of the window.</param>
        /// <param name="host">The running bridge; null when it does not run.</param>
        /// <param name="begin">Starts the bridge when it does not run and gives it; null when that is not possible.</param>
        public BridgePanel(
            VisualElement root, AccessPolicy policy, Func<BridgeHost?> host, Func<BridgeHost?> begin, Func<ToolRegistry?> registry)
        {
            _root = root;
            _host = host;
            _begin = begin;
            _registry = registry;
            _access = new AccessView(policy);
            _checkpoints = new CheckpointsView(root, host, Refresh);

            Click("button-start", Start, null, true);
            Click("button-connect", host => host!.Connect(), "The port is open.");
            Click("button-disconnect", host => Disconnect(host!));
            Click("button-reconnect", host => host!.Reconnect(), "The port was closed and opened again. Servers connect again.");
            Click("button-cancel-current", host => CancelCurrent(host!));
            Click("button-cancel-all", host => CancelAll(host!));
            Click("button-emergency-stop", host => EmergencyStop(host!));
            Click("button-clear-logs", _ => BridgeLog.Clear(), "The list of errors and refused calls is cleared.");
            Click("button-refresh-tools", host => RefreshTools(host!));
            foreach (var page in Pages)
            {
                var name = page;
                _root.Q<Button>("tab-" + name).clicked += () => Select(name);
            }

            var only = _root.Q<Toggle>("history-only-changes");
            only.SetValueWithoutNotify(_onlyChanges);
            only.RegisterValueChangedCallback(e =>
            {
                _onlyChanges = e.newValue;
                _historyLimit = HistoryStep;
                Refresh();
            });
            _root.Q<Button>("history-more").clicked += () =>
            {
                _historyLimit += HistoryStep;
                Refresh();
            };
            _root.Q<Button>("history-undo-later").clicked += UndoLater;
            _root.Q<ToolbarSearchField>("tools-search").RegisterValueChangedCallback(e => Refresh());

            Tip("button-start", "Lets the agents work: lifts the Emergency Stop and opens the port if it is closed. Starts the bridge if it did not start.");
            Tip("button-connect", "Opens the port, so that servers find this editor. It does not lift the Emergency Stop.");
            Tip("button-disconnect", "Closes all connections and the port, and drops the commands that have not started. Those that run or wait go on, and their results can be asked for after the next connection: press Cancel All first to end them too.");
            Tip("button-reconnect", "Closes the port and opens it again: servers connect again, with a new token.");
            Tip("button-cancel-current", "Asks the running command to stop. A tool that holds the editor without looking at its cancel signal, such as an endless loop in C# code, cannot be interrupted.");
            Tip("button-cancel-all", "Drops the queue, asks the running command to stop and cancels the operations that wait. Agents may send new commands.");
            Tip("button-emergency-stop", "Cancels everything and refuses every call of the agents with AGENT_STOPPED until you press Start. It stays after a script reload and after the editor is restarted. It cannot interrupt a tool that holds the editor, such as an endless loop in C# code. " + NotStopped);
            Tip("button-clear-logs", "Clears the list of errors and refused calls. The Unity console and Editor.log keep their lines.");
            Tip("button-refresh-tools", "Looks for the tools again and tells the connected servers to read the list.");

            Select(StatePage);
        }

        /// <summary>Asks the user: the title, the text and the name of the button that agrees. Replaced by tests.</summary>
        public Func<string, string, string, bool> Confirm
        {
            get => _checkpoints.Confirm;
            set => _checkpoints.Confirm = value;
        }

        /// <summary>How many times the window has been drawn.</summary>
        public int Redraws { get; private set; }

        /// <summary>The name of the page that is shown.</summary>
        public string Page => _page;

        /// <summary>A window that is not seen is not drawn: it only remembers that it has to be.</summary>
        public bool Visible
        {
            get => _visible;
            set
            {
                if (_visible == value)
                {
                    return;
                }

                _visible = value;
                if (value)
                {
                    Refresh();
                }
            }
        }

        /// <summary>For every editor update: draws when something has changed since the last drawing, and does nothing otherwise.</summary>
        public void Poll()
        {
            if (!_visible)
            {
                return;
            }

            var now = _clock.ElapsedMilliseconds;
            var changed = BridgeActivity.Version != _seenVersion;
            if (changed ? now - _drawnAt >= MinGapMs : _moving && now - _drawnAt >= TickMs)
            {
                Draw(!changed);
            }
        }

        public void Select(string page)
        {
            _page = page;
            foreach (var name in Pages)
            {
                _root.Q("page-" + name).style.display = name == page ? DisplayStyle.Flex : DisplayStyle.None;
                _root.Q<Button>("tab-" + name).EnableInClassList("selected", name == page);
            }

            Refresh();
        }

        /// <summary>Draws everything that is shown now.</summary>
        public void Refresh()
        {
            Draw(false);
        }

        /// <param name="onlyTimes">Nothing has happened, only the time has passed: the page State and the banner show times.</param>
        private void Draw(bool onlyTimes)
        {
            _seenVersion = BridgeActivity.Version;
            _drawnAt = _clock.ElapsedMilliseconds;
            Redraws++;

            // The skin can be changed while the window is open.
            _root.EnableInClassList("bridge-dark", EditorGUIUtility.isProSkin);
            _root.EnableInClassList("bridge-light", !EditorGUIUtility.isProSkin);

            var host = _host();
            var snapshot = host?.Snapshot();
            _moving = snapshot != null && (snapshot.Commands.Count > 0 || snapshot.Stopped);
            DrawBanner(host, snapshot);
            DrawButtons(host, snapshot);
            if (onlyTimes && _page != StatePage)
            {
                return;
            }

            switch (_page)
            {
                case StatePage:
                    DrawState(host, snapshot);
                    break;
                case HistoryPage:
                    DrawHistory(host, snapshot);
                    break;
                case CheckpointsPage:
                    _checkpoints.Draw(host, snapshot);
                    break;
                default:
                    DrawTools(host);
                    break;
            }
        }

        // ----- the buttons -----

        private void Click(string name, Action<BridgeHost?> action, string? done = null, bool withoutBridge = false)
        {
            _root.Q<Button>(name).clicked += () => Act(action, done, withoutBridge);
        }

        private void Tip(string name, string tooltip)
        {
            _root.Q<Button>(name).tooltip = tooltip;
        }

        private void Act(Action<BridgeHost?> action, string? done, bool withoutBridge)
        {
            try
            {
                var host = _host();
                if (host == null && !withoutBridge)
                {
                    Say("The bridge is not running. Press Start to try again.", true);
                }
                else
                {
                    action(host);
                    if (done != null)
                    {
                        Say(done, false);
                    }
                }
            }
            catch (Exception e)
            {
                BridgeLog.Error("An action of the window of the bridge failed.", e);
                Say(e is ToolException tool ? tool.Message : $"{e.GetType().Name}: {e.Message}", true);
            }

            Refresh();
        }

        private void Start(BridgeHost? running)
        {
            // Also when the bridge does not run: the first start may have failed.
            var host = running ?? _begin();
            if (host == null)
            {
                Say("The bridge could not start. The reason is in the Unity console, in the lines that start with [AI Bridge].", true);
                return;
            }

            host.Resume();
            Say("The agents may work. The port is open.", false);
        }

        private void Disconnect(BridgeHost host)
        {
            var dropped = host.Disconnect();
            var left = host.Snapshot().Commands.Count;
            Say(
                "The port and all connections are closed. Servers cannot find this editor until you press Connect."
                + (dropped > 0 ? $" {Count(dropped, "command")} of the queue {(dropped == 1 ? "was" : "were")} dropped." : "")
                + (left > 0 ? $" {Count(left, "command")} that had started {(left == 1 ? "goes" : "go")} on: press Cancel All to end {(left == 1 ? "it" : "them")}." : ""),
                false, left > 0);
        }

        private void CancelCurrent(BridgeHost host)
        {
            Say(host.CancelCurrent() > 0
                ? "The running command was asked to stop. A tool decides itself, and one that holds the editor in a loop cannot be interrupted."
                : "No command is running.", false);
        }

        private void CancelAll(BridgeHost host)
        {
            var count = host.CancelAll();
            Say(count > 0 ? $"{Count(count, "command")} dropped or asked to stop." : "There is nothing to cancel.", false);
        }

        private void EmergencyStop(BridgeHost host)
        {
            var count = host.EmergencyStop("Emergency Stop button of the window");
            Say($"The agents are stopped, {Count(count, "command")} dropped or asked to stop. Every call is refused until you press Start.", false, true);
        }

        private void RefreshTools(BridgeHost host)
        {
            Say($"{host.RefreshTools()} tools found. The connected servers read the list again.", false);
        }

        // A warning is what went as the user wished but leaves the agents unable to work.
        private void Say(string text, bool problem, bool warning = false)
        {
            var line = _root.Q<Label>("status-line");
            line.text = Cut(text, 400);
            line.EnableInClassList("bad", problem);
            line.EnableInClassList("warn", warning);
            line.EnableInClassList("good", !problem && !warning);
        }

        private void DrawButtons(BridgeHost? host, BridgeSnapshot? snapshot)
        {
            var running = host != null;
            var connected = snapshot?.Connected == true;
            var stopped = snapshot?.Stopped == true;
            var busy = snapshot != null && snapshot.Commands.Count > 0;
            // Start is for everything that keeps the agents from working.
            _root.Q<Button>("button-start").SetEnabled(!running || stopped || !connected);
            _root.Q<Button>("button-connect").SetEnabled(running && !connected);
            _root.Q<Button>("button-disconnect").SetEnabled(running && connected);
            _root.Q<Button>("button-reconnect").SetEnabled(running);
            _root.Q<Button>("button-cancel-current").SetEnabled(snapshot?.Commands.Running != null);
            _root.Q<Button>("button-cancel-all").SetEnabled(busy);
            _root.Q<Button>("button-emergency-stop").SetEnabled(running && !stopped);
            _root.Q<Button>("button-refresh-tools").SetEnabled(running);
        }

        // ----- the banner -----

        private void DrawBanner(BridgeHost? host, BridgeSnapshot? snapshot)
        {
            var banner = _root.Q("banner");
            string? title = null;
            string text = "";
            var stopped = false;
            if (host == null || snapshot == null)
            {
                title = "The bridge is not running";
                text = "Agents cannot reach this editor. Press Start to try again. If it fails, the reason is in the Unity console, in the lines that start with [AI Bridge].";
            }
            else if (snapshot.Stopped)
            {
                stopped = true;
                title = "The agents are stopped";
                text = $"You pressed Emergency Stop{(snapshot.StoppedAt == null ? "" : " at " + Clock(snapshot.StoppedAt.Value))}. "
                       + $"Every call of an agent is refused with {ErrorCodes.AgentStopped}"
                       + (snapshot.RefusedWhileStopped > 0 ? $" ({snapshot.RefusedWhileStopped} so far)" : "")
                       + ", and nothing runs until you press Start. It stays so after a script reload and after the editor is restarted. "
                       + "A tool that already holds the editor, such as an endless loop in C# code, cannot be interrupted. " + NotStopped
                    + " Undo in the history and Restore on the page Checkpoints work now too.";
            }
            else if (!snapshot.Connected)
            {
                title = "The port is closed";
                text = "Agents cannot find this editor. Press Connect to open the port, or Start.";
            }

            banner.style.display = title == null ? DisplayStyle.None : DisplayStyle.Flex;
            banner.EnableInClassList("banner-stopped", stopped);
            banner.EnableInClassList("banner-closed", !stopped);
            _root.Q<Label>("banner-title").text = title ?? "";
            _root.Q<Label>("banner-text").text = text;

            // An editor that did not survive a restore leaves a project of two halves: it is told on every page.
            var half = host?.Checkpoints.FindStopped();
            _root.Q("restore-banner").style.display = half == null ? DisplayStyle.None : DisplayStyle.Flex;
            if (half != null)
            {
                _root.Q<Label>("restore-banner-text").enableRichText = false;
                _root.Q<Label>("restore-banner-text").text =
                    $"The restore of '{Cut(half.Name, 100)}', begun at {Clock(half.Started)}, did not finish: some files of the project are restored, and some are not. "
                    + $"On the page Checkpoints press Restore at {half.Automatic} to get back what was before it, or at {half.Checkpoint} to finish it.";
            }
        }

        // ----- the page State -----

        private void DrawState(BridgeHost? host, BridgeSnapshot? snapshot)
        {
            var rows = Clear("connection-rows");
            if (snapshot == null)
            {
                Row(rows, "Bridge", "Not running", "bad");
            }
            else
            {
                Row(rows, "Bridge", "Running", "good");
                Row(rows, "Connection", snapshot.Stopped ? "Stopped by you" : snapshot.Connected ? "Connected" : "Closed", snapshot.Stopped || !snapshot.Connected ? "bad" : "good");
                Row(rows, "Address", snapshot.Connected ? snapshot.Address : "The port is closed");
                Row(rows, "Editor state", snapshot.State.ToString());
                if (snapshot.MainThreadLagMs >= 1000)
                {
                    Row(rows, "Main thread", $"has not answered for {snapshot.MainThreadLagMs / 1000} s: a tool, an import or a window holds the editor", "warn");
                }

                Row(rows, "Instance", snapshot.InstanceId);
                Row(rows, "Project", snapshot.ProjectPath);
                Row(rows, "Unity", snapshot.UnityVersion);
            }

            var agents = Clear("agents-list");
            if (snapshot == null || snapshot.Clients.Count == 0)
            {
                Line(agents, "No agent is connected.", "muted");
            }
            else
            {
                foreach (var client in snapshot.Clients)
                {
                    Line(agents, $"{Cut(client.Name, 80)}: connected {Span(client.ConnectedAt)} ago, {Count(client.Calls, "command")}, last message {Span(client.LastMessageAt)} ago");
                }
            }

            var current = Clear("current-list");
            var running = snapshot?.Commands.Running;
            if (running == null)
            {
                Line(current, "Nothing runs.", "muted");
            }
            else
            {
                Line(current, Describe(running, $"runs for {Span(running.Since)}"));
            }

            var queue = Clear("queue-list");
            if (snapshot == null || (snapshot.Commands.Queued.Count == 0 && snapshot.Commands.Waiting.Count == 0))
            {
                Line(queue, "The queue is empty.", "muted");
            }
            else
            {
                for (var i = 0; i < snapshot.Commands.Queued.Count; i++)
                {
                    var command = snapshot.Commands.Queued[i];
                    Line(queue, $"{i + 1}. " + Describe(command, $"waits for its turn for {Span(command.Since)}"));
                }

                foreach (var command in snapshot.Commands.Waiting)
                {
                    Line(queue, Describe(command, $"goes on after its call has returned, for {Span(command.Since)}"));
                }
            }

            var log = Clear("log-list");
            var lines = BridgeLog.Lines().Where(l => l.Level != BridgeLogLevel.Info).Reverse().Take(MaxLogLines).ToList();
            if (lines.Count == 0)
            {
                Line(log, "Nothing to report.", "muted");
            }

            foreach (var line in lines)
            {
                Line(log, $"{Clock(line.Time)}  {Cut(line.Text, CutLength * 2)}", line.Level == BridgeLogLevel.Error ? "bad" : "warn");
            }
        }

        private static string Describe(CommandInfo command, string what)
        {
            var client = command.Client.Length == 0 ? "" : $" of {Cut(command.Client, 60)}";
            return $"{Cut(command.Tool, 60)}{client} {what}{(command.CancelRequested ? ", was asked to stop" : "")}";
        }

        // ----- the page History -----

        private void DrawHistory(BridgeHost? host, BridgeSnapshot? snapshot)
        {
            var list = _root.Q("history-list");
            var more = _root.Q<Button>("history-more");
            var later = _root.Q<Button>("history-undo-later");
            later.style.display = _undoLater == null ? DisplayStyle.None : DisplayStyle.Flex;
            if (host == null)
            {
                Show(list, "The bridge is not running, so there is no history.");
                more.style.display = DisplayStyle.None;
                return;
            }

            var history = HistoryTools.Read(host.Journal.Entries, _historyLimit, null, null, _onlyChanges);
            if (history.Operations.Count == 0)
            {
                Show(list, _onlyChanges ? "No command is known to have changed anything, and none that may have has run." : "No command has run yet.");
            }
            else
            {
                var idle = snapshot?.Commands.Running == null;
                Show(list, history.Operations.Select(o => HistoryItem(host, o, idle)).ToList());
                foreach (var gone in _items.Keys.Except(history.Operations.Select(o => o.RequestId)).ToList())
                {
                    _items.Remove(gone);
                }
            }

            more.style.display = history.NextCursor != null ? DisplayStyle.Flex : DisplayStyle.None;
            more.text = $"Show more ({history.Total - history.Operations.Count} older)";
        }

        // Only what has changed is touched: the others stay the same elements, with their place, their focus and a click that is under way.
        private static void Show(VisualElement list, IReadOnlyList<VisualElement> items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (i >= list.childCount || list[i] != items[i])
                {
                    list.Insert(i, items[i]);
                }
            }

            while (list.childCount > items.Count)
            {
                list.RemoveAt(list.childCount - 1);
            }
        }

        private void Show(VisualElement list, string text)
        {
            _items.Clear();
            list.Clear();
            Line(list, text, "muted");
        }

        private VisualElement HistoryItem(BridgeHost host, OperationInfo operation, bool idle)
        {
            var content = string.Join(
                "|", operation.State, operation.Undone, operation.RolledBack, operation.MayHaveChangedMore, operation.Summary,
                operation.ChangedObjects?.Count, operation.ObjectsNotListed, operation.ChangedFiles?.Count, operation.FilesNotListed,
                string.Join("|", (operation.ChangedObjects ?? Array.Empty<ChangedObject>()).Take(MaxDetails).Select(o => o.Change + o.Target + o.Details?.FirstOrDefault())),
                string.Join("|", (operation.ChangedFiles ?? Array.Empty<ChangedFile>()).Take(MaxDetails).Select(f => f.Change + f.Path)));
            if (!_items.TryGetValue(operation.RequestId, out var known) || known.Content != content)
            {
                known = (content, MakeHistoryItem(host, operation));
                _items[operation.RequestId] = known;
            }

            var undo = known.Item.Q<Button>("undo-" + operation.RequestId);
            var why = WhyNotUndo(host, operation, idle);
            undo.SetEnabled(why == null);
            undo.tooltip = why ?? "Reverts this command, as undo_operation does for an agent. When something was changed after it, you are told what first.";
            return known.Item;
        }

        private VisualElement MakeHistoryItem(BridgeHost host, OperationInfo operation)
        {
            var item = new VisualElement { name = "history-" + operation.RequestId };
            item.AddToClassList("history-item");

            var head = new VisualElement();
            head.AddToClassList("history-head");
            var marks = (operation.Undone == true ? ", undone" : "") + (operation.RolledBack == true ? ", reverted at once" : "")
                        + (operation.DryRun == true ? ", dry run" : "") + (operation.PlayMode == true ? ", in Play Mode" : "");
            head.Add(Text($"{Clock(operation.Time)}  {Cut(operation.Tool, 60)}  {operation.State}{marks}", "history-title"));

            var undo = new Button { name = "undo-" + operation.RequestId, text = "Undo" };
            var id = operation.RequestId;
            undo.clicked += () => Undo(id, false);
            head.Add(undo);
            item.Add(head);

            // Without a record the summary says itself that nobody knows.
            host.Journal.TryGet(operation.RequestId, out var entry);
            var unsure = operation.MayHaveChangedMore == true;
            var recorded = entry?.Summary != null;
            item.Add(Text(Cut(operation.Summary, CutLength), unsure && !recorded ? "history-summary warn" : "history-summary"));
            if (unsure && recorded)
            {
                item.Add(Text(
                    operation.State == CommandStatus.Running || operation.State == CommandStatus.Waiting
                        ? "It is not finished and may change more."
                        : "It may have changed more than is known here: the bridge does not see everything that such a command does.", "history-summary warn"));
            }

            if (!string.IsNullOrEmpty(operation.Client))
            {
                item.Add(Text($"Sent by {Cut(operation.Client!, 80)}, request {operation.RequestId}", "muted"));
            }

            var objects = operation.ChangedObjects ?? new List<ChangedObject>();
            var files = operation.ChangedFiles ?? new List<ChangedFile>();
            if (objects.Count + files.Count > 0)
            {
                var details = Fold("changes-" + operation.RequestId, $"{Count(objects.Count, "object")}, {Count(files.Count, "file")}");
                foreach (var changed in objects.Take(MaxDetails))
                {
                    var detail = changed.Details != null && changed.Details.Count > 0 ? ": " + Cut(changed.Details[0], 80) : "";
                    details.Add(Text($"{changed.Change} {Cut(changed.Target, 100)}{detail}", "line"));
                }

                foreach (var changed in files.Take(MaxDetails))
                {
                    details.Add(Text($"{changed.Change} {Cut(changed.Path, 120)}", "line"));
                }

                var left = objects.Count + files.Count - Math.Min(objects.Count, MaxDetails) - Math.Min(files.Count, MaxDetails)
                           + (operation.ObjectsNotListed ?? 0) + (operation.FilesNotListed ?? 0);
                if (left > 0)
                {
                    details.Add(Text($"and {left} more; get_operation_history lists them", "muted"));
                }

                item.Add(details);
            }

            if (entry?.Access == AccessLevel.CodeExecution)
            {
                item.Add(Code(host, operation.RequestId));
            }

            return item;
        }

        // Stays open when the entry is drawn anew.
        private Foldout Fold(string name, string text)
        {
            var foldout = new Foldout { text = text, value = _opened.Contains(name), name = name };
            foldout.RegisterValueChangedCallback(e =>
            {
                if (e.newValue)
                {
                    _opened.Add(name);
                }
                else
                {
                    _opened.Remove(name);
                }
            });
            return foldout;
        }

        // The text of the C# code, as the caller has sent it. It is read from the file when somebody opens it.
        private VisualElement Code(BridgeHost host, string requestId)
        {
            var foldout = Fold("code-" + requestId, "C# code, as the agent has sent it");
            foldout.RegisterValueChangedCallback(e => Fill());
            Fill();
            return foldout;

            void Fill()
            {
                if (!foldout.value || foldout.contentContainer.childCount > 0)
                {
                    return;
                }

                var source = (string?)host.Journal.ReadArgs(requestId)?["source"];
                if (source == null)
                {
                    foldout.Add(Text("The text is not kept any more: the history has only its newest commands in full.", "muted"));
                    return;
                }

                foldout.Add(Text(source.Length <= MaxCodeShown ? source : source.Substring(0, MaxCodeShown), "code"));
                if (source.Length > MaxCodeShown)
                {
                    foldout.Add(Text($"Cut: {source.Length - MaxCodeShown} more characters.", "muted"));
                }

                foldout.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = source) { text = "Copy the whole text", name = "copy-" + requestId });
            }
        }

        // Null when the command can be undone.
        private static string? WhyNotUndo(BridgeHost host, OperationInfo operation, bool idle)
        {
            if (!host.Journal.TryGet(operation.RequestId, out var entry))
            {
                return "The record of this command is gone.";
            }

            if (!idle)
            {
                return "A command is running. Wait for it, or press Cancel Current.";
            }

            return !entry.IsFinished ? "The command has not finished."
                : entry.Access == AccessLevel.ReadOnly ? "It only read, there is nothing to undo."
                : entry.DryRun == true ? "It was only tried, there is nothing to undo."
                : entry.Undone ? "It is undone already."
                : entry.RolledBack ? "It failed, and what it had changed was reverted at once."
                : entry.EditorSessionId != host.Journal.EditorSessionId && !CommandJournal.OutlivesTheEditor(entry) ? "It is from before the last start of the editor: Undo does not reach it."
                : host.Journal.IsBehindRestore(entry) ? "A checkpoint was restored after it: the files were replaced as a whole."
                : !host.Journal.CanUndo(entry) ? "A command after it was forgotten, so Undo would pass over its changes."
                : null;
        }

        private void Undo(string requestId, bool includeLater)
        {
            _undoLater = null;
            try
            {
                var host = _host() ?? throw new InvalidOperationException("The bridge is not running.");
                var report = host.Undo(requestId, includeLater);
                var text = $"Undone: {string.Join(", ", report.Undone.Select(u => Cut(u.Tool, 40)))}.";
                if (report.Problems != null)
                {
                    text += " Not everything could be reverted: " + string.Join(" ", report.Problems.Take(3).Select(p => Cut(p, 160)));
                }

                if (report.ReplacedFiles != null)
                {
                    // It may be the work of the user, who has no other answer than this line.
                    text += " What was in these files is kept: " + string.Join(", ", report.ReplacedFiles.Take(3).Select(f => $"{Cut(f.Path, 160)} in {f.KeptIn}"))
                            + (report.ReplacedFiles.Count > 3 ? $" and {report.ReplacedFiles.Count - 3} more." : ".");
                }

                Note(text, report.Problems != null);
            }
            catch (ToolException e)
            {
                // An answer for the agent has its hint for the agent. The user is asked here, and then answers with a click.
                var later = !includeLater && e.Hint != null && e.Hint.Contains("includeLater");
                if (later)
                {
                    _undoLater = requestId;
                    _root.Q<Button>("history-undo-later").text = "Undo it and everything that came after it";
                }

                Note(Cut(e.Message, 700) + (later ? " Press the red button to undo all of it." : ""), true);
            }
            catch (Exception e)
            {
                BridgeLog.Error($"Undo of request {requestId} from the window failed.", e);
                Note($"{e.GetType().Name}: {e.Message}", true);
            }

            Refresh();
        }

        private void UndoLater()
        {
            if (_undoLater != null)
            {
                Undo(_undoLater, true);
            }
        }

        private void Note(string text, bool problem)
        {
            var note = _root.Q<Label>("history-note");
            note.text = text;
            note.EnableInClassList("bad", problem);
            note.EnableInClassList("good", !problem);
        }

        // ----- the page Tools -----

        private void DrawTools(BridgeHost? host)
        {
            var registry = host?.Registry ?? _registry();
            var filter = (_root.Q<ToolbarSearchField>("tools-search").value ?? "").Trim();
            if (!_levelsAdded)
            {
                _levelsAdded = true;
                _access.AddLevels(_root.Q("levels-list"));
            }

            if (registry != _listed || filter != _listedFilter)
            {
                _listed = registry;
                _listedFilter = filter;
                _access.AddTools(Clear("tools-list"), registry, filter);
            }

            // Another place may have turned something on or off, such as the page in Preferences.
            _access.Sync();
        }

        // ----- elements -----

        private VisualElement Clear(string name)
        {
            var element = _root.Q(name);
            element.Clear();
            return element;
        }

        internal static string Count(int number, string what)
        {
            return number.ToString(CultureInfo.InvariantCulture) + " " + what + (number == 1 ? "" : "s");
        }

        private static void Row(VisualElement parent, string key, string value, string? style = null)
        {
            var row = new VisualElement();
            row.AddToClassList("row");
            row.Add(Text(key, "key"));
            var label = Text(Cut(value, CutLength * 2), "value");
            if (style != null)
            {
                label.AddToClassList(style);
            }

            row.Add(label);
            parent.Add(row);
        }

        internal static void Line(VisualElement parent, string text, string? style = null)
        {
            parent.Add(Text(text, style == null ? "line" : "line " + style));
        }

        internal static Label Text(string text, string classes)
        {
            // Never rich text: a name or a path from the project could carry markup.
            var label = new Label(text) { enableRichText = false };
            foreach (var name in classes.Split(' '))
            {
                label.AddToClassList(name);
            }

            return label;
        }

        internal static string Cut(string text, int length)
        {
            var single = text.Replace('\n', ' ').Replace('\r', ' ');
            return single.Length <= length ? single : single.Substring(0, length) + "...";
        }

        internal static string Span(DateTime utc)
        {
            var seconds = Math.Max(0, (long)(DateTime.UtcNow - utc).TotalSeconds);
            return seconds < 60 ? $"{seconds} s"
                : seconds < 3600 ? $"{seconds / 60} min {seconds % 60} s"
                : $"{seconds / 3600} h {seconds % 3600 / 60} min";
        }

        private static string Clock(DateTime utc)
        {
            return utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
    }
}
