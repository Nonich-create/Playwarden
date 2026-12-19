using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    public class StepReferencesTests
    {
        private static readonly List<(bool, JToken)> Results = new List<(bool, JToken)>
        {
            (true, JObject.Parse("{'id':'s:1','at':{'x':1.5},'copies':[{'id':'a'},{'id':'b'}],'m_Mass':2}")),
            (false, null),
            (true, null)
        };

        [TestCase("{'a':'$steps[0].id'}", "{'a':'s:1'}")]
        [TestCase("{'a':'$steps[0].at','b':'$steps[0].m_Mass'}", "{'a':{'x':1.5},'b':2}")]
        [TestCase("{'a':['$steps[0].copies[1].id',{'deep':'$steps[0].copies[0].id'}]}", "{'a':['b',{'deep':'a'}]}")]
        [TestCase("{'a':'$$steps[0].id','b':'see $steps[0].id','c':'$steps','d':null,'e':true}", "{'a':'$steps[0].id','b':'see $steps[0].id','c':'$steps','d':null,'e':true}")]
        public void Value_of_an_earlier_step_takes_the_place_of_the_reference(string args, string expected)
        {
            var given = JObject.Parse(args);

            StepReferences.Check(given, 3);
            var resolved = StepReferences.Resolve(given, Results);

            Assert.That(resolved.ToString(Formatting.None), Is.EqualTo(JObject.Parse(expected).ToString(Formatting.None)));
            Assert.That(given.ToString(Formatting.None), Is.EqualTo(JObject.Parse(args).ToString(Formatting.None)), "The arguments stay as the agent sent them.");
        }

        [TestCase("$steps[0]id")]
        [TestCase("$steps[0].")]
        [TestCase("$steps[-1].id")]
        [TestCase("$steps[x].id")]
        [TestCase("$steps[0].copies[last]")]
        [TestCase("$steps[0].id and more")]
        [TestCase("$steps[99999999999].id")]
        public void Broken_reference_is_refused_with_the_right_form(string reference)
        {
            var error = Assert.Throws<ToolException>(() => StepReferences.Check(new JObject { ["a"] = reference }, 3));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Does.Contain(reference));
            Assert.That(error.Hint, Does.Contain("$steps[0].id"));
        }

        [TestCase(1, false)]
        [TestCase(2, true)]
        [TestCase(3, true)]
        public void Reference_to_the_step_itself_or_a_later_one_is_refused(int step, bool refused)
        {
            var args = new JObject { ["a"] = new JArray($"$steps[{step}].id") };

            Assert.That(() => StepReferences.Check(args, 2), refused ? Throws.TypeOf<ToolException>() : Throws.Nothing);
        }

        [TestCase("$steps[0].name", "has: id, at, copies, m_Mass")]
        [TestCase("$steps[0].at.y", "'$steps[0].at' has: x")]
        [TestCase("$steps[0].copies[2].id", "a list of 2")]
        [TestCase("$steps[0].id.length", "is a string")]
        [TestCase("$steps[1].id", "Leave this step out")]
        [TestCase("$steps[2].id", "returned no data")]
        public void Missing_value_tells_what_there_is(string reference, string hint)
        {
            var error = Assert.Throws<ToolException>(() => StepReferences.Resolve(new JObject { ["a"] = reference }, Results));

            Assert.That(error.Message, Does.Contain(reference));
            Assert.That(error.Hint, Does.Contain(hint));
        }
    }
}
