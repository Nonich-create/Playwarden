using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace UnityAiBridge.Server.Connection;

/// <summary>
/// Tells why an editor may run without the bridge: with compile errors at the start Unity enters Safe Mode
/// and loads no packages.
/// </summary>
internal static partial class EditorLog
{
    private const int MaxErrors = 50;
    private const int MaxLineLength = 500;

    // The log may be huge, and only its end matters.
    internal const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>The log of the editor that was started last.</summary>
    public static string DefaultPath
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Unity", "Editor", "Editor.log");
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return OperatingSystem.IsMacOS()
                ? Path.Combine(home, "Library", "Logs", "Unity", "Editor.log")
                : Path.Combine(home, ".config", "unity3d", "Editor.log");
        }
    }

    /// <param name="withBridge">Process ids of the editors that have the bridge.</param>
    public static bool IsEditorWithoutBridgeRunning(IReadOnlyCollection<int> withBridge)
    {
        var processes = Process.GetProcessesByName("Unity");
        try
        {
            // Only Windows can tell which of them have a window.
            return IsEditorWithoutBridgeRunning(
                withBridge, processes.Select(p => (p.Id, !OperatingSystem.IsWindows() || p.MainWindowHandle != 0)));
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <param name="processes">All processes of Unity. Without a window it is a helper that imports assets for another editor.</param>
    internal static bool IsEditorWithoutBridgeRunning(
        IReadOnlyCollection<int> withBridge, IEnumerable<(int Id, bool HasWindow)> processes)
    {
        return processes.Any(p => p.HasWindow && !withBridge.Contains(p.Id));
    }

    /// <summary>
    /// The errors of the last compilation. Nothing else from the log may leave this method:
    /// the log contains the access token of Unity Hub.
    /// </summary>
    /// <exception cref="IOException">The log cannot be read.</exception>
    public static IReadOnlyList<string> ReadCompileErrors(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var skipped = stream.Length - MaxBytes;
        // One byte more: when it ends a line, the line after it is whole.
        stream.Position = Math.Max(0, skipped - 1);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (skipped > 0)
        {
            // The rest of a line may look like an error when the line itself does not, and it may hold the token.
            reader.ReadLine();
        }

        var errors = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (IsCompilationStart(line))
            {
                errors.Clear();
            }
            else if (CompileError().IsMatch(line))
            {
                var error = line.Length > MaxLineLength ? line[..MaxLineLength] + "..." : line;
                if (errors.Count < MaxErrors && !errors.Contains(error))
                {
                    errors.Add(error);
                }
            }
        }

        return errors;
    }

    private static bool IsCompilationStart(string line)
    {
        return line.StartsWith("Starting: ", StringComparison.Ordinal) && line.EndsWith("ScriptAssemblies", StringComparison.Ordinal);
    }

    // "Assets/A.cs(1,2): error CS0103: ..." and "error CS0006: ..." without a file.
    [GeneratedRegex(@"^([^:]+(:[^:]+)?\(\d+,\d+\): )?error CS\d+: ")]
    private static partial Regex CompileError();
}
