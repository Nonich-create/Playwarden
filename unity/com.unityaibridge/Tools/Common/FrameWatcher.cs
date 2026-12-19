#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>What a check of a condition has found.</summary>
    internal sealed class WatchOutcome
    {
        public WatchOutcome(bool met, JToken value, int frame)
        {
            Met = met;
            Value = value;
            Frame = frame;
        }

        public bool Met { get; }

        /// <summary>What was read; an object with <c>error</c> when it could not be read.</summary>
        public JToken Value { get; }

        public int Frame { get; }
    }

    /// <summary>
    /// Checks conditions once per frame of the running game. The tools are polled every 100 ms, and a value that
    /// is right for one frame would be missed. Nothing here survives a reload of scripts: the completion that
    /// waits starts the check again. Main thread only.
    /// </summary>
    internal static class FrameWatcher
    {
        private static readonly Dictionary<string, Watch> Watches = new Dictionary<string, Watch>(StringComparer.Ordinal);

        public static bool IsWatching(string key)
        {
            return Watches.ContainsKey(key);
        }

        /// <param name="check">Called once per frame; it must not throw.</param>
        public static void Start(string key, Func<WatchOutcome> check)
        {
            Watches[key] = new Watch(check);
        }

        public static void Stop(string key)
        {
            Watches.Remove(key);
        }

        /// <summary>The first check that found the condition met; null while there is none.</summary>
        public static WatchOutcome? Met(string key)
        {
            return Watches.TryGetValue(key, out var watch) ? watch.Met : null;
        }

        /// <summary>The newest check, whether the condition was met or not.</summary>
        public static WatchOutcome? Last(string key)
        {
            return Watches.TryGetValue(key, out var watch) ? watch.Last : null;
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            // The checks belong to one game. With the domain kept, the next game would inherit them.
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.EnteredEditMode)
            {
                Watches.Clear();
            }
        }

        private static void Tick()
        {
            if (Watches.Count == 0 || !EditorApplication.isPlaying || EditorApplication.isPaused)
            {
                return;
            }

            // One check per frame of the game, however often the editor updates.
            var frame = Time.frameCount;
            foreach (var watch in Watches.Values.ToList())
            {
                if (watch.Met == null && watch.CheckedFrame != frame)
                {
                    watch.CheckedFrame = frame;
                    watch.Last = watch.Check();
                    watch.Met = watch.Last.Met ? watch.Last : null;
                }
            }
        }

        private sealed class Watch
        {
            public Watch(Func<WatchOutcome> check)
            {
                Check = check;
            }

            public Func<WatchOutcome> Check { get; }

            public WatchOutcome? Last { get; set; }

            public WatchOutcome? Met { get; set; }

            public int CheckedFrame { get; set; } = -1;
        }
    }
}
