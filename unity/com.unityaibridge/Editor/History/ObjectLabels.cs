#nullable enable

using System.Collections.Generic;
using UnityAiBridge.Editor.Objects;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Editor.History
{
    /// <summary>
    /// The paths that stand for objects in a history, and the last known path of every object that was named once: an object that is
    /// deleted is gone, and the event of Unity tells only its id. Main thread only.
    /// </summary>
    /// <remarks>
    /// To find the place of an object among the objects of the same name, every sibling has to be looked at. Between
    /// <see cref="BeginBatch"/> and <see cref="EndBatch"/> that is done once for a parent, not once for each of its children: a scene with
    /// thousands of objects under one parent costs one pass for all the objects of a batch of events, not one for each.
    /// </remarks>
    internal sealed class ObjectLabels
    {
        /// <summary>The names of objects that are deleted stay known until this many are known: the id of a deleted object is not used again.</summary>
        public const int MaxKnown = 4096;

        private readonly Dictionary<int, string> _known = new Dictionary<int, string>();

        // The part of a path that every child of a parent stands for; null when no path can lead to the child.
        private readonly Dictionary<int, Dictionary<Transform, string?>> _siblings = new Dictionary<int, Dictionary<Transform, string?>>();
        private bool _batch;

        /// <summary>The path of an object, looked up without a batch.</summary>
        internal static string Of(GameObject go)
        {
            return new ObjectLabels().LabelOf(go);
        }

        /// <summary>The scene is not changed until <see cref="EndBatch"/>: the places of the siblings are kept.</summary>
        public void BeginBatch()
        {
            _batch = true;
            _siblings.Clear();
        }

        public void EndBatch()
        {
            _batch = false;
            _siblings.Clear();
        }

        public bool TryGet(int id, out string label)
        {
            return _known.TryGetValue(id, out label!);
        }

        public void Remember(int id, string label)
        {
            if (_known.Count >= MaxKnown)
            {
                _known.Clear();
            }

            _known[id] = label;
        }

        /// <summary>The path or the name that stands for an object in a history.</summary>
        public string LabelOf(GameObject go)
        {
            if (PrefabPaths.Of(go) is { } inPrefab)
            {
                return inPrefab;
            }

            var own = !_batch;
            if (own)
            {
                BeginBatch();
            }

            try
            {
                var parts = new List<string>();
                for (var node = go.transform; node != null; node = node.parent)
                {
                    if (!PartsOf(node.parent).TryGetValue(node, out var part) || part == null)
                    {
                        // Not in a scene, or no path can lead to it.
                        return node.name;
                    }

                    parts.Add(part);
                }

                parts.Reverse();
                return "/" + string.Join("/", parts);
            }
            finally
            {
                if (own)
                {
                    EndBatch();
                }
            }
        }

        private Dictionary<Transform, string?> PartsOf(Transform? parent)
        {
            var key = parent != null ? (int)parent.GetEntityId() : 0;
            if (_siblings.TryGetValue(key, out var parts))
            {
                return parts;
            }

            var siblings = parent != null ? Children(parent) : Roots();
            var names = new string[siblings.Count];
            var counts = new Dictionary<string, int>(siblings.Count);
            for (var i = 0; i < siblings.Count; i++)
            {
                names[i] = siblings[i].name;
                counts[names[i]] = counts.TryGetValue(names[i], out var count) ? count + 1 : 1;
            }

            parts = new Dictionary<Transform, string?>(siblings.Count);
            var seen = new Dictionary<string, int>();
            for (var i = 0; i < siblings.Count; i++)
            {
                var name = names[i];
                var place = seen.TryGetValue(name, out var before) ? before : 0;
                seen[name] = place + 1;
                parts[siblings[i]] = name.IndexOf('/') >= 0 ? null : counts[name] > 1 || name.Length == 0 ? $"{name}[{place}]" : name;
            }

            _siblings[key] = parts;
            return parts;
        }

        private static List<Transform> Children(Transform parent)
        {
            var children = new List<Transform>(parent.childCount);
            for (var i = 0; i < parent.childCount; i++)
            {
                children.Add(parent.GetChild(i));
            }

            return children;
        }

        private static List<Transform> Roots()
        {
            var roots = new List<Transform>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                {
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        roots.Add(root.transform);
                    }
                }
            }

            return roots;
        }
    }
}
