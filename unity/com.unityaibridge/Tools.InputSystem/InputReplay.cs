#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;

namespace UnityAiBridge.Tools.InputBackend
{
    /// <summary>
    /// Plays the events of a recording on the virtual devices, each when its time has come: the first recorded keyboard, mouse
    /// and gamepad go to those of the bridge, others are left out and counted. The events are sent from the Input System's own
    /// update, before it reads its queue, so that the pauses are kept also between the frames. A state of another format than that
    /// of the plain device (a gamepad of XInput) goes to a virtual device of the recorded layout. Main thread only.
    /// </summary>
    internal sealed class InputReplay : IEventReplay
    {
        private const double MaxWaitSeconds = 5;

        // The updates in which the game takes input; the editor has its own, and before-render ones take no queue of ours.
        private const InputUpdateType GameUpdates = InputUpdateType.Dynamic | InputUpdateType.Fixed | InputUpdateType.Manual;

        // Input: the rest (configuration, removal, reset of a device) would act on the virtual device itself.
        private static readonly FourCC[] InputTypes = { StateEvent.Type, DeltaStateEvent.Type, TextEvent.Type, IMECompositionEvent.Type };

        private readonly string _name;
        private readonly string _id;
        private readonly double _speed;
        private readonly InputEventTrace _trace;
        private readonly List<InputEventPtr> _events = new List<InputEventPtr>();

        // The resets of the recorded devices that are played, by their time.
        private readonly List<RecordedReset> _resets;

        // The recorded devices that are played: their kind, layout and format.
        private readonly Dictionary<int, InputEventTrace.DeviceInfo> _devices = new Dictionary<int, InputEventTrace.DeviceInfo>();
        private readonly Dictionary<int, InputDevice> _targets = new Dictionary<int, InputDevice>();
        private readonly List<string> _unmapped = new List<string>();
        private readonly double _zero;
        private double _startedAt;
        private double _updatedAt;
        private int _next;
        private int _nextReset;
        private long _sent;
        private long _skipped;
        private int _updatesAfterLast = -1;
        private string? _gone;
        private bool _started;
        private bool _disposed;

        /// <exception cref="ToolException">The events cannot be read.</exception>
        public InputReplay(string name, RecordingMeta meta, double speed, string id)
        {
            _name = name;
            _id = id;
            _speed = speed;
            var path = InputRecordings.EventsPathOf(name);
            try
            {
                _trace = InputEventTrace.LoadFrom(path);
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Input recording '{name}' cannot be played, request {id}: cannot read {path}: {ToolLog.Short(e.Message)}");
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The events of the recording '{name}' cannot be read: {e.Message}",
                    "Delete it with delete_input_recording and record again.");
            }

            var taken = new HashSet<string>();
            foreach (var info in _trace.deviceInfos)
            {
                var kind = KindOf(info.layout);
                if (kind == null)
                {
                    _unmapped.Add($"{info.layout}: not a keyboard, mouse or gamepad of this project");
                }
                else if (!taken.Add(kind))
                {
                    _unmapped.Add($"{info.layout}: a second {kind.ToLowerInvariant()}, and the bridge has one");
                }
                else
                {
                    _devices[info.deviceId] = info;
                }
            }

            var current = new InputEventPtr();
            double? first = null;
            while (_trace.GetNextEvent(ref current))
            {
                first ??= current.time;
                if (_devices.ContainsKey(current.deviceId) && InputTypes.Contains(current.type))
                {
                    _events.Add(current);
                }
                else
                {
                    _skipped++;
                }
            }

            // The clock of the events is that of the game they were made in: only the distances between them hold in another game.
            _zero = (first ?? 0) - (meta.FirstEventAt ?? 0);
            _resets = (meta.Resets ?? new List<RecordedReset>()).Where(r => _devices.ContainsKey(r.Device)).OrderBy(r => r.At).ToList();
            Length = Math.Max(
                meta.Seconds,
                Math.Max(_events.Count > 0 ? _events[_events.Count - 1].time - _zero : 0, _resets.Count > 0 ? _resets[_resets.Count - 1].At : 0));
        }

        public IReadOnlyList<PlayedStep> Played => Array.Empty<PlayedStep>();

        public long Total => _events.Count;

        public long Sent => _sent;

        public long Skipped => _skipped;

        public IReadOnlyList<string> Unmapped => _unmapped;

        public double Length { get; }

        public double Reached => _started ? Math.Min(Length, Elapsed) : 0;

        // Seconds of the recording since the start.
        private double Elapsed => (InputState.currentTime - _startedAt) * _speed;

        public void Start()
        {
            _started = true;
            InputTakeover.Begin(_id);
            var kinds = _devices.Values.Select(d => KindOf(d.layout)).ToList();
            VirtualDevices.Require(
                kinds.Contains("Keyboard") || kinds.Contains("Mouse"),
                false,
                _devices.Values.Any(d => KindOf(d.layout) == "Gamepad" && d.stateFormat == GamepadState.Format));
            foreach (var pair in _devices.ToList())
            {
                var info = pair.Value;
                var kind = KindOf(info.layout);
                InputDevice? plain = kind == "Keyboard" ? VirtualDevices.KeyboardDevice
                    : kind == "Mouse" ? VirtualDevices.MouseDevice
                    : VirtualDevices.GamepadDevice;
                try
                {
                    _targets[pair.Key] = plain != null && plain.stateBlock.format == info.stateFormat ? plain : VirtualDevices.RequireLayout(info.layout);
                }
                catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
                {
                    _unmapped.Add($"{info.layout}: no virtual device of this layout can be made ({e.Message})");
                }
            }

            _startedAt = InputState.currentTime;
            _updatedAt = Time.realtimeSinceStartupAsDouble;
            InputSystem.onBeforeUpdate += Send;
            InputSystem.onAfterUpdate += Count;
            ToolLog.Trace(
                $"Replay of the input recording '{_name}': {_events.Count} events in {Length.ToString("F1", CultureInfo.InvariantCulture)} s at speed {_speed}, "
                + $"{_resets.Count} resets, {_skipped} left out, devices [{string.Join(", ", _targets.Select(t => $"{t.Key} -> {t.Value.name}"))}], "
                + $"unmapped [{string.Join("; ", _unmapped)}], request {_id}.");
        }

        public bool Tick()
        {
            if (_gone != null)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The virtual device {_gone} is gone: the game has removed it.", "Start the game anew.");
            }

            if (Time.realtimeSinceStartupAsDouble - _updatedAt >= MaxWaitSeconds)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The game has not taken the input for {MaxWaitSeconds} s: the Input System was not updated.",
                    $"Its update mode is {InputSystem.settings.updateMode}. In fixed update nothing is taken while the time scale is 0, "
                    + "and with manual updates the game itself has to call InputSystem.Update.");
            }

            // Also the pause after the last event, as long as it was recorded: what the game does then may be what is looked for.
            return _updatesAfterLast >= 2 && Elapsed >= Length;
        }

        public void Stop(string reason)
        {
            if (_started)
            {
                _started = false;
                InputSystem.onBeforeUpdate -= Send;
                InputSystem.onAfterUpdate -= Count;
                try
                {
                    VirtualDevices.ResetAll(reason);
                }
                finally
                {
                    InputTakeover.End(reason);
                    ToolLog.Trace($"Replay of the input recording '{_name}' ended: {_sent} of {_events.Count} events sent, {_skipped} left out, request {_id}: {reason}");
                }
            }

            if (!_disposed)
            {
                _disposed = true;
                _events.Clear();
                _trace.Dispose();
            }
        }

        // Before every update of the Input System. Must not throw.
        private void Send()
        {
            if ((InputState.currentUpdateType & GameUpdates) == 0 || _gone != null)
            {
                return;
            }

            _updatedAt = Time.realtimeSinceStartupAsDouble;
            var now = InputState.currentTime;
            var due = Elapsed;
            while (true)
            {
                var offset = _next < _events.Count ? Math.Max(0, _events[_next].time - _zero) : double.MaxValue;
                var resetAt = _nextReset < _resets.Count ? _resets[_nextReset].At : double.MaxValue;
                if (Math.Min(offset, resetAt) > due)
                {
                    break;
                }

                if (resetAt < offset)
                {
                    var reset = _resets[_nextReset++];
                    if (_targets.TryGetValue(reset.Device, out var rested) && rested.added)
                    {
                        // Through the queue, so that it comes in its place among the events.
                        var resetEvent = DeviceResetEvent.Create(rested.deviceId, reset.Hard);
                        resetEvent.baseEvent.time = Math.Min(now, _startedAt + (resetAt / _speed));
                        InputSystem.QueueEvent(ref resetEvent);
                    }

                    continue;
                }

                var eventPtr = _events[_next];
                _next++;
                if (!_targets.TryGetValue(eventPtr.deviceId, out var target))
                {
                    _skipped++;
                    continue;
                }

                if (!target.added)
                {
                    _gone = target.name;
                    return;
                }

                Queue(eventPtr, target, Math.Min(now, _startedAt + (offset / _speed)));
                _sent++;
            }

            if (_next == _events.Count && _nextReset == _resets.Count && _updatesAfterLast < 0)
            {
                _updatesAfterLast = 0;
            }
        }

        private void Count()
        {
            if (_updatesAfterLast >= 0 && (InputState.currentUpdateType & GameUpdates) != 0)
            {
                _updatesAfterLast++;
            }
        }

        // The event is changed in the buffer of the trace for the queue, which copies it, and then put back as it was.
        private static void Queue(InputEventPtr eventPtr, InputDevice target, double time)
        {
            var (device, recorded, id) = (eventPtr.deviceId, eventPtr.time, eventPtr.id);
            try
            {
                eventPtr.deviceId = target.deviceId;
                eventPtr.time = time;
                InputSystem.QueueEvent(eventPtr);
            }
            finally
            {
                eventPtr.deviceId = device;
                eventPtr.time = recorded;
                eventPtr.id = id;
            }
        }

        private static string? KindOf(string layout)
        {
            return IsBasedOn(layout, "Keyboard") ? "Keyboard"
                : IsBasedOn(layout, "Mouse") ? "Mouse"
                : IsBasedOn(layout, "Gamepad") ? "Gamepad"
                : null;
        }

        // A layout of another platform is not known here.
        private static bool IsBasedOn(string layout, string kind)
        {
            return !string.IsNullOrEmpty(layout) && InputSystem.IsFirstLayoutBasedOnSecond(layout, kind);
        }
    }
}
