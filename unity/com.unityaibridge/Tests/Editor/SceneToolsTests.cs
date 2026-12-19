using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NUnit.Framework.Constraints;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Utils;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    public class SceneToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.scene";
        private const string Folder = "Assets/AiBridgeTests";
        private const string SessionA = "0123456789abcdef0123456789abcdef";
        private const string SessionB = "fedcba9876543210fedcba9876543210";

        private static readonly string[] SceneToolNames =
        {
            "get_project_info", "get_scene_hierarchy", "get_game_object", "find_game_objects",
            "create_game_object", "delete_game_object", "set_transform", "save_scene"
        };

        private ObjectResolver _objects;
        private FileBackupService _backups;
        private string _backupDirectory;
        private ToolContext _context;
        private ToolRegistry _registry;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _objects = new ObjectResolver(SessionA);
            _backupDirectory = Path.Combine(Path.GetTempPath(), "UnityAiBridgeTests-" + Path.GetRandomFileName());
            _backups = new FileBackupService(Path.GetDirectoryName(Application.dataPath), _backupDirectory);
            _context = new ToolContext("r1", _objects, null, new TypeResolver(), _backups.For("r1"), null, default);
            _registry = BuildRegistry();
            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.DeleteAsset(Folder);
            }

            if (Directory.Exists(_backupDirectory))
            {
                Directory.Delete(_backupDirectory, true);
            }

            EditorPrefs.DeleteKey(PrefsKey);
            Undo.ClearAll();
        }

        // ----- the tools are there -----

        [Test]
        public void All_scene_tools_are_registered_with_the_right_access()
        {
            foreach (var name in SceneToolNames)
            {
                Assert.That(_registry.TryGet(name, out var tool), Is.True, name);
                Assert.That(tool.Category, Is.EqualTo("Scene"), name);
            }

            var readOnly = new[] { "get_project_info", "get_scene_hierarchy", "get_game_object", "find_game_objects" };
            foreach (var name in SceneToolNames)
            {
                _registry.TryGet(name, out var tool);
                Assert.That(tool.Access == AccessLevel.ReadOnly, Is.EqualTo(readOnly.Contains(name)), name);
            }

            _registry.TryGet("delete_game_object", out var delete);
            Assert.That(delete.ToDescriptor().Destructive, Is.True);
        }

        [Test]
        public void Save_scene_is_refused_in_Play_Mode()
        {
            _registry.TryGet("save_scene", out var tool);

            var error = Assert.Throws<ToolException>(() => ToolInvoker.CheckMode(tool, true));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
        }

        [Test]
        public void Tool_context_of_the_dispatcher_resolves_objects()
        {
            var go = new GameObject("Probe");
            var tools = new[] { ToolTestHelper.Candidate(typeof(ProbeMethods), nameof(ProbeMethods.Probe), new BridgeToolAttribute("probe", "t") { Access = AccessLevel.ReadOnly }) };
            using (var harness = new DispatcherHarness(PrefsKey, tools))
            {
                harness.Enqueue("r1", "probe", new JObject { ["target"] = "/Probe" });
                harness.Update(2);

                var result = harness.Results.Single();
                Assert.That(result.Ok, Is.True, result.Error?.Message);
                Assert.That((string)result.Data["id"], Does.StartWith(EditorSession.Id.Substring(0, 8)).And.EndsWith(":" + ((int)go.GetEntityId())));
            }
        }

        // ----- references -----

        [Test]
        public void Id_gives_the_same_object_back()
        {
            var go = new GameObject("Tree");

            var id = _objects.GetId(go);

            Assert.That(id, Does.StartWith("01234567:"));
            Assert.That(_objects.Resolve<GameObject>(id), Is.SameAs(go));
            Assert.That(_objects.Resolve<Transform>(_objects.GetId(go.transform)), Is.SameAs(go.transform));
        }

        [Test]
        public void Id_of_an_earlier_session_is_refused_with_advice()
        {
            var go = new GameObject("Tree");
            var old = new ObjectResolver(SessionB).GetId(go);

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>(old));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(error.Message, Does.Contain("earlier run of the editor"));
            Assert.That(error.Hint, Does.Contain("find_game_objects"));
        }

        [Test]
        public void Deleted_object_is_not_found_by_its_id()
        {
            var go = new GameObject("Doomed");
            var id = _objects.GetId(go);
            Object.DestroyImmediate(go);

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>(id));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(error.Message, Does.Contain("does not exist any more"));
        }

        [Test]
        public void Objects_with_the_same_name_need_an_index()
        {
            var forest = new GameObject("Forest");
            var trees = Enumerable.Range(0, 3).Select(i => Child("Tree", forest.transform)).ToList();

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Forest/Tree"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(error.Hint, Does.Contain("/Forest/Tree[0]").And.Contain("/Forest/Tree[2]"));
            for (var i = 0; i < trees.Count; i++)
            {
                Assert.That(_objects.Resolve<GameObject>($"/Forest/Tree[{i}]"), Is.SameAs(trees[i]));
            }

            var missing = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Forest/Tree[3]"));
            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [Test]
        public void Paths_given_by_the_tools_lead_back_to_their_objects()
        {
            var forest = new GameObject("Forest");
            Child("Tree", forest.transform);
            var second = Child("Tree", forest.transform);
            Child("Leaf", second.transform);
            Child("Leaf", second.transform);
            new GameObject("Forest");
            NewAdditiveScene();
            new GameObject("Forest");
            var hidden = new GameObject("Hidden");
            Child("Child", hidden.transform);
            hidden.SetActive(false);

            var all = SceneAccess.Loaded().SelectMany(s => s.GetRootGameObjects()).SelectMany(g => g.GetComponentsInChildren<Transform>(true)).ToList();

            Assert.That(all.Count, Is.EqualTo(9));
            foreach (var t in all)
            {
                var path = ScenePaths.Of(t);
                Assert.That(_objects.Resolve<GameObject>(path), Is.SameAs(t.gameObject), path);
            }
        }

        [Test]
        public void Name_that_ends_like_an_index_gets_its_own_index()
        {
            var first = new GameObject("Enemy");
            var second = new GameObject("Enemy");
            var third = new GameObject("Enemy[1]");

            Assert.That(ScenePaths.Of(third.transform), Is.EqualTo("/Enemy[1][0]"));
            Assert.That(SceneTools.GetSceneHierarchy(_context).Nodes.Last().Path, Is.EqualTo("/Enemy[1][0]"));
            Assert.That(_objects.Resolve<GameObject>("/Enemy[1][0]"), Is.SameAs(third));
            Assert.That(_objects.Resolve<GameObject>("/Enemy[0]"), Is.SameAs(first));

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Enemy[1]"));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(error.Message, Does.Contain("two ways"));
            Assert.That(error.Hint, Does.Contain("/Enemy[1][0] (named 'Enemy[1]'").And.Contain(_objects.GetId(second) + " (named 'Enemy'"));
            Assert.That(error.Hint, Does.Not.Contain("/Enemy[1] "), "This path is the ambiguous one.");

            Object.DestroyImmediate(second);
            Assert.That(_objects.Resolve<GameObject>("/Enemy[1]"), Is.SameAs(third), "Nothing else can be meant now.");
            new GameObject("Enemy[1]");
            error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Enemy[1]"));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(error.Hint, Does.Contain("/Enemy[1][0]").And.Contain("/Enemy[1][1]"));
        }

        [Test]
        public void Path_of_an_object_with_a_strange_name_never_leads_to_another_object()
        {
            string[] names =
            {
                "A", "A", "A[0]", "A[1]", "A[1]", "A[1][0]", "A[7]", "A[99999999999]", "A[]", "A[x]", "[0]", "[0]", "", " ", "A ", " A", "A\n", "A[0]\n",
                "A[0] ", "A/B", "A/B", "/", "/A", "A/", "A/B[0]", "01234567:1", "Assets", ".."
            };
            void Fill(Transform parent, int depth)
            {
                foreach (var name in names)
                {
                    var go = new GameObject(name);
                    go.transform.SetParent(parent, false);
                    if (depth > 0 && name.Length < 5)
                    {
                        Fill(go.transform, depth - 1);
                    }
                }
            }

            Child("B", new GameObject("A").transform);
            Fill(null, 1);
            NewAdditiveScene();
            Fill(null, 0);
            var nodes = new List<HierarchyNode>();
            string cursor = null;
            do
            {
                var part = SceneTools.GetSceneHierarchy(_context, depth: 5, limit: 500, cursor: cursor);
                nodes.AddRange(part.Nodes);
                cursor = part.NextCursor;
            }
            while (cursor != null);

            Assert.That(nodes.Count, Is.GreaterThan(500));
            var exact = 0;
            foreach (var node in nodes)
            {
                var go = _objects.Resolve<GameObject>(node.Id);
                var isReachable = go.GetComponentsInParent<Transform>(true).All(t => !t.name.Contains("/"));
                Assert.That(node.Path != null, Is.EqualTo(isReachable), node.Name);
                Assert.That(ScenePaths.Of(go.transform), Is.EqualTo(node.Path));
                if (node.Path == null)
                {
                    continue;
                }

                try
                {
                    Assert.That(_objects.Resolve<GameObject>(node.Path), Is.SameAs(go), node.Path);
                    exact++;
                }
                catch (ToolException e)
                {
                    Assert.That(e.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject), node.Path);
                }
            }

            Assert.That(exact, Is.GreaterThan(200), "Most of the others have '/' in a name or could be meant in two ways.");
        }

        [Test]
        public void Spaces_of_a_name_belong_to_its_path()
        {
            var plain = new GameObject("Tree");
            var spaced = new GameObject("Tree ");

            Assert.That(_objects.Resolve<GameObject>("/Tree "), Is.SameAs(spaced));
            Assert.That(_objects.Resolve<GameObject>(" /Tree"), Is.SameAs(plain));
        }

        [Test]
        public void Object_with_a_slash_in_its_name_is_reached_only_by_its_id()
        {
            var slashed = new GameObject("Walls/Left");
            var below = Child("Brick", slashed.transform);

            Assert.That(GameObjectTools.GetGameObject(_context, _objects.GetId(slashed)).Path, Is.Null);
            Assert.That(ToolJson.ToToken(SceneTools.FindGameObjects(_context, "Brick").Objects.Single())["path"], Is.Null);
            foreach (var path in new[] { "/Walls/Left", "/Walls/Left/Brick", "/Walls/Left[0]" })
            {
                var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>(path));
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound), path);
                Assert.That(error.Hint, Does.Contain(_objects.GetId(slashed)).And.Contain("id"), path);
            }

            // Also when a part of the path leads somewhere.
            var walls = new GameObject("Walls");
            var wrong = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Walls/Left"));
            Assert.That(wrong.Hint, Does.Contain(_objects.GetId(slashed)));
            var left = Child("Left", walls.transform);
            Assert.That(_objects.Resolve<GameObject>("/Walls/Left"), Is.SameAs(left));
            Assert.That(ScenePaths.Of(below.transform), Is.Null);
        }

        [Test]
        public void Object_of_a_prefab_asset_has_no_scene_path()
        {
            SavePrefab("Tree", true);
            new GameObject("Tree");

            var nodes = SceneTools.GetSceneHierarchy(_context, root: Folder + "/Tree.prefab").Nodes;

            Assert.That(nodes.Select(n => n.Name), Is.EqualTo(new[] { "Tree", "Part" }));
            Assert.That(nodes.Select(n => n.Path), Is.All.Null);
        }

        [Test]
        public void Root_of_the_same_name_in_two_open_scenes_is_ambiguous()
        {
            var first = new GameObject("Main");
            NewAdditiveScene();
            var second = new GameObject("Main");
            Assert.That(second.scene, Is.Not.EqualTo(first.scene));

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Main"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(error.Hint, Does.Contain("/Main[1]").And.Contain("scene"));
            Assert.That(_objects.Resolve<GameObject>("/Main[0]"), Is.SameAs(first));
            Assert.That(_objects.Resolve<GameObject>("/Main[1]"), Is.SameAs(second));
        }

        [Test]
        public void Inactive_root_and_its_children_are_found_by_path()
        {
            var hidden = new GameObject("Hidden");
            var child = Child("Child", hidden.transform);
            hidden.SetActive(false);

            Assert.That(_objects.Resolve<GameObject>("/Hidden/Child"), Is.SameAs(child));
        }

        [Test]
        public void Asset_and_global_id_references_work()
        {
            var prefab = SavePrefab("Tree");
            var global = GlobalObjectId.GetGlobalObjectIdSlow(prefab).ToString();

            Assert.That(_objects.Resolve<GameObject>(Folder + "/Tree.prefab"), Is.SameAs(prefab));
            Assert.That(_objects.Resolve<GameObject>(global), Is.SameAs(prefab));
            var wrongType = Assert.Throws<ToolException>(() => _objects.Resolve<Component>(Folder + "/Tree.prefab"));
            Assert.That(wrongType.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            var missing = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>(Folder + "/Nothing.prefab"));
            Assert.That(missing.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [TestCase("")]
        [TestCase("Tree")]
        [TestCase("/")]
        [TestCase("/Tree//Leaf")]
        [TestCase("01234567:abc")]
        [TestCase("GlobalObjectId_V1-garbage")]
        public void Malformed_reference_is_an_argument_error(string reference)
        {
            new GameObject("Tree");

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>(reference));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Unknown_name_comes_with_a_suggestion()
        {
            new GameObject("Forest");

            var error = Assert.Throws<ToolException>(() => _objects.Resolve<GameObject>("/Forrest"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(error.Hint, Does.Contain("Forest"));
        }

        // ----- get_scene_hierarchy -----

        [Test]
        public void Hierarchy_cuts_at_the_depth_and_counts_what_is_hidden()
        {
            var root = new GameObject("Root");
            var one = Child("One", root.transform);
            Child("Two", root.transform);
            Child("Grand1", one.transform);
            Child("Grand2", one.transform);

            var result = SceneTools.GetSceneHierarchy(_context, depth: 1);

            Assert.That(result.Nodes.Select(n => n.Path), Is.EqualTo(new[] { "/Root", "/Root/One", "/Root/Two" }));
            Assert.That(result.Nodes.Select(n => n.Depth), Is.EqualTo(new[] { 0, 1, 1 }));
            Assert.That(result.Nodes[0].HiddenDescendants, Is.Null);
            Assert.That(result.Nodes[1].HiddenDescendants, Is.EqualTo(2));
            Assert.That(result.Nodes[2].HiddenDescendants, Is.Null);
            Assert.That(SceneTools.GetSceneHierarchy(_context, depth: 0).Nodes.Single().HiddenDescendants, Is.EqualTo(4));
            Assert.That(SceneTools.GetSceneHierarchy(_context, depth: 2).Total, Is.EqualTo(5));
        }

        [Test]
        public void Hierarchy_starts_at_a_given_object_and_shows_the_fields_asked_for()
        {
            var root = new GameObject("Root") { tag = "Player", layer = 5 };
            var child = Child("Child", root.transform);
            child.transform.localPosition = new Vector3(1, 2, 3);
            child.AddComponent<BoxCollider>();

            var result = SceneTools.GetSceneHierarchy(
                _context, root: "/Root/Child", fields: new[] { "components", "transform", "tag", "layer" });

            var node = result.Nodes.Single();
            Assert.That(node.Components, Is.EqualTo(new[] { "BoxCollider" }));
            Assert.That(node.Transform.Position, Near(new Vector3(1, 2, 3)));
            Assert.That(node.Tag, Is.EqualTo("Untagged"));
            Assert.That(node.Layer, Is.EqualTo("Default"));
            Assert.That(result.Scenes, Is.Null);
            var plain = ToolJson.ToToken(SceneTools.GetSceneHierarchy(_context, root: "/Root").Nodes[0]);
            Assert.That(plain["tag"], Is.Null, "Fields that were not asked for are left out.");
            Assert.That(plain["components"], Is.Null);
        }

        [Test]
        public void Hierarchy_is_given_in_parts()
        {
            for (var i = 0; i < 5; i++)
            {
                new GameObject("Root" + i);
            }

            var first = SceneTools.GetSceneHierarchy(_context, limit: 2);
            var second = SceneTools.GetSceneHierarchy(_context, limit: 2, cursor: first.NextCursor);
            var third = SceneTools.GetSceneHierarchy(_context, limit: 2, cursor: second.NextCursor);

            Assert.That(first.Total, Is.EqualTo(5));
            Assert.That(first.NextCursor, Is.EqualTo("2"));
            Assert.That(second.NextCursor, Is.EqualTo("4"));
            Assert.That(third.NextCursor, Is.Null);
            Assert.That(first.Nodes.Concat(second.Nodes).Concat(third.Nodes).Select(n => n.Name),
                Is.EqualTo(new[] { "Root0", "Root1", "Root2", "Root3", "Root4" }));
        }

        [Test]
        public void Hierarchy_of_two_scenes_lists_both_and_can_be_limited_to_one()
        {
            new GameObject("A");
            NewAdditiveScene();
            new GameObject("B");

            var all = SceneTools.GetSceneHierarchy(_context);
            var second = SceneTools.GetSceneHierarchy(_context, scene: "#1");
            var byName = SceneTools.GetSceneHierarchy(_context, scene: "untitled");

            Assert.That(all.Scenes.Count, Is.EqualTo(2));
            Assert.That(all.Nodes.Select(n => n.Name), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(all.Nodes.Select(n => n.Scene), Is.EqualTo(new[] { "Base", "Untitled" }));
            Assert.That(second.Nodes.Select(n => n.Name), Is.EqualTo(new[] { "B" }));
            Assert.That(byName.Nodes.Select(n => n.Name), Is.EqualTo(new[] { "B" }));
            var unknown = Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, scene: "Nowhere"));
            Assert.That(unknown.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
        }

        [Test]
        public void Hierarchy_marks_an_object_that_is_off_only_through_its_parent()
        {
            var hidden = new GameObject("Hidden");
            Child("Child", hidden.transform);
            hidden.SetActive(false);

            var nodes = SceneTools.GetSceneHierarchy(_context).Nodes;

            Assert.That(nodes[0].Active, Is.False);
            Assert.That(nodes[0].ActiveInHierarchy, Is.Null);
            Assert.That(nodes[1].Active, Is.True);
            Assert.That(nodes[1].ActiveInHierarchy, Is.False);
        }

        [Test]
        public void Hierarchy_refuses_bad_arguments()
        {
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, fields: new[] { "mass" })).Hint,
                Does.Contain("components"));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, depth: -1)).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, limit: 0)).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, limit: 501)).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.GetSceneHierarchy(_context, cursor: "x")).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        // ----- find_game_objects -----

        [Test]
        public void Find_searches_inactive_objects_and_filters_by_activity()
        {
            var hidden = new GameObject("Hidden");
            Child("Child", hidden.transform);
            Child("Child", null);
            hidden.SetActive(false);

            var any = SceneTools.FindGameObjects(_context, name: "child");
            var onlyActive = SceneTools.FindGameObjects(_context, name: "child", active: true);
            var onlyInactive = SceneTools.FindGameObjects(_context, name: "child", active: false);

            Assert.That(any.Total, Is.EqualTo(2));
            Assert.That(onlyActive.Objects.Single().Path, Is.EqualTo("/Child"));
            Assert.That(onlyInactive.Objects.Single().Path, Is.EqualTo("/Hidden/Child"));
            Assert.That(onlyInactive.Objects.Single().ActiveInHierarchy, Is.False);
        }

        [Test]
        public void Find_compares_names_as_asked()
        {
            new GameObject("Tree");
            new GameObject("Tree (1)");
            new GameObject("Bush");

            Assert.That(SceneTools.FindGameObjects(_context, name: "tree").Total, Is.EqualTo(2));
            Assert.That(SceneTools.FindGameObjects(_context, name: "Tree", nameMatch: NameMatch.Exact).Total, Is.EqualTo(1));
            Assert.That(SceneTools.FindGameObjects(_context, name: "tree", nameMatch: NameMatch.Exact).Total, Is.EqualTo(0));
            Assert.That(SceneTools.FindGameObjects(_context, name: "^(Tree|Bush)$", nameMatch: NameMatch.Regex).Total, Is.EqualTo(2));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.FindGameObjects(_context, name: "(", nameMatch: NameMatch.Regex)).Code,
                Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Find_filters_by_tag_layer_and_component()
        {
            var a = new GameObject("A") { tag = "Player", layer = 5 };
            a.AddComponent<BoxCollider>();
            var b = new GameObject("B") { tag = "Player" };
            b.AddComponent<SphereCollider>();
            new GameObject("C");

            Assert.That(SceneTools.FindGameObjects(_context, tag: "Player").Total, Is.EqualTo(2));
            Assert.That(SceneTools.FindGameObjects(_context, layer: "UI").Objects.Single().Name, Is.EqualTo("A"));
            Assert.That(SceneTools.FindGameObjects(_context, layer: "5").Objects.Single().Name, Is.EqualTo("A"));
            Assert.That(SceneTools.FindGameObjects(_context, component: "BoxCollider").Objects.Single().Name, Is.EqualTo("A"));
            Assert.That(SceneTools.FindGameObjects(_context, component: "collider").Total, Is.EqualTo(2), "A base class counts.");
            Assert.That(SceneTools.FindGameObjects(_context, tag: "Player", component: "SphereCollider").Objects.Single().Name, Is.EqualTo("B"));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.FindGameObjects(_context, tag: "Nope")).Message, Does.Contain("no tag"));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.FindGameObjects(_context, layer: "Nope")).Message, Does.Contain("no layer"));
            Assert.That(Assert.Throws<ToolException>(() => SceneTools.FindGameObjects(_context, component: "Nope")).Message, Does.Contain("no component type"));
        }

        [Test]
        public void Find_is_given_in_parts_and_can_start_below_an_object()
        {
            var root = new GameObject("Root");
            for (var i = 0; i < 4; i++)
            {
                Child("Leaf", root.transform);
            }

            new GameObject("Leaf");

            var part = SceneTools.FindGameObjects(_context, name: "Leaf", root: "/Root", limit: 3);
            var rest = SceneTools.FindGameObjects(_context, name: "Leaf", root: "/Root", limit: 3, cursor: part.NextCursor);

            Assert.That(part.Total, Is.EqualTo(4));
            Assert.That(part.Objects.Select(o => o.Path), Is.EqualTo(new[] { "/Root/Leaf[0]", "/Root/Leaf[1]", "/Root/Leaf[2]" }));
            Assert.That(rest.Objects.Single().Path, Is.EqualTo("/Root/Leaf[3]"));
            Assert.That(rest.NextCursor, Is.Null);
            Assert.That(SceneTools.FindGameObjects(_context, name: "Leaf").Total, Is.EqualTo(5));
        }

        // ----- get_game_object -----

        [Test]
        public void Get_game_object_describes_the_object()
        {
            var root = new GameObject("Root");
            var go = Child("Cube", root.transform);
            go.AddComponent<BoxCollider>();
            go.transform.localPosition = new Vector3(1, 2, 3);
            root.transform.position = new Vector3(10, 0, 0);
            Child("Kid", go.transform);

            var info = GameObjectTools.GetGameObject(_context, _objects.GetId(go));

            Assert.That(info.Path, Is.EqualTo("/Root/Cube"));
            Assert.That(info.ParentId, Is.EqualTo(_objects.GetId(root)));
            Assert.That(info.Transform.LocalPosition, Near(new Vector3(1, 2, 3)));
            Assert.That(info.Transform.WorldPosition, Near(new Vector3(11, 2, 3)));
            Assert.That(info.Components.Single().Type, Is.EqualTo("BoxCollider"));
            Assert.That(_objects.Resolve<Component>(info.Components.Single().Id), Is.SameAs(go.GetComponent<BoxCollider>()));
            Assert.That(info.Children.Single().Name, Is.EqualTo("Kid"));
            Assert.That(info.ChildCount, Is.EqualTo(1));
        }

        [Test]
        public void Get_game_object_reads_a_prefab_asset_but_changing_it_is_refused()
        {
            var prefab = SavePrefab("Tree");

            var info = GameObjectTools.GetGameObject(_context, Folder + "/Tree.prefab");

            Assert.That(info.AssetPath, Is.EqualTo(Folder + "/Tree.prefab"));
            Assert.That(info.Path, Is.Null);
            Assert.That(info.Scene, Is.Null);
            var error = Assert.Throws<ToolException>(() => GameObjectTools.SetTransform(_context, Folder + "/Tree.prefab", name: "x"));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(prefab.name, Is.EqualTo("Tree"));
        }

        // ----- create_game_object -----

        [Test]
        public void Create_makes_an_empty_object_in_the_active_scene()
        {
            var info = GameObjectTools.CreateGameObject(_context);

            Assert.That(info.Name, Is.EqualTo("GameObject"));
            Assert.That(info.Path, Is.EqualTo("/GameObject"));
            Assert.That(info.Components, Is.Empty);
            Assert.That(info.Active, Is.True);
            Assert.That(_objects.Resolve<GameObject>(info.Id).scene, Is.EqualTo(SceneManager.GetActiveScene()));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
        }

        [Test]
        public void Create_makes_a_primitive_with_a_parent_transform_and_components()
        {
            var parent = new GameObject("Parent");
            parent.transform.position = new Vector3(10, 0, 0);

            var info = GameObjectTools.CreateGameObject(
                _context,
                primitive: PrimitiveType.Cube,
                parent: "/Parent",
                position: new Vector3(1, 2, 3),
                rotation: new Vector3(0, 90, 0),
                scale: new Vector3(2, 2, 2),
                components: new[] { "rigidbody" },
                tag: "Player",
                layer: "UI",
                active: false);

            var go = _objects.Resolve<GameObject>(info.Id);
            Assert.That(info.Name, Is.EqualTo("Cube"));
            Assert.That(info.Path, Is.EqualTo("/Parent/Cube"));
            Assert.That(go.transform.parent, Is.SameAs(parent.transform));
            Assert.That(go.transform.localPosition, Near(new Vector3(1, 2, 3)));
            Assert.That(info.Transform.WorldPosition, Near(new Vector3(11, 2, 3)));
            Assert.That(go.transform.localEulerAngles.y, Is.EqualTo(90).Within(0.01));
            Assert.That(go.transform.localScale, Near(new Vector3(2, 2, 2)));
            Assert.That(info.Components.Select(c => c.Type), Is.EquivalentTo(new[] { "BoxCollider", "MeshFilter", "MeshRenderer", "Rigidbody" }));
            Assert.That(info.Tag, Is.EqualTo("Player"));
            Assert.That(info.Layer, Is.EqualTo("UI"));
            Assert.That(info.Active, Is.False);
        }

        [Test]
        public void Create_in_world_space_and_in_another_scene()
        {
            new GameObject("Parent").transform.position = new Vector3(10, 0, 0);
            var second = NewAdditiveScene();
            SceneManager.SetActiveScene(SceneManager.GetSceneAt(0));

            var child = GameObjectTools.CreateGameObject(
                _context, name: "Child", parent: "/Parent", position: new Vector3(11, 0, 0), space: CoordinateSpace.World);
            var other = GameObjectTools.CreateGameObject(_context, name: "Other", scene: "#1");

            Assert.That(_objects.Resolve<GameObject>(child.Id).transform.localPosition.x, Is.EqualTo(1).Within(0.001));
            Assert.That(_objects.Resolve<GameObject>(other.Id).scene, Is.EqualTo(second));
        }

        [Test]
        public void Create_that_is_refused_leaves_nothing_behind()
        {
            var before = SceneTools.GetSceneHierarchy(_context).Total;

            var unknownComponent = Assert.Throws<ToolException>(() => GameObjectTools.CreateGameObject(_context, components: new[] { "NoSuchThing" }));
            var unknownParent = Assert.Throws<ToolException>(() => GameObjectTools.CreateGameObject(_context, parent: "/Nowhere"));
            var unknownTag = Assert.Throws<ToolException>(() => GameObjectTools.CreateGameObject(_context, tag: "Nope"));

            Assert.That(unknownComponent.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(unknownParent.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(unknownTag.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(SceneTools.GetSceneHierarchy(_context).Total, Is.EqualTo(before));
        }

        [Test]
        public void Create_refuses_a_parent_from_another_scene_than_the_given_one()
        {
            new GameObject("Parent");
            NewAdditiveScene();
            var scenes = SceneAccess.Loaded();

            var error = Assert.Throws<ToolException>(() => GameObjectTools.CreateGameObject(_context, name: "New", parent: "/Parent", scene: "#1"));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain("'/Parent'").And.Contain("not in the scene '#1'"));
            Assert.That(error.Hint, Does.Contain("Leave out 'scene'"));
            Assert.That(scenes.Sum(s => s.rootCount), Is.EqualTo(1), "Nothing is created.");
            Assert.That(GameObjectTools.CreateGameObject(_context, name: "New", parent: "/Parent", scene: "#0").Path, Is.EqualTo("/Parent/New"));
        }

        [Test]
        public void Component_that_unity_refuses_fails_the_tool_and_the_object_goes_with_the_undo()
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();

            // Unity says in the console why it refuses; the text is not what is tested.
            ToolException error;
            LogAssert.ignoreFailingMessages = true;
            try
            {
                error = Assert.Throws<ToolException>(() => GameObjectTools.CreateGameObject(_context, name: "Half", components: new[] { "Collider" }));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            Undo.RevertAllDownToGroup(group);

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(SceneTools.FindGameObjects(_context, name: "Half").Total, Is.EqualTo(0));
        }

        [Test]
        public void Create_can_be_undone()
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            GameObjectTools.CreateGameObject(_context, name: "Made", primitive: PrimitiveType.Sphere);
            Assert.That(SceneTools.FindGameObjects(_context, name: "Made").Total, Is.EqualTo(1));

            Undo.RevertAllDownToGroup(group);

            Assert.That(SceneTools.FindGameObjects(_context, name: "Made").Total, Is.EqualTo(0));
        }

        // ----- set_transform -----

        [Test]
        public void Set_transform_changes_only_what_is_given()
        {
            var go = new GameObject("Box");
            go.transform.position = new Vector3(1, 1, 1);
            go.transform.localScale = new Vector3(2, 2, 2);

            GameObjectTools.SetTransform(_context, "/Box", position: new Vector3(5, 6, 7));

            Assert.That(go.transform.localPosition, Near(new Vector3(5, 6, 7)));
            Assert.That(go.transform.localScale, Near(new Vector3(2, 2, 2)));
            Assert.That(go.transform.localRotation, Is.EqualTo(Quaternion.identity));
        }

        [Test]
        public void Set_transform_works_in_local_and_world_space()
        {
            var parent = new GameObject("Parent");
            parent.transform.position = new Vector3(10, 0, 0);
            parent.transform.localScale = new Vector3(2, 2, 2);
            var child = Child("Child", parent.transform);

            GameObjectTools.SetTransform(_context, "/Parent/Child", position: new Vector3(1, 0, 0));
            Assert.That(child.transform.position, Near(new Vector3(12, 0, 0)));

            GameObjectTools.SetTransform(
                _context, "/Parent/Child", position: new Vector3(20, 0, 0), scale: new Vector3(4, 4, 4), space: CoordinateSpace.World);
            Assert.That(child.transform.position, Near(new Vector3(20, 0, 0)));
            Assert.That(child.transform.localScale, Near(new Vector3(2, 2, 2)));
            Assert.That(child.transform.lossyScale, Near(new Vector3(4, 4, 4)));

            var info = GameObjectTools.SetTransform(_context, "/Parent/Child", rotation: new Vector3(0, 45, 0), space: CoordinateSpace.World);
            Assert.That(child.transform.eulerAngles.y, Is.EqualTo(45).Within(0.01));
            Assert.That(info.Transform.WorldRotation.y, Is.EqualTo(45).Within(0.01));
        }

        [Test]
        public void Set_transform_changes_parent_name_tag_layer_and_activity()
        {
            var parent = new GameObject("Parent");
            parent.transform.position = new Vector3(10, 0, 0);
            var go = new GameObject("Box");
            go.transform.position = new Vector3(3, 0, 0);

            var info = GameObjectTools.SetTransform(
                _context, "/Box", parent: "/Parent", name: "Crate", tag: "Player", layer: "UI", active: false);

            Assert.That(info.Path, Is.EqualTo("/Parent/Crate"));
            Assert.That(go.transform.position, Near(new Vector3(3, 0, 0)), "The object stays where it was.");
            Assert.That(go.transform.localPosition, Near(new Vector3(-7, 0, 0)));
            Assert.That(go.tag, Is.EqualTo("Player"));
            Assert.That(go.layer, Is.EqualTo(5));
            Assert.That(go.activeSelf, Is.False);

            var back = GameObjectTools.SetTransform(_context, "/Parent/Crate", unparent: true, active: true);
            Assert.That(back.Path, Is.EqualTo("/Crate"));
            Assert.That(back.ParentId, Is.Null);
            Assert.That(go.activeSelf, Is.True);
        }

        [Test]
        public void Set_transform_refuses_what_cannot_be_done_and_changes_nothing()
        {
            var parent = new GameObject("Parent");
            var child = Child("Child", parent.transform);

            var nothing = Assert.Throws<ToolException>(() => GameObjectTools.SetTransform(_context, "/Parent"));
            var cycle = Assert.Throws<ToolException>(() => GameObjectTools.SetTransform(_context, "/Parent", parent: "/Parent/Child", name: "X"));
            var both = Assert.Throws<ToolException>(() => GameObjectTools.SetTransform(_context, "/Parent", parent: "/Parent/Child", unparent: true));
            var tag = Assert.Throws<ToolException>(() => GameObjectTools.SetTransform(_context, "/Parent", name: "Y", tag: "Nope"));

            Assert.That(nothing.Message, Does.Contain("Nothing to change"));
            Assert.That(cycle.Message, Does.Contain("lies below it"));
            Assert.That(both.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(tag.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(parent.name, Is.EqualTo("Parent"));
            Assert.That(child.transform.parent, Is.SameAs(parent.transform));
        }

        [Test]
        public void Set_transform_can_be_undone()
        {
            var parent = new GameObject("Parent");
            var go = new GameObject("Box");
            go.transform.position = new Vector3(1, 2, 3);
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();

            GameObjectTools.SetTransform(
                _context, "/Box", position: new Vector3(9, 9, 9), parent: "/Parent", name: "Crate", active: false);
            Undo.RevertAllDownToGroup(group);

            Assert.That(go.name, Is.EqualTo("Box"));
            Assert.That(go.transform.parent, Is.Null);
            Assert.That(go.transform.position, Near(new Vector3(1, 2, 3)));
            Assert.That(go.activeSelf, Is.True);
            Assert.That(parent.transform.childCount, Is.EqualTo(0));
        }

        // ----- delete_game_object -----

        [Test]
        public void Delete_removes_the_object_with_everything_below_and_can_be_undone()
        {
            var root = new GameObject("Root");
            var child = Child("Child", root.transform);
            Child("Leaf", child.transform);
            var id = _objects.GetId(root);
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();

            var result = GameObjectTools.DeleteGameObject(_context, "/Root");

            Assert.That(result.Deleted.Id, Is.EqualTo(id));
            Assert.That(result.Deleted.Name, Is.EqualTo("Root"));
            Assert.That(result.DescendantCount, Is.EqualTo(2));
            Assert.That(SceneTools.GetSceneHierarchy(_context).Total, Is.EqualTo(0));
            Assert.That(Assert.Throws<ToolException>(() => GameObjectTools.GetGameObject(_context, id)).Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));

            Undo.RevertAllDownToGroup(group);

            Assert.That(SceneTools.GetSceneHierarchy(_context).Total, Is.EqualTo(3));
        }

        [Test]
        public void Delete_refuses_a_part_of_a_prefab_instance()
        {
            var prefab = SavePrefab("Tree", withChild: true);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);

            var part = Assert.Throws<ToolException>(() => GameObjectTools.DeleteGameObject(_context, "/Tree/Part"));
            var whole = GameObjectTools.DeleteGameObject(_context, "/Tree");

            Assert.That(part.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(part.Message, Does.Contain("prefab instance"));
            Assert.That(whole.DescendantCount, Is.EqualTo(1));
            Assert.That(instance == null, Is.True);
        }

        // ----- save_scene -----

        [Test]
        public void Save_scene_of_a_new_scene_needs_a_path_and_reports_the_new_file()
        {
            EnsureFolder();
            GameObjectTools.CreateGameObject(_context, name: "Saved");

            var noPath = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context));
            var result = SceneTools.SaveScene(_context, path: Folder + "/Forest.unity");

            Assert.That(noPath.Message, Does.Contain("never been saved"));
            Assert.That(result.Created, Is.True);
            Assert.That(result.WasDirty, Is.True);
            Assert.That(result.Scene, Is.EqualTo("Forest"));
            Assert.That(File.Exists(Path.Combine(ProjectRoot(), Folder, "Forest.unity")), Is.True);
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(Folder + "/Forest.unity"));
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False);
            Assert.That(_backups.GetChanges("r1").Select(c => (c.Path, c.Existed)), Is.EqualTo(new[] { (Folder + "/Forest.unity", false) }));
        }

        [Test]
        public void Save_scene_again_keeps_a_copy_of_the_file_and_finds_scenes_by_name()
        {
            EnsureFolder();
            SceneTools.SaveScene(_context, path: Folder + "/Forest.unity");
            var later = new ToolContext("r2", _objects, null, null, _backups.For("r2"), null, default);
            GameObjectTools.CreateGameObject(later, name: "Added");

            var result = SceneTools.SaveScene(later, scene: "Forest");

            Assert.That(result.Created, Is.False);
            Assert.That(result.Path, Is.EqualTo(Folder + "/Forest.unity"));
            var change = _backups.GetChanges("r2").Single();
            Assert.That(change.Existed, Is.True);
            Assert.That(SceneTools.GetSceneHierarchy(later, scene: Folder + "/Forest.unity").Nodes.Single().Name, Is.EqualTo("Added"));
        }

        [Test]
        public void Save_scene_over_the_file_of_another_open_scene_loses_nothing()
        {
            var file = Path.Combine(ProjectRoot(), Folder, "Base.unity");
            new GameObject("Theirs");
            NewAdditiveScene();
            new GameObject("Mine");
            var before = File.ReadAllText(file);
            LogAssert.Expect(LogType.Error, "Overwriting the same path as another open scene is not allowed.");

            var error = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, scene: "#1", path: Folder + "/Base.unity"));

            Assert.That(error.Message, Does.Contain("Base"));
            Assert.That(File.ReadAllText(file), Is.EqualTo(before));
            Assert.That(SceneAccess.Loaded().Select(s => s.path), Is.EqualTo(new[] { Folder + "/Base.unity", "" }));
            Assert.That(GameObject.Find("Theirs"), Is.Not.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Undo_of_save_scene_keeps_the_work_of_the_user_that_was_saved_with_it(bool existed)
        {
            EnsureFolder();
            var path = Folder + "/Forest.unity";
            var full = Path.Combine(ProjectRoot(), path);
            if (existed)
            {
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path), Is.True);
            }

            var before = existed ? File.ReadAllText(full) : null;
            new GameObject("Users");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            using var bridge = new DispatcherHarness(PrefsKey, Candidates("save_scene"), ProjectRoot());
            bridge.Enqueue("r1", "save_scene", new JObject { ["path"] = path });
            bridge.Update(3);
            Assert.That(bridge.Results.Single().Ok, Is.True, bridge.Results.Single().Error?.Message);

            // The file is the only place of that work now.
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var report = new OperationUndo(bridge.Store.Journal, bridge.Store.Files, bridge.Policy).Revert("r1", false, false);

            Assert.That(File.Exists(full) ? File.ReadAllText(full) : null, Is.EqualTo(before));
            Assert.That(report.ReplacedFiles.Single().Path, Is.EqualTo(path));
            Assert.That(File.ReadAllText(report.ReplacedFiles.Single().KeptIn), Does.Contain("m_Name: Users"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Scene_that_is_open_does_not_look_saved_after_the_undo_of_its_file(bool existed)
        {
            EnsureFolder();
            var path = Folder + "/Forest.unity";
            if (existed)
            {
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path), Is.True);
            }

            new GameObject("Users");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            using var bridge = new DispatcherHarness(PrefsKey, Candidates("save_scene"), ProjectRoot());
            bridge.Enqueue("r1", "save_scene", new JObject { ["path"] = path });
            bridge.Update(3);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.False, bridge.Results.Single().Error?.Message);

            new OperationUndo(bridge.Store.Journal, bridge.Store.Files, bridge.Policy).Revert("r1", false, false);
            AssetDatabase.Refresh();

            Assert.That(GameObject.Find("Users"), Is.Not.Null);
            Assert.That(SceneManager.GetActiveScene().isDirty, Is.True, "Unity asks before it closes the scene.");
        }

        [Test]
        public void Save_scene_without_unsaved_changes_leaves_no_copy_after_the_undo()
        {
            EnsureFolder();
            new GameObject("Saved");
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Forest.unity"), Is.True);
            SceneTools.SaveScene(_context, path: Folder + "/Other.unity");
            _backups.RecordOutcome("r1");
            var replaced = new List<ReplacedFile>();

            _backups.Restore("r1", replaced);

            Assert.That(replaced, Is.Empty, "Everything in it is in the first file too.");
        }

        [Test]
        public void Save_scene_does_not_write_over_a_read_only_file_or_into_a_package_of_another_place()
        {
            EnsureFolder();
            var path = Folder + "/Forest.unity";
            var full = Path.Combine(ProjectRoot(), path);
            Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), path), Is.True);
            GameObjectTools.CreateGameObject(_context, name: "Added");
            var before = File.ReadAllText(full);
            File.SetAttributes(full, FileAttributes.ReadOnly);
            try
            {
                var error = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context));
                Assert.That(error.Message, Does.Contain(path).And.Contain("read-only"));
                Assert.That(File.GetAttributes(full).HasFlag(FileAttributes.ReadOnly), Is.True);
                Assert.That(File.ReadAllText(full), Is.EqualTo(before));
            }
            finally
            {
                File.SetAttributes(full, FileAttributes.Normal);
            }

            var package = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, path: "Packages/com.unityaibridge/Forest.unity"));
            Assert.That(package.Message, Does.Contain("installed from another place"));
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(path));
            Assert.That(_backups.GetChanges("r1"), Is.Empty);
        }

        [Test]
        public void Save_scene_refuses_a_bad_path_and_saves_nothing()
        {
            EnsureFolder();
            GameObjectTools.CreateGameObject(_context);

            var outside = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, path: "Library/Forest.unity"));
            var parentFolder = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, path: Folder + "/../../Forest.unity"));
            var extension = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, path: Folder + "/Forest.txt"));
            var folder = Assert.Throws<ToolException>(() => SceneTools.SaveScene(_context, path: Folder + "/Missing/Forest.unity"));

            Assert.That(outside.Message, Does.Contain("cannot be changed through the bridge"));
            Assert.That(parentFolder.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(extension.Hint, Does.Contain(".unity"));
            Assert.That(folder.Message, Does.Contain("does not exist"));
            Assert.That(SceneManager.GetActiveScene().path, Is.Empty);
            Assert.That(Directory.GetFiles(Path.Combine(ProjectRoot(), Folder), "*.unity"), Is.Empty);
        }

        // ----- get_project_info -----

        [Test]
        public void Project_info_describes_the_project_and_lists_packages_on_request()
        {
            new GameObject("Root");

            var info = ProjectTools.GetProjectInfo();
            var withPackages = ProjectTools.GetProjectInfo(includePackages: true);

            Assert.That(info.UnityVersion, Is.EqualTo(Application.unityVersion));
            Assert.That(info.Name, Is.EqualTo("TestProject"));
            Assert.That(info.IsPlaying, Is.False);
            Assert.That(info.RenderPipeline, Is.Not.Empty);
            Assert.That(info.OpenScenes.Single().RootCount, Is.EqualTo(1));
            Assert.That(info.OpenScenes.Single().Active, Is.True);
            Assert.That(info.Packages, Is.Null);
            Assert.That(withPackages.Packages.Select(p => p.Name), Does.Contain("com.unity.test-framework"));
        }

        // ----- through the invoker, as an agent calls them -----

        [Test]
        public async Task Create_game_object_called_with_json_arguments()
        {
            var invoker = new ToolInvoker(_registry, new AccessPolicy(PrefsKey));
            var args = JObject.Parse("{'name':'Box','primitive':'Cube','position':{'x':1,'y':2,'z':3},'space':'World','components':['Rigidbody']}");

            var call = invoker.Prepare("create_game_object", args);
            var result = await invoker.InvokeAsync(call, _context);
            var message = ResultMessages.Success("r1", call.Tool.Access, call.Tool.UsesUndo, false, result);

            Assert.That(message.Ok, Is.True);
            Assert.That((string)message.Data["path"], Is.EqualTo("/Box"));
            Assert.That((float)message.Data["transform"]["worldPosition"]["y"], Is.EqualTo(2f));
            Assert.That(message.Data["parentId"], Is.Null, "Empty members are left out.");
            Assert.That(message.Persistent, Is.True);
        }

        [Test]
        public void Wrong_argument_of_a_scene_tool_gets_a_suggestion()
        {
            var invoker = new ToolInvoker(_registry, new AccessPolicy(PrefsKey));

            var error = Assert.Throws<ToolException>(() => invoker.Prepare("set_transform", new JObject { ["target"] = "/A", ["posiiton"] = new JObject() }));

            Assert.That(error.Hint, Does.Contain("position"));
        }

        // ----- helpers -----

        private static ToolRegistry BuildRegistry()
        {
            return ToolRegistry.Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.Module.Assembly.GetName().Name == "UnityAiBridge.Tools")
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))));
        }

        private static IEnumerable<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(string tool)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))))
                .Where(c => c.Item2.Name == tool);
        }

        private static GameObject Child(string name, Transform parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go;
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static EqualConstraint Near(Vector3 expected)
        {
            return Is.EqualTo(expected).Using(new Vector3EqualityComparer(0.001f));
        }

        private static Scene NewAdditiveScene()
        {
            // NewScene refuses to add to an untitled scene, so the first one is saved.
            if (SceneManager.GetActiveScene().path.Length == 0)
            {
                EnsureFolder();
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), Folder + "/Base.unity"), Is.True);
            }

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            return scene;
        }

        private static void EnsureFolder()
        {
            if (!AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.CreateFolder("Assets", "AiBridgeTests");
            }
        }

        private static GameObject SavePrefab(string name, bool withChild = false)
        {
            EnsureFolder();
            var source = new GameObject(name);
            if (withChild)
            {
                Child("Part", source.transform);
            }

            var prefab = PrefabUtility.SaveAsPrefabAsset(source, $"{Folder}/{name}.prefab");
            Object.DestroyImmediate(source);
            return prefab;
        }

        private static class ProbeMethods
        {
            public static ToolResult Probe(ToolContext context, string target)
            {
                return ToolResult.Ok(new { id = context.Objects.GetId(context.Objects.Resolve<GameObject>(target)) });
            }
        }
    }
}
