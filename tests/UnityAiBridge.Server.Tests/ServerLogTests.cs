using Microsoft.Extensions.Logging;

namespace UnityAiBridge.Server.Tests;

public sealed class ServerLogTests : IDisposable
{
    private readonly TestDirectory _directory = new();

    public void Dispose()
    {
        _directory.Dispose();
    }

    [Fact]
    public void Everything_goes_to_the_file_and_details_stay_out_of_stderr()
    {
        var stderr = new MemoryStream();
        using (var log = new ServerLog(_directory.Path, stderr))
        {
            var logger = log.CreateLogger("UnityAiBridge.Server.Part");
            logger.LogDebug("detail");
            logger.LogError(new InvalidOperationException("reason"), "путь {Path}", "C:/A");
            log.CreateLogger("ModelContextProtocol.Server.McpServer").LogInformation("noise");
            log.CreateLogger("ModelContextProtocol.Server.McpServer").LogWarning(new OperationCanceledException(), "cancelled call");
        }

        var file = File.ReadAllText(Assert.Single(Directory.GetFiles(_directory.Path)));
        var shown = System.Text.Encoding.UTF8.GetString(stderr.ToArray());
        Assert.Contains("[Debug] Part: detail", file);
        Assert.Contains("путь C:/A", file);
        Assert.Contains("reason", file);
        Assert.DoesNotContain("detail", shown);
        Assert.Contains("путь C:/A", shown);
        Assert.DoesNotContain("noise", file);
        Assert.DoesNotContain("cancelled call", file);
    }

    [Fact]
    public void Only_the_newest_files_are_kept()
    {
        for (var i = 10; i < 40; i++)
        {
            File.WriteAllText(Path.Combine(_directory.Path, $"server-200001{i}-000000-1.log"), "");
        }

        string current;
        using (var log = new ServerLog(_directory.Path, Stream.Null))
        {
            current = log.FilePath!;
        }

        var left = Directory.GetFiles(_directory.Path);
        Assert.Equal(20, left.Length);
        Assert.Contains(current, left);
        Assert.DoesNotContain(left, f => f.Contains("20000110"));
    }

    [Fact]
    public void Directory_that_cannot_be_used_does_not_stop_the_server()
    {
        var occupied = Path.Combine(_directory.Path, "file");
        File.WriteAllText(occupied, "");
        var stderr = new MemoryStream();

        using (var log = new ServerLog(occupied, stderr))
        {
            log.CreateLogger("x").LogInformation("works");
        }

        Assert.Contains("works", System.Text.Encoding.UTF8.GetString(stderr.ToArray()));
    }
}
