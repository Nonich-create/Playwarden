using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;
using Playwarden.Server.Connection;
using Playwarden.Server.Editor;
using Playwarden.Server.Mcp;
using Playwarden.Server.Tests.CodeExecution;
using Playwarden.Server.Tests.Editor;

namespace Playwarden.Server.Tests.Mcp;

/// <summary>The whole server between a real MCP client and a fake editor.</summary>
public sealed class BridgeServerTests : IAsyncLifetime
{
    private static readonly string[] OwnTools =
        [
            "cancel_operation", "execute_csharp", "get_editor_status", "get_operation", "get_tool_groups", "open_unity_project", "restart_unity_editor",
            "select_unity_instance", "set_tool_groups"
        ];
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly TestDirectory _directory = new();
    private readonly FakeEditor _editor;
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();
    private Task _server = Task.CompletedTask;
    private McpClient? _client;
    private string? _protocolVersion;

    public BridgeServerTests()
    {
        _editor = new FakeEditor(_directory.Sub("instances"), "a", "C:/A");
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // Both also when the server does not end.
        using var directory = _directory;
        await using var editor = _editor;
        if (_client != null)
        {
            await _client.DisposeAsync();
        }

        await _toServer.Writer.CompleteAsync();
        await _server.WaitAsync(Limit);
    }

    [Fact]
    public async Task Status_works_without_an_editor()
    {
        var client = await StartAsync();
        await WaitForAsync(async () => (await StatusAsync(client))["problem"] != null);

        var status = await StatusAsync(client);

        Assert.Equal("Disconnected", (string?)status["state"]);
        Assert.Equal(ErrorCodes.EditorNotConnected, (string?)status["problem"]!["code"]);
        Assert.Empty(status["openEditors"]!);
        Assert.Null(status["editorWithoutBridge"]);
        Assert.Equal(OwnTools, await ToolNamesAsync(client));
    }

    [Fact]
    public async Task Status_shows_compile_errors_of_an_editor_without_the_bridge()
    {
        await File.WriteAllTextAsync(
            Path.Combine(_directory.Path, "Editor.log"), "secret token\nAssets/A.cs(1,2): error CS1002: ; expected\n");
        var client = await StartAsync(editorWithoutBridge: true);

        var status = await StatusAsync(client);

        Assert.Equal("Assets/A.cs(1,2): error CS1002: ; expected", (string?)Assert.Single(status["editorWithoutBridge"]!["compileErrors"]!));
        Assert.DoesNotContain("secret", status.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_works_when_the_editor_log_cannot_be_read(bool exists)
    {
        using var locked = exists
            ? new FileStream(Path.Combine(_directory.Path, "Editor.log"), FileMode.Create, FileAccess.Write, FileShare.None)
            : null;
        var client = await StartAsync(editorWithoutBridge: true);

        var status = await StatusAsync(client);

        Assert.NotNull(status["editorWithoutBridge"]!["note"]);
        Assert.Null(status["editorWithoutBridge"]!["compileErrors"]);
        Assert.Empty(status["openEditors"]!);
    }

    [Fact]
    public async Task Status_lists_the_commands_that_are_not_finished()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        Assert.Null((await StatusAsync(client))["unfinishedCommands"]);
        var clock = Stopwatch.StartNew();
        var call = client.CallToolAsync("t").AsTask();
        var sent = await _editor.WaitForAsync<CallMessage>();

        JObject? command = null;
        await WaitForAsync(async () =>
        {
            command = Assert.IsType<JObject>(Assert.Single((await StatusAsync(client))["unfinishedCommands"]!));
            return (int)command["seconds"]! > 0;
        });

        Assert.Equal(sent.RequestId, (string?)command!["requestId"]);
        Assert.Equal("t", (string?)command["tool"]);
        Assert.InRange((int)command["seconds"]!, 1, clock.Elapsed.TotalSeconds);

        _editor.Send(FakeEditor.Ok(sent.RequestId));
        await call.WaitAsync(Limit);
        Assert.Null((await StatusAsync(client))["unfinishedCommands"]);
    }

    [Fact]
    public async Task First_start_on_a_machine_needs_no_directories()
    {
        var client = await StartAsync(home: "new");
        await WaitForAsync(async () => (await StatusAsync(client))["problem"] != null);
        Assert.Equal(OwnTools, await ToolNamesAsync(client));

        await using var first = new FakeEditor(Path.Combine(_directory.Path, "new", "instances"), "b", "C:/B")
        {
            Tools = [FakeEditor.Tool("t")]
        }.Open();

        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("t"));
        await WaitForAsync(() => Task.FromResult(File.Exists(Path.Combine(_directory.Path, "new", "manifests", "b.json"))));
    }

    [Fact]
    public async Task Status_warns_about_a_main_thread_that_does_not_respond()
    {
        _editor.MainThreadLagMs = 8000;
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var status = await StatusAsync(client);

        Assert.Equal("Ready", (string?)status["state"]);
        Assert.Equal("C:/A", (string?)status["instance"]!["projectPath"]);
        Assert.Equal(8000, (int)status["mainThreadLagMs"]!);
        Assert.NotNull(status["warning"]);
    }

    [Fact]
    public async Task Status_tells_agents_that_the_user_has_stopped_them_and_how_it_ends()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        Assert.Null((await StatusAsync(client))["agentsStopped"]);

        _editor.State = EditorState.Stopped;
        _editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Stopped });
        await WaitForAsync(async () => (string?)(await StatusAsync(client))["state"] == "Stopped");
        var stopped = (string?)(await StatusAsync(client))["agentsStopped"];

        Assert.Contains("AGENT_STOPPED", stopped);
        Assert.Contains("Window > Playwarden", stopped);

        _editor.State = EditorState.Ready;
        _editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Ready });
        await WaitForAsync(async () => (await StatusAsync(client))["agentsStopped"] == null);
    }

    [Fact]
    public async Task Tools_of_the_editor_have_schemas_and_hints()
    {
        var client = await StartConnectedAsync(
            FakeEditor.Tool("read", "ReadOnly", false, "path"), FakeEditor.Tool("write"), FakeEditor.Tool("delete", destructive: true));

        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool);

        Assert.Equal("Description of read", tools["read"].Description);
        Assert.True(tools["read"].InputSchema.GetProperty("properties").TryGetProperty("path", out _));
        Assert.Equal((true, false), Hints(tools["read"]));
        Assert.Equal((false, false), Hints(tools["write"]));
        Assert.Equal((false, true), Hints(tools["delete"]));

        static (bool?, bool?) Hints(Tool tool) => (tool.Annotations!.ReadOnlyHint, tool.Annotations.DestructiveHint);
    }

    // Since the second version clients have to subscribe, before it they get the notification anyway.
    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task Change_of_the_list_after_a_reload_reaches_the_client_in_one_notification(string protocolVersion)
    {
        _protocolVersion = protocolVersion;
        var client = await StartConnectedAsync(FakeEditor.Tool("stays"), FakeEditor.Tool("goes"), FakeEditor.Tool("changes"));
        Assert.Equal(protocolVersion, client.NegotiatedProtocolVersion);
        if (protocolVersion == "2026-07-28")
        {
            await SubscribeAsync(client);
        }

        var notifications = 0;
        await using var subscription = client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
        {
            Interlocked.Increment(ref notifications);
            return ValueTask.CompletedTask;
        });

        _editor.BeginReload();
        _editor.Tools = [FakeEditor.Tool("stays"), FakeEditor.Tool("changes", destructive: true), FakeEditor.Tool("comes")];
        _editor.Open();
        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref notifications) > 0));

        Assert.Equal([.. OwnTools, "changes", "comes", "stays"], await ToolNamesAsync(client));
        var changed = (await client.ListToolsAsync()).Single(t => t.Name == "changes");
        Assert.True(changed.ProtocolTool.Annotations!.DestructiveHint);

        // The same list again is not a change.
        _editor.BeginReload();
        _editor.Open();
        await WaitForAsync(() => Task.FromResult(_editor.Received<ListToolsMessage>().Count >= 3));

        // Notifications keep their order: one too many would be there before that of the next change.
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        _editor.BeginReload();
        _editor.Tools = [FakeEditor.Tool("last")];
        _editor.Open();
        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("last"));
        // The server reads this answer after the whole list.
        await client.CallToolAsync("last").AsTask().WaitAsync(Limit);
        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref notifications) >= 2));
        Assert.Equal(2, Volatile.Read(ref notifications));
    }

    [Fact]
    public async Task Session_shows_the_groups_of_tools_that_it_has_chosen()
    {
        var client = await StartConnectedAsync(In("Scene", "move"), In("Terrain", "dig"), In("Terrain", "fill"));
        if (client.NegotiatedProtocolVersion == "2026-07-28")
        {
            await SubscribeAsync(client);
        }

        var notifications = 0;
        await using var subscription = client.RegisterNotificationHandler(NotificationMethods.ToolListChangedNotification, (_, _) =>
        {
            Interlocked.Increment(ref notifications);
            return ValueTask.CompletedTask;
        });

        var answer = JObject.Parse(Text(await CallAsync(client, "set_tool_groups", ["scene"])));

        Assert.Equal([.. OwnTools, "move"], await ToolNamesAsync(client));
        Assert.Equal((1, 2), ((int)answer["shownTools"]!, (int)answer["hiddenTools"]!));
        Assert.Equal(["Scene:1:True", "Terrain:2:False"], answer["groups"]!.Select(g => $"{g["name"]}:{g["tools"]}:{g["shown"]}"));
        await WaitForAsync(() => Task.FromResult(Volatile.Read(ref notifications) > 0));

        // A reload of the scripts brings the list again: the choice stays.
        _editor.BeginReload();
        _editor.Tools = [In("Scene", "move"), In("Scene", "turn"), In("Terrain", "dig")];
        _editor.Open();
        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("turn"));
        Assert.Equal([.. OwnTools, "move", "turn"], await ToolNamesAsync(client));

        var refused = await CallAsync(client, "set_tool_groups", ["Scene", "Water"]);
        Assert.True(refused.IsError);
        var error = JObject.Parse(Text(refused));
        Assert.Equal(ErrorCodes.InvalidArguments, (string?)error["code"]);
        Assert.Contains("'Water'", (string?)error["message"]);
        Assert.Equal("The groups are: Scene, Terrain.", (string?)error["hint"]);
        Assert.Equal([.. OwnTools, "move", "turn"], await ToolNamesAsync(client));

        var empty = await CallAsync(client, "set_tool_groups", []);
        Assert.True(empty.IsError);
        Assert.Contains("[\"all\"]", (string?)JObject.Parse(Text(empty))["hint"]);
        Assert.Equal([.. OwnTools, "move", "turn"], await ToolNamesAsync(client));

        // No names at all, however it is said.
        foreach (var nothing in new[] { null, new[] { "", " " } })
        {
            var none = await CallAsync(client, "set_tool_groups", nothing!);
            Assert.True(none.IsError);
            Assert.Equal(ErrorCodes.InvalidArguments, (string?)JObject.Parse(Text(none))["code"]);
            Assert.Equal([.. OwnTools, "move", "turn"], await ToolNamesAsync(client));
        }

        await CallAsync(client, "set_tool_groups", ["ALL"]);
        Assert.Equal([.. OwnTools, "dig", "move", "turn"], await ToolNamesAsync(client));
        var groups = JObject.Parse(Text(await client.CallToolAsync("get_tool_groups").AsTask().WaitAsync(Limit)));
        Assert.Equal(0, (int)groups["hiddenTools"]!);
    }

    [Fact]
    public async Task Session_starts_with_the_groups_of_its_option_and_names_them_before_an_editor_is_there()
    {
        var client = await StartAsync(configure: s => s with { ToolGroups = ["Terrain"] });
        var before = JObject.Parse(Text(await client.CallToolAsync("get_tool_groups").AsTask().WaitAsync(Limit)));
        Assert.Empty(before["groups"]!);
        Assert.NotNull(before["note"]);
        // Nothing is known yet, so the names are taken as they are.
        var early = await CallAsync(client, "set_tool_groups", ["Terrain", "Water"]);
        Assert.NotEqual(true, early.IsError);
        Assert.Null(JObject.Parse(Text(early))["unknownGroups"]);

        _editor.Tools = [In("Scene", "move"), In("Terrain", "dig")];
        _editor.Open();
        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("dig"));

        Assert.Equal([.. OwnTools, "dig"], await ToolNamesAsync(client));
        var after = JObject.Parse(Text(await client.CallToolAsync("get_tool_groups").AsTask().WaitAsync(Limit)));
        Assert.Equal(["Water"], after["unknownGroups"]!.Select(g => (string?)g));
    }

    private static ToolDescriptor In(string category, string name)
    {
        var tool = FakeEditor.Tool(name);
        tool.Category = category;
        return tool;
    }

    private static Task<CallToolResult> CallAsync(McpClient client, string tool, string[] groups)
    {
        return client.CallToolAsync(tool, new Dictionary<string, object?> { ["groups"] = groups }).AsTask().WaitAsync(Limit);
    }

    [Fact]
    public async Task Tool_with_a_taken_name_or_a_broken_schema_is_left_out()
    {
        var broken = FakeEditor.Tool("broken");
        broken.InputSchema = new JObject { ["type"] = "string" };

        var client = await StartConnectedAsync(FakeEditor.Tool("get_operation"), broken, FakeEditor.Tool("fine"));

        var tools = await client.ListToolsAsync();
        Assert.Equal([.. OwnTools, "fine"], await ToolNamesAsync(client));
        Assert.NotEqual("Description of get_operation", tools.Single(t => t.Name == "get_operation").Description);
    }

    [Fact]
    public async Task Tools_of_the_last_session_are_listed_while_the_editor_is_closed()
    {
        var earlier = new ToolCatalog([], null!, _directory.Sub("manifests"), NullLogger<ToolCatalog>.Instance);
        earlier.Update(new InstanceInfo { InstanceId = "a", ProjectPath = "C:/A" }, [FakeEditor.Tool("custom")]);

        var client = await StartAsync();

        Assert.Contains("custom", await ToolNamesAsync(client));
        var result = await client.CallToolAsync("custom").AsTask().WaitAsync(Limit);
        Assert.True(result.IsError);
        Assert.Contains(ErrorCodes.EditorNotConnected, Text(result));
    }

    [Fact]
    public async Task Image_is_returned_as_an_image()
    {
        byte[] png = [1, 2, 3, 4];
        _editor.OnCall = c =>
        {
            var message = FakeEditor.Ok(c.RequestId);
            message.Images = [new ImageData { MimeType = "image/png", Base64 = Convert.ToBase64String(png) }];
            return message;
        };
        var client = await StartConnectedAsync(FakeEditor.Tool("screenshot", "ReadOnly"));

        var result = await client.CallToolAsync("screenshot").AsTask().WaitAsync(Limit);

        var image = Assert.IsType<ImageContentBlock>(Assert.Single(result.Content));
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(png, image.DecodedData.ToArray());
    }

    [Fact]
    public async Task Arguments_arrive_unchanged()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);

        await client.CallToolAsync("t", new Dictionary<string, object?>
        {
            ["date"] = "2026-12-18T10:00:00Z",
            ["nested"] = new { a = new[] { 1, 2 }, b = (string?)null }
        }).AsTask().WaitAsync(Limit);

        var args = Assert.Single(_editor.Received<CallMessage>()).Args;
        Assert.Equal("""{"date":"2026-12-18T10:00:00Z","nested":{"a":[1,2],"b":null}}""", args.ToString(Newtonsoft.Json.Formatting.None));
    }

    [Fact]
    public async Task Dry_run_is_offered_by_the_tools_that_support_it_and_is_a_field_of_the_command()
    {
        var supports = FakeEditor.Tool("supports", "SceneWrite", false, "name");
        supports.SupportsDryRun = true;
        // A tool that knows nothing of it keeps an argument of that name.
        var client = await StartConnectedAsync(supports, FakeEditor.Tool("other"));
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);

        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.InputSchema.GetProperty("properties"));
        Assert.Equal("boolean", tools["supports"].GetProperty("dryRun").GetProperty("type").GetString());
        Assert.True(tools["supports"].TryGetProperty("name", out _));
        Assert.False(tools["other"].TryGetProperty("dryRun", out _));

        foreach (var value in new object?[] { true, false, null })
        {
            Assert.NotEqual(true, (await CallAsync("supports", value)).IsError);
        }

        await CallAsync("other", true);
        var refused = await CallAsync("supports", "yes");

        Assert.True(refused.IsError);
        Assert.Contains("'dryRun' must be true or false", Text(refused));
        Assert.Equal(
            [("supports", true, "{}"), ("supports", false, "{}"), ("supports", false, "{}"), ("other", false, """{"dryRun":true}""")],
            _editor.Received<CallMessage>().Select(c => (c.Tool, c.DryRun, c.Args.ToString(Newtonsoft.Json.Formatting.None))));

        async Task<CallToolResult> CallAsync(string tool, object? dryRun)
        {
            return await client.CallToolAsync(tool, new Dictionary<string, object?> { ["dryRun"] = dryRun }).AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Tools_that_start_and_restart_the_editor_are_listed_and_ask_the_user_before_they_run()
    {
        var client = await StartAsync();

        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.Annotations!);

        // Not read-only, and both run a program of this machine, which loads the code of the project.
        Assert.Equal((false, false, true), (tools["open_unity_project"].ReadOnlyHint, tools["open_unity_project"].DestructiveHint, tools["open_unity_project"].OpenWorldHint));
        Assert.Equal((false, true, true), (tools["restart_unity_editor"].ReadOnlyHint, tools["restart_unity_editor"].DestructiveHint, tools["restart_unity_editor"].OpenWorldHint));
    }

    [Fact]
    public async Task Opening_a_project_reports_progress_and_the_editor_that_comes_up_gets_the_commands()
    {
        var project = MakeProject();
        var starter = new FakeStarter();
        FakeEditor? started = null;
        starter.OnStart = (process, arguments) =>
        {
            started = new FakeEditor(_directory.Sub("instances"), "n", ProjectPaths.Normalize(project)) { Pid = process.Id, Tools = [FakeEditor.Tool("t")] };
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                started.Open();
            });
        };
        var client = await StartAsync(configure: s => Launching(s, starter, new LauncherOptions { ProgressInterval = TimeSpan.FromMilliseconds(50) }));
        var reported = new ConcurrentQueue<ProgressNotificationValue>();

        var result = await client.CallToolAsync(
            "open_unity_project", new Dictionary<string, object?> { ["path"] = project }, progress: new Inline(reported.Enqueue)).AsTask().WaitAsync(Limit);

        try
        {
            Assert.NotEqual(true, result.IsError);
            var opened = JObject.Parse(Text(result));
            Assert.Equal(777, (int)opened["pid"]!);
            Assert.Equal("n", (string?)opened["instanceId"]);
            Assert.Contains(reported, p => p.Message!.Contains("is started (process 777)"));
            await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("t"));
        }
        finally
        {
            if (started != null)
            {
                await started.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_start_that_ends_in_compile_errors_gives_them_in_a_block_of_their_own_and_nothing_else_of_the_log()
    {
        var project = MakeProject();
        var starter = new FakeStarter { OnStart = (_, arguments) => File.WriteAllText(arguments[3], "access token SECRET-TOKEN\nAssets/A.cs(1,2): error CS1002: ; expected\n") };
        var client = await StartAsync(configure: s => Launching(s, starter, new LauncherOptions()));

        var result = await client.CallToolAsync("open_unity_project", new Dictionary<string, object?> { ["path"] = project }).AsTask().WaitAsync(Limit);

        Assert.True(result.IsError);
        var error = JObject.Parse(((TextContentBlock)result.Content[0]).Text);
        Assert.Equal(ErrorCodes.ToolFailed, (string?)error["code"]);
        Assert.NotNull(error["hint"]);
        var details = JObject.Parse(((TextContentBlock)result.Content[1]).Text);
        Assert.Equal(777, (int)details["pid"]!);
        Assert.Equal("Assets/A.cs(1,2): error CS1002: ; expected", (string?)Assert.Single(details["compileErrors"]!));
        Assert.DoesNotContain("SECRET", string.Join(" ", result.Content.OfType<TextContentBlock>().Select(b => b.Text)));
    }

    [Fact]
    public async Task A_project_without_the_bridge_is_refused_through_the_tool_and_nothing_is_started()
    {
        var project = MakeProject(manifest: """{ "dependencies": {} }""");
        var starter = new FakeStarter();
        var client = await StartAsync(configure: s => Launching(s, starter, new LauncherOptions()));

        var result = await client.CallToolAsync("open_unity_project", new Dictionary<string, object?> { ["path"] = project }).AsTask().WaitAsync(Limit);

        Assert.True(result.IsError);
        Assert.Contains("BRIDGE_NOT_INSTALLED", Text(result));
        Assert.Empty(starter.Calls);
    }

    [Fact]
    public async Task A_restart_without_an_editor_in_use_says_what_to_do()
    {
        var client = await StartAsync();

        var result = await client.CallToolAsync("restart_unity_editor").AsTask().WaitAsync(Limit);

        Assert.True(result.IsError);
        Assert.Contains(ErrorCodes.EditorNotConnected, Text(result));
        Assert.Contains("open_unity_project", Text(result));
    }

    [Fact]
    public async Task Status_reads_the_log_of_the_editor_that_the_server_has_started_when_it_is_the_newest()
    {
        var project = MakeProject();
        await File.WriteAllTextAsync(Path.Combine(_directory.Path, "Editor.log"), "Assets/Old.cs(1,1): error CS0001: old\n");
        File.SetLastWriteTimeUtc(Path.Combine(_directory.Path, "Editor.log"), DateTime.UtcNow.AddHours(-1));
        var starter = new FakeStarter { OnStart = (_, arguments) => File.WriteAllText(arguments[3], "Assets/New.cs(1,1): error CS0002: new\n") };
        var client = await StartAsync(editorWithoutBridge: true, configure: s => Launching(s, starter, new LauncherOptions()));
        await client.CallToolAsync("open_unity_project", new Dictionary<string, object?> { ["path"] = project }).AsTask().WaitAsync(Limit);

        var status = await StatusAsync(client);

        Assert.Equal("Assets/New.cs(1,1): error CS0002: new", (string?)Assert.Single(status["editorWithoutBridge"]!["compileErrors"]!));
    }

    [Fact]
    public async Task Progress_reaches_the_client()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        var reported = new ConcurrentQueue<ProgressNotificationValue>();
        var call = client.CallToolAsync("t", progress: new Inline(reported.Enqueue)).AsTask();
        var sent = await _editor.WaitForAsync<CallMessage>();

        for (var i = 1; i <= 5; i++)
        {
            _editor.Send(new ProgressMessage { RequestId = sent.RequestId, Value = i / 10f, Message = $"step {i}" });
        }

        // The client library handles notifications in parallel: their order says nothing about the server,
        // and those that come together with the answer may be dropped.
        await WaitForAsync(() => Task.FromResult(reported.Count == 5));
        _editor.Send(FakeEditor.Ok(sent.RequestId));
        await call.WaitAsync(Limit);

        Assert.Equal(["step 1", "step 2", "step 3", "step 4", "step 5"], reported.OrderBy(p => p.Progress).Select(p => p.Message));
        Assert.All(reported, p => Assert.Equal(1, p.Total));
    }

    [Fact]
    public async Task Cancellation_of_the_client_reaches_the_editor()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        using var cancellation = new CancellationTokenSource();
        var call = client.CallToolAsync("t", cancellationToken: cancellation.Token).AsTask();
        var sent = await _editor.WaitForAsync<CallMessage>();

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        Assert.Equal(sent.RequestId, (await _editor.WaitForAsync<CancelMessage>()).RequestId);
    }

    [Fact]
    public async Task Outcome_of_a_command_is_found_by_its_id()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        _editor.OnQuery = q => q.RequestId switch
        {
            "done" => new QueryResultMessage { RequestId = "done", Status = CommandStatus.Succeeded, Result = FakeEditor.Ok("done", 7) },
            "runs" => new QueryResultMessage { RequestId = "runs", Status = CommandStatus.Running },
            _ => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.NotReceived }
        };

        var done = await OperationAsync("get_operation", "done");
        Assert.Equal("Succeeded", (string?)JObject.Parse(Text(done))["status"]);
        Assert.Equal("7", Assert.IsType<TextContentBlock>(done.Content[1]).Text);
        Assert.Equal("Running", (string?)JObject.Parse(Text(await OperationAsync("get_operation", "runs")))["status"]);
        Assert.Equal("NotReceived", (string?)JObject.Parse(Text(await OperationAsync("get_operation", "other")))["status"]);

        Assert.Equal("Running", (string?)JObject.Parse(Text(await OperationAsync("cancel_operation", "runs")))["status"]);
        Assert.Equal("runs", Assert.Single(_editor.Received<CancelMessage>()).RequestId);

        async Task<CallToolResult> OperationAsync(string tool, string requestId)
        {
            return await client.CallToolAsync(tool, new Dictionary<string, object?> { ["requestId"] = requestId }).AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Question_about_a_failed_command_succeeds_and_tells_the_error()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        _editor.OnQuery = q => new QueryResultMessage
        {
            RequestId = q.RequestId,
            Status = CommandStatus.Failed,
            Result = new ResultMessage
            {
                RequestId = q.RequestId,
                Error = new ErrorInfo { Code = ErrorCodes.ToolFailed, Message = "m", Hint = "h" }
            }
        };

        var answer = await client.CallToolAsync("get_operation", new Dictionary<string, object?> { ["requestId"] = "r1" })
            .AsTask().WaitAsync(Limit);

        Assert.NotEqual(true, answer.IsError);
        Assert.Equal(
            ["""{"requestId":"r1","status":"Failed"}""", """{"code":"TOOL_FAILED","message":"m","hint":"h","requestId":"r1"}"""],
            answer.Content.Select(c => Assert.IsType<TextContentBlock>(c).Text));
    }

    [Fact]
    public async Task Editor_is_selected_by_its_id()
    {
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B") { Tools = [FakeEditor.Tool("only_b")] }.Open();
        _editor.Open();
        var client = await StartAsync();

        var unknown = await SelectAsync("nothing");
        var selected = await SelectAsync("b");

        Assert.True(unknown.IsError);
        Assert.Contains("C:/B", Text(unknown));
        Assert.Equal("b", (string?)JObject.Parse(Text(selected))["instance"]!["instanceId"]);
        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains("only_b"));
        Assert.Equal(0, _editor.Hellos);

        async Task<CallToolResult> SelectAsync(string id)
        {
            return await client.CallToolAsync("select_unity_instance", new Dictionary<string, object?> { ["instanceId"] = id })
                .AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Code_is_compiled_by_the_server_and_run_by_the_editor()
    {
        AnswerReferences();
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "execute_csharp").ProtocolTool;
        Assert.Equal((false, true, true), (tool.Annotations!.ReadOnlyHint, tool.Annotations.DestructiveHint, tool.Annotations.OpenWorldHint));
        Assert.Equal(["code"], tool.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));

        var first = await ExecuteAsync(client, "return 1;", 5000);
        var second = await ExecuteAsync(client, "return 2;");

        Assert.NotEqual(true, first.IsError);
        Assert.Equal("""{"result":1}""", Text(first));
        Assert.Equal("execute_csharp", (string?)JObject.Parse(Assert.IsType<TextContentBlock>(first.Content[1]).Text)["tool"]);
        Assert.NotEqual(true, second.IsError);
        var calls = _editor.Received<CallMessage>();
        Assert.Equal(["get_compile_references", "run_compiled_code", "get_compile_references", "run_compiled_code"], calls.Select(c => c.Tool));
        Assert.Null(calls[0].Args["known"]);
        Assert.Equal("d1:1", (string?)calls[2].Args["known"]);
        Assert.Equal((5000, 60000), (calls[1].TimeoutMs, calls[3].TimeoutMs));
        Assert.Equal(("return 1;", "d1:1"), ((string?)calls[1].Args["source"], (string?)calls[1].Args["version"]));
        Assert.Equal([0x4D, 0x5A], Convert.FromBase64String((string)calls[1].Args["assemblyBase64"]!)[..2]);
    }

    [Fact]
    public async Task Code_is_not_compiled_while_the_editor_refuses_it()
    {
        _editor.OnCall = c => new ResultMessage
        {
            RequestId = c.RequestId,
            Error = new ErrorInfo { Code = ErrorCodes.AccessDenied, Message = "turned off", Hint = "h" }
        };
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var refused = await ExecuteAsync(client, "this is not even C#");

        Assert.True(refused.IsError);
        Assert.Equal("""{"code":"ACCESS_DENIED","message":"turned off","hint":"h"}""", Text(refused));
        Assert.Equal("get_compile_references", Assert.Single(_editor.Received<CallMessage>()).Tool);
    }

    [Fact]
    public async Task Compile_errors_are_listed_and_nothing_is_run()
    {
        AnswerReferences();
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var one = await ExecuteAsync(client, "var a = 1;\nreturn Missing;");
        var many = await ExecuteAsync(client, string.Concat(Enumerable.Range(0, 25).Select(i => $"Missing{i}();\n")));

        Assert.True(one.IsError);
        Assert.Equal(ErrorCodes.CompilationFailed, (string?)JObject.Parse(Text(one))["code"]);
        Assert.Contains("1 error. It was not run", Text(one));
        var error = Assert.Single(JObject.Parse(Assert.IsType<TextContentBlock>(one.Content[1]).Text)["diagnostics"]!);
        Assert.Equal((2, 8), ((int)error["line"]!, (int)error["column"]!));
        Assert.StartsWith("CS0103: ", (string?)error["message"]);
        var data = JObject.Parse(Assert.IsType<TextContentBlock>(many.Content[1]).Text);
        Assert.Equal((20, 5), (data["diagnostics"]!.Count(), (int)data["notShown"]!));
        Assert.DoesNotContain(_editor.Received<CallMessage>(), c => c.Tool == "run_compiled_code");
    }

    [Fact]
    public async Task References_of_a_new_domain_replace_the_old_ones()
    {
        AnswerReferences();
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));
        await ExecuteAsync(client, "return 1;");

        AnswerReferences("d2:1", "public static class Added { }");
        var answer = await ExecuteAsync(client, "return nameof(Added);");

        Assert.NotEqual(true, answer.IsError);
        Assert.Equal("d2:1", (string?)_editor.Received<CallMessage>()[^1].Args["version"]);
    }

    [Theory]
    [InlineData("", null, "'code' must have")]
    [InlineData("  ", null, "'code' must have")]
    [InlineData("return 1;", 999, "'timeoutMs' must be")]
    [InlineData("return 1;", 600001, "'timeoutMs' must be")]
    public async Task Wrong_arguments_of_code_do_not_reach_the_editor(string code, int? timeoutMs, string message)
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var refused = await ExecuteAsync(client, code, timeoutMs);
        var tooLong = await ExecuteAsync(client, new string(' ', 50_000) + ";");

        Assert.True(refused.IsError);
        Assert.Contains(message, Text(refused));
        Assert.Contains("got 50001", Text(tooLong));
        Assert.Empty(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Code_that_does_not_end_is_explained_and_an_editor_that_does_not_answer_before_it_too()
    {
        var unknown = new ErrorInfo { Code = ErrorCodes.OutcomeUnknown, Message = "still running", Hint = "ask get_operation." };
        AnswerReferences(run: c => new ResultMessage { RequestId = c.RequestId, Error = unknown });
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        var endless = JObject.Parse(Text(await ExecuteAsync(client, "while (true) { }")));
        _editor.OnCall = c => new ResultMessage { RequestId = c.RequestId, Error = unknown };
        var busy = JObject.Parse(Text(await ExecuteAsync(client, "return 1;")));

        Assert.Equal(ErrorCodes.OutcomeUnknown, (string?)endless["code"]);
        Assert.Contains("ask get_operation. get_editor_status tells", (string?)endless["hint"]);
        Assert.Contains("only the user can end it", (string?)endless["hint"]);
        Assert.NotNull(endless["requestId"]);
        // The code was not sent, so there is nothing to ask for.
        Assert.Equal(ErrorCodes.Timeout, (string?)busy["code"]);
        Assert.Contains("The code was not run", (string?)busy["message"]);
        Assert.Null(busy["requestId"]);
    }

    [Fact]
    public async Task Parts_of_the_editor_are_no_tools_for_agents()
    {
        var client = await StartConnectedAsync(FakeEditor.Tool("t"));

        foreach (var part in new[] { "get_compile_references", "run_compiled_code" })
        {
            Assert.DoesNotContain(part, await ToolNamesAsync(client));
            await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync(part).AsTask().WaitAsync(Limit));
        }

        Assert.Empty(_editor.Received<CallMessage>());
    }

    // An editor that allows code: it gives its assemblies and returns 1 from every script.
    private void AnswerReferences(string version = "d1:1", string more = "", Func<CallMessage, ResultMessage>? run = null)
    {
        var references = UnityStub.Create(_directory.Sub("stub"), more, version);
        _editor.OnCall = c => c.Tool switch
        {
            "get_compile_references" when (string?)c.Args["known"] == version => FakeEditor.Ok(c.RequestId, new JObject { ["version"] = version }),
            "get_compile_references" => FakeEditor.Ok(c.RequestId, new JObject
            {
                ["version"] = version,
                ["languageVersion"] = references.LanguageVersion,
                ["files"] = new JArray(references.Files),
                ["defines"] = new JArray(references.Defines)
            }),
            _ => run?.Invoke(c) ?? FakeEditor.Ok(c.RequestId, new JObject { ["result"] = 1 })
        };
    }

    private static async Task<CallToolResult> ExecuteAsync(McpClient client, string code, int? timeoutMs = null)
    {
        var arguments = new Dictionary<string, object?> { ["code"] = code };
        if (timeoutMs != null)
        {
            arguments["timeoutMs"] = timeoutMs;
        }

        // The first compilation in a process is slow.
        return await client.CallToolAsync("execute_csharp", arguments).AsTask().WaitAsync(Limit * 3);
    }

    private static async Task SubscribeAsync(McpClient client)
    {
        var acknowledged = new TaskCompletionSource();
        await using var registration = client.RegisterNotificationHandler(
            NotificationMethods.SubscriptionsAcknowledgedNotification, (_, _) =>
            {
                acknowledged.TrySetResult();
                return ValueTask.CompletedTask;
            });
        // Answered only when the subscription ends.
        _ = client.SendRequestAsync(new JsonRpcRequest
        {
            Method = RequestMethods.SubscriptionsListen,
            Params = new JsonObject { ["notifications"] = new JsonObject { ["toolsListChanged"] = true } }
        });
        await acknowledged.Task.WaitAsync(Limit);
    }

    private static string Text(CallToolResult result)
    {
        return Assert.IsType<TextContentBlock>(result.Content[0]).Text;
    }

    private static async Task<JObject> StatusAsync(McpClient client)
    {
        return JObject.Parse(Text(await client.CallToolAsync("get_editor_status").AsTask().WaitAsync(Limit)));
    }

    private static async Task<List<string>> ToolNamesAsync(McpClient client)
    {
        var names = (await client.ListToolsAsync().AsTask().WaitAsync(Limit)).Select(t => t.Name).ToList();
        return [.. names.Where(OwnTools.Contains).Order(StringComparer.Ordinal), .. names.Except(OwnTools).Order(StringComparer.Ordinal)];
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var limit = DateTime.UtcNow + Limit;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < limit, "The expected state has not come.");
            await Task.Delay(10);
        }
    }

    private async Task<McpClient> StartConnectedAsync(params ToolDescriptor[] tools)
    {
        _editor.Tools = [.. tools];
        _editor.Open();
        var client = await StartAsync();
        var last = tools[^1].Name;
        await WaitForAsync(async () => (await ToolNamesAsync(client)).Contains(last));
        return client;
    }

    // The directories of the server in the home directory are not created here.
    private async Task<McpClient> StartAsync(
        bool editorWithoutBridge = false, string home = "", Func<BridgeServerSettings, BridgeServerSettings>? configure = null)
    {
        var settings = new BridgeServerSettings
        {
            InstanceDirectory = Path.Combine(_directory.Path, home, "instances"),
            ManifestDirectory = Path.Combine(_directory.Path, home, "manifests"),
            WorkingDirectory = _directory.Path,
            EditorLogPath = Path.Combine(_directory.Path, "Editor.log"),
            IsEditorRunning = _ => true,
            IsEditorWithoutBridgeRunning = _ => editorWithoutBridge,
            Connection = new ConnectionOptions { ScanInterval = TimeSpan.FromMilliseconds(20) },
            EditorLogDirectory = Path.Combine(_directory.Path, home, "editors")
        };
        var server = new BridgeServer(configure?.Invoke(settings) ?? settings, NullLoggerFactory.Instance);
        var transport = new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream());
        _server = server.RunAsync(transport);
        _client = await McpClient.CreateAsync(
            new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()),
            new McpClientOptions { ProtocolVersion = _protocolVersion }).WaitAsync(Limit);
        return _client;
    }

    private string MakeProject(string? manifest = """{ "dependencies": { "com.nonichcreate.playwarden": "file:../pkg" } }""")
    {
        var project = _directory.Sub("projects", "Game");
        Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
        File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.30f1\n");
        Directory.CreateDirectory(Path.Combine(project, "Packages"));
        File.WriteAllText(Path.Combine(project, "Packages", "manifest.json"), manifest!);
        return project;
    }

    // A fake hub with the version of the project, a fake program, and times that suit a test.
    private BridgeServerSettings Launching(BridgeServerSettings settings, FakeStarter starter, LauncherOptions options)
    {
        var hub = _directory.Sub("hub");
        var program = UnityInstalls.ExecutableIn(hub, "6000.0.30f1");
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        File.WriteAllText(program, "");
        return settings with
        {
            Installs = new UnityInstalls([hub]),
            ProcessStarter = starter,
            Launcher = options with
            {
                PollInterval = TimeSpan.FromMilliseconds(20),
                ErrorSettle = TimeSpan.FromMilliseconds(50),
                LogScanInterval = TimeSpan.FromMilliseconds(100),
                StartTimeout = TimeSpan.FromSeconds(8)
            }
        };
    }

    // Progress<T> would report on other threads and out of order.
    private sealed class Inline(Action<ProgressNotificationValue> report) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value)
        {
            report(value);
        }
    }
}
