using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tests.Components;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>Keys of a test in the place of PlayerPrefs.</summary>
    internal sealed class FakePrefs : IPrefsStore
    {
        /// <summary>An int, a float or a string by its key.</summary>
        public Dictionary<string, object> Values { get; } = new Dictionary<string, object>();

        /// <summary>False for a system that cannot list the keys: they are read by name only.</summary>
        public bool CanList { get; set; } = true;

        /// <summary>A key that the list leaves out, as one whose name is not understood.</summary>
        public string Hidden { get; set; }

        /// <summary>A key that cannot be written.</summary>
        public string Refused { get; set; }

        /// <summary>How many times the keys were put on the disk.</summary>
        public int Saves { get; private set; }

        public List<SavePref> List(out bool complete)
        {
            complete = CanList && Hidden == null;
            return CanList ? Values.Keys.Where(k => k != Hidden).Select(Get).ToList() : new List<SavePref>();
        }

        public void Set(SavePref pref)
        {
            var once = OnSet;
            OnSet = null;
            once?.Invoke();
            if (pref.Key == Refused)
            {
                throw new PlayerPrefsException("Could not store the key");
            }

            Values[pref.Key] = pref.Value;
        }

        public void Delete(string key)
        {
            Values.Remove(key);
        }

        public void DeleteAll()
        {
            Values.Clear();
        }

        public void Save()
        {
            Saves++;
        }

        /// <summary>Run once, at the start of the next <see cref="Set"/>: what happens to the files in the middle of a call.</summary>
        public Action OnSet { get; set; }

        public SavePref Get(string key)
        {
            if (!Values.TryGetValue(key, out var value))
            {
                return null;
            }

            return new SavePref { Key = key, Value = value, Type = value is int ? SavePref.Int : value is float ? SavePref.Float : SavePref.String };
        }
    }

    /// <summary>
    /// What the editor remembers of the saves since it was started. A test starts without it and gives it back: the agent may have changed the saves of
    /// the test project before the run.
    /// </summary>
    internal sealed class SessionMemory
    {
        private static readonly string[] Keys = { "Playwarden.saveSnapshots", "Playwarden.editedSaves" };

        private readonly string[] _values = Keys.Select(key => SessionState.GetString(key, "")).ToArray();

        public static SessionMemory SetAside()
        {
            var memory = new SessionMemory();
            SaveSnapshots.ForgetSession();
            return memory;
        }

        public void PutBack()
        {
            SaveSnapshots.ForgetSession();
            for (var i = 0; i < Keys.Length; i++)
            {
                if (_values[i].Length > 0)
                {
                    SessionState.SetString(Keys[i], _values[i]);
                }
            }
        }
    }

    /// <summary>The tools of saves through the real dispatcher, in a folder and with keys of the test.</summary>
    public class SaveDataToolsTests
    {
        private const string PrefsKey = "Playwarden.tests.savedata";
        private const string GetTool = "get_save_data";
        private const string SnapshotTool = "snapshot_saves";
        private const string RestoreTool = "restore_saves";
        private const string DeleteTool = "delete_save_snapshot";
        private const string SetTool = "set_save_data";

        private DispatcherHarness _bridge;
        private FakePrefs _prefs;
        private string _folder;
        private string _root;
        private string _store;
        private int _number;
        private SessionMemory _session;

        private static bool OnWindows => Path.DirectorySeparatorChar == '\\';

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(Path.GetTempPath(), "pwd-saves-" + Guid.NewGuid().ToString("N"));
            _root = Path.Combine(_folder, "saves");
            Directory.CreateDirectory(_root);
            // Beside the saves: no path may lead to it.
            File.WriteAllText(Path.Combine(_folder, "secret.txt"), "the secret");
            _prefs = new FakePrefs();
            _store = Path.Combine(_folder, "library", "SaveSnapshots");
            _session = SessionMemory.SetAside();
            SaveStore.RootOverride = _root;
            SavePrefs.Override = _prefs;
            SaveSnapshots.FolderOverride = _store;
            _bridge = new DispatcherHarness(PrefsKey, TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(SaveDataTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            SaveStore.RootOverride = null;
            SavePrefs.Override = null;
            SaveSnapshots.FolderOverride = null;
            SaveSnapshots.ResetLimits();
            _session.PutBack();
            _bridge?.Dispose();
            foreach (var file in Directory.GetFiles(_folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_folder, true);
        }

        [Test]
        public void Without_saves_there_are_no_files_and_no_keys([Values] bool folderExists)
        {
            if (!folderExists)
            {
                Directory.Delete(_root);
            }

            var data = Ok(new { });

            Assert.That(data["files"], Is.Empty);
            Assert.That(data["prefs"], Is.Empty);
            Assert.That((int)data["total"], Is.Zero);
            Assert.That((bool)data["prefsListed"], Is.True);
            Assert.That(data["nextCursor"], Is.Null);
            Assert.That(data["prefsTruncated"], Is.Null);
            Assert.That((string)data["root"], Does.EndWith("/saves").And.Not.Contain("\\"));
        }

        [Test]
        public void Files_of_all_folders_are_listed_in_parts()
        {
            Put("settings.json", "{}");
            Put("slots/1/hero.json", "hero");
            Put("slots/auto.json", "");
            Put("профиль.txt", "я");
            File.SetLastWriteTimeUtc(Path.Combine(_root, "settings.json"), new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc));

            var first = Ok(new { limit = 3 });
            var second = Ok(new { limit = 3, cursor = (string)first["nextCursor"] });

            Assert.That(first["files"].Select(f => (string)f["path"]), Is.EqualTo(new[] { "settings.json", "slots/1/hero.json", "slots/auto.json" }));
            Assert.That(first["files"].Select(f => (long)f["size"]), Is.EqualTo(new[] { 2L, 4L, 0L }));
            Assert.That((string)first["files"][0]["modified"], Is.EqualTo("2026-05-06T07:08:09Z"));
            Assert.That((int)first["total"], Is.EqualTo(4));
            Assert.That(second["files"].Select(f => (string)f["path"]), Is.EqualTo(new[] { "профиль.txt" }));
            Assert.That((long)second["files"][0]["size"], Is.EqualTo(2));
            Assert.That((int)second["total"], Is.EqualTo(4));
            Assert.That(second["nextCursor"], Is.Null);
        }

        [Test]
        public void Text_file_is_given_with_its_text_and_hash()
        {
            Put("slots/abc.txt", "abc");
            Put("ru.json", "{\"имя\": \"Ёж 🦔\"}\r\n");
            Put("empty.txt", "");

            var plain = Ok(new { file = "slots/abc.txt" });
            var russian = Ok(new { file = "ru.json" });
            var empty = Ok(new { file = "empty.txt" });

            Assert.That((string)plain["path"], Is.EqualTo("slots/abc.txt"));
            Assert.That((string)plain["text"], Is.EqualTo("abc"));
            Assert.That((long)plain["size"], Is.EqualTo(3));
            Assert.That((string)plain["sha256"], Is.EqualTo("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
            Assert.That((bool)plain["binary"], Is.False);
            Assert.That(plain["truncated"], Is.Null);
            Assert.That(plain["files"], Is.Null, "Only the file.");
            Assert.That((string)russian["text"], Is.EqualTo("{\"имя\": \"Ёж 🦔\"}\r\n"));
            Assert.That((string)empty["text"], Is.Empty);
            Assert.That((bool)empty["binary"], Is.False);
            Assert.That((long)empty["size"], Is.Zero);
        }

        [Test]
        public void Binary_file_is_given_with_its_size_and_hash_only()
        {
            var late = Encoding.ASCII.GetBytes(new string('a', 100000));
            late[99999] = 0;
            Put("zero.dat", new byte[] { 97, 98, 0, 99 });
            Put("invalid.dat", new byte[] { 97, 0xFF, 0xFE, 98 });
            Put("torn.dat", new byte[] { 97, 0xD1 });
            Put("late.dat", late);

            foreach (var (name, size) in new[] { ("zero.dat", 4L), ("invalid.dat", 4L), ("torn.dat", 2L), ("late.dat", 100000L) })
            {
                var data = Ok(new { file = name });

                Assert.That((bool)data["binary"], Is.True, name);
                Assert.That(data["text"], Is.Null, name);
                Assert.That(data["truncated"], Is.Null, name);
                Assert.That((long)data["size"], Is.EqualTo(size), name);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var hash = sha.ComputeHash(File.ReadAllBytes(Path.Combine(_root, name)));
                    Assert.That((string)data["sha256"], Is.EqualTo(string.Concat(hash.Select(b => b.ToString("x2")))), name);
                }
            }
        }

        [Test]
        public void Long_text_is_cut_and_the_size_is_of_the_whole_file()
        {
            Put("full.txt", new string('x', 30000));
            Put("over.txt", new string('x', 30001));
            // Letters of two bytes after one of one byte: some letter lies across the parts in which the file is read.
            Put("long.txt", "a" + new string('я', 50000));
            Put("pair.txt", new string('x', 29999) + "🦔 and more");

            var full = Ok(new { file = "full.txt" });
            var over = Ok(new { file = "over.txt" });
            var longer = Ok(new { file = "long.txt" });
            var pair = Ok(new { file = "pair.txt" });

            Assert.That(((string)full["text"]).Length, Is.EqualTo(30000));
            Assert.That(full["truncated"], Is.Null);
            Assert.That(((string)over["text"]).Length, Is.EqualTo(30000));
            Assert.That((bool)over["truncated"], Is.True);
            Assert.That((string)longer["text"], Is.EqualTo("a" + new string('я', 29999)));
            Assert.That((bool)longer["truncated"], Is.True);
            Assert.That((long)longer["size"], Is.EqualTo(100001));
            Assert.That((string)pair["text"], Is.EqualTo(new string('x', 29999)), "No half of a character.");
            Assert.That((bool)pair["truncated"], Is.True);
        }

        [TestCase("")]
        [TestCase("..")]
        [TestCase("../secret.txt")]
        [TestCase("slots/../../secret.txt")]
        [TestCase("slots/..")]
        [TestCase("./slot.txt")]
        [TestCase("/secret.txt")]
        [TestCase("slots//slot.txt")]
        [TestCase("slots/")]
        public void Path_that_is_not_a_plain_relative_one_is_refused(string path)
        {
            AssertRefusedPath(path);
        }

        [TestCase("..\\secret.txt")]
        [TestCase("slots\\..\\..\\secret.txt")]
        [TestCase("C:/Windows/win.ini")]
        [TestCase("C:secret.txt")]
        [TestCase("\\\\server\\share\\file.txt")]
        [TestCase(".. /secret.txt")]
        [TestCase("slot.txt.")]
        [TestCase("slot.txt:stream")]
        [TestCase("slots/NUL")]
        [TestCase("con.txt")]
        [TestCase("slot?.txt")]
        public void Path_that_Windows_reads_in_another_way_is_refused(string path)
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows reads these paths so.");
            }

            AssertRefusedPath(path);
        }

        [Test]
        public void Absolute_path_is_refused_also_when_it_leads_to_a_save()
        {
            Put("slot.txt", "slot");

            AssertRefusedPath(Path.Combine(_root, "slot.txt"));
            AssertRefusedPath(Path.Combine(_folder, "secret.txt"));
        }

        [Test]
        public void Missing_file_and_a_folder_have_their_own_errors()
        {
            Put("slots/slot.txt", "slot");

            var missing = Fails(new { file = "slots/other.txt" }, ToolErrorCodes.ObjectNotFound);
            var noFolder = Fails(new { file = "other/slot.txt" }, ToolErrorCodes.ObjectNotFound);
            var folder = Fails(new { file = "slots" }, ToolErrorCodes.InvalidArguments);

            Assert.That(missing.Message, Does.Contain("'slots/other.txt'"));
            Assert.That(noFolder.Message, Does.Contain("'other/slot.txt'"));
            Assert.That(folder.Message, Does.Contain("is a folder"));
        }

        [Test]
        public void File_that_another_program_holds_is_named_and_the_user_is_not()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            Put("slot.txt", "slot");
            using (new FileStream(Path.Combine(_root, "slot.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var error = Fails(new { file = "slot.txt" }, ToolErrorCodes.ToolFailed);

                Assert.That(error.Message, Does.Contain("'slot.txt'").And.Not.Contain(Home()));
            }

            Assert.That((string)Ok(new { file = "slot.txt" })["text"], Is.EqualTo("slot"));
        }

        [Test]
        public void Link_to_another_place_is_not_followed()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "private.txt"), "the secret");
            Put("slot.txt", "slot");
            var link = Path.Combine(_root, "link");
            MakeLink(link, outside);

            try
            {
                var data = Ok(new { });
                var file = Fails(new { file = "link/private.txt" }, ToolErrorCodes.InvalidArguments);
                var missing = Fails(new { file = "link/other.txt" }, ToolErrorCodes.InvalidArguments);

                Assert.That(data["files"].Select(f => (string)f["path"]), Is.EqualTo(new[] { "slot.txt" }));
                Assert.That(file.Message, Does.Contain("link to another place").And.Not.Contain("the secret"));
                Assert.That(missing.Message, Does.Contain("link to another place"), "It does not tell what is there.");
                SaveStore.List(out var skipped);
                Assert.That(skipped, Is.EqualTo(new[] { "link" }));
            }
            finally
            {
                // Only the link, before the folder is deleted with all that is in it.
                Directory.Delete(link);
            }

            Assert.That(File.Exists(Path.Combine(outside, "private.txt")), Is.True);
        }

        [Test]
        public void Root_does_not_tell_the_name_of_the_user()
        {
            SaveStore.RootOverride = Path.Combine(Home(), "pwd-no-such-folder", "Game");

            var data = Ok(new { });

            Assert.That((string)data["root"], Is.EqualTo("~/pwd-no-such-folder/Game"));
            Assert.That(SaveStore.HideUser($"in '{Home()}' and {Home()}x"), Is.EqualTo($"in '~' and {Home()}x"), "A folder that only begins so is another one.");
        }

        [Test]
        public void Keys_are_given_with_their_types_and_chosen_by_prefix()
        {
            _prefs.Values["игрок.золото"] = 250;
            _prefs.Values["игрок.громкость"] = 0.1f;
            _prefs.Values["игрок.имя"] = "Ёжик";
            _prefs.Values["Игрок"] = "another case";
            _prefs.Values["level"] = -3;

            var all = Ok(new { })["prefs"];
            var chosen = Ok(new { prefix = "игрок." });
            var none = Ok(new { prefix = "zzz" });

            Assert.That(all.Select(p => (string)p["key"]), Is.EqualTo(new[] { "level", "Игрок", "игрок.громкость", "игрок.золото", "игрок.имя" }));
            Assert.That(chosen["prefs"].Select(p => (string)p["key"]), Is.EqualTo(new[] { "игрок.громкость", "игрок.золото", "игрок.имя" }));
            Assert.That(chosen["prefs"].Select(p => (string)p["type"]), Is.EqualTo(new[] { "float", "int", "string" }));
            Assert.That((float)chosen["prefs"][0]["value"], Is.EqualTo(0.1f));
            Assert.That(chosen["prefs"][1]["value"].Type, Is.EqualTo(JTokenType.Integer));
            Assert.That((int)chosen["prefs"][1]["value"], Is.EqualTo(250));
            Assert.That((string)chosen["prefs"][2]["value"], Is.EqualTo("Ёжик"));
            Assert.That((bool)chosen["prefsListed"], Is.True);
            Assert.That(none["prefs"], Is.Empty);
        }

        [Test]
        public void Key_that_cannot_be_listed_is_read_by_its_whole_name()
        {
            _prefs.CanList = false;
            _prefs.Values["gold"] = 5;

            var all = Ok(new { });
            var part = Ok(new { prefix = "go" });
            var whole = Ok(new { prefix = "gold" });

            Assert.That((bool)all["prefsListed"], Is.False);
            Assert.That(all["prefs"], Is.Empty);
            Assert.That(part["prefs"], Is.Empty);
            Assert.That((bool)whole["prefsListed"], Is.False);
            Assert.That((int)whole["prefs"].Single()["value"], Is.EqualTo(5));
        }

        [Test]
        public void Many_keys_and_long_values_are_cut()
        {
            for (var i = 0; i < 501; i++)
            {
                _prefs.Values[$"k{i:000}"] = i;
            }

            _prefs.Values["a.long"] = new string('x', 30001);
            _prefs.Values["a.short"] = new string('x', 4000);

            var many = Ok(new { prefix = "k" });
            var atLimit = Ok(new { prefix = "k0" });
            var among = Ok(new { prefix = "a." })["prefs"];
            var alone = Ok(new { prefix = "a.long" })["prefs"].Single();

            Assert.That(many["prefs"].Count(), Is.EqualTo(500));
            Assert.That((bool)many["prefsTruncated"], Is.True);
            Assert.That(atLimit["prefs"].Count(), Is.EqualTo(100));
            Assert.That(atLimit["prefsTruncated"], Is.Null);
            Assert.That(((string)among[0]["value"]).Length, Is.EqualTo(4000));
            Assert.That((bool)among[0]["truncated"], Is.True);
            Assert.That(((string)among[1]["value"]).Length, Is.EqualTo(4000));
            Assert.That(among[1]["truncated"], Is.Null);
            Assert.That(((string)alone["value"]).Length, Is.EqualTo(30000));
            Assert.That((bool)alone["truncated"], Is.True);
            Assert.That(((string)_prefs.Values["a.long"]).Length, Is.EqualTo(30001), "The key itself is not changed.");
        }

        [Test]
        public void Names_of_the_registry_give_the_keys()
        {
            // As Unity itself has written it.
            Assert.That(RegistryPrefs.KeyOf("UnityGraphicsQuality_h1669003810", Encoding.ASCII.GetBytes("UnityGraphicsQuality_h1669003810")), Is.EqualTo("UnityGraphicsQuality"));
            Assert.That(RegistryPrefs.KeyOf("pwdprobe-т_h3722658194", Encoding.UTF8.GetBytes("pwdprobe-т_h3722658194")), Is.EqualTo("pwdprobe-т"));

            var utf8 = Encoding.UTF8.GetBytes("Золото_h1");
            var suffix = "_h" + RegistryPrefs.Hash(utf8, utf8.Length - 3);
            // The bytes of UTF-8 taken for letters of a code page, two for each letter of the key.
            Assert.That(RegistryPrefs.KeyOf(new string('?', 12) + suffix, Encoding.UTF8.GetBytes("Золото" + suffix)), Is.EqualTo("Золото"));
            // The letters as they are, and a code page without them.
            Assert.That(RegistryPrefs.KeyOf("Золото" + suffix, Encoding.ASCII.GetBytes("??????" + suffix)), Is.EqualTo("Золото"));

            var nested = Encoding.ASCII.GetBytes("a_h5");
            var name = "a_h5_h" + RegistryPrefs.Hash(nested, nested.Length);
            Assert.That(RegistryPrefs.KeyOf(name, Encoding.ASCII.GetBytes(name)), Is.EqualTo("a_h5"));

            foreach (var other in new[] { "UnityGraphicsQuality_h1669003811", "UnityGraphicsQuality", "UnityGraphicsQuality_h", "UnityGraphicsQuality_hx", "" })
            {
                Assert.That(RegistryPrefs.KeyOf(other, Encoding.ASCII.GetBytes(other)), Is.Null, other);
            }
        }

        [Test]
        public void Real_keys_of_the_editor_are_listed_with_their_types()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor)
            {
                Assert.Ignore("Only in Windows the keys can be listed.");
            }

            // Keys of its own in the PlayerPrefs of the test project; nothing else there is touched.
            var prefix = "pwd-тест-" + Guid.NewGuid().ToString("N") + ".";
            var store = new EditorPrefsStore();
            var keys = new[] { "ноль", "int", "float", "nan", "text", "пусто" }.Select(k => prefix + k).ToArray();
            try
            {
                PlayerPrefs.SetInt(keys[0], 0);
                PlayerPrefs.SetInt(keys[1], -1);
                PlayerPrefs.SetFloat(keys[2], 0.1f);
                PlayerPrefs.SetFloat(keys[3], float.NaN);
                PlayerPrefs.SetString(keys[4], "Ёжик 1");
                PlayerPrefs.SetString(keys[5], "");
                PlayerPrefs.Save();

                var found = store.List(out var complete).Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(p => p.Key);

                Assert.That(found.Keys, Is.EquivalentTo(keys));
                Assert.That(keys.Select(k => found[k].Type), Is.EqualTo(new[] { "int", "int", "float", "float", "string", "string" }));
                Assert.That(keys.Select(k => found[k].Value), Is.EqualTo(new object[] { 0, -1, 0.1f, float.NaN, "Ёжик 1", "" }));
                Assert.That(complete, Is.True);
                Assert.That(store.Get(prefix + "none"), Is.Null);
            }
            finally
            {
                foreach (var key in keys)
                {
                    PlayerPrefs.DeleteKey(key);
                }

                PlayerPrefs.Save();
            }

            Assert.That(store.List(out _).Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)), Is.Empty);
        }

        [Test]
        public void Log_tells_what_was_read_but_no_contents_and_no_user()
        {
            Put("slot.txt", "hush-hush");
            _prefs.Values["token"] = "hush-hush too";
            var console = Console.Out;
            var log = new StringWriter();
            Console.SetOut(log);
            try
            {
                Ok(new { });
                Ok(new { file = "slot.txt" });
            }
            finally
            {
                Console.SetOut(console);
            }

            var text = log.ToString();
            Assert.That(text, Does.Contain("save data listed: 1 files, 0 links skipped, 1 keys").And.Contain("save file 'slot.txt' read: 9 bytes"));
            Assert.That(text, Does.Not.Contain("hush-hush").And.Not.Contain(_root).And.Not.Contain(Home()).And.Not.Contain(Home().Replace('\\', '/')));
        }

        [Test]
        public void Tools_that_change_saves_tell_so()
        {
            var tools = _bridge.Invoker.Registry.Tools.ToDictionary(t => t.Name);

            Assert.That((tools[GetTool].Access, tools[GetTool].Modes), Is.EqualTo((AccessLevel.ReadOnly, ToolModes.Any)));
            Assert.That(
                new[] { SetTool, SnapshotTool, RestoreTool, DeleteTool }.Select(t => (tools[t].Access, tools[t].Modes, tools[t].Destructive, tools[t].UsesUndo)),
                Is.EqualTo(new[]
                {
                    (AccessLevel.SceneWrite, ToolModes.Any, false, false),
                    (AccessLevel.SceneWrite, ToolModes.Edit, false, false),
                    (AccessLevel.SceneWrite, ToolModes.Edit, true, false),
                    (AccessLevel.SceneWrite, ToolModes.Any, true, false)
                }));
            Assert.That(new[] { SetTool, SnapshotTool }.Select(t => tools[t].AllowInBatch), Is.All.False, "A batch that is rolled back would hide the snapshot.");
        }

        [Test]
        public void Long_keys_do_not_push_the_answer_over_the_limit_of_the_server()
        {
            for (var i = 0; i < 20; i++)
            {
                _prefs.Values[$"long{i:00}"] = new string('x', 4000);
            }

            var data = Ok(new { });

            Assert.That(data.ToString(Newtonsoft.Json.Formatting.None).Length, Is.LessThan(40000));
            Assert.That((bool)data["prefsTruncated"], Is.True);
            Assert.That(data["prefs"].Select(p => (string)p["key"]), Is.EqualTo(Enumerable.Range(0, 6).Select(i => $"long{i:00}")));
            Assert.That(Ok(new { prefix = "long19" })["prefs"].Count(), Is.EqualTo(1));
            var names = ((JObject)data).Properties().Select(p => p.Name).ToList();
            Assert.That(names.IndexOf("snapshots"), Is.LessThan(names.IndexOf("prefs")), "The end is cut off first.");
        }

        [Test]
        public void History_tells_which_saves_were_changed_but_no_contents()
        {
            _bridge.Dispose();
            _bridge = new DispatcherHarness(PrefsKey, TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(SaveDataTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList(), recordChanges: true);
            Put("a.txt", "a");
            Put("gone.txt", "gone");

            var id = (string)Ok(
                new
                {
                    files = new Dictionary<string, object> { ["a.txt"] = "hush-hush", ["new.txt"] = "hush-hush", ["gone.txt"] = null },
                    prefs = new Dictionary<string, object> { ["token"] = Pref("string", "hush-hush") }
                }, SetTool)["snapshot"];
            // The record is closed a few updates after the answer.
            _bridge.Update(5);
            var set = _bridge.Entry("r1").ChangedObjects;
            Ok(new { snapshot = id }, RestoreTool);
            _bridge.Update(5);
            var restored = _bridge.Entry("r2").ChangedObjects;

            Assert.That(
                set.Select(o => (o.Target, o.Change)),
                Is.EquivalentTo(new[] { ("saves/a.txt", "changed"), ("saves/new.txt", "created"), ("saves/gone.txt", "deleted"), ("PlayerPrefs/token", "created") }));
            Assert.That(JToken.FromObject(set).ToString(), Does.Not.Contain("hush-hush"));
            Assert.That(restored.Select(o => o.Target), Is.EquivalentTo(new[] { "saves", "PlayerPrefs" }));
            Assert.That(restored[0].Details.Single(), Does.Contain(id));
        }

        [Test]
        public void Restore_brings_files_and_keys_back_byte_for_byte()
        {
            Put("slots/1/hero.json", "{\"имя\": \"Ёж 🦔\"}\r\n");
            Put("raw.dat", Enumerable.Range(0, 200000).Select(i => (byte)(i * 7)).ToArray());
            Put("empty.txt", "");
            Put("locked.dat", new byte[] { 0, 255 });
            Put("профиль/я.txt", "я");
            Directory.CreateDirectory(Path.Combine(_root, "none", "inner"));
            File.SetLastWriteTimeUtc(Path.Combine(_root, "raw.dat"), new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc));
            File.SetAttributes(Path.Combine(_root, "locked.dat"), FileAttributes.ReadOnly);
            _prefs.Values["int"] = int.MinValue;
            _prefs.Values["float"] = 0.1f;
            _prefs.Values["largest"] = float.MaxValue;
            _prefs.Values["smallest"] = float.Epsilon;
            _prefs.Values["third"] = 1f / 3f;
            _prefs.Values["nan"] = float.NaN;
            _prefs.Values["infinity"] = float.NegativeInfinity;
            _prefs.Values["дата"] = "2026-05-06T07:08:09Z";
            _prefs.Values["text"] = "Ёжик 🦔\r\n\"\\\t";
            _prefs.Values["empty"] = "";
            _prefs.Values["number"] = "12";
            var files = State();
            var keys = new Dictionary<string, object>(_prefs.Values);

            var made = Ok(new { label = " before the test " }, SnapshotTool);
            Assert.That(State(), Is.EqualTo(files), "A snapshot changes nothing.");
            Assert.That(_prefs.Values, Is.EqualTo(keys));
            Assert.That(_prefs.Saves, Is.GreaterThan(0), "The list of the keys comes from the disk.");

            Put("slots/1/hero.json", "changed");
            Put("slots/2/new.json", "new");
            Put("none/inner/file.txt", "new");
            File.Delete(Path.Combine(_root, "raw.dat"));
            Directory.Delete(Path.Combine(_root, "профиль"), true);
            _prefs.Values["int"] = "a text now";
            _prefs.Values["added"] = 1;
            _prefs.Values.Remove("text");
            var saves = _prefs.Saves;

            var restored = Ok(new { snapshot = (string)made["id"] }, RestoreTool);

            Assert.That(State(), Is.EqualTo(files));
            Assert.That((File.GetAttributes(Path.Combine(_root, "locked.dat")) & FileAttributes.ReadOnly) != 0, Is.True);
            Assert.That(_prefs.Values, Is.EqualTo(keys));
            Assert.That(_prefs.Saves, Is.GreaterThan(saves));
            AssertNothingBesideTheSaves();
            foreach (var answer in new[] { made, restored })
            {
                Assert.That((int)answer["files"], Is.EqualTo(5));
                Assert.That((long)answer["bytes"], Is.EqualTo(files.Where(f => f.Contains("|")).Sum(f => Convert.FromBase64String(f.Split('|')[1]).Length)));
                Assert.That((int)answer["prefs"], Is.EqualTo(11));
                Assert.That((bool)answer["prefsListed"], Is.True);
                Assert.That(answer["skipped"], Is.Empty);
            }

            Assert.That((string)restored["snapshot"], Is.EqualTo((string)made["id"]));
            Assert.That((bool)restored["snapshotKept"], Is.True);
            Assert.That(restored["note"], Is.Null);
            Ok(new { snapshot = (string)made["id"] }, RestoreTool);
            Assert.That(State(), Is.EqualTo(files), "A snapshot can be used again.");
        }

        [Test]
        public void Saves_that_were_not_there_are_gone_after_a_restore([Values] bool folderExists)
        {
            if (!folderExists)
            {
                Directory.Delete(_root);
            }

            var id = Snapshot();
            Put("slots/new.json", "new");
            _prefs.Values["new"] = 1;

            var restored = Ok(new { snapshot = id }, RestoreTool);

            Assert.That((int)restored["files"], Is.Zero);
            Assert.That(State(), Is.Empty);
            Assert.That(_prefs.Values, Is.Empty);
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Snapshot_can_be_restored_when_the_saves_are_gone()
        {
            Put("slot.txt", "slot");
            var files = State();
            var id = Snapshot();
            Directory.Delete(_root, true);

            Ok(new { snapshot = id }, RestoreTool);

            Assert.That(State(), Is.EqualTo(files));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Keys_that_the_snapshot_does_not_know_stay_when_not_all_were_listed()
        {
            _prefs.Values["gold"] = 5;
            _prefs.Values["name"] = "Ёж";
            _prefs.Values["hidden"] = 1;
            _prefs.Hidden = "hidden";
            var made = Ok(new { }, SnapshotTool);
            _prefs.Values["gold"] = 6;
            _prefs.Values.Remove("name");
            _prefs.Values["hidden"] = 2;
            _prefs.Values["new"] = 3;

            var restored = Ok(new { snapshot = (string)made["id"] }, RestoreTool);

            Assert.That((bool)made["prefsListed"], Is.False);
            Assert.That((int)made["prefs"], Is.EqualTo(2));
            Assert.That((bool)restored["prefsListed"], Is.False);
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 5, ["name"] = "Ёж", ["hidden"] = 2, ["new"] = 3 }));
        }

        [Test]
        public void Snapshots_are_listed_and_deleted()
        {
            Put("slot.txt", "slot");
            _prefs.Values["gold"] = 5;
            var first = (string)Ok(new { label = " first one " }, SnapshotTool)["id"];
            var second = Snapshot();

            var listed = Ok(new { })["snapshots"];
            var found = listed.Single(s => (string)s["id"] == first);

            Assert.That(listed.Select(s => (string)s["id"]), Is.EqualTo(new[] { first, second }.OrderByDescending(i => i, StringComparer.Ordinal)));
            Assert.That((string)found["label"], Is.EqualTo("first one"));
            Assert.That((string)found["created"], Does.Match(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$"));
            Assert.That((int)found["files"], Is.EqualTo(1));
            Assert.That((long)found["bytes"], Is.EqualTo(4));
            Assert.That((int)found["prefs"], Is.EqualTo(1));
            Assert.That((bool)found["prefsListed"], Is.True);
            Assert.That(found["damaged"], Is.Null);
            Assert.That(listed.Single(s => (string)s["id"] == second)["label"], Is.Null);

            var deleted = Ok(new { snapshot = first }, DeleteTool);

            Assert.That((string)deleted["snapshot"], Is.EqualTo(first));
            Assert.That((int)deleted["left"], Is.EqualTo(1));
            Assert.That(Ok(new { })["snapshots"].Select(s => (string)s["id"]), Is.EqualTo(new[] { second }));
            Assert.That(Directory.GetDirectories(_store).Select(Path.GetFileName), Is.EqualTo(new[] { second }));
            Fails(new { snapshot = first }, ToolErrorCodes.ObjectNotFound, DeleteTool);
            Fails(new { snapshot = first }, ToolErrorCodes.ObjectNotFound, RestoreTool);
        }

        [TestCase("")]
        [TestCase("..")]
        [TestCase("../../saves")]
        [TestCase("20260506-070809-abcdef")]
        [TestCase("20260506-070809-abcdef\n")]
        public void Text_that_is_no_snapshot_is_refused(string id)
        {
            Put("slot.txt", "slot");
            Snapshot();

            Fails(new { snapshot = id }, ToolErrorCodes.ObjectNotFound, RestoreTool);
            Fails(new { snapshot = id }, ToolErrorCodes.ObjectNotFound, DeleteTool);

            Assert.That(File.Exists(Path.Combine(_root, "slot.txt")), Is.True);
            Assert.That(Ok(new { })["snapshots"].Count(), Is.EqualTo(1));
        }

        [Test]
        public void Snapshot_that_is_not_kept_is_deleted_after_the_restore()
        {
            Put("slot.txt", "slot");
            var files = State();
            var id = Snapshot();
            Put("slot.txt", "changed");

            var restored = Ok(new { snapshot = id, keep = false }, RestoreTool);

            Assert.That((bool)restored["snapshotKept"], Is.False);
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(Directory.GetDirectories(_store), Is.Empty);
        }

        [Test]
        public void Saves_over_a_limit_are_not_copied()
        {
            Put("a.txt", "123");
            Put("slots/b.txt", "456");
            SaveSnapshots.MaxFiles = 1;
            var files = Fails(new { }, ToolErrorCodes.InvalidArguments, SnapshotTool);
            SaveSnapshots.MaxFiles = 2;
            SaveSnapshots.MaxBytes = 5;
            var bytes = Fails(new { }, ToolErrorCodes.InvalidArguments, SnapshotTool);

            Assert.That(files.Message, Does.Contain("have 2 files").And.Contain("at most 1 files"));
            Assert.That(bytes.Hint, Does.Contain("delete_save_snapshot"));
            Assert.That(Directory.Exists(_store), Is.False, "Nothing was copied.");

            SaveSnapshots.MaxBytes = 6;
            Ok(new { }, SnapshotTool);
        }

        [Test]
        public void Snapshot_above_the_number_is_refused_until_one_is_deleted()
        {
            var ids = Enumerable.Range(0, SaveSnapshots.MaxSnapshots).Select(_ => Snapshot()).ToList();
            // A damaged one takes its place too.
            File.WriteAllText(Path.Combine(_store, ids[0], "snapshot.json"), "{");

            var error = Fails(new { }, ToolErrorCodes.InvalidArguments, SnapshotTool);

            Assert.That(SaveSnapshots.MaxSnapshots, Is.EqualTo(20));
            Assert.That(error.Message, Does.Contain("20 snapshots"));
            Assert.That(error.Hint, Does.Contain("delete_save_snapshot"));
            Assert.That(Directory.GetDirectories(_store).Length, Is.EqualTo(20));
            Ok(new { snapshot = ids[0] }, DeleteTool);
            Snapshot();
        }

        [Test]
        public void Label_that_is_too_long_is_refused()
        {
            Ok(new { label = new string('x', 100) }, SnapshotTool);

            Assert.That(Fails(new { label = new string('x', 101) }, ToolErrorCodes.InvalidArguments, SnapshotTool).Message, Does.Contain("101"));
            Assert.That(Ok(new { })["snapshots"].Count(), Is.EqualTo(1));
        }

        [TestCase("files/slots/hero.json", "HERO")]
        [TestCase("files/slots/hero.json", null)]
        [TestCase("files.json", "{\"files\":[]}")]
        [TestCase("files.json", null)]
        [TestCase("prefs.json", "[]")]
        [TestCase("prefs.json", null)]
        [TestCase("snapshot.json", "{\"info\":")]
        [TestCase("snapshot.json", "{}")]
        [TestCase("snapshot.json", null)]
        public void Damaged_snapshot_changes_nothing(string part, string text)
        {
            Put("a.txt", "a");
            Put("slots/hero.json", "hero");
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            Put("slots/hero.json", "changed");
            _prefs.Values["gold"] = 6;
            var files = State();
            var path = Path.Combine(_store, id, part);
            if (text == null)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllText(path, text);
            }

            var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(error.Message, Does.Contain("is damaged").And.Contain(part.Replace("files/", "")));
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 6 }));
            AssertNothingBesideTheSaves();
            Assert.That((bool?)Ok(new { })["snapshots"].Single()["damaged"], Is.EqualTo(part == "snapshot.json" ? true : (bool?)null));
            Ok(new { snapshot = id }, DeleteTool);
        }

        [Test]
        public void Snapshot_of_another_game_is_not_restored()
        {
            Put("slot.txt", "slot");
            var id = Snapshot();
            SaveStore.RootOverride = Path.Combine(_folder, "other");
            Directory.CreateDirectory(SaveStore.RootOverride);
            File.WriteAllText(Path.Combine(SaveStore.RootOverride, "own.txt"), "own");

            var error = Fails(new { snapshot = id }, ToolErrorCodes.InvalidArguments, RestoreTool);

            Assert.That(error.Message, Does.Contain("/saves'").And.Contain("/other'"));
            Assert.That(Directory.GetFiles(SaveStore.RootOverride).Select(Path.GetFileName), Is.EqualTo(new[] { "own.txt" }));
        }

        [Test]
        public void File_that_cannot_be_copied_leaves_no_snapshot()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            Put("a.txt", "a");
            Put("busy.txt", "busy");
            // A file that the game is writing right now.
            using (new FileStream(Path.Combine(_root, "busy.txt"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                var error = Fails(new { }, ToolErrorCodes.ToolFailed, SnapshotTool);

                Assert.That(error.Message, Does.Contain("'busy.txt'").And.Contain("No snapshot was made").And.Not.Contain(Home()));
            }

            Assert.That(Directory.GetFileSystemEntries(_store), Is.Empty);
            Assert.That(Ok(new { })["snapshots"], Is.Empty);
            Snapshot();
        }

        [Test]
        public void Restore_that_cannot_be_copied_or_exchanged_changes_nothing([Values] bool inTheSnapshot)
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            Put("a.txt", "a");
            Put("slots/busy.txt", "busy");
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            Put("a.txt", "changed");
            _prefs.Values["gold"] = 6;
            var files = State();
            var busy = inTheSnapshot ? Path.Combine(_store, id, "files", "slots", "busy.txt") : Path.Combine(_root, "slots", "busy.txt");
            using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

                Assert.That(error.Message, Does.Contain(inTheSnapshot ? "Nothing was changed" : "as they were before").And.Not.Contain(Home()));
            }

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 6 }));
            AssertNothingBesideTheSaves();
            Ok(new { snapshot = id }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "a.txt")), Is.EqualTo("a"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(5));
        }

        [Test]
        public void Key_that_cannot_be_written_brings_the_files_back_too([Values] bool alsoBefore, [Values] bool allListed)
        {
            Put("slot.txt", "slot");
            _prefs.Values["bad"] = "x";
            _prefs.Values["gold"] = 5;
            _prefs.Hidden = allListed ? null : "hidden";
            var id = Snapshot();
            Put("slot.txt", "changed");
            Put("new.txt", "new");
            _prefs.Values["gold"] = 6;
            if (!alsoBefore)
            {
                _prefs.Values.Remove("bad");
            }

            var files = State();
            _prefs.Refused = "bad";

            var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(State(), Is.EqualTo(files));
            AssertNothingBesideTheSaves();
            Assert.That(error.Message, Does.Contain("Could not store the key").And.Contain(alsoBefore ? "The keys of PlayerPrefs from before could not be written back" : "as they were before"));
            // The key that cannot be written does not take the others with it.
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 6 }));
            if (alsoBefore)
            {
                Assert.That(error.Message, Does.Contain("Lost: 'bad'."));
            }

            Assert.That(Ok(new { })["snapshots"].Count(), Is.EqualTo(1));
        }

        [Test]
        public void Keys_that_a_failed_restore_could_not_list_are_told_to_be_gone()
        {
            _prefs.Values["bad"] = 1;
            var id = Snapshot();
            _prefs.Values.Remove("bad");
            _prefs.Values["later"] = 2;
            _prefs.Hidden = "later";
            _prefs.Refused = "bad";

            var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(error.Message, Does.Contain("could not be listed").And.Not.Contain("as they were before"));
        }

        [Test]
        public void Path_out_of_the_saves_in_a_snapshot_is_refused([Values] bool folder)
        {
            Put("slot.txt", "slot");
            var id = Snapshot();
            var list = Path.Combine(_store, id, "files.json");
            var record = Path.Combine(_store, id, "snapshot.json");
            var bytes = new UTF8Encoding(false).GetBytes(folder
                ? "{\"folders\":[\"../outside\"],\"files\":[]}"
                : "{\"folders\":[],\"files\":[{\"path\":\"../snapshot.json\",\"size\":0,\"sha256\":\"\"}]}");
            File.WriteAllBytes(list, bytes);
            var json = JObject.Parse(File.ReadAllText(record));
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                // The hash is right, so that only the check of the paths is left.
                json["filesSha256"] = string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
            }

            File.WriteAllText(record, json.ToString());

            var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(error.Message, Does.Contain("is damaged").And.Contain("../"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Snapshot_may_have_names_that_an_agent_may_not_give()
        {
            // Windows 11 allows such files: what a snapshot has taken it must be able to restore.
            Assert.That(new[] { "aux.dat", "slots/con.json", "a.txt" }.Select(SaveStore.IsPath), Is.All.True);
            Assert.That(new[] { null, "", "..", "../a.txt", "a/../../b.txt", "/a.txt", "a//b.txt", "." }.Select(SaveStore.IsPath), Is.All.False);
            if (OnWindows)
            {
                Assert.That(new[] { "C:/a.txt", "a.txt:stream", "a\\b.txt", ".. /a.txt" }.Select(SaveStore.IsPath), Is.All.False);
            }
        }

        [Test]
        public void Cancelled_snapshot_and_restore_change_nothing()
        {
            Put("slot.txt", "slot");
            var id = Snapshot();
            Put("slot.txt", "changed");
            var files = State();
            var context = new ToolContext("c1", null, null, null, null, null, new System.Threading.CancellationToken(true));

            Assert.Throws<OperationCanceledException>(() => SaveSnapshots.Create(null, context));
            Assert.Throws<OperationCanceledException>(() => SaveSnapshots.Restore(id, true, context));

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(Directory.GetDirectories(_store).Select(Path.GetFileName), Is.EqualTo(new[] { id }));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Link_is_neither_copied_nor_removed()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "private.txt"), "the secret");
            Put("slots/slot.txt", "slot");
            var link = Path.Combine(_root, "slots", "link");
            MakeLink(link, outside);
            try
            {
                var made = Ok(new { }, SnapshotTool);
                Put("slots/slot.txt", "changed");

                var restored = Ok(new { snapshot = (string)made["id"] }, RestoreTool);

                Assert.That((int)made["files"], Is.EqualTo(1));
                Assert.That(made["skipped"].Select(s => (string)s), Is.EqualTo(new[] { "slots/link" }));
                Assert.That(restored["skipped"].Select(s => (string)s), Is.EqualTo(new[] { "slots/link" }));
                Assert.That(Directory.Exists(Path.Combine(_store, (string)made["id"], "files", "slots", "link")), Is.False);
                Assert.That(File.ReadAllText(Path.Combine(_root, "slots", "slot.txt")), Is.EqualTo("slot"));
                Assert.That((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, Is.True);
                Assert.That(File.ReadAllText(Path.Combine(link, "private.txt")), Is.EqualTo("the secret"));
                Assert.That(Directory.GetDirectories(_folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "saves", "library", "outside" }));
            }
            finally
            {
                Directory.Delete(link);
            }

            Assert.That(File.Exists(Path.Combine(outside, "private.txt")), Is.True);
        }

        [Test]
        public void Link_in_the_place_of_saved_files_stops_the_restore()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            Put("slots/slot.txt", "slot");
            var id = Snapshot();
            var link = Path.Combine(_root, "slots");
            Directory.Delete(link, true);
            MakeLink(link, outside);
            try
            {
                var error = Fails(new { snapshot = id }, ToolErrorCodes.InvalidArguments, RestoreTool);

                Assert.That(error.Message, Does.Contain("'slots' is a link"));
                Assert.That((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, Is.True);
                Assert.That(Directory.GetFileSystemEntries(outside), Is.Empty);
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [Test]
        public void Saves_behind_a_link_get_no_snapshot()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var link = Path.Combine(_folder, "linked");
            SaveStore.RootOverride = link;
            // Before the folder became a link, so that a restore has something to bring back.
            var id = Snapshot();
            Put("slot.txt", "slot");
            MakeLink(link, _root);
            try
            {
                var snapshot = Fails(new { }, ToolErrorCodes.ToolFailed, SnapshotTool);
                var restore = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);
                var set = Fails(new { files = new Dictionary<string, object> { ["slot.txt"] = "1" } }, ToolErrorCodes.ToolFailed, SetTool);

                Assert.That(new[] { snapshot, restore, set }.Select(e => e.Message), Is.All.Contains("is a link to another place"));
                Assert.That((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, Is.True);
                Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
                Assert.That(Directory.GetDirectories(_store).Length, Is.EqualTo(1));
            }
            finally
            {
                Directory.Delete(link);
            }

            Assert.That(File.Exists(Path.Combine(_root, "slot.txt")), Is.True);
        }

        [Test]
        public void Interrupted_restore_is_put_back_by_the_next_call([Values] bool unityHasMadeTheFolder)
        {
            Put("slot.txt", "from before");
            Put("slots/a.txt", "a");
            var files = State();
            // As the editor leaves them when it dies between the two renames.
            Directory.Move(_root, _root + SaveSnapshots.OldSuffix);
            Directory.CreateDirectory(_root + SaveSnapshots.NewSuffix);
            File.WriteAllText(Path.Combine(_root + SaveSnapshots.NewSuffix, "slot.txt"), "of the snapshot");
            Directory.CreateDirectory(_root + SaveSnapshots.DoneSuffix + "abcdef");
            if (unityHasMadeTheFolder)
            {
                Directory.CreateDirectory(_root);
            }

            var seen = Ok(new { });
            Assert.That((int)seen["total"], Is.Zero);
            Assert.That((string)seen["note"], Does.Contain("snapshot_saves").And.Contain("/saves.pwd-old'"), "It must not look like a game without saves.");

            var made = Ok(new { }, SnapshotTool);

            Assert.That(Ok(new { })["note"], Is.Null);

            Assert.That((int)made["files"], Is.EqualTo(2));
            Assert.That(State(), Is.EqualTo(files));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Link_moved_by_an_interrupted_restore_is_put_back()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            Put("slot.txt", "slot");
            Directory.Move(_root, _root + SaveSnapshots.OldSuffix);
            Directory.CreateDirectory(_root + SaveSnapshots.NewSuffix);
            MakeLink(Path.Combine(_root + SaveSnapshots.NewSuffix, "link"), outside);
            try
            {
                Ok(new { }, SnapshotTool);

                Assert.That((File.GetAttributes(Path.Combine(_root, "link")) & FileAttributes.ReparsePoint) != 0, Is.True);
                Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
            }
            finally
            {
                foreach (var place in new[] { _root, _root + SaveSnapshots.NewSuffix, _root + SaveSnapshots.OldSuffix }.Select(f => Path.Combine(f, "link")).Where(Directory.Exists))
                {
                    Directory.Delete(place);
                }
            }
        }

        [Test]
        public void Saves_from_before_an_interrupted_restore_are_not_deleted_beside_new_ones()
        {
            Put("slot.txt", "slot");
            var id = Snapshot();
            var old = _root + SaveSnapshots.OldSuffix;
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "only.txt"), "the only copy");

            var snapshot = Fails(new { }, ToolErrorCodes.ToolFailed, SnapshotTool);
            var restore = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(snapshot.Message, Does.Contain("was interrupted").And.Contain("/saves.pwd-old'"));
            Assert.That(restore.Message, Is.EqualTo(snapshot.Message));
            Assert.That(File.ReadAllText(Path.Combine(old, "only.txt")), Is.EqualTo("the only copy"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
        }

        [Test]
        public void Snapshot_that_was_not_finished_is_removed_by_the_next_one()
        {
            var left = Path.Combine(_store, "20260506-070809-abcdef.tmp");
            Directory.CreateDirectory(left);
            File.WriteAllText(Path.Combine(left, "part.txt"), "part");

            Assert.That(Ok(new { })["snapshots"], Is.Empty);
            var id = Snapshot();

            Assert.That(Directory.GetDirectories(_store).Select(Path.GetFileName), Is.EqualTo(new[] { id }));
        }

        [Test]
        public void Real_keys_are_written_and_deleted()
        {
            var prefix = "pwd-тест-" + Guid.NewGuid().ToString("N") + ".";
            var store = new EditorPrefsStore();
            var prefs = new[]
            {
                new SavePref { Key = prefix + "int", Type = SavePref.Int, Value = -7 },
                new SavePref { Key = prefix + "float", Type = SavePref.Float, Value = 0.1f },
                new SavePref { Key = prefix + "text", Type = SavePref.String, Value = "Ёжик" }
            };
            try
            {
                // Another type before: the new one replaces it.
                PlayerPrefs.SetString(prefs[0].Key, "text");
                foreach (var pref in prefs)
                {
                    store.Set(pref);
                }

                store.Save();

                Assert.That(prefs.Select(p => store.Get(p.Key)).Select(p => (p.Type, p.Value)), Is.EqualTo(prefs.Select(p => (p.Type, p.Value))));

                foreach (var pref in prefs)
                {
                    store.Delete(pref.Key);
                }

                Assert.That(prefs.Select(p => store.Get(p.Key)), Is.All.Null);
            }
            finally
            {
                foreach (var pref in prefs)
                {
                    PlayerPrefs.DeleteKey(pref.Key);
                }

                PlayerPrefs.Save();
            }
        }

        [Test]
        public void Log_of_snapshots_has_the_id_and_the_request_but_no_contents()
        {
            Put("slot.txt", "hush-hush");
            _prefs.Values["token"] = "hush-hush too";
            var console = Console.Out;
            var log = new StringWriter();
            Console.SetOut(log);
            string id;
            try
            {
                id = Snapshot();
                Ok(new { snapshot = id }, RestoreTool);
                Ok(new { snapshot = id }, DeleteTool);
            }
            finally
            {
                Console.SetOut(console);
            }

            var text = log.ToString();
            Assert.That(text, Does.Contain($"save snapshot {id} made: 1 files, 9 bytes, 1 keys, all keys known True, 0 links skipped, request r1"));
            Assert.That(text, Does.Contain($"save snapshot {id} restored: 1 files, 9 bytes, 1 keys").And.Contain($"save snapshot {id} deleted, 0 left, request r3"));
            Assert.That(text, Does.Not.Contain("hush-hush").And.Not.Contain(_root).And.Not.Contain(Home()).And.Not.Contain(Home().Replace('\\', '/')));
        }

        [Test]
        public void Files_are_written_and_deleted_and_a_restore_brings_them_back()
        {
            Put("slots/old.json", "old");
            Put("slots/gone.json", "gone");
            Put("raw.dat", new byte[] { 0, 255, 1 });
            Put("other.txt", "other");
            _prefs.Values["gold"] = 5;
            var before = State();
            var other = File.GetLastWriteTimeUtc(Path.Combine(_root, "other.txt"));

            var answer = Ok(
                new
                {
                    files = new Dictionary<string, object>
                    {
                        ["slots/old.json"] = "{\"имя\": \"Ёж 🦔\"}\r\n",
                        ["new/inner/empty.txt"] = "",
                        ["raw.dat"] = "a text now",
                        ["slots/gone.json"] = null
                    }
                }, SetTool);

            Assert.That(Changes(answer), Is.EqualTo(new[] { "slots/old.json changed", "new/inner/empty.txt created", "raw.dat changed", "slots/gone.json deleted" }));
            Assert.That(File.ReadAllBytes(Path.Combine(_root, "slots", "old.json")), Is.EqualTo(new UTF8Encoding(false).GetBytes("{\"имя\": \"Ёж 🦔\"}\r\n")), "No mark of the encoding.");
            Assert.That(File.ReadAllBytes(Path.Combine(_root, "new", "inner", "empty.txt")), Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(_root, "raw.dat")), Is.EqualTo("a text now"));
            Assert.That(
                Ok(new { })["files"].Select(f => (string)f["path"]), Is.EqualTo(new[] { "new/inner/empty.txt", "other.txt", "raw.dat", "slots/old.json" }), "Nothing else is left there.");
            Assert.That(File.GetLastWriteTimeUtc(Path.Combine(_root, "other.txt")), Is.EqualTo(other));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 5 }));

            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);

            Assert.That(State(), Is.EqualTo(before));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void First_save_of_a_game_makes_the_folder()
        {
            Directory.Delete(_root);

            var answer = SetSlot("slot");

            Assert.That((bool)answer["snapshotCreated"], Is.True);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
        }

        [Test]
        public void Keys_of_three_types_are_set_and_deleted()
        {
            _prefs.Values["gold"] = 5;
            _prefs.Values["name"] = "Ёж";
            _prefs.Values["other"] = 1;
            var before = new Dictionary<string, object>(_prefs.Values);

            var answer = Ok(
                new
                {
                    prefs = new Dictionary<string, object>
                    {
                        ["gold"] = Pref("string", "a text now"),
                        ["громкость"] = Pref("float", 0.1),
                        ["whole"] = Pref("float", 2),
                        ["least"] = Pref("int", int.MinValue),
                        ["most"] = Pref("int", 2147483647.0),
                        ["empty"] = Pref("string", ""),
                        ["date"] = Pref("string", "2026-05-06T07:08:09Z"),
                        ["name"] = null
                    }
                }, SetTool);

            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object>
            {
                ["gold"] = "a text now",
                ["other"] = 1,
                ["громкость"] = 0.1f,
                ["whole"] = 2f,
                ["least"] = int.MinValue,
                ["most"] = int.MaxValue,
                ["empty"] = "",
                ["date"] = "2026-05-06T07:08:09Z"
            }));
            // 2 and 2f are equal for the comparison above.
            Assert.That(new[] { "громкость", "whole", "least", "most" }.Select(k => _prefs.Values[k].GetType()), Is.EqualTo(new[] { typeof(float), typeof(float), typeof(int), typeof(int) }));
            Assert.That(
                Changes(answer),
                Is.EqualTo(new[] { "gold changed", "громкость created", "whole created", "least created", "most created", "empty created", "date created", "name deleted" }));
            Assert.That(_prefs.Saves, Is.EqualTo(2), "Once for the snapshot and once for the change.");

            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);

            Assert.That(_prefs.Values, Is.EqualTo(before));
        }

        [Test]
        public void One_change_of_files_and_keys_is_taken_back_byte_for_byte()
        {
            Put("slots/hero.json", "{\"имя\": \"Ёж\"}\r\n");
            Put("raw.dat", new byte[] { 0, 255, 1 });
            _prefs.Values["gold"] = 5;
            _prefs.Values["volume"] = 0.1f;
            _prefs.Values["name"] = "Ёж";
            var files = State();
            var keys = new Dictionary<string, object>(_prefs.Values);

            var answer = Ok(
                new
                {
                    files = new Dictionary<string, object> { ["slots/hero.json"] = "{}", ["raw.dat"] = null, ["new/slot.json"] = "new" },
                    prefs = new Dictionary<string, object> { ["gold"] = null, ["volume"] = null, ["name"] = null, ["added"] = Pref("int", 1) }
                }, SetTool);
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["added"] = 1 }), "Keys of all three types are deleted.");

            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(keys));
            // 5 and 5f are equal for the comparison above.
            Assert.That(new[] { "gold", "volume", "name" }.Select(k => _prefs.Values[k].GetType()), Is.EqualTo(new[] { typeof(int), typeof(float), typeof(string) }));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Only_the_first_change_of_a_session_makes_a_snapshot()
        {
            Put("slot.txt", "of the user");

            var first = SetSlot("1");
            var second = SetSlot("2");
            var snapshots = Ok(new { })["snapshots"];

            Assert.That((bool)first["snapshotCreated"], Is.True);
            Assert.That(first["otherSnapshots"], Is.Null);
            Assert.That((bool)second["snapshotCreated"], Is.False);
            Assert.That((string)second["snapshot"], Is.EqualTo((string)first["snapshot"]));
            Assert.That(snapshots.Select(s => (string)s["id"]), Is.EqualTo(new[] { (string)first["snapshot"] }));
            Assert.That((string)snapshots[0]["label"], Does.Contain("before the first change"));

            SaveSnapshots.ForgetSession();
            var next = SetSlot("3");

            Assert.That((bool)next["snapshotCreated"], Is.True, "The editor was started again.");
            Assert.That((string)next["snapshot"], Is.Not.EqualTo((string)first["snapshot"]));
            Ok(new { snapshot = (string)first["snapshot"] }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("of the user"));
        }

        [Test]
        public void Snapshot_that_the_agent_has_made_counts()
        {
            Put("slot.txt", "slot");
            var older = Snapshot();
            var newer = Snapshot();

            var answer = SetSlot("1");
            Ok(new { snapshot = newer }, DeleteTool);
            var after = SetSlot("2");

            Assert.That((bool)answer["snapshotCreated"], Is.False);
            Assert.That((string)answer["snapshot"], Is.EqualTo(newer));
            Assert.That((bool)after["snapshotCreated"], Is.False, "The older one is still there.");
            Assert.That((string)after["snapshot"], Is.EqualTo(older));
        }

        [Test]
        public void Snapshot_of_what_the_agent_has_written_does_not_count([Values] bool deleted)
        {
            Put("slot.txt", "of the user");
            var user = (string)SetSlot("1")["snapshot"];
            var agent = Snapshot();

            var second = SetSlot("2");
            var listed = Ok(new { })["snapshots"].ToDictionary(s => (string)s["id"], s => (bool?)s["edited"]);

            Assert.That((string)second["snapshot"], Is.EqualTo(user), "Not the newest one: it has what the agent has written.");
            Assert.That(second["otherSnapshots"].Select(s => (string)s), Is.EqualTo(new[] { agent }), "But it is named: the user may have played before it was made.");
            Assert.That((listed[user], listed[agent]), Is.EqualTo(((bool?)null, (bool?)true)));

            if (deleted)
            {
                // Those of the user are gone for good: the one of the agent is better than none, and no other is made.
                Ok(new { snapshot = user }, DeleteTool);
                Assert.That((string)SetSlot("3")["snapshot"], Is.EqualTo(agent));
                return;
            }

            Ok(new { snapshot = user, keep = false }, RestoreTool);
            var third = SetSlot("3");

            Assert.That((bool)third["snapshotCreated"], Is.True, "The saves are those of the user again, and only the one of the agent is left.");
            Ok(new { snapshot = (string)third["snapshot"] }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("of the user"));
        }

        [TestCase("file")]
        [TestCase("key")]
        [TestCase("time")]
        [TestCase("nothing")]
        public void Saves_that_the_user_has_changed_after_a_restore_get_a_new_snapshot(string what)
        {
            Put("slot.txt", "of the user");
            _prefs.Values["gold"] = 5;
            var first = (string)SetSlot("1")["snapshot"];
            Ok(new { snapshot = first }, RestoreTool);
            if (what == "file")
            {
                Put("slot.txt", "after some hours of play");
            }
            else if (what == "key")
            {
                _prefs.Values["gold"] = 6;
            }
            else if (what == "time")
            {
                // The game has written a text of the same length.
                var slot = Path.Combine(_root, "slot.txt");
                File.SetLastWriteTimeUtc(slot, File.GetLastWriteTimeUtc(slot).AddHours(1));
            }

            var files = State();
            var keys = new Dictionary<string, object>(_prefs.Values);
            var answer = SetSlot("2");

            Assert.That((bool)answer["snapshotCreated"], Is.EqualTo(what != "nothing"));
            Assert.That((string)answer["snapshot"] == first, Is.EqualTo(what == "nothing"));
            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(keys));
        }

        [Test]
        public void Saves_that_the_user_has_changed_after_a_restore_between_two_changes_get_a_new_snapshot()
        {
            Put("slot.txt", "of the user");
            SetSlot("1");
            // The user plays, and the agent makes a snapshot of that before it goes on.
            Put("slot.txt", "played once");
            var played = Snapshot();
            SetSlot("2");
            Ok(new { snapshot = played }, RestoreTool);

            var same = SetSlot("3");

            Assert.That((bool)same["snapshotCreated"], Is.False);
            Assert.That((string)same["snapshot"], Is.EqualTo(played), "It has the saves as they were.");
            Assert.That((string)SetSlot("3 again")["snapshot"], Is.EqualTo(played), "Also for the changes after the first one.");

            Ok(new { snapshot = played }, RestoreTool);
            Put("slot.txt", "played for some hours more");

            var answer = SetSlot("4");

            Assert.That((bool)answer["snapshotCreated"], Is.True);
            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("played for some hours more"));
        }

        [Test]
        public void Snapshot_from_before_a_test_of_the_agent_is_named_beside_the_new_one()
        {
            Put("slot.txt", "of the user");
            var before = Snapshot();
            // As the game does it while the agent tries it.
            Put("slot.txt", "written by the test");

            var answer = SetSlot("1");

            Assert.That((bool)answer["snapshotCreated"], Is.True);
            Assert.That(answer["otherSnapshots"].Select(s => (string)s), Is.EqualTo(new[] { before }));
            Ok(new { snapshot = before }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("of the user"));
        }

        [Test]
        public void Snapshots_without_a_free_place_stop_the_first_change()
        {
            Put("slot.txt", "slot");
            for (var i = 0; i < SaveSnapshots.MaxSnapshots; i++)
            {
                Snapshot();
            }

            SaveSnapshots.ForgetSession();
            var files = State();

            var error = Fails(new { files = new Dictionary<string, object> { ["slot.txt"] = "1" } }, ToolErrorCodes.InvalidArguments, SetTool);

            Assert.That(error.Hint, Does.Contain("delete_save_snapshot"));
            Assert.That(State(), Is.EqualTo(files));
        }

        [Test]
        public void File_that_is_only_for_reading_is_refused_with_the_reason([Values] bool delete)
        {
            Put("slot.txt", "slot");
            Put("locked.txt", "locked");
            var locked = Path.Combine(_root, "locked.txt");
            File.SetAttributes(locked, FileAttributes.ReadOnly);

            var error = Fails(
                new { files = new Dictionary<string, object> { ["slot.txt"] = "1", ["locked.txt"] = delete ? null : "1" } }, ToolErrorCodes.ToolFailed, SetTool);

            Assert.That(error.Message, Does.Contain("'locked.txt'").And.Contain("read-only"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
            Assert.That(File.ReadAllText(locked), Is.EqualTo("locked"));
            Assert.That(Directory.Exists(_store), Is.False, "No snapshot was made.");
        }

        [TestCase("deleted")]
        [TestCase("not kept")]
        [TestCase("damaged")]
        [TestCase("damaged keys")]
        [TestCase("of another game")]
        public void Snapshot_that_cannot_be_restored_does_not_count(string how)
        {
            Put("slot.txt", "slot");
            var id = Snapshot();
            switch (how)
            {
                case "deleted":
                    Ok(new { snapshot = id }, DeleteTool);
                    break;
                case "not kept":
                    Ok(new { snapshot = id, keep = false }, RestoreTool);
                    break;
                case "damaged keys":
                    File.WriteAllText(Path.Combine(_store, id, "prefs.json"), "[ ]");
                    break;
                case "damaged":
                    File.WriteAllText(Path.Combine(_store, id, "snapshot.json"), "{");
                    break;
                default:
                    SaveStore.RootOverride = Path.Combine(_folder, "other");
                    Directory.CreateDirectory(SaveStore.RootOverride);
                    break;
            }

            var answer = SetSlot("1");

            Assert.That((bool)answer["snapshotCreated"], Is.True);
            Assert.That((string)answer["snapshot"], Is.Not.EqualTo(id));
        }

        [TestCase("{}", "nothing to change")]
        [TestCase("{'files': {}, 'prefs': {}}", "nothing to change")]
        [TestCase("{'files': {'new.txt': 'new', '../secret.txt': 'x'}}", "is not a path of a file")]
        [TestCase("{'files': {'new.txt': 'new', '../secret.txt': null}}", "is not a path of a file")]
        [TestCase("{'files': {'new.txt': 'new', '': 'x'}}", "is not a path of a file")]
        [TestCase("{'files': {'new.txt': 'new', 'slots': 'x'}}", "'slots' is a folder")]
        [TestCase("{'files': {'new.txt': 'new', 'slots': null}}", "'slots' is a folder")]
        [TestCase("{'files': {'new.txt': 'new', 'slots/slot.txt/a/b.txt': 'x'}}", "'slots/slot.txt' is a file")]
        [TestCase("{'files': {'new.txt': 'new', 'NEW.txt': 'x'}}", "cannot be changed together")]
        [TestCase("{'files': {'new/a.txt': 'new', 'new': 'x'}}", "cannot be changed together")]
        [TestCase("{'files': {'new.txt': 'new', 'data.json': {'gold': 5}}}", "must be a text or null")]
        [TestCase("{'files': {'new.txt': 'new', 'data.json': 5}}", "must be a text or null")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': 5}}", "neither an object")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'value': 5}}}", "'type' must be")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'bool', 'value': true}}}", "'type' must be")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int'}}}", "whole number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int', 'value': '5'}}}", "whole number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int', 'value': 5.5}}}", "whole number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int', 'value': 2147483648}}}", "whole number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int', 'value': 99999999999999999999}}}", "whole number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'float', 'value': 1e39}}}", "a float must be a number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'float', 'value': null}}}", "a float must be a number")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'string', 'value': 5}}}", "a string must be a valid text")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'gold': {'type': 'int', 'value': 5, 'extra': 1}}}", "'extra' is unknown")]
        [TestCase("{'files': {'new.txt': 'new'}, 'prefs': {'new': {'type': 'int', 'value': 1}, '': null}}", "the name of a key")]
        public void Wrong_argument_changes_nothing_at_all(string args, string message)
        {
            AssertRefusedChange(JObject.Parse(args), message);
        }

        [Test]
        public void Text_that_cannot_be_kept_as_it_is_is_refused()
        {
            var half = "a" + (char)0xD83E;
            var zero = "a" + (char)0 + "b";

            AssertRefusedChange(new { files = new Dictionary<string, object> { ["new.txt"] = "new", ["half.txt"] = half } }, "half of a surrogate pair");
            foreach (var text in new[] { half, zero })
            {
                AssertRefusedChange(new { prefs = new Dictionary<string, object> { ["new"] = Pref("int", 1), ["gold"] = Pref("string", text) } }, "a string must be a valid text");
                AssertRefusedChange(new { prefs = new Dictionary<string, object> { ["new"] = Pref("int", 1), [text] = Pref("int", 1) } }, "the name of a key");
            }
        }

        [Test]
        public void Deleting_what_is_not_there_changes_nothing_and_needs_no_snapshot()
        {
            var answer = Ok(
                new { files = new Dictionary<string, object> { ["none/slot.txt"] = null }, prefs = new Dictionary<string, object> { ["none"] = null } }, SetTool);

            Assert.That(answer["changed"], Is.Empty);
            Assert.That((bool)answer["snapshotCreated"], Is.False);
            Assert.That(answer["snapshot"], Is.Null);
            Assert.That(State(), Is.Empty);
            Assert.That(Directory.Exists(_store), Is.False);
        }

        [Test]
        public void Snapshot_over_a_limit_stops_the_first_change()
        {
            Put("slot.txt", "slot");
            _prefs.Values["gold"] = 1;
            var files = State();
            SaveSnapshots.MaxBytes = 3;

            var error = Fails(
                new { files = new Dictionary<string, object> { ["slot.txt"] = "1" }, prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 2) } },
                ToolErrorCodes.InvalidArguments, SetTool);

            Assert.That(error.Message, Does.Contain("No snapshot was made"));
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(1));
        }

        [Test]
        public void File_that_cannot_be_written_brings_the_others_back([Values] bool canBeRead)
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            Put("a.txt", "a");
            Put("gone.txt", "gone");
            Put("slots/busy.txt", "busy");
            File.SetLastWriteTimeUtc(Path.Combine(_root, "a.txt"), new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(Path.Combine(_root, "gone.txt"), new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc));
            _prefs.Values["gold"] = 1;
            var files = State();
            Snapshot();
            var args = new
            {
                files = new Dictionary<string, object> { ["a.txt"] = "1", ["new/inner/b.txt"] = "2", ["gone.txt"] = null, ["slots/busy.txt"] = "3" },
                prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 2) }
            };

            // When it can be read, only the attempt to replace it tells, after the other files.
            using (new FileStream(Path.Combine(_root, "slots", "busy.txt"), FileMode.Open, FileAccess.Read, canBeRead ? FileShare.Read : FileShare.None))
            {
                var error = Fails(args, ToolErrorCodes.ToolFailed, SetTool);

                Assert.That(error.Message, Does.Contain("'slots/busy.txt'").And.Contain("as they were before").And.Not.Contain(Home()));
            }

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 1 }));
            Ok(args, SetTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slots", "busy.txt")), Is.EqualTo("3"));
        }

        [Test]
        public void Key_that_cannot_be_set_brings_files_and_keys_back()
        {
            Put("slot.txt", "slot");
            _prefs.Values["gold"] = 1;
            _prefs.Values["gone"] = "text";
            _prefs.Refused = "bad";
            var files = State();

            var error = Fails(
                new
                {
                    files = new Dictionary<string, object> { ["slot.txt"] = "1", ["new/b.txt"] = "2" },
                    prefs = new Dictionary<string, object> { ["gold"] = Pref("float", 2), ["new"] = Pref("int", 3), ["gone"] = null, ["bad"] = Pref("int", 4) }
                }, ToolErrorCodes.ToolFailed, SetTool);

            Assert.That(error.Message, Does.Contain("The key 'bad'").And.Contain("Could not store the key").And.Contain("as they were before"));
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 1, ["gone"] = "text" }));
            Assert.That(_prefs.Values["gold"], Is.TypeOf<int>());
        }

        [Test]
        public void Change_goes_through_no_link()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "private.txt"), "the secret");
            var link = Path.Combine(_root, "link");
            MakeLink(link, outside);
            try
            {
                foreach (var (path, text) in new (string, string)[] { ("link/private.txt", "1"), ("link/private.txt", null), ("link/new.txt", "1"), ("link", null) })
                {
                    var error = Fails(new { files = new Dictionary<string, object> { ["slot.txt"] = "1", [path] = text } }, ToolErrorCodes.InvalidArguments, SetTool);

                    Assert.That(error.Message, Does.Contain("link to another place"), path);
                }

                Assert.That(Directory.GetFiles(outside).Select(Path.GetFileName), Is.EqualTo(new[] { "private.txt" }));
                Assert.That(File.ReadAllText(Path.Combine(outside, "private.txt")), Is.EqualTo("the secret"));
                Assert.That(File.Exists(Path.Combine(_root, "slot.txt")), Is.False);
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        [Test]
        public void Changed_keys_that_cannot_be_listed_are_brought_back()
        {
            _prefs.CanList = false;
            _prefs.Values["gold"] = 5;
            _prefs.Values["foreign"] = 1;

            var answer = Ok(new { prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 6), ["new"] = Pref("int", 1) } }, SetTool);
            _prefs.Values["foreign"] = 2;
            var listed = Ok(new { })["snapshots"].Single();
            var restored = Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);

            Assert.That((bool)listed["prefsListed"], Is.False);
            Assert.That((int)listed["prefs"], Is.EqualTo(1), "The new key was not there.");
            Assert.That((int)restored["prefs"], Is.EqualTo(1));
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 5, ["foreign"] = 2 }));
        }

        [Test]
        public void Key_that_the_snapshots_of_the_session_do_not_know_is_added_to_them()
        {
            _prefs.Hidden = "hidden";
            _prefs.Values["hidden"] = 0.1f;
            _prefs.Values["listed"] = "text";
            Put("slot.txt", "slot");
            var older = Snapshot();
            Put("slot.txt", "changed");
            var newer = Snapshot();

            var first = Ok(new { prefs = new Dictionary<string, object> { ["hidden"] = Pref("int", 1), ["listed"] = Pref("int", 1) } }, SetTool);
            var second = Ok(new { prefs = new Dictionary<string, object> { ["hidden"] = Pref("int", 2), ["new"] = Pref("int", 2) } }, SetTool);

            Assert.That((bool)first["snapshotCreated"], Is.False);
            Assert.That((bool)second["snapshotCreated"], Is.False);
            Assert.That(Ok(new { })["snapshots"].Select(s => (int)s["prefs"]), Is.EqualTo(new[] { 2, 2 }));
            foreach (var (id, text) in new[] { (newer, "changed"), (older, "slot") })
            {
                _prefs.Values["hidden"] = 3;
                _prefs.Values["new"] = 3;

                Ok(new { snapshot = id }, RestoreTool);

                Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["hidden"] = 0.1f, ["listed"] = "text" }), "As before the first change, not before the second.");
                Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo(text));
            }
        }

        [Test]
        public void Key_that_cannot_be_added_to_the_snapshot_is_not_changed()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            _prefs.CanList = false;
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            using (new FileStream(Path.Combine(_store, id, "snapshot.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var error = Fails(new { prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 6) } }, ToolErrorCodes.ToolFailed, SetTool);

                Assert.That(error.Message, Does.Contain(id).And.Contain("Nothing was changed").And.Not.Contain(Home()));
            }

            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 5 }));
        }

        [Test]
        public void Change_after_an_interrupted_restore_works_on_the_saves_from_before()
        {
            Put("slot.txt", "from before");
            Directory.Move(_root, _root + SaveSnapshots.OldSuffix);

            var answer = SetSlot("1");

            Assert.That(Changes(answer), Is.EqualTo(new[] { "slot.txt changed" }), "It was there before the change.");
            AssertNothingBesideTheSaves();
            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("from before"));
        }

        [Test]
        public void Nothing_is_changed_while_it_is_not_known_which_saves_count()
        {
            Put("slot.txt", "newer");
            Snapshot();
            var old = _root + SaveSnapshots.OldSuffix;
            Directory.CreateDirectory(old);
            File.WriteAllText(Path.Combine(old, "slot.txt"), "from before");

            var error = Fails(new { files = new Dictionary<string, object> { ["slot.txt"] = "1" } }, ToolErrorCodes.ToolFailed, SetTool);

            Assert.That(error.Message, Does.Contain("was interrupted"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("newer"));
            Assert.That(File.ReadAllText(Path.Combine(old, "slot.txt")), Is.EqualTo("from before"));
        }

        [Test]
        public void Log_of_changes_has_counts_and_the_snapshot_but_no_contents()
        {
            Put("slot.txt", "hush-hush before");
            Put("gone.txt", "hush-hush gone");
            _prefs.Refused = "bad";
            var console = Console.Out;
            var log = new StringWriter();
            Console.SetOut(log);
            string id;
            try
            {
                id = (string)Ok(
                    new
                    {
                        files = new Dictionary<string, object> { ["slot.txt"] = "hush-hush", ["gone.txt"] = null },
                        prefs = new Dictionary<string, object> { ["token"] = Pref("string", "hush-hush too") }
                    }, SetTool)["snapshot"];
                Fails(new { prefs = new Dictionary<string, object> { ["bad"] = Pref("string", "hush-hush bad") } }, ToolErrorCodes.ToolFailed, SetTool);
            }
            finally
            {
                Console.SetOut(console);
            }

            var text = log.ToString();
            Assert.That(text, Does.Contain($"save snapshot {id} made: 2 files"));
            Assert.That(
                text,
                Does.Contain($"save data set: 1 files with 9 bytes to write, 1 to delete, 1 keys to set, 0 to delete, snapshot {id}, made now True, game running False, request r1"));
            Assert.That(text, Does.Contain("save data not set: PlayerPrefsException").And.Contain("reverted True, request r2: The key 'bad'"));
            Assert.That(text, Does.Not.Contain("hush-hush").And.Not.Contain(_root).And.Not.Contain(Home()).And.Not.Contain(Home().Replace('\\', '/')));
        }

        [Test]
        public void Keys_that_cannot_be_listed_and_that_the_user_has_changed_get_a_new_snapshot([Values] bool changed)
        {
            _prefs.CanList = false;
            _prefs.Values["gold"] = 5;
            var first = (string)Ok(new { prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 6) } }, SetTool)["snapshot"];
            Ok(new { snapshot = first }, RestoreTool);
            if (changed)
            {
                _prefs.Values["gold"] = 7;
            }

            var answer = Ok(new { prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 8) } }, SetTool);

            Assert.That((bool)answer["snapshotCreated"], Is.EqualTo(changed));
            Ok(new { snapshot = (string)answer["snapshot"] }, RestoreTool);
            Assert.That(_prefs.Values["gold"], Is.EqualTo(changed ? 7 : 5));
        }

        [Test]
        public void Running_game_is_given_a_snapshot_of_the_user_before_a_newer_one_of_the_agent()
        {
            static SaveSnapshotRecord Record(string id, bool? edited) => new SaveSnapshotRecord { Info = new SaveSnapshotInfo { Id = id, Edited = edited } };
            var agent = Record("agent", true);
            var user = Record("user", null);

            Assert.That(SaveSnapshots.OfUser(new List<SaveSnapshotRecord> { agent, user }, true), Is.SameAs(user));
            Assert.That(SaveSnapshots.OfUser(new List<SaveSnapshotRecord> { agent }, true), Is.SameAs(agent));
        }

        [Test]
        public void Restore_that_cannot_be_reverted_keeps_the_saves_from_before()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows keeps a folder with an open file from being renamed.");
            }

            Put("a.txt", "of the snapshot");
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            Put("a.txt", "from before");
            _prefs.Values["gold"] = 6;
            FileStream held = null;
            _prefs.OnSet = () =>
            {
                // The game opens a file of the saves that are in their place already.
                held = new FileStream(Path.Combine(_root, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
                throw new PlayerPrefsException("Could not store the key");
            };
            ErrorInfo error;
            try
            {
                error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);
            }
            finally
            {
                held?.Dispose();
            }

            Assert.That(error.Message, Does.Contain("could not be put back").And.Not.Contain("as they were before").And.Not.Contain(Home()));
            Assert.That(error.Hint, Does.Contain("/saves.pwd-old'"));
            Assert.That(File.ReadAllText(Path.Combine(_root + SaveSnapshots.OldSuffix, "a.txt")), Is.EqualTo("from before"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "a.txt")), Is.EqualTo("of the snapshot"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(6), "The keys are reverted all the same.");
            Assert.That(Ok(new { })["snapshots"].Single()["id"].ToString(), Is.EqualTo(id));
            Assert.That(Fails(new { }, ToolErrorCodes.ToolFailed, SnapshotTool).Message, Does.Contain("was interrupted"));
        }

        [Test]
        public void Change_that_cannot_be_reverted_is_told_and_the_snapshot_stays_that_of_the_user()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows locks an open file for everybody.");
            }

            Put("a.txt", "of the user");
            _prefs.Values["gold"] = 1;
            var args = new
            {
                files = new Dictionary<string, object> { ["a.txt"] = "changed" },
                prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 2) }
            };
            FileStream held = null;
            _prefs.OnSet = () =>
            {
                held = new FileStream(Path.Combine(_root, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read);
                throw new PlayerPrefsException("Could not store the key");
            };
            ErrorInfo error;
            try
            {
                error = Fails(args, ToolErrorCodes.ToolFailed, SetTool);
            }
            finally
            {
                held?.Dispose();
            }

            Assert.That(error.Message, Does.Contain("could not all be brought back").And.Not.Contain(Home()));
            Assert.That(error.Hint, Does.Contain("restore_saves"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "a.txt")), Is.EqualTo("changed"));
            var id = (string)Ok(new { })["snapshots"].Single()["id"];

            var next = Ok(args, SetTool);

            Assert.That((bool)next["snapshotCreated"], Is.False, "A half changed save is not one of the user.");
            Assert.That((string)next["snapshot"], Is.EqualTo(id));
            Ok(new { snapshot = id }, RestoreTool);
            Assert.That(File.ReadAllText(Path.Combine(_root, "a.txt")), Is.EqualTo("of the user"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(1));
        }

        [Test]
        public void Replaced_saves_that_cannot_be_removed_are_told_in_the_note()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows keeps a folder with an open file from being renamed.");
            }

            Put("a.txt", "of the snapshot");
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            Put("a.txt", "from before");
            FileStream held = null;
            _prefs.OnSet = () => held = new FileStream(Path.Combine(_root + SaveSnapshots.OldSuffix, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
            JToken restored;
            try
            {
                restored = Ok(new { snapshot = id }, RestoreTool);
            }
            finally
            {
                held?.Dispose();
            }

            Assert.That((string)restored["note"], Does.Contain("could not be removed").And.Contain("/saves.pwd-old'"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "a.txt")), Is.EqualTo("of the snapshot"));
            Assert.That(File.ReadAllText(Path.Combine(_root + SaveSnapshots.OldSuffix, "a.txt")), Is.EqualTo("from before"));
        }

        [Test]
        public void Snapshot_that_cannot_be_deleted_stays_whole([Values] bool afterRestore)
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows keeps a folder with an open file from being renamed.");
            }

            Put("slot.txt", "slot");
            var id = Snapshot();
            Put("slot.txt", "changed");
            using (new FileStream(Path.Combine(_store, id, "files", "slot.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (afterRestore)
                {
                    var restored = Ok(new { snapshot = id, keep = false }, RestoreTool);

                    Assert.That((bool)restored["snapshotKept"], Is.True);
                    Assert.That((string)restored["note"], Does.Contain("cannot be deleted").And.Not.Contain(Home()));
                    Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("slot"));
                }
                else
                {
                    var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, DeleteTool);

                    Assert.That(error.Message, Does.Contain("cannot be deleted").And.Not.Contain(Home()));
                }
            }

            var listed = Ok(new { })["snapshots"].Single();
            Assert.That((string)listed["id"], Is.EqualTo(id));
            Assert.That(listed["damaged"], Is.Null);
            Ok(new { snapshot = id }, RestoreTool);
            Ok(new { snapshot = id }, DeleteTool);
        }

        [Test]
        public void Saves_from_before_an_interrupted_restore_that_are_held_open_are_not_lost()
        {
            if (!OnWindows)
            {
                Assert.Ignore("Only Windows keeps a folder with an open file from being renamed.");
            }

            Put("slot.txt", "from before");
            var old = _root + SaveSnapshots.OldSuffix;
            Directory.Move(_root, old);
            using (new FileStream(Path.Combine(old, "slot.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var error = Fails(new { }, ToolErrorCodes.ToolFailed, SnapshotTool);

                Assert.That(error.Message, Does.Contain("cannot be put back").And.Contain("/saves.pwd-old'").And.Not.Contain(Home()));
            }

            Snapshot();
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("from before"));
        }

        [TestCase("prefs.json", "colour", "5")]
        [TestCase("prefs.json", "int", "five")]
        [TestCase("snapshot.json", "float", "")]
        public void Key_of_a_snapshot_that_cannot_be_read_stops_the_restore(string part, string type, string value)
        {
            Put("slot.txt", "slot");
            _prefs.Values["gold"] = 5;
            var id = Snapshot();
            Put("slot.txt", "changed");
            var keys = new JArray(new JObject { ["key"] = "gold", ["type"] = type, ["value"] = value });
            var path = Path.Combine(_store, id, "snapshot.json");
            var record = JObject.Parse(File.ReadAllText(path));
            if (part == "prefs.json")
            {
                var bytes = new UTF8Encoding(false).GetBytes(keys.ToString());
                File.WriteAllBytes(Path.Combine(_store, id, part), bytes);
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    // The hash is right: only the value is wrong.
                    record["prefsSha256"] = string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2")));
                }
            }
            else
            {
                record["namedPrefs"] = keys;
            }

            File.WriteAllText(path, record.ToString());

            var error = Fails(new { snapshot = id }, ToolErrorCodes.ToolFailed, RestoreTool);

            Assert.That(error.Message, Does.Contain("is damaged").And.Contain($"'{part}'"));
            Assert.That(File.ReadAllText(Path.Combine(_root, "slot.txt")), Is.EqualTo("changed"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(5));
        }

        [Test]
        public void Keys_are_not_changed_when_a_snapshot_that_needs_them_is_damaged()
        {
            _prefs.CanList = false;
            _prefs.Values["gold"] = 5;
            var id = (string)SetSlot("1")["snapshot"];
            File.WriteAllText(Path.Combine(_store, id, "prefs.json"), "[");

            var error = Fails(new { prefs = new Dictionary<string, object> { ["gold"] = Pref("int", 6) } }, ToolErrorCodes.ToolFailed, SetTool);

            Assert.That(error.Message, Does.Contain(id).And.Contain("is damaged"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(5));
        }

        [Test]
        public void Folder_with_a_link_in_the_place_of_a_saved_file_stops_the_restore()
        {
            if (!OnWindows)
            {
                Assert.Ignore("The test makes a junction of Windows.");
            }

            var outside = Path.Combine(_folder, "outside");
            Directory.CreateDirectory(outside);
            Put("slot", "a file");
            var id = Snapshot();
            File.Delete(Path.Combine(_root, "slot"));
            Directory.CreateDirectory(Path.Combine(_root, "slot"));
            var link = Path.Combine(_root, "slot", "link");
            MakeLink(link, outside);
            try
            {
                var error = Fails(new { snapshot = id }, ToolErrorCodes.InvalidArguments, RestoreTool);

                Assert.That(error.Message, Does.Contain("'slot/link'").And.Contain("Nothing was changed"));
                Assert.That((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, Is.True);
            }
            finally
            {
                Directory.Delete(link);
            }
        }

        // The token is cancelled while the files are copied, not before the call.
        [TestCase(false)]
        [TestCase(true)]
        public void Snapshot_or_restore_that_is_cancelled_while_it_copies_leaves_nothing(bool restore)
        {
            Put("a.txt", "a");
            Put("b.txt", "b");
            var id = Snapshot();
            Put("a.txt", "changed");
            var files = State();
            using (var source = new System.Threading.CancellationTokenSource())
            {
                var reports = 0;
                var context = new ToolContext("c1", null, null, null, null, (_, __) =>
                {
                    reports++;
                    source.Cancel();
                }, source.Token);

                Assert.Throws<OperationCanceledException>(() =>
                {
                    if (restore)
                    {
                        SaveSnapshots.Restore(id, true, context);
                    }
                    else
                    {
                        SaveSnapshots.Create(null, context);
                    }
                });

                Assert.That(reports, Is.EqualTo(1));
            }

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(Directory.GetDirectories(_store).Select(Path.GetFileName), Is.EqualTo(new[] { id }));
            AssertNothingBesideTheSaves();
        }

        [Test]
        public void Cancelled_change_changes_nothing()
        {
            Put("slot.txt", "slot");
            _prefs.Values["gold"] = 1;
            Snapshot();
            var files = State();
            var context = new ToolContext("c1", null, null, null, null, null, new System.Threading.CancellationToken(true));

            Assert.Throws<OperationCanceledException>(() => SaveDataTools.SetSaveData(
                context,
                new Dictionary<string, JToken> { ["slot.txt"] = "1" },
                new Dictionary<string, JToken> { ["gold"] = JObject.FromObject(Pref("int", 2)) }));

            Assert.That(State(), Is.EqualTo(files));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(1));
        }

        private static string Home()
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        private void AssertRefusedPath(string path)
        {
            var error = Fails(new { file = path }, ToolErrorCodes.InvalidArguments);

            Assert.That(error.Message, Does.Contain("is not a path of a file of the saves"));
            Assert.That(error.Hint, Does.Contain("relative to the root"));
        }

        private void Put(string path, string text)
        {
            Put(path, new UTF8Encoding(false).GetBytes(text));
        }

        private void Put(string path, byte[] bytes)
        {
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, bytes);
        }

        private static object Pref(string type, object value)
        {
            return new { type, value };
        }

        private JToken SetSlot(string text)
        {
            return Ok(new { files = new Dictionary<string, object> { ["slot.txt"] = text } }, SetTool);
        }

        private static IEnumerable<string> Changes(JToken answer)
        {
            return answer["changed"].Select(c => $"{c["file"] ?? c["key"]} {c["change"]}");
        }

        /// <summary>The arguments may have a good part too: it must not be done either.</summary>
        private void AssertRefusedChange(object args, string message)
        {
            Put("slots/slot.txt", "slot");
            _prefs.Values["gold"] = 1;
            var files = State();

            var error = Fails(args, ToolErrorCodes.InvalidArguments, SetTool);

            Assert.That(error.Message, Does.Contain(message));
            Assert.That(State(), Is.EqualTo(files));
            Assert.That(File.ReadAllText(Path.Combine(_folder, "secret.txt")), Is.EqualTo("the secret"));
            Assert.That(
                Directory.GetFileSystemEntries(_folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "saves", "secret.txt" }), "Nothing is made beside the saves.");
            Assert.That(_prefs.Values, Is.EqualTo(new Dictionary<string, object> { ["gold"] = 1 }));
            Assert.That(Directory.Exists(_store), Is.False, "No snapshot was made.");
        }

        private string Snapshot()
        {
            return (string)Ok(new { }, SnapshotTool)["id"];
        }

        /// <summary>All that is in the folder of the saves: a folder by its path, a file with its bytes and its time too.</summary>
        private List<string> State()
        {
            return Directory.GetDirectories(_root, "*", SearchOption.AllDirectories)
                .Concat(Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
                    .Select(f => $"{f}|{Convert.ToBase64String(File.ReadAllBytes(f))}|{File.GetLastWriteTimeUtc(f).Ticks}"))
                .OrderBy(e => e, StringComparer.Ordinal).ToList();
        }

        private void AssertNothingBesideTheSaves()
        {
            Assert.That(Directory.GetDirectories(_folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "saves", "library" }));
        }

        private static void MakeLink(string link, string target)
        {
            using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false }))
            {
                process.WaitForExit();
                Assert.That(process.ExitCode, Is.Zero, "The link was not made.");
            }
        }

        private JToken Ok(object args, string tool = GetTool)
        {
            var answer = Send(args, tool);
            Assert.That(answer.Ok, Is.True, answer.Error?.Message + " " + answer.Error?.Hint);
            return answer.Data;
        }

        private ErrorInfo Fails(object args, string code, string tool = GetTool)
        {
            var answer = Send(args, tool);
            Assert.That(answer.Ok, Is.False, answer.Data?.ToString());
            Assert.That(answer.Error.Code, Is.EqualTo(code), answer.Error.Message);
            return answer.Error;
        }

        private ResultMessage Send(object args, string tool)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }
    }

    /// <summary>The saves of a running game, in its real folder: the test adds one file there and deletes it.</summary>
    [Category("Slow")]
    public class SaveDataPlayModeTests
    {
        private const string PrefsKey = "Playwarden.tests.savedataplay";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private Object[] _gameWindows;
        private DispatcherHarness _bridge;
        private FakePrefs _prefs;
        private string _file;
        private string _folder;
        private SessionMemory _session;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            // A script that an earlier test has left or removed still waits for its reload: it would come in the middle of the game and break the run.
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            _gameWindows = GameWindows();
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _prefs = new FakePrefs();
            _session = SessionMemory.SetAside();
            SavePrefs.Override = _prefs;
            _file = "pwd-save-" + Guid.NewGuid().ToString("N") + ".json";
            _folder = Path.Combine(Path.GetTempPath(), "pwd-saves-" + Guid.NewGuid().ToString("N"));
            SaveSnapshots.FolderOverride = Path.Combine(_folder, "library");
            _bridge = new DispatcherHarness(PrefsKey, TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(SaveDataTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList());
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            SavePrefs.Override = null;
            SaveStore.RootOverride = null;
            SaveSnapshots.FolderOverride = null;
            _session?.PutBack();
            _bridge?.Dispose();
            if (_folder != null && Directory.Exists(_folder))
            {
                Directory.Delete(_folder, true);
            }

            if (_file != null)
            {
                File.Delete(Path.Combine(Application.persistentDataPath, _file));
            }

            // Entering Play Mode opens a Game window, in batch mode too, and tests that run later expect none.
            foreach (EditorWindow window in GameWindows().Except(_gameWindows))
            {
                window.Close();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator File_that_the_game_has_saved_is_seen()
        {
            yield return new EnterPlayMode(false);
            var writer = new GameObject("Saves").AddComponent<SaveWriter>();
            writer.fileName = _file;
            writer.text = "{\"gold\": 7}";
            for (var i = 0; i < 100000 && !writer.Saved; i++)
            {
                yield return null;
            }

            Assert.That(writer.Saved, Is.True);

            var listed = Listed();
            var read = Ok("read", new { file = _file });

            Assert.That((long)listed["size"], Is.EqualTo(11));
            Assert.That((string)read["text"], Is.EqualTo("{\"gold\": 7}"));
            Assert.That((long)read["size"], Is.EqualTo(11));
        }

        [UnityTest]
        public IEnumerator Running_game_allows_no_snapshot_and_no_restore()
        {
            var slot = OwnSaves("slot");
            var id = (string)Ok("before", new { }, "snapshot_saves")["id"];
            File.WriteAllText(slot, "changed");

            yield return new EnterPlayMode(false);

            foreach (var (tool, args) in new (string, object)[] { ("snapshot_saves", new { }), ("restore_saves", new { snapshot = id }) })
            {
                var answer = Send(tool, args, tool);
                Assert.That(answer.Ok, Is.False, tool);
                Assert.That(answer.Error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState), tool);
            }

            Assert.That(File.ReadAllText(slot), Is.EqualTo("changed"));
            Assert.That((string)Ok("list", new { })["snapshots"].Single()["id"], Is.EqualTo(id));
            Ok("delete", new { snapshot = id }, "delete_save_snapshot");
            Assert.That(Ok("empty", new { })["snapshots"], Is.Empty);
        }

        [UnityTest]
        public IEnumerator Running_game_allows_no_change_without_a_snapshot()
        {
            var slot = OwnSaves("slot");
            _prefs.Values["gold"] = 1;

            yield return new EnterPlayMode(false);

            var answer = Send("set", Change(), "set_save_data");
            Assert.That(answer.Ok, Is.False);
            Assert.That(answer.Error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState), answer.Error.Message);
            Assert.That(answer.Error.Hint, Does.Contain("snapshot_saves"));
            Assert.That(File.ReadAllText(slot), Is.EqualTo("slot"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(1));
            Assert.That(Ok("list", new { })["snapshots"], Is.Empty);
        }

        [UnityTest]
        public IEnumerator Running_game_allows_a_change_after_a_snapshot()
        {
            var slot = OwnSaves("slot");
            _prefs.CanList = false;
            _prefs.Values["gold"] = 1;
            var id = (string)Ok("before", new { }, "snapshot_saves")["id"];

            yield return new EnterPlayMode(false);

            var answer = Ok("set", Change(), "set_save_data");
            Assert.That((string)answer["snapshot"], Is.EqualTo(id));
            Assert.That((bool)answer["snapshotCreated"], Is.False);
            Assert.That(File.ReadAllText(slot), Is.EqualTo("changed"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(2));

            yield return new ExitPlayMode();

            Ok("restore", new { snapshot = id }, "restore_saves");
            Assert.That(File.ReadAllText(slot), Is.EqualTo("slot"));
            Assert.That(_prefs.Values["gold"], Is.EqualTo(1), "The key was added to the snapshot while the game ran.");
        }

        [UnityTest]
        public IEnumerator Running_game_allows_no_change_after_an_interrupted_restore()
        {
            var slot = OwnSaves("slot");
            var root = SaveStore.RootOverride;
            var old = root + SaveSnapshots.OldSuffix;
            Ok("before", new { }, "snapshot_saves");

            yield return new EnterPlayMode(false);

            Directory.CreateDirectory(old);
            var beside = Send("beside", Change(), "set_save_data");
            Assert.That(File.ReadAllText(slot), Is.EqualTo("slot"));
            // The folder of the saves is missing: in Edit Mode the other one would get its name back.
            Directory.Delete(old);
            Directory.Move(root, old);
            var instead = Send("instead", Change(), "set_save_data");

            foreach (var answer in new[] { beside, instead })
            {
                Assert.That(answer.Ok, Is.False);
                Assert.That(answer.Error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed), answer.Error.Message);
                Assert.That(answer.Error.Message, Does.Contain("was interrupted"));
            }

            Assert.That(Directory.Exists(root), Is.False, "Nothing is renamed while the game runs.");
            Assert.That(File.ReadAllText(Path.Combine(old, "slot.txt")), Is.EqualTo("slot"));
        }

        private static object Change()
        {
            return new
            {
                files = new Dictionary<string, object> { ["slot.txt"] = "changed" },
                prefs = new Dictionary<string, object> { ["gold"] = new { type = "int", value = 2 } }
            };
        }

        // Not the real folder: what a test does to it must not reach the saves of the project.
        private string OwnSaves(string text)
        {
            SaveStore.RootOverride = Path.Combine(_folder, "saves");
            Directory.CreateDirectory(SaveStore.RootOverride);
            var slot = Path.Combine(SaveStore.RootOverride, "slot.txt");
            File.WriteAllText(slot, text);
            return slot;
        }

        // The folder is a real one: other files may be there, on any page.
        private JToken Listed()
        {
            string cursor = null;
            for (var page = 0; page < 100; page++)
            {
                var data = Ok("list" + page, new { limit = 500, cursor });
                var found = data["files"].FirstOrDefault(f => (string)f["path"] == _file);
                if (found != null)
                {
                    return found;
                }

                cursor = (string)data["nextCursor"];
                if (cursor == null)
                {
                    break;
                }
            }

            Assert.Fail("The file is not in the list.");
            return null;
        }

        private JToken Ok(string id, object args, string tool = "get_save_data")
        {
            var answer = Send(id, args, tool);
            Assert.That(answer.Ok, Is.True, answer.Error?.Message + " " + answer.Error?.Hint);
            return answer.Data;
        }

        private ResultMessage Send(string id, object args, string tool)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private static Object[] GameWindows()
        {
            return Resources.FindObjectsOfTypeAll(typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView"));
        }
    }
}
