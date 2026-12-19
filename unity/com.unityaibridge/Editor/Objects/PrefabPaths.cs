#nullable enable

using System;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// References to what is inside of a prefab file: <c>Assets/Enemy.prefab#/Enemy/Weapon[1]</c> is an object, and
    /// <c>Assets/Enemy.prefab#/Enemy/Weapon#UnityEngine.BoxCollider[1]</c> one of its components. Unlike an entity id, such a
    /// reference holds while the file is loaded and saved again.
    /// </summary>
    /// <remarks>
    /// The index counts the objects of the same name below one parent, as in the paths of a scene, or the components of the
    /// same class. In names '/', '#' and '%' are written as %2F, %23 and %25, so every object has a reference.
    /// </remarks>
    internal static class PrefabPaths
    {
        private const string Mark = "#/";

        private static readonly Regex EndsWithIndex = new Regex("\\[[0-9]+\\]\\z", RegexOptions.CultureInvariant);

        /// <returns>Null for an object that is not inside of a prefab or model file, nor in the loaded contents of one.</returns>
        public static string? Of(Object target)
        {
            var component = target as Component;
            var go = component != null ? component.gameObject : target as GameObject;
            if (go == null)
            {
                return null;
            }

            var file = EditorUtility.IsPersistent(go) ? AssetDatabase.GetAssetPath(go) : PrefabScope.FileOf(go.scene);
            if (string.IsNullOrEmpty(file))
            {
                return null;
            }

            var path = "";
            for (var node = go.transform; node != null; node = node.parent)
            {
                path = "/" + SegmentOf(node) + path;
            }

            return file + "#" + path + (component != null ? "#" + SuffixOf(component) : "");
        }

        /// <param name="text">A reference that starts with the path of an asset.</param>
        /// <param name="path">The part after '#', as it was written.</param>
        /// <param name="component">The class of the component, perhaps with an index; null when the object itself is meant.</param>
        /// <returns>False when the text has no such form. A folder may have '#' at the end of its name.</returns>
        public static bool TrySplit(string text, out string file, out string path, out string? component)
        {
            for (var mark = text.IndexOf(Mark, StringComparison.Ordinal); mark >= 0; mark = text.IndexOf(Mark, mark + 1, StringComparison.Ordinal))
            {
                file = text.Substring(0, mark).Replace('\\', '/');
                if (file.LastIndexOf('.') <= file.LastIndexOf('/') || AssetDatabase.IsValidFolder(file))
                {
                    continue;
                }

                path = text.Substring(mark + 1);
                var last = path.LastIndexOf('#');
                component = last > 0 ? path.Substring(last + 1).Trim() : null;
                path = last > 0 ? path.Substring(0, last) : path;
                return true;
            }

            file = path = "";
            component = null;
            return false;
        }

        /// <summary>Only the three signs that <see cref="Of"/> replaces: a name such as "100%" may be written as it is.</summary>
        public static string Decode(string segment)
        {
            return segment.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase).Replace("%23", "#").Replace("%25", "%");
        }

        private static string Encode(string name)
        {
            return name.Replace("%", "%25").Replace("/", "%2F").Replace("#", "%23");
        }

        // The same rule as in ScenePaths of the tools.
        private static string SegmentOf(Transform node)
        {
            var name = node.name;
            var index = 0;
            var count = 1;
            if (node.parent != null)
            {
                var same = node.parent.Cast<Transform>().Where(t => t.name == name).ToList();
                index = same.IndexOf(node);
                count = same.Count;
            }

            return Encode(name) + (count > 1 || name.Length == 0 || EndsWithIndex.IsMatch(name) ? $"[{index}]" : "");
        }

        private static string SuffixOf(Component component)
        {
            var type = component.GetType();
            var same = component.GetComponents(type).Where(c => c != null && c.GetType() == type).ToList();
            return type.FullName + (same.Count > 1 ? $"[{same.IndexOf(component)}]" : "");
        }
    }
}
