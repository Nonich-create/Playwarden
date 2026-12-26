#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Input that is being played in the game, and what is seen of the game meanwhile: the watched members, pictures and errors.
    /// The tool is polled only every 100 ms, so the work is done by a check of <see cref="FrameWatcher"/>, once per frame
    /// of the game. One at a time: there is one set of devices. Main thread only; nothing survives a reload of scripts.
    /// </summary>
    internal sealed class InputScenario
    {
        private const string Own = "input:";
        private const int MaxChanges = 100;
        private const int MaxErrors = 20;

        // The server cuts an answer after 40000 characters. The watched values get what the rest leaves of these.
        private const int MaxAnswer = 36000;
        private const int MaxErrorText = 400;
        private const int MinIntervalMs = 50;

        // The game answers to the last release in the next frame, and draws the answer in the one after.
        private const int SettleFrames = 2;

        private static InputScenario? _current;

        // Ended, and the tool has not asked for the result yet. The next scenario may begin meanwhile.
        private static readonly Dictionary<string, InputScenario> Uncollected = new Dictionary<string, InputScenario>();

        private readonly ToolContext _context;
        private readonly int _stepCount;
        private readonly List<Watched> _watched;
        private readonly IInputPlayback _playback;
        private readonly GameSequence? _shots;
        private readonly int _intervalMs;
        private readonly double _startedAt;
        private readonly long _errorMark;
        private string? _note;
        private string? _stopped;
        private int _lastFrame;
        private int _framesSkipped;
        private int _settled = -1;
        private bool _shotsFailed;
        private ToolResult? _result;
        private InputResult? _info;
        private ToolException? _failure;

        private InputScenario(
            ToolContext context, int stepCount, int plannedMs, List<Watched> watched, IInputPlayback playback, GameSequence? shots, int intervalMs, string? note)
        {
            _context = context;
            _stepCount = stepCount;
            PlannedMs = plannedMs;
            _watched = watched;
            _playback = playback;
            _shots = shots;
            _intervalMs = intervalMs;
            _note = note;
            _startedAt = Time.realtimeSinceStartupAsDouble;
            _errorMark = RuntimeErrors.Mark;
            _lastFrame = Time.frameCount;
        }

        /// <summary>The one that is being played.</summary>
        public static InputScenario? Current => _current;

        public string Id => _context.RequestId;

        /// <summary>What the steps take at 60 frames per second. A slow game takes longer: at most one change goes into a frame.</summary>
        public int PlannedMs { get; }

        public bool Ended => _result != null || _failure != null;

        /// <summary>How long it was played, once it has ended.</summary>
        public double Seconds { get; private set; }

        public float Progress =>
            _playback is IEventReplay replay
                ? Mathf.Clamp01((float)(replay.Reached / (replay.Length + 0.1)))
                : Mathf.Clamp01(_playback.Played.Count / (float)(_stepCount + 1));

        /// <summary>What is played: the steps, or the events of a recording.</summary>
        public IInputPlayback Playback => _playback;

        /// <summary>Checks everything, takes the input of the game over and starts to play.</summary>
        /// <param name="waitSpeed">
        /// For replay_input: the steps of the kind wait are made this many times shorter after they are checked. The steps are changed in place.
        /// </param>
        /// <exception cref="ToolException">Something is wrong with the arguments, input cannot be played here, or another scenario is played.</exception>
        public static InputScenario Begin(
            ToolContext context, IReadOnlyList<InputStep> steps, IReadOnlyList<RuntimeWatch>? watch = null, int screenshotEvery = 0, int maxSize = 1536,
            double waitSpeed = 1)
        {
            var backend = RequireFree();
            InputSteps.Check(steps);
            if (waitSpeed != 1)
            {
                foreach (var wait in steps.Where(s => s.Kind == InputStepKind.Wait))
                {
                    wait.DurationMs = (int)Math.Round(wait.DurationMs!.Value / waitSpeed);
                }
            }

            CheckPoints(context, steps);
            return Launch(
                context, steps.Count, steps.Sum(InputSteps.PlannedMsOf), watch, screenshotEvery, maxSize,
                () => backend.Prepare(steps, point => ScreenPoints.Locate(context, point), context.RequestId),
                $"{steps.Count} steps ({string.Join(", ", steps.Take(10).Select(s => s.Kind))}{(steps.Count > 10 ? ", ..." : "")})");
        }

        /// <summary>Checks everything, takes the input of the game over and starts to play the events of a recording.</summary>
        /// <param name="plannedMs">How long the replay takes.</param>
        /// <param name="prepare">Reads the events; called after everything else is checked.</param>
        /// <exception cref="ToolException">Something is wrong with the arguments or the recording, input cannot be played here, or another scenario is played.</exception>
        public static InputScenario Replay(
            ToolContext context, int plannedMs, Func<IInputBackend, IEventReplay> prepare, IReadOnlyList<RuntimeWatch>? watch, int screenshotEvery, int maxSize)
        {
            var backend = RequireFree();
            return Launch(context, 0, plannedMs, watch, screenshotEvery, maxSize, () => prepare(backend), "the events of a recording");
        }

        // What every scenario needs before anything is checked.
        private static IInputBackend RequireFree()
        {
            var backend = InputBackends.Require();
            if (_current != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Another input scenario is still being played, request {_current.Id}: {_current.DescribeProgress()}.",
                    "Wait until it ends, or stop it with cancel_operation.");
            }

            if (backend.Recorder.Current is { } recording)
            {
                // The input of the agent would get into what the user plays, and the real devices would be off for the rest of it.
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"The input of the user is being recorded as '{recording}'.",
                    "Wait until the recording ends, or end it with stop_input_recording.");
            }

            return backend;
        }

        private static InputScenario Launch(
            ToolContext context, int stepCount, int planned, IReadOnlyList<RuntimeWatch>? watch, int screenshotEvery, int maxSize,
            Func<IInputPlayback> prepare, string what)
        {
            var watched = Watch(context, watch);
            var interval = screenshotEvery;
            var shots = screenshotEvery == 0 ? null : Shots(context, planned, maxSize, ref interval);
            var playback = prepare();

            var scenario = new InputScenario(
                context, stepCount, planned, watched, playback, shots, interval,
                shots != null && interval != screenshotEvery
                    ? $"The pictures are {interval} ms apart and not {screenshotEvery}: the grid has at most {GameSequence.MaxCount}."
                    : null);
            _current = scenario;
            ToolLog.Trace($"Input scenario of {what}, planned {planned} ms, from frame {Time.frameCount}, request {scenario.Id}.");
            try
            {
                playback.Start();
                foreach (var w in watched)
                {
                    w.Read(context);
                }

                scenario.TakeShot();
            }
            catch (Exception e)
            {
                scenario.Fail(e as ToolException ?? new ToolException(ToolErrorCodes.ToolFailed, $"The input could not be started: {e.Message}"));
                Forget(scenario);
                throw;
            }

            FrameWatcher.Start(Own + scenario.Id, scenario.Check);
            return scenario;
        }

        public static InputScenario? Find(string id)
        {
            return _current != null && _current.Id == id ? _current
                : Uncollected.TryGetValue(id, out var ended) ? ended
                : null;
        }

        /// <summary>Forgets a scenario that has ended.</summary>
        public static void Forget(InputScenario scenario)
        {
            Uncollected.Remove(scenario.Id);
        }

        public string DescribeProgress()
        {
            if (_playback is IEventReplay replay)
            {
                return string.Format(
                    CultureInfo.InvariantCulture, "{0:F1} s of {1:F1} s, event {2} of {3}", replay.Reached, replay.Length, replay.Sent, replay.Total);
            }

            var played = _playback.Played;
            return played.Count == 0
                ? $"0 of {_stepCount} steps"
                : $"{InputSteps.NameOf(played.Count, played[played.Count - 1].Kind)} of {_stepCount}";
        }

        /// <summary>Stops the scenario, releases everything and keeps the reason for the tool.</summary>
        public void Fail(ToolException reason)
        {
            if (Ended)
            {
                return;
            }

            var errors = RuntimeErrors.Since(_errorMark);
            _failure = new ToolException(
                reason.Code,
                $"{reason.Message} It was at {DescribeProgress()}."
                + (errors.Count > 0 ? $" The first error of the game meanwhile: {errors[0].Message}" : ""),
                reason.Hint);
            Close($"stopped at {DescribeProgress()}: {reason.Message}");
        }

        /// <summary>Ends the one that is being played, if any, because the game stands still.</summary>
        public static void FailPaused()
        {
            _current?.Fail(new ToolException(
                ToolErrorCodes.WrongEditorState, "The game was paused while the input was played.", GameState.PauseHint));
        }

        /// <summary>What was played, once the scenario has ended and was not stopped from outside.</summary>
        public InputResult? Info => _info;

        /// <exception cref="ToolException">The scenario was stopped from outside.</exception>
        public ToolResult TakeResult()
        {
            return _result ?? throw _failure!;
        }

        /// <summary>
        /// What a reload of scripts does: the one that is being played is stopped and released, and nobody gets the result of any.
        /// The completion that asks next finds nothing and fails.
        /// </summary>
        internal static void Abandon(string reason)
        {
            _current?.Fail(new ToolException(ToolErrorCodes.ToolFailed, $"The input was stopped: {reason}."));
            _current = null;
            Uncollected.Clear();
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            // The next domain knows nothing of it: what is held is let go now.
            AssemblyReloadEvents.beforeAssemblyReload += () => Abandon("the scripts are reloaded");
            EditorApplication.playModeStateChanged += change =>
            {
                // The scenario belongs to one game. With the domain kept, the next game would inherit it.
                if (change == PlayModeStateChange.ExitingPlayMode)
                {
                    _current?.Fail(new ToolException(ToolErrorCodes.WrongEditorState, "The game ended while the input was played."));
                }
                else if (change == PlayModeStateChange.ExitingEditMode)
                {
                    _current = null;
                    Uncollected.Clear();
                }
            };
        }

        // The numbers are the agent's mistake and are told before anything moves. An object may still come on the screen
        // while the steps are played, so only the one of the first step is looked for now.
        private static void CheckPoints(ToolContext context, IReadOnlyList<InputStep> steps)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                foreach (var point in new[] { InputSteps.PointOf(steps[i]), steps[i].From, steps[i].To })
                {
                    if (point == null || (point.Target != null && i > 0))
                    {
                        continue;
                    }

                    try
                    {
                        ScreenPoints.Locate(context, point);
                    }
                    catch (ToolException e)
                    {
                        throw new ToolException(e.Code, $"{InputSteps.NameOf(i + 1, steps[i].Kind)}: {e.Message}", e.Hint);
                    }
                }
            }
        }

        private static List<Watched> Watch(ToolContext context, IReadOnlyList<RuntimeWatch>? watch)
        {
            return WatchedSource.List(context, watch, "watch").Select(source => new Watched(source)).ToList();
        }

        private static GameSequence Shots(ToolContext context, int plannedMs, int maxSize, ref int interval)
        {
            if (interval < MinIntervalMs)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'screenshotEvery' must be 0 or at least {MinIntervalMs}, got {interval}.");
            }

            ScreenshotTools.CheckSize(maxSize);
            ScreenshotTools.RequireGraphics();
            // One picture is for the beginning and one for the end.
            interval = Math.Max(interval, (int)Math.Ceiling(plannedMs / (double)(GameSequence.MaxCount - 1)));
            var count = Math.Max(2, (int)Math.Ceiling(plannedMs / (double)interval) + 1);
            return GameSequence.Detached(context, Math.Min(GameSequence.MaxCount, count), maxSize);
        }

        // Once per frame of the running game. Must not throw.
        private WatchOutcome Check()
        {
            try
            {
                try
                {
                    Step();
                }
                catch (ToolException e)
                {
                    // The agent has to know what was played before, so it is not a failure of the call.
                    _stopped = $"{DescribeProgress()}: {e.Message}{(e.Hint != null ? " " + e.Hint : "")}";
                    Finish();
                }
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Input scenario failed, request {Id}: {e}");
                Fail(new ToolException(ToolErrorCodes.ToolFailed, $"The input could not be played: {e.GetType().Name}: {e.Message}."));
            }

            return new WatchOutcome(Ended, new JValue(_playback.Played.Count), Time.frameCount);
        }

        private void Step()
        {
            var frame = Time.frameCount;
            _framesSkipped += Math.Max(0, frame - _lastFrame - 1);
            _lastFrame = frame;
            foreach (var w in _watched)
            {
                w.Read(_context);
            }

            var elapsedMs = (Time.realtimeSinceStartupAsDouble - _startedAt) * 1000;
            if (_shots != null && _shots.Tiles.Count < _shots.Count - 1 && elapsedMs >= (double)_shots.Tiles.Count * _intervalMs)
            {
                TakeShot();
            }

            if (_settled >= 0)
            {
                if (++_settled >= SettleFrames)
                {
                    Finish();
                }
            }
            else if (_playback.Tick())
            {
                _settled = 0;
            }
            else if (elapsedMs > (PlannedMs * 2.0) + 50000)
            {
                // The tool gives up a little later, and then nobody would give the input back.
                throw new ToolException(ToolErrorCodes.ToolFailed, $"The steps were planned for {PlannedMs} ms and have taken {elapsedMs:F0} ms.");
            }
        }

        private void Finish()
        {
            if (Ended)
            {
                return;
            }

            if (_shots != null)
            {
                TakeShot();
            }

            var errors = RuntimeErrors.Since(_errorMark);
            var info = new InputResult
            {
                Completed = _stopped == null,
                Stopped = _stopped,
                Steps = _playback.Played.ToList(),
                Errors = errors.Take(MaxErrors).Select(e => new RuntimeError
                {
                    Type = e.Type,
                    // get_runtime_errors has the whole text.
                    Message = e.Message.Length > MaxErrorText ? e.Message.Substring(0, MaxErrorText) + "..." : e.Message,
                    Count = e.Count > 1 ? e.Count : (int?)null,
                    Time = e.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                }).ToList(),
                MoreErrors = errors.Count > MaxErrors ? errors.Count - MaxErrors : (int?)null,
                FramesSkipped = _framesSkipped,
                Frame = Time.frameCount,
                Screenshots = _shots != null && _shots.Tiles.Count > 0 ? _shots.Describe() : null,
                Note = string.Join(" ", new[] { _note, _shots?.Note }.Where(n => !string.IsNullOrEmpty(n))) is { Length: > 0 } note ? note : null
            };
            if (_watched.Count > 0)
            {
                info.Watch = new List<WatchedMember>();
                var left = MaxAnswer - JToken.FromObject(info).ToString(Newtonsoft.Json.Formatting.None).Length;
                for (var i = 0; i < _watched.Count; i++)
                {
                    // What one does not need is for those after it.
                    info.Watch.Add(_watched[i].Describe(left / (_watched.Count - i), out var used));
                    left -= used;
                }
            }

            _info = info;
            _result = _shots != null && _shots.Tiles.Count > 0
                ? ToolResult.Image(_shots.Compose(out _), info)
                : ToolResult.Ok(info);
            Close(_stopped == null ? "done" : $"stopped: {_stopped}");
        }

        // A picture that cannot be taken does not stop the input.
        private void TakeShot()
        {
            if (_shots == null || _shotsFailed)
            {
                return;
            }

            try
            {
                _shots.Take();
            }
            catch (ToolException e)
            {
                _shotsFailed = true;
                _note = $"{_note} Pictures could not be taken: {e.Message}".Trim();
                ToolLog.Trace($"Pictures of the input scenario stopped, request {Id}: {e.Message}");
            }
        }

        private void Close(string how)
        {
            _current = null;
            Seconds = Time.realtimeSinceStartupAsDouble - _startedAt;
            Uncollected[Id] = this;
            FrameWatcher.Stop(Own + Id);
            try
            {
                _playback.Stop(how);
            }
            finally
            {
                ToolLog.Trace(
                    $"Input scenario ended at frame {Time.frameCount} after {(Time.realtimeSinceStartupAsDouble - _startedAt) * 1000:F0} ms, "
                    + $"{_framesSkipped} frames skipped, request {Id}: {how}");
            }
        }

        /// <summary>A member that is read in every frame.</summary>
        private sealed class Watched
        {
            private readonly WatchedSource _source;
            private readonly RuntimeWatch _watch;
            private readonly List<WatchedValue> _changes = new List<WatchedValue>();
            private JToken? _lastRead;
            private WatchedValue? _last;
            private int _more;

            public Watched(WatchedSource source)
            {
                _source = source;
                _watch = source.Watch;
            }

            public void Read(ToolContext context)
            {
                var value = _source.ReadWhole(context);
                if (_lastRead != null && JToken.DeepEquals(_lastRead, value))
                {
                    return;
                }

                _lastRead = value;
                _last = new WatchedValue { Frame = Time.frameCount, Value = WatchedSource.Shorten(value) };
                if (_changes.Count < MaxChanges)
                {
                    _changes.Add(_last);
                }
                else
                {
                    _more++;
                }
            }

            /// <param name="room">The characters that this member may take in the answer.</param>
            /// <param name="used">The characters that it takes.</param>
            public WatchedMember Describe(int room, out int used)
            {
                used = _watch.Target.Length + (_watch.Component?.Length ?? 0) + _watch.Member.Length + 100;
                var last = SizeOf(_last!);
                var shown = 0;
                for (; shown < _changes.Count; shown++)
                {
                    var size = SizeOf(_changes[shown]);
                    // There must be room for the last value too when not all changes fit.
                    if (used + size + (shown < _changes.Count - 1 || _more > 0 ? last : 0) > room)
                    {
                        break;
                    }

                    used += size;
                }

                var more = _changes.Count - shown + _more;
                used += more > 0 ? last : 0;
                return new WatchedMember
                {
                    Target = _watch.Target,
                    Component = _watch.Component,
                    Member = _watch.Member,
                    Changes = _changes.Take(shown).ToList(),
                    MoreChanges = more > 0 ? more : (int?)null,
                    Last = more > 0 ? _last : null
                };
            }

            private static int SizeOf(WatchedValue value)
            {
                return (value.Value?.ToString(Newtonsoft.Json.Formatting.None).Length ?? 4) + 30;
            }
        }
    }

    /// <summary>
    /// A member of a component of the running game that is read again and again: by simulate_input in every frame, by watch_values
    /// at every row. Main thread only.
    /// </summary>
    internal sealed class WatchedSource
    {
        public const int MaxCount = 10;
        private const int MaxValue = 1000;

        private Component? _component;

        private WatchedSource(RuntimeWatch watch)
        {
            Watch = watch;
        }

        public RuntimeWatch Watch { get; }

        /// <summary>Checks the list and every member in it before anything starts: a wrong target or member is the agent's mistake.</summary>
        /// <param name="parameter">The name of the list for the message.</param>
        /// <exception cref="ToolException">The list is too long, an entry is empty, or there is no such component or member.</exception>
        public static List<WatchedSource> List(ToolContext context, IReadOnlyList<RuntimeWatch>? watch, string parameter)
        {
            if (watch == null)
            {
                return new List<WatchedSource>();
            }

            if (watch.Count > MaxCount || watch.Any(w => w == null || string.IsNullOrWhiteSpace(w.Target) || string.IsNullOrWhiteSpace(w.Member)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{parameter}' takes up to {MaxCount} entries, each with 'target' and 'member'.");
            }

            var sources = watch.Select(w => new WatchedSource(w)).ToList();
            foreach (var source in sources)
            {
                source._component = ComponentAccess.Find(context, source.Watch.Target, source.Watch.Component);
                context.Members.Read(source._component, source.Watch.Member);
            }

            return sources;
        }

        /// <summary>The whole value, or an object with <c>error</c> when it cannot be read now.</summary>
        public JToken ReadWhole(ToolContext context)
        {
            try
            {
                // The path is looked up again only when the component is gone: the scene may have been loaded anew.
                if (_component == null)
                {
                    _component = ComponentAccess.Find(context, Watch.Target, Watch.Component);
                }

                return context.Members.Read(_component, Watch.Member).Value;
            }
            catch (ToolException e)
            {
                return new JObject { ["error"] = e.Message };
            }
        }

        /// <summary>A value for the answer: one of more than 1000 characters is given by its length and beginning.</summary>
        public static JToken Shorten(JToken value)
        {
            var text = value is JValue { Type: not JTokenType.String } ? "" : value.ToString(Newtonsoft.Json.Formatting.None);
            return text.Length <= MaxValue
                ? value
                : new JObject { ["length"] = text.Length, ["beginning"] = text.Substring(0, MaxValue) };
        }
    }
}
