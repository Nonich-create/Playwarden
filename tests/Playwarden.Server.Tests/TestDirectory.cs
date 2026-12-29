using System.Diagnostics;
using System.Globalization;

namespace Playwarden.Server.Tests;

/// <summary>A directory that lives as long as the test.</summary>
internal sealed class TestDirectory : IDisposable
{
    private const string Prefix = "Playwarden.Tests.";

    static TestDirectory()
    {
        DeleteLeftOver();
    }

    /// <summary>Has the process id in its name, so that a later run knows whether it is still in use.</summary>
    public string Path { get; } = Directory.CreateTempSubdirectory($"{Prefix}{Environment.ProcessId}.").FullName;

    /// <summary>Creates the directory, too.</summary>
    public string Sub(params string[] parts)
    {
        return Directory.CreateDirectory(System.IO.Path.Combine([Path, .. parts])).FullName;
    }

    public void Dispose()
    {
        // A process that a test has started in the directory lets go of it a moment after it has exited.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Path, true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    // A run that is killed disposes nothing.
    private static void DeleteLeftOver()
    {
        foreach (var directory in new DirectoryInfo(System.IO.Path.GetTempPath()).GetDirectories(Prefix + "*"))
        {
            // The pattern ignores case and also finds the name without the last dot.
            if (!directory.Name.StartsWith(Prefix, StringComparison.Ordinal)
                || !int.TryParse(directory.Name[Prefix.Length..].Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || IsRunning(pid))
            {
                continue;
            }

            try
            {
                directory.Delete(true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another run deletes it at the same time, or the next one will.
            }
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
