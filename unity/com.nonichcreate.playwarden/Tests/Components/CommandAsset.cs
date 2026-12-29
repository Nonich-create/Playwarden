using UnityEngine;

namespace Playwarden.Tests.Components
{
    /// <summary>A command of a ScriptableObject: the game may have made it, or it may be an asset of the project.</summary>
    public class CommandAsset : ScriptableObject
    {
        public int coins;

        [AgentCommand("payProbe")]
        public int Pay(int amount)
        {
            coins += amount;
            return coins;
        }
    }
}
