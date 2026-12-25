using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The tools go through the real dispatcher and change real prefab files, so that failures and undo are real too.</summary>
    [Category("Slow")]
    public class PrefabToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.prefabtools";
        private const string Folder = "Assets/AiBridgePrefabToolsTests";
        private const string Enemy = Folder + "/Enemy.prefab";
        private const string Arm = Enemy + "#/Enemy/Arm";
        private const string Leg = Enemy + "#/Enemy/Leg";
        private const string Probe = "#UnityAiBridge.Tests.Components.PropertyProbe";
        private const string Units = Folder + "/Units";
        private const string Boss = Units + "/Boss.prefab";

        private DispatcherHarness _bridge;
        private int _number;
        private EnterPlayModeOptions _options;
        private bool _optionsEnabled;

        [SetUp]
        public void SetUp()
        {
            _options = EditorSettings.enterPlayModeOptions;
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgePrefabToolsTests");

            var enemy = new GameObject("Enemy");
            foreach (var name in new[] { "Arm", "Leg" })
            {
                new GameObject(name, typeof(BoxCollider), typeof(PropertyProbe)).transform.SetParent(enemy.transform, false);
            }

            SaveAndDestroy(enemy, Enemy);
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.Module.Assembly.GetName().Name == "UnityAiBridge.Tools")
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))))
                .Concat(new[] { nameof(ChangeAndThrow), nameof(ChangeLater), nameof(ReadAndChange), nameof(LeaveOutside), nameof(ChangeAndWait) }.Select(n =>
                    (GetType().GetMethod(n, BindingFlags.Static | BindingFlags.Public),
                        new BridgeToolAttribute(n, "Test.") { Access = n == nameof(ReadAndChange) ? AccessLevel.ReadOnly : AccessLevel.SceneWrite })));
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            EditorSettings.enterPlayModeOptions = _options;
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }

            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
            ReferenceIndex.Invalidate();
        }

        // ----- tools of these tests -----

        public static object ChangeAndThrow(ToolContext context, string target)
        {
            var go = context.Prefabs.Edit(context.Objects.Resolve<GameObject>(target));
            Assert.That(EditorUtility.IsPersistent(go), Is.False);
            Undo.RecordObject(go.transform, "Move");
            go.transform.localPosition = Vector3.one;
            Undo.DestroyObjectImmediate(go.transform.parent.GetChild(1).gameObject);
            throw new InvalidOperationException("in the middle");
        }

        public static ToolResult ChangeLater(string target)
        {
            return ToolResult.CompleteWhen<Later>(new { target }, TimeSpan.FromSeconds(30));
        }

        public static object ReadAndChange(ToolContext context, string target)
        {
            return new { name = context.Prefabs.Edit(context.Objects.Resolve<GameObject>(target)).name };
        }

        public static object LeaveOutside(ToolContext context, string target)
        {
            var go = context.Prefabs.Edit(context.Objects.Resolve<GameObject>(target));
            go.transform.SetParent(null);
            return new { done = true };
        }

        public static Task<object> ChangeAndWait(ToolContext context, string target)
        {
            context.Prefabs.Edit(context.Objects.Resolve<GameObject>(target)).transform.localPosition = Vector3.one;
            return new TaskCompletionSource<object>().Task;
        }

        /// <summary>Moves the object in the first attempt and is done in the second.</summary>
        public sealed class Later : IResumableCompletion
        {
            public bool TryComplete(ToolContext context, JObject state, out ToolResult result)
            {
                var go = context.Prefabs.Edit(context.Objects.Resolve<GameObject>((string)state["target"]));
                result = state["moved"] != null ? ToolResult.Ok(new { x = go.transform.localPosition.x }) : null;
                state["moved"] = true;
                go.transform.localPosition += Vector3.right;
                return result != null;
            }

            public void Cancel(JObject state)
            {
            }
        }

        // ----- what the tools are -----

        [Test]
        public void Files_need_AssetWrite_and_instances_SceneWrite()
        {
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>().Where(m => m.DeclaringType == typeof(PrefabTools))
                .Select(m => (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))).ToDictionary(t => t.Name, t => t.Access);

            Assert.That(tools, Is.EquivalentTo(new Dictionary<string, AccessLevel>
            {
                ["create_prefab"] = AccessLevel.AssetWrite,
                ["create_prefab_variant"] = AccessLevel.AssetWrite,
                ["instantiate_prefab"] = AccessLevel.SceneWrite,
                ["get_prefab_overrides"] = AccessLevel.ReadOnly,
                ["apply_prefab_overrides"] = AccessLevel.AssetWrite,
                ["revert_prefab_overrides"] = AccessLevel.SceneWrite,
                ["unpack_prefab"] = AccessLevel.SceneWrite
            }));
        }

        // ----- references -----

        [Test]
        public void Every_object_and_component_inside_is_found_by_its_id()
        {
            var root = new GameObject("Odd");
            foreach (var name in new[] { "A", "A", "A[0]", "", "a/b", "#", "100%", "x%2Fy", "%23", " spaced " })
            {
                var child = new GameObject(name, typeof(Light));
                child.transform.SetParent(root.transform, false);
                new GameObject("Deep", typeof(BoxCollider), typeof(BoxCollider)).transform.SetParent(child.transform, false);
            }

            SaveAndDestroy(root, Folder + "/Odd.prefab");
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Odd.prefab");
            var objects = new ObjectResolver("0123456789abcdef");
            var all = asset.GetComponentsInChildren<Transform>(true)
                .SelectMany(t => t.GetComponents<Component>().Prepend<Object>(t.gameObject)).ToList();

            var ids = all.Select(objects.GetId).ToList();

            Assert.That(all.Count, Is.EqualTo(2 + (10 * 7)));
            Assert.That(ids, Is.Unique);
            for (var i = 0; i < all.Count; i++)
            {
                Assert.That(objects.Resolve<Object>(ids[i]), Is.SameAs(all[i]), ids[i]);
            }

            Assert.That(ids, Does.Contain(Folder + "/Odd.prefab#/Odd/a%2Fb").And.Contain(Folder + "/Odd.prefab#/Odd/A[1]/Deep#UnityEngine.BoxCollider[1]"));
            Assert.That(objects.Resolve<Object>(Folder + "/Odd.prefab#/Odd/100%"), Is.SameAs(asset.transform.GetChild(6).gameObject), "As a person writes it.");
        }

        [Test]
        public void Wrong_place_inside_is_explained()
        {
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/Wood.mat");

            Assert.That(Fails("get_game_object", new { target = Enemy + "#/Enemy/Arn" }, ToolErrorCodes.ObjectNotFound, "Arn").Hint, Does.Contain("'Arm'"));
            Fails("get_game_object", new { target = Folder + "/None.prefab#/Enemy" }, ToolErrorCodes.ObjectNotFound, "None.prefab");
            Fails("get_game_object", new { target = Folder + "/Wood.mat#/Enemy" }, ToolErrorCodes.InvalidArguments, "not a prefab");
            Assert.That(Fails("set_component_property", new { target = Arm + "#Light", properties = new { m_Range = 1 } }, ToolErrorCodes.ObjectNotFound, "Light").Hint,
                Does.Contain(Arm + "#UnityEngine.BoxCollider").And.Contain("%23"));
            Ok("add_component", new { target = Arm, type = "BoxCollider" }, out _);
            Assert.That(Fails("get_component_properties", new { target = Arm + "#BoxCollider" }, ToolErrorCodes.AmbiguousObject, "2 components").Hint,
                Does.Contain(Arm + "#UnityEngine.BoxCollider[1]"));
        }

        [Test]
        public void Folder_with_the_sign_in_its_name_is_still_a_folder()
        {
            AssetDatabase.CreateFolder(Folder, "C#");
            Assert.That(AssetDatabase.CopyAsset(Enemy, Folder + "/C#/Foe.prefab"), Is.True);

            Ok("get_game_object", new { target = Folder + "/C#/Foe.prefab" }, out var root);
            Ok("set_transform", new { target = Folder + "/C#/Foe.prefab#/Foe/Arm", position = new { x = 1, y = 0, z = 0 } }, out var arm);
            Ok("get_asset", new { asset = Folder + "/C#/Foe.prefab" }, out var asset);

            Assert.That((string)root["id"], Is.EqualTo(Folder + "/C#/Foe.prefab#/Foe"));
            Assert.That((string)arm["id"], Is.EqualTo(Folder + "/C#/Foe.prefab#/Foe/Arm"));
            Assert.That((string)asset["path"], Is.EqualTo(Folder + "/C#/Foe.prefab"));
        }

        [Test]
        public void Tools_that_read_show_what_is_inside()
        {
            Ok("get_scene_hierarchy", new { root = Enemy + "#/Enemy", fields = new[] { "components" } }, out var tree);
            Assert.That(tree["nodes"].Select(n => (string)n["id"]), Is.EqualTo(new[] { Enemy + "#/Enemy", Arm, Leg }));
            Assert.That(tree["nodes"].Any(n => n["activeInHierarchy"] != null), Is.False, "Nothing is switched off.");
            Ok("find_game_objects", new { root = Enemy, name = "Leg", active = true }, out var found);
            Assert.That((string)found["objects"].Single()["id"], Is.EqualTo(Leg));
            Ok("get_game_object", new { target = Leg }, out var leg);
            Assert.That((string)leg["parentId"], Is.EqualTo(Enemy + "#/Enemy"));
            Assert.That((string)leg["assetPath"], Is.EqualTo(Enemy));
            Assert.That((bool)leg["activeInHierarchy"], Is.True);
            Ok("get_asset_references", new { asset = Leg }, out var references);
            Assert.That((string)references["asset"], Is.EqualTo(Enemy));
        }

        // ----- changes inside of a prefab -----

        [Test]
        public void Property_changed_inside_is_seen_in_the_instances_and_the_open_scene_stays_as_it_is()
        {
            var instance = PlaceInSavedScene(Enemy);
            var before = Bytes(Enemy);
            Ok("get_components", new { target = Arm }, out var components);
            var probe = components["components"].Single(c => ((string)c["type"]).EndsWith("PropertyProbe"));

            var id = Ok("set_component_property", new { target = probe["id"], properties = new { whole = 5 } }, out var data);

            Assert.That((string)data["id"], Is.EqualTo(Arm + Probe));
            Assert.That((int)data["changes"]["whole"]["before"], Is.EqualTo(1));
            Assert.That((int)data["changes"]["whole"]["after"], Is.EqualTo(5));
            Assert.That(Load(Enemy).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Assert.That(instance.GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(UndoStack.Read(), Is.Empty, "Undo must not meet objects that are gone.");
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);

            Revert(id);

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(instance.GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(1));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
        }

        [Test]
        public void All_tools_of_objects_and_components_work_inside_with_the_ids_they_return()
        {
            var instance = PlaceInSavedScene(Enemy);

            Ok("create_game_object", new { name = "Hand", parent = Arm, position = new { x = 1, y = 2, z = 3 }, components = new[] { "Light" } }, out var hand);
            Assert.That((string)hand["id"], Is.EqualTo(Arm + "/Hand"));
            Assert.That((string)hand["assetPath"], Is.EqualTo(Enemy));
            Assert.That(hand["scene"], Is.Null);
            Ok("create_game_object", new { primitive = "Cube", parent = hand["id"] }, out var cube);
            Ok("add_component", new { target = cube["id"], type = "NeedsBody" }, out var added);
            Assert.That((string)added["alsoAdded"].Single()["id"], Is.EqualTo(Arm + "/Hand/Cube#UnityEngine.Rigidbody"));
            Ok("set_component_property", new { target = added["alsoAdded"][0]["id"], properties = new { m_Mass = 4 } }, out _);
            Ok("remove_component", new { target = added["added"]["id"] }, out _);
            Ok("set_transform", new { target = hand["id"], parent = Leg, name = "Foot", layer = "UI" }, out var foot);
            Assert.That((string)foot["id"], Is.EqualTo(Leg + "/Foot"));
            Ok("duplicate_game_objects", new { targets = new[] { (string)foot["id"] } }, out var copies);
            var copy = (string)copies["copies"][0]["copy"]["id"];
            Ok("update_game_objects", new { targets = new[] { Arm, copy }, changes = new { active = false } }, out _);
            Ok("delete_game_object", new { target = foot["id"] }, out _);

            foreach (var root in new[] { Load(Enemy), instance })
            {
                Assert.That(root.transform.Cast<Transform>().Select(t => t.name), Is.EqualTo(new[] { "Arm", "Leg" }));
                Assert.That(root.transform.Find("Arm").childCount, Is.Zero);
                Assert.That(root.transform.Find("Arm").gameObject.activeSelf, Is.False);
                var only = root.transform.Find("Leg").GetChild(0);
                Assert.That(Leg + "/" + only.name, Is.EqualTo(copy));
                Assert.That(only.gameObject.activeSelf, Is.False);
                Assert.That(only.localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
                Assert.That(only.GetComponent<Light>(), Is.Not.Null);
                Assert.That(only.GetComponentInChildren<Rigidbody>(true).mass, Is.EqualTo(4));
                Assert.That(only.GetComponentInChildren<NeedsBody>(true) == null, Is.True);
            }

            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(1));
            Assert.That(UndoStack.Read(), Is.Empty);
        }

        [Test]
        public void Reference_inside_of_the_prefab_stays_inside()
        {
            Ok("set_component_property", new { target = Arm + Probe, properties = new { friend = Leg, friends = new[] { Arm, Enemy } } }, out var data);

            Assert.That((string)data["changes"]["friend"]["after"]["id"], Is.EqualTo(Leg));
            var root = Load(Enemy);
            var probe = root.GetComponentInChildren<PropertyProbe>();
            Assert.That(probe.friend, Is.SameAs(root.transform.Find("Leg").gameObject));
            Assert.That(probe.friends, Is.EqualTo(new[] { root.transform.Find("Arm").gameObject, root }));
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(root);
            Assert.That(instance.GetComponentInChildren<PropertyProbe>().friend, Is.SameAs(instance.transform.Find("Leg").gameObject));
            Assert.That(File.ReadAllText(Enemy), Does.Not.Contain(AssetDatabase.AssetPathToGUID(Enemy)), "A copy of the file must refer to its own objects.");

            // In a variant the object of the variant is meant, not that of the base.
            var boss = Folder + "/Boss.prefab";
            Ok("create_prefab_variant", new { @base = Enemy, path = boss }, out _);
            Ok("set_component_property", new { target = boss + "#/Boss/Leg", component = "PropertyProbe", properties = new { friend = boss + "#/Boss/Arm" } }, out _);
            var variant = Load(boss).transform;
            Assert.That(variant.Find("Leg").GetComponent<PropertyProbe>().friend, Is.SameAs(variant.Find("Arm").gameObject));
            Assert.That(File.ReadAllText(boss), Does.Not.Contain(AssetDatabase.AssetPathToGUID(boss)));

            // From a scene the same text means the object of the file.
            var own = new GameObject("Own").AddComponent<PropertyProbe>();
            Ok("set_component_property", new { target = "/Own", component = "PropertyProbe", properties = new { friend = Leg } }, out _);
            Assert.That(own.friend, Is.SameAs(root.transform.Find("Leg").gameObject));
            var before = Bytes(Enemy);
            Fails("set_component_property", new { target = Arm + Probe, properties = new { friend = "/Own" } }, ToolErrorCodes.InvalidArguments, "another scene");
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
        }

        [Test]
        public void What_would_break_the_prefab_is_refused()
        {
            new GameObject("Own");
            var root = Enemy + "#/Enemy";
            var before = Bytes(Enemy);

            Fails("delete_game_object", new { target = root }, ToolErrorCodes.InvalidArguments, "root of the prefab");
            Fails("set_transform", new { target = root, name = "Foe" }, ToolErrorCodes.InvalidArguments, "name of the file");
            Fails("duplicate_game_objects", new { targets = new[] { root } }, ToolErrorCodes.InvalidArguments, "only one");
            Fails("set_transform", new { target = Arm, unparent = true }, ToolErrorCodes.InvalidArguments, "only one root");
            Fails("set_transform", new { target = Arm, parent = "/Own" }, ToolErrorCodes.InvalidArguments, "not in the same scene");
            Fails("set_transform", new { target = "/Own", parent = Arm }, ToolErrorCodes.InvalidArguments, "not in the same prefab");
            Fails("update_game_objects", new { targets = new[] { "/Own", Arm }, changes = new { active = false } }, ToolErrorCodes.InvalidArguments, "in one call");
            Fails("duplicate_game_objects", new { targets = new[] { "/Own", Arm } }, ToolErrorCodes.InvalidArguments, "in one call");
            Fails(nameof(LeaveOutside), new { target = Arm }, ToolErrorCodes.ToolFailed, "outside of the root");

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(GameObject.Find("/Own").activeSelf, Is.True);
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
        }

        [Test]
        public void Exception_in_the_middle_leaves_the_file_and_the_scene_as_they_were()
        {
            var instance = PlaceInSavedScene(Enemy);
            var before = Bytes(Enemy);

            LogAssert.ignoreFailingMessages = true;
            var error = Fails(nameof(ChangeAndThrow), new { target = Arm }, ToolErrorCodes.ToolFailed, "in the middle");

            Assert.That(error.Message, Does.Not.Contain("not restored"));
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(Load(Enemy).transform.childCount, Is.EqualTo(2));
            Assert.That(instance.transform.GetChild(0).localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
            Assert.That(UndoStack.Read(), Is.Empty);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(_bridge.Entry("r1").RolledBack, Is.True);
        }

        [Test]
        public void Long_operation_changes_a_prefab_in_each_attempt()
        {
            var before = Bytes(Enemy);

            var id = Ok(nameof(ChangeLater), new { target = Arm }, out var data);

            Assert.That((float)data["x"], Is.EqualTo(1), "The second attempt sees what the first one has saved.");
            Assert.That(Load(Enemy).transform.GetChild(0).localPosition.x, Is.EqualTo(2));
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
            Revert(id);
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
        }

        [Test]
        public void Contents_do_not_outlive_a_domain_reload()
        {
            var before = Bytes(Enemy);
            _bridge.Enqueue("waiting", nameof(ChangeAndWait), new JObject { ["target"] = Arm });
            _bridge.Update();
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(1));

            _bridge.Reload();

            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(_bridge.Results.Single().Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
        }

        [Test]
        public void Prefab_needs_AssetWrite_also_for_the_undo()
        {
            new GameObject("Own");
            var before = Bytes(Enemy);
            var id = Ok("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, out _);
            var changed = Bytes(Enemy);
            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, false);

            var error = Fails("set_transform", new { target = Arm, position = new { x = 2, y = 0, z = 0 } }, ToolErrorCodes.AccessDenied, "AssetWrite");
            Assert.That(error.Hint, Does.Contain("Preferences"));
            Assert.That(Bytes(Enemy), Is.EqualTo(changed));
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
            Ok("get_game_object", new { target = Arm }, out _);
            Ok("set_transform", new { target = "/Own", position = new { x = 2, y = 0, z = 0 } }, out _);
            var denied = Assert.Throws<ToolException>(() => Revert(id, true));
            Assert.That(denied.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));

            _bridge.Policy.SetLevel(AccessLevel.AssetWrite, true);
            Revert(id, true);
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
        }

        [Test]
        public void Tool_that_only_reads_cannot_change_a_prefab()
        {
            LogAssert.ignoreFailingMessages = true;
            Fails(nameof(ReadAndChange), new { target = Arm }, ToolErrorCodes.ToolFailed, "ReadOnly");

            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
        }

        [Test]
        public void Prefab_with_a_missing_script_is_not_saved_and_the_place_is_named()
        {
            var script = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(Load(Enemy).GetComponentInChildren<PropertyProbe>())));
            File.WriteAllText(Enemy, File.ReadAllText(Enemy).Replace(script, "0123456789abcdef0123456789abcdef"));
            AssetDatabase.Refresh();
            var before = Bytes(Enemy);

            Ok("get_components", new { target = Arm }, out var components);
            Assert.That(components["components"].Count(), Is.EqualTo(3));
            LogAssert.Expect(LogType.Error, new Regex("missing script"));
            LogAssert.Expect(LogType.Error, new Regex("missing script"));
            var error = Fails("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, ToolErrorCodes.ToolFailed, "script is missing");

            Assert.That(error.Message, Does.Contain(Arm + ",").And.Contain(Leg));
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(Load(Enemy).transform.GetChild(0).localPosition, Is.EqualTo(Vector3.zero));
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);

            PrefabUtility.InstantiatePrefab(Load(Enemy));
            PrefabUtility.UnpackPrefabInstance(GameObject.Find("/Enemy"), PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            Fails("create_prefab", new { source = "/Enemy", path = Folder + "/Foe.prefab" }, ToolErrorCodes.InvalidArguments, "script is missing");
            Fails("create_prefab_variant", new { @base = Enemy, path = Folder + "/Foe.prefab" }, ToolErrorCodes.InvalidArguments, "script is missing");
            Assert.That(File.Exists(Folder + "/Foe.prefab"), Is.False);
        }

        [Test]
        public void Read_only_file_is_refused()
        {
            File.SetAttributes(Enemy, FileAttributes.ReadOnly);
            try
            {
                Fails("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, ToolErrorCodes.ToolFailed, "read-only");
            }
            finally
            {
                File.SetAttributes(Enemy, FileAttributes.Normal);
            }
        }

        [Test]
        public void Changes_of_the_asset_that_were_not_saved_survive_the_change_and_the_undo()
        {
            var leg = Load(Enemy).transform.GetChild(1);
            leg.localScale = Vector3.one * 3;
            EditorUtility.SetDirty(leg);

            var id = Ok("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, out _);
            Assert.That(Load(Enemy).transform.GetChild(1).localScale.x, Is.EqualTo(3));

            Revert(id);
            Assert.That(Load(Enemy).transform.GetChild(1).localScale.x, Is.EqualTo(3));
            Assert.That(Load(Enemy).transform.GetChild(0).localPosition.x, Is.Zero);
        }

        // ----- Play Mode and Prefab Mode -----

        [UnityTest]
        public IEnumerator Prefab_cannot_be_changed_in_Play_Mode()
        {
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            var before = Bytes(Enemy);
            yield return new EnterPlayMode(false);
            _bridge.Dispatcher.Update();

            var error = Fails("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, ToolErrorCodes.WrongEditorState, "Play Mode");
            Assert.That(error.Hint, Does.Contain("exit_play_mode"));
            Ok("get_game_object", new { target = Arm }, out _);
            Ok("instantiate_prefab", new { prefab = Enemy, position = new { x = 4, y = 0, z = 0 } }, out var placed);
            Assert.That((float)placed["transform"]["worldPosition"]["x"], Is.EqualTo(4));
            Assert.That(EditorSceneManager.previewSceneCount, Is.Zero);
            yield return new ExitPlayMode();

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
        }

        [UnityTest]
        public IEnumerator Unsaved_changes_in_Prefab_Mode_are_not_overwritten()
        {
            var id = Ok("set_transform", new { target = Arm, position = new { x = 1, y = 0, z = 0 } }, out _);
            var stage = PrefabStageUtility.OpenPrefab(Enemy);
            Ok("set_transform", new { target = Arm, position = new { x = 2, y = 0, z = 0 } }, out _);
            var until = EditorApplication.timeSinceStartup + 10;
            while (EditorApplication.timeSinceStartup < until && PrefabStageUtility.GetCurrentPrefabStage().prefabContentsRoot.transform.GetChild(0).localPosition.x < 2)
            {
                yield return null;
            }

            stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.That(stage.prefabContentsRoot.transform.GetChild(0).localPosition.x, Is.EqualTo(2), "Without unsaved changes it follows the file.");
            var before = Bytes(Enemy);
            EditorSceneManager.MarkSceneDirty(stage.scene);

            Fails("set_transform", new { target = Arm, position = new { x = 3, y = 0, z = 0 } }, ToolErrorCodes.SceneDirty, "Prefab Mode");
            var undo = Assert.Throws<ToolException>(() => Revert(id, true));

            Assert.That(undo.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(stage.scene.isDirty, Is.True);
        }

        [TestCase("delete_assets", "{'assets':['" + Boss + "']}")]
        [TestCase("delete_assets", "{'assets':['" + Units + "'],'force':true}")]
        [TestCase("move_asset", "{'asset':'" + Boss + "','destination':'" + Folder + "/'}")]
        [TestCase("move_asset", "{'asset':'" + Units + "','destination':'" + Folder + "/Moved'}")]
        [TestCase("copy_asset", "{'asset':'" + Boss + "','destination':'" + Folder + "/'}")]
        [TestCase("copy_asset", "{'asset':'" + Units + "','destination':'" + Folder + "/Copy'}")]
        [TestCase("open_scene", "{'path':'" + Folder + "/Other.unity'}")]
        [TestCase("open_scene", "{'path':'" + Folder + "/Other.unity','additive':true}")]
        [TestCase("create_scene", "{'path':'" + Folder + "/Next.unity'}")]
        [TestCase("create_scene", "{'path':'" + Folder + "/Next.unity','additive':true}")]
        [TestCase("enter_play_mode", "{}")]
        public void Unsaved_changes_in_Prefab_Mode_stop_what_would_lose_them_or_open_a_dialog(string tool, string args)
        {
            AssetDatabase.CreateFolder(Folder, "Units");
            SaveAndDestroy(new GameObject("Boss"), Boss);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Other.unity"), Is.True);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Open.unity"), Is.True);
            var stage = PrefabStageUtility.OpenPrefab(Boss);
            new GameObject("Unsaved").transform.SetParent(stage.prefabContentsRoot.transform, false);
            EditorSceneManager.MarkSceneDirty(stage.scene);
            var before = Directory.GetFileSystemEntries(Folder, "*", SearchOption.AllDirectories);

            var error = Fails(tool, JObject.Parse(args), ToolErrorCodes.SceneDirty, $"The prefab '{Boss}' is open in Prefab Mode with unsaved changes");

            Assert.That(error.Hint, Does.Contain("Ask the user"));
            Assert.That(Directory.GetFileSystemEntries(Folder, "*", SearchOption.AllDirectories), Is.EqualTo(before));
            Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
            Assert.That(stage.scene.isDirty && stage.prefabContentsRoot.transform.childCount == 1, Is.True);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Folder + "/Open.unity"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Script_is_not_attached_to_a_prefab_with_unsaved_changes_before_the_wait_or_at_its_end(bool opensLater)
        {
            const string script = "Packages/com.unityaibridge/Tests/Components/TypeProbe.cs";
            var before = Bytes(Enemy);
            var (isBusy, idleLimit, busy) = (ScriptTools.IsBusy, ScriptTools.IdleLimit, true);
            ScriptTools.IsBusy = () => busy;
            ScriptTools.IdleLimit = TimeSpan.FromTicks(-1);
            try
            {
                if (opensLater)
                {
                    _bridge.Enqueue("waiting", "attach_script", JObject.FromObject(new { target = Arm, script }));
                    _bridge.Update(3);
                    Assert.That(_bridge.Results, Is.Empty);
                }

                EditorSceneManager.MarkSceneDirty(PrefabStageUtility.OpenPrefab(Enemy).scene);
                busy = !opensLater;
                if (opensLater)
                {
                    _bridge.Update(3);
                    Assert.That(_bridge.Results.Single().Error?.Code, Is.EqualTo(ToolErrorCodes.SceneDirty));
                    Assert.That(_bridge.Results.Single().Error.Message, Does.Not.Contain("is kept"));
                }
                else
                {
                    Fails("attach_script", new { target = Arm, script }, ToolErrorCodes.SceneDirty, "Prefab Mode");
                }
            }
            finally
            {
                ScriptTools.IsBusy = isBusy;
                ScriptTools.IdleLimit = idleLimit;
            }

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(PrefabStageUtility.GetCurrentPrefabStage().scene.isDirty, Is.True);
        }

        [Test]
        public void Prefab_Mode_without_unsaved_changes_or_with_another_prefab_stops_nothing()
        {
            AssetDatabase.CreateFolder(Folder, "Units");
            SaveAndDestroy(new GameObject("Boss"), Boss);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Open.unity"), Is.True);
            EditorSceneManager.MarkSceneDirty(PrefabStageUtility.OpenPrefab(Enemy).scene);
            Ok("copy_asset", new { asset = Boss, destination = Folder + "/" }, out _);
            Ok("delete_assets", new { assets = new[] { Units } }, out _);

            PrefabStageUtility.GetCurrentPrefabStage().ClearDirtiness();
            Ok("copy_asset", new { asset = Enemy, destination = Folder + "/Copy.prefab" }, out _);
            Ok("create_scene", new { path = Folder + "/Next.unity" }, out _);

            Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.Null, "Unity closes it for a new scene.");
        }

        // ----- duplicate_game_objects -----

        [Test]
        public void Copy_of_an_instance_is_an_instance_with_the_same_overrides_and_one_undo_step()
        {
            PrefabUtility.InstantiatePrefab(Load(Enemy));
            new GameObject("Last");
            MakeEveryOverride();
            var overrides = Overrides("/Enemy");
            var original = GameObject.Find("/Enemy");

            var id = Ok("duplicate_game_objects", new { targets = new[] { "/Enemy" } }, out var data);

            Assert.That((string)data["copies"][0]["copy"]["path"], Is.EqualTo("/Enemy (1)"));
            var copy = GameObject.Find("/Enemy (1)");
            Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(copy), Is.EqualTo(Enemy));
            Assert.That(copy.transform.GetSiblingIndex(), Is.EqualTo(original.transform.GetSiblingIndex() + 1));
            Assert.That(Shape(copy), Is.EqualTo(Shape(original)));
            Assert.That(Overrides("/Enemy (1)").Select(o => ((string)o["kind"], (string)o["property"], (string)o["component"])),
                Is.EquivalentTo(overrides.Select(o => ((string)o["kind"], (string)o["property"], (string)o["component"]))));

            Ok("set_transform", new { target = Arm, position = new { x = 4, y = 0, z = 0 } }, out _);
            Assert.That(new[] { original, copy }.Select(o => o.transform.Find("Arm").localPosition.x), Is.All.EqualTo(4), "Both follow the prefab.");

            Revert(id, true);
            Assert.That(SceneManager.GetActiveScene().GetRootGameObjects().Select(r => r.name), Is.EqualTo(new[] { "Enemy", "Last" }));
            Assert.That(Overrides("/Enemy").Count, Is.EqualTo(overrides.Count));
        }

        [Test]
        public void Copy_keeps_the_instances_below_it_and_the_variant()
        {
            var room = MakeRoom();
            var boss = Folder + "/Boss.prefab";
            Ok("create_prefab_variant", new { @base = Enemy, path = boss }, out _);
            var group = new GameObject("Group").transform;
            foreach (var prefab in new[] { Enemy, room, boss })
            {
                PrefabUtility.InstantiatePrefab(Load(prefab), group);
            }

            var before = SceneManager.GetActiveScene().rootCount;
            var id = Ok("duplicate_game_objects", new { targets = new[] { "/Group" } }, out _);
            var second = Ok("duplicate_game_objects", new { targets = new[] { "/Group/Boss", "/Group/Room" } }, out _);

            var copy = GameObject.Find("/Group (1)").transform;
            Assert.That(copy.Cast<Transform>().Select(t => PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(t.gameObject)), Is.EqualTo(new[] { Enemy, room, boss }));
            Assert.That(group.Cast<Transform>().Select(t => t.name), Is.EqualTo(new[] { "Enemy", "Room", "Room (1)", "Boss", "Boss (1)" }));
            foreach (var nested in new[] { copy.Find("Room/Enemy"), group.Find("Room (1)/Enemy") })
            {
                Assert.That(PrefabUtility.IsAnyPrefabInstanceRoot(nested.gameObject), Is.True);
                Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(nested.gameObject), Is.EqualTo(Enemy));
            }

            Ok("set_component_property", new { target = Arm, component = "PropertyProbe", properties = new { whole = 12 } }, out var _);
            Assert.That(new[] { group, copy }.SelectMany(g => g.GetComponentsInChildren<PropertyProbe>()).Where(p => p.name == "Arm").Select(p => p.whole),
                Is.EqualTo(Enumerable.Repeat(12, 8)), "Five in the group, three in its copy.");

            Revert(second, true);
            Assert.That(group.childCount, Is.EqualTo(3));
            Revert(id, true);
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.EqualTo(before));
        }

        [Test]
        public void Copy_inside_of_a_prefab_file_keeps_the_connection_too()
        {
            var room = MakeRoom();
            Ok("set_component_property", new { target = room + "#/Room/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 3 } }, out _);
            var before = Bytes(room);

            var id = Ok("duplicate_game_objects", new { targets = new[] { room + "#/Room/Enemy" } }, out var data);

            Assert.That((string)data["copies"][0]["copy"]["id"], Is.EqualTo(room + "#/Room/Enemy (1)"));
            var contents = Load(room).transform;
            Assert.That(contents.Cast<Transform>().Select(t => t.name), Is.EqualTo(new[] { "Enemy", "Enemy (1)" }));
            Assert.That(PrefabUtility.GetCorrespondingObjectFromOriginalSource(contents.GetChild(1).gameObject), Is.SameAs(Load(Enemy)));
            Assert.That(contents.GetChild(1).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(3));
            Ok("set_transform", new { target = Arm, position = new { x = 4, y = 0, z = 0 } }, out _);
            Assert.That(Load(room).transform.GetChild(1).GetChild(0).localPosition.x, Is.EqualTo(4));

            Revert(id, true);
            Assert.That(Bytes(room), Is.EqualTo(before));
        }

        // ----- create_prefab, create_prefab_variant -----

        [Test]
        public void Object_of_the_scene_becomes_an_instance_and_the_undo_takes_both_back()
        {
            var tree = new GameObject("Tree", typeof(Light));
            new GameObject("Leaf").transform.SetParent(tree.transform, false);

            var id = Ok("create_prefab", new { source = "/Tree", path = Folder + "/Oak.prefab" }, out var data);

            Assert.That((string)data["asset"]["path"], Is.EqualTo(Folder + "/Oak.prefab"));
            Assert.That(data["variantOf"], Is.Null);
            Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(tree), Is.EqualTo(Folder + "/Oak.prefab"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
            Assert.That(Load(Folder + "/Oak.prefab").transform.GetChild(0).name, Is.EqualTo("Leaf"));

            Revert(id);

            Assert.That(File.Exists(Folder + "/Oak.prefab") || File.Exists(Folder + "/Oak.prefab.meta"), Is.False);
            tree = SceneManager.GetActiveScene().GetRootGameObjects().Single();
            Assert.That(PrefabUtility.IsPartOfPrefabInstance(tree) || PrefabUtility.IsPrefabAssetMissing(tree), Is.False);
            Assert.That(tree.GetComponent<Light>() != null && tree.transform.childCount == 1, Is.True);
        }

        [Test]
        public void Prefab_is_not_made_where_it_would_replace_or_break_something()
        {
            PrefabUtility.InstantiatePrefab(Load(Enemy));
            var tree = new GameObject("Tree");
            var before = Bytes(Enemy);

            Fails("create_prefab", new { source = "/Tree", path = Enemy }, ToolErrorCodes.AssetExists, Enemy);
            Fails("create_prefab", new { source = "/Tree", path = Folder + "/Tree.asset" }, ToolErrorCodes.InvalidArguments, "not a path of a prefab");
            Fails("create_prefab", new { source = "/Enemy/Arm", path = Folder + "/Arm.prefab" }, ToolErrorCodes.InvalidArguments, "part of the prefab instance");
            Fails("create_prefab", new { source = Arm, path = Folder + "/Arm.prefab" }, ToolErrorCodes.InvalidArguments, "asset file");
            Fails("create_prefab_variant", new { @base = Arm, path = Folder + "/Arm.prefab" }, ToolErrorCodes.InvalidArguments, "part of a prefab");
            Fails("create_prefab_variant", new { @base = Enemy, path = Enemy }, ToolErrorCodes.AssetExists, Enemy);
            _bridge.Policy.SetLevel(AccessLevel.SceneWrite, false);
            Fails("create_prefab", new { source = "/Tree", path = Folder + "/Tree.prefab" }, ToolErrorCodes.AccessDenied, "SceneWrite");

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(Directory.GetFiles(Folder, "*.prefab").Length, Is.EqualTo(1));
            Assert.That(PrefabUtility.IsPartOfPrefabInstance(tree), Is.False);
        }

        [Test]
        public void Variant_follows_its_base_and_keeps_its_own_changes()
        {
            var boss = Folder + "/Boss.prefab";
            var id = Ok("create_prefab_variant", new { @base = Enemy, path = boss }, out var data);
            Assert.That((string)data["variantOf"], Is.EqualTo(Enemy));
            Assert.That(PrefabUtility.GetPrefabAssetType(Load(boss)), Is.EqualTo(PrefabAssetType.Variant));
            var before = Bytes(Enemy);

            Ok("set_transform", new { target = boss + "#/Boss/Arm", position = new { x = 7, y = 0, z = 0 } }, out _);
            Ok("set_component_property", new { target = boss + "#/Boss/Arm", component = "PropertyProbe", properties = new { whole = 9 } }, out _);
            Assert.That(Bytes(Enemy), Is.EqualTo(before), "The base is another file.");
            Ok("set_transform", new { target = Arm, scale = new { x = 2, y = 2, z = 2 }, position = new { x = 1, y = 0, z = 0 } }, out _);

            var arm = Load(boss).transform.GetChild(0);
            Assert.That((arm.localPosition.x, arm.localScale.x), Is.EqualTo((7f, 2f)));
            var overrides = Overrides(boss + "#/Boss");
            Assert.That(overrides.Select(o => (string)o["property"]), Is.EquivalentTo(new[] { "m_LocalPosition.x", "whole" }));
            Assert.That((string)overrides[0]["targets"].Single(), Is.EqualTo(Enemy));
            Assert.That((string)overrides.Single(o => (string)o["property"] == "whole")["object"]["id"], Is.EqualTo(boss + "#/Boss/Arm"));

            // The same tools work on the variant as on an instance in a scene.
            Ok("apply_prefab_overrides", new { instance = boss + "#/Boss", overrideIds = new[] { IdOf(overrides, "whole") } }, out var applied);
            Assert.That(Load(Enemy).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(9));
            Assert.That((int)applied["remaining"], Is.EqualTo(1));
            Ok("revert_prefab_overrides", new { instance = boss + "#/Boss" }, out _);
            Assert.That(Overrides(boss + "#/Boss"), Is.Empty);
            Assert.That(Load(boss).transform.GetChild(0).localPosition.x, Is.EqualTo(1));
            Fails("unpack_prefab", new { instance = boss + "#/Boss" }, ToolErrorCodes.InvalidArguments, "root of a prefab variant");
            Fails("set_transform", new { target = boss + "#/Boss/Arm", parent = boss + "#/Boss/Leg" }, ToolErrorCodes.InvalidArguments, "part of a prefab instance");

            Revert(id, true);
            Assert.That(File.Exists(boss), Is.False);
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
        }

        [Test]
        public void Instance_becomes_a_variant()
        {
            PrefabUtility.InstantiatePrefab(Load(Enemy));
            GameObject.Find("/Enemy").transform.GetChild(0).localScale = Vector3.one * 2;

            Ok("create_prefab", new { source = "/Enemy", path = Folder + "/Boss.prefab" }, out var data);

            Assert.That((string)data["variantOf"], Is.EqualTo(Enemy));
            Assert.That(Load(Folder + "/Boss.prefab").transform.GetChild(0).localScale.x, Is.EqualTo(2));
        }

        // ----- instantiate_prefab, unpack_prefab -----

        [Test]
        public void Instance_is_placed_in_the_scene_and_taken_away_by_the_undo()
        {
            var parent = new GameObject("Garden");
            parent.transform.position = Vector3.up;

            Ok("instantiate_prefab", new { prefab = AssetDatabase.AssetPathToGUID(Enemy) }, out var plain);
            var id = Ok("instantiate_prefab", new { prefab = Enemy, parent = "/Garden", position = new { x = 1, y = 0, z = 0 } }, out var data);

            Assert.That((string)plain["path"], Is.EqualTo("/Enemy"));
            Assert.That((string)data["path"], Is.EqualTo("/Garden/Enemy"));
            Assert.That((string)data["prefab"], Is.EqualTo(Enemy));
            Assert.That(parent.transform.GetChild(0).position, Is.EqualTo(new Vector3(1, 1, 0)));
            Fails("instantiate_prefab", new { prefab = Arm }, ToolErrorCodes.InvalidArguments, "only a whole prefab");

            Revert(id);
            Assert.That(parent.transform.childCount, Is.Zero);
            Assert.That(GameObject.Find("/Enemy") != null, Is.True);
        }

        [Test]
        public void Prefab_is_nested_into_another_one_but_not_into_itself()
        {
            SaveAndDestroy(new GameObject("Room"), Folder + "/Room.prefab");

            Ok("instantiate_prefab", new { prefab = Enemy, parent = Folder + "/Room.prefab#/Room", position = new { x = 3, y = 0, z = 0 } }, out var data);

            Assert.That((string)data["id"], Is.EqualTo(Folder + "/Room.prefab#/Room/Enemy"));
            Assert.That((string)data["prefab"], Is.EqualTo(Enemy));
            var nested = Load(Folder + "/Room.prefab").transform.GetChild(0);
            Assert.That(nested.localPosition.x, Is.EqualTo(3));
            Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(nested.gameObject), Is.SameAs(Load(Enemy)));
            var before = Bytes(Enemy);
            Fails("instantiate_prefab", new { prefab = Folder + "/Room.prefab", parent = Enemy + "#/Enemy" }, ToolErrorCodes.ToolFailed, "Cyclic");
            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(SceneManager.GetActiveScene().rootCount, Is.Zero);

            Ok("unpack_prefab", new { instance = data["id"] }, out var unpacked);
            Assert.That(unpacked["prefab"], Is.Null);
            Assert.That(File.ReadAllText(Folder + "/Room.prefab"), Does.Not.Contain(AssetDatabase.AssetPathToGUID(Enemy)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Unpacked_instance_is_connected_again_by_the_undo(bool completely)
        {
            MakeRoom();
            PrefabUtility.InstantiatePrefab(Load(Folder + "/Room.prefab"));

            var part = Fails("unpack_prefab", new { instance = "/Room/Enemy" }, ToolErrorCodes.InvalidArguments, "part of the prefab instance 'Room'");
            Assert.That(part.Hint, Does.Contain(new ObjectResolver(EditorSession.Id).GetId(GameObject.Find("/Room"))));
            var id = Ok("unpack_prefab", new { instance = "/Room", completely }, out _);

            Assert.That(PrefabUtility.IsPartOfPrefabInstance(GameObject.Find("/Room")), Is.False);
            Assert.That(PrefabUtility.IsPartOfPrefabInstance(GameObject.Find("/Room/Enemy")), Is.EqualTo(!completely));
            Revert(id);
            Assert.That(PrefabUtility.GetOutermostPrefabInstanceRoot(GameObject.Find("/Room/Enemy/Arm")), Is.SameAs(GameObject.Find("/Room")));
            Fails("unpack_prefab", new { instance = Enemy }, ToolErrorCodes.InvalidArguments, "not an instance");
        }

        // ----- overrides -----

        [Test]
        public void One_override_of_three_is_applied()
        {
            var instance = PlaceInSavedScene(Enemy);
            var other = (GameObject)PrefabUtility.InstantiatePrefab(Load(Enemy));
            Rename(other, "Other");
            Ok("set_transform", new { target = "/Enemy/Arm", position = new { x = 1, y = 2, z = 3 } }, out _);
            var before = Bytes(Enemy);
            var overrides = Overrides("/Enemy");
            Assert.That(overrides.Select(o => (string)o["property"]), Is.EquivalentTo(new[] { "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z" }));
            var y = overrides.Single(o => (string)o["property"] == "m_LocalPosition.y");
            Assert.That((string)y["overrideId"], Does.Match("^property:GlobalObjectId_V1-[^:]+:m_LocalPosition\\.y$"));
            Assert.That(((float)y["value"], (float)y["prefabValue"]), Is.EqualTo((2f, 0f)));
            Assert.That((string)y["component"], Is.EqualTo("UnityEngine.Transform"));

            var id = Ok("apply_prefab_overrides", new { instance = "/Enemy", overrideIds = new[] { y["overrideId"] } }, out var data);

            Assert.That((string)data["changedAssets"].Single(), Is.EqualTo(Enemy));
            Assert.That((int)data["remaining"], Is.EqualTo(2));
            Assert.That(Load(Enemy).transform.GetChild(0).localPosition, Is.EqualTo(new Vector3(0, 2, 0)));
            Assert.That(other.transform.GetChild(0).localPosition, Is.EqualTo(new Vector3(0, 2, 0)));
            Assert.That(instance.transform.GetChild(0).localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That(Overrides("/Enemy").Select(o => (string)o["property"]), Is.EquivalentTo(new[] { "m_LocalPosition.x", "m_LocalPosition.z" }));

            Revert(id);

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(IdsOf(Overrides("/Enemy")), Is.EquivalentTo(IdsOf(overrides)), "The instance has its override again.");
            Assert.That(instance.transform.GetChild(0).localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That(other.transform.GetChild(0).localPosition, Is.EqualTo(Vector3.zero));
            AssetDatabase.SaveAssets();
            Assert.That(Bytes(Enemy), Is.EqualTo(before), "Nothing of the reverted change waits to be saved.");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void All_kinds_of_overrides_are_applied_or_reverted_and_the_undo_brings_them_back(bool apply)
        {
            // Not saved: its objects have no GlobalObjectId.
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(Load(Enemy));
            var other = (GameObject)PrefabUtility.InstantiatePrefab(Load(Enemy));
            Rename(other, "Other");
            MakeEveryOverride();
            var before = Bytes(Enemy);
            var overrides = Overrides("/Enemy");
            Assert.That(overrides.Select(o => (string)o["kind"]).Distinct(), Is.EquivalentTo(new[]
            {
                "property", "addedComponent", "removedComponent", "addedObject", "removedObject"
            }));
            Assert.That(overrides.Where(o => (string)o["kind"] == "addedComponent").Select(o => (string)o["component"]), Is.EquivalentTo(new[]
            {
                "UnityEngine.Rigidbody", "UnityAiBridge.Tests.Components.NeedsBody"
            }));
            Assert.That(overrides.Where(o => ((string)o["kind"]).EndsWith("Object")).Select(o => (string)o["name"]), Is.EquivalentTo(new[] { "Hat", "Leg" }));
            var shape = Shape(instance);
            var plain = Shape(other);

            var id = Ok(apply ? "apply_prefab_overrides" : "revert_prefab_overrides", new { instance = "/Enemy" }, out var data);

            Assert.That(data["done"].Count(), Is.EqualTo(overrides.Count));
            Assert.That((int)data["remaining"], Is.Zero);
            Assert.That(Overrides("/Enemy"), Is.Empty);
            Assert.That(Shape(instance), Is.EqualTo(apply ? shape : plain));
            Assert.That(Shape(other), Is.EqualTo(apply ? shape : plain));
            Assert.That(Bytes(Enemy) == before, Is.EqualTo(!apply));
            if (apply)
            {
                var hat = Load(Enemy).transform.Find("Hat").gameObject;
                Assert.That(Load(Enemy).GetComponentInChildren<PropertyProbe>().friend, Is.SameAs(hat), "A reference to what was applied with it.");
            }

            Revert(id);

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(Shape(instance), Is.EqualTo(shape));
            Assert.That(Shape(other), Is.EqualTo(plain));
            Assert.That(IdsOf(Overrides("/Enemy")), Is.EquivalentTo(IdsOf(overrides)));
        }

        [Test]
        public void Nested_override_needs_a_target()
        {
            var room = MakeRoom();
            PrefabUtility.InstantiatePrefab(Load(room));
            Ok("set_component_property", new { target = "/Room/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 5 } }, out _);
            var enemyBefore = Bytes(Enemy);
            var roomBefore = Bytes(room);
            var overrides = Overrides("/Room");
            Assert.That(overrides.Single()["targets"].Select(t => (string)t), Is.EqualTo(new[] { room, Enemy }));

            var error = Fails("apply_prefab_overrides", new { instance = "/Room" }, ToolErrorCodes.InvalidArguments, "several prefabs");
            Assert.That(error.Message, Does.Contain(room).And.Contain(Enemy));
            Assert.That(error.Hint, Does.Contain("targetAsset"));
            SaveAndDestroy(new GameObject("Tree"), Folder + "/Tree.prefab");
            Fails("apply_prefab_overrides", new { instance = "/Room", targetAsset = Folder + "/Tree.prefab" }, ToolErrorCodes.InvalidArguments, "not from there");
            Fails("get_prefab_overrides", new { instance = "/Room/Enemy" }, ToolErrorCodes.InvalidArguments, "part of the prefab instance");
            Assert.That((Bytes(Enemy), Bytes(room)), Is.EqualTo((enemyBefore, roomBefore)));

            var outer = Ok("apply_prefab_overrides", new { instance = "/Room", targetAsset = room }, out _);
            Assert.That(Bytes(Enemy), Is.EqualTo(enemyBefore));
            Assert.That(Load(room).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Assert.That(Overrides("/Room"), Is.Empty);
            Revert(outer);
            Assert.That(Bytes(room), Is.EqualTo(roomBefore));
            Assert.That(IdsOf(Overrides("/Room")), Is.EqualTo(IdsOf(overrides)));

            var inner = Ok("apply_prefab_overrides", new { instance = "/Room", overrideIds = IdsOf(overrides), targetAsset = Enemy }, out _);
            Assert.That(Load(Enemy).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Assert.That(Load(room).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Assert.That(Overrides("/Room"), Is.Empty);
            Revert(inner);
            Assert.That((Bytes(Enemy), Bytes(room)), Is.EqualTo((enemyBefore, roomBefore)));
            Assert.That(IdsOf(Overrides("/Room")), Is.EqualTo(IdsOf(overrides)));
        }

        [Test]
        public void Applying_to_the_inner_prefab_restores_the_outer_one_too()
        {
            var room = MakeRoom();
            Ok("set_component_property", new { target = room + "#/Room/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 3 } }, out _);
            PrefabUtility.InstantiatePrefab(Load(room));
            Ok("set_component_property", new { target = "/Room/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 5 } }, out _);
            var before = (Bytes(Enemy), Bytes(room));

            var id = Ok("apply_prefab_overrides", new { instance = "/Room", targetAsset = Enemy }, out var data);

            Assert.That(data["changedAssets"].Select(a => (string)a), Is.EquivalentTo(new[] { room, Enemy }));
            Assert.That(Overrides(room + "#/Room/Enemy").Count, Is.Zero, "Unity has taken the override out of the outer prefab.");
            Assert.That(Load(room).GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(5));
            Revert(id);
            Assert.That((Bytes(Enemy), Bytes(room)), Is.EqualTo(before));
        }

        [Test]
        public void Model_cannot_be_changed_but_has_variants()
        {
            var model = Folder + "/Cube.obj";
            LogAssert.ignoreFailingMessages = true;
            File.WriteAllText(model, "o Box\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvn 0 0 1\nf 1//1 2//1 3//1\n");
            AssetDatabase.ImportAsset(model);
            PrefabUtility.InstantiatePrefab(Load(model));
            Ok("set_transform", new { target = "/Cube", layer = "UI" }, out _);
            var child = Load(model).transform.childCount > 0 ? "/" + Load(model).transform.GetChild(0).name : "";

            Assert.That(Overrides("/Cube").Single()["targets"], Is.Empty);
            Fails("apply_prefab_overrides", new { instance = "/Cube" }, ToolErrorCodes.PrefabImmutable, model);
            Fails("apply_prefab_overrides", new { instance = "/Cube", targetAsset = model }, ToolErrorCodes.PrefabImmutable, model);
            var error = Fails("set_transform", new { target = model + "#/Cube" + child, position = new { x = 1, y = 0, z = 0 } }, ToolErrorCodes.PrefabImmutable, model);
            Assert.That(error.Hint, Does.Contain("create_prefab_variant"));

            Ok("create_prefab_variant", new { @base = model, path = Folder + "/Box.prefab" }, out var data);
            Assert.That((string)data["variantOf"], Is.EqualTo(model));
            Ok("set_transform", new { target = Folder + "/Box.prefab#/Box" + child, scale = new { x = 2, y = 2, z = 2 } }, out _);
            Assert.That(Overrides(Folder + "/Box.prefab#/Box"), Is.Not.Empty);
            Fails("apply_prefab_overrides", new { instance = Folder + "/Box.prefab#/Box" }, ToolErrorCodes.PrefabImmutable, model);
            PrefabUtility.InstantiatePrefab(Load(Folder + "/Box.prefab"));
            Ok("set_transform", new { target = "/Box" + child, scale = new { x = 5, y = 5, z = 5 } }, out _);
            Ok("apply_prefab_overrides", new { instance = "/Box" }, out _);
            Assert.That(Load(Folder + "/Box.prefab").GetComponentsInChildren<Transform>().Last().localScale.x, Is.EqualTo(5), "Only one of the two files can be changed, so there is no question.");
        }

        [Test]
        public void Overrides_that_Unity_would_ask_about_are_refused()
        {
            PrefabUtility.InstantiatePrefab(Load(Enemy));
            new GameObject("Own", typeof(Rigidbody));
            Ok("set_component_property", new { target = "/Enemy/Arm", component = "PropertyProbe", properties = new { friend = "/Own", numbers = new[] { 0, 5 } } }, out _);
            Ok("add_component", new { target = "/Enemy/Arm", type = "NeedsBody" }, out _);
            var before = Bytes(Enemy);
            var overrides = Overrides("/Enemy");

            object With(string property) => new { instance = "/Enemy", overrideIds = new[] { IdOf(overrides, property) } };
            Fails("apply_prefab_overrides", With("friend"), ToolErrorCodes.InvalidArguments, "'Own'");
            Fails("apply_prefab_overrides", new { instance = "/Enemy" }, ToolErrorCodes.InvalidArguments, "'Own'");
            Fails("apply_prefab_overrides", With("numbers[1]"), ToolErrorCodes.InvalidArguments, "numbers.Array.size");
            var needs = overrides.Single(o => ((string)o["component"]).EndsWith("NeedsBody"));
            var body = overrides.Single(o => (string)o["component"] == "UnityEngine.Rigidbody");
            Fails("apply_prefab_overrides", new { instance = "/Enemy", overrideIds = new[] { needs["overrideId"] } }, ToolErrorCodes.InvalidArguments, "requires the added Rigidbody");
            Fails("revert_prefab_overrides", new { instance = "/Enemy", overrideIds = new[] { body["overrideId"] } }, ToolErrorCodes.InvalidArguments, "NeedsBody requires it");
            var unknown = Fails("revert_prefab_overrides", new { instance = "/Enemy", overrideIds = new[] { (string)body["overrideId"], "property:x:y" } }, ToolErrorCodes.InvalidArguments, "'property:x:y'");
            Assert.That(unknown.Hint, Does.Contain("get_prefab_overrides"));

            Assert.That(Bytes(Enemy), Is.EqualTo(before));
            Assert.That(IdsOf(Overrides("/Enemy")), Is.EqualTo(IdsOf(overrides)));
            Ok("apply_prefab_overrides", new { instance = "/Enemy", overrideIds = new[] { IdOf(overrides, "numbers[1]"), IdOf(overrides, "numbers.Array.size") } }, out _);
            Assert.That(Load(Enemy).GetComponentInChildren<PropertyProbe>().numbers, Is.EqualTo(new[] { 0, 5 }));
        }

        [Test]
        public void Instance_below_an_instance_of_the_same_prefab_has_its_own_overrides()
        {
            var outer = (GameObject)PrefabUtility.InstantiatePrefab(Load(Enemy));
            var inner = (GameObject)PrefabUtility.InstantiatePrefab(Load(Enemy), outer.transform);
            inner.name = "Inner";
            inner.transform.SetAsFirstSibling();
            Ok("set_component_property", new { target = "/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 5 } }, out _);
            Ok("set_component_property", new { target = "/Enemy/Inner/Arm", component = "PropertyProbe", properties = new { whole = 8 } }, out _);

            var changed = Overrides("/Enemy").Single(o => (string)o["kind"] == "property");
            Assert.That((int)changed["value"], Is.EqualTo(5));
            Assert.That((int)Overrides("/Enemy/Inner").Single()["value"], Is.EqualTo(8));
            Fails("apply_prefab_overrides", new { instance = "/Enemy" }, ToolErrorCodes.ToolFailed, "already part of target prefab");
        }

        [Test]
        public void Overrides_come_in_parts()
        {
            PrefabUtility.InstantiatePrefab(Load(Enemy));
            Ok("set_transform", new { target = "/Enemy/Arm", position = new { x = 1, y = 2, z = 3 } }, out _);

            Ok("get_prefab_overrides", new { instance = "/Enemy", limit = 2 }, out var first);
            Ok("get_prefab_overrides", new { instance = "/Enemy", limit = 2, cursor = first["nextCursor"] }, out var second);

            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That(first["overrides"].Concat(second["overrides"]).Select(o => (string)o["overrideId"]).Distinct().Count(), Is.EqualTo(3));
            Assert.That(second["nextCursor"], Is.Null);
        }

        // ----- helpers -----

        // Through the tools, as an agent does it.
        private void MakeEveryOverride()
        {
            Ok("create_game_object", new { name = "Hat", parent = "/Enemy", components = new[] { "Light" } }, out _);
            Ok("set_component_property", new { target = "/Enemy/Arm", component = "PropertyProbe", properties = new { whole = 5, numbers = new[] { 7, 8 }, friend = "/Enemy/Hat" } }, out _);
            Ok("add_component", new { target = "/Enemy/Arm", type = "NeedsBody" }, out _);
            Ok("remove_component", new { target = "/Enemy/Arm", component = "BoxCollider" }, out _);
            // No tool deletes a part of an instance.
            Undo.DestroyObjectImmediate(GameObject.Find("/Enemy/Leg"));
        }

        // Without a record Unity would take the name of the prefab again when the prefab changes.
        private static void Rename(GameObject instance, string name)
        {
            instance.name = name;
            PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
        }

        private static string Shape(GameObject root)
        {
            return string.Join("; ", root.GetComponentsInChildren<Transform>(true).Skip(1).OrderBy(t => t.name).Select(t =>
            {
                var probe = t.GetComponent<PropertyProbe>();
                return t.name + ": " + string.Join(",", t.GetComponents<Component>().Select(c => c.GetType().Name).OrderBy(n => n))
                       + (probe == null ? "" : $" {probe.whole} [{string.Join(",", probe.numbers)}] {(probe.friend == null ? "none" : probe.friend.name)} {(probe.friend != null && probe.friend.transform.IsChildOf(root.transform))}");
            }));
        }

        private static string MakeRoom()
        {
            var room = new GameObject("Room");
            PrefabUtility.InstantiatePrefab(Load(Enemy), room.transform);
            SaveAndDestroy(room, Folder + "/Room.prefab");
            return Folder + "/Room.prefab";
        }

        private static void SaveAndDestroy(GameObject source, string path)
        {
            Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null);
            Object.DestroyImmediate(source);
        }

        private static GameObject PlaceInSavedScene(string prefab)
        {
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(Load(prefab));
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Scene.unity"), Is.True);
            Undo.ClearAll();
            return instance;
        }

        private static GameObject Load(string path)
        {
            return AssetDatabase.LoadAssetAtPath<GameObject>(path);
        }

        private static string Bytes(string path)
        {
            return Convert.ToBase64String(File.ReadAllBytes(path)) + Convert.ToBase64String(File.ReadAllBytes(path + ".meta"));
        }

        private List<JToken> Overrides(string instance)
        {
            Ok("get_prefab_overrides", new { instance }, out var data);
            Assert.That((int)data["total"], Is.EqualTo(data["overrides"].Count()));
            return data["overrides"].ToList();
        }

        private static List<string> IdsOf(List<JToken> overrides)
        {
            return overrides.Select(o => (string)o["overrideId"]).ToList();
        }

        private static string IdOf(List<JToken> overrides, string property)
        {
            return (string)overrides.Single(o => (string)o["property"] == property)["overrideId"];
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(4);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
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
    }
}
