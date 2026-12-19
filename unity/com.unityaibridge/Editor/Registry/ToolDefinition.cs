#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>A checked tool method with everything needed to describe and call it. Immutable.</summary>
    internal sealed class ToolDefinition
    {
        private readonly BridgeToolAttribute _attribute;
        private readonly ServerPartAttribute? _part;

        public ToolDefinition(BridgeToolAttribute attribute, MethodInfo method, IReadOnlyList<ToolParameter> parameters)
        {
            _attribute = attribute;
            _part = method.GetCustomAttribute<ServerPartAttribute>();
            Method = method;
            Parameters = parameters;
            InputSchema = SchemaBuilder.ForParameters(parameters);
        }

        /// <summary>The name by which a message of the server calls it.</summary>
        public string Name => _attribute.Name;

        /// <summary>The name that agents and the user know.</summary>
        public string PublicName => _part?.ServerTool ?? Name;

        /// <summary>Only the server calls it, for a tool of its own. It is not in the list of tools.</summary>
        public bool IsServerPart => _part != null;

        public string Category => _attribute.Category;

        /// <summary>What the tool may change.</summary>
        public AccessLevel Access => _attribute.Access;

        /// <summary>The level that the user must have turned on.</summary>
        public AccessLevel Needs => _part?.Needs ?? Access;

        public ToolModes Modes => _attribute.Modes;

        /// <summary>The tool works in an Undo group of its own.</summary>
        public bool UsesUndo => _attribute.UsesUndo && Access != AccessLevel.ReadOnly;

        public bool Destructive => _attribute.Destructive;

        /// <summary>The call can be tried and reverted. The registry checks that the tool is fit for it.</summary>
        public bool SupportsDryRun => _attribute.SupportsDryRun;

        public bool AllowInBatch => _attribute.AllowInBatch;

        /// <summary>The tool may go on after it has given the main thread back.</summary>
        public bool IsAsync => typeof(Task).IsAssignableFrom(Method.ReturnType);

        public MethodInfo Method { get; }

        /// <summary>In the order of the method's signature.</summary>
        public IReadOnlyList<ToolParameter> Parameters { get; }

        public JObject InputSchema { get; }

        /// <summary>The arguments as the journal keeps them.</summary>
        public JObject? ForJournal(JObject? args)
        {
            var left = Parameters.Where(p => !p.InJournal && args?[p.Name] != null).ToList();
            if (left.Count == 0)
            {
                return args;
            }

            // Not a deep copy of everything: what is left out is big.
            return new JObject(args!.Properties().Where(a => left.All(p => p.Name != a.Name)).Select(a => new JProperty(a.Name, a.Value.DeepClone())));
        }

        public ToolDescriptor ToDescriptor()
        {
            return new ToolDescriptor
            {
                Name = Name,
                Description = _attribute.Description,
                InputSchema = InputSchema,
                Category = Category,
                Access = Access.ToString(),
                Modes = Modes.ToString(),
                Destructive = Destructive,
                SupportsDryRun = SupportsDryRun,
                Version = _attribute.Version
            };
        }
    }

    internal sealed class ToolParameter
    {
        public ToolParameter(string name, Type type, string? description, bool injected, bool required, object? defaultValue, bool inJournal = true)
        {
            InJournal = inJournal;
            Name = name;
            Type = type;
            Description = description;
            Injected = injected;
            Required = required;
            DefaultValue = defaultValue;
        }

        public string Name { get; }

        public Type Type { get; }

        public string? Description { get; }

        /// <summary>Supplied by the bridge and hidden from the agent.</summary>
        public bool Injected { get; }

        public bool Required { get; }

        public object? DefaultValue { get; }

        public bool InJournal { get; }
    }
}
