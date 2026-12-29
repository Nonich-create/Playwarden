#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Playwarden.Tools
{
    /// <summary>What a change of packages needs to know about the editor.</summary>
    internal sealed class EditorView
    {
        /// <summary>Scripts are compiled or assets are imported.</summary>
        public bool Busy { get; set; }

        /// <summary>Another one after every reload of the scripts.</summary>
        public string Domain { get; set; } = "";

        /// <summary>The number of the last compilation that the bridge has seen.</summary>
        public int Number { get; set; }

        /// <summary>The scripts do not compile.</summary>
        public bool Failed { get; set; }

        /// <summary>The errors of the last compilation.</summary>
        public List<CompilerIssue> Errors { get; set; } = new List<CompilerIssue>();
    }

    /// <summary>The editor as the tools of packages see it. Tests put their own in place of it and call <see cref="Reset"/> afterwards.</summary>
    internal static class PackageEnvironment
    {
        internal const string BridgeName = "com.nonichcreate.playwarden";

        /// <summary>How long the editor has to stay quiet after the packages are resolved and the scripts have been compiled.</summary>
        internal static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(3);

        /// <summary>
        /// The same for a change after which no compilation was seen: a package may have no scripts, or Unity may start the compilation
        /// a little later.
        /// </summary>
        internal static readonly TimeSpan DefaultQuiet = TimeSpan.FromSeconds(12);

        /// <summary>How long Unity gets to write the files after the editor is quiet.</summary>
        internal static readonly TimeSpan DefaultFilesGrace = TimeSpan.FromSeconds(30);

        public static Func<EditorView> View { get; set; } = ReadEditor;

        /// <summary>The setting Active Input Handling: 0 the old Input Manager, 1 the Input System, 2 both; null when it is not known.</summary>
        public static Func<int?> ActiveInputHandler { get; set; } = ReadInputHandler;

        public static Func<(string Name, IReadOnlyList<string> Needs)> Bridge { get; set; } = FindBridge;

        public static TimeSpan Settle { get; set; } = DefaultSettle;

        public static TimeSpan Quiet { get; set; } = DefaultQuiet;

        public static TimeSpan FilesGrace { get; set; } = DefaultFilesGrace;

        public static void Reset()
        {
            View = ReadEditor;
            ActiveInputHandler = ReadInputHandler;
            Bridge = FindBridge;
            Settle = DefaultSettle;
            Quiet = DefaultQuiet;
            FilesGrace = DefaultFilesGrace;
            PackageFiles.RootOverride = null;
            PackageClients.Current = new UnityPackageClient();
            ProjectActivity.Override = null;
            PackageChanges.Clear();
            ProjectChange.Clear();
        }

        private static EditorView ReadEditor()
        {
            var last = CompilationLog.Last;
            return new EditorView
            {
                Busy = ScriptTools.IsBusy(),
                Domain = CompilationLog.DomainId,
                Number = last?.Number ?? 0,
                Failed = EditorUtility.scriptCompilationFailed,
                Errors = last?.Issues.Where(i => i.IsError).ToList() ?? new List<CompilerIssue>()
            };
        }

        private static int? ReadInputHandler()
        {
            using (var player = new SerializedObject(SettingsSections.Live(SettingsSections.Find("Player"))))
            {
                var property = player.FindProperty("activeInputHandler");
                return property?.intValue;
            }
        }

        private static (string Name, IReadOnlyList<string> Needs) FindBridge()
        {
            var info = PackageInfo.FindForAssembly(typeof(PackageEnvironment).Assembly);
            return info == null
                ? (BridgeName, Array.Empty<string>())
                : (info.name, info.dependencies.Select(d => d.name).ToList());
        }
    }
}
