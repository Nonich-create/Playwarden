#nullable enable

using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace UnityAiBridge.Editor.History
{
    /// <summary>One file of a checkpoint. Its content is in the blob with the name of the hash.</summary>
    internal sealed class CheckpointFile
    {
        /// <summary>Relative to the project, with forward slashes.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Path { get; set; } = "";

        /// <summary>SHA-256 of the content.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Hash { get; set; } = "";

        public long Size { get; set; }

        /// <summary>When the file was written last, UTC ticks. With the same size and time the next checkpoint does not read the file again.</summary>
        public long Time { get; set; }
    }

    /// <summary>A scene that was open.</summary>
    internal sealed class CheckpointScene
    {
        [JsonProperty(Required = Required.Always)]
        public string Path { get; set; } = "";

        public bool Loaded { get; set; }

        public bool Active { get; set; }
    }

    /// <summary>What is known about a checkpoint without reading its list of files.</summary>
    internal class CheckpointInfo
    {
        [JsonProperty(Required = Required.Always)]
        public string Id { get; set; } = "";

        /// <summary>Grows with every checkpoint of the project: the clock of the machine may be set back.</summary>
        public long Number { get; set; }

        public string Name { get; set; } = "";

        /// <summary>UTC, when the copying began.</summary>
        public DateTime Created { get; set; }

        /// <summary>Made by the bridge itself before it restored another one.</summary>
        public bool Automatic { get; set; }

        public string UnityVersion { get; set; } = "";

        /// <summary>The command that has made it, and its place in the command journal.</summary>
        public string? RequestId { get; set; }

        public long? Sequence { get; set; }

        /// <summary>The run of the editor in which it was made. The oldest one of the present run is kept.</summary>
        public string? Session { get; set; }

        public int FileCount { get; set; }

        /// <summary>Of all files together; equal ones are stored once, so the store may be smaller.</summary>
        public long Bytes { get; set; }

        /// <summary>The scenes that were open.</summary>
        public List<CheckpointScene> Scenes { get; set; } = new List<CheckpointScene>();

        /// <summary>Symbolic links and junctions: what they lead to is not copied, and nothing is known about it.</summary>
        public List<string> Links { get; set; } = new List<string>();

        /// <summary>Folders that were left out on purpose: the bridge itself.</summary>
        public List<string> Excluded { get; set; } = new List<string>();
    }

    /// <summary>The state of Assets, Packages and ProjectSettings at one moment.</summary>
    internal sealed class Checkpoint : CheckpointInfo
    {
        // After everything else: a list of checkpoints is read without them.

        /// <summary>All folders, because empty ones count too; a folder before what is in it.</summary>
        [JsonProperty(Order = 1)]
        public List<string> Folders { get; set; } = new List<string>();

        [JsonProperty(Order = 2)]
        public List<CheckpointFile> Files { get; set; } = new List<CheckpointFile>();
    }

    /// <summary>What has to happen to the files of the project to get from one checkpoint to another.</summary>
    internal sealed class RestorePlan
    {
        /// <summary>Files that have to come back or to get their old content.</summary>
        public List<CheckpointFile> Write { get; } = new List<CheckpointFile>();

        /// <summary>Files that have appeared since.</summary>
        public List<CheckpointFile> Delete { get; } = new List<CheckpointFile>();

        /// <summary>A folder before what is in it.</summary>
        public List<string> CreateFolders { get; } = new List<string>();

        /// <summary>A folder after what is in it.</summary>
        public List<string> DeleteFolders { get; } = new List<string>();

        /// <summary>What the files of the project are now, by path.</summary>
        public Dictionary<string, CheckpointFile> Present { get; } = new Dictionary<string, CheckpointFile>(StringComparer.Ordinal);

        public bool IsEmpty => Write.Count + Delete.Count + CreateFolders.Count + DeleteFolders.Count == 0;
    }

    /// <summary>How far a restore has come.</summary>
    internal enum RestorePhase
    {
        /// <summary>Files are being replaced: when the editor stops now, the project is a mixture of two states.</summary>
        Changing,

        /// <summary>All files are in their places. Unity imports and compiles them, then the scenes are opened.</summary>
        Importing
    }

    /// <summary>A restore that is not finished. It is in restore.json, so that it is known also after a crash of the editor.</summary>
    internal sealed class RestoreState
    {
        /// <summary>The checkpoint that is being restored.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Checkpoint { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>
        /// The checkpoint with the last whole state of the project before it. When a restore follows one that was not finished, it is still
        /// that of the first.
        /// </summary>
        [JsonProperty(Required = Required.Always)]
        public string Automatic { get; set; } = "";

        /// <summary>
        /// The checkpoint with the half-restored files of the restore before this one, and with what was done to them since; null when there was none.
        /// </summary>
        public string? HalfRestored { get; set; }

        public string RequestId { get; set; } = "";

        public DateTime Started { get; set; }

        public RestorePhase Phase { get; set; }
    }

    /// <summary>Some files could not be replaced, and those that were replaced before are not all back either.</summary>
    internal sealed class HalfRestoredException : Exception
    {
        public HalfRestoredException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }
}
