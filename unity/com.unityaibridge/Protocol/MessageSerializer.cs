#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace UnityAiBridge.Protocol
{
    /// <summary>Turns messages into UTF-8 JSON and back.</summary>
    internal static class MessageSerializer
    {
        // Default is 64, which a deep scene hierarchy can exceed.
        private const int MaxDepth = 256;

        internal static readonly Encoding WriteEncoding = new UTF8Encoding(false);
        private static readonly Encoding ReadEncoding = new UTF8Encoding(false, true);

        private static readonly Dictionary<string, Type> TypesByKind = new Dictionary<string, Type>
        {
            [MessageKinds.Hello] = typeof(HelloMessage),
            [MessageKinds.Welcome] = typeof(WelcomeMessage),
            [MessageKinds.ListTools] = typeof(ListToolsMessage),
            [MessageKinds.ToolList] = typeof(ToolListMessage),
            [MessageKinds.Call] = typeof(CallMessage),
            [MessageKinds.Progress] = typeof(ProgressMessage),
            [MessageKinds.Result] = typeof(ResultMessage),
            [MessageKinds.Cancel] = typeof(CancelMessage),
            [MessageKinds.Query] = typeof(QueryMessage),
            [MessageKinds.QueryResult] = typeof(QueryResultMessage),
            [MessageKinds.Event] = typeof(EventMessage),
            [MessageKinds.Ping] = typeof(PingMessage),
            [MessageKinds.Pong] = typeof(PongMessage)
        };

        internal static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver
            {
                // Names of dictionary keys are data and stay as they are.
                NamingStrategy = new CamelCaseNamingStrategy(false, true)
            },
            Converters = { new StringEnumConverter() },
            NullValueHandling = NullValueHandling.Ignore,
            // Strings that look like dates and "$type" keys are tool data, not instructions for the parser.
            DateParseHandling = DateParseHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            MaxDepth = MaxDepth
        };

        public static void Write(Stream stream, BridgeMessage message)
        {
            Write(stream, message, Settings);
        }

        /// <summary>Writes any value in one line. The stream stays open.</summary>
        internal static void Write(Stream stream, object value, JsonSerializerSettings settings)
        {
            // Create, not CreateDefault: a Unity project may change JsonConvert.DefaultSettings.
            var serializer = JsonSerializer.Create(settings);
            using (var text = new StreamWriter(stream, WriteEncoding, 4096, true))
            using (var json = new JsonTextWriter(text))
            {
                serializer.Serialize(json, value);
            }
        }

        /// <summary>Reads UTF-8 with the same limits as a message. Bytes that are not UTF-8 give a DecoderFallbackException.</summary>
        internal static JsonTextReader CreateReader(byte[] buffer, int offset, int count)
        {
            var text = new StreamReader(new MemoryStream(buffer, offset, count, false), ReadEncoding, false);
            return new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = MaxDepth };
        }

        public static BridgeMessage Read(byte[] buffer, int offset, int count)
        {
            var body = Parse(buffer, offset, count);

            var kindToken = body["kind"];
            var kind = kindToken != null && kindToken.Type == JTokenType.String ? (string?)kindToken : null;
            if (kind == null || !TypesByKind.TryGetValue(kind, out var type))
            {
                throw new ProtocolException(ProtocolError.InvalidMessage, $"Unknown message kind '{kind ?? "<none>"}'.");
            }

            try
            {
                return (BridgeMessage)body.ToObject(type, JsonSerializer.Create(Settings))!;
            }
            catch (Exception e) when (e is JsonException || e is FormatException || e is OverflowException
                                      || e is ArgumentException || e is InvalidCastException)
            {
                throw new ProtocolException(ProtocolError.InvalidMessage, $"Malformed '{kind}' message: {e.Message}", e);
            }
        }

        private static JObject Parse(byte[] buffer, int offset, int count)
        {
            try
            {
                using (var json = CreateReader(buffer, offset, count))
                {
                    var body = JObject.Load(json);
                    if (json.Read())
                    {
                        throw new JsonReaderException("Unexpected content after the message.");
                    }

                    return body;
                }
            }
            catch (Exception e) when (e is JsonException || e is DecoderFallbackException)
            {
                throw new ProtocolException(ProtocolError.InvalidJson, $"Frame of {count} bytes is not valid JSON: {e.Message}", e);
            }
        }
    }
}
