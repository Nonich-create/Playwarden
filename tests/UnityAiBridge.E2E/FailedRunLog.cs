using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("UnityAiBridge.E2E.FailedRunFramework", "UnityAiBridge.E2E")]

namespace UnityAiBridge.E2E;

/// <summary>
/// The framework of xunit with one addition: after a run with a failure the log of Unity is copied to
/// artifacts/failed/, so that the next run does not overwrite it. A fixture cannot do it: it is not told
/// whether its tests have passed.
/// </summary>
public sealed class FailedRunFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
    {
        return new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
    }

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sources, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(assemblyName, sources, diagnostics)
    {
        protected override void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            base.RunTestCases(testCases, new Sink(executionMessageSink, DiagnosticMessageSink), executionOptions);
        }
    }

    // What it says goes to the diagnostic messages (xunit.runner.json): dotnet test does not show the console of the tests.
    private sealed class Sink(IMessageSink next, IMessageSink diagnostics) : LongLivedMarshalByRefObject, IMessageSink
    {
        private const int Kept = 10;
        private readonly DateTime _started = DateTime.UtcNow;
        private bool _failed;

        public bool OnMessage(IMessageSinkMessage message)
        {
            // A failed test, and a fixture that could not be cleaned up.
            _failed |= message is IFailureInformation;
            // By now the fixture is disposed: the editor has quit and its log is complete.
            if (message is ITestAssemblyFinished && _failed)
            {
                Keep();
            }

            return next.OnMessage(message);
        }

        private void Keep()
        {
            string failed;
            try
            {
                // An older log belongs to an earlier run: this one has not started Unity.
                if (!File.Exists(EditorFixture.LogPath) || File.GetLastWriteTimeUtc(EditorFixture.LogPath) < _started)
                {
                    return;
                }

                failed = Path.Combine(EditorFixture.Root, "artifacts", "failed");
                var folder = Path.Combine(failed, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-E2E");
                Directory.CreateDirectory(folder);
                File.Copy(EditorFixture.LogPath, Path.Combine(folder, Path.GetFileName(EditorFixture.LogPath)), true);
                Say($"The log of Unity of this failed run is kept in: {folder}");
            }
            catch (Exception e)
            {
                // Nothing may escape into the messages of the run.
                Say($"The log of Unity was not copied: {e.Message}");
                return;
            }

            // The same rule as in tools/test-unity.ps1.
            foreach (var old in Directory.GetDirectories(failed)
                         .Where(d => Regex.IsMatch(Path.GetFileName(d), @"^\d{8}-\d{6}-"))
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                         .Skip(Kept))
            {
                try
                {
                    Directory.Delete(old, true);
                }
                catch (Exception e)
                {
                    Say($"The old copy {old} was not removed: {e.Message}");
                }
            }
        }

        private void Say(string text)
        {
            diagnostics.OnMessage(new DiagnosticMessage(text));
        }
    }
}
