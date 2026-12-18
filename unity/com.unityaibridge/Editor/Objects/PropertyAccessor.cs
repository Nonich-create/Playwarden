#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>Reads and writes any serialized property by its path. Main thread only.</summary>
    internal sealed class PropertyAccessor : IPropertyAccessor
    {
        private readonly IObjectResolver _objects;
        private readonly PropertyWriter _writer;

        public PropertyAccessor(IObjectResolver objects, ITypeResolver types)
        {
            _objects = objects;
            _writer = new PropertyWriter(objects, types);
        }

        public JObject Read(Object target, string path, int depth)
        {
            using var owner = Open(target);
            var property = string.IsNullOrWhiteSpace(path) ? null : PropertyPaths.Find(owner, path);
            return PropertyReader.Read(_objects, owner, property, Math.Max(0, depth));
        }

        public void Write(Object target, string path, JToken value)
        {
            using var owner = Open(target);
            var values = string.IsNullOrWhiteSpace(path)
                ? value as JObject ?? throw new ToolException(
                    ToolErrorCodes.InvalidArguments, "Without a path the value must be an object of paths and values.")
                : new JObject { [path] = value ?? JValue.CreateNull() };

            // Until ApplyModifiedProperties nothing reaches the object, so one wrong value stops them all.
            var problems = new List<ToolException>();
            foreach (var entry in values.Properties())
            {
                try
                {
                    _writer.Write(PropertyPaths.Find(owner, entry.Name), entry.Value);
                }
                catch (ToolException e)
                {
                    problems.Add(e);
                }
            }

            if (problems.Count == 1)
            {
                throw problems[0];
            }

            if (problems.Count > 1)
            {
                var hint = string.Join(" ", problems.Select(e => e.Hint).Where(h => h != null).Distinct());
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, string.Join(" ", problems.Select(e => e.Message)), hint.Length > 0 ? hint : null);
            }

            // Registers the Undo and the overrides of a prefab instance as well.
            var changed = owner.ApplyModifiedProperties();
            BridgeLog.Trace(
                $"{(changed ? "Wrote" : "No change after writing")} {string.Join(", ", values.Properties().Select(v => v.Name))} "
                + $"of {target.GetType().Name} {_objects.GetId(target)}.");
        }

        private static SerializedObject Open(Object target)
        {
            return target != null ? new SerializedObject(target) : throw new ArgumentNullException(nameof(target));
        }
    }
}
