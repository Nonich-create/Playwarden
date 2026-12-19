using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Unity.Collections;
using UnityAiBridge.Editor.Objects;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Reading and writing the members of live objects, as far as it goes without a running game.</summary>
    public class MemberAccessorTests
    {
        private const string Folder = "Assets/AiBridgeMemberTests";

        private ObjectResolver _objects;
        private MemberAccessor _members;
        private RuntimeProbe _probe;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _objects = new ObjectResolver("0123456789abcdef0123456789abcdef");
            _members = new MemberAccessor(_objects);
            _probe = new GameObject("Probe").AddComponent<RuntimeProbe>();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(Folder))
            {
                AssetDatabase.DeleteAsset(Folder);
            }
        }

        // ----- reading -----

        [TestCase("score", "5")]
        [TestCase("_secret", "42")]
        [TestCase("_title", "\"Level 1\"")]
        [TestCase("Greeting", "\"hi\"")]
        [TestCase("Doubled", "10")]
        [TestCase("constant", "7")]
        [TestCase("alive", "true")]
        [TestCase("mood", "\"Calm\"")]
        [TestCase("speed", "1.5")]
        [TestCase("inventory.gold", "10")]
        [TestCase("inventory.items[1].name", "\"Shield\"")]
        [TestCase("inventory.items[0].count", "1")]
        [TestCase("inventory.items.Count", "2")]
        [TestCase("numbers[2]", "30")]
        [TestCase("numbers.Length", "3")]
        [TestCase("stock[0].count", "3")]
        [TestCase("slots[\"hand\"]", "2")]
        [TestCase("slots.Count", "2")]
        [TestCase("board[2,1].name", "\"F\"")]
        [TestCase("board[1, 0].count", "3")]
        [TestCase("board.Length", "6")]
        [TestCase("rows[1][2]", "5")]
        [TestCase("rows[0]", "[1,2]")]
        [TestCase("offset.y", "2")]
        [TestCase("transform.position.x", "0")]
        [TestCase("gameObject.name", "\"Probe\"")]
        [TestCase("empty", "null")]
        [TestCase("Counter", "0")]
        public void Member_is_read_by_its_path(string path, string expected)
        {
            RuntimeProbe.Counter = 0;

            var reading = _members.Read(_probe, path);

            Assert.That(reading.Failed, Is.False, reading.Value.ToString());
            Assert.That(Same(reading.Value, JToken.Parse(expected)), Is.True, reading.Value.ToString());
        }

        [Test]
        public void Values_of_the_engine_and_of_objects_are_given_in_the_form_that_writing_accepts()
        {
            _probe.friend = new GameObject("Friend");

            var vector = _members.Read(_probe, "offset").Value;
            var color = _members.Read(_probe, "tint").Value;
            var friend = _members.Read(_probe, "friend").Value;
            var item = _members.Read(_probe, "inventory.items[0]").Value;
            var rotation = _members.Read(_probe, "transform.rotation").Value;

            Assert.That(vector.ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"x\":1.0,\"y\":2.0,\"z\":3.0}"));
            Assert.That((float)color["r"], Is.EqualTo(1f));
            Assert.That((string)friend["name"], Is.EqualTo("Friend"));
            Assert.That((string)friend["type"], Is.EqualTo("GameObject"));
            Assert.That(_objects.Resolve<GameObject>((string)friend["id"]), Is.SameAs(_probe.friend));
            Assert.That((string)item["name"], Is.EqualTo("Sword"));
            Assert.That(rotation["w"], Is.Not.Null);
        }

        [Test]
        public void Getter_that_throws_is_a_value_and_does_not_stop_the_other_members()
        {
            var exploding = _members.Read(_probe, "Exploding");
            var after = _members.Read(_probe, "score");

            Assert.That(exploding.Failed, Is.True);
            Assert.That((string)exploding.Value["error"], Is.EqualTo("InvalidOperationException: boom"), "Not the wrapper of the reflection.");
            Assert.That((int)after.Value, Is.EqualTo(5));
        }

        [Test]
        public void Getter_that_throws_in_the_middle_of_a_path_is_a_value_too()
        {
            var reading = _members.Read(_probe, "Exploding.x");

            Assert.That(reading.Failed, Is.True);
            Assert.That((string)reading.Value["error"], Does.Contain("boom"));
        }

        [TestCase("empty.Length", "'empty' is null")]
        [TestCase("friend.name", "'friend' is null")]
        [TestCase("numbers[3]", "has 3 elements")]
        [TestCase("inventory.items[5].name", "has 2 elements")]
        [TestCase("slots[\"feet\"]", "no key 'feet'")]
        [TestCase("board[3,0]", "'board' is RuntimeItem[3, 2], there is no [3,0]")]
        [TestCase("board[0,2].name", "there is no [0,2]")]
        [TestCase("board[-1,0]", "there is no [-1,0]")]
        [TestCase("rows[2][0]", "has 2 elements")]
        public void Null_and_missing_elements_in_a_path_are_values(string path, string reason)
        {
            var reading = _members.Read(_probe, path);

            Assert.That(reading.Failed, Is.True);
            Assert.That((string)reading.Value["error"], Does.Contain(reason));
        }

        [Test]
        public void Destroyed_object_is_told_so_and_cannot_be_walked_into()
        {
            _probe.friend = new GameObject("Friend");
            var twin = new GameObject("Twin").AddComponent<RuntimeProbe>();
            _probe.twin = twin;
            Object.DestroyImmediate(_probe.friend);
            Object.DestroyImmediate(twin.gameObject);

            var friend = _members.Read(_probe, "friend");
            var inside = _members.Read(_probe, "twin.score");
            var itself = _members.Read(twin, "score");

            Assert.That((bool)friend.Value["destroyed"], Is.True);
            Assert.That(friend.Failed, Is.False);
            Assert.That(inside.Failed, Is.True);
            Assert.That((string)inside.Value["error"], Does.Contain("destroyed"));
            Assert.That(itself.Failed, Is.True, "The object itself is gone.");
        }

        [Test]
        public void Field_of_a_scriptable_object_is_read_through_the_reference()
        {
            _probe.config = ScriptableObject.CreateInstance<RuntimeConfig>();

            Assert.That((float)_members.Read(_probe, "config.gravity").Value, Is.EqualTo(9.8f));
            Assert.That((string)_members.Read(_probe, "config").Value["type"], Is.EqualTo("RuntimeConfig"));
        }

        [Test]
        public void Long_lists_and_deep_objects_are_cut_and_say_how_to_read_the_rest()
        {
            // Awake does not run in Edit Mode.
            _probe.hundred.AddRange(Enumerable.Range(0, 120));
            var list = _members.Read(_probe, "hundred");
            var rest = _members.Read(_probe, "hundred[99]");
            var deep = new MemberJson(_objects).Convert(new Deep { Next = new Deep { Next = new Deep { Next = new Deep() } } }, MemberJson.MaxDepth);

            Assert.That(((JArray)list.Value).Count, Is.EqualTo(MemberJson.MaxItems));
            Assert.That(list.Truncated, Does.Contain("120").And.Contain("[50]"));
            Assert.That((int)rest.Value, Is.EqualTo(99));
            Assert.That(deep["Next"]["Next"]["$type"].ToString(), Is.EqualTo("Deep"));
        }

        [Test]
        public void Array_with_dimensions_is_given_with_its_sizes_and_in_rows()
        {
            var board = _members.Read(_probe, "board");
            var big = new MemberJson(_objects);
            var cut = big.Convert(new int[2, 60], MemberJson.MaxDepth);

            Assert.That(board.Value["dimensions"].Select(d => (int)d), Is.EqualTo(new[] { 3, 2 }));
            Assert.That((string)board.Value["items"][2][1]["name"], Is.EqualTo("F"), "items[2][1] is board[2,1].");
            Assert.That(board.Truncated, Is.Null);
            Assert.That(cut["items"].Select(r => r.Count()), Is.EqualTo(new[] { 50, 50 }));
            Assert.That(big.Notes, Does.Contain("50 of 60").And.Contain("[0,50]"));
        }

        [TestCase("board[1]", "2 dimensions: RuntimeItem[3, 2]", "board[0,0]")]
        [TestCase("board[1,2,3]", "2 dimensions", "board[0,0]")]
        [TestCase("board[a,b]", "2 dimensions", "board[0,0]")]
        [TestCase("rows[1,2]", "not an index", "rows[3][4]")]
        public void Index_that_does_not_fit_the_dimensions_is_refused_with_the_right_form(string path, string reason, string hint)
        {
            var read = Assert.Throws<ToolException>(() => _members.Read(_probe, path));
            var write = Assert.Throws<ToolException>(() => _members.Write(_probe, path, 1));

            Assert.That(read.Message, Does.Contain(reason));
            Assert.That(read.Hint, Does.Contain(hint));
            Assert.That((write.Message, write.Hint), Is.EqualTo((read.Message, read.Hint)));
        }

        [Test]
        public void What_fails_while_a_value_is_looked_at_is_an_error_of_that_member_only()
        {
            _probe.native = new NativeArray<int>(3, Allocator.Persistent);
            _probe.native.Dispose();

            var native = _members.Read(_probe, "native");
            var broken = _members.Read(_probe, "trap.Broken");
            var second = _members.Read(_probe, "trap.Broken[1]");
            var key = _members.Read(_probe, "trap.mute[\"a\"]");
            var trap = _members.Read(_probe, "trap");

            Assert.That(new[] { native, broken, second, key }.Select(r => r.Failed), Is.All.True);
            Assert.That((string)native.Value["error"], Does.Contain("Exception"));
            Assert.That((string)broken.Value["error"], Is.EqualTo("InvalidOperationException: changed meanwhile"));
            Assert.That((string)key.Value["error"], Is.EqualTo("InvalidOperationException: mute"));
            Assert.That(trap.Failed, Is.False);
            Assert.That((int)trap.Value["fine"], Is.EqualTo(1));
            Assert.That((string)trap.Value["mute"]["error"], Does.Contain("mute"));
            Assert.That((string)trap.Value["Broken"]["error"], Does.Contain("changed meanwhile"));
            Assert.That(Assert.Throws<ToolException>(() => _members.Write(_probe, "trap.mute[\"a\"]", 1)).Message, Does.Contain("mute"));
        }

        [Test]
        public void Value_of_many_long_texts_is_cut_before_the_server_would_cut_the_answer()
        {
            var json = new MemberJson(_objects);

            var value = json.Convert(Enumerable.Range(0, 40).Select(i => i + new string('x', 3000)).ToArray(), MemberJson.MaxDepth);

            Assert.That(value.ToString(Newtonsoft.Json.Formatting.None).Length, Is.GreaterThan(20000).And.LessThan(35000));
            Assert.That(json.Notes, Does.Contain("too big").And.Contain("one by one"));
        }

        private sealed class Deep
        {
            public Deep Next;
        }

        [TestCase("nothing", "Members:")]
        [TestCase("scor", "Did you mean 'score'?")]
        [TestCase("inventory.gld", "Did you mean 'inventory.gold'?")]
        public void Unknown_member_is_an_error_of_the_agent_with_a_hint(string path, string hint)
        {
            var error = Assert.Throws<ToolException>(() => _members.Read(_probe, path));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Hint, Does.Contain(hint));
        }

        [TestCase("")]
        [TestCase("   ")]
        [TestCase("a..b")]
        [TestCase(".a")]
        [TestCase("a.")]
        [TestCase("a[")]
        [TestCase("a]")]
        [TestCase("1a")]
        [TestCase("a-b")]
        [TestCase("a[0]b")]
        public void Path_that_is_not_one_is_refused(string path)
        {
            Assert.That(Assert.Throws<ToolException>(() => _members.Read(_probe, path)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(Assert.Throws<ToolException>(() => _members.Write(_probe, path, 1)).Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Number_is_not_indexed()
        {
            var error = Assert.Throws<ToolException>(() => _members.Read(_probe, "score[0]"));

            Assert.That(error.Message, Does.Contain("no elements"));
        }

        // ----- writing -----

        [TestCase("score", 99, "99")]
        [TestCase("_secret", 7, "7")]
        [TestCase("_title", "Level 2", "\"Level 2\"")]
        [TestCase("Open", 8, "8")]
        [TestCase("Greeting", "bye", "\"bye\"")]
        [TestCase("speed", 2.25, "2.25")]
        [TestCase("alive", false, "false")]
        [TestCase("mood", "Angry", "\"Angry\"")]
        [TestCase("mood", "angry", "\"Angry\"")]
        [TestCase("mood", 1, "\"Angry\"")]
        [TestCase("inventory.gold", 500, "500")]
        [TestCase("numbers[1]", 21, "21")]
        [TestCase("inventory.items[0].count", 9, "9")]
        [TestCase("stock[0].count", 4, "4")]
        [TestCase("offset.z", 30, "30")]
        [TestCase("transform.position.y", 4, "4")]
        [TestCase("slots[\"head\"]", 5, "5")]
        [TestCase("board[2,1].count", 60, "60")]
        [TestCase("rows[1][0]", 30, "30")]
        [TestCase("empty", "text", "\"text\"")]
        public void Member_is_written_also_when_it_is_private_a_property_or_inside_a_struct(string path, object value, string expected)
        {
            _members.Write(_probe, path, JToken.FromObject(value));

            Assert.That(Same(_members.Read(_probe, path).Value, JToken.Parse(expected)), Is.True, _members.Read(_probe, path).Value.ToString());
        }

        [Test]
        public void Structs_are_put_back_where_they_were_taken_from()
        {
            _members.Write(_probe, "inventory.items[1].count", 7);
            _members.Write(_probe, "stock[0].name", "Bolt");
            _members.Write(_probe, "transform.localScale.x", 3);
            _members.Write(_probe, "board[1,1].name", "Z");
            _members.Write(_probe, "board[0,0]", JObject.Parse("{\"name\":\"Y\",\"count\":8}"));

            Assert.That(_probe.inventory.items[1].count, Is.EqualTo(7));
            Assert.That(_probe.inventory.items[0].count, Is.EqualTo(1), "The others are as they were.");
            Assert.That(_probe.stock[0].name, Is.EqualTo("Bolt"));
            Assert.That(_probe.transform.localScale, Is.EqualTo(new Vector3(3, 1, 1)));
            Assert.That((_probe.board[1, 1].name, _probe.board[1, 1].count), Is.EqualTo(("Z", 4)));
            Assert.That((_probe.board[0, 0].name, _probe.board[0, 0].count), Is.EqualTo(("Y", 8)));
        }

        [Test]
        public void Whole_values_of_the_engine_are_written()
        {
            _probe.friend = null;
            var friend = new GameObject("Friend");

            _members.Write(_probe, "offset", JObject.Parse("{\"x\":5,\"y\":6,\"z\":7}"));
            _members.Write(_probe, "tint", "#0000FF");
            _members.Write(_probe, "friend", "/Friend");
            _members.Write(_probe, "twin", "/Probe");
            _members.Write(_probe, "transform.rotation", JObject.Parse("{\"euler\":{\"x\":0,\"y\":90,\"z\":0}}"));
            _members.Write(_probe, "inventory.items[0]", JObject.Parse("{\"name\":\"Axe\",\"count\":2}"));

            Assert.That(_probe.offset, Is.EqualTo(new Vector3(5, 6, 7)));
            Assert.That(_probe.tint, Is.EqualTo(Color.blue));
            Assert.That(_probe.friend, Is.SameAs(friend));
            Assert.That(_probe.twin, Is.SameAs(_probe), "A game object turns into its component.");
            Assert.That(_probe.transform.eulerAngles.y, Is.EqualTo(90f).Within(0.01f));
            Assert.That(_probe.inventory.items[0].name, Is.EqualTo("Axe"));
        }

        [Test]
        public void Reference_can_be_cleared()
        {
            _probe.friend = new GameObject("Friend");

            _members.Write(_probe, "friend", JValue.CreateNull());

            Assert.That(_probe.friend == null, Is.True);
        }

        [TestCase("constant", 8, "read-only")]
        [TestCase("Doubled", 8, "no setter")]
        [TestCase("score", "many", "does not fit")]
        [TestCase("score", 1.5, "whole number")]
        [TestCase("score", null, "cannot be null")]
        [TestCase("mood", "Furious", "Names: Calm, Angry")]
        [TestCase("offset", "far", "does not fit")]
        [TestCase("numbers[3]", 1, "has 3 elements")]
        [TestCase("board[3,0]", 1, "there is no [3,0]")]
        [TestCase("slots[\"feet\"]", 1, "no key")]
        [TestCase("empty.Length", 1, "is null")]
        [TestCase("friend", "/Nowhere", "")]
        [TestCase("inventory", 5, "does not fit")]
        public void Wrong_write_is_refused_and_changes_nothing(string path, object value, string reason)
        {
            var snapshot = Snapshot();

            var error = Assert.Throws<ToolException>(() => _members.Write(_probe, path, value == null ? JValue.CreateNull() : JToken.FromObject(value)));

            Assert.That(error.Message + error.Hint, Does.Contain(reason));
            Assert.That(Snapshot(), Is.EqualTo(snapshot));
        }

        [Test]
        public void Setter_that_throws_is_told_as_a_failure_of_the_game()
        {
            var error = Assert.Throws<ToolException>(() => _members.Write(new GameObject("Thrower").AddComponent<RuntimeThrower>(), "Value", 1));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(error.Message, Does.Contain("InvalidOperationException: no").And.Not.Contain("TargetInvocation"));
        }

        // ----- assets -----

        [Test]
        public void Write_into_a_part_that_the_component_has_taken_from_its_asset_is_refused()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgeMemberTests");
            var asset = ScriptableObject.CreateInstance<RuntimeConfig>();
            AssetDatabase.CreateAsset(asset, Folder + "/Config.asset");
            _probe.config = asset;
            _members.Write(_probe, "inventory.gold", 11);
            _probe.inventory = asset.stash;

            var plain = Assert.Throws<ToolException>(() => _members.Write(_probe, "inventory.gold", 99));
            var list = Assert.Throws<ToolException>(() => _members.Write(_probe, "inventory.items[0].count", 99));

            Assert.That(plain.Message, Does.Contain("'inventory'").And.Contain(Folder + "/Config.asset"));
            Assert.That(list.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That((asset.stash.gold, asset.stash.items[0].count), Is.EqualTo((10, 1)));
        }

        [Test]
        public void Write_into_an_asset_is_refused_also_through_a_component()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgeMemberTests");
            var asset = ScriptableObject.CreateInstance<RuntimeConfig>();
            AssetDatabase.CreateAsset(asset, Folder + "/Config.asset");
            _probe.config = asset;

            var nested = Assert.Throws<ToolException>(() => _members.Write(_probe, "config.gravity", 1));
            var deep = Assert.Throws<ToolException>(() => _members.Write(_probe, "config.featured.count", 1));
            var direct = Assert.Throws<ToolException>(() => _members.Write(asset, "gravity", 1));

            foreach (var error in new[] { nested, deep, direct })
            {
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
                Assert.That(error.Message, Does.Contain("asset").And.Contain(Folder + "/Config.asset"));
            }

            Assert.That(asset.gravity, Is.EqualTo(9.8f));
            Assert.That(asset.featured.count, Is.Zero);
        }

        [Test]
        public void Reference_to_an_asset_can_be_assigned_and_an_object_made_by_the_game_can_be_written()
        {
            AssetDatabase.CreateFolder("Assets", "AiBridgeMemberTests");
            var asset = ScriptableObject.CreateInstance<RuntimeConfig>();
            AssetDatabase.CreateAsset(asset, Folder + "/Config.asset");
            var made = ScriptableObject.CreateInstance<RuntimeConfig>();

            _members.Write(_probe, "config", Folder + "/Config.asset");
            Assert.That(_probe.config, Is.SameAs(asset), "Assigning is not changing the asset.");

            _probe.config = made;
            _members.Write(_probe, "config.gravity", 2);
            Assert.That(made.gravity, Is.EqualTo(2f));
            Assert.That(asset.gravity, Is.EqualTo(9.8f));
        }

        // Json.NET counts 2 and 2.0 as different, and a float of the engine is written as 2.0.
        private static bool Same(JToken actual, JToken expected)
        {
            return actual is JValue a && expected is JValue e && a.Type != JTokenType.String && e.Type != JTokenType.String && a.Type != JTokenType.Boolean
                   && (a.Type == JTokenType.Integer || a.Type == JTokenType.Float) && (e.Type == JTokenType.Integer || e.Type == JTokenType.Float)
                ? System.Math.Abs((double)a - (double)e) < 1e-6
                : JToken.DeepEquals(actual, expected);
        }

        private string Snapshot()
        {
            return JsonUtility.ToJson(_probe) + "|" + string.Join(",", _probe.slots.Select(s => s.Key + s.Value)) + _probe.Open
                   + _probe.Greeting + _probe.Describe() + _probe.transform.position;
        }
    }
}
