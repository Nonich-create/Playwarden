using System.Diagnostics;
using Playwarden.Protocol;

namespace Playwarden.Server.Connection;

/// <summary>A command whose result has not come yet.</summary>
internal sealed class PendingCall(string requestId, string tool, Action<ProgressMessage>? progress)
{
    // Not inline: the continuation would run on the thread that reads the messages of the editor.
    private readonly TaskCompletionSource<ResultMessage> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public string RequestId => requestId;

    public string Tool => tool;

    public TimeSpan Elapsed => _clock.Elapsed;

    public Task<ResultMessage> Result => _result.Task;

    /// <summary>
    /// Where the command went. From the moment this is set the command may have been executed
    /// and is never sent again. Null before that.
    /// </summary>
    public EditorLink? SentOn { get; set; }

    public void Complete(ResultMessage result)
    {
        _result.TrySetResult(result);
    }

    public void Fail(string code, string message, string? hint = null)
    {
        Complete(new ResultMessage
        {
            RequestId = requestId,
            Error = new ErrorInfo { Code = code, Message = message, Hint = hint }
        });
    }

    public void Report(ProgressMessage message)
    {
        progress?.Invoke(message);
    }
}

/// <summary>Finds who waits for a message of the editor. Any thread.</summary>
internal sealed class PendingCalls
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingCall> _calls = [];
    private readonly Dictionary<string, List<TaskCompletionSource<QueryResultMessage>>> _queries = [];

    public PendingCall Add(string tool, Action<ProgressMessage>? progress)
    {
        // The editor names files after the id, so it is never taken from the agent.
        var call = new PendingCall(Guid.NewGuid().ToString("N"), tool, progress);
        lock (_gate)
        {
            _calls.Add(call.RequestId, call);
        }

        return call;
    }

    public void Remove(PendingCall call)
    {
        lock (_gate)
        {
            _calls.Remove(call.RequestId);
        }
    }

    /// <summary>Commands that the editor has and whose outcome is not known. One that has ended stays in the list until its caller wakes up.</summary>
    public IReadOnlyList<PendingCall> GetSent()
    {
        lock (_gate)
        {
            return _calls.Values.Where(c => c.SentOn != null && !c.Result.IsCompleted).ToList();
        }
    }

    /// <returns>False when nobody waits for this result: the caller was cancelled or has run out of time.</returns>
    public bool Complete(ResultMessage result)
    {
        var call = Find(result.RequestId);
        call?.Complete(result);
        return call != null;
    }

    public void Report(ProgressMessage message)
    {
        Find(message.RequestId)?.Report(message);
    }

    public Task<QueryResultMessage> AddQuery(string requestId)
    {
        var query = new TaskCompletionSource<QueryResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_queries.TryGetValue(requestId, out var same))
            {
                _queries.Add(requestId, same = []);
            }

            same.Add(query);
        }

        return query.Task;
    }

    /// <summary>One answer serves all who ask about the command at the moment.</summary>
    public void CompleteQueries(QueryResultMessage answer)
    {
        List<TaskCompletionSource<QueryResultMessage>>? queries;
        lock (_gate)
        {
            _queries.Remove(answer.RequestId, out queries);
        }

        foreach (var query in queries ?? [])
        {
            query.TrySetResult(answer);
        }
    }

    /// <summary>The link is lost, and the answers will not come.</summary>
    public void FailQueries(string reason)
    {
        List<TaskCompletionSource<QueryResultMessage>> queries;
        lock (_gate)
        {
            queries = _queries.Values.SelectMany(q => q).ToList();
            _queries.Clear();
        }

        foreach (var query in queries)
        {
            query.TrySetException(new IOException(reason));
        }
    }

    private PendingCall? Find(string requestId)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(requestId);
        }
    }
}
