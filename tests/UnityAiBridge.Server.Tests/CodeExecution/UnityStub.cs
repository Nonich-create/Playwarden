using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnityAiBridge.Server.CodeExecution;

namespace UnityAiBridge.Server.Tests.CodeExecution;

/// <summary>An assembly with the few names of Unity and of the bridge that every script refers to, and the references for it.</summary>
internal static class UnityStub
{
    private const string Source = """
        namespace UnityEngine
        {
            public class Object { public static string Engine => "engine"; }
            public static class Random { public static int value => 4; }
        }
        namespace UnityEngine.UI { public class Image { } }
        namespace UnityEditor { public static class EditorApplication { public static bool isPlaying => false; } }
        namespace UnityAiBridge.Sdk { public class ToolContext { public string RequestId => "r1"; } }
        """;

    /// <param name="more">Further code of the project.</param>
    public static CompileReferences Create(string directory, string more = "", string version = "d1:1")
    {
        // The tests run the code themselves, so it is compiled for their runtime.
        var runtime = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(f => Path.GetDirectoryName(f) == Path.GetDirectoryName(typeof(object).Assembly.Location)).ToList();
        var path = Path.Combine(directory, "UnityStub.dll");
        var result = CSharpCompilation.Create(
            "UnityStub", [CSharpSyntaxTree.ParseText(Source + more)], runtime.Select(f => MetadataReference.CreateFromFile(f)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        return new CompileReferences(version, "9.0", [.. runtime, path], ["UNITY_EDITOR"]);
    }
}
