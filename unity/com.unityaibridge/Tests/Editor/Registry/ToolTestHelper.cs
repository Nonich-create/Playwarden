using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Tests.Registry
{
    /// <summary>
    /// Builds registries from plain methods. Methods with a real [BridgeTool] would show up
    /// among the tools of the test project.
    /// </summary>
    internal static class ToolTestHelper
    {
        /// <summary>The tool gets the name of the method unless the attribute is given.</summary>
        public static (MethodInfo, BridgeToolAttribute) Candidate(Type owner, string method, BridgeToolAttribute attribute = null)
        {
            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var info = owner.GetMethod(method, any);
            Assert.That(info, Is.Not.Null, $"{owner.Name}.{method}");
            return (info, attribute ?? new BridgeToolAttribute(method, "Test tool"));
        }

        public static ToolDefinition Tool(Type owner, string method, BridgeToolAttribute attribute = null)
        {
            return ToolRegistry.Build(new[] { Candidate(owner, method, attribute) }).Tools.Single();
        }

        public static ToolContext Context(CancellationToken cancellationToken = default, Action<float, string> progress = null)
        {
            return new ToolContext("r1", null, null, null, null, progress, cancellationToken);
        }
    }
}
