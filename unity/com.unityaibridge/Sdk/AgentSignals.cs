#nullable enable

using System;
using System.Collections.Generic;

namespace UnityAiBridge.Sdk
{
    /// <summary>What the bridge and the tools tell each other without a reference between their assemblies. Main thread only.</summary>
    internal static class AgentSignals
    {
        private static readonly List<string> Waiting = new List<string>();
        private static Action<string>? _show;

        /// <summary>The user has pressed Emergency Stop: what a tool has put off must not happen any more.</summary>
        public static event Action? Stopped;

        /// <summary>The agent is stopped. The bridge puts its own answer here.</summary>
        public static Func<bool> IsStopped { get; set; } = () => false;

        /// <summary>A file of ProjectSettings was read into the memory of the editor, outside of a refresh. The path is relative to the project.</summary>
        public static event Action<string>? SettingsRead;

        public static void RaiseSettingsRead(string file)
        {
            SettingsRead?.Invoke(file);
        }

        public static void RaiseStopped()
        {
            Stopped?.Invoke();
        }

        /// <summary>Shows a text to the user, in the console and in the window of the bridge.</summary>
        public static void Notice(string text)
        {
            if (_show == null)
            {
                Waiting.Add(text);
                return;
            }

            _show(text);
        }

        /// <summary>The bridge takes the texts from here on, also those that came before it was ready.</summary>
        public static void ShowNoticesWith(Action<string> show)
        {
            _show = show;
            var texts = Waiting.ToArray();
            Waiting.Clear();
            foreach (var text in texts)
            {
                show(text);
            }
        }
    }
}
