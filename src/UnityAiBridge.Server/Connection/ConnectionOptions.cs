namespace UnityAiBridge.Server.Connection;

/// <summary>Time limits of the connection with the editor. Tests shorten them.</summary>
internal sealed record ConnectionOptions
{
    /// <summary>How often the instance files are looked through while there is no connection.</summary>
    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a command that is not sent yet waits for an editor that reloads scripts.</summary>
    public TimeSpan ReconnectTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>How long an editor may stay without a port before commands are refused at once with the reason.</summary>
    public TimeSpan ReloadTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The pause before an editor that has refused this server is tried again. It doubles with every further refusal,
    /// because each one is an error in the console of the user.
    /// </summary>
    public TimeSpan RefusalPause { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxRefusalPause { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The time limit that the editor gets with a command, for waiting in its queue and execution together.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>The editor answers when the time is up. After this much more the server stops waiting for that answer.</summary>
    public TimeSpan AnswerGrace { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The pause before the editor is asked once more about a command that it says it has not received.</summary>
    public TimeSpan NotReceivedRecheck { get; init; } = TimeSpan.FromSeconds(1);
}
