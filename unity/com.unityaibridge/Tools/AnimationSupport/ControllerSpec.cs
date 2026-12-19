#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// An Animator controller as a whole. The same form goes in and comes out. What is null was not given: it stays as it is
    /// in a controller that exists, and gets a default in a new one.
    /// </summary>
    public sealed class ControllerSpec
    {
        [ToolParam("The parameters that the conditions and the blend trees use.")]
        public List<ParameterSpec>? Parameters { get; set; }

        [ToolParam("The layers, matched by name. A new one is put after those that exist. A controller needs at least one; usually it is 'Base Layer'.")]
        public List<LayerSpec>? Layers { get; set; }
    }

    public sealed class ParameterSpec
    {
        [JsonRequired]
        [ToolParam("The name that scripts use, such as Speed. It is matched by this name, so another name is another parameter.")]
        public string Name { get; set; } = "";

        [ToolParam("float, int, bool or trigger. Needed for a new parameter.")]
        public string? Type { get; set; }

        [ToolParam("The value at the start: a number, or true or false for a bool. A trigger has none.")]
        public JToken? Default { get; set; }
    }

    public sealed class LayerSpec
    {
        [JsonRequired]
        [ToolParam("The name of the layer, such as Base Layer.")]
        public string Name { get; set; } = "";

        [ToolParam("How much the layer counts, from 0 to 1. Default for a new layer: 1. The first layer always counts in full, whatever is set.")]
        public float? Weight { get; set; }

        [ToolParam("override (the default) replaces what the layers before it do; additive adds to it.")]
        public string? Blending { get; set; }

        [ToolParam("An AvatarMask asset: the layer moves only the parts in it. An empty string takes the mask away.")]
        public string? Mask { get; set; }

        [ToolParam("The states, matched by name.")]
        public List<StateSpec>? States { get; set; }

        [ToolParam("The transitions, matched by 'from', 'to' and, when a pair has several, by their order. "
                   + "Of several from one state whose conditions are met, the first one in the list is taken. A new one goes right before the next one of the list that is there already, "
                   + "and else after all the others.")]
        public List<TransitionSpec>? Transitions { get; set; }
    }

    public sealed class StateSpec
    {
        [JsonRequired]
        [ToolParam("The name, such as Run. It is matched by this name, so another name is another state. Any, Entry and Exit are taken, "
                   + "and a new name has no dot: scripts could not find the state.")]
        public string Name { get; set; } = "";

        [ToolParam("The animation clip: a path such as Assets/Anim/Run.anim, Assets/Models/Hero.fbx#Run for a clip of a model file, a guid or an id. "
                   + "An empty string: no motion.")]
        public string? Motion { get; set; }

        [ToolParam("Instead of 'motion': several clips that are blended by parameters.")]
        public BlendTreeSpec? BlendTree { get; set; }

        [ToolParam("How fast the motion plays. Default for a new state: 1. A negative speed plays it backwards.")]
        public float? Speed { get; set; }

        [ToolParam("True for the state that the layer starts in, one per layer. A layer without such a state starts in the first one.")]
        public bool? IsDefault { get; set; }
    }

    public sealed class BlendTreeSpec
    {
        [ToolParam("1D blends by one parameter. With two: 2DSimple for one motion per direction, 2DFreeform for several motions in one direction, "
                   + "such as walk and run, 2DCartesian for parameters that are not a direction. Needed for a new tree.")]
        public string? Type { get; set; }

        [ToolParam("The names of float parameters: one for 1D, two (x, then y) for the others. Needed for a new tree.")]
        public List<string>? Parameters { get; set; }

        [ToolParam("The blended motions: all of them, a given list replaces the one that is there. Needed for a new tree.")]
        public List<BlendChildSpec>? Children { get; set; }
    }

    public sealed class BlendChildSpec
    {
        [JsonRequired]
        [ToolParam("The animation clip, as in 'motion' of a state. An empty string: no motion.")]
        public string Motion { get; set; } = "";

        [ToolParam("For 1D: the value of the parameter at which only this motion plays.")]
        public float? Threshold { get; set; }

        [ToolParam("For the 2D types: the values of the two parameters at which this motion plays.")]
        public Vector2? Position { get; set; }
    }

    public sealed class TransitionSpec
    {
        [JsonRequired]
        [ToolParam("The name of a state; Any for a transition from every state; Entry for one that chooses the first state.")]
        public string From { get; set; } = "";

        [JsonRequired]
        [ToolParam("The name of a state, or Exit to leave the layer and to enter it again at Entry.")]
        public string To { get; set; } = "";

        [ToolParam("All of them must be met. A given list replaces the one that is there. "
                   + "A new transition needs conditions or 'hasExitTime': Unity never takes one that has neither.")]
        public List<ConditionSpec>? Conditions { get; set; }

        [ToolParam("True: not before the state has played up to 'exitTime'. Default for a new transition: false. Not for Entry.")]
        public bool? HasExitTime { get; set; }

        [ToolParam("With 'hasExitTime': the moment as a share of the motion, 1 is its end (the default), 2 the end of its second run.")]
        public float? ExitTime { get; set; }

        [ToolParam("How long the two states are blended, in seconds. Default for a new transition: 0.25. Use 0 for sprites, which cannot be blended. Not for Entry.")]
        public float? Duration { get; set; }

        [ToolParam("False: 'duration' is a share of the length of the state that is left, not seconds. Default for a new transition: true.")]
        public bool? FixedDuration { get; set; }

        [ToolParam("Only for Any: true lets the transition start its state again while it plays. With a condition that stays met, such as a bool, "
                   + "the state then starts again and again and never plays to its end. Default for a new transition: false.")]
        public bool? CanTransitionToSelf { get; set; }
    }

    public sealed class ConditionSpec
    {
        [JsonRequired]
        [ToolParam("The name of a parameter of the controller.")]
        public string Parameter { get; set; } = "";

        [JsonRequired]
        [ToolParam("if, ifNot: for a bool and a trigger, without a value. greater, less: for a float and an int. equals, notEqual: only for an int.")]
        public string Op { get; set; } = "";

        [ToolParam("What the parameter is compared with; needed for greater, less, equals and notEqual.")]
        public float? Value { get; set; }
    }

    /// <summary>A part of a controller, as the answers name it.</summary>
    public sealed class ControllerItem
    {
        /// <summary>parameter, layer, state or transition.</summary>
        public string Kind { get; set; } = "";

        /// <summary>The layer of a state or a transition.</summary>
        public string? Layer { get; set; }

        /// <summary>For a transition 'Idle -> Run', and 'Idle -> Run #2' for the second one of the pair.</summary>
        public string Name { get; set; } = "";

        /// <summary>For what was changed: the fields of the description that differ now.</summary>
        public List<string>? Fields { get; set; }
    }

    /// <summary>A part of a controller that the description cannot hold.</summary>
    public sealed class UnsupportedItem
    {
        /// <summary>
        /// subStateMachine, syncedLayer, directBlendTree, nestedBlendTree, sharedBlendTree, externalBlendTree,
        /// stateMachineBehaviour, stateName, layerName or transition.
        /// </summary>
        public string Kind { get; set; } = "";

        public string? Layer { get; set; }

        public string Name { get; set; } = "";

        public string Reason { get; set; } = "";
    }

    /// <summary>Settings of a part that the description does not show. They stay when the controller is changed.</summary>
    public sealed class NotDescribedItem
    {
        /// <summary>layer, state, transition or blendTreeChild.</summary>
        public string Kind { get; set; } = "";

        public string? Layer { get; set; }

        /// <summary>As in the answers; for blendTreeChild the state that has the tree.</summary>
        public string Name { get; set; } = "";

        /// <summary>For blendTreeChild: its place in 'children', from 0.</summary>
        public int? Child { get; set; }

        /// <summary>Only those that are not at the default of Unity.</summary>
        public Dictionary<string, JToken> Settings { get; set; } = new Dictionary<string, JToken>();
    }

    public sealed class ControllerDescription
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>Can be given to apply_animator_controller as it is.</summary>
        public ControllerSpec Spec { get; set; } = new ControllerSpec();

        /// <summary>What the controller has besides the description.</summary>
        public List<UnsupportedItem> Unsupported { get; set; } = new List<UnsupportedItem>();

        /// <summary>Settings of described parts that the description does not show. They do not stand in the way of removeMissing. Null when there are none.</summary>
        public List<NotDescribedItem>? NotDescribed { get; set; }

        public string? Note { get; set; }
    }

    public sealed class ControllerChangeResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>The controller did not exist before.</summary>
        public bool Created { get; set; }

        public List<ControllerItem> Added { get; set; } = new List<ControllerItem>();

        public List<ControllerItem> Changed { get; set; } = new List<ControllerItem>();

        public List<ControllerItem> Removed { get; set; } = new List<ControllerItem>();

        /// <summary>What the controller has and the description does not name. It is as it was.</summary>
        public List<ControllerItem> Unmatched { get; set; } = new List<ControllerItem>();

        /// <summary>Only when 'unmatched' does not list all of them.</summary>
        public int? UnmatchedTotal { get; set; }

        public string? Note { get; set; }
    }
}
