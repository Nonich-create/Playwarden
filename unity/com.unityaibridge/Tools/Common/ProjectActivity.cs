#nullable enable

using System;
using System.Collections.Generic;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// What the project is busy with that a change of its packages, or of its platform, must not interrupt. The assemblies of the tools that
    /// are optional, such as the test runner, tell about themselves with <see cref="Register"/>: this one cannot reference them. Main thread only.
    /// </summary>
    internal static class ProjectActivity
    {
        private static readonly List<Func<string?>> Checks = new List<Func<string?>>();

        /// <summary>Replaces all the checks, for tests.</summary>
        internal static Func<string?>? Override { get; set; }

        /// <param name="reason">Gives the text that tells what goes on, such as "tests are running"; null when nothing does.</param>
        public static void Register(Func<string?> reason)
        {
            Checks.Add(reason);
        }

        /// <returns>What goes on, as a part of a sentence; null when the project is free.</returns>
        public static string? Busy()
        {
            if (Override != null)
            {
                return Override();
            }

            foreach (var check in Checks)
            {
                if (check() is { } reason)
                {
                    return reason;
                }
            }

            return BuildPipeline.isBuildingPlayer ? "the game is being built" : null;
        }

        /// <exception cref="ToolException">Something goes on. Nothing was changed.</exception>
        public static void RequireFree(string what)
        {
            if (Busy() is { } reason)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"{what}: {reason}.",
                    "Wait until it ends (get_operation shows a command that waits), then repeat the call.");
            }
        }
    }
}
