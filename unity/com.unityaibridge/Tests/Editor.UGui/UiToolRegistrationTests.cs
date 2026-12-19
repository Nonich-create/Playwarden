using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Tools.UGui.Tests
{
    public class UiToolRegistrationTests
    {
        [Test]
        public void Tool_of_the_project_cannot_take_the_name_of_a_tool_for_ui()
        {
            // By the full name alone this class would be the first one.
            var foreign = (typeof(UiToolRegistrationTests).GetMethod(nameof(Foreign)), new BridgeToolAttribute("build_ui", ""));
            LogAssert.Expect(LogType.Error, new Regex("Tool 'build_ui' .*Foreign.* already taken by UnityAiBridge.Tools.UGui.UiTools.BuildUi"));

            var registry = ToolRegistry.Build(UiTestBase.Candidates().Append(foreign));

            Assert.That(registry.TryGet("build_ui", out var tool), Is.True);
            Assert.That(tool.Method.DeclaringType, Is.EqualTo(typeof(UiTools)));
        }

        public static ToolResult Foreign()
        {
            return ToolResult.Ok();
        }
    }
}
