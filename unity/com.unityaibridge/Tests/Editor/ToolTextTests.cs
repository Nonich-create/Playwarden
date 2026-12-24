using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>An agent calls what a description, an error or a hint names, so the name must be the one of a tool.</summary>
    public class ToolTextTests
    {
        private static readonly string[] ToolsOfTheServer = { "get_editor_status", "select_unity_instance", "get_operation", "cancel_operation", "execute_csharp", "open_unity_project", "restart_unity_editor" };

        // Examples in comments.
        private static readonly string[] OtherWords = { "tree_count", "generate_forest" };

        [Test]
        public void Every_tool_that_a_text_of_the_package_names_exists()
        {
            var assemblies = new[] { "UnityAiBridge.Tools", "UnityAiBridge.Tools.UGui", "UnityAiBridge.Tools.TestRunner", "UnityAiBridge.Editor", "UnityAiBridge.Tools.Navigation" };
            var known = new HashSet<string>(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => assemblies.Contains(m.Module.Assembly.GetName().Name))
                .Select(m => ((BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))).Name)
                .Concat(ToolsOfTheServer)
                .Concat(OtherWords));

            // bake_navmesh is there only with the optional package; texts that name it say that it needs the package.
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Unity.AI.Navigation"))
            {
                known.Add("bake_navmesh");
            }

            var root = Path.GetFullPath("Packages/com.unityaibridge");

            var unknown = new[] { "Tools", "Tools.UGui", "Tools.TestRunner", "Editor", "Sdk", "Tools.Navigation" }
                .SelectMany(folder => Directory.GetFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
                .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"\b[a-z]+(_[a-z]+)+\b").Cast<Match>().Select(m => Path.GetFileName(file) + ": " + m.Value))
                .Where(found => !known.Contains(found.Substring(found.IndexOf(' ') + 1)))
                .Distinct();

            Assert.That(known, Does.Contain("get_component_properties").And.Contain("undo_operation"));
            Assert.That(unknown, Is.Empty);
        }
    }
}
