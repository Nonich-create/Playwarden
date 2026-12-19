#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// Finds objects by the references that agents use and gives objects their ids. Main thread only.
    /// </summary>
    /// <remarks>
    /// An id is <c>&lt;editor session&gt;:&lt;entity id&gt;</c>. The entity id of an object is valid until the editor is closed,
    /// so the label tells an id of an earlier run from an id of an object that is gone. This class is the only
    /// place that turns an <see cref="EntityId"/> into text and back.
    /// Objects inside of prefab files have no such id but a reference by their place, see <see cref="PrefabPaths"/>. It leads to
    /// the object of the file; <see cref="IPrefabEditor.Edit{T}"/> gives the one to change.
    /// </remarks>
    internal sealed class ObjectResolver : IObjectResolver
    {
        private const int LabelLength = 8;
        private const int MaxCandidates = 5;
        private const string GlobalIdPrefix = "GlobalObjectId_V1-";

        private const string Formats =
            "Use an id from an earlier result, a scene path such as /Root/Child[1], "
            + "an asset path such as Assets/Prefabs/Tree.prefab, a place inside of a prefab such as Assets/Prefabs/Tree.prefab#/Tree/Leaf, "
            + "or a GlobalObjectId.";

        private static readonly Regex IdPattern = new Regex("^([^:/\\s]+):(-?[0-9]+)$", RegexOptions.CultureInvariant);

        // Only the last [n] is the index. A name may have line breaks.
        private static readonly Regex SegmentPattern =
            new Regex("^(?<name>.*?)(\\[(?<index>[0-9]+)\\])?\\z", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        private static Scene _persistent;

        private readonly string _label;

        /// <param name="editorSessionId">Tells this run of the editor from the others.</param>
        public ObjectResolver(string editorSessionId)
        {
            _label = (editorSessionId.Length > LabelLength ? editorSessionId.Substring(0, LabelLength) : editorSessionId)
                .ToLowerInvariant();
        }

        public T Resolve<T>(string reference)
            where T : Object
        {
            var text = (reference ?? "").Trim();
            if (text.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The object reference is empty.", Formats);
            }

            Object found;
            if (text.StartsWith(GlobalIdPrefix, StringComparison.Ordinal))
            {
                found = ResolveGlobalId(text);
            }
            else if (text[0] == '/')
            {
                // Spaces at the end belong to the name.
                found = ResolvePath(reference!.TrimStart(), "", Roots()).gameObject;
            }
            else if (IdPattern.Match(text) is { Success: true } id)
            {
                found = ResolveId(text, id.Groups[1].Value, id.Groups[2].Value);
            }
            else if (IsAssetPath(text))
            {
                found = !AssetDatabase.AssetPathExists(text)
                        && PrefabPaths.TrySplit(reference!.TrimStart(), out var file, out var path, out var component)
                    ? ResolveInPrefab(file, path, component)
                    : ResolveAsset(text);
            }
            else
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{text}' is not an object reference.",
                    text.IndexOf('/') < 0 ? $"For a root object of the scene write '/{text}'. {Formats}" : Formats);
            }

            if (found is T typed)
            {
                return typed;
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"'{text}' is a {found.GetType().Name}, not a {typeof(T).Name}.",
                found is GameObject && typeof(Component).IsAssignableFrom(typeof(T))
                    ? "Pass the id of a component of this object, not of the object itself."
                    : null);
        }

        public string GetId(Object target)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            if (PrefabPaths.Of(target) is { } reference)
            {
                return reference;
            }

            int raw = target.GetEntityId();
            return _label + ":" + raw.ToString(CultureInfo.InvariantCulture);
        }

        private Object ResolveId(string text, string label, string number)
        {
            if (!string.Equals(label, _label, StringComparison.OrdinalIgnoreCase))
            {
                BridgeLog.Trace($"The id '{text}' is refused: it is from editor session '{label}', this one is '{_label}'.");
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"The id '{text}' is from an earlier run of the editor. Ids are valid only until the editor is closed.",
                    "Find the object again, for example with find_game_objects or get_scene_hierarchy, and use its new id or its path.");
            }

            if (!int.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var raw))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The id '{text}' is not valid.", Formats);
            }

            EntityId entity = raw;
            var found = EditorUtility.EntityIdToObject(entity);
            if (found == null)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"The object with id '{text}' does not exist any more. It was deleted, or its scene was closed or reloaded.",
                    "Find the object again, for example with find_game_objects or get_scene_hierarchy.");
            }

            return found;
        }

        private static Object ResolveGlobalId(string text)
        {
            if (!GlobalObjectId.TryParse(text, out var id))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{text}' is not a valid GlobalObjectId.", Formats);
            }

            var found = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            if (found == null)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"Nothing is found for '{text}'.",
                    "The scene of the object may be closed, or the object deleted.");
            }

            return found;
        }

        private static bool IsAssetPath(string text)
        {
            return text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                   || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                   || text.Equals("Assets", StringComparison.OrdinalIgnoreCase);
        }

        private static Object ResolveAsset(string text)
        {
            var path = text.Replace('\\', '/').TrimEnd('/');
            var asset = AssetDatabase.AssetPathToGUID(path).Length == 0 ? null : AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"There is no asset at '{path}'.",
                    "Asset paths start with Assets/ or Packages/ and include the file extension.");
            }

            return asset;
        }

        private Object ResolveInPrefab(string file, string path, string? component)
        {
            var asset = ResolveAsset(file);
            if (!(asset is GameObject root))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{file}' is a {asset.GetType().Name}, not a prefab, so nothing after '#' can be found in it.");
            }

            var go = ResolvePath(path, file + "#", new[] { root.transform }).gameObject;
            return component == null ? go : ComponentOf(go, component);
        }

        private Object ComponentOf(GameObject go, string component)
        {
            var match = SegmentPattern.Match(component);
            var name = match.Groups["name"].Value;
            var all = go.GetComponents<Component>().Where(c => c != null).ToList();
            var found = all.Where(c => c.GetType().FullName == name).ToList();
            if (found.Count == 0)
            {
                found = all.Where(c => c.GetType().Name == name).ToList();
            }

            if (match.Groups["index"].Success)
            {
                found = int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? found.Skip(n).Take(1).ToList()
                    : new List<Component>();
            }

            return found.Count == 1 ? found[0] : throw new ToolException(
                found.Count == 0 ? ToolErrorCodes.ObjectNotFound : ToolErrorCodes.AmbiguousObject,
                found.Count == 0 ? $"'{GetId(go)}' has no component '{component}'." : $"'{GetId(go)}' has {found.Count} components '{component}'.",
                (found.Count == 0 ? "Components: " : "Use one of these: ") + string.Join(", ", (found.Count == 0 ? all : found).Select(GetId))
                + ". A '#' in the name of an object is written as %23.");
        }

        /// <param name="text">The path, which starts with '/'.</param>
        /// <param name="file">What goes before the path: the prefab file with '#', or nothing for the open scenes.</param>
        /// <param name="roots">For the open scenes the roots of all of them, as one list: a path does not name a scene.</param>
        private Transform ResolvePath(string text, string file, IReadOnlyList<Transform> roots)
        {
            var parts = text.Substring(1).Split('/');
            if (file.Length > 0)
            {
                parts = parts.Select(PrefabPaths.Decode).ToArray();
                text = file + text;
            }

            var level = roots;
            Transform? found = null;
            var walked = "";
            var unreachable = new List<Transform>();
            for (var i = 0; i < parts.Length; i++)
            {
                var rest = string.Join("/", parts.Skip(i));
                unreachable.AddRange(level.Where(t => t.name.IndexOf('/') >= 0 && BeginsWithName(rest, t.name)));
                if (parts[i].Length == 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The path '{text}' has an empty part.",
                        unreachable.Count > 0 ? AdviseId(unreachable) : "A path looks like /Root/Child or /Root/Child[1].");
                }

                found = Pick(text, file, walked, parts[i], level, unreachable);
                walked += "/" + parts[i];
                level = i + 1 < parts.Length ? Children(found) : Array.Empty<Transform>();
            }

            return found!;
        }

        private Transform Pick(
            string text, string file, string walked, string part, IReadOnlyList<Transform> level, IReadOnlyList<Transform> unreachable)
        {
            var parent = file + (walked.Length == 0 ? "/" : walked);
            var matches = level.Where(t => t.name == part).ToList();
            var segment = SegmentPattern.Match(part);
            var index = segment.Groups["index"];
            if (!index.Success)
            {
                if (matches.Count == 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.ObjectNotFound, $"There is no object '{part}' at '{parent}' (path '{text}').", Suggest(part, level, unreachable));
                }

                return matches.Count == 1
                    ? matches[0]
                    : throw new ToolException(
                        ToolErrorCodes.AmbiguousObject,
                        $"{matches.Count} objects are named '{part}' at '{parent}'.",
                        $"Add an index, for example {List(file, walked, matches, level)}, or use an id.");
            }

            var name = segment.Groups["name"].Value;
            var numbered = level.Where(t => t.name == name).ToList();
            var isNumbered = int.TryParse(index.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < numbered.Count;
            if (isNumbered && file.Length > 0)
            {
                // The ids are made so: a name that looks like it has an index gets one more. There is no other way to such an object.
                return numbered[n];
            }

            if (isNumbered)
            {
                matches.Insert(0, numbered[n]);
            }

            if (matches.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"There is no [{index.Value}] of '{name}' at '{file}{walked}/': {numbered.Count} objects have this name.",
                    numbered.Count > 0 ? "Indexes start at 0." : Suggest(name, level, unreachable));
            }

            return matches.Count == 1
                ? matches[0]
                : throw new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    isNumbered
                        ? $"'{part}' at '{parent}' can be meant in two ways: as number {n} of the objects named '{name}' and as the name '{part}' itself."
                        : $"{matches.Count} objects are named '{part}' at '{parent}'.",
                    $"Use one of these: {List(file, walked, matches, level)}, or another id.");
        }

        // What leads to each of the objects and to nothing else.
        private string List(string file, string walked, List<Transform> objects, IReadOnlyList<Transform> level)
        {
            return string.Join(", ", objects.Take(MaxCandidates).Select(t =>
            {
                var segment = $"{t.name}[{level.Where(o => o.name == t.name).ToList().IndexOf(t)}]";
                var reference = file.Length > 0 || level.Any(o => o.name == segment) ? GetId(t.gameObject) : $"{walked}/{segment}";
                return $"{reference} (named '{t.name}'" + (walked.Length == 0 ? SceneOf(t) : "") + ")";
            })) + (objects.Count > MaxCandidates ? ", ..." : "");
        }

        private string Suggest(string name, IEnumerable<Transform> level, IReadOnlyList<Transform> unreachable)
        {
            if (unreachable.Count > 0)
            {
                return AdviseId(unreachable);
            }

            var names = level.Select(t => t.name).Distinct().ToList();
            var closest = NameSuggester.Closest(name, names.Where(n => n.IndexOf('/') < 0).ToList());
            return closest != null ? $"Did you mean '{closest}'?"
                : names.Count == 0 ? "This object has no children."
                : "Names here: " + string.Join(", ", names.Take(10)) + (names.Count > 10 ? ", ..." : "") + ".";
        }

        private string AdviseId(IReadOnlyList<Transform> unreachable)
        {
            var ids = unreachable.Take(MaxCandidates).Select(t => $"{GetId(t.gameObject)} ('{t.name}'{SceneOf(t)})");
            return "No path leads to an object with '/' in its name or to what is below it. Use the id: "
                   + string.Join(", ", ids) + (unreachable.Count > MaxCandidates ? ", ..." : "") + ".";
        }

        private static bool BeginsWithName(string path, string name)
        {
            return path.StartsWith(name, StringComparison.Ordinal)
                   && (path.Length == name.Length || path[name.Length] == '/' || path[name.Length] == '[');
        }

        // Nothing for an object of a prefab.
        private static string SceneOf(Transform transform)
        {
            var scene = transform.gameObject.scene;
            return !scene.IsValid() ? "" : ", scene " + (scene.name.Length == 0 ? "Untitled" : scene.name);
        }

        private static List<Transform> Roots()
        {
            var roots = new List<Transform>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                {
                    roots.AddRange(scene.GetRootGameObjects().Select(g => g.transform));
                }
            }

            if (Application.isPlaying && PersistentScene() is var persistent && persistent.IsValid())
            {
                roots.AddRange(persistent.GetRootGameObjects().Select(g => g.transform));
            }

            return roots;
        }

        // The scene of the objects that outlive a change of scenes. Unity does not list it; only an object in it tells which it is.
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

        private static IReadOnlyList<Transform> Children(Transform parent)
        {
            var children = new List<Transform>(parent.childCount);
            for (var i = 0; i < parent.childCount; i++)
            {
                children.Add(parent.GetChild(i));
            }

            return children;
        }
    }
}
