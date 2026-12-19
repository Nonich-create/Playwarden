#nullable enable

using UnityEditor;

namespace UnityAiBridge.Editor.History
{
    internal enum RawChangeKind
    {
        /// <summary>A game object, and all below it, was made.</summary>
        Created,

        /// <summary>A game object, and all below it, was deleted.</summary>
        Destroyed,

        /// <summary>A game object or a component of it was changed.</summary>
        Changed,

        AssetCreated,

        AssetChanged
    }

    /// <summary>One event of Unity, as far as a history cares for it.</summary>
    internal readonly struct RawChange
    {
        public RawChange(RawChangeKind kind, int id, string? detail = null)
        {
            Kind = kind;
            Id = id;
            Detail = detail;
        }

        public RawChangeKind Kind { get; }

        /// <summary>The entity id of the object.</summary>
        public int Id { get; }

        /// <summary>What has changed in words, when the kind of the event tells it.</summary>
        public string? Detail { get; }
    }

    /// <summary>
    /// The one place that reads the events of <see cref="ObjectChangeEvents"/>. The recorder of a command and the feed of the changes
    /// since a revision both listen to them, and both read them like this.
    /// </summary>
    internal static class ObjectChangeReader
    {
        /// <summary>False for an event that a history does not tell about: the scene and the instances of prefabs are not objects, and a deleted asset is a deleted file.</summary>
        public static bool TryRead(ref ObjectChangeEventStream stream, int index, out RawChange change)
        {
            switch (stream.GetEventType(index))
            {
                case ObjectChangeKind.CreateGameObjectHierarchy:
                    stream.GetCreateGameObjectHierarchyEvent(index, out var created);
                    change = new RawChange(RawChangeKind.Created, created.instanceId);
                    return true;
                case ObjectChangeKind.DestroyGameObjectHierarchy:
                    stream.GetDestroyGameObjectHierarchyEvent(index, out var destroyed);
                    change = new RawChange(RawChangeKind.Destroyed, destroyed.instanceId);
                    return true;
                case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var properties);
                    change = new RawChange(RawChangeKind.Changed, properties.instanceId);
                    return true;
                case ObjectChangeKind.ChangeGameObjectStructure:
                    stream.GetChangeGameObjectStructureEvent(index, out var structure);
                    change = new RawChange(RawChangeKind.Changed, structure.instanceId, "components added or removed");
                    return true;
                case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                    stream.GetChangeGameObjectStructureHierarchyEvent(index, out var hierarchy);
                    change = new RawChange(RawChangeKind.Changed, hierarchy.instanceId, "components added or removed below it");
                    return true;
                case ObjectChangeKind.ChangeGameObjectParent:
                    stream.GetChangeGameObjectParentEvent(index, out var parent);
                    change = new RawChange(RawChangeKind.Changed, parent.instanceId, "parent changed");
                    return true;
                case ObjectChangeKind.ChangeChildrenOrder:
                    stream.GetChangeChildrenOrderEvent(index, out var children);
                    change = new RawChange(RawChangeKind.Changed, children.instanceId, "children reordered");
                    return true;
                case ObjectChangeKind.ChangeRootOrder:
                    stream.GetChangeRootOrderEvent(index, out var roots);
                    change = new RawChange(RawChangeKind.Changed, roots.instanceId, "order among the roots changed");
                    return true;
                case ObjectChangeKind.CreateAssetObject:
                    stream.GetCreateAssetObjectEvent(index, out var createdAsset);
                    change = new RawChange(RawChangeKind.AssetCreated, createdAsset.instanceId);
                    return true;
                case ObjectChangeKind.ChangeAssetObjectProperties:
                    stream.GetChangeAssetObjectPropertiesEvent(index, out var changedAsset);
                    change = new RawChange(RawChangeKind.AssetChanged, changedAsset.instanceId);
                    return true;
                default:
                    change = default;
                    return false;
            }
        }
    }
}
