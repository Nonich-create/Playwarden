using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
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
    /// <summary>The import goes through the real dispatcher and writes real assets, so that failures and undo are real too.</summary>
    [Category("Slow")]
    public class DataTableToolsTests
    {
        private const string Folder = "Assets/PlaywardenDataTableTests";
        private const string Data = Folder + "/Weapons";
        private const string PrefsKey = "Playwarden.tests.datatable";
        private const string Type = nameof(TableProbe);

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenDataTableTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(DataTableTools)), Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            RefusedSave.Path = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Import_writes_assets_in_edit_mode_without_undo()
        {
            var tool = Candidates(typeof(DataTableTools)).Single(c => c.Item2.Name == "import_data_table").Item2;

            Assert.That(tool.Access, Is.EqualTo(AccessLevel.AssetWrite));
            Assert.That(tool.Modes, Is.EqualTo(ToolModes.Edit));
            Assert.That(tool.UsesUndo, Is.False);
        }

        // ----- creating and updating -----

        [Test]
        public void Table_creates_an_asset_for_each_row_and_a_second_import_writes_only_the_changed_one()
        {
            var source = Csv(
                "name,damage,speed,title,rare,kind",
                "Sword,10,1.5,Long sword,true,Melee",
                "Bow,4,2.25,\"Bow, short\",false,Ranged",
                "Axe,12,0.75,Axe,0,1");

            Ok(new { type = Type, folder = Data, source }, out var data);

            Assert.That(((int)data["created"], (int)data["updated"], (int)data["unchanged"]), Is.EqualTo((3, 0, 0)));
            Assert.That(data["assets"][1].ToString(Newtonsoft.Json.Formatting.None),
                Is.EqualTo("{\"key\":\"Bow\",\"path\":\"" + Data + "/Bow.asset\",\"change\":\"created\"}"));
            var sword = Load("Sword");
            Assert.That((sword.damage, sword.speed, sword.title, sword.rare, sword.kind), Is.EqualTo((10, 1.5f, "Long sword", true, TableKind.Melee)));
            Assert.That((Load("Bow").title, Load("Bow").kind, Load("Axe").rare, Load("Axe").kind), Is.EqualTo(("Bow, short", TableKind.Ranged, false, TableKind.Ranged)));
            var swordFile = File.ReadAllBytes(Full(Data + "/Sword.asset"));
            var axeFile = File.ReadAllBytes(Full(Data + "/Axe.asset"));

            source = Csv(
                "name,damage,speed,title,rare,kind",
                "Sword,10,1.5,Long sword,true,Melee",
                "Bow,5,2.25,\"Bow, short\",false,Ranged",
                "Axe,12,0.75,Axe,0,1");
            var second = Ok(new { type = Type, folder = Data, source }, out data);

            Assert.That(((int)data["created"], (int)data["updated"], (int)data["unchanged"]), Is.EqualTo((0, 1, 2)));
            Assert.That(data["assets"].Select(a => (string)a["change"]), Is.EqualTo(new[] { "unchanged", "updated", "unchanged" }));
            Assert.That(Load("Bow").damage, Is.EqualTo(5));
            Assert.That(Load("Bow").name, Is.EqualTo("Bow"));
            Assert.That(File.ReadAllText(Full(Data + "/Bow.asset")), Does.Contain("damage: 5"));
            Assert.That(File.ReadAllBytes(Full(Data + "/Sword.asset")), Is.EqualTo(swordFile));
            Assert.That(File.ReadAllBytes(Full(Data + "/Axe.asset")), Is.EqualTo(axeFile));
            Assert.That(_bridge.Store.Files.GetChanges(second).Select(c => c.Path), Is.EqualTo(new[] { Data + "/Bow.asset" }), "Only the changed file is in the journal.");
        }

        [Test]
        public void Table_of_20_weapons_creates_20_assets_and_one_edit_changes_exactly_one()
        {
            var lines = new List<string> { "name,damage" };
            lines.AddRange(Enumerable.Range(1, 20).Select(i => $"Weapon{i:00},{i}"));

            var first = Ok(new { type = Type, folder = Data, source = Csv(lines.ToArray()) }, out var data);

            Assert.That((int)data["created"], Is.EqualTo(20));
            Assert.That(_bridge.Store.Files.GetChanges(first).Count(c => c.Path.EndsWith(".asset", StringComparison.Ordinal)), Is.EqualTo(20));

            lines[12] = "Weapon12,99";
            var second = Ok(new { type = Type, folder = Data, source = Csv(lines.ToArray()) }, out data);

            Assert.That(((int)data["created"], (int)data["updated"], (int)data["unchanged"]), Is.EqualTo((0, 1, 19)));
            Assert.That(_bridge.Store.Files.GetChanges(second).Select(c => c.Path), Is.EqualTo(new[] { Data + "/Weapon12.asset" }));
            Assert.That(Load("Weapon12").damage, Is.EqualTo(99));
        }

        [Test]
        public void Empty_cell_leaves_the_property_and_an_unknown_column_is_only_named()
        {
            Make("Sword", p =>
            {
                p.damage = 10;
                p.title = "Old";
            });

            Ok(new { type = Type, folder = Data, source = Csv("name,damage,title,notes", "Sword,,New,for people") }, out var data);

            Assert.That((Load("Sword").damage, Load("Sword").title), Is.EqualTo((10, "New")));
            Assert.That(data["unknownColumns"].Select(c => (string)c), Is.EqualTo(new[] { "notes" }));
            Assert.That((int)data["updated"], Is.EqualTo(1));
        }

        [Test]
        public void Arrays_are_written_from_JSON_cells_and_from_values_with_bars()
        {
            Ok(new
            {
                type = Type, folder = Data,
                source = Csv("name,levels,tags,stats.health,stats.weight", "A,\"[1,2]\",x|y,5,0.5", "B,3|4|5,\"[\"\"p\"\"]\",,")
            }, out _);

            var a = Load("A");
            var b = Load("B");
            Assert.That(a.levels, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(a.tags, Is.EqualTo(new[] { "x", "y" }));
            Assert.That((a.stats.health, a.stats.weight), Is.EqualTo((5, 0.5f)));
            Assert.That(b.levels, Is.EqualTo(new[] { 3, 4, 5 }));
            Assert.That(b.tags, Is.EqualTo(new[] { "p" }));
            Assert.That(b.stats.health, Is.EqualTo(0));
        }

        [Test]
        public void Reference_is_an_asset_path_and_neither_an_object_of_a_scene_nor_a_guid()
        {
            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), material);
            new GameObject("Lamp");
            var source = Csv("name,icon", "Sword,/Lamp");
            var before = Files();

            Fails(new { type = Type, folder = Data, source }, ToolErrorCodes.InvalidArguments, "row 2, column icon: '/Lamp' is an object of a scene");
            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", icon = Guid(material) } } }, ToolErrorCodes.InvalidArguments,
                "row 1, column icon: '" + Guid(material) + "' is a guid");
            Assert.That(Files(), Is.EqualTo(before));

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", icon = material } } }, out _);
            Assert.That(Load("Sword").icon, Is.EqualTo(AssetDatabase.LoadAssetAtPath<Material>(material)));

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", icon = (string)null } } }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1), "A JSON null leaves the reference as it is.");
            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", icon = "null" } } }, out data);
            Assert.That(Load("Sword").icon, Is.Null, "The text null clears it.");
        }

        [Test]
        public void Object_of_a_scene_inside_a_JSON_cell_or_an_array_is_refused_too()
        {
            var material = Material("Wood");
            new GameObject("Lamp");

            Fails(new { type = nameof(LinkProbe), folder = Data, key = "file", rows = new[] { new { file = "A", holder = new { icon = "/Lamp", count = 1 } } } },
                ToolErrorCodes.InvalidArguments, "row 1, column holder: 'Lamp' in it is an object of a scene");
            Fails(new { type = nameof(LinkProbe), folder = Data, key = "file", source = Csv("file,links", $"A,{material}|/Lamp") },
                ToolErrorCodes.InvalidArguments, "row 2, column links: '/Lamp' is an object of a scene");
            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);

            Ok(new { type = nameof(LinkProbe), folder = Data, key = "file", source = Csv("file,links", $"A,{material}|null") }, out _);
            Assert.That(AssetDatabase.LoadAssetAtPath<LinkProbe>(Data + "/A.asset").links,
                Is.EqualTo(new Object[] { AssetDatabase.LoadAssetAtPath<Material>(material), null }));
        }

        [Test]
        public void Reference_of_an_asset_to_itself_stays_when_another_column_changes()
        {
            Make("Sword", p => p.damage = 1);
            var sword = Load("Sword");
            sword.icon = sword;
            EditorUtility.SetDirty(sword);
            AssetDatabase.SaveAssetIfDirty(sword);

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 2 } } }, out var data);

            Assert.That((int)data["updated"], Is.EqualTo(1));
            Assert.That(Load("Sword").damage, Is.EqualTo(2));
            Assert.That(Load("Sword").icon, Is.SameAs(Load("Sword")));
        }

        [Test]
        public void Locked_asset_that_the_table_does_not_change_does_not_stop_the_import()
        {
            Make("Sword", p => p.damage = 10);
            Make("Bow", p => p.damage = 3);
            var sword = Full(Data + "/Sword.asset");
            File.SetAttributes(sword, File.GetAttributes(sword) | FileAttributes.ReadOnly);
            try
            {
                Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 10 }, new { name = "Bow", damage = 4 } } }, out var data);
                Assert.That(((int)data["updated"], (int)data["unchanged"]), Is.EqualTo((1, 1)));

                var before = Files();
                Fails(new { type = Type, folder = Data, rows = new[] { new { name = "Bow", damage = 5 }, new { name = "Sword", damage = 11 } } },
                    ToolErrorCodes.ToolFailed, "read-only");
                Assert.That(Files(), Is.EqualTo(before));
            }
            finally
            {
                File.SetAttributes(sword, File.GetAttributes(sword) & ~FileAttributes.ReadOnly);
            }
        }

        [Test]
        public void Unsaved_change_of_the_user_is_saved_before_the_update_and_outlives_its_undo()
        {
            Make("Sword", p =>
            {
                p.damage = 10;
                p.title = "Old";
            });
            var sword = Load("Sword");
            sword.title = "Mine";
            EditorUtility.SetDirty(sword);

            var id = Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 20 } } }, out _);

            Assert.That(File.ReadAllText(Full(Data + "/Sword.asset")), Does.Contain("title: Mine").And.Contain("damage: 20"));
            Revert(id);
            Assert.That((Load("Sword").damage, Load("Sword").title), Is.EqualTo((10, "Mine")));
        }

        // ----- mistakes in the table -----

        [Test]
        public void Wrong_numbers_name_their_rows_and_columns_and_nothing_is_created()
        {
            var lines = new List<string> { "name,damage,speed" };
            lines.AddRange(Enumerable.Range(1, 10).Select(i => $"W{i},{i},1"));
            lines.Add("W11,x,1");
            lines.Add("W12,3,\"1,5\"");
            var source = Csv(lines.ToArray());
            var before = Files();

            var error = Fails(new { type = Type, folder = Data, source }, ToolErrorCodes.InvalidArguments, "row 12, column damage: 'x' is not a number");

            Assert.That(error.Message, Does.Contain("2 problems").And.Contain("row 13, column speed: '1,5' is not a number"));
            Assert.That(error.Hint, Does.Contain("dot"));
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);

            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "A", damage = (object)1.5 }, new { name = "B", damage = (object)"7" } } },
                ToolErrorCodes.InvalidArguments, "row 1, column damage");
            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void Keys_are_file_names_that_differ_also_in_case()
        {

            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "Sword" }, new { name = "sword" } } },
                ToolErrorCodes.InvalidArguments, "row 2, column name: 'sword' is the key of row 1 too");
            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "a/b" } } }, ToolErrorCodes.InvalidArguments, "'a/b' cannot be a file name");
            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "a:b" } } }, ToolErrorCodes.InvalidArguments, "'a:b' cannot be a file name");
            Fails(new { type = Type, folder = Data, rows = new[] { new { name = " " } } }, ToolErrorCodes.InvalidArguments, "row 1, column name: the key is empty");
            Fails(new { type = Type, folder = Data, rows = new[] { new { damage = 1 } } }, ToolErrorCodes.InvalidArguments, "no column 'name'");
            Fails(new { type = Type, folder = Data, source = Csv("name,damage", "A,1", ",2") }, ToolErrorCodes.InvalidArguments, "row 3, column name: the key is empty");
            Fails(new { type = Type, folder = Data, source = Csv("name,m_Name", "A,B") }, ToolErrorCodes.InvalidArguments, "'m_Name' cannot be written");

            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);
            Assert.That(Directory.Exists(Full(Data)), Is.False);
        }

        [Test]
        public void More_than_1000_rows_are_refused()
        {
            var rows = Enumerable.Range(0, DataTableTools.MaxRows + 1).Select(i => new { name = "W" + i }).ToArray();

            Fails(new { type = Type, folder = Data, rows }, ToolErrorCodes.InvalidArguments, "1001 rows, more than 1000");

            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);
        }

        [Test]
        public void Asset_of_another_class_where_a_key_points_is_refused()
        {
            AssetDatabase.CreateFolder(Folder, "Weapons");
            AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<ReferenceProbe>(), Data + "/Sword.asset");
            var before = Files();

            Fails(new { type = Type, folder = Data, rows = new[] { new { name = "Bow" }, new { name = "sword" } } },
                ToolErrorCodes.AssetExists, "row 2: '" + Data + "/Sword.asset' is a ReferenceProbe, not a TableProbe");

            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void Assets_that_the_table_does_not_name_are_listed_and_kept()
        {
            Make("Old", p => p.damage = 1);
            AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<ReferenceProbe>(), Data + "/Other.asset");

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 3 } } }, out var data);

            Assert.That(data["notInTable"].Select(p => (string)p), Is.EqualTo(new[] { Data + "/Old.asset" }));
            Assert.That((int)data["notInTableTotal"], Is.EqualTo(1));
            Assert.That(Load("Old").damage, Is.EqualTo(1));
        }

        [Test]
        public void Validate_only_tells_what_an_import_would_do_and_writes_nothing()
        {
            Make("Sword", p => p.damage = 10);
            var before = Files();

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 11 }, new { name = "Bow", damage = 3 } }, validateOnly = true }, out var data);

            Assert.That(((int)data["created"], (int)data["updated"], (int)data["unchanged"], (bool)data["validateOnly"]), Is.EqualTo((1, 1, 0, true)));
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(Load("Sword").damage, Is.EqualTo(10));
            Assert.That(EditorUtility.IsDirty(Load("Sword")), Is.False);
        }

        // ----- undo and failures -----

        [Test]
        public void Undo_removes_the_created_assets_and_the_folder_and_brings_back_the_changed_ones()
        {
            Make("Sword", p => p.damage = 10);
            var id = Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 20 }, new { name = "Bow", damage = 3 } } }, out _);
            var made = Ok(new { type = Type, folder = Data + "/Bows", rows = new[] { new { name = "Long", damage = 6 } } }, out _);
            Assert.That(Load("Sword").damage, Is.EqualTo(20));

            Revert(made);
            Revert(id);

            Assert.That(File.Exists(Full(Data + "/Bow.asset")), Is.False);
            Assert.That(Directory.Exists(Full(Data + "/Bows")), Is.False);
            Assert.That(File.ReadAllText(Full(Data + "/Sword.asset")), Does.Contain("damage: 10"));
            Assert.That(Load("Sword").damage, Is.EqualTo(10));
        }

        [Test]
        public void Asset_that_Unity_does_not_save_fails_the_call_and_names_what_was_written()
        {
            Make("Axe", p => p.damage = 1);
            Make("Sword", p => p.damage = 10);
            RefusedSave.Path = Data + "/Sword.asset";
            var rows = new[] { new { name = "Axe", damage = 2 }, new { name = "Sword", damage = 20 }, new { name = "Bow", damage = 3 } };

            var error = Fails(new { type = Type, folder = Data, rows }, ToolErrorCodes.ToolFailed, "could not save '" + Data + "/Sword.asset'");

            Assert.That(error.Message, Does.Contain("1 in all: " + Data + "/Axe.asset."));
            AssetDatabase.Refresh();
            Assert.That(File.ReadAllText(Full(Data + "/Axe.asset")), Does.Contain("damage: 1"), "The failed command is rolled back.");
            Assert.That(File.Exists(Full(Data + "/Bow.asset")), Is.False);
            Assert.That(Load("Sword").damage, Is.EqualTo(10), "The values of the failed save do not stay in the memory.");
            Assert.That(EditorUtility.IsDirty(Load("Sword")), Is.False);
        }

        // ----- sources -----

        [Test]
        public void JSON_file_is_read_and_wrong_sources_are_refused()
        {
            var json = Folder + "/table.json";
            File.WriteAllText(Full(json), "[{\"name\": \"Sword\", \"damage\": 7, \"tags\": [\"a\"], \"kind\": \"Ranged\"}]");

            Ok(new { type = Type, folder = Data, source = json }, out _);
            Assert.That((Load("Sword").damage, Load("Sword").kind), Is.EqualTo((7, TableKind.Ranged)));
            Assert.That(Load("Sword").tags, Is.EqualTo(new[] { "a" }));

            File.WriteAllText(Full(Folder + "/table.txt"), "name,damage\nBow,3\n");
            Fails(new { type = Type, folder = Data, source = Folder + "/table.txt" }, ToolErrorCodes.InvalidArguments, "neither a .csv nor a .json");
            Ok(new { type = Type, folder = Data, source = Folder + "/table.txt", format = "csv" }, out _);
            Assert.That(Load("Bow").damage, Is.EqualTo(3));

            File.WriteAllText(Full(Folder + "/object.json"), "{\"name\": \"Axe\"}");
            Fails(new { type = Type, folder = Data, source = Folder + "/object.json" }, ToolErrorCodes.InvalidArguments, "array of objects");
            Fails(new { type = Type, folder = Data, source = Folder + "/none.csv" }, ToolErrorCodes.ObjectNotFound, "none.csv");
            Fails(new { type = Type, folder = Data }, ToolErrorCodes.InvalidArguments, "Neither 'source' nor 'rows'");
            Fails(new { type = Type, folder = Data, source = json, rows = new[] { new { name = "A" } } }, ToolErrorCodes.InvalidArguments, "Both");
            Fails(new { type = "ScriptableObject", folder = Data, source = json }, ToolErrorCodes.InvalidArguments, "no data asset");
            Fails(new { type = Type, folder = "Packages/com.example", source = json }, ToolErrorCodes.InvalidArguments, "not in Assets");
        }

        // ----- export -----

        [Test]
        public void Export_and_check_have_their_access_levels()
        {
            var tools = Candidates(typeof(DataTableTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That((tools["export_data_table"].Access, tools["export_data_table"].UsesUndo), Is.EqualTo((AccessLevel.AssetWrite, false)));
            Assert.That(tools["check_data_references"].Access, Is.EqualTo(AccessLevel.ReadOnly));
        }

        [TestCase("csv")]
        [TestCase("json")]
        public void Exported_table_imports_back_without_a_change_and_makes_equal_assets_elsewhere(string format)
        {
            var material = Material("Wood");
            Make("Sword", p =>
            {
                p.damage = -10;
                p.speed = 1.2345678f;
                p.title = " Long, \"old\"\nsword; ";
                p.rare = true;
                p.kind = TableKind.Ranged;
                p.levels = new[] { 1, 2 };
                p.tags = new List<string> { "a|b", "2020-01-01T10:00:00", "", "[x" };
                p.icon = AssetDatabase.LoadAssetAtPath<Material>(material);
                p.stats = new TableStats { health = 5, weight = 0.1f };
            });
            Make("Bare", _ => { });
            var file = format == "csv" ? Folder + "/out.csv" : Folder + "/out.json";

            var written = Done("export_data_table", new { type = Type, folder = Data, path = file });

            Assert.That(((int)written["total"], (string)written["key"], (string)written["format"], (string)written["path"]),
                Is.EqualTo((2, "name", format, file)));
            Assert.That(written["columns"].Select(c => (string)c),
                Is.EqualTo(new[] { "name", "damage", "speed", "title", "rare", "kind", "levels", "tags", "icon", "stats.health", "stats.weight" }));
            Assert.That(written["skipped"], Is.Null);
            var bytes = File.ReadAllBytes(Full(file));
            Assert.That(bytes.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), Is.EqualTo(format == "csv"), "Only CSV has a byte order mark.");

            Ok(new { type = Type, folder = Data, source = file }, out var data);
            Assert.That(((int)data["created"], (int)data["updated"], (int)data["unchanged"]), Is.EqualTo((0, 0, 2)));
            Assert.That(data["unknownColumns"], Is.Null);

            Ok(new { type = Type, folder = Data + "/Copy", source = file }, out data);
            Assert.That((int)data["created"], Is.EqualTo(2));
            var copy = AssetDatabase.LoadAssetAtPath<TableProbe>(Data + "/Copy/Sword.asset");
            Assert.That((copy.damage, copy.speed, copy.title, copy.rare, copy.kind), Is.EqualTo((-10, 1.2345678f, " Long, \"old\"\nsword; ", true, TableKind.Ranged)));
            Assert.That(copy.levels, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(copy.tags, Is.EqualTo(new[] { "a|b", "2020-01-01T10:00:00", "", "[x" }));
            Assert.That(copy.icon, Is.EqualTo(AssetDatabase.LoadAssetAtPath<Material>(material)));
            Assert.That((copy.stats.health, copy.stats.weight), Is.EqualTo((5, 0.1f)));
            var first = Done("export_data_table", new { type = Type, folder = Data });
            var second = Done("export_data_table", new { type = Type, folder = Data + "/Copy" });
            Assert.That((string)second["csv"], Is.EqualTo((string)first["csv"]));
        }

        [Test]
        public void Table_in_the_answer_as_rows_can_be_given_back_as_rows()
        {
            Make("Sword", p =>
            {
                p.damage = 3;
                p.tags = new List<string> { "2020-01-01T10:00:00" };
            });

            var answer = Done("export_data_table", new { type = Type, folder = Data, format = "json" });

            Assert.That(answer["csv"], Is.Null);
            Assert.That(answer["columns"], Is.Null);
            Assert.That((string)answer["rows"][0]["name"], Is.EqualTo("Sword"));
            Assert.That(answer["rows"][0]["icon"], Is.Null, "An empty reference is left out.");
            Ok(new { type = Type, folder = Data, rows = answer["rows"] }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));
        }

        [Test]
        public void Long_array_is_exported_in_full_and_a_change_far_in_it_is_seen()
        {
            Make("Sword", p => p.levels = Enumerable.Range(0, 60).ToArray());

            var csv = (string)Done("export_data_table", new { type = Type, folder = Data, columns = new[] { "levels" } })["csv"];

            Assert.That(csv, Does.Contain("58,59]"));
            Ok(new { type = Type, folder = Data, source = Csv(csv.TrimEnd().Split(new[] { "\r\n" }, StringSplitOptions.None)) }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));

            var levels = Enumerable.Range(0, 60).ToArray();
            levels[55] = 500;
            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", levels } } }, out data);

            Assert.That((int)data["updated"], Is.EqualTo(1));
            Assert.That(Load("Sword").levels[55], Is.EqualTo(500));
        }

        [Test]
        public void Parts_of_asset_files_are_written_so_that_the_import_finds_the_same_object()
        {
            var material = Material("Wood");
            var part = new Material(Shader.Find("Sprites/Default")) { name = "Part" };
            AssetDatabase.AddObjectToAsset(part, material);
            AssetDatabase.SaveAssetIfDirty(part);
            var single = TileTestSprites.Make(Folder, "Single");
            var sheet = TileTestSprites.MakeSheet(Folder, "Sheet", "left", "right");
            var right = AssetDatabase.LoadAllAssetsAtPath(sheet).OfType<Sprite>().Single(s => s.name == "right");
            Make("Sword", p => p.icon = part);
            MakeLink("One", p => p.sprite = AssetDatabase.LoadAssetAtPath<Sprite>(single));
            MakeLink("Two", p => p.sprite = right);

            var icon = (string)Done("export_data_table", new { type = Type, folder = Data, format = "json" })["rows"][0]["icon"];
            var sprites = Done("export_data_table", new { type = nameof(LinkProbe), folder = Data, format = "json", columns = new[] { "sprite" } })["rows"];

            Assert.That(icon, Does.StartWith("GlobalObjectId_V1-"));
            Assert.That((string)sprites[0]["sprite"], Is.EqualTo(single), "The one sprite of a texture has the path of the file.");
            Assert.That((string)sprites[1]["sprite"], Does.StartWith("GlobalObjectId_V1-"));
            Ok(new { type = Type, folder = Data + "/Copy", rows = new[] { new { name = "Sword", icon } } }, out _);
            Assert.That(AssetDatabase.LoadAssetAtPath<TableProbe>(Data + "/Copy/Sword.asset").icon, Is.EqualTo(part));
            Ok(new { type = nameof(LinkProbe), folder = Data, key = "file", rows = sprites.Select(r => new { file = (string)r["file"], sprite = (string)r["sprite"] }).ToArray() },
                out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(2));
        }

        [Test]
        public void Broken_reference_leaves_its_cell_empty_and_the_reimport_keeps_it()
        {
            var material = Material("Wood");
            Make("Sword", p => p.icon = AssetDatabase.LoadAssetAtPath<Material>(material));
            var guid = Guid(material);
            AssetDatabase.DeleteAsset(material);

            var answer = Done("export_data_table", new { type = Type, folder = Data, path = Folder + "/out.csv" });

            Assert.That((int)answer["skippedTotal"], Is.EqualTo(1));
            Assert.That((string)answer["skipped"][0], Does.Contain("Sword.asset, column icon: the reference is broken"));
            Ok(new { type = Type, folder = Data, source = Folder + "/out.csv" }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));
            Assert.That(File.ReadAllText(Full(Data + "/Sword.asset")), Does.Contain(guid));
        }

        [Test]
        public void Class_with_a_property_called_name_gets_another_key_column()
        {
            MakeLink("Sword", p =>
            {
                p.name = "Shown";
                p.holder = new LinkHolder { count = 2 };
                p.box = new LinkBox();
            });

            var answer = Done("export_data_table", new { type = nameof(LinkProbe), folder = Data, path = Folder + "/out.csv" });

            Assert.That((string)answer["key"], Is.EqualTo("file"));
            Assert.That((string)answer["note"], Does.Contain("'key'"));
            Assert.That(answer["columns"].Select(c => (string)c),
                Is.EqualTo(new[] { "file", "name", "sprite", "links", "holder.icon", "holder.count", "rank", "ranks", "marks", "box" }));
            Assert.That(answer["skipped"], Is.Null, "A number 0 that the enum does not name stays an empty cell without a word.");
            Ok(new { type = nameof(LinkProbe), folder = Data, key = "file", source = Folder + "/out.csv" }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));
            Ok(new { type = nameof(LinkProbe), folder = Data + "/Copy", key = "file", source = Folder + "/out.csv" }, out data);
            var copy = AssetDatabase.LoadAssetAtPath<LinkProbe>(Data + "/Copy/Sword.asset");
            Assert.That((copy.name, copy.holder.count, copy.box != null), Is.EqualTo(("Shown", 2, true)));
        }

        [Test]
        public void Number_that_an_enum_does_not_name_inside_a_JSON_cell_leaves_the_cell_empty_unless_the_enum_has_flags()
        {
            MakeLink("Sword", p =>
            {
                p.ranks = new[] { LinkRank.High, (LinkRank)0 };
                p.marks = new[] { LinkMarks.Blue, (LinkMarks)0, (LinkMarks)(-1) };
            });

            var answer = Done("export_data_table", new { type = nameof(LinkProbe), folder = Data, path = Folder + "/out.csv", columns = new[] { "ranks", "marks" } });

            Assert.That((int)answer["skippedTotal"], Is.EqualTo(1));
            Assert.That((string)answer["skipped"][0], Does.Contain("Sword.asset, column ranks: it has no name in the enum"));
            Ok(new { type = nameof(LinkProbe), folder = Data, key = "file", source = Folder + "/out.csv" }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));
            Ok(new { type = nameof(LinkProbe), folder = Data + "/Copy", key = "file", source = Folder + "/out.csv" }, out _);
            Assert.That(AssetDatabase.LoadAssetAtPath<LinkProbe>(Data + "/Copy/Sword.asset").marks, Is.EqualTo(new[] { LinkMarks.Blue, (LinkMarks)0, (LinkMarks)(-1) }));
        }

        [Test]
        public void Columns_choose_what_is_exported()
        {
            Make("Sword", p => p.damage = 4);

            var csv = (string)Done("export_data_table", new { type = Type, folder = Data, columns = new[] { "stats", "damage", "name" } })["csv"];

            Assert.That(csv, Is.EqualTo("name,stats.health,stats.weight,damage\r\nSword,0,0,4\r\n"));
            var error = Refused("export_data_table", new { type = Type, folder = Data, columns = new[] { "nope" } }, ToolErrorCodes.InvalidArguments, "'nope'");
            Assert.That(error.Hint, Does.Contain("damage"));
        }

        [Test]
        public void Table_too_long_for_an_answer_needs_a_path()
        {
            Make("Sword", p => p.title = new string('x', 40000));

            var error = Refused("export_data_table", new { type = Type, folder = Data }, ToolErrorCodes.InvalidArguments, "more than the 36000");
            Refused("export_data_table", new { type = Type, folder = Data, format = "json" }, ToolErrorCodes.InvalidArguments, "more than the 36000");

            Assert.That(error.Hint, Does.Contain("'path'"));
            Done("export_data_table", new { type = Type, folder = Data, path = Folder + "/out.csv" });
            Assert.That(File.ReadAllText(Full(Folder + "/out.csv")), Does.Contain(new string('x', 40000)));
        }

        [Test]
        public void Written_and_replaced_table_files_are_undone()
        {
            Make("Sword", p => p.damage = 1);
            var file = Folder + "/Tables/out.csv";
            var first = Done("export_data_table", new { type = Type, folder = Data, path = file, columns = new[] { "damage" } }, out var firstId);
            Assert.That(first["overwritten"], Is.Null);
            var content = File.ReadAllText(Full(file));

            var second = Done("export_data_table", new { type = Type, folder = Data, path = file, columns = new[] { "speed" } }, out var secondId);

            Assert.That((bool)second["overwritten"], Is.True);
            Assert.That(File.ReadAllText(Full(file)), Does.Contain("speed"));
            Revert(secondId);
            Assert.That(File.ReadAllText(Full(file)), Is.EqualTo(content));
            Revert(firstId);
            Assert.That(Directory.Exists(Full(Folder + "/Tables")), Is.False);
        }

        [Test]
        public void Export_refuses_wrong_arguments_and_writes_nothing()
        {
            AssetDatabase.CreateFolder(Folder, "Weapons");
            Refused("export_data_table", new { type = Type, folder = Data, path = Folder + "/out.csv" }, ToolErrorCodes.ObjectNotFound, "There is no TableProbe asset");
            Make("Sword", _ => { });
            var before = Files();

            Refused("export_data_table", new { type = Type, folder = Folder + "/Nowhere" }, ToolErrorCodes.ObjectNotFound, "no folder");
            Refused("export_data_table", new { type = Type, folder = Data, path = "Packages/out.csv" }, ToolErrorCodes.InvalidArguments, "not a .csv or .json file in Assets");
            Refused("export_data_table", new { type = Type, folder = Data, path = Folder + "/out.txt" }, ToolErrorCodes.InvalidArguments, "not a .csv or .json file");
            Refused("export_data_table", new { type = Type, folder = Data, path = Folder + "/out.csv", format = "json" }, ToolErrorCodes.InvalidArguments, "ends with .csv");
            Refused("export_data_table", new { type = Type, folder = Data, format = "xml" }, ToolErrorCodes.InvalidArguments, "csv or json");

            Assert.That(Files(), Is.EqualTo(before));
        }

        // ----- references -----

        [Test]
        public void Empty_and_broken_references_are_found_at_every_depth_and_listed_in_parts()
        {
            var material = Material("Wood");
            var gone = Material("Gone");
            var wood = AssetDatabase.LoadAssetAtPath<Material>(material);
            var lost = AssetDatabase.LoadAssetAtPath<Material>(gone);
            Make("Bow", p => p.icon = null);
            Make("Sword", p => p.icon = wood);
            AssetDatabase.CreateFolder(Data, "Deep");
            var link = ScriptableObject.CreateInstance<LinkProbe>();
            link.links = new List<Object> { wood, null, lost };
            link.holder = new LinkHolder { icon = lost };
            link.box = new LinkBox();
            AssetDatabase.CreateAsset(link, Data + "/Deep/Link.asset");
            AssetDatabase.SaveAssetIfDirty(link);
            AssetDatabase.DeleteAsset(gone);

            var all = Done("check_data_references", new { folder = Data });

            Assert.That(((int)all["assets"], (int)all["total"]), Is.EqualTo((3, 6)));
            Assert.That(all["nextCursor"], Is.Null);
            var rows = all["references"].Select(r => $"{(string)r["asset"]}|{(string)r["property"]}|{(string)r["problem"]}").ToArray();
            Assert.That(rows, Is.EqualTo(new[]
            {
                Data + "/Bow.asset|icon|null",
                Data + "/Deep/Link.asset|sprite|null",
                Data + "/Deep/Link.asset|links[1]|null",
                Data + "/Deep/Link.asset|links[2]|missing",
                Data + "/Deep/Link.asset|holder.icon|missing",
                Data + "/Deep/Link.asset|box.thing|null"
            }));

            var part = Done("check_data_references", new { folder = Data, limit = 4 });
            Assert.That((part["references"].Count(), (string)part["nextCursor"], (int)part["total"]), Is.EqualTo((4, "4", 6)));
            var rest = Done("check_data_references", new { folder = Data, limit = 4, cursor = "4" });
            Assert.That(rest["references"].Select(r => (string)r["property"]), Is.EqualTo(new[] { "holder.icon", "box.thing" }));
            Assert.That(rest["nextCursor"], Is.Null);

            var filtered = Done("check_data_references", new { folder = Data, type = Type });
            Assert.That(((int)filtered["assets"], (int)filtered["total"]), Is.EqualTo((2, 1)));
            Refused("check_data_references", new { folder = Folder + "/Nowhere" }, ToolErrorCodes.ObjectNotFound, "no folder");
            Refused("check_data_references", new { folder = Data, limit = 0 }, ToolErrorCodes.InvalidArguments, "limit");
        }

        // ----- failures while creating -----

        [Test]
        public void Asset_that_cannot_be_created_rolls_back_the_others_and_the_next_import_works()
        {
            Make("Sword", p => p.damage = 10);
            var long300 = new string('x', 300);
            var before = Files();
            LogAssert.ignoreFailingMessages = true;
            try
            {
                var result = Call(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", damage = 20 }, new { name = "Bow", damage = 3 }, new { name = long300, damage = 1 } } });

                Assert.That(result.Ok, Is.False);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            AssetDatabase.Refresh();
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(Load("Sword").damage, Is.EqualTo(10));

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Bow", damage = 3 } } }, out var data);
            Assert.That((int)data["created"], Is.EqualTo(1));
            Assert.That(Load("Bow").damage, Is.EqualTo(3), "The asset editing is not left stopped.");
        }

        // ----- more mistakes in the table -----

        [TestCase("csv", "name,damage\n", "has no rows", TestName = "Source_header_only")]
        [TestCase("json", "[]", "has no rows", TestName = "Source_empty_array")]
        [TestCase("json", "[{\"name\":\"A\"}", "not valid JSON", TestName = "Source_broken_JSON")]
        [TestCase("json", "[{\"name\":\"A\"}] x", "not valid JSON", TestName = "Source_text_after_JSON")]
        [TestCase("json", "[1]", "array of objects", TestName = "Source_array_of_numbers")]
        [TestCase("csv", "name,damage,damage\nA,1,2", "'damage' is in the header", TestName = "Source_column_twice")]
        [TestCase("csv", "name,rare\nA,yes", "row 2, column rare: 'yes' is not true or false", TestName = "Source_bad_boolean")]
        [TestCase("csv", "name,kind\nA,Flying", "row 2, column kind", TestName = "Source_bad_enum")]
        [TestCase("csv", "name,damage\nA,99999999999", "row 2, column damage", TestName = "Source_integer_too_big")]
        [TestCase("csv", "name,levels\nA,\"[1,\"", "row 2, column levels: '[1,' is not valid JSON", TestName = "Source_broken_JSON_cell")]
        public void A_wrong_table_file_creates_nothing(string extension, string text, string message)
        {
            var file = Folder + "/wrong." + extension;
            File.WriteAllText(Full(file), text);

            Fails(new { type = Type, folder = Data, source = file }, ToolErrorCodes.InvalidArguments, message);

            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);
        }

        [Test]
        public void Wrong_arguments_of_the_import_create_nothing()
        {
            var file = Csv("name", "A");
            var rows = new[] { new { name = "A" } };

            Fails(new { type = Type, folder = Data, source = file, format = "xml" }, ToolErrorCodes.InvalidArguments, "csv or json");
            Fails(new { type = Type, folder = Data, source = "Packages/table.csv" }, ToolErrorCodes.InvalidArguments, "not in Assets");
            Fails(new { type = Type, folder = file, rows }, ToolErrorCodes.InvalidArguments, "is a file");
            Fails(new { type = Type, folder = Data, rows, key = " " }, ToolErrorCodes.InvalidArguments, "'key' is empty");
            Fails(new { type = Type, folder = Data, rows = new[] { new { name = true } } }, ToolErrorCodes.InvalidArguments, "the key must be text");
            Fails(new { type = Type, folder = Data, source = Csv("name,m_Script", "A,B") }, ToolErrorCodes.InvalidArguments, "'m_Script' cannot be written");
            Assert.That(AssetDatabase.IsValidFolder(Data), Is.False);
        }

        [Test]
        public void Every_bad_column_of_a_row_is_named()
        {
            Make("Sword", p => p.damage = 1);
            var source = Csv("name,damage,speed,title", "Sword,x,y,New");
            var before = Files();

            var error = Fails(new { type = Type, folder = Data, source },
                ToolErrorCodes.InvalidArguments, "2 problems");

            Assert.That(error.Message, Does.Contain("column damage").And.Contain("column speed"));
            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void Long_lists_of_the_answer_are_cut_and_counted()
        {
            var rows = Enumerable.Range(0, DataTableTools.MaxListed + 1).Select(i => new { name = $"W{i:000}" }).ToArray();
            Ok(new { type = Type, folder = Data, rows }, out var data);
            Assert.That(((int)data["created"], data["assets"].Count()), Is.EqualTo((51, 50)));

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Other" } }, validateOnly = true }, out data);
            Assert.That((data["notInTable"].Count(), (int)data["notInTableTotal"]), Is.EqualTo((50, 51)));

            var bad = Enumerable.Range(0, 25).Select(i => new { name = "B" + i, damage = "x" }).ToArray();
            var error = Fails(new { type = Type, folder = Data, rows = bad }, ToolErrorCodes.InvalidArguments, "25 problems");
            Assert.That(error.Message, Does.Contain("; and 5 more").And.Not.Contain("row 21,"));
        }

        [Test]
        public void Exactly_1000_rows_are_taken_and_validate_only_makes_no_folder()
        {
            var rows = Enumerable.Range(0, DataTableTools.MaxRows).Select(i => new { name = "W" + i }).ToArray();

            Ok(new { type = Type, folder = Data, rows, validateOnly = true }, out var data);

            Assert.That((int)data["created"], Is.EqualTo(1000));
            Assert.That(Directory.Exists(Full(Data)), Is.False);
        }

        [Test]
        public void Key_in_another_case_updates_the_file_that_is_there()
        {
            Make("Sword", p => p.damage = 1);

            Ok(new { type = Type, folder = Data.ToUpperInvariant().Replace("ASSETS", "Assets") + "/", rows = new[] { new { name = "sword", damage = 2 } } }, out var data);

            Assert.That(((int)data["created"], (int)data["updated"], (int)data["notInTableTotal"]), Is.EqualTo((0, 1, 0)));
            Assert.That((string)data["assets"][0]["path"], Is.EqualTo(Data + "/Sword.asset"));
            Assert.That(Load("Sword").name, Is.EqualTo("Sword"));
            Assert.That(Load("Sword").damage, Is.EqualTo(2));
        }

        [Test]
        public void Key_column_that_is_a_property_is_written_too_and_padded_and_blank_headers_are_read()
        {
            Ok(new { type = Type, folder = Data, key = "title", source = Csv(" title , damage ,", "Long,4,note") }, out var data);

            Assert.That(data["unknownColumns"], Is.Null);
            Assert.That((Load("Long").title, Load("Long").damage), Is.EqualTo(("Long", 4)));
        }

        [Test]
        public void Change_at_the_end_of_a_long_text_is_seen()
        {
            var title = new string('x', 6000);
            Make("Sword", p => p.title = title + "a");

            Ok(new { type = Type, folder = Data, rows = new[] { new { name = "Sword", title = title + "b" } } }, out var data);

            Assert.That((int)data["updated"], Is.EqualTo(1));
            Assert.That(Load("Sword").title, Is.EqualTo(title + "b"));
        }

        // ----- more of the export -----

        [Test]
        public void Read_only_table_file_is_not_replaced()
        {
            Make("Sword", p => p.damage = 1);
            var file = Folder + "/out.csv";
            File.WriteAllText(Full(file), "keep");
            AssetDatabase.ImportAsset(file);
            File.SetAttributes(Full(file), File.GetAttributes(Full(file)) | FileAttributes.ReadOnly);
            try
            {
                Refused("export_data_table", new { type = Type, folder = Data, path = file }, ToolErrorCodes.ToolFailed, "read-only");
                Assert.That(File.ReadAllText(Full(file)), Is.EqualTo("keep"));
            }
            finally
            {
                File.SetAttributes(Full(file), File.GetAttributes(Full(file)) & ~FileAttributes.ReadOnly);
            }
        }

        [Test]
        public void Object_in_a_prefab_is_written_so_that_the_import_finds_it_again()
        {
            var root = new GameObject("Enemy");
            new GameObject("Weapon").transform.SetParent(root.transform);
            var prefab = PrefabUtility.SaveAsPrefabAsset(root, Folder + "/Enemy.prefab");
            Object.DestroyImmediate(root);
            var weapon = prefab.transform.Find("Weapon").gameObject;
            Make("Sword", p => p.icon = weapon);

            var icon = (string)Done("export_data_table", new { type = Type, folder = Data, format = "json" })["rows"][0]["icon"];
            Ok(new { type = Type, folder = Data + "/Copy", rows = new[] { new { name = "Sword", icon } } }, out _);

            Assert.That(icon, Does.StartWith(Folder + "/Enemy.prefab#"));
            Assert.That(AssetDatabase.LoadAssetAtPath<TableProbe>(Data + "/Copy/Sword.asset").icon, Is.SameAs(weapon));
        }

        [Test]
        public void Broken_references_inside_arrays_and_classes_are_skipped_and_kept_by_the_import()
        {
            var lost = Material("Gone");
            var guid = Guid(lost);
            var material = AssetDatabase.LoadAssetAtPath<Material>(lost);
            MakeLink("One", p =>
            {
                p.links = new List<Object> { material };
                p.holder = new LinkHolder { icon = material, count = 3 };
            });
            AssetDatabase.SaveAssets();
            AssetDatabase.DeleteAsset(lost);

            var answer = Done("export_data_table", new { type = nameof(LinkProbe), folder = Data, columns = new[] { "links", "holder" } });

            Assert.That((int)answer["skippedTotal"], Is.EqualTo(2));
            Assert.That((string)answer["csv"], Is.EqualTo("file,links,holder.icon,holder.count\r\nOne,,,3\r\n"));
            Ok(new { type = nameof(LinkProbe), folder = Data, key = "file", source = Csv("file,links,holder.icon,holder.count", "One,,,3") }, out var data);
            Assert.That((int)data["unchanged"], Is.EqualTo(1));
            Assert.That(File.ReadAllText(Full(Data + "/One.asset")), Does.Contain(guid));
        }

        [Test]
        public void Numbers_at_the_limits_come_back_as_they_were()
        {
            MakeNode<NodeProbe>("One", p =>
            {
                p.ratio = 0.1 + 0.2;
                p.big = long.MaxValue;
                p.limit = float.PositiveInfinity;
            });
            MakeNode<NodeProbe>("Two", p =>
            {
                p.ratio = double.NegativeInfinity;
                p.big = long.MinValue;
                p.limit = float.MaxValue;
            });
            var file = Folder + "/out.csv";
            Done("export_data_table", new { type = nameof(NodeProbe), folder = Data, path = file, columns = new[] { "ratio", "big", "limit" } });

            Ok(new { type = nameof(NodeProbe), folder = Data + "/Copy", source = file }, out _);

            var one = AssetDatabase.LoadAssetAtPath<NodeProbe>(Data + "/Copy/One.asset");
            var two = AssetDatabase.LoadAssetAtPath<NodeProbe>(Data + "/Copy/Two.asset");
            Assert.That((one.ratio, one.big, one.limit), Is.EqualTo((0.1 + 0.2, long.MaxValue, float.PositiveInfinity)));
            Assert.That((two.ratio, two.big, two.limit), Is.EqualTo((double.NegativeInfinity, long.MinValue, float.MaxValue)));
        }

        [Test]
        public void Assets_of_derived_classes_are_exported_with_a_note()
        {
            MakeNode<NodeProbe>("Base", p => p.big = 1);
            MakeNode<NodeProbeChild>("Child", p => p.extra = 7);

            var answer = Done("export_data_table", new { type = nameof(NodeProbe), folder = Data, columns = new[] { "big", "extra" } });

            Assert.That((string)answer["csv"], Is.EqualTo("name,big,extra\r\nBase,1,\r\nChild,0,7\r\n"));
            Assert.That((string)answer["note"], Does.Contain("2 classes"));
        }

        [Test]
        public void Objects_that_refer_to_each_other_are_checked_once_and_not_exported()
        {
            MakeNode<NodeProbe>("Ring", p =>
            {
                p.first = new ProbeNode { next = new ProbeNode() };
                p.first.next.next = p.first;
                p.holders = new List<LinkHolder> { new LinkHolder() };
                p.heights = new int[100];
            });

            var found = Done("check_data_references", new { folder = Data });
            var exported = Done("export_data_table", new { type = nameof(NodeProbe), folder = Data, columns = new[] { "first" } });

            Assert.That(found["references"].Select(r => (string)r["property"]), Is.EquivalentTo(new[] { "first.thing", "first.next.thing", "holders[0].icon" }));
            Assert.That((int)exported["skippedTotal"], Is.EqualTo(1));
            Assert.That((string)exported["skipped"][0], Does.Contain("nested too deep"));
        }

        [Test]
        public void Only_ScriptableObject_asset_files_are_checked_and_the_broken_one_does_not_stop_the_check()
        {
            Make("Sword", p => p.icon = null);
            var material = Material("Wood");
            AssetDatabase.MoveAsset(material, Data + "/Wood.mat");
            AssetDatabase.CreateAsset(new Mesh(), Data + "/Shape.asset");
            var text = File.ReadAllText(Full(Data + "/Sword.asset"));
            var lost = System.Text.RegularExpressions.Regex.Replace(text, "m_Script: \\{[^}]*\\}",
                "m_Script: {fileID: 11500000, guid: 0123456789abcdef0123456789abcdef, type: 3}");
            Assert.That(lost, Is.Not.EqualTo(text));
            LogAssert.ignoreFailingMessages = true;
            try
            {
                File.WriteAllText(Full(Data + "/Lost.asset"), lost.Replace("m_Name: Sword", "m_Name: Lost"));
                AssetDatabase.Refresh();

                var found = Done("check_data_references", new { folder = Data });

                Assert.That((int)found["assets"], Is.EqualTo(1));
                Assert.That(found["references"].Select(r => (string)r["asset"]), Is.EqualTo(new[] { Data + "/Sword.asset" }));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        // ----- helpers -----

        private static void MakeNode<T>(string name, Action<T> fill) where T : NodeProbe
        {
            if (!AssetDatabase.IsValidFolder(Data))
            {
                AssetDatabase.CreateFolder(Folder, "Weapons");
            }

            var probe = ScriptableObject.CreateInstance<T>();
            fill(probe);
            AssetDatabase.CreateAsset(probe, $"{Data}/{name}.asset");
        }

        private JToken Done(string tool, object args)
        {
            return Done(tool, args, out _);
        }

        private JToken Done(string tool, object args, out string requestId)
        {
            var result = Run(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            requestId = result.RequestId;
            return result.Data;
        }

        private ErrorInfo Refused(string tool, object args, string code, string text)
        {
            var result = Run(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        private static string Material(string name)
        {
            var path = Folder + "/" + name + ".mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), path);
            return path;
        }

        private static void MakeLink(string name, Action<LinkProbe> fill)
        {
            if (!AssetDatabase.IsValidFolder(Data))
            {
                AssetDatabase.CreateFolder(Folder, "Weapons");
            }

            var probe = ScriptableObject.CreateInstance<LinkProbe>();
            fill(probe);
            AssetDatabase.CreateAsset(probe, $"{Data}/{name}.asset");
        }

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return paths.Where(p => p != Path).ToArray();
            }
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(System.Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ResultMessage Call(object args)
        {
            return Run("import_data_table", args);
        }

        private ResultMessage Run(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(object args, out JToken data)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(object args, string code, string text)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static string Csv(params string[] lines)
        {
            File.WriteAllText(Full(Folder + "/table.csv"), string.Join("\r\n", lines) + "\r\n");
            return Folder + "/table.csv";
        }

        private static void Make(string name, Action<TableProbe> fill)
        {
            if (!AssetDatabase.IsValidFolder(Data))
            {
                AssetDatabase.CreateFolder(Folder, "Weapons");
            }

            var probe = ScriptableObject.CreateInstance<TableProbe>();
            fill(probe);
            AssetDatabase.CreateAsset(probe, $"{Data}/{name}.asset");
        }

        private static TableProbe Load(string name)
        {
            return AssetDatabase.LoadAssetAtPath<TableProbe>($"{Data}/{name}.asset");
        }

        private static string Full(string path)
        {
            return Path.Combine(Path.GetDirectoryName(Application.dataPath), path);
        }

        private static string Guid(string path)
        {
            return AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
        }

        // The files of the folder of the tests with their contents.
        private static List<string> Files()
        {
            var root = Full(Folder);
            return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(p => !p.EndsWith(".meta", StringComparison.Ordinal))
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p.Substring(root.Length + 1).Replace('\\', '/') + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }
    }
}
