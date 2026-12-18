#nullable enable

using System;

namespace UnityAiBridge.Sdk
{
    /// <summary>Describes a tool parameter, or a member of a parameter's DTO, to the agent.</summary>
    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class ToolParamAttribute : Attribute
    {
        public ToolParamAttribute(string description)
        {
            Description = description;
        }

        public string Description { get; }
    }
}
