using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// Success criteria of the plan "assets, prefabs, scripts" that no other test proves through the real dispatcher:
    /// a prefab change seen by every instance, open_scene with unsaved changes in the three modes, and an undone delete
    /// that brings back the references of a saved scene. The other criteria: AssetEditToolsTests (move keeps the guid,
    /// ASSET_IN_USE lists the places, undo of a delete keeps the guid) and ScriptCompilationTests (script, attach after a real reload).
    /// </summary>
    public class SuccessCriteriaTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.criteria";
        private const string Folder = "Assets/AiBridgeCriteriaTests";
        private const string Enemy = Folder + "/Enemy.prefab";
        private const string ProbeId = Enemy + "#/Enemy/Arm#UnityAiBridge.Tests.Components.PropertyProbe";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeCriteriaTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.Module.Assembly.GetName().Name == "UnityAiBridge.Tools")
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))));
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
            ReferenceIndex.Invalidate();
        }

        [Test]
        public void Property_changed_inside_a_prefab_is_seen_by_all_instances_and_no_scene_becomes_dirty()
        {
            var enemy = new GameObject("Enemy");
            new GameObject("Arm", typeof(PropertyProbe)).transform.SetParent(enemy.transform, false);
            Assert.That(PrefabUtility.SaveAsPrefabAsset(enemy, Enemy), Is.Not.Null);
            UnityEngine.Object.DestroyImmediate(enemy);
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(Enemy);
            var first = (GameObject)PrefabUtility.InstantiatePrefab(asset);
            var second = (GameObject)PrefabUtility.InstantiatePrefab(asset);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Scene.unity"), Is.True);
            Undo.ClearAll();

            var id = Ok("set_component_property", new { target = ProbeId, properties = new { whole = 9 } });

            Assert.That(first.GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(9));
            Assert.That(second.GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(9));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(PrefabUtility.GetObjectOverrides(first), Is.Empty, "A change of the asset is not an override of an instance.");

            Revert(id);
            Assert.That(second.GetComponentInChildren<PropertyProbe>().whole, Is.EqualTo(1));
        }

        [Test]
        public void Open_scene_with_unsaved_changes_ends_in_each_mode_without_waiting_for_anybody()
        {
            var other = Folder + "/Other.unity";
            var current = Folder + "/Current.unity";
            EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), other);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.SaveScene(scene, current);

            new GameObject("Unsaved");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            var error = Call("open_scene", new { path = other }).Error;
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.SceneDirty), error.Message);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(current));
            Assert.That(GameObject.Find("Unsaved"), Is.Not.Null);

            Ok("open_scene", new { path = other, unsaved = "save" });
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(other));
            EditorSceneManager.OpenScene(current);
            Assert.That(GameObject.Find("Unsaved"), Is.Not.Null, "The scene was saved before it was closed.");

            new GameObject("Gone");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Ok("open_scene", new { path = other, unsaved = "discard" });
            EditorSceneManager.OpenScene(current);
            Assert.That(GameObject.Find("Gone"), Is.Null);
            Assert.That(GameObject.Find("Unsaved"), Is.Not.Null);
        }

        [Test]
        public void Undone_delete_of_a_material_brings_back_the_guid_and_the_references_of_a_saved_scene()
        {
            var material = Folder + "/Wood.mat";
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), material);
            var guid = AssetDatabase.AssetPathToGUID(material);
            var scenePath = Folder + "/Level.unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Wall").AddComponent<MeshRenderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(material);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var refused = Call("delete_assets", new { assets = new[] { material } }).Error;
            Assert.That(refused.Code, Is.EqualTo(ToolErrorCodes.AssetInUse), refused.Message);
            Assert.That(refused.Message, Does.Contain(scenePath));

            var id = Ok("delete_assets", new { assets = new[] { material }, force = true });
            Assert.That(AssetDatabase.AssetPathExists(material), Is.False);
            Revert(id);

            Assert.That(AssetDatabase.AssetPathToGUID(material, AssetPathToGUIDOptions.OnlyExistingAssets), Is.EqualTo(guid));
            EditorSceneManager.OpenScene(scenePath);
            var used = GameObject.Find("Wall").GetComponent<MeshRenderer>().sharedMaterial;
            Assert.That(AssetDatabase.GetAssetPath(used), Is.EqualTo(material), "The scene refers to the restored asset again.");
            Assert.That(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(used)), Is.EqualTo(guid));
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(4);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            return result.RequestId;
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }
    }
}
