using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Registry
{
    public class ToolRegistryTests
    {
        [Test]
        public void Annotated_methods_are_collected_after_the_domain_load()
        {
            Assert.That(ToolRegistry.Current, Is.Not.Null);
            Assert.That(ToolRegistry.Current.TryGet("test_registry_probe", out var tool), Is.True);

            var descriptor = tool.ToDescriptor();

            Assert.That(descriptor.Description, Is.EqualTo("Proves that the registry finds annotated methods"));
            Assert.That(descriptor.Category, Is.EqualTo("Tests"));
            Assert.That(descriptor.Access, Is.EqualTo("ReadOnly"));
            Assert.That(descriptor.Modes, Is.EqualTo("Any"));
            Assert.That(descriptor.Destructive, Is.True);
            Assert.That(descriptor.Version, Is.EqualTo("2.1"));
            // The service is registered from [InitializeOnLoadMethod], that is, before the tools are collected.
            Assert.That(descriptor.InputSchema["properties"], Is.Empty);
        }

        [Test]
        public void Of_two_tools_with_one_name_only_the_first_by_full_name_stays()
        {
            var attribute = new BridgeToolAttribute("same", "");
            var first = ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Alpha), attribute);
            var second = ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Beta), attribute);

            foreach (var order in new[] { new[] { first, second }, new[] { second, first } })
            {
                LogAssert.Expect(LogType.Error, new Regex(@"Tool 'same' \(.*Methods\.Beta\).*already taken by .*Methods\.Alpha"));
                var registry = ToolRegistry.Build(order);

                Assert.That(registry.Tools.Select(t => t.Method.Name), Is.EqualTo(new[] { nameof(Methods.Alpha) }));
            }
        }

        [Test]
        public void Built_in_tool_wins_over_a_tool_of_the_project_with_its_name()
        {
            // By the full name alone the tool of the project would be the first one.
            var builtIn = ToolTestHelper.Candidate(typeof(ConsoleTools), nameof(ConsoleTools.ClearConsole), new BridgeToolAttribute("clear_console", ""));
            var foreign = ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Alpha), new BridgeToolAttribute("clear_console", ""));
            var alone = ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Beta));
            Assert.That(string.CompareOrdinal(typeof(Methods).FullName, typeof(ConsoleTools).FullName), Is.LessThan(0));

            foreach (var order in new[] { new[] { builtIn, foreign, alone }, new[] { alone, foreign, builtIn } })
            {
                LogAssert.Expect(LogType.Error, new Regex(@"Tool 'clear_console' \(.*Methods\.Alpha\).*already taken by UnityAiBridge\.Tools\.ConsoleTools\.ClearConsole"));
                var registry = ToolRegistry.Build(order);

                Assert.That(
                    registry.Tools.Select(t => t.Method.Name), Is.EqualTo(new[] { nameof(Methods.Beta), nameof(ConsoleTools.ClearConsole) }));
            }
        }

        [TestCase(nameof(Methods.TakesGameObject), "parameter 'target'.*Objects.Resolve<GameObject>")]
        [TestCase(nameof(Methods.TakesUnknownService), "parameter 'service'.*ToolServices.Register")]
        [TestCase(nameof(Methods.TakesRecursiveDto), "Node.Children: Node contains itself")]
        [TestCase(nameof(Methods.TakesOut), "parameter 'value'")]
        [TestCase(nameof(Methods.TakesGrid), "parameter 'grid'")]
        [TestCase(nameof(Methods.TakesNumberedKeys), "parameter 'map'")]
        [TestCase(nameof(Methods.TakesObject), "parameter 'value'")]
        [TestCase(nameof(Methods.ReturnsNothing), "return type Void")]
        [TestCase(nameof(Methods.ReturnsPlainTask), "return type Task")]
        [TestCase(nameof(Methods.ReturnsCoroutine), "return type IEnumerator")]
        [TestCase(nameof(Methods.ReturnsUnityObject), "return type GameObject")]
        [TestCase(nameof(Methods.Generic), "not generic")]
        [TestCase(nameof(Methods.Instance), "must be static")]
        public void Unsupported_signature_excludes_only_that_tool(string method, string reason)
        {
            LogAssert.Expect(LogType.Error, new Regex($@"^\[AI Bridge\] Tool '{method}' .*{reason}"));

            var registry = ToolRegistry.Build(new[]
            {
                ToolTestHelper.Candidate(typeof(Methods), method),
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Alpha))
            });

            Assert.That(registry.Tools.Select(t => t.Name), Is.EqualTo(new[] { nameof(Methods.Alpha) }));
        }

        [TestCase("")]
        [TestCase("with space")]
        [TestCase(null)]
        public void Invalid_name_excludes_the_tool(string name)
        {
            LogAssert.Expect(LogType.Error, new Regex("the name must be 1 to 64"));

            var registry = ToolRegistry.Build(new[]
            {
                ToolTestHelper.Candidate(typeof(Methods), nameof(Methods.Alpha), new BridgeToolAttribute(name, ""))
            });

            Assert.That(registry.Tools, Is.Empty);
        }

        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterProbe()
        {
            ToolServices.Register(new ProbeService());
        }

        [BridgeTool("test_registry_probe", "Proves that the registry finds annotated methods",
            Category = "Tests", Access = AccessLevel.ReadOnly, Destructive = true, Version = "2.1")]
        private static ToolResult Probe(ProbeService service)
        {
            return ToolResult.Ok();
        }

        private sealed class ProbeService
        {
        }

        private interface IService
        {
        }

        private sealed class Node
        {
            public List<Node> Children { get; set; }
        }

        private sealed class Methods
        {
            public static ToolResult Alpha() => ToolResult.Ok();

            public static ToolResult Beta() => ToolResult.Ok();

            public static ToolResult TakesGameObject(GameObject target) => ToolResult.Ok();

            public static ToolResult TakesUnknownService(IService service) => ToolResult.Ok();

            public static ToolResult TakesRecursiveDto(Node root) => ToolResult.Ok();

            public static ToolResult TakesOut(out int value)
            {
                value = 0;
                return ToolResult.Ok();
            }

            public static ToolResult TakesGrid(int[,] grid) => ToolResult.Ok();

            public static ToolResult TakesNumberedKeys(Dictionary<int, string> map) => ToolResult.Ok();

            public static ToolResult TakesObject(object value) => ToolResult.Ok();

            public static void ReturnsNothing()
            {
            }

            public static Task ReturnsPlainTask() => Task.CompletedTask;

            public static IEnumerator ReturnsCoroutine()
            {
                yield break;
            }

            public static GameObject ReturnsUnityObject() => null;

            public static ToolResult Generic<T>() => ToolResult.Ok();

            public ToolResult Instance() => ToolResult.Ok();
        }
    }
}
