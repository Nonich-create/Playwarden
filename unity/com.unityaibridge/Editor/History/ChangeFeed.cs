#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.History
{
    /// <summary>Who made a change.</summary>
    internal static class ChangeSources
    {
        public const string Agent = "agent";
        public const string User = "user";
    }

    /// <summary>One object, asset or file that has changed since a revision.</summary>
    internal sealed class ChangedItem
    {
        /// <summary>A scene path such as <c>/Root/Child[1]</c>, a place inside of a prefab file, or an asset path.</summary>
        public string Target { get; set; } = "";

        /// <summary>One of <see cref="ChangeSources"/>: user when the user has changed it at all since the revision.</summary>
        public string Source { get; set; } = ChangeSources.User;
    }

    /// <summary>What has changed since a revision.</summary>
    internal sealed class ChangesSince
    {
        /// <summary>Where this answer ends. Pass it to ask for what changes after it.</summary>
        public string Revision { get; set; } = "";

        /// <summary>True: the revision that was passed is too old or not from this editor; nothing is listed, read the project again.</summary>
        public bool? FullRefreshRequired { get; set; }

        public List<ChangedItem> Created { get; set; } = new List<ChangedItem>();

        public List<ChangedItem> Changed { get; set; } = new List<ChangedItem>();

        public List<ChangedItem> Deleted { get; set; } = new List<ChangedItem>();

        /// <summary>How many objects and assets have changed in all.</summary>
        public int Total { get; set; }

        /// <summary>Pass it as 'cursor', with the same 'revision', to get the rest; null when this part is the last.</summary>
        public string? NextCursor { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>
    /// What has changed in the project, kept as a list that grows with a revision, so that an agent can ask for the changes since the
    /// revision that it has seen. Main thread only.
    /// </summary>
    /// <remarks>
    /// It listens to the events of Unity for objects and to the imports of assets. The source of a change is the agent when a command of the bridge
    /// that may change something is running (or waits for its events, see <see cref="ChangeRecorder.IsActive"/>), and the user otherwise.
    /// A list does not need the old state of the objects, and its cost is that of storing a few numbers: the paths are looked up when
    /// somebody asks, and not while the user drags something. A revision is valid until the scene changes, Play Mode starts or ends,
    /// the scripts are reloaded, the editor is restarted, or the list holds more than <see cref="MaxEvents"/> changes.
    /// </remarks>
    internal sealed class ChangeFeed : IDisposable
    {
        public const int MaxEvents = 5000;
        public const int DefaultLimit = 50;
        public const int MaxLimit = 500;

        /// <summary>How many selected objects are named when the selection changes: the user can only delete what is selected.</summary>
        public const int MaxSelected = 20;

        private const double ExpectedSeconds = 60;
        private const double NewAssetSeconds = 120;
        private const int MaxSeen = 20000;
        private const string UnknownObject = "(object of an unknown name)";

        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly ChangeRecorder? _recorder;
        private readonly ObjectLabels _labels;

        // What happened to an object (its id and no path) or to an asset (its path and no id), oldest first.
        private readonly Dictionary<(int Id, string Path), List<Entry>> _entries = new Dictionary<(int, string), List<Entry>>();

        // Files that a finished command has changed: their import may come after the command is done.
        private readonly Dictionary<string, double> _expected = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private long _revision;
        private long _validFrom;
        private int _count;
        private bool _disposed;

        public ChangeFeed(ChangeRecorder? recorder, ObjectLabels labels)
        {
            _recorder = recorder;
            _labels = labels;
            ObjectChangeEvents.changesPublished += OnPublished;
            ChangeFeedImports.Processed += OnImported;
            EditorApplication.playModeStateChanged += OnPlayMode;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneClosed += OnSceneClosed;
            EditorSceneManager.newSceneCreated += OnSceneCreated;
            PrefabStage.prefabStageOpened += OnPrefabStage;
            PrefabStage.prefabStageClosing += OnPrefabStage;
            Selection.selectionChanged += OnSelection;
            if (recorder != null)
            {
                recorder.Closed += OnRecordClosed;
            }
        }

        /// <summary>The revision that the next answer starts after.</summary>
        public string Current => Format(_revision);

        /// <summary>How many changes are kept.</summary>
        internal int Count => _count;

        /// <summary>The first part of a revision, which names this feed: it changes at a reload of the domain and at a restart of the editor.</summary>
        internal string Id => _id;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ObjectChangeEvents.changesPublished -= OnPublished;
            ChangeFeedImports.Processed -= OnImported;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            EditorSceneManager.sceneOpened -= OnSceneOpened;
            EditorSceneManager.sceneClosed -= OnSceneClosed;
            EditorSceneManager.newSceneCreated -= OnSceneCreated;
            PrefabStage.prefabStageOpened -= OnPrefabStage;
            PrefabStage.prefabStageClosing -= OnPrefabStage;
            Selection.selectionChanged -= OnSelection;
            if (_recorder != null)
            {
                _recorder.Closed -= OnRecordClosed;
            }
        }

        /// <summary>What has changed since a revision.</summary>
        /// <param name="revision">The revision of an earlier answer; null or empty: only the current revision is given.</param>
        /// <param name="cursor">The nextCursor of the previous part of the same answer.</param>
        /// <exception cref="ToolException">An argument is not valid.</exception>
        public ChangesSince Read(string? revision, int limit, string? cursor)
        {
            if (limit < 1 || limit > MaxLimit)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'limit' must be from 1 to {MaxLimit}, got {limit}.",
                    "Ask for the next part with the 'cursor' from the previous answer.");
            }

            if (string.IsNullOrEmpty(revision))
            {
                if (!string.IsNullOrEmpty(cursor))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, "'cursor' needs the 'revision' of the first call.", "Pass the same 'revision' again, with the 'nextCursor'.");
                }

                return new ChangesSince { Revision = Current, Note = "This is the current revision. Pass it as 'revision' to get what changes after it." };
            }

            var since = Parse(revision!);
            if (_id != since.Id || since.Number < _validFrom || since.Number > _revision)
            {
                return new ChangesSince
                {
                    Revision = Current,
                    FullRefreshRequired = true,
                    Note = "The revision is too old or comes from another run of the editor: the scene was changed, Play Mode started or ended, the scripts were reloaded, "
                           + "or too many changes piled up. Read what you need again, then continue from this revision."
                };
            }

            var to = _revision;
            var after = since.Number;
            if (!string.IsNullOrEmpty(cursor))
            {
                (to, after) = ParseCursor(cursor!, since.Number);
            }

            return Collect(since.Number, to, after, limit);
        }

        // The list is made anew for every part, and what changes between two parts leaves it: its entry is as new as the last change and comes
        // with the next revision. So a part does not begin at a number in the list, but after the revision that the one before has ended with.
        private ChangesSince Collect(long since, long to, long after, int limit)
        {
            var found = new List<Found>();
            foreach (var pair in _entries)
            {
                if (Net(pair.Value, since, to, out var kind, out var user, out var first, out var deletedLabel))
                {
                    var asset = pair.Key.Path.Length > 0;
                    // Until its label is looked up, an object is told by its game object; one that is gone and not deleted is skipped.
                    var go = asset || kind == Kind.Deleted ? null : FindGameObject(pair.Key.Id);
                    if (!asset && kind != Kind.Deleted && go == null)
                    {
                        continue;
                    }

                    found.Add(new Found(pair.Key, kind, user, first, go, deletedLabel));
                }
            }

            found.Sort((a, b) => a.Revision.CompareTo(b.Revision));
            var result = new ChangesSince { Revision = Format(to), Total = found.Count };
            var rest = found.Where(f => f.Revision > after).ToList();
            var page = rest.Take(limit).ToList();
            _labels.BeginBatch();
            try
            {
                foreach (var item in page)
                {
                    var target = item.Key.Path.Length > 0 ? item.Key.Path
                        : item.Kind == Kind.Deleted ? item.DeletedLabel ?? (_labels.TryGet(item.Key.Id, out var known) ? known : UnknownObject)
                        : _labels.LabelOf(item.Object!);
                    var entry = new ChangedItem { Target = target, Source = item.User ? ChangeSources.User : ChangeSources.Agent };
                    (item.Kind == Kind.Created ? result.Created : item.Kind == Kind.Deleted ? result.Deleted : result.Changed).Add(entry);
                }
            }
            finally
            {
                _labels.EndBatch();
            }

            if (page.Count < rest.Count)
            {
                result.NextCursor = to.ToString(CultureInfo.InvariantCulture) + ":" + page[page.Count - 1].Revision.ToString(CultureInfo.InvariantCulture);
            }

            return result;
        }

        // What the entries after a revision add up to. False when there is nothing to tell. "first" is the place in the list: only the newest entry
        // of a thing gets another revision later, so the place of a thing never moves within the list.
        private static bool Net(List<Entry> entries, long since, long to, out Kind kind, out bool user, out long first, out string? deletedLabel)
        {
            var state = State.None;
            user = false;
            first = 0;
            deletedLabel = null;
            foreach (var entry in entries)
            {
                if (entry.Revision <= since || entry.Revision > to)
                {
                    continue;
                }

                first = first == 0 ? entry.Revision : first;
                user |= !entry.Agent;
                switch (entry.Kind)
                {
                    case Kind.Created:
                        // An asset that is made again after it was deleted has been replaced.
                        state = state == State.Deleted ? State.Changed : State.Created;
                        break;
                    case Kind.Changed:
                        state = state == State.Created ? State.Created : State.Changed;
                        break;
                    default:
                        // Made and deleted since the revision: nothing is left of it.
                        state = state == State.Created ? State.Gone : State.Deleted;
                        deletedLabel = entry.Label ?? deletedLabel;
                        break;
                }
            }

            kind = state == State.Created ? Kind.Created : state == State.Deleted ? Kind.Deleted : Kind.Changed;
            return state != State.None && state != State.Gone;
        }

        // ----- what Unity tells -----

        private void OnPublished(ref ObjectChangeEventStream stream)
        {
            if (_disposed || stream.length == 0)
            {
                return;
            }

            var agent = _recorder?.IsActive == true;
            if (!agent && EditorApplication.isPlaying)
            {
                // The game changes thousands of objects a frame: only what the bridge does is of interest.
                return;
            }

            if (stream.length > MaxEvents)
            {
                Invalidate($"{stream.length} changes came at once");
                return;
            }

            var before = _validFrom;
            for (var i = 0; i < stream.length && before == _validFrom; i++)
            {
                if (ObjectChangeReader.TryRead(ref stream, i, out var change))
                {
                    Add(change, agent);
                }
            }
        }

        private void Add(RawChange change, bool agent)
        {
            switch (change.Kind)
            {
                case RawChangeKind.Created:
                    Add((change.Id, ""), Kind.Created, agent, null);
                    break;
                case RawChangeKind.Destroyed:
                    string? label = null;
                    if (_labels.TryGet(change.Id, out var known))
                    {
                        label = known;
                    }
                    else if (agent)
                    {
                        label = _recorder?.TakeReportedDelete();
                    }

                    Add((change.Id, ""), Kind.Deleted, agent, label);
                    break;
                case RawChangeKind.Changed:
                    // The component of an object and the object are one: an object that is gone has its own event.
                    var target = Find(change.Id);
                    var go = target as GameObject ?? (target as Component)?.gameObject;
                    if (go != null)
                    {
                        Add((go.GetEntityId(), ""), Kind.Changed, agent, null);
                    }

                    break;
                default:
                    var asset = Find(change.Id);
                    if (asset != null && EditorUtility.IsPersistent(asset) && AssetDatabase.GetAssetPath(asset) is { Length: > 0 } path)
                    {
                        if (change.Kind == RawChangeKind.AssetCreated)
                        {
                            _seen.Add(path);
                        }

                        Add((0, path), change.Kind == RawChangeKind.AssetCreated ? Kind.Created : Kind.Changed, agent || IsExpected(path), null);
                    }

                    break;
            }
        }

        private void OnImported(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            var total = imported.Length + deleted.Length + moved.Length * 2;
            if (_disposed || total == 0)
            {
                return;
            }

            if (total > MaxEvents)
            {
                Invalidate($"{total} assets were imported, deleted or moved at once");
                return;
            }

            var agent = _recorder?.IsActive == true;
            var before = _validFrom;
            foreach (var path in imported)
            {
                if (before != _validFrom)
                {
                    return;
                }

                Add((0, path), IsNew(path) ? Kind.Created : Kind.Changed, agent || IsExpected(path), null);
            }

            foreach (var path in deleted)
            {
                _seen.Remove(path);
                Add((0, path), Kind.Deleted, agent || IsExpected(path), null);
            }

            for (var i = 0; i < moved.Length && before == _validFrom; i++)
            {
                Add((0, movedFrom[i]), Kind.Deleted, agent || IsExpected(movedFrom[i]), null);
                _seen.Add(moved[i]);
                Add((0, moved[i]), Kind.Created, agent || IsExpected(moved[i]), null);
            }
        }

        private void Add((int Id, string Path) key, Kind kind, bool agent, string? label)
        {
            if (!_entries.TryGetValue(key, out var list))
            {
                list = new List<Entry>(1);
                _entries.Add(key, list);
            }

            var revision = ++_revision;
            if (list.Count > 0)
            {
                var last = list[list.Count - 1];
                if (last.Kind == kind && last.Agent == agent)
                {
                    // The same thing again (an object that is dragged changes in every frame): one entry, as new as the last.
                    list[list.Count - 1] = new Entry(revision, kind, agent, label ?? last.Label);
                    return;
                }
            }

            list.Add(new Entry(revision, kind, agent, label));
            if (++_count > MaxEvents)
            {
                Invalidate($"more than {MaxEvents} changes");
            }
        }

        // A file that Unity says is new has a meta file that was made just now, and nobody has told about it before.
        private bool IsNew(string path)
        {
            if (_seen.Count >= MaxSeen)
            {
                _seen.Clear();
            }

            if (!_seen.Add(path))
            {
                return false;
            }

            try
            {
                var meta = Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? "", path + ".meta");
                return File.Exists(meta) && (DateTime.UtcNow - File.GetCreationTimeUtc(meta)).TotalSeconds < NewAssetSeconds;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return false;
            }
        }

        // ----- who made it -----

        private void OnRecordClosed(ChangeSet set)
        {
            // The import of a file that a command has written may come after the command is done: it is still its work.
            var until = EditorApplication.timeSinceStartup + ExpectedSeconds;
            foreach (var expired in _expected.Where(p => p.Value < EditorApplication.timeSinceStartup).Select(p => p.Key).ToList())
            {
                _expected.Remove(expired);
            }

            foreach (var file in set.Files)
            {
                _expected[Clean(file.Path)] = until;
            }

            foreach (var target in set.Objects.Where(o => !o.Target.StartsWith("/", StringComparison.Ordinal)))
            {
                _expected[Clean(target.Target)] = until;
            }
        }

        private static string Clean(string path)
        {
            path = path.TrimEnd('/');
            return path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - ".meta".Length) : path;
        }

        // The file, or a folder that a command has changed as a whole, is the command's.
        private bool IsExpected(string path)
        {
            if (_expected.Count == 0)
            {
                return false;
            }

            var now = EditorApplication.timeSinceStartup;
            for (var node = path; node.Length > 0; node = node.Substring(0, Math.Max(0, node.LastIndexOf('/'))))
            {
                if (_expected.TryGetValue(node, out var until) && until >= now)
                {
                    return true;
                }
            }

            return false;
        }

        // ----- when the old revisions stop being true -----

        private void Invalidate(string reason)
        {
            _entries.Clear();
            _count = 0;
            _validFrom = ++_revision;
            BridgeLog.Trace($"The changes since an earlier revision are no longer known ({reason}). Revision {Current} is the first that is valid.");
        }

        private void OnPlayMode(PlayModeStateChange change)
        {
            Invalidate("Play Mode: " + change);
        }

        private void OnSceneOpened(UnityEngine.SceneManagement.Scene scene, OpenSceneMode mode)
        {
            Invalidate("a scene was opened");
        }

        private void OnSceneClosed(UnityEngine.SceneManagement.Scene scene)
        {
            Invalidate("a scene was closed");
        }

        private void OnSceneCreated(UnityEngine.SceneManagement.Scene scene, NewSceneSetup setup, NewSceneMode mode)
        {
            Invalidate("a scene was created");
        }

        private void OnPrefabStage(PrefabStage stage)
        {
            Invalidate("a prefab was opened or closed for editing");
        }

        // Only a selected object can be deleted in the Hierarchy, and then its name is not known any more.
        private void OnSelection()
        {
            if (Selection.count == 0)
            {
                return;
            }

            _labels.BeginBatch();
            try
            {
                foreach (var go in Selection.gameObjects.Take(MaxSelected))
                {
                    if (go != null)
                    {
                        _labels.Remember(go.GetEntityId(), _labels.LabelOf(go));
                    }
                }
            }
            finally
            {
                _labels.EndBatch();
            }
        }

        // ----- helpers -----

        private string Format(long number)
        {
            return _id + ":" + number.ToString(CultureInfo.InvariantCulture);
        }

        private static (string Id, long Number) Parse(string revision)
        {
            var colon = revision.LastIndexOf(':');
            if (colon > 0 && long.TryParse(revision.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return (revision.Substring(0, colon), number);
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments, $"'revision' '{revision}' is not valid.", "Pass the 'revision' of the previous answer as it is, or no revision to get the current one.");
        }

        private (long To, long After) ParseCursor(string cursor, long since)
        {
            var parts = cursor.Split(':');
            if (parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var to)
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var after)
                && to >= since && to <= _revision && after >= since && after <= to)
            {
                return (to, after);
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments, $"'cursor' '{cursor}' is not valid.", "Pass the 'nextCursor' of the previous answer as it is, with the same 'revision'.");
        }

        private static Object? Find(int id)
        {
            EntityId entity = id;
            return EditorUtility.EntityIdToObject(entity);
        }

        private static GameObject? FindGameObject(int id)
        {
            var target = Find(id);
            return target as GameObject ?? (target as Component)?.gameObject;
        }

        private enum Kind : byte
        {
            Created,
            Changed,
            Deleted
        }

        private enum State : byte
        {
            None,
            Created,
            Changed,
            Deleted,
            Gone
        }

        private readonly struct Entry
        {
            public Entry(long revision, Kind kind, bool agent, string? label)
            {
                Revision = revision;
                Kind = kind;
                Agent = agent;
                Label = label;
            }

            public long Revision { get; }

            public Kind Kind { get; }

            public bool Agent { get; }

            /// <summary>The name of an object that was deleted, when it was known.</summary>
            public string? Label { get; }
        }

        private readonly struct Found
        {
            public Found((int Id, string Path) key, Kind kind, bool user, long revision, GameObject? obj, string? deletedLabel)
            {
                Key = key;
                Kind = kind;
                User = user;
                Revision = revision;
                Object = obj;
                DeletedLabel = deletedLabel;
            }

            public (int Id, string Path) Key { get; }

            public Kind Kind { get; }

            public bool User { get; }

            public long Revision { get; }

            public GameObject? Object { get; }

            public string? DeletedLabel { get; }
        }
    }

    /// <summary>Tells the feed of the changes which assets were imported, deleted or moved.</summary>
    internal sealed class ChangeFeedImports : AssetPostprocessor
    {
        /// <summary>The imported, deleted and moved assets, and the places the moved ones came from.</summary>
        internal static event Action<string[], string[], string[], string[]>? Processed;

        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            Processed?.Invoke(importedAssets, deletedAssets, movedAssets, movedFromAssetPaths);
        }
    }
}
