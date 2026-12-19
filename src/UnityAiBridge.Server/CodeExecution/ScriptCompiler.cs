using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;

namespace UnityAiBridge.Server.CodeExecution;

/// <summary>What the editor has told about the compilation of its scripts.</summary>
/// <param name="Version">Tells the references of one script reload from those of another.</param>
/// <param name="LanguageVersion">Such as 9.0.</param>
/// <param name="Files">Full paths of assemblies.</param>
/// <param name="Defines">Conditional compilation symbols.</param>
internal sealed record CompileReferences(
    string Version, string LanguageVersion, IReadOnlyList<string> Files, IReadOnlyList<string> Defines);

/// <summary>An error in the code of the agent.</summary>
/// <param name="Line">From 1, in the text that the agent has sent; null when the error is in no place of it.</param>
internal sealed record CodeDiagnostic(int? Line, int? Column, string Message);

/// <param name="Assembly">Null when there are errors.</param>
internal sealed record CompiledScript(byte[]? Assembly, IReadOnlyList<CodeDiagnostic> Errors);

/// <summary>
/// Turns C# statements into an assembly for the editor. Compiling executes nothing of the code. Any thread.
/// </summary>
/// <remarks>
/// The statements become the body of a method, the using directives before them and the types after them stay outside of it.
/// Only the assemblies that the editor has named are used: those of the server itself belong to another runtime.
/// </remarks>
internal sealed class ScriptCompiler
{
    // The editor looks for this class and this method, and for this name in stack traces.
    internal const string ClassName = "AgentCode";
    internal const string MethodName = "Run";
    internal const string FileName = "execute_csharp.cs";

    private static readonly string[] Namespaces =
        ["System", "System.Collections.Generic", "System.Linq", "UnityEngine", "UnityEditor", "UnityAiBridge.Sdk"];

    // Both System and UnityEngine have them, and code for Unity means those of the engine.
    private static readonly (string Name, string Type)[] Aliases = [("Object", "UnityEngine.Object"), ("Random", "UnityEngine.Random")];

    private readonly Lock _gate = new();

    // Reading the metadata of some hundred assemblies takes longer than compiling the code.
    private Dictionary<string, (long Length, DateTime Written, MetadataReference Reference)> _known = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="code">Statements, with using directives before them and types after them, when needed.</param>
    /// <exception cref="OperationCanceledException">The call was cancelled.</exception>
    public CompiledScript Compile(string code, CompileReferences references, CancellationToken cancellationToken)
    {
        if (!LanguageVersionFacts.TryParse(references.LanguageVersion, out var language))
        {
            language = LanguageVersion.CSharp9;
        }

        var parsing = new CSharpParseOptions(language, DocumentationMode.None, SourceCodeKind.Regular, references.Defines);

        // First alone: an unbalanced brace would otherwise be reported for what is put around the code.
        var root = CSharpSyntaxTree.ParseText(code, parsing, FileName, cancellationToken: cancellationToken).GetCompilationUnitRoot(cancellationToken);
        var errors = ErrorsOf(root.GetDiagnostics());
        if (errors.Count == 0 && root.Members.All(IsType))
        {
            errors = [new CodeDiagnostic(null, null, "There are no statements to run. Begin with the statements, and declare types after them.")];
        }

        if (errors.Count > 0)
        {
            return new CompiledScript(null, errors);
        }

        // An assembly cannot be unloaded, and two with one name are one for the runtime.
        var compilation = CSharpCompilation.Create(
            $"{ClassName}_{Guid.NewGuid():N}",
            references: GetReferences(references.Files),
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                // Not optimized: an exception has to name the right line.
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));
        // A class of the project with such a name makes an alias an error that the agent could not correct.
        var aliases = Aliases.Where(a =>
            root.Usings.All(u => u.Alias?.Name.Identifier.ValueText != a.Name) && compilation.GlobalNamespace.GetTypeMembers(a.Name).IsEmpty);
        compilation = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(Wrap(code, root, aliases), parsing, "wrapper.cs", Encoding.UTF8, cancellationToken));

        using var assembly = new MemoryStream();
        var result = compilation.Emit(
            assembly, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded), cancellationToken: cancellationToken);
        return result.Success
            ? new CompiledScript(assembly.ToArray(), [])
            : new CompiledScript(null, ErrorsOf(result.Diagnostics));
    }

    private static string Wrap(string code, CompilationUnitSyntax root, IEnumerable<(string Name, string Type)> aliases)
    {
        var text = root.SyntaxTree.GetText();
        var afterUsings = root.Usings.Count > 0 ? root.Usings[^1].Span.End : 0;
        var types = root.Members.FirstOrDefault(IsType)?.FullSpan.Start ?? code.Length;
        var source = new StringBuilder();
        source.AppendJoin(' ', Namespaces.Select(n => $"using {n};")).Append(' ');
        source.AppendJoin(' ', aliases.Select(a => $"using {a.Name} = {a.Type};")).Append('\n');
        AppendPart(0, afterUsings);
        source.Append($"public static class {ClassName} {{ public static object {MethodName}(UnityAiBridge.Sdk.ToolContext ctx) {{\n");
        AppendPart(afterUsings, types);
        // For code without a value.
        source.Append("return null; } }\n");
        AppendPart(types, code.Length);
        return source.ToString();

        // The lines and the columns stay those of the agent.
        void AppendPart(int start, int end)
        {
            var place = text.Lines.GetLinePosition(start);
            source.Append(CultureInfo.InvariantCulture, $"#line {place.Line + 1} \"{FileName}\"\n");
            source.Append(' ', place.Character).Append(code, start, end - start);
            source.Append("\n#line hidden\n");
        }
    }

    private static bool IsType(MemberDeclarationSyntax member)
    {
        return member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseNamespaceDeclarationSyntax;
    }

    private static List<CodeDiagnostic> ErrorsOf(IEnumerable<Diagnostic> diagnostics)
    {
        return diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d =>
            {
                var message = $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}";
                var place = d.Location.GetMappedLineSpan();
                return place.IsValid && place.Path == FileName
                    ? new CodeDiagnostic(place.StartLinePosition.Line + 1, place.StartLinePosition.Character + 1, message)
                    : new CodeDiagnostic(null, null, message);
            })
            .OrderBy(d => d.Line ?? int.MaxValue).ThenBy(d => d.Column)
            .ToList();
    }

    private List<MetadataReference> GetReferences(IReadOnlyList<string> files)
    {
        lock (_gate)
        {
            // Only what is in use now is kept: every compilation of the project replaces its assemblies.
            var known = new Dictionary<string, (long Length, DateTime Written, MetadataReference Reference)>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in files)
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                {
                    // Deleted since the editor has loaded it. The compiler names what it misses.
                    continue;
                }

                known[path] = _known.TryGetValue(path, out var same) && same.Length == file.Length && same.Written == file.LastWriteTimeUtc
                    ? same
                    : (file.Length, file.LastWriteTimeUtc, Read(path));
            }

            _known = known;
            return known.Values.Select(k => k.Reference).ToList();
        }
    }

    // Without the code of the assemblies, which is most of them, and without holding the files.
    private static PortableExecutableReference Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return AssemblyMetadata.Create(ModuleMetadata.CreateFromStream(stream, PEStreamOptions.PrefetchMetadata)).GetReference(filePath: path);
    }
}
