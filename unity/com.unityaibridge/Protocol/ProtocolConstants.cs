#nullable enable

namespace UnityAiBridge.Protocol
{
    public static class ProtocolConstants
    {
        /// <summary>
        /// 2: the field dryRun of a call and of a result, supportsDryRun of a tool, data next to an error,
        /// the state Stopped and the error AGENT_STOPPED.
        /// Both sides must have the same version: they are released together.
        /// </summary>
        public const int Version = 2;

        /// <summary>Largest allowed JSON body of one frame, in bytes.</summary>
        public const int MaxFrameBytes = 32 * 1024 * 1024;
    }

    /// <summary>Values of the <c>kind</c> field that tells messages apart.</summary>
    public static class MessageKinds
    {
        public const string Hello = "hello";
        public const string Welcome = "welcome";
        public const string ListTools = "listTools";
        public const string ToolList = "toolList";
        public const string Call = "call";
        public const string Progress = "progress";
        public const string Result = "result";
        public const string Cancel = "cancel";
        public const string Query = "query";
        public const string QueryResult = "queryResult";
        public const string Event = "event";
        public const string Ping = "ping";
        public const string Pong = "pong";
    }

    public static class EventTypes
    {
        public const string StateChanged = "stateChanged";
        public const string ToolsChanged = "toolsChanged";
    }

    public static class ErrorCodes
    {
        public const string InvalidArguments = "INVALID_ARGUMENTS";
        public const string ObjectNotFound = "OBJECT_NOT_FOUND";
        public const string AmbiguousObject = "AMBIGUOUS_OBJECT";
        public const string AccessDenied = "ACCESS_DENIED";
        public const string WrongEditorState = "WRONG_EDITOR_STATE";
        public const string EditorNotConnected = "EDITOR_NOT_CONNECTED";
        public const string Timeout = "TIMEOUT";
        public const string Cancelled = "CANCELLED";
        public const string OutcomeUnknown = "OUTCOME_UNKNOWN";
        public const string ToolFailed = "TOOL_FAILED";
        public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
        public const string InputBackendUnsupported = "INPUT_BACKEND_UNSUPPORTED";
        public const string UiBlocked = "UI_BLOCKED";
        public const string SceneDirty = "SCENE_DIRTY";
        public const string AssetInUse = "ASSET_IN_USE";
        public const string AssetExists = "ASSET_EXISTS";
        public const string PrefabImmutable = "PREFAB_IMMUTABLE";
        public const string ClipReadOnly = "CLIP_READ_ONLY";
        public const string TmpResourcesMissing = "TMP_RESOURCES_MISSING";
        public const string UxmlInvalid = "UXML_INVALID";

        // Only the server gives it.
        public const string CompilationFailed = "COMPILATION_FAILED";

        /// <summary>The user has pressed Emergency Stop in the editor: no command is run until the user presses Start.</summary>
        public const string AgentStopped = "AGENT_STOPPED";

        /// <summary>A terrain tool was asked for more plants than one call may try.</summary>
        public const string TerrainLimitExceeded = "TERRAIN_LIMIT_EXCEEDED";

        // Project operations.
        public const string TestsAlreadyRunning = "TESTS_ALREADY_RUNNING";
        public const string PackageResolveFailed = "PACKAGE_RESOLVE_FAILED";

        // Builds.
        public const string BuildTargetNotInstalled = "BUILD_TARGET_NOT_INSTALLED";
        public const string BuildTargetNotActive = "BUILD_TARGET_NOT_ACTIVE";

        // Starting the editor. Only the server gives them.
        public const string UnityVersionNotInstalled = "UNITY_VERSION_NOT_INSTALLED";
        public const string BridgeNotInstalled = "BRIDGE_NOT_INSTALLED";

        // Rendering, physics and navigation.
        public const string ShaderPropertyMissing = "SHADER_PROPERTY_MISSING";
        public const string WrongPipelineShader = "WRONG_PIPELINE_SHADER";
    }

    public enum EditorState
    {
        Ready,
        Compiling,
        Reloading,
        Executing,
        PlayMode,
        Building,
        ShuttingDown,

        /// <summary>The user has stopped the agents. The port stays open to answer every call with AGENT_STOPPED.</summary>
        Stopped,

        // Known only to the server: the editor never sends these two.
        Disconnected,
        Connecting
    }

    public enum CommandStatus
    {
        Queued,
        Running,
        Waiting,
        Succeeded,
        Failed,
        Cancelled,
        Interrupted,
        NotReceived
    }
}
