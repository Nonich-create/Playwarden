#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnityAiBridge.Protocol
{
    // Unity compiles this file as C# 9 without IsExternalInit: no records and no init accessors.

    public abstract class BridgeMessage
    {
        [JsonProperty(Order = -100)]
        public abstract string Kind { get; }
    }

    public sealed class HelloMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Hello;

        [JsonProperty(Required = Required.Always)]
        public int ProtocolVersion { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string Token { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string SessionId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string ClientName { get; set; } = "";
    }

    public sealed class WelcomeMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Welcome;

        [JsonProperty(Required = Required.Always)]
        public string InstanceId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string UnityVersion { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public EditorState State { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string EditorSessionId { get; set; } = "";
    }

    public sealed class ListToolsMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.ListTools;
    }

    public sealed class ToolListMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.ToolList;

        [JsonProperty(Required = Required.Always)]
        public List<ToolDescriptor> Tools { get; set; } = new List<ToolDescriptor>();
    }

    public sealed class ToolDescriptor
    {
        [JsonProperty(Required = Required.Always)]
        public string Name { get; set; } = "";

        public string Description { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public JObject InputSchema { get; set; } = new JObject();

        public string Category { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Access { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Modes { get; set; } = "";

        public bool Destructive { get; set; }

        /// <summary>The tool accepts <see cref="CallMessage.DryRun"/>.</summary>
        public bool SupportsDryRun { get; set; }

        public string Version { get; set; } = "";
    }

    public sealed class CallMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Call;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Tool { get; set; } = "";

        public JObject Args { get; set; } = new JObject();

        /// <summary>Only try the call: everything that it does is reverted before the answer.</summary>
        public bool DryRun { get; set; }

        [JsonProperty(Required = Required.Always)]
        public int TimeoutMs { get; set; }
    }

    public sealed class ProgressMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Progress;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        public float Value { get; set; }

        public string? Message { get; set; }
    }

    public sealed class ResultMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Result;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public bool Ok { get; set; }

        /// <summary>Also next to an error, when the tool can tell more about the failure, such as a batch about its steps.</summary>
        public JToken? Data { get; set; }

        public List<ImageData>? Images { get; set; }

        public ErrorInfo? Error { get; set; }

        /// <summary>The command ran in Play Mode.</summary>
        public bool PlayMode { get; set; }

        /// <summary>The change outlives Play Mode.</summary>
        public bool Persistent { get; set; }

        /// <summary>The command was only tried, and what it did is reverted.</summary>
        public bool DryRun { get; set; }
    }

    public sealed class ImageData
    {
        [JsonProperty(Required = Required.Always)]
        public string MimeType { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Base64 { get; set; } = "";
    }

    public sealed class ErrorInfo
    {
        [JsonProperty(Required = Required.Always)]
        public string Code { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string Message { get; set; } = "";

        public string? Hint { get; set; }
    }

    public sealed class CancelMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Cancel;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";
    }

    public sealed class QueryMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Query;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";
    }

    public sealed class QueryResultMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.QueryResult;

        [JsonProperty(Required = Required.Always)]
        public string RequestId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public CommandStatus Status { get; set; }

        /// <summary>Set only when the command has finished.</summary>
        public ResultMessage? Result { get; set; }
    }

    public sealed class EventMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Event;

        /// <summary>One of <see cref="EventTypes"/>.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Type { get; set; } = "";

        /// <summary>The new state, for <see cref="EventTypes.StateChanged"/>.</summary>
        public EditorState? State { get; set; }
    }

    public sealed class PingMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Ping;
    }

    public sealed class PongMessage : BridgeMessage
    {
        public override string Kind => MessageKinds.Pong;

        [JsonProperty(Required = Required.Always)]
        public EditorState State { get; set; }

        public long MainThreadLagMs { get; set; }
    }
}
