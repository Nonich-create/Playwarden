using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using UnityAiBridge.Editor.History;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>The files of checkpoints, on a project that is only a folder.</summary>
    public class CheckpointStoreTests
    {
        private string _root;
        private string _project;
        private string _data;
        private CheckpointStore _store;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            _project = Path.Combine(_root, "project");
            _data = Path.Combine(_root, "checkpoints");
            Write("Assets/a.txt", "a1");
            Write("Assets/a.txt.meta", "guid a");
            Write("Assets/Sub/b.txt", "b1");
            Write("Packages/manifest.json", "{}");
            Write("ProjectSettings/Tags.asset", "tags");
            Directory.CreateDirectory(Full("Assets/Empty"));
            _store = new CheckpointStore(_project, _data);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var link in Directory.GetDirectories(_project, "*", SearchOption.TopDirectoryOnly).SelectMany(d => Directory.GetDirectories(d))
                         .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0))
            {
                // The link itself, not what it leads to.
                Directory.Delete(link);
            }

            foreach (var file in Directory.GetFiles(_project, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, true);
        }

        // ----- making -----

        [Test]
        public void Checkpoint_has_every_file_and_folder_and_each_content_once()
        {
            Write("Assets/copy.txt", "a1");
            Write("Assets/nothing.txt", "");

            var checkpoint = Create("first");

            Assert.That(checkpoint.Files.Select(f => f.Path), Is.EquivalentTo(new[]
            {
                "Assets/a.txt", "Assets/a.txt.meta", "Assets/copy.txt", "Assets/nothing.txt", "Assets/Sub/b.txt",
                "Packages/manifest.json", "ProjectSettings/Tags.asset"
            }));
            Assert.That(checkpoint.Folders, Is.EquivalentTo(new[] { "Assets/Empty", "Assets/Sub" }));
            Assert.That(Blobs().Length, Is.EqualTo(6), "Two files have the same content.");
            foreach (var file in checkpoint.Files)
            {
                Assert.That(File.ReadAllBytes(Path.Combine(_data, "blobs", file.Hash)), Is.EqualTo(File.ReadAllBytes(Full(file.Path))), file.Path);
            }

            var read = _store.Read(checkpoint.Id);
            Assert.That(read.Files.Select(f => (f.Path, f.Hash)), Is.EqualTo(checkpoint.Files.Select(f => (f.Path, f.Hash))));
            Assert.That((read.Name, read.FileCount, read.Bytes), Is.EqualTo(("first", 7, checkpoint.Files.Sum(f => f.Size))));
        }

        [Test]
        public void File_larger_than_the_buffer_is_copied_whole_and_restored()
        {
            var big = new byte[3 * 1024 * 1024 + 17];
            new System.Random(1).NextBytes(big);
            File.WriteAllBytes(Full("Assets/big.bytes"), big);
            var checkpoint = Create("big");
            File.Delete(Full("Assets/big.bytes"));

            Restore(checkpoint);

            Assert.That(File.ReadAllBytes(Full("Assets/big.bytes")), Is.EqualTo(big));
        }

        [Test]
        public void Files_with_the_same_size_and_time_are_not_read_again()
        {
            Age("Assets/a.txt");
            Age("Assets/Sub/b.txt");
            var first = Create("first");
            Write("Assets/Sub/b.txt", "b2");

            // Nobody can read it now, and nobody has to.
            Checkpoint second;
            using (new FileStream(Full("Assets/a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                second = Create("second");
            }

            Assert.That(HashOf(second, "Assets/a.txt"), Is.EqualTo(HashOf(first, "Assets/a.txt")));
            Assert.That(HashOf(second, "Assets/Sub/b.txt"), Is.Not.EqualTo(HashOf(first, "Assets/Sub/b.txt")), "It has the same size and another time.");
        }

        [Test]
        public void File_written_right_before_a_checkpoint_is_read_again_although_its_time_is_the_same()
        {
            var first = Create("first");
            var time = File.GetLastWriteTimeUtc(Full("Assets/a.txt"));
            File.WriteAllText(Full("Assets/a.txt"), "a2");
            File.SetLastWriteTimeUtc(Full("Assets/a.txt"), time);

            var second = Create("second");

            Assert.That(HashOf(second, "Assets/a.txt"), Is.Not.EqualTo(HashOf(first, "Assets/a.txt")));
        }

        [Test]
        public void File_that_cannot_be_read_stops_the_checkpoint_and_nothing_is_left_of_it()
        {
            IOException error;
            using (new FileStream(Full("Assets/Sub/b.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                error = Assert.Throws<IOException>(() => Create("first"));
            }

            Assert.That(error.Message, Does.StartWith("Assets/Sub/b.txt cannot be copied"));
            Assert.That(_store.List(out _), Is.Empty, "A checkpoint without a file would delete that file when it is restored.");
            Assert.That(Blobs(), Is.Empty);
        }

        [Test]
        public void Too_little_space_is_found_out_before_the_first_copy()
        {
            var store = new CheckpointStore(_project, _data, freeBytes: _ => 10);

            var error = Assert.Throws<IOException>(() => store.Create(new Checkpoint { Name = "x" }, null, default));

            Assert.That(error.Message, Does.Contain("too little free space"));
            Assert.That(Blobs(), Is.Empty);
        }

        [Test]
        public void Cancelled_checkpoint_leaves_nothing()
        {
            using var cancel = new CancellationTokenSource();

            Assert.Throws<OperationCanceledException>(() => _store.Create(new Checkpoint { Name = "x" }, (_, __) => cancel.Cancel(), cancel.Token));

            Assert.That(_store.List(out _), Is.Empty);
            Assert.That(Blobs(), Is.Empty);
        }

        // ----- restoring -----

        [Test]
        public void Changed_new_and_deleted_files_and_folders_are_as_in_the_checkpoint()
        {
            var checkpoint = Create("first");
            var before = Snapshot();
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            Write("Assets/New/Deep/c.txt", "c");
            Directory.CreateDirectory(Full("Assets/NewEmpty"));
            File.Delete(Full("Assets/a.txt.meta"));
            Directory.Delete(Full("Assets/Sub"), true);
            Directory.Delete(Full("Assets/Empty"));
            Write("ProjectSettings/Tags.asset", "other");
            Write("Packages/manifest.json", "{ }");

            var left = Restore(checkpoint);

            Assert.That(left, Is.Empty);
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Files_that_are_the_same_are_not_touched()
        {
            Age("Assets/a.txt");
            var time = File.GetLastWriteTimeUtc(Full("Assets/a.txt"));
            var checkpoint = Create("first");
            Write("Assets/new.txt", "new");

            Restore(checkpoint);

            Assert.That(File.GetLastWriteTimeUtc(Full("Assets/a.txt")), Is.EqualTo(time), "Unity would import it again.");
        }

        [Test]
        public void Folder_comes_back_where_a_file_is_now_and_a_file_where_a_folder_is()
        {
            var checkpoint = Create("first");
            var before = Snapshot();
            Directory.Delete(Full("Assets/Sub"), true);
            Write("Assets/Sub", "a file");
            File.Delete(Full("Assets/a.txt"));
            Write("Assets/a.txt/inner.txt", "inside");

            Restore(checkpoint);

            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void File_that_was_renamed_only_in_its_case_gets_its_name_back()
        {
            var checkpoint = Create("first");
            File.Move(Full("Assets/a.txt"), Full("Assets/x"));
            File.Move(Full("Assets/x"), Full("Assets/A.TXT"));

            Restore(checkpoint);

            Assert.That(Directory.GetFiles(Full("Assets")).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.txt", "a.txt.meta" }));
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("a1"));
        }

        [Test]
        public void Version_control_folders_are_neither_copied_nor_deleted()
        {
            Write("Packages/mine/package.json", "{}");
            Write("Packages/mine/.git/objects/1", "history");
            var checkpoint = Create("first");
            Write("Packages/mine/.git/objects/2", "later history");
            Write("Packages/other/.git/HEAD", "ref");
            Write("Packages/other/package.json", "{}");

            var left = Restore(checkpoint);

            Assert.That(checkpoint.Files.Select(f => f.Path), Has.None.Contains(".git"));
            Assert.That(Read("Packages/mine/.git/objects/2"), Is.EqualTo("later history"));
            Assert.That(Read("Packages/other/.git/HEAD"), Is.EqualTo("ref"));
            Assert.That(File.Exists(Full("Packages/other/package.json")), Is.False);
            Assert.That(left, Is.EqualTo(new[] { "Packages/other" }), "The folder stays with what is in no checkpoint.");
        }

        [Test]
        [Platform(Include = "Win")]
        public void What_a_link_leads_to_is_neither_copied_nor_changed()
        {
            var outside = Path.Combine(_root, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "shared.txt"), "shared");
            MakeLink("Assets/Link", outside);
            var checkpoint = Create("first");
            File.WriteAllText(Path.Combine(outside, "shared.txt"), "changed");
            File.WriteAllText(Path.Combine(outside, "later.txt"), "later");

            Restore(checkpoint);

            Assert.That(checkpoint.Links, Is.EqualTo(new[] { "Assets/Link" }));
            Assert.That(checkpoint.Files.Select(f => f.Path), Has.None.Contains("shared"));
            Assert.That(File.ReadAllText(Path.Combine(outside, "shared.txt")), Is.EqualTo("changed"));
            Assert.That(File.Exists(Path.Combine(outside, "later.txt")), Is.True);

            // A real folder took its place: the checkpoint does not know what it had there.
            Directory.Delete(Full("Assets/Link"));
            Write("Assets/Link/own.txt", "own");
            Restore(checkpoint);
            Assert.That(Read("Assets/Link/own.txt"), Is.EqualTo("own"));
        }

        [Test]
        [Platform(Include = "Win")]
        public void Project_whose_assets_are_those_of_another_one_is_refused()
        {
            var outside = Path.Combine(_root, "outside");
            Directory.Move(Full("Assets"), outside);
            var link = Full("Assets");
            MakeLink("Assets", outside);
            try
            {
                Assert.That(Assert.Throws<IOException>(() => Create("first")).Message, Does.Contain("Assets is a link"));
            }
            finally
            {
                Directory.Delete(link);
                Directory.Move(outside, link);
            }
        }

        [Test]
        public void Excluded_folder_is_neither_copied_nor_changed()
        {
            _store = new CheckpointStore(_project, _data, () => new[] { "Packages/bridge" });
            Write("Packages/bridge/a.cs", "1");
            var checkpoint = Create("first");
            Write("Packages/bridge/a.cs", "2");
            Write("Packages/bridge/Sub/b.cs", "b");

            Restore(checkpoint);

            Assert.That(checkpoint.Excluded, Is.EqualTo(new[] { "Packages/bridge" }));
            Assert.That(checkpoint.Files.Select(f => f.Path), Has.None.Contains("bridge"));
            Assert.That(Read("Packages/bridge/a.cs"), Is.EqualTo("2"));
            Assert.That(Read("Packages/bridge/Sub/b.cs"), Is.EqualTo("b"));
        }

        [Test]
        [Platform(Include = "Win")]
        public void Files_of_a_package_that_is_installed_from_elsewhere_now_are_written_into_the_project()
        {
            // Unity leads every path in this folder of the open project to the cache of packages.
            const string Package = "Packages/com.unity.ugui";
            _project = Path.GetDirectoryName(Application.dataPath);
            var raw = @"\\?\" + Path.Combine(_project, "Packages", "com.unity.ugui");
            var cache = Path.GetFullPath(Package);
            Assert.That(cache, Does.Contain("PackageCache"));
            Directory.CreateDirectory(raw);
            try
            {
                File.WriteAllText(raw + @"\mine.txt", "mine");
                _store = new CheckpointStore(_project, _data);
                var checkpoint = Create("embedded");
                Assert.That(checkpoint.Files.Count(f => f.Path.StartsWith(Package)), Is.EqualTo(1), "Not the files in the cache.");
                Directory.Delete(raw, true);

                Restore(checkpoint);

                Assert.That(File.ReadAllText(raw + @"\mine.txt"), Is.EqualTo("mine"));
                Assert.That(File.Exists(Path.Combine(cache, "mine.txt")), Is.False);
            }
            finally
            {
                File.Delete(Path.Combine(cache, "mine.txt"));
                if (Directory.Exists(raw))
                {
                    Directory.Delete(raw, true);
                }

                _project = Path.Combine(_root, "project");
            }
        }

        // ----- failures -----

        [Test]
        public void Damaged_copy_is_found_out_before_the_first_change()
        {
            var checkpoint = Create("first");
            File.WriteAllText(Path.Combine(_data, "blobs", HashOf(checkpoint, "Assets/a.txt")), "xx");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            var before = Snapshot();
            var (plan, _) = Plan(checkpoint);

            var error = Assert.Throws<IOException>(() => _store.Check(plan, null, default));

            Assert.That(error.Message, Does.Contain("damaged: Assets/a.txt"));
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [TestCase("Assets/a.txt", false, TestName = "Bad_copy_of_a_file_that_will_be_replaced_is_made_again")]
        [TestCase("Assets/new.txt", false, TestName = "Bad_copy_of_a_file_that_will_be_deleted_is_made_again")]
        [TestCase("Assets/new.txt", true, TestName = "Missing_copy_of_a_file_that_will_be_deleted_is_made_again")]
        public void Way_back_is_checked_before_the_first_change(string path, bool missing)
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            var before = Snapshot();
            var (plan, automatic) = Plan(checkpoint);
            Damage(automatic, path, missing);

            _store.Check(plan, null, default);

            Assert.That(File.ReadAllText(Blob(automatic, path)), Is.EqualTo(Read(path)));
            _store.Apply(plan, null);
            Restore(_store.Read(automatic.Id));
            Assert.That(Snapshot(), Is.EqualTo(before), "The automatic checkpoint brings everything back.");
        }

        [TestCase("Assets/a.txt")]
        [TestCase("Assets/new.txt")]
        public void Restore_without_a_way_back_is_refused(string path)
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            var (plan, automatic) = Plan(checkpoint);
            Damage(automatic, path, false);
            Write(path, "changed by another program");
            var before = Snapshot();

            var error = Assert.Throws<IOException>(() => _store.Check(plan, null, default));

            Assert.That(error.Message, Does.Contain("no way back: " + path));
            Assert.That(Snapshot(), Is.EqualTo(before));
        }

        [Test]
        public void Damaged_copy_of_the_right_length_is_replaced_when_the_same_content_is_stored_again()
        {
            var first = Create("first");
            Damage(first, "Assets/a.txt", false);

            // The file was written a moment ago, so it is read again, and it is the same.
            Create("second");

            Assert.That(File.ReadAllText(Blob(first, "Assets/a.txt")), Is.EqualTo("a1"));
            Write("Assets/a.txt", "changed");
            Restore(first);
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("a1"));
        }

        [Test]
        public void Cancelled_checkpoint_does_not_take_away_the_copies_of_another_one()
        {
            var first = Create("first");
            Damage(first, "Assets/a.txt", false);
            using (new FileStream(Full("ProjectSettings/Tags.asset"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Throws<IOException>(() => Create("second"));
            }

            Assert.That(File.Exists(Blob(first, "Assets/a.txt")), Is.True);
        }

        [Test]
        public void Taking_back_never_writes_a_damaged_copy()
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            var (plan, automatic) = Plan(checkpoint);
            _store.Check(plan, null, default);
            _store.Changing = path =>
            {
                if (path == "Assets/a.txt")
                {
                    Damage(automatic, "Assets/new.txt", false);
                    throw new IOException("stopped");
                }
            };

            var error = Assert.Throws<HalfRestoredException>(() => _store.Apply(plan, null));

            Assert.That(error.Message, Does.Contain("Assets/new.txt (its copy in the store is damaged)"));
            Assert.That(File.Exists(Full("Assets/new.txt")), Is.False, "No wrong content under the name of the user's file.");
            Assert.That(Directory.GetFiles(Full("Assets")).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.txt", "a.txt.meta" }), "Nothing is left over.");
        }

        [Test]
        public void Note_about_a_restore_that_cannot_be_deleted_is_reported()
        {
            Create("first");
            _store.WriteState(new RestoreState { Checkpoint = "c", Automatic = "a" });
            using (new FileStream(Path.Combine(_data, "restore.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("is not deleted"));
                Assert.That(_store.ClearState(), Is.False);
            }

            Assert.That(_store.ClearState(), Is.True);
            Assert.That(_store.ReadState(), Is.Null);
            Assert.That(_store.ClearState(), Is.True, "There is none.");
        }

        [Test]
        public void Read_only_and_locked_files_are_found_out_before_the_first_change()
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            File.SetAttributes(Full("Assets/a.txt"), FileAttributes.ReadOnly);
            var (plan, _) = Plan(checkpoint);

            string message;
            using (new FileStream(Full("Assets/new.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                message = Assert.Throws<IOException>(() => _store.Check(plan, null, default)).Message;
            }

            Assert.That(message, Does.Contain("Assets/a.txt (it is read-only").And.Contain("Assets/new.txt (it is in use"));
            File.SetAttributes(Full("Assets/a.txt"), FileAttributes.Normal);
            Assert.DoesNotThrow(() => _store.Check(plan, null, default));
        }

        [Test]
        public void Failure_half_way_takes_back_every_change()
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/New/c.txt", "c");
            Directory.Delete(Full("Assets/Sub"), true);
            Write("ProjectSettings/Tags.asset", "other");
            var before = Snapshot();
            var steps = Steps(checkpoint);
            Assert.That(steps, Is.GreaterThanOrEqualTo(4));

            // At every place where it can happen.
            for (var failing = 1; failing <= steps; failing++)
            {
                var step = 0;
                var number = failing;
                _store.Changing = path =>
                {
                    if (++step == number)
                    {
                        throw new InvalidOperationException("the test stops it");
                    }
                };
                var (plan, _) = Plan(checkpoint);

                var error = Assert.Throws<IOException>(() => _store.Apply(plan, null), failing.ToString());

                Assert.That(error.Message, Does.Contain("the test stops it"));
                Assert.That(Snapshot(), Is.EqualTo(before), $"step {failing}");
            }
        }

        [Test]
        public void Failure_that_cannot_be_taken_back_names_the_files()
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            Write("Assets/new.txt", "new");
            var (plan, before) = Plan(checkpoint);
            _store.Changing = path =>
            {
                if (path == "Assets/a.txt")
                {
                    // The way back for the first file is gone.
                    File.Delete(Path.Combine(_data, "blobs", HashOf(before, "Assets/new.txt")));
                    throw new IOException("stopped");
                }
            };

            var error = Assert.Throws<HalfRestoredException>(() => _store.Apply(plan, null));

            Assert.That(error.Message, Does.StartWith("Assets/a.txt: stopped").And.Contain("could not be put back").And.Contain("Assets/new.txt"));
        }

        [Test]
        public void File_changed_by_another_program_meanwhile_is_not_replaced()
        {
            var checkpoint = Create("first");
            Write("Assets/a.txt", "changed");
            var (plan, _) = Plan(checkpoint);
            Write("Assets/a.txt", "work of the user");

            var error = Assert.Throws<IOException>(() => _store.Apply(plan, null));

            Assert.That(error.Message, Does.Contain("Assets/a.txt: another program has changed the file"));
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("work of the user"));
        }

        [Test]
        public void Copies_cut_off_by_a_crash_are_ignored_and_removed()
        {
            Write("Assets/.abcdefgh.ijk.tmp", "half");
            Write("Assets/.mine.tmp", "of the user");

            var checkpoint = Create("first");
            _store.RemoveLeftovers();

            Assert.That(checkpoint.Files.Select(f => f.Path), Has.None.Contains("abcdefgh").And.Some.EqualTo("Assets/.mine.tmp"));
            Assert.That(File.Exists(Full("Assets/.abcdefgh.ijk.tmp")), Is.False);
            Assert.That(Read("Assets/.mine.tmp"), Is.EqualTo("of the user"));
        }

        // ----- keeping -----

        [Test]
        public void Only_the_newest_are_kept_and_protected_ones()
        {
            var ids = Enumerable.Range(1, CheckpointStore.MaxKept + 2).Select(i =>
            {
                Write("Assets/a.txt", "version " + i);
                return Create("c" + i).Id;
            }).ToList();

            var removed = _store.Prune(new[] { ids[0] });

            Assert.That(removed.Select(c => c.Id), Is.EqualTo(new[] { ids[1], ids[2] }));
            Assert.That(_store.List(out _).Select(c => c.Id), Is.EqualTo(Enumerable.Reverse(ids).Where(i => i != ids[1] && i != ids[2])));
            Restore(_store.Read(ids[0]));
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("version 1"), "Its contents are still there.");
        }

        [Test]
        public void Deleting_frees_only_what_no_other_checkpoint_has()
        {
            var first = Create("first");
            Write("Assets/a.txt", "a-second");
            var second = Create("second");

            var freed = _store.Delete(second.Id);

            Assert.That(freed, Is.EqualTo(8));
            Assert.That(Blobs(), Is.EquivalentTo(first.Files.Select(f => f.Hash).Distinct()));
            Restore(first);
            Assert.That(Read("Assets/a.txt"), Is.EqualTo("a1"));
        }

        [Test]
        public void Unreadable_list_is_reported_and_no_content_is_deleted_while_it_is_there()
        {
            var first = Create("first");
            Write("Assets/a.txt", "a-second");
            var second = Create("second");
            File.WriteAllText(Path.Combine(_data, first.Id + ".json"), "{ broken");
            var blobs = Blobs();

            var list = _store.List(out var damaged);
            _store.Delete(second.Id);

            Assert.That(list.Select(c => c.Id), Is.EqualTo(new[] { second.Id }));
            Assert.That(damaged, Is.EqualTo(new[] { first.Id }));
            Assert.That(Blobs(), Is.EqualTo(blobs), "Nobody knows which of them it needs.");
            Assert.That(_store.Exists(first.Id), Is.True);
            _store.Delete(first.Id);
            Assert.That(Blobs(), Is.Empty);
        }

        [TestCase("../../project/Assets/a")]
        [TestCase("restore")]
        [TestCase("")]
        public void Only_ids_of_checkpoints_name_files(string id)
        {
            Create("first");
            _store.WriteState(new RestoreState { Checkpoint = "c", Automatic = "a" });

            Assert.That(_store.Exists(id), Is.False);
            Assert.That(_store.List(out var damaged).Count, Is.EqualTo(1));
            Assert.That(damaged, Is.Empty);
        }

        [Test]
        public void Thousands_of_files_are_looked_through_quickly_when_nothing_has_changed()
        {
            for (var i = 0; i < 2000; i++)
            {
                Write($"Assets/Many/{i % 20}/{i}.txt", "content " + i);
                Age($"Assets/Many/{i % 20}/{i}.txt");
            }

            Create("first");
            var watch = Stopwatch.StartNew();
            var second = new Checkpoint { Name = "second" };
            var added = _store.Create(second, null, default);

            Assert.That(added, Is.Zero);
            Assert.That(second.Files.Count, Is.EqualTo(2005));
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(10000));
            UnityEngine.Debug.Log($"2000 unchanged files: {watch.ElapsedMilliseconds} ms");
        }

        [Test]
        [Explicit("Tells what the copying to the disk itself and the check of the way back cost.")]
        [Timeout(900000)]
        public void Cost_of_a_restore()
        {
            var content = new byte[1024 * 1024];
            new System.Random(1).NextBytes(content);
            for (var i = 0; i < 2000; i++)
            {
                Write($"Assets/Small/{i % 20}/{i}.txt", "content " + i);
            }

            for (var i = 0; i < 1000; i++)
            {
                content[0] = (byte)i;
                content[1] = (byte)(i / 256);
                File.WriteAllBytes(Full($"Assets/big{i}.bytes"), content);
            }

            var watch = Stopwatch.StartNew();
            var first = Create("first");
            var create = watch.ElapsedMilliseconds;
            for (var i = 0; i < 1000; i++)
            {
                content[0] = (byte)i;
                content[1] = (byte)(i / 256);
                content[2]++;
                File.WriteAllBytes(Full($"Assets/big{i}.bytes"), content);
            }

            var (plan, _) = Plan(first);
            watch.Restart();
            _store.Check(plan, null, default);
            var check = watch.ElapsedMilliseconds;
            watch.Restart();
            _store.Apply(plan, null);
            var apply = watch.ElapsedMilliseconds;
            watch.Restart();
            Assert.That(_store.Flush(plan, null), Is.True);
            var flush = watch.ElapsedMilliseconds;
            for (var i = 0; i < 2000; i++)
            {
                Write($"Assets/Small/{i % 20}/{i}.txt", "another " + i);
            }

            (plan, _) = Plan(first);
            watch.Restart();
            _store.Apply(plan, null);
            var applySmall = watch.ElapsedMilliseconds;
            watch.Restart();
            Assert.That(_store.Flush(plan, null), Is.True);
            UnityEngine.Debug.Log(
                $"COST create 2000 small and 1 GB: {create} ms, check 1 GB changed: {check} ms, apply: {apply} ms, write through: {flush} ms; "
                + $"apply {plan.Write.Count} small: {applySmall} ms, write through: {watch.ElapsedMilliseconds} ms");
        }

        // ----- helpers -----

        private Checkpoint Create(string name)
        {
            var checkpoint = new Checkpoint { Name = name };
            _store.Create(checkpoint, null, default);
            return checkpoint;
        }

        private (RestorePlan Plan, Checkpoint Before) Plan(Checkpoint target)
        {
            var before = new Checkpoint { Name = "before", Automatic = true };
            _store.Create(before, null, default);
            return (CheckpointStore.Compare(before, _store.Read(target.Id)), before);
        }

        private List<string> Restore(Checkpoint target)
        {
            var (plan, _) = Plan(target);
            _store.Check(plan, null, default);
            return _store.Apply(plan, null);
        }

        private int Steps(Checkpoint target)
        {
            var (plan, _) = Plan(target);
            return plan.Write.Count + plan.Delete.Count;
        }

        private string Blob(Checkpoint checkpoint, string path)
        {
            return Path.Combine(_data, "blobs", HashOf(checkpoint, path));
        }

        // The length stays the same, as after a bad sector or a loss of power.
        private void Damage(Checkpoint checkpoint, string path, bool missing)
        {
            var blob = Blob(checkpoint, path);
            if (missing)
            {
                File.Delete(blob);
            }
            else
            {
                File.WriteAllText(blob, new string('?', (int)new FileInfo(blob).Length));
            }
        }

        private static string HashOf(Checkpoint checkpoint, string path)
        {
            return checkpoint.Files.Single(f => f.Path == path).Hash;
        }

        private string[] Blobs()
        {
            var folder = Path.Combine(_data, "blobs");
            return Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(n => n).ToArray() : new string[0];
        }

        private List<string> Snapshot()
        {
            return Directory.GetFileSystemEntries(_project, "*", SearchOption.AllDirectories)
                .Select(e => e.Substring(_project.Length) + (File.Exists(e) ? " = " + File.ReadAllText(e) : "/")).OrderBy(e => e, StringComparer.Ordinal).ToList();
        }

        private void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(path)));
            File.WriteAllText(Full(path), content);
        }

        private string Read(string path)
        {
            return File.ReadAllText(Full(path));
        }

        // Otherwise it counts as written a moment ago.
        private void Age(string path)
        {
            File.SetLastWriteTimeUtc(Full(path), DateTime.UtcNow.AddMinutes(-5));
        }

        private string Full(string path)
        {
            return Path.Combine(_project, path);
        }

        private void MakeLink(string path, string target)
        {
            using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Full(path).Replace('/', '\\')}\" \"{target}\"")
                   {
                       CreateNoWindow = true, UseShellExecute = false
                   }))
            {
                process.WaitForExit();
                Assert.That(process.ExitCode, Is.Zero, "The link was not made.");
            }
        }
    }
}
