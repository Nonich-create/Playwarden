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
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Connection;
using UnityAiBridge.Server.Mcp;

namespace UnityAiBridge.Server.Tests.Mcp;

/// <summary>The whole server between a real MCP client and a fake editor.</summary>
public sealed class BridgeServerTests : IAsyncLifetime
{
    private static readonly string[] OwnTools = ["cancel_operation", "get_editor_status", "get_operation", "select_unity_instance"];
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
    private async Task<McpClient> StartAsync(bool editorWithoutBridge = false, string home = "")
    {
        var server = new BridgeServer(
            new BridgeServerSettings
            {
                InstanceDirectory = Path.Combine(_directory.Path, home, "instances"),
                ManifestDirectory = Path.Combine(_directory.Path, home, "manifests"),
                WorkingDirectory = _directory.Path,
                EditorLogPath = Path.Combine(_directory.Path, "Editor.log"),
                IsEditorRunning = _ => true,
                IsEditorWithoutBridgeRunning = _ => editorWithoutBridge,
                Connection = new ConnectionOptions { ScanInterval = TimeSpan.FromMilliseconds(20) }
            },
            NullLoggerFactory.Instance);
        var transport = new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream());
        _server = server.RunAsync(transport);
        _client = await McpClient.CreateAsync(
            new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()),
            new McpClientOptions { ProtocolVersion = _protocolVersion }).WaitAsync(Limit);
        return _client;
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
