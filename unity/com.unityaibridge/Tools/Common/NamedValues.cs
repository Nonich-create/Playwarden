#nullable enable

using System.Globalization;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditorInternal;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>Tags and layers by the names that the agent uses.</summary>
    internal static class NamedValues
    {
        /// <exception cref="ToolException">The project has no such tag.</exception>
        public static string Tag(string tag)
        {
            var known = InternalEditorUtility.tags;
            if (known.Contains(tag))
            {
                return tag;
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The project has no tag '{tag}'.",
                $"Tags: {string.Join(", ", known.Take(30))}. New tags are added in Project Settings > Tags and Layers.");
        }

        /// <param name="layer">The name of a layer, or its number from 0 to 31 as text.</param>
        /// <exception cref="ToolException">The layer is not defined.</exception>
        public static int Layer(string layer)
        {
            if (int.TryParse(layer, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 0 && number < 32)
            {
                return number;
            }

            var index = LayerMask.NameToLayer(layer);
            if (index >= 0)
            {
                return index;
            }

            var names = Enumerable.Range(0, 32).Select(LayerMask.LayerToName).Where(n => n.Length > 0);
            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"The project has no layer '{layer}'.",
                $"Layers: {string.Join(", ", names)}.");
        }

        public static string LayerName(int layer)
        {
            var name = LayerMask.LayerToName(layer);
            return name.Length > 0 ? name : layer.ToString(CultureInfo.InvariantCulture);
        }

        public static string TypeLabel(Component? component)
        {
            // A script that cannot be loaded leaves an empty slot in the list of components.
            return component == null ? "Missing script" : component.GetType().Name;
        }
    }
}
