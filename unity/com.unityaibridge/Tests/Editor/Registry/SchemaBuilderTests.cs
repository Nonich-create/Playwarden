using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests.Registry
{
    public class SchemaBuilderTests
    {
        [TestCase(typeof(string), "{'type':'string'}")]
        [TestCase(typeof(bool), "{'type':'boolean'}")]
        [TestCase(typeof(int), "{'type':'integer'}")]
        [TestCase(typeof(ulong), "{'type':'integer'}")]
        [TestCase(typeof(float), "{'type':'number'}")]
        [TestCase(typeof(decimal), "{'type':'number'}")]
        [TestCase(typeof(int?), "{'type':['integer','null']}")]
        [TestCase(typeof(Shape), "{'type':'string','enum':['Cube','Sphere']}")]
        [TestCase(typeof(Shape?), "{'type':['string','null'],'enum':['Cube','Sphere',null]}")]
        [TestCase(typeof(int[]), "{'type':'array','items':{'type':'integer'}}")]
        [TestCase(typeof(List<Shape>), "{'type':'array','items':{'type':'string','enum':['Cube','Sphere']}}")]
        [TestCase(typeof(IReadOnlyList<string>), "{'type':'array','items':{'type':'string'}}")]
        [TestCase(typeof(Dictionary<string, float>), "{'type':'object','additionalProperties':{'type':'number'}}")]
        [TestCase(typeof(Dictionary<string, JToken>), "{'type':'object','additionalProperties':{}}")]
        [TestCase(typeof(JToken), "{}")]
        [TestCase(typeof(JObject), "{'type':'object'}")]
        [TestCase(typeof(JArray), "{'type':'array','items':{}}")]
        [TestCase(typeof(Vector2),
            "{'type':'object','properties':{'x':{'type':'number'},'y':{'type':'number'}},'required':['x','y'],'additionalProperties':false}")]
        public void Type_is_described(Type type, string expected)
        {
            AssertJson(SchemaBuilder.ForType(type), expected);
        }

        [TestCase(typeof(Vector3), "x,y,z", "x,y,z")]
        [TestCase(typeof(Vector4), "x,y,z,w", "x,y,z,w")]
        [TestCase(typeof(Quaternion), "x,y,z,w", "x,y,z,w")]
        [TestCase(typeof(Color), "r,g,b,a", "r,g,b")]
        public void Unity_struct_is_described_by_its_fields(Type type, string fields, string required)
        {
            var schema = SchemaBuilder.ForType(type);

            Assert.That(string.Join(",", ((JObject)schema["properties"]).Properties().Select(p => p.Name)), Is.EqualTo(fields));
            Assert.That(string.Join(",", schema["required"]), Is.EqualTo(required));
        }

        [Test]
        public void Dto_follows_the_serializer()
        {
            AssertJson(SchemaBuilder.ForType(typeof(Item)), @"{
                'type':'object',
                'properties':{
                    'title':{'type':'string','description':'Shown to the player'},
                    'Keep_me':{'type':['integer','null']},
                    'first':{'$INNER':0},
                    'second':{'$INNER':0}
                },
                'required':['title'],
                'additionalProperties':false}"
                .Replace("{'$INNER':0}",
                    "{'type':'object','properties':{'amount':{'type':'integer'}},'additionalProperties':false}"));
        }

        [Test]
        public void Parameters_carry_descriptions_and_defaults_and_hide_injected_ones()
        {
            var schema = ToolTestHelper.Tool(typeof(Methods), nameof(Methods.Plant)).InputSchema;

            AssertJson(schema, @"{
                'type':'object',
                'properties':{
                    'count':{'type':'integer','description':'How many'},
                    'shape':{'type':'string','enum':['Cube','Sphere'],'default':'Sphere'},
                    'other':{'type':['string','null'],'enum':['Cube','Sphere',null],'default':'Sphere'},
                    'radius':{'type':'number','default':1.5},
                    'parent':{'type':'string'},
                    'seed':{'type':['integer','null']},
                    'offset':{'type':'object',
                        'properties':{'x':{'type':'number'},'y':{'type':'number'}},
                        'required':['x','y'],'additionalProperties':false,'default':{'x':0.0,'y':0.0}}
                },
                'required':['count'],
                'additionalProperties':false}");
        }

        private static void AssertJson(JObject actual, string expected)
        {
            Assert.That(actual.ToString(Formatting.Indented), Is.EqualTo(JObject.Parse(expected).ToString(Formatting.Indented)));
        }

        private enum Shape
        {
            Cube,
            Sphere
        }

        private sealed class Item
        {
            [JsonProperty(Required = Required.Always)]
            [ToolParam("Shown to the player")]
            public string Title;

            [JsonProperty("Keep_me")]
            public int? Renamed { get; set; }

            // The same type twice is not recursion.
            public Inner First { get; set; }

            public Inner Second { get; set; }

            [JsonIgnore]
            public int Hidden { get; set; }

            public int Computed => 1;
        }

        private sealed class Inner
        {
            public int Amount { get; set; }
        }

        private static class Methods
        {
            public static ToolResult Plant(
                ToolContext context,
                [ToolParam("How many")] int count,
                Shape shape = Shape.Sphere,
                Shape? other = Shape.Sphere,
                float radius = 1.5f,
                string parent = null,
                int? seed = null,
                Vector2 offset = default,
                CancellationToken cancellationToken = default) => ToolResult.Ok();
        }
    }
}
