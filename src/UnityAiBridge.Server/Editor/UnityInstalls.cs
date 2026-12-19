using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace UnityAiBridge.Server.Editor;

/// <summary>
/// The editors that Unity Hub has installed. Only the folders of Hub are looked at, and nothing is downloaded or installed.
/// </summary>
internal sealed partial class UnityInstalls(IReadOnlyList<string> roots)
{
    /// <summary>The folders with one folder per version, in the order in which they are looked through.</summary>
    public IReadOnlyList<string> Roots { get; } = roots;

    /// <summary>The default folder of Hub and the one that the user chose in its settings.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new List<string>();
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnityHub", "secondaryInstallPath.json");
        if (ReadSecondaryRoot(settings) is { } secondary)
        {
            roots.Add(secondary);
        }

        if (OperatingSystem.IsWindows())
        {
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity", "Hub", "Editor"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            roots.Add("/Applications/Unity/Hub/Editor");
        }
        else
        {
            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Unity", "Hub", "Editor"));
        }

        return roots;
    }

    /// <summary>True for a version as Unity writes it, such as 6000.0.30f1. A version is a name of a folder, so nothing else may pass.</summary>
    public static bool IsVersion(string text)
    {
        return Version().IsMatch(text);
    }

    /// <returns>The program of the editor of this version; null when no folder of Hub has it.</returns>
    public string? FindExecutable(string version)
    {
        if (!IsVersion(version))
        {
            return null;
        }

        foreach (var root in Roots)
        {
            var path = ExecutableIn(root, version);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Where the program of an editor of this version is inside a folder of Hub.</summary>
    internal static string ExecutableIn(string root, string version)
    {
        return OperatingSystem.IsMacOS()
            ? Path.Combine(root, version, "Unity.app", "Contents", "MacOS", "Unity")
            : Path.Combine(root, version, "Editor", OperatingSystem.IsWindows() ? "Unity.exe" : "Unity");
    }

    // The file holds one JSON string: the folder that the user has chosen for the editors.
    internal static string? ReadSecondaryRoot(string settings)
    {
        try
        {
            if (File.Exists(settings) && JToken.Parse(File.ReadAllText(settings)) is JValue { Type: JTokenType.String } value
                && ((string?)value)?.Trim() is { Length: > 0 } root)
            {
                return root;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            // Without the settings only the default folder is used.
        }

        return null;
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+[abfp]\d+(c\d+)?$")]
    private static partial Regex Version();
}
