using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using UnityAiBridge.Server.CodeExecution;

namespace UnityAiBridge.Server.Tests.CodeExecution;

public sealed class ScriptCompilerTests : IDisposable
{
    private readonly TestDirectory _directory = new();
    private readonly ScriptCompiler _compiler = new();
    private readonly AssemblyLoadContext _loaded = new("scripts", true);
    private CompileReferences _references;

    public ScriptCompilerTests()
    {
        _references = UnityStub.Create(_directory.Path);
    }

    public void Dispose()
    {
        _loaded.Unload();
        _directory.Dispose();
    }

    [Theory]
    [InlineData("return 1 + 2;", 3)]
    [InlineData("var a = 1;", null)]
    [InlineData("return 5; // the end", 5)]
    [InlineData("if (ctx.RequestId == \"r1\") return \"yes\";", "yes")]
    [InlineData("return new List<int> { 1, 2 }.Select(i => i * 2).Sum() + Math.Abs(-1);", 7)]
    [InlineData("return Object.Engine + Random.value + EditorApplication.isPlaying;", "engine4False")]
    [InlineData("using System.Text;\nusing M = System.Math;\nreturn new StringBuilder().Append(M.Max(1, 2)).ToString();", "2")]
    [InlineData("using System; using UnityEngine; using UnityEngine.UI; return nameof(Image);", "Image")]
    [InlineData("using Object = System.Object; return new Object().GetType().Name;", "Object")]
    [InlineData("return Helper.Twice(new Box { Value = 4 });\nstruct Box { public int Value; }\nstatic class Helper { public static int Twice(Box b) => b.Value * 2; }", 8)]
    [InlineData("int Add(int a) { return a + 1; }\nreturn Add(1);", 2)]
    [InlineData("#if UNITY_EDITOR\nusing System.Text;\n#endif\n#if UNITY_ANDROID\nbroken\n#endif\nreturn new StringBuilder(\"x\").ToString();", "x")]
    public void Code_returns_its_value(string code, object? expected)
    {
        Assert.Equal(expected, Run(code));
    }

    [Theory]
    [InlineData("var a = 1\nreturn a;", 1, 10, "CS1002|CS1003")]
    [InlineData("using System.Text;\n\n  var a = Missing();\nreturn a;", 3, 11, "CS0103")]
    [InlineData("using System.Text; return Missing();", 1, 27, "CS0103")]
    [InlineData("return new A().B;\n\nclass A\n{\n    public int B => \"b\";\n}", 5, 21, "CS0029")]
    [InlineData("var a = 1; } void Escaped() {", 1, 12, "CS1022")]
    [InlineData("using Missing.Space;\nreturn 1;", 1, 7, "CS0246")]
    [InlineData("var a = 1;\nclass B { }\na = 2;", 3, 1, "CS8803")]
    [InlineData("/* never closed\nreturn 1;", 1, 1, "CS1035")]
    [InlineData("return 1;\nawait System.Threading.Tasks.Task.Delay(1);", 2, 1, "CS4032")]
    public void Error_is_given_with_its_place_in_the_code_of_the_agent(string code, int line, int column, string ids)
    {
        var script = _compiler.Compile(code, _references, default);

        Assert.Null(script.Assembly);
        Assert.Equal((line, column), (script.Errors[0].Line, script.Errors[0].Column));
        Assert.Contains(script.Errors[0].Message.Split(':')[0], ids.Split('|'));
    }

    [Theory]
    [InlineData("// nothing")]
    [InlineData("class A { }")]
    [InlineData("using System;")]
    public void Code_without_statements_is_an_error(string code)
    {
        var error = Assert.Single(_compiler.Compile(code, _references, default).Errors);

        Assert.Null(error.Line);
        Assert.StartsWith("There are no statements", error.Message);
    }

    [Fact]
    public void Language_is_the_one_of_unity()
    {
        // C# 12.
        const string code = "int[] a = [1, 2]; return a.Length;";

        Assert.Contains("C# 9.0", _compiler.Compile(code, _references, default).Errors[0].Message);
        Assert.NotNull(_compiler.Compile(code, _references with { LanguageVersion = "12.0" }, default).Assembly);
    }

    [Fact]
    public void Nothing_of_the_server_is_a_reference()
    {
        Assert.NotEmpty(_compiler.Compile("return typeof(Newtonsoft.Json.JsonConvert);", _references, default).Errors);
        Assert.NotEmpty(_compiler.Compile("return 1;", _references with { Files = [] }, default).Errors);
    }

    [Fact]
    public void Class_of_the_project_with_the_name_of_an_alias_wins()
    {
        _references = UnityStub.Create(_directory.Path, "public static class Random { public static string Own => \"own\"; }");

        Assert.Equal("own", Run("return Random.Own;"));
    }

    [Fact]
    public void Every_script_is_an_assembly_of_its_own()
    {
        const string code = "return Counter.Next(); static class Counter { static int _n; public static int Next() => ++_n; }";

        Assert.Equal([1, 1], new[] { Run(code), Run(code) });
    }

    [Fact]
    public void Exception_has_the_line_of_the_code()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => Run("using System.Text;\n\nvoid F()\n{\n    throw new InvalidOperationException();\n}\nF();"));

        var frames = new StackTrace(thrown, true).GetFrames().Where(f => f.GetFileName() == ScriptCompiler.FileName);
        Assert.Equal([5, 7], frames.Select(f => f.GetFileLineNumber()));
    }

    [Fact]
    public void Assembly_that_was_compiled_anew_is_read_anew_and_is_not_held()
    {
        Assert.NotEmpty(_compiler.Compile("return Added.Value;", _references, default).Errors);
        var old = File.GetLastWriteTimeUtc(_references.Files[^1]);

        _references = UnityStub.Create(_directory.Path, "public static class Added { public static int Value => 7; }");
        File.SetLastWriteTimeUtc(_references.Files[^1], old.AddSeconds(2));
        Assert.Equal(7, Run("return Added.Value;"));

        File.Delete(_references.Files[^1]);
        Assert.NotEmpty(_compiler.Compile("return Added.Value;", _references, default).Errors);
    }

    [Fact]
    public void Compilation_is_cancelled()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => _compiler.Compile("return 1;", _references, new CancellationToken(true)));
    }

    // As the editor does it.
    private object? Run(string code)
    {
        var script = _compiler.Compile(code, _references, default);
        Assert.True(script.Assembly != null, string.Join('\n', script.Errors));
        // One with the same name is not loaded twice.
        var stub = _loaded.Assemblies.SingleOrDefault(a => a.GetName().Name == "UnityStub")
                   ?? _loaded.LoadFromStream(new MemoryStream(File.ReadAllBytes(_references.Files[^1])));
        var run = _loaded.LoadFromStream(new MemoryStream(script.Assembly)).GetType(ScriptCompiler.ClassName, true)!
            .GetMethod(ScriptCompiler.MethodName, BindingFlags.Static | BindingFlags.Public)!;
        return run.Invoke(
            null, BindingFlags.DoNotWrapExceptions, null, [Activator.CreateInstance(stub.GetType("UnityAiBridge.Sdk.ToolContext", true)!)], null);
    }
}
