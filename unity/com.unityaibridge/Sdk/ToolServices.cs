#nullable enable

using System;
using System.Collections.Generic;

namespace UnityAiBridge.Sdk
{
    /// <summary>
    /// Objects that tools receive as parameters. Such a parameter is not shown to the agent.
    /// </summary>
    /// <remarks>
    /// Register from <c>[InitializeOnLoad]</c> or <c>[InitializeOnLoadMethod]</c>: tools are collected right after it.
    /// Main thread only.
    /// </remarks>
    public static class ToolServices
    {
        private static readonly Dictionary<Type, object> Instances = new Dictionary<Type, object>();

        /// <summary>Registers the instance for parameters declared exactly as <typeparamref name="T"/>.</summary>
        public static void Register<T>(T instance)
            where T : class
        {
            Instances[typeof(T)] = instance ?? throw new ArgumentNullException(nameof(instance));
        }

        internal static bool IsRegistered(Type type)
        {
            return Instances.ContainsKey(type);
        }

        internal static object Get(Type type)
        {
            return Instances[type];
        }

        internal static void Unregister(Type type)
        {
            Instances.Remove(type);
        }
    }
}
