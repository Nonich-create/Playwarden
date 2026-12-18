using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Tests;

/// <summary>
/// An editor as the server sees it: an instance file, a port and messages. Answers the handshake, pings and
/// the list of tools; the test decides about the rest.
/// </summary>
internal sealed class FakeEditor : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly List<BridgeMessage> _received = [];
    private readonly List<TcpClient> _clients = [];
    private readonly string _path;
    private TcpListener? _listener;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _thawed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeEditor(string directory, string instanceId, string projectPath)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, instanceId + ".json");
        _thawed.SetResult();
        InstanceId = instanceId;
        ProjectPath = projectPath;
    }

    public string InstanceId { get; }

    public string ProjectPath { get; }

    public int Pid { get; init; } = 4242;

    public EditorState State { get; set; } = EditorState.Ready;

    public long MainThreadLagMs { get; set; }

    public List<ToolDescriptor> Tools { get; set; } = [];

    /// <summary>Null lets the client in.</summary>
    public ErrorInfo? Refusal { get; set; }

    /// <summary>The editor closes this many connections in answer to "hello", without a word.</summary>
    public int ClosedHandshakes { get; set; }

    /// <summary>The editor leaves this many "hello" without an answer, the connections stay open.</summary>
    public int SilentHandshakes { get; set; }

    /// <summary>Called when "hello" has come, before the answer.</summary>
    public Action? OnHello { get; set; }

    /// <summary>What the editor calls itself in the handshake, when it differs from its file.</summary>
    public string? WelcomeInstanceId { get; set; }

    public bool AnswersPings { get; set; } = true;

    /// <summary>Makes the editor read slowly: the pause before every 64 KB.</summary>
    public TimeSpan ReadPause { get; set; }

    /// <summary>The answer to a command; null when the command gets none.</summary>
    public Func<CallMessage, BridgeMessage?> OnCall { get; set; } = _ => null;

    /// <summary>The answer to a question; null when it gets none.</summary>
    public Func<QueryMessage, QueryResultMessage?> OnQuery { get; set; } =
        q => new QueryResultMessage { RequestId = q.RequestId, Status = CommandStatus.NotReceived };

    /// <summary>How many clients have passed the handshake or were refused.</summary>
    public int Hellos => Received<HelloMessage>().Count;

    public static ToolDescriptor Tool(string name, string access = "SceneWrite", bool destructive = false, params string[] parameters)
    {
        return new ToolDescriptor
        {
            Name = name,
            Description = $"Description of {name}",
            InputSchema = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject(parameters.Select(p => new JProperty(p, new JObject { ["type"] = "string" })))
            },
            Access = access,
            Modes = "Any",
            Destructive = destructive
        };
    }

    public static ResultMessage Ok(string requestId, JToken? data = null)
    {
        return new ResultMessage { RequestId = requestId, Ok = true, Data = data, Persistent = true };
    }

    /// <summary>Opens a new port, as after every domain load.</summary>
    public FakeEditor Open()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        // Not left to the system, which may take megabytes from a client that nobody listens to.
        listener.Server.ReceiveBufferSize = 64 * 1024;
        listener.Start();
        _listener = listener;
        var token = Guid.NewGuid().ToString("N");
        WriteFile(EditorState.Ready, ((IPEndPoint)listener.LocalEndpoint).Port, token);
        _ = AcceptAsync(listener, token);
        return this;
    }

    /// <summary>Goes away for a script reload. <see cref="Open"/> ends it.</summary>
    public void BeginReload()
    {
        WriteFile(EditorState.Reloading, 0, "");
        Disconnect();
    }

    /// <summary>The process stands still: connections are open, but nothing is read. <see cref="Thaw"/> ends it.</summary>
    public void Freeze()
    {
        _thawed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Thaw()
    {
        _thawed.TrySetResult();
    }

    /// <summary>Closes the editor.</summary>
    public void Quit()
    {
        File.Delete(_path);
        Disconnect();
    }

    /// <summary>Breaks the connections and closes the port, the file stays as it is.</summary>
    public void Disconnect()
    {
        _listener?.Stop();
        _listener = null;
        DropClients();
    }

    public void DropClients()
    {
        List<TcpClient> clients;
        lock (_gate)
        {
            clients = [.. _clients];
            _clients.Clear();
        }

        clients.ForEach(c => c.Dispose());
    }

    /// <summary>Breaks the connections so that the next write of the server fails. The port stays open.</summary>
    public void ResetClients()
    {
        lock (_gate)
        {
            foreach (var client in _clients)
            {
                client.Client.LingerState = new LingerOption(true, 0);
                client.Client.Close();
            }

            _clients.Clear();
        }
    }

    public List<T> Received<T>()
        where T : BridgeMessage
    {
        lock (_gate)
        {
            return _received.OfType<T>().ToList();
        }
    }

    /// <summary>Waits for a message, also for one that has come already.</summary>
    public async Task<T> WaitForAsync<T>(Func<T, bool>? condition = null)
        where T : BridgeMessage
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_received.OfType<T>().FirstOrDefault(m => condition?.Invoke(m) ?? true) is { } found)
                {
                    return found;
                }

                changed = _changed.Task;
            }

            await changed.WaitAsync(limit - DateTime.UtcNow);
        }
    }

    /// <summary>Sends to all connected servers.</summary>
    public void Send(BridgeMessage message)
    {
        SendBytes(FrameCodec.Encode(message));
    }

    public void SendBytes(byte[] bytes)
    {
        lock (_gate)
        {
            _clients.ForEach(c => c.GetStream().Write(bytes));
        }
    }

    public ValueTask DisposeAsync()
    {
        Thaw();
        Quit();
        return ValueTask.CompletedTask;
    }

    private void WriteFile(EditorState state, int port, string token)
    {
        var info = new InstanceInfo
        {
            InstanceId = InstanceId,
            ProjectPath = ProjectPath,
            UnityVersion = "6000.3.10f1",
            Pid = Pid,
            Port = port,
            Token = token,
            State = state
        };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(_path + ".tmp", info.ToJson(), new UTF8Encoding(false));
                File.Move(_path + ".tmp", _path, true);
                return;
            }
            catch (Exception e) when (attempt < 50 && e is IOException or UnauthorizedAccessException)
            {
                // The server reads the file at this moment.
                Thread.Sleep(10);
            }
        }
    }

    private async Task AcceptAsync(TcpListener listener, string token)
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await listener.AcceptTcpClientAsync(), token);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The port is closed.
        }
    }

    private async Task ServeAsync(TcpClient client, string token)
    {
        var decoder = new FrameDecoder();
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var count = await client.GetStream().ReadAsync(buffer);
                if (count == 0)
                {
                    return;
                }

                await _thawed.Task;
                if (ReadPause > TimeSpan.Zero)
                {
                    await Task.Delay(ReadPause);
                }

                decoder.Append(buffer, 0, count);
                while (decoder.TryRead(out var message))
                {
                    Handle(client, message!, token);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection is closed by one of the sides.
        }
    }

    private void Handle(TcpClient client, BridgeMessage message, string token)
    {
        lock (_gate)
        {
            _received.Add(message);
            switch (message)
            {
                case HelloMessage when ClosedHandshakes > 0:
                    ClosedHandshakes--;
                    client.Dispose();
                    break;
                case HelloMessage when SilentHandshakes > 0:
                    SilentHandshakes--;
                    break;
                case HelloMessage hello:
                    OnHello?.Invoke();
                    var refusal = Refusal ?? (hello.Token == token
                        ? null
                        : new ErrorInfo { Code = ErrorCodes.AccessDenied, Message = "The token is wrong." });
                    if (refusal != null)
                    {
                        Answer(new ResultMessage { RequestId = "", Error = refusal });
                        client.Client.Shutdown(SocketShutdown.Send);
                        break;
                    }

                    Answer(new WelcomeMessage
                    {
                        InstanceId = WelcomeInstanceId ?? InstanceId,
                        UnityVersion = "6000.3.10f1",
                        State = State,
                        EditorSessionId = "session"
                    });
                    _clients.Add(client);
                    break;
                case ListToolsMessage:
                    Answer(new ToolListMessage { Tools = Tools });
                    break;
                case PingMessage when AnswersPings:
                    Answer(new PongMessage { State = State, MainThreadLagMs = MainThreadLagMs });
                    break;
                case CallMessage call:
                    Answer(OnCall(call));
                    break;
                case QueryMessage query:
                    Answer(OnQuery(query));
                    break;
            }

            _changed.TrySetResult();
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        void Answer(BridgeMessage? answer)
        {
            if (answer != null)
            {
                client.GetStream().Write(FrameCodec.Encode(answer));
            }
        }
    }
}
