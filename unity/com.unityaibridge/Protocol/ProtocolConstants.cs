#nullable enable

namespace UnityAiBridge.Protocol
{
    public static class ProtocolConstants
    {
        public const int Version = 1;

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
