using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Mcp;

namespace UnityAiBridge.Server.Tests.Mcp;

public sealed class ToolCatalogTests : IDisposable
{
    private readonly TestDirectory _directory = new();

    public void Dispose()
    {
        _directory.Dispose();
    }

    [Theory]
    [InlineData("Old", "tool_of_old")]
    [InlineData("New", "tool_of_new")]
    [InlineData("Elsewhere", "tool_of_new")]
    public void Saved_tools_are_those_of_the_project_around_the_directory_or_else_the_newest(string directory, string expected)
    {
        Save("old", "Old", 2);
        Save("new", "New", 1);
        // Newer than both and not readable.
        File.WriteAllText(PathOf("broken"), "{\"projectPath\":");

        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        Catalog(tools).LoadSaved(_directory.Sub(directory, "Assets"));

        Assert.Equal(expected, Assert.Single(tools).ProtocolTool.Name);
    }

    [Fact]
    public void Directory_of_the_saved_tools_is_created_at_the_first_use()
    {
        var directory = Path.Combine(_directory.Path, "missing", "manifests");
        Catalog([], directory).LoadSaved(_directory.Path);

        Catalog([], directory).Update(new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" }, [FakeEditor.Tool("t")]);

        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        Catalog(tools, directory).LoadSaved(_directory.Path);
        Assert.Equal("t", Assert.Single(tools).ProtocolTool.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tools_that_cannot_be_saved_are_shown_all_the_same(bool directoryIsFile)
    {
        var directory = Path.Combine(_directory.Path, "manifests");
        if (directoryIsFile)
        {
            File.WriteAllText(directory, "");
        }
        else
        {
            // Takes the place of the file.
            _directory.Sub("manifests", "a.json");
        }

        var logger = new RecordingLogger<ToolCatalog>();
        var tools = new McpServerPrimitiveCollection<McpServerTool>();

        Catalog(tools, directory, logger).Update(new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" }, [FakeEditor.Tool("t")]);

        Assert.Equal("t", Assert.Single(tools).ProtocolTool.Name);
        Assert.Contains("not saved", Assert.Single(logger.Problems));
    }

    private ToolCatalog Catalog(
        McpServerPrimitiveCollection<McpServerTool> tools, string? directory = null, ILogger<ToolCatalog>? logger = null)
    {
        return new ToolCatalog(tools, null!, directory ?? _directory.Sub("manifests"), logger ?? NullLogger<ToolCatalog>.Instance);
    }

    private void Save(string instanceId, string project, int hoursAgo)
    {
        var instance = new InstanceInfo { InstanceId = instanceId, ProjectPath = _directory.Sub(project).Replace('\\', '/') };
        Catalog([]).Update(instance, [FakeEditor.Tool("tool_of_" + instanceId)]);
        File.SetLastWriteTimeUtc(PathOf(instanceId), DateTime.UtcNow.AddHours(-hoursAgo));
    }

    private string PathOf(string instanceId)
    {
        return Path.Combine(_directory.Sub("manifests"), instanceId + ".json");
    }
}
