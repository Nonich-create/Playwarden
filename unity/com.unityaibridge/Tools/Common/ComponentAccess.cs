#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>Finding, adding and removing components with reasons that the agent understands.</summary>
    internal static class ComponentAccess
    {
        private const int MaxNames = 10;

        /// <param name="target">A component, or an object when <paramref name="component"/> is given.</param>
        /// <param name="component">The class of the component; a base class is fine.</param>
        /// <exception cref="ToolException">Nothing or more than one component matches.</exception>
        public static Component Find(ToolContext context, string target, string? component)
        {
            var found = context.Objects.Resolve<Object>(target);
            var type = component != null ? context.Types.Resolve(component, typeof(Component)) : null;
            if (found is Component direct)
            {
                return type == null || type.IsInstanceOfType(direct)
                    ? direct
                    : throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{target}' is a {direct.GetType().Name}, not a {type.Name}.",
                        "Leave out 'component' when 'target' is the id of a component.");
            }

            if (!(found is GameObject go))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is a {found.GetType().Name}, not a component or a game object.");
            }

            var all = go.GetComponents<Component>().Where(c => c != null).ToList();
            if (type == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is an object; tell which of its components is meant.",
                    "Give the class in 'component', or the id of the component as 'target'. " + List(context, all));
            }

            var matches = all.Where(type.IsInstanceOfType).ToList();
            return matches.Count == 1 ? matches[0] : throw (matches.Count == 0
                ? new ToolException(ToolErrorCodes.ObjectNotFound, $"'{target}' has no {type.Name}.", List(context, all))
                : new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"'{target}' has {matches.Count} components of type {type.Name}.",
                    "Use the id of one as 'target'. " + List(context, matches)));
        }

        /// <exception cref="ToolException">There is no such class, or it cannot be added to an object.</exception>
        public static Type TypeToAdd(ToolContext context, string name)
        {
            var type = context.Types.Resolve(name, typeof(Component));
            if (!type.IsAbstract && !type.ContainsGenericParameters)
            {
                return type;
            }

            var derived = TypeCache.GetTypesDerivedFrom(type).Where(t => !t.IsAbstract && !t.ContainsGenericParameters).Select(t => t.FullName).ToList();
            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"{type.FullName} is {(type.IsAbstract ? "abstract" : "generic")} and cannot be added.",
                derived.Count > 0 ? $"Classes derived from it: {string.Join(", ", derived.Take(MaxNames))}{(derived.Count > MaxNames ? ", ..." : "")}." : null);
        }

        /// <exception cref="ToolException">The object has a component that excludes this one, or Unity refuses.</exception>
        public static Component Add(ToolContext context, GameObject go, Type type)
        {
            for (var t = type; t != null && t != typeof(Component); t = t.BaseType)
            {
                // The attribute of a base class keeps out all classes derived from it.
                if (t.IsDefined(typeof(DisallowMultipleComponent), false) && go.TryGetComponent(t, out var present))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{go.name}' already has {present.GetType().Name} ({context.Objects.GetId(present)}), and only one is allowed.",
                        "Change the present component with set_component_property.");
                }
            }

            Component? added = null;
            var reason = ReasonOf(() => added = Undo.AddComponent(go, type));
            return added != null
                ? added
                : throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity did not add {type.Name} to '{go.name}'{reason}",
                    "The object may have a component that excludes it, or the type allows only one per object.");
        }

        /// <exception cref="ToolException">Another component needs this one, or Unity refuses.</exception>
        public static void Remove(ToolContext context, Component component)
        {
            var go = component.gameObject;
            var type = component.GetType();
            if (component is Transform)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"{type.Name} cannot be removed: every object has one.", "To delete the object use delete_game_object.");
            }

            var others = go.GetComponents<Component>().Where(c => c != null && c != component).ToList();
            var blockers = others
                .Where(other => Required(other.GetType()).Any(r => r.IsInstanceOfType(component) && !others.Any(r.IsInstanceOfType)))
                .ToList();
            if (blockers.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"{type.Name} cannot be removed from '{go.name}': it is required by "
                    + $"{string.Join(", ", blockers.Select(b => $"{b.GetType().Name} ({context.Objects.GetId(b)})"))} (RequireComponent).",
                    "Remove the components that require it first.");
            }

            var reason = ReasonOf(() => Undo.DestroyObjectImmediate(component));
            if (component != null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not remove {type.Name} from '{go.name}'{reason}");
            }
        }

        /// <summary>What <see cref="RequireComponent"/> of the class and of its base classes names.</summary>
        public static IEnumerable<Type> Required(Type type)
        {
            return type.GetCustomAttributes(typeof(RequireComponent), true).Cast<RequireComponent>()
                .SelectMany(r => new[] { r.m_Type0, r.m_Type1, r.m_Type2 }).Where(t => t != null);
        }

        private static string List(ToolContext context, IReadOnlyCollection<Component> components)
        {
            return $"Components: {string.Join(", ", components.Take(MaxNames).Select(c => $"{c.GetType().Name} ({context.Objects.GetId(c)})"))}"
                   + $"{(components.Count > MaxNames ? ", ..." : "")}.";
        }

        /// <summary>Unity gives the reason of a refusal only in the console.</summary>
        /// <returns>The end of a sentence: ": " and the first message, or a full stop.</returns>
        public static string ReasonOf(Action action)
        {
            string? first = null;
            void Listen(string message, string stackTrace, LogType type)
            {
                first ??= message;
            }

            Application.logMessageReceived += Listen;
            try
            {
                action();
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }

            return first != null ? ": " + first : ".";
        }
    }
}
