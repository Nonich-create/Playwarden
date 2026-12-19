#nullable enable

using System;
using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// A count of frames that goes on in Edit Mode too: the frames of the game in Play Mode, the updates of the editor otherwise.
    /// Main thread only.
    /// </summary>
    internal static class FrameClock
    {
        private static int _updates;

        public static int Now => EditorApplication.isPlaying ? Time.frameCount : _updates;

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            EditorApplication.update += () => _updates++;
        }
    }

    /// <summary>
    /// The state of the Profiler that a measurement has changed, and how to give it back. It is kept in SessionState, so it survives a
    /// reload of scripts, and a measurement that nobody finishes is undone by time. Main thread only.
    /// </summary>
    internal static class ProfilerSession
    {
        private const string Key = "UnityAiBridge.profiler.session";

        // The measurement is stopped by its own timeout; this is for the case that nobody does it.
        internal static TimeSpan Grace = TimeSpan.FromSeconds(30);

        private static double _nextCheck;

        private sealed class Record
        {
            public string Id { get; set; } = "";

            public bool WasEnabled { get; set; }

            public bool WasEditor { get; set; }

            public long UntilTicks { get; set; }
        }

        /// <summary>Takes the Profiler for the call and switches it on.</summary>
        /// <param name="profileEditor">True: the frames of the editor are recorded too, for Edit Mode.</param>
        /// <exception cref="ToolException">Another call has the Profiler.</exception>
        public static void Begin(string id, TimeSpan limit, bool profileEditor)
        {
            Reap();
            if (Read() is { } held)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Another call is measuring with the Profiler already (request {held.Id}).",
                    "Wait until it ends, or stop it with cancel_operation, then repeat the call.");
            }

            // After Reap the state is the user's: a measurement that was lost has given it back.
            var record = new Record
            {
                Id = id, WasEnabled = ProfilerDriver.enabled, WasEditor = ProfilerDriver.profileEditor, UntilTicks = (DateTime.UtcNow + limit + Grace).Ticks
            };
            Write(record);
            ProfilerDriver.enabled = true;
            if (profileEditor)
            {
                ProfilerDriver.profileEditor = true;
            }

            ToolLog.Trace(
                $"Profiler is on for request {id}; the user had it {(record.WasEnabled ? "on" : "off")}, editor frames {(record.WasEditor ? "on" : "off")}.");
        }

        public static bool IsHeldBy(string id)
        {
            return Read()?.Id == id;
        }

        /// <summary>Gives the state back to the user, when the call has it. Safe to call again.</summary>
        public static void End(string id, string why)
        {
            var record = Read();
            if (record != null && record.Id == id)
            {
                Restore(record, why);
            }
        }

        /// <summary>Gives the state back when the time of the measurement is over and nobody has ended it.</summary>
        public static void Reap()
        {
            var record = Read();
            if (record != null && new DateTime(record.UntilTicks, DateTimeKind.Utc) < DateTime.UtcNow)
            {
                Restore(record, "its time was over and nobody had ended it");
            }
        }

        /// <summary>For tests: gives the state back whoever has it.</summary>
        internal static void Release()
        {
            var record = Read();
            if (record != null)
            {
                Restore(record, "released");
            }
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            EditorApplication.update += () =>
            {
                if (EditorApplication.timeSinceStartup < _nextCheck)
                {
                    return;
                }

                _nextCheck = EditorApplication.timeSinceStartup + 2;
                Reap();
            };
        }

        private static void Restore(Record record, string why)
        {
            ProfilerDriver.enabled = record.WasEnabled;
            ProfilerDriver.profileEditor = record.WasEditor;
            SessionState.EraseString(Key);
            ToolLog.Trace(
                $"Profiler is back as the user had it (recording {(record.WasEnabled ? "on" : "off")}, editor frames {(record.WasEditor ? "on" : "off")}): {why}, request {record.Id}.");
        }

        private static Record? Read()
        {
            var text = SessionState.GetString(Key, "");
            if (text.Length == 0)
            {
                return null;
            }

            try
            {
                return JsonConvert.DeserializeObject<Record>(text);
            }
            catch (JsonException)
            {
                SessionState.EraseString(Key);
                return null;
            }
        }

        private static void Write(Record record)
        {
            SessionState.SetString(Key, JsonConvert.SerializeObject(record));
        }
    }
}
