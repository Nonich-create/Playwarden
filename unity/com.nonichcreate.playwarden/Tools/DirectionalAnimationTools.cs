#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Playwarden.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Tools
{
    /// <summary>One thing that a character does, such as walking, with its frames for every direction.</summary>
    public sealed class DirectionalAction
    {
        [JsonRequired]
        [ToolParam("The name, such as Walk: the name of the state and the start of the names of the clips.")]
        public string Name { get; set; } = "";

        [ToolParam("True: the clips of this action play in a loop. Default: false.")]
        public bool? Loop { get; set; }

        [JsonRequired]
        [ToolParam("For every direction its sprites in the order of play, such as {\"S\": [\"Assets/Art/Hero.png#Hero_0\", \"Assets/Art/Hero.png#Hero_1\"], \"W\": [...]}. "
                   + "The keys are S, W, N, E with 4 directions, and S, SW, W, NW, N, NE, E, SE with 8.")]
        public Dictionary<string, List<string>> Frames { get; set; } = new Dictionary<string, List<string>>();
    }

    public sealed class DirectionalAnimationsResult
    {
        /// <summary>The paths of the clips, by action and then by direction.</summary>
        public List<string> Clips { get; set; } = new List<string>();

        public string Controller { get; set; } = "";

        /// <summary>The parameters of the controller that a script of the game sets.</summary>
        public List<string> Parameters { get; set; } = new List<string>();
    }

    /// <summary>The animations of a character drawn from several sides: a clip for every action and direction, and a controller that picks one.</summary>
    public static class DirectionalAnimationTools
    {
        private const string Category = "Animation";
        private const string ClipExtension = ".anim";
        private const string ControllerExtension = ".controller";
        private const string Layer = "Base Layer";
        private const string DirectionX = "DirX";
        private const string DirectionY = "DirY";
        private const string ActionParameter = "Action";
        private const string SpriteProperty = "m_Sprite";
        private const float DefaultFrameRate = 12;
        private const float Diagonal = 0.707f;

        // Where each direction is in the blend tree: the values of DirX and DirY for it.
        private static readonly (string Name, Vector2 Position)[] Eight =
        {
            ("S", new Vector2(0, -1)), ("SW", new Vector2(-Diagonal, -Diagonal)), ("W", new Vector2(-1, 0)), ("NW", new Vector2(-Diagonal, Diagonal)),
            ("N", new Vector2(0, 1)), ("NE", new Vector2(Diagonal, Diagonal)), ("E", new Vector2(1, 0)), ("SE", new Vector2(Diagonal, -Diagonal))
        };

        private static readonly (string Name, Vector2 Position)[] Four = { Eight[0], Eight[2], Eight[4], Eight[6] };

        [BridgeTool(
            "create_directional_animations",
            "Creates the sprite animations of a character drawn from 4 or 8 sides in one call: a clip <folder>/<action>_<direction>.anim for every pair of an action "
            + "and a direction, and an Animator controller with one state per action, each a 2D blend tree of its directions. The float parameters DirX and DirY pick "
            + "the direction (S is DirX 0 and DirY -1, E is DirX 1 and DirY 0; both 0, as at the start, is no direction, so the game sets one at once and keeps the last one "
            + "when the character stops), and the int parameter Action picks the action by its place in 'actions', from 0, "
            + "which is also the state at the start. The clips change the sprite of the SpriteRenderer of the object that has the Animator: give it the controller "
            + "with set_animator and check it with validate_animation. Everything is checked first, and no existing file is changed: after an error nothing is created. "
            + "Sprites of a sheet are made with slice_sprite_sheet.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static DirectionalAnimationsResult CreateDirectionalAnimations(
            ToolContext context,
            [ToolParam("The existing folder for the clips, such as Assets/Anim/Hero.")] string folder,
            [ToolParam("The path of the new controller, such as Assets/Anim/Hero/Hero.controller; its folder must exist.")] string controller,
            [ToolParam("4 (S, W, N, E) or 8 (S, SW, W, NW, N, NE, E, SE).")] int directions,
            [ToolParam("The actions of the character, such as Idle and Walk. The first one is number 0.")] List<DirectionalAction> actions,
            [ToolParam("Frames per second of all clips. Default: 12.")] float? frameRate = null)
        {
            var sides = directions == 4 ? Four
                : directions == 8 ? Eight
                : throw Invalid($"'directions' must be 4 or 8, got {directions}.");
            var rate = frameRate ?? DefaultFrameRate;
            if (!(rate > 0 && rate < float.PositiveInfinity))
            {
                throw Invalid($"'frameRate' must be a number above 0, got {rate.ToString(CultureInfo.InvariantCulture)}.");
            }

            CheckActions(actions, sides);

            // Every path before the first file: a taken one must not leave half of the set behind.
            var controllerPath = AssetPaths.ResolveNew(controller);
            if (!controllerPath.EndsWith(ControllerExtension, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"The file of an Animator controller must have the extension '{ControllerExtension}', but the path is '{controller}'. Nothing was created.");
            }

            var home = (folder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            var clips = new List<(int Action, string Path, Vector2 Position, Object[] Frames)>();
            for (var i = 0; i < actions.Count; i++)
            {
                foreach (var (side, position) in sides)
                {
                    var path = AssetPaths.ResolveNew($"{home}/{actions[i].Name}_{side}{ClipExtension}");
                    var label = $"actions[{i}].frames.{side}";
                    var frames = actions[i].Frames[side].Select((reference, k) => Frame(context, reference, $"{label}[{k}]")).ToArray();
                    clips.Add((i, path, position, frames));
                }
            }

            foreach (var clip in clips)
            {
                Create(context, clip.Path, clip.Frames, rate, actions[clip.Action].Loop ?? false);
            }

            var spec = Spec(actions, clips.Select(c => (c.Action, c.Path, c.Position)).ToList());
            AnimatorTools.ApplyAnimatorController(context, controllerPath, spec);

            ToolLog.Trace(
                $"create_directional_animations '{controllerPath}': {clips.Count} clips in '{home}', {directions} directions, "
                + $"actions {ToolLog.Short(string.Join(", ", actions.Select(a => a.Name)))}, {clips.Sum(c => c.Frames.Length)} frames at "
                + $"{rate.ToString(CultureInfo.InvariantCulture)} per second.");
            return new DirectionalAnimationsResult
            {
                Clips = clips.Select(c => c.Path).ToList(),
                Controller = controllerPath,
                Parameters = new List<string> { DirectionX, DirectionY, ActionParameter }
            };
        }

        // What the controller would refuse is refused here: its turn comes after the clips are written.
        private static void CheckActions(List<DirectionalAction> actions, (string Name, Vector2 Position)[] sides)
        {
            if (actions == null || actions.Count == 0)
            {
                throw Invalid("'actions' is empty.", "Give at least one, such as {\"name\": \"Walk\", \"loop\": true, \"frames\": {...}}.");
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wanted = string.Join(", ", sides.Select(s => s.Name));
            for (var i = 0; i < actions.Count; i++)
            {
                var label = $"actions[{i}]";
                var name = actions[i]?.Name;
                if (string.IsNullOrEmpty(name) || name != name!.Trim() || name.IndexOfAny(new[] { '.', '/', '\\' }) >= 0)
                {
                    throw Invalid($"{label}: the name '{name}' is empty, starts or ends with a space, or has a dot or a slash. Nothing was created.");
                }

                if (name == ControllerReader.Any || name == ControllerReader.Entry || name == ControllerReader.Exit)
                {
                    throw Invalid($"{label}: a state cannot be named '{name}': a transition uses this name for a node of the graph. Nothing was created.");
                }

                if (!names.Add(name))
                {
                    throw Invalid($"{label}: the action '{name}' is given twice; names that differ only in case would share their files. Nothing was created.");
                }

                var frames = actions[i]!.Frames ?? new Dictionary<string, List<string>>();
                var unknown = frames.Keys.Where(k => sides.All(s => s.Name != k)).ToList();
                if (unknown.Count > 0)
                {
                    throw Invalid(
                        $"{label}.frames of '{name}' has unknown directions: {string.Join(", ", unknown)}. Nothing was created.",
                        $"With {sides.Length} directions the keys are {wanted}.");
                }

                var missing = sides.Where(s => !frames.TryGetValue(s.Name, out var list) || list == null || list.Count == 0).Select(s => s.Name).ToList();
                if (missing.Count > 0)
                {
                    throw Invalid(
                        $"{label}.frames of '{name}' has no sprites for: {string.Join(", ", missing)}. Nothing was created.",
                        $"Every one of {wanted} needs at least one sprite.");
                }
            }
        }

        private static Object Frame(ToolContext context, string reference, string label)
        {
            try
            {
                var found = ClipBuilder.ResolveObject(context, reference, typeof(Sprite), out var path);
                return path.Length > 0
                    ? found
                    : throw Invalid($"'{reference}' is not in a file, so a clip could not keep it.", "Give a sprite such as Assets/Art/Hero.png#Hero_0.");
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"{label}: {e.Message} Nothing was created.", e.Hint);
            }
        }

        // The track is written without an object in a scene: the SpriteRenderer is on the object of the Animator itself.
        private static void Create(ToolContext context, string path, Object[] frames, float frameRate, bool loop)
        {
            var clip = new AnimationClip { name = System.IO.Path.GetFileNameWithoutExtension(path), frameRate = frameRate };
            var plan = new ClipPlan { Loop = loop };
            plan.References.Add(new PlannedReference
            {
                Binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), SpriteProperty),
                Keys = frames.Select((frame, i) => new ObjectReferenceKeyframe { time = i / frameRate, value = frame }).ToArray()
            });

            try
            {
                context.Files.RegisterCreated(path);
                ClipBuilder.Apply(clip, plan);
                AssetDatabase.CreateAsset(clip, path);
                if (!AssetDatabase.Contains(clip))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{path}'.", "The reason is in the Unity console.");
                }
            }
            catch when (!AssetDatabase.Contains(clip))
            {
                Object.DestroyImmediate(clip);
                throw;
            }

            AssetEditTools.Save(clip, path);
        }

        private static ControllerSpec Spec(List<DirectionalAction> actions, List<(int Action, string Path, Vector2 Position)> clips)
        {
            var states = actions.Select((action, i) => new StateSpec
            {
                Name = action.Name,
                IsDefault = i == 0 ? true : (bool?)null,
                BlendTree = new BlendTreeSpec
                {
                    Type = "2DSimple",
                    Parameters = new List<string> { DirectionX, DirectionY },
                    Children = clips.Where(c => c.Action == i).Select(c => new BlendChildSpec { Motion = c.Path, Position = c.Position }).ToList()
                }
            }).ToList();
            // Sprites cannot be blended, and a condition that stays met must not start its state again and again.
            var transitions = actions.Select((action, i) => new TransitionSpec
            {
                From = ControllerReader.Any,
                To = action.Name,
                Conditions = new List<ConditionSpec> { new ConditionSpec { Parameter = ActionParameter, Op = "equals", Value = i } },
                HasExitTime = false,
                Duration = 0,
                CanTransitionToSelf = false
            }).ToList();
            return new ControllerSpec
            {
                Parameters = new List<ParameterSpec>
                {
                    new ParameterSpec { Name = DirectionX, Type = "float" },
                    new ParameterSpec { Name = DirectionY, Type = "float" },
                    new ParameterSpec { Name = ActionParameter, Type = "int" }
                },
                Layers = new List<LayerSpec> { new LayerSpec { Name = Layer, States = states, Transitions = transitions } }
            };
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }
    }
}
