#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Gives the running game the input of a player. The one for the Input System is in an assembly of its own, which exists
    /// only where the package is installed, and tells of itself with <see cref="InputBackends.Register"/>.
    /// Main thread only.
    /// </summary>
    internal interface IInputBackend
    {
        /// <summary>Null when the input can be played. Otherwise why not: a whole sentence for the agent.</summary>
        string? WhyUnavailable { get; }

        /// <summary>Checks the steps. Nothing is changed before <see cref="IInputPlayback.Start"/>.</summary>
        /// <param name="steps">They have passed <see cref="InputSteps.Check"/>.</param>
        /// <param name="locate">Where a point is on the screen now, in pixels from the bottom left.</param>
        /// <param name="id">The request, for the log.</param>
        /// <exception cref="ToolException">A key or a control is not known.</exception>
        IInputPlayback Prepare(IReadOnlyList<InputStep> steps, Func<InputPoint, Vector2> locate, string id);

        /// <summary>Reads a recording of events for <c>replay_input</c>. Nothing is changed before <see cref="IInputPlayback.Start"/>.</summary>
        /// <param name="name">The recording, for messages and the log.</param>
        /// <param name="meta">Its meta.json, of the kind <see cref="RecordingMeta.Events"/>.</param>
        /// <param name="speed">How many times faster than it was recorded, from 0.25 to 4.</param>
        /// <param name="id">The request, for the log.</param>
        /// <exception cref="ToolException">The events cannot be read.</exception>
        IEventReplay PrepareReplay(string name, RecordingMeta meta, double speed, string id);

        /// <summary>Records what the user does with the real devices. Only while <see cref="WhyUnavailable"/> is null.</summary>
        IInputRecorder Recorder { get; }
    }

    /// <summary>
    /// Records the events of the real keyboard, mouse and gamepad into the folder of a recording (<see cref="InputRecordings"/>).
    /// One recording at a time. Main thread only.
    /// </summary>
    internal interface IInputRecorder
    {
        /// <summary>The name of the recording that is being made; null when none is.</summary>
        string? Current { get; }

        /// <summary>Begins to record and writes the meta.json of the recording with the state <see cref="RecordingMeta.Recording"/>.</summary>
        /// <param name="name">It has passed <see cref="InputRecordings.RequireFree"/>.</param>
        /// <param name="meta">What the game was like at the beginning; the recorder fills in the rest.</param>
        /// <param name="maxSeconds">After so many seconds of the clock the recording ends by itself.</param>
        /// <param name="id">The request, for the log.</param>
        void Start(string name, RecordingMeta meta, double maxSeconds, string id);

        /// <summary>Ends the current recording and keeps it.</summary>
        /// <param name="reason">The stop reason for meta.json, one of the constants of <see cref="RecordingMeta"/>.</param>
        /// <returns>Null when nothing was being recorded.</returns>
        /// <exception cref="ToolException">The recording could not be written.</exception>
        InputRecordingStopped? Stop(string reason);
    }

    /// <summary>Steps of input that are being played.</summary>
    internal interface IInputPlayback
    {
        /// <summary>The steps that have begun, in order; the last one is being played.</summary>
        IReadOnlyList<PlayedStep> Played { get; }

        /// <summary>Takes the input of the game over.</summary>
        void Start();

        /// <summary>Goes on. Call once per frame of the game.</summary>
        /// <returns>True when all steps are over and the game has got all of the input.</returns>
        /// <exception cref="ToolException">A step cannot be played.</exception>
        bool Tick();

        /// <summary>Lets go of everything that is held and gives the input back. May be called at any time and more than once.</summary>
        void Stop(string reason);
    }

    /// <summary>
    /// The events of a recording that are being played on the virtual devices, with the pauses between them. Its
    /// <see cref="IInputPlayback.Played"/> is empty: there are no steps.
    /// </summary>
    internal interface IEventReplay : IInputPlayback
    {
        /// <summary>The events that are to be played.</summary>
        long Total { get; }

        /// <summary>The events that have been sent to the game.</summary>
        long Sent { get; }

        /// <summary>The events that are left out: of devices that have no virtual one, or of a kind that is not input.</summary>
        long Skipped { get; }

        /// <summary>The recorded devices whose events are left out, with the reason.</summary>
        IReadOnlyList<string> Unmapped { get; }

        /// <summary>The time of the recording that the replay has reached, in seconds, and its whole length.</summary>
        double Reached { get; }

        double Length { get; }
    }

    /// <summary>The backend in use, if any.</summary>
    internal static class InputBackends
    {
        private const string Advice =
            "Simulated input needs the package com.unity.inputsystem (1.11 or newer) and Project Settings > Player > Active Input Handling "
            + "set to 'Input System Package (New)' or 'Both'; the editor has to be restarted after that. "
            + "A game that reads only the old UnityEngine.Input cannot be driven: Unity does not let its values be replaced. "
            + "There set_runtime_value can change the state of the game instead.";

        public static IInputBackend? Current { get; private set; }

        /// <summary>The name of the recording of the real devices that is being made; null when none is.</summary>
        public static string? Recording => Current != null && Current.WhyUnavailable == null ? Current.Recorder.Current : null;

        public static void Register(IInputBackend? backend)
        {
            Current = backend;
        }

        /// <param name="what">What cannot be done with the input, for the message: simulated, recorded.</param>
        /// <exception cref="ToolException">There is no backend, or it cannot play input in this project.</exception>
        public static IInputBackend Require(string what = "simulated")
        {
            var why = Current == null ? "This project has no Input System." : Current.WhyUnavailable;
            return why == null
                ? Current!
                : throw new ToolException(ToolErrorCodes.InputBackendUnsupported, $"Input cannot be {what}. " + why, Advice);
        }
    }
}
