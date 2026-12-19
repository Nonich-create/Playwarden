using System.Diagnostics;

namespace UnityAiBridge.Server.Editor;

/// <summary>A process that the server has started.</summary>
internal interface IEditorProcess : IDisposable
{
    int Id { get; }

    bool HasExited { get; }

    /// <summary>Null while the process runs.</summary>
    int? ExitCode { get; }

    /// <summary>The names of the variables of this server that the process did not get.</summary>
    IReadOnlyList<string> WithheldVariables { get; }
}

/// <summary>Starts programs. Tests replace it: no test may open a real project.</summary>
internal interface IProcessStarter
{
    /// <param name="arguments">One entry per argument: no shell reads them, so spaces and quotes in a path are safe.</param>
    /// <param name="directory">The working directory of the program.</param>
    /// <exception cref="IOException">The program cannot be started.</exception>
    IEditorProcess Start(string executable, IReadOnlyList<string> arguments, string directory);
}

/// <summary>
/// What a program that the server starts gets from the environment of the server. The editor needs the usual variables of the user, such as PATH,
/// APPDATA and the proxy; it does not need those of the client that started this server, which hold its keys and change how its own programs behave.
/// </summary>
internal static class ChildEnvironment
{
    private static readonly string[] Prefixes = ["CLAUDE", "ANTHROPIC_", "MCP_", "CURSOR_", "CODEX_", "UNITY_AI_BRIDGE", "UNITYAIBRIDGE"];
    private static readonly string[] Names = ["AI_AGENT", "ELECTRON_RUN_AS_NODE", "NODE_OPTIONS"];

    /// <returns>The names that were removed. Their values are never told to anybody.</returns>
    public static IReadOnlyList<string> Clean(IDictionary<string, string?> variables)
    {
        var removed = variables.Keys
            .Where(n => Prefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || Names.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToList();
        removed.ForEach(n => variables.Remove(n));
        return removed;
    }
}

internal sealed class SystemProcessStarter : IProcessStarter
{
    public IEditorProcess Start(string executable, IReadOnlyList<string> arguments, string directory)
    {
        // The standard streams of this server are the channel to the client: the editor must not hold them.
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var withheld = ChildEnvironment.Clean(info.Environment);
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new IOException("The system did not start the process.");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new IOException(e.Message, e);
        }

        process.StandardInput.Close();
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new SystemProcess(process, withheld);
    }

    private sealed class SystemProcess(Process process, IReadOnlyList<string> withheld) : IEditorProcess
    {
        public IReadOnlyList<string> WithheldVariables => withheld;

        public int Id { get; } = process.Id;

        public bool HasExited => process.HasExited;

        public int? ExitCode => process.HasExited ? process.ExitCode : null;

        public void Dispose()
        {
            process.Dispose();
        }
    }
}
