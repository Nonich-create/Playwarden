#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Commands
{
    /// <summary>A method that the game has marked for agents.</summary>
    internal sealed class GameCommand
    {
        public GameCommand(string name, string? description, MethodInfo method, string? unsupported)
        {
            Name = name;
            Description = description;
            Method = method;
            Unsupported = unsupported;
        }

        public string Name { get; }

        public string? Description { get; }

        public MethodInfo Method { get; }

        /// <summary>Why the command cannot be called; null when it can.</summary>
        public string? Unsupported { get; }

        /// <summary>True when another command has the same name, so that the name does not say which one is meant.</summary>
        public bool Conflict { get; set; }
    }

    /// <summary>
    /// The commands of the game: methods marked with an attribute of the class AgentCommandAttribute. The class is found by its
    /// name, in any namespace, so that the game compiles without the bridge. Main thread only.
    /// </summary>
    internal static class GameCommands
    {
        private const string AttributeName = "AgentCommandAttribute";

        // Its assembly has a define constraint of tests, so Unity does not count it among those of the player.
        private const string TestAssembly = "Playwarden.TestComponents";

        /// <summary>All marked methods, also those that cannot be called, ordered by name.</summary>
        public static List<GameCommand> Find()
        {
            var gameAssemblies = new HashSet<string>(
                CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies).Select(a => a.name), StringComparer.Ordinal)
            {
                TestAssembly
            };
            var commands = new List<GameCommand>();
            foreach (var attributeType in TypeCache.GetTypesDerivedFrom<Attribute>().Where(t => t.Name == AttributeName))
            {
                foreach (var method in TypeCache.GetMethodsWithAttribute(attributeType))
                {
                    var assembly = method.Module.Assembly.GetName().Name;
                    var unsupported = gameAssemblies.Contains(assembly) ? WhyUnsupported(method) : "editor assembly";
                    commands.Add(new GameCommand(NameOf(method, attributeType), DescriptionOf(method, attributeType), method, unsupported));
                }
            }

            foreach (var group in commands.GroupBy(c => c.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            {
                foreach (var command in group)
                {
                    command.Conflict = true;
                }
            }

            return commands
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .ThenBy(c => c.Method.DeclaringType?.FullName, StringComparer.Ordinal)
                .ThenBy(c => c.Method.ToString(), StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// The objects on which an instance method of this class can be called: the active ones, also those of DontDestroyOnLoad.
        /// Empty for a class that is not a kind of UnityEngine.Object.
        /// </summary>
        public static List<Object> Instances(Type type)
        {
            if (!typeof(Object).IsAssignableFrom(type) || type.ContainsGenericParameters)
            {
                return new List<Object>();
            }

            return Object.FindObjectsByType(type, FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(o => !IsHidden(o) && !(o is Component component && IsHidden(component.gameObject)))
                .ToList();
        }

        private static bool IsHidden(Object target)
        {
            return (target.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave;
        }

        private static string? WhyUnsupported(MethodInfo method)
        {
            if (method.ContainsGenericParameters)
            {
                return "generic method or class";
            }

            // Also covers async void and the own task types of packages.
            if (method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            {
                return "async method";
            }

            if (typeof(IEnumerator).IsAssignableFrom(method.ReturnType))
            {
                return "returns a coroutine";
            }

            if (method.ReturnType.GetMethod("GetAwaiter", Type.EmptyTypes) != null)
            {
                return "returns a task";
            }

            // Its code would run only when somebody reads it, and nobody would.
            if (IsAsyncSequence(method.ReturnType))
            {
                return "returns an asynchronous sequence";
            }

            if (method.ReturnType.IsByRef || method.ReturnType.IsPointer)
            {
                return "returns a reference or a pointer";
            }

            var parameter = method.GetParameters().FirstOrDefault(p => p.ParameterType.IsByRef || p.ParameterType.IsPointer);
            return parameter == null ? null : $"ref, out or pointer parameter '{parameter.Name}'";
        }

        private static bool IsAsyncSequence(Type type)
        {
            return type.GetInterfaces().Append(type).Where(t => t.IsGenericType).Select(t => t.GetGenericTypeDefinition())
                .Any(t => t == typeof(IAsyncEnumerable<>) || t == typeof(IAsyncEnumerator<>));
        }

        private static string NameOf(MethodInfo method, Type attributeType)
        {
            var data = CustomAttributeData.GetCustomAttributes(method).FirstOrDefault(d => d.AttributeType == attributeType);
            var name = data != null && data.ConstructorArguments.Count > 0 ? data.ConstructorArguments[0].Value as string : null;
            return string.IsNullOrWhiteSpace(name) ? method.Name : name!.Trim();
        }

        private static string? DescriptionOf(MethodInfo method, Type attributeType)
        {
            var property = attributeType.GetProperty("Description", BindingFlags.Instance | BindingFlags.Public);
            if (property == null || property.PropertyType != typeof(string))
            {
                return null;
            }

            try
            {
                // The constructor and the getter are code of the game.
                var attribute = method.GetCustomAttributes(attributeType, false).FirstOrDefault();
                var text = attribute == null ? null : property.GetValue(attribute) as string;
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch (Exception e)
            {
                BridgeLog.Trace($"The description of the game command {method.DeclaringType?.FullName}.{method.Name} cannot be read: {e.GetType().Name}: {e.Message}");
                return null;
            }
        }
    }
}
