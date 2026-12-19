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
            EditorPrefs.DeleteKey(PrefsKey + ".stopped");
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

                // ScriptWrite is on by default and gets round the others: to be read without pointing at it.
                Assert.That(window.rootVisualElement.Q<Label>("warning-ScriptWrite").text, Does.Contain("gets round all other switches"));
                Assert.That(window.rootVisualElement.Q<Label>("warning-CodeExecution").text, Does.Contain("other switches do not limit it"));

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
        public void Stopped_agents_are_refused_whatever_the_switches_say_and_the_refusal_is_counted()
        {
            var policy = new AccessPolicy(PrefsKey);
            var tool = Tool();
            Assert.That(policy.IsStopped, Is.False);
            var changes = 0;
            policy.Changed += () => changes++;

            policy.Stop("test");
            policy.Stop("again");

            Assert.That(policy.IsStopped, Is.True);
            Assert.That(policy.StopReason, Is.EqualTo("test"), "A second press changes nothing.");
            Assert.That(policy.StoppedAt, Is.Not.Null);
            Assert.That(changes, Is.EqualTo(1));
            foreach (var call in new System.Action[] { () => policy.Demand(tool), () => policy.Demand("cut_tree", AccessLevel.ReadOnly), policy.CheckNotStopped })
            {
                var error = Assert.Throws<ToolException>(() => call());
                Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.AgentStopped));
                Assert.That(error.Message, Does.Contain("Nothing was changed"));
                Assert.That(error.Hint, Does.Contain("only the user can lift it").And.Contain("Window > Unity AI Bridge"));
            }

            Assert.That(policy.RefusedWhileStopped, Is.EqualTo(3));

            policy.Resume();
            policy.Resume();

            Assert.That(policy.IsStopped, Is.False);
            Assert.That(changes, Is.EqualTo(2));
            Assert.DoesNotThrow(() => policy.Demand(tool));
            Assert.That(policy.StoppedAt, Is.Null);
        }

        [Test]
        public void Stop_survives_a_reload_and_a_restart_of_the_editor_and_only_resume_lifts_it()
        {
            new AccessPolicy(PrefsKey).Stop("button");

            // What the next domain, or the next run of the editor, makes of the same settings.
            var loaded = new AccessPolicy(PrefsKey);

            Assert.That(loaded.IsStopped, Is.True);
            Assert.That(loaded.StopReason, Is.EqualTo("button"));
            Assert.That(loaded.StoppedAt.Value, Is.EqualTo(System.DateTime.UtcNow).Within(System.TimeSpan.FromMinutes(1)));
            Assert.That(Assert.Throws<ToolException>(() => loaded.Demand(Tool())).Code, Is.EqualTo(ToolErrorCodes.AgentStopped));
            // Neither a switch of a level nor of a tool takes it away.
            loaded.SetLevel(AccessLevel.ReadOnly, true);
            loaded.SetTool("cut_tree", true);
            Assert.That(new AccessPolicy(PrefsKey).IsStopped, Is.True);

            loaded.Resume();

            Assert.That(new AccessPolicy(PrefsKey).IsStopped, Is.False);
        }

        [TestCase("not json")]
        [TestCase("{}")]
        [TestCase("{\"at\":\"yesterday\",\"reason\":\"x\"}")]
        public void Stop_that_cannot_be_read_stays_a_stop(string stored)
        {
            EditorPrefs.SetString(PrefsKey + ".stopped", stored);
            LogAssert.Expect(LogType.Error, new Regex("so they stay stopped"));

            var policy = new AccessPolicy(PrefsKey);

            Assert.That(policy.IsStopped, Is.True);
            Assert.That(Assert.Throws<ToolException>(() => policy.Demand(Tool())).Code, Is.EqualTo(ToolErrorCodes.AgentStopped));
        }

        [Test]
        public void Switches_of_the_window_and_of_the_preferences_page_are_the_same_ones()
        {
            var policy = new AccessPolicy(PrefsKey);
            var registry = ToolRegistry.Build(new[] { ToolTestHelper.Candidate(typeof(AccessPolicyTests), nameof(CutTree), CutTreeAttribute) });
            // A toggle tells about its change only when it is in a window.
            var window = ScriptableObject.CreateInstance<EditorWindow>();
            window.Show();
            var root = window.rootVisualElement;
            var view = new AccessView(policy);
            view.AddLevels(root);
            view.AddTools(root, registry);

            try
            {
                policy.SetLevel(AccessLevel.AssetWrite, false);
                policy.SetTool("cut_tree", false);
                policy.SetCategory("Garden", false);
                Assert.That(root.Q<Toggle>("AssetWrite").value, Is.True, "Nothing has told the view yet.");
                view.Sync();

                Assert.That(root.Q<Toggle>("AssetWrite").value, Is.False);
                Assert.That(root.Q<Toggle>("cut_tree").value, Is.False);
                Assert.That(root.Q<Toggle>("Garden").value, Is.False);
                Assert.That(root.Q<Toggle>("cut_tree").enabledSelf, Is.True);
                Assert.That(root.Q<Toggle>("cut_tree").parent.enabledSelf, Is.False, "The tools of a category that is off cannot be switched.");

                root.Q<Toggle>("AssetWrite").value = true;
                Assert.That(policy.IsLevelEnabled(AccessLevel.AssetWrite), Is.True);
            }
            finally
            {
                window.Close();
            }
        }

        [Test]
        public void Tools_can_be_found_by_a_part_of_the_name_or_of_the_category()
        {
            var policy = new AccessPolicy(PrefsKey);
            var registry = ToolRegistry.Build(new[] { ToolTestHelper.Candidate(typeof(AccessPolicyTests), nameof(CutTree), CutTreeAttribute) });
            var view = new AccessView(policy);

            var byName = new VisualElement();
            view.AddTools(byName, registry, "CUT");
            Assert.That(view.ListedTools, Is.EqualTo(1));
            Assert.That(byName.Q<Toggle>("cut_tree"), Is.Not.Null);

            var byCategory = new VisualElement();
            view.AddTools(byCategory, registry, "garde");
            Assert.That(view.ListedTools, Is.EqualTo(1));

            var none = new VisualElement();
            view.AddTools(none, registry, "plant");
            Assert.That(view.ListedTools, Is.Zero);
            Assert.That(none.Q<Toggle>("cut_tree"), Is.Null);
            Assert.That(none.Q<Label>().text, Is.EqualTo("No tool matches."));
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
