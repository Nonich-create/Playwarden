#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>The kinds of overrides, as they are written in the ids.</summary>
    internal static class OverrideKinds
    {
        public const string Property = "property";
        public const string AddedComponent = "addedComponent";
        public const string RemovedComponent = "removedComponent";
        public const string AddedObject = "addedObject";
        public const string RemovedObject = "removedObject";
    }

    /// <summary>One difference of a prefab instance from its prefab.</summary>
    internal sealed class InstanceOverride
    {
        private const string SizeSuffix = ".Array.size";

        public InstanceOverride(string kind, Object anchor, string path, GameObject owner, Object? own, PropertyModification? modification = null)
        {
            Kind = kind;
            Anchor = anchor;
            Path = path;
            Owner = owner;
            Own = own;
            Modification = modification;
            // The objects of an unsaved scene have no GlobalObjectId, those of the prefab always do.
            Id = $"{kind}:{GlobalObjectId.GetGlobalObjectIdSlow(anchor)}:{path}";
        }

        public string Id { get; }

        public string Kind { get; }

        /// <summary>
        /// The object of the nearest prefab file that the override is about: the one with the property, the one that gets
        /// the added component or object, or the removed one.
        /// </summary>
        public Object Anchor { get; }

        /// <summary>The property as Unity writes it; for what is added, its place in the object; empty for what is removed.</summary>
        public string Path { get; }

        /// <summary>The object of the instance that has the override.</summary>
        public GameObject Owner { get; }

        /// <summary>The changed or added object of the instance; null for a removed one.</summary>
        public Object? Own { get; }

        public PropertyModification? Modification { get; }

        public bool IsArraySize => Path.EndsWith(SizeSuffix, StringComparison.Ordinal);

        /// <summary>The prefab files with this object, from the nearest one to the innermost one or the base of all variants.</summary>
        public List<string> Files()
        {
            return Sources().Select(AssetDatabase.GetAssetPath).Distinct().ToList();
        }

        /// <summary>The object that <see cref="Anchor"/> is in the given file of <see cref="Files"/>.</summary>
        public Object? AnchorIn(string file)
        {
            return Sources().FirstOrDefault(s => AssetDatabase.GetAssetPath(s) == file);
        }

        private IEnumerable<Object> Sources()
        {
            for (var source = Anchor; source != null; source = PrefabUtility.GetCorrespondingObjectFromSource(source))
            {
                yield return source;
            }
        }

        /// <summary>
        /// All overrides of the instance but those that every instance has, such as the place of its root, and those left over
        /// from properties that are gone.
        /// </summary>
        /// <param name="root">The outermost root of the instance, or the root of a variant.</param>
        public static List<InstanceOverride> Collect(GameObject root)
        {
            var found = new List<InstanceOverride>();
            var own = OwnObjects(root);
            foreach (var group in (PrefabUtility.GetPropertyModifications(root) ?? Array.Empty<PropertyModification>())
                .Where(m => m.target != null && !PrefabUtility.IsDefaultOverride(m)).GroupBy(m => m.target))
            {
                if (!own.TryGetValue(group.Key, out var changed))
                {
                    continue;
                }

                using var properties = new SerializedObject(changed);
                found.AddRange(group.Where(m => properties.FindProperty(m.propertyPath) != null)
                    .Select(m => new InstanceOverride(OverrideKinds.Property, group.Key, m.propertyPath, GameObjectOf(changed), changed, m)));
            }

            found.AddRange(PrefabUtility.GetAddedComponents(root).Where(a => a.instanceComponent != null).Select(a =>
            {
                var go = a.instanceComponent.gameObject;
                return new InstanceOverride(
                    OverrideKinds.AddedComponent, PrefabUtility.GetCorrespondingObjectFromSource(go), PlaceOf(a.instanceComponent), go, a.instanceComponent);
            }));
            found.AddRange(PrefabUtility.GetRemovedComponents(root).Where(r => r.assetComponent != null).Select(r =>
                new InstanceOverride(OverrideKinds.RemovedComponent, r.assetComponent, "", r.containingInstanceGameObject, null)));
            found.AddRange(PrefabUtility.GetAddedGameObjects(root).Where(a => a.instanceGameObject != null).Select(a =>
            {
                var parent = a.instanceGameObject.transform.parent;
                var siblings = SceneAccess.ChildrenOf(parent).Where(t => t.name == a.instanceGameObject.name).ToList();
                return new InstanceOverride(
                    OverrideKinds.AddedObject, PrefabUtility.GetCorrespondingObjectFromSource(parent.gameObject),
                    $"{a.instanceGameObject.name}[{siblings.IndexOf(a.instanceGameObject.transform)}]", parent.gameObject, a.instanceGameObject);
            }));
            found.AddRange(PrefabUtility.GetRemovedGameObjects(root).Where(r => r.assetGameObject != null).Select(r =>
                new InstanceOverride(OverrideKinds.RemovedObject, r.assetGameObject, "", r.parentOfRemovedGameObjectInInstance, null)));
            return found;
        }

        // The objects of the instance by their sources. Another instance that is added below this one does not count.
        private static Dictionary<Object, Object> OwnObjects(GameObject root)
        {
            var handle = PrefabUtility.GetPrefabInstanceHandle(root);
            var own = new Dictionary<Object, Object>();
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                if (PrefabUtility.GetPrefabInstanceHandle(transform.gameObject) != handle)
                {
                    continue;
                }

                foreach (var candidate in transform.GetComponents<Component>().Where(c => c != null).Prepend<Object>(transform.gameObject))
                {
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(candidate);
                    if (source != null)
                    {
                        own[source] = candidate;
                    }
                }
            }

            return own;
        }

        private static string PlaceOf(Component component)
        {
            var type = component.GetType();
            var same = component.GetComponents(type).Where(c => c != null && c.GetType() == type).ToList();
            return $"{type.FullName}[{same.IndexOf(component)}]";
        }

        private static GameObject GameObjectOf(Object target)
        {
            return target is Component component ? component.gameObject : (GameObject)target;
        }
    }
}
