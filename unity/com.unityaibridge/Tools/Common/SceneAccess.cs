#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One open scene.</summary>
    public sealed class SceneSummary
    {
        /// <summary>Position among the open scenes; <c>#index</c> refers to the scene where its name is not unique.</summary>
        public int Index { get; set; }

        public string Name { get; set; } = "";

        /// <summary>Empty for a scene that has never been saved.</summary>
        public string Path { get; set; } = "";

        public bool Active { get; set; }

        public bool Dirty { get; set; }

        public int RootCount { get; set; }
    }

    /// <summary>Open scenes and the objects in them.</summary>
    internal static class SceneAccess
    {
        private static Scene _persistent;

        public static string NameOf(Scene scene)
        {
            return scene.name.Length == 0 ? "Untitled" : scene.name;
        }

        /// <summary>For the text of an error: each with its file.</summary>
        public static string NamesWithPaths(IEnumerable<Scene> scenes)
        {
            return string.Join(", ", scenes.Select(s => $"'{NameOf(s)}'" + (s.path.Length > 0 ? $" ({s.path})" : " (never saved)")));
        }

        /// <summary>In Play Mode the last one is DontDestroyOnLoad, with the objects that outlive a change of scenes.</summary>
        public static List<Scene> Loaded()
        {
            var scenes = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                {
                    scenes.Add(scene);
                }
            }

            if (Application.isPlaying && PersistentScene() is var persistent && persistent.IsValid())
            {
                scenes.Add(persistent);
            }

            return scenes;
        }

        /// <param name="reference">The path, the name or <c>#index</c> of an open scene.</param>
        /// <exception cref="ToolException">There is no such scene, or the name is not unique.</exception>
        public static Scene Find(string reference)
        {
            var scenes = Loaded();
            var text = (reference ?? "").Trim();
            if (text.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The scene is empty.", "Give the name, path or #index of an open scene.");
            }

            var matches = text.Length > 1 && text[0] == '#' && int.TryParse(text.Substring(1), out var index)
                ? scenes.Where((_, i) => i == index).ToList()
                : scenes.Where(s => string.Equals(s.path, text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0 && text[0] != '#')
            {
                matches = scenes.Where(s => string.Equals(NameOf(s), text, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            var open = string.Join(", ", scenes.Select((s, i) => $"#{i} {NameOf(s)}" + (s.path.Length > 0 ? $" ({s.path})" : "")));
            throw new ToolException(
                matches.Count == 0 ? ToolErrorCodes.ObjectNotFound : ToolErrorCodes.AmbiguousObject,
                matches.Count == 0 ? $"There is no open scene '{reference}'." : $"{matches.Count} open scenes are called '{reference}'.",
                $"Open scenes: {open}. Give the path or #index.");
        }

        public static List<SceneSummary> Describe()
        {
            var active = SceneManager.GetActiveScene();
            return Loaded().Select((s, i) => new SceneSummary
            {
                Index = i,
                Name = NameOf(s),
                Path = s.path,
                Active = s == active,
                Dirty = s.isDirty,
                RootCount = s.rootCount
            }).ToList();
        }

        /// <summary>The roots of all open scenes, scene after scene.</summary>
        public static List<Transform> AllRoots()
        {
            return Loaded().SelectMany(s => s.GetRootGameObjects()).Select(g => g.transform).ToList();
        }

        public static List<Transform> ChildrenOf(Transform parent)
        {
            var children = new List<Transform>(parent.childCount);
            for (var i = 0; i < parent.childCount; i++)
            {
                children.Add(parent.GetChild(i));
            }

            return children;
        }

        // Unity does not list this scene; only an object in it tells which it is. The object resolver has the same.
        private static Scene PersistentScene()
        {
            if (!_persistent.IsValid())
            {
                var probe = new GameObject("AI Bridge Probe") { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    Object.DontDestroyOnLoad(probe);
                    _persistent = probe.scene;
                }
                finally
                {
                    Object.DestroyImmediate(probe);
                }
            }

            return _persistent;
        }

        /// <summary>
        /// The object to change for one that a reference has led to. Inside of a prefab file it is another one: that of the loaded
        /// contents, which are saved when the tool has succeeded. Call it for every object that gets a change or a child.
        /// </summary>
        /// <exception cref="ToolException">The object cannot be changed. Nothing was changed.</exception>
        public static T Editable<T>(ToolContext context, T found, string reference)
            where T : Object
        {
            var editable = context.Prefabs.Edit(found);
            RequireSceneObject(editable is Component component ? component.gameObject : (GameObject)(Object)editable, reference);
            return editable;
        }

        /// <summary>The checks of <see cref="Editable{T}"/> alone, for a tool that has to wait before it changes the object.</summary>
        /// <exception cref="ToolException">The object cannot be changed.</exception>
        public static void RequireEditable(ToolContext context, GameObject found, string reference)
        {
            if (EditorUtility.IsPersistent(found))
            {
                context.Prefabs.Check(AssetDatabase.GetAssetPath(found));
            }
            else
            {
                RequireSceneObject(found, reference);
            }
        }

        /// <summary>The object is in the contents of a prefab that a tool changes, not in a scene and not in Prefab Mode of the user.</summary>
        public static bool IsInPrefab(GameObject go)
        {
            return go.scene.IsValid() && EditorSceneManager.IsPreviewScene(go.scene) && PrefabStageUtility.GetPrefabStage(go) == null;
        }

        /// <summary>The root of a prefab that a tool changes. It cannot be deleted, renamed or moved below another object.</summary>
        public static bool IsPrefabRoot(GameObject go)
        {
            return go.transform.parent == null && IsInPrefab(go);
        }

        /// <exception cref="ToolException">One of the objects is inside of a prefab, and the other one is not in the same.</exception>
        public static void RequireSamePlace(GameObject go, GameObject parent, string parentReference)
        {
            if (go.scene != parent.scene && (IsInPrefab(go) || IsInPrefab(parent)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{parentReference}' cannot be the parent: '{go.name}' is not in the same {(IsInPrefab(parent) ? "prefab" : "scene")}.",
                    "To put a scene object into a prefab, make a prefab of it with create_prefab and place that with instantiate_prefab.");
            }
        }

        /// <summary>Also for an object in a prefab file, where Unity takes everything for inactive.</summary>
        public static bool IsActive(GameObject go)
        {
            return EditorUtility.IsPersistent(go) ? go.GetComponentsInParent<Transform>(true).All(t => t.gameObject.activeSelf) : go.activeInHierarchy;
        }

        /// <summary>For tools that work with the open scenes, not with assets.</summary>
        /// <exception cref="ToolException">The object is an asset, such as a prefab.</exception>
        public static void RequireSceneObject(GameObject go, string reference)
        {
            if (EditorUtility.IsPersistent(go) || !go.scene.IsValid())
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' is an asset ({AssetDatabase.GetAssetPath(go)}), not an object of an open scene.",
                    "Place an instance of the prefab in the scene and use that.");
            }
        }

        /// <summary>The object is inside a prefab instance and cannot be removed or moved on its own.</summary>
        public static bool IsFixedPrefabPart(GameObject go)
        {
            return PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go);
        }

        public static void MarkDirty(GameObject go)
        {
            // In Play Mode the scene is restored anyway, and the call is not allowed.
            if (!EditorApplication.isPlaying && go.scene.IsValid())
            {
                EditorSceneManager.MarkSceneDirty(go.scene);
            }
        }
    }

    /// <summary>
    /// The text form of the place of an object in the scene, such as <c>/Root/Child[1]</c>. The index counts the objects
    /// of the same name among the same parent's children; roots are counted across all open scenes. A name that itself
    /// looks like it has an index always gets one more: the last one counts.
    /// The other half of this is in the object resolver of the editor assembly, and a test keeps them equal.
    /// </summary>
    internal static class ScenePaths
    {
        private static readonly Regex EndsWithIndex = new Regex("\\[[0-9]+\\]\\z", RegexOptions.CultureInvariant);

        /// <returns>Null when no path leads to the object, only its id: it or a parent has '/' in the name, or is in no open scene.</returns>
        public static string? Of(Transform transform)
        {
            var parts = new List<string>();
            for (var node = transform; node != null; node = node.parent)
            {
                var siblings = node.parent != null ? SceneAccess.ChildrenOf(node.parent) : SceneAccess.AllRoots();
                var position = siblings.IndexOf(node);
                // Not among them: an object of a prefab asset.
                if (position < 0 || !(Segments(siblings)[position] is { } segment))
                {
                    return null;
                }

                parts.Add(segment);
            }

            parts.Reverse();
            return "/" + string.Join("/", parts);
        }

        /// <summary>The path of a child, or null when there is none.</summary>
        public static string? Join(string? parent, string? segment)
        {
            return parent == null || segment == null ? null : parent + "/" + segment;
        }

        /// <summary>The path part of each of the objects that have one parent; null for a name with '/'.</summary>
        public static string?[] Segments(IReadOnlyList<Transform> siblings)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sibling in siblings)
            {
                counts[sibling.name] = counts.TryGetValue(sibling.name, out var n) ? n + 1 : 1;
            }

            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var segments = new string?[siblings.Count];
            for (var i = 0; i < segments.Length; i++)
            {
                var name = siblings[i].name;
                var index = seen.TryGetValue(name, out var s) ? s : 0;
                seen[name] = index + 1;
                segments[i] = name.IndexOf('/') >= 0 ? null
                    : counts[name] > 1 || name.Length == 0 || EndsWithIndex.IsMatch(name) ? $"{name}[{index}]"
                    : name;
            }

            return segments;
        }
    }
}
