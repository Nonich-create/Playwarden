using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnityAiBridge.Server.Mcp;

/// <summary>The MCP library works with System.Text.Json, the protocol of the editor with Newtonsoft.Json.</summary>
internal static class JsonConversion
{
    // As in the protocol: the defaults of both libraries are too small for a deep hierarchy.
    private const int MaxDepth = 256;

    public static JObject ToArguments(IDictionary<string, JsonElement>? arguments)
    {
        var result = new JObject();
        foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            // Strings that look like dates must stay as they are.
            using var reader = new JsonTextReader(new StringReader(value.GetRawText()))
            {
                DateParseHandling = DateParseHandling.None,
                MaxDepth = MaxDepth
            };
            result[name] = JToken.Load(reader);
        }

        return result;
    }

    public static JsonElement ToElement(JObject value)
    {
        using var document = JsonDocument.Parse(value.ToString(Formatting.None), new JsonDocumentOptions { MaxDepth = MaxDepth });
        return document.RootElement.Clone();
    }
}
