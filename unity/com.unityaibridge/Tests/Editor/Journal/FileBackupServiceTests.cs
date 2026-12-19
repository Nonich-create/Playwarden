using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Tests.Journal
{
    public class FileBackupServiceTests
    {
        private const string Scene = "Assets/Open.unity";

        private TestStore _store;

        private FileBackupService Files => _store.Files;

        [SetUp]
        public void SetUp()
        {
            _store = new TestStore();
        }

        [TearDown]
        public void TearDown()
        {
            _store.Dispose();
        }

        [Test]
        public void Changed_file_comes_back_with_its_meta()
        {
            Write("Assets/a.txt", "old");
            Write("Assets/a.txt.meta", "old meta");
            Files.For("r1").Backup("Assets/a.txt");
            Write("Assets/a.txt", "new");
            Write("Assets/a.txt.meta", "new meta");

            var restored = Files.Restore("r1");

            Assert.That(restored, Is.EqualTo(new[] { "Assets/a.txt" }));
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("old"));
            Assert.That(Read("Assets/a.txt.meta"), Is.EqualTo("old meta"));
            Assert.That(Directory.Exists(Path.Combine(_store.BackupsDirectory, "r1")), Is.False, "The copies are removed.");
        }

        [Test]
        public void List_of_copies_is_written_although_another_program_has_it_open_for_a_moment()
        {
            Write("Assets/a.txt", "old");
            var files = Files.For("r1");
            files.Backup("Assets/a.txt");
            var list = Directory.GetFiles(Path.Combine(_store.BackupsDirectory, "r1"), "*.json").Single();
            var hold = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (new System.Threading.Timer(_ => hold.Dispose(), null, 150, System.Threading.Timeout.Infinite))
            {
                // As save_scene does it: an antivirus that reads the list made it fail once.
                files.KeepOnUndo("Assets/a.txt");
            }

            Assert.That(Files.Restore("r1"), Is.EqualTo(new[] { "Assets/a.txt" }));
        }

        [Test]
        public void Deleted_file_comes_back()
        {
            Write("Assets/Sub/a.txt", "old");
            Write("Assets/Sub/a.txt.meta", "old meta");
            Files.For("r1").Backup("Assets/Sub/a.txt");
            Directory.Delete(Full("Assets/Sub"), true);

            Files.Restore("r1");

            Assert.That(Read("Assets/Sub/a.txt"), Is.EqualTo("old"));
            Assert.That(Read("Assets/Sub/a.txt.meta"), Is.EqualTo("old meta"));
        }

        [Test]
        public void Created_files_and_folders_are_removed_with_their_metas()
        {
            var files = Files.For("r1");
            Directory.CreateDirectory(Full("Assets/New"));
            Write("Assets/New.meta", "folder meta");
            files.RegisterCreated("Assets/New");
            Write("Assets/New/b.txt", "new");
            Write("Assets/New/b.txt.meta", "new meta");
            files.RegisterCreated("Assets/New/b.txt");

            var restored = Files.Restore("r1");

            Assert.That(restored, Is.EquivalentTo(new[] { "Assets/New", "Assets/New/b.txt" }));
            Assert.That(Directory.GetFileSystemEntries(Full("Assets")), Is.Empty);
        }

        [Test]
        public void Folder_with_files_of_others_is_left_in_place()
        {
            Directory.CreateDirectory(Full("Assets/New"));
            Files.For("r1").RegisterCreated("Assets/New");
            Write("Assets/New/user.txt", "made by the user");

            Assert.That(() => Files.Restore("r1"), Throws.InstanceOf<IOException>().With.Message.Contains("the folder is not empty"));
            Assert.That(Read("Assets/New/user.txt"), Is.EqualTo("made by the user"));
        }

        [Test]
        public void First_report_of_a_file_is_the_state_to_return_to()
        {
            var files = Files.For("r1");
            Write("Assets/a.txt", "old");
            files.Backup("Assets/a.txt");
            Write("Assets/a.txt", "newer");
            files.Backup("Assets/a.txt");
            files.RegisterCreated("Assets/Sub/../a.txt");
            files.Backup("Assets/b.txt");
            Write("Assets/b.txt", "created");
            files.Backup("Assets/b.txt");

            Assert.That(Files.GetChanges("r1").Select(c => (c.Path, c.Existed)), Is.EqualTo(
                new[] { ("Assets/a.txt", true), ("Assets/b.txt", false) }));
            Files.Restore("r1");

            Assert.That(Read("Assets/a.txt"), Is.EqualTo("old"));
            Assert.That(File.Exists(Full("Assets/b.txt")), Is.False, "It was not there before the command.");
        }

        [TestCase("../outside.txt")]
        [TestCase("Assets/../../outside.txt")]
        [TestCase("Assets/../Library/cache.bin")]
        [TestCase("Assets\\..\\..\\outside.txt")]
        [TestCase("Library/cache.bin")]
        [TestCase("outside.txt")]
        [TestCase("Assets")]
        [TestCase("Assets/")]
        [TestCase("AssetsOther/a.txt")]
        [TestCase("")]
        [TestCase(" ")]
        public void Path_outside_of_the_project_folders_is_refused(string path)
        {
            var files = Files.For("r1");

            foreach (var report in new Action<string>[] { files.Backup, files.RegisterCreated })
            {
                var error = Assert.Throws<ToolException>(() => report(path));
                Assert.That(error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
                Assert.That(error.Hint, Does.Contain("Assets, Packages or ProjectSettings"));
            }

            Assert.That(Directory.Exists(_store.BackupsDirectory), Is.False, "Nothing is written for a refused path.");
        }

        [Test]
        public void Absolute_path_outside_of_the_project_is_refused()
        {
            var outside = Path.Combine(_store.Root, "outside.txt");
            File.WriteAllText(outside, "secret");

            Assert.That(() => Files.For("r1").Backup(outside), Throws.InstanceOf<ToolException>());
            Assert.That(() => Files.For("r1").Backup(Path.Combine(_store.ProjectRoot, "Assets", "..", "..", "outside.txt")),
                Throws.InstanceOf<ToolException>());
        }

        [Test]
        public void Paths_inside_are_accepted_in_any_form()
        {
            var files = Files.For("r1");

            files.RegisterCreated(Path.Combine(_store.ProjectRoot, "Assets", "a.txt"));
            files.RegisterCreated("Assets\\Sub\\b.txt");
            files.RegisterCreated("Assets/Sub/../c.txt");
            files.RegisterCreated("Packages/com.example/package.json");
            files.RegisterCreated("ProjectSettings/TagManager.asset");

            Assert.That(Files.GetChanges("r1").Select(c => c.Path), Is.EqualTo(new[]
            {
                "Assets/a.txt", "Assets/Sub/b.txt", "Assets/c.txt", "Packages/com.example/package.json",
                "ProjectSettings/TagManager.asset"
            }));
        }

        // ----- folders -----

        [Test]
        public void Deleted_folder_comes_back_with_everything_in_it()
        {
            MakeFolder("Assets/Dir");
            var before = Snapshot();
            Files.For("r1").Backup("Assets/Dir");
            Directory.Delete(Full("Assets/Dir"), true);
            File.Delete(Full("Assets/Dir.meta"));
            Files.RecordOutcome("r1");

            var (changed, unrecorded, added) = Files.FindLaterChanges(new[] { "r1" });
            Files.Restore("r1");

            Assert.That(changed.Concat(unrecorded).Concat(added), Is.Empty);
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Moved_folder_goes_back_and_leaves_nothing_behind()
        {
            MakeFolder("Assets/Dir");
            var before = Snapshot();
            Files.For("r1").Backup("Assets/Dir");
            Files.For("r1").RegisterCopy("Assets/Dir", "Assets/Other");
            Directory.Move(Full("Assets/Dir"), Full("Assets/Other"));
            File.Move(Full("Assets/Dir.meta"), Full("Assets/Other.meta"));
            Files.RecordOutcome("r1");

            Assert.That(Files.FindLaterChanges(new[] { "r1" }).Added, Is.Empty, "All files of the moved folder are known.");
            Files.Restore("r1");

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void File_of_the_user_in_a_moved_folder_is_noticed_and_stays()
        {
            MakeFolder("Assets/Dir");
            Files.For("r1").Backup("Assets/Dir");
            Files.For("r1").RegisterCopy("Assets/Dir", "Assets/Other");
            Directory.Move(Full("Assets/Dir"), Full("Assets/Other"));
            Files.RecordOutcome("r1");
            Write("Assets/Other/Sub/user.txt", "user");

            Assert.That(Files.FindLaterChanges(new[] { "r1" }).Added, Is.EqualTo(new[] { "Assets/Other/Sub/user.txt" }));
            var left = new List<string>();
            Files.Restore("r1", new List<ReplacedFile>(), left);

            Assert.That(Read("Assets/Other/Sub/user.txt"), Is.EqualTo("user"));
            Assert.That(left, Is.EquivalentTo(new[] { "Assets/Other", "Assets/Other/Sub" }));
            Assert.That(Read("Assets/Dir/Sub/b.txt"), Is.EqualTo("b"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Moved_file_stays_in_its_new_place_when_the_old_one_cannot_be_restored(bool damaged)
        {
            Write("Assets/a.txt", "the only content");
            Files.For("r1").Backup("Assets/a.txt");
            Files.For("r1").RegisterCopy("Assets/a.txt", "Assets/b.txt");
            File.Move(Full("Assets/a.txt"), Full("Assets/b.txt"));
            Files.RecordOutcome("r1");
            if (damaged)
            {
                File.WriteAllText(Path.Combine(_store.BackupsDirectory, "r1", "0.bak"), "damaged");
            }
            else
            {
                Directory.CreateDirectory(Full("Assets/a.txt"));
            }

            var error = Assert.Throws<IOException>(() => Files.Restore("r1"));

            Assert.That(error.Message, Does.Contain("2 of 2 files are not restored").And.Contain("it has the content of Assets/a.txt"));
            Assert.That(Read("Assets/b.txt"), Is.EqualTo("the only content"));
        }

        [Test]
        public void Backup_of_a_folder_skips_what_is_already_reported()
        {
            Write("Assets/Dir/a.txt", "old");
            Files.For("r1").Backup("Assets/Dir/a.txt");
            Write("Assets/Dir/a.txt", "newer");
            Write("Assets/Dir/b.txt", "b");
            Files.For("r1").Backup("Assets/Dir");
            Directory.Delete(Full("Assets/Dir"), true);

            Files.Restore("r1");

            Assert.That(Read("Assets/Dir/a.txt"), Is.EqualTo("old"));
            Assert.That(Read("Assets/Dir/b.txt"), Is.EqualTo("b"));
        }

        [Test]
        public void Copies_are_found_after_a_reload()
        {
            Write("Assets/a.txt", "old");
            Files.For("r1").Backup("Assets/a.txt");
            Write("Assets/a.txt", "new");

            _store.Reload();
            Write("Assets/b.txt", "created after the reload");
            Files.For("r1").RegisterCreated("Assets/b.txt");
            var restored = Files.Restore("r1");

            Assert.That(restored, Is.EquivalentTo(new[] { "Assets/a.txt", "Assets/b.txt" }));
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("old"));
            Assert.That(File.Exists(Full("Assets/b.txt")), Is.False);
        }

        [Test]
        public void File_that_cannot_be_restored_keeps_the_copies()
        {
            Write("Assets/a.txt", "old");
            Write("Assets/b.txt", "old");
            var files = Files.For("r1");
            files.Backup("Assets/a.txt");
            files.Backup("Assets/b.txt");
            Write("Assets/b.txt", "new");
            File.Delete(Full("Assets/a.txt"));
            Directory.CreateDirectory(Full("Assets/a.txt"));

            var error = Assert.Throws<IOException>(() => Files.Restore("r1"));

            Assert.That(error.Message, Does.Contain("1 of 2 files are not restored").And.Contain("Assets/a.txt"));
            Assert.That(Read("Assets/b.txt"), Is.EqualTo("old"), "The other files are restored.");
            Directory.Delete(Full("Assets/a.txt"));
            Assert.That(Files.Restore("r1"), Has.Count.EqualTo(2), "The copies are still there for another attempt.");
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("old"));
        }

        // ----- changes of others after the command -----

        [Test]
        public void Partly_restored_command_is_not_taken_for_a_later_change()
        {
            Write("Assets/a.txt", "old");
            Write("Assets/b.txt", "old");
            Files.For("r1").Backup("Assets/a.txt");
            Files.For("r1").Backup("Assets/b.txt");
            Write("Assets/a.txt", "new");
            Write("Assets/b.txt", "new");
            Files.RecordOutcome("r1");
            using (new FileStream(Full("Assets/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Throws<IOException>(() => Files.Restore("r1", new List<ReplacedFile>()));
            }

            Assert.That(Read("Assets/b.txt"), Is.EqualTo("old"));
            Assert.That(Files.FindLaterChanges(new[] { "r1" }).Changed, Is.Empty);
        }

        [Test]
        public void File_that_is_in_use_for_a_moment_is_restored()
        {
            Write("Assets/a.txt", "old");
            Files.For("r1").Backup("Assets/a.txt");
            Write("Assets/a.txt", "new");
            Files.RecordOutcome("r1");
            var reader = new FileStream(Full("Assets/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
            using var release = new System.Threading.Timer(_ => reader.Dispose(), null, 80, System.Threading.Timeout.Infinite);

            Files.Restore("r1", new List<ReplacedFile>());

            Assert.That(Read("Assets/a.txt"), Is.EqualTo("old"));
        }

        [Test]
        public void Copies_of_two_attempts_do_not_overwrite_each_other()
        {
            Write("Assets/a.txt", "old");
            Files.For("r1").Backup("Assets/a.txt");
            Write("Assets/a.txt", "new");
            Files.RecordOutcome("r1");
            foreach (var text in new[] { "user 1", "user 2" })
            {
                Write("Assets/a.txt", text);
                using (new FileStream(Full("Assets/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert.Throws<IOException>(() => Files.Restore("r1", new List<ReplacedFile>()));
                }
            }

            var replaced = new List<ReplacedFile>();
            Files.Restore("r1", replaced);

            Assert.That(File.ReadAllText(replaced.Single().KeptIn), Is.EqualTo("user 2"));
            Assert.That(Directory.GetFiles(Path.Combine(_store.BackupsDirectory, "r1")).Select(File.ReadAllText),
                Is.EquivalentTo(new[] { "user 1", "user 2" }), "Only the later changes are left of the copies.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Result_with_work_of_others_in_it_is_copied_before_it_is_replaced(bool existed)
        {
            if (existed)
            {
                Write("Assets/a.txt", "old");
            }

            var files = Files.For("r1");
            files.Backup("Assets/a.txt");
            files.KeepOnUndo("Assets/a.txt");
            Write("Assets/a.txt", "mine and the user's");
            Files.RecordOutcome("r1");
            Assert.That(Files.FindLaterChanges(new[] { "r1" }).Changed, Is.Empty, "Nobody has changed it after the command.");

            var replaced = new List<ReplacedFile>();
            Files.Restore("r1", replaced);

            Assert.That(File.Exists(Full("Assets/a.txt")) ? Read("Assets/a.txt") : null, Is.EqualTo(existed ? "old" : null));
            Assert.That(File.ReadAllText(replaced.Single().KeptIn), Is.EqualTo("mine and the user's"));
            Assert.Throws<InvalidOperationException>(() => files.KeepOnUndo("Assets/b.txt"), "It was not reported.");
        }

        [Test]
        public void Copy_made_before_a_change_that_did_not_happen_is_not_a_change()
        {
            Write("Assets/a.txt", "old");
            Write("Assets/a.txt.meta", "old meta");
            Files.For("r1").Backup("Assets/a.txt");
            Files.For("r2").RegisterCreated("Assets/b.txt");
            Assert.That(new[] { "r1", "r2", "r3" }.Select(Files.HasChanged), Is.All.False);

            Write("Assets/b.txt", "new");
            Write("Assets/a.txt.meta", "new meta");
            Assert.That(new[] { "r1", "r2" }.Select(Files.HasChanged), Is.All.True);

            Write("Assets/a.txt.meta", "old meta");
            Assert.That(Files.HasChanged("r1"), Is.False);
            File.Delete(Full("Assets/a.txt"));
            Assert.That(Files.HasChanged("r1"), Is.True);
        }

        [Test]
        public void Only_what_the_undo_does_not_remove_counts_as_added_to_a_new_folder()
        {
            Files.For("r1").RegisterCreated("Assets/New");
            Files.For("r1").RegisterCreated("Assets/New/Sub/a.txt");
            Directory.CreateDirectory(Full("Assets/New/Sub"));
            Write("Assets/New/Sub/a.txt", "made");
            Write("Assets/New/Sub.meta", "by Unity");
            Files.RecordOutcome("r1");
            Assert.That(Files.FindLaterChanges(new[] { "r1" }).Added, Is.Empty);

            Write("Assets/New/b.txt", "user");
            Files.For("r2").Backup("Assets/New/b.txt");
            Files.For("r2").Backup("Assets/New/Sub/a.txt");
            Write("Assets/New/Sub/c.txt", "user");
            Files.RecordOutcome("r2");

            Assert.That(Files.FindLaterChanges(new[] { "r2", "r1" }).Added, Is.EquivalentTo(new[] { "Assets/New/b.txt", "Assets/New/Sub/c.txt" }));
            var left = new List<string>();
            Files.Restore("r2", new List<ReplacedFile>(), left);
            Files.Restore("r1", new List<ReplacedFile>(), left);
            Assert.That(left, Is.EqualTo(new[] { "Assets/New" }));
            Assert.That(Read("Assets/New/b.txt"), Is.EqualTo("user"));
            Assert.That(Read("Assets/New/Sub/c.txt"), Is.EqualTo("user"));
            Assert.That(File.Exists(Full("Assets/New/Sub/a.txt")), Is.False);
        }

        // ----- files that the editor has open -----

        [Test]
        public void Open_file_is_gone_when_the_editor_looks_and_comes_back_restored()
        {
            ChangeOpenScene();
            var seen = true;
            _store.OpenFiles.OnRefresh = () => seen = File.Exists(Full(Scene)) || File.Exists(Full(Scene + ".meta"));

            var restored = Files.Restore("r1");

            Assert.That(restored, Is.EqualTo(new[] { Scene }));
            Assert.That(_store.OpenFiles.Refreshes, Is.EqualTo(1));
            Assert.That(seen, Is.False);
            AssertScene("old");
            Assert.That(Directory.GetDirectories(_store.BackupsDirectory), Is.Empty);
        }

        [Test]
        public void Open_file_that_is_the_same_is_not_touched()
        {
            ChangeOpenScene("old");
            var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Full(Scene), time);

            Files.Restore("r1");

            Assert.That(File.GetLastWriteTimeUtc(Full(Scene)), Is.EqualTo(time));
            Assert.That(_store.OpenFiles.Refreshes, Is.Zero);
        }

        [TestCase("0.bak", false, "its copy is missing")]
        [TestCase("0.bak", true, "its copy is damaged")]
        [TestCase("0.meta.bak", false, "the copy of its .meta file is missing")]
        [TestCase("0.meta.bak", true, "the copy of its .meta file is damaged")]
        public void Open_file_without_a_good_copy_stays(string copy, bool damage, string reason)
        {
            ChangeOpenScene();
            var path = Path.Combine(_store.BackupsDirectory, "r1", copy);
            if (damage)
            {
                File.WriteAllText(path, "ol");
            }
            else
            {
                File.Delete(path);
            }

            AssertNotRestored(reason);

            Assert.That(_store.OpenFiles.Refreshes, Is.Zero, "Nothing was removed.");
        }

        [TestCase("")]
        [TestCase(".meta")]
        public void Open_file_that_is_locked_stays(string extension)
        {
            ChangeOpenScene();

            using (new FileStream(Full(Scene + extension), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                AssertNotRestored(Scene);
            }

            Assert.That(Files.Restore("r1"), Has.Count.EqualTo(1), "Another attempt is possible.");
            AssertScene("old");
        }

        [Test]
        public void Open_file_comes_back_when_the_editor_fails_after_the_removal()
        {
            Write("Assets/b.txt", "old");
            Files.For("r1").Backup("Assets/b.txt");
            Write("Assets/b.txt", "new");
            ChangeOpenScene();
            _store.OpenFiles.OnRefresh = () => throw new InvalidOperationException("on purpose");

            AssertNotRestored("InvalidOperationException: on purpose");

            Assert.That(Read("Assets/b.txt"), Is.EqualTo("old"), "The other files are restored.");
            _store.OpenFiles.OnRefresh = null;
            Files.Restore("r1");
            AssertScene("old");
        }

        [Test]
        public void Open_file_comes_back_when_the_copy_fails_after_the_removal()
        {
            ChangeOpenScene();
            _store.OpenFiles.OnRefresh = () => File.Delete(Path.Combine(_store.BackupsDirectory, "r1", "0.bak"));

            AssertNotRestored(Scene);
        }

        [Test]
        public void Open_file_that_cannot_be_put_back_is_kept_until_the_next_start()
        {
            ChangeOpenScene();
            _store.OpenFiles.OnRefresh = () => Directory.CreateDirectory(Full(Scene));

            var error = Assert.Throws<IOException>(() => Files.Restore("r1"));

            Assert.That(error.Message, Does.Contain("0.current"));
            Files.Prune(_ => false);
            Directory.Delete(Full(Scene));
            File.Delete(Full(Scene + ".meta"));

            _store.Reload();
            Files.PutBackInterrupted();

            Assert.That(Read(Scene), Is.EqualTo("new"), "No cleaning removes the only copy.");
            Files.Prune(_ => false);
            Assert.That(Directory.GetDirectories(_store.BackupsDirectory), Is.Empty);
        }

        [Test]
        public void Meta_of_an_open_file_stays_when_it_has_no_copy()
        {
            Write(Scene, "old");
            Files.For("r1").Backup(Scene);
            Write(Scene, "new");
            Write(Scene + ".meta", "made later");
            _store.OpenFiles.Paths.Add(Scene);

            Files.Restore("r1");

            Assert.That(Read(Scene), Is.EqualTo("old"));
            Assert.That(Read(Scene + ".meta"), Is.EqualTo("made later"));
        }

        [Test]
        public void Command_without_files_has_nothing_to_restore()
        {
            Assert.That(Files.Restore("r1"), Is.Empty);
            Assert.That(Files.GetChanges("r1"), Is.Empty);
        }

        [Test]
        public void Copies_of_forgotten_commands_are_removed()
        {
            Write("Assets/a.txt", "old");
            Files.For("r1").Backup("Assets/a.txt");
            Files.For("r2").Backup("Assets/a.txt");
            Directory.CreateDirectory(Path.Combine(_store.BackupsDirectory, "not.ours"));

            Files.Prune(requestId => requestId == "r2");

            Assert.That(Directory.GetDirectories(_store.BackupsDirectory).Select(Path.GetFileName),
                Is.EquivalentTo(new[] { "r2", "not.ours" }));
            Files.Prune(_ => false);
            Assert.That(Directory.GetDirectories(_store.BackupsDirectory).Select(Path.GetFileName), Is.EqualTo(new[] { "not.ours" }));
        }

        [TestCase("..")]
        [TestCase("a/b")]
        [TestCase("")]
        public void Request_id_that_cannot_name_a_folder_is_refused(string requestId)
        {
            Assert.That(() => Files.For(requestId).RegisterCreated("Assets/a.txt"), Throws.ArgumentException);
        }

        // The command r1 has changed a scene that is open.
        private void ChangeOpenScene(string content = "new")
        {
            Write(Scene, "old");
            Write(Scene + ".meta", "meta old");
            Files.For("r1").Backup(Scene);
            Write(Scene, content);
            Write(Scene + ".meta", "meta " + content);
            _store.OpenFiles.Paths.Add(Scene);
        }

        private void AssertScene(string content)
        {
            Assert.That(Read(Scene), Is.EqualTo(content));
            Assert.That(Read(Scene + ".meta"), Is.EqualTo("meta " + content));
        }

        private void AssertNotRestored(string reason)
        {
            var error = Assert.Throws<IOException>(() => Files.Restore("r1"));
            Assert.That(error.Message, Does.Contain(reason));
            AssertScene("new");
            Assert.That(Directory.GetFiles(Full("Assets"), "*.tmp"), Is.Empty);
            Assert.That(Directory.GetFiles(Path.Combine(_store.BackupsDirectory, "r1"), "*.current"), Is.Empty);
        }

        // With what Unity does not import: hidden files and folders, an empty folder, a .meta file without an owner.
        private void MakeFolder(string folder)
        {
            Write(folder + ".meta", "meta of the folder");
            Write(folder + "/a.txt", "a");
            Write(folder + "/a.txt.meta", "meta a");
            Write(folder + "/Sub/b.txt", "b");
            Write(folder + "/Sub.meta", "meta of sub");
            Write(folder + "/Hidden~/.c", "c");
            Write(folder + "/lost.txt.meta", "no owner");
            Directory.CreateDirectory(Full(folder + "/Empty"));
        }

        private List<string> Snapshot()
        {
            return Directory.GetFileSystemEntries(Full("Assets"), "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p + " = " + (File.Exists(p) ? File.ReadAllText(p) : "folder")).ToList();
        }

        private string Full(string path)
        {
            return Path.Combine(_store.ProjectRoot, path);
        }

        private void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path)));
            File.WriteAllText(Full(path), text);
        }

        private string Read(string path)
        {
            return File.ReadAllText(Full(path));
        }
    }
}
