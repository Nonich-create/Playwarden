using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Playwarden.Sdk;
using UnityEditor;

namespace Playwarden.Editor.Tests
{
    /// <summary>An agent calls what a description, an error or a hint names, so the name must be the one of a tool.</summary>
    public class ToolTextTests
    {
        private static readonly string[] ToolsOfTheServer = { "get_editor_status", "select_unity_instance", "get_operation", "cancel_operation", "execute_csharp", "open_unity_project", "restart_unity_editor", "get_tool_groups", "set_tool_groups" };

        // Examples in comments.
        private static readonly string[] OtherWords = { "tree_count", "generate_forest" };

        [Test]
        public void Every_tool_that_a_text_of_the_package_names_exists()
        {
            var assemblies = new[] { "Playwarden.Tools", "Playwarden.Tools.UGui", "Playwarden.Tools.TestRunner", "Playwarden.Editor", "Playwarden.Tools.Navigation", "Playwarden.Tools.Tilemap" };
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

            // So is create_rule_tile, with the package com.unity.2d.tilemap.extras 6.0 or newer.
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Playwarden.Tools.Tilemap"))
            {
                known.Add("create_rule_tile");
            }

            var root = Path.GetFullPath("Packages/com.nonichcreate.playwarden");

            var unknown = new[] { "Tools", "Tools.UGui", "Tools.TestRunner", "Editor", "Sdk", "Tools.Navigation", "Tools.Tilemap" }
                .SelectMany(folder => Directory.GetFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
                .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"\b[a-z]+(_[a-z]+)+\b").Cast<Match>().Select(m => Path.GetFileName(file) + ": " + m.Value))
                .Where(found => !known.Contains(found.Substring(found.IndexOf(' ') + 1)))
                .Distinct();

            Assert.That(known, Does.Contain("get_component_properties").And.Contain("undo_operation"));
            Assert.That(unknown, Is.Empty);
        }
    }
}
