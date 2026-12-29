using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;
using Playwarden.Server.Connection;
using Playwarden.Server.Editor;

namespace Playwarden.Server.Mcp;

/// <summary>The tools that the server executes itself. They are there also when no editor is open.</summary>
internal sealed class ServerTools
{
    // A main thread that is busy for this long is held by something else than usual work.
    private const long LagToReportMs = 5000;

    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(1);

    private readonly EditorConnection _connection;
    private readonly InstanceLocator _locator;
    private readonly EditorLauncher _launcher;
    private readonly string _editorLogPath;
    private readonly Func<IReadOnlyCollection<int>, bool> _isEditorWithoutBridgeRunning;
    private readonly TimeSpan _selectTimeout;
    private readonly ILogger _logger;

    /// <param name="isEditorWithoutBridgeRunning">Gets the process ids of the editors that have the bridge.</param>
    /// <param name="selectTimeout">How long selecting an editor waits for the connection with it.</param>
    public ServerTools(
        EditorConnection connection,
        InstanceLocator locator,
        EditorLauncher launcher,
        string editorLogPath,
        Func<IReadOnlyCollection<int>, bool> isEditorWithoutBridgeRunning,
        TimeSpan selectTimeout,
        ILogger<ServerTools> logger)
    {
        _connection = connection;
        _locator = locator;
        _launcher = launcher;
        _editorLogPath = editorLogPath;
        _isEditorWithoutBridgeRunning = isEditorWithoutBridgeRunning;
        _selectTimeout = selectTimeout;
        _logger = logger;
    }

    public IEnumerable<McpServerTool> Create()
    {
        yield return McpServerTool.Create(GetEditorStatusAsync, new McpServerToolCreateOptions
        {
            Name = "get_editor_status",
            Description = "State of the Unity editor in use and the list of open editors. Works also when Unity is closed "
                          + "and then says why commands cannot be executed, with the compile errors if Unity is in Safe Mode.",
            ReadOnly = true,
            OpenWorld = false
        });
        yield return McpServerTool.Create(SelectUnityInstanceAsync, new McpServerToolCreateOptions
        {
            Name = "select_unity_instance",
            Description = "Chooses the Unity editor for all further commands of this session. Needed only when several editors "
                          + "are open or another project is meant than the one in which the session was started.",
            ReadOnly = false,
            Destructive = false,
            OpenWorld = false
        });
        yield return McpServerTool.Create(OpenUnityProjectAsync, new McpServerToolCreateOptions
        {
            Name = "open_unity_project",
            Description = "Starts the Unity editor for a project whose editor is closed, waits until the bridge is connected (up to 10 minutes: the first start of a "
                          + "project imports all of it), and uses this editor for all further commands of the session, also when other editors are open. "
                          + "The editor is the version of ProjectSettings/ProjectVersion.txt, from the folders of Unity Hub: nothing is downloaded or installed "
                          + "(UNITY_VERSION_NOT_INSTALLED), and the project is never opened with another version. A project is opened only when its Packages/manifest.json "
                          + "has the package com.nonichcreate.playwarden (BRIDGE_NOT_INSTALLED), because opening it runs the code of the project. "
                          + "A project that is open already is only selected. The answer has the process id. When the scripts do not compile, Unity stays in Safe Mode "
                          + "without the bridge, and the answer gives the 'error CS' lines of its log at once. Nothing is closed or killed: a window that waits for the user "
                          + "ends the call with TIMEOUT, and the editor goes on running.",
            ReadOnly = false,
            Destructive = false,
            // It runs a program of this machine, which loads the code of the project.
            OpenWorld = true
        });
        yield return McpServerTool.Create(RestartUnityEditorAsync, new McpServerToolCreateOptions
        {
            Name = "restart_unity_editor",
            Description = "Closes the editor in use and starts the project again, for what Unity applies only at its start. It asks the editor with quit_editor, which needs "
                          + "the access level Administrative (off by default) and refuses while a scene, a prefab in Prefab Mode or an asset has unsaved changes (SCENE_DIRTY), "
                          + "while tests run or a build goes on, and in Play Mode; with Emergency Stop pressed it is refused (AGENT_STOPPED). quit_editor is sent once and never repeated. "
                          + "Then it waits until the process has ended, starts the project as open_unity_project does and waits for the bridge. The version and the manifest are checked "
                          + "before the editor is asked. Unfinished commands do not survive: ask get_operation about them afterwards. "
                          + "The server never kills the editor: when a window of it waits for the user, the call ends with TIMEOUT and nothing is started.",
            ReadOnly = false,
            Destructive = true,
            OpenWorld = true
        });
        yield return McpServerTool.Create(GetOperationAsync, new McpServerToolCreateOptions
        {
            Name = "get_operation",
            Description = "What has become of a command: its status, and its result when it has finished. "
                          + "Use it after OUTCOME_UNKNOWN instead of repeating the command.",
            ReadOnly = true,
            OpenWorld = false
        });
        yield return McpServerTool.Create(CancelOperationAsync, new McpServerToolCreateOptions
        {
            Name = "cancel_operation",
            Description = "Asks the editor to stop a command that waits or is running. What it has already changed may stay.",
            ReadOnly = false,
            Destructive = false,
            OpenWorld = false
        });
    }

    private Task<CallToolResult> GetEditorStatusAsync(CancellationToken cancellationToken)
    {
        return GuardAsync(async () =>
        {
            await _connection.RefreshAsync(RefreshTimeout, cancellationToken);
            return ToolResults.FromJson(DescribeStatus());
        });
    }

    private Task<CallToolResult> SelectUnityInstanceAsync(
        [Description("The id of an open editor, from get_editor_status")] string instanceId,
        CancellationToken cancellationToken)
    {
        return GuardAsync(async () =>
        {
            _connection.Select(instanceId);
            await _connection.WaitUntilConnectedAsync(_selectTimeout, cancellationToken);
            return ToolResults.FromJson(DescribeStatus());
        });
    }

    private Task<CallToolResult> OpenUnityProjectAsync(
        [Description("The folder of the Unity project, the one that holds Assets and ProjectSettings")] string path,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken)
    {
        return GuardAsync(async () => ToolResults.FromJson(await _launcher.OpenAsync(path, Report(progress), cancellationToken)));
    }

    private Task<CallToolResult> RestartUnityEditorAsync(IProgress<ProgressNotificationValue> progress, CancellationToken cancellationToken)
    {
        return GuardAsync(async () => ToolResults.FromJson(await _launcher.RestartAsync(Report(progress), cancellationToken)));
    }

    private static Action<string> Report(IProgress<ProgressNotificationValue> progress)
    {
        var count = 0;
        return message => progress.Report(new ProgressNotificationValue { Progress = ++count, Message = message });
    }

    private Task<CallToolResult> GetOperationAsync(
        [Description("The requestId from the answer of the command")] string requestId,
        CancellationToken cancellationToken)
    {
        return GuardAsync(async () => Describe(await _connection.QueryAsync(requestId, cancellationToken)));
    }

    private Task<CallToolResult> CancelOperationAsync(
        [Description("The requestId from the answer of the command or from get_editor_status")] string requestId,
        CancellationToken cancellationToken)
    {
        return GuardAsync(async () => Describe(await _connection.CancelAsync(requestId, cancellationToken)));
    }

    private static async Task<CallToolResult> GuardAsync(Func<Task<CallToolResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BridgeException e)
        {
            return ToolResults.FromError(e.Error, e.Details);
        }
    }

    private static CallToolResult Describe(QueryResultMessage answer)
    {
        var about = new JObject { ["requestId"] = answer.RequestId, ["status"] = answer.Status.ToString() };
        if (answer.Status == CommandStatus.NotReceived)
        {
            about["note"] = "The editor has not executed a command with this id, or its record is too old and deleted.";
        }
        else if (answer.Result == null)
        {
            about["note"] = "The command is not finished. Ask again later.";
        }

        var status = ToolResults.FromJson(about);
        if (answer.Result != null)
        {
            // The question itself has succeeded, whatever the outcome of the command is.
            foreach (var block in ToolResults.FromEditor(answer.Result, true, false).Content)
            {
                status.Content.Add(block);
            }
        }

        return status;
    }

    private JObject DescribeStatus()
    {
        var status = _connection.Status;
        var running = _locator.FindRunning();
        var result = new JObject { ["state"] = status.State.ToString() };
        if (status.Target != null)
        {
            result["instance"] = Describe(status.Target);
        }

        var connected = status.State is not (EditorState.Disconnected or EditorState.Connecting or EditorState.Reloading);
        if (status.State == EditorState.Stopped)
        {
            result["agentsStopped"] = "The user has stopped the agents with Emergency Stop in the editor: every command is refused with "
                                      + $"{ErrorCodes.AgentStopped} until the user presses Start in Window > Playwarden. Tell the user and wait; repeating a command does not help.";
        }

        if (connected)
        {
            result["mainThreadLagMs"] = status.MainThreadLagMs;
            if (status.MainThreadLagMs >= LagToReportMs)
            {
                result["warning"] = "The main thread of the editor does not respond. A long operation holds it, "
                                    + "or a modal window is open that only the user can close.";
            }
        }

        if (status.Problem != null)
        {
            result["problem"] = ToolResults.Describe(status.Problem, null);
        }

        if (status.Calls.Count > 0)
        {
            result["unfinishedCommands"] = new JArray(status.Calls.Select(c => new JObject
            {
                ["requestId"] = c.RequestId,
                ["tool"] = c.Tool,
                ["seconds"] = (int)c.Elapsed.TotalSeconds
            }));
        }

        result["openEditors"] = new JArray(running.Select(Describe));
        if (!connected && _isEditorWithoutBridgeRunning(running.Select(i => i.Pid).ToList()))
        {
            result["editorWithoutBridge"] = DescribeEditorWithoutBridge();
        }

        return result;
    }

    private static JObject Describe(InstanceInfo instance)
    {
        return new JObject
        {
            ["instanceId"] = instance.InstanceId,
            ["projectPath"] = instance.ProjectPath,
            ["unityVersion"] = instance.UnityVersion
        };
    }

    private JObject DescribeEditorWithoutBridge()
    {
        var result = new JObject
        {
            ["note"] = "A Unity editor runs without the bridge. It is still starting, or its project has no package "
                       + "com.nonichcreate.playwarden, or it is in Safe Mode because of compile errors."
        };
        try
        {
            var errors = EditorLog.ReadCompileErrors(_launcher.NewestLog(_editorLogPath));
            if (errors.Count > 0)
            {
                result["compileErrors"] = new JArray(errors);
                result["compileErrorsFrom"] = "The last compilation in the log of the editor that was started last.";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The editor log {Path} cannot be read: {Error}", _editorLogPath, e.Message);
        }

        return result;
    }
}
