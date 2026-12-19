#nullable enable

using System;
using System.IO;
using Newtonsoft.Json;

namespace UnityAiBridge.Protocol
{
    /// <summary>
    /// What an open editor writes to its file so that servers can find and enter it.
    /// </summary>
    public sealed class InstanceInfo
    {
        /// <summary>The directory with one file per project, <c>&lt;instanceId&gt;.json</c>.</summary>
        public static string Directory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityAiBridge", "instances");

        [JsonProperty(Required = Required.Always)]
        public string InstanceId { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string ProjectPath { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public string UnityVersion { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public int Pid { get; set; }

        /// <summary>0 while the editor reloads: it will listen on another port afterwards.</summary>
        [JsonProperty(Required = Required.Always)]
        public int Port { get; set; }

        /// <summary>New for every port; empty while the editor reloads.</summary>
        [JsonProperty(Required = Required.Always)]
        public string Token { get; set; } = "";

        /// <summary>
        /// <see cref="EditorState.Ready"/> when the port is open, <see cref="EditorState.Reloading"/> when it is not,
        /// <see cref="EditorState.Stopped"/> when the port is open and the user has stopped the agents.
        /// Later states are not written here, the editor sends them to connected clients.
        /// </summary>
        [JsonProperty(Required = Required.Always)]
        public EditorState State { get; set; }

        public string ToJson()
        {
            using (var text = new StringWriter())
            {
                JsonSerializer.Create(MessageSerializer.Settings).Serialize(text, this);
                return text.ToString();
            }
        }

        /// <exception cref="JsonException">The text is not a description of an instance.</exception>
        public static InstanceInfo FromJson(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)))
            {
                return JsonSerializer.Create(MessageSerializer.Settings).Deserialize<InstanceInfo>(reader)
                       ?? throw new JsonSerializationException("The description of the instance is empty.");
            }
        }
    }
}
