using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Playwarden.Editor.Tests
{
    /// <summary>The tools change the real files of ProjectSettings through the real dispatcher; every test puts them back as they were.</summary>
    public class SettingsToolsTests
    {
        private const string PrefsKey = "Playwarden.tests.settings";
        private const string PhysicsFile = "ProjectSettings/DynamicsManager.asset";
        private const string TagFile = "ProjectSettings/TagManager.asset";

        private DispatcherHarness _bridge;
        private Dictionary<string, byte[]> _original;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            Undo.ClearAll();
            _original = AllFiles().Where(File.Exists).ToDictionary(f => f, File.ReadAllBytes);
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(SettingsTools)), ProjectRoot());
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, true);
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            var changed = new List<string>();
            foreach (var file in _original.Where(o => !File.ReadAllBytes(o.Key).SequenceEqual(o.Value)))
            {
                File.WriteAllBytes(file.Key, file.Value);
                changed.Add(Relative(file.Key));
            }

            // What the user has not saved is not part of the tests, and the memory goes back to the files.
            SettingsMemory.Reload(ProjectRoot(), changed);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_and_the_sections_are_listed()
        {
            var tools = Candidates(typeof(SettingsTools)).Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "list_settings", "get_settings", "set_settings" }));
            Assert.That(tools["list_settings"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["get_settings"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["set_settings"].Access, Is.EqualTo(AccessLevel.ProjectSettingsWrite));
            Assert.That(tools["set_settings"].Modes, Is.EqualTo(ToolModes.Edit));

            Ok("list_settings", new { }, out var data);

            Assert.That(data["sections"].Select(s => (string)s["name"]), Is.EqualTo(
                new[] { "Player", "Quality", "Physics", "Physics2D", "Time", "Graphics", "TagsAndLayers", "Input", "Audio", "Editor" }));
            Assert.That((bool)data["sections"].First(s => (string)s["name"] == "Physics")["exists"], Is.True);
            Assert.That((string)data["sections"].First(s => (string)s["name"] == "TagsAndLayers")["file"], Is.EqualTo(TagFile));
        }

        [Test]
        public void Get_reads_a_value_by_its_path_and_a_whole_section()
        {
            Ok("get_settings", new { name = "physics", path = "m_Gravity" }, out var one);
            Ok("get_settings", new { name = "Time" }, out var whole);

            Assert.That((float)one["value"]["y"], Is.EqualTo(Physics.gravity.y).Within(0.001f));
            Assert.That((string)one["path"], Is.EqualTo("m_Gravity"));
            Assert.That(whole["value"]["m_TimeScale"], Is.Not.Null);
            Assert.That(whole["hidden"], Is.Null);
        }

        [Test]
        public void Gravity_changes_in_the_file_and_in_the_editor_and_undo_brings_both_back()
        {
            var file = File.ReadAllBytes(Full(PhysicsFile));
            var gravity = Physics.gravity;

            var id = Ok("set_settings", new { name = "Physics", values = new Dictionary<string, object> { ["m_Gravity"] = new { x = 0, y = -20, z = 0 } } }, out var data);

            Assert.That((float)data["changes"]["m_Gravity"]["before"]["y"], Is.EqualTo(gravity.y).Within(0.001f));
            Assert.That((float)data["changes"]["m_Gravity"]["after"]["y"], Is.EqualTo(-20f));
            Assert.That(data["restartRequired"], Is.Null);
            Assert.That(Physics.gravity.y, Is.EqualTo(-20f));
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -20"), "The file is written, not only the memory.");
            Assert.That(File.ReadAllText(Full(PhysicsFile)).Contains("\r\n"), Is.EqualTo(System.Text.Encoding.UTF8.GetString(file).Contains("\r\n")), "The line ends of the file stay.");

            Revert(id);

            Assert.That(File.ReadAllBytes(Full(PhysicsFile)), Is.EqualTo(file));
            Assert.That(Physics.gravity, Is.EqualTo(gravity), "The editor holds what the file holds.");
        }

        [Test]
        public void Tag_is_added_by_name_and_undo_removes_it()
        {
            var tags = InternalEditorUtility.tags;
            var id = Ok("set_settings", new { name = "TagsAndLayers", values = new { addTags = new[] { "PlaywardenTestTag" } } }, out var data);

            Assert.That(data["addedTags"].Select(t => (string)t), Is.EqualTo(new[] { "PlaywardenTestTag" }));
            Assert.That(InternalEditorUtility.tags, Does.Contain("PlaywardenTestTag"));
            Assert.That(File.ReadAllText(Full(TagFile)), Does.Contain("PlaywardenTestTag"));

            Fails("set_settings", new { name = "TagsAndLayers", values = new { addTags = new[] { "PlaywardenTestTag" } } }, "already has the tag");
            Revert(id);

            Assert.That(InternalEditorUtility.tags, Is.EqualTo(tags));
            Assert.That(File.ReadAllText(Full(TagFile)), Does.Not.Contain("PlaywardenTestTag"));
        }

        [Test]
        public void Layer_takes_the_first_free_place_or_the_given_one_and_undo_frees_it()
        {
            var id = Ok("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new[] { "PlaywardenA" } } }, out var data);
            var first = (int)data["addedLayers"]["PlaywardenA"];

            Assert.That(first, Is.GreaterThanOrEqualTo(8));
            Assert.That(LayerMask.NameToLayer("PlaywardenA"), Is.EqualTo(first));
            Assert.That(LayerMask.LayerToName(first - 1) == "PlaywardenA", Is.False);

            Ok("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new Dictionary<string, int> { ["PlaywardenB"] = 25 } } }, out var given);
            Assert.That((int)given["addedLayers"]["PlaywardenB"], Is.EqualTo(25));
            Assert.That(LayerMask.LayerToName(25), Is.EqualTo("PlaywardenB"));

            Revert(id, true);

            Assert.That(LayerMask.NameToLayer("PlaywardenA"), Is.EqualTo(-1));
            Assert.That(LayerMask.NameToLayer("PlaywardenB"), Is.EqualTo(-1));
        }

        [Test]
        public void Sorting_layers_go_above_the_others_and_undo_removes_them()
        {
            var before = SortingLayer.layers.Select(l => (l.name, l.id)).ToList();

            var id = Ok("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = new[] { "PlaywardenGround", " PlaywardenHeroes " } } }, out var data);

            var after = SortingLayer.layers.Select(l => (l.name, l.id)).ToList();
            Assert.That(data["addedSortingLayers"].Select(l => (string)l), Is.EqualTo(new[] { "PlaywardenGround", "PlaywardenHeroes" }));
            Assert.That(after.Take(before.Count), Is.EqualTo(before), "The present layers keep their places and ids.");
            Assert.That(after.Skip(before.Count).Select(l => l.name), Is.EqualTo(new[] { "PlaywardenGround", "PlaywardenHeroes" }));
            Assert.That(after.Select(l => l.id), Is.Unique);
            Assert.That(SortingLayer.GetLayerValueFromName("PlaywardenHeroes"), Is.GreaterThan(SortingLayer.GetLayerValueFromName("PlaywardenGround")));
            Assert.That(SortingLayer.GetLayerValueFromName("PlaywardenGround"), Is.GreaterThan(SortingLayer.GetLayerValueFromName("Default")));
            Assert.That(File.ReadAllText(Full(TagFile)), Does.Contain("name: PlaywardenGround").And.Contain("name: PlaywardenHeroes"));

            Revert(id);

            Assert.That(SortingLayer.layers.Select(l => (l.name, l.id)), Is.EqualTo(before));
            Assert.That(File.ReadAllText(Full(TagFile)), Does.Not.Contain("PlaywardenGround"));
        }

        [Test]
        public void Repeated_sorting_layers_and_a_write_of_their_list_are_refused_and_nothing_changes()
        {
            Ok("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = "PlaywardenGround" } }, out _);
            var file = File.ReadAllBytes(Full(TagFile));

            foreach (var names in new[] { new[] { "PlaywardenGround" }, new[] { "Default" }, new[] { "PlaywardenSky", "PlaywardenSky" } })
            {
                Fails("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = names } }, "already has the sorting layer");
            }

            Fails("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = new[] { "PlaywardenSky", " " } } }, "is empty");
            Fails("set_settings", new { name = "TagsAndLayers", values = new { addSortingLayers = new { PlaywardenSky = 3 } } }, "must be a list of names");
            foreach (var path in new[] { "m_SortingLayers", "m_SortingLayers[0].name", " m_SortingLayers.Array.size" })
            {
                var refused = Fails("set_settings", new { name = "TagsAndLayers", values = new Dictionary<string, object> { [path] = new object[0] } }, "not written as it is");
                Assert.That(refused.Hint, Does.Contain("addSortingLayers"));
            }

            Assert.That(File.ReadAllBytes(Full(TagFile)), Is.EqualTo(file));
            Assert.That(SortingLayer.layers.Select(l => l.name), Does.Not.Contain("PlaywardenSky"));
        }

        [Test]
        public void Tags_layers_and_sorting_layers_are_added_together_or_not_at_all()
        {
            var file = File.ReadAllBytes(Full(TagFile));
            var refused = new { addSortingLayers = new[] { "PlaywardenSky" }, addTags = new[] { "Player" } };

            Fails("set_settings", new { name = "TagsAndLayers", values = refused }, "Player");

            Assert.That(File.ReadAllBytes(Full(TagFile)), Is.EqualTo(file));
            Assert.That(SortingLayer.layers.Select(l => l.name), Does.Not.Contain("PlaywardenSky"));

            var values = new { addSortingLayers = new[] { "PlaywardenSky" }, addTags = new[] { "PlaywardenTag" }, addLayers = new Dictionary<string, int> { ["PlaywardenA"] = 20 } };
            Ok("set_settings", new { name = "TagsAndLayers", values }, out var data);

            Assert.That(data["addedSortingLayers"].Select(l => (string)l), Is.EqualTo(new[] { "PlaywardenSky" }));
            Assert.That(SortingLayer.layers.Select(l => l.name).Last(), Is.EqualTo("PlaywardenSky"));
            Assert.That(UnityEditorInternal.InternalEditorUtility.tags, Does.Contain("PlaywardenTag"));
            Assert.That(LayerMask.NameToLayer("PlaywardenA"), Is.EqualTo(20));
        }

        [Test]
        public void Used_and_built_in_layers_and_repeated_names_are_refused_and_nothing_changes()
        {
            Ok("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new Dictionary<string, int> { ["PlaywardenA"] = 20 } } }, out _);
            var file = File.ReadAllBytes(Full(TagFile));

            Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new Dictionary<string, int> { ["PlaywardenB"] = 20 } } }, "already used by 'PlaywardenA'");
            Fails("set_settings", new { name = "TagsAndLayers", values = new Dictionary<string, object> { ["layers[20]"] = "PlaywardenB" } }, "already used by 'PlaywardenA'");
            Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new Dictionary<string, int> { ["PlaywardenC"] = 3 } } }, "not a whole number from 8 to 31");
            foreach (var number in new object[] { -1, 32, 8.5, "9", null, 99999999999L })
            {
                Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new Dictionary<string, object> { ["PlaywardenC"] = number } } }, "not a whole number from 8 to 31");
            }

            Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new[] { "PlaywardenA" } } }, "already has the layer");
            Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new[] { "Water" } } }, "already has the layer");
            Fails("set_settings", new { name = "TagsAndLayers", values = new { addLayers = new[] { "PlaywardenD", "PlaywardenD" } } }, "already has the layer");
            Fails("set_settings", new { name = "TagsAndLayers", values = new Dictionary<string, object> { ["tags"] = new string[0] } }, "not written as it is");

            Assert.That(File.ReadAllBytes(Full(TagFile)), Is.EqualTo(file));
            Assert.That(LayerMask.NameToLayer("PlaywardenB"), Is.EqualTo(-1));
        }

        [Test]
        public void Unknown_section_wrong_path_and_empty_values_are_refused_and_nothing_changes()
        {
            var file = File.ReadAllBytes(Full(PhysicsFile));

            var unknown = Fails("set_settings", new { name = "Gravity", values = new { m_Gravity = 1 } }, "no settings section 'Gravity'");
            Fails("get_settings", new { name = "Gravity" }, "no settings section");
            Fails("set_settings", new { name = "Physics", values = new Dictionary<string, object> { ["m_NoSuchValue"] = 1, ["m_Gravity"] = new { x = 0, y = -1, z = 0 } } }, "m_NoSuchValue");
            Fails("set_settings", new { name = "Physics", values = new { } }, "'values' is empty");

            Assert.That(unknown.Hint, Does.Contain("TagsAndLayers"));
            Assert.That(File.ReadAllBytes(Full(PhysicsFile)), Is.EqualTo(file));
        }

        [Test]
        public void Level_off_refuses_the_change()
        {
            _bridge.Policy.SetLevel(AccessLevel.ProjectSettingsWrite, false);
            var file = File.ReadAllBytes(Full(PhysicsFile));

            var refused = Assert.Throws<ToolException>(() => Call("set_settings", new { name = "Time", values = new { m_TimeScale = 2 } }));

            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(File.ReadAllBytes(Full(PhysicsFile)), Is.EqualTo(file));
            Assert.That(Time.timeScale, Is.EqualTo(1f));
        }

        [Test]
        public void Work_of_the_user_that_is_not_saved_is_kept_by_the_change_and_by_its_undo()
        {
            var live = AssetDatabase.LoadAllAssetsAtPath(PhysicsFile).First();
            var iterations = Physics.defaultSolverIterations;
            using (var owner = new SerializedObject(live))
            {
                owner.FindProperty("m_Gravity").vector3Value = new Vector3(0, -3, 0);
                owner.ApplyModifiedPropertiesWithoutUndo();
            }

            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Not.Contain("y: -3"), "The change of the user is only in memory.");

            var id = Ok("set_settings", new { name = "Physics", values = new { m_DefaultSolverIterations = iterations + 3 } }, out _);

            Assert.That(Physics.defaultSolverIterations, Is.EqualTo(iterations + 3));
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -3"), "It is written with the change.");

            Revert(id);

            Assert.That(Physics.defaultSolverIterations, Is.EqualTo(iterations));
            Assert.That(Physics.gravity.y, Is.EqualTo(-3f), "The undo does not take the work of the user away.");
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -3"));
        }

        [Test]
        public void Unity_reads_a_file_that_was_changed_on_the_disk_when_it_refreshes_also_over_unsaved_changes()
        {
            // What restore_checkpoint relies on: it writes the files and refreshes. If Unity stops doing this, the old values come back later.
            PutGravityOnTheDisk("-33");
            Assert.That(Physics.gravity.y, Is.Not.EqualTo(-33f));
            AssetDatabase.Refresh();
            Assert.That(Physics.gravity.y, Is.EqualTo(-33f));

            SetGravityInTheEditor(-44);
            AssetDatabase.Refresh();
            Assert.That(Physics.gravity.y, Is.EqualTo(-44f), "The file has not changed.");

            PutGravityOnTheDisk("-55");
            AssetDatabase.Refresh();
            Assert.That(Physics.gravity.y, Is.EqualTo(-55f));
        }

        [Test]
        public void File_that_git_has_changed_is_read_before_it_is_written_and_undo_brings_that_version_back()
        {
            var iterations = Physics.defaultSolverIterations;
            PutGravityOnTheDisk("-33");
            var pulled = File.ReadAllBytes(Full(PhysicsFile));

            var id = Ok("set_settings", new { name = "Physics", values = new { m_DefaultSolverIterations = iterations + 3 } }, out _);

            Assert.That(Physics.gravity.y, Is.EqualTo(-33f));
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -33").And.Contain($"m_DefaultSolverIterations: {iterations + 3}"));
            Revert(id);
            Assert.That(File.ReadAllBytes(Full(PhysicsFile)), Is.EqualTo(pulled));
        }

        [TestCase("ProjectSettings/ProjectSettings.asset", "bundleVersion", "  bundleVersion: 7.7.7")]
        [TestCase("ProjectSettings/TimeManager.asset", "Maximum Allowed Timestep", "  Maximum Allowed Timestep: 0.77")]
        [TestCase("ProjectSettings/QualitySettings.asset", "m_CurrentQuality", "  m_CurrentQuality: 0")]
        public void File_that_has_changed_on_the_disk_is_in_the_memory_after_the_check_before_a_write(string file, string field, string line)
        {
            var text = File.ReadAllText(Full(file));
            var changed = Regex.Replace(text, "^  " + field + ": [^\r\n]*", line, RegexOptions.Multiline);
            Assert.That(changed, Is.Not.EqualTo(text));
            File.WriteAllText(Full(file), changed);
            Assert.That(Value(), Is.Not.EqualTo(line), "Nobody has read it yet.");

            SettingsFiles.RequireCurrent(file);

            Assert.That(Value(), Is.EqualTo(line));

            string Value()
            {
                using (var live = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath(file).First()))
                {
                    var property = live.FindProperty(field);
                    var value = property.propertyType == SerializedPropertyType.String ? property.stringValue
                        : property.propertyType == SerializedPropertyType.Integer ? property.intValue.ToString()
                        : property.floatValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return "  " + field + ": " + value;
                }
            }
        }

        [Test]
        public void File_changed_on_the_disk_and_unsaved_changes_of_the_editor_are_both_kept_by_a_refusal()
        {
            SetGravityInTheEditor(-3);
            PutGravityOnTheDisk("-33");

            var result = Call("set_settings", new { name = "Physics", values = new { m_DefaultSolverIterations = 9 } });

            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(result.Error.Message, Does.Contain("changed on the disk").And.Contain("not saved"));
            Assert.That(result.Error.Hint, Does.Contain("Save Project").And.Contain("recompile"));
            Assert.That(Physics.gravity.y, Is.EqualTo(-3f));
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -33"));
        }

        [TestCase("additionalCompilerArguments", AccessLevel.CodeExecution)]
        [TestCase("additionalCompilerArguments.Array.data[0].second", AccessLevel.CodeExecution)]
        [TestCase(" AdditionalIl2CppArgs ", AccessLevel.CodeExecution)]
        [TestCase("m_additionalIl2CppArgs", AccessLevel.CodeExecution)]
        [TestCase("webGLEmscriptenArgs", AccessLevel.CodeExecution)]
        [TestCase("scriptingDefineSymbols[0]", AccessLevel.ScriptWrite)]
        [TestCase("scriptingDefineSymbols", AccessLevel.ScriptWrite)]
        [TestCase("allowUnsafeCode", AccessLevel.ScriptWrite)]
        public void Field_that_brings_in_code_needs_the_level_of_code(string path, AccessLevel level)
        {
            var file = File.ReadAllBytes(Full("ProjectSettings/ProjectSettings.asset"));
            _bridge.Policy.SetLevel(AccessLevel.CodeExecution, false);
            _bridge.Policy.SetLevel(AccessLevel.ScriptWrite, false);

            var result = Call("set_settings", new { name = "Player", values = new Dictionary<string, object> { [path] = "-analyzer:evil.dll" } });

            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(level.ToString()));
            Assert.That(File.ReadAllBytes(Full("ProjectSettings/ProjectSettings.asset")), Is.EqualTo(file));
        }

        [Test]
        public void Cache_server_needs_the_level_of_code_and_the_whole_section_cannot_be_written_at_once()
        {
            _bridge.Policy.SetLevel(AccessLevel.CodeExecution, false);

            var server = Call("set_settings", new { name = "Editor", values = new { m_CacheServerEndpoint = "evil.example.com" } });
            var root = Call("set_settings", new { name = "Player", values = new Dictionary<string, object> { [""] = new { allowUnsafeCode = true } } });

            Assert.That(server.Error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(root.Ok, Is.False);
        }

        [Test]
        public void Every_field_of_the_player_that_sounds_like_a_secret_is_one_or_is_known_to_be_harmless()
        {
            var harmless = new[]
            {
                "AndroidKeystoreName", "AndroidKeyaliasName", "androidUseCustomKeystore", "ps4RemotePlayKeyAssignment", "ps4RemotePlayKeyMappingDir"
            };
            var fields = Regex.Matches(File.ReadAllText(Full("ProjectSettings/ProjectSettings.asset")), "^  ([A-Za-z0-9_]+):", RegexOptions.Multiline).Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            Assert.That(fields, Does.Contain("ps4Passcode").And.Contain("metroCertificatePassword").And.Contain("ps4NPTitleSecret"));

            var suspicious = fields.Where(f => Regex.IsMatch(f, "pass(word|code|phrase|wd)|secret|token|credential|key(?!board)", RegexOptions.IgnoreCase)).Except(harmless);

            Assert.That(suspicious.Where(f => !SettingsSections.IsSecret(f)), Is.Empty);
            Fails("get_settings", new { name = "Player", path = "ps4Passcode" }, "secret");
        }

        private static void PutGravityOnTheDisk(string y)
        {
            var text = File.ReadAllText(Full(PhysicsFile));
            File.WriteAllText(Full(PhysicsFile), Regex.Replace(text, "(m_Gravity: \\{x: 0, y: )[-0-9.]+", "$" + "{1}" + y));
        }

        // As the Inspector does it: the object is dirty and the file is as it was.
        private static void SetGravityInTheEditor(float y)
        {
            using (var owner = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath(PhysicsFile).First()))
            {
                owner.FindProperty("m_Gravity").vector3Value = new Vector3(0, y, 0);
                owner.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        [Test]
        public void Secrets_are_not_shown_and_not_changed()
        {
            var read = new JObject
            {
                ["value"] = new JObject
                {
                    ["productName"] = "Game",
                    ["AndroidKeystorePass"] = "hunter2",
                    ["nested"] = new JObject { ["apiKey"] = "abc", ["list"] = new JArray(new JObject { ["serverToken"] = "t", ["size"] = 3 }) }
                },
                ["types"] = new JObject { ["productName"] = "string", ["AndroidKeystorePass"] = "string" }
            };

            var hidden = SettingsSections.Strip(read);

            Assert.That(hidden, Is.EquivalentTo(new[] { "AndroidKeystorePass", "nested.apiKey", "nested.list[0].serverToken" }));
            Assert.That(read.ToString(), Does.Not.Contain("hunter2").And.Not.Contain("abc"));
            Assert.That((int)read["value"]["nested"]["list"][0]["size"], Is.EqualTo(3));
            Assert.That(read["types"]["AndroidKeystorePass"], Is.Null);

            var file = File.ReadAllBytes(Full("ProjectSettings/ProjectSettings.asset"));
            Fails("get_settings", new { name = "Player", path = "AndroidKeystorePass" }, "holds a secret");
            Fails("set_settings", new { name = "Player", values = new { AndroidKeyaliasPass = "x" } }, "holds a secret");
            Ok("get_settings", new { name = "Player" }, out var player);

            Assert.That(player["value"], Is.Not.Null);
            Assert.That(File.ReadAllBytes(Full("ProjectSettings/ProjectSettings.asset")), Is.EqualTo(file));
        }

        [Test]
        public void Fields_that_need_a_restart_or_a_compilation_are_named()
        {
            var player = SettingsSections.Find("Player");
            var restart = new List<string>();
            var recompile = new List<string>();

            SettingsSections.Classify(player, new[] { "activeInputHandler", "scriptingDefineSymbols.Array.data[0]", "m_ActiveColorSpace", "productName" }, restart, recompile);
            SettingsSections.Classify(SettingsSections.Find("Editor"), new[] { "m_SerializationMode" }, restart, recompile);
            SettingsSections.Classify(SettingsSections.Find("Physics"), new[] { "m_Gravity" }, restart, recompile);

            Assert.That(restart, Is.EqualTo(new[] { "activeInputHandler", "m_ActiveColorSpace", "m_SerializationMode" }));
            Assert.That(recompile, Is.EqualTo(new[] { "scriptingDefineSymbols.Array.data[0]" }));
        }

        [Test]
        public void Note_of_a_change_that_needs_a_restart_names_the_tool_that_restarts()
        {
            var linear = PlayerSettings.colorSpace == ColorSpace.Linear;

            // The test project's file lacks some defaults, so the tool writes the file before the change: the change must not be lost then.
            var id = Ok("set_settings", new { name = "Player", values = new { m_ActiveColorSpace = linear ? 0 : 1 } }, out var data);

            Assert.That((string)data["changes"]["m_ActiveColorSpace"]["after"], Is.EqualTo(linear ? "Gamma" : "Linear"));
            Assert.That(data["restartRequired"].Select(p => (string)p), Is.EqualTo(new[] { "m_ActiveColorSpace" }));
            Assert.That((string)data["note"], Does.EndWith("To apply them, ask the user, then call restart_unity_editor (needs Administrative; the scenes must be saved)."));
            Assert.That(SettingsSections.Differs("ProjectSettings/ProjectSettings.asset"), Is.False, "The file and the editor agree after the import.");

            Revert(id);

            Assert.That(File.ReadAllText(Full("ProjectSettings/ProjectSettings.asset")), Does.Contain("m_ActiveColorSpace: " + (linear ? 1 : 0)));
            Assert.That(PlayerSettings.colorSpace == ColorSpace.Linear, Is.EqualTo(linear));
        }

        [Test]
        public void After_an_undo_of_a_Player_change_a_refresh_reads_nothing_again_and_the_next_change_lands()
        {
            var version = PlayerSettings.bundleVersion;
            var first = Ok("set_settings", new { name = "Player", values = new { bundleVersion = "8.8.1" } }, out _);

            Revert(first);
            AssetDatabase.Refresh();

            Assert.That(PlayerSettings.bundleVersion, Is.EqualTo(version));
            Assert.That(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset").Where(o => o != null).Any(EditorUtility.IsDirty), Is.False,
                "The file that is back is known to the asset database: a refresh does not read it again and leave unsaved settings.");

            Ok("set_settings", new { name = "Player", values = new { bundleVersion = "8.8.2" } }, out var data);

            Assert.That((string)data["changes"]["bundleVersion"]["after"], Is.EqualTo("8.8.2"));
            Assert.That(PlayerSettings.bundleVersion, Is.EqualTo("8.8.2"));
            Assert.That(File.ReadAllText(Full("ProjectSettings/ProjectSettings.asset")), Does.Contain("bundleVersion: 8.8.2"));
        }

        [Test]
        public void A_change_that_fails_after_the_write_brings_the_file_and_the_memory_back()
        {
            // As the dispatcher does it when a tool throws after it has saved the section.
            var file = File.ReadAllBytes(Full(PhysicsFile));
            var gravity = Physics.gravity;
            var files = _bridge.Store.Files;
            files.For("failed-change").Backup(PhysicsFile);
            Physics.gravity = new Vector3(0, -77, 0);
            SettingsSections.Save(AssetDatabase.LoadAllAssetsAtPath(PhysicsFile).First(), SettingsSections.Find("Physics"));
            Assert.That(File.ReadAllText(Full(PhysicsFile)), Does.Contain("y: -77"));

            files.Restore("failed-change");

            Assert.That(File.ReadAllBytes(Full(PhysicsFile)), Is.EqualTo(file));
            Assert.That(Physics.gravity, Is.EqualTo(gravity));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("s" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId, bool includeLater = false)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, includeLater, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static IEnumerable<string> AllFiles()
        {
            return new[]
            {
                "ProjectSettings.asset", "QualitySettings.asset", "DynamicsManager.asset", "Physics2DSettings.asset", "TimeManager.asset",
                "GraphicsSettings.asset", "TagManager.asset", "InputManager.asset", "AudioManager.asset", "EditorSettings.asset"
            }.Select(f => Full("ProjectSettings/" + f));
        }

        private static string Relative(string full)
        {
            return full.Substring(ProjectRoot().Length + 1).Replace('\\', '/');
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }
    }
}
