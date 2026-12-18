#nullable enable

using System;

namespace UnityAiBridge.Sdk
{
    /// <summary>Editor modes in which a tool may run.</summary>
    [Flags]
    public enum ToolModes
    {
        Edit = 1,
        Play = 2,
        Any = Edit | Play
    }

    /// <summary>
    /// Makes a static method available to AI agents.
    /// </summary>
    /// <remarks>
    /// The method returns <see cref="ToolResult"/>, a DTO, or a <c>Task</c> of either, and runs on the main thread,
    /// including the code after <c>await</c>.
    /// A parameter is optional when it has a default value or is a <c>Nullable</c>.
    /// Parameters of type <see cref="ToolContext"/>, <see cref="System.Threading.CancellationToken"/>
    /// and those registered in <see cref="ToolServices"/> are supplied by the bridge.
    /// Work for later belongs in <c>EditorApplication.update</c>: without focus the editor may never run
    /// <c>EditorApplication.delayCall</c>.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class BridgeToolAttribute : Attribute
    {
        /// <param name="name">Unique name of letters, digits, '_' and '-', such as <c>generate_forest</c>.</param>
        /// <param name="description">Tells the agent what the tool does and when to use it.</param>
        public BridgeToolAttribute(string name, string description)
        {
            Name = name;
            Description = description;
        }

        public string Name { get; }

        public string Description { get; }

        /// <summary>Group of tools that the user can turn off as a whole.</summary>
        public string Category { get; set; } = "Custom";

        /// <summary>
        /// Level the user must have turned on. The default assumes that the tool changes the scene;
        /// set <see cref="AccessLevel.ReadOnly"/> only when it changes nothing.
        /// </summary>
        public AccessLevel Access { get; set; } = AccessLevel.SceneWrite;

        public ToolModes Modes { get; set; } = ToolModes.Any;

        /// <summary>The tool can destroy data; clients may ask the user before they call it.</summary>
        public bool Destructive { get; set; }

        /// <summary>
        /// False for a tool whose work Unity's Undo does not cover, such as starting a compilation. It gets no Undo group,
        /// neither for the call nor while it waits for its completion, and <c>undo_operation</c> does not count it
        /// among the changes.
        /// </summary>
        public bool UsesUndo { get; set; } = true;

        public string Version { get; set; } = "1.0";
    }
}
