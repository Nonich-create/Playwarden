using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// What the tools change in an instance of a prefab. Unity writes only its overrides into the scene, so a change
    /// that is not recorded as one looks right until the scene is opened again.
    /// </summary>
    [Category("Slow")]
    public class PrefabInstanceTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.prefabs";
        private const string Folder = "Assets/AiBridgePrefabTests";
        private const string ScenePath = Folder + "/Scene.unity";

        private static readonly object[][] Changes =
        {
            new object[] { "{'position':{'x':1,'y':2,'z':3}}", "m_LocalPosition.y" },
            new object[] { "{'position':{'x':1,'y':2,'z':3},'space':'World'}", "m_LocalPosition.y" },
            new object[] { "{'rotation':{'x':0,'y':90,'z':0}}", "m_LocalRotation.y" },
            new object[] { "{'scale':{'x':1,'y':2,'z':3}}", "m_LocalScale.y" },
            new object[] { "{'name':'Branch'}", "m_Name" },
            new object[] { "{'tag':'Player'}", "m_TagString" },
            new object[] { "{'layer':'UI'}", "m_Layer" },
            new object[] { "{'active':false}", "m_IsActive" }
        };

        private DispatcherHarness _bridge;
        private int _requests;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (!AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.CreateFolder("Assets", "AiBridgePrefabTests");
            }

            var source = new GameObject("Tree");
            var part = new GameObject("Part", typeof(BoxCollider), typeof(PropertyProbe));
            part.transform.SetParent(source.transform, false);
            var prefab = PrefabUtility.SaveAsPrefabAsset(source, Folder + "/Tree.prefab");
            Object.DestroyImmediate(source);
            PrefabUtility.InstantiatePrefab(prefab);
            new GameObject("Garden").transform.position = new Vector3(10, 0, 0);
            Assert.That(EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), ScenePath), Is.True);

            _bridge = new DispatcherHarness(PrefsKey, TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.Module.Assembly.GetName().Name == "UnityAiBridge.Tools")
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));
            _requests = 0;
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [TestCaseSource(nameof(Changes))]
        public void Change_of_a_part_is_saved_as_an_override(string change, string property)
        {
            var before = Describe("/Tree/Part");
            var args = JObject.Parse(change);
            args["target"] = "/Tree/Part";

            Do("set_transform", args);

            var path = args["name"] == null ? "/Tree/Part" : "/Tree/" + (string)args["name"];
            var after = Describe(path);
            Assert.That(after, Is.Not.EqualTo(before));
            // Right after the command, not first when the scene is saved: a change of the prefab would wipe it until then.
            Assert.That(PartOverrides(), Does.Contain(property));
            SaveAndReopen();
            Assert.That(Describe(path), Is.EqualTo(after));
            Assert.That(PartOverrides(), Does.Contain(property));
        }

        [Test]
        public void Changes_stay_when_the_prefab_itself_is_changed_before_the_scene_is_saved()
        {
            Do("set_transform", JObject.Parse("{'target':'/Tree/Part','position':{'x':1,'y':2,'z':3},'layer':'UI'}"));
            Do("set_component_property", JObject.Parse("{'target':'/Tree/Part','component':'PropertyProbe','properties':{'whole':5}}"));
            Do("add_component", JObject.Parse("{'target':'/Tree/Part','type':'Light'}"));
            var contents = PrefabUtility.LoadPrefabContents(Folder + "/Tree.prefab");
            contents.transform.GetChild(0).localScale = Vector3.one * 3;
            PrefabUtility.SaveAsPrefabAsset(contents, Folder + "/Tree.prefab");
            PrefabUtility.UnloadPrefabContents(contents);

            foreach (var reopened in new[] { false, true })
            {
                if (reopened)
                {
                    SaveAndReopen();
                }

                Assert.That(Part().transform.localScale, Is.EqualTo(Vector3.one * 3), "The prefab has reached its instance.");
                Assert.That(Part().transform.localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
                Assert.That(Part().layer, Is.EqualTo(LayerMask.NameToLayer("UI")));
                Assert.That(Part().GetComponent<PropertyProbe>().whole, Is.EqualTo(5));
                Assert.That(Part().GetComponent<Light>() != null, Is.True);
            }
        }

        [TestCaseSource(nameof(Changes))]
        public void Undone_change_of_a_part_leaves_no_override(string change, string property)
        {
            var before = Describe("/Tree/Part");
            var args = JObject.Parse(change);
            args["target"] = "/Tree/Part";
            var requestId = Do("set_transform", args);

            Revert(requestId);

            Assert.That(Describe("/Tree/Part"), Is.EqualTo(before));
            SaveAndReopen();
            Assert.That(Describe("/Tree/Part"), Is.EqualTo(before));
            Assert.That(PartOverrides(), Does.Not.Contain(property));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Whole_instance_is_moved_renamed_and_put_below_another_object(bool undo)
        {
            var before = Describe("/Tree");
            var requestId = Do("set_transform", JObject.Parse(
                "{'target':'/Tree','parent':'/Garden','position':{'x':1,'y':2,'z':3},'scale':{'x':2,'y':2,'z':2},'name':'Oak','layer':'UI','active':false}"));
            var after = Describe("/Garden/Oak");
            if (undo)
            {
                Revert(requestId);
            }

            SaveAndReopen();

            Assert.That(undo ? Describe("/Tree") : Describe("/Garden/Oak"), Is.EqualTo(undo ? before : after));
            Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(GameObject.Find("/Garden").scene.GetRootGameObjects()
                .SelectMany(r => r.GetComponentsInChildren<Transform>(true)).Single(t => t.name == (undo ? "Tree" : "Oak")).gameObject), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Properties_of_a_component_are_saved_as_overrides(bool undo)
        {
            var requestId = Do("set_component_property", JObject.Parse(
                "{'target':'/Tree/Part','component':'PropertyProbe','properties':{'whole':5,'numbers':[7,8],'friend':'/Garden'}}"));
            if (undo)
            {
                Revert(requestId);
            }

            Assert.That(PartOverrides().Contains("whole"), Is.EqualTo(!undo));
            SaveAndReopen();

            var probe = Part().GetComponent<PropertyProbe>();
            Assert.That(probe.whole, Is.EqualTo(undo ? 1 : 5));
            Assert.That(probe.numbers, Is.EqualTo(undo ? new int[0] : new[] { 7, 8 }));
            Assert.That(probe.friend, undo ? Is.Null : Is.EqualTo(GameObject.Find("/Garden")));
            Assert.That(PartOverrides().Contains("whole"), Is.EqualTo(!undo));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Component_is_added_to_a_part(bool undo)
        {
            var requestId = Do("add_component", JObject.Parse("{'target':'/Tree/Part','type':'Rigidbody'}"));
            if (undo)
            {
                Revert(requestId);
            }
            else
            {
                Do("set_component_property", JObject.Parse("{'target':'/Tree/Part','component':'Rigidbody','properties':{'m_Mass':4}}"));
            }

            SaveAndReopen();

            Assert.That(Part().TryGetComponent<Rigidbody>(out var body), Is.EqualTo(!undo));
            Assert.That(PrefabUtility.GetAddedComponents(Root()).Count, Is.EqualTo(undo ? 0 : 1));
            if (!undo)
            {
                Assert.That(body.mass, Is.EqualTo(4));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Component_is_removed_from_a_part(bool undo)
        {
            var requestId = Do("remove_component", JObject.Parse("{'target':'/Tree/Part','component':'BoxCollider'}"));
            if (undo)
            {
                Revert(requestId);
            }

            SaveAndReopen();

            Assert.That(Part().TryGetComponent<BoxCollider>(out _), Is.EqualTo(undo));
            Assert.That(PrefabUtility.GetRemovedComponents(Root()).Count, Is.EqualTo(undo ? 0 : 1));
        }

        [Test]
        public void Object_is_added_below_a_part_and_changed()
        {
            Do("create_game_object", JObject.Parse("{'name':'Apple','parent':'/Tree/Part','position':{'x':0,'y':1,'z':0}}"));
            Do("set_transform", JObject.Parse("{'target':'/Tree/Part/Apple','position':{'x':0,'y':5,'z':0},'tag':'Player'}"));
            var after = Describe("/Tree/Part/Apple");

            SaveAndReopen();

            Assert.That(Describe("/Tree/Part/Apple"), Is.EqualTo(after));
            Assert.That(after, Does.Contain("Player"));
            Assert.That(PrefabUtility.GetAddedGameObjects(Root()).Count, Is.EqualTo(1));
        }

        [TestCase("'parent':'/Garden'")]
        [TestCase("'unparent':true")]
        public void Part_cannot_leave_its_instance_and_nothing_else_is_changed(string move)
        {
            var before = Describe("/Tree/Part");

            var result = Call("set_transform", JObject.Parse("{'target':'/Tree/Part','name':'Moved','position':{'x':9,'y':9,'z':9}," + move + "}"));

            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments));
            Assert.That(result.Error.Message, Does.Contain("part of a prefab instance").And.Contain("'/Tree/Part'"));
            Assert.That(result.Error.Hint, Does.Contain("unpack"));
            Assert.That(Describe("/Tree/Part"), Is.EqualTo(before));
            Assert.That(PartOverrides(), Is.Empty);
        }

        private ResultMessage Call(string tool, JObject args)
        {
            var requestId = "r" + ++_requests;
            _bridge.Enqueue(requestId, tool, args);
            _bridge.Update(2);
            return _bridge.Results.Single(r => r.RequestId == requestId);
        }

        private string Do(string tool, JObject args)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return result.RequestId;
        }

        private void Revert(string requestId)
        {
            Undo.RevertAllDownToGroup(_bridge.Entry(requestId).UndoGroup.Value);
        }

        // What get_game_object tells, without the ids: they change when the scene is opened again.
        private string Describe(string path)
        {
            var result = Call("get_game_object", new JObject { ["target"] = path });
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            foreach (var id in result.Data.SelectTokens("$..*").OfType<JValue>().Where(v => v.Path.EndsWith("id") || v.Path.EndsWith("Id")).ToList())
            {
                id.Value = "";
            }

            return result.Data.ToString();
        }

        private static void SaveAndReopen()
        {
            Assert.That(EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene()), Is.True);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.OpenScene(ScenePath);
        }

        private static GameObject Root()
        {
            return GameObject.Find("/Tree");
        }

        private static GameObject Part()
        {
            return Root().transform.GetChild(0).gameObject;
        }

        // Unity always keeps the name and the place of the root, so only the part counts.
        private static string[] PartOverrides()
        {
            return PrefabUtility.GetPropertyModifications(Root())
                .Where(m => (m.target is Component component ? component.gameObject : m.target).name == "Part")
                .Select(m => m.propertyPath).ToArray();
        }
    }
}
