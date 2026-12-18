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

    /// <summary>Reading, creating, changing and deleting objects of the open scenes.</summary>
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
            [ToolParam("Id, scene path (/Root/Child[1]), asset path of a prefab, or GlobalObjectId.")] string target)
        {
            return GameObjectInfo.Of(context.Objects, context.Objects.Resolve<GameObject>(target));
        }

        [BridgeTool(
            "create_game_object",
            "Creates an empty object, or a primitive such as a cube, with an optional parent, transform and components. "
            + "Gives the new object's description with its id.",
            Category = Category)]
        public static GameObjectInfo CreateGameObject(
            ToolContext context,
            [ToolParam("Name of the object. Default: the name of the primitive, or GameObject.")] string? name = null,
            [ToolParam("Makes a primitive: Cube, Sphere, Capsule, Cylinder, Plane or Quad. Default: an empty object.")] PrimitiveType? primitive = null,
            [ToolParam("Id or path of the parent. Default: the object is a root.")] string? parent = null,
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
                SceneAccess.RequireSceneObject(parentObject, parent!);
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
            Category = Category, Destructive = true)]
        public static DeleteResult DeleteGameObject(
            ToolContext context,
            [ToolParam("Id or scene path of the object.")] string target)
        {
            var go = context.Objects.Resolve<GameObject>(target);
            SceneAccess.RequireSceneObject(go, target);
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
            Category = Category)]
        public static GameObjectInfo SetTransform(
            ToolContext context,
            [ToolParam("Id or scene path of the object.")] string target,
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
            var go = context.Objects.Resolve<GameObject>(target);
            SceneAccess.RequireSceneObject(go, target);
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
                SceneAccess.RequireSceneObject(newParent, parent!);
                if (newParent.transform.IsChildOf(go.transform))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{parent}' is the object itself or lies below it, so it cannot be the parent.");
                }
            }

            if ((newParent != null || unparent) && SceneAccess.IsFixedPrefabPart(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is a part of a prefab instance and cannot get a new parent.",
                    "Move the whole prefab instance, or unpack the prefab first.");
            }

            var tagName = tag != null ? NamedValues.Tag(tag) : null;
            var layerIndex = layer != null ? NamedValues.Layer(layer) : (int?)null;

            if (name != null || tagName != null || layerIndex != null || active != null)
            {
                Undo.RecordObject(go, "Change " + go.name);
            }

            if (name != null)
            {
                go.name = name;
            }

            if (tagName != null)
            {
                go.tag = tagName;
            }

            if (layerIndex != null)
            {
                go.layer = layerIndex.Value;
            }

            if (active != null)
            {
                go.SetActive(active.Value);
            }

            if (newParent != null || unparent)
            {
                var wanted = newParent != null ? newParent.transform : null;
                Undo.SetTransformParent(go.transform, wanted, true, "Move " + go.name);
                if (go.transform.parent != wanted)
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"Unity did not move '{target}' to its new parent.",
                        "The reason is in the Unity console.");
                }
            }

            if (position != null || rotation != null || scale != null)
            {
                Undo.RecordObject(go.transform, "Move " + go.name);
                ApplyTransform(go.transform, position, rotation, scale, space);
            }

            SceneAccess.MarkDirty(go);
            return GameObjectInfo.Of(context.Objects, go);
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
