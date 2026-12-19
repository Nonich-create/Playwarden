#nullable enable

using System.Collections.Generic;

namespace UnityAiBridge.Editor.History
{
    /// <summary>What happened to an object, an asset or a file.</summary>
    internal static class ChangeKinds
    {
        public const string Created = "created";
        public const string Changed = "changed";
        public const string Deleted = "deleted";
    }

    /// <summary>One object of a scene or a prefab, or one asset, that a command has created, changed or deleted.</summary>
    internal sealed class ChangedObject
    {
        /// <summary>A scene path such as <c>/Root/Child[1]</c>, a place inside of a prefab file, or an asset path.</summary>
        public string Target { get; set; } = "";

        /// <summary>One of <see cref="ChangeKinds"/>.</summary>
        public string Change { get; set; } = ChangeKinds.Changed;

        /// <summary>What changed, as far as it is known: <c>Transform.m_LocalPosition.x: 0 -> 1</c>. Null when nothing is known.</summary>
        public List<string>? Details { get; set; }

        /// <summary>How many objects this stands for, when it is more than one; null for one.</summary>
        public int? Count { get; set; }
    }

    /// <summary>One file or folder that a command has created, changed or deleted.</summary>
    internal sealed class ChangedFile
    {
        /// <summary>Relative to the project. A folder ends with a slash.</summary>
        public string Path { get; set; } = "";

        /// <summary>One of <see cref="ChangeKinds"/>.</summary>
        public string Change { get; set; } = ChangeKinds.Changed;
    }

    /// <summary>What a command has changed, ready for the journal.</summary>
    internal sealed class ChangeSet
    {
        public string Summary { get; set; } = "";

        public List<ChangedObject> Objects { get; set; } = new List<ChangedObject>();

        public List<ChangedFile> Files { get; set; } = new List<ChangedFile>();

        /// <summary>How many entries did not fit into <see cref="Objects"/>.</summary>
        public int ObjectsOmitted { get; set; }

        /// <summary>How many entries did not fit into <see cref="Files"/>.</summary>
        public int FilesOmitted { get; set; }
    }
}
