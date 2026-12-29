using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Playwarden.Protocol;

namespace Playwarden.Server.Connection;

/// <summary>
/// The connection with the editor in use. Finds the editor, comes back to it after every script reload
/// and finds out what has become of the commands in the meantime.
/// </summary>
/// <remarks>
/// A command is sent at most once. Until it is sent, it waits for the editor; after that only its fate
/// is asked for, because nothing else tells whether it was executed.
/// </remarks>
internal sealed partial class EditorConnection : IAsyncDisposable
{
    private const int MaxUnansweredPings = 3;

    // The instance file is missing for an instant while the editor replaces it.
    private static readonly TimeSpan AbsenceRecheck = TimeSpan.FromMilliseconds(100);

    private readonly InstanceLocator _locator;
    private readonly ConnectionOptions _options;
    private readonly ILogger _logger;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly PendingCalls _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _rescan = new(0);
    private Task _running = Task.CompletedTask;

    // Guards the fields below and PendingCall.SentOn.
    private readonly Lock _gate = new();
    private TaskCompletionSource _changed = NewSignal();
    private TaskCompletionSource _pong = NewSignal();
    private EditorLink? _link;
    private EditorState _state = EditorState.Disconnected;
    private long _mainThreadLagMs;

    // The editor that was entered last or selected. It stays in use when it is closed.
    private InstanceInfo? _target;

    // Grows when another editor is selected.
    private int _selection;

    // Why there is no point in waiting for the editor.
    private ErrorInfo? _problem;

    // Commands that were cancelled when there was nobody to tell, or perhaps nobody who listened.
    private readonly List<string> _cancelLater = [];

    public EditorConnection(InstanceLocator locator, ConnectionOptions options, ILogger<EditorConnection> logger)
    {
        _locator = locator;
        _options = options;
        _logger = logger;
    }

    /// <summary>Raised after every handshake, on a background thread.</summary>
    public event Action<InstanceInfo, IReadOnlyList<ToolDescriptor>>? ToolsReceived;

    public ConnectionStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new ConnectionStatus(_state, _target, _mainThreadLagMs, _problem, _pending.GetSent());
            }
        }
    }

    public void Start()
    {
        _running = Task.Run(() => RunAsync(_stopping.Token));
    }

    /// <summary>Executes a tool in the editor. Failures also come as a result.</summary>
    /// <param name="progress">Called on the thread that reads messages, must not block.</param>
    /// <param name="dryRun">The editor reverts what the tool does before it answers.</param>
    /// <param name="timeout">The time limit that the editor gets; null for the usual one.</param>
    public async Task<ResultMessage> CallAsync(
        string tool, JObject args, Action<ProgressMessage>? progress, CancellationToken cancellationToken, bool dryRun = false, TimeSpan? timeout = null)
    {
        var call = _pending.Add(tool, progress);
        var limit = timeout ?? _options.CallTimeout;
        try
        {
            await SendAsync(call, args, dryRun, limit, cancellationToken);
            await call.Result.WaitAsync(limit + _options.AnswerGrace, cancellationToken);
        }
        catch (BridgeException e)
        {
            call.Fail(e.Error.Code, e.Error.Message, e.Error.Hint);
        }
        catch (TimeoutException)
        {
            call.Fail(
                ErrorCodes.OutcomeUnknown,
                $"The editor has not reported the result of '{tool}' in {call.Elapsed.TotalSeconds:0} s. It may have been executed or be still running.",
                DoNotRepeat(call));
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation(
                "Request {RequestId} ({Tool}) is cancelled by the client after {Elapsed} ms", call.RequestId, tool, Ms(call));
            TellCancelled(call);
            throw;
        }
        finally
        {
            _pending.Remove(call);
        }

        var result = await call.Result;
        _logger.LogInformation(
            "Request {RequestId} ({Tool}), instance {InstanceId}: {Outcome} in {Elapsed} ms",
            call.RequestId, tool, Status.Target?.InstanceId, result.Ok ? "ok" : result.Error?.Code, Ms(call));
        return result;
    }

    /// <summary>Asks the editor what has become of a command, also of one from another session.</summary>
    /// <exception cref="BridgeException">The editor cannot be asked.</exception>
    public Task<QueryResultMessage> QueryAsync(string requestId, CancellationToken cancellationToken)
    {
        return WithLinkAsync(link => AskAsync(link, requestId, cancellationToken), cancellationToken);
    }

    /// <summary>Asks the editor to stop a command.</summary>
    /// <returns>What has become of it right after that.</returns>
    /// <exception cref="BridgeException">The editor cannot be asked.</exception>
    public Task<QueryResultMessage> CancelAsync(string requestId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Request {RequestId} is cancelled by cancel_operation", requestId);
        return WithLinkAsync(
            async link =>
            {
                await link.SendAsync(new CancelMessage { RequestId = requestId }, cancellationToken);
                return await AskAsync(link, requestId, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>Uses another editor from now on.</summary>
    /// <exception cref="BridgeException">There is no such editor.</exception>
    public void Select(string instanceId)
    {
        var running = _locator.FindRunning();
        var selected = running.FirstOrDefault(i => i.InstanceId == instanceId)
                       ?? throw new BridgeException(
                           ErrorCodes.InvalidArguments,
                           $"There is no open editor with the id '{instanceId}'.",
                           running.Count == 0
                               ? "No Unity editor with the bridge is open."
                               : "Open editors: " + string.Join("; ", running.Select(i => $"{i.InstanceId} - {i.ProjectPath}")) + ".");
        EditorLink? old;
        IReadOnlyList<PendingCall> left;
        lock (_gate)
        {
            if (_target?.InstanceId == instanceId)
            {
                // Another process under the same id: the project has been started again. What is known about the closed editor must not end a wait for this one.
                if (_target.Pid != selected.Pid && _problem != null)
                {
                    _problem = null;
                    SetState(EditorState.Connecting);
                    _rescan.Release();
                }

                return;
            }

            _logger.LogInformation(
                "Editor {InstanceId} ({ProjectPath}) is selected instead of {Old}", instanceId, selected.ProjectPath, _target?.InstanceId);
            old = _link;
            left = _pending.GetSent();
            _link = null;
            _target = selected;
            _selection++;
            _problem = null;
            _cancelLater.Clear();
            SetState(EditorState.Connecting);

            // Under the lock: the link to the selected editor must not find them unfinished and ask it about them.
            foreach (var call in left)
            {
                call.Fail(
                    ErrorCodes.OutcomeUnknown,
                    $"Another editor was selected before '{call.Tool}' has answered.",
                    $"Select the first editor again and ask for the result with get_operation, request {call.RequestId}.");
            }
        }

        old?.Dispose();
        _rescan.Release();
    }

    /// <summary>Waits until the editor can take commands.</summary>
    /// <exception cref="BridgeException">It cannot.</exception>
    public async Task WaitUntilConnectedAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await WaitForLinkAsync(DateTime.UtcNow + timeout, GetSelection(), cancellationToken);
    }

    /// <summary>Asks the editor for its state now instead of using the one of the last ping.</summary>
    public async Task RefreshAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        EditorLink? link;
        Task pong;
        lock (_gate)
        {
            link = _link;
            pong = _pong.Task;
        }

        if (link == null)
        {
            return;
        }

        try
        {
            // The limit includes the write: it waits for a large message before it.
            await PingAsync().WaitAsync(timeout, cancellationToken);
        }
        catch (Exception e) when (EditorLink.IsFailure(e))
        {
            _logger.LogDebug("The editor has not answered a ping: {Error}", e.Message);
        }

        async Task PingAsync()
        {
            await link.SendAsync(new PingMessage(), cancellationToken);
            await pong;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _running;
    }

    // ---- Finding the editor ----

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        Refused? refused = null;
        Reload? reload = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var (target, selection) = GetTarget();
                var choice = _locator.Choose(target);
                if (choice.Problem != null && !HasProblem())
                {
                    await Task.Delay(AbsenceRecheck, cancellationToken);
                    choice = _locator.Choose(target);
                }

                if (choice.Instance is not { Port: 0 })
                {
                    reload = null;
                }

                if (choice.Instance is not { } instance)
                {
                    SetProblem(choice.Problem!, selection);
                }
                else if (instance.Port == 0)
                {
                    if (reload?.InstanceId != instance.InstanceId || reload.Pid != instance.Pid)
                    {
                        reload = new Reload(instance.InstanceId, instance.Pid, Stopwatch.StartNew());
                    }

                    if (reload.Clock.Elapsed < _options.ReloadTimeout)
                    {
                        SetWaiting(EditorState.Reloading, selection);
                    }
                    else
                    {
                        SetProblem(DescribeLongReload(instance), selection);
                    }
                }
                else if (refused?.Token == instance.Token && !refused.MayTryAgain)
                {
                    // Once more, because a selection in between has cleared it.
                    if (refused.Error.Code != ErrorCodes.AccessDenied)
                    {
                        SetProblem(refused.Error, selection);
                    }
                }
                else
                {
                    SetWaiting(EditorState.Connecting, selection);
                    var clock = Stopwatch.StartNew();
                    var (entered, refusal) = await ConnectAsync(instance, selection, cancellationToken);
                    if (refusal != null)
                    {
                        var pause = refused?.Token == instance.Token ? refused.Pause * 2 : _options.RefusalPause;
                        refused = new Refused(
                            instance.Token, refusal, pause < _options.MaxRefusalPause ? pause : _options.MaxRefusalPause, Stopwatch.StartNew());
                        if (refusal.Code != ErrorCodes.AccessDenied)
                        {
                            SetProblem(refusal, selection);
                        }
                    }
                    else if (entered)
                    {
                        refused = null;
                    }

                    if (entered && clock.Elapsed > _options.ScanInterval)
                    {
                        // Look at once why the link has ended. Not when it ends again and again.
                        continue;
                    }
                }

                await _rescan.WaitAsync(_options.ScanInterval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Without this loop the server would never find an editor again.
                _logger.LogError(e, "Looking for the editor failed");
                await Task.Delay(_options.ScanInterval, CancellationToken.None);
            }
        }
    }

    private ErrorInfo DescribeLongReload(InstanceInfo instance)
    {
        return new ErrorInfo
        {
            Code = ErrorCodes.EditorNotConnected,
            Message = $"The editor of {instance.ProjectPath} is open, but its bridge has not started for more than "
                      + $"{_options.ReloadTimeout.TotalMinutes:0.#} min after a script reload.",
            Hint = "Ask the user to look at the Unity console for errors, above all those that start with [Playwarden], and at the "
                   + "editor itself: a long import or a modal window may hold it. Commands work again as soon as the bridge starts."
        };
    }

    // Returns after the link has ended.
    private async Task<(bool Entered, ErrorInfo? Refusal)> ConnectAsync(
        InstanceInfo instance, int selection, CancellationToken cancellationToken)
    {
        EditorLink link;
        try
        {
            link = await EditorLink.ConnectAsync(instance, _sessionId, _options.HandshakeTimeout, cancellationToken);
        }
        catch (BridgeException e)
        {
            _logger.LogWarning(
                "Editor {InstanceId} has refused the connection: {Code} {Message}", instance.InstanceId, e.Error.Code, e.Error.Message);
            return (false, ExplainMismatch(e.Error));
        }
        catch (Exception e) when (EditorLink.IsFailure(e))
        {
            _logger.LogDebug(
                "Editor {InstanceId} cannot be reached on port {Port}: {Error}", instance.InstanceId, instance.Port, e.Message);
            return (false, null);
        }

        using (link)
        {
            List<string> cancelled;
            IReadOnlyList<PendingCall> unfinished;
            lock (_gate)
            {
                if (_selection != selection)
                {
                    return (true, null);
                }

                _link = link;
                _target = instance;
                _problem = null;
                _mainThreadLagMs = 0;
                SetState(link.Welcome.State);
                unfinished = _pending.GetSent();
                cancelled = [.. _cancelLater];
                _cancelLater.Clear();
            }

            var background = Task.CompletedTask;
            var reason = "an unexpected error";
            try
            {
                _logger.LogInformation(
                    "Connected to editor {InstanceId} ({ProjectPath}), Unity {UnityVersion}, port {Port}, editor session {EditorSessionId}, state {State}. Commands without a result: {Unfinished}",
                    instance.InstanceId, instance.ProjectPath, link.Welcome.UnityVersion, instance.Port,
                    link.Welcome.EditorSessionId, link.Welcome.State, unfinished.Count);

                background = Task.WhenAll(
                    unfinished.Select(c => FindOutAsync(link, c))
                        .Concat(cancelled.Select(id => SendCancelAsync(link, id)))
                        .Append(KeepAliveAsync(link)));
                reason = await ReadAsync(link, cancellationToken);
            }
            finally
            {
                // Whatever has happened: commands would go on using a link that nobody reads.
                Detach(link);
                _pending.FailQueries("The connection with the editor is lost.");
                await background;
                _logger.LogInformation("Disconnected from editor {InstanceId}: {Reason}", instance.InstanceId, reason);
            }

            return (true, null);
        }
    }

    // A package from before version 2 of the protocol names only the versions, not the side that has to be updated.
    private static ErrorInfo ExplainMismatch(ErrorInfo refusal)
    {
        var version = OldEditorVersion().Match(refusal.Message);
        return refusal.Code == ErrorCodes.ProtocolMismatch
               && version.Success && int.Parse(version.Groups[1].Value, CultureInfo.InvariantCulture) < ProtocolConstants.Version
            ? new ErrorInfo
            {
                Code = refusal.Code,
                Message = refusal.Message,
                Hint = "The Unity package com.nonichcreate.playwarden in this project is older than the server: update the package. "
                       + "The two are released together and must have the same version."
            }
            : refusal;
    }

    [GeneratedRegex("^The editor speaks version ([0-9]{1,6}) of the protocol")]
    private static partial Regex OldEditorVersion();

    // ---- Messages of the editor ----

    // Returns the reason why the link has ended.
    private async Task<string> ReadAsync(EditorLink link, CancellationToken cancellationToken)
    {
        try
        {
            await link.SendAsync(new ListToolsMessage());
            while (await link.ReceiveAsync(
                       e => _logger.LogError("A message of the editor is skipped: {Error}", e.Message), cancellationToken) is { } message)
            {
                await HandleAsync(link, message);
            }

            return "the editor closed the connection";
        }
        catch (Exception e) when (EditorLink.IsFailure(e))
        {
            return e.Message;
        }
        catch (OperationCanceledException)
        {
            return "the server stops";
        }
    }

    private async Task HandleAsync(EditorLink link, BridgeMessage message)
    {
        switch (message)
        {
            case ResultMessage result:
                if (!_pending.Complete(result))
                {
                    // The editor also sends the result to those who only asked about a command.
                    _logger.LogDebug("The result of request {RequestId} came when nobody waited for it", result.RequestId);
                }

                break;
            case ProgressMessage progress:
                _pending.Report(progress);
                break;
            case QueryResultMessage answer:
                _pending.CompleteQueries(answer);
                break;
            case PongMessage pong:
                lock (_gate)
                {
                    if (_link == link)
                    {
                        _mainThreadLagMs = pong.MainThreadLagMs;
                        SetState(pong.State);
                    }

                    _pong.TrySetResult();
                    _pong = NewSignal();
                }

                break;
            case EventMessage { Type: EventTypes.StateChanged, State: { } state }:
                lock (_gate)
                {
                    if (_link == link)
                    {
                        SetState(state);
                    }
                }

                break;
            case EventMessage { Type: EventTypes.ToolsChanged }:
                await link.SendAsync(new ListToolsMessage());
                break;
            case ToolListMessage list:
                PublishTools(link, list);
                break;
            default:
                _logger.LogWarning("The server does not handle the message '{Kind}' of the editor", message.Kind);
                break;
        }
    }

    private void PublishTools(EditorLink link, ToolListMessage list)
    {
        lock (_gate)
        {
            if (_link != link)
            {
                // Another editor was selected in the meantime.
                return;
            }
        }

        try
        {
            ToolsReceived?.Invoke(link.Instance, list.Tools);
        }
        catch (Exception e)
        {
            // The connection itself is fine.
            _logger.LogError(e, "The list of {Count} tools was not taken over", list.Tools.Count);
        }
    }

    private async Task KeepAliveAsync(EditorLink link)
    {
        try
        {
            using var timer = new PeriodicTimer(_options.PingInterval);
            while (await timer.WaitForNextTickAsync(link.Closed))
            {
                // The editor answers pings on a network thread, so a long operation does not look like a failure.
                if (link.Ping() > MaxUnansweredPings)
                {
                    _logger.LogWarning("The editor has not answered {Count} pings, connecting again", MaxUnansweredPings);
                    Detach(link);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The reader reports the end of the link.
        }
    }

    // ---- Commands ----

    private async Task SendAsync(PendingCall call, JObject args, bool dryRun, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var message = new CallMessage
        {
            RequestId = call.RequestId,
            Tool = call.Tool,
            Args = args,
            DryRun = dryRun,
            TimeoutMs = (int)timeout.TotalMilliseconds
        };
        var deadline = DateTime.UtcNow + _options.ReconnectTimeout;
        var selection = GetSelection();
        while (true)
        {
            var link = await WaitForLinkAsync(deadline, selection, cancellationToken);
            lock (_gate)
            {
                if (_link != link)
                {
                    continue;
                }

                call.SentOn = link;
            }

            try
            {
                // Cancelling does not stop a write that has begun, only the wait for it. The editor is told afterwards.
                await link.SendAsync(message, cancellationToken).WaitAsync(cancellationToken);
                _logger.LogDebug("Request {RequestId} ({Tool}) is sent", call.RequestId, call.Tool);
            }
            catch (ProtocolException e)
            {
                throw new BridgeException(ErrorCodes.InvalidArguments, $"The arguments are too large. {e.Message} Nothing was changed.");
            }
            catch (Exception e) when (EditorLink.IsFailure(e))
            {
                // It may have arrived all the same. The next link finds that out.
                _logger.LogWarning(
                    "The connection was lost while request {RequestId} ({Tool}) was being sent: {Error}", call.RequestId, call.Tool, e.Message);
                Detach(link);
            }

            return;
        }
    }

    // A command was sent over a link that is gone. The editor knows whether it was executed.
    private async Task FindOutAsync(EditorLink link, PendingCall call)
    {
        try
        {
            var answer = await AskAsync(link, call.RequestId, link.Closed);
            if (answer.Status == CommandStatus.NotReceived)
            {
                // The old connection may still hold the command when the editor has not noticed its end.
                await Task.Delay(_options.NotReceivedRecheck, link.Closed);
                answer = await AskAsync(link, call.RequestId, link.Closed);
            }

            _logger.LogInformation(
                "After the reconnection request {RequestId} ({Tool}) is {Status}", call.RequestId, call.Tool, answer.Status);
            if (answer.Result != null)
            {
                call.Complete(answer.Result);
            }
            else if (answer.Status == CommandStatus.NotReceived)
            {
                call.Fail(
                    ErrorCodes.EditorNotConnected,
                    $"The connection was lost before '{call.Tool}' has reached the editor. It was not executed, nothing was changed.",
                    "Repeat the command.");
            }

            // Otherwise it goes on, and the editor sends the result to this link too.
        }
        catch (Exception e) when (e is OperationCanceledException || EditorLink.IsFailure(e))
        {
            _logger.LogWarning(
                "The fate of request {RequestId} ({Tool}) is not known yet: {Error}", call.RequestId, call.Tool, e.Message);
        }
    }

    private async Task<QueryResultMessage> AskAsync(EditorLink link, string requestId, CancellationToken cancellationToken)
    {
        var answer = _pending.AddQuery(requestId);
        await link.SendAsync(new QueryMessage { RequestId = requestId }, cancellationToken);
        return await answer.WaitAsync(_options.QueryTimeout, cancellationToken);
    }

    // For questions that may be asked again when the link is lost.
    private async Task<QueryResultMessage> WithLinkAsync(
        Func<EditorLink, Task<QueryResultMessage>> ask, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + _options.ReconnectTimeout;
        var selection = GetSelection();
        while (true)
        {
            var link = await WaitForLinkAsync(deadline, selection, cancellationToken, isQuestion: true);
            try
            {
                return await ask(link);
            }
            catch (TimeoutException)
            {
                throw new BridgeException(
                    ErrorCodes.Timeout, "The editor has not answered the question about the command.", "Try again later.");
            }
            catch (Exception e) when (EditorLink.IsFailure(e))
            {
                _logger.LogDebug("A question to the editor is asked again after the reconnection: {Error}", e.Message);
                Detach(link);
            }
        }
    }

    // The reader may not have noticed the failure yet, and the same link must not be used again.
    private void Detach(EditorLink link)
    {
        lock (_gate)
        {
            if (_link == link)
            {
                _link = null;
                SetState(EditorState.Disconnected);
            }
        }

        link.Dispose();
    }

    /// <param name="isQuestion">A question about a command that was sent before: nothing may be said about the fate of that command.</param>
    private async Task<EditorLink> WaitForLinkAsync(
        DateTime deadline, int selection, CancellationToken cancellationToken, bool isQuestion = false)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_selection != selection)
                {
                    throw isQuestion
                        ? new BridgeException(
                            ErrorCodes.EditorNotConnected,
                            "Another editor was selected before the question about the command was answered. What has become of the command is not known.",
                            "Select the first editor again and ask with get_operation. Do not repeat the command before that.")
                        : new BridgeException(
                            ErrorCodes.EditorNotConnected,
                            "Another editor was selected while the command waited. It was not executed.",
                            "Repeat the command if it is meant for the selected editor.");
                }

                if (_link != null && _state is not (EditorState.Reloading or EditorState.ShuttingDown))
                {
                    return _link;
                }

                if (_problem != null)
                {
                    throw new BridgeException(_problem);
                }

                changed = _changed.Task;
            }

            var left = deadline - DateTime.UtcNow;
            try
            {
                await changed.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new BridgeException(
                    ErrorCodes.EditorNotConnected,
                    isQuestion
                        ? "The editor has not become available in time to answer the question about the command. What has become of the command is not known."
                        : "The editor has not become available in time. The command was not executed, nothing was changed.",
                    "It may be reloading scripts, or a modal window may be open in it. Check get_editor_status.");
            }
        }
    }

    private void TellCancelled(PendingCall call)
    {
        EditorLink? link;
        lock (_gate)
        {
            if (call.SentOn == null)
            {
                return;
            }

            link = _link;
            if (link == null || _state == EditorState.Reloading)
            {
                // Also during a reload: the editor may have stopped its commands already and drop the message.
                // One that comes twice does no harm.
                CancelLater(call.RequestId);
            }

            if (link == null)
            {
                return;
            }
        }

        _ = SendCancelAsync(link, call.RequestId);
    }

    private async Task SendCancelAsync(EditorLink link, string requestId)
    {
        while (true)
        {
            try
            {
                await link.SendAsync(new CancelMessage { RequestId = requestId });
                return;
            }
            catch (Exception e) when (EditorLink.IsFailure(e))
            {
                _logger.LogWarning("The editor was not told yet that request {RequestId} is cancelled: {Error}", requestId, e.Message);
            }

            Detach(link);
            lock (_gate)
            {
                if (_target?.InstanceId != link.Instance.InstanceId)
                {
                    // Another editor was selected, and it does not know the command.
                    return;
                }

                if (_link == null)
                {
                    CancelLater(requestId);
                    return;
                }

                link = _link;
            }
        }
    }

    // Needs the lock.
    private void CancelLater(string requestId)
    {
        if (!_cancelLater.Contains(requestId))
        {
            _cancelLater.Add(requestId);
        }
    }

    // ---- State ----

    private (InstanceInfo? Target, int Selection) GetTarget()
    {
        lock (_gate)
        {
            return (_target, _selection);
        }
    }

    private int GetSelection()
    {
        return GetTarget().Selection;
    }

    private bool HasProblem()
    {
        lock (_gate)
        {
            return _problem != null;
        }
    }

    // There is an editor, and it will open its port soon.
    private void SetWaiting(EditorState state, int selection)
    {
        lock (_gate)
        {
            if (_selection == selection)
            {
                _problem = null;
                SetState(state);
            }
        }
    }

    private void SetProblem(ErrorInfo problem, int selection)
    {
        IReadOnlyList<PendingCall> left;
        lock (_gate)
        {
            if (_selection != selection)
            {
                return;
            }

            var known = _problem?.Message == problem.Message;
            // The hint names the editors that are open now.
            _problem = problem;
            if (known)
            {
                return;
            }

            left = _pending.GetSent();
            SetState(EditorState.Disconnected);
            Signal();
        }

        _logger.LogWarning("No editor to work with: {Code} {Message}", problem.Code, problem.Message);
        foreach (var call in left)
        {
            call.Fail(
                ErrorCodes.OutcomeUnknown,
                $"The connection with the editor was lost while '{call.Tool}' was being executed. {problem.Message}",
                DoNotRepeat(call));
        }
    }

    // Needs the lock.
    private void SetState(EditorState state)
    {
        if (_state != state)
        {
            _logger.LogDebug("Editor state: {Old} -> {New}", _state, state);
            _state = state;
        }

        Signal();
    }

    // Needs the lock. Wakes those who wait for a change.
    private void Signal()
    {
        _changed.TrySetResult();
        _changed = NewSignal();
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static string DoNotRepeat(PendingCall call)
    {
        return $"Do not repeat the command. Ask for its result with get_operation, request {call.RequestId}.";
    }

    private static long Ms(PendingCall call)
    {
        return (long)call.Elapsed.TotalMilliseconds;
    }

    // An editor that has no port, and since when.
    private sealed record Reload(string InstanceId, int Pid, Stopwatch Clock);

    // An editor that has refused this server.
    private sealed record Refused(string Token, ErrorInfo Error, TimeSpan Pause, Stopwatch Clock)
    {
        // A wrong token stays wrong. Other reasons may pass, and the protocol does not tell which.
        public bool MayTryAgain => Error.Code != ErrorCodes.AccessDenied && Clock.Elapsed >= Pause;
    }
}

/// <param name="Target">The editor in use, also when it is closed. Null before the first connection.</param>
/// <param name="Problem">Why commands are refused at once; null while the editor is connected or expected back.</param>
/// <param name="Calls">Commands of this server that the editor has not answered yet.</param>
internal sealed record ConnectionStatus(
    EditorState State, InstanceInfo? Target, long MainThreadLagMs, ErrorInfo? Problem, IReadOnlyList<PendingCall> Calls);
