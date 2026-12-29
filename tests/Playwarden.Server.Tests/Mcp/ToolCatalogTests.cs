using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;
using Playwarden.Server.Mcp;

namespace Playwarden.Server.Tests.Mcp;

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

    [Fact]
    public void Only_the_tools_of_the_chosen_groups_are_shown()
    {
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        var catalog = Catalog(tools);
        catalog.Update(new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" }, [In("Scene", "move"), In("Scene", "look"), In("Terrain", "dig"), In("", "own")]);
        Assert.Equal(4, tools.Count);

        catalog.ShowGroups(["scene", "Custom"]);

        Assert.Equal(["look", "move", "own"], tools.Select(t => t.ProtocolTool.Name).Order());
        Assert.Equal(
            [new ToolCatalog.ToolGroup("Custom", 1, true), new ToolCatalog.ToolGroup("Scene", 2, true), new ToolCatalog.ToolGroup("Terrain", 1, false)],
            catalog.Groups);

        catalog.ShowGroups(null);

        Assert.Equal(4, tools.Count);
        Assert.All(catalog.Groups, g => Assert.True(g.Shown));
    }

    [Fact]
    public void Chosen_groups_hold_for_the_lists_that_come_later_and_for_the_saved_one()
    {
        var instance = new InstanceInfo { InstanceId = "a", ProjectPath = _directory.Path.Replace('\\', '/') };
        Catalog([]).Update(instance, [In("Scene", "move"), In("Terrain", "dig")]);
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        var catalog = Catalog(tools);
        catalog.ShowGroups(["Terrain"]);

        catalog.LoadSaved(_directory.Path);
        Assert.Equal("dig", Assert.Single(tools).ProtocolTool.Name);

        catalog.Update(instance, [In("Scene", "move"), In("Terrain", "dig"), In("Terrain", "fill")]);
        Assert.Equal(["dig", "fill"], tools.Select(t => t.ProtocolTool.Name).Order());
    }

    [Fact]
    public void Hidden_tools_stay_in_the_saved_list()
    {
        var instance = new InstanceInfo { InstanceId = "a", ProjectPath = _directory.Path.Replace('\\', '/') };
        var narrow = Catalog([]);
        narrow.ShowGroups(["Terrain"]);
        narrow.Update(instance, [In("Scene", "move"), In("Terrain", "dig")]);

        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        Catalog(tools).LoadSaved(_directory.Path);

        Assert.Equal(2, tools.Count);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" , ", null)]
    [InlineData("Scene, ALL", null)]
    [InlineData("Scene, Asset,", "Scene|Asset")]
    public void Option_of_the_server_names_groups_divided_by_commas(string? option, string? expected)
    {
        var groups = GroupTools.Parse(option);

        Assert.Equal(expected, groups == null ? null : string.Join('|', groups));
    }

    [Theory]
    [InlineData(null, "Play", "Play")]
    [InlineData("--tool-groups Scene,Asset", "Play", "Scene|Asset")]
    [InlineData("--tool-groups=Scene", null, "Scene")]
    [InlineData("--tool-groups all", "Play", null)]
    [InlineData("--tool-groups", "Play", "Play")]
    [InlineData(null, null, null)]
    public void Argument_of_the_server_wins_over_the_variable(string? arguments, string? variable, string? expected)
    {
        var groups = GroupTools.AtStart(arguments?.Split(' ') ?? [], variable);

        Assert.Equal(expected, groups == null ? null : string.Join('|', groups));
    }

    [Fact]
    public void Group_that_the_editor_does_not_have_is_told_once_and_only_when_the_groups_are_known()
    {
        var logger = new RecordingLogger<ToolCatalog>();
        var catalog = Catalog([], logger: logger);
        var instance = new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" };
        catalog.ShowGroups(["scene", "Terain"]);
        Assert.Empty(catalog.UnknownGroups);

        catalog.Update(instance, [In("Scene", "move"), In("Terrain", "dig")]);
        catalog.Update(instance, [In("Scene", "move"), In("Terrain", "dig"), In("Terrain", "fill")]);

        Assert.Equal(["Terain"], catalog.UnknownGroups);
        Assert.Contains("Terain. Its groups are: Scene, Terrain", Assert.Single(logger.Problems));

        catalog.ShowGroups(["Terrain"]);
        Assert.Empty(catalog.UnknownGroups);
    }

    [Fact]
    public void Tool_that_cannot_be_shown_is_not_counted_and_told_once()
    {
        var logger = new RecordingLogger<ToolCatalog>();
        var broken = In("Scene", "broken");
        broken.InputSchema = new JObject { ["type"] = "string" };
        var catalog = Catalog([], logger: logger);

        catalog.Update(new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" }, [In("Scene", "move"), broken]);
        catalog.ShowGroups(["Scene"]);
        catalog.ShowGroups(null);

        Assert.Contains("broken", Assert.Single(logger.Problems));
        Assert.Equal([new ToolCatalog.ToolGroup("Scene", 1, true)], catalog.Groups);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tool_that_was_refused_and_then_fixed_is_counted_and_shown(bool hidden)
    {
        var instance = new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" };
        var broken = In("Terrain", "dig");
        broken.InputSchema = new JObject { ["type"] = "string" };
        var tools = new McpServerPrimitiveCollection<McpServerTool>();
        var catalog = Catalog(tools);
        catalog.Update(instance, [In("Scene", "move"), broken]);
        if (hidden)
        {
            catalog.ShowGroups(["Scene"]);
        }

        catalog.Update(instance, [In("Scene", "move"), In("Terrain", "dig")]);

        Assert.Contains(catalog.Groups, g => g is { Name: "Terrain", Tools: 1 });
        catalog.ShowGroups(["Terrain"]);
        Assert.Equal("dig", Assert.Single(tools).ProtocolTool.Name);
    }

    private static ToolDescriptor In(string category, string name)
    {
        var tool = FakeEditor.Tool(name);
        tool.Category = category;
        return tool;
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
