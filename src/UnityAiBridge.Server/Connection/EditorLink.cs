using System.Net;
using System.Net.Sockets;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Connection;

/// <summary>One TCP connection with an editor that has accepted the token. Ends with the first failure.</summary>
internal sealed class EditorLink : IDisposable
{
    // Large messages are written in parts, so that the progress of a slow transfer can be seen.
    private const int MaxWriteBytes = 64 * 1024;

    private readonly TcpClient _client = new() { NoDelay = true };
    private readonly FrameDecoder _decoder = new();
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _closed = new();

    // Pings due since the last sign of life.
    private int _unanswered;

    // Taken once: a client that has lost its connection does not give it any more, with an exception of its own kind.
    private NetworkStream _stream = null!;

    private EditorLink(InstanceInfo instance)
    {
        Instance = instance;
    }

    public InstanceInfo Instance { get; }

    public WelcomeMessage Welcome { get; private set; } = null!;

    /// <summary>Cancelled when the link is disposed.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <exception cref="BridgeException">The editor has refused this server.</exception>
    /// <exception cref="Exception">Others for which <see cref="IsFailure"/> is true: the editor cannot be reached.</exception>
    public static async Task<EditorLink> ConnectAsync(
        InstanceInfo instance, string sessionId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var link = new EditorLink(instance);
        try
        {
            await link._client.ConnectAsync(IPAddress.Loopback, instance.Port, limit.Token);
            link._stream = link._client.GetStream();
            await link.SendAsync(new HelloMessage
            {
                ProtocolVersion = ProtocolConstants.Version,
                Token = instance.Token,
                SessionId = sessionId,
                ClientName = "UnityAiBridge.Server"
            });
            link.Welcome = await link.ReceiveWelcomeAsync(limit.Token);
            return link;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            link.Dispose();
            throw new TimeoutException($"The editor did not answer in {timeout.TotalSeconds} s.");
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    /// <summary>True for exceptions that mean the end of the link and not a mistake in the program.</summary>
    public static bool IsFailure(Exception e)
    {
        return e is IOException or SocketException or ObjectDisposedException or TimeoutException or ProtocolException;
    }

    /// <summary>
    /// A write that has begun is never cancelled: a half of a frame would spoil the stream. A peer that does not read
    /// is noticed by <see cref="Ping"/>, and disposing the link ends the write.
    /// </summary>
    /// <param name="cancellationToken">Ends only the wait for the messages before this one. Nothing is sent then.</param>
    /// <exception cref="ProtocolException">The message is too large. Nothing was sent.</exception>
    public async Task SendAsync(BridgeMessage message, CancellationToken cancellationToken = default)
    {
        var frame = FrameCodec.Encode(message);
        using (var either = CancellationTokenSource.CreateLinkedTokenSource(Closed, cancellationToken))
        {
            try
            {
                await _sending.WaitAsync(either.Token);
            }
            catch (OperationCanceledException) when (Closed.IsCancellationRequested)
            {
                throw new IOException("The connection with the editor is closed.");
            }
        }

        await WriteAsync(frame);
    }

    /// <summary>Null when the editor has closed the connection.</summary>
    /// <param name="skipped">Gets the reason when a message cannot be understood. The next one is read then.</param>
    public async Task<BridgeMessage?> ReceiveAsync(Action<ProtocolException> skipped, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                if (_decoder.TryRead(out var message))
                {
                    return message;
                }
            }
            catch (ProtocolException e) when (e.Error != ProtocolError.FrameTooLarge)
            {
                skipped(e);
                continue;
            }

            var count = await _stream.ReadAsync(_buffer, cancellationToken);
            if (count == 0)
            {
                return null;
            }

            Interlocked.Exchange(ref _unanswered, 0);
            _decoder.Append(_buffer, 0, count);
        }
    }

    /// <summary>
    /// Never waits, so that a write that is blocked cannot hide the silence of the editor. While another message is
    /// being written no ping is sent: the progress of that write shows that the editor is alive.
    /// </summary>
    /// <returns>How many pings in a row have brought no sign of life, with this one.</returns>
    public int Ping()
    {
        // Counted first: the answer may be back before this method ends.
        var unanswered = Interlocked.Increment(ref _unanswered);
        if (_sending.Wait(0))
        {
            _ = WritePingAsync();
        }

        return unanswered;
    }

    public void Dispose()
    {
        _closed.Cancel();
        _client.Dispose();
    }

    private async Task WritePingAsync()
    {
        try
        {
            await WriteAsync(FrameCodec.Encode(new PingMessage()));
        }
        catch (Exception e) when (IsFailure(e))
        {
            // The reader reports the end of the link, and the count of pings goes on without it.
        }
    }

    // The caller has taken _sending.
    private async Task WriteAsync(byte[] frame)
    {
        try
        {
            for (var sent = 0; sent < frame.Length; sent += MaxWriteBytes)
            {
                await _stream.WriteAsync(frame.AsMemory(sent, Math.Min(MaxWriteBytes, frame.Length - sent)), CancellationToken.None);
                if (frame.Length > MaxWriteBytes)
                {
                    // The system takes over only a limited amount, so the editor must be reading. A small message
                    // tells nothing: many of them fit in there.
                    Interlocked.Exchange(ref _unanswered, 0);
                }
            }
        }
        finally
        {
            _sending.Release();
        }
    }

    private async Task<WelcomeMessage> ReceiveWelcomeAsync(CancellationToken cancellationToken)
    {
        var first = await ReceiveAsync(e => throw new IOException(e.Message, e), cancellationToken);
        switch (first)
        {
            case WelcomeMessage welcome when welcome.InstanceId == Instance.InstanceId:
                return welcome;
            case ResultMessage { Error: { } error }:
                // The protocol has no message for a refusal: it is a failed result without a request id.
                throw new BridgeException(error);
            case null:
                throw new IOException("The editor closed the connection during the handshake.");
            default:
                throw new IOException($"Port {Instance.Port} does not belong to the editor of {Instance.ProjectPath}.");
        }
    }
}
