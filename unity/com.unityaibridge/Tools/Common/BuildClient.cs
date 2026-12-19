#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Profile;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A platform that build_player and switch_build_target work with.</summary>
    internal sealed class BuildTargetInfo
    {
        public BuildTargetInfo(BuildTarget target, string name, bool isFolder, string extension, params string[] aliases)
        {
            Target = target;
            Name = name;
            IsFolder = isFolder;
            Extension = extension;
            Aliases = aliases;
        }

        public BuildTarget Target { get; }

        /// <summary>The name that an agent uses, and that the folder of the build has.</summary>
        public string Name { get; }

        /// <summary>The output is a folder, such as the one of a WebGL build; otherwise a file or a bundle with the extension.</summary>
        public bool IsFolder { get; }

        /// <summary>With the dot; empty when the file of the platform has none.</summary>
        public string Extension { get; }

        public string[] Aliases { get; }
    }

    internal static class BuildTargets
    {
        public static readonly IReadOnlyList<BuildTargetInfo> All = new[]
        {
            new BuildTargetInfo(BuildTarget.StandaloneWindows64, "StandaloneWindows64", false, ".exe", "windows", "win64", "windows64", "win"),
            new BuildTargetInfo(BuildTarget.StandaloneOSX, "StandaloneOSX", false, ".app", "macos", "mac", "osx"),
            new BuildTargetInfo(BuildTarget.StandaloneLinux64, "StandaloneLinux64", false, "", "linux", "linux64"),
            new BuildTargetInfo(BuildTarget.WebGL, "WebGL", true, ""),
            new BuildTargetInfo(BuildTarget.Android, "Android", false, ".apk"),
            new BuildTargetInfo(BuildTarget.iOS, "iOS", true, "")
        };

        public static string Names => string.Join(", ", All.Select(t => t.Name));

        /// <exception cref="ToolException">The text names no platform that the tools build for.</exception>
        public static BuildTargetInfo Parse(string? text)
        {
            var key = (text ?? "").Trim();
            return All.FirstOrDefault(t => t.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || t.Aliases.Contains(key, StringComparer.OrdinalIgnoreCase))
                   ?? throw new ToolException(
                       ToolErrorCodes.InvalidArguments,
                       $"'{ToolLog.Short(key)}' is not a platform that the build tools know.",
                       $"Platforms: {Names}. get_build_settings shows which of them are installed.");
        }

        /// <exception cref="ToolException">The platform is one that the tools do not build for.</exception>
        public static BuildTargetInfo Of(BuildTarget target)
        {
            return All.FirstOrDefault(t => t.Target == target) ?? throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The active platform {target} is not one that the build tools know.",
                $"Platforms: {Names}.");
        }
    }

    /// <summary>What the editor is asked to build.</summary>
    internal sealed class BuildRequest
    {
        public BuildTarget Target { get; set; }

        /// <summary>Empty when an active build profile gives its own list.</summary>
        public string[] Scenes { get; set; } = Array.Empty<string>();

        /// <summary>The whole path of the file or the folder.</summary>
        public string OutputPath { get; set; } = "";

        public bool Development { get; set; }
    }

    /// <summary>A file of a finished build, for the list of the biggest.</summary>
    public sealed class BuiltFile
    {
        /// <summary>Relative to the folder of the build.</summary>
        public string Path { get; set; } = "";

        public long SizeBytes { get; set; }

        public string? Role { get; set; }
    }

    internal sealed class BuildOutcome
    {
        /// <summary>Succeeded, Failed, Cancelled or Unknown.</summary>
        public string Result { get; set; } = "Failed";

        public List<string> Errors { get; } = new List<string>();

        public int Warnings { get; set; }

        public long SizeBytes { get; set; }

        public List<BuiltFile> Files { get; } = new List<BuiltFile>();
    }

    /// <summary>The build system of Unity. Tests play it: a real build takes minutes and fills the disk.</summary>
    internal interface IBuildClient
    {
        BuildTarget ActiveTarget { get; }

        /// <summary>The module of the platform is installed in this editor.</summary>
        bool IsInstalled(BuildTarget target);

        string ProductName { get; }

        /// <summary>The Build Profile that is active; null when it is the classic one of the platform.</summary>
        (string Name, string Path)? ActiveProfile { get; }

        /// <summary>The active Build Profile when it has a list of scenes of its own, which then counts; otherwise null.</summary>
        BuildProfile? SceneOwner { get; }

        /// <summary>The Development Build flag of the build settings.</summary>
        bool Development { get; set; }

        /// <summary>The scripting defines of the active platform.</summary>
        string Defines { get; set; }

        /// <summary>Asks the editor to change the platform; it imports the assets later. False: it has refused.</summary>
        bool BeginSwitch(BuildTarget target);

        /// <summary>Holds the thread until the build ends. Does not throw for a failed build.</summary>
        BuildOutcome Build(BuildRequest request);
    }

    /// <summary>The build system that the tools use. Tests put their own in place of it and call <see cref="Reset"/> afterwards.</summary>
    internal static class BuildClients
    {
        /// <summary>How long the editor has to be quiet after the switch of the platform.</summary>
        internal static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(3);

        /// <summary>The same for a switch after which no import was seen: Unity may begin it a little later.</summary>
        internal static readonly TimeSpan DefaultQuiet = TimeSpan.FromSeconds(12);

        /// <summary>How long Unity gets to begin the switch before it is judged refused.</summary>
        internal static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(30);

        public static IBuildClient Current { get; set; } = new UnityBuildClient();

        public static TimeSpan Settle { get; set; } = DefaultSettle;

        public static TimeSpan Quiet { get; set; } = DefaultQuiet;

        public static TimeSpan Grace { get; set; } = DefaultGrace;

        public static void Reset()
        {
            Current = new UnityBuildClient();
            Settle = DefaultSettle;
            Quiet = DefaultQuiet;
            Grace = DefaultGrace;
            BuildPaths.RootOverride = null;
            ProjectActivity.Override = null;
            ProjectChange.Clear();
        }
    }

    internal sealed class UnityBuildClient : IBuildClient
    {
        private const int MaxErrors = 30;
        private const int MaxFiles = 10;

        public BuildTarget ActiveTarget => EditorUserBuildSettings.activeBuildTarget;

        public string ProductName => PlayerSettings.productName;

        public (string Name, string Path)? ActiveProfile
        {
            get
            {
                var profile = BuildProfile.GetActiveBuildProfile();
                return profile == null ? ((string, string)?)null : (profile.name, AssetDatabase.GetAssetPath(profile));
            }
        }

        public BuildProfile? SceneOwner => BuildProfile.GetActiveBuildProfile() is { } profile && profile != null && profile.overrideGlobalScenes ? profile : null;

        public bool Development
        {
            get => EditorUserBuildSettings.development;
            set => EditorUserBuildSettings.development = value;
        }

        public string Defines
        {
            get => PlayerSettings.GetScriptingDefineSymbols(Named());
            set => PlayerSettings.SetScriptingDefineSymbols(Named(), value);
        }

        public bool IsInstalled(BuildTarget target)
        {
            return BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target);
        }

        public bool BeginSwitch(BuildTarget target)
        {
            return EditorUserBuildSettings.SwitchActiveBuildTargetAsync(BuildPipeline.GetBuildTargetGroup(target), target);
        }

        public BuildOutcome Build(BuildRequest request)
        {
            BuildReport report;
            try
            {
                var options = request.Development ? BuildOptions.Development : BuildOptions.None;
                var profile = BuildProfile.GetActiveBuildProfile();
                report = profile != null
                    ? BuildPipeline.BuildPlayer(new BuildPlayerWithProfileOptions { buildProfile = profile, locationPathName = request.OutputPath, options = options })
                    : BuildPipeline.BuildPlayer(new BuildPlayerOptions
                    {
                        scenes = request.Scenes,
                        locationPathName = request.OutputPath,
                        target = request.Target,
                        targetGroup = BuildPipeline.GetBuildTargetGroup(request.Target),
                        options = options
                    });
            }
            catch (Exception e)
            {
                var failed = new BuildOutcome();
                failed.Errors.Add(e.Message);
                return failed;
            }

            return Describe(report, request.OutputPath);
        }

        private static BuildOutcome Describe(BuildReport? report, string output)
        {
            var outcome = new BuildOutcome();
            if (report == null)
            {
                outcome.Errors.Add("Unity gave no report of the build.");
                return outcome;
            }

            var summary = report.summary;
            outcome.Result = summary.result.ToString();
            outcome.Warnings = summary.totalWarnings;
            outcome.SizeBytes = (long)summary.totalSize;
            foreach (var step in report.steps)
            {
                foreach (var message in step.messages)
                {
                    if (message.type == LogType.Error || message.type == LogType.Exception || message.type == LogType.Assert)
                    {
                        outcome.Errors.Add(message.content);
                    }
                }
            }

            if (outcome.Errors.Count > MaxErrors)
            {
                outcome.Errors.RemoveRange(MaxErrors, outcome.Errors.Count - MaxErrors);
            }

            if (outcome.Result != "Succeeded" && outcome.Errors.Count == 0)
            {
                outcome.Errors.Add($"Unity ended the build with the result {outcome.Result} and gave no message; the reason may be in the console: get_console_logs.");
            }

            var folder = System.IO.Directory.Exists(output) ? output : System.IO.Path.GetDirectoryName(output) ?? output;
            foreach (var file in report.GetFiles().OrderByDescending(f => f.size).Take(MaxFiles))
            {
                outcome.Files.Add(new BuiltFile { Path = BuildPaths.Within(folder, file.path), SizeBytes = (long)file.size, Role = file.role });
            }

            return outcome;
        }

        private NamedBuildTarget Named()
        {
            return NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(ActiveTarget));
        }
    }
}
