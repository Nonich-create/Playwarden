namespace UnityAiBridge.Server.Connection;

internal static class ProjectPaths
{
    private static readonly StringComparison Comparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>One form for paths of any origin: full, '/' between the parts and none at the end.</summary>
    public static string Normalize(string path)
    {
        return Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
    }

    /// <summary>True when the directory is the project itself or lies inside it.</summary>
    public static bool Contains(string project, string directory)
    {
        return (Normalize(directory) + "/").StartsWith(Normalize(project) + "/", Comparison);
    }

    /// <summary>True when both paths name the same folder.</summary>
    public static bool Same(string first, string second)
    {
        return string.Equals(Normalize(first), Normalize(second), Comparison);
    }

    /// <summary>The Unity project around the directory, null when there is none.</summary>
    public static string? FindProject(string directory)
    {
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "ProjectSettings", "ProjectVersion.txt")))
            {
                return Normalize(current.FullName);
            }
        }

        return null;
    }
}
