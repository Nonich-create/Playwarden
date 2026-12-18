#nullable enable

using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// JSON of what the bridge keeps between domain reloads: the journal, the file lists, SessionState.
    /// It is the JSON of the protocol: results of tools are stored as they were sent.
    /// </summary>
    internal static class JournalJson
    {
        // Messages have no times of their own, records do.
        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings(MessageSerializer.Settings)
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc
        };

        /// <summary>One line without a line break.</summary>
        public static void Write(Stream stream, object value)
        {
            MessageSerializer.Write(stream, value, Settings);
        }

        public static string ToText(object value)
        {
            using (var stream = new MemoryStream())
            {
                Write(stream, value);
                return MessageSerializer.WriteEncoding.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            }
        }

        /// <exception cref="JsonException">The bytes are not one JSON value of this type.</exception>
        public static T? Read<T>(byte[] buffer, int offset, int count)
            where T : class
        {
            try
            {
                using (var json = MessageSerializer.CreateReader(buffer, offset, count))
                {
                    var value = JsonSerializer.Create(Settings).Deserialize<T>(json);
                    if (json.Read())
                    {
                        throw new JsonReaderException("Unexpected content after the value.");
                    }

                    return value;
                }
            }
            catch (DecoderFallbackException e)
            {
                throw new JsonReaderException("The text is not UTF-8.", e);
            }
        }

        /// <exception cref="JsonException">The text is not one JSON value of this type.</exception>
        public static T? Read<T>(string text)
            where T : class
        {
            var bytes = MessageSerializer.WriteEncoding.GetBytes(text);
            return Read<T>(bytes, 0, bytes.Length);
        }
    }
}
