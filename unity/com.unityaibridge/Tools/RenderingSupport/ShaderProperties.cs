#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityAiBridge.Tools
{
    /// <summary>One value for one property of a shader, checked and ready to be written.</summary>
    internal sealed class ShaderWrite
    {
        public ShaderWrite(string name, ShaderPropertyType type, object? value)
        {
            Name = name;
            Type = type;
            Value = value;
        }

        public string Name { get; }

        public ShaderPropertyType Type { get; }

        /// <summary>A float, an int, a Color, a Vector4 or a Texture; null removes a texture.</summary>
        public object? Value { get; }

        public void Apply(Material material)
        {
            switch (Type)
            {
                case ShaderPropertyType.Color:
                    material.SetColor(Name, (Color)Value!);
                    break;
                case ShaderPropertyType.Vector:
                    material.SetVector(Name, (Vector4)Value!);
                    break;
                case ShaderPropertyType.Texture:
                    material.SetTexture(Name, (Texture?)Value);
                    break;
                case ShaderPropertyType.Int:
                    material.SetInteger(Name, (int)Value!);
                    break;
                default:
                    material.SetFloat(Name, (float)Value!);
                    break;
            }
        }
    }

    /// <summary>The properties of shaders by their exact names, and their values as JSON.</summary>
    internal static class ShaderProperties
    {
        /// <param name="reference">A name as in the menu of materials, an asset path or guid of a shader or a material, or a word: Lit, Unlit, Sprite.</param>
        /// <param name="material">The material, when the reference names one.</param>
        /// <exception cref="ToolException">There is no such shader.</exception>
        public static Shader Resolve(ToolContext context, string reference, PipelineInfo pipeline, SurfaceSpec? surface, out Material? material)
        {
            material = null;
            var text = (reference ?? "").Trim();
            switch (text.ToLowerInvariant())
            {
                case "lit":
                    return pipeline.Find(pipeline.LitName);
                case "unlit":
                    return pipeline.Find(pipeline.UnlitName(surface?.Texture != null, surface?.Transparent == true));
                case "sprite":
                    return pipeline.Find(pipeline.SpriteName);
            }

            if (text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) || (text.Length == 32 && text.All(Uri.IsHexDigit)))
            {
                var path = AssetQueryTools.ResolvePath(context, text);
                material = AssetDatabase.LoadAssetAtPath<Material>(path);
                var loaded = material != null ? material.shader : AssetDatabase.LoadAssetAtPath<Shader>(path);
                return loaded != null ? loaded : throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is neither a shader nor a material.");
            }

            var shader = text.Length > 0 ? Shader.Find(text) : null;
            if (shader != null)
            {
                return shader;
            }

            var near = ClipBuilder.Closest(text, ShaderUtil.GetAllShaderInfo().Select(s => s.name).Where(n => !n.StartsWith("Hidden/", StringComparison.Ordinal)));
            throw new ToolException(
                ToolErrorCodes.ObjectNotFound,
                $"There is no shader '{text}'.",
                (near != null ? $"Did you mean '{near}'? " : "") + $"The name is the one in the menu of shaders, such as '{pipeline.LitName}'; Lit, Unlit and Sprite stand for the shaders of the current pipeline.");
        }

        public static bool IsHidden(Shader shader, int index)
        {
            return (shader.GetPropertyFlags(index) & ShaderPropertyFlags.HideInInspector) != 0;
        }

        /// <exception cref="ToolException">One or more names or values are wrong; all of them are named.</exception>
        public static List<ShaderWrite> Parse(ToolContext context, Shader shader, Dictionary<string, JToken?> values)
        {
            var writes = new List<ShaderWrite>();
            var problems = new List<string>();
            var missing = new List<string>();
            foreach (var (name, value) in values.Select(p => (p.Key, p.Value)))
            {
                var index = shader.FindPropertyIndex(name);
                if (index < 0)
                {
                    var near = ClipBuilder.Closest(name, Names(shader));
                    missing.Add($"'{name}'" + (near != null ? $" (did you mean '{near}'?)" : ""));
                    continue;
                }

                try
                {
                    writes.Add(new ShaderWrite(name, shader.GetPropertyType(index), ValueOf(context, shader, index, name, value)));
                }
                catch (ToolException e)
                {
                    problems.Add(e.Message);
                }
            }

            if (missing.Count > 0)
            {
                throw Missing(shader, $"no property {string.Join(", ", missing)}");
            }

            return problems.Count == 0 ? writes : throw new ToolException(ToolErrorCodes.InvalidArguments, string.Join(" ", problems) + " Nothing was changed.");
        }

        public static ToolException Missing(Shader shader, string what, string? hint = null)
        {
            return new ToolException(
                ToolErrorCodes.ShaderPropertyMissing,
                $"The shader '{shader.name}' has {what}. Unity would ignore it silently. Nothing was changed.",
                (hint != null ? hint + " " : "") + $"get_shader_properties with '{shader.name}' lists what it has.");
        }

        /// <summary>The value in the form that <see cref="Parse"/> takes.</summary>
        public static JToken Read(Material material, int index)
        {
            var shader = material.shader;
            var name = shader.GetPropertyName(index);
            return shader.GetPropertyType(index) switch
            {
                ShaderPropertyType.Color => Token(material.GetColor(name)),
                ShaderPropertyType.Vector => Token(material.GetVector(name)),
                ShaderPropertyType.Texture => Token(material.GetTexture(name)),
                ShaderPropertyType.Int => new JValue(material.GetInteger(name)),
                _ => Number(material.GetFloat(name))
            };
        }

        public static Dictionary<string, JToken> ReadAll(Material material)
        {
            return Enumerable.Range(0, material.shader.GetPropertyCount()).ToDictionary(material.shader.GetPropertyName, i => Read(material, i));
        }

        /// <returns>The default value; for a texture the name of the one that Unity uses when there is none, such as white.</returns>
        public static JToken? DefaultOf(Shader shader, int index)
        {
            return shader.GetPropertyType(index) switch
            {
                ShaderPropertyType.Color => Token((Color)shader.GetPropertyDefaultVectorValue(index)),
                ShaderPropertyType.Vector => Token(shader.GetPropertyDefaultVectorValue(index)),
                ShaderPropertyType.Texture => new JValue(shader.GetPropertyTextureDefaultName(index)),
                ShaderPropertyType.Int => new JValue(shader.GetPropertyDefaultIntValue(index)),
                _ => Number(shader.GetPropertyDefaultFloatValue(index))
            };
        }

        /// <exception cref="ToolException">There is no such texture, or it is of another shape than the property takes.</exception>
        public static Texture LoadTexture(ToolContext context, Shader shader, int index, string reference, string what)
        {
            var texture = (Texture)ClipBuilder.ResolveObject(context, reference, typeof(Texture), out var path);
            if (path.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"{what} is the texture '{texture.name}', which is in no file, so a material cannot keep it. Nothing was changed.");
            }

            var wanted = shader.GetPropertyTextureDimension(index);
            return wanted == TextureDimension.Any || texture.dimension == wanted
                ? texture
                : throw new ToolException(ToolErrorCodes.InvalidArguments, $"{what} takes a texture of the shape {wanted}, but '{reference}' is {texture.dimension}.");
        }

        private static IEnumerable<string> Names(Shader shader)
        {
            return Enumerable.Range(0, shader.GetPropertyCount()).Select(shader.GetPropertyName);
        }

        private static object? ValueOf(ToolContext context, Shader shader, int index, string name, JToken? value)
        {
            switch (shader.GetPropertyType(index))
            {
                case ShaderPropertyType.Color:
                    return ParseColor(name, value);
                case ShaderPropertyType.Vector:
                    return Vector(name, value, "a vector {x, y, z, w}", 0, "x", "y", "z", "w");
                case ShaderPropertyType.Texture:
                    return value == null || value.Type == JTokenType.Null ? null
                        : value.Type == JTokenType.String ? LoadTexture(context, shader, index, (string)value!, $"'{name}'")
                        : throw Wrong(name, value, "the path of a texture, or null");
                case ShaderPropertyType.Int:
                    return value?.Type == JTokenType.Integer ? (int)value : throw Wrong(name, value, "a whole number");
                default:
                    var number = value?.Type switch
                    {
                        // A switch of the Inspector is a number in the shader.
                        JTokenType.Boolean => (bool)value! ? 1f : 0f,
                        JTokenType.Integer => (float)value!,
                        JTokenType.Float => (float)value!,
                        _ => throw Wrong(name, value, "a number")
                    };
                    if (float.IsNaN(number) || float.IsInfinity(number))
                    {
                        throw Wrong(name, value, "a number");
                    }

                    if (shader.GetPropertyType(index) == ShaderPropertyType.Range && shader.GetPropertyRangeLimits(index) is var range && (number < range.x || number > range.y))
                    {
                        throw Wrong(name, value, $"from {Text(range.x)} to {Text(range.y)}");
                    }

                    return number;
            }
        }

        /// <exception cref="ToolException">It is not a colour.</exception>
        public static Color ParseColor(string name, JToken? value)
        {
            const string Form = "a colour {r, g, b, a} or \"#FF8000\"";
            return value == null || value.Type != JTokenType.String ? (Color)Vector(name, value, Form, 1, "r", "g", "b", "a")
                : ColorUtility.TryParseHtmlString((string)value!, out var parsed) ? parsed
                : throw Wrong(name, value, Form);
        }

        private static Vector4 Vector(string name, JToken? value, string form, float last, params string[] parts)
        {
            var result = new Vector4(0, 0, 0, last);
            if (!(value is JObject given) || given.Count == 0)
            {
                throw Wrong(name, value, form);
            }

            foreach (var part in given.Properties())
            {
                var i = Array.IndexOf(parts, part.Name);
                if (i < 0 || (part.Value.Type != JTokenType.Integer && part.Value.Type != JTokenType.Float))
                {
                    throw Wrong(name, value, form);
                }

                result[i] = (float)part.Value;
            }

            // A colour without one of them is a mistake; of a vector many shaders use only the first parts.
            return parts[0] == "x" || parts.Take(3).All(given.ContainsKey) ? result : throw Wrong(name, value, form);
        }

        private static ToolException Wrong(string name, JToken? value, string form)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, $"'{name}' must be {form}, got {ToolLog.Short(value?.ToString(Newtonsoft.Json.Formatting.None))}.");
        }

        private static JToken Token(Color c)
        {
            return new JObject { ["r"] = Number(c.r), ["g"] = Number(c.g), ["b"] = Number(c.b), ["a"] = Number(c.a) };
        }

        private static JToken Token(Vector4 v)
        {
            return new JObject { ["x"] = Number(v.x), ["y"] = Number(v.y), ["z"] = Number(v.z), ["w"] = Number(v.w) };
        }

        private static JToken Token(Texture? texture)
        {
            if (texture == null)
            {
                return JValue.CreateNull();
            }

            var path = AssetDatabase.GetAssetPath(texture);
            return new JValue(path.Length > 0 ? path : texture.name);
        }

        private static JToken Number(float value)
        {
            return new JValue(Math.Round(value, 4));
        }

        private static string Text(float value)
        {
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }
}
