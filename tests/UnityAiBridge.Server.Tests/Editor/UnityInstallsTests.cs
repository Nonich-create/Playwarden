using UnityAiBridge.Server.Editor;

namespace UnityAiBridge.Server.Tests.Editor;

public sealed class UnityInstallsTests : IDisposable
{
    private readonly TestDirectory _directory = new();

    public void Dispose()
    {
        _directory.Dispose();
    }

    [Theory]
    [InlineData("6000.0.30f1", true)]
    [InlineData("2022.3.12f1", true)]
    [InlineData("2021.3.14f1c1", true)]
    [InlineData("6000.1.0b2", true)]
    [InlineData("6000.0.30", false)]
    [InlineData("..\\..\\evil", false)]
    [InlineData("../6000.0.30f1", false)]
    [InlineData("6000.0.30f1 (abc)", false)]
    [InlineData("", false)]
    public void Only_a_version_as_unity_writes_it_may_become_a_folder_name(string text, bool expected)
    {
        Assert.Equal(expected, UnityInstalls.IsVersion(text));
    }

    [Fact]
    public void The_editor_is_looked_for_in_every_folder_of_hub_in_order_and_nothing_else_is_taken()
    {
        var first = _directory.Sub("first");
        var second = _directory.Sub("second");
        Install(second, "6000.0.30f1");
        Install(first, "6000.0.1f1");
        var installs = new UnityInstalls([first, second]);

        Assert.Equal(UnityInstalls.ExecutableIn(second, "6000.0.30f1"), installs.FindExecutable("6000.0.30f1"));
        Assert.Equal(UnityInstalls.ExecutableIn(first, "6000.0.1f1"), installs.FindExecutable("6000.0.1f1"));
        Assert.Null(installs.FindExecutable("6000.0.2f1"));
        Assert.Null(installs.FindExecutable("..\\..\\6000.0.1f1"));
    }

    [Fact]
    public void The_folder_that_the_user_chose_in_the_settings_of_hub_is_read_and_a_broken_file_is_not_a_failure()
    {
        var settings = Path.Combine(_directory.Path, "secondaryInstallPath.json");

        Assert.Null(UnityInstalls.ReadSecondaryRoot(settings));
        File.WriteAllText(settings, "\"D:\\\\Unity\\\\Editors\"");
        Assert.Equal("D:\\Unity\\Editors", UnityInstalls.ReadSecondaryRoot(settings));
        File.WriteAllText(settings, "\"  \"");
        Assert.Null(UnityInstalls.ReadSecondaryRoot(settings));
        File.WriteAllText(settings, "{ not json");
        Assert.Null(UnityInstalls.ReadSecondaryRoot(settings));
        File.WriteAllText(settings, "[1]");
        Assert.Null(UnityInstalls.ReadSecondaryRoot(settings));
    }

    private static void Install(string root, string version)
    {
        var path = UnityInstalls.ExecutableIn(root, version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }
}
