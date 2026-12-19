#nullable enable

using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>The local transform values; rotation is in Euler angles, degrees.</summary>
    public sealed class LocalTransformInfo
    {
        public Vector3 Position { get; set; }

        public Vector3 Rotation { get; set; }

        public Vector3 Scale { get; set; }
    }

    /// <summary>The transform in both spaces.</summary>
    public sealed class TransformInfo
    {
        public Vector3 LocalPosition { get; set; }

        public Vector3 LocalRotation { get; set; }

        public Vector3 LocalScale { get; set; }

        public Vector3 WorldPosition { get; set; }

        public Vector3 WorldRotation { get; set; }

        public Vector3 LossyScale { get; set; }
    }

    public sealed class ComponentRef
    {
        public string Id { get; set; } = "";

        public string Type { get; set; } = "";
    }

    public sealed class ObjectRef
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";
    }

    /// <summary>One game object with what an agent needs to know before it changes it.</summary>
    public sealed class GameObjectInfo
    {
        private const int MaxChildren = 50;

        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>Where the object is in the scene; null inside of a prefab, where the id tells it, and for an object that only its id leads to.</summary>
        public string? Path { get; set; }

        public string? AssetPath { get; set; }

        public string? Scene { get; set; }

        public string? ParentId { get; set; }

        public bool Active { get; set; }

        public bool ActiveInHierarchy { get; set; }

        public string Tag { get; set; } = "";

        public string Layer { get; set; } = "";

        public bool IsStatic { get; set; }

        /// <summary>The prefab asset of which the object is an instance.</summary>
        public string? Prefab { get; set; }

        public TransformInfo? Transform { get; set; }

        public List<ComponentRef> Components { get; set; } = new List<ComponentRef>();

        public int ChildCount { get; set; }

        public List<ObjectRef> Children { get; set; } = new List<ObjectRef>();

        public static GameObjectInfo Of(IObjectResolver objects, GameObject go)
        {
            var transform = go.transform;
            var persistent = EditorUtility.IsPersistent(go);
            var inPrefab = !persistent && SceneAccess.IsInPrefab(go);
            return new GameObjectInfo
            {
                Id = objects.GetId(go),
                Name = go.name,
                Path = persistent ? null : ScenePaths.Of(transform),
                AssetPath = persistent ? AssetDatabase.GetAssetPath(go) : inPrefab ? go.scene.path : null,
                Scene = go.scene.IsValid() && !inPrefab ? SceneAccess.NameOf(go.scene) : null,
                ParentId = transform.parent != null ? objects.GetId(transform.parent.gameObject) : null,
                Active = go.activeSelf,
                ActiveInHierarchy = SceneAccess.IsActive(go),
                Tag = go.tag,
                Layer = NamedValues.LayerName(go.layer),
                IsStatic = go.isStatic,
                Prefab = PrefabUtility.IsPartOfPrefabInstance(go)
                    ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go)
                    : null,
                Transform = TransformOf(transform),
                Components = go.GetComponents<Component>()
                    .Where(c => !(c is UnityEngine.Transform))
                    .Select(c => new ComponentRef { Id = c == null ? "" : objects.GetId(c), Type = NamedValues.TypeLabel(c) })
                    .ToList(),
                ChildCount = transform.childCount,
                Children = SceneAccess.ChildrenOf(transform).Take(MaxChildren)
                    .Select(c => new ObjectRef { Id = objects.GetId(c.gameObject), Name = c.name }).ToList()
            };
        }

        public static TransformInfo TransformOf(Transform transform)
        {
            return new TransformInfo
            {
                LocalPosition = transform.localPosition,
                LocalRotation = transform.localEulerAngles,
                LocalScale = transform.localScale,
                WorldPosition = transform.position,
                WorldRotation = transform.eulerAngles,
                LossyScale = transform.lossyScale
            };
        }
    }
}
