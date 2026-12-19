#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.UI
{
    /// <summary>
    /// The page with the checkpoints: the user makes one and goes back to one. Both run as commands of the queue, with the code of the tools, so
    /// no command of an agent runs at the same time; but they are the will of the user, and neither the levels nor the Emergency Stop are in the
    /// way. Main thread.
    /// </summary>
    internal sealed class CheckpointsView
    {
        private const string CreateTool = "create_checkpoint";
        private const string RestoreTool = "restore_checkpoint";
        private const string DefaultName = "Made in the window";

        private readonly VisualElement _root;
        private readonly Func<BridgeHost?> _host;
        private readonly Action _refresh;
        private readonly List<(Button Button, string? Why)> _restores = new List<(Button, string?)>();

        private CheckpointService? _listed;
        private int _listedVersion;
        private string? _refused;

        /// <param name="refresh">Draws the window again after a click.</param>
        public CheckpointsView(VisualElement root, Func<BridgeHost?> host, Action refresh)
        {
            _root = root;
            _host = host;
            _refresh = refresh;
            var create = root.Q<Button>("checkpoint-create");
            create.tooltip = "Copies all files in Assets, Packages and ProjectSettings. Open scenes and changed assets are saved first.";
            create.clicked += Create;
            var name = root.Q<TextField>("checkpoint-name");
            name.maxLength = CheckpointService.MaxNameLength;
            name.textEdition.placeholder = "What this state is, such as: before the new enemies";
        }

        /// <summary>Asks the user: the title, the text and the name of the button that agrees.</summary>
        public Func<string, string, string, bool> Confirm { get; set; } =
            (title, text, yes) => EditorUtility.DisplayDialog(title, text, yes, "Cancel");

        public void Draw(BridgeHost? host, BridgeSnapshot? snapshot)
        {
            var busy = host == null ? "The bridge is not running."
                : snapshot?.Commands.Count > 0 ? "A command is running or waiting. Wait for it, or press Cancel All."
                : null;
            _root.Q<Button>("checkpoint-create").SetEnabled(busy == null);
            DrawList(host);
            foreach (var (button, why) in _restores)
            {
                button.SetEnabled(busy == null && why == null);
                button.tooltip = why ?? busy ?? "Brings all files in Assets, Packages and ProjectSettings back to this state. You are asked first.";
            }

            DrawNote(host);
        }

        // The list is read from the disk only when it has changed.
        private void DrawList(BridgeHost? host)
        {
            var service = host?.Checkpoints;
            if (service != null && service == _listed && service.Version == _listedVersion)
            {
                return;
            }

            var list = _root.Q("checkpoints-list");
            var text = _root.Q<Label>("checkpoints-text");
            list.Clear();
            _restores.Clear();
            _listed = service;
            if (service == null)
            {
                text.text = "The bridge is not running, so the checkpoints are not read.";
                return;
            }

            var found = service.List();
            _listedVersion = service.Version;
            text.text = "A checkpoint is a copy of all files in Assets, Packages and ProjectSettings. Restore works also while the agents are stopped. "
                + $"The last {CheckpointStore.MaxKept} are kept, and the first one of this run of the editor. Now they take {Megabytes(found.StoreBytes)} on the disk.";
            if (found.Checkpoints.Count == 0)
            {
                BridgePanel.Line(list, "There is no checkpoint yet.", "muted");
            }

            foreach (var checkpoint in found.Checkpoints)
            {
                list.Add(Item(checkpoint));
            }

            if (found.Damaged != null)
            {
                BridgePanel.Line(list, $"These cannot be read: {string.Join(", ", found.Damaged)}.", "bad");
            }
        }

        private VisualElement Item(CheckpointSummary checkpoint)
        {
            var item = new VisualElement { name = "checkpoint-" + checkpoint.Id };
            item.AddToClassList("history-item");
            var head = new VisualElement();
            head.AddToClassList("history-head");
            // Agents give the names.
            head.Add(BridgePanel.Text($"{Time(checkpoint.Created)}  {BridgePanel.Cut(checkpoint.Name, 120)}{(checkpoint.Automatic == true ? "  (automatic)" : "")}", "history-title"));
            var restore = new Button { name = "restore-" + checkpoint.Id, text = "Restore" };
            restore.clicked += () => Restore(checkpoint);
            head.Add(restore);
            item.Add(head);
            item.Add(BridgePanel.Text($"{BridgePanel.Count(checkpoint.Files, "file")}, {Megabytes(checkpoint.Bytes)}, {checkpoint.Id}", "muted"));
            _restores.Add((restore, checkpoint.UnityVersion == Application.unityVersion
                ? null
                : $"It was made with Unity {checkpoint.UnityVersion}, and this is Unity {Application.unityVersion}: open the project with that version to restore it."));
            return item;
        }

        private void Create()
        {
            var field = _root.Q<TextField>("checkpoint-name");
            var name = (field.value ?? "").Trim();
            if (Run(CreateTool, new JObject { ["name"] = name.Length > 0 ? name : DefaultName }))
            {
                field.SetValueWithoutNotify("");
            }

            _refresh();
        }

        private void Restore(CheckpointSummary checkpoint)
        {
            if (Confirm(
                "Restore a checkpoint",
                $"All files in Assets, Packages and ProjectSettings become as they were on {Time(checkpoint.Created)}, in '{BridgePanel.Cut(checkpoint.Name, 100)}'.\n\n"
                + "Everything that was changed, added or deleted since then is undone, also your own work.\n\n"
                + "Before that your unsaved changes are saved and an automatic checkpoint of the present state is made: with it you can come back. "
                + "The commands before the restore cannot be undone any more.",
                "Restore"))
            {
                Run(RestoreTool, new JObject { ["id"] = checkpoint.Id });
            }

            _refresh();
        }

        private bool Run(string tool, JObject args)
        {
            try
            {
                _refused = null;
                var host = _host() ?? throw new ToolException(ToolErrorCodes.WrongEditorState, "The bridge is not running.");
                host.RunForUser(tool, args);
                return true;
            }
            catch (ToolException e)
            {
                _refused = e.Message;
                return false;
            }
        }

        // ----- how the last command of the user went -----

        private void DrawNote(BridgeHost? host)
        {
            var tool = "";
            var answer = host?.UserAnswer(out tool);
            if (_refused != null)
            {
                Note(_refused, "bad");
            }
            else if (answer == null)
            {
                Note(tool == RestoreTool ? "Restoring. When scripts have changed, Unity compiles them and loads them again, and then the scenes are opened."
                    : tool == CreateTool ? "Copying the files."
                    : "", "good");
            }
            else if (!answer.Ok)
            {
                // The hint is for an agent.
                Note(BridgePanel.Cut(answer.Error?.Message ?? "It failed.", 900), "bad");
            }
            else if (tool == CreateTool)
            {
                Note(
                    $"Made: '{BridgePanel.Cut((string?)answer.Data?["checkpoint"]?["name"] ?? "", 100)}'." + Names(answer, "saved", " Saved first: ")
                    + Names(answer, "notIncluded", " Not included: ") + Removed(answer), "good");
            }
            else
            {
                DrawRestored(answer);
            }
        }

        private void DrawRestored(ResultMessage answer)
        {
            var data = answer.Data;
            var automatic = (string?)data?["automaticCheckpoint"];
            var half = (string?)data?["halfRestoredCheckpoint"];
            var files = new[] { "createdFiles", "changedFiles", "deletedFiles" }.Sum(n => (int?)data?[n] ?? 0);
            var changed = automatic == null && half == null && files == 0
                ? ""
                : $"Restored: '{BridgePanel.Cut((string?)data?["name"] ?? "", 100)}'. {BridgePanel.Count((int?)data?["createdFiles"] ?? 0, "file")} came back, "
                    + $"{(int?)data?["changedFiles"] ?? 0} changed, {(int?)data?["deletedFiles"] ?? 0} deleted."
                    + (automatic != null ? $" What was before is the automatic checkpoint {automatic}." : "")
                    + (half != null ? $" What the unfinished restore before this one had left is the automatic checkpoint {half}." : "");
            var notes = string.Join(" ", (data?["notes"] as JArray)?.Select(n => (string?)n) ?? Array.Empty<string>());
            Note(BridgePanel.Cut($"{changed}{Names(answer, "saved", " Saved first: ")} {notes}".Trim(), 1200) + Removed(answer), "good");
        }

        private static string Names(ResultMessage answer, string list, string title)
        {
            return answer.Data?[list] is JArray names && names.Count > 0
                ? title + BridgePanel.Cut(string.Join(", ", names.Select(n => (string?)n)), 300) + "."
                : "";
        }

        private static string Removed(ResultMessage answer)
        {
            return answer.Data?["removed"] is JArray removed && removed.Count > 0
                ? $" Deleted to make place: {BridgePanel.Cut(string.Join(", ", removed.Select(r => $"'{r["name"]}'")), 300)}."
                : "";
        }

        private void Note(string text, string style)
        {
            var note = _root.Q<Label>("checkpoints-note");
            note.enableRichText = false;
            note.text = text;
            note.EnableInClassList("bad", style == "bad");
            note.EnableInClassList("good", style == "good");
        }

        private static string Megabytes(long bytes)
        {
            return (bytes / 1048576.0).ToString(bytes < 10 * 1048576 ? "0.0" : "0", CultureInfo.InvariantCulture) + " MB";
        }

        private static string Time(DateTime utc)
        {
            return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
    }
}
