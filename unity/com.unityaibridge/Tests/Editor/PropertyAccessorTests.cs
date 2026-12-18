using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests
{
    public class PropertyAccessorTests
    {
        private const string Folder = "Assets/AiBridgePropertyTests";

        private ObjectResolver _objects;
        private PropertyAccessor _properties;
        private PropertyProbe _probe;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _objects = new ObjectResolver("0123456789abcdef");
            _properties = new PropertyAccessor(_objects, new TypeResolver());
            _probe = new GameObject("Probe").AddComponent<PropertyProbe>();
            Undo.ClearAll();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        // ----- reading -----

        [Test]
        public void Whole_object_is_read_with_the_types_of_its_fields()
        {
            var all = _properties.Read(_probe, "", 0);

            Assert.That((string)all["type"], Is.EqualTo(typeof(PropertyProbe).FullName));
            Assert.That((int)all["value"]["whole"], Is.EqualTo(1));
            Assert.That((string)all["types"]["whole"], Is.EqualTo("int"));
            Assert.That((string)all["types"]["flag"], Is.EqualTo("bool"));
            Assert.That((string)all["types"]["text"], Is.EqualTo("string"));
            Assert.That((string)all["types"]["real"], Is.EqualTo("float"));
            Assert.That((string)all["types"]["mood"], Is.EqualTo("enum: Calm | Angry | Sad"));
            Assert.That((string)all["types"]["material"], Is.EqualTo("reference to Material"));
            Assert.That((string)all["types"]["shape"], Does.Contain("IShape"));
            Assert.That((string)all["types"]["items"], Is.EqualTo("Item[]"));
            Assert.That((string)all["types"]["v3"], Is.EqualTo("Vector3"));
            Assert.That(all["value"]["m_Script"], Is.Null);
            Assert.That(all["value"]["hidden"], Is.Null, "Not shown by the Inspector.");
            Assert.That((int)_properties.Read(_probe, "hidden", 0)["value"], Is.EqualTo(7), "But there by its path.");
        }

        [Test]
        public void Depth_limits_nested_objects_and_names_what_is_left_out()
        {
            _probe.items.Add(new Item { name = "Sword" });

            var flat = _properties.Read(_probe, null, 0);
            var deeper = _properties.Read(_probe, null, 2);
            var direct = _properties.Read(_probe, "stats", 0);

            Assert.That(flat["value"]["stats"], Is.Null);
            Assert.That(flat["truncated"]["stats"], Is.Not.Null);
            Assert.That(flat["value"]["items"], Is.Null);
            Assert.That((string)flat["truncated"]["items"], Does.Contain("1 elements"));
            Assert.That((float)deeper["value"]["stats"]["resistance"]["fire"], Is.EqualTo(0.5f));
            Assert.That(deeper["truncated"]["stats.resistance.deep"], Is.Not.Null);
            Assert.That((string)deeper["value"]["items"][0]["name"], Is.EqualTo("Sword"));
            Assert.That((string)deeper["types"]["items[].count"], Is.EqualTo("int"));
            Assert.That((int)direct["value"]["health"], Is.EqualTo(100));
            Assert.That(direct["truncated"]["stats.resistance"], Is.Not.Null);
        }

        [Test]
        public void Long_arrays_are_cut_and_the_rest_is_read_by_index()
        {
            _probe.numbers = Enumerable.Range(0, 200).ToArray();

            var read = _properties.Read(_probe, "numbers", 0);

            Assert.That(((JArray)read["value"]).Count, Is.EqualTo(PropertyReader.MaxItems));
            Assert.That((string)read["truncated"]["numbers"], Does.Contain("of 200").And.Contain("numbers[50]"));
            Assert.That((int)_properties.Read(_probe, "numbers[150]", 0)["value"], Is.EqualTo(150));
            Assert.That((int)_properties.Read(_probe, "numbers.Array.data[150]", 0)["value"], Is.EqualTo(150));
        }

        [Test]
        public void A_huge_object_gives_a_limited_answer_that_says_so()
        {
            for (var i = 0; i < 50; i++)
            {
                _probe.items.Add(new Item { name = new string('x', 1500) });
            }

            var read = _properties.Read(_probe, "items", 3);

            Assert.That(read["value"].ToString(Newtonsoft.Json.Formatting.None).Length, Is.LessThan(40000));
            Assert.That(read["truncated"], Is.Not.Null);
        }

        [Test]
        public void References_are_read_with_id_name_and_type()
        {
            var friend = new GameObject("Friend");
            _probe.friend = friend;
            _probe.body = friend.AddComponent<Rigidbody>();
            _probe.material = CreateMaterial("Red");

            var friendRead = _properties.Read(_probe, "friend", 0)["value"];
            var materialRead = _properties.Read(_probe, "material", 0)["value"];

            Assert.That((string)friendRead["id"], Is.EqualTo(_objects.GetId(friend)));
            Assert.That((string)friendRead["name"], Is.EqualTo("Friend"));
            Assert.That((string)friendRead["type"], Is.EqualTo("GameObject"));
            Assert.That((string)materialRead["assetPath"], Is.EqualTo(Folder + "/Red.mat"));
            Assert.That(_properties.Read(_probe, "asset", 0)["value"].Type, Is.EqualTo(JTokenType.Null));

            Object.DestroyImmediate(friend);
            Assert.That((bool)_properties.Read(_probe, "friend", 0)["value"]["missing"], Is.True);
        }

        // ----- every kind of value, there and back -----

        [TestCase("whole", "5")]
        [TestCase("small", "255")]
        [TestCase("large", "-9000000000000000000")]
        [TestCase("huge", "18446744073709551615")]
        [TestCase("real", "0.25")]
        [TestCase("real", "\"Infinity\"")]
        [TestCase("precise", "0.1234567890123")]
        [TestCase("flag", "true")]
        [TestCase("text", "\"new\"")]
        [TestCase("text", "\"2026-12-18T10:00:00Z\"")]
        [TestCase("letter", "\"z\"")]
        [TestCase("mood", "\"Sad\"")]
        [TestCase("sides", "\"Left, Top\"")]
        [TestCase("sides", "\"None\"")]
        [TestCase("layers", "[\"Default\",\"UI\"]")]
        [TestCase("layers", "\"Everything\"")]
        [TestCase("layers", "[20]")]
        [TestCase("renderingLayers", "[\"Default\"]")]
        [TestCase("v2", "{\"x\":1.5,\"y\":2.5}")]
        [TestCase("v3", "{\"x\":1.5,\"y\":2.5,\"z\":3.5}")]
        [TestCase("v4", "{\"x\":1.5,\"y\":2.5,\"z\":3.5,\"w\":4.5}")]
        [TestCase("v2Int", "{\"x\":1,\"y\":2}")]
        [TestCase("v3Int", "{\"x\":1,\"y\":2,\"z\":3}")]
        [TestCase("rotation", "{\"x\":0.0,\"y\":1.0,\"z\":0.0,\"w\":0.0}")]
        [TestCase("color", "{\"r\":0.5,\"g\":0.25,\"b\":1.0,\"a\":0.5}")]
        [TestCase("rect", "{\"x\":1.5,\"y\":2.5,\"width\":3.5,\"height\":4.5}")]
        [TestCase("rectInt", "{\"x\":1,\"y\":2,\"width\":3,\"height\":4}")]
        [TestCase("bounds", "{\"center\":{\"x\":1.5,\"y\":2.5,\"z\":3.5},\"size\":{\"x\":4.0,\"y\":5.0,\"z\":6.0}}")]
        [TestCase("boundsInt", "{\"position\":{\"x\":1,\"y\":2,\"z\":3},\"size\":{\"x\":4,\"y\":5,\"z\":6}}")]
        [TestCase("hash", "\"0123456789abcdef0123456789abcdef\"")]
        [TestCase("numbers", "[3,1,2]")]
        [TestCase("curve", "{\"keys\":[{\"time\":0.0,\"value\":1.5,\"inTangent\":0.5,\"outTangent\":0.5},{\"time\":2.0,\"value\":0.0,\"inTangent\":0.0,\"outTangent\":0.0}],\"preWrapMode\":\"Loop\",\"postWrapMode\":\"PingPong\"}")]
        [TestCase("gradient", "{\"mode\":\"Fixed\",\"colorKeys\":[{\"color\":{\"r\":1.0,\"g\":0.0,\"b\":0.0,\"a\":1.0},\"time\":0.0},{\"color\":{\"r\":0.0,\"g\":0.0,\"b\":1.0,\"a\":1.0},\"time\":1.0}],\"alphaKeys\":[{\"alpha\":1.0,\"time\":0.0},{\"alpha\":0.0,\"time\":1.0}]}")]
        [TestCase("stats", "{\"health\":5,\"resistance\":{\"fire\":0.75,\"deep\":{\"level\":9}}}")]
        [TestCase("shape", "{\"$type\":\"UnityAiBridge.Tests.Components.Circle\",\"radius\":2.5,\"label\":\"big\"}")]
        [TestCase("slots", "{\"cells\":[1,2,3]}")]
        [TestCase("slots.cells", "[1,2,3]")]
        [TestCase("slots.cells[1]", "5")]
        [TestCase("friend", "null")]
        public void What_is_written_is_read_back_in_the_same_form(string path, string json)
        {
            var value = Parse(json);

            _properties.Write(_probe, path, value);

            var read = _properties.Read(_probe, path, 5)["value"];
            Assert.That(read.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo(value.ToString(Newtonsoft.Json.Formatting.None)));
        }

        [Test]
        public void Everything_that_is_read_can_be_written_back()
        {
            _probe.friend = new GameObject("Friend");
            _probe.items.Add(new Item { name = "Sword", prefab = _probe.friend, codes = new System.Collections.Generic.List<int> { 1, 2 } });
            _probe.shape = new Group { inner = new Circle { radius = 3 } };
            _probe.shapes.Add(new Circle());
            _probe.shapes.Add(null);
            var before = _properties.Read(_probe, "", 5);

            _properties.Write(_probe, "", before["value"]);

            Assert.That(before["truncated"], Is.Null);
            Assert.That(JToken.DeepEquals(_properties.Read(_probe, "", 5), before), Is.True);
            Assert.That(_probe.shape, Is.InstanceOf<Group>());
        }

        [Test]
        public void Values_reach_the_fields_of_the_component()
        {
            _properties.Write(_probe, "", Parse(
                "{\"small\":200,\"mood\":\"angry\",\"sides\":\"Left|Right\",\"layers\":\"UI\",\"color\":\"#00FF00\",\"rotation\":{\"euler\":{\"x\":0,\"y\":90,\"z\":0}},\"v3\":{\"y\":9}}"));

            Assert.That(_probe.small, Is.EqualTo(200));
            Assert.That(_probe.mood, Is.EqualTo(Mood.Angry));
            Assert.That(_probe.sides, Is.EqualTo(Sides.Left | Sides.Right));
            Assert.That(_probe.layers.value, Is.EqualTo(1 << 5));
            Assert.That(_probe.color, Is.EqualTo(Color.green));
            Assert.That(_probe.rotation.eulerAngles.y, Is.EqualTo(90).Within(0.01));
            Assert.That(_probe.v3, Is.EqualTo(new Vector3(1, 9, 3)), "Members that are not given stay.");
        }

        [Test]
        public void Enum_is_also_taken_by_its_number()
        {
            _properties.Write(_probe, "mood", 30);
            _properties.Write(_probe, "sides", 6);

            Assert.That(_probe.mood, Is.EqualTo(Mood.Sad));
            Assert.That(_probe.sides, Is.EqualTo(Sides.Right | Sides.Top));
            Assert.That(Refused("mood", "1").Hint, Does.Contain("Angry"));
            Assert.That(Refused("mood", "\"Calm, Sad\"").Message, Does.Contain("[Flags]"));
            Assert.That(Refused("sides", "64").Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Keys_of_a_curve_without_tangents_are_smoothed()
        {
            _properties.Write(_probe, "curve", Parse("{\"keys\":[{\"time\":0,\"value\":0},{\"time\":1,\"value\":1},{\"time\":2,\"value\":2}]}"));

            Assert.That(_probe.curve.length, Is.EqualTo(3));
            Assert.That(_probe.curve.Evaluate(0.5f), Is.EqualTo(0.5f).Within(0.01f));
        }

        // ----- nested objects and arrays -----

        [Test]
        public void Nested_object_keeps_the_members_that_are_not_given()
        {
            _properties.Write(_probe, "stats", Parse("{\"resistance\":{\"fire\":0.9}}"));
            _properties.Write(_probe, "stats.resistance.deep.level", 8);

            Assert.That(_probe.stats.health, Is.EqualTo(100));
            Assert.That(_probe.stats.resistance.fire, Is.EqualTo(0.9f));
            Assert.That(_probe.stats.resistance.deep.level, Is.EqualTo(8));
        }

        [Test]
        public void Array_of_objects_is_written_as_a_whole()
        {
            var friend = new GameObject("Friend");
            _properties.Write(_probe, "items", Parse(
                "[{\"name\":\"Sword\",\"count\":1,\"offset\":{\"x\":1,\"y\":2,\"z\":3},\"prefab\":\"/Friend\",\"codes\":[1,2]}]"));
            _properties.Write(_probe, "items", Parse("[{\"count\":2},{\"name\":\"Shield\"}]"));

            Assert.That(_probe.items.Count, Is.EqualTo(2));
            Assert.That(_probe.items[0].name, Is.EqualTo("Sword"));
            Assert.That(_probe.items[0].count, Is.EqualTo(2));
            Assert.That(_probe.items[0].prefab, Is.SameAs(friend));
            Assert.That(_probe.items[1].name, Is.EqualTo("Shield"));
            Assert.That(_probe.items[1].count, Is.EqualTo(0), "A new element is not a copy of the one before.");
            Assert.That(_probe.items[1].offset, Is.EqualTo(Vector3.zero));
            Assert.That(_probe.items[1].prefab == null, Is.True);
            Assert.That(_probe.items[1].codes, Is.Empty);

            _properties.Write(_probe, "items[1].codes", Parse("[7]"));
            Assert.That(_probe.items[1].codes, Is.EqualTo(new[] { 7 }));
            _properties.Write(_probe, "items", new JArray());
            Assert.That(_probe.items, Is.Empty);
        }

        [Test]
        public void Array_size_can_be_written_within_the_limit()
        {
            _probe.numbers = new[] { 5 };

            _properties.Write(_probe, "numbers.Array.size", 3);

            Assert.That(_probe.numbers, Is.EqualTo(new[] { 5, 0, 0 }));
            Assert.That(Refused("numbers.Array.size", "2000000000").Message, Does.Contain("10000"));
        }

        // ----- managed references -----

        [Test]
        public void Fixed_buffer_is_written_as_a_whole_and_is_empty_in_a_new_element()
        {
            var refusal = Refused("racks", "[{\"cells\":[1,2,3]}]");
            Assert.That(refusal.Message, Does.Contain("'racks[0].cells'").And.Contain("a new element"));
            Assert.That(refusal.Hint, Does.Contain("by its path"));
            Assert.That(_probe.racks, Is.Empty);

            _properties.Write(_probe, "racks", Parse("[{}]"));
            _properties.Write(_probe, "racks[0].cells", Parse("[1,2,3]"));
            _properties.Write(_probe, "racks", Parse("[{},{}]"));

            Assert.That(_probe.racks[0].ToArray(), Is.EqualTo(new[] { 1, 2, 3 }), "What is not given stays.");
            Assert.That(_probe.racks[1].ToArray(), Is.EqualTo(new[] { 0, 0, 0 }), "Unity would copy the element before it.");
            var read = _properties.Read(_probe, "racks", 2);
            Assert.That(read["value"].ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("[{\"cells\":[1,2,3]},{\"cells\":[0,0,0]}]"));
            Assert.That(read["truncated"], Is.Null);
            Assert.That((string)read["types"]["racks[].cells"], Is.EqualTo("int[3]"));
        }

        [Test]
        public void Managed_reference_is_created_changed_replaced_and_removed()
        {
            _properties.Write(_probe, "shape", Parse("{\"$type\":\"Circle\",\"radius\":4}"));
            var circle = (Circle)_probe.shape;
            Assert.That(circle.radius, Is.EqualTo(4));
            Assert.That(circle.label, Is.EqualTo("circle"), "The class sets its own defaults.");

            _properties.Write(_probe, "shape", Parse("{\"label\":\"x\"}"));
            Assert.That(((Circle)_probe.shape).radius, Is.EqualTo(4));
            Assert.That(((Circle)_probe.shape).label, Is.EqualTo("x"));

            _properties.Write(_probe, "shape", Parse("{\"$type\":\"Group\",\"size\":2,\"inner\":{\"$type\":\"Circle\",\"radius\":7}}"));
            Assert.That(((Circle)((Group)_probe.shape).inner).radius, Is.EqualTo(7));

            _properties.Write(_probe, "shape", JValue.CreateNull());
            Assert.That(_probe.shape, Is.Null);
        }

        [Test]
        public void Managed_references_in_an_array_are_separate_objects()
        {
            _properties.Write(_probe, "shapes", Parse("[{\"$type\":\"Circle\",\"radius\":1}]"));
            _properties.Write(_probe, "shapes", Parse("[{\"radius\":1},{\"$type\":\"Circle\",\"radius\":2},null]"));

            Assert.That(_probe.shapes.Count, Is.EqualTo(3));
            Assert.That(((Circle)_probe.shapes[0]).radius, Is.EqualTo(1));
            Assert.That(((Circle)_probe.shapes[1]).radius, Is.EqualTo(2));
            Assert.That(_probe.shapes[2], Is.Null);
        }

        [Test]
        public void Managed_reference_needs_a_class_that_fits()
        {
            Assert.That(Refused("shape", "{\"radius\":1}").Hint, Does.Contain("Circle").And.Contain("Group").And.Not.Contain("AbstractShape"));
            Assert.That(Refused("shape", "{\"$type\":\"Stats\"}").Message, Does.Contain("IShape"));
            Assert.That(Refused("shape", "{\"$type\":\"AbstractShape\"}").Message, Does.Contain("abstract"));
            Assert.That(Refused("shape.radius", "1").Hint, Does.Contain("$type"));
        }

        // ----- references to objects -----

        [Test]
        public void References_are_written_by_path_id_and_asset_path()
        {
            var friend = new GameObject("Friend");
            var body = friend.AddComponent<Rigidbody>();
            var material = CreateMaterial("Red");

            _properties.Write(_probe, "friend", "/Friend");
            _properties.Write(_probe, "body", _objects.GetId(body));
            _properties.Write(_probe, "material", Folder + "/Red.mat");
            _properties.Write(_probe, "friends", new JArray("/Friend", null, _objects.GetId(_probe.gameObject)));
            _properties.Write(_probe, "entity", "/Friend");
            _properties.Write(_probe, "exposed", "/Friend");

            Assert.That(_probe.friend, Is.SameAs(friend));
            Assert.That(_probe.body, Is.SameAs(body));
            Assert.That(_probe.material, Is.SameAs(material));
            Assert.That(_probe.friends, Is.EqualTo(new[] { friend, null, _probe.gameObject }));
            Assert.That(_probe.entity, Is.EqualTo(friend.GetEntityId()));
            Assert.That((string)_properties.Read(_probe, "entity", 0)["value"]["name"], Is.EqualTo("Friend"));
            Assert.That((string)_properties.Read(_probe, "exposed", 0)["value"]["name"], Is.EqualTo("Friend"));
        }

        [Test]
        public void Object_stands_for_its_only_fitting_component()
        {
            var friend = new GameObject("Friend");
            var body = friend.AddComponent<Rigidbody>();

            _properties.Write(_probe, "body", "/Friend");

            Assert.That(_probe.body, Is.SameAs(body));
        }

        [Test]
        public void Part_of_an_asset_file_is_found_by_the_path_of_the_file()
        {
            EnsureFolder();
            var container = ScriptableObject.CreateInstance<ProbeAsset>();
            AssetDatabase.CreateAsset(container, Folder + "/Box.asset");
            var inside = new Material(Shader.Find("Hidden/InternalErrorShader")) { name = "Inside" };
            AssetDatabase.AddObjectToAsset(inside, container);

            _properties.Write(_probe, "material", Folder + "/Box.asset");
            Assert.That(_probe.material, Is.SameAs(inside));

            AssetDatabase.AddObjectToAsset(new Material(inside) { name = "Second" }, container);
            var error = Refused("material", $"\"{Folder}/Box.asset\"");
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(error.Hint, Does.Contain("Inside").And.Contain("Second").And.Contain(_objects.GetId(inside)));
        }

        [Test]
        public void Wrong_or_missing_object_is_refused()
        {
            new GameObject("Friend");
            CreateMaterial("Red");

            Assert.That(Refused("body", "\"/Friend\"").Message, Does.Contain("Rigidbody").And.Contain("Friend"));
            Assert.That(Refused("friend", $"\"{Folder}/Red.mat\"").Message, Does.Contain("GameObject").And.Contain("Material"));
            Assert.That(Refused("friend", "\"/Nobody\"").Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Refused("friend", "5").Hint, Does.Contain("id"));
            Assert.That(_probe.friend == null, Is.True);
        }

        [Test]
        public void Reference_that_unity_would_not_save_is_refused()
        {
            EnsureFolder();
            EditorSceneManager.SaveScene(_probe.gameObject.scene, Folder + "/Base.unity");
            var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var stranger = new GameObject("Stranger");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(stranger, other);

            Assert.That(Refused("friend", "\"/Stranger\"").Message, Does.Contain("another scene"));
        }

        // ----- refusals -----

        [TestCase("whole", "\"five\"", "whole number")]
        [TestCase("whole", "1.5", "whole number")]
        [TestCase("whole", "true", "whole number")]
        [TestCase("whole", "3000000000", "2147483647")]
        [TestCase("small", "256", "255")]
        [TestCase("small", "-1", "255")]
        [TestCase("huge", "18446744073709551616", "18446744073709551615")]
        [TestCase("real", "\"NaN\"", "a number")]
        [TestCase("real", "1e300", "fits a float")]
        [TestCase("flag", "1", "true or false")]
        [TestCase("text", "5", "a string")]
        [TestCase("text", "null", "a string")]
        [TestCase("letter", "\"ab\"", "one character")]
        [TestCase("mood", "\"Happy\"", "enum")]
        [TestCase("layers", "\"NoLayer\"", "layer")]
        [TestCase("v3", "[1,2,3]", "{x, y, z}")]
        [TestCase("v3", "{\"x\":1,\"q\":2}", "'q'")]
        [TestCase("v3", "{\"x\":\"1\"}", "'v3.x'")]
        [TestCase("rotation", "{\"x\":0,\"y\":90,\"z\":0}", "euler")]
        [TestCase("rotation", "{\"x\":0,\"y\":0,\"z\":0,\"w\":0}", "not zero")]
        [TestCase("color", "\"reddish\"", "#FF8000")]
        [TestCase("gradient", "{\"colorKeys\":[]}", "1 to 8")]
        [TestCase("curve", "{\"keys\":[{\"time\":1}]}", "'curve.keys[0]'")]
        [TestCase("curve", "{\"keys\":[{\"time\":1,\"value\":1},{\"time\":1,\"value\":2}]}", "time of its own")]
        [TestCase("hash", "\"xyz\"", "32 hexadecimal")]
        [TestCase("items", "{\"name\":\"x\"}", "an array")]
        [TestCase("items", "[{\"nmae\":\"x\"}]", "'nmae'")]
        [TestCase("slots.cells", "[1,2]", "an array of 3 elements")]
        [TestCase("slots.cells", "[1,2,3,4]", "an array of 3 elements")]
        [TestCase("slots.cells", "[1,2,\"x\"]", "'slots.cells[2]'")]
        [TestCase("stats", "5", "an object")]
        [TestCase("m_Script", "null", "structure")]
        [TestCase("m_GameObject", "null", "structure")]
        public void Wrong_value_is_refused_and_nothing_changes(string path, string json, string expected)
        {
            var before = _properties.Read(_probe, "", 5);

            var error = Refused(path, json);

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(expected));
            Assert.That(JToken.DeepEquals(_properties.Read(_probe, "", 5), before), Is.True);
        }

        [TestCase("wohle", "Did you mean 'whole'")]
        [TestCase("stats.helth", "Did you mean 'stats.health'")]
        [TestCase("stats.qqqqqq", "stats.resistance")]
        [TestCase("items[5]", "Indexes start at 0")]
        [TestCase("slots.cells[3]", "Indexes start at 0")]
        public void Unknown_path_is_refused_with_advice(string path, string hint)
        {
            var read = Assert.Throws<ToolException>(() => _properties.Read(_probe, path, 0));
            var write = Assert.Throws<ToolException>(() => _properties.Write(_probe, path, 1));

            Assert.That(read.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(read.Hint, Does.Contain(hint));
            Assert.That(write.Message, Is.EqualTo(read.Message));
        }

        [TestCase("[0]")]
        [TestCase("whole[0]")]
        [TestCase("whole.x")]
        [TestCase("..")]
        public void Malformed_path_is_refused(string path)
        {
            Assert.That(Assert.Throws<ToolException>(() => _properties.Read(_probe, path, 0)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void One_wrong_value_stops_all_and_every_problem_is_named()
        {
            var error = Assert.Throws<ToolException>(() => _properties.Write(_probe, "", Parse("{\"whole\":5,\"flag\":\"x\",\"nothing\":1}")));

            Assert.That(error.Message, Does.Contain("'flag'").And.Contain("'nothing'"));
            Assert.That(_probe.whole, Is.EqualTo(1));
        }

        [Test]
        public void Write_can_be_undone()
        {
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            _properties.Write(_probe, "", Parse("{\"whole\":5,\"items\":[{\"name\":\"a\"}],\"shape\":{\"$type\":\"Circle\"}}"));
            Assert.That(_probe.whole, Is.EqualTo(5));

            Undo.RevertAllDownToGroup(group);

            Assert.That(_probe.whole, Is.EqualTo(1));
            Assert.That(_probe.items, Is.Empty);
            Assert.That(_probe.shape, Is.Null);
        }

        [Test]
        public void Built_in_components_are_read_and_written()
        {
            var go = new GameObject("Lamp");
            var body = go.AddComponent<Rigidbody>();
            var light = go.AddComponent<Light>();
            var joint = go.AddComponent<HingeJoint>();

            _properties.Write(body, "", Parse("{\"m_Mass\":4,\"m_UseGravity\":false,\"m_Interpolate\":\"Extrapolate\"}"));
            _properties.Write(light, "", Parse("{\"m_Color\":\"#0000FF\",\"m_Intensity\":3}"));
            _properties.Write(go.transform, "m_LocalRotation", Parse("{\"euler\":{\"x\":0,\"y\":45,\"z\":0}}"));

            Assert.That(body.mass, Is.EqualTo(4));
            Assert.That(body.useGravity, Is.False);
            Assert.That(body.interpolation, Is.EqualTo(RigidbodyInterpolation.Extrapolate));
            Assert.That(light.color, Is.EqualTo(Color.blue));
            Assert.That(go.transform.localEulerAngles.y, Is.EqualTo(45).Within(0.01));
            Assert.That((string)_properties.Read(joint, "m_BreakForce", 0)["value"], Is.EqualTo("Infinity"));
            Assert.That(Assert.Throws<ToolException>(() => _properties.Read(body, "mass", 0)).Hint, Does.Contain("m_Mass"));
            foreach (var component in new Component[]
            {
                go.transform, body, light, joint,
                go.AddComponent<Camera>(), go.AddComponent<ParticleSystem>(), go.AddComponent<AudioSource>(), go.AddComponent<Animator>()
            })
            {
                var read = _properties.Read(component, "", 10);
                var text = read.ToString(Newtonsoft.Json.Formatting.None);
                Assert.That(((JObject)read["value"]).Count, Is.GreaterThan(0), component.GetType().Name);
                Assert.That(text, Does.Not.Contain("not supported"), component.GetType().Name);
                Assert.That(text.Length, Is.LessThan(40000), component.GetType().Name);
                Assert.That(read["truncated"] != null, Is.EqualTo(component is ParticleSystem), component.GetType().Name);
            }
        }

        private ToolException Refused(string path, string json)
        {
            return Assert.Throws<ToolException>(() => _properties.Write(_probe, path, Parse(json)));
        }

        // As the bridge reads messages: a string that looks like a date stays a string.
        private static JToken Parse(string json)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new System.IO.StringReader(json)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
            {
                return JToken.ReadFrom(reader);
            }
        }

        private static Material CreateMaterial(string name)
        {
            EnsureFolder();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(material, $"{Folder}/{name}.mat");
            return material;
        }

        private static void EnsureFolder()
        {
            if (!AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.CreateFolder("Assets", "AiBridgePropertyTests");
            }
        }
    }
}
