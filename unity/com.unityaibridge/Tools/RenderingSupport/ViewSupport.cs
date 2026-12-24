#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Light2D of URP, which the package of the bridge cannot reference: URP is optional. It is found by name, and its properties are read and
    /// written by reflection. Main thread only.
    /// </summary>
    internal static class Light2DAccess
    {
        private const string TypeName = "UnityEngine.Rendering.Universal.Light2D";

        private static readonly Type? LightType = Find();

        public static bool Available => LightType != null;

        public static Type Type => LightType ?? throw new InvalidOperationException("URP is not installed.");

        public static Component? On(GameObject go)
        {
            return LightType != null && go.TryGetComponent(LightType, out var found) ? found : null;
        }

        public static bool Is(Component component)
        {
            return LightType != null && LightType.IsInstanceOfType(component);
        }

        public static T Get<T>(Component light, string property)
        {
            return (T)Property(light, property).GetValue(light);
        }

        /// <summary>The setter of Light2D does its own bookkeeping, such as the mesh of the light.</summary>
        public static void Set(Component light, string property, object value)
        {
            var info = Property(light, property);
            info.SetValue(light, info.PropertyType.IsEnum && value is string name ? Enum.Parse(info.PropertyType, name) : value);
        }

        /// <summary>
        /// Light2D works out how far it reaches in LateUpdate, which the editor runs only between frames. A picture that is taken in the same
        /// frame, such as the next step of a batch, would show the light as it was.
        /// </summary>
        public static void Refresh(Component light)
        {
            light.GetType().GetMethod("LateUpdate", BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)?.Invoke(light, null);
        }

        private static PropertyInfo Property(Component light, string name)
        {
            return light.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The Light2D of this version of URP has no property '{name}'.", "This tool was made for URP 14 and later.");
        }

        private static Type? Find()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name.StartsWith("Unity.RenderPipelines.Universal", StringComparison.Ordinal) && assembly.GetType(TypeName) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>The object of a tool that either changes one that is there or makes a new one.</summary>
    internal static class ViewTarget
    {
        /// <param name="target">An object, or a component of it; null makes a new object.</param>
        /// <exception cref="ToolException">The reference leads to something else, or the object cannot be changed. Nothing was changed.</exception>
        public static GameObject? Existing(ToolContext context, string? target)
        {
            if (target == null)
            {
                return null;
            }

            var found = context.Objects.Resolve<Object>(target);
            var go = found switch
            {
                GameObject own => own,
                Component component => component.gameObject,
                _ => throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{target}' is a {found.GetType().Name}, not an object of a scene.", "Give the id or the scene path of an object.")
            };
            return SceneAccess.Editable(context, go, target);
        }

        /// <summary>Done after every check: it changes the scene.</summary>
        public static GameObject Create(string name, Vector3? position, Vector3? rotation)
        {
            var go = new GameObject(name);
            Undo.RegisterCreatedObjectUndo(go, "Create " + name);
            if (position != null)
            {
                go.transform.position = position.Value;
            }

            if (rotation != null)
            {
                go.transform.eulerAngles = rotation.Value;
            }

            return go;
        }

        /// <exception cref="ToolException">Not a colour.</exception>
        public static Color Color(string name, JToken value)
        {
            var color = ShaderProperties.ParseColor(name, value);
            return Enumerable.Range(0, 4).All(i => color[i] >= 0 && color[i] <= 1)
                ? color
                : throw new ToolException(ToolErrorCodes.InvalidArguments, $"The parts of '{name}' must be from 0 to 1. Nothing was changed.");
        }

        public static string ColorText(Color color)
        {
            return "#" + ColorUtility.ToHtmlStringRGBA(color);
        }
    }
}
