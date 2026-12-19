#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using ParameterType = UnityEngine.AnimatorControllerParameterType;

namespace UnityAiBridge.Tools
{
    /// <summary>A transition between states that the description names.</summary>
    internal sealed class TransitionModel
    {
        public TransitionModel(string from, string to, AnimatorTransitionBase value)
        {
            From = from;
            To = to;
            Value = value;
        }

        public string From { get; }

        public string To { get; }

        public AnimatorTransitionBase Value { get; }
    }

    internal sealed class LayerModel
    {
        public LayerModel(int index, AnimatorControllerLayer layer, AnimatorStateMachine? machine)
        {
            Index = index;
            Layer = layer;
            Machine = machine;
        }

        public int Index { get; }

        /// <summary>A copy, as Unity gives it.</summary>
        public AnimatorControllerLayer Layer { get; }

        /// <summary>Null when the layer has no graph of its own: it follows another layer.</summary>
        public AnimatorStateMachine? Machine { get; }

        /// <summary>The states that a name leads to, in their order.</summary>
        public List<AnimatorState> States { get; } = new List<AnimatorState>();

        /// <summary>The names of states that the description cannot use.</summary>
        public HashSet<string> OtherNames { get; } = new HashSet<string>();

        /// <summary>Those from one source are in their order.</summary>
        public List<TransitionModel> Transitions { get; } = new List<TransitionModel>();
    }

    /// <summary>
    /// What an Animator controller has, divided into what the description can hold and what it cannot. Changes nothing.
    /// </summary>
    internal sealed class ControllerReader
    {
        public const string Any = "Any";
        public const string Entry = "Entry";
        public const string Exit = "Exit";

        public static readonly IReadOnlyDictionary<string, ParameterType> ParameterTypes = new Dictionary<string, ParameterType>
        {
            ["float"] = ParameterType.Float,
            ["int"] = ParameterType.Int,
            ["bool"] = ParameterType.Bool,
            ["trigger"] = ParameterType.Trigger
        };

        public static readonly IReadOnlyDictionary<string, AnimatorLayerBlendingMode> Blendings = new Dictionary<string, AnimatorLayerBlendingMode>
        {
            ["override"] = AnimatorLayerBlendingMode.Override,
            ["additive"] = AnimatorLayerBlendingMode.Additive
        };

        public static readonly IReadOnlyDictionary<string, BlendTreeType> TreeTypes = new Dictionary<string, BlendTreeType>
        {
            ["1D"] = BlendTreeType.Simple1D,
            ["2DSimple"] = BlendTreeType.SimpleDirectional2D,
            ["2DFreeform"] = BlendTreeType.FreeformDirectional2D,
            ["2DCartesian"] = BlendTreeType.FreeformCartesian2D
        };

        public static readonly IReadOnlyDictionary<string, AnimatorConditionMode> Operators = new Dictionary<string, AnimatorConditionMode>
        {
            ["if"] = AnimatorConditionMode.If,
            ["ifNot"] = AnimatorConditionMode.IfNot,
            ["greater"] = AnimatorConditionMode.Greater,
            ["less"] = AnimatorConditionMode.Less,
            ["equals"] = AnimatorConditionMode.Equals,
            ["notEqual"] = AnimatorConditionMode.NotEqual
        };

        private readonly HashSet<BlendTree> _otherTrees = new HashSet<BlendTree>();

        public ControllerReader(AnimatorController controller)
        {
            Controller = controller;
            Parameters = controller.parameters;
            LayerData = controller.layers;
            var treeUsers = LayerData.Where(l => l.stateMachine != null).SelectMany(l => AllStates(l.stateMachine))
                .Select(s => s.motion).OfType<BlendTree>().GroupBy(t => t).ToDictionary(g => g.Key, g => g.Count());
            for (var i = 0; i < LayerData.Length; i++)
            {
                ReadLayer(i, treeUsers);
            }
        }

        public AnimatorController Controller { get; }

        public AnimatorControllerParameter[] Parameters { get; }

        /// <summary>A copy, as Unity gives it. To change a layer, the whole array is written back.</summary>
        public AnimatorControllerLayer[] LayerData { get; }

        public List<LayerModel> Layers { get; } = new List<LayerModel>();

        public List<UnsupportedItem> Unsupported { get; } = new List<UnsupportedItem>();

        public static bool Is2D(BlendTreeType type)
        {
            return type != BlendTreeType.Simple1D;
        }

        public static string NameOf<T>(IReadOnlyDictionary<string, T> names, T value)
        {
            return names.Where(n => EqualityComparer<T>.Default.Equals(n.Value, value)).Select(n => n.Key).FirstOrDefault() ?? value!.ToString();
        }

        /// <summary>Also those of the machines inside.</summary>
        public static IEnumerable<AnimatorState> AllStates(AnimatorStateMachine machine)
        {
            return AllMachines(machine).SelectMany(m => m.states).Select(s => s.state).Where(s => s != null);
        }

        public static IEnumerable<AnimatorStateMachine> AllMachines(AnimatorStateMachine machine)
        {
            return machine.stateMachines.Where(m => m.stateMachine != null).SelectMany(m => AllMachines(m.stateMachine)).Prepend(machine);
        }

        /// <summary>The settings that the description does not show, where they are not at the default.</summary>
        /// <param name="layer">Only this layer; null for all.</param>
        public List<NotDescribedItem> NotDescribed(LayerModel? layer)
        {
            var items = new List<NotDescribedItem>();
            foreach (var model in Layers.Where(l => layer == null || l == layer))
            {
                var name = model.Layer.name;
                Add("layer", null, name, null, ("ikPass", model.Layer.iKPass, false), ("syncedLayerAffectsTiming", model.Layer.syncedLayerAffectsTiming, false));
                foreach (var state in model.States)
                {
                    Add("state", name, state.name, null,
                        ("speedParameter", state.speedParameterActive ? state.speedParameter : "", ""),
                        ("timeParameter", state.timeParameterActive ? state.timeParameter : "", ""),
                        ("mirrorParameter", state.mirrorParameterActive ? state.mirrorParameter : "", ""),
                        ("cycleOffsetParameter", state.cycleOffsetParameterActive ? state.cycleOffsetParameter : "", ""),
                        ("mirror", state.mirror, false),
                        ("cycleOffset", state.cycleOffset, 0f),
                        ("writeDefaultValues", state.writeDefaultValues, true),
                        ("footIK", state.iKOnFeet, false),
                        ("tag", state.tag ?? "", ""));
                    if (state.motion is BlendTree tree && !IsOther(tree))
                    {
                        var children = tree.children;
                        for (var i = 0; i < children.Length; i++)
                        {
                            Add("blendTreeChild", name, state.name, i,
                                ("timeScale", children[i].timeScale, 1f), ("mirror", children[i].mirror, false), ("cycleOffset", children[i].cycleOffset, 0f));
                        }
                    }
                }

                foreach (var group in model.Transitions.GroupBy(t => (t.From, t.To)))
                {
                    foreach (var (transition, number) in group.Select((t, i) => (t.Value, i)))
                    {
                        var timed = transition as AnimatorStateTransition;
                        Add("transition", name, NameOf(group.Key.From, group.Key.To, number), null,
                            ("mute", transition.mute, false),
                            ("solo", transition.solo, false),
                            ("offset", timed == null ? 0f : timed.offset, 0f),
                            ("interruptionSource", (timed == null ? TransitionInterruptionSource.None : timed.interruptionSource).ToString(), nameof(TransitionInterruptionSource.None)),
                            ("orderedInterruption", timed == null || timed.orderedInterruption, true));
                    }
                }
            }

            return items;

            void Add(string kind, string? layerName, string name, int? child, params (string Name, object Value, object Default)[] settings)
            {
                var set = settings.Where(s => !s.Value.Equals(s.Default)).ToDictionary(s => s.Name, s => (JToken)new JValue(s.Value));
                if (set.Count > 0)
                {
                    items.Add(new NotDescribedItem { Kind = kind, Layer = layerName, Name = name, Child = child, Settings = set });
                }
            }
        }

        /// <summary>The name of a transition in the answers.</summary>
        /// <param name="number">The place among those of the same pair, from 0.</param>
        public static string NameOf(string from, string to, int number)
        {
            return $"{from} -> {to}{(number > 0 ? $" #{number + 1}" : "")}";
        }

        /// <summary>The tree cannot be described, and must not be changed or replaced through a description.</summary>
        public bool IsOther(Motion? motion)
        {
            return motion is BlendTree tree && _otherTrees.Contains(tree);
        }

        /// <param name="layer">Only this layer; null for all.</param>
        public ControllerSpec Describe(ToolContext context, LayerModel? layer)
        {
            return new ControllerSpec
            {
                Parameters = Parameters.Select(Describe).ToList(),
                Layers = Layers.Where(l => layer == null || l == layer).Select(l => DescribeLayer(context, l)).ToList()
            };
        }

        private static ParameterSpec Describe(AnimatorControllerParameter parameter)
        {
            return new ParameterSpec
            {
                Name = parameter.name,
                Type = NameOf(ParameterTypes, parameter.type),
                Default = parameter.type switch
                {
                    ParameterType.Float => new JValue(parameter.defaultFloat),
                    ParameterType.Int => new JValue(parameter.defaultInt),
                    ParameterType.Bool => new JValue(parameter.defaultBool),
                    _ => null
                }
            };
        }

        private LayerSpec DescribeLayer(ToolContext context, LayerModel model)
        {
            var layer = model.Layer;
            return new LayerSpec
            {
                Name = layer.name,
                // Unity stores any number for the first layer, usually 0, and does not use it.
                Weight = model.Index == 0 ? null : layer.defaultWeight,
                Blending = NameOf(Blendings, layer.blendingMode),
                Mask = ClipBuilder.ReferenceTo(context, layer.avatarMask),
                States = model.Machine == null ? null : model.States.Select(s => Describe(context, s, model.Machine.defaultState == s)).ToList(),
                Transitions = model.Machine == null ? null : model.Transitions.Select(Describe).ToList()
            };
        }

        private StateSpec Describe(ToolContext context, AnimatorState state, bool isDefault)
        {
            var tree = state.motion as BlendTree;
            return new StateSpec
            {
                Name = state.name,
                Motion = tree != null ? null : ClipBuilder.ReferenceTo(context, state.motion) ?? "",
                BlendTree = tree == null || IsOther(tree) ? null : Describe(context, tree),
                Speed = state.speed,
                IsDefault = isDefault ? true : (bool?)null
            };
        }

        private static BlendTreeSpec Describe(ToolContext context, BlendTree tree)
        {
            var is2D = Is2D(tree.blendType);
            return new BlendTreeSpec
            {
                Type = NameOf(TreeTypes, tree.blendType),
                Parameters = ParametersOf(tree),
                Children = tree.children.Select(c => new BlendChildSpec
                {
                    Motion = ClipBuilder.ReferenceTo(context, c.motion) ?? "",
                    Threshold = is2D ? (float?)null : c.threshold,
                    Position = is2D ? c.position : (Vector2?)null
                }).ToList()
            };
        }

        public static List<string> ParametersOf(BlendTree tree)
        {
            return Is2D(tree.blendType) ? new List<string> { tree.blendParameter, tree.blendParameterY } : new List<string> { tree.blendParameter };
        }

        private static TransitionSpec Describe(TransitionModel model)
        {
            var spec = new TransitionSpec
            {
                From = model.From,
                To = model.To,
                Conditions = model.Value.conditions.Select(c => new ConditionSpec
                {
                    Parameter = c.parameter,
                    Op = NameOf(Operators, c.mode),
                    Value = c.mode == AnimatorConditionMode.If || c.mode == AnimatorConditionMode.IfNot ? (float?)null : c.threshold
                }).ToList()
            };
            if (model.Value is AnimatorStateTransition transition)
            {
                spec.HasExitTime = transition.hasExitTime;
                spec.ExitTime = transition.hasExitTime ? transition.exitTime : (float?)null;
                spec.Duration = transition.duration;
                spec.FixedDuration = transition.hasFixedDuration ? (bool?)null : false;
                spec.CanTransitionToSelf = model.From == Any ? transition.canTransitionToSelf : (bool?)null;
            }

            return spec;
        }

        private void ReadLayer(int index, Dictionary<BlendTree, int> treeUsers)
        {
            var layer = LayerData[index];
            if (Layers.Any(l => l.Layer.name == layer.name))
            {
                Report("layerName", null, layer.name, "Another layer before it has the same name, and only that one is described.");
                return;
            }

            var synced = layer.syncedLayerIndex >= 0;
            var model = new LayerModel(index, layer, synced ? null : layer.stateMachine);
            Layers.Add(model);
            if (model.Machine == null)
            {
                Report("syncedLayer", null, layer.name, synced
                    ? $"The layer has the states of the layer '{(layer.syncedLayerIndex < LayerData.Length ? LayerData[layer.syncedLayerIndex].name : "?")}' with other motions."
                    : "The layer has no graph.");
                return;
            }

            var machine = model.Machine;
            foreach (var inner in machine.stateMachines.Where(m => m.stateMachine != null))
            {
                Report("subStateMachine", layer.name, inner.stateMachine.name, $"A state machine inside of the layer, with {AllStates(inner.stateMachine).Count()} states.");
            }

            ReportBehaviours(layer.name, "(the layer)", machine.behaviours);
            ReadStates(model, treeUsers);
            foreach (var state in model.States)
            {
                ReadTransitions(model, state.name, state.transitions);
            }

            ReadTransitions(model, Any, machine.anyStateTransitions);
            ReadTransitions(model, Entry, machine.entryTransitions);
        }

        private void ReadStates(LayerModel model, Dictionary<BlendTree, int> treeUsers)
        {
            var layer = model.Layer.name;
            var states = model.Machine!.states.Select(s => s.state).Where(s => s != null).ToList();
            foreach (var state in states)
            {
                if (IsReserved(state.name) || states.Count(s => s.name == state.name) > 1)
                {
                    model.OtherNames.Add(state.name);
                    Report("stateName", layer, state.name, IsReserved(state.name)
                        ? "The description uses this name for a node of the graph."
                        : "Several states have this name.");
                }
                else
                {
                    model.States.Add(state);
                }

                ReportBehaviours(layer, state.name, state.behaviours);
                if (state.motion is BlendTree tree && ObjectionTo(tree, treeUsers[tree]) is var (kind, reason) && kind.Length > 0)
                {
                    _otherTrees.Add(tree);
                    Report(kind, layer, state.name, reason);
                }
            }
        }

        private (string Kind, string Reason) ObjectionTo(BlendTree tree, int users)
        {
            return tree.blendType == BlendTreeType.Direct ? ("directBlendTree", "The blend tree of the state has the type Direct.")
                : tree.children.Any(c => c.motion is BlendTree) ? ("nestedBlendTree", "The blend tree of the state has other blend trees inside.")
                : users > 1 ? ("sharedBlendTree", "Several states use the same blend tree.")
                : AssetDatabase.GetAssetPath(tree) != AssetDatabase.GetAssetPath(Controller) ? ("externalBlendTree", "The blend tree of the state is in another file.")
                : ("", "");
        }

        private void ReportBehaviours(string layer, string name, StateMachineBehaviour[] behaviours)
        {
            if (behaviours.Length > 0)
            {
                var classes = behaviours.Select(b => b == null ? "(missing script)" : b.GetType().Name);
                Report("stateMachineBehaviour", layer, name, $"It has scripts: {string.Join(", ", classes)}.");
            }
        }

        private void ReadTransitions(LayerModel model, string from, IEnumerable<AnimatorTransitionBase> transitions)
        {
            foreach (var transition in transitions.Where(t => t != null))
            {
                var to = transition.isExit ? Exit : transition.destinationState != null ? transition.destinationState.name : null;
                var isNamed = transition.isExit
                    ? from != Any && from != Entry
                    : transition.destinationStateMachine == null && transition.destinationState != null && model.States.Contains(transition.destinationState);
                if (isNamed)
                {
                    model.Transitions.Add(new TransitionModel(from, to!, transition));
                }
                else
                {
                    var target = transition.destinationStateMachine != null ? transition.destinationStateMachine.name : to ?? "?";
                    Report("transition", model.Layer.name, $"{from} -> {target}", "It does not lead to a state that the description can name.");
                }
            }
        }

        private static bool IsReserved(string name)
        {
            return name == Any || name == Entry || name == Exit;
        }

        private void Report(string kind, string? layer, string name, string reason)
        {
            Unsupported.Add(new UnsupportedItem { Kind = kind, Layer = layer, Name = name, Reason = reason });
        }
    }
}
