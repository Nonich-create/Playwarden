#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Runs a piece of work at the end of a frame of the game, when everything of it is drawn. The editor has no coroutines of
    /// its own, and a MonoBehaviour cannot come from the package: all its assemblies are for the editor. So a system is
    /// put into the player loop. The loop does not run in a paused game, and not in batchmode. Main thread only.
    /// </summary>
    internal static class EndOfFrame
    {
        private static readonly Dictionary<string, Action> Waiting = new Dictionary<string, Action>(StringComparer.Ordinal);

        public static bool IsWaiting(string key)
        {
            return Waiting.ContainsKey(key);
        }

        /// <summary>Runs the action once, at the end of the next frame. It must not throw.</summary>
        public static void Request(string key, Action work)
        {
            Waiting[key] = work;
            Install();
        }

        public static void Cancel(string key)
        {
            Waiting.Remove(key);
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            // A system of an earlier domain may still be in the loop, with a delegate that points nowhere.
            Uninstall();
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            // The loop and the work belong to one game. With the domain kept, the next game would inherit them.
            if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.EnteredEditMode
                || change == PlayModeStateChange.ExitingEditMode)
            {
                Waiting.Clear();
                Uninstall();
            }
        }

        private static void Run()
        {
            if (Waiting.Count == 0)
            {
                return;
            }

            var work = new List<Action>(Waiting.Values);
            Waiting.Clear();
            foreach (var action in work)
            {
                action();
            }
        }

        private static void Install()
        {
            // Asked every time: the game may have put a loop of its own in place of the one with the system.
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (IsIn(loop))
            {
                return;
            }

            if (!Edit(ref loop, add: true))
            {
                throw new InvalidOperationException("The player loop has no PostLateUpdate.");
            }

            PlayerLoop.SetPlayerLoop(loop);
            ToolLog.Trace("A system for the end of the frame is put into the player loop.");
        }

        private static void Uninstall()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (Edit(ref loop, add: false))
            {
                PlayerLoop.SetPlayerLoop(loop);
                ToolLog.Trace("The system for the end of the frame is taken out of the player loop.");
            }
        }

        internal static bool IsIn(PlayerLoopSystem loop)
        {
            return loop.type == typeof(EndOfFrameSystem) || (loop.subSystemList ?? Array.Empty<PlayerLoopSystem>()).Any(IsIn);
        }

        // The last system of PostLateUpdate: after what is drawn, and the picture of the Game View is ready.
        private static bool Edit(ref PlayerLoopSystem loop, bool add)
        {
            var systems = loop.subSystemList;
            if (systems == null)
            {
                return false;
            }

            for (var i = 0; i < systems.Length; i++)
            {
                if (systems[i].type != typeof(PostLateUpdate))
                {
                    continue;
                }

                var children = new List<PlayerLoopSystem>(systems[i].subSystemList ?? Array.Empty<PlayerLoopSystem>());
                // By name: the type of an earlier domain is another type.
                var removed = children.RemoveAll(c => c.type != null && c.type.FullName == typeof(EndOfFrameSystem).FullName) > 0;
                if (!add && !removed)
                {
                    return false;
                }

                if (add)
                {
                    children.Add(new PlayerLoopSystem { type = typeof(EndOfFrameSystem), updateDelegate = Run });
                }

                systems[i].subSystemList = children.ToArray();
                return true;
            }

            return false;
        }

        private struct EndOfFrameSystem
        {
        }
    }
}
