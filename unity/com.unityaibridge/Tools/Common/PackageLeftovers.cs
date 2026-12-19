#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    /// <summary>A change of packages that the end of the editor has cut off, as list_packages tells about it.</summary>
    public sealed class UnfinishedPackageChange
    {
        public string RequestId { get; set; } = "";

        /// <summary>The folder with manifest.json and packages-lock.json as they were before the change.</summary>
        public string Copies { get; set; } = "";

        /// <summary>The entries of the manifest that differ from the copy.</summary>
        public List<string> Different { get; set; } = new List<string>();

        public string Note { get; set; } = "";
    }

    /// <summary>The copies of changes that nobody has finished: Unity was closed or has crashed in the middle. Main thread only.</summary>
    internal static class PackageLeftovers
    {
        private const string ToldKey = "UnityAiBridge.PackageLeftovers";

        [InitializeOnLoadMethod]
        private static void OnLoad()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess() || SessionState.GetBool(ToldKey, false))
            {
                return;
            }

            SessionState.SetBool(ToldKey, true);
            Tell();
        }

        internal static void Tell()
        {
            foreach (var change in Find())
            {
                AgentSignals.Notice(
                    $"A change of packages was cut off when the editor ended, request {change.RequestId}. Packages/manifest.json differs from before it in: "
                    + $"{string.Join(", ", change.Different)}. When something is wrong, press Undo at this request in Window > Unity AI Bridge, page History, or take the files from {change.Copies}.");
            }
        }

        /// <summary>Changes whose files are as they were before need nothing, so their copies go.</summary>
        public static List<UnfinishedPackageChange> Find()
        {
            var found = new List<UnfinishedPackageChange>();
            try
            {
                if (!Directory.Exists(PackageFiles.AllCopies))
                {
                    return found;
                }

                foreach (var folder in Directory.GetDirectories(PackageFiles.AllCopies).OrderBy(f => f, StringComparer.Ordinal))
                {
                    var id = Path.GetFileName(folder);
                    if (ProjectChange.RequestId is { } current && PackageFiles.CopyFolder(current) == PackageFiles.CopyFolder(id))
                    {
                        continue;
                    }

                    var before = PackageFiles.Dependencies(PackageFiles.SnapshotManifest(id));
                    var now = PackageFiles.Dependencies(PackageFiles.ReadManifest());
                    var different = before.Keys.Union(now.Keys).Where(n => !before.TryGetValue(n, out var a) || !now.TryGetValue(n, out var b) || a != b || HasMoved(id, n, a))
                        .OrderBy(n => n, StringComparer.Ordinal).ToList();
                    if (different.Count == 0)
                    {
                        PackageFiles.Discard(id);
                        continue;
                    }

                    found.Add(new UnfinishedPackageChange
                    {
                        RequestId = id, Copies = folder, Different = different,
                        Note = "The editor ended in the middle of this change_packages, so it was neither finished nor taken back. undo_operation with this requestId brings the "
                               + "files back as they were before it, also after the restart, and keeps a copy of what it replaces; when it tells of later commands, includeLater undoes them too. "
                               + "A change_packages that succeeds accepts the files as they are and deletes these copies."
                    });
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ToolException)
            {
                ToolLog.Trace($"The copies of earlier changes of packages cannot be read: {e.Message}");
            }

            return found;
        }

        // A git URL that was asked for its newest commit: the manifest is the same, and only the lock file tells.
        private static bool HasMoved(string id, string name, string value)
        {
            var before = PackageSpec.KindOf(value) == PackageSpecKind.Git ? PackageFiles.LockKey(PackageFiles.SnapshotLock(id), name) : "";
            return before.Length > 0 && before != PackageFiles.LockKey(PackageFiles.ReadLock(), name);
        }

        /// <summary>The project works with the files as they are now.</summary>
        /// <returns>The requests whose copies are deleted by this.</returns>
        public static List<string> Accept()
        {
            var accepted = Find().Select(c => c.RequestId).ToList();
            accepted.ForEach(PackageFiles.Discard);
            return accepted;
        }
    }
}
