using System.Diagnostics;
using System.Text.RegularExpressions;
using ModelContextProtocol.Client;
using Newtonsoft.Json.Linq;

namespace UnityAiBridge.E2E;

[CollectionDefinition(Name)]
public sealed class EditorCollection : ICollectionFixture<EditorFixture>
{
    public const string Name = "Unity editor";
}

/// <summary>
/// One Unity editor with a window for all tests, and one MCP session with it that lives as long as the editor:
/// a reload of scripts must not need a new one.
/// </summary>
public sealed class EditorFixture : IAsyncLifetime
{
    private const string AssetsFolder = "Assets/E2E";

    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ExitLimit = TimeSpan.FromMinutes(1);

    private Process? _editor;
    private AgentSession? _session;
    private string? _instanceFile;
    private byte[]? _editorSettings;

    /// <summary>The root of the repository.</summary>
    public static string Root { get; } = FindRoot();

    public static string Project { get; } = Path.Combine(Root, "unity", "TestProject");

    /// <summary>Where Unity writes its log, with the traces of the bridge.</summary>
    public static string LogPath { get; } = Path.Combine(Root, "artifacts", "unity-E2E.log");

    // The tests change how the game starts.
    private static string EditorSettingsPath { get; } = Path.Combine(Project, "ProjectSettings", "EditorSettings.asset");

    public AgentSession Session => _session ?? throw new InvalidOperationException("The editor is not started.");

    /// <summary>The path of a file that the tests may write. The whole folder is deleted when they end.</summary>
    /// <param name="name">Such as <c>Scripts/Player.cs</c>.</param>
    public static string AssetPath(string name)
    {
        return $"{AssetsFolder}/{name}";
    }

    public static string FullPath(string assetPath)
    {
        return Path.Combine(Project, assetPath.Replace('/', Path.DirectorySeparatorChar));
    }

    public static void WriteAsset(string assetPath, string content)
    {
        var path = FullPath(assetPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Another agent: a server process of its own for the same editor.</summary>
    public static async Task<AgentSession> ConnectAsync()
    {
        // As Claude Code does: the server chooses the project in which it was started.
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "unity",
            Command = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "UnityAiBridge.Server.exe" : "UnityAiBridge.Server"),
            WorkingDirectory = Project
        });
        return new AgentSession(await McpClient.CreateAsync(transport));
    }

    public async Task InitializeAsync()
    {
        RequireFreeProject();
        DeleteAssets();
        _editorSettings = await File.ReadAllBytesAsync(EditorSettingsPath);
        WriteAsset(AssetPath("Editor/E2ETools.cs"), await File.ReadAllTextAsync(
            Path.Combine(Root, "tests", "UnityAiBridge.E2E", "UnityFiles", "E2ETools.cs")));

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        try
        {
            _editor = StartEditor();
            _session = await ConnectAsync();
            await WaitUntilReadyAsync();
        }
        catch (Exception e)
        {
            // xUnit does not dispose a fixture that has failed to start.
            try
            {
                await DisposeAsync();
            }
            catch (Exception inCleanup)
            {
                // The reason of it all goes first.
                throw new AggregateException(e, inCleanup);
            }

            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
            await CloseEditorAsync();
        }
        finally
        {
            if (_session != null)
            {
                await _session.DisposeAsync();
            }

            // Not set: the project belongs to another editor, which may be running these tests right now.
            if (_editorSettings != null)
            {
                DeleteAssets();
                // A killed editor may have saved what a test had set.
                await File.WriteAllBytesAsync(EditorSettingsPath, _editorSettings);
            }
        }
    }

    // The editor inherits the environment of this process: with UseShellExecute it cannot be given one of its own.
    private static Process StartEditor()
    {
        var previous = Environment.GetEnvironmentVariable("UAB_TEST_RUN");
        // Lets TestDesktop of the test project move the windows to the desktop named by UAB_TEST_DESKTOP.
        Environment.SetEnvironmentVariable("UAB_TEST_RUN", "1");
        try
        {
            return Process.Start(new ProcessStartInfo(FindUnity())
            {
                ArgumentList = { "-projectPath", Project, "-logFile", LogPath },
                // Otherwise helpers of Unity that outlive it would hold the output of the test run open.
                UseShellExecute = true
            }) ?? throw new InvalidOperationException("Unity was not started.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("UAB_TEST_RUN", previous);
        }
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "UnityAiBridge.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException($"{AppContext.BaseDirectory} is not inside the repository.");
    }

    private static string FindUnity()
    {
        // The same rules as in tools/test-unity.ps1.
        var version = Regex.Match(
            File.ReadAllText(Path.Combine(Project, "ProjectSettings", "ProjectVersion.txt")), @"m_EditorVersion:\s*(\S+)").Groups[1].Value;
        var path = Environment.GetEnvironmentVariable("UNITY_EDITOR_PATH") is { Length: > 0 } set
            ? set
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity", "Hub", "Editor", version, "Editor", "Unity.exe");
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"Unity {version} not found at '{path}'. Install it in Unity Hub or set UNITY_EDITOR_PATH.");
    }

    private static void RequireFreeProject()
    {
        var temp = Path.Combine(Project, "Temp");
        if (!Directory.Exists(temp))
        {
            return;
        }

        try
        {
            // An editor holds this file open. Without one the folder is left from a crash, and the next editor
            // would ask about the recovery of scenes in a modal window.
            File.Delete(Path.Combine(temp, "UnityLockfile"));
            Directory.Delete(temp, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The project is open in another Unity editor. Close it and run again: {Project}", e);
        }
    }

    private static void DeleteAssets()
    {
        var folder = FullPath(AssetsFolder);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }

        File.Delete(folder + ".meta");
    }

    // The file by which servers find the editor.
    private static string FindInstanceFile(int processId)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityAiBridge", "instances");
        return Directory.GetFiles(folder, "*.json").SingleOrDefault(f => (int?)JObject.Parse(File.ReadAllText(f))["pid"] == processId)
               ?? throw new InvalidOperationException($"The running editor, process {processId}, has no instance file in {folder}.");
    }

    private async Task WaitUntilReadyAsync()
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            var status = (await Session.CallAsync("get_editor_status")).Data;
            if ((string?)status["state"] == "Ready")
            {
                _instanceFile = FindInstanceFile(_editor!.Id);
                return;
            }

            if (_editor!.HasExited || started.Elapsed > StartLimit)
            {
                throw new InvalidOperationException(
                    (_editor.HasExited ? $"Unity exited with code {_editor.ExitCode}." : $"Unity is not ready after {StartLimit}.")
                    + $" Log: {LogPath}. Last status: {status}");
            }

            await Task.Delay(500);
        }
    }

    private async Task CloseEditorAsync()
    {
        if (_editor == null)
        {
            return;
        }

        using var editor = _editor;
        _editor = null;
        if (editor.HasExited)
        {
            return;
        }

        try
        {
            using var limit = new CancellationTokenSource(ExitLimit);
            var answer = await Session.CallAsync("e2e_quit", cancellationToken: limit.Token);
            if (answer.IsError)
            {
                throw new InvalidOperationException($"e2e_quit: {answer.Data}");
            }

            await editor.WaitForExitAsync(limit.Token);
        }
        catch (Exception e)
        {
            // Whatever has gone wrong: the window must not stay on the desktop. Only the process started here is stopped.
            editor.Kill();
            await editor.WaitForExitAsync();
            throw new InvalidOperationException(
                $"Unity did not quit when it was asked to, within {ExitLimit.TotalSeconds} s, and was killed. "
                + $"Something holds the editor when it closes. Log: {LogPath}. Reason: {e.Message}", e);
        }

        if (_instanceFile != null && File.Exists(_instanceFile))
        {
            throw new InvalidOperationException($"Unity has quit, but servers still find it: {_instanceFile} is not deleted. Log: {LogPath}.");
        }
    }
}
