using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.History;

namespace Playwarden.Editor.Tests.History
{
    /// <summary>The entry of the bridge in the lists of packages when a checkpoint is restored.</summary>
    public class BridgePackageTests
    {
        private const string Git = "https://example.com/bridge.git#v2";

        [Test]
        public void Present_version_of_the_bridge_stays_and_everything_else_is_of_the_checkpoint()
        {
            var old = Manifest("\"com.unity.ugui\": \"1.0.0\", \"com.nonichcreate.playwarden\": \"https://example.com/bridge.git#v1\", \"zzz\": \"3.0.0\"");
            var present = Manifest("\"com.unity.ugui\": \"2.0.0\", \"com.nonichcreate.playwarden\": \"" + Git + "\"");

            var kept = JObject.Parse(BridgePackage.Keep(old, present));

            Assert.That(kept["dependencies"].ToString(Formatting.None), Is.EqualTo("{\"com.unity.ugui\":\"1.0.0\",\"com.nonichcreate.playwarden\":\"" + Git + "\",\"zzz\":\"3.0.0\"}"));
            Assert.That((string)kept["testables"][0], Is.EqualTo("x"), "Nothing else is lost.");
        }

        [Test]
        public void Entry_that_the_checkpoint_does_not_have_is_added_in_the_order_of_unity()
        {
            var old = Manifest("\"com.example.tools\": \"1.0.0\", \"com.unity.ugui\": \"3.0.0\"");

            var kept = BridgePackage.Keep(old, Manifest("\"com.nonichcreate.playwarden\": \"file:../../bridge\""));

            Assert.That(JObject.Parse(kept)["dependencies"].ToString(Formatting.None),
                Is.EqualTo("{\"com.example.tools\":\"1.0.0\",\"com.nonichcreate.playwarden\":\"file:../../bridge\",\"com.unity.ugui\":\"3.0.0\"}"));
            Assert.That(kept, Does.Contain("\n  \"dependencies\": {\n    \"com.example.tools\"").And.Not.Contain("\r"));
        }

        [Test]
        public void Same_entry_leaves_the_file_of_the_checkpoint_as_it_is()
        {
            var old = Manifest("\"com.nonichcreate.playwarden\":   \"1.0.0\"");

            Assert.That(BridgePackage.Keep(old, Manifest("\"com.nonichcreate.playwarden\": \"1.0.0\", \"other\": \"2.0.0\"")), Is.SameAs(old));
            Assert.That(BridgePackage.Keep(old, Manifest("\"other\": \"2.0.0\"")), Is.SameAs(old), "The bridge is a folder of the project.");
        }

        [Test]
        public void Second_restore_finds_nothing_to_change()
        {
            var old = Manifest("\"com.nonichcreate.playwarden\": \"1.0.0\"");
            var present = Manifest("\"com.nonichcreate.playwarden\":  \"2.0.0\"");

            Assert.That(BridgePackage.Keep(old, present), Is.SameAs(present), "Only the spaces are others.");
        }

        [Test]
        public void Registry_that_the_bridge_comes_from_is_kept()
        {
            const string Registry = "\"scopedRegistries\": [{ \"name\": \"mine\", \"url\": \"https://example.com\", \"scopes\": [\"com.nonichcreate.playwarden\", \"com.other\"] }], ";
            var present = "{ " + Registry + "\"dependencies\": { \"com.nonichcreate.playwarden\": \"2.0.0\" } }";

            var kept = JObject.Parse(BridgePackage.Keep(Manifest("\"com.nonichcreate.playwarden\": \"" + Git + "\""), present));
            var other = JObject.Parse(BridgePackage.Keep(
                "{ \"scopedRegistries\": [{ \"url\": \"https://example.com\", \"scopes\": [\"com.other\"] }], \"dependencies\": { } }", present));
            var fromGit = JObject.Parse(BridgePackage.Keep(Manifest("\"com.nonichcreate.playwarden\": \"1.0.0\""), present.Replace("2.0.0", Git)));

            Assert.That((string)kept["scopedRegistries"][0]["url"], Is.EqualTo("https://example.com"));
            Assert.That(kept["scopedRegistries"][0]["scopes"].ToString(Formatting.None), Is.EqualTo("[\"com.nonichcreate.playwarden\"]"));
            Assert.That(other["scopedRegistries"][0]["scopes"].ToString(Formatting.None), Is.EqualTo("[\"com.other\",\"com.nonichcreate.playwarden\"]"));
            Assert.That(fromGit["scopedRegistries"], Is.Null);
        }

        [Test]
        public void Commit_of_a_package_from_git_stays_also_when_the_checkpoint_has_no_lock_file()
        {
            const string Entry = "\"com.nonichcreate.playwarden\": { \"version\": \"" + Git + "\", \"source\": \"git\", \"hash\": \"abc\" }";
            const string Local = "\"com.nonichcreate.playwarden\": { \"version\": \"file:../x\", \"source\": \"local\" }";

            Assert.That((string)JObject.Parse(BridgePackage.Keep(null, Manifest(Entry)))["dependencies"]["com.nonichcreate.playwarden"]["hash"], Is.EqualTo("abc"));
            Assert.That(BridgePackage.Keep(null, Manifest(Local)), Is.Null);
        }

        [Test]
        public void Broken_file_is_not_guessed()
        {
            Assert.Throws(Is.InstanceOf<JsonException>(), () => BridgePackage.Keep("{ broken", Manifest("\"com.nonichcreate.playwarden\": \"1.0.0\"")));
            Assert.Throws(Is.InstanceOf<JsonException>(), () => BridgePackage.Keep("{}", "{ broken"));
        }

        private static string Manifest(string dependencies)
        {
            return "{ \"dependencies\": { " + dependencies + " }, \"testables\": [\"x\"] }";
        }
    }
}
