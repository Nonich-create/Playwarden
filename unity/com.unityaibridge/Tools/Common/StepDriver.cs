#nullable enable

using Newtonsoft.Json;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>The frames that step_frames has still to run.</summary>
    internal sealed class StepJob
    {
        /// <summary>The request of the tool: a job of an earlier request is not the one that a tool waits for.</summary>
        public string Id { get; set; } = "";

        public int Total { get; set; }

        public int Remaining { get; set; }

        /// <summary>The frame in which the last step was asked for; -1 when no step is under way.</summary>
        public int IssuedAt { get; set; } = -1;

        public bool Done { get; set; }

        /// <summary>Why the job stopped before its end; null for a job that has finished.</summary>
        public string? Failure { get; set; }
    }

    /// <summary>
    /// Steps a paused game frame by frame. Once per update of the editor, and not once per poll of the tool, which comes
    /// every 100 ms: only that way the number of frames is exact. The job is in SessionState, so that a reload of
    /// scripts in the game does not lose it.
    /// </summary>
    internal static class StepDriver
    {
        private const string Key = "UnityAiBridge.step";

        private static StepJob? _job;
        private static bool _loaded;

        public static StepJob? Current
        {
            get
            {
                if (!_loaded)
                {
                    _loaded = true;
                    var text = SessionState.GetString(Key, "");
                    _job = text.Length == 0 ? null : JsonConvert.DeserializeObject<StepJob>(text);
                }

                return _job;
            }
        }

        /// <summary>Pauses the game and starts to step it.</summary>
        /// <exception cref="ToolException">Another job is going on.</exception>
        public static void Begin(string id, int count)
        {
            var current = Current;
            if (current != null && !current.Done && current.Failure == null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Another step_frames is still going on: {current.Remaining} of {current.Total} frames are left.",
                    "Wait until it ends, or stop it with cancel_operation, or with resume_game.");
            }

            Replace(new StepJob { Id = id, Total = count, Remaining = count });
            EditorApplication.isPaused = true;
            // Its keys must be up before the first step, and the tool looks at it only in its next poll.
            InputScenario.FailPaused();
            ToolLog.Trace($"Stepping {count} frames from frame {Time.frameCount}, request {id}.");
        }

        /// <summary>Puts a job in place of the current one, without stepping. For tests.</summary>
        internal static void Install(StepJob? job)
        {
            Replace(job);
        }

        /// <summary>Forgets the job, finished or not. The game stays paused.</summary>
        public static void Clear()
        {
            Replace(null);
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            // Static state must not outlive a game: with the domain kept, the next game would find the job of this one.
            if (change == PlayModeStateChange.ExitingPlayMode)
            {
                Stop("The game ended before the frames were stepped.");
            }
            else if (change == PlayModeStateChange.ExitingEditMode)
            {
                Replace(null);
            }
        }

        private static void Tick()
        {
            var job = Current;
            if (job == null || job.Done || job.Failure != null)
            {
                return;
            }

            if (!EditorApplication.isPlaying)
            {
                Stop("The game ended before the frames were stepped.");
                return;
            }

            var frame = Time.frameCount;
            if (job.IssuedAt >= 0 && frame > job.IssuedAt)
            {
                job.Remaining--;
                job.IssuedAt = -1;
                if (job.Remaining <= 0)
                {
                    job.Done = true;
                    Save(job);
                    ToolLog.Trace($"Stepped {job.Total} frames, the game is at frame {frame}, request {job.Id}.");
                    return;
                }
            }

            if (job.IssuedAt < 0)
            {
                if (!EditorApplication.isPaused)
                {
                    // Somebody resumed the game: stop it again and step in the next update.
                    EditorApplication.isPaused = true;
                    return;
                }

                EditorApplication.Step();
                job.IssuedAt = frame;
            }

            Save(job);
        }

        private static void Stop(string failure)
        {
            var job = Current;
            if (job != null && !job.Done && job.Failure == null)
            {
                job.Failure = failure;
                Save(job);
                ToolLog.Trace($"Stepping stopped with {job.Remaining} of {job.Total} frames left: {failure} Request {job.Id}.");
            }
        }

        private static void Replace(StepJob? job)
        {
            _loaded = true;
            _job = job;
            if (job == null)
            {
                SessionState.EraseString(Key);
            }
            else
            {
                Save(job);
            }
        }

        private static void Save(StepJob job)
        {
            SessionState.SetString(Key, JsonConvert.SerializeObject(job));
        }
    }
}
