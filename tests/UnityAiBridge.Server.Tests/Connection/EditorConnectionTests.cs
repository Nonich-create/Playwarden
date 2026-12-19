using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Connection;

namespace UnityAiBridge.Server.Tests.Connection;

public sealed class EditorConnectionTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly TestDirectory _directory = new();
    private readonly FakeEditor _editor;
    private EditorConnection? _connection;

    // How often the server has looked at an instance file, and how many of the next looks find no editor.
    private int _looks;
    private int _missing;

    public EditorConnectionTests()
    {
        _editor = new FakeEditor(_directory.Sub("instances"), "a", "C:/A");
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // Both also when the connection does not end.
        using var directory = _directory;
        await using var editor = _editor;
        if (_connection != null)
        {
            await _connection.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    [Fact]
    public async Task Command_is_executed_and_answered()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId, new JObject { ["echo"] = c.Args["text"] });
        var connection = Connect();

        var result = await connection.CallAsync("echo", new JObject { ["text"] = "привет" }, null, default).WaitAsync(Limit);

        Assert.True(result.Ok);
        Assert.Equal("привет", (string?)result.Data!["echo"]);
        Assert.Equal("a", connection.Status.Target!.InstanceId);
    }

    [Fact]
    public async Task Without_an_editor_a_command_is_refused_at_once()
    {
        var connection = Start();

        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
    }

    [Fact]
    public async Task Command_sent_during_a_reload_waits_and_is_sent_once()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        var call = connection.CallAsync("t", [], null, default);
        await WaitForLooksAsync(3);
        Assert.False(call.IsCompleted);
        Assert.Empty(_editor.Received<CallMessage>());
        _editor.Open();

        Assert.True((await call.WaitAsync(Limit)).Ok);
        Assert.Single(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Command_waits_when_the_editor_has_announced_the_reload()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        // Also for the answers to pings.
        _editor.State = EditorState.Reloading;
        _editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Reloading });
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        var call = connection.CallAsync("t", [], null, default);
        // Comes to the editor after everything that was sent before it.
        await connection.RefreshAsync(Limit, default);

        Assert.False(call.IsCompleted);
        Assert.Empty(_editor.Received<CallMessage>());

        // The reload was called off.
        _editor.State = EditorState.Ready;
        _editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Ready });
        Assert.True((await call.WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Command_gives_up_when_the_editor_does_not_come_back()
    {
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, ReconnectTimeout = TimeSpan.FromMilliseconds(300) });
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("not executed", result.Error.Message);
    }

    [Fact]
    public async Task Result_of_a_command_that_the_reload_has_cut_off_is_asked_for()
    {
        _editor.OnQuery = q => new QueryResultMessage
        {
            RequestId = q.RequestId,
            Status = CommandStatus.Succeeded,
            Result = FakeEditor.Ok(q.RequestId, 5)
        };
        var call = await CallAndReloadAsync();

        var result = await call.WaitAsync(Limit);

        Assert.Equal(5, (int)result.Data!);
        Assert.Single(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Command_that_goes_on_after_the_reload_is_answered_by_its_result()
    {
        _editor.OnQuery = q => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.Waiting };
        var call = await CallAndReloadAsync();
        var query = await _editor.WaitForAsync<QueryMessage>();
        Assert.False(call.IsCompleted);

        _editor.Send(FakeEditor.Ok(query.RequestId, 6));

        Assert.Equal(6, (int)(await call.WaitAsync(Limit)).Data!);
        Assert.Single(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Lost_command_is_reported_as_not_executed_and_not_sent_again()
    {
        var call = await CallAndReloadAsync();

        var result = await call.WaitAsync(Limit);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("not executed", result.Error.Message);
        Assert.Single(_editor.Received<CallMessage>());
        // Asked twice: the old connection may deliver the command late.
        Assert.Equal(2, _editor.Received<QueryMessage>().Count);
    }

    [Fact]
    public async Task Command_that_arrives_late_is_not_reported_as_lost()
    {
        var asked = 0;
        _editor.OnQuery = q => ++asked == 1
            ? new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.NotReceived }
            : new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.Succeeded, Result = FakeEditor.Ok(q.RequestId, 8) };

        var call = await CallAndReloadAsync();

        Assert.Equal(8, (int)(await call.WaitAsync(Limit)).Data!);
    }

    [Fact]
    public async Task Interrupted_command_is_reported_with_its_error()
    {
        _editor.OnQuery = q => new QueryResultMessage
        {
            RequestId = q.RequestId,
            Status = CommandStatus.Interrupted,
            Result = new ResultMessage
            {
                RequestId = q.RequestId,
                Error = new ErrorInfo { Code = ErrorCodes.OutcomeUnknown, Message = "interrupted" }
            }
        };

        var result = await (await CallAndReloadAsync()).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.OutcomeUnknown, result.Error!.Code);
    }

    [Fact]
    public async Task Closing_the_editor_ends_a_command_that_was_sent()
    {
        var connection = Connect();
        var call = connection.CallAsync("t", [], null, default);
        var sent = await _editor.WaitForAsync<CallMessage>();

        _editor.Quit();

        var result = await call.WaitAsync(Limit);
        Assert.Equal(ErrorCodes.OutcomeUnknown, result.Error!.Code);
        Assert.Contains(sent.RequestId, result.Error.Hint);
        Assert.Equal(EditorState.Disconnected, connection.Status.State);
    }

    [Fact]
    public async Task Editor_that_does_not_answer_in_time_leaves_the_outcome_unknown()
    {
        var connection = Connect(new ConnectionOptions
        {
            ScanInterval = Short,
            CallTimeout = TimeSpan.FromMilliseconds(200),
            AnswerGrace = TimeSpan.FromMilliseconds(100)
        });

        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.OutcomeUnknown, result.Error!.Code);
        var sent = Assert.Single(_editor.Received<CallMessage>());
        Assert.Equal(200, sent.TimeoutMs);
        Assert.Contains(sent.RequestId, result.Error.Hint);

        // The late result has nobody to go to and does no harm.
        _editor.Send(FakeEditor.Ok(sent.RequestId));
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Cancellation_is_passed_to_the_editor()
    {
        var connection = Connect();
        using var cancellation = new CancellationTokenSource();
        var call = connection.CallAsync("t", [], null, cancellation.Token);
        var sent = await _editor.WaitForAsync<CallMessage>();

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        Assert.Equal(sent.RequestId, (await _editor.WaitForAsync<CancelMessage>()).RequestId);
    }

    [Fact]
    public async Task Cancellation_during_a_reload_reaches_the_editor_after_it()
    {
        var connection = Connect();
        using var cancellation = new CancellationTokenSource();
        var call = connection.CallAsync("t", [], null, cancellation.Token);
        var sent = await _editor.WaitForAsync<CallMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        _editor.Open();

        Assert.Equal(sent.RequestId, (await _editor.WaitForAsync<CancelMessage>()).RequestId);
    }

    [Fact]
    public async Task Cancelled_command_that_was_not_sent_is_never_sent()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        using var cancellation = new CancellationTokenSource();
        var call = connection.CallAsync("t", [], null, cancellation.Token);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        _editor.Open();
        await WaitForAsync(() => connection.Status.State == EditorState.Ready);
        await connection.RefreshAsync(Limit, default);

        Assert.Empty(_editor.Received<CallMessage>());
        Assert.Empty(_editor.Received<CancelMessage>());
    }

    [Fact]
    public async Task Editor_with_another_version_of_the_protocol_is_not_tried_again_at_once()
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.ProtocolMismatch, Message = "other version", Hint = "update" };
        var connection = Connect();

        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);
        await WaitForLooksAsync(5);

        Assert.Equal(ErrorCodes.ProtocolMismatch, result.Error!.Code);
        Assert.Equal(1, _editor.Hellos);

        // The package is updated, and the editor has loaded it.
        _editor.BeginReload();
        _editor.Refusal = null;
        _editor.Open();
        await WaitForAsync(() => connection.Status.State == EditorState.Ready);
    }

    [Theory]
    [InlineData("The editor speaks version 1 of the protocol, the client speaks version 2.", "older than the server: update the package")]
    [InlineData("The editor speaks version 999 of the protocol, the client speaks version 2.", "hint of the editor")]
    public async Task Package_that_is_too_old_to_say_so_is_named_as_the_one_to_update(string message, string hint)
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.ProtocolMismatch, Message = message, Hint = "hint of the editor" };

        var result = await Connect().CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.ProtocolMismatch, result.Error!.Code);
        Assert.Equal(message, result.Error.Message);
        Assert.Contains(hint, result.Error.Hint);
    }

    [Fact]
    public async Task Refusal_that_may_pass_is_tried_again_with_growing_pauses()
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.ProtocolMismatch, Message = "too slow" };
        var clock = Stopwatch.StartNew();
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, RefusalPause = TimeSpan.FromMilliseconds(100) });

        await WaitForAsync(() => _editor.Hellos >= 4);

        // 100 + 200 + 400 ms lie between the four.
        Assert.True(clock.ElapsedMilliseconds >= 650, $"Four attempts in {clock.ElapsedMilliseconds} ms");

        // The token is still the same.
        _editor.Refusal = null;
        await WaitForAsync(() => connection.Status is { State: EditorState.Ready, Problem: null });
    }

    [Fact]
    public async Task Pauses_after_refusals_stop_growing()
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.ProtocolMismatch, Message = "too slow" };
        Connect(new ConnectionOptions
        {
            ScanInterval = Short,
            RefusalPause = TimeSpan.FromMilliseconds(100),
            MaxRefusalPause = TimeSpan.FromMilliseconds(100)
        });

        // 0.7 s in all. Without the limit it would be 12.7 s, more than this waits.
        await WaitForAsync(() => _editor.Hellos >= 8);
    }

    [Fact]
    public async Task Refusal_is_still_reported_after_another_editor_was_selected_in_between()
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.ProtocolMismatch, Message = "other version" };
        var connection = Connect();
        await WaitForAsync(() => connection.Status.Problem != null);
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B");
        other.Open();
        other.BeginReload();
        connection.Select("b");
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        connection.Select("a");
        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.ProtocolMismatch, result.Error!.Code);
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Connection_closed_in_the_handshake_is_tried_again()
    {
        _editor.ClosedHandshakes = 2;
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();

        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
        Assert.Equal(3, _editor.Hellos);
    }

    [Fact]
    public async Task Editor_that_does_not_answer_in_the_handshake_is_tried_again()
    {
        _editor.SilentHandshakes = 1;
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, HandshakeTimeout = TimeSpan.FromMilliseconds(300) });

        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
        Assert.Equal(2, _editor.Hellos);
    }

    [Fact]
    public async Task Editor_whose_file_is_missing_for_a_moment_is_not_taken_for_closed()
    {
        _editor.OnQuery = q => new QueryResultMessage
        {
            RequestId = q.RequestId,
            Status = CommandStatus.Succeeded,
            Result = FakeEditor.Ok(q.RequestId, 5)
        };
        var connection = Connect();
        var call = connection.CallAsync("t", [], null, default);
        await _editor.WaitForAsync<CallMessage>();

        Interlocked.Exchange(ref _missing, 1);
        _editor.DropClients();

        // A closed editor would have ended the command with an unknown outcome.
        Assert.Equal(5, (int)(await call.WaitAsync(Limit)).Data!);
        Assert.True(Volatile.Read(ref _missing) < 0, "The editor was not missing.");
    }

    [Fact]
    public async Task Editor_that_gives_another_id_in_the_handshake_gets_no_commands()
    {
        _editor.WelcomeInstanceId = "foreign";
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        var call = connection.CallAsync("t", [], null, default);
        await WaitForAsync(() => _editor.Hellos >= 2);

        Assert.False(call.IsCompleted);
        Assert.Null(connection.Status.Target);
        Assert.Empty(_editor.Received<ListToolsMessage>());
        Assert.Empty(_editor.Received<CallMessage>());

        _editor.WelcomeInstanceId = null;
        Assert.True((await call.WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Editor_that_stays_without_a_port_is_reported_until_it_has_one()
    {
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, ReloadTimeout = TimeSpan.FromMilliseconds(300) });
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        Assert.Null(connection.Status.Problem);

        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("C:/A", result.Error.Message);
        Assert.Contains("[AI Bridge]", result.Error.Hint);
        Assert.NotNull(connection.Status.Problem);

        _editor.Open();
        await WaitForAsync(() => connection.Status is { State: EditorState.Ready, Problem: null });

        // The time of the first reload does not count for the next one.
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        Assert.Null(connection.Status.Problem);
    }

    [Fact]
    public async Task Refused_token_is_tried_again_only_when_the_file_has_a_new_one()
    {
        _editor.Refusal = new ErrorInfo { Code = ErrorCodes.AccessDenied, Message = "wrong token" };
        var connection = Connect();
        await _editor.WaitForAsync<HelloMessage>();
        await WaitForLooksAsync(5);
        Assert.Equal(1, _editor.Hellos);

        _editor.Refusal = null;
        _editor.Disconnect();
        _editor.Open();

        await WaitForAsync(() => connection.Status.State == EditorState.Ready);
    }

    [Fact]
    public async Task Editor_that_does_not_answer_pings_is_connected_again()
    {
        _editor.AnswersPings = false;
        Connect(new ConnectionOptions { ScanInterval = Short, PingInterval = TimeSpan.FromMilliseconds(50) });

        await WaitForAsync(() => _editor.Hellos >= 2);
    }

    [Fact]
    public async Task Command_that_a_frozen_editor_does_not_take_is_reported_as_not_executed_and_not_sent_again()
    {
        var connection = Connect(new ConnectionOptions
        {
            ScanInterval = Short,
            PingInterval = TimeSpan.FromMilliseconds(50),
            HandshakeTimeout = TimeSpan.FromMilliseconds(300),
            NotReceivedRecheck = TimeSpan.FromMilliseconds(50)
        });
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        _editor.Freeze();

        var call = connection.CallAsync("t", Large(20), null, default);
        await WaitForAsync(() => connection.Status.State is EditorState.Disconnected or EditorState.Connecting);
        Assert.False(call.IsCompleted);
        _editor.Thaw();

        var result = await call.WaitAsync(Limit);
        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("not executed", result.Error.Message);
        Assert.Empty(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Command_that_is_being_sent_can_be_cancelled()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        await connection.RefreshAsync(Limit, default);
        _editor.Freeze();
        using var cancellation = new CancellationTokenSource();
        var first = connection.CallAsync("first", Large(20), null, cancellation.Token);
        var second = connection.CallAsync("second", [], null, cancellation.Token);
        // The write of the first one has begun when its call returns, and the second one waits behind it.
        Assert.Equal(2, connection.Status.Calls.Count);

        // The question about the state does not wait for the write either.
        await connection.RefreshAsync(TimeSpan.FromMilliseconds(100), default).WaitAsync(TimeSpan.FromSeconds(3));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(3)));
        _editor.Thaw();

        // The frame that was begun is completed, and the cancellation follows it.
        var sent = await _editor.WaitForAsync<CallMessage>();
        Assert.Equal("first", sent.Tool);
        await _editor.WaitForAsync<CancelMessage>(c => c.RequestId == sent.RequestId);
        await connection.RefreshAsync(Limit, default);
        Assert.Single(_editor.Received<CallMessage>());
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Large_command_that_the_editor_reads_slowly_does_not_look_like_a_failure()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var interval = TimeSpan.FromMilliseconds(200);
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, PingInterval = interval });
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.ReadPause = TimeSpan.FromMilliseconds(15);
        var clock = Stopwatch.StartNew();

        var result = await connection.CallAsync("t", Large(10), null, default).WaitAsync(Limit * 3);

        Assert.True(result.Ok);
        Assert.True(clock.Elapsed > interval * 8, "The test is about a transfer longer than the patience of the server.");
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Large_answer_that_comes_slowly_does_not_look_like_a_failure()
    {
        var interval = TimeSpan.FromMilliseconds(100);
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, PingInterval = interval });
        var call = connection.CallAsync("t", [], null, default);
        var sent = await _editor.WaitForAsync<CallMessage>();
        // The answers to pings wait behind the large one.
        _editor.AnswersPings = false;
        await Task.Delay(50);

        foreach (var part in FrameCodec.Encode(FakeEditor.Ok(sent.RequestId, Large(1))).Chunk(32 * 1024))
        {
            _editor.SendBytes(part);
            await Task.Delay(50);
        }

        _editor.AnswersPings = true;
        Assert.True((await call.WaitAsync(Limit)).Ok);
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Link_that_fails_in_a_write_while_nothing_is_read_is_given_up()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        using var reader = await HoldReaderAsync(connection);

        _editor.ResetClients();
        for (var i = 0; i < 3; i++)
        {
            await connection.RefreshAsync(TimeSpan.FromMilliseconds(100), default);
        }

        _editor.Quit();
        reader.Release();

        await AssertRefusedAtOnceAsync(connection);
    }

    [Fact]
    public async Task Link_is_given_up_after_an_unexpected_error_too()
    {
        var connection = Connect();
        var call = connection.CallAsync(
            "t", [],
            _ =>
            {
                _editor.Quit();
                throw new InvalidOperationException("a mistake in the program");
            },
            default);
        var sent = await _editor.WaitForAsync<CallMessage>();

        _editor.Send(new ProgressMessage { RequestId = sent.RequestId, Value = 0.5f });

        Assert.Equal(ErrorCodes.OutcomeUnknown, (await call.WaitAsync(Limit)).Error!.Code);
        await AssertRefusedAtOnceAsync(connection);
    }

    [Fact]
    public async Task Command_is_not_given_to_a_link_that_has_failed_for_another_one()
    {
        _editor.OnQuery = _ => null;
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        using var reader = await HoldReaderAsync(connection);
        _editor.ResetClients();
        _ = connection.CallAsync("first", [], null, default);
        await WaitForAsync(() => connection.Status.State == EditorState.Disconnected);

        var second = connection.CallAsync("second", [], null, default);
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        reader.Release();

        Assert.True((await second.WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Link_without_answers_to_pings_takes_no_more_commands()
    {
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, PingInterval = TimeSpan.FromMilliseconds(50) });
        await _editor.WaitForAsync<ListToolsMessage>();
        using var reader = await HoldReaderAsync(connection);

        await WaitForAsync(() => connection.Status.State == EditorState.Disconnected);
        var call = connection.CallAsync("t", [], null, default);
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        reader.Release();

        Assert.True((await call.WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Cancellation_that_a_broken_link_has_not_taken_is_sent_over_the_next_one()
    {
        var connection = Connect();
        using var cancellation = new CancellationTokenSource();
        var call = connection.CallAsync("t", [], null, cancellation.Token);
        var sent = await _editor.WaitForAsync<CallMessage>();
        using var reader = await HoldReaderAsync(connection);
        _editor.ResetClients();

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        reader.Release();

        Assert.Equal(sent.RequestId, (await _editor.WaitForAsync<CancelMessage>()).RequestId);
    }

    [Fact]
    public async Task Cancellation_during_a_reload_is_sent_over_the_next_link_too()
    {
        var connection = Connect();
        using var cancellation = new CancellationTokenSource();
        var call = connection.CallAsync("t", [], null, cancellation.Token);
        var sent = await _editor.WaitForAsync<CallMessage>();
        _editor.Send(new EventMessage { Type = EventTypes.StateChanged, State = EditorState.Reloading });
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        // The editor may have cleared its commands already and drop this one.
        await _editor.WaitForAsync<CancelMessage>();
        _editor.BeginReload();
        _editor.Open();

        await WaitForAsync(() => _editor.Received<CancelMessage>().Count == 2);
        Assert.All(_editor.Received<CancelMessage>(), c => Assert.Equal(sent.RequestId, c.RequestId));
        Assert.Equal(2, _editor.Hellos);
    }

    [Fact]
    public async Task Announcement_of_new_tools_makes_the_server_ask_for_them()
    {
        var lists = new ConcurrentQueue<string>();
        _editor.Tools = [FakeEditor.Tool("old")];
        _editor.Open();
        var connection = Start(received: tools => lists.Enqueue(string.Join(",", tools.Select(t => t.Name))));
        await WaitForAsync(() => lists.Count == 1);

        _editor.Tools = [FakeEditor.Tool("old"), FakeEditor.Tool("new")];
        _editor.Send(new EventMessage { Type = EventTypes.ToolsChanged });
        await WaitForAsync(() => lists.Count == 2);

        Assert.Equal(["old", "old,new"], lists);
        Assert.Equal(1, _editor.Hellos);
        Assert.Equal(EditorState.Ready, connection.Status.State);
    }

    [Fact]
    public async Task Failure_to_take_over_the_tools_does_not_break_the_connection()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        _editor.Open();
        var failed = 0;
        var connection = Start(received: _ =>
        {
            failed++;
            throw new InvalidOperationException("a mistake in the program");
        });

        // The server reads the answer after the list.
        await _editor.WaitForAsync<ListToolsMessage>();
        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
        Assert.Equal(1, failed);
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Too_large_frame_ends_the_connection_and_the_next_one_works()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();

        _editor.SendBytes(BitConverter.GetBytes(ProtocolConstants.MaxFrameBytes + 1));
        await WaitForAsync(() => _editor.Hellos == 2);

        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task State_follows_events_and_pings()
    {
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, PingInterval = TimeSpan.FromMilliseconds(50) });
        await _editor.WaitForAsync<ListToolsMessage>();

        _editor.State = EditorState.PlayMode;
        _editor.MainThreadLagMs = 7000;

        await WaitForAsync(() => connection.Status is { State: EditorState.PlayMode, MainThreadLagMs: 7000 });
    }

    [Fact]
    public async Task Message_that_cannot_be_understood_does_not_break_the_connection()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();

        _editor.SendBytes([3, 0, 0, 0, (byte)'{', (byte)'x', (byte)'}']);

        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Too_large_arguments_are_refused_without_sending()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        var large = new JObject { ["text"] = new string('x', ProtocolConstants.MaxFrameBytes) };

        var result = await connection.CallAsync("t", large, null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.InvalidArguments, result.Error!.Code);
        Assert.True((await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Question_about_a_command_is_asked_again_after_a_reload()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        _editor.OnQuery = q => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.Running };

        var question = connection.QueryAsync("r1", default);
        _editor.Open();

        Assert.Equal(CommandStatus.Running, (await question.WaitAsync(Limit)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Question_that_a_reload_has_cut_off_is_asked_again(bool cancel)
    {
        _editor.OnQuery = _ => null;
        var connection = Connect();
        var question = cancel ? connection.CancelAsync("r1", default) : connection.QueryAsync("r1", default);
        await _editor.WaitForAsync<QueryMessage>();
        Assert.False(question.IsCompleted);

        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        _editor.OnQuery = q => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.Running };
        _editor.Open();

        Assert.Equal(CommandStatus.Running, (await question.WaitAsync(Limit)).Status);
        Assert.Equal(["r1", "r1"], _editor.Received<QueryMessage>().Select(q => q.RequestId));
        Assert.Equal(cancel ? ["r1", "r1"] : [], _editor.Received<CancelMessage>().Select(c => c.RequestId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Question_interrupted_by_a_selection_does_not_say_that_the_command_was_not_executed(bool cancel)
    {
        _editor.OnQuery = _ => null;
        var connection = Connect();
        var question = cancel ? connection.CancelAsync("r1", default) : connection.QueryAsync("r1", default);
        await _editor.WaitForAsync<QueryMessage>();
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B").Open();

        connection.Select("b");
        var error = await Assert.ThrowsAsync<BridgeException>(() => question.WaitAsync(Limit));
        await connection.WaitUntilConnectedAsync(Limit, default);
        await connection.RefreshAsync(Limit, default);

        Assert.Equal(ErrorCodes.EditorNotConnected, error.Error.Code);
        Assert.Contains("is not known", error.Error.Message);
        Assert.DoesNotContain("not executed", error.Error.Message);
        Assert.Contains("get_operation", error.Error.Hint);
        Assert.Empty(other.Received<QueryMessage>());
    }

    [Fact]
    public async Task Question_to_an_editor_that_does_not_come_back_does_not_say_that_the_command_was_not_executed()
    {
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, ReconnectTimeout = TimeSpan.FromMilliseconds(200) });
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);

        var error = await Assert.ThrowsAsync<BridgeException>(() => connection.QueryAsync("r1", default).WaitAsync(Limit));

        Assert.Equal(ErrorCodes.EditorNotConnected, error.Error.Code);
        Assert.Contains("is not known", error.Error.Message);
        Assert.DoesNotContain("not executed", error.Error.Message);
    }

    [Fact]
    public async Task Question_that_is_never_answered_ends_with_a_timeout()
    {
        _editor.OnQuery = _ => null;
        var connection = Connect(new ConnectionOptions { ScanInterval = Short, QueryTimeout = TimeSpan.FromMilliseconds(200) });

        var error = await Assert.ThrowsAsync<BridgeException>(() => connection.QueryAsync("r1", default).WaitAsync(Limit));

        Assert.Equal(ErrorCodes.Timeout, error.Error.Code);
        Assert.Single(_editor.Received<QueryMessage>());

        // The connection itself is fine.
        _editor.OnQuery = q => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.Running };
        Assert.Equal(CommandStatus.Running, (await connection.QueryAsync("r1", default).WaitAsync(Limit)).Status);
        Assert.Equal(1, _editor.Hellos);
    }

    [Fact]
    public async Task Command_whose_fate_the_editor_does_not_tell_has_an_unknown_outcome()
    {
        _editor.OnQuery = _ => null;
        var call = await CallAndReloadAsync(new ConnectionOptions
        {
            ScanInterval = Short,
            QueryTimeout = TimeSpan.FromMilliseconds(100),
            CallTimeout = TimeSpan.FromSeconds(1),
            AnswerGrace = TimeSpan.FromMilliseconds(100)
        });

        var result = await call.WaitAsync(Limit);

        Assert.Equal(ErrorCodes.OutcomeUnknown, result.Error!.Code);
        Assert.Single(_editor.Received<QueryMessage>());
        Assert.Single(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task One_of_two_editors_is_used_after_the_selection()
    {
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B") { OnCall = c => FakeEditor.Ok(c.RequestId, "b") }.Open();
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId, "a");
        var connection = Connect();

        var refused = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);
        connection.Select("b");
        var fromOther = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);
        connection.Select("a");
        var fromFirst = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Contains("select_unity_instance", refused.Error!.Hint);
        Assert.Equal("b", (string?)fromOther.Data);
        Assert.Equal("a", (string?)fromFirst.Data);
        Assert.Throws<BridgeException>(() => connection.Select("unknown"));
    }

    [Fact]
    public async Task Selection_of_the_editor_in_use_changes_nothing()
    {
        var connection = Connect();
        var call = connection.CallAsync("t", [], null, default);
        var sent = await _editor.WaitForAsync<CallMessage>();

        connection.Select("a");

        Assert.Equal(EditorState.Ready, connection.Status.State);
        await connection.RefreshAsync(Limit, default);
        Assert.False(call.IsCompleted);
        _editor.Send(FakeEditor.Ok(sent.RequestId, 5));
        Assert.Equal(5, (int)(await call.WaitAsync(Limit)).Data!);
        Assert.Equal(1, _editor.Hellos);
        Assert.Empty(_editor.Received<QueryMessage>());
    }

    [Fact]
    public async Task Selection_of_the_editor_in_use_does_not_end_a_command_that_waits_for_it()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId);
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        var call = connection.CallAsync("t", [], null, default);

        connection.Select("a");
        _editor.Open();

        Assert.True((await call.WaitAsync(Limit)).Ok);
    }

    [Fact]
    public async Task Editor_that_was_replaced_by_another_one_during_the_handshake_is_not_used()
    {
        _editor.OnCall = c => FakeEditor.Ok(c.RequestId, "a");
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B") { OnCall = c => FakeEditor.Ok(c.RequestId, "b") }.Open();
        _editor.OnHello = () => connection.Select("b");

        _editor.DropClients();
        await other.WaitForAsync<ListToolsMessage>().WaitAsync(Limit);

        Assert.Equal("b", (string?)(await connection.CallAsync("t", [], null, default).WaitAsync(Limit)).Data);
        Assert.Equal("b", connection.Status.Target!.InstanceId);
        Assert.Equal(2, _editor.Hellos);
        Assert.Single(_editor.Received<ListToolsMessage>());
    }

    [Fact]
    public async Task Tools_that_come_after_the_selection_of_another_editor_are_not_taken_over()
    {
        var lists = new ConcurrentQueue<string>();
        EditorConnection? connection = null;
        _editor.Tools = [FakeEditor.Tool("of_a")];
        _editor.Open();
        connection = Start(received: tools =>
        {
            var name = tools.Single().Name;
            lists.Enqueue(name);
            if (name == "selects_b")
            {
                connection!.Select("b");
            }
        });
        await WaitForAsync(() => lists.Count == 1);
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B") { Tools = [FakeEditor.Tool("of_b")] }.Open();

        // In one piece, so that the server has the second list already when it handles the first one.
        _editor.SendBytes(
        [
            .. FrameCodec.Encode(new ToolListMessage { Tools = [FakeEditor.Tool("selects_b")] }),
            .. FrameCodec.Encode(new ToolListMessage { Tools = [FakeEditor.Tool("too_late")] })
        ]);

        await WaitForAsync(() => lists.Contains("of_b"));
        Assert.Equal(["of_a", "selects_b", "of_b"], lists);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_that_has_not_reached_its_editor_does_not_go_to_the_selected_one(bool isBeingSent)
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        await connection.RefreshAsync(Limit, default);
        using var cancellation = new CancellationTokenSource();
        Task call;
        if (isBeingSent)
        {
            // The cancellation waits behind the command, which the editor does not take.
            _editor.Freeze();
            call = connection.CallAsync("t", Large(20), null, cancellation.Token);
        }
        else
        {
            call = connection.CallAsync("t", [], null, cancellation.Token);
            await _editor.WaitForAsync<CallMessage>();
            _editor.BeginReload();
            await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        }

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(Limit));
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B").Open();
        connection.Select("b");
        await other.WaitForAsync<ListToolsMessage>();

        // What was put off for the next link would come now.
        other.DropClients();
        await WaitForAsync(() => other.Received<ListToolsMessage>().Count == 2);
        await connection.RefreshAsync(Limit, default);
        Assert.Empty(other.Received<CancelMessage>());
    }

    [Fact]
    public async Task Selection_of_another_editor_ends_the_commands_of_the_first_one()
    {
        var connection = Connect();
        var call = connection.CallAsync("t", [], null, default);
        await _editor.WaitForAsync<CallMessage>();
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B").Open();

        connection.Select("b");

        Assert.Equal(ErrorCodes.OutcomeUnknown, (await call.WaitAsync(Limit)).Error!.Code);
        await other.WaitForAsync<ListToolsMessage>();
        Assert.Empty(other.Received<QueryMessage>());
    }

    [Fact]
    public async Task Command_that_waits_for_a_reloading_editor_does_not_go_to_the_selected_one()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => connection.Status.State == EditorState.Reloading);
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B") { OnCall = c => FakeEditor.Ok(c.RequestId) }.Open();
        var call = connection.CallAsync("t", [], null, default);
        Assert.False(call.IsCompleted);

        connection.Select("b");
        var result = await call.WaitAsync(Limit);
        await connection.WaitUntilConnectedAsync(Limit, default);
        // Answered after everything that was sent before it.
        await connection.RefreshAsync(Limit, default);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("not executed", result.Error.Message);
        Assert.Empty(other.Received<CallMessage>());
        Assert.Empty(_editor.Received<CallMessage>());
    }

    [Fact]
    public async Task Another_editor_is_not_used_silently_when_the_first_one_is_closed()
    {
        var connection = Connect();
        await _editor.WaitForAsync<ListToolsMessage>();
        await using var other = new FakeEditor(_directory.Sub("instances"), "b", "C:/B").Open();

        _editor.Quit();
        await WaitForAsync(() => connection.Status.Problem != null);
        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);

        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
        Assert.Contains("b - C:/B", result.Error.Hint);
        Assert.Equal(0, other.Hellos);
    }

    private static TimeSpan Short => TimeSpan.FromMilliseconds(20);

    // More than the system keeps for a peer that does not read.
    private static JObject Large(int megabytes)
    {
        return new JObject { ["text"] = new string('x', megabytes * 1024 * 1024) };
    }

    private EditorConnection Connect(ConnectionOptions? options = null)
    {
        _editor.Open();
        return Start(options);
    }

    private EditorConnection Start(ConnectionOptions? options = null, Action<IReadOnlyList<ToolDescriptor>>? received = null)
    {
        var locator = new InstanceLocator(
            _directory.Sub("instances"), _directory.Path, _ => IsRunning(), NullLogger<InstanceLocator>.Instance);
        options ??= new ConnectionOptions { ScanInterval = Short, NotReceivedRecheck = TimeSpan.FromMilliseconds(50) };
        _connection = new EditorConnection(locator, options, NullLogger<EditorConnection>.Instance);
        if (received != null)
        {
            _connection.ToolsReceived += (_, tools) => received(tools);
        }

        _connection.Start();
        return _connection;
    }

    private bool IsRunning()
    {
        Interlocked.Increment(ref _looks);
        return Interlocked.Decrement(ref _missing) < 0;
    }

    // Until the server has had so many more chances to do what it must not do.
    private async Task WaitForLooksAsync(int count)
    {
        var enough = Volatile.Read(ref _looks) + count;
        await WaitForAsync(() => Volatile.Read(ref _looks) >= enough);
    }

    private static async Task AssertRefusedAtOnceAsync(EditorConnection connection)
    {
        await WaitForAsync(() => connection.Status.Problem != null);
        var result = await connection.CallAsync("t", [], null, default).WaitAsync(Limit);
        Assert.Equal(ErrorCodes.EditorNotConnected, result.Error!.Code);
    }

    // Keeps the server in the handling of a message, so that only writes can notice the end of the link.
    private async Task<ReaderHold> HoldReaderAsync(EditorConnection connection)
    {
        // The list that the server has asked for itself must not be taken for the one sent here.
        await connection.RefreshAsync(Limit, default);
        var hold = new ReaderHold();
        connection.ToolsReceived += (_, _) => hold.Enter();
        _editor.Send(new ToolListMessage());
        await hold.Entered.WaitAsync(Limit);
        return hold;
    }

    // The editor gets the command and goes away before it answers.
    private async Task<Task<ResultMessage>> CallAndReloadAsync(ConnectionOptions? options = null)
    {
        var call = Connect(options).CallAsync("t", [], null, default);
        await _editor.WaitForAsync<CallMessage>();
        _editor.BeginReload();
        await WaitForAsync(() => _connection!.Status.State == EditorState.Reloading);
        _editor.Open();
        return call;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var limit = DateTime.UtcNow + Limit;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "The expected state has not come.");
            await Task.Delay(10);
        }
    }

    private sealed class ReaderHold : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new();

        public Task Entered => _entered.Task;

        public void Enter()
        {
            _entered.TrySetResult();
            _released.Task.Wait();
        }

        public void Release()
        {
            _released.TrySetResult();
        }

        public void Dispose()
        {
            Release();
        }
    }
}
