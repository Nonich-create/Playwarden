using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests
{
    public class TypeToolsTests
    {
        private const string Ns = "UnityAiBridge.Tests.Components.";
        private const string ProbeFile = "Packages/com.unityaibridge/Tests/Components/TypeProbe.cs";

        [Test]
        public void Tools_only_read()
        {
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>().Where(m => m.DeclaringType == typeof(TypeTools))
                .Select(m => (BridgeToolAttribute)System.Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))).ToList();

            Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[] { "find_types", "get_type_info" }));
            Assert.That(tools.Select(t => t.Access), Is.All.EqualTo(AccessLevel.ReadOnly));
        }

        [Test]
        public void Classes_of_the_project_are_found_by_a_part_of_the_name_with_their_script_files()
        {
            var found = TypeTools.FindTypes("typeprobe");

            Assert.That(found.Types.Select(t => t.FullName), Is.EqualTo(new[] { Ns + "TypeProbe", Ns + "TypeProbeChild" }));
            var probe = found.Types[0];
            Assert.That(probe.Source, Is.EqualTo(ProbeFile));
            Assert.That(probe.IsComponent, Is.True);
            Assert.That(probe.Kind, Is.EqualTo("class"));
            Assert.That(probe.BaseType, Is.EqualTo("UnityEngine.MonoBehaviour"));
            Assert.That(probe.Assembly, Is.EqualTo("UnityAiBridge.TestComponents"));
            Assert.That(found.Types[1].Source, Is.Null, "Only a file that is named as the class is known.");
        }

        [Test]
        public void Types_that_derive_from_a_class_or_implement_an_interface_are_listed()
        {
            var children = TypeTools.FindTypes(baseType: "TypeProbe");
            var shapes = TypeTools.FindTypes(baseType: Ns + "IShape");

            Assert.That(children.Types.Select(t => t.FullName), Is.EqualTo(new[] { Ns + "TypeProbeChild" }));
            Assert.That(shapes.Types.Select(t => t.FullName), Is.EqualTo(new[] { Ns + "AbstractShape", Ns + "Circle", Ns + "Group" }));
            Assert.That(shapes.Types.Single(t => t.FullName.EndsWith("AbstractShape")).IsAbstract, Is.True);
            Assert.That(shapes.Types.Single(t => t.FullName.EndsWith("Circle")).IsAbstract, Is.False);
            var components = TypeTools.FindTypes("Probe", "MonoBehaviour");
            Assert.That(components.Types.Select(t => t.FullName), Does.Contain(Ns + "TypeProbe").And.Contain(Ns + "PropertyProbe"));
            Assert.That(components.Types.Select(t => t.FullName), Does.Not.Contain(Ns + "ReferenceProbe"), "That one is a ScriptableObject.");
            Assert.That(TypeTools.FindTypes(baseType: "ScriptableObject", query: "Probe").Types.Select(t => t.FullName), Does.Contain(Ns + "ReferenceProbe"));
        }

        [Test]
        public void Classes_of_unity_are_left_out_unless_they_are_asked_for()
        {
            // The bridge itself is a package of this project, and its results have such names too (RigidbodyResult).
            Assert.That(TypeTools.FindTypes("Rigidbody").Types.Select(t => t.FullName), Has.None.StartsWith("UnityEngine."));
            Assert.That(TypeTools.FindTypes("Rigidbody", includeEngine: true).Types.Select(t => t.FullName), Does.Contain("UnityEngine.Rigidbody"));
        }

        [Test]
        public void List_goes_on_with_the_cursor()
        {
            var first = TypeTools.FindTypes("Probe", limit: 2);
            var second = TypeTools.FindTypes("Probe", limit: 2, cursor: first.NextCursor);

            Assert.That(first.Types.Count, Is.EqualTo(2));
            Assert.That(first.Total, Is.GreaterThan(2));
            Assert.That(second.Total, Is.EqualTo(first.Total));
            Assert.That(second.Types.Select(t => t.FullName), Does.Not.Contain(first.Types[0].FullName));
            Assert.That(TypeTools.FindTypes("Probe", limit: 500).NextCursor, Is.Null);
            var tooMany = Assert.Throws<ToolException>(() => TypeTools.FindTypes(limit: 501));
            Assert.That(tooMany.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
        }

        [Test]
        public void Base_that_does_not_exist_or_is_not_one_is_refused()
        {
            var none = Assert.Throws<ToolException>(() => TypeTools.FindTypes(baseType: "NoSuchBase"));
            var twin = Assert.Throws<ToolException>(() => TypeTools.FindTypes(baseType: "Twin"));

            Assert.That(none.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(twin.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(twin.Message, Does.Contain(Ns + "First.Twin").And.Contain(Ns + "Second.Twin"));
        }

        [Test]
        public void Info_tells_what_unity_serializes_and_the_public_members()
        {
            var info = TypeTools.GetTypeInfo("TypeProbe");

            Assert.That(info.Type.Source, Is.EqualTo(ProbeFile));
            Assert.That(info.Interfaces, Is.EqualTo(new[] { "IDisposable" }));
            Assert.That(info.SerializedFields.Select(f => f.Name), Is.EquivalentTo(new[] { "speed", "names", "label", "hid", "reference" }),
                "Not the static, the constant, the read-only, the dictionary, [NonSerialized], and the private without [SerializeField].");
            Assert.That(info.SerializedFields.Single(f => f.Name == "hid").Hidden, Is.True);
            Assert.That(info.SerializedFields.Single(f => f.Name == "speed").Hidden, Is.Null);
            Assert.That(info.SerializedFields.Single(f => f.Name == "names").Type, Is.EqualTo("List<String>"));
            Assert.That(info.Fields, Does.Contain("const Int32 Max").And.Contain("static Int32 Count").And.Contain("Int32 speed"));
            Assert.That(info.Fields, Does.Not.Contain("String label"), "Only what is public.");
            Assert.That(info.Properties, Is.EqualTo(new[] { "Int32 Health { get; set; }" }));
            Assert.That(info.Methods, Is.EquivalentTo(new[] { "void Heal(Int32 amount)", "static void ResetCount()", "void Dispose()" }));
            Assert.That(info.Events, Is.EqualTo(new[] { "Action Died" }));
            Assert.That(info.Truncated, Is.Null);
        }

        [Test]
        public void Fields_of_base_classes_of_the_project_are_serialized_fields_of_the_derived_class()
        {
            var child = TypeTools.GetTypeInfo(Ns + "TypeProbeChild");
            var inherited = TypeTools.GetTypeInfo("TypeProbeChild", includeInherited: true);

            Assert.That(child.SerializedFields.Select(f => f.Name), Is.EquivalentTo(new[] { "speed", "names", "label", "hid", "reference", "offset" }));
            Assert.That(child.Interfaces, Is.Null, "The base class has it already.");
            Assert.That(child.Methods, Is.Empty);
            Assert.That(inherited.Methods, Does.Contain("void Heal(Int32 amount)"));
        }

        [Test]
        public void Classes_of_unity_enums_and_interfaces_are_described_too()
        {
            var body = TypeTools.GetTypeInfo("UnityEngine.Rigidbody");
            var mood = TypeTools.GetTypeInfo("Mood");
            var shape = TypeTools.GetTypeInfo("IShape");

            Assert.That(body.Type.Source, Is.Null);
            Assert.That(body.Type.BaseType, Is.EqualTo("UnityEngine.Component"));
            Assert.That(body.Properties, Does.Contain("Single mass { get; set; }"));
            Assert.That(body.SerializedFields, Is.Empty);
            Assert.That(body.Note, Does.Contain("not listed").And.Contain("get_component_properties").And.Contain("get_asset"));
            Assert.That(TypeTools.GetTypeInfo("UnityEngine.Material").Note, Is.EqualTo(body.Note));
            Assert.That(mood.Type.Kind, Is.EqualTo("enum"));
            Assert.That(mood.Fields, Does.Contain("const Mood Angry"));
            Assert.That(shape.Type.Kind, Is.EqualTo("interface"));
            Assert.That(shape.SerializedFields, Is.Empty);
            foreach (var type in new[] { "Mood", "IShape", "TypeProbe", "ReferenceProbe", "UnityEngine.Vector3" })
            {
                Assert.That(TypeTools.GetTypeInfo(type).Note, Is.Null, type);
            }
        }

        [Test]
        public void Name_is_found_in_any_case_with_a_nested_class_and_an_assembly_and_is_refused_when_wrong()
        {
            Assert.That(TypeTools.GetTypeInfo(Ns + "Second.Twin+Nested").Type.FullName, Is.EqualTo(Ns + "Second.Twin+Nested"));
            Assert.That(TypeTools.GetTypeInfo(Ns + "second.twin.nested").Type.FullName, Is.EqualTo(Ns + "Second.Twin+Nested"));
            Assert.That(TypeTools.GetTypeInfo("typeprobe, UnityAiBridge.TestComponents").Type.FullName, Is.EqualTo(Ns + "TypeProbe"));

            var twin = Assert.Throws<ToolException>(() => TypeTools.GetTypeInfo("Twin"));
            var none = Assert.Throws<ToolException>(() => TypeTools.GetTypeInfo("NoSuchType"));
            var wrongAssembly = Assert.Throws<ToolException>(() => TypeTools.GetTypeInfo("TypeProbe, UnityEngine.CoreModule"));
            var empty = Assert.Throws<ToolException>(() => TypeTools.GetTypeInfo(" "));

            Assert.That(twin.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(new[] { none.Code, wrongAssembly.Code, empty.Code }, Is.All.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(none.Hint, Does.Contain("find_types").And.Contain("recompile"));
        }
    }
}
