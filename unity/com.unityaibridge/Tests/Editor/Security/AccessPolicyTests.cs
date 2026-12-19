using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Tests.Security
{
    public class AccessPolicyTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.access";

        [SetUp]
        [TearDown]
        public void Clean()
        {
            EditorPrefs.DeleteKey(PrefsKey);
        }

        [Test]
        public void First_four_levels_are_on_by_default()
        {
            var policy = new AccessPolicy(PrefsKey);

            var enabled = System.Enum.GetValues(typeof(AccessLevel)).Cast<AccessLevel>().Where(policy.IsLevelEnabled);

            Assert.That(enabled, Is.EqualTo(new[]
            {
                AccessLevel.ReadOnly, AccessLevel.SceneWrite, AccessLevel.AssetWrite, AccessLevel.ScriptWrite
            }));
        }

        [Test]
        public void Changes_survive_a_restart()
        {
            var policy = new AccessPolicy(PrefsKey);
            policy.SetLevel(AccessLevel.SceneWrite, false);
            policy.SetLevel(AccessLevel.CodeExecution, true);
            policy.SetCategory("Scene", false);
            policy.SetTool("save_scene", false);
            policy.SetTool("get_scene", false);
            policy.SetTool("get_scene", true);

            var loaded = new AccessPolicy(PrefsKey);

            Assert.That(loaded.IsLevelEnabled(AccessLevel.SceneWrite), Is.False);
            Assert.That(loaded.IsLevelEnabled(AccessLevel.CodeExecution), Is.True);
            Assert.That(loaded.IsLevelEnabled(AccessLevel.ReadOnly), Is.True);
            Assert.That(loaded.IsCategoryEnabled("scene"), Is.False);
            Assert.That(loaded.IsToolEnabled("save_scene"), Is.False);
            Assert.That(loaded.IsToolEnabled("get_scene"), Is.True);
        }

        [Test]
        public void Refusal_names_the_switch_that_is_off()
        {
            var policy = new AccessPolicy(PrefsKey);
            var tool = Tool();
            Assert.DoesNotThrow(() => policy.Demand(tool));

            policy.SetTool("cut_tree", false);
            AssertDenied(policy, tool, "the tool 'cut_tree' is turned off");

            policy.SetCategory("Garden", false);
            AssertDenied(policy, tool, "the category 'Garden' is turned off");

            policy.SetLevel(AccessLevel.AssetWrite, false);
            AssertDenied(policy, tool, "the access level 'AssetWrite' is turned off");
        }

        [Test]
        public void Level_that_a_call_turned_out_to_need_is_refused_in_the_same_way()
        {
            var policy = new AccessPolicy(PrefsKey);
            Assert.DoesNotThrow(() => policy.Demand("cut_tree", AccessLevel.ScriptWrite));

            policy.SetLevel(AccessLevel.ScriptWrite, false);
            var error = Assert.Throws<ToolException>(() => policy.Demand("cut_tree", AccessLevel.ScriptWrite));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(error.Message, Does.Contain("'cut_tree'").And.Contain("'ScriptWrite'"));
            Assert.That(error.Hint, Does.Contain("Preferences > AI Bridge > ScriptWrite"));
        }

        [TestCase("not json")]
        [TestCase("{}")]
        [TestCase("{\"levels\":[\"NoSuchLevel\"],\"disabledCategories\":[],\"disabledTools\":[]}")]
        public void Unreadable_settings_turn_everything_off(string stored)
        {
            EditorPrefs.SetString(PrefsKey, stored);
            LogAssert.Expect(LogType.Error, new Regex("all tools are turned off"));

            var policy = new AccessPolicy(PrefsKey);

            Assert.That(policy.IsLevelEnabled(AccessLevel.ReadOnly), Is.False);
        }

        [Test]
        public void Switches_of_the_preferences_page_change_the_policy()
        {
            var policy = new AccessPolicy(PrefsKey);
            var registry = ToolRegistry.Build(new[] { ToolTestHelper.Candidate(typeof(AccessPolicyTests), nameof(CutTree), CutTreeAttribute) });
            var window = ScriptableObject.CreateInstance<EditorWindow>();
            try
            {
                window.Show();
                BridgePreferencesProvider.Fill(window.rootVisualElement, policy, registry);

                Click(window, "AssetWrite");
                Click(window, "BuildExecution");
                Click(window, "cut_tree");
                Click(window, "Garden");

                Assert.That(policy.IsLevelEnabled(AccessLevel.AssetWrite), Is.False);
                Assert.That(policy.IsLevelEnabled(AccessLevel.BuildExecution), Is.True);
                Assert.That(policy.IsToolEnabled("cut_tree"), Is.False);
                Assert.That(policy.IsCategoryEnabled("Garden"), Is.False);
                Assert.That(window.rootVisualElement.Q<Toggle>("cut_tree").enabledInHierarchy, Is.False);
            }
            finally
            {
                window.Close();
            }
        }

        [Test]
        public void Instance_id_depends_only_on_the_project_path()
        {
            var id = ProjectIdentity.ComputeId(@"C:\Games\Forest", true);

            Assert.That(id, Does.Match("^[0-9a-f]{12}$"));
            Assert.That(ProjectIdentity.ComputeId("c:/games/forest/", true), Is.EqualTo(id));
            Assert.That(ProjectIdentity.ComputeId("c:/games/forest2", true), Is.Not.EqualTo(id));
            Assert.That(ProjectIdentity.ComputeId("C:/Games/Forest", false), Is.Not.EqualTo(id));
            Assert.That(ProjectIdentity.InstanceId, Does.Match("^[0-9a-f]{12}$"));
        }

        private static BridgeToolAttribute CutTreeAttribute =>
            new BridgeToolAttribute("cut_tree", "") { Category = "Garden", Access = AccessLevel.AssetWrite };

        private static ToolResult CutTree() => ToolResult.Ok();

        private static ToolDefinition Tool()
        {
            return ToolTestHelper.Tool(typeof(AccessPolicyTests), nameof(CutTree), CutTreeAttribute);
        }

        private static void Click(EditorWindow window, string toggle)
        {
            var element = window.rootVisualElement.Q<Toggle>(toggle);
            Assert.That(element, Is.Not.Null, toggle);
            element.value = !element.value;
        }

        private static void AssertDenied(AccessPolicy policy, ToolDefinition tool, string reason)
        {
            var error = Assert.Throws<ToolException>(() => policy.Demand(tool));
            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(error.Message, Does.EndWith(reason + "."));
        }
    }
}
