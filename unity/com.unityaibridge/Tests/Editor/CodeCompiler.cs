using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// Compiles the body of a method as the server does it, with the compiler of Unity and with the references and the settings
    /// that the editor gives to the server. The server itself is tested without Unity.
    /// </summary>
    internal static class CodeCompiler
    {
        private const int LimitMs = 120000;

        /// <param name="code">Statements; the first one is in line 1.</param>
        /// <returns>The assembly as run_compiled_code takes it.</returns>
        public static string Compile(string code)
        {
            return Build(code, $"public static class {CodeTools.ClassName}", $"public static object {CodeTools.MethodName}(UnityAiBridge.Sdk.ToolContext ctx)");
        }

        /// <summary>The same with a class and a method of one's choice around the statements.</summary>
        public static string Build(string code, string type, string method)
        {
            var references = CodeTools.GetCompileReferences();
            var folder = Path.Combine(Path.GetTempPath(), "UnityAiBridgeTests-" + Path.GetRandomFileName());
            Directory.CreateDirectory(folder);
            try
            {
                var source = Path.Combine(folder, "wrapper.cs");
                // A name of its own: two assemblies with one name are one for Mono.
                var output = Path.Combine(folder, $"AgentCode_{Guid.NewGuid():N}.dll");
                File.WriteAllText(
                    source,
                    "using System; using System.Collections.Generic; using System.Linq; using UnityEngine; using UnityEditor; using UnityAiBridge.Sdk; "
                    + "using Object = UnityEngine.Object;\n"
                    + $"{type} {{ {method} {{\n#line 1 \"{CodeTools.FileName}\"\n{code}\n#line hidden\nreturn null; }} }}\n",
                    new UTF8Encoding(false));
                var arguments = new[] { "-noconfig", "-nostdlib+", "-target:library", "-debug:embedded", "-optimize-", "-nologo", "-utf8output", "-preferreduilang:en", $"-langversion:{references.LanguageVersion}", $"-out:\"{output}\"" }
                    .Concat(references.Defines.Select(d => "-define:" + d))
                    .Concat(references.Files.Select(f => $"-reference:\"{f}\""))
                    .Append($"\"{source}\"");
                var response = Path.Combine(folder, "arguments.rsp");
                File.WriteAllLines(response, arguments, new UTF8Encoding(false));
                Run(response);
                return Convert.ToBase64String(File.ReadAllBytes(output));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void Run(string response)
        {
            var data = EditorApplication.applicationContentsPath;
            var windows = UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor;
            using (var compiler = Process.Start(new ProcessStartInfo
                   {
                       FileName = Path.Combine(data, "NetCoreRuntime", windows ? "dotnet.exe" : "dotnet"),
                       Arguments = $"exec \"{Path.Combine(data, "DotNetSdkRoslyn", "csc.dll")}\" /noconfig \"@{response}\"",
                       UseShellExecute = false,
                       CreateNoWindow = true,
                       RedirectStandardOutput = true
                   }))
            {
                var output = compiler.StandardOutput.ReadToEnd();
                Assert.That(compiler.WaitForExit(LimitMs), Is.True, "The compiler does not end.");
                Assert.That(compiler.ExitCode, Is.Zero, output);
            }
        }
    }
}
