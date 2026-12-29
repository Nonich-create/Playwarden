using System;

namespace Playwarden.TestProject.Game
{
    /// <summary>The smallest attribute that a game can declare: no name and no description.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class AgentCommandAttribute : Attribute
    {
    }

    /// <summary>A command in an assembly of the player, as a real game has it: the other probes lie in an assembly that the bridge knows by name.</summary>
    internal static class GameRules
    {
        [AgentCommand]
        private static int DoubleProbe(int value)
        {
            return value * 2;
        }
    }
}
