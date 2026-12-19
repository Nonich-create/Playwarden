#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Tools
{
    /// <summary>The space in which a position, rotation or scale is given.</summary>
    public enum CoordinateSpace
    {
        /// <summary>Relative to the parent.</summary>
        Local,

        /// <summary>In the scene.</summary>
        World
    }

    public sealed class DeleteResult
    {
        public ObjectRef Deleted { get; set; } = new ObjectRef();

        /// <summary>Null when no path led to the object, because it or a parent has '/' in the name.</summary>
        public string? Path { get; set; }

        /// <summary>How many objects were below it; they are deleted with it.</summary>
        public int DescendantCount { get; set; }
    }

    public sealed class DuplicatedObject
    {
        public ObjectRef Source { get; set; } = new ObjectRef();

        public GameObjectInfo Copy { get; set; } = new GameObjectInfo();
    }

    public sealed class DuplicateResult
    {
        public List<DuplicatedObject> Copies { get; set; } = new List<DuplicatedObject>();
    }

    public sealed class UpdateResult
    {
        public List<GameObjectInfo> Objects { get; set; } = new List<GameObjectInfo>();
    }

    public sealed class SelectionResult
    {
        public List<ObjectRef> Selected { get; set; } = new List<ObjectRef>();
    }

    /// <summary>The values that update_game_objects gives to each object; those that are left out do not change.</summary>
    public sealed class ObjectChanges
    {
        [ToolParam("New name.")]
        public string? Name { get; set; }

        [ToolParam("Id or path of the new parent. The objects keep their place in the scene.")]
        public string? Parent { get; set; }

        [ToolParam("True: makes the objects roots of their scenes.")]
        public bool? Unparent { get; set; }

        [ToolParam("Switches the objects on or off.")]
        public bool? Active { get; set; }

        [ToolParam("New tag, which must exist in the project.")]
        public string? Tag { get; set; }

        [ToolParam("New layer: its name, or its number as text.")]
        public string? Layer { get; set; }

        [ToolParam("New position.")]
        public Vector3? Position { get; set; }

        [ToolParam("New rotation in Euler angles, degrees.")]
        public Vector3? Rotation { get; set; }

        [ToolParam("New scale.")]
        public Vector3? Scale { get; set; }
    }

    /// <summary>Reading, creating, changing and deleting objects of the open scenes and inside of prefab files.</summary>
    public static class GameObjectTools
    {
        private const string Category = "Scene";

        [BridgeTool(
            "get_game_object",
            "Describes one object: its path, scene, tag, layer, activity, transform in local and world space, its components with their ids, "
            + "and its first children.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static GameObjectInfo GetGameObject(
            ToolContext context,
            [ToolParam("Id, scene path (/Root/Child[1]), asset path of a prefab, a place inside of it (Assets/Enemy.prefab#/Enemy/Weapon), or GlobalObjectId.")] string target)
        {
            return GameObjectInfo.Of(context.Objects, context.Objects.Resolve<GameObject>(target));
        }

        [BridgeTool(
            "create_game_object",
            "Creates an empty object, or a primitive such as a cube, with an optional parent, transform and components. "
            + "Gives the new object's description with its id.",
            Category = Category, SupportsDryRun = true)]
        public static GameObjectInfo CreateGameObject(
            ToolContext context,
            [ToolParam("Name of the object. Default: the name of the primitive, or GameObject.")] string? name = null,
            [ToolParam("Makes a primitive: Cube, Sphere, Capsule, Cylinder, Plane or Quad. Default: an empty object.")] PrimitiveType? primitive = null,
            [ToolParam("Id or path of the parent; inside of a prefab file: Assets/Enemy.prefab#/Enemy. Default: the object is a root.")] string? parent = null,
            [ToolParam("Name, path or #index of the scene for a root object. Default: the active scene.")] string? scene = null,
            [ToolParam("Position, in the space given by 'space'. Default: 0, 0, 0.")] Vector3? position = null,
            [ToolParam("Rotation in Euler angles, degrees. Default: none.")] Vector3? rotation = null,
            [ToolParam("Scale. Default: 1, 1, 1.")] Vector3? scale = null,
            [ToolParam("Space of position, rotation and scale. Local is relative to the parent.")] CoordinateSpace space = CoordinateSpace.Local,
            [ToolParam("Class names of components to add, such as Rigidbody.")] string[]? components = null,
            [ToolParam("Tag, which must exist in the project.")] string? tag = null,
            [ToolParam("Layer: its name, or its number as text.")] string? layer = null,
            [ToolParam("False: the object is created switched off.")] bool active = true)
        {
            // Everything that can be wrong is found before anything is created.
            var parentObject = parent != null ? context.Objects.Resolve<GameObject>(parent) : null;
            if (parentObject != null)
            {
                parentObject = SceneAccess.Editable(context, parentObject, parent!);
            }

            var sceneTarget = scene != null ? SceneAccess.Find(scene) : (Scene?)null;
            if (parentObject != null && sceneTarget != null && sceneTarget.Value != parentObject.scene)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The parent '{parent}' is not in the scene '{scene}'.",
                    "Leave out 'scene' when 'parent' is given.");
            }

            var types = (components ?? Array.Empty<string>()).Select(c => ComponentAccess.TypeToAdd(context, c)).ToList();
            var tagName = tag != null ? NamedValues.Tag(tag) : null;
            var layerIndex = layer != null ? NamedValues.Layer(layer) : (int?)null;

            var go = primitive != null ? GameObject.CreatePrimitive(primitive.Value) : new GameObject();
            go.name = name ?? (primitive != null ? primitive.Value.ToString() : "GameObject");
            if (parentObject == null && sceneTarget != null && sceneTarget.Value != go.scene)
            {
                SceneManager.MoveGameObjectToScene(go, sceneTarget.Value);
            }
            else if (parentObject != null && SceneAccess.IsInPrefab(parentObject))
            {
                // Before Undo learns of it: the open scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, parentObject.scene);
            }

            Undo.RegisterCreatedObjectUndo(go, "Create " + go.name);
            if (parentObject != null)
            {
                go.transform.SetParent(parentObject.transform, false);
            }

            ApplyTransform(go.transform, position, rotation, scale, space);
            foreach (var type in types)
            {
                ComponentAccess.Add(context, go, type);
            }

            if (tagName != null)
            {
                go.tag = tagName;
            }

            if (layerIndex != null)
            {
                go.layer = layerIndex.Value;
            }

            if (!active)
            {
                go.SetActive(false);
            }

            SceneAccess.MarkDirty(go);
            return GameObjectInfo.Of(context.Objects, go);
        }

        [BridgeTool(
            "delete_game_object",
            "Deletes an object with everything below it. It can be undone with undo_operation.",
            Category = Category, Destructive = true, SupportsDryRun = true)]
        public static DeleteResult DeleteGameObject(
            ToolContext context,
            [ToolParam("Id or scene path of the object, or its place inside of a prefab file: Assets/Enemy.prefab#/Enemy/Weapon.")] string target)
        {
            var go = SceneAccess.Editable(context, context.Objects.Resolve<GameObject>(target), target);
            if (SceneAccess.IsPrefabRoot(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{target}' is the root of the prefab and cannot be deleted.", "To delete the whole prefab file use delete_assets.");
            }

            if (SceneAccess.IsFixedPrefabPart(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is a part of the prefab instance '{PrefabUtility.GetOutermostPrefabInstanceRoot(go).name}' and cannot be deleted on its own.",
                    "Delete the whole prefab instance, switch this object off, or unpack the prefab first.");
            }

            var result = new DeleteResult
            {
                Deleted = new ObjectRef { Id = context.Objects.GetId(go), Name = go.name },
                Path = ScenePaths.Of(go.transform),
                DescendantCount = go.GetComponentsInChildren<Transform>(true).Length - 1
            };
            var scene = go.scene;
            // Unity tells the history only the id of a deleted object, not its name.
            context.ReportChange(result.Path ?? target, "exists", null);
            Undo.DestroyObjectImmediate(go);
            if (!EditorApplication.isPlaying)
            {
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(scene);
            }

            return result;
        }

        [BridgeTool(
            "set_transform",
            "Changes the position, rotation or scale of an object, in local or world space, and its parent, name, tag, layer or activity. "
            + "Only the given values change. Gives the object's description after the change.",
            Category = Category, SupportsDryRun = true)]
        public static GameObjectInfo SetTransform(
            ToolContext context,
            [ToolParam("Id or scene path of the object, or its place inside of a prefab file: Assets/Enemy.prefab#/Enemy/Weapon.")] string target,
            [ToolParam("New position, in the space given by 'space'.")] Vector3? position = null,
            [ToolParam("New rotation in Euler angles, degrees.")] Vector3? rotation = null,
            [ToolParam("New scale. In world space it is reached through the local scale and is exact only below parents without rotation.")]
            Vector3? scale = null,
            [ToolParam("Space of position, rotation and scale.")] CoordinateSpace space = CoordinateSpace.Local,
            [ToolParam("Id or path of the new parent. The object keeps its place in the scene, unless a position is given too.")] string? parent = null,
            [ToolParam("True: makes the object a root of its scene.")] bool unparent = false,
            [ToolParam("New name.")] string? name = null,
            [ToolParam("New tag, which must exist in the project.")] string? tag = null,
            [ToolParam("New layer: its name, or its number as text.")] string? layer = null,
            [ToolParam("Switches the object on or off.")] bool? active = null)
        {
            var change = Prepare(context, target, position, rotation, scale, space, parent, unparent, name, tag, layer, active);
            Apply(change);
            return GameObjectInfo.Of(context.Objects, change.Go);
        }

        [BridgeTool(
            "duplicate_game_objects",
            "Duplicates objects with everything below them, as the Duplicate command of the editor does: each copy is next to its original, "
            + "has a unique name, and stays an instance of its prefab with the same overrides. The whole call is one undo step. "
            + "A target that is missing or that lies below another target stops the call before anything is copied.",
            Category = Category, SupportsDryRun = true)]
        public static DuplicateResult DuplicateGameObjects(
            ToolContext context,
            [ToolParam("Ids or scene paths of the objects to duplicate.")] string[] targets)
        {
            var objects = ResolveAll(context, targets, true);
            RequireScenesOrPrefabs(objects);
            for (var i = 0; i < objects.Count; i++)
            {
                if (SceneAccess.IsPrefabRoot(objects[i]))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{targets[i]}' is the root of the prefab, and a prefab has only one.", "To copy the whole prefab file use copy_asset.");
                }

                if (objects.Any(other => other != objects[i] && objects[i].transform.IsChildOf(other.transform)))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{targets[i]}' lies below another target, so its copy would be made twice.",
                        "Give only the topmost objects.");
                }

                if (SceneAccess.IsFixedPrefabPart(objects[i]))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{targets[i]}' is a part of a prefab instance and cannot be duplicated on its own.",
                        "Duplicate the whole prefab instance, or unpack the prefab first.");
                }
            }

            var result = new DuplicateResult();
            foreach (var go in objects)
            {
                // Object.Instantiate would cut the connection to the prefab. This one also gives the name, the place and the Undo step.
                var copy = GameObjectUtility.DuplicateGameObject(go);
                if (copy == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not duplicate '{go.name}'.", "The reason is in the Unity console.");
                }

                SceneAccess.MarkDirty(copy);
                result.Copies.Add(new DuplicatedObject
                {
                    Source = new ObjectRef { Id = context.Objects.GetId(go), Name = go.name },
                    Copy = GameObjectInfo.Of(context.Objects, copy)
                });
            }

            return result;
        }

        [BridgeTool(
            "update_game_objects",
            "Gives several objects the same changes: name, parent, activity, tag, layer, position, rotation or scale. Only the given values change. "
            + "Everything is checked before the first object changes, and the whole call is one undo step.",
            Category = Category, SupportsDryRun = true)]
        public static UpdateResult UpdateGameObjects(
            ToolContext context,
            [ToolParam("Ids or scene paths of the objects.")] string[] targets,
            [ToolParam("What to change; every object gets the same values.")] ObjectChanges changes,
            [ToolParam("Space of position, rotation and scale.")] CoordinateSpace space = CoordinateSpace.Local)
        {
            if (changes == null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'changes' is missing.", "Give at least one of name, parent, unparent, active, tag, layer, position, rotation, scale.");
            }

            var objects = ResolveAll(context, targets, false);
            var prepared = new List<Change>();
            for (var i = 0; i < objects.Count; i++)
            {
                prepared.Add(Prepare(
                    context, targets[i], changes.Position, changes.Rotation, changes.Scale, space, changes.Parent, changes.Unparent ?? false,
                    changes.Name, changes.Tag, changes.Layer, changes.Active, objects[i]));
            }

            RequireScenesOrPrefabs(prepared.Select(c => c.Go));
            foreach (var change in prepared)
            {
                Apply(change);
            }

            return new UpdateResult { Objects = prepared.Select(c => GameObjectInfo.Of(context.Objects, c.Go)).ToList() };
        }

        [BridgeTool(
            "set_selection",
            "Selects objects in the editor, in place of the selection now; the first one is the active object. An empty list clears the selection. "
            + "It changes nothing in the project.",
            Category = Category, UsesUndo = false)]
        public static SelectionResult SetSelection(
            ToolContext context,
            [ToolParam("Ids or paths of objects or prefab assets. Default: none.")] string[]? targets = null)
        {
            var objects = ResolveAll(context, targets ?? Array.Empty<string>(), false);
            Selection.objects = objects.Cast<UnityEngine.Object>().ToArray();
            if (objects.Count > 0)
            {
                Selection.activeGameObject = objects[0];
            }

            return new SelectionResult { Selected = objects.Select(go => new ObjectRef { Id = context.Objects.GetId(go), Name = go.name }).ToList() };
        }

        /// <summary>Finds all objects before any is changed; the first that does not exist stops the call.</summary>
        private static List<GameObject> ResolveAll(ToolContext context, string[] targets, bool requireScene)
        {
            if (targets == null || (targets.Length == 0 && requireScene))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'targets' is empty.", "Give the ids or paths of at least one object.");
            }

            var objects = new List<GameObject>();
            foreach (var target in targets)
            {
                var go = context.Objects.Resolve<GameObject>(target);
                if (requireScene)
                {
                    go = SceneAccess.Editable(context, go, target);
                }

                if (objects.Contains(go))
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is given twice.", "Name each object once.");
                }

                objects.Add(go);
            }

            return objects;
        }

        // Unity forgets the Undo step of a command that has changed a prefab, and what it has changed in a scene would stay.
        private static void RequireScenesOrPrefabs(IEnumerable<GameObject> objects)
        {
            if (objects.Select(SceneAccess.IsInPrefab).Distinct().Count() > 1)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "Objects of a scene and objects inside of a prefab cannot be changed in one call. Nothing was changed.",
                    "Call the tool once for the scene and once for the prefab.");
            }
        }

        private sealed class Change
        {
            public GameObject Go = null!;
            public GameObject? NewParent;
            public bool Unparent;
            public string? Name;
            public string? Tag;
            public int? Layer;
            public bool? Active;
            public Vector3? Position;
            public Vector3? Rotation;
            public Vector3? Scale;
            public CoordinateSpace Space;
            public string Reference = "";
        }

        /// <summary>Checks everything about one object; nothing is changed.</summary>
        private static Change Prepare(
            ToolContext context, string target, Vector3? position, Vector3? rotation, Vector3? scale, CoordinateSpace space,
            string? parent, bool unparent, string? name, string? tag, string? layer, bool? active, GameObject? resolved = null)
        {
            var go = SceneAccess.Editable(context, resolved ?? context.Objects.Resolve<GameObject>(target), target);
            if (position == null && rotation == null && scale == null && parent == null && !unparent
                && name == null && tag == null && layer == null && active == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "Nothing to change: no value is given.",
                    "Give at least one of position, rotation, scale, parent, unparent, name, tag, layer, active.");
            }

            if (parent != null && unparent)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'parent' and 'unparent' cannot be used together.");
            }

            var newParent = parent != null ? context.Objects.Resolve<GameObject>(parent) : null;
            if (newParent != null)
            {
                newParent = SceneAccess.Editable(context, newParent, parent!);
                SceneAccess.RequireSamePlace(go, newParent, parent!);
                if (newParent.transform.IsChildOf(go.transform))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{parent}' is the object itself or lies below it, so it cannot be the parent.");
                }
            }

            if (unparent && SceneAccess.IsInPrefab(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{target}' is inside of a prefab, which has only one root.", "Give a 'parent' in the same prefab.");
            }

            if (name != null && name != go.name && SceneAccess.IsPrefabRoot(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{target}' is the root of the prefab, which always has the name of the file.", "Rename the file with move_asset.");
            }

            if ((newParent != null || unparent) && SceneAccess.IsFixedPrefabPart(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is a part of a prefab instance and cannot get a new parent.",
                    "Move the whole prefab instance, or unpack the prefab first.");
            }

            return new Change
            {
                Go = go,
                Reference = target,
                NewParent = newParent,
                Unparent = unparent,
                Name = name,
                Tag = tag != null ? NamedValues.Tag(tag) : null,
                Layer = layer != null ? NamedValues.Layer(layer) : (int?)null,
                Active = active,
                Position = position,
                Rotation = rotation,
                Scale = scale,
                Space = space
            };
        }

        private static void Apply(Change change)
        {
            var go = change.Go;
            if (change.Name != null || change.Tag != null || change.Layer != null || change.Active != null)
            {
                Undo.RecordObject(go, "Change " + go.name);
            }

            if (change.Name != null)
            {
                go.name = change.Name;
            }

            if (change.Tag != null)
            {
                go.tag = change.Tag;
            }

            if (change.Layer != null)
            {
                go.layer = change.Layer.Value;
            }

            if (change.Active != null)
            {
                go.SetActive(change.Active.Value);
            }

            if (change.NewParent != null || change.Unparent)
            {
                var wanted = change.NewParent != null ? change.NewParent.transform : null;
                Undo.SetTransformParent(go.transform, wanted, true, "Move " + go.name);
                if (go.transform.parent != wanted)
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"Unity did not move '{change.Reference}' to its new parent.",
                        "The reason is in the Unity console.");
                }
            }

            if (change.Position != null || change.Rotation != null || change.Scale != null)
            {
                Undo.RecordObject(go.transform, "Move " + go.name);
                ApplyTransform(go.transform, change.Position, change.Rotation, change.Scale, change.Space);
            }

            SceneAccess.MarkDirty(go);
        }

        private static void ApplyTransform(Transform transform, Vector3? position, Vector3? rotation, Vector3? scale, CoordinateSpace space)
        {
            if (position != null)
            {
                if (space == CoordinateSpace.World)
                {
                    transform.position = position.Value;
                }
                else
                {
                    transform.localPosition = position.Value;
                }
            }

            if (rotation != null)
            {
                if (space == CoordinateSpace.World)
                {
                    transform.rotation = Quaternion.Euler(rotation.Value);
                }
                else
                {
                    transform.localRotation = Quaternion.Euler(rotation.Value);
                }
            }

            if (scale != null)
            {
                transform.localScale = space == CoordinateSpace.World && transform.parent != null
                    ? Divide(scale.Value, transform.parent.lossyScale)
                    : scale.Value;
            }
        }

        private static Vector3 Divide(Vector3 value, Vector3 by)
        {
            return new Vector3(
                by.x != 0 ? value.x / by.x : value.x,
                by.y != 0 ? value.y / by.y : value.y,
                by.z != 0 ? value.z / by.z : value.z);
        }    }
}
