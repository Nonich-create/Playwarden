#nullable enable

using System;

namespace UnityAiBridge.Sdk
{
    /// <summary>An expected failure that the agent can understand and act on.</summary>
    public sealed class ToolException : Exception
    {
        /// <param name="code">One of <see cref="ToolErrorCodes"/>.</param>
        /// <param name="message">What went wrong.</param>
        /// <param name="hint">What the agent can do about it.</param>
        public ToolException(string code, string message, string? hint = null)
            : base(message)
        {
            Code = code;
            Hint = hint;
        }

        public string Code { get; }

        public string? Hint { get; }
    }

    /// <summary>The protocol error codes that tools may report.</summary>
    public static class ToolErrorCodes
    {
        public const string InvalidArguments = "INVALID_ARGUMENTS";
        public const string ObjectNotFound = "OBJECT_NOT_FOUND";
        public const string AmbiguousObject = "AMBIGUOUS_OBJECT";
        public const string AccessDenied = "ACCESS_DENIED";
        public const string WrongEditorState = "WRONG_EDITOR_STATE";
        public const string ToolFailed = "TOOL_FAILED";
        public const string InputBackendUnsupported = "INPUT_BACKEND_UNSUPPORTED";
        public const string UiBlocked = "UI_BLOCKED";
        public const string SceneDirty = "SCENE_DIRTY";
        public const string AssetInUse = "ASSET_IN_USE";
        public const string AssetExists = "ASSET_EXISTS";
        public const string PrefabImmutable = "PREFAB_IMMUTABLE";
        public const string ClipReadOnly = "CLIP_READ_ONLY";
        public const string TmpResourcesMissing = "TMP_RESOURCES_MISSING";
        public const string UxmlInvalid = "UXML_INVALID";

        public const string AgentStopped = "AGENT_STOPPED";

        // Terrain tools.
        public const string TerrainLimitExceeded = "TERRAIN_LIMIT_EXCEEDED";

        // Project operations.
        public const string TestsAlreadyRunning = "TESTS_ALREADY_RUNNING";
        public const string PackageResolveFailed = "PACKAGE_RESOLVE_FAILED";

        // Builds.
        public const string BuildTargetNotInstalled = "BUILD_TARGET_NOT_INSTALLED";
        public const string BuildTargetNotActive = "BUILD_TARGET_NOT_ACTIVE";

        // Rendering, physics and navigation.
        public const string ShaderPropertyMissing = "SHADER_PROPERTY_MISSING";
        public const string WrongPipelineShader = "WRONG_PIPELINE_SHADER";
    }
}
