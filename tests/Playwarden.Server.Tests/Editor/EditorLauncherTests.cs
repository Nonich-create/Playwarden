using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;
using Playwarden.Server.Connection;
using Playwarden.Server.Editor;

namespace Playwarden.Server.Tests.Editor;

/// <summary>
/// The launcher with a fake process and fake editors: no test opens a real project or starts a real Unity. The programs that are started are recorded.
/// </summary>
public sealed class EditorLauncherTests : IAsyncLifetime
{
    private const string Version = "6000.0.30f1";
    private const int NewPid = FakeStarter.NewPid;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private readonly TestDirectory _directory = new();
    private readonly FakeStarter _starter = new();
    private readonly HashSet<int> _running = [];
    private volatile Action<int>? _launcherAsks;
    private readonly List<FakeEditor> _editors = [];
    private readonly string _roots;
    private EditorConnection? _connection;
    private EditorLauncher? _launcher;

    public EditorLauncherTests()
    {
        _roots = _directory.Sub("hub");
        Install(Version);
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        using var directory = _directory;
        foreach (var editor in _editors)
        {
            await editor.DisposeAsync();
        }

        if (_connection != null)
        {
            await _connection.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task A_closed_project_is_started_with_its_version_and_its_own_log_and_the_connection_goes_to_it()
    {
        var project = MakeProject("My Project & more");
        _starter.OnStart = (process, arguments) =>
        {
            File.WriteAllText(arguments[3], "");
            BringUp(project, process.Id, delay: 150);
        };
        var told = new List<string>();
        Launcher(o => o with { ProgressInterval = TimeSpan.FromMilliseconds(40) });

        var result = await _launcher!.OpenAsync(project, told.Add, default).WaitAsync(Limit);

        var call = Assert.Single(_starter.Calls);
        Assert.Equal(UnityInstalls.ExecutableIn(_roots, Version), call.Executable);
        // One entry per argument, also with a space and a & in the path: no shell reads them.
        Assert.Equal(["-projectPath", ProjectPaths.Normalize(project), "-logFile"], call.Arguments[..3]);
        Assert.StartsWith(_directory.Sub("logs"), call.Arguments[3]);
        Assert.True(File.Exists(call.Arguments[3]) || Directory.Exists(Path.GetDirectoryName(call.Arguments[3])));
        Assert.True((bool)result["opened"]!);
        Assert.False((bool)result["alreadyOpen"]!);
        Assert.Equal(NewPid, (int)result["pid"]!);
        Assert.Equal(Version, (string?)result["unityVersion"]);
        Assert.Equal("Ready", (string?)result["state"]);
        Assert.Equal(call.Arguments[3], _launcher.LastLogPath);
        Assert.Equal("a", _connection!.Status.Target!.InstanceId);
        Assert.Contains(told, m => m.Contains("is starting"));
        Assert.Equal(call.Arguments[3], _launcher.NewestLog(Path.Combine(_directory.Path, "none.log")));
    }

    [Fact]
    public async Task With_other_editors_open_the_connection_goes_to_the_one_that_was_started()
    {
        var other = Track(new FakeEditor(_directory.Sub("instances"), "b", "C:/Other") { Pid = 9001 }.Open());
        _running.Add(9001);
        var project = MakeProject("Game");
        _starter.OnStart = (process, _) => BringUp(project, process.Id, delay: 50);
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);
        Assert.Equal("b", _connection!.Status.Target!.InstanceId);

        await _launcher!.OpenAsync(project, null, default).WaitAsync(Limit);

        Assert.Equal("a", _connection.Status.Target!.InstanceId);
        Assert.Equal(EditorState.Ready, _connection.Status.State);
        Assert.NotNull(other);
    }

    [Fact]
    public async Task A_project_that_is_open_already_is_only_selected_and_nothing_is_started()
    {
        var project = MakeProject("Game");
        BringUp(project, 321, delay: 0);
        Launcher();

        var result = await _launcher!.OpenAsync(project, null, default).WaitAsync(Limit);

        Assert.Empty(_starter.Calls);
        Assert.True((bool)result["alreadyOpen"]!);
        Assert.Equal(321, (int)result["pid"]!);
        Assert.Equal("a", _connection!.Status.Target!.InstanceId);
    }

    [Fact]
    public async Task A_version_that_hub_does_not_have_is_refused_with_the_version_and_nothing_is_started()
    {
        var project = MakeProject("Game", version: "6000.0.99f1");
        Launcher();

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.UnityVersionNotInstalled);

        Assert.Contains("6000.0.99f1", error.Message);
        Assert.Contains(_roots, error.Message);
        Assert.Contains("never downloads", error.Hint);
        Assert.Empty(_starter.Calls);
    }

    [Theory]
    [InlineData("..\\..\\evil")]
    [InlineData("6000.0.30")]
    [InlineData("")]
    public async Task A_version_that_is_not_one_is_refused_and_never_becomes_a_path(string version)
    {
        var project = MakeProject("Game", version: version);
        Launcher();

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.InvalidArguments);

        Assert.Contains("m_EditorVersion", error.Message);
        Assert.Empty(_starter.Calls);
    }

    [Fact]
    public async Task A_project_without_the_bridge_is_refused_and_one_with_the_package_in_its_folder_is_not()
    {
        Launcher();
        var without = MakeProject("Plain", manifest: """{ "dependencies": { "com.unity.ugui": "2.0.0" } }""");
        var broken = MakeProject("Broken", manifest: "{ not json");
        var missing = MakeProject("NoManifest", manifest: null);
        var embedded = MakeProject("Embedded", manifest: """{ "dependencies": {} }""");
        Directory.CreateDirectory(Path.Combine(embedded, "Packages", "com.nonichcreate.playwarden"));
        File.WriteAllText(Path.Combine(embedded, "Packages", "com.nonichcreate.playwarden", "package.json"), "{}");

        foreach (var project in new[] { without, broken, missing })
        {
            var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.BridgeNotInstalled);
            Assert.Contains("com.nonichcreate.playwarden", error.Message);
            Assert.Contains("does not change", error.Hint);
        }

        Assert.Empty(_starter.Calls);
        _starter.OnStart = (process, _) => BringUp(embedded, process.Id, delay: 0);
        await _launcher!.OpenAsync(embedded, null, default).WaitAsync(Limit);
        Assert.Single(_starter.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("no-such-folder")]
    public async Task Something_that_is_not_a_project_is_refused(string? path)
    {
        Launcher();
        var given = path == "no-such-folder" ? Path.Combine(_directory.Path, path) : path;

        var error = await Refused(() => _launcher!.OpenAsync(given, null, default), ErrorCodes.InvalidArguments);

        Assert.NotNull(error.Hint);
        Assert.Empty(_starter.Calls);
    }

    [Fact]
    public async Task A_project_that_a_running_editor_without_the_bridge_holds_is_an_error_and_a_lock_left_by_a_crash_is_not()
    {
        var project = MakeProject("Game");
        var lockFile = Path.Combine(project, "Temp", "UnityLockfile");
        Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
        Launcher();
        using (new FileStream(lockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.WrongEditorState);

            Assert.Contains("no connection with the bridge", error.Message);
            Assert.Contains("get_editor_status", error.Hint);
            Assert.Empty(_starter.Calls);
        }

        _starter.OnStart = (process, _) => BringUp(project, process.Id, delay: 0);
        await _launcher!.OpenAsync(project, null, default).WaitAsync(Limit);
        Assert.Single(_starter.Calls);
    }

    [Fact]
    public async Task A_process_that_ends_at_the_start_gives_the_exit_code_the_pid_and_only_the_compile_errors_of_its_log()
    {
        var project = MakeProject("Game");
        _starter.OnStart = (process, arguments) =>
        {
            File.WriteAllText(
                arguments[3], "Hub access token: SECRET-TOKEN-1\nlicence: SECRET-LICENCE\nAssets/A.cs(1,2): error CS1002: ; expected\nAssets/B.cs(3,4): error CS0103: no name\n");
            process.Exit(1);
        };
        Launcher();

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.ToolFailed);

        Assert.Contains("exit code 1", error.Message);
        var details = error.Details!;
        Assert.Equal(NewPid, (int)details["pid"]!);
        Assert.False((bool)details["stillRunning"]!);
        Assert.Equal(["Assets/A.cs(1,2): error CS1002: ; expected", "Assets/B.cs(3,4): error CS0103: no name"], details["compileErrors"]!.Select(e => (string?)e));
        Assert.DoesNotContain("SECRET", error.Message + error.Hint + details);
    }

    [Fact]
    public async Task Compile_errors_in_the_log_end_the_wait_at_once_and_Unity_is_left_running()
    {
        var project = MakeProject("Game");
        _starter.OnStart = (process, arguments) => File.WriteAllText(
            arguments[3], "Hub access token: SECRET-TOKEN-1\nAssets/A.cs(1,2): error CS1002: ; expected\n");
        Launcher(o => o with { StartTimeout = TimeSpan.FromMinutes(5) });
        var clock = Stopwatch.StartNew();

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.ToolFailed);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains("Safe Mode", error.Message);
        Assert.Contains("never closes or kills", error.Hint);
        Assert.Equal(NewPid, (int)error.Details!["pid"]!);
        Assert.True((bool)error.Details["stillRunning"]!);
        Assert.Equal("Assets/A.cs(1,2): error CS1002: ; expected", (string?)Assert.Single(error.Details["compileErrors"]!));
        Assert.DoesNotContain("SECRET", error.Details.ToString());
        Assert.Contains(NewPid, _running);
    }

    [Fact]
    public async Task When_the_bridge_does_not_come_up_in_time_the_answer_says_so_and_the_process_goes_on()
    {
        var project = MakeProject("Game");
        Launcher(o => o with { StartTimeout = TimeSpan.FromMilliseconds(300) });

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.Timeout);

        Assert.Equal(NewPid, (int)error.Details!["pid"]!);
        Assert.True((bool)error.Details["stillRunning"]!);
        Assert.Contains("never kills", error.Hint);
        Assert.Contains(NewPid, _running);
    }

    [Fact]
    public async Task A_program_that_cannot_be_started_is_a_failure_with_the_reason()
    {
        var project = MakeProject("Game");
        _starter.Failure = new IOException("The file is damaged.");
        Launcher();

        var error = await Refused(() => _launcher!.OpenAsync(project, null, default), ErrorCodes.ToolFailed);

        Assert.Contains("cannot be started", error.Message);
        Assert.Contains("The file is damaged.", error.Message);
    }

    [Fact]
    public async Task The_client_that_gives_up_leaves_Unity_running_and_a_new_call_may_follow()
    {
        var project = MakeProject("Game");
        Launcher();
        using var cancel = new CancellationTokenSource();
        var call = _launcher!.OpenAsync(project, null, cancel.Token);
        await WaitForAsync(() => _starter.Calls.Count == 1);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        Assert.Contains(NewPid, _running);
        // The editor comes up later: the project is open, and the next call only selects it.
        BringUp(project, NewPid, delay: 0);
        var result = await _launcher.OpenAsync(project, null, default).WaitAsync(Limit);
        Assert.True((bool)result["alreadyOpen"]!);
        Assert.Single(_starter.Calls);
    }

    [Fact]
    public async Task Two_calls_at_the_same_time_do_not_start_two_editors()
    {
        var project = MakeProject("Game");
        Launcher();
        using var cancel = new CancellationTokenSource();
        var first = _launcher!.OpenAsync(project, null, cancel.Token);
        await WaitForAsync(() => _starter.Calls.Count == 1);

        var error = await Refused(() => _launcher.OpenAsync(project, null, default), ErrorCodes.WrongEditorState);

        Assert.Contains("under way", error.Message);
        Assert.Single(_starter.Calls);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Limit));
    }

    // ----- restart -----

    [Fact]
    public async Task A_restart_asks_the_editor_once_waits_until_the_process_has_ended_and_starts_the_project_again()
    {
        var project = MakeProject("Game");
        var old = BringUp(project, 500, delay: 0);
        old.OnCall = call => FakeEditor.Ok(call.RequestId);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _starter.OnStart = (process, _) =>
        {
            BringUp(project, process.Id, delay: 0);
            started.TrySetResult(IsRunning(500));
        };
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        // A call is seen only after the editor has answered it: asked after that, the launcher has read the answer and waits for the process.
        var answered = LauncherAsks(500, () => old.Received<CallMessage>().Count > 0);
        var restart = _launcher!.RestartAsync(null, default);
        await answered.WaitAsync(Limit);
        old.Quit();
        // The port and the file of the editor are gone, its process is not: the launcher asks again and starts nothing.
        // The second question shows that the answer to the first one has been handled.
        await LauncherAsks(500).WaitAsync(Limit);
        await LauncherAsks(500).WaitAsync(Limit);
        Assert.Empty(_starter.Calls);
        lock (_running)
        {
            _running.Remove(500);
        }

        var oldRunning = await started.Task.WaitAsync(Limit);
        var result = await restart.WaitAsync(Limit);

        Assert.False(oldRunning);
        var quit = Assert.Single(old.Received<CallMessage>());
        Assert.Equal("quit_editor", quit.Tool);
        Assert.Single(_starter.Calls);
        Assert.Equal(ProjectPaths.Normalize(project), _starter.Directory);
        Assert.Equal(NewPid, (int)result["pid"]!);
        Assert.Equal(500, (int)result["restartedFrom"]!);
        Assert.Equal("Ready", (string?)result["state"]);
    }

    [Fact]
    public async Task An_editor_started_again_with_the_same_id_is_not_answered_with_what_was_known_about_the_closed_one()
    {
        var project = MakeProject("Game");
        var old = BringUp(project, 500, delay: 0);
        // The connection looks for editors so seldom that the second editor is selected before it has looked again: what it knows is old.
        Launcher(connection: new ConnectionOptions { ScanInterval = TimeSpan.FromSeconds(2) });
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);
        old.Quit();
        await WaitForAsync(() => _connection!.Status.Problem != null);

        BringUp(project, NewPid, delay: 0);
        _connection!.Select(_connection.Status.Target!.InstanceId);
        await _connection.WaitUntilConnectedAsync(Limit, default);

        Assert.Equal(NewPid, _connection.Status.Target!.Pid);
    }

    [Fact]
    public async Task An_editor_that_refuses_to_quit_is_left_alone_and_its_reason_reaches_the_agent()
    {
        var project = MakeProject("Game");
        var editor = BringUp(project, 500, delay: 0);
        editor.OnCall = call => new ResultMessage
        {
            RequestId = call.RequestId,
            Error = new ErrorInfo { Code = ErrorCodes.SceneDirty, Message = "The scene 'Main' has unsaved changes.", Hint = "Save it." }
        };
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        var error = await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.SceneDirty);

        Assert.Equal("Save it.", error.Hint);
        Assert.Empty(_starter.Calls);
        Assert.Contains(500, _running);
    }

    [Fact]
    public async Task Emergency_Stop_is_not_got_around_by_a_restart()
    {
        var project = MakeProject("Game");
        var editor = BringUp(project, 500, delay: 0);
        editor.OnCall = call => new ResultMessage
        {
            RequestId = call.RequestId,
            Error = new ErrorInfo { Code = ErrorCodes.AgentStopped, Message = "The user has stopped all agents." }
        };
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.AgentStopped);

        Assert.Empty(_starter.Calls);
        Assert.Single(editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Emergency_Stop_after_the_answer_keeps_the_editor_and_the_restart_says_so_at_once()
    {
        var project = MakeProject("Game");
        var editor = BringUp(project, 500, delay: 0);
        editor.OnCall = call =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(100);
                editor.State = EditorState.Stopped;
                editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Stopped });
            });
            return FakeEditor.Ok(call.RequestId);
        };
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        var error = await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.AgentStopped);

        Assert.Contains("stays open", error.Message);
        Assert.Contains("Start", error.Hint);
        Assert.Empty(_starter.Calls);
        Assert.Single(editor.Received<CallMessage>());
    }

    [Fact]
    public async Task An_editor_that_agreed_to_quit_and_goes_on_working_is_reported_long_before_the_timeout()
    {
        var project = MakeProject("Game");
        var editor = BringUp(project, 500, delay: 0);
        editor.OnCall = call => FakeEditor.Ok(call.RequestId);
        Launcher(o => o with { StaysOpenAfter = TimeSpan.FromMilliseconds(300) });
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        var error = await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.WrongEditorState);

        Assert.Contains("still open", error.Message);
        Assert.Empty(_starter.Calls);
    }

    [Fact]
    public async Task An_editor_that_does_not_close_ends_the_call_with_a_timeout_and_nothing_is_killed_or_started()
    {
        var project = MakeProject("Game");
        var editor = BringUp(project, 500, delay: 0);
        editor.OnCall = call => FakeEditor.Ok(call.RequestId);
        Launcher(o => o with { ExitTimeout = TimeSpan.FromMilliseconds(300) });
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        var error = await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.Timeout);

        Assert.Contains("500", error.Message);
        Assert.Contains("never kills", error.Hint);
        Assert.Contains("not repeated", error.Hint);
        Assert.Empty(_starter.Calls);
        Assert.Contains(500, _running);
        Assert.Single(editor.Received<CallMessage>());
    }

    [Fact]
    public async Task A_version_that_is_not_installed_is_found_out_before_the_editor_is_asked_to_quit()
    {
        var project = MakeProject("Game", version: "6000.0.99f1");
        var editor = BringUp(project, 500, delay: 0);
        Launcher();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.UnityVersionNotInstalled);

        Assert.Empty(editor.Received<CallMessage>());
        Assert.Empty(_starter.Calls);
    }

    [Fact]
    public async Task When_the_answer_is_lost_with_the_editor_the_command_is_not_sent_again_and_the_restart_goes_on()
    {
        var project = MakeProject("Game");
        var old = BringUp(project, 500, delay: 0);
        old.OnCall = call =>
        {
            // The editor closes without a word.
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                old.Quit();
                lock (_running)
                {
                    _running.Remove(500);
                }
            });
            return null;
        };
        _starter.OnStart = (process, _) => BringUp(project, process.Id, delay: 50);
        Launcher(
            o => o with { QuitAnswerTimeout = TimeSpan.FromMilliseconds(300) },
            new ConnectionOptions { ScanInterval = TimeSpan.FromMilliseconds(20), AnswerGrace = TimeSpan.FromMilliseconds(100) });
        await WaitForAsync(() => _connection!.Status.State == EditorState.Ready);

        var result = await _launcher!.RestartAsync(null, default).WaitAsync(Limit);

        Assert.Single(old.Received<CallMessage>());
        Assert.Single(_starter.Calls);
        Assert.Equal(NewPid, (int)result["pid"]!);
    }

    [Fact]
    public async Task Without_an_editor_in_use_there_is_nothing_to_restart()
    {
        Launcher();

        var error = await Refused(() => _launcher!.RestartAsync(null, default), ErrorCodes.EditorNotConnected);

        Assert.Contains("open_unity_project", error.Hint);
        Assert.Empty(_starter.Calls);
    }

    [Fact]
    public async Task Old_logs_of_started_editors_are_deleted_and_the_newest_are_kept()
    {
        var project = MakeProject("Game");
        var logs = _directory.Sub("logs");
        for (var i = 0; i < 4; i++)
        {
            var old = Path.Combine(logs, $"editor-old{i}.log");
            File.WriteAllText(old, "");
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-10 + i));
        }

        _starter.OnStart = (process, arguments) =>
        {
            // The editor creates its log itself.
            File.WriteAllText(arguments[3], "");
            BringUp(project, process.Id, delay: 0);
        };
        Launcher(o => o with { KeptLogs = 3 });

        await _launcher!.OpenAsync(project, null, default).WaitAsync(Limit);

        var kept = Directory.GetFiles(logs, "editor-*.log").Select(Path.GetFileName).Order().ToList();
        Assert.Equal(new[] { "editor-old2.log", "editor-old3.log", Path.GetFileName(_launcher.LastLogPath) }.Order().ToList(), kept);
    }

    // ----- a real process -----

    [Fact]
    public async Task The_real_starter_hands_every_argument_over_whole_and_reports_the_exit()
    {
        var output = Path.Combine(_directory.Path, "args.txt");
        string executable;
        string[] arguments;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_directory.Path, "fake.ps1");
            File.WriteAllText(script, "@($args) + (Get-Location).Path + \"[$env:CLAUDE_PWD_TEST]\" | Set-Content -Encoding ASCII $env:FAKE_OUT\r\nexit 3\r\n");
            executable = "powershell.exe";
            arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "My Project & more", "100%", "$(whoami)", "a;b"];
        }
        else
        {
            var script = Path.Combine(_directory.Path, "fake.sh");
            File.WriteAllText(script, "printf '%s\\n' \"$@\" \"$PWD\" \"[$CLAUDE_PWD_TEST]\" > \"$FAKE_OUT\"\nexit 3\n");
            executable = "/bin/sh";
            arguments = [script, "My Project & more", "100%", "$(whoami)", "a;b"];
        }

        Environment.SetEnvironmentVariable("FAKE_OUT", output);
        Environment.SetEnvironmentVariable("CLAUDE_PWD_TEST", "belongs to the client");
        using var process = new SystemProcessStarter().Start(executable, arguments, _directory.Path);
        await WaitForAsync(() => process.HasExited);

        Assert.Equal(3, process.ExitCode);
        var lines = File.ReadAllLines(output).Select(l => l.Trim()).ToArray();
        Assert.Equal(["My Project & more", "100%", "$(whoami)", "a;b"], lines[..4]);
        Assert.Equal(Path.GetFileName(_directory.Path), Path.GetFileName(lines[4]));
        Assert.Equal("[]", lines[5]);
        Assert.Contains("CLAUDE_PWD_TEST", process.WithheldVariables);
    }

    [Fact]
    public void The_editor_gets_the_variables_of_the_user_and_not_those_of_the_client()
    {
        var variables = new Dictionary<string, string?>
        {
            ["Path"] = "a",
            ["APPDATA"] = "b",
            ["HTTPS_PROXY"] = "c",
            ["CLAUDECODE"] = "1",
            ["ANTHROPIC_API_KEY"] = "key",
            ["mcp_timeout"] = "5",
            ["PLAYWARDEN"] = "1",
            ["ELECTRON_RUN_AS_NODE"] = "1",
            ["UNITY_LICENSE_FILE"] = "d"
        };

        var removed = ChildEnvironment.Clean(variables);

        Assert.Equal(["APPDATA", "HTTPS_PROXY", "Path", "UNITY_LICENSE_FILE"], variables.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["ANTHROPIC_API_KEY", "CLAUDECODE", "ELECTRON_RUN_AS_NODE", "PLAYWARDEN", "mcp_timeout"], removed);
    }

    [Fact]
    public void The_real_starter_reports_a_program_that_is_not_there_as_an_io_error()
    {
        Assert.Throws<IOException>(() => new SystemProcessStarter().Start(Path.Combine(_directory.Path, "no-such-unity.exe"), [], _directory.Path));
    }

    // ----- helpers -----

    private void Install(string version)
    {
        var path = UnityInstalls.ExecutableIn(_roots, version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    private string MakeProject(string name, string version = Version, string? manifest = """{ "dependencies": { "com.nonichcreate.playwarden": "file:../../pkg" } }""")
    {
        var project = _directory.Sub("projects", name);
        Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
        File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), $"m_EditorVersion: {version}\nm_EditorVersionWithRevision: {version} (abcdef)\n");
        if (manifest != null)
        {
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), manifest);
        }

        return project;
    }

    private void Launcher(Func<LauncherOptions, LauncherOptions>? tweak = null, ConnectionOptions? connection = null)
    {
        _starter.Running = _running;
        var locator = new InstanceLocator(
            _directory.Sub("instances"), _directory.Path, IsRunning, NullLogger<InstanceLocator>.Instance);
        _connection = new EditorConnection(
            locator, connection ?? new ConnectionOptions { ScanInterval = TimeSpan.FromMilliseconds(20) }, NullLogger<EditorConnection>.Instance);
        _connection.Start();
        _launcher = new EditorLauncher(
            new UnityInstalls([_roots]),
            _starter,
            locator,
            _connection,
            pid =>
            {
                _launcherAsks?.Invoke(pid);
                return IsRunning(pid);
            },
            _directory.Sub("logs"),
            (tweak ?? (o => o))(Fast),
            NullLogger<EditorLauncher>.Instance);
    }

    private static readonly LauncherOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(20),
        ErrorSettle = TimeSpan.FromMilliseconds(50),
        LogScanInterval = TimeSpan.FromMilliseconds(40),
        ProgressInterval = TimeSpan.FromSeconds(10),
        ExitTimeout = TimeSpan.FromSeconds(10),
        StartTimeout = TimeSpan.FromSeconds(10),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        QuitAnswerTimeout = TimeSpan.FromSeconds(5),
        LockTimeout = TimeSpan.FromSeconds(2)
    };

    // Completes when the launcher (not the locator) next asks whether the process is running and the condition holds.
    private Task LauncherAsks(int pid, Func<bool>? condition = null)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcherAsks = asking =>
        {
            if (asking == pid && (condition?.Invoke() ?? true))
            {
                asked.TrySetResult();
            }
        };
        return asked.Task;
    }

    private bool IsRunning(int pid)
    {
        lock (_running)
        {
            return _running.Contains(pid);
        }
    }

    // The editor of the project appears after the delay, as the one with this process id.
    private FakeEditor BringUp(string project, int pid, int delay)
    {
        var editor = Track(new FakeEditor(_directory.Sub("instances"), "a", ProjectPaths.Normalize(project)) { Pid = pid });
        editor.Tools = [FakeEditor.Tool("t")];
        lock (_running)
        {
            _running.Add(pid);
        }

        if (delay == 0)
        {
            editor.Open();
        }
        else
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay);
                editor.Open();
            });
        }

        return editor;
    }

    private FakeEditor Track(FakeEditor editor)
    {
        lock (_editors)
        {
            _editors.Add(editor);
        }

        return editor;
    }

    private static async Task<BridgeException> Refused(Func<Task<JObject>> action, string code)
    {
        var error = await Assert.ThrowsAsync<BridgeException>(() => action().WaitAsync(Limit));
        Assert.Equal(code, error.Error.Code);
        return error;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var limit = DateTime.UtcNow + Limit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "The condition did not come true.");
            await Task.Delay(10);
        }
    }
}
