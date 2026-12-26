#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>The tools of this editor. Immutable, safe to read from any thread.</summary>
    internal sealed class ToolRegistry
    {
        // What MCP clients accept.
        private static readonly Regex ValidName = new Regex("^[a-zA-Z0-9_-]{1,64}$");

        private const string DryRunParameter = "dryRun";

        private static volatile ToolRegistry? _current;

        private readonly Dictionary<string, ToolDefinition> _byName;

        private ToolRegistry(Dictionary<string, ToolDefinition> byName)
        {
            _byName = byName;
            Tools = byName.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Raised on the main thread once per domain, right after <see cref="Current"/> is set.</summary>
        public static event Action? Loaded;

        /// <summary>Null until the first editor update after a domain load.</summary>
        public static ToolRegistry? Current => _current;

        /// <summary>Sorted by name.</summary>
        public IReadOnlyList<ToolDefinition> Tools { get; }

        public bool TryGet(string name, out ToolDefinition tool)
        {
            return _byName.TryGetValue(name, out tool);
        }

        /// <summary>Tools that cannot be offered are left out and reported to the console.</summary>
        public static ToolRegistry Build(IEnumerable<(MethodInfo Method, BridgeToolAttribute Attribute)> candidates)
        {
            var byName = new Dictionary<string, ToolDefinition>(StringComparer.Ordinal);

            // TypeCache has no stable order. With this one a duplicate always loses to the same tool,
            // and a project cannot replace a built-in tool by accident.
            var ordered = candidates
                .OrderBy(c => IsBuiltIn(c.Method) ? 0 : 1)
                .ThenBy(c => FullName(c.Method), StringComparer.Ordinal);
            foreach (var (method, attribute) in ordered)
            {
                try
                {
                    var tool = CreateDefinition(method, attribute);
                    if (byName.TryGetValue(tool.Name, out var existing))
                    {
                        throw new NotSupportedException($"the name is already taken by {FullName(existing.Method)}.");
                    }

                    byName.Add(tool.Name, tool);
                }
                catch (Exception e)
                {
                    // Any exception: one broken extension must not take the other tools away.
                    BridgeLog.Error($"Tool '{attribute.Name}' ({FullName(method)}) is not available: {e.Message}");
                }
            }

            return new ToolRegistry(byName);
        }

        [InitializeOnLoadMethod]
        private static void LoadOnFirstUpdate()
        {
            if (!AssetDatabase.IsAssetImportWorkerProcess())
            {
                // Not right now: other [InitializeOnLoad] code may still register its services.
                EditorApplication.update += Load;
            }
        }

        /// <summary>Looks for the tools of the loaded assemblies again and makes the result the current registry. Main thread.</summary>
        public static ToolRegistry Rebuild()
        {
            _current = Build(TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())));
            return _current;
        }

        private static void Load()
        {
            EditorApplication.update -= Load;
            Rebuild();
            Loaded?.Invoke();
        }

        private static ToolDefinition CreateDefinition(MethodInfo method, BridgeToolAttribute attribute)
        {
            if (attribute.Name == null || !ValidName.IsMatch(attribute.Name))
            {
                throw new NotSupportedException("the name must be 1 to 64 letters, digits, '_' or '-'.");
            }

            if (!method.IsStatic || method.ContainsGenericParameters)
            {
                throw new NotSupportedException("the method must be static and not generic.");
            }

            CheckReturnType(method.ReturnType);
            var tool = new ToolDefinition(attribute, method, method.GetParameters().Select(CreateParameter).ToList());
            CheckDryRun(tool);
            return tool;
        }

        // What a dry run does is reverted through the Undo group of the call, at once. The argument belongs to the server.
        private static void CheckDryRun(ToolDefinition tool)
        {
            if (!tool.SupportsDryRun)
            {
                return;
            }

            if (!tool.UsesUndo || tool.IsAsync || tool.Access != AccessLevel.SceneWrite)
            {
                throw new NotSupportedException(
                    "SupportsDryRun is only for a tool with the access level SceneWrite that uses Undo and does not return a Task.");
            }

            if (tool.Parameters.Any(p => !p.Injected && string.Equals(p.Name, DryRunParameter, StringComparison.OrdinalIgnoreCase)))
            {
                throw new NotSupportedException(
                    $"a tool with SupportsDryRun gets the argument '{DryRunParameter}' from the server and must not have such a parameter. Read ToolContext.IsDryRun.");
            }
        }

        private static ToolParameter CreateParameter(ParameterInfo parameter)
        {
            var type = parameter.ParameterType;
            var injected = type == typeof(ToolContext) || type == typeof(CancellationToken) || ToolServices.IsRegistered(type);
            if (!injected)
            {
                try
                {
                    SchemaBuilder.ForType(type);
                }
                catch (NotSupportedException e)
                {
                    throw new NotSupportedException($"parameter '{parameter.Name}': {e.Message}");
                }
            }

            return new ToolParameter(
                parameter.Name,
                type,
                parameter.GetCustomAttribute<ToolParamAttribute>()?.Description,
                injected,
                !injected && !parameter.HasDefaultValue && Nullable.GetUnderlyingType(type) == null,
                parameter.HasDefaultValue ? GetDefault(parameter) : null,
                !parameter.IsDefined(typeof(NotInJournalAttribute)));
        }

        private static object? GetDefault(ParameterInfo parameter)
        {
            var value = parameter.DefaultValue;
            var type = parameter.ParameterType;
            if (value == null)
            {
                // "Vector3 size = default" is stored as null.
                return type.IsValueType ? Activator.CreateInstance(type) : null;
            }

            // The default of a nullable enum comes as a plain number.
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            return underlying.IsEnum ? Enum.ToObject(underlying, value) : value;
        }

        private static void CheckReturnType(Type type)
        {
            var isTask = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>);
            var result = isTask ? type.GetGenericArguments()[0] : type;

            // Without this check a coroutine or an Awaitable would be taken for a DTO and never run to its end.
            if (result == typeof(void)
                || result.GetMethod("GetAwaiter", Type.EmptyTypes) != null
                || typeof(System.Collections.IEnumerator).IsAssignableFrom(result)
                || typeof(UnityEngine.Object).IsAssignableFrom(result))
            {
                throw new NotSupportedException(
                    $"return type {type.Name} is not supported. Return ToolResult, a DTO, or a Task<> of either.");
            }
        }

        private static bool IsBuiltIn(MethodInfo method)
        {
            var assembly = method.Module.Assembly.GetName().Name;
            return assembly == "UnityAiBridge.Tools" || assembly == "UnityAiBridge.Editor" || assembly == "UnityAiBridge.Tools.UGui"
                   || assembly == "UnityAiBridge.Tools.TestRunner" || assembly == "UnityAiBridge.Tools.Navigation"
                   || assembly == "UnityAiBridge.Tools.Tilemap";
        }

        private static string FullName(MethodInfo method)
        {
            return $"{method.DeclaringType?.FullName}.{method.Name}";
        }
    }
}
