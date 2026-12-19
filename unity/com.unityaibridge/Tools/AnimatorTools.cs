#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class AnimatorAssigned
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public ComponentInfo Animator { get; set; } = new ComponentInfo();

        /// <summary>The Animator component was not there and has been added.</summary>
        public bool Added { get; set; }

        /// <summary>What the Animator has now, in the form that the tools take; null for none.</summary>
        public string? Controller { get; set; }

        public string? Avatar { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Animator controllers: described as a whole, compared with what is there, and read back in the same form.</summary>
    public static class AnimatorTools
    {
        private const string Category = "Animation";
        private const string Extension = ".controller";
        private const int MaxUnmatched = 50;
        private const int MaxLogged = 20;

        [BridgeTool(
            "apply_animator_controller",
            "Creates an Animator controller, or changes one, from a description of its parameters, layers, states, blend trees and transitions: one call for the whole graph. "
            + "The description is compared with the controller and only what differs is changed, so the same call twice changes nothing. "
            + "Parameters, layers and states are matched by name, transitions by 'from', 'to' and their order in the pair. "
            + "What is left out stays as it is and is listed in 'unmatched'; with removeMissing it is removed. "
            + "Everything is checked first: after an error nothing is changed. "
            + "The controller still has to be given to the Animator component of an object: set_animator does that, and validate_animation then checks the whole animation against the object.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static ControllerChangeResult ApplyAnimatorController(
            ToolContext context,
            [ToolParam("The controller file, such as Assets/Anim/Hero.controller. One that does not exist is created; its folder must exist.")] string path,
            [ToolParam("The description, as 'spec' of get_animator_controller. It may name only what is to be added or changed.")] ControllerSpec spec,
            [ToolParam("True: remove what the given lists do not name: parameters, layers, states and transitions. A list that is left out removes nothing. "
                       + "Refused when the controller has parts that the description cannot hold.")]
            bool removeMissing = false)
        {
            var existing = FindExisting(context, path, out var assetPath);
            var controller = existing != null ? existing : new AnimatorController { name = System.IO.Path.GetFileNameWithoutExtension(assetPath) };
            ControllerPlan plan;
            try
            {
                plan = ControllerApplier.Plan(context, controller, spec, removeMissing);
            }
            catch when (existing == null)
            {
                UnityEngine.Object.DestroyImmediate(controller);
                throw;
            }

            if (existing == null)
            {
                context.Files.RegisterCreated(assetPath);
                AssetDatabase.CreateAsset(controller, assetPath);
                if (!AssetDatabase.Contains(controller))
                {
                    UnityEngine.Object.DestroyImmediate(controller);
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{assetPath}'.", "The reason is in the Unity console.");
                }

                ControllerApplier.Apply(plan, assetPath);
            }
            else if (!plan.IsEmpty)
            {
                // What the user changed in the Animator window and has not saved must be in the copy that an undo brings back.
                AssetEditTools.SavePending(assetPath);
                context.Files.Backup(assetPath);
                Change(plan, assetPath);
            }

            ToolLog.Trace(
                $"Animator controller {(existing == null ? "created" : plan.IsEmpty ? "unchanged" : "changed")}: {assetPath}; added {Describe(plan.Added)}; "
                + $"changed {Describe(plan.Changed)}; removed {Describe(plan.Removed)}; unmatched {plan.Unmatched.Count}.");
            return new ControllerChangeResult
            {
                Asset = AssetQueryTools.Describe(assetPath),
                Created = existing == null,
                Added = plan.Added,
                Changed = plan.Changed,
                Removed = plan.Removed,
                Unmatched = plan.Unmatched.Take(MaxUnmatched).ToList(),
                UnmatchedTotal = plan.Unmatched.Count > MaxUnmatched ? plan.Unmatched.Count : (int?)null,
                Note = existing != null && plan.IsEmpty ? "The controller is like the description already. Nothing was changed."
                    : plan.IsHalfSaved ? "The controller is changed and saved, but Unity refused the second save, which takes the removed parts out of the file. Nothing uses them, "
                                         + "and they go with the next save of the project; until then the controller counts as not saved."
                    : null
            };
        }

        [BridgeTool(
            "get_animator_controller",
            "Reads an Animator controller: 'spec' has its parameters, layers, states, blend trees and transitions in the form that apply_animator_controller takes. "
            + "'unsupported' lists what the description cannot hold, such as state machines inside of a layer, blend trees of the type Direct and scripts on states: "
            + "apply_animator_controller leaves that as it is. 'notDescribed' lists settings of the described parts that the description has no field for and that are not at "
            + "their default, such as the parameter for the speed of a state, writeDefaultValues, the offset of a transition or the timeScale of a blend tree child: "
            + "they stay too, as long as the part is not removed.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static ControllerDescription GetAnimatorController(
            ToolContext context,
            [ToolParam("The controller: a path such as Assets/Anim/Hero.controller, a guid or an id.")] string controller,
            [ToolParam("The name of one layer, when the whole controller is too long. The parameters are always given.")] string? layer = null)
        {
            var asset = Find(context, controller, out var path);
            var reader = new ControllerReader(asset);
            var chosen = layer == null ? null : reader.Layers.FirstOrDefault(l => l.Layer.name == layer)
                                                ?? throw new ToolException(
                                                    ToolErrorCodes.ObjectNotFound,
                                                    $"'{path}' has no layer '{layer}'.",
                                                    $"It has: {string.Join(", ", reader.Layers.Select(l => l.Layer.name))}.");
            var notDescribed = reader.NotDescribed(chosen);
            return new ControllerDescription
            {
                Asset = AssetQueryTools.Describe(path),
                Spec = reader.Describe(context, chosen),
                Unsupported = reader.Unsupported.Where(u => layer == null || (u.Layer ?? u.Name) == layer).ToList(),
                NotDescribed = notDescribed.Count > 0 ? notDescribed : null,
                Note = layer == null ? null : "Only one layer is described. Do not apply this with removeMissing: the other layers would be removed."
            };
        }

        [BridgeTool(
            "set_animator",
            "Gives an object an Animator component when it has none, and sets its controller and avatar. What is not given stays as it is. "
            + "Afterwards validate_animation checks the tracks and the graph against the object, and preview_animation shows the animation as pictures.",
            Category = Category, Modes = ToolModes.Edit)]
        public static AnimatorAssigned SetAnimator(
            ToolContext context,
            [ToolParam("Id or scene path of the object that animates its own children, or its place inside of a prefab file: Assets/Hero.prefab#/Hero. Track paths start here.")] string target,
            [ToolParam("The Animator controller or the override controller: a path such as Assets/Anim/Hero.controller, a guid or an id. An empty string removes the controller.")]
            string? controller = null,
            [ToolParam("The avatar, for a humanoid rig: the path of the model file that has it, such as Assets/Models/Hero.fbx, or a guid or an id. An empty string removes the avatar.")]
            string? avatar = null)
        {
            var go = SceneAccess.Editable(context, ClipBuilder.ResolveRoot(context, target, nameof(target)), target);
            var animator = go.GetComponent<Animator>();
            if (controller == null && avatar == null && animator != null)
            {
                throw ClipBuilder.Invalid($"'{target}' has an Animator already, and 'controller' and 'avatar' are both left out.", "Give the controller or the avatar to set.");
            }

            var runtime = Referenced<RuntimeAnimatorController>(context, controller, nameof(controller), "find_assets with the type AnimatorController");
            var body = Referenced<Avatar>(context, avatar, nameof(avatar), "find_assets with the type Avatar");
            var warnings = new List<string>();
            if (body != null && !body.isValid)
            {
                warnings.Add($"The avatar '{body.name}' is not valid: Unity could not make it from the rig, so it animates nothing. Check the rig of the model.");
            }

            if (runtime is AnimatorOverrideController { runtimeAnimatorController: null } empty)
            {
                warnings.Add($"The override controller '{empty.name}' has no controller of its own to override, so it plays nothing.");
            }

            var added = animator == null;
            if (animator == null)
            {
                animator = (Animator)ComponentAccess.Add(context, go, typeof(Animator));
            }

            var serialized = new SerializedObject(animator);
            var controllerProperty = serialized.FindProperty("m_Controller");
            var avatarProperty = serialized.FindProperty("m_Avatar");
            if (controllerProperty == null || avatarProperty == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, "This version of Unity does not store the controller and the avatar of an Animator under the names that the tool knows.");
            }

            // ApplyModifiedProperties records the undo and, in an instance of a prefab, the overrides.
            if (controller != null)
            {
                controllerProperty.objectReferenceValue = runtime;
            }

            if (avatar != null)
            {
                avatarProperty.objectReferenceValue = body;
            }

            serialized.ApplyModifiedProperties();
            SceneAccess.MarkDirty(go);
            var result = new AnimatorAssigned
            {
                GameObject = ComponentTools.RefOf(context, go),
                Animator = ComponentTools.InfoOf(context, animator),
                Added = added,
                Controller = ClipBuilder.ReferenceTo(context, animator.runtimeAnimatorController),
                Avatar = ClipBuilder.ReferenceTo(context, animator.avatar),
                Warnings = warnings.Count > 0 ? warnings : null
            };
            ToolLog.Trace(
                $"Animator of '{go.name}' {(added ? "added" : "changed")}: controller {result.Controller ?? "none"}"
                + $"{(controller != null ? " (set)" : "")}, avatar {result.Avatar ?? "none"}{(avatar != null ? " (set)" : "")}, {warnings.Count} warnings.");
            return result;
        }

        // ----- helpers -----

        // Null for an empty string: the reference is to be removed. Null is also the answer for a parameter that was left out.
        private static T? Referenced<T>(ToolContext context, string? reference, string parameter, string search)
            where T : UnityEngine.Object
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return null;
            }

            var found = (T)ClipBuilder.ResolveObject(context, reference!, typeof(T), out var path);
            return path.Length > 0
                ? found
                : throw ClipBuilder.Invalid($"'{parameter}' is {found.GetType().Name} '{found.name}', which is not in a file, so the Animator could not keep it.", "Use " + search + ".");
        }

        // After a failure the dispatcher brings the file back, and this the objects in the memory.
        private static void Change(ControllerPlan plan, string path)
        {
            try
            {
                ControllerApplier.Apply(plan, path);
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Animator controller {path} was not changed, its file is read again: {ToolLog.Short(e.Message)}");
                ControllerApplier.Forget(plan, path);
                throw;
            }
        }

        // Null when a new file is to be made at the path.
        private static AnimatorController? FindExisting(ToolContext context, string path, out string assetPath)
        {
            var text = (path ?? "").Trim().Replace('\\', '/');
            var isPath = text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
            if (isPath && AssetDatabase.AssetPathToGUID(text, AssetPathToGUIDOptions.OnlyExistingAssets).Length == 0)
            {
                assetPath = AssetPaths.ResolveNew(text);
                return assetPath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : throw ClipBuilder.Invalid($"The file of an Animator controller must have the extension '{Extension}', but the path is '{path}'.");
            }

            var controller = Find(context, text, out assetPath);
            AssetPaths.RequireInProject(assetPath, assetPath);
            AssetPaths.RequireWritable(assetPath);
            return controller;
        }

        private static AnimatorController Find(ToolContext context, string reference, out string path)
        {
            var file = AssetQueryTools.ResolvePath(context, reference);
            path = file;
            var main = AssetDatabase.LoadMainAssetAtPath(file);
            return main switch
            {
                AnimatorController controller => controller,
                AnimatorOverrideController other => throw ClipBuilder.Invalid(
                    $"'{file}' is an override controller: it has only other clips for the states of another controller.",
                    other.runtimeAnimatorController == null ? null : $"The controller with the states is {AssetDatabase.GetAssetPath(other.runtimeAnimatorController)}."),
                _ => throw ClipBuilder.Invalid(
                    $"'{file}' is a {(main == null ? "file that Unity cannot load" : main.GetType().Name)}, not an Animator controller.",
                    "Find one with find_assets, type AnimatorController.")
            };
        }

        private static string Describe(List<ControllerItem> items)
        {
            return items.Count == 0 ? "0" : $"{items.Count} ("
                + string.Join(", ", items.Take(MaxLogged).Select(i => $"{i.Kind} {(i.Layer == null ? "" : i.Layer + "/")}{i.Name}{(i.Fields == null ? "" : ": " + string.Join(" ", i.Fields))}"))
                + (items.Count > MaxLogged ? ", ..." : "") + ")";
        }
    }
}
