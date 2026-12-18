#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>A checked tool method with everything needed to describe and call it. Immutable.</summary>
    internal sealed class ToolDefinition
    {
        private readonly BridgeToolAttribute _attribute;

        public ToolDefinition(BridgeToolAttribute attribute, MethodInfo method, IReadOnlyList<ToolParameter> parameters)
        {
            _attribute = attribute;
            Method = method;
            Parameters = parameters;
            InputSchema = SchemaBuilder.ForParameters(parameters);
        }

        public string Name => _attribute.Name;

        public string Category => _attribute.Category;

        public AccessLevel Access => _attribute.Access;

        public ToolModes Modes => _attribute.Modes;

        /// <summary>The tool works in an Undo group of its own.</summary>
        public bool UsesUndo => _attribute.UsesUndo && Access != AccessLevel.ReadOnly;

        public MethodInfo Method { get; }

        /// <summary>In the order of the method's signature.</summary>
        public IReadOnlyList<ToolParameter> Parameters { get; }

        public JObject InputSchema { get; }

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
                Destructive = _attribute.Destructive,
                Version = _attribute.Version
            };
        }
    }

    internal sealed class ToolParameter
    {
        public ToolParameter(string name, Type type, string? description, bool injected, bool required, object? defaultValue)
        {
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
    }
}
