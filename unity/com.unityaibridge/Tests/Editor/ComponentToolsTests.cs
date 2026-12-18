using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    public class ComponentToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.components";

        private static readonly string[] Names =
        {
            "get_components", "add_component", "remove_component", "get_component_properties", "set_component_property"
        };

        private ObjectResolver _objects;
        private TypeResolver _types;
        private ToolContext _context;
        private GameObject _go;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _objects = new ObjectResolver("0123456789abcdef");
            _types = new TypeResolver();
            _context = new ToolContext("r1", _objects, new PropertyAccessor(_objects, _types), _types, null, null, default);
            _go = new GameObject("Box");
            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        [Test]
        public void All_component_tools_are_registered_with_the_right_access()
        {
            var registry = ToolRegistry.Build(Candidates());
            foreach (var name in Names)
            {
                Assert.That(registry.TryGet(name, out var tool), Is.True, name);
                Assert.That(tool.Access, Is.EqualTo(name.StartsWith("get_") ? AccessLevel.ReadOnly : AccessLevel.SceneWrite), name);
                Assert.That(tool.ToDescriptor().Destructive, Is.EqualTo(name == "remove_component"), name);
            }
        }

        // ----- names of classes -----

        [Test]
        public void Types_are_found_by_short_full_and_nested_names()
        {
            Assert.That(_types.Resolve("boxcollider", typeof(Component)), Is.EqualTo(typeof(BoxCollider)));
            Assert.That(_types.Resolve("UnityEngine.BoxCollider", typeof(Component)), Is.EqualTo(typeof(BoxCollider)));
            Assert.That(_types.Resolve("Collider", typeof(Component)), Is.EqualTo(typeof(Collider)));
            Assert.That(_types.Resolve("Component", typeof(Component)), Is.EqualTo(typeof(Component)));
            Assert.That(_types.Resolve("UnityAiBridge.Tests.Components.Second.Twin.Nested", typeof(Component)), Is.EqualTo(typeof(UnityAiBridge.Tests.Components.Second.Twin.Nested)));
            Assert.That(_types.Resolve("UnityEngine.BoxCollider, UnityEngine.PhysicsModule", typeof(Component)), Is.EqualTo(typeof(BoxCollider)));
            Assert.That(_types.Resolve("Circle", typeof(IShape)), Is.EqualTo(typeof(Circle)));
        }

        [Test]
        public void Ambiguous_and_unknown_types_are_refused_with_advice()
        {
            var twins = Assert.Throws<ToolException>(() => _types.Resolve("Twin", typeof(Component)));
            var typo = Assert.Throws<ToolException>(() => _types.Resolve("BoxColider", typeof(Component)));
            var foreign = Assert.Throws<ToolException>(() => _types.Resolve("System.String", typeof(Component)));

            Assert.That(twins.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(twins.Message, Does.Contain("Components.First.Twin").And.Contain("Components.Second.Twin"));
            Assert.That(typo.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(typo.Hint, Does.Contain("BoxCollider"));
            Assert.That(foreign.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => _types.Resolve(" ", typeof(Component))).Message, Does.Contain("empty"));
        }

        // ----- get_components -----

        [Test]
        public void Components_are_listed_with_ids_types_and_switches()
        {
            var collider = _go.AddComponent<BoxCollider>();
            collider.enabled = false;
            _go.AddComponent<PropertyProbe>();

            var list = ComponentTools.GetComponents(_context, "/Box");

            Assert.That(list.Total, Is.EqualTo(3));
            Assert.That(list.Components.Select(c => c.Type), Is.EqualTo(new[]
            {
                "UnityEngine.Transform", "UnityEngine.BoxCollider", typeof(PropertyProbe).FullName
            }));
            Assert.That(list.Components.Select(c => c.Enabled), Is.EqualTo(new bool?[] { null, false, true }));
            Assert.That(_objects.Resolve<Component>(list.Components[1].Id), Is.SameAs(collider));

            var part = ComponentTools.GetComponents(_context, "/Box", limit: 2);
            Assert.That(part.Components.Count, Is.EqualTo(2));
            Assert.That(ComponentTools.GetComponents(_context, "/Box", limit: 2, cursor: part.NextCursor).Components.Single().Type,
                Is.EqualTo(typeof(PropertyProbe).FullName));
        }

        // ----- add_component -----

        [Test]
        public void Added_component_comes_with_what_it_requires()
        {
            var result = ComponentTools.AddComponent(_context, "/Box", "NeedsBody");

            Assert.That(_objects.Resolve<Component>(result.Added.Id), Is.InstanceOf<NeedsBody>());
            Assert.That(result.AlsoAdded.Single().Type, Is.EqualTo("UnityEngine.Rigidbody"));
            Assert.That(_go.GetComponent<Rigidbody>() != null, Is.True);
            Assert.That(_go.scene.isDirty, Is.True);
        }

        [Test]
        public void Component_that_cannot_be_added_is_refused_with_the_reason()
        {
            _go.AddComponent<OnlyOne>();

            var twins = Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, "/Box", "Twin"));
            var isAbstract = Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, "/Box", "AbstractProbe"));
            var second = Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, "/Box", "OnlyOne"));
            var derived = Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, "/Box", "OnlyOneChild"));

            Assert.That(twins.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(isAbstract.Hint, Does.Contain("ConcreteProbe"));
            Assert.That(second.Message, Does.Contain("already has OnlyOne"));
            Assert.That(derived.Message, Does.Contain("already has OnlyOne"));
            Assert.That(_go.GetComponents<Component>().Length, Is.EqualTo(2));
        }

        [TestCase("Rigidbody")]
        [TestCase("MeshRenderer")]
        public void Refusal_of_unity_itself_is_passed_on(string type)
        {
            // A built-in class that allows one component per object without an attribute that tells so.
            ComponentTools.AddComponent(_context, "/Box", type);

            ToolException error;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                error = Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, "/Box", type));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("already added"));
            Assert.That(_go.GetComponents(_types.Resolve(type, typeof(Component))).Length, Is.EqualTo(1));
        }

        [Test]
        public void Adding_can_be_undone()
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            ComponentTools.AddComponent(_context, "/Box", "NeedsBody");

            Undo.RevertAllDownToGroup(group);

            Assert.That(_go.GetComponents<Component>().Length, Is.EqualTo(1));
        }

        // ----- remove_component -----

        [Test]
        public void Required_component_is_not_removed_and_the_one_that_needs_it_is_named()
        {
            var needs = _go.AddComponent<NeedsBody>();

            var error = Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box", "Rigidbody"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain("NeedsBody").And.Contain(_objects.GetId(needs)));
            Assert.That(_go.GetComponent<Rigidbody>() != null, Is.True);

            ComponentTools.RemoveComponent(_context, _objects.GetId(needs));
            ComponentTools.RemoveComponent(_context, "/Box", "Rigidbody");
            Assert.That(_go.GetComponents<Component>().Length, Is.EqualTo(1));
        }

        [Test]
        public void Built_in_requirement_blocks_the_removal_too()
        {
            _go.AddComponent<HingeJoint>();

            var error = Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box", "Rigidbody"));

            Assert.That(error.Message, Does.Contain("HingeJoint"));
        }

        [Test]
        public void Removal_is_refused_for_the_transform_and_unclear_targets()
        {
            _go.AddComponent<BoxCollider>();
            _go.AddComponent<BoxCollider>();

            Assert.That(Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box", "Transform")).Hint,
                Does.Contain("delete_game_object"));
            Assert.That(Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box")).Hint, Does.Contain("BoxCollider"));
            Assert.That(Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box", "Light")).Code,
                Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, "/Box", "BoxCollider")).Code,
                Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(
                Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, _objects.GetId(_go.transform), "Light")).Message,
                Does.Contain("not a Light"));
        }

        [Test]
        public void Removal_can_be_undone()
        {
            _go.AddComponent<Rigidbody>().mass = 5;
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();

            var result = ComponentTools.RemoveComponent(_context, "/Box", "Rigidbody");
            Assert.That(result.Removed.Type, Is.EqualTo("UnityEngine.Rigidbody"));
            Assert.That(_go.GetComponent<Rigidbody>() == null, Is.True);
            Undo.RevertAllDownToGroup(group);

            Assert.That(_go.GetComponent<Rigidbody>().mass, Is.EqualTo(5));
        }

        // ----- properties -----

        [Test]
        public void Properties_are_read_as_a_whole_and_by_path()
        {
            var body = _go.AddComponent<Rigidbody>();

            var all = ComponentTools.GetComponentProperties(_context, "/Box", "Rigidbody");
            var mass = ComponentTools.GetComponentProperties(_context, _objects.GetId(body), path: "m_Mass");

            Assert.That((string)all["id"], Is.EqualTo(_objects.GetId(body)));
            Assert.That((float)all["value"]["m_Mass"], Is.EqualTo(1));
            Assert.That((float)mass["value"], Is.EqualTo(1));
            Assert.That((string)mass["type"], Is.EqualTo("float"));
            Assert.That(Assert.Throws<ToolException>(() => ComponentTools.GetComponentProperties(_context, "/Box", "Rigidbody", depth: 11)).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Setting_gives_the_values_before_and_after()
        {
            _go.AddComponent<PropertyProbe>();

            var result = ComponentTools.SetComponentProperty(
                _context, "/Box", new Dictionary<string, JToken> { ["whole"] = 5000, ["stats.health"] = 50, ["friend"] = "/Box" }, "PropertyProbe");
            var json = ToolJson.ToToken(result);

            Assert.That((int)json["changes"]["whole"]["before"], Is.EqualTo(1));
            Assert.That((int)json["changes"]["whole"]["after"], Is.EqualTo(1000), "OnValidate has corrected the value.");
            Assert.That((int)json["changes"]["stats.health"]["after"], Is.EqualTo(50));
            Assert.That(json["changes"]["friend"]["before"]?.Type, Is.EqualTo(JTokenType.Null), "Nothing was there, and that is said.");
            Assert.That((string)json["changes"]["friend"]["after"]["name"], Is.EqualTo("Box"));
        }

        [Test]
        public void All_paths_are_checked_before_anything_is_written()
        {
            var probe = _go.AddComponent<PropertyProbe>();

            var error = Assert.Throws<ToolException>(() => ComponentTools.SetComponentProperty(
                _context, _objects.GetId(probe), new Dictionary<string, JToken> { ["whole"] = 5, ["reel"] = 1, ["stats.none"] = 1 }));

            Assert.That(error.Message, Does.Contain("'reel'").And.Contain("'stats.none'").And.Contain("Nothing was changed"));
            Assert.That(error.Hint, Does.Contain("real"));
            Assert.That(probe.whole, Is.EqualTo(1));
            Assert.Throws<ToolException>(() => ComponentTools.SetComponentProperty(_context, _objects.GetId(probe), new Dictionary<string, JToken>()));
        }

        [Test]
        public void Component_of_a_prefab_asset_is_read_but_changed_only_in_an_instance()
        {
            const string path = "Assets/AiBridgeComponentTest.prefab";
            _go.AddComponent<Rigidbody>();
            var prefab = PrefabUtility.SaveAsPrefabAsset(_go, path);
            try
            {
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                instance.name = "Instance";
                var values = new Dictionary<string, JToken> { ["m_Mass"] = 9 };

                Assert.That((float)ComponentTools.GetComponentProperties(_context, path, "Rigidbody", "m_Mass")["value"], Is.EqualTo(1));
                Assert.That(Assert.Throws<ToolException>(() => ComponentTools.SetComponentProperty(_context, path, values, "Rigidbody")).Message,
                    Does.Contain("is an asset"));
                Assert.Throws<ToolException>(() => ComponentTools.AddComponent(_context, path, "BoxCollider"));
                Assert.Throws<ToolException>(() => ComponentTools.RemoveComponent(_context, path, "Rigidbody"));

                ComponentTools.SetComponentProperty(_context, "/Instance", values, "Rigidbody");

                Assert.That(prefab.GetComponent<Rigidbody>().mass, Is.EqualTo(1));
                Assert.That(PrefabUtility.GetPropertyModifications(instance).Any(m => m.propertyPath == "m_Mass" && m.value == "9"), Is.True);
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        // ----- through the bridge -----

        [Test]
        public async Task Set_component_property_called_with_json_arguments()
        {
            var probe = _go.AddComponent<PropertyProbe>();
            probe.friend = _go;
            var invoker = new ToolInvoker(ToolRegistry.Build(Candidates()), new AccessPolicy(PrefsKey));
            var args = JObject.Parse(
                "{'target':'/Box','component':'PropertyProbe','properties':{'friend':null,'shape':{'$type':'Circle','radius':3},'items':[{'name':'a'}]}}");

            var call = invoker.Prepare("set_component_property", args);
            var message = ResultMessages.Success("r1", call.Tool.Access, call.Tool.UsesUndo, false, await invoker.InvokeAsync(call, _context));

            Assert.That(message.Ok, Is.True);
            Assert.That(probe.friend == null, Is.True);
            Assert.That(((Circle)probe.shape).radius, Is.EqualTo(3));
            Assert.That((string)message.Data["changes"]["shape"]["after"]["$type"], Is.EqualTo(typeof(Circle).FullName));
        }

        [Test]
        public void Dispatcher_gives_the_tools_their_services_and_undoes_a_failed_one()
        {
            using (var harness = new DispatcherHarness(PrefsKey, Candidates()))
            {
                harness.Enqueue("r1", "add_component", new JObject { ["target"] = "/Box", ["type"] = "PropertyProbe" });
                harness.Enqueue("r2", "set_component_property", JObject.Parse("{'target':'/Box','component':'PropertyProbe','properties':{'whole':7}}"));
                harness.Enqueue("r3", "set_component_property", JObject.Parse("{'target':'/Box','component':'PropertyProbe','properties':{'whole':8,'flag':3}}"));
                harness.Update(6);

                Assert.That(harness.Results.Select(r => r.Ok), Is.EqualTo(new[] { true, true, false }), harness.Results.Last().Error?.Message);
                Assert.That(harness.Results[2].Error.Message, Does.Contain("'flag'"));
                Assert.That(_go.GetComponent<PropertyProbe>().whole, Is.EqualTo(7));
            }
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ComponentTools))
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }
    }
}
