#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Tools
{
    public enum NameMatch
    {
        Contains,
        Exact,
        Regex
    }

    /// <summary>One object of the hierarchy. Which optional members are filled depends on the requested fields.</summary>
    public sealed class HierarchyNode
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>Null when no path leads to the object, because it or a parent has '/' in the name.</summary>
        public string? Path { get; set; }

        /// <summary>0 for the first level that is shown.</summary>
        public int Depth { get; set; }

        /// <summary>Set on the roots of a scene, when the hierarchy of all open scenes is shown.</summary>
        public string? Scene { get; set; }

        /// <summary>The object's own switch.</summary>
        public bool Active { get; set; }

        /// <summary>Set only when the object is switched on but a parent is off.</summary>
        public bool? ActiveInHierarchy { get; set; }

        public int ChildCount { get; set; }

        /// <summary>Set where the depth limit cuts the tree: the number of objects below that are not shown.</summary>
        public int? HiddenDescendants { get; set; }

        public string? Tag { get; set; }

        public string? Layer { get; set; }

        public List<string>? Components { get; set; }

        public LocalTransformInfo? Transform { get; set; }

        public string? Prefab { get; set; }
    }

    public sealed class HierarchyResult
    {
        /// <summary>The open scenes; given when the whole hierarchy is asked for.</summary>
        public List<SceneSummary>? Scenes { get; set; }

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        /// <summary>Parents before their children.</summary>
        public List<HierarchyNode> Nodes { get; set; } = new List<HierarchyNode>();
    }

    public sealed class FoundObject
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>Null when no path leads to the object, because it or a parent has '/' in the name.</summary>
        public string? Path { get; set; }

        /// <summary>Empty for an object inside of a prefab file.</summary>
        public string Scene { get; set; } = "";

        public bool Active { get; set; }

        public bool ActiveInHierarchy { get; set; }

        public string Tag { get; set; } = "";

        public string Layer { get; set; } = "";

        public List<string> Components { get; set; } = new List<string>();
    }

    public sealed class FindResult
    {
        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<FoundObject> Objects { get; set; } = new List<FoundObject>();
    }

    public sealed class SaveSceneResult
    {
        public string Scene { get; set; } = "";

        public string Path { get; set; } = "";

        /// <summary>The scene had unsaved changes before.</summary>
        public bool WasDirty { get; set; }

        /// <summary>The file did not exist before.</summary>
        public bool Created { get; set; }
    }

    /// <summary>Looking at the scenes and saving them.</summary>
    public static class SceneTools
    {
        private const string Category = "Scene";
        private const int MaxDepth = 32;
        private static readonly string[] HierarchyFieldNames = { "tag", "layer", "components", "transform", "prefab" };

        private struct Entry
        {
            public Transform Transform;
            public string? Path;
            public int Depth;
            public string? Scene;
            public int Hidden;
        }

        [BridgeTool(
            "get_scene_hierarchy",
            "Lists the objects of the open scenes, or of one object, as a flat list in the order of the hierarchy (parents before children). "
            + "Each object has an id and a path (an object without 'path' can be referred to only by its id); 'depth' tells its level. Objects below the depth limit are not listed: "
            + "'hiddenDescendants' tells how many there are. Use it first to learn what the scene contains.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static HierarchyResult GetSceneHierarchy(
            ToolContext context,
            [ToolParam("Name, path or #index of an open scene. Default: all open scenes.")] string? scene = null,
            [ToolParam("Id or path of the object to start from. Default: the roots of the scenes.")] string? root = null,
            [ToolParam("How many levels below the first level to list, from 0 to 32.")] int depth = 2,
            [ToolParam("What else to give for each object: tag, layer, components, transform, prefab.")] string[]? fields = null,
            [ToolParam("The most objects to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            if (depth < 0 || depth > MaxDepth)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'depth' must be from 0 to {MaxDepth}, got {depth}.");
            }

            var wanted = ParseFields(fields);
            var entries = new List<Entry>();
            List<SceneSummary>? scenes = null;
            if (root != null)
            {
                var start = context.Objects.Resolve<GameObject>(root).transform;
                if (scene != null && SceneAccess.Find(scene) != start.gameObject.scene)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{root}' is not in the scene '{scene}'.", "Leave out 'scene' when 'root' is given.");
                }

                Walk(start, ScenePaths.Of(start), 0, depth, null, entries);
            }
            else
            {
                scenes = SceneAccess.Describe();
                var only = scene != null ? SceneAccess.Find(scene) : (Scene?)null;
                var roots = SceneAccess.AllRoots();
                var segments = ScenePaths.Segments(roots);
                for (var i = 0; i < roots.Count; i++)
                {
                    if (only == null || roots[i].gameObject.scene == only.Value)
                    {
                        Walk(roots[i], ScenePaths.Join("", segments[i]), 0, depth, SceneAccess.NameOf(roots[i].gameObject.scene), entries);
                    }
                }
            }

            var part = Paging.Slice(entries, page, out var next);
            return new HierarchyResult
            {
                Scenes = scenes,
                Total = entries.Count,
                NextCursor = next,
                Nodes = part.Select(e => Describe(context, e, wanted)).ToList()
            };
        }

        [BridgeTool(
            "find_game_objects",
            "Finds objects in the open scenes by name, tag, layer, component or activity; inactive objects are searched too. "
            + "All given conditions must hold. Gives ids, paths and short descriptions; "
            + "an object without 'path' can be referred to only by its id.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static FindResult FindGameObjects(
            ToolContext context,
            [ToolParam("Part of the name, or the whole name or a regular expression, see nameMatch. Case is ignored except for Exact.")]
            string? name = null,
            [ToolParam("How 'name' is compared.")] NameMatch nameMatch = NameMatch.Contains,
            [ToolParam("Tag of the object.")] string? tag = null,
            [ToolParam("Layer of the object: its name or its number.")] string? layer = null,
            [ToolParam("Class name of a component that the object has, such as Rigidbody; base classes count.")] string? component = null,
            [ToolParam("True: only objects that are active in the hierarchy. False: only inactive ones.")] bool? active = null,
            [ToolParam("Name, path or #index of the scene to search. Default: all open scenes.")] string? scene = null,
            [ToolParam("Id or path of an object: only it and what is below it is searched.")] string? root = null,
            [ToolParam("The most objects to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var test = BuildFilter(context, name, nameMatch, tag, layer, component, active);

            IEnumerable<Transform> candidates;
            if (root != null)
            {
                candidates = context.Objects.Resolve<GameObject>(root).GetComponentsInChildren<Transform>(true);
            }
            else
            {
                var scenes = scene != null ? new List<Scene> { SceneAccess.Find(scene) } : SceneAccess.Loaded();
                candidates = scenes.SelectMany(s => s.GetRootGameObjects()).SelectMany(g => g.GetComponentsInChildren<Transform>(true));
            }

            var found = candidates.Select(t => t.gameObject).Where(test).ToList();
            var part = Paging.Slice(found, page, out var next);
            return new FindResult
            {
                Total = found.Count,
                NextCursor = next,
                Objects = part.Select(go => new FoundObject
                {
                    Id = context.Objects.GetId(go),
                    Name = go.name,
                    Path = ScenePaths.Of(go.transform),
                    Scene = go.scene.IsValid() ? SceneAccess.NameOf(go.scene) : "",
                    Active = go.activeSelf,
                    ActiveInHierarchy = SceneAccess.IsActive(go),
                    Tag = go.tag,
                    Layer = NamedValues.LayerName(go.layer),
                    Components = go.GetComponents<Component>()
                        .Where(c => !(c is UnityEngine.Transform)).Select(NamedValues.TypeLabel).ToList()
                }).ToList()
            };
        }

        [BridgeTool(
            "save_scene",
            "Saves an open scene to its file, with everything that is unsaved in it, also the work of the user. A scene that has never been saved needs 'path'. "
            + "undo_operation brings the old file back and keeps a copy of the replaced one. Not available in Play Mode.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static SaveSceneResult SaveScene(
            ToolContext context,
            [ToolParam("Name, path or #index of the open scene. Default: the active scene.")] string? scene = null,
            [ToolParam("Where to save, such as Assets/Scenes/Forest.unity. Required for a new scene. For a saved one it works as Save As: a file that is there is replaced, the old file of the scene stays, and the open scene belongs to the new one.")]
            string? path = null)
        {
            var target = scene != null ? SceneAccess.Find(scene) : SceneManager.GetActiveScene();
            var destination = path ?? target.path;
            if (destination.Length == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The scene '{SceneAccess.NameOf(target)}' has never been saved, so 'path' is required.",
                    "Give a path inside Assets, such as Assets/Scenes/Forest.unity.");
            }

            destination = destination.Replace('\\', '/');
            if (!destination.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{destination}' is not a scene file.", "A scene path ends with .unity.");
            }

            AssetPaths.RequireInProject(destination, destination);
            AssetPaths.RequireWritable(destination);
            var full = AssetPaths.FullPath(destination);
            var existed = File.Exists(full);
            // These also refuse a path outside of Assets, Packages and ProjectSettings, before anything is saved.
            if (existed)
            {
                context.Files.Backup(destination);
            }
            else
            {
                context.Files.RegisterCreated(destination);
            }

            if (!Directory.Exists(Path.GetDirectoryName(full)!))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The folder of '{destination}' does not exist.",
                    "Create the folder first, or choose an existing one.");
            }

            var wasDirty = target.isDirty;
            if (wasDirty || target.path.Length == 0)
            {
                // Nobody can tell which of the unsaved changes are the user's. When the scene is closed, they are only in this file.
                context.Files.KeepOnUndo(destination);
            }

            if (!EditorSceneManager.SaveScene(target, destination, false))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity could not save the scene '{SceneAccess.NameOf(target)}' to '{destination}'.",
                    "The reason is in the Unity console.");
            }

            return new SaveSceneResult
            {
                Scene = SceneAccess.NameOf(target),
                Path = destination,
                WasDirty = wasDirty,
                Created = !existed
            };
        }

        private static HashSet<string> ParseFields(string[]? fields)
        {
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields ?? Array.Empty<string>())
            {
                if (!HierarchyFieldNames.Contains(field, StringComparer.OrdinalIgnoreCase))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"Unknown field '{field}'.",
                        $"Fields: {string.Join(", ", HierarchyFieldNames)}.");
                }

                wanted.Add(field);
            }

            return wanted;
        }

        private static void Walk(Transform node, string? path, int level, int maxDepth, string? scene, List<Entry> entries)
        {
            entries.Add(new Entry
            {
                Transform = node,
                Path = path,
                Depth = level,
                Scene = scene,
                Hidden = level == maxDepth && node.childCount > 0 ? node.GetComponentsInChildren<Transform>(true).Length - 1 : 0
            });
            if (level >= maxDepth)
            {
                return;
            }

            var children = SceneAccess.ChildrenOf(node);
            var segments = ScenePaths.Segments(children);
            for (var i = 0; i < children.Count; i++)
            {
                Walk(children[i], ScenePaths.Join(path, segments[i]), level + 1, maxDepth, null, entries);
            }
        }

        private static HierarchyNode Describe(ToolContext context, Entry entry, HashSet<string> fields)
        {
            var go = entry.Transform.gameObject;
            return new HierarchyNode
            {
                Id = context.Objects.GetId(go),
                Name = go.name,
                Path = entry.Path,
                Depth = entry.Depth,
                Scene = entry.Scene,
                Active = go.activeSelf,
                ActiveInHierarchy = go.activeSelf && !SceneAccess.IsActive(go) ? false : (bool?)null,
                ChildCount = entry.Transform.childCount,
                HiddenDescendants = entry.Hidden > 0 ? entry.Hidden : (int?)null,
                Tag = fields.Contains("tag") ? go.tag : null,
                Layer = fields.Contains("layer") ? NamedValues.LayerName(go.layer) : null,
                Components = fields.Contains("components")
                    ? go.GetComponents<Component>().Where(c => !(c is UnityEngine.Transform)).Select(NamedValues.TypeLabel).ToList()
                    : null,
                Transform = fields.Contains("transform")
                    ? new LocalTransformInfo
                    {
                        Position = entry.Transform.localPosition,
                        Rotation = entry.Transform.localEulerAngles,
                        Scale = entry.Transform.localScale
                    }
                    : null,
                Prefab = fields.Contains("prefab") && PrefabUtility.IsPartOfPrefabInstance(go)
                    ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go)
                    : null
            };
        }

        private static Func<GameObject, bool> BuildFilter(
            ToolContext context, string? name, NameMatch nameMatch, string? tag, string? layer, string? component, bool? active)
        {
            var tagName = tag != null ? NamedValues.Tag(tag) : null;
            var layerIndex = layer != null ? NamedValues.Layer(layer) : (int?)null;
            var componentType = component != null ? context.Types.Resolve(component, typeof(Component)) : null;
            Regex? pattern = null;
            if (name != null && nameMatch == NameMatch.Regex)
            {
                try
                {
                    pattern = new Regex(name, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                }
                catch (ArgumentException e)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"'name' is not a valid regular expression: {e.Message}");
                }
            }

            return go =>
            {
                if (name != null)
                {
                    var matches = nameMatch == NameMatch.Exact ? go.name == name
                        : nameMatch == NameMatch.Contains ? go.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                        : pattern!.IsMatch(go.name);
                    if (!matches)
                    {
                        return false;
                    }
                }

                return (tagName == null || go.tag == tagName)
                       && (layerIndex == null || go.layer == layerIndex)
                       && (active == null || SceneAccess.IsActive(go) == active)
                       && (componentType == null || go.GetComponent(componentType) != null);
            };
        }
    }
}
