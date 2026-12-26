#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>
    /// Records the events of the real keyboard, mouse and gamepad with an InputEventTrace. Its buffer grows up to a limit, and the
    /// recording ends when the limit is reached: a ring buffer would lose the beginning without a word, and a replay would start
    /// from a state that the game never had. Written to the folder of the recording every few seconds, so that a crash of the editor
    /// loses only the last ones; the end of the game and a reload of scripts end the recording. Main thread only.
    /// </summary>
    internal sealed class InputRecorder : IInputRecorder
    {
        public static readonly InputRecorder Instance = new InputRecorder();

        private const long DefaultMaxBytes = 64L * 1024 * 1024;
        private const long FirstBytes = 1024 * 1024;

        // In the order of meta.json.
        private static readonly string[] KindNames = { "Keyboard", "Mouse", "Gamepad" };

        private static Session? _session;

        private InputRecorder()
        {
        }

        /// <summary>
        /// Whether the user works in Unity now. Without it the events are left out: they may be what the user types in another program.
        /// Replaced by tests: in batchmode Unity never has the focus.
        /// </summary>
        internal static Func<bool> IsFocused { get; set; } = () => InternalEditorUtility.isApplicationActive;

        /// <summary>Which devices are recorded. Replaced by tests: batchmode has no real devices.</summary>
        internal static Func<InputDevice, bool> IsRecorded { get; set; } = IsUsers;

        /// <summary>The limit of the buffer; replaced by tests.</summary>
        internal static long MaxBytes { get; set; } = DefaultMaxBytes;

        /// <summary>How often the recording is written while it is made; replaced by tests.</summary>
        internal static double FlushSeconds { get; set; } = 5;

        // A large recording is written less often: the whole file each time, on the main thread, while the user plays.
        private const long FlushBytes = 4 * 1024 * 1024;

        public string? Current => _session?.Name;

        /// <summary>The real devices of the kinds that a recording takes: keyboard, mouse and gamepad, no touch and no pens.</summary>
        public static bool IsUsers(InputDevice device)
        {
            return InputTakeover.IsReal(device) && !VirtualDevices.IsOurs(device) && KindOf(device) != null;
        }

        /// <summary>
        /// A new domain records nothing yet: a recording that says it is being made was left by an editor that stopped meanwhile.
        /// Must not throw: it runs when the scripts are loaded.
        /// </summary>
        public static void TruncateAbandoned()
        {
            try
            {
                InputRecordings.TruncateAbandoned();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"Input recordings that nobody makes any more cannot be looked for: {ToolLog.Short(e.Message)}");
            }
        }

        public static void Subscribe()
        {
            EditorApplication.update += Tick;
            // The recording is written whole before the domain goes: the next one knows nothing of it.
            AssemblyReloadEvents.beforeAssemblyReload += StopForReload;
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.ExitingPlayMode)
                {
                    StopByItself(RecordingMeta.GameEnded);
                }
            };
        }

        /// <summary>What a reload of scripts does to the recording; apart for tests, which cannot reload in Play Mode.</summary>
        internal static void StopForReload()
        {
            StopByItself(RecordingMeta.ScriptsReloaded);
        }

        public void Start(string name, RecordingMeta meta, double maxSeconds, string id)
        {
            if (_session != null)
            {
                throw new InvalidOperationException($"The recording '{_session.Name}' is being made.");
            }

            var max = MaxBytes;
            var trace = new InputEventTrace(Math.Min(FirstBytes, max), growBuffer: true, maxBufferSizeInBytes: max);
            var session = new Session(name, meta, trace, maxSeconds, id);
            trace.onFilterEvent = session.Accept;
            try
            {
                Write(session);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                trace.Dispose();
                Forget(name);
                ToolLog.Trace($"Input recording '{name}' cannot be started, request {id}: {ToolLog.Short(e.Message)}");
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The recording '{name}' cannot be written: {e.Message}",
                    "Look at the free space and the rights of the folder Library/UnityAiBridge/Recordings of the project.");
            }

            _session = session;
            InputSystem.onDeviceChange += session.OnDeviceChange;
            trace.Enable();
            var devices = InputSystem.devices.Where(d => IsRecorded(d)).Select(d => d.name).ToList();
            ToolLog.Trace(
                $"Input recording '{name}' started, up to {maxSeconds} s and {max} bytes, scene '{meta.Scene}', "
                + $"{devices.Count} devices ({string.Join(", ", devices)}), request {id}.");
        }

        public InputRecordingStopped? Stop(string reason)
        {
            var session = _session;
            if (session == null)
            {
                return null;
            }

            _session = null;
            InputSystem.onDeviceChange -= session.OnDeviceChange;
            var trace = session.Trace;
            trace.Disable();
            // Also when the buffer has just become full, and it is stopped before the editor's update has noticed it.
            if (session.Full)
            {
                reason = RecordingMeta.BufferFull;
            }

            session.Meta.State = reason == RecordingMeta.BufferFull ? RecordingMeta.Truncated : RecordingMeta.Done;
            session.Meta.StopReason = reason;
            try
            {
                Write(session);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"Input recording '{session.Name}' cannot be written at its end, request {session.Id}: {ToolLog.Short(e.Message)}");
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The end of the recording '{session.Name}' cannot be written: {e.Message}",
                    "What was written before is kept; the next start of the editor marks it truncated.");
            }
            finally
            {
                ToolLog.Trace(
                    $"Input recording '{session.Name}' ended ({reason}): {trace.eventCount} events, {trace.totalEventSizeInBytes} bytes, "
                    + $"{session.Meta.Seconds:F1} s, devices [{string.Join(", ", session.Meta.Devices)}], "
                    + $"{session.LeftOut} events left out without the focus, request {session.Id}.");
                trace.Dispose();
            }

            return new InputRecordingStopped
            {
                Name = session.Name,
                Seconds = session.Meta.Seconds,
                Events = Math.Max(0, session.WrittenEvents),
                Devices = session.Meta.Devices.ToList(),
                State = session.Meta.State,
                StopReason = reason
            };
        }

        // Once per update of the editor, also while the game is paused.
        private static void Tick()
        {
            var session = _session;
            if (session == null)
            {
                return;
            }

            if (!EditorApplication.isPlaying)
            {
                // Missed the end of the game.
                StopByItself(RecordingMeta.GameEnded);
            }
            else if (session.Full)
            {
                StopByItself(RecordingMeta.BufferFull);
            }
            else if (session.Elapsed >= session.MaxSeconds)
            {
                StopByItself(RecordingMeta.TimeLimit);
            }
            else if (InputState.currentTime - session.WrittenAt >= FlushSeconds * Math.Max(1, session.Trace.totalEventSizeInBytes / FlushBytes))
            {
                try
                {
                    Write(session);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // Tried again at the next turn; the end writes it or fails the call.
                    session.WrittenAt = InputState.currentTime;
                    ToolLog.Trace($"Input recording '{session.Name}' cannot be written now, request {session.Id}: {ToolLog.Short(e.Message)}");
                }
            }
        }

        // Nobody asks for the answer: the console tells the user, and list_input_recordings the agent.
        private static void StopByItself(string reason)
        {
            var name = _session?.Name;
            if (name == null)
            {
                return;
            }

            try
            {
                var stopped = Instance.Stop(reason)!;
                Debug.Log($"[AI Bridge] The input recording '{name}' has ended ({reason}): {stopped.Events} events in {stopped.Seconds:F1} s.");
            }
            catch (ToolException e)
            {
                Debug.LogWarning($"[AI Bridge] The input recording '{name}' has ended ({reason}), but {e.Message}");
            }
        }

        // The events only when there are new ones: the file may be large. meta.json last, so that it never names more than is there.
        private static void Write(Session session)
        {
            var trace = session.Trace;
            session.Meta.Seconds = Math.Round(session.Elapsed, 3);
            session.Meta.Devices = KindNames.Where(session.Kinds.Contains).ToList();
            session.Meta.FirstEventAt = session.FirstEventAt;
            session.Meta.Resets = session.Resets.Count > 0 ? session.Resets.ToList() : null;
            if (trace.eventCount != session.WrittenEvents)
            {
                InputRecordings.SaveEvents(session.Name, trace.WriteTo);
                session.WrittenEvents = trace.eventCount;
            }

            InputRecordings.Save(session.Name, session.Meta);
            session.WrittenAt = InputState.currentTime;
        }

        // A recording that could not be begun leaves nothing.
        private static void Forget(string name)
        {
            try
            {
                var folder = InputRecordings.FolderOf(name);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"The folder of the input recording '{name}' that could not be begun is left: {ToolLog.Short(e.Message)}");
            }
        }

        private static string? KindOf(InputDevice device)
        {
            return device is Keyboard ? KindNames[0] : device is Mouse ? KindNames[1] : device is Gamepad ? KindNames[2] : null;
        }

        private sealed class Session
        {
            public Session(string name, RecordingMeta meta, InputEventTrace trace, double maxSeconds, string id)
            {
                Name = name;
                Meta = meta;
                Trace = trace;
                MaxSeconds = maxSeconds;
                Id = id;
                StartedAt = InputState.currentTime;
            }

            public string Name { get; }

            public RecordingMeta Meta { get; }

            public InputEventTrace Trace { get; }

            public double MaxSeconds { get; }

            public string Id { get; }

            public double StartedAt { get; }

            public double Elapsed => InputState.currentTime - StartedAt;

            public HashSet<string> Kinds { get; } = new HashSet<string>();

            /// <summary>The buffer has no room for the next event: everything after it is left out.</summary>
            public bool Full { get; private set; }

            /// <summary>Events of recorded devices that did not reach the game, or came while Unity had no focus.</summary>
            public long LeftOut { get; private set; }

            /// <summary>Seconds from the beginning to the first recorded event; null before it.</summary>
            public double? FirstEventAt { get; private set; }

            public List<RecordedReset> Resets { get; } = new List<RecordedReset>();

            public long WrittenEvents { get; set; } = -1;

            public double WrittenAt { get; set; }

            // Called by the Input System for every event before it is recorded. Must not throw.
            public bool Accept(InputEventPtr eventPtr, InputDevice device)
            {
                if (Full || device == null || !IsRecorded(device))
                {
                    return false;
                }

                // Editor updates take the events that go to the windows of the editor and not to the game: with the Game view
                // in the background, or while the game is paused.
                if (!IsFocused() || InputState.currentUpdateType == InputUpdateType.Editor)
                {
                    LeftOut++;
                    return false;
                }

                // Aligned as the trace stores it. The trace would make room by dropping the oldest events.
                var bytes = (eventPtr.sizeInBytes + 3) & ~3u;
                if (Trace.totalEventSizeInBytes + bytes > Trace.maxSizeInBytes)
                {
                    Full = true;
                    return false;
                }

                Kinds.Add(KindOf(device)!);
                FirstEventAt ??= Math.Round(Math.Max(0, eventPtr.time - StartedAt), 3);
                return true;
            }

            // The game sees the keys and buttons of a device go up when it is reset, but no event of it is recorded. Must not throw.
            public void OnDeviceChange(InputDevice device, InputDeviceChange change)
            {
                if ((change == InputDeviceChange.SoftReset || change == InputDeviceChange.HardReset) && !Full && device != null && IsRecorded(device))
                {
                    Resets.Add(new RecordedReset { Device = device.deviceId, At = Math.Round(Elapsed, 3), Hard = change == InputDeviceChange.HardReset });
                }
            }
        }
    }
}
