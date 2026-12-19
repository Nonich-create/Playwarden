#nullable enable

using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using UnityAiBridge.Protocol;
using UnityEditor;

namespace UnityAiBridge.Editor.Dispatching
{
    /// <summary>
    /// What the editor is doing and whether its main thread responds.
    /// Reading and <see cref="Wake"/> are safe on any thread, the rest is for the main one.
    /// </summary>
    internal sealed class EditorStateTracker
    {
        private readonly Action? _signalTick;

        private volatile EditorState _state = EditorState.Ready;
        private volatile bool _isPlaying;

        // Time of the first wake-up that the main thread has not answered yet, 0 when there is none.
        private long _wokenAt;

        private bool _executing;
        private bool _stopped;
        private bool _final;

        /// <param name="signalTick">Asks the editor for an update; null when there is no way to do it.</param>
        public EditorStateTracker(Action? signalTick)
        {
            _signalTick = signalTick;
        }

        /// <summary>Raised on the main thread.</summary>
        public event Action<EditorState>? Changed;

        public EditorState State => _state;

        public bool IsPlaying => _isPlaying;

        /// <summary>
        /// How long the main thread has not responded to a wake-up. It grows while a tool, an import or a modal window
        /// holds the editor, and stays 0 in an editor that merely has nothing to do.
        /// </summary>
        public long MainThreadLagMs
        {
            get
            {
                var wokenAt = Interlocked.Read(ref _wokenAt);
                return wokenAt == 0 ? 0 : (Stopwatch.GetTimestamp() - wokenAt) * 1000 / Stopwatch.Frequency;
            }
        }

        /// <summary>
        /// Finds the internal method that makes the editor run an update at once. Without focus the editor hardly
        /// runs any by itself. Null when this version of Unity has no such method.
        /// </summary>
        public static Action? FindSignalTick()
        {
            return typeof(EditorApplication)
                .GetMethod("SignalTick", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)
                ?.CreateDelegate(typeof(Action)) as Action;
        }

        /// <summary>Asks the editor to run an update soon.</summary>
        public void Wake()
        {
            Interlocked.CompareExchange(ref _wokenAt, Stopwatch.GetTimestamp(), 0);
            _signalTick?.Invoke();
        }

        /// <summary>Call in every update.</summary>
        public void Refresh()
        {
            Interlocked.Exchange(ref _wokenAt, 0);
            _isPlaying = EditorApplication.isPlaying;
            if (!_final)
            {
                Set(Choose(BuildPipeline.isBuildingPlayer, EditorApplication.isCompiling, _executing, _isPlaying, _stopped));
            }
        }

        public void SetExecuting(bool executing)
        {
            _executing = executing;
            Refresh();
        }

        /// <summary>The user has stopped the agents, or has let them work again. The state tells it to everybody who connects.</summary>
        public void SetStopped(bool stopped)
        {
            _stopped = stopped;
            Refresh();
        }

        /// <summary>Enters a state that lasts until this domain is unloaded.</summary>
        public void Finish(EditorState state)
        {
            _final = true;
            Set(state);
        }

        internal static EditorState Choose(bool building, bool compiling, bool executing, bool playing, bool stopped = false)
        {
            // Before the rest: a stopped agent must not read "Ready" or "Compiling" and wait for the editor.
            return stopped ? EditorState.Stopped
                : building ? EditorState.Building
                : compiling ? EditorState.Compiling
                : executing ? EditorState.Executing
                : playing ? EditorState.PlayMode
                : EditorState.Ready;
        }

        private void Set(EditorState state)
        {
            if (_state != state)
            {
                _state = state;
                Changed?.Invoke(state);
            }
        }
    }
}
