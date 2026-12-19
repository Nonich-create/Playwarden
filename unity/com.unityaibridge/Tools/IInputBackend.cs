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

    /// <summary>The backend in use, if any.</summary>
    internal static class InputBackends
    {
        private const string Advice =
            "Simulated input needs the package com.unity.inputsystem (1.11 or newer) and Project Settings > Player > Active Input Handling "
            + "set to 'Input System Package (New)' or 'Both'; the editor has to be restarted after that. "
            + "A game that reads only the old UnityEngine.Input cannot be driven: Unity does not let its values be replaced. "
            + "There set_runtime_value can change the state of the game instead.";

        public static IInputBackend? Current { get; private set; }

        public static void Register(IInputBackend? backend)
        {
            Current = backend;
        }

        /// <exception cref="ToolException">There is no backend, or it cannot play input in this project.</exception>
        public static IInputBackend Require()
        {
            var why = Current == null ? "This project has no Input System." : Current.WhyUnavailable;
            return why == null
                ? Current!
                : throw new ToolException(ToolErrorCodes.InputBackendUnsupported, "Input cannot be simulated. " + why, Advice);
        }
    }
}
