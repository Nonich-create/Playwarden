#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Events;
using UnityEngine;
using UnityEngine.Events;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui
{
    public sealed class UiListenerResult
    {
        /// <summary>Id of the component that has the event.</summary>
        public string Target { get; set; } = "";

        public string Event { get; set; } = "";

        /// <summary>Id of the object that gets the call.</summary>
        public string Listener { get; set; } = "";

        public string Method { get; set; } = "";

        /// <summary>How the call gets its value: none, event (the value of the event is passed on), or fixed (the 'argument').</summary>
        public string Arguments { get; set; } = "";

        /// <summary>True: the same call was there, and nothing was changed.</summary>
        public bool AlreadyExists { get; set; }

        /// <summary>The number of permanent listeners that the event has now.</summary>
        public int ListenerCount { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>The permanent listeners of a UnityEvent, as the Inspector of Unity writes them.</summary>
    internal static class UiListeners
    {
        private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance;
        private const int MaxNames = 12;
        private const string CallsPath = ".m_PersistentCalls.m_Calls";
        private const string StateName = "m_CallState";

        // The values of PersistentListenerMode, which the serialized form uses.
        private enum Mode
        {
            Event = 0,
            Void = 1,
            Object = 2,
            Int = 3,
            Float = 4,
            String = 5,
            Bool = 6
        }

        private sealed class Call
        {
            public Call(Object instance, MethodInfo method, Mode mode, object? value)
            {
                Instance = instance;
                Method = method;
                Mode = mode;
                Value = value;
            }

            public Object Instance { get; }

            public MethodInfo Method { get; }

            public Mode Mode { get; }

            public object? Value { get; }
        }

        public static UiListenerResult Add(ToolContext context, string target, string eventName, string listener, string methodName, JToken? argument)
        {
            if (string.IsNullOrWhiteSpace(eventName) || string.IsNullOrWhiteSpace(methodName))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "'event' and 'method' must be names.",
                    "For a button the event is onClick; for a slider, toggle and dropdown it is onValueChanged.");
            }

            if (argument != null && argument.Type == JTokenType.Null)
            {
                argument = null;
            }

            var owner = FindOwner(context, target, eventName.Trim(), out var member);
            owner = SceneAccess.Editable(context, owner, target);
            var ev = member.Get(owner) ?? throw new ToolException(ToolErrorCodes.ToolFailed, $"The event '{member.Name}' of '{target}' is null.");
            var eventArguments = ArgumentsOf(member.Type);
            var ownerGo = owner.gameObject;
            var holder = ListenerObject(context, listener, ownerGo);
            var call = ChooseCall(context, listener, holder, methodName.Trim(), argument, eventArguments, ownerGo);

            var existing = Find(owner, member.Name, ev, call, out var note);
            var result = new UiListenerResult
            {
                Target = context.Objects.GetId(owner),
                Event = member.Name,
                Listener = context.Objects.GetId(call.Instance),
                Method = call.Method.Name,
                Arguments = call.Mode == Mode.Void ? "none" : call.Mode == Mode.Event ? "event" : "fixed",
                AlreadyExists = existing,
                Note = note
            };
            if (existing)
            {
                result.ListenerCount = ev.GetPersistentEventCount();
                ToolLog.Trace($"add_ui_listener: {ToolLog.Short(owner.name)}.{member.Name} has {call.Instance.GetType().Name}.{call.Method.Name} already, request {context.RequestId}.");
                return result;
            }

            var stored = StoredCalls(owner).Sum(c => c.arraySize);
            Undo.RecordObject(owner, "Add listener to " + owner.name);
            Register(ev, eventArguments, call);
            if (StoredCalls(owner).Sum(c => c.arraySize) == stored)
            {
                // Only the object in the memory has it, and it would be gone with the next load of the scene.
                UnityEventTools.RemovePersistentListener(ev, ev.GetPersistentEventCount() - 1);
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The event '{member.Name}' of {owner.GetType().Name} is not saved with the object: Unity does not serialize the field behind it, so the listener would be lost. Nothing was changed.",
                    "Make the event a public field or a field with [SerializeField], or add the listener in code with AddListener.");
            }

            EditorUtility.SetDirty(owner);
            SceneAccess.MarkDirty(ownerGo);
            result.ListenerCount = ev.GetPersistentEventCount();
            ToolLog.Trace($"add_ui_listener: {ToolLog.Short(owner.name)}.{member.Name} calls {call.Instance.GetType().Name}.{call.Method.Name} ({result.Arguments}), "
                          + $"{result.ListenerCount} listeners, request {context.RequestId}.");
            return result;
        }

        // ----- The event -----

        private sealed class EventMember
        {
            public EventMember(string name, Type type, Func<Component, UnityEventBase?> get)
            {
                Name = name;
                Type = type;
                Get = get;
            }

            public string Name { get; }

            public Type Type { get; }

            public Func<Component, UnityEventBase?> Get { get; }
        }

        private static List<EventMember> EventsOf(Type type)
        {
            var events = new List<EventMember>();
            foreach (var property in type.GetProperties(Public).Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && typeof(UnityEventBase).IsAssignableFrom(p.PropertyType)))
            {
                events.Add(new EventMember(property.Name, property.PropertyType, c => (UnityEventBase?)property.GetValue(c)));
            }

            foreach (var field in type.GetFields(Public).Where(f => typeof(UnityEventBase).IsAssignableFrom(f.FieldType)))
            {
                events.Add(new EventMember(field.Name, field.FieldType, c => (UnityEventBase?)field.GetValue(c)));
            }

            return events;
        }

        private static Component FindOwner(ToolContext context, string target, string eventName, out EventMember member)
        {
            var found = context.Objects.Resolve<Object>(target);
            List<Component> candidates;
            if (found is Component direct)
            {
                candidates = new List<Component> { direct };
            }
            else if (found is GameObject go)
            {
                candidates = go.GetComponents<Component>().Where(c => c != null).ToList();
            }
            else
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is a {found.GetType().Name}, not a component or a game object.");
            }

            var matches = candidates
                .Select(c => (Component: c, Member: EventsOf(c.GetType()).FirstOrDefault(e => string.Equals(e.Name, eventName, StringComparison.OrdinalIgnoreCase))))
                .Where(m => m.Member != null)
                .ToList();
            if (matches.Count == 1)
            {
                member = matches[0].Member!;
                return matches[0].Component;
            }

            if (matches.Count > 1)
            {
                throw new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"'{target}' has {matches.Count} components with an event '{eventName}': {string.Join(", ", matches.Select(m => m.Component.GetType().Name))}.",
                    "Give the id of the component as 'target'.");
            }

            var names = candidates.SelectMany(c => EventsOf(c.GetType()).Select(e => $"{c.GetType().Name}.{e.Name}")).Distinct().Take(MaxNames).ToList();
            throw new ToolException(
                ToolErrorCodes.ObjectNotFound,
                $"'{target}' has no event '{eventName}'.",
                names.Count > 0 ? "Events of its components: " + string.Join(", ", names) + "." : "None of its components has a UnityEvent.");
        }

        // The types of the values that an event passes to its listeners.
        private static Type[] ArgumentsOf(Type eventType)
        {
            for (var type = eventType; type != null; type = type.BaseType)
            {
                if (type.IsGenericType)
                {
                    var definition = type.GetGenericTypeDefinition();
                    if (definition == typeof(UnityEvent<>) || definition == typeof(UnityEvent<,>)
                        || definition == typeof(UnityEvent<,,>) || definition == typeof(UnityEvent<,,,>))
                    {
                        return type.GetGenericArguments();
                    }
                }
            }

            return Type.EmptyTypes;
        }

        // ----- The listener -----

        private static Object ListenerObject(ToolContext context, string listener, GameObject ownerGo)
        {
            var found = context.Objects.Resolve<Object>(listener);
            if (SceneAccess.IsInPrefab(ownerGo) && EditorUtility.IsPersistent(found) && (found is GameObject || found is Component))
            {
                // The owner is in the contents of a prefab file; the same prefab, as an asset, is the same objects there.
                found = SceneAccess.Editable(context, found, listener);
            }

            var scene = found is Component c ? c.gameObject.scene : found is GameObject g ? g.scene : default;
            if (!EditorUtility.IsPersistent(found) && scene.IsValid() && scene != ownerGo.scene)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{listener}' is in another scene than the element: a listener cannot point from one scene to another.",
                    "Use an object of the same scene, or a prefab or asset.");
            }

            return found;
        }

        private static Call ChooseCall(
            ToolContext context, string listener, Object holder, string name, JToken? argument, Type[] eventArguments, GameObject ownerGo)
        {
            var instances = holder is GameObject go
                ? new List<Object> { go }.Concat(go.GetComponents<Component>().Where(c => c != null)).ToList()
                : new List<Object> { holder };
            var found = new List<(Object Instance, MethodInfo Method)>();
            foreach (var instance in instances)
            {
                foreach (var method in MethodsNamed(instance.GetType(), name))
                {
                    found.Add((instance, method));
                }
            }

            if (found.Count == 0)
            {
                var all = instances.OrderBy(i => i is GameObject ? 1 : i is Transform ? 2 : 0).SelectMany(i => i.GetType().GetMethods(Public).Where(m => m.ReturnType == typeof(void) && !m.IsSpecialName && !m.IsGenericMethodDefinition
                                                                                              && m.DeclaringType != typeof(object) && m.DeclaringType != typeof(Object)
                                                                                              && m.DeclaringType != typeof(Component) && m.DeclaringType != typeof(Behaviour)
                                                                                              && m.DeclaringType != typeof(MonoBehaviour))
                    .Select(m => $"{i.GetType().Name}.{m.Name}")).Distinct().Take(MaxNames).ToList();
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"'{listener}' has no public method '{name}'.",
                    all.Count > 0 ? "Some of its methods: " + string.Join(", ", all) + "." : "It has no public methods that return void.");
            }

            var options = new List<(Call Call, int Score)>();
            var reasons = new List<string>();
            foreach (var (instance, method) in found)
            {
                var why = TryCall(context, instance, method, argument, eventArguments, out var call, out var score);
                if (call != null)
                {
                    options.Add((call, score));
                }
                else
                {
                    reasons.Add($"{instance.GetType().Name}.{Signature(method)}: {why}");
                }
            }

            if (options.Count > 0)
            {
                var several = options.Select(o => o.Call.Instance).Distinct().Count() > 1;
                var best = options.Min(o => o.Score);
                var chosen = options.Where(o => several || o.Score == best).Select(o => o.Call).ToList();
                if (chosen.Count == 1)
                {
                    RequireSameScene(chosen[0], ownerGo, argument);
                    return chosen[0];
                }

                throw new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"'{name}' of '{listener}' fits more than once: {string.Join("; ", chosen.Select(c => c.Instance.GetType().Name + "." + Signature(c.Method)))}.",
                    several
                        ? "Give the id of the component that is meant as 'listener'."
                        : "The methods of one component cannot be told apart by this 'argument'. Give the one that is meant another name in the code.");
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"No method '{name}' of '{listener}' can be called by this event{(argument != null ? " with this 'argument'" : "")}. " + string.Join(" ", reasons),
                "A listener calls a public method that returns void and takes nothing, or one value of the type int, float, string, bool or an Object. "
                + "A method with the type of the value of the event gets that value; for another value give 'argument'.");
        }

        private static IEnumerable<MethodInfo> MethodsNamed(Type type, string name)
        {
            return type.GetMethods(Public).Where(m => !m.IsGenericMethodDefinition
                                                      && (m.Name == name || (m.IsSpecialName && m.Name == "set_" + name && m.GetParameters().Length == 1)));
        }

        private static string Signature(MethodInfo method)
        {
            return $"{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})";
        }

        /// <returns>Why the method does not fit, as a sentence; the call is null then. The lower score is the better fit.</returns>
        private static string? TryCall(
            ToolContext context, Object instance, MethodInfo method, JToken? argument, Type[] eventArguments, out Call? call, out int score)
        {
            call = null;
            score = 0;
            var parameters = method.GetParameters();
            if (method.ReturnType != typeof(void))
            {
                return $"it returns {method.ReturnType.Name}, and an event calls only methods that return void.";
            }

            if (argument == null)
            {
                if (parameters.Length == 0)
                {
                    // Next to an overload that takes the value of the event.
                    score = 1;
                    call = new Call(instance, method, Mode.Void, null);
                    return null;
                }

                if (eventArguments.Length > 0 && parameters.Select(p => p.ParameterType).SequenceEqual(eventArguments))
                {
                    call = new Call(instance, method, Mode.Event, null);
                    return null;
                }

                return eventArguments.Length > 0
                    ? $"it takes {Names(parameters)}, but the event passes {string.Join(", ", eventArguments.Select(a => a.Name))}; give 'argument' to call it with a fixed value."
                    : "it needs a value: give 'argument', or choose a method without parameters.";
            }

            if (parameters.Length != 1)
            {
                return parameters.Length == 0
                    ? "it takes nothing, so 'argument' has no use."
                    : "a fixed value goes to a method with one parameter.";
            }

            var type = parameters[0].ParameterType;
            if (type == typeof(int))
            {
                if (argument.Type == JTokenType.Integer && (long)argument >= int.MinValue && (long)argument <= int.MaxValue)
                {
                    call = new Call(instance, method, Mode.Int, (int)(long)argument);
                    return null;
                }

                if (argument.Type == JTokenType.Float && (double)argument % 1 == 0 && Math.Abs((double)argument) < int.MaxValue)
                {
                    score = 1;
                    call = new Call(instance, method, Mode.Int, (int)(double)argument);
                    return null;
                }

                return "'argument' must be a whole number for it.";
            }

            if (type == typeof(float))
            {
                if (argument.Type == JTokenType.Integer || argument.Type == JTokenType.Float)
                {
                    score = argument.Type == JTokenType.Integer ? 1 : 0;
                    call = new Call(instance, method, Mode.Float, (float)argument);
                    return null;
                }

                return "'argument' must be a number for it.";
            }

            if (type == typeof(string))
            {
                if (argument.Type == JTokenType.String)
                {
                    call = new Call(instance, method, Mode.String, (string?)argument ?? "");
                    return null;
                }

                return "'argument' must be a text for it.";
            }

            if (type == typeof(bool))
            {
                if (argument.Type == JTokenType.Boolean)
                {
                    call = new Call(instance, method, Mode.Bool, (bool)argument);
                    return null;
                }

                return "'argument' must be true or false for it.";
            }

            if (typeof(Object).IsAssignableFrom(type))
            {
                if (argument.Type != JTokenType.String)
                {
                    return "'argument' must be the id or the path of an object for it.";
                }

                var value = ObjectArgument(context, (string)argument!, type);
                if (value == null)
                {
                    return $"'argument' is not an object of the type {type.Name}.";
                }

                call = new Call(instance, method, Mode.Object, value);
                return null;
            }

            return $"a parameter of the type {type.Name} cannot be given by an event; only int, float, string, bool and objects can.";
        }

        private static string Names(ParameterInfo[] parameters)
        {
            return string.Join(", ", parameters.Select(p => p.ParameterType.Name));
        }

        private static Object? ObjectArgument(ToolContext context, string reference, Type type)
        {
            var found = context.Objects.Resolve<Object>(reference);
            if (type.IsInstanceOfType(found))
            {
                return found;
            }

            if (found is GameObject go && typeof(Component).IsAssignableFrom(type))
            {
                return go.GetComponent(type);
            }

            return found is Component component && type == typeof(GameObject) ? component.gameObject : null;
        }

        private static void RequireSameScene(Call call, GameObject ownerGo, JToken? argument)
        {
            if (call.Mode == Mode.Object && call.Value is Object value && !EditorUtility.IsPersistent(value))
            {
                var go = value is Component c ? c.gameObject : value as GameObject;
                if (go != null && go.scene.IsValid() && go.scene != ownerGo.scene)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The 'argument' {argument} is in another scene than the element: a listener cannot point from one scene to another.",
                        "Use an object of the same scene, or a prefab or asset.");
                }
            }
        }

        // ----- The write -----

        private static bool Find(Component owner, string eventName, UnityEventBase ev, Call call, out string? note)
        {
            note = null;
            var serialized = new SerializedObject(owner);
            var calls = serialized.FindProperty((FieldOf(owner, ev) ?? "m_" + char.ToUpperInvariant(eventName[0]) + eventName.Substring(1)) + CallsPath)
                        ?? StoredCalls(owner).FirstOrDefault(c => IsOf(c, ev));
            if (calls == null)
            {
                return false;
            }

            var same = Enumerable.Range(0, calls.arraySize).Select(calls.GetArrayElementAtIndex).Where(item =>
                item.FindPropertyRelative("m_Target").objectReferenceValue == call.Instance
                && item.FindPropertyRelative("m_MethodName").stringValue == call.Method.Name
                && item.FindPropertyRelative("m_Mode").intValue == (int)call.Mode
                && SameValue(item.FindPropertyRelative("m_Arguments"), call)).ToList();
            if (same.Count > 0 && same.All(s => s.FindPropertyRelative(StateName).intValue == (int)UnityEventCallState.Off))
            {
                var path = $"{same[0].propertyPath.Replace(".Array.data[", "[")}.{StateName}";
                note = $"This listener is switched off in the Inspector (Off), so the event does not call it. To switch it on, set '{path}' to {(int)UnityEventCallState.RuntimeOnly} with set_component_property.";
            }

            return same.Count > 0;
        }

        // The field of the component that holds the event; null when it is deeper inside, or nowhere that Unity saves.
        private static string? FieldOf(Component owner, UnityEventBase ev)
        {
            for (var type = owner.GetType(); type != null && type != typeof(Component); type = type.BaseType)
            {
                var field = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(f => typeof(UnityEventBase).IsAssignableFrom(f.FieldType) && ReferenceEquals(f.GetValue(owner), ev));
                if (field != null)
                {
                    return field.Name;
                }
            }

            return null;
        }

        // The lists of listeners of all events that Unity saves with the component.
        private static List<SerializedProperty> StoredCalls(Component owner)
        {
            var found = new List<SerializedProperty>();
            var property = new SerializedObject(owner).GetIterator();
            for (var more = property.Next(true); more; more = property.Next(property.propertyType == SerializedPropertyType.Generic))
            {
                if (property.isArray && property.propertyPath.EndsWith(CallsPath, StringComparison.Ordinal))
                {
                    found.Add(property.Copy());
                }
            }

            return found;
        }

        private static bool IsOf(SerializedProperty calls, UnityEventBase ev)
        {
            return calls.arraySize == ev.GetPersistentEventCount()
                   && Enumerable.Range(0, calls.arraySize).All(i =>
                       calls.GetArrayElementAtIndex(i).FindPropertyRelative("m_Target").objectReferenceValue == ev.GetPersistentTarget(i)
                       && calls.GetArrayElementAtIndex(i).FindPropertyRelative("m_MethodName").stringValue == ev.GetPersistentMethodName(i));
        }

        private static bool SameValue(SerializedProperty arguments, Call call)
        {
            switch (call.Mode)
            {
                case Mode.Int:
                    return arguments.FindPropertyRelative("m_IntArgument").intValue == (int)call.Value!;
                case Mode.Float:
                    return Mathf.Approximately(arguments.FindPropertyRelative("m_FloatArgument").floatValue, (float)call.Value!);
                case Mode.String:
                    return arguments.FindPropertyRelative("m_StringArgument").stringValue == (string)call.Value!;
                case Mode.Bool:
                    return arguments.FindPropertyRelative("m_BoolArgument").boolValue == (bool)call.Value!;
                case Mode.Object:
                    return arguments.FindPropertyRelative("m_ObjectArgument").objectReferenceValue == (Object)call.Value!;
                default:
                    return true;
            }
        }

        private static void Register(UnityEventBase ev, Type[] eventArguments, Call call)
        {
            var instance = call.Instance;
            var method = call.Method;
            switch (call.Mode)
            {
                case Mode.Void:
                    UnityEventTools.AddVoidPersistentListener(ev, (UnityAction)Delegate.CreateDelegate(typeof(UnityAction), instance, method));
                    break;
                case Mode.Event:
                    var add = typeof(UnityEventTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .First(m => m.Name == "AddPersistentListener" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == eventArguments.Length)
                        .MakeGenericMethod(eventArguments);
                    var action = new[] { typeof(UnityAction<>), typeof(UnityAction<,>), typeof(UnityAction<,,>), typeof(UnityAction<,,,>) }[eventArguments.Length - 1]
                        .MakeGenericType(eventArguments);
                    Invoke(add, ev, Delegate.CreateDelegate(action, instance, method));
                    break;
                case Mode.Int:
                    UnityEventTools.AddIntPersistentListener(
                        ev, (UnityAction<int>)Delegate.CreateDelegate(typeof(UnityAction<int>), instance, method), (int)call.Value!);
                    break;
                case Mode.Float:
                    UnityEventTools.AddFloatPersistentListener(
                        ev, (UnityAction<float>)Delegate.CreateDelegate(typeof(UnityAction<float>), instance, method), (float)call.Value!);
                    break;
                case Mode.String:
                    UnityEventTools.AddStringPersistentListener(
                        ev, (UnityAction<string>)Delegate.CreateDelegate(typeof(UnityAction<string>), instance, method), (string)call.Value!);
                    break;
                case Mode.Bool:
                    UnityEventTools.AddBoolPersistentListener(
                        ev, (UnityAction<bool>)Delegate.CreateDelegate(typeof(UnityAction<bool>), instance, method), (bool)call.Value!);
                    break;
                default:
                    var type = method.GetParameters()[0].ParameterType;
                    var addObject = typeof(UnityEventTools).GetMethod(nameof(UnityEventTools.AddObjectPersistentListener))!.MakeGenericMethod(type);
                    var objectAction = typeof(UnityAction<>).MakeGenericType(type);
                    Invoke(addObject, ev, Delegate.CreateDelegate(objectAction, instance, method), call.Value);
                    break;
            }
        }

        private static void Invoke(MethodInfo method, params object?[] arguments)
        {
            try
            {
                method.Invoke(null, arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw e.InnerException;
            }
        }
    }
}
