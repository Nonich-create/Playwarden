using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;

namespace Playwarden.Server.Mcp;

/// <summary>
/// The tools that choose which groups of the tools of the editor the agent sees. A group is a category of tools.
/// What is hidden here is not refused by the editor: this saves context, the access levels are another thing.
/// </summary>
internal sealed class GroupTools
{
    /// <summary>The name that stands for every group.</summary>
    public const string All = "all";

    private const string Option = "--tool-groups";

    private readonly ToolCatalog _catalog;

    public GroupTools(ToolCatalog catalog)
    {
        _catalog = catalog;
    }

    /// <summary>
    /// The groups that the session shows at its start: "--tool-groups Scene,Asset" or "--tool-groups=Scene,Asset", or else the variable.
    /// </summary>
    public static IReadOnlyList<string>? AtStart(string[] args, string? variable)
    {
        var at = Array.FindIndex(args, a => a == Option || a.StartsWith(Option + "=", StringComparison.Ordinal));
        var value = at < 0 ? null
            : args[at] != Option ? args[at][(Option.Length + 1)..]
            : at + 1 < args.Length ? args[at + 1]
            : null;
        return Parse(value ?? variable);
    }

    /// <summary>What the option of the server asks for: names divided by commas; null, empty or "all" for all groups.</summary>
    public static IReadOnlyList<string>? Parse(string? option)
    {
        var names = (option ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Length == 0 || names.Contains(All, StringComparer.OrdinalIgnoreCase) ? null : names;
    }

    public IEnumerable<McpServerTool> Create()
    {
        yield return McpServerTool.Create(GetToolGroups, new McpServerToolCreateOptions
        {
            Name = "get_tool_groups",
            Description = "Lists the groups of tools of the Unity editor, such as Scene, Asset, UI or Terrain, with the number of tools in each and whether "
                          + "they are shown in this session. Look here when a tool that the task needs is not in the list of tools.",
            ReadOnly = true,
            OpenWorld = false
        });
        yield return McpServerTool.Create(SetToolGroups, new McpServerToolCreateOptions
        {
            Name = "set_tool_groups",
            Description = "Chooses the groups of tools of the Unity editor that this session shows; the tools of all other groups leave the list of tools, "
                          + "and the tools of the server itself always stay. Nothing in the editor or the project changes. Every tool in the list takes "
                          + "a part of the context, so show the groups that the task needs and add one when it is needed.",
            ReadOnly = false,
            Destructive = false,
            Idempotent = true,
            OpenWorld = false
        });
    }

    private CallToolResult GetToolGroups()
    {
        return ToolResults.FromJson(Describe());
    }

    private CallToolResult SetToolGroups(
        [Description("The names of the groups to show, from get_tool_groups, without regard to case; [\"all\"] shows every group. At least one.")] string[] groups)
    {
        // A client may send null or blank names whatever the schema says.
        groups = [.. (groups ?? []).Where(g => !string.IsNullOrWhiteSpace(g))];
        if (groups.Length == 0)
        {
            return ToolResults.FromError(new ErrorInfo
            {
                Code = ErrorCodes.InvalidArguments,
                Message = "No group was named, and that would hide every tool of the editor. Nothing was changed.",
                Hint = "Name the groups to show, or give [\"all\"] for every group."
            });
        }

        if (groups.Contains(All, StringComparer.OrdinalIgnoreCase))
        {
            _catalog.ShowGroups(null);
            return ToolResults.FromJson(Describe());
        }

        var known = _catalog.Groups.Select(g => g.Name).ToList();
        var unknown = groups.Where(g => !known.Contains(g, StringComparer.OrdinalIgnoreCase)).ToList();
        // Before the first list of an editor nothing is known, and the names are kept for it.
        if (known.Count > 0 && unknown.Count > 0)
        {
            return ToolResults.FromError(new ErrorInfo
            {
                Code = ErrorCodes.InvalidArguments,
                Message = $"There is no group of tools named {string.Join(", ", unknown.Select(u => $"'{u}'"))}. Nothing was changed.",
                Hint = $"The groups are: {string.Join(", ", known)}."
            });
        }

        _catalog.ShowGroups(groups);
        return ToolResults.FromJson(Describe());
    }

    private JObject Describe()
    {
        var groups = _catalog.Groups;
        var result = new JObject
        {
            ["groups"] = new JArray(groups.Select(g => new JObject { ["name"] = g.Name, ["tools"] = g.Tools, ["shown"] = g.Shown })),
            ["shownTools"] = groups.Where(g => g.Shown).Sum(g => g.Tools),
            ["hiddenTools"] = groups.Where(g => !g.Shown).Sum(g => g.Tools)
        };
        if (_catalog.UnknownGroups.Count > 0)
        {
            // Taken before the groups were known: from the option of the server, or from a call without an editor.
            result["unknownGroups"] = new JArray(_catalog.UnknownGroups);
        }

        if (groups.Count == 0)
        {
            result["note"] = "No editor has sent its tools yet: see get_editor_status.";
        }

        return result;
    }
}
