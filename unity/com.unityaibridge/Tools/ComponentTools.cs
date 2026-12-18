#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class ComponentInfo
    {
        /// <summary>Null for a component whose script cannot be loaded.</summary>
        public string? Id { get; set; }

        /// <summary>The full class name.</summary>
        public string Type { get; set; } = "";

        /// <summary>Null for a component that has no switch.</summary>
        public bool? Enabled { get; set; }
    }

    public sealed class ComponentList
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        /// <summary>In the order of the Inspector.</summary>
        public List<ComponentInfo> Components { get; set; } = new List<ComponentInfo>();
    }

    public sealed class AddedComponent
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public ComponentInfo Added { get; set; } = new ComponentInfo();

        /// <summary>What Unity has added along with it, because the class requires it.</summary>
        public List<ComponentInfo>? AlsoAdded { get; set; }
    }

    public sealed class RemovedComponent
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public ComponentInfo Removed { get; set; } = new ComponentInfo();
    }

    public sealed class PropertyChange
    {
        public string? Type { get; set; }

        public JToken? Before { get; set; }

        /// <summary>Read back from the component, which may have corrected the value.</summary>
        public JToken? After { get; set; }

        /// <summary>The paths of what is left out of the values, with the reasons.</summary>
        public JToken? Truncated { get; set; }
    }

    public sealed class PropertyChanges
    {
        public string Id { get; set; } = "";

        public string Component { get; set; } = "";

        /// <summary>By the paths that were given.</summary>
        public Dictionary<string, PropertyChange> Changes { get; set; } = new Dictionary<string, PropertyChange>();
    }

    /// <summary>Components of objects and their serialized properties.</summary>
    public static class ComponentTools
    {
        private const string Category = "Components";
        private const int MaxDepth = 10;
        private const int ChangeDepth = 2;

        private const string TargetText = "Id of the component; or id or path of its object, together with 'component'.";
        private const string ComponentText = "Class of the component, such as Rigidbody. Needed when 'target' is an object.";

        [BridgeTool(
            "get_components",
            "Lists the components of an object with their ids and full class names.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static ComponentList GetComponents(
            ToolContext context,
            [ToolParam("Id, scene path, or asset path of a prefab.")] string target,
            [ToolParam("The most components to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var go = context.Objects.Resolve<GameObject>(target);
            var all = go.GetComponents<Component>();
            return new ComponentList
            {
                GameObject = RefOf(context, go),
                Total = all.Length,
                Components = Paging.Slice(all, page, out var next).Select(c => InfoOf(context, c)).ToList(),
                NextCursor = next
            };
        }

        [BridgeTool(
            "add_component",
            "Adds a component to an object by its class name, also a script of the project. "
            + "Gives the id of the new component and the components that Unity has added along with it.",
            Category = Category)]
        public static AddedComponent AddComponent(
            ToolContext context,
            [ToolParam("Id or scene path of the object.")] string target,
            [ToolParam("Short or full class name, such as BoxCollider or MyGame.Health.")] string type)
        {
            var go = context.Objects.Resolve<GameObject>(target);
            SceneAccess.RequireSceneObject(go, target);
            var componentType = ComponentAccess.TypeToAdd(context, type);

            var before = new HashSet<Component>(go.GetComponents<Component>().Where(c => c != null));
            var added = ComponentAccess.Add(context, go, componentType);
            var others = go.GetComponents<Component>().Where(c => c != null && c != added && !before.Contains(c)).ToList();
            SceneAccess.MarkDirty(go);
            return new AddedComponent
            {
                GameObject = RefOf(context, go),
                Added = InfoOf(context, added),
                AlsoAdded = others.Count > 0 ? others.Select(c => InfoOf(context, c)).ToList() : null
            };
        }

        [BridgeTool(
            "remove_component",
            "Removes a component from its object. When another component requires it, the answer names that component. "
            + "It can be undone with undo_operation.",
            Category = Category, Destructive = true)]
        public static RemovedComponent RemoveComponent(
            ToolContext context,
            [ToolParam(TargetText)] string target,
            [ToolParam(ComponentText)] string? component = null)
        {
            var found = ComponentAccess.Find(context, target, component);
            var go = found.gameObject;
            SceneAccess.RequireSceneObject(go, target);
            var result = new RemovedComponent { GameObject = RefOf(context, go), Removed = InfoOf(context, found) };
            ComponentAccess.Remove(context, found);
            SceneAccess.MarkDirty(go);
            return result;
        }

        [BridgeTool(
            "get_component_properties",
            "Reads the serialized properties of a component, as the Inspector shows them: 'value' in the form that set_component_property accepts, "
            + "and 'types' by path. 'truncated' names what is left out; read that by its path. "
            + "Use it to learn the names: the mass of a Rigidbody is m_Mass.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static JObject GetComponentProperties(
            ToolContext context,
            [ToolParam(TargetText)] string target,
            [ToolParam(ComponentText)] string? component = null,
            [ToolParam("One property, such as m_Mass, stats.health or items[0]. Default: all.")] string? path = null,
            [ToolParam("How many levels of nested objects to show, from 0 to 10.")] int depth = ChangeDepth)
        {
            if (depth < 0 || depth > MaxDepth)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'depth' must be from 0 to {MaxDepth}, got {depth}.");
            }

            var found = ComponentAccess.Find(context, target, component);
            var result = context.Properties.Read(found, path ?? "", depth);
            result.AddFirst(new JProperty("id", context.Objects.GetId(found)));
            return result;
        }

        [BridgeTool(
            "set_component_property",
            "Writes serialized properties of a component, one or several at once. If a path or a value is wrong, nothing is changed. "
            + "Gives the values before and after. Forms of values: numbers, true, strings; an enum by name (flags as \"A, B\"); "
            + "a vector {x, y, z}; a rotation {euler: {x, y, z}}; a color {r, g, b, a} or \"#FF8000\"; a reference to an object or asset as its id or path, "
            + "or null; a nested object with only the members to change; an array as a whole; "
            + "a [SerializeReference] object with its class in '$type'.",
            Category = Category)]
        public static PropertyChanges SetComponentProperty(
            ToolContext context,
            [ToolParam(TargetText)] string target,
            [ToolParam("The new values by path, such as {\"m_Mass\": 2, \"items[0].name\": \"Sword\"}.")] Dictionary<string, JToken?> properties,
            [ToolParam(ComponentText)] string? component = null)
        {
            if (properties.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'properties' is empty.", "Give at least one path with its value.");
            }

            var found = ComponentAccess.Find(context, target, component);
            SceneAccess.RequireSceneObject(found.gameObject, target);

            // Reading finds the wrong paths, all of them at once, before anything is written.
            var before = new Dictionary<string, JObject>();
            var problems = new List<ToolException>();
            foreach (var path in properties.Keys)
            {
                try
                {
                    before[path] = path.Trim().Length > 0
                        ? context.Properties.Read(found, path, ChangeDepth)
                        : throw new ToolException(ToolErrorCodes.InvalidArguments, "A path in 'properties' is empty.");
                }
                catch (ToolException e)
                {
                    problems.Add(e);
                }
            }

            if (problems.Count > 0)
            {
                var hint = string.Join(" ", problems.Select(p => p.Hint).Where(h => h != null).Distinct());
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    string.Join(" ", problems.Select(p => p.Message)) + " Nothing was changed.",
                    hint.Length > 0 ? hint : null);
            }

            context.Properties.Write(found, "", new JObject(properties.Select(p => new JProperty(p.Key, p.Value ?? JValue.CreateNull()))));

            return new PropertyChanges
            {
                Id = context.Objects.GetId(found),
                Component = found.GetType().FullName ?? found.GetType().Name,
                Changes = properties.Keys.ToDictionary(path => path, path => ChangeOf(before[path], context.Properties.Read(found, path, ChangeDepth)))
            };
        }

        private static PropertyChange ChangeOf(JObject before, JObject after)
        {
            return new PropertyChange
            {
                Type = (string?)after["type"],
                Before = before["value"],
                After = after["value"],
                Truncated = after["truncated"] ?? before["truncated"]
            };
        }

        private static ObjectRef RefOf(ToolContext context, GameObject go)
        {
            return new ObjectRef { Id = context.Objects.GetId(go), Name = go.name };
        }

        private static ComponentInfo InfoOf(ToolContext context, Component? component)
        {
            if (component == null)
            {
                return new ComponentInfo { Type = NamedValues.TypeLabel(component) };
            }

            return new ComponentInfo
            {
                Id = context.Objects.GetId(component),
                Type = component.GetType().FullName ?? component.GetType().Name,
                Enabled = component switch
                {
                    Behaviour behaviour => behaviour.enabled,
                    Renderer renderer => renderer.enabled,
                    Collider collider => collider.enabled,
                    _ => (bool?)null
                }
            };
        }
    }
}
