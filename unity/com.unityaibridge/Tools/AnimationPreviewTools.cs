#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class AnimationValidation
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public AssetEntry Controller { get; set; } = new AssetEntry();

        /// <summary>No issue was found.</summary>
        public bool Ok { get; set; }

        /// <summary>The clips that the states of the controller play.</summary>
        public int Clips { get; set; }

        public int States { get; set; }

        public int Total { get; set; }

        /// <summary>The number of issues for each code.</summary>
        public Dictionary<string, int> ByCode { get; set; } = new Dictionary<string, int>();

        public List<AnimationIssue> Issues { get; set; } = new List<AnimationIssue>();

        public string? NextCursor { get; set; }

        public string? Note { get; set; }
    }

    public sealed class PreviewMoment
    {
        /// <summary>The number on the picture, from 1.</summary>
        public int Index { get; set; }

        public float Time { get; set; }
    }

    public sealed class AnimationPreviewInfo
    {
        public string Clip { get; set; } = "";

        public float Length { get; set; }

        /// <summary>The moments in the order of the pictures, left to right and top down.</summary>
        public List<PreviewMoment> Moments { get; set; } = new List<PreviewMoment>();

        public int Columns { get; set; }

        public int Rows { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>The camera of the scene that took the pictures; null for the temporary one.</summary>
        public string? Camera { get; set; }

        /// <summary>How many tracks of the clip do nothing on the object; absent when all work.</summary>
        public int? UnboundTracks { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Checks the animation of an object, and shows it as pictures without starting the game.</summary>
    public static class AnimationPreviewTools
    {
        private const string Category = "Animation";
        private const int DefaultMoments = 6;
        private const int DefaultSize = 1024;
        private const float DefaultAspect = 4f / 3f;
        private const float DefaultYaw = 45;
        private const float DefaultPitch = 30;
        private static readonly Color Background = new Color(0.19f, 0.19f, 0.19f, 1);

        /// <summary>For tests: called with the number of the moment after the object is put into its pose and before the picture is taken.</summary>
        internal static Action<int>? AfterSample { get; set; }

        [BridgeTool(
            "validate_animation",
            "Checks the animation of an object, which Unity never reports: it just does nothing. Takes the controller of the Animator of the object and finds "
            + "MISSING_BINDING (a track of a clip whose object, component or property is not there), UNREACHABLE_STATE (nothing leads to the state), "
            + "MISSING_MOTION (a state or a blend tree child without a clip) and UNKNOWN_PARAMETER (a transition, a state or a blend tree uses a parameter that the controller does not have). "
            + "Tracks of humanoid clips are not checked: they name muscles. Every issue says what to do.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Edit)]
        public static AnimationValidation ValidateAnimation(
            ToolContext context,
            [ToolParam("The object that has the Animator, or its prefab: the paths of the tracks start there.")] string target,
            [ToolParam("The most issues to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var go = ClipBuilder.ResolveRoot(context, target, nameof(target));
            var animator = go.GetComponent<Animator>();
            if (animator == null)
            {
                var children = go.GetComponentsInChildren<Animator>(true).Select(a => a.name).Take(5).ToList();
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' has no Animator.",
                    children.Count > 0
                        ? $"Objects below it have one: {string.Join(", ", children)}. Use one of them as 'target'."
                        : "Give it one with set_animator.");
            }

            var check = AnimationValidator.Validate(context, animator);
            var path = AssetDatabase.GetAssetPath(check.Controller);
            var shown = Paging.Slice(check.Issues, page, out var next);
            ToolLog.Trace(
                $"Animation of '{go.name}' checked: {check.Issues.Count} issues ({string.Join(", ", ByCode(check.Issues).Select(c => c.Key + " " + c.Value))}), "
                + $"{check.Clips} clips, {check.States} states.");
            return new AnimationValidation
            {
                GameObject = ComponentTools.RefOf(context, go),
                Controller = AssetQueryTools.Describe(path),
                Ok = check.Issues.Count == 0,
                Clips = check.Clips,
                States = check.States,
                Total = check.Issues.Count,
                ByCode = ByCode(check.Issues),
                Issues = shown,
                NextCursor = next,
                Note = check.HumanClips > 0 ? $"{check.HumanClips} clips of humanoid rigs were not checked: their tracks name muscles, not objects." : null
            };
        }

        [BridgeTool(
            "preview_animation",
            "Shows a clip on an object as a grid of pictures, one for each moment, without starting the game. The object is put into the pose of the clip at each moment "
            + "with the animation mode of the editor, and is back where it was when the call ends; the scene is not changed. "
            + "Without 'camera' a temporary camera looks at the object from the front (a sprite) or from a corner (a model), and does not move between the moments, "
            + "so the movement can be seen. It draws only this object and its children, without the rest of the scene, so that nothing hides the object; "
            + "'camera' shows everything that this camera sees. Refused while the Animation window records or previews: the editor has only one animation mode.",
            Category = Category, Access = AccessLevel.ReadOnly, Modes = ToolModes.Edit)]
        public static ToolResult PreviewAnimation(
            ToolContext context,
            [ToolParam("The object that has the Animator, or the object that the clip animates: the paths of its tracks start there. An object of an open scene.")] string target,
            [ToolParam("The clip: a path such as Assets/Anim/Run.anim, a guid or an id; Assets/Models/Hero.fbx#Run for one clip of a model file.")] string clip,
            [ToolParam("The moments in seconds, from 1 to 9, each from 0 to the length of the clip. Default: 6 moments spread over the clip.")] List<float>? times = null,
            [ToolParam("A camera of the scene, by id or scene path. Default: a temporary camera that frames the object and draws nothing else.")] string? camera = null,
            [ToolParam("The longer side of the whole picture in pixels, from 64 to 2048.")] int maxSize = DefaultSize)
        {
            ScreenshotTools.CheckSize(maxSize);
            ScreenshotTools.RequireGraphics();
            var root = ClipBuilder.ResolveRoot(context, target, nameof(target));
            SceneAccess.RequireSceneObject(root, target);
            if (EditorSceneManager.IsPreviewScene(root.scene))
            {
                throw ClipBuilder.Invalid(
                    $"'{target}' is in Prefab Mode, which the temporary camera does not draw.",
                    "Place an instance of the prefab in a scene and preview that.");
            }

            var asset = (AnimationClip)ClipBuilder.ResolveObject(context, clip, typeof(AnimationClip), out var assetPath);
            var moments = Moments(times, asset);
            var viewpoint = camera == null ? null : ScreenshotTools.FindCamera(context, camera);
            if (AnimationUtility.GetObjectReferenceCurveBindings(asset).Length > 0 && root.GetComponent<Animator>() == null)
            {
                throw ClipBuilder.Invalid(
                    $"The clip '{asset.name}' changes references, such as sprites, and Unity applies those only to an object that has an Animator. '{target}' has none.",
                    "Give it one with set_animator.");
            }

            var unbound = Unbound(root, asset);
            if (AnimationMode.InAnimationMode())
            {
                ToolLog.Trace($"Animation preview of '{root.name}' with '{asset.name}' refused: the editor is in animation mode already.");
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The editor is in animation mode: the Animation window is recording or previewing, and the editor has only one animation mode.",
                    "Stop the recording or the preview in the Animation window, then call again.");
            }

            var aspect = viewpoint != null ? viewpoint.aspect : DefaultAspect;
            var full = SceneRenderer.Size(aspect, maxSize);
            var tile = GameSequence.TileSize(moments.Count, full.x, full.y, maxSize);
            var tiles = new List<(Color32[] Pixels, string Label)>();
            string? note = null;
            // Otherwise Unity works the bones out once a frame, and all the pictures, which are taken in one, have the same pose.
            var skins = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => !s.forceMatrixRecalculationPerRender).ToList();
            skins.ForEach(s => s.forceMatrixRecalculationPerRender = true);
            // Whatever happens, the object must leave the pose: the animation mode is ended in every case.
            AnimationMode.StartAnimationMode();
            try
            {
                if (viewpoint != null)
                {
                    Shoot(root, asset, moments, viewpoint, tile, tiles);
                }
                else
                {
                    note = SceneRenderer.WithCamera(own =>
                    {
                        var seen = Frame(own, root, asset, moments, aspect);
                        SceneRenderer.DrawOnly(root, () => Shoot(root, asset, moments, own, tile, tiles));
                        return seen;
                    });
                }
            }
            finally
            {
                AnimationMode.StopAnimationMode();
                foreach (var skin in skins.Where(s => s != null))
                {
                    skin.forceMatrixRecalculationPerRender = false;
                }
            }

            var png = GameSequence.ComposeGrid(tiles, tile.x, tile.y, out var size);
            var layout = GameSequence.Layout(moments.Count);
            ToolLog.Trace(
                $"Animation preview of '{root.name}' with {assetPath}: {moments.Count} moments ({string.Join(" ", moments.Select(Format))}), "
                + $"camera {(viewpoint != null ? "'" + viewpoint.name + "'" : "temporary")}, {size.x}x{size.y}, {unbound} tracks do nothing.");
            return ToolResult.Image(png, new AnimationPreviewInfo
            {
                Clip = ClipBuilder.ReferenceTo(context, asset) ?? asset.name,
                Length = asset.length,
                Moments = moments.Select((t, i) => new PreviewMoment { Index = i + 1, Time = t }).ToList(),
                Columns = layout.x,
                Rows = layout.y,
                Width = size.x,
                Height = size.y,
                Camera = viewpoint != null ? viewpoint.name : null,
                UnboundTracks = unbound > 0 ? unbound : (int?)null,
                Note = (unbound > 0 ? $"{unbound} tracks of the clip do nothing on this object: validate_animation tells which. " : "") + note
            });
        }

        // ----- helpers -----

        private static Dictionary<string, int> ByCode(IEnumerable<AnimationIssue> issues)
        {
            return issues.GroupBy(i => i.Code).ToDictionary(g => g.Key, g => g.Count());
        }

        private static List<float> Moments(List<float>? times, AnimationClip clip)
        {
            var length = clip.length;
            if (times == null || times.Count == 0)
            {
                // A loop ends where it begins, so its end is not shown a second time.
                var count = length <= 0 ? 1 : DefaultMoments;
                return Enumerable.Range(0, count).Select(i => Round(clip.isLooping ? length * i / count : count == 1 ? 0 : length * i / (count - 1))).ToList();
            }

            if (times.Count > GameSequence.MaxCount)
            {
                throw ClipBuilder.Invalid($"'times' has {times.Count} moments, and at most {GameSequence.MaxCount} fit into one picture.", "Call again for the other moments.");
            }

            foreach (var time in times)
            {
                if (float.IsNaN(time) || float.IsInfinity(time) || time < 0 || time > length + ClipBuilder.Epsilon)
                {
                    throw ClipBuilder.Invalid(
                        $"The moment {Format(time)} s is outside of the clip '{clip.name}', which is {Format(length)} s long.",
                        "Give moments from 0 to the length of the clip.");
                }
            }

            return times.Select(t => Math.Min(t, length)).ToList();
        }

        // Every track that does nothing on the object, so that the picture does not mislead.
        private static int Unbound(GameObject root, AnimationClip clip)
        {
            var scope = new BindingScope(root);
            return ClipBuilder.Tracks(clip).Count(t => ClipBuilder.ProblemOf(scope, clip, t.Binding) != null);
        }

        // Unity asks for these two calls around every sample: without them it does not note what the sample changes.
        private static void Sample(GameObject root, AnimationClip clip, float time)
        {
            AnimationMode.BeginSampling();
            try
            {
                AnimationMode.SampleAnimationClip(root, clip, time);
            }
            finally
            {
                AnimationMode.EndSampling();
            }
        }

        // The camera stays where it is for all the moments, and has the object in the picture at each of them.
        private static string? Frame(Camera own, GameObject root, AnimationClip clip, List<float> moments, float aspect)
        {
            Bounds? all = null;
            foreach (var time in moments)
            {
                Sample(root, clip, time);
                if (SceneRenderer.PosedBoundsOf(root) is { } bounds)
                {
                    if (all == null)
                    {
                        all = bounds;
                    }
                    else
                    {
                        var sum = all.Value;
                        sum.Encapsulate(bounds);
                        all = sum;
                    }
                }
            }

            var flat = root.GetComponentsInChildren<Renderer>().Where(r => r.enabled).All(r => r is SpriteRenderer);
            own.clearFlags = CameraClearFlags.SolidColor;
            own.backgroundColor = Background;
            SceneRenderer.Frame(own, all ?? new Bounds(root.transform.position, Vector3.one * 2), flat ? 0 : DefaultYaw, flat ? 0 : DefaultPitch, aspect, false);
            return all == null ? "The object draws nothing at any of the moments. The pictures show the place where it is." : null;
        }

        private static void Shoot(
            GameObject root, AnimationClip clip, List<float> moments, Camera camera, Vector2Int tile, List<(Color32[] Pixels, string Label)> tiles)
        {
            for (var i = 0; i < moments.Count; i++)
            {
                Sample(root, clip, moments[i]);
                AfterSample?.Invoke(i);
                var picture = SceneRenderer.Capture(camera, tile.x, tile.y);
                try
                {
                    tiles.Add((picture.GetPixels32(), $"#{i + 1} t={moments[i].ToString("F2", CultureInfo.InvariantCulture)}s"));
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(picture);
                }
            }
        }

        private static float Round(float value)
        {
            return (float)Math.Round(value, 3);
        }

        private static string Format(float value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
