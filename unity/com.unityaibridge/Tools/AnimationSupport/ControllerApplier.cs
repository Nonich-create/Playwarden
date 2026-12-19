#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Object = UnityEngine.Object;
using ParameterType = UnityEngine.AnimatorControllerParameterType;

namespace UnityAiBridge.Tools
{
    /// <summary>What a description changes in a controller. Fully checked: making it changes nothing.</summary>
    internal sealed class ControllerPlan
    {
        public ControllerPlan(AnimatorController controller)
        {
            Controller = controller;
        }

        public AnimatorController Controller { get; }

        /// <summary>The changes, in the order in which they have to be made.</summary>
        public List<Action> Steps { get; } = new List<Action>();

        /// <summary>The objects that nothing in the controller uses after the steps.</summary>
        public List<Object> Orphans { get; } = new List<Object>();

        public List<ControllerItem> Added { get; } = new List<ControllerItem>();

        public List<ControllerItem> Changed { get; } = new List<ControllerItem>();

        public List<ControllerItem> Removed { get; } = new List<ControllerItem>();

        public List<ControllerItem> Unmatched { get; } = new List<ControllerItem>();

        /// <summary>The new parts of the file, filled while the steps are made.</summary>
        public List<Object> Stored { get; } = new List<Object>();

        /// <summary>Set by the change: Unity has saved the graph but refused to take the removed parts out of the file.</summary>
        public bool IsHalfSaved { get; set; }

        public bool IsEmpty => Steps.Count == 0;
    }

    /// <summary>
    /// Compares a description with a controller and changes only what differs. Parameters, layers and states are matched by name,
    /// transitions by their pair of states and their order in it. Writes the properties of the graph directly: the methods of Unity such as
    /// AddState record Undo, and the whole change is brought back from the copy of the file instead.
    /// </summary>
    internal sealed class ControllerApplier
    {
        private const string KindParameter = "parameter";
        private const string KindLayer = "layer";
        private const string KindState = "state";
        private const string KindTransition = "transition";

        private const float DefaultDuration = 0.25f;
        private const float DefaultExitTime = 1;
        private const int MaxListed = 10;

        // New states go into a grid to the right of the nodes Any and Entry.
        private const int GridColumns = 4;
        private const float GridLeft = 300;
        private const float GridTop = 20;
        private const float GridStepX = 250;
        private const float GridStepY = 70;
        private const float NodeWidth = 210;
        private const float NodeHeight = 50;

        private readonly ToolContext _context;
        private readonly ControllerReader _present;
        private readonly bool _removeMissing;
        private readonly ControllerPlan _plan;
        private readonly Dictionary<string, ParameterType> _parameters = new Dictionary<string, ParameterType>();

        // Parameters that are gone or of another type after the change: whatever stays in the controller must not need them.
        private readonly HashSet<string> _changedParameters = new HashSet<string>();

        // Objects that do not use the parameters they use now, because they get others or go away.
        private readonly HashSet<Object> _rewritten = new HashSet<Object>();

        private ControllerApplier(ToolContext context, ControllerReader present, bool removeMissing)
        {
            _context = context;
            _present = present;
            _removeMissing = removeMissing;
            _plan = new ControllerPlan(present.Controller);
        }

        private AnimatorController Controller => _present.Controller;

        /// <param name="removeMissing">Also take away what the lists of the description do not name. A list that is not given removes nothing.</param>
        /// <exception cref="ToolException">Anything in the description is wrong. Nothing was changed.</exception>
        public static ControllerPlan Plan(ToolContext context, AnimatorController controller, ControllerSpec spec, bool removeMissing)
        {
            var present = new ControllerReader(controller);
            if (removeMissing && present.Unsupported.Count > 0)
            {
                throw ClipBuilder.Invalid(
                    $"'removeMissing' is refused: the controller has parts that the description cannot hold, so they could be lost. They are: "
                    + $"{string.Join("; ", present.Unsupported.Take(MaxListed).Select(u => $"{u.Kind} {(u.Layer == null ? "" : u.Layer + "/")}{u.Name}"))}"
                    + $"{(present.Unsupported.Count > MaxListed ? $"; ... ({present.Unsupported.Count} in all)" : "")}.",
                    "Apply without 'removeMissing'. What is to be removed has to be removed in the Animator window by the user.");
            }

            var applier = new ControllerApplier(context, present, removeMissing);
            applier.PlanParameters(spec.Parameters);
            applier.PlanLayers(spec.Layers);
            applier.CheckKept();
            return applier._plan;
        }

        /// <summary>Makes the changes and saves them. The controller must be an asset already: its parts are stored in its file.</summary>
        public static void Apply(ControllerPlan plan, string path)
        {
            foreach (var step in plan.Steps)
            {
                step();
            }

            EditorUtility.SetDirty(plan.Controller);
            AssetEditTools.Save(plan.Controller, path);
            var orphans = plan.Orphans.Where(AssetDatabase.Contains).ToList();
            if (orphans.Count == 0)
            {
                return;
            }

            // Only now: until the next save of the file Unity does not read again what was taken out of it, so before the first one this could not be taken back.
            foreach (var orphan in orphans)
            {
                AssetDatabase.RemoveObjectFromAsset(orphan);
                Object.DestroyImmediate(orphan, true);
            }

            EditorUtility.SetDirty(plan.Controller);
            AssetDatabase.SaveAssetIfDirty(plan.Controller);
            if (EditorUtility.IsDirty(plan.Controller))
            {
                // The graph is saved and right, and its file has parts that nothing uses until the next save. An undo finds the controller dirty and saves it first.
                plan.IsHalfSaved = true;
                ToolLog.Trace($"{orphans.Count} removed parts of {path} are still in its file: Unity has refused the second save.");
            }
        }

        /// <summary>
        /// Takes back in the memory what a failed <see cref="Apply"/> has not saved: the dispatcher restores only the file,
        /// and Unity does not read a file again that is like it was. An import does not help for the same reason, so the objects are unloaded.
        /// </summary>
        public static void Forget(ControllerPlan plan, string path)
        {
            foreach (var stored in plan.Stored.Where(s => s != null))
            {
                Object.DestroyImmediate(stored, true);
            }

            foreach (var part in AssetDatabase.LoadAllAssetsAtPath(path).Where(p => p != null))
            {
                Resources.UnloadAsset(part);
            }

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        // ----- parameters -----

        private void PlanParameters(List<ParameterSpec>? specs)
        {
            var result = _present.Parameters.ToList();
            var names = new HashSet<string>();
            var differs = false;
            for (var i = 0; specs != null && i < specs.Count; i++)
            {
                var label = $"parameters[{i}]";
                var name = RequireName(specs[i].Name, label, names, KindParameter, n => _present.Parameters.Any(p => p.name == n));
                var type = specs[i].Type == null ? (ParameterType?)null : Parse(ControllerReader.ParameterTypes, specs[i].Type!, label + ".type");
                var index = result.FindIndex(p => p.name == name);
                var old = index < 0 ? null : result[index];
                if (old == null && type == null)
                {
                    throw Wrong($"{label}: the parameter '{name}' is new and needs a 'type'.", Suggest(name, result.Select(p => p.name), "float, int, bool or trigger."));
                }

                var parameter = new AnimatorControllerParameter { name = name, type = type ?? old!.type };
                var fields = new List<string>();
                if (old != null && old.type == parameter.type)
                {
                    parameter.defaultFloat = old.defaultFloat;
                    parameter.defaultInt = old.defaultInt;
                    parameter.defaultBool = old.defaultBool;
                }
                else if (old != null)
                {
                    fields.Add("type");
                    _changedParameters.Add(name);
                }

                SetDefault(parameter, specs[i].Default, label);
                if (old != null && (parameter.defaultFloat != old.defaultFloat || parameter.defaultInt != old.defaultInt || parameter.defaultBool != old.defaultBool)
                    && specs[i].Default != null)
                {
                    fields.Add("default");
                }

                if (old == null)
                {
                    result.Add(parameter);
                    _plan.Added.Add(Item(KindParameter, null, name));
                }
                else if (fields.Count > 0)
                {
                    result[index] = parameter;
                    _plan.Changed.Add(Item(KindParameter, null, name, fields));
                }

                differs |= old == null || fields.Count > 0;
            }

            foreach (var missing in _present.Parameters.Where(p => !names.Contains(p.name)))
            {
                var isRemoved = _removeMissing && specs != null;
                (isRemoved ? _plan.Removed : _plan.Unmatched).Add(Item(KindParameter, null, missing.name));
                if (isRemoved)
                {
                    result.Remove(missing);
                    _changedParameters.Add(missing.name);
                    differs = true;
                }
            }

            foreach (var parameter in result)
            {
                _parameters[parameter.name] = parameter.type;
            }

            if (differs)
            {
                _plan.Steps.Add(() => Controller.parameters = result.ToArray());
            }
        }

        private static void SetDefault(AnimatorControllerParameter parameter, JToken? value, string label)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return;
            }

            var isNumber = value.Type == JTokenType.Integer || value.Type == JTokenType.Float;
            var number = isNumber ? (double)value : 0;
            switch (parameter.type)
            {
                case ParameterType.Float when isNumber && IsFinite((float)number):
                    parameter.defaultFloat = (float)number;
                    return;
                case ParameterType.Int when isNumber && number % 1 == 0 && number >= int.MinValue && number <= int.MaxValue:
                    parameter.defaultInt = (int)number;
                    return;
                case ParameterType.Bool when value.Type == JTokenType.Boolean:
                    parameter.defaultBool = (bool)value;
                    return;
                case ParameterType.Trigger:
                    throw Wrong($"{label}: the trigger '{parameter.name}' cannot have a 'default': it is never set at the start.", "Leave it out, or use a bool.");
                default:
                    throw Wrong(
                        $"{label}.default: '{value}' is not a value for the {ControllerReader.NameOf(ControllerReader.ParameterTypes, parameter.type)} parameter '{parameter.name}'.",
                        "Give a number for a float, a whole number for an int, true or false for a bool.");
            }
        }

        // ----- layers -----

        private void PlanLayers(List<LayerSpec>? specs)
        {
            var result = _present.LayerData.ToList();
            var names = new HashSet<string>();
            var layers = new List<(LayerSpec Spec, LayerNode Node, string Label)>();
            var differs = false;
            for (var i = 0; specs != null && i < specs.Count; i++)
            {
                var label = $"layers[{i}]";
                var name = RequireName(specs[i].Name, label, names, KindLayer, n => _present.Layers.Any(l => l.Layer.name == n));
                var model = _present.Layers.FirstOrDefault(l => l.Layer.name == name);
                // The array goes back to Unity as a whole, so its elements may be changed in the steps.
                var data = model?.Layer ?? new AnimatorControllerLayer { name = name, defaultWeight = 1 };
                var fields = PlanLayerData(specs[i], data, label);
                if (model == null)
                {
                    result.Add(data);
                    _plan.Added.Add(Item(KindLayer, null, name));
                }
                else if (fields.Count > 0)
                {
                    _plan.Changed.Add(Item(KindLayer, null, name, fields));
                }

                differs |= model == null || fields.Count > 0;
                layers.Add((specs[i], new LayerNode(name, model), label));
            }

            foreach (var missing in _present.Layers.Where(l => !names.Contains(l.Layer.name)))
            {
                var isRemoved = _removeMissing && specs != null;
                (isRemoved ? _plan.Removed : _plan.Unmatched).Add(Item(KindLayer, null, missing.Layer.name));
                if (isRemoved)
                {
                    result.Remove(missing.Layer);
                    missing.States.ForEach(s => Discard(s));
                    Discard(missing.Transitions.Select(t => t.Value));
                    _rewritten.Add(missing.Machine!);
                    _plan.Orphans.Add(missing.Machine!);
                    differs = true;
                }
            }

            if (result.Count == 0)
            {
                throw Wrong("The controller would have no layer.", "Give at least one in 'layers', such as {\"name\": \"Base Layer\", \"states\": [...]}.");
            }

            foreach (var (spec, node, label) in layers)
            {
                if (node.Model == null)
                {
                    var data = result.First(l => l.name == node.Name);
                    _plan.Steps.Add(() =>
                    {
                        node.Machine = Store(new AnimatorStateMachine { name = node.Name });
                        data.stateMachine = node.Machine;
                    });
                }

                PlanGraph(spec, node, label);
            }

            if (differs)
            {
                _plan.Steps.Add(() => Controller.layers = result.ToArray());
            }
        }

        // Writes into the copy of the layer, which is not in the controller until the last step.
        private List<string> PlanLayerData(LayerSpec spec, AnimatorControllerLayer data, string label)
        {
            var fields = new List<string>();
            if (spec.Weight is { } weight && weight != data.defaultWeight)
            {
                if (!IsFinite(weight) || weight < 0 || weight > 1)
                {
                    throw Wrong($"{label}.weight must be from 0 to 1, got {Format(weight)}.");
                }

                data.defaultWeight = weight;
                fields.Add("weight");
            }

            if (spec.Blending != null && Parse(ControllerReader.Blendings, spec.Blending, label + ".blending") is var blending && blending != data.blendingMode)
            {
                data.blendingMode = blending;
                fields.Add("blending");
            }

            if (spec.Mask != null)
            {
                var mask = spec.Mask.Trim().Length == 0 ? null 
                    : IsReferenceTo(data.avatarMask, spec.Mask) ? data.avatarMask
                    : (AvatarMask)ResolveAsset(spec.Mask, typeof(AvatarMask), label + ".mask");
                if (mask != data.avatarMask)
                {
                    data.avatarMask = mask;
                    fields.Add("mask");
                }
            }

            return fields;
        }

        private void PlanGraph(LayerSpec spec, LayerNode node, string label)
        {
            if (node.Model != null && node.Model.Machine == null)
            {
                if (spec.States?.Count > 0 || spec.Transitions?.Count > 0)
                {
                    throw Wrong(
                        $"{label}: the layer '{node.Name}' takes its states from another layer, so its states and transitions cannot be described.",
                        "Leave out 'states' and 'transitions' of this layer.");
                }

                return;
            }

            PlanStates(spec, node, label);
            PlanTransitions(spec, node, label);
        }

        // ----- states -----

        private void PlanStates(LayerSpec spec, LayerNode layer, string label)
        {
            var model = layer.Model;
            foreach (var state in model?.States ?? new List<AnimatorState>())
            {
                layer.States[state.name] = new StateNode(state.name, state);
            }

            var names = new HashSet<string>();
            var fresh = new List<StateNode>();
            var described = new List<(StateSpec Spec, StateNode Node)>();
            for (var i = 0; spec.States != null && i < spec.States.Count; i++)
            {
                var itsLabel = $"{label}.states[{i}]";
                var name = RequireName(spec.States[i].Name, itsLabel, names, KindState, layer.States.ContainsKey);
                if (model != null && model.OtherNames.Contains(name))
                {
                    throw Wrong(
                        $"{itsLabel}: the name '{name}' in the layer '{layer.Name}' does not lead to one state: several have it, or it is the name of a node of the graph.",
                        "Leave this state out. The user can rename it in the Animator window.");
                }

                if (name == ControllerReader.Any || name == ControllerReader.Entry || name == ControllerReader.Exit)
                {
                    throw Wrong($"{itsLabel}: a state cannot be named '{name}': a transition uses this name for a node of the graph.", "Choose another name.");
                }

                if (!layer.States.TryGetValue(name, out var node))
                {
                    if (name.IndexOf('.') >= 0)
                    {
                        throw Wrong($"{itsLabel}: the name '{name}' has a dot, so Animator.Play and IsName would not find the state.", "Choose a name without a dot.");
                    }

                    node = new StateNode(name, null);
                    layer.States[name] = node;
                    fresh.Add(node);
                    _plan.Added.Add(Item(KindState, layer.Name, name));
                    // First of all the states, so that the rest has something to work with.
                    _plan.Steps.Add(() => node.State = Store(new AnimatorState { name = name }));
                }

                PlanState(spec.States[i], node, layer, itsLabel);
                described.Add((spec.States[i], node));
            }

            var removed = new List<StateNode>();
            foreach (var missing in layer.States.Values.Where(s => !names.Contains(s.Name)).ToList())
            {
                var isRemoved = _removeMissing && spec.States != null;
                (isRemoved ? _plan.Removed : _plan.Unmatched).Add(Item(KindState, layer.Name, missing.Name));
                if (isRemoved)
                {
                    layer.States.Remove(missing.Name);
                    removed.Add(missing);
                    Discard(missing.State!);
                }
            }

            if (fresh.Count > 0 || removed.Count > 0)
            {
                var kept = (model?.Machine!.states ?? Array.Empty<ChildAnimatorState>()).Where(s => removed.All(r => r.State != s.state)).ToList();
                var places = FreePlaces(model?.Machine, kept).Take(fresh.Count).ToList();
                _plan.Steps.Add(() => Touch(layer.Machine!).states = kept
                    .Concat(fresh.Select((s, i) => new ChildAnimatorState { state = s.State, position = places[i] })).ToArray());
            }

            PlanDefault(layer, described, label);
        }

        private void PlanState(StateSpec spec, StateNode node, LayerNode layer, string label)
        {
            var state = node.State;
            var fields = new List<string>();
            if (spec.Speed is { } speed)
            {
                if (!IsFinite(speed))
                {
                    throw Wrong($"{label}.speed must be a number, got {Format(speed)}.");
                }

                if (speed != (state == null ? 1 : state.speed))
                {
                    fields.Add("speed");
                    _plan.Steps.Add(() => Touch(node.State!).speed = speed);
                }
            }

            if (spec.Motion != null && spec.BlendTree != null)
            {
                throw Wrong($"{label}: the state '{node.Name}' has both 'motion' and 'blendTree'.", "Give one of them.");
            }

            if (spec.Motion != null || spec.BlendTree != null)
            {
                var present = state == null ? null : state.motion;
                if (_present.IsOther(present))
                {
                    throw Wrong(
                        $"{label}: the state '{node.Name}' has a blend tree that the description cannot hold, so it is not replaced.",
                        "Leave out 'motion' and 'blendTree'. get_animator_controller tells in 'unsupported' what the tree is.");
                }

                var tree = present as BlendTree;
                if (spec.BlendTree != null)
                {
                    if (PlanTree(spec.BlendTree, tree, node, label + ".blendTree"))
                    {
                        fields.Add("blendTree");
                    }
                }
                else
                {
                    var motion = IsReferenceTo(present, spec.Motion!) ? present : ResolveMotion(spec.Motion!, label + ".motion");
                    if (motion != present || tree != null)
                    {
                        fields.Add("motion");
                        _plan.Steps.Add(() => Touch(node.State!).motion = motion);
                        if (tree != null)
                        {
                            Discard(tree);
                        }
                    }
                }
            }

            if (state != null && fields.Count > 0)
            {
                _plan.Changed.Add(Item(KindState, layer.Name, node.Name, fields));
            }
        }

        private void PlanDefault(LayerNode layer, List<(StateSpec Spec, StateNode Node)> described, string label)
        {
            var wanted = described.Where(d => d.Spec.IsDefault == true).Select(d => d.Node).ToList();
            if (wanted.Count > 1)
            {
                throw Wrong($"{label}: several states are marked with 'isDefault': {string.Join(", ", wanted.Select(w => w.Name))}.", "A layer starts in one state. Mark one.");
            }

            var machine = layer.Model?.Machine;
            var present = machine == null ? null : machine.defaultState;
            var isRemoved = present != null && layer.Model!.States.Contains(present) && !layer.States.ContainsKey(present.name);
            var target = wanted.FirstOrDefault();
            if (target == null && (present == null || isRemoved))
            {
                target = described.Select(d => d.Node).FirstOrDefault() ?? layer.States.Values.FirstOrDefault();
            }

            var final = target?.Name ?? (present == null ? null : present.name);
            if (described.Any(d => d.Spec.IsDefault == false && d.Node.Name == final && (target != null || d.Node.State == present)))
            {
                throw Wrong($"{label}: the layer starts in the state '{final}', but its 'isDefault' is false.", "Set 'isDefault' to true for the state to start in.");
            }

            if (target == null || (target.State != null && target.State == present))
            {
                return;
            }

            if (layer.Model != null)
            {
                _plan.Changed.Add(Item(KindLayer, null, layer.Name, new List<string> { "defaultState" }));
            }

            _plan.Steps.Add(() => Touch(layer.Machine!).defaultState = target.State);
        }

        // The places of the grid where no node is, from the top left one on.
        private static IEnumerable<Vector3> FreePlaces(AnimatorStateMachine? machine, IEnumerable<ChildAnimatorState> states)
        {
            var taken = states.Select(s => s.position).ToList();
            if (machine != null)
            {
                taken.AddRange(machine.stateMachines.Select(m => m.position));
                taken.AddRange(new[] { machine.anyStatePosition, machine.entryPosition, machine.exitPosition });
            }
            else
            {
                // Where Unity puts them in a new graph.
                taken.AddRange(new[] { new Vector3(50, 20), new Vector3(50, 120), new Vector3(800, 120) });
            }

            for (var cell = 0; ; cell++)
            {
                var place = new Vector3(GridLeft + cell % GridColumns * GridStepX, GridTop + cell / GridColumns * GridStepY);
                if (taken.All(t => Math.Abs(t.x - place.x) >= NodeWidth || Math.Abs(t.y - place.y) >= NodeHeight))
                {
                    yield return place;
                }
            }
        }

        // ----- blend trees -----

        // False when the tree is like that already.
        private bool PlanTree(BlendTreeSpec spec, BlendTree? tree, StateNode node, string label)
        {
            if (tree == null && (spec.Type == null || spec.Parameters == null || spec.Children == null))
            {
                throw Wrong($"{label}: the blend tree of the state '{node.Name}' is new and needs 'type', 'parameters' and 'children'.");
            }

            var type = spec.Type == null ? tree!.blendType : Parse(ControllerReader.TreeTypes, spec.Type, label + ".type");
            var is2D = ControllerReader.Is2D(type);
            var typeName = ControllerReader.NameOf(ControllerReader.TreeTypes, type);
            var switches = tree != null && ControllerReader.Is2D(tree.blendType) != is2D;
            if (switches && (spec.Parameters == null || spec.Children == null))
            {
                throw Wrong(
                    $"{label}: the type {typeName} needs {(is2D ? "two parameters and a 'position' of each child" : "one parameter and a 'threshold' of each child")}, and the tree has the others.",
                    "Give 'parameters' and 'children' together with the new 'type'.");
            }

            var present = tree == null || switches ? null : ControllerReader.ParametersOf(tree);
            var parameters = spec.Parameters ?? present!;
            if (parameters.Count != (is2D ? 2 : 1))
            {
                throw Wrong($"{label}: the type {typeName} needs {(is2D ? "two parameters" : "one parameter")}, got {parameters.Count}.");
            }

            var newParameters = present == null || !present.SequenceEqual(parameters);
            if (newParameters)
            {
                parameters.ForEach(p => RequireParameter(p, label + ".parameters", "a blend tree", t => t == ParameterType.Float, "a float"));
            }

            var children = spec.Children == null ? null : PlanChildren(spec.Children, switches ? null : tree, is2D, typeName, label);
            if (tree != null && type == tree.blendType && !newParameters && children == null)
            {
                return false;
            }

            if (tree != null && newParameters)
            {
                _rewritten.Add(tree);
            }

            _plan.Steps.Add(() =>
            {
                var target = tree != null ? Touch(tree) : Store(new BlendTree { name = node.Name });
                target.blendType = type;
                target.blendParameter = parameters[0];
                if (is2D)
                {
                    target.blendParameterY = parameters[1];
                }

                if (children != null)
                {
                    // Otherwise Unity spreads the thresholds evenly and the given ones are lost.
                    target.useAutomaticThresholds = false;
                    target.children = children;
                }

                if (tree == null)
                {
                    Touch(node.State!).motion = target;
                }
            });
            return true;
        }

        // Null when the tree has exactly these children.
        private ChildMotion[]? PlanChildren(List<BlendChildSpec> specs, BlendTree? tree, bool is2D, string typeName, string label)
        {
            if (specs.Count == 0 && (tree == null || tree.children.Length > 0))
            {
                throw Wrong($"{label}.children is empty.", "A blend tree needs at least one motion. A state without a motion has an empty 'motion' instead of a tree.");
            }

            var present = tree == null ? new List<ChildMotion>() : tree.children.ToList();
            var motions = new List<Motion?>();
            for (var i = 0; i < specs.Count; i++)
            {
                var itsLabel = $"{label}.children[{i}]";
                var spec = specs[i];
                if (is2D ? spec.Position == null || spec.Threshold != null : spec.Threshold == null || spec.Position != null)
                {
                    throw Wrong($"{itsLabel}: a child of a blend tree {typeName} needs {(is2D ? "a 'position' {x, y} and no 'threshold'" : "a 'threshold' and no 'position'")}.");
                }

                if (!IsFinite(spec.Threshold ?? 0) || !IsFinite((spec.Position ?? Vector2.zero).x) || !IsFinite((spec.Position ?? Vector2.zero).y))
                {
                    throw Wrong($"{itsLabel}: the place of the motion must be a number.");
                }

                var same = present.FindIndex(c => IsReferenceTo(c.motion, spec.Motion));
                motions.Add(same >= 0 ? present[same].motion : ResolveMotion(spec.Motion, itsLabel + ".motion"));
            }

            bool IsAt(ChildMotion child, int i) => is2D ? child.position.Equals(specs[i].Position!.Value) : child.threshold == specs[i].Threshold!.Value;

            // What the description does not show, such as a mirrored motion or its speed, stays with the motion, and with the place when that gets another motion.
            var unused = present.ToList();
            var olds = new ChildMotion?[specs.Count];
            foreach (var fits in new Func<ChildMotion, int, bool>[] { (c, i) => c.motion == motions[i] && IsAt(c, i), (c, i) => c.motion == motions[i], IsAt })
            {
                for (var i = 0; i < specs.Count; i++)
                {
                    var index = olds[i] != null ? -1 : unused.FindIndex(c => fits(c, i));
                    if (index >= 0)
                    {
                        olds[i] = unused[index];
                        unused.RemoveAt(index);
                    }
                }
            }

            var result = new List<ChildMotion>();
            for (var i = 0; i < specs.Count; i++)
            {
                var child = olds[i] ?? new ChildMotion { timeScale = 1, directBlendParameter = "Blend" };
                child.motion = motions[i];
                if (is2D)
                {
                    child.position = specs[i].Position!.Value;
                }
                else
                {
                    child.threshold = specs[i].Threshold!.Value;
                }

                result.Add(child);
            }

            bool IsPresent(IReadOnlyCollection<ChildMotion> wanted) => present.Count == wanted.Count
                && present.Zip(wanted, (a, b) => a.motion == b.motion && (is2D ? a.position.Equals(b.position) : a.threshold == b.threshold)).All(same => same);
            if (tree != null && IsPresent(result))
            {
                return null;
            }

            if (is2D)
            {
                var twin = result.GroupBy(c => c.position).FirstOrDefault(g => g.Count() > 1);
                return twin == null ? result.ToArray()
                    : throw Wrong($"{label}: several children have the position ({Format(twin.Key.x)}, {Format(twin.Key.y)}).", "Every motion needs a place of its own.");
            }

            // Unity takes the neighbours in the list for the neighbours on the axis.
            var sorted = result.OrderBy(c => c.threshold).ToArray();
            for (var i = 1; i < sorted.Length; i++)
            {
                if (sorted[i].threshold == sorted[i - 1].threshold)
                {
                    throw Wrong($"{label}: several children have the threshold {Format(sorted[i].threshold)}.", "Every motion needs a threshold of its own.");
                }
            }

            return tree != null && IsPresent(sorted) ? null : sorted;
        }

        // ----- transitions -----

        private void PlanTransitions(LayerSpec spec, LayerNode layer, string label)
        {
            var present = layer.Model?.Transitions ?? new List<TransitionModel>();
            var wanted = new List<TransitionNode>();
            for (var i = 0; spec.Transitions != null && i < spec.Transitions.Count; i++)
            {
                var itsLabel = $"{label}.transitions[{i}]";
                var from = spec.Transitions[i].From;
                var to = spec.Transitions[i].To;
                CheckEnds(from, to, layer, itsLabel);
                var number = wanted.Count(w => w.From == from && w.To == to);
                var node = new TransitionNode(from, to, number, present.Where(t => t.From == from && t.To == to).Skip(number).FirstOrDefault()?.Value);
                wanted.Add(node);
                PlanTransition(spec.Transitions[i], node, layer, itsLabel);
            }

            foreach (var missing in present.Where(t => wanted.All(w => w.Value != t.Value)))
            {
                var number = present.Where(t => t.From == missing.From && t.To == missing.To).TakeWhile(t => t != missing).Count();
                var item = Item(KindTransition, layer.Name, NameOf(missing.From, missing.To, number));
                if ((_removeMissing && spec.Transitions != null) || IsGone(layer, missing.From) || IsGone(layer, missing.To))
                {
                    _plan.Removed.Add(item);
                    Discard(new[] { missing.Value });
                }
                else
                {
                    _plan.Unmatched.Add(item);
                }
            }

            var sources = present.Select(t => t.From).Concat(wanted.Select(w => w.From)).Distinct().Where(s => !IsGone(layer, s)).ToList();
            foreach (var source in sources)
            {
                PlanOrder(source, wanted.Where(w => w.From == source).ToList(), layer);
            }
        }

        private static bool IsGone(LayerNode layer, string end)
        {
            return end != ControllerReader.Any && end != ControllerReader.Entry && end != ControllerReader.Exit && !layer.States.ContainsKey(end);
        }

        // The described ones that are there share their places in the order of the description, and the rest keeps its places. A new one goes
        // right before the next described one, so it does not push back one that it was not compared with; without a next one it goes to the end.
        private void PlanOrder(string source, List<TransitionNode> wanted, LayerNode layer)
        {
            var full = ArrayOf(layer, source);
            var queue = new Queue<TransitionNode>(wanted.Where(w => w.Value != null));
            var result = new List<TransitionNode>();
            foreach (var value in full.Where(v => !_rewritten.Contains(v) || wanted.Any(w => w.Value == v)))
            {
                result.Add(wanted.Any(w => w.Value == value) ? queue.Dequeue() : new TransitionNode(source, "", 0, value));
            }

            for (var i = 0; i < wanted.Count; i++)
            {
                if (wanted[i].Value == null)
                {
                    var next = wanted.Skip(i + 1).FirstOrDefault(w => w.Value != null);
                    result.Insert(next == null ? result.Count : result.IndexOf(next), wanted[i]);
                }
            }

            if (result.Select(r => r.Value).SequenceEqual(full))
            {
                return;
            }

            var kept = result.Where(r => r.Value != null).Select(r => r.Value).ToList();
            if (!kept.SequenceEqual(full.Where(kept.Contains)))
            {
                _plan.Changed.Add(Item(KindState, layer.Name, source, new List<string> { "transitionOrder" }));
            }

            _plan.Steps.Add(() =>
            {
                var values = result.Select(r => r.Value).ToArray();
                switch (source)
                {
                    case ControllerReader.Any:
                        Touch(layer.Machine!).anyStateTransitions = values.Cast<AnimatorStateTransition>().ToArray();
                        break;
                    case ControllerReader.Entry:
                        Touch(layer.Machine!).entryTransitions = values.Cast<AnimatorTransition>().ToArray();
                        break;
                    default:
                        Touch(layer.States[source].State!).transitions = values.Cast<AnimatorStateTransition>().ToArray();
                        break;
                }
            });
        }

        private static AnimatorTransitionBase[] ArrayOf(LayerNode layer, string source)
        {
            var machine = layer.Model?.Machine;
            switch (source)
            {
                case ControllerReader.Any:
                    return machine == null ? Array.Empty<AnimatorTransitionBase>() : machine.anyStateTransitions.ToArray<AnimatorTransitionBase>();
                case ControllerReader.Entry:
                    return machine == null ? Array.Empty<AnimatorTransitionBase>() : machine.entryTransitions.ToArray<AnimatorTransitionBase>();
                default:
                    var state = layer.States[source].State;
                    return state == null ? Array.Empty<AnimatorTransitionBase>() : state.transitions.ToArray<AnimatorTransitionBase>();
            }
        }

        private static void CheckEnds(string from, string to, LayerNode layer, string label)
        {
            if (from == ControllerReader.Exit || to == ControllerReader.Any || to == ControllerReader.Entry)
            {
                throw Wrong($"{label}: there is no transition '{from} -> {to}': from Exit, to Any and to Entry nothing leads.", "'from' is a state, Any or Entry; 'to' is a state or Exit.");
            }

            if (to == ControllerReader.Exit && (from == ControllerReader.Any || from == ControllerReader.Entry))
            {
                throw Wrong($"{label}: a transition from {from} must lead to a state, not to Exit.");
            }

            foreach (var (end, field) in new[] { (from, "from"), (to, "to") })
            {
                if (IsGone(layer, end))
                {
                    var known = layer.States.Keys.Concat(field == "from" ? new[] { ControllerReader.Any, ControllerReader.Entry } : new[] { ControllerReader.Exit }).ToList();
                    throw Wrong(
                        $"{label}.{field}: the layer '{layer.Name}' has no state '{end}'.",
                        Suggest(end, known, $"Its states are: {string.Join(", ", known.Take(MaxListed))}{(known.Count > MaxListed ? ", ..." : "")}. Add a new one to 'states'."));
                }
            }
        }

        private void PlanTransition(TransitionSpec spec, TransitionNode node, LayerNode layer, string label)
        {
            var present = node.Value as AnimatorStateTransition;
            var isEntry = node.From == ControllerReader.Entry;
            if (isEntry && (spec.HasExitTime != null || spec.ExitTime != null || spec.Duration != null || spec.FixedDuration != null))
            {
                throw Wrong(
                    $"{label}: a transition from Entry chooses the first state at once, so it has only 'conditions'.",
                    "Leave out 'hasExitTime', 'exitTime', 'duration' and 'fixedDuration'.");
            }

            if (spec.CanTransitionToSelf != null && node.From != ControllerReader.Any)
            {
                throw Wrong($"{label}: 'canTransitionToSelf' is only for transitions from Any.", "Leave it out. A transition from a state to itself is described with the same 'from' and 'to'.");
            }

            foreach (var (value, old, field) in new[] { (spec.ExitTime, present?.exitTime, "exitTime"), (spec.Duration, present?.duration, "duration") })
            {
                if (value is { } number && number != old && (!IsFinite(number) || number < 0))
                {
                    throw Wrong($"{label}.{field} must not be negative, got {Format(number)}.");
                }
            }

            var fields = new List<string>();
            var conditions = spec.Conditions == null ? null : PlanConditions(spec.Conditions, node.Value, label);
            if (conditions != null)
            {
                fields.Add("conditions");
                if (node.Value != null)
                {
                    _rewritten.Add(node.Value);
                }
            }

            var hasExitTime = spec.HasExitTime ?? (present != null && present.hasExitTime);
            var exitTime = spec.ExitTime ?? (present != null && present.hasExitTime ? present.exitTime : DefaultExitTime);
            var duration = spec.Duration ?? (present != null ? present.duration : DefaultDuration);
            var isFixed = spec.FixedDuration ?? (present == null || present.hasFixedDuration);
            var toSelf = spec.CanTransitionToSelf ?? (present != null && present.canTransitionToSelf);
            if (spec.ExitTime != null && !hasExitTime)
            {
                throw Wrong($"{label}: 'exitTime' does nothing while 'hasExitTime' is false.", "Set 'hasExitTime' to true, or leave out 'exitTime'.");
            }

            if (present != null)
            {
                AddIf(fields, "hasExitTime", hasExitTime != present.hasExitTime);
                AddIf(fields, "exitTime", hasExitTime && exitTime != present.exitTime);
                AddIf(fields, "duration", duration != present.duration);
                AddIf(fields, "fixedDuration", isFixed != present.hasFixedDuration);
                AddIf(fields, "canTransitionToSelf", toSelf != present.canTransitionToSelf);
            }

            var count = conditions?.Length ?? (node.Value == null ? 0 : node.Value.conditions.Length);
            if (!isEntry && count == 0 && !hasExitTime && (node.Value == null || fields.Count > 0))
            {
                throw Wrong(
                    $"{label}: the transition {NameOf(node.From, node.To, node.Number)} has neither conditions nor an exit time, and Unity never takes such a transition.",
                    "Give 'conditions', or 'hasExitTime': true to go on when the motion has played.");
            }

            var name = NameOf(node.From, node.To, node.Number);
            if (node.Value != null && fields.Count == 0)
            {
                return;
            }

            if (node.Value == null)
            {
                _plan.Added.Add(Item(KindTransition, layer.Name, name));
            }
            else
            {
                _plan.Changed.Add(Item(KindTransition, layer.Name, name, fields));
            }

            _plan.Steps.Add(() =>
            {
                var target = node.Value;
                if (target == null)
                {
                    target = isEntry ? Store<AnimatorTransitionBase>(new AnimatorTransition()) : Store<AnimatorTransitionBase>(new AnimatorStateTransition());
                    node.Value = target;
                    target.isExit = node.To == ControllerReader.Exit;
                    target.destinationState = target.isExit ? null : layer.States[node.To].State;
                }

                Touch(target);
                if (conditions != null)
                {
                    target.conditions = conditions;
                }

                if (target is AnimatorStateTransition transition)
                {
                    transition.hasExitTime = hasExitTime;
                    if (hasExitTime)
                    {
                        transition.exitTime = exitTime;
                    }

                    transition.hasFixedDuration = isFixed;
                    transition.duration = duration;
                    transition.canTransitionToSelf = node.From != ControllerReader.Any || toSelf;
                }
            });
        }

        // Null when the transition has exactly these conditions.
        private AnimatorCondition[]? PlanConditions(List<ConditionSpec> specs, AnimatorTransitionBase? transition, string label)
        {
            var result = new AnimatorCondition[specs.Count];
            for (var i = 0; i < specs.Count; i++)
            {
                var itsLabel = $"{label}.conditions[{i}]";
                var mode = Parse(ControllerReader.Operators, specs[i].Op, itsLabel + ".op");
                var isSwitch = mode == AnimatorConditionMode.If || mode == AnimatorConditionMode.IfNot;
                if (isSwitch != (specs[i].Value == null))
                {
                    throw isSwitch
                        ? Wrong($"{itsLabel}: '{specs[i].Op}' has no 'value'.", "Use 'if' for true and 'ifNot' for false.")
                        : Wrong($"{itsLabel}: '{specs[i].Op}' needs a 'value' to compare '{specs[i].Parameter}' with.");
                }

                if (!IsFinite(specs[i].Value ?? 0))
                {
                    throw Wrong($"{itsLabel}.value must be a number.");
                }

                result[i] = new AnimatorCondition { parameter = specs[i].Parameter, mode = mode, threshold = specs[i].Value ?? 0 };
            }

            if (transition != null && transition.conditions is var present && present.Length == result.Length
                && present.Zip(result, (a, b) => a.parameter == b.parameter && a.mode == b.mode && (IsSwitch(a.mode) || a.threshold == b.threshold)).All(same => same))
            {
                return null;
            }

            for (var i = 0; i < result.Length; i++)
            {
                var itsLabel = $"{label}.conditions[{i}]";
                var condition = result[i];
                var op = ControllerReader.NameOf(ControllerReader.Operators, condition.mode);
                RequireParameter(condition.parameter, itsLabel + ".parameter", $"the operator '{op}'", t => Fits(condition.mode, t), NeedOf(condition.mode));
                if (_parameters[condition.parameter] == ParameterType.Int && condition.threshold % 1 != 0)
                {
                    throw Wrong($"{itsLabel}.value: '{condition.parameter}' is an int and is compared with a whole number, got {Format(condition.threshold)}.");
                }
            }

            return result;
        }

        private static bool IsSwitch(AnimatorConditionMode mode)
        {
            return mode == AnimatorConditionMode.If || mode == AnimatorConditionMode.IfNot;
        }

        private static bool Fits(AnimatorConditionMode mode, ParameterType type)
        {
            return mode switch
            {
                AnimatorConditionMode.If => type == ParameterType.Bool || type == ParameterType.Trigger,
                AnimatorConditionMode.IfNot => type == ParameterType.Bool || type == ParameterType.Trigger,
                AnimatorConditionMode.Greater => type == ParameterType.Float || type == ParameterType.Int,
                AnimatorConditionMode.Less => type == ParameterType.Float || type == ParameterType.Int,
                _ => type == ParameterType.Int
            };
        }

        private static string NeedOf(AnimatorConditionMode mode)
        {
            return IsSwitch(mode) ? "a bool or a trigger"
                : mode == AnimatorConditionMode.Greater || mode == AnimatorConditionMode.Less ? "a float or an int"
                : "an int";
        }

        private void RequireParameter(string name, string label, string user, Func<ParameterType, bool> fits, string need)
        {
            if (!_parameters.TryGetValue(name, out var type))
            {
                throw Wrong(
                    $"{label}: the controller has no parameter '{name}'.",
                    Suggest(name, _parameters.Keys, _parameters.Count == 0
                        ? "It has none. Add it to 'parameters'."
                        : $"It has: {string.Join(", ", _parameters.Keys.Take(MaxListed))}{(_parameters.Count > MaxListed ? ", ..." : "")}. Add a new one to 'parameters'."));
            }

            if (!fits(type))
            {
                throw Wrong($"{label}: '{name}' has the type {ControllerReader.NameOf(ControllerReader.ParameterTypes, type)}, but {user} needs {need}.",
                    need == "an int" ? "Compare a float with greater or less, and a bool with if or ifNot." : null);
            }
        }

        // ----- what stays -----

        // A parameter that goes away or gets another type breaks whatever still uses it, and Unity says so only when the game runs.
        private void CheckKept()
        {
            if (_changedParameters.Count == 0)
            {
                return;
            }

            foreach (var layer in _present.LayerData.Where(l => l.stateMachine != null && !_rewritten.Contains(l.stateMachine)))
            {
                foreach (var machine in ControllerReader.AllMachines(layer.stateMachine))
                {
                    var own = machine.anyStateTransitions.Concat<AnimatorTransitionBase>(machine.entryTransitions)
                        .Concat(machine.stateMachines.Where(m => m.stateMachine != null).SelectMany(m => machine.GetStateMachineTransitions(m.stateMachine)));
                    CheckKept(own, $"a transition in '{layer.name}'");
                    foreach (var state in machine.states.Select(s => s.state).Where(s => s != null && !_rewritten.Contains(s)))
                    {
                        CheckKept(state.transitions, $"a transition from the state '{state.name}' in '{layer.name}'");
                        CheckKept(state.motion as BlendTree, $"the blend tree of the state '{state.name}' in '{layer.name}'");
                        foreach (var (active, parameter, type) in new[]
                                 {
                                     (state.speedParameterActive, state.speedParameter, ParameterType.Float),
                                     (state.timeParameterActive, state.timeParameter, ParameterType.Float),
                                     (state.cycleOffsetParameterActive, state.cycleOffsetParameter, ParameterType.Float),
                                     (state.mirrorParameterActive, state.mirrorParameter, ParameterType.Bool)
                                 })
                        {
                            if (active)
                            {
                                CheckKept(parameter, t => t == type, $"the settings of the state '{state.name}' in '{layer.name}'");
                            }
                        }
                    }
                }
            }
        }

        private void CheckKept(IEnumerable<AnimatorTransitionBase> transitions, string user)
        {
            foreach (var condition in transitions.Where(t => t != null && !_rewritten.Contains(t)).SelectMany(t => t.conditions))
            {
                CheckKept(condition.parameter, t => Fits(condition.mode, t), user);
            }
        }

        private void CheckKept(BlendTree? tree, string user)
        {
            if (tree == null || _rewritten.Contains(tree))
            {
                return;
            }

            foreach (var child in tree.children)
            {
                if (tree.blendType == BlendTreeType.Direct)
                {
                    CheckKept(child.directBlendParameter, t => t == ParameterType.Float, user);
                }

                CheckKept(child.motion as BlendTree, user);
            }

            if (tree.blendType != BlendTreeType.Direct)
            {
                ControllerReader.ParametersOf(tree).ForEach(p => CheckKept(p, t => t == ParameterType.Float, user));
            }
        }

        private void CheckKept(string parameter, Func<ParameterType, bool> fits, string user)
        {
            if (!_changedParameters.Contains(parameter))
            {
                return;
            }

            var isThere = _parameters.TryGetValue(parameter, out var type);
            if (!isThere || !fits(type))
            {
                throw Wrong(
                    $"The parameter '{parameter}' {(isThere ? $"would become a {ControllerReader.NameOf(ControllerReader.ParameterTypes, type)}" : "would be removed")}, "
                    + $"but {user} still uses it and would stop working.",
                    isThere ? "Describe that part with the new conditions or parameters in the same call." : "Name the parameter in 'parameters', or change that part in the same call.");
            }
        }

        // ----- helpers -----

        private void Discard(AnimatorState state)
        {
            _rewritten.Add(state);
            _plan.Orphans.Add(state);
            if (state.motion is BlendTree tree)
            {
                Discard(tree);
            }
        }

        private void Discard(BlendTree tree)
        {
            _rewritten.Add(tree);
            _plan.Orphans.Add(tree);
        }

        private void Discard(IEnumerable<AnimatorTransitionBase> transitions)
        {
            foreach (var transition in transitions)
            {
                _rewritten.Add(transition);
                _plan.Orphans.Add(transition);
            }
        }

        // Without this the object is lost when the project is closed.
        private T Store<T>(T value)
            where T : Object
        {
            value.hideFlags = HideFlags.HideInHierarchy;
            AssetDatabase.AddObjectToAsset(value, Controller);
            _plan.Stored.Add(value);
            return value;
        }

        private static T Touch<T>(T value)
            where T : Object
        {
            EditorUtility.SetDirty(value);
            return value;
        }

        // Whether the reading of the controller gives this text for the object. Then it is meant, whatever else the text could lead to.
        private bool IsReferenceTo(Object? present, string reference)
        {
            return present != null && ClipBuilder.ReferenceTo(_context, present) == reference;
        }

        private AnimationClip? ResolveMotion(string reference, string label)
        {
            if (reference.Trim().Length == 0)
            {
                return null;
            }

            var clip = (AnimationClip)ResolveAsset(reference, typeof(AnimationClip), label);
            return clip.legacy
                ? throw Wrong($"{label}: the clip '{reference}' is marked as Legacy, and an Animator cannot play it.", "Create a new clip with create_animation_clip, or import the model with another animation type.")
                : clip;
        }

        private Object ResolveAsset(string reference, Type type, string label)
        {
            Object found;
            string path;
            try
            {
                found = ClipBuilder.ResolveObject(_context, reference, type, out path);
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"{label}: {e.Message}", e.Hint);
            }

            return path.Length > 0
                ? found
                : throw Wrong($"{label}: '{reference}' exists only in the memory of the editor, and a controller can use only assets.", "Give the path of an asset.");
        }

        private static string RequireName(string? name, string label, HashSet<string> names, string kind, Func<string, bool> exists)
        {
            // A name that is there already is taken as it is.
            if (name == null || (name != name.Trim() || name.Length == 0) && !exists(name))
            {
                throw Wrong($"{label}: the name '{name}' is empty, or starts or ends with a space.");
            }

            return names.Add(name) ? name : throw Wrong($"{label}: the {kind} '{name}' is described twice.", "Put everything about it into one entry.");
        }

        private static T Parse<T>(IReadOnlyDictionary<string, T> names, string text, string label)
        {
            var key = names.Keys.FirstOrDefault(k => string.Equals(k, text.Trim(), StringComparison.OrdinalIgnoreCase));
            return key != null ? names[key] : throw Wrong($"{label}: '{text}' is unknown.", $"Use one of: {string.Join(", ", names.Keys)}.");
        }

        private static string Suggest(string name, IEnumerable<string> known, string otherwise)
        {
            var near = ClipBuilder.Closest(name, known);
            return near != null && near != name ? $"Did you mean '{near}'? {otherwise}" : otherwise;
        }

        private static void AddIf(List<string> fields, string field, bool differs)
        {
            if (differs)
            {
                fields.Add(field);
            }
        }

        private static ControllerItem Item(string kind, string? layer, string name, List<string>? fields = null)
        {
            return new ControllerItem { Kind = kind, Layer = layer, Name = name, Fields = fields };
        }

        private static string NameOf(string from, string to, int number)
        {
            return ControllerReader.NameOf(from, to, number);
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static string Format(float value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static ToolException Wrong(string message, string? hint = null)
        {
            return ClipBuilder.Invalid(message, hint);
        }

        private sealed class LayerNode
        {
            public LayerNode(string name, LayerModel? model)
            {
                Name = name;
                Model = model;
                Machine = model?.Machine;
            }

            public string Name { get; }

            /// <summary>Null for a new layer.</summary>
            public LayerModel? Model { get; }

            /// <summary>For a new layer null until the steps are made.</summary>
            public AnimatorStateMachine? Machine { get; set; }

            /// <summary>Those that the layer has after the change.</summary>
            public Dictionary<string, StateNode> States { get; } = new Dictionary<string, StateNode>();
        }

        private sealed class StateNode
        {
            public StateNode(string name, AnimatorState? state)
            {
                Name = name;
                State = state;
            }

            public string Name { get; }

            /// <summary>For a new state null until the steps are made.</summary>
            public AnimatorState? State { get; set; }
        }

        private sealed class TransitionNode
        {
            public TransitionNode(string from, string to, int number, AnimatorTransitionBase? value)
            {
                From = from;
                To = to;
                Number = number;
                Value = value;
            }

            public string From { get; }

            public string To { get; }

            /// <summary>The place among those of the same pair, from 0.</summary>
            public int Number { get; }

            /// <summary>For a new transition null until the steps are made.</summary>
            public AnimatorTransitionBase? Value { get; set; }
        }
    }
}
