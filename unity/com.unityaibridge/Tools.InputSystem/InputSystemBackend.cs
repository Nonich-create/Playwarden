#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>Plays input through virtual devices of the Input System package. This assembly exists only where the package does.</summary>
    internal sealed class InputSystemBackend : IInputBackend
    {
#if ENABLE_INPUT_SYSTEM
        public string? WhyUnavailable => null;
#else
        public string? WhyUnavailable => "The Input System package is installed, but the project is set to the old input only.";
#endif

        public IInputPlayback Prepare(IReadOnlyList<InputStep> steps, Func<InputPoint, Vector2> locate, string id)
        {
            return new InputScriptRunner(steps, locate, id);
        }

        public IEventReplay PrepareReplay(string name, RecordingMeta meta, double speed, string id)
        {
            return new InputReplay(name, meta, speed, id);
        }

        public IInputRecorder Recorder => InputRecorder.Instance;

        [InitializeOnLoadMethod]
        private static void Register()
        {
            // The import workers have no game, and many of them run.
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            var backend = new InputSystemBackend();
            InputBackends.Register(backend);
            InputRecorder.TruncateAbandoned();
            if (backend.WhyUnavailable != null)
            {
                return;
            }

            // What the domain before this one did not give back. Its devices would stay for ever, with their keys down.
            InputTakeover.End("the scripts were reloaded");
            VirtualDevices.RemoveAll("the scripts were reloaded");
            InputTakeover.Subscribe();
            VirtualDevices.Subscribe();
            InputRecorder.Subscribe();
            AssemblyReloadEvents.beforeAssemblyReload += () => GiveBack("the scripts are reloaded");
            EditorApplication.playModeStateChanged += change =>
            {
                // Also on the way in: with the domain kept, nothing of an earlier game may get into this one.
                if (change == PlayModeStateChange.ExitingPlayMode || change == PlayModeStateChange.EnteredEditMode
                    || change == PlayModeStateChange.ExitingEditMode)
                {
                    GiveBack("the game ended");
                }
            };
        }

        internal static void GiveBack(string reason)
        {
            InputTakeover.End(reason);
            VirtualDevices.RemoveAll(reason);
        }
    }
}
