using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityAiBridge.Editor.Journal;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests.Journal
{
    /// <summary>Files that Unity would be watching, without Unity.</summary>
    internal sealed class FakeOpenFiles : IOpenFiles
    {
        public HashSet<string> Paths { get; } = new HashSet<string>();

        public int Refreshes { get; private set; }

        public Action OnRefresh { get; set; }

        public ISet<string> GetPaths()
        {
            return Paths;
        }

        public void Refresh()
        {
            Refreshes++;
            OnRefresh?.Invoke();
        }
    }

    /// <summary>
    /// What the bridge keeps between domain reloads, for one test: the journal and the file copies in a temporary
    /// folder with a project of its own, the waiting operations under a SessionState key of its own.
    /// </summary>
    internal sealed class TestStore : IDisposable
    {
        private static int _number;

        private readonly long _maxBytes;
        private readonly string _realProject;

        /// <param name="realProject">The folder of the open project, for tools that change its assets; by default a folder that plays it.</param>
        public TestStore(long maxBytes = CommandJournal.DefaultMaxBytes, string realProject = null)
            : this(
                Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName()),
                Unused($"UnityAiBridge.tests.completions.{++_number}"),
                "session-1",
                maxBytes,
                realProject)
        {
        }

        /// <summary>Opens what an earlier domain has left, without clearing anything.</summary>
        public TestStore(string root, string key, string editorSessionId, long maxBytes = CommandJournal.DefaultMaxBytes, string realProject = null)
        {
            _realProject = realProject;
            Root = root;
            Key = key;
            _maxBytes = maxBytes;
            Directory.CreateDirectory(Path.Combine(ProjectRoot, "Assets"));
            Open(editorSessionId);
        }

        public string Root { get; }

        /// <summary>The SessionState key of the waiting operations.</summary>
        public string Key { get; }

        public string DataDirectory => Path.Combine(Root, "data");

        public string BackupsDirectory => Path.Combine(DataDirectory, "backups");

        /// <summary>The Unity project for <see cref="Files"/>: a folder that plays it, or the real one.</summary>
        public string ProjectRoot => _realProject ?? Path.Combine(Root, "project");

        /// <summary>The clock of the deadlines of waiting operations.</summary>
        public DateTime Now { get; set; } = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        public CommandJournal Journal { get; private set; }

        public CompletionRunner Completions { get; private set; }

        public FileBackupService Files { get; private set; }

        public FakeOpenFiles OpenFiles { get; } = new FakeOpenFiles();

        /// <summary>What a domain reload does: everything that was in memory is lost.</summary>
        public void Reload()
        {
            Journal.Dispose();
            Open(Journal.EditorSessionId);
        }

        /// <summary>What a restart of the editor does: SessionState is lost too.</summary>
        public void Restart(string editorSessionId)
        {
            Journal.Dispose();
            SessionState.EraseString(Key);
            Open(editorSessionId);
        }

        /// <summary>The text of the journal file; it can be read while the journal is open.</summary>
        public string ReadJournal(string fileName = CommandJournal.FileName)
        {
            using (var stream = new FileStream(
                       Path.Combine(DataDirectory, fileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        public void Dispose()
        {
            Journal.Dispose();
            SessionState.EraseString(Key);
            Directory.Delete(Root, true);
        }

        private static string Unused(string key)
        {
            // A test that failed may have left its operations there.
            SessionState.EraseString(key);
            return key;
        }

        private void Open(string editorSessionId)
        {
            Journal = new CommandJournal(DataDirectory, editorSessionId, _maxBytes);
            Completions = new CompletionRunner(Key, () => Now);
            Files = new FileBackupService(ProjectRoot, BackupsDirectory, _realProject == null ? OpenFiles : null);
        }
    }
}
