using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Connection;

namespace UnityAiBridge.Server.Tests.Connection;

public sealed class InstanceLocatorTests : IDisposable
{
    private const int DeadPid = 13;

    private readonly TestDirectory _directory = new();

    public void Dispose()
    {
        _directory.Dispose();
    }

    [Fact]
    public void No_files_mean_no_editor()
    {
        var choice = Locator(_directory.Path).Choose(null);

        Assert.Null(choice.Instance);
        Assert.Equal(ErrorCodes.EditorNotConnected, choice.Problem!.Code);
    }

    [Fact]
    public void Missing_directory_means_no_editor()
    {
        var missing = Path.Combine(_directory.Path, "missing");
        var locator = new InstanceLocator(missing, _directory.Path, _ => true, NullLogger<InstanceLocator>.Instance);

        Assert.Empty(locator.FindRunning());
        Assert.Equal(ErrorCodes.EditorNotConnected, locator.Choose(null).Problem!.Code);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void Broken_file_is_reported_once_until_it_changes()
    {
        var logger = new RecordingLogger<InstanceLocator>();
        var locator = Locator(_directory.Path, logger);
        var path = Path.Combine(_directory.Sub("instances"), "a.json");

        File.WriteAllText(path, "{\"instanceId\":");
        Look();
        Assert.Contains(path, Assert.Single(logger.Problems));

        // Broken in another way.
        File.WriteAllText(path, "{}");
        Look();
        Assert.Equal(2, logger.Problems.Count);

        // Whole in between.
        Write("a", _directory.Sub("A"));
        Look();
        File.WriteAllText(path, "{}");
        Look();
        Assert.Equal(3, logger.Problems.Count);

        void Look()
        {
            locator.FindRunning();
            locator.FindRunning();
        }
    }

    [Fact]
    public void Editor_that_has_crashed_and_broken_file_are_skipped()
    {
        Write("dead", _directory.Sub("Dead"), DeadPid);
        Write("alive", _directory.Sub("Alive"));
        File.WriteAllText(Path.Combine(_directory.Sub("instances"), "broken.json"), "{\"instanceId\":");

        var running = Locator(_directory.Path).FindRunning();

        Assert.Equal("alive", Assert.Single(running).InstanceId);
    }

    [Fact]
    public void Process_id_that_went_to_another_program_is_not_an_editor()
    {
        Assert.False(InstanceLocator.IsUnityProcess(Environment.ProcessId));
        Assert.False(InstanceLocator.IsUnityProcess(int.MaxValue));
    }

    [Fact]
    public void File_that_the_editor_replaces_at_the_moment_is_read()
    {
        Write("a", _directory.Sub("A"));
        var path = Path.Combine(_directory.Sub("instances"), "a.json");
        InstanceInfo? found;
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _ = Task.Delay(30).ContinueWith(_ => locked.Dispose());
            found = Locator(_directory.Path).FindRunning().SingleOrDefault();
        }

        Assert.Equal("a", found?.InstanceId);
    }

    [Fact]
    public void The_only_editor_is_taken()
    {
        Write("a", _directory.Sub("A"));

        Assert.Equal("a", Locator(_directory.Sub("Elsewhere")).Choose(null).Instance?.InstanceId);
    }

    [Fact]
    public void Project_around_the_working_directory_is_preferred()
    {
        Write("a", _directory.Sub("Game"));
        Write("b", _directory.Sub("Game2"));

        var choice = Locator(_directory.Sub("Game2", "Assets", "Scripts")).Choose(null);

        Assert.Equal("b", choice.Instance?.InstanceId);
    }

    [Fact]
    public void Several_editors_require_a_selection()
    {
        Write("a", _directory.Sub("A"));
        Write("b", _directory.Sub("B"));

        var problem = Locator(_directory.Sub("Elsewhere")).Choose(null).Problem!;

        Assert.Contains("select_unity_instance", problem.Hint);
        Assert.Contains("a - ", problem.Hint);
        Assert.Contains("b - ", problem.Hint);
    }

    [Fact]
    public void Another_project_is_not_taken_instead_of_the_own_one_that_is_closed()
    {
        Write("other", _directory.Sub("Other"));
        File.WriteAllText(Path.Combine(_directory.Sub("Own", "ProjectSettings"), "ProjectVersion.txt"), "m_EditorVersion: 6000.3.10f1");

        var choice = Locator(_directory.Sub("Own", "Assets")).Choose(null);

        Assert.Null(choice.Instance);
        Assert.Contains("Own", choice.Problem!.Message);
        Assert.Contains("other - ", choice.Problem.Hint);
    }

    [Fact]
    public void Editor_in_use_is_not_replaced_by_another_one()
    {
        Write("other", _directory.Sub("Other"));
        var current = new InstanceInfo { InstanceId = "current", ProjectPath = "C:/Current" };

        var choice = Locator(_directory.Path).Choose(current);

        Assert.Null(choice.Instance);
        Assert.Contains("C:/Current", choice.Problem!.Message);
    }

    private InstanceLocator Locator(string workingDirectory, ILogger<InstanceLocator>? logger = null)
    {
        return new InstanceLocator(
            _directory.Sub("instances"), workingDirectory, pid => pid != DeadPid, logger ?? NullLogger<InstanceLocator>.Instance);
    }

    private void Write(string instanceId, string projectPath, int pid = 1)
    {
        var info = new InstanceInfo
        {
            InstanceId = instanceId,
            ProjectPath = projectPath.Replace('\\', '/'),
            UnityVersion = "6000.3.10f1",
            Pid = pid,
            Port = 1,
            Token = "t"
        };
        File.WriteAllText(Path.Combine(_directory.Sub("instances"), instanceId + ".json"), info.ToJson());
    }
}
