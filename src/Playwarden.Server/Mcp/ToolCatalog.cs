using System.Text;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Playwarden.Protocol;
using Playwarden.Server.Connection;

namespace Playwarden.Server.Mcp;

/// <summary>
/// Keeps the list of MCP tools equal to the tools of the editor, and remembers them for the time
/// when no editor is open.
/// </summary>
internal sealed class ToolCatalog
{
    private readonly McpServerPrimitiveCollection<McpServerTool> _tools;
    private readonly EditorConnection _connection;
    private readonly string _directory;
    private readonly ILogger _logger;

    private readonly Lock _gate = new();

    // What the collection holds from the editor: the tool and the description it was made from.
    private readonly Dictionary<string, (string Description, McpServerTool Tool)> _current = [];

    // Tools of the editor that cannot be shown, with the description that was refused: the error is told once.
    private readonly Dictionary<string, string> _leftOut = [];

    // Everything that the editor has, shown or not.
    private IReadOnlyList<ToolDescriptor> _all = [];

    // The groups that are shown; null for all of them.
    private HashSet<string>? _groups;

    // Those of them that the editor does not have.
    private IReadOnlyList<string> _unknownGroups = [];

    /// <param name="tools">The collection that the MCP server shows. It already has the tools of the server itself.</param>
    /// <param name="connection">Where the tools are executed.</param>
    /// <param name="directory">Where the lists of tools are kept, one file per project.</param>
    public ToolCatalog(
        McpServerPrimitiveCollection<McpServerTool> tools,
        EditorConnection connection,
        string directory,
        ILogger<ToolCatalog> logger)
    {
        _tools = tools;
        _connection = connection;
        _directory = directory;
        _logger = logger;
    }

    /// <summary>
    /// Shows the tools from the last time: of the project around the directory, or else of the project used last.
    /// </summary>
    public void LoadSaved(string workingDirectory)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var saved = new DirectoryInfo(_directory).GetFiles("*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => Read(f.FullName))
            .OfType<Manifest>()
            .ToList();
        var manifest = saved.FirstOrDefault(m => ProjectPaths.Contains(m.ProjectPath, workingDirectory)) ?? saved.FirstOrDefault();
        if (manifest != null)
        {
            _logger.LogInformation("{Count} tools of {ProjectPath} are taken from the last session", manifest.Tools.Count, manifest.ProjectPath);
            Show(manifest.Tools);
        }
    }

    /// <summary>The groups of the tools that the editor has, by name.</summary>
    public IReadOnlyList<ToolGroup> Groups
    {
        get
        {
            lock (_gate)
            {
                return [.. _all
                    .Where(t => !_leftOut.ContainsKey(t.Name))
                    .GroupBy(GroupOf, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new ToolGroup(g.Key, g.Count(), _groups == null || _groups.Contains(g.Key)))];
            }
        }
    }

    /// <summary>The chosen groups that the editor does not have, as after a misspelt option of the server; empty before its first list.</summary>
    public IReadOnlyList<string> UnknownGroups
    {
        get
        {
            lock (_gate)
            {
                return _unknownGroups;
            }
        }
    }

    /// <summary>
    /// Shows only the tools of these groups, now and in every list that comes later. Every tool costs the agent a part
    /// of its context, whether it is used or not.
    /// </summary>
    /// <param name="groups">Names without regard to case; null for all groups.</param>
    public void ShowGroups(IEnumerable<string>? groups)
    {
        lock (_gate)
        {
            _groups = groups == null ? null : new HashSet<string>(groups, StringComparer.OrdinalIgnoreCase);
            if (_groups != null)
            {
                _logger.LogInformation("The session shows only these groups of tools: {Groups}", string.Join(", ", _groups));
            }

            Apply();
        }
    }

    /// <summary>The group of a tool: its category.</summary>
    private static string GroupOf(ToolDescriptor tool)
    {
        return tool.Category.Length > 0 ? tool.Category : "Custom";
    }

    /// <summary>Takes over the list that the editor has sent.</summary>
    public void Update(InstanceInfo instance, IReadOnlyList<ToolDescriptor> tools)
    {
        Show(tools);
        Save(instance, tools);
    }

    private void Show(IReadOnlyList<ToolDescriptor> tools)
    {
        lock (_gate)
        {
            _all = tools;
            // A tool that the editor now describes otherwise is tried again, also while its group is hidden.
            foreach (var tool in tools)
            {
                if (_leftOut.TryGetValue(tool.Name, out var refused) && refused != Serialize(tool))
                {
                    _leftOut.Remove(tool.Name);
                }
            }

            Apply();
        }
    }

    // Under the gate.
    private void Apply()
    {
        CheckGroups();
        var wanted = new Dictionary<string, (string Description, ToolDescriptor Tool)>();
        foreach (var tool in _all.Where(t => _groups == null || _groups.Contains(GroupOf(t))))
        {
            wanted[tool.Name] = (Serialize(tool), tool);
        }

        var removed = _current.Where(c => !wanted.TryGetValue(c.Key, out var w) || w.Description != c.Value.Description).ToList();
        var added = wanted
            .Where(w => !_current.TryGetValue(w.Key, out var c) || c.Description != w.Value.Description)
            .Where(w => !_leftOut.TryGetValue(w.Key, out var refused) || refused != w.Value.Description)
            .ToList();
        if (removed.Count == 0 && added.Count == 0)
        {
            return;
        }

        // One notification for the whole change.
        using (_tools.DeferChangedEvents())
        {
            foreach (var (name, (_, tool)) in removed)
            {
                _tools.Remove(tool);
                _current.Remove(name);
            }

            foreach (var (name, (description, descriptor)) in added)
            {
                Add(name, description, descriptor);
            }
        }

        _logger.LogInformation(
            "The list of tools has changed: {Count} of {All} tools of the editor are shown, {Removed} removed or replaced, {Added} added or replaced",
            _current.Count, _all.Count, removed.Count, added.Count);
    }

    // What tells one description of a tool from another.
    private static string Serialize(ToolDescriptor tool)
    {
        return JsonConvert.SerializeObject(tool, MessageSerializer.Settings);
    }

    // The option of the server is read before any editor has told its groups, so a misspelt name shows only here.
    private void CheckGroups()
    {
        IReadOnlyList<string> unknown = _groups == null || _all.Count == 0
            ? []
            : [.. _groups.Except(_all.Select(GroupOf), StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        if (unknown.Count > 0 && !unknown.SequenceEqual(_unknownGroups))
        {
            _logger.LogWarning(
                "The editor has no groups of tools named {Unknown}. Its groups are: {Known}",
                string.Join(", ", unknown), string.Join(", ", _all.Select(GroupOf).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)));
        }

        _unknownGroups = unknown;
    }

    private void Add(string name, string description, ToolDescriptor descriptor)
    {
        McpServerTool tool;
        try
        {
            tool = new UnityTool(descriptor, _connection);
        }
        catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException)
        {
            _logger.LogError("Tool {Tool} of the editor is left out, its description is not valid: {Error}", name, e.Message);
            _leftOut[name] = description;
            return;
        }

        if (_tools.TryAdd(tool))
        {
            _current.Add(name, (description, tool));
            _leftOut.Remove(name);
        }
        else
        {
            _logger.LogError("Tool {Tool} of the editor is left out: the server has a tool with this name", name);
            _leftOut[name] = description;
        }
    }

    private Manifest? Read(string path)
    {
        try
        {
            return JsonConvert.DeserializeObject<Manifest>(File.ReadAllText(path), MessageSerializer.Settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("The saved list of tools {Path} is skipped: {Error}", path, e.Message);
            return null;
        }
    }

    private void Save(InstanceInfo instance, IReadOnlyList<ToolDescriptor> tools)
    {
        var path = Path.Combine(_directory, instance.InstanceId + ".json");
        // Servers of several sessions write the same file.
        var temporary = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            var manifest = new Manifest { ProjectPath = instance.ProjectPath, Tools = [.. tools] };
            File.WriteAllText(temporary, JsonConvert.SerializeObject(manifest, MessageSerializer.Settings), new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The list of tools is not saved to {Path}: {Error}", path, e.Message);
        }
    }

    /// <param name="Tools">How many tools the editor has in the group.</param>
    /// <param name="Shown">The agent sees them.</param>
    internal sealed record ToolGroup(string Name, int Tools, bool Shown);

    private sealed class Manifest
    {
        [JsonProperty(Required = Required.Always)]
        public string ProjectPath { get; set; } = "";

        [JsonProperty(Required = Required.Always)]
        public List<ToolDescriptor> Tools { get; set; } = [];
    }
}
