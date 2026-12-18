using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests.Registry
{
    public class ArgumentBinderTests
    {
        [Test]
        public void Missing_and_null_arguments_get_defaults()
        {
            var expected = new object[] { 3, Shape.Sphere, 1.5f, null, null, Vector3.zero, null };

            Assert.That(Bind(nameof(Methods.Simple), "{'count':3}"), Is.EqualTo(expected));
            Assert.That(
                Bind(nameof(Methods.Simple), "{'count':3,'shape':null,'radius':null,'parent':null,'seed':null,'offset':null}"),
                Is.EqualTo(expected));
        }

        [Test]
        public void Given_arguments_are_converted()
        {
            // 4.0 is how some clients write an integer.
            var values = Bind(nameof(Methods.Simple),
                "{'count':4.0,'shape':'cube','radius':2,'parent':'/Root','seed':7,'offset':{'x':1,'y':2.5,'z':-3},'tint':{'r':1,'g':0,'b':0}}");

            Assert.That(values, Is.EqualTo(new object[]
            {
                4, Shape.Cube, 2f, "/Root", 7, new Vector3(1, 2.5f, -3), new Color(1, 0, 0, 1)
            }));
        }

        [Test]
        public void Dto_with_a_nested_list_is_converted()
        {
            var order = (Order)Bind(nameof(Methods.Nested), @"{'order':{
                'buyer':'Ann',
                'lines':[{'item':'Apple','amount':2},{'item':'Pear'}],
                'prices':{'Apple':1.5}}}")[0];

            Assert.That(order.Buyer, Is.EqualTo("Ann"));
            Assert.That(order.Lines.Select(l => (l.Item, l.Amount)), Is.EqualTo(new[] { ("Apple", 2), ("Pear", 1) }));
            Assert.That(order.Prices["Apple"], Is.EqualTo(1.5f));
        }

        [Test]
        public void Free_form_json_arrives_unchanged()
        {
            const string values = "{'a':null,'b':{'$type':'Game.Sword','when':'2026-12-17T10:00:00+03:00'},'c':[1,2]}";

            var bound = Bind(nameof(Methods.FreeForm), "{'values':" + values + ",'token':null}");

            Assert.That(JToken.DeepEquals(JObject.FromObject(bound[0]), Parse(values)), Is.True);
            Assert.That(((Dictionary<string, JToken>)bound[0])["a"].Type, Is.EqualTo(JTokenType.Null));
            Assert.That(((JToken)bound[1]).Type, Is.EqualTo(JTokenType.Null));
        }

        [TestCase("{'cuont':3}", "'cuont' is unknown; 'count' is required", "Did you mean 'count' instead of 'cuont'?")]
        [TestCase("{'count':1,'Radius':3}", "'Radius' is unknown", "Did you mean 'radius' instead of 'Radius'?")]
        [TestCase("{'count':1,'zzz':3}", "'zzz' is unknown", "Known names: count, shape, radius, parent, seed, offset, tint.")]
        [TestCase("{}", "'count' is required", null)]
        [TestCase("{'count':null}", "'count' is required", null)]
        [TestCase("{'count':'3'}", "'count' must be integer, got string", null)]
        [TestCase("{'count':1.5}", "'count' must be integer, got number 1.5", null)]
        [TestCase("{'count':1,'seed':true}", "'seed' must be integer or null, got boolean", null)]
        [TestCase("{'count':1,'shape':'Cone'}", "'shape' must be one of Cube, Sphere, got 'Cone'", null)]
        [TestCase("{'count':1,'shape':1}", "'shape' must be string, got number 1", null)]
        [TestCase("{'count':1,'offset':{'x':1,'y':2}}", "'offset.z' is required", null)]
        [TestCase("{'count':1,'offset':[1,2,3]}", "'offset' must be object, got array", null)]
        public void Wrong_arguments_are_explained(string args, string problem, string hint)
        {
            var error = Assert.Throws<ToolException>(() => Bind(nameof(Methods.Simple), args));

            Assert.That(error.Code, Is.EqualTo("INVALID_ARGUMENTS"));
            Assert.That(error.Message, Is.EqualTo($"Invalid arguments for 'Simple': {problem}."));
            Assert.That(error.Hint, Is.EqualTo(hint));
        }

        [TestCase("{'order':{'lines':[{'item':'Apple'},{'itm':'Pear'}]}}",
            "'order.lines[1].itm' is unknown; 'order.lines[1].item' is required",
            "Did you mean 'order.lines[1].item' instead of 'order.lines[1].itm'?")]
        [TestCase("{'order':{'lines':[null]}}", "'order.lines[0]' must be object, got null", null)]
        [TestCase("{'order':{'prices':{'Apple':'x'}}}", "'order.prices.Apple' must be number, got string", null)]
        public void Wrong_nested_value_is_reported_with_its_path(string args, string problem, string hint)
        {
            var error = Assert.Throws<ToolException>(() => Bind(nameof(Methods.Nested), args));

            Assert.That(error.Message, Is.EqualTo($"Invalid arguments for 'Nested': {problem}."));
            Assert.That(error.Hint, Is.EqualTo(hint));
        }

        [Test]
        public void Number_out_of_range_is_an_argument_error()
        {
            var error = Assert.Throws<ToolException>(() => Bind(nameof(Methods.Simple), "{'count':3000000000}"));

            Assert.That(error.Code, Is.EqualTo("INVALID_ARGUMENTS"));
            Assert.That(error.Message, Does.Contain("'count' is not accepted"));
        }

        [Test]
        public void Absent_args_object_is_an_empty_one()
        {
            var tool = ToolTestHelper.Tool(typeof(Methods), nameof(Methods.NoArguments));

            Assert.That(ArgumentBinder.Bind(tool, null), Is.Empty);
            var error = Assert.Throws<ToolException>(() => ArgumentBinder.Bind(tool, new JObject { ["x"] = 1 }));
            Assert.That(error.Hint, Is.EqualTo("The tool takes no arguments."));
        }

        private static object[] Bind(string method, string args)
        {
            return ArgumentBinder.Bind(ToolTestHelper.Tool(typeof(Methods), method), Parse(args));
        }

        // As the protocol parses it.
        private static JObject Parse(string json)
        {
            return JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings
            {
                DateParseHandling = DateParseHandling.None,
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore
            });
        }

        private enum Shape
        {
            Cube,
            Sphere
        }

        private sealed class Order
        {
            public string Buyer { get; set; }

            public List<Line> Lines { get; set; }

            public Dictionary<string, float> Prices { get; set; }
        }

        private sealed class Line
        {
            [JsonRequired]
            public string Item { get; set; }

            public int Amount { get; set; } = 1;
        }

        private static class Methods
        {
            public static ToolResult Simple(int count, Shape shape = Shape.Sphere, float radius = 1.5f, string parent = null,
                int? seed = null, Vector3 offset = default, Color? tint = null) => ToolResult.Ok();

            public static ToolResult Nested(Order order) => ToolResult.Ok();

            public static ToolResult FreeForm(Dictionary<string, JToken> values, JToken token) => ToolResult.Ok();

            public static ToolResult NoArguments() => ToolResult.Ok();
        }
    }
}
