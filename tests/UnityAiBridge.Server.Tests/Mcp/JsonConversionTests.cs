using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Server.Mcp;

namespace UnityAiBridge.Server.Tests.Mcp;

public class JsonConversionTests
{
    // The defaults of both libraries end at 64 levels.
    [Fact]
    public void Deep_json_passes_in_both_directions()
    {
        var deep = new JObject { ["leaf"] = 1 };
        for (var i = 0; i < 100; i++)
        {
            deep = new JObject { ["child"] = deep };
        }

        var element = JsonConversion.ToElement(deep);
        var arguments = JsonConversion.ToArguments(new Dictionary<string, JsonElement> { ["value"] = element });

        Assert.Equal(deep.ToString(Formatting.None), arguments["value"]!.ToString(Formatting.None));
    }
}
