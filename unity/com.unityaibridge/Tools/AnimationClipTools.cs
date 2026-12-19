#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>A moment of a track and the value that the property has from then on.</summary>
    public sealed class ClipKey
    {
        [JsonRequired]
        [ToolParam("Seconds from the start of the clip; not after the length of the clip. Two keys of a track cannot be at one moment.")]
        public float Time { get; set; }

        [JsonProperty(Required = Required.AllowNull)]
        [ToolParam("A number; true or false for a switch. For a track of references such as m_Sprite: an asset path, a guid or an id, "
                   + "such as Assets/Art/Hero.png#Hero_0 for one sprite of a sheet; null for no object. Rotations are in degrees.")]
        public JToken? Value { get; set; }

        [ToolParam("How the value goes from this key to the next one: auto (smooth, without overshoot; the default), linear, or constant (it stays, and jumps at the next key). "
                   + "That of the last key does nothing. A bool, an int, an enum and a reference are always steps.")]
        public string? Tangent { get; set; }
    }

    public sealed class ClipTrack
    {
        [ToolParam("The animated object, by the names of its parents from the target, such as Body/Arm. Empty: the target itself.")]
        public string? Path { get; set; }

        [JsonRequired]
        [ToolParam("The class of the component, such as Transform, SpriteRenderer or Light; GameObject for the active flag.")]
        public string Component { get; set; } = "";

        [JsonRequired]
        [ToolParam("The property: position.x|y|z, rotation.x|y|z (degrees) and scale.x|y|z for a Transform, where the axes without a track get one "
                   + "with the present value of the target, because Unity animates the three together; for others the serialized name, such as m_Sprite, m_Color.a or m_Enabled. A wrong name is refused with the names that exist.")]
        public string Property { get; set; } = "";

        [JsonRequired]
        [ToolParam("The keys of the track, in any order.")]
        public List<ClipKey> Keys { get; set; } = new List<ClipKey>();
    }

    /// <summary>The track that is removed: what get_animation_clip shows as its path, component and property.</summary>
    public sealed class TrackRemoval
    {
        [ToolParam("The object of the track. Empty: the target itself.")]
        public string? Path { get; set; }

        [JsonRequired]
        [ToolParam("The class of the component of the track.")]
        public string Component { get; set; } = "";

        [ToolParam("The property of the track, as in get_animation_clip; 'rotation' for all curves of a rotation, also quaternions. "
                   + "Without it all tracks of this component on the object are removed.")]
        public string? Property { get; set; }
    }

    public sealed class ClipEvent
    {
        [JsonRequired]
        [ToolParam("Seconds from the start of the clip; not after the length of the clip.")]
        public float Time { get; set; }

        [JsonRequired]
        [ToolParam("The name of a method of a script on the animated object, such as Footstep. A name that no script has is not noticed here.")]
        public string Function { get; set; } = "";

        [ToolParam("What the method gets: a string; a number for a method that takes an int or a float; {\"object\": \"Assets/Sounds/Step.wav\"} for an asset. "
                   + "For a method that takes the whole AnimationEvent several of {string, int, float, object}. Without it, none.")]
        public JToken? Argument { get; set; }

        [ToolParam("True: it is no error when no script has the method. Default: false.")]
        public bool? Optional { get; set; }
    }

    /// <summary>A track as the tools name it: the same three values as in a call.</summary>
    public sealed class TrackId
    {
        public string Path { get; set; } = "";

        public string Component { get; set; } = "";

        public string Property { get; set; } = "";
    }

    public sealed class ClipKeyInfo
    {
        public float Time { get; set; }

        public JToken? Value { get; set; }

        /// <summary>The way to the next key: auto, linear, constant, or free for tangents that were set by hand: free cannot be written back.</summary>
        public string? Tangent { get; set; }
    }

    public sealed class ClipTrackInfo
    {
        public string Path { get; set; } = "";

        public string Component { get; set; } = "";

        public string Property { get; set; } = "";

        public int KeyCount { get; set; }

        public List<ClipKeyInfo> Keys { get; set; } = new List<ClipKeyInfo>();

        /// <summary>There are more keys after the listed ones: 'firstKey' gets them.</summary>
        public bool? KeysTruncated { get; set; }

        /// <summary>With 'root': why the track does nothing on that object; absent when it works.</summary>
        public string? Problem { get; set; }
    }

    public sealed class ClipEventInfo
    {
        public float Time { get; set; }

        public string Function { get; set; } = "";

        /// <summary>In the form that a call takes: an asset is an object with its path, and not a string.</summary>
        public JToken? Argument { get; set; }

        public bool? Optional { get; set; }
    }

    public sealed class ClipDescription
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        public string Name { get; set; } = "";

        public float Length { get; set; }

        public float FrameRate { get; set; }

        public bool Loop { get; set; }

        /// <summary>The clip comes from a model file: Unity makes it again from the file, so it cannot be changed.</summary>
        public bool ReadOnly { get; set; }

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<ClipTrackInfo> Tracks { get; set; } = new List<ClipTrackInfo>();

        public List<ClipEventInfo> Events { get; set; } = new List<ClipEventInfo>();

        /// <summary>With 'root': how many of all the tracks do nothing on that object.</summary>
        public int? UnboundTracks { get; set; }

        public string? Note { get; set; }
    }

    public sealed class ClipChangeResult
    {
        public AssetEntry Asset { get; set; } = new AssetEntry();

        /// <summary>Read back from the clip: the length is that of its latest key.</summary>
        public float Length { get; set; }

        public bool Loop { get; set; }

        public int Tracks { get; set; }

        public int Events { get; set; }

        public List<TrackId> Added { get; set; } = new List<TrackId>();

        /// <summary>The tracks that were there and got new keys.</summary>
        public List<TrackId> Changed { get; set; } = new List<TrackId>();

        public List<TrackId> Removed { get; set; } = new List<TrackId>();

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Animation clips: made from keys, changed, and read back as tracks.</summary>
    public static class AnimationClipTools
    {
        private const string Category = "Animation";

        private const string TargetText = "The object that has the Animator, or a prefab of it: the paths of the tracks start there. "
                                          + "Needed when tracks are given; they are checked against it.";

        [BridgeTool(
            "create_animation_clip",
            "Creates an animation clip (.anim) from tracks. A track is an object, a component, a property and keys {time, value, tangent}: "
            + "position.x of a Transform, m_Sprite of a SpriteRenderer for a flipbook, m_Color.a, a field of a script. Rotation is in degrees. "
            + "Every track is checked against the target: Unity ignores a wrong path or property without a message, and here the call fails and tells which names exist. "
            + "A track that ends before the length holds its last value: its last key is repeated at the end. With 'source' the clip starts as a copy of another one, "
            + "such as a clip of a model file, which cannot be changed itself. A path that is taken is refused.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static ClipChangeResult CreateAnimationClip(
            ToolContext context,
            [ToolParam("The path of the new file, ending with .anim; the folder must exist.")] string path,
            [ToolParam(TargetText)] string? target = null,
            [ToolParam("The length in seconds. Default: the time of the latest key or event.")] float? length = null,
            [ToolParam("True: the clip plays in a loop. Default: false, or that of the source.")] bool? loop = null,
            [ToolParam("The tracks. With 'source' they are added to the copied ones, and one that is there already gets exactly these keys.")] List<ClipTrack>? tracks = null,
            [ToolParam("Calls of methods of scripts on the animated object at a moment of the clip. With 'source' they replace all of its events.")] List<ClipEvent>? events = null,
            [ToolParam("A clip to start from: all its curves with their tangents, events, settings and the frame rate are copied. "
                       + "A path, a guid or an id; Assets/Models/Hero.fbx#Run for one clip of a model file.")] string? source = null)
        {
            var assetPath = AssetPaths.ResolveNew(path);
            if (!assetPath.EndsWith(".anim", StringComparison.OrdinalIgnoreCase))
            {
                throw ClipBuilder.Invalid($"The file of an animation clip must have the extension '.anim', but the path is '{path}'.");
            }

            var root = Root(context, target);
            var origin = string.IsNullOrWhiteSpace(source) ? null : Find(context, source!, out _);
            var clip = new AnimationClip();
            ClipPlan plan;
            try
            {
                if (origin != null)
                {
                    EditorUtility.CopySerialized(origin, clip);
                    // Unity does not copy what it derives from the curves, and makes it again when something is set.
                    AnimationUtility.SetAnimationClipSettings(clip, AnimationUtility.GetAnimationClipSettings(clip));
                }

                clip.name = System.IO.Path.GetFileNameWithoutExtension(assetPath);
                plan = ClipBuilder.Plan(context, new ClipRequest
                {
                    Root = root,
                    Existing = origin == null ? null : clip,
                    Tracks = tracks,
                    Length = length,
                    Loop = loop ?? (origin == null ? false : (bool?)null),
                    Events = events ?? (origin == null ? new List<ClipEvent>() : null)
                });

                context.Files.RegisterCreated(assetPath);
                ClipBuilder.Apply(clip, plan);
                AssetDatabase.CreateAsset(clip, assetPath);
                if (!AssetDatabase.Contains(clip))
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{assetPath}'.", "The reason is in the Unity console.");
                }
            }
            catch when (!AssetDatabase.Contains(clip))
            {
                UnityEngine.Object.DestroyImmediate(clip);
                throw;
            }

            AssetEditTools.Save(clip, assetPath);
            ToolLog.Trace($"Animation clip created: {assetPath}, {plan.Added.Count} tracks, length {clip.length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s, loop {clip.isLooping}, source {source ?? "none"}.");
            return Result(clip, assetPath, plan);
        }

        [BridgeTool(
            "update_animation_clip",
            "Changes an animation clip: adds tracks, replaces the keys of a track that is given again, removes tracks, and sets the length, the loop flag and the events. "
            + "What is not named stays as it is. 'events' replaces all events; an empty list removes them. A given length is the length of the whole clip: a key after it is refused, "
            + "and a track that ends before it holds its last value. Without a length the clip grows to its latest key. "
            + "A clip of a model file (such as .fbx) is refused: copy it with 'source' of create_animation_clip.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static ClipChangeResult UpdateAnimationClip(
            ToolContext context,
            [ToolParam("The clip: a path such as Assets/Anim/Run.anim, a guid or an id.")] string clip,
            [ToolParam("Tracks to add. A track that the clip has already gets exactly these keys.")] List<ClipTrack>? tracks = null,
            [ToolParam("Tracks to remove.")] List<TrackRemoval>? removeTracks = null,
            [ToolParam("The new length in seconds.")] float? length = null,
            [ToolParam("The new loop flag.")] bool? loop = null,
            [ToolParam("The new events: all of them.")] List<ClipEvent>? events = null,
            [ToolParam(TargetText)] string? target = null)
        {
            var asset = Find(context, clip, out var path);
            RequireEditable(asset, path);
            AssetPaths.RequireInProject(path, path);
            AssetPaths.RequireWritable(path);
            if ((tracks == null || tracks.Count == 0) && (removeTracks == null || removeTracks.Count == 0) && length == null && loop == null && events == null)
            {
                throw ClipBuilder.Invalid("Nothing to change.", "Give 'tracks', 'removeTracks', 'length', 'loop' or 'events'.");
            }

            var plan = ClipBuilder.Plan(context, new ClipRequest
            {
                Root = Root(context, target),
                Existing = asset,
                Tracks = tracks,
                Removals = removeTracks,
                Length = length,
                Loop = loop,
                Events = events
            });

            // What the user changed in the editor and has not saved must be in the copy that an undo brings back.
            AssetEditTools.SavePending(path);
            context.Files.Backup(path);
            try
            {
                ClipBuilder.Apply(asset, plan);
                EditorUtility.SetDirty(asset);
                AssetEditTools.Save(asset, path);
            }
            catch (Exception e)
            {
                // The file on the disk is as it was, so after the restore of the copy Unity would not read it again, and the changes would stay in the memory.
                ToolLog.Trace($"Animation clip {path} was not changed, its file is read again: {ToolLog.Short(e.Message)}");
                Forget(asset, path);
                throw;
            }

            ToolLog.Trace(
                $"Animation clip changed: {path}, added {plan.Added.Count}, changed {plan.Changed.Count}, removed {plan.Removed.Count} tracks, "
                + $"length {asset.length.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s.");
            return Result(asset, path, plan);
        }

        [BridgeTool(
            "get_animation_clip",
            "Reads an animation clip as tracks, in the form that create_animation_clip and update_animation_clip take: length, loop flag, events, and for each track "
            + "the object, the component, the property and the keys. Works for clips of model files too. "
            + "With 'root' each track is checked against that object, and the ones that do nothing on it get a 'problem'; muscles of a humanoid clip are not checked. "
            + "Rotation keys that are quaternions (clips of models) keep their Unity names and are not degrees; they and keys with the tangent 'free' cannot be written back, "
            + "but 'source' of create_animation_clip copies them. At most 200 keys of a track are listed.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static ClipDescription GetAnimationClip(
            ToolContext context,
            [ToolParam("The clip: a path such as Assets/Anim/Run.anim, a guid or an id; Assets/Models/Hero.fbx#Run for one clip of a model file.")] string clip,
            [ToolParam("The object that has the Animator, or a prefab of it, to check the tracks against.")] string? root = null,
            [ToolParam("The most tracks to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null,
            [ToolParam("The number of the first key to list in each track, from 0: 200 for the next part of a track with 'keysTruncated'.")] int firstKey = 0)
        {
            if (firstKey < 0)
            {
                throw ClipBuilder.Invalid($"'firstKey' must be 0 or more, got {firstKey}.", "The first key of a track is 0.");
            }

            var page = Paging.Parse(limit, cursor);
            var asset = Find(context, clip, out var path);
            var all = ClipBuilder.Tracks(asset);
            var scope = root == null ? null : new BindingScope(ClipBuilder.ResolveRoot(context, root, nameof(root)));
            var shown = Paging.Slice(all, page, out var next);
            var tracks = shown.Select(t =>
            {
                var info = ClipBuilder.ReadTrack(context, asset, t.Binding, t.IsReference, firstKey);
                info.Problem = scope == null ? null : ClipBuilder.ProblemOf(scope, asset, t.Binding);
                return info;
            }).ToList();
            var readOnly = !AssetDatabase.IsNativeAsset(asset);
            var notChecked = scope == null ? 0 : all.Count(t => !ClipBuilder.CanBeChecked(asset, t.Binding));
            var notes = new[]
            {
                readOnly ? "This clip comes from a model file and cannot be changed. create_animation_clip with 'source' makes a copy of it that can be." : null,
                notChecked > 0 ? $"{notChecked} tracks move muscles or other parts of an Animator and were not checked against 'root'." : null
            };
            return new ClipDescription
            {
                Asset = AssetQueryTools.Describe(path),
                Name = asset.name,
                Length = asset.length,
                FrameRate = asset.frameRate,
                Loop = asset.isLooping,
                ReadOnly = readOnly,
                Total = all.Count,
                NextCursor = next,
                Tracks = tracks,
                Events = ClipBuilder.ReadEvents(context, asset),
                UnboundTracks = scope == null ? (int?)null : all.Count(t => ClipBuilder.ProblemOf(scope, asset, t.Binding) != null),
                Note = notes.Any(n => n != null) ? string.Join(" ", notes.Where(n => n != null)) : null
            };
        }

        // ----- helpers -----

        private static GameObject? Root(ToolContext context, string? target)
        {
            return string.IsNullOrWhiteSpace(target) ? null : ClipBuilder.ResolveRoot(context, target!, nameof(target));
        }

        private static AnimationClip Find(ToolContext context, string reference, out string path)
        {
            var asset = (AnimationClip)ClipBuilder.ResolveObject(context, reference, typeof(AnimationClip), out path);
            if (path.Length == 0)
            {
                throw ClipBuilder.Invalid($"'{reference}' is a clip that is not an asset: it exists only in the memory of the editor.", "Give the path of an animation clip file.");
            }

            return asset;
        }

        // The objects of the memory are dropped, and Unity reads the file again.
        private static void Forget(AnimationClip clip, string path)
        {
            Resources.UnloadAsset(clip);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        private static void RequireEditable(AnimationClip clip, string path)
        {
            if (!AssetDatabase.IsNativeAsset(clip))
            {
                throw new ToolException(
                    ToolErrorCodes.ClipReadOnly,
                    $"The clip '{clip.name}' comes from '{path}'. Unity makes it again from that file at every import, so a change would be lost.",
                    "Make a copy of it with create_animation_clip: 'source' takes this clip, and 'tracks' are applied on top. Then use the copy.");
            }
        }

        private static ClipChangeResult Result(AnimationClip clip, string path, ClipPlan plan)
        {
            return new ClipChangeResult
            {
                Asset = AssetQueryTools.Describe(path),
                Length = clip.length,
                Loop = clip.isLooping,
                Tracks = AnimationUtility.GetCurveBindings(clip).Length + AnimationUtility.GetObjectReferenceCurveBindings(clip).Length,
                Events = AnimationUtility.GetAnimationEvents(clip).Length,
                Added = plan.Added,
                Changed = plan.Changed,
                Removed = plan.Removed,
                Warnings = plan.Warnings.Count > 0 ? plan.Warnings : null
            };
        }
    }
}
