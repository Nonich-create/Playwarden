#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>An error or an exception of the game, with the equal ones that followed it joined.</summary>
    internal sealed class ErrorEntry
    {
        public string Type { get; set; } = "";

        public string Message { get; set; } = "";

        public string StackTrace { get; set; } = "";

        public int Count { get; set; } = 1;

        /// <summary>Local time of the first one.</summary>
        public DateTime Time { get; set; }

        /// <summary>The number of the first one among all errors since the scripts were loaded. See <see cref="RuntimeErrors.Since"/>.</summary>
        [JsonIgnore]
        public long First { get; set; }

        [JsonIgnore]
        public long Last { get; set; }
    }

    /// <summary>
    /// The errors that Unity has logged, with the place of the game's start in the list. The console would not do: it
    /// knows only the second of an entry, so an error just before the start would be taken for one of the game.
    /// Of a game the first errors are kept, because the first one is often the cause; of the time before it the last ones.
    /// The list is in SessionState across reloads of scripts. Any thread may log.
    /// </summary>
    internal static class RuntimeErrors
    {
        private const string Key = "UnityAiBridge.runtimeErrors";
        private const int Capacity = 200;
        private const int MaxText = 1500;

        private static readonly object Lock = new object();

        // The errors before the game, and then, from _playStart on, those of the game.
        private static List<ErrorEntry> _entries = new List<ErrorEntry>();
        private static int _playStart;
        private static bool _hasGame;

        // What came after the list of the game was full: the last ones, for Since, and how many there were.
        private static List<ErrorEntry> _late = new List<ErrorEntry>();
        private static int _dropped;
        private static long _recorded;

        /// <summary>The place in the list where a piece of work starts; for <see cref="Since"/>. Not valid after a reload of scripts.</summary>
        public static long Mark
        {
            get
            {
                lock (Lock)
                {
                    return _recorded;
                }
            }
        }

        /// <summary>The errors after the mark, oldest first. Of equal errors in a row only those after the mark are counted.</summary>
        public static List<ErrorEntry> Since(long mark)
        {
            lock (Lock)
            {
                return _entries.Concat(_late).Where(e => e.Last > mark).Select(e => new ErrorEntry
                {
                    Type = e.Type,
                    Message = e.Message,
                    StackTrace = e.StackTrace,
                    Count = (int)(e.Last - Math.Max(e.First - 1, mark)),
                    Time = e.Time,
                    First = e.First,
                    Last = e.Last
                }).ToList();
            }
        }

        /// <summary>How many errors of the game came after its list was full and are not in <see cref="Snapshot"/>.</summary>
        public static int Dropped
        {
            get
            {
                lock (Lock)
                {
                    return _dropped;
                }
            }
        }

        /// <summary>Errors since the start of the game, oldest first; with <paramref name="sincePlayStart"/> false also those before it.</summary>
        public static List<ErrorEntry> Snapshot(bool sincePlayStart)
        {
            lock (Lock)
            {
                return _entries.Skip(sincePlayStart ? _playStart : 0).ToList();
            }
        }

        internal static void Record(LogType type, string message, string stackTrace)
        {
            if (type == LogType.Log || type == LogType.Warning)
            {
                return;
            }

            lock (Lock)
            {
                _recorded++;
                var text = Cut(message);
                var stack = Cut(stackTrace);
                // An equal error from before the game is another one: joined with it, this one would not count as one of the game.
                var last = _late.Count > 0 ? _late[_late.Count - 1]
                    : _entries.Count > _playStart ? _entries[_entries.Count - 1]
                    : null;
                if (last != null && last.Message == text && last.StackTrace == stack && last.Type == type.ToString())
                {
                    last.Count++;
                    last.Last = _recorded;
                    _dropped += _late.Count > 0 ? 1 : 0;
                    return;
                }

                var entry = new ErrorEntry { Type = type.ToString(), Message = text, StackTrace = stack, Time = DateTime.Now, First = _recorded, Last = _recorded };
                if (_hasGame && _entries.Count - _playStart >= Capacity)
                {
                    _dropped++;
                    _late.Add(entry);
                    KeepLast(_late);
                    return;
                }

                _entries.Add(entry);
                if (!_hasGame)
                {
                    KeepLast(_entries);
                }
            }
        }

        private static void KeepLast(List<ErrorEntry> entries)
        {
            if (entries.Count > Capacity)
            {
                entries.RemoveRange(0, entries.Count - Capacity);
            }
        }

        /// <summary>Marks the start of a game: what is logged from now on belongs to it.</summary>
        internal static void MarkPlayStart()
        {
            lock (Lock)
            {
                _entries.AddRange(_late);
                _late.Clear();
                _dropped = 0;
                KeepLast(_entries);
                _playStart = _entries.Count;
                _hasGame = true;
            }
        }

        internal static void Reset()
        {
            lock (Lock)
            {
                _entries = new List<ErrorEntry>();
                _late = new List<ErrorEntry>();
                _playStart = 0;
                _hasGame = false;
                _dropped = 0;
            }
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            // The import workers have no game, and many of them run.
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            Load();
            Application.logMessageReceivedThreaded += (message, stackTrace, type) => Record(type, message, stackTrace);
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingEditMode)
                {
                    MarkPlayStart();
                }
            };
            AssemblyReloadEvents.beforeAssemblyReload += Save;
        }

        private static string Cut(string text)
        {
            return text.Length > MaxText ? text.Substring(0, MaxText) + "..." : text;
        }

        internal static void Save()
        {
            lock (Lock)
            {
                SessionState.SetString(Key, JsonConvert.SerializeObject(new Saved
                {
                    Entries = _entries, PlayStart = _playStart, HasGame = _hasGame, Late = _late, Dropped = _dropped
                }));
            }
        }

        internal static void Load()
        {
            var text = SessionState.GetString(Key, "");
            if (text.Length == 0)
            {
                return;
            }

            try
            {
                var saved = JsonConvert.DeserializeObject<Saved>(text);
                lock (Lock)
                {
                    _entries = saved?.Entries ?? new List<ErrorEntry>();
                    _playStart = Math.Min(saved?.PlayStart ?? 0, _entries.Count);
                    _hasGame = saved?.HasGame ?? false;
                    _late = saved?.Late ?? new List<ErrorEntry>();
                    _dropped = saved?.Dropped ?? 0;
                }
            }
            catch (JsonException e)
            {
                Console.WriteLine($"[AI Bridge] The list of game errors in SessionState '{Key}' cannot be read and is dropped: {e.Message}");
            }

            SessionState.EraseString(Key);
        }

        private sealed class Saved
        {
            public List<ErrorEntry> Entries { get; set; } = new List<ErrorEntry>();

            public int PlayStart { get; set; }

            public bool HasGame { get; set; }

            public List<ErrorEntry> Late { get; set; } = new List<ErrorEntry>();

            public int Dropped { get; set; }
        }
    }
}
