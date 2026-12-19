using UnityAiBridge.Server.Editor;

namespace UnityAiBridge.Server.Tests.Editor;

/// <summary>The program that the launcher starts: a process that is recorded and does what the test says. No real Unity is started.</summary>
internal sealed class FakeProcess(int id) : IEditorProcess
{
    private int? _code;

    public int Id => id;

    public bool HasExited => _code != null;

    public int? ExitCode => _code;

    public IReadOnlyList<string> WithheldVariables => [];

    public void Exit(int code)
    {
        _code = code;
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeStarter : IProcessStarter
{
    public const int NewPid = 777;

    public List<(string Executable, List<string> Arguments)> Calls { get; } = [];

    public HashSet<int> Running { get; set; } = [];

    public Exception? Failure { get; set; }

    /// <summary>What the started program does: gets the process and the arguments.</summary>
    public Action<FakeProcess, List<string>>? OnStart { get; set; }

    /// <summary>The working directory of the last start.</summary>
    public string? Directory { get; private set; }

    public IEditorProcess Start(string executable, IReadOnlyList<string> arguments, string directory)
    {
        Directory = directory;
        if (Failure != null)
        {
            throw Failure;
        }

        var process = new FakeProcess(NewPid);
        var list = arguments.ToList();
        lock (Calls)
        {
            Calls.Add((executable, list));
        }

        lock (Running)
        {
            Running.Add(NewPid);
        }

        OnStart?.Invoke(process, list);
        return process;
    }
}
