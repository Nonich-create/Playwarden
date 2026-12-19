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
    /// <summary>One thing that is wrong in the animation of an object.</summary>
    public sealed class AnimationIssue
    {
        /// <summary>MISSING_BINDING, UNREACHABLE_STATE, MISSING_MOTION or UNKNOWN_PARAMETER.</summary>
        public string Code { get; set; } = "";

        public string? Layer { get; set; }

        /// <summary>The state, or the source of a transition: the path with the names of state machines, such as Locomotion/Run, or Any and Entry.</summary>
        public string? State { get; set; }

        /// <summary>The clip, as a reference that the clip tools take.</summary>
        public string? Clip { get; set; }

        /// <summary>The object, the class of the component and the property of a track that does nothing on the object.</summary>
        public string? Path { get; set; }

        public string? Component { get; set; }

        public string? Property { get; set; }

        /// <summary>When one issue stands for several tracks of the clip: how many.</summary>
        public int? Tracks { get; set; }

        /// <summary>The states that play the clip.</summary>
        public List<string>? UsedBy { get; set; }

        public string Message { get; set; } = "";

        public string? Hint { get; set; }
    }

    internal sealed class AnimationCheck
    {
        public AnimatorController Controller { get; set; } = null!;

        public List<AnimationIssue> Issues { get; } = new List<AnimationIssue>();

        public int Clips { get; set; }

        public int States { get; set; }

        /// <summary>Clips of humanoid rigs: their curves name muscles, not objects, and are not checked.</summary>
        public int HumanClips { get; set; }
    }

    /// <summary>
    /// Checks the animation of an object as Unity does not: a track with a wrong path, a state that nothing leads to, a parameter
    /// that does not exist. Unity reports none of it, the animation just does nothing. Changes nothing.
    /// </summary>
    internal static class AnimationValidator
    {
        public const string MissingBinding = "MISSING_BINDING";
        public const string UnreachableState = "UNREACHABLE_STATE";
        public const string MissingMotion = "MISSING_MOTION";
        public const string UnknownParameter = "UNKNOWN_PARAMETER";

        private const int MaxUsers = 5;
        private const int MaxNames = 20;

        /// <exception cref="ToolException">The Animator has no controller to check.</exception>
        public static AnimationCheck Validate(ToolContext context, Animator animator)
        {
            var runtime = animator.runtimeAnimatorController;
            Dictionary<AnimationClip, AnimationClip>? replaced = null;
            var controller = runtime as AnimatorController;
            if (runtime is AnimatorOverrideController overrideController)
            {
                controller = overrideController.runtimeAnimatorController as AnimatorController;
                if (controller == null)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The Animator of '{animator.name}' has the override controller '{overrideController.name}', which has no controller of its own to override.",
                        "Give the override controller its base controller, or give the Animator another controller with set_animator.");
                }

                var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                overrideController.GetOverrides(pairs);
                replaced = pairs.Where(p => p.Key != null && p.Value != null).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().Value);
            }

            if (controller == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The Animator of '{animator.name}' has no controller, so there is no animation to check.",
                    "Give it one with set_animator.");
            }

            var check = new AnimationCheck { Controller = controller };
            var parameters = controller.parameters.Select(p => p.name).ToList();
            var clips = new Dictionary<AnimationClip, List<string>>();
            var layers = controller.layers;
            foreach (var layer in layers)
            {
                var walk = new LayerWalk(context, check, layer.name, parameters, clips, replaced);
                if (layer.syncedLayerIndex >= 0)
                {
                    var source = layer.syncedLayerIndex < layers.Length ? layers[layer.syncedLayerIndex].stateMachine : null;
                    walk.CheckSynced(layer, source);
                }
                else if (layer.stateMachine != null)
                {
                    walk.Check(layer.stateMachine);
                }
            }

            CheckClips(context, check, animator.gameObject, clips);
            return check;
        }

        // ----- tracks -----

        private static void CheckClips(ToolContext context, AnimationCheck check, GameObject root, Dictionary<AnimationClip, List<string>> clips)
        {
            var scope = new BindingScope(root);
            check.Clips = clips.Count;
            foreach (var entry in clips)
            {
                var clip = entry.Key;
                if (clip.isHumanMotion)
                {
                    check.HumanClips++;
                    continue;
                }

                var reference = ClipBuilder.ReferenceTo(context, clip) ?? clip.name;
                var users = entry.Value.Take(MaxUsers).ToList();
                foreach (var onPath in ClipBuilder.Tracks(clip).Where(t => ClipBuilder.CanBeChecked(clip, t.Binding)).GroupBy(t => t.Binding.path))
                {
                    var tracks = onPath.ToList();
                    if (scope.At(onPath.Key) == null)
                    {
                        // The object is gone: all its tracks fail for this one reason.
                        ClipBuilder.TryBind(scope, onPath.Key, tracks[0].Binding.type, tracks[0].Binding.propertyName, out var missing);
                        check.Issues.Add(new AnimationIssue
                        {
                            Code = MissingBinding,
                            Clip = reference,
                            Path = onPath.Key,
                            Tracks = tracks.Count,
                            UsedBy = users,
                            Message = $"Clip '{clip.name}': {missing!.Message} {tracks.Count} track(s) of the clip animate it and do nothing.",
                            Hint = missing.Hint
                        });
                        continue;
                    }

                    foreach (var track in tracks)
                    {
                        var binding = track.Binding;
                        if (ClipBuilder.TryBind(scope, binding.path, binding.type, binding.propertyName, out var failure) != null)
                        {
                            continue;
                        }

                        var id = ClipBuilder.IdOf(binding);
                        check.Issues.Add(new AnimationIssue
                        {
                            Code = MissingBinding,
                            Clip = reference,
                            Path = id.Path,
                            Component = id.Component,
                            Property = id.Property,
                            UsedBy = users,
                            Message = $"Clip '{clip.name}', track {ClipBuilder.Describe(id)}: {failure!.Message} The track does nothing.",
                            Hint = failure.Hint
                        });
                    }
                }
            }
        }

        // ----- one layer -----

        private sealed class LayerWalk
        {
            private readonly ToolContext _context;
            private readonly AnimationCheck _check;
            private readonly string _layer;
            private readonly List<string> _parameters;
            private readonly Dictionary<AnimationClip, List<string>> _clips;
            private readonly Dictionary<AnimationClip, AnimationClip>? _replaced;
            private readonly Dictionary<AnimatorState, string> _paths = new Dictionary<AnimatorState, string>();
            private readonly Dictionary<AnimatorState, AnimatorStateMachine> _owners = new Dictionary<AnimatorState, AnimatorStateMachine>();
            private readonly Dictionary<AnimatorStateMachine, AnimatorStateMachine> _parents = new Dictionary<AnimatorStateMachine, AnimatorStateMachine>();
            private readonly List<AnimatorStateMachine> _machines = new List<AnimatorStateMachine>();
            private readonly HashSet<AnimatorState> _reached = new HashSet<AnimatorState>();
            private readonly HashSet<AnimatorStateMachine> _entered = new HashSet<AnimatorStateMachine>();

            public LayerWalk(
                ToolContext context, AnimationCheck check, string layer, List<string> parameters,
                Dictionary<AnimationClip, List<string>> clips, Dictionary<AnimationClip, AnimationClip>? replaced)
            {
                _context = context;
                _check = check;
                _layer = layer;
                _parameters = parameters;
                _clips = clips;
                _replaced = replaced;
            }

            /// <summary>A synced layer has the states of another layer, with motions of its own that replace theirs.</summary>
            public void CheckSynced(AnimatorControllerLayer layer, AnimatorStateMachine? source)
            {
                if (source == null)
                {
                    return;
                }

                Index(source, "", null);
                foreach (var state in _paths.Keys)
                {
                    var motion = layer.GetOverrideMotion(state);
                    if (motion != null)
                    {
                        CheckMotion(state, motion, false);
                    }
                }
            }

            public void Check(AnimatorStateMachine root)
            {
                Index(root, "", null);
                _check.States += _paths.Count;
                foreach (var machine in _machines)
                {
                    foreach (var state in machine.states.Select(s => s.state).Where(s => s != null))
                    {
                        CheckState(state);
                    }

                    CheckTransitions(machine);
                }

                Enter(root);
                foreach (var pair in _paths.Where(p => !_reached.Contains(p.Key)))
                {
                    var starts = root.defaultState != null ? $"the default state '{root.defaultState.name}'" : "no default state";
                    _check.Issues.Add(new AnimationIssue
                    {
                        Code = UnreachableState,
                        Layer = _layer,
                        State = pair.Value,
                        Message = $"Layer '{_layer}': nothing leads to the state '{pair.Value}', so it never plays. The layer starts in {starts}.",
                        Hint = "Add a transition to it from a state that is reached, or from Any, or make it the default state; or remove it if it is not needed."
                    });
                }
            }

            private void Index(AnimatorStateMachine machine, string prefix, AnimatorStateMachine? parent)
            {
                if (parent != null)
                {
                    _parents[machine] = parent;
                }

                _machines.Add(machine);

                foreach (var state in machine.states.Select(s => s.state).Where(s => s != null))
                {
                    if (_paths.ContainsKey(state))
                    {
                        continue;
                    }

                    _paths[state] = prefix + state.name;
                    _owners[state] = machine;
                }

                foreach (var child in machine.stateMachines.Where(m => m.stateMachine != null && !_parents.ContainsKey(m.stateMachine)))
                {
                    Index(child.stateMachine, prefix + child.stateMachine.name + "/", machine);
                }
            }

            // ----- states and motions -----

            private void CheckState(AnimatorState state)
            {
                var path = _paths.TryGetValue(state, out var known) ? known : state.name;
                CheckParameter(state.speedParameterActive, state.speedParameter, path, $"the speed of the state '{path}'");
                CheckParameter(state.mirrorParameterActive, state.mirrorParameter, path, $"the mirror flag of the state '{path}'");
                CheckParameter(state.cycleOffsetParameterActive, state.cycleOffsetParameter, path, $"the cycle offset of the state '{path}'");
                CheckParameter(state.timeParameterActive, state.timeParameter, path, $"the time of the state '{path}'");
                if (state.motion == null)
                {
                    _check.Issues.Add(new AnimationIssue
                    {
                        Code = MissingMotion,
                        Layer = _layer,
                        State = path,
                        Message = $"Layer '{_layer}': the state '{path}' has no motion, so it plays nothing.",
                        Hint = "Give it a clip or a blend tree with apply_animator_controller. A state without a motion is fine as an empty state."
                    });
                    return;
                }

                CheckMotion(state, state.motion, true);
            }

            private void CheckMotion(AnimatorState state, Motion motion, bool report)
            {
                var path = _paths.TryGetValue(state, out var known) ? known : state.name;
                switch (motion)
                {
                    case AnimationClip clip:
                        AddClip(clip, path);
                        break;
                    case BlendTree tree:
                        CheckTree(tree, state, path, report);
                        break;
                }
            }

            private void CheckTree(BlendTree tree, AnimatorState state, string path, bool report)
            {
                if (report)
                {
                    foreach (var parameter in ControllerReader.ParametersOf(tree).Where(p => !string.IsNullOrEmpty(p)))
                    {
                        CheckParameter(true, parameter, path, $"the blend tree of the state '{path}'");
                    }

                    if (tree.children.Length == 0)
                    {
                        _check.Issues.Add(new AnimationIssue
                        {
                            Code = MissingMotion,
                            Layer = _layer,
                            State = path,
                            Message = $"Layer '{_layer}': the blend tree of the state '{path}' has no children, so it plays nothing.",
                            Hint = "Add children with motions to its description in apply_animator_controller."
                        });
                    }
                }

                for (var i = 0; i < tree.children.Length; i++)
                {
                    var child = tree.children[i];
                    if (report && tree.blendType == BlendTreeType.Direct)
                    {
                        CheckParameter(true, child.directBlendParameter, path, $"child {i} of the blend tree of the state '{path}'");
                    }

                    switch (child.motion)
                    {
                        case null:
                            if (report)
                            {
                                _check.Issues.Add(new AnimationIssue
                                {
                                    Code = MissingMotion,
                                    Layer = _layer,
                                    State = path,
                                    Message = $"Layer '{_layer}': child {i} of the blend tree of the state '{path}' has no motion, so it plays nothing.",
                                    Hint = "Give it a clip with apply_animator_controller, or remove the child."
                                });
                            }

                            break;
                        case AnimationClip clip:
                            AddClip(clip, path);
                            break;
                        case BlendTree inner:
                            CheckTree(inner, state, path, report);
                            break;
                    }
                }
            }

            private void AddClip(AnimationClip clip, string state)
            {
                var effective = _replaced != null && _replaced.TryGetValue(clip, out var other) ? other : clip;
                if (!_clips.TryGetValue(effective, out var users))
                {
                    _clips[effective] = users = new List<string>();
                }

                var user = _layer + "/" + state;
                if (!users.Contains(user))
                {
                    users.Add(user);
                }
            }

            // ----- parameters -----

            private void CheckTransitions(AnimatorStateMachine machine)
            {
                foreach (var state in machine.states.Select(s => s.state).Where(s => s != null))
                {
                    CheckConditions(_paths.TryGetValue(state, out var path) ? path : state.name, state.transitions);
                }

                CheckConditions("Any", machine.anyStateTransitions);
                CheckConditions("Entry", machine.entryTransitions);
                foreach (var child in machine.stateMachines.Where(m => m.stateMachine != null))
                {
                    CheckConditions(child.stateMachine.name, machine.GetStateMachineTransitions(child.stateMachine));
                }
            }

            private void CheckConditions(string from, IEnumerable<AnimatorTransitionBase> transitions)
            {
                foreach (var transition in transitions.Where(t => t != null))
                {
                    var to = transition.isExit ? "Exit"
                        : transition.destinationState != null ? (_paths.TryGetValue(transition.destinationState, out var path) ? path : transition.destinationState.name)
                        : transition.destinationStateMachine != null ? transition.destinationStateMachine.name
                        : "?";
                    foreach (var condition in transition.conditions)
                    {
                        CheckParameter(true, condition.parameter, from, $"the transition {from} -> {to}");
                    }
                }
            }

            private void CheckParameter(bool active, string name, string state, string where)
            {
                if (!active || _parameters.Contains(name))
                {
                    return;
                }

                var near = ClipBuilder.Closest(name, _parameters);
                _check.Issues.Add(new AnimationIssue
                {
                    Code = UnknownParameter,
                    Layer = _layer,
                    State = state,
                    Message = $"Layer '{_layer}': {where} uses the parameter '{name}', and the controller has no such parameter. "
                              + "A condition on it is never true, and a value that it should give stays at 0.",
                    Hint = (near != null ? $"Did you mean '{near}'? " : "")
                           + (_parameters.Count > 0
                               ? $"The parameters are: {string.Join(", ", _parameters.Take(MaxNames))}{(_parameters.Count > MaxNames ? ", ..." : "")}."
                               : "The controller has no parameters; add them with apply_animator_controller.")
                });
            }

            // ----- what is reached -----

            // The state machine is entered at its start: by its default state and by what its entry transitions lead to.
            private void Enter(AnimatorStateMachine machine)
            {
                Activate(machine);
                if (machine.defaultState != null)
                {
                    Visit(machine.defaultState);
                }

                Follow(machine.entryTransitions);
            }

            // A state of the machine is playing: the transitions from Any apply, and the way out of the machine may be taken.
            private void Activate(AnimatorStateMachine machine)
            {
                if (!_entered.Add(machine))
                {
                    return;
                }

                Follow(machine.anyStateTransitions);
                // Whether the way out of a state machine of its own is ever taken is not known, so it counts.
                if (_parents.TryGetValue(machine, out var parent))
                {
                    Follow(parent.GetStateMachineTransitions(machine));
                }
            }

            private void Visit(AnimatorState state)
            {
                if (!_reached.Add(state))
                {
                    return;
                }

                if (_owners.TryGetValue(state, out var owner))
                {
                    Activate(owner);
                }

                Follow(state.transitions);
            }

            private void Follow(IEnumerable<AnimatorTransitionBase> transitions)
            {
                foreach (var transition in transitions.Where(t => t != null))
                {
                    if (transition.destinationState != null)
                    {
                        Visit(transition.destinationState);
                    }
                    else if (transition.destinationStateMachine != null)
                    {
                        Enter(transition.destinationStateMachine);
                    }
                }
            }
        }
    }
}
