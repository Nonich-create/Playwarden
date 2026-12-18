using System.Text;
using Microsoft.Extensions.Logging;

namespace UnityAiBridge.Server;

/// <summary>
/// Writes log lines to stderr and to a file of this process. stdout belongs to the MCP protocol.
/// </summary>
internal sealed class ServerLog : ILoggerFactory
{
    private const int KeptFiles = 20;

    private readonly Lock _gate = new();
    private readonly List<TextWriter> _writers = [];

    /// <param name="directory">Where the files are kept; only the newest ones stay.</param>
    /// <param name="stderr">The file gets everything, this one only messages from Information up.</param>
    public ServerLog(string directory, Stream stderr)
    {
        // Not Console.Error: it would turn non-Latin paths into question marks.
        _writers.Add(new StreamWriter(stderr, new UTF8Encoding(false)) { AutoFlush = true });
        try
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, $"server-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
            var file = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writers.Add(new StreamWriter(file, new UTF8Encoding(false)) { AutoFlush = true });
            foreach (var old in Directory.GetFiles(directory, "server-*.log").OrderDescending().Skip(KeptFiles))
            {
                File.Delete(old);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The bridge works without the file, too. An old file may be in use by another server.
            CreateLogger(nameof(ServerLog)).LogWarning("The log directory {Directory} is not fully usable: {Error}", directory, e.Message);
        }
    }

    public string? FilePath { get; }

    public ILogger CreateLogger(string categoryName)
    {
        return new Logger(this, categoryName);
    }

    public void AddProvider(ILoggerProvider provider)
    {
        throw new NotSupportedException();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var writer in _writers)
            {
                writer.Dispose();
            }

            _writers.Clear();
        }
    }

    private void Write(LogLevel level, string line)
    {
        lock (_gate)
        {
            for (var i = 0; i < _writers.Count; i++)
            {
                if (i == 0 && level < LogLevel.Information)
                {
                    continue;
                }

                try
                {
                    _writers[i].WriteLine(line);
                }
                catch (IOException)
                {
                    // A full disk or a closed stderr must not stop the work, and there is nowhere to report it.
                }
            }
        }
    }

    private sealed class Logger(ServerLog log, string category) : ILogger
    {
        private readonly bool _library = category.StartsWith("ModelContextProtocol", StringComparison.Ordinal);

        private readonly string _name = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            // The library logs every message at lower levels.
            return logLevel >= (_library ? LogLevel.Warning : LogLevel.Debug) && logLevel != LogLevel.None;
        }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // The library takes a call that the client has cancelled for a failure. The connection has logged it already.
            if (IsEnabled(logLevel) && !(_library && exception is OperationCanceledException))
            {
                var tail = exception == null ? "" : Environment.NewLine + exception;
                log.Write(logLevel, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] {_name}: {formatter(state, exception)}{tail}");
            }
        }
    }
}
