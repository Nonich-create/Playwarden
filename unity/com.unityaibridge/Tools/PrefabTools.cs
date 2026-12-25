#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public sealed class PrefabResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>The object of the scene that has become an instance of the new prefab.</summary>
        public ObjectRef? Instance { get; set; }

        /// <summary>The prefab that the new one is a variant of.</summary>
        public string? VariantOf { get; set; }
    }

    public sealed class PrefabOverrideInfo
    {
        /// <summary>For apply_prefab_overrides and revert_prefab_overrides.</summary>
        public string OverrideId { get; set; } = "";

        /// <summary>property, addedComponent, removedComponent, addedObject or removedObject.</summary>
        public string Kind { get; set; } = "";

        /// <summary>The object of the instance that has the difference; for an added or removed object, its parent.</summary>
        public ObjectRef Object { get; set; } = new ObjectRef();

        /// <summary>The class of the changed, added or removed component; null for a property of the object itself.</summary>
        public string? Component { get; set; }

        /// <summary>The name of the added or removed object.</summary>
        public string? Name { get; set; }

        public string? Property { get; set; }

        public JToken? Value { get; set; }

        /// <summary>The value in the prefab.</summary>
        public JToken? PrefabValue { get; set; }

        /// <summary>The prefab files that it can be applied to. With more than one, 'targetAsset' has to name it.</summary>
        public List<string> Targets { get; set; } = new List<string>();
    }

    public sealed class PrefabOverridesResult
    {
        public ObjectRef Instance { get; set; } = new ObjectRef();

        public string Prefab { get; set; } = "";

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<PrefabOverrideInfo> Overrides { get; set; } = new List<PrefabOverrideInfo>();
    }

    public sealed class OverrideChangeResult
    {
        public ObjectRef Instance { get; set; } = new ObjectRef();

        /// <summary>The ids of the overrides that were applied or reverted.</summary>
        public List<string> Done { get; set; } = new List<string>();

        /// <summary>The prefab files that were written.</summary>
        public List<string>? ChangedAssets { get; set; }

        /// <summary>How many overrides the instance still has.</summary>
        public int Remaining { get; set; }
    }

    /// <summary>Prefabs, their variants and the overrides of their instances. What is inside of a prefab is changed by the tools of objects and components.</summary>
    public static class PrefabTools
    {
        private const string Category = "Prefab";
        private const int MaxListed = 10;
        private const int ValueDepth = 1;

        private const string PrefabText = "Asset path of the prefab or model, or its guid.";

        private const string PathText = "The path of the new file, such as Assets/Prefabs/Enemy.prefab; the folder must exist.";

        private const string InstanceText =
            "Id or scene path of the root of the prefab instance. Inside of a prefab file: a nested instance (Assets/Room.prefab#/Room/Enemy) or the root of a variant.";

        private const string IdsText = "The overrideId values from get_prefab_overrides. Default: all overrides of the instance.";

        [BridgeTool(
            "create_prefab",
            "Makes a prefab file of an object of the scene with everything below it; the object becomes an instance of the new prefab. "
            + "From an instance of a prefab it makes a variant of that prefab; call unpack_prefab first to get an independent one.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static PrefabResult CreatePrefab(
            ToolContext context,
            [ToolParam("Id or scene path of the object.")] string source,
            [ToolParam(PathText)] string path)
        {
            var go = context.Objects.Resolve<GameObject>(source);
            if (EditorUtility.IsPersistent(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{source}' is in an asset file, not in an open scene.",
                    "For a copy of a prefab use copy_asset, for a variant create_prefab_variant.");
            }

            if (SceneAccess.IsFixedPrefabPart(go))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{source}' is a part of the prefab instance '{PrefabUtility.GetOutermostPrefabInstanceRoot(go).name}', and its connection to that prefab cannot be replaced.",
                    "Make a prefab of the whole instance, or call unpack_prefab first.");
            }

            RequireNoMissingScripts(context, go, source);
            var target = NewPath(path);
            // The object of the scene changes too: it becomes an instance.
            context.Demand(AccessLevel.SceneWrite);
            context.Files.RegisterCreated(target);
            GameObject? asset = null;
            var success = false;
            var reason = ReasonOf(() => asset = PrefabUtility.SaveAsPrefabAssetAndConnect(go, target, InteractionMode.UserAction, out success));
            if (!success || asset == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not save '{target}'{reason}");
            }

            SceneAccess.MarkDirty(go);
            return new PrefabResult { Asset = AssetQueryTools.Describe(target), Instance = RefOf(context, go), VariantOf = BaseOf(asset) };
        }

        [BridgeTool(
            "create_prefab_variant",
            "Makes a variant of a prefab or of a model: a prefab that follows its base and keeps only its own differences. "
            + "Change it with the tools of objects and components through references such as Assets/Boss.prefab#/Boss/Weapon.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static PrefabResult CreatePrefabVariant(
            ToolContext context,
            [ToolParam(PrefabText)] string @base,
            [ToolParam(PathText)] string path)
        {
            var prefab = PrefabOf(context, @base);
            RequireNoMissingScripts(context, prefab, @base);
            var target = NewPath(path);
            context.Files.RegisterCreated(target);
            // Apart from the scenes of the user.
            var stage = EditorSceneManager.NewPreviewScene();
            try
            {
                GameObject? asset = null;
                var success = false;
                var reason = ReasonOf(() =>
                {
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, stage);
                    asset = PrefabUtility.SaveAsPrefabAsset(instance, target, out success);
                });
                return success && asset != null
                    ? new PrefabResult { Asset = AssetQueryTools.Describe(target), VariantOf = BaseOf(asset) }
                    : throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not save '{target}'{reason}");
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(stage);
            }
        }

        [BridgeTool(
            "instantiate_prefab",
            "Places an instance of a prefab or a model in the scene, or inside of another prefab when 'parent' is there. The instance stays connected: it follows the changes of the prefab.",
            Category = Category)]
        public static GameObjectInfo InstantiatePrefab(
            ToolContext context,
            [ToolParam(PrefabText)] string prefab,
            [ToolParam("Id or path of the parent; inside of a prefab file: Assets/Room.prefab#/Room. Default: a root of the active scene.")] string? parent = null,
            [ToolParam("Position relative to the parent, or in the scene without one. Default: that of the prefab.")] Vector3? position = null)
        {
            var asset = PrefabOf(context, prefab);
            var parentObject = parent != null ? SceneAccess.Editable(context, context.Objects.Resolve<GameObject>(parent), parent) : null;
            GameObject? instance = null;
            var reason = ReasonOf(() => instance = (GameObject)(parentObject != null
                ? PrefabUtility.InstantiatePrefab(asset, parentObject.transform)
                : PrefabUtility.InstantiatePrefab(asset)));
            if (instance == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not make an instance of '{prefab}'{reason}");
            }

            Undo.RegisterCreatedObjectUndo(instance, "Place " + instance.name);
            if (position != null)
            {
                instance.transform.localPosition = position.Value;
            }

            SceneAccess.MarkDirty(instance);
            return GameObjectInfo.Of(context.Objects, instance);
        }

        [BridgeTool(
            "get_prefab_overrides",
            "Lists how an instance differs from its prefab: changed properties with both values, added and removed components and objects. "
            + "Each has an 'overrideId' for apply_prefab_overrides and revert_prefab_overrides, and in 'targets' the prefab files that it can be applied to. "
            + "The name and the place of the root differ in every instance and are not listed.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static PrefabOverridesResult GetPrefabOverrides(
            ToolContext context,
            [ToolParam(InstanceText)] string instance,
            [ToolParam("The most overrides to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var root = InstanceRoot(context, instance);
            var all = InstanceOverride.Collect(root);
            var part = Paging.Slice(all, page, out var next);
            return new PrefabOverridesResult
            {
                Instance = RefOf(context, root),
                Prefab = AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(root)),
                Total = all.Count,
                NextCursor = next,
                Overrides = part.Select(o => Describe(context, o)).ToList()
            };
        }

        [BridgeTool(
            "apply_prefab_overrides",
            "Writes overrides of an instance into its prefab, so that all instances get them. All given overrides are applied, or none. "
            + "Where prefabs are nested or variants, an override can go to several files, and 'targetAsset' must name one.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static OverrideChangeResult ApplyPrefabOverrides(
            ToolContext context,
            [ToolParam(InstanceText)] string instance,
            [ToolParam(IdsText)] string[]? overrideIds = null,
            [ToolParam("The prefab file that gets the overrides: one of 'targets' in get_prefab_overrides. Needed only when there are several.")] string? targetAsset = null)
        {
            var root = SceneAccess.Editable(context, InstanceRoot(context, instance), instance);
            var chosen = Choose(InstanceOverride.Collect(root), overrideIds);
            var wanted = targetAsset != null ? AssetQueryTools.ResolvePath(context, targetAsset) : null;
            var plan = chosen.ToDictionary(o => o, o => TargetOf(o, wanted));
            foreach (var entry in plan)
            {
                RequireApplicable(context, entry.Key, entry.Value, chosen);
            }

            // Unity also removes the same override from the prefabs between the instance and the target.
            var files = plan.SelectMany(p => p.Key.Files().TakeWhile(f => f != p.Value).Append(p.Value)).Distinct().Where(IsEditable).ToList();
            BeginChange(context, root, files, "Apply overrides");
            // A component that another one requires comes before it and goes after it.
            foreach (var item in chosen.OrderBy(ApplyOrder).ThenBy(o => o.Kind == OverrideKinds.RemovedComponent ? -chosen.IndexOf(o) : chosen.IndexOf(o)))
            {
                Perform(item, "apply", () => Apply(item, plan[item]));
            }

            var result = Finish(context, root, chosen, "apply");
            result.ChangedAssets = files.Count > 0 ? files : null;
            return result;
        }

        [BridgeTool(
            "revert_prefab_overrides",
            "Takes overrides of an instance back, so that it is as its prefab there: properties get the value of the prefab, added components and objects are deleted, "
            + "removed ones come back. All given overrides are reverted, or none.",
            Category = Category, Modes = ToolModes.Edit)]
        public static OverrideChangeResult RevertPrefabOverrides(
            ToolContext context,
            [ToolParam(InstanceText)] string instance,
            [ToolParam(IdsText)] string[]? overrideIds = null)
        {
            var root = SceneAccess.Editable(context, InstanceRoot(context, instance), instance);
            var chosen = Choose(InstanceOverride.Collect(root), overrideIds);
            foreach (var item in chosen)
            {
                RequireRevertible(item, chosen);
            }

            BeginChange(context, root, new List<string>(), "Revert overrides");
            foreach (var item in chosen.OrderByDescending(ApplyOrder).ThenBy(o => o.Kind == OverrideKinds.AddedComponent ? -chosen.IndexOf(o) : chosen.IndexOf(o)))
            {
                Perform(item, "revert", () => Revert(item));
            }

            return Finish(context, root, chosen, "revert");
        }

        [BridgeTool(
            "unpack_prefab",
            "Breaks the connection of an instance to its prefab: the objects stay as they are and no longer follow the prefab. "
            + "Nested prefabs stay connected, unless 'completely' is set.",
            Category = Category, Modes = ToolModes.Edit)]
        public static GameObjectInfo UnpackPrefab(
            ToolContext context,
            [ToolParam(InstanceText)] string instance,
            [ToolParam("True: nested prefabs are unpacked too.")] bool completely = false)
        {
            var root = SceneAccess.Editable(context, InstanceRoot(context, instance, true), instance);
            if (SceneAccess.IsPrefabRoot(root))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{instance}' is the root of a prefab variant, which cannot be unpacked in its own file.",
                    "Place the variant in a scene with instantiate_prefab, unpack it there and make a prefab of it with create_prefab.");
            }

            PrefabUtility.UnpackPrefabInstance(root, completely ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction);
            SceneAccess.MarkDirty(root);
            return GameObjectInfo.Of(context.Objects, root);
        }

        // ----- checks -----

        internal static GameObject PrefabOf(ToolContext context, string reference)
        {
            var path = AssetQueryTools.ResolvePath(context, reference);
            if (!(AssetDatabase.LoadMainAssetAtPath(path) is GameObject asset))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is not a prefab or a model that Unity can load.", "Find one with find_assets, type Prefab or Model.");
            }

            if (reference.IndexOf('#') >= 0 && path != reference.Trim() && context.Objects.Resolve<Object>(reference) != asset)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{reference}' is a part of a prefab, and only a whole prefab can be used.", $"Give '{path}'.");
            }

            return asset;
        }

        private static string NewPath(string path)
        {
            var target = AssetPaths.ResolveNew(path);
            return target.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                ? target
                : throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is not a path of a prefab.", "The path of a prefab ends with .prefab.");
        }

        private static void RequireNoMissingScripts(ToolContext context, GameObject go, string reference)
        {
            var broken = go.GetComponentsInChildren<Transform>(true)
                .Where(t => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(t.gameObject) > 0).ToList();
            if (broken.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' has components whose script is missing, and Unity saves no prefab with them: "
                    + $"{string.Join(", ", broken.Take(MaxListed).Select(t => $"{t.name} ({context.Objects.GetId(t.gameObject)})"))}{(broken.Count > MaxListed ? ", ..." : "")}. Nothing was changed.",
                    "Bring the scripts back with their .meta files, or ask the user to remove these components.");
            }
        }

        // The root of the instance that the overrides belong to; also the one of a variant.
        private static GameObject InstanceRoot(ToolContext context, string reference, bool mayMissAsset = false)
        {
            var go = context.Objects.Resolve<GameObject>(reference);
            var missing = PrefabUtility.IsPrefabAssetMissing(go);
            if (!PrefabUtility.IsPartOfPrefabInstance(go) && !missing)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' is not an instance of a prefab.",
                    "'prefab' in get_game_object tells which objects are.");
            }

            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
            if (root != null && root != go)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' is a part of the prefab instance '{root.name}'.",
                    $"Give the root of the instance: {context.Objects.GetId(root)}.");
            }

            return !missing || mayMissAsset
                ? go
                : throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The prefab of '{reference}' is missing, so there is nothing to compare it with.", "Bring the prefab file back with its .meta file, or unpack the instance.");
        }

        private static List<InstanceOverride> Choose(List<InstanceOverride> all, string[]? ids)
        {
            if (ids == null || ids.Length == 0)
            {
                return all;
            }

            var wanted = new HashSet<string>(ids.Select(i => (i ?? "").Trim()), StringComparer.Ordinal);
            var chosen = all.Where(o => wanted.Contains(o.Id)).ToList();
            wanted.ExceptWith(chosen.Select(o => o.Id));
            return wanted.Count == 0
                ? chosen
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The instance has no such override: {string.Join(", ", wanted.Take(MaxListed).Select(i => $"'{i}'"))}. Nothing was changed.",
                    "Use the overrideId values of this instance from get_prefab_overrides; they change when the instance changes.");
        }

        private static bool IsEditable(string path)
        {
            return path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                   && AssetPaths.IsInProject(path)
                   && !PrefabUtility.IsPartOfImmutablePrefab(AssetDatabase.LoadMainAssetAtPath(path));
        }

        private static string TargetOf(InstanceOverride item, string? wanted)
        {
            var files = item.Files();
            var editable = files.Where(IsEditable).ToList();
            if (wanted != null && !files.Contains(wanted))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The override '{item.Id}' cannot be applied to '{wanted}': its object is not from there. Nothing was changed.",
                    editable.Count > 0 ? $"It can go to: {string.Join(", ", editable)}. Give in 'overrideIds' only those that can go to one file." : null);
            }

            if (editable.Count == 0 || (wanted != null && !editable.Contains(wanted)))
            {
                throw new ToolException(
                    ToolErrorCodes.PrefabImmutable,
                    $"'{wanted ?? files[0]}' cannot be changed: it is a model, or in a package that is installed from another place. Nothing was changed.",
                    editable.Count > 0
                        ? $"It can go to: {string.Join(", ", editable)}."
                        : "Make a variant with create_prefab_variant and use that, or make a prefab of this instance with create_prefab.");
            }

            return wanted ?? (editable.Count == 1
                ? editable[0]
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The override '{item.Id}' can be applied to several prefabs: {string.Join(", ", editable)}. Nothing was changed.",
                    "Name one in 'targetAsset': the first changes only the instances of the outer prefab or variant, the last all that have the inner one."));
        }

        // What Unity would ask in a modal window, do by half, or lose.
        private static void RequireApplicable(ToolContext context, InstanceOverride item, string target, List<InstanceOverride> chosen)
        {
            switch (item.Kind)
            {
                case OverrideKinds.Property:
                    RequireReferenceInPrefab(context, item, target, chosen);
                    RequireElement(item, target, chosen);
                    break;
                case OverrideKinds.AddedComponent:
                    foreach (var other in OthersOn(item, OverrideKinds.AddedComponent, chosen)
                        .Where(other => Needs(item.Own!.GetType(), other, item.Owner.GetComponents<Component>())))
                    {
                        throw Dependent(item, $"it requires the added {other.GetType().Name}, which is not applied with it");
                    }

                    break;
                case OverrideKinds.RemovedComponent when item.AnchorIn(target) is Component removed:
                    var gone = chosen.Where(o => o.Kind == OverrideKinds.RemovedComponent).Select(o => o.AnchorIn(target)).ToList();
                    var rest = removed.GetComponents<Component>().Where(c => c != null && !gone.Contains(c)).ToArray();
                    foreach (var other in rest.Where(other => Needs(other.GetType(), removed, rest)))
                    {
                        throw Dependent(item, $"{other.GetType().Name} in '{target}' requires it");
                    }

                    break;
            }
        }

        private static void RequireReferenceInPrefab(ToolContext context, InstanceOverride item, string target, List<InstanceOverride> chosen)
        {
            var value = item.Modification!.objectReference;
            if (value == null || EditorUtility.IsPersistent(value) || PrefabUtility.GetCorrespondingObjectFromSourceAtPath(value, target) != null)
            {
                return;
            }

            var go = value is Component component ? component.gameObject : value as GameObject;
            var comesAlong = chosen.Any(o => o.Own == value && o.Kind == OverrideKinds.AddedComponent)
                             || (go != null && chosen.Any(o => o.Kind == OverrideKinds.AddedObject && go.transform.IsChildOf(((GameObject)o.Own!).transform)));
            if (!comesAlong)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The override '{item.Id}' refers to '{value.name}' ({context.Objects.GetId(value)}), which is not in '{target}', and a prefab cannot refer to it. Nothing was changed.",
                    "Leave this override out: give the others in 'overrideIds'.");
            }
        }

        private static void RequireElement(InstanceOverride item, string target, List<InstanceOverride> chosen)
        {
            const string Data = ".Array.data[";
            for (var at = item.Path.IndexOf(Data, StringComparison.Ordinal); at >= 0; at = item.Path.IndexOf(Data, at + 1, StringComparison.Ordinal))
            {
                var start = at + Data.Length;
                var size = item.Path.Substring(0, at) + ".Array.size";
                if (!int.TryParse(item.Path.Substring(start, item.Path.IndexOf(']', start) - start), out var index)
                    || chosen.Any(o => o.Anchor == item.Anchor && o.Path == size))
                {
                    continue;
                }

                using var asset = new SerializedObject(item.AnchorIn(target));
                if (asset.FindProperty(size) is { } length && length.intValue <= index)
                {
                    throw Dependent(item, $"the array in '{target}' has only {length.intValue} elements, so the override of '{size}' has to be applied with it");
                }
            }
        }

        private static void RequireRevertible(InstanceOverride item, List<InstanceOverride> chosen)
        {
            if (item.Kind == OverrideKinds.AddedComponent)
            {
                var gone = chosen.Where(o => o.Kind == OverrideKinds.AddedComponent).Select(o => o.Own).ToList();
                var rest = item.Owner.GetComponents<Component>().Where(c => c != null && !gone.Contains(c)).ToArray();
                foreach (var other in rest.Where(other => Needs(other.GetType(), (Component)item.Own!, rest)))
                {
                    throw Dependent(item, $"{other.GetType().Name} requires it");
                }
            }
            else if (item.Kind == OverrideKinds.RemovedComponent)
            {
                var there = item.Owner.GetComponents<Component>().Where(c => c != null)
                    .Concat(chosen.Where(o => o.Kind == OverrideKinds.RemovedComponent && o.Owner == item.Owner).Select(o => (Component)o.Anchor)).ToList();
                foreach (var missing in ComponentAccess.Required(item.Anchor.GetType()).Where(r => !there.Any(r.IsInstanceOfType)))
                {
                    throw Dependent(item, $"it requires {missing.Name}, which the object does not have");
                }
            }
        }

        // The added components of the same object that are not among the chosen ones.
        private static IEnumerable<Component> OthersOn(InstanceOverride item, string kind, List<InstanceOverride> chosen)
        {
            return item.Owner.GetComponents<Component>()
                .Where(c => c != null && PrefabUtility.IsAddedComponentOverride(c) && !chosen.Any(o => o.Kind == kind && o.Own == c));
        }

        // The class requires this component, and nothing else in the list would do.
        private static bool Needs(Type type, Component needed, Component[] list)
        {
            return ComponentAccess.Required(type).Any(r => r.IsInstanceOfType(needed) && !list.Any(c => c != null && c != needed && r.IsInstanceOfType(c)));
        }

        private static ToolException Dependent(InstanceOverride item, string reason)
        {
            return new ToolException(
                ToolErrorCodes.InvalidArguments, $"The override '{item.Id}' cannot be used on its own: {reason}. Nothing was changed.", "Give both in 'overrideIds', or leave this one out.");
        }

        // ----- changes -----

        private static void BeginChange(ToolContext context, GameObject root, List<string> files, string name)
        {
            if (AnimationMode.InAnimationMode())
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "The Animation window is in preview or recording, and Unity changes no overrides then. Nothing was changed.", "Ask the user to switch the preview off.");
            }

            if (!SceneAccess.IsInPrefab(root))
            {
                context.Demand(AccessLevel.SceneWrite);
            }

            files.ForEach(context.Prefabs.Prepare);
            // Unity registers an undo by itself only together with modal windows, see Perform.
            Undo.RegisterFullObjectHierarchyUndo(root, name);
        }

        private static int ApplyOrder(InstanceOverride item)
        {
            // A property may refer to what is added, and an element exists only after its array has the size.
            return item.Kind switch
            {
                OverrideKinds.AddedObject => 0,
                OverrideKinds.AddedComponent => 1,
                OverrideKinds.Property => item.IsArraySize ? 2 : 3,
                OverrideKinds.RemovedComponent => 4,
                _ => 5
            };
        }

        // All calls use AutomatedAction: with UserAction Unity shows modal windows, and nobody is there to answer.
        private static void Apply(InstanceOverride item, string target)
        {
            const InteractionMode Mode = InteractionMode.AutomatedAction;
            switch (item.Kind)
            {
                case OverrideKinds.Property:
                    using (var owner = new SerializedObject(item.Own))
                    {
                        PrefabUtility.ApplyPropertyOverride(owner.FindProperty(item.Path), target, Mode);
                    }

                    break;
                case OverrideKinds.AddedComponent:
                    PrefabUtility.ApplyAddedComponent((Component)item.Own!, target, Mode);
                    break;
                case OverrideKinds.AddedObject:
                    PrefabUtility.ApplyAddedGameObject((GameObject)item.Own!, target, Mode);
                    break;
                case OverrideKinds.RemovedComponent:
                    PrefabUtility.ApplyRemovedComponent(item.Owner, (Component)item.AnchorIn(target)!, Mode);
                    break;
                case OverrideKinds.RemovedObject:
                    PrefabUtility.ApplyRemovedGameObject(item.Owner, (GameObject)item.AnchorIn(target)!, Mode);
                    break;
            }
        }

        private static void Revert(InstanceOverride item)
        {
            const InteractionMode Mode = InteractionMode.AutomatedAction;
            switch (item.Kind)
            {
                case OverrideKinds.Property:
                    using (var owner = new SerializedObject(item.Own))
                    {
                        // It is gone when the array before it has become shorter.
                        if (owner.FindProperty(item.Path) is { } property)
                        {
                            PrefabUtility.RevertPropertyOverride(property, Mode);
                        }
                    }

                    break;
                case OverrideKinds.AddedComponent:
                case OverrideKinds.AddedObject:
                    Undo.DestroyObjectImmediate(item.Own);
                    break;
                case OverrideKinds.RemovedComponent:
                    PrefabUtility.RevertRemovedComponent(item.Owner, (Component)item.Anchor, Mode);
                    foreach (var restored in item.Owner.GetComponents<Component>()
                        .Where(c => c != null && PrefabUtility.GetCorrespondingObjectFromSource(c) == item.Anchor))
                    {
                        Undo.RegisterCreatedObjectUndo(restored, "Revert overrides");
                    }

                    break;
                case OverrideKinds.RemovedObject:
                    PrefabUtility.RevertRemovedGameObject(item.Owner, (GameObject)item.Anchor, Mode);
                    break;
            }
        }

        private static void Perform(InstanceOverride item, string verb, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e) when (!(e is ToolException))
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not {verb} the override '{item.Id}': {e.Message}");
            }
        }

        // Unity mostly says nothing when it has not done something.
        private static OverrideChangeResult Finish(ToolContext context, GameObject root, List<InstanceOverride> chosen, string verb)
        {
            var remaining = InstanceOverride.Collect(root);
            var left = remaining.Select(o => o.Id).Intersect(chosen.Select(o => o.Id)).ToList();
            if (left.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity did not {verb} {left.Count} of {chosen.Count} overrides: {string.Join(", ", left.Take(MaxListed))}{(left.Count > MaxListed ? ", ..." : "")}.",
                    "The reason may be in the Unity console. Give the other overrides in 'overrideIds'.");
            }

            SceneAccess.MarkDirty(root);
            return new OverrideChangeResult { Instance = RefOf(context, root), Done = chosen.Select(o => o.Id).ToList(), Remaining = remaining.Count };
        }

        // ----- answers -----

        private static PrefabOverrideInfo Describe(ToolContext context, InstanceOverride item)
        {
            var info = new PrefabOverrideInfo
            {
                OverrideId = item.Id,
                Kind = item.Kind,
                Object = RefOf(context, item.Owner),
                Targets = item.Files().Where(IsEditable).ToList()
            };
            switch (item.Kind)
            {
                case OverrideKinds.Property:
                    info.Component = item.Own is Component changed ? changed.GetType().FullName : null;
                    info.Property = item.Path.Replace(".Array.data[", "[");
                    info.Value = ValueOf(context, item.Own!, item.Path) ?? item.Modification!.value;
                    info.PrefabValue = ValueOf(context, item.Anchor, item.Path);
                    break;
                case OverrideKinds.AddedComponent:
                    info.Component = item.Own!.GetType().FullName;
                    break;
                case OverrideKinds.RemovedComponent:
                    info.Component = item.Anchor.GetType().FullName;
                    break;
                default:
                    info.Name = (item.Own != null ? item.Own : item.Anchor).name;
                    break;
            }

            return info;
        }

        // Null when the object has no such property, such as an element that only the instance has.
        private static JToken? ValueOf(ToolContext context, Object target, string path)
        {
            try
            {
                return context.Properties.Read(target, path, ValueDepth)["value"];
            }
            catch (ToolException)
            {
                return null;
            }
        }

        private static string? BaseOf(GameObject asset)
        {
            var source = PrefabUtility.GetCorrespondingObjectFromSource(asset);
            return source != null ? AssetDatabase.GetAssetPath(source) : null;
        }

        private static ObjectRef RefOf(ToolContext context, GameObject go)
        {
            return new ObjectRef { Id = context.Objects.GetId(go), Name = go.name };
        }

        // Saving reports a wrong prefab by an exception, by the console, or by both.
        private static string ReasonOf(Action action)
        {
            try
            {
                return ComponentAccess.ReasonOf(action);
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
            {
                return ": " + e.Message;
            }
        }
    }
}
