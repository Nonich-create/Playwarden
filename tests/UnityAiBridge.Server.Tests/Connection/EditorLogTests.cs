using System.Text;
using UnityAiBridge.Server.Connection;

namespace UnityAiBridge.Server.Tests.Connection;

public sealed class EditorLogTests : IDisposable
{
    private readonly TestDirectory _directory = new();

    public void Dispose()
    {
        _directory.Dispose();
    }

    [Fact]
    public void Only_compile_errors_of_the_last_compilation_leave_the_log()
    {
        var path = Path.Combine(_directory.Path, "Editor.log");
        File.WriteAllLines(path,
        [
            "accessToken=secret",
            "Starting: C:\\Unity\\bee_backend.exe --profile=\"x\" ScriptAssemblies",
            "Assets/Old.cs(1,1): error CS0103: already fixed",
            "Starting: C:\\Unity\\bee_backend.exe --profile=\"x\" ScriptAssemblies",
            "Assets/Новый.cs(3,5): error CS0246: The type 'X' could not be found",
            "C:\\Lib\\B.cs(1,2): error CS1002: ; expected",
            "error CS0006: Metadata file 'x.dll' could not be found",
            "Assets/Новый.cs(3,5): error CS0246: The type 'X' could not be found",
            "token secret error CS0000 in the middle of other text",
            "accessToken=secret error CS0000: in the middle",
            "accessToken=secret(1): error CS0000: without a column",
            "Assets/A.cs(1,1): warning CS0168: error CS0000: not used",
            "Assets/A.cs(1,1): warning CS0168: not used"
        ]);

        Assert.Equal(
            [
                "Assets/Новый.cs(3,5): error CS0246: The type 'X' could not be found",
                "C:\\Lib\\B.cs(1,2): error CS1002: ; expected",
                "error CS0006: Metadata file 'x.dll' could not be found"
            ],
            EditorLog.ReadCompileErrors(path));
    }

    [Fact]
    public void Only_the_first_errors_are_returned()
    {
        var errors = Enumerable.Range(1, 51).Select(i => $"Assets/A.cs({i},1): error CS0103: x").ToList();

        Assert.Equal(errors.Take(50), EditorLog.ReadCompileErrors(Write(string.Join("\n", errors))));
    }

    [Fact]
    public void Long_error_is_cut()
    {
        var whole = "error CS0001: ".PadRight(500, 'x');

        Assert.Equal([whole, whole + "..."], EditorLog.ReadCompileErrors(Write($"{whole}\n{whole}y\n")));
    }

    [Theory]
    [InlineData("accessToken=secret ", "error CS0001: x", false)]
    [InlineData("Assets/So", "me.cs(1,1): error CS0001: x", false)]
    [InlineData("accessToken=secret\n", "error CS0001: x", true)]
    [InlineData("accessToken=secret\r\n", "error CS0001: x", true)]
    public void Only_whole_lines_of_the_end_of_the_log_are_read(string before, string first, bool isWholeLine)
    {
        // The part that is read begins exactly with the first text.
        const string Last = "error CS0002: last";
        var end = first + "\n" + new string('x', EditorLog.MaxBytes - first.Length - Last.Length - 2) + "\n" + Last;
        Assert.Equal(EditorLog.MaxBytes, end.Length);

        var errors = EditorLog.ReadCompileErrors(Write("error CS0003: too far from the end\n" + before + end));

        Assert.Equal(isWholeLine ? [first, Last] : [Last], errors);
    }

    [Fact]
    public void Log_of_exactly_the_length_that_is_read_is_read_from_its_first_line()
    {
        const string First = "error CS0001: first";

        Assert.Equal([First], EditorLog.ReadCompileErrors(Write(First + "\n" + new string('x', EditorLog.MaxBytes - First.Length - 1))));
    }

    [Fact]
    public void Editor_without_the_bridge_is_one_with_a_window_that_has_written_no_file()
    {
        Assert.True(EditorLog.IsEditorWithoutBridgeRunning([1], [(1, true), (2, true)]));
        Assert.False(EditorLog.IsEditorWithoutBridgeRunning([1, 2], [(1, true), (2, true)]));
        // It imports assets for another editor.
        Assert.False(EditorLog.IsEditorWithoutBridgeRunning([1], [(1, true), (3, false)]));
        Assert.False(EditorLog.IsEditorWithoutBridgeRunning([], []));
    }

    private string Write(string text)
    {
        var path = Path.Combine(_directory.Path, "Editor.log");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }
}
