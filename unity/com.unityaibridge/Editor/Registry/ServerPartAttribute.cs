#nullable enable

using System;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>
    /// Marks a method with <see cref="BridgeToolAttribute"/> that does the part of the editor in a tool of the server. Agents are not told
    /// about it: they call the tool of the server. The switch of the user, the journal and the messages have the name of that tool too.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ServerPartAttribute : Attribute
    {
        /// <param name="serverTool">The name of the tool as agents know it.</param>
        /// <param name="needs">The level that the user must have turned on, also for a part that only reads.</param>
        public ServerPartAttribute(string serverTool, AccessLevel needs)
        {
            ServerTool = serverTool;
            Needs = needs;
        }

        public string ServerTool { get; }

        public AccessLevel Needs { get; }
    }

    /// <summary>An argument that the journal leaves out, because it is big and tells the reader nothing.</summary>
    [AttributeUsage(AttributeTargets.Parameter)]
    internal sealed class NotInJournalAttribute : Attribute
    {
    }
}
