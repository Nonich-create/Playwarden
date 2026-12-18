#nullable enable

using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityAiBridge.Tools
{
    public sealed class BuildSceneInfo
    {
        public string Path { get; set; } = "";

        public bool Enabled { get; set; }
    }

    public sealed class PackageEntry
    {
        public string Name { get; set; } = "";

        public string Version { get; set; } = "";

        public string Source { get; set; } = "";
    }

    public sealed class ProjectInfo
    {
        public string Name { get; set; } = "";

        public string ProductName { get; set; } = "";

        public string CompanyName { get; set; } = "";

        public string ProjectPath { get; set; } = "";

        public string UnityVersion { get; set; } = "";

        public string BuildTarget { get; set; } = "";

        public string RenderPipeline { get; set; } = "";

        public string ColorSpace { get; set; } = "";

        public bool IsPlaying { get; set; }

        public bool IsPaused { get; set; }

        public bool IsCompiling { get; set; }

        public List<SceneSummary> OpenScenes { get; set; } = new List<SceneSummary>();

        public List<BuildSceneInfo> BuildScenes { get; set; } = new List<BuildSceneInfo>();

        /// <summary>Only when asked for.</summary>
        public List<PackageEntry>? Packages { get; set; }
    }

    /// <summary>What the project is.</summary>
    public static class ProjectTools
    {
        [BridgeTool(
            "get_project_info",
            "Describes the open Unity project: versions, platform, render pipeline, open scenes, scenes of the build, editor state. "
            + "Call it first to learn what you work with.",
            Category = "Scene", Access = AccessLevel.ReadOnly)]
        public static ProjectInfo GetProjectInfo(
            [ToolParam("True: also list the installed packages.")] bool includePackages = false)
        {
            var projectPath = System.IO.Path.GetDirectoryName(Application.dataPath)!;
            return new ProjectInfo
            {
                Name = System.IO.Path.GetFileName(projectPath),
                ProductName = PlayerSettings.productName,
                CompanyName = PlayerSettings.companyName,
                ProjectPath = projectPath.Replace('\\', '/'),
                UnityVersion = Application.unityVersion,
                BuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(),
                RenderPipeline = GraphicsSettings.currentRenderPipeline != null ? GraphicsSettings.currentRenderPipeline.name : "Built-in",
                ColorSpace = PlayerSettings.colorSpace.ToString(),
                IsPlaying = EditorApplication.isPlaying,
                IsPaused = EditorApplication.isPaused,
                IsCompiling = EditorApplication.isCompiling,
                OpenScenes = SceneAccess.Describe(),
                BuildScenes = EditorBuildSettings.scenes.Select(s => new BuildSceneInfo { Path = s.path, Enabled = s.enabled }).ToList(),
                Packages = includePackages
                    ? UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                        .OrderBy(p => p.name)
                        .Select(p => new PackageEntry { Name = p.name, Version = p.version, Source = p.source.ToString() })
                        .ToList()
                    : null
            };
        }
    }
}
