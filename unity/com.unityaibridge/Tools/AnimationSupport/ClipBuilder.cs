#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One curve of numbers that a call writes.</summary>
    internal sealed class PlannedCurve
    {
        public EditorCurveBinding Binding { get; set; }

        public AnimationCurve Curve { get; set; } = new AnimationCurve();
    }

    /// <summary>One curve of references, such as the sprites of a flipbook, that a call writes.</summary>
    internal sealed class PlannedReference
    {
        public EditorCurveBinding Binding { get; set; }

        public ObjectReferenceKeyframe[] Keys { get; set; } = Array.Empty<ObjectReferenceKeyframe>();
    }

    internal sealed class PlannedRemoval
    {
        public EditorCurveBinding Binding { get; set; }

        public bool IsReference { get; set; }

        /// <summary>The track itself stays: it is written again in the same call.</summary>
        public bool IsRewritten { get; set; }
    }

    /// <summary>What a call changes in a clip. Fully checked: making it changes nothing.</summary>
    internal sealed class ClipPlan
    {
        public List<PlannedCurve> Curves { get; } = new List<PlannedCurve>();

        public List<PlannedReference> References { get; } = new List<PlannedReference>();

        public List<PlannedRemoval> Removals { get; } = new List<PlannedRemoval>();

        public List<AnimationEvent>? Events { get; set; }

        public bool? Loop { get; set; }

        /// <summary>Set when the length was given: tracks that end earlier hold their last value up to it.</summary>
        public float? ExtendTo { get; set; }

        public List<TrackId> Added { get; } = new List<TrackId>();

        public List<TrackId> Changed { get; } = new List<TrackId>();

        public List<TrackId> Removed { get; } = new List<TrackId>();

        public List<string> Warnings { get; } = new List<string>();
    }

    internal sealed class ClipRequest
    {
        /// <summary>The object with the Animator: the paths of the tracks start there. Null when no track is given.</summary>
        public GameObject? Root { get; set; }

        /// <summary>The clip that is changed; null for a new one.</summary>
        public AnimationClip? Existing { get; set; }

        public List<ClipTrack>? Tracks { get; set; }

        public List<TrackRemoval>? Removals { get; set; }

        public float? Length { get; set; }

        public bool? Loop { get; set; }

        public List<ClipEvent>? Events { get; set; }
    }

    /// <summary>What an animated property is on an object, found among the bindings that Unity offers for it.</summary>
    internal sealed class BoundTrack
    {
        public EditorCurveBinding Binding { get; set; }

        public bool IsReference { get; set; }

        public Type ValueType { get; set; } = typeof(float);
    }

    /// <summary>The bindings that Unity offers for the objects under one root, found once per object.</summary>
    internal sealed class BindingScope
    {
        private readonly Dictionary<string, EditorCurveBinding[]?> _cache = new Dictionary<string, EditorCurveBinding[]?>();
        private readonly Dictionary<string, GameObject> _objects = new Dictionary<string, GameObject>();

        public BindingScope(GameObject root)
        {
            Root = root;
            // By the path that Unity itself gives to an object: Transform.Find does not find a name with a slash.
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                var path = AnimationUtility.CalculateTransformPath(transform, root.transform);
                if (!_objects.ContainsKey(path))
                {
                    // Of several objects with one path Unity animates the first.
                    _objects[path] = transform.gameObject;
                }
            }
        }

        public GameObject Root { get; }

        /// <returns>Null when there is no object at the path.</returns>
        public GameObject? Find(string path)
        {
            return _objects.TryGetValue(path, out var found) ? found : null;
        }

        /// <returns>Null when there is no object at the path.</returns>
        public EditorCurveBinding[]? At(string path)
        {
            if (_cache.TryGetValue(path, out var cached))
            {
                return cached;
            }

            var found = Find(path);
            var bindings = found == null ? null : AnimationUtility.GetAnimatableBindings(found, Root);
            _cache[path] = bindings;
            return bindings;
        }

        public IEnumerable<string> Paths()
        {
            return _objects.Keys.Where(p => p.Length > 0);
        }
    }

    /// <summary>
    /// Turns tracks of keys into curves of an animation clip, and a clip back into tracks. Everything is checked against the
    /// objects first, because a wrong path or property does not fail in Unity: the animation just does nothing.
    /// </summary>
    internal static class ClipBuilder
    {
        /// <summary>Times closer than this are the same moment.</summary>
        public const float Epsilon = 1e-5f;

        public const int MaxKeysShown = 200;

        private const float DefaultFrameRate = 60;
        private const int MaxListed = 10;
        private const int MaxProperties = 25;
        private const string EulerPrefix = "localEulerAnglesRaw.";
        private const string QuaternionPrefix = "m_LocalRotation.";
        private const string PositionPrefix = "m_LocalPosition.";
        private const string ScalePrefix = "m_LocalScale.";
        private const string RotationGroup = "rotation";
        private const string StringKind = "string";
        private const string IntKind = "int";
        private const string FloatKind = "float";
        private const string ObjectKind = "object";
        private const string Auto = "auto";
        private const string Linear = "linear";
        private const string Constant = "constant";
        private const string Free = "free";

        // Names of rotations in degrees with an older interpolation. Unity lists such curves as quaternions.
        private static readonly string[] OldEulerPrefixes = { "localEulerAngles.", "localEulerAnglesBaked." };

        private static readonly string[] VectorPrefixes = { PositionPrefix, ScalePrefix, EulerPrefix };

        private static readonly string[] Axes = { "x", "y", "z" };

        // The name of a Transform property as agents write it, and as the clip stores it. Rotation is stored as euler angles
        // in degrees, as the Animation window does; Unity itself lists only the quaternion.
        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> AliasNames = new Dictionary<string, string>();

        private static readonly Regex FunctionName = new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        static ClipBuilder()
        {
            foreach (var axis in Axes)
            {
                Alias("position." + axis, PositionPrefix + axis);
                Alias("rotation." + axis, EulerPrefix + axis);
                Alias("scale." + axis, ScalePrefix + axis);
                foreach (var old in OldEulerPrefixes)
                {
                    Aliases[(old + axis).ToLowerInvariant()] = EulerPrefix + axis;
                }
            }
        }

        // ----- names -----

        /// <summary>The property name as the agent sees it: position.x instead of m_LocalPosition.x.</summary>
        public static string ShownName(Type type, string stored)
        {
            return IsTransformLike(type) && AliasNames.TryGetValue(stored, out var shown) ? shown : stored;
        }

        public static TrackId IdOf(EditorCurveBinding binding)
        {
            return new TrackId { Path = binding.path, Component = binding.type.Name, Property = ShownName(binding.type, binding.propertyName) };
        }

        public static string Describe(TrackId id)
        {
            return $"{(id.Path.Length == 0 ? "(target)" : id.Path)}:{id.Component}.{id.Property}";
        }

        /// <summary>The known name that is nearest to the given one, when any is near.</summary>
        public static string? Closest(string name, IEnumerable<string> known)
        {
            var wanted = Normalize(name);
            string? best = null;
            var bestDistance = int.MaxValue;
            foreach (var candidate in known.Distinct())
            {
                var other = Normalize(candidate);
                var distance = Distance(wanted, other);
                if ((distance == 0 || distance * 2 < Math.Max(wanted.Length, other.Length)) && distance < bestDistance)
                {
                    best = candidate;
                    bestDistance = distance;
                }
            }

            return best;
        }

        // ----- references to assets -----

        /// <summary>
        /// Finds an asset of the type: by path, or by guid, or an object of the asset by its id. A file with several objects
        /// of the type, such as a sprite sheet or a model with clips, needs the name of the one: <c>Assets/Hero.png#Hero_3</c>.
        /// </summary>
        /// <param name="path">The file that holds the object.</param>
        /// <exception cref="ToolException">Nothing or more than one object matches.</exception>
        public static Object ResolveObject(ToolContext context, string reference, Type wanted, out string path)
        {
            var text = (reference ?? "").Trim();
            if (text.Length == 0)
            {
                throw Invalid($"The reference to the {wanted.Name} is empty.", "Give an asset path such as Assets/Art/Hero.png, or an id.");
            }

            var file = text;
            string? name = null;
            var hash = text.LastIndexOf('#');
            if (hash > 0 && text.IndexOf("#/", StringComparison.Ordinal) < 0 && IsAssetPath(text) && !AssetDatabase.AssetPathExists(text))
            {
                file = text.Substring(0, hash);
                name = text.Substring(hash + 1);
            }

            var byPath = (IsAssetPath(file) && file.IndexOf("#/", StringComparison.Ordinal) < 0) || (file.Length == 32 && file.All(Uri.IsHexDigit));
            if (!byPath)
            {
                var found = context.Objects.Resolve<Object>(text);
                if (!wanted.IsInstanceOfType(found))
                {
                    throw Invalid($"'{text}' is a {found.GetType().Name}, not a {wanted.Name}.");
                }

                path = AssetDatabase.GetAssetPath(found);
                return found;
            }

            var asset = AssetQueryTools.ResolvePath(context, file);
            path = asset;
            var all = AssetDatabase.LoadAllAssetsAtPath(asset)
                .Where(o => o != null && wanted.IsInstanceOfType(o) && !o.name.StartsWith("__preview__", StringComparison.Ordinal)).ToList();
            var candidates = name == null ? all : all.Where(o => o.name == name).ToList();
            if (name != null && candidates.Count == 0)
            {
                // The space at the end of a name was cut off above.
                candidates = all.Where(o => o.name.Trim() == name.Trim()).ToList();
            }

            if (wanted == typeof(Object) && candidates.Count > 1)
            {
                // Anything fits: the path alone means the asset itself, and a name means an object inside of it.
                var main = AssetDatabase.LoadMainAssetAtPath(asset);
                candidates = candidates.Where(c => (c == main) == (name == null)).ToList();
            }

            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            if (candidates.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    name == null ? $"'{asset}' has no {wanted.Name}." : $"'{asset}' has no {wanted.Name} named '{name}'.",
                    all.Count > 0 ? $"It has: {string.Join(", ", all.Take(MaxListed).Select(o => $"{asset}#{o.name}"))}." : null);
            }

            throw new ToolException(
                ToolErrorCodes.AmbiguousObject,
                $"'{asset}' has {candidates.Count} objects of the type {wanted.Name}: {string.Join(", ", candidates.Take(MaxListed).Select(o => o.name))}"
                + $"{(candidates.Count > MaxListed ? ", ..." : "")}.",
                $"Add the name: {asset}#{candidates[0].name}.");
        }

        /// <summary>A reference in the form that <see cref="ResolveObject"/> takes.</summary>
        public static string? ReferenceTo(ToolContext context, Object? value)
        {
            if (value == null)
            {
                return null;
            }

            var path = AssetDatabase.GetAssetPath(value);
            if (path.Length > 0)
            {
                if (AssetDatabase.IsMainAsset(value))
                {
                    return path;
                }

                var sameName = AssetDatabase.LoadAllAssetsAtPath(path).Count(o => o != null && o.name == value.name && o.GetType() == value.GetType());
                if (sameName == 1 && value.name.Length > 0 && value.name.IndexOf('#') < 0)
                {
                    return path + "#" + value.name;
                }
            }

            return context.Objects.GetId(value);
        }

        /// <summary>The object with the Animator, from an object or a component.</summary>
        public static GameObject ResolveRoot(ToolContext context, string reference, string parameter)
        {
            var found = context.Objects.Resolve<Object>(reference);
            return found switch
            {
                GameObject go => go,
                Component component => component.gameObject,
                _ => throw Invalid($"'{parameter}' is a {found.GetType().Name}, not an object of a scene or a prefab.", "Give the object that has the Animator, or a prefab.")
            };
        }

        // ----- the plan of a call -----

        /// <exception cref="ToolException">Anything in the request is wrong. Nothing was changed.</exception>
        public static ClipPlan Plan(ToolContext context, ClipRequest request)
        {
            var plan = new ClipPlan();
            var tracks = request.Tracks ?? new List<ClipTrack>();
            if (request.Length is { } given && (float.IsNaN(given) || float.IsInfinity(given) || given <= 0))
            {
                throw Invalid($"'length' must be a number above 0, got {given.ToString(CultureInfo.InvariantCulture)}.", "The length is in seconds.");
            }

            if (tracks.Count > 0 && request.Root == null)
            {
                throw Invalid(
                    "'tracks' need 'target': the object that has the Animator, or a prefab of it.",
                    "A track whose path or property does not exist in the object is ignored by the animation without a message, so the tracks are checked against it.");
            }

            var scope = request.Root == null ? null : new BindingScope(request.Root);
            var clip = request.Existing;
            var frame = 1f / (clip != null && clip.frameRate > 0 ? clip.frameRate : DefaultFrameRate);
            var existing = clip == null
                ? new List<PlannedRemoval>()
                : AnimationUtility.GetCurveBindings(clip).Select(b => new PlannedRemoval { Binding = b })
                    .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(b => new PlannedRemoval { Binding = b, IsReference = true })).ToList();

            var prepared = tracks.Select((t, i) => Prepare(context, scope!, t, i)).ToList();
            for (var i = 0; i < prepared.Count; i++)
            {
                var twin = prepared.Take(i).FirstOrDefault(p => KeyOf(p.Binding) == KeyOf(prepared[i].Binding));
                if (twin != null)
                {
                    throw Invalid($"'tracks' has the track {Describe(prepared[i].Id)} twice.", "Put all keys of a track into one entry.");
                }
            }

            foreach (var removal in PlanRemovals(context, request.Removals, existing))
            {
                var clash = prepared.FirstOrDefault(p => KeyOf(p.Binding) == KeyOf(removal.Binding));
                if (clash != null)
                {
                    throw Invalid($"The track {Describe(clash.Id)} is both in 'tracks' and in 'removeTracks'.", "Give it in one of them.");
                }

                Remove(plan, removal);
            }

            ReplaceQuaternions(plan, prepared, existing);
            CompleteAxes(plan, prepared, existing, scope, clip);
            WarnOfLostAxes(plan, prepared, existing);
            foreach (var other in existing.Where(e => prepared.Any(p => KeyOf(p.Binding) == KeyOf(e.Binding) && p.Binding.type != e.Binding.type)))
            {
                // The same track under the other class: a RectTransform is a Transform.
                plan.Removals.Add(new PlannedRemoval { Binding = other.Binding, IsRewritten = true });
            }

            plan.Removed.AddRange(plan.Removals.Where(r => !r.IsRewritten).Select(r => IdOf(r.Binding)));

            var (keptEnd, keptWho) = EndOfKept(clip, existing, plan, prepared, frame);
            var newEnd = prepared.Count == 0 ? 0 : prepared.Max(p => EndOf(p, frame));
            var contentEnd = Math.Max(keptEnd, newEnd);
            if (request.Length is { } wanted && contentEnd > wanted + Epsilon)
            {
                var late = prepared.FirstOrDefault(p => EndOf(p, frame) > wanted + Epsilon);
                throw late != null
                    ? Invalid(
                        $"The track {Describe(late.Id)} has a key at {Format(late.Keys[late.Keys.Count - 1].Time)} s, after the length {Format(wanted)} s"
                        + (late.IsReference ? $": a reference is shown for one frame ({Format(frame)} s) after its key, so the last key can be at {Format(wanted - frame)} s at the latest." : "."),
                        "Move the key, or give a longer length.")
                    : Invalid(
                        $"The track {keptWho} has a key at {Format(keptEnd)} s, after the length {Format(wanted)} s.",
                        "Give a longer length, replace that track with shorter keys in 'tracks', or remove it with 'removeTracks'.");
            }

            var present = clip == null ? new List<AnimationEvent>() : AnimationUtility.GetAnimationEvents(clip).ToList();
            var events = request.Events == null ? null : BuildEvents(context, request.Events, present);
            // Unity makes a clip as long as its latest event when the keys end before it.
            var lastEvent = (events ?? present).OrderBy(e => e.time).LastOrDefault();
            var length = request.Length ?? Math.Max(contentEnd, lastEvent?.time ?? 0);
            var lateEvent = request.Length != null ? (events ?? present).FirstOrDefault(e => e.time > length + Epsilon) : null;
            if (lateEvent != null)
            {
                throw Invalid(
                    $"The event '{lateEvent.functionName}' is at {Format(lateEvent.time)} s, after the end of the clip at {Format(length)} s.",
                    "Move the event, or give a longer length: an event after the end never fires.");
            }

            if (events == null && request.Length == null && contentEnd > 0 && lastEvent != null && lastEvent.time > contentEnd + Epsilon)
            {
                plan.Warnings.Add(
                    $"The tracks end at {Format(contentEnd)} s, but the event '{lastEvent.functionName}' at {Format(lastEvent.time)} s keeps the clip {Format(length)} s long. "
                    + "Give 'events' to move or remove it.");
            }

            plan.Events = events;
            plan.Loop = request.Loop;
            plan.ExtendTo = request.Length;
            foreach (var track in prepared)
            {
                Finish(plan, track, length, frame, existing);
            }

            if (request.Length != null && length > 0 && prepared.Count == 0 && existing.Count == 0)
            {
                plan.Warnings.Add("The clip has no tracks, so its length is 0 until a track is added.");
            }

            return plan;
        }

        /// <summary>Changes the clip as planned. Call only with a plan made for this clip.</summary>
        public static void Apply(AnimationClip clip, ClipPlan plan)
        {
            foreach (var removal in plan.Removals)
            {
                if (removal.IsReference)
                {
                    AnimationUtility.SetObjectReferenceCurve(clip, removal.Binding, null);
                }
                else
                {
                    AnimationUtility.SetEditorCurve(clip, removal.Binding, null);
                }
            }

            if (plan.ExtendTo is { } to)
            {
                Extend(clip, plan, to, 1f / (clip.frameRate > 0 ? clip.frameRate : DefaultFrameRate));
            }

            if (plan.Curves.Count > 0)
            {
                AnimationUtility.SetEditorCurves(clip, plan.Curves.Select(c => c.Binding).ToArray(), plan.Curves.Select(c => c.Curve).ToArray());
            }

            foreach (var reference in plan.References)
            {
                AnimationUtility.SetObjectReferenceCurve(clip, reference.Binding, reference.Keys);
            }

            if (plan.Events != null)
            {
                AnimationUtility.SetAnimationEvents(clip, plan.Events.ToArray());
            }

            if (plan.Loop is { } loop)
            {
                // After the curves: the settings also hold the start and the end of the clip.
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = loop;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }
        }

        // ----- reading -----

        /// <summary>The bindings of the clip, those of curves of numbers first, in the order of the path.</summary>
        public static List<(EditorCurveBinding Binding, bool IsReference)> Tracks(AnimationClip clip)
        {
            return AnimationUtility.GetCurveBindings(clip).Select(b => (b, false))
                .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(b => (b, true)))
                .OrderBy(t => t.Item1.path, StringComparer.Ordinal).ThenBy(t => t.Item1.type.Name, StringComparer.Ordinal)
                .ThenBy(t => ShownName(t.Item1.type, t.Item1.propertyName), StringComparer.Ordinal).ToList();
        }

        public static ClipTrackInfo ReadTrack(ToolContext context, AnimationClip clip, EditorCurveBinding binding, bool isReference, int firstKey)
        {
            var info = new ClipTrackInfo { Path = binding.path, Component = binding.type.Name, Property = ShownName(binding.type, binding.propertyName) };
            if (isReference)
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                info.KeyCount = keys.Length;
                info.Keys = keys.Skip(firstKey).Take(MaxKeysShown).Select(k => new ClipKeyInfo
                {
                    Time = Round(k.time),
                    Value = ReferenceTo(context, k.value) is { } reference ? new JValue(reference) : JValue.CreateNull(),
                    Tangent = Constant
                }).ToList();
            }
            else
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                info.KeyCount = curve.length;
                info.Keys = Enumerable.Range(firstKey, Math.Max(0, Math.Min(curve.length - firstKey, MaxKeysShown))).Select(i => new ClipKeyInfo
                {
                    Time = Round(curve[i].time), Value = new JValue(Round(curve[i].value)), Tangent = TangentOf(curve, i)
                }).ToList();
            }

            info.KeysTruncated = info.KeyCount > firstKey + info.Keys.Count ? true : (bool?)null;
            return info;
        }

        public static List<ClipEventInfo> ReadEvents(ToolContext context, AnimationClip clip)
        {
            return AnimationUtility.GetAnimationEvents(clip).Select(e => new ClipEventInfo
            {
                Time = Round(e.time), Function = e.functionName, Argument = ArgumentOf(context, e), Optional = IsOptional(e) ? true : (bool?)null
            }).ToList();
        }

        // One value is shown as it is, and several, which only a method that takes the whole event can read, by their kinds.
        private static JToken? ArgumentOf(ToolContext context, AnimationEvent item)
        {
            var hasText = !string.IsNullOrEmpty(item.stringParameter);
            var target = item.objectReferenceParameter;
            // A number is written as both kinds, because the event does not know what its method takes.
            var isNumber = item.floatParameter == 0 || item.intParameter == 0 || item.intParameter == ToInt(item.floatParameter);
            if (!hasText && target == null && isNumber)
            {
                return item.floatParameter == 0 && item.intParameter == 0 ? null
                    : item.floatParameter == 0 || item.floatParameter == item.intParameter ? new JValue(item.intParameter)
                    : new JValue(Round(item.floatParameter));
            }

            if (hasText && target == null && item.floatParameter == 0 && item.intParameter == 0)
            {
                return new JValue(item.stringParameter);
            }

            var all = new JObject();
            if (hasText)
            {
                all[StringKind] = item.stringParameter;
            }

            if (item.intParameter != 0)
            {
                all[IntKind] = item.intParameter;
            }

            if (item.floatParameter != 0)
            {
                all[FloatKind] = Round(item.floatParameter);
            }

            if (target != null)
            {
                all[ObjectKind] = ObjectReferenceTo(context, target);
            }

            return all;
        }

        // A name alone may lead to several objects of a file, such as a texture and its sprite.
        private static string? ObjectReferenceTo(ToolContext context, Object value)
        {
            var reference = ReferenceTo(context, value);
            try
            {
                return ResolveObject(context, reference!, typeof(Object), out _) == value ? reference : context.Objects.GetId(value);
            }
            catch (ToolException)
            {
                return context.Objects.GetId(value);
            }
        }

        /// <summary>False for tracks that name muscles and other parts of an Animator: they are not properties of the objects below it.</summary>
        public static bool CanBeChecked(AnimationClip clip, EditorCurveBinding binding)
        {
            return !clip.isHumanMotion && binding.type != typeof(Animator);
        }

        /// <summary>Why the track does not work on the object, or null when it does or cannot be checked.</summary>
        public static string? ProblemOf(BindingScope scope, AnimationClip clip, EditorCurveBinding binding)
        {
            return CanBeChecked(clip, binding) && TryBind(scope, binding.path, binding.type, binding.propertyName, out var failure) == null ? failure!.Message : null;
        }

        // ----- tracks -----

        private sealed class PreparedKey
        {
            public float Time { get; set; }

            public float Number { get; set; }

            public Object? Reference { get; set; }

            public string Tangent { get; set; } = Auto;
        }

        private sealed class PreparedTrack
        {
            public TrackId Id { get; set; } = new TrackId();

            public EditorCurveBinding Binding { get; set; }

            public bool IsReference { get; set; }

            public bool Discrete { get; set; }

            /// <summary>The clip has the track already, and it only gets the new length: not worth a word in the answer.</summary>
            public bool IsFitted { get; set; }

            public List<PreparedKey> Keys { get; set; } = new List<PreparedKey>();
        }

        private static PreparedTrack Prepare(ToolContext context, BindingScope scope, ClipTrack track, int index)
        {
            var label = $"tracks[{index}]";
            var path = NormalizePath(track.Path, label, p => scope.Find(p) != null);
            var type = ComponentType(context, track.Component, label);
            var property = (track.Property ?? "").Trim();
            if (property.Length == 0)
            {
                throw Invalid($"{label}.property is empty.", "Name the animated property, such as position.x, rotation.y, m_Sprite or m_Color.a.");
            }

            var stored = StoredName(type, property, label, false);
            if (type == typeof(RectTransform) && VectorPrefixes.Any(p => stored.StartsWith(p, StringComparison.Ordinal)))
            {
                type = typeof(Transform);
            }

            var bound = TryBind(scope, path, type, stored, out var failure)
                        ?? throw new ToolException(failure!.Code, $"{label}: {failure.Message}", failure.Hint);
            // Under the name of a RectTransform Unity does not play the position, and curves under both names spoil each other.
            var binding = GroupOf(bound.Binding) == null ? bound.Binding : EditorCurveBinding.FloatCurve(path, typeof(Transform), stored);
            var prepared = new PreparedTrack
            {
                Binding = binding,
                IsReference = bound.IsReference,
                Discrete = !bound.IsReference && IsDiscrete(bound.ValueType),
                Id = IdOf(binding)
            };

            var keys = track.Keys;
            if (keys == null || keys.Count == 0)
            {
                throw Invalid($"{label}.keys is empty.", "Give at least one key {time, value}.");
            }

            for (var i = 0; i < keys.Count; i++)
            {
                var keyLabel = $"{label}.keys[{i}]";
                var key = keys[i];
                if (float.IsNaN(key.Time) || float.IsInfinity(key.Time) || key.Time < 0)
                {
                    throw Invalid($"{keyLabel}.time must be a number from 0, got {key.Time.ToString(CultureInfo.InvariantCulture)}.", "The time is in seconds from the start of the clip.");
                }

                var tangent = ParseTangent(key.Tangent, keyLabel);
                var item = new PreparedKey { Time = key.Time, Tangent = tangent };
                if (bound.IsReference)
                {
                    if (tangent != Auto && tangent != Constant)
                    {
                        throw Invalid($"{keyLabel}.tangent '{key.Tangent}' does not fit a track of references.", "References change in steps: leave the tangent out.");
                    }

                    item.Tangent = Constant;
                    item.Reference = ReferenceOf(context, key.Value, bound.ValueType, keyLabel);
                }
                else
                {
                    item.Number = NumberOf(key.Value, keyLabel);
                    if (prepared.Discrete && tangent != Auto && tangent != Constant)
                    {
                        // Interpolating a switch gives values that it cannot have.
                        throw Invalid(
                            $"{keyLabel}.tangent '{key.Tangent}' does not fit {Describe(prepared.Id)}: its values are steps.",
                            "A bool, an int or an enum property takes only constant keys: leave the tangent out.");
                    }
                }

                prepared.Keys.Add(item);
            }

            prepared.Keys = prepared.Keys.OrderBy(k => k.Time).ToList();
            for (var i = 1; i < prepared.Keys.Count; i++)
            {
                if (prepared.Keys[i].Time - prepared.Keys[i - 1].Time < Epsilon)
                {
                    throw Invalid(
                        $"{label} has two keys at {Format(prepared.Keys[i].Time)} s.",
                        "A track has one value at a moment.");
                }
            }

            return prepared;
        }

        // Rotation is written as euler angles. A quaternion holds the three axes together, so it goes only when all of them are given.
        private static void ReplaceQuaternions(ClipPlan plan, List<PreparedTrack> prepared, List<PlannedRemoval> existing)
        {
            foreach (var group in prepared.Where(p => GroupOf(p.Binding) == RotationGroup).GroupBy(p => p.Binding.path))
            {
                var old = existing.Where(e => e.Binding.path == group.Key && GroupOf(e.Binding) == RotationGroup
                                              && !e.Binding.propertyName.StartsWith(EulerPrefix, StringComparison.Ordinal) && !IsRemoved(plan, e)).ToList();
                if (old.Count == 0)
                {
                    continue;
                }

                var where = group.Key.Length == 0 ? "the target" : $"'{group.Key}'";
                var missing = Axes.Where(a => group.All(p => p.Binding.propertyName != EulerPrefix + a)).Select(a => "rotation." + a).ToList();
                if (missing.Count > 0)
                {
                    throw Invalid(
                        $"The clip turns {where} with quaternion curves, which hold the three axes together. With {string.Join(" and ", group.Select(p => p.Id.Property))} alone "
                        + $"the motion of {string.Join(" and ", missing)} would be lost.",
                        "Give rotation.x, rotation.y and rotation.z together, with one key for an axis that does not move. "
                        + "Or remove the present rotation in the same call: 'removeTracks' with the property 'rotation'.");
                }

                old.ForEach(o => Remove(plan, o));
                plan.Warnings.Add($"The quaternion curves of the rotation of {where} were replaced: the rotation is written in degrees now.");
            }
        }

        // Unity plays position, rotation and scale as whole vectors: an axis without a curve is not left alone, it becomes 0, or 1 for a scale.
        private static void CompleteAxes(ClipPlan plan, List<PreparedTrack> prepared, List<PlannedRemoval> existing, BindingScope? scope, AnimationClip? clip)
        {
            foreach (var group in prepared.Where(p => GroupOf(p.Binding) != null).GroupBy(p => (p.Binding.path, Group: GroupOf(p.Binding)!)).ToList())
            {
                var path = group.Key.path;
                var first = group.First().Binding;
                var prefix = first.propertyName.Substring(0, first.propertyName.LastIndexOf('.') + 1);
                var transform = scope!.Find(path)!.transform;
                var values = prefix == PositionPrefix ? transform.localPosition
                    : prefix == ScalePrefix ? transform.localScale
                    : TransformUtils.GetInspectorRotation(transform);
                var added = new List<string>();
                for (var i = 0; i < Axes.Length; i++)
                {
                    var name = prefix + Axes[i];
                    if (group.Any(p => p.Binding.propertyName == name))
                    {
                        continue;
                    }

                    var binding = EditorCurveBinding.FloatCurve(path, first.type, name);
                    var kept = existing.FirstOrDefault(e => KeyOf(e.Binding) == KeyOf(binding) && !IsRemoved(plan, e));
                    var curve = kept == null ? null : AnimationUtility.GetEditorCurve(clip, kept.Binding);
                    if (curve != null && curve.keys.Any(k => k.value != curve[0].value || (k.outTangent != 0 && !float.IsInfinity(k.outTangent))))
                    {
                        if (kept!.Binding.type != binding.type)
                        {
                            // Curves of one vector under the names of both classes spoil each other.
                            plan.Removals.Add(new PlannedRemoval { Binding = kept.Binding, IsRewritten = true });
                            plan.Curves.Add(new PlannedCurve { Binding = binding, Curve = curve });
                        }

                        continue;
                    }

                    // An axis that only holds a value must not keep the clip longer than the ones that move.
                    prepared.Add(new PreparedTrack
                    {
                        Binding = binding,
                        Id = IdOf(binding),
                        IsFitted = curve != null,
                        Keys = new List<PreparedKey> { new PreparedKey { Time = group.Min(p => p.Keys[0].Time), Number = curve != null ? curve[0].value : values[i] } }
                    });
                    if (curve != null)
                    {
                        continue;
                    }

                    plan.Removals.RemoveAll(r => KeyOf(r.Binding) == KeyOf(binding));
                    added.Add($"{ShownName(first.type, name)} = {Format(values[i])}");
                }

                if (added.Count > 0)
                {
                    plan.Warnings.Add(
                        $"Unity animates the three axes of a {group.Key.Group} together and would set the ones without a track to {(prefix == ScalePrefix ? 1 : 0)}. "
                        + $"So {(path.Length == 0 ? "the target" : $"'{path}'")} also got tracks that hold its present values: {string.Join(", ", added)}.");
                }
            }
        }

        private static void WarnOfLostAxes(ClipPlan plan, List<PreparedTrack> prepared, List<PlannedRemoval> existing)
        {
            foreach (var group in plan.Removals.Where(r => GroupOf(r.Binding) != null).GroupBy(r => (r.Binding.path, Group: GroupOf(r.Binding)!)))
            {
                var left = existing.Where(e => e.Binding.path == group.Key.path && GroupOf(e.Binding) == group.Key.Group && !IsRemoved(plan, e)).Select(e => IdOf(e.Binding).Property)
                    .Concat(prepared.Where(p => p.Binding.path == group.Key.path && GroupOf(p.Binding) == group.Key.Group).Select(p => p.Id.Property)).Distinct().ToList();
                if (left.Count > 0 && left.Count < Axes.Length)
                {
                    plan.Warnings.Add(
                        $"The clip still animates {string.Join(" and ", left)} of {(group.Key.path.Length == 0 ? "the target" : $"'{group.Key.path}'")}, and Unity animates the three axes "
                        + $"of a {group.Key.Group} together: the removed ones are {(group.Key.Group == "scale" ? 1 : 0)} while the clip plays. Remove all of them, or give the removed ones a constant key.");
                }
            }
        }

        // Adds the curve to the plan, with the last key repeated at the end of the clip when the track ends earlier.
        private static void Finish(ClipPlan plan, PreparedTrack track, float length, float frame, List<PlannedRemoval> existing)
        {
            // A reference is shown for one more frame after its key, and the clip is that much longer than the key.
            var end = track.IsReference ? length - frame : length;
            var keys = track.Keys.Select(k => new PreparedKey { Time = Math.Min(k.Time, end), Number = k.Number, Reference = k.Reference, Tangent = k.Tangent }).ToList();
            var last = keys[keys.Count - 1];
            if (last.Time < end - Epsilon)
            {
                keys.Add(new PreparedKey { Time = end, Number = last.Number, Reference = last.Reference, Tangent = last.Tangent });
            }

            if (track.IsReference)
            {
                plan.References.Add(new PlannedReference
                {
                    Binding = track.Binding,
                    Keys = keys.Select(k => new ObjectReferenceKeyframe { time = k.Time, value = k.Reference }).ToArray()
                });
            }
            else
            {
                plan.Curves.Add(new PlannedCurve { Binding = track.Binding, Curve = BuildCurve(keys, track.Discrete) });
            }

            if (track.IsFitted)
            {
                return;
            }

            var exists = existing.Any(e => KeyOf(e.Binding) == KeyOf(track.Binding));
            (exists ? plan.Changed : plan.Added).Add(track.Id);
        }

        private static AnimationCurve BuildCurve(List<PreparedKey> keys, bool discrete)
        {
            var curve = new AnimationCurve(keys.Select(k => new Keyframe(k.Time, k.Number)).ToArray());
            // Twice: the tangent that Unity works out for a key depends on the keys around it, and the second pass sees their final modes.
            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = 0; i < keys.Count; i++)
                {
                    // The tangent of a key is about the way to the next one: the right side of this key and the left side of the next.
                    AnimationUtility.SetKeyLeftTangentMode(curve, i, ModeOf(keys[Math.Max(i - 1, 0)]));
                    AnimationUtility.SetKeyRightTangentMode(curve, i, ModeOf(keys[i]));
                }
            }

            // Where a straight side meets a smooth one, Unity gives the smooth tangent to both. The way that is asked to be straight is made so.
            for (var i = 0; i < keys.Count; i++)
            {
                var key = curve[i];
                if (i > 0 && ModeOf(keys[i - 1]) == AnimationUtility.TangentMode.Linear)
                {
                    key.inTangent = SlopeTo(curve, i);
                    curve.MoveKey(i, key);
                }

                if (i < keys.Count - 1 && ModeOf(keys[i]) == AnimationUtility.TangentMode.Linear)
                {
                    key.outTangent = SlopeTo(curve, i + 1);
                    curve.MoveKey(i, key);
                }
            }

            return curve;

            AnimationUtility.TangentMode ModeOf(PreparedKey key) => discrete ? AnimationUtility.TangentMode.Constant
                : key.Tangent == Linear ? AnimationUtility.TangentMode.Linear
                : key.Tangent == Constant ? AnimationUtility.TangentMode.Constant
                : AnimationUtility.TangentMode.ClampedAuto;
        }

        private static float SlopeTo(AnimationCurve curve, int index)
        {
            return (curve[index].value - curve[index - 1].value) / (curve[index].time - curve[index - 1].time);
        }

        private static IEnumerable<PlannedRemoval> PlanRemovals(ToolContext context, List<TrackRemoval>? removals, List<PlannedRemoval> existing)
        {
            for (var i = 0; removals != null && i < removals.Count; i++)
            {
                var label = $"removeTracks[{i}]";
                var path = NormalizePath(removals[i].Path, label, p => existing.Any(e => e.Binding.path == p));
                var type = ComponentType(context, removals[i].Component, label);
                var property = removals[i].Property?.Trim();
                var stored = string.IsNullOrEmpty(property) ? null : StoredName(type, property!, label, true);
                // One part of a quaternion means nothing without the others.
                var wholeRotation = IsTransformLike(type) && stored != null && (stored.Equals(RotationGroup, StringComparison.OrdinalIgnoreCase) || IsQuaternion(stored));
                var matches = existing.Where(e => e.Binding.path == path && SameType(e.Binding.type, type)
                                                  && (stored == null || e.Binding.propertyName == stored
                                                      || (wholeRotation && GroupOf(e.Binding) == RotationGroup))).ToList();
                if (matches.Count == 0)
                {
                    var tracks = existing.Take(MaxListed).Select(e => Describe(IdOf(e.Binding))).ToList();
                    throw Invalid(
                        $"{label}: the clip has no track {Describe(new TrackId { Path = path, Component = type.Name, Property = property ?? "*" })}.",
                        tracks.Count > 0
                            ? $"The tracks of the clip are: {string.Join(", ", tracks)}{(existing.Count > MaxListed ? ", ..." : "")}."
                              + (existing.Any(e => e.Binding.path == path && IsQuaternion(e.Binding.propertyName)) ? " The property 'rotation' stands for all the curves of a rotation, also quaternions." : "")
                            : "The clip has no tracks.");
                }

                foreach (var match in matches)
                {
                    yield return match;
                }
            }
        }

        // The latest key of the tracks that stay as they are, and the track that has it.
        private static (float End, string Who) EndOfKept(AnimationClip? clip, List<PlannedRemoval> existing, ClipPlan plan, List<PreparedTrack> prepared, float frame)
        {
            var end = 0f;
            var who = "";
            foreach (var track in existing)
            {
                var key = KeyOf(track.Binding);
                if (clip == null || plan.Removals.Any(r => !r.IsRewritten && KeyOf(r.Binding) == key) || prepared.Any(p => KeyOf(p.Binding) == key))
                {
                    continue;
                }

                float last;
                if (track.IsReference)
                {
                    var keys = AnimationUtility.GetObjectReferenceCurve(clip, track.Binding);
                    last = keys.Length == 0 ? 0 : keys[keys.Length - 1].time + frame;
                }
                else
                {
                    var curve = AnimationUtility.GetEditorCurve(clip, track.Binding);
                    last = curve == null || curve.length == 0 ? 0 : curve[curve.length - 1].time;
                }

                if (last > end)
                {
                    end = last;
                    who = Describe(IdOf(track.Binding));
                }
            }

            return (end, who);
        }

        // The tracks that this call does not change get one more key at the end, so that the clip is as long as it was told.
        private static void Extend(AnimationClip clip, ClipPlan plan, float to, float frame)
        {
            var touched = new HashSet<string>(plan.Curves.Select(c => KeyOf(c.Binding))
                .Concat(plan.References.Select(r => KeyOf(r.Binding))).Concat(plan.Removals.Select(r => KeyOf(r.Binding))));
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => !touched.Contains(KeyOf(b))))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                if (curve == null || curve.length == 0 || curve[curve.length - 1].time >= to - Epsilon)
                {
                    continue;
                }

                var previous = curve.length - 1;
                var old = curve.keys;
                var mode = AnimationUtility.GetKeyRightTangentMode(curve, previous);
                var free = mode == AnimationUtility.TangentMode.Free;
                if (free)
                {
                    // Its own tangent would not hold the value.
                    AnimationUtility.SetKeyRightTangentMode(curve, previous, AnimationUtility.TangentMode.Constant);
                }

                var index = curve.AddKey(new Keyframe(to, curve[previous].value));
                var newMode = free ? AnimationUtility.TangentMode.ClampedAuto : mode;
                AnimationUtility.SetKeyLeftTangentMode(curve, index, newMode);
                AnimationUtility.SetKeyRightTangentMode(curve, index, newMode);
                // Unity works the tangents out anew, also those of the way that the curve has come: that one stays as it was.
                for (var i = 0; i < previous; i++)
                {
                    curve.MoveKey(i, old[i]);
                }

                var corner = curve[previous];
                corner.inTangent = old[previous].inTangent;
                corner.outTangent = float.IsInfinity(corner.outTangent) ? corner.outTangent : 0;
                curve.MoveKey(previous, corner);
                var end = curve[index];
                end.inTangent = float.IsInfinity(end.inTangent) ? end.inTangent : 0;
                curve.MoveKey(index, end);
                AnimationUtility.SetEditorCurve(clip, binding, curve);
            }

            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => !touched.Contains(KeyOf(b))))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                if (keys.Length == 0 || keys[keys.Length - 1].time + frame >= to - Epsilon)
                {
                    continue;
                }

                AnimationUtility.SetObjectReferenceCurve(clip, binding, keys.Append(new ObjectReferenceKeyframe { time = to - frame, value = keys[keys.Length - 1].value }).ToArray());
            }
        }

        // The time at which the track stops affecting the clip's length.
        private static float EndOf(PreparedTrack track, float frame)
        {
            return track.Keys[track.Keys.Count - 1].Time + (track.IsReference ? frame : 0);
        }

        // ----- binding -----

        /// <summary>Finds the property among those that Unity can animate on the object at the path.</summary>
        /// <param name="stored">The name as the clip stores it: a Transform alias is already turned into it.</param>
        public static BoundTrack? TryBind(BindingScope scope, string path, Type type, string stored, out ToolException? failure)
        {
            failure = null;
            var bindings = scope.At(path);
            if (type == typeof(RectTransform) && (stored == PositionPrefix + "x" || stored == PositionPrefix + "y"))
            {
                failure = Invalid(
                    $"Unity does not play '{stored}' of a RectTransform.",
                    $"Use position.{stored.Substring(PositionPrefix.Length)} of the component Transform, or m_AnchoredPosition.{stored.Substring(PositionPrefix.Length)} of the RectTransform.");
                return null;
            }

            var where = path.Length == 0 ? $"the target '{scope.Root.name}'" : $"'{path}'";
            if (bindings == null)
            {
                var near = Closest(path, scope.Paths());
                failure = Invalid(
                    $"There is no object at the path '{path}' under the target '{scope.Root.name}'.",
                    (near != null ? $"Did you mean '{near}'? " : "")
                    + "A path names the children from the target, such as Body/Arm; an empty path is the target itself.");
                return null;
            }

            var ofType = bindings.Where(b => SameType(b.type, type)).ToList();
            if (ofType.Count == 0)
            {
                var have = bindings.Select(b => b.type.Name).Distinct().ToList();
                failure = Invalid(
                    $"{Capitalize(where)} has no {type.Name} with animatable properties. It has: {(have.Count > 0 ? string.Join(", ", have) : "none")}.",
                    $"Add the component first with add_component, or check the name of the component.");
                return null;
            }

            // Unity lists only the quaternion of a rotation.
            var euler = OldEulerPrefixes.Append(EulerPrefix).FirstOrDefault(p => IsTransformLike(type) && stored.StartsWith(p, StringComparison.Ordinal));
            var listed = euler != null ? QuaternionPrefix + stored.Substring(euler.Length) : stored;
            var found = ofType.Where(b => b.propertyName == listed).Select(b => (EditorCurveBinding?)b).FirstOrDefault();
            if (found == null)
            {
                var names = IsTransformLike(type) && ofType.Any(b => AliasNames.ContainsKey(b.propertyName))
                    ? ofType.Select(b => ShownName(b.type, b.propertyName)).Where(n => !n.StartsWith(QuaternionPrefix, StringComparison.Ordinal)).Distinct().ToList()
                    : ofType.Select(b => b.propertyName).ToList();
                var near = Closest(ShownName(type, stored), names);
                var ordered = names.OrderBy(n => n.StartsWith("material.", StringComparison.Ordinal)).Take(MaxProperties).ToList();
                failure = Invalid(
                    $"{type.Name} at {where} has no animatable property '{ShownName(type, stored)}'.",
                    (near != null ? $"Did you mean '{near}'? " : "")
                    + $"Its properties are: {string.Join(", ", ordered)}{(names.Count > ordered.Count ? $", ... ({names.Count} in all)" : "")}.");
                return null;
            }

            var isReference = found.Value.isPPtrCurve;
            return new BoundTrack
            {
                Binding = isReference
                    ? EditorCurveBinding.PPtrCurve(path, found.Value.type, stored)
                    : EditorCurveBinding.FloatCurve(path, found.Value.type, stored),
                IsReference = isReference,
                ValueType = AnimationUtility.GetEditorCurveValueType(scope.Root, found.Value) ?? typeof(float)
            };
        }

        private static bool SameType(Type listed, Type wanted)
        {
            return listed == wanted || (IsTransformLike(listed) && IsTransformLike(wanted));
        }

        private static bool IsTransformLike(Type type)
        {
            return type == typeof(Transform) || type == typeof(RectTransform);
        }

        private static bool IsDiscrete(Type valueType)
        {
            return valueType == typeof(bool) || valueType == typeof(int) || valueType == typeof(long) || valueType.IsEnum;
        }

        private static string StoredName(Type type, string property, string label, bool forRemoval)
        {
            if (!IsTransformLike(type))
            {
                return property;
            }

            if (Aliases.TryGetValue(property.ToLowerInvariant(), out var stored))
            {
                return stored;
            }

            if (!forRemoval && property.StartsWith(QuaternionPrefix, StringComparison.Ordinal))
            {
                throw Invalid(
                    $"{label}.property '{property}' is a quaternion curve: its values are not degrees.",
                    "Use rotation.x, rotation.y and rotation.z in degrees. They are stored as euler angles, as the Animation window does.");
            }

            return property;
        }

        private static Type ComponentType(ToolContext context, string? name, string label)
        {
            var text = (name ?? "").Trim();
            if (text.Length == 0)
            {
                throw Invalid($"{label}.component is empty.", "Name the class of the component, such as Transform or SpriteRenderer; GameObject for the active flag.");
            }

            if (text.Equals("GameObject", StringComparison.OrdinalIgnoreCase))
            {
                return typeof(GameObject);
            }

            try
            {
                return context.Types.Resolve(text, typeof(Component));
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"{label}.component: {e.Message}", e.Hint);
            }
        }

        private static string NormalizePath(string? path, string label, Func<string, bool> exists)
        {
            if (!string.IsNullOrEmpty(path) && exists(path!))
            {
                // The names in it may have a slash, or a space at an end.
                return path!;
            }

            var text = (path ?? "").Trim().Replace('\\', '/').Trim('/');
            if (text.Length > 0 && text.Split('/').Any(p => p.Length == 0 || p == "." || p == ".."))
            {
                throw Invalid($"{label}.path '{path}' is not a path of an object under the target.", "Write the names of the children from the target, such as Body/Arm. An empty path is the target itself.");
            }

            return text;
        }

        // ----- values -----

        private static string ParseTangent(string? tangent, string label)
        {
            var text = (tangent ?? Auto).Trim().ToLowerInvariant();
            return text == Auto || text == Linear || text == Constant
                ? text
                : throw Invalid($"{label}.tangent '{tangent}' is not known.", text == Free
                        ? "Tangents that were set by hand cannot be written as keys. To keep them, start with a copy of the clip: 'source' of create_animation_clip."
                        : "Use auto, linear or constant.");
        }

        private static float NumberOf(JToken? value, string label)
        {
            switch (value?.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    var number = (double)value!;
                    if (!double.IsNaN(number) && !double.IsInfinity(number) && Math.Abs(number) < float.MaxValue)
                    {
                        return (float)number;
                    }

                    break;
                case JTokenType.Boolean:
                    return (bool)value! ? 1 : 0;
            }

            throw Invalid($"{label}.value must be a number, or true or false for a switch, got {(value == null || value.Type == JTokenType.Null ? "nothing" : value.ToString(Newtonsoft.Json.Formatting.None))}.");
        }

        private static Object? ReferenceOf(ToolContext context, JToken? value, Type valueType, string label)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            if (value.Type != JTokenType.String)
            {
                throw Invalid($"{label}.value must be a reference to a {valueType.Name} or null.", "Give an asset path such as Assets/Art/Hero.png#Hero_0, or an id.");
            }

            try
            {
                return ResolveObject(context, (string)value!, valueType, out _);
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"{label}.value: {e.Message}", e.Hint);
            }
        }

        // An event that the clip has already is taken over as it is: its exact time, and whatever the description does not tell.
        private static List<AnimationEvent> BuildEvents(ToolContext context, List<ClipEvent> events, List<AnimationEvent> present)
        {
            var unused = present.ToList();
            var result = new List<AnimationEvent>();
            for (var i = 0; i < events.Count; i++)
            {
                var label = $"events[{i}]";
                var source = events[i];
                if (float.IsNaN(source.Time) || float.IsInfinity(source.Time) || source.Time < 0)
                {
                    throw Invalid($"{label}.time must be a number from 0, got {source.Time.ToString(CultureInfo.InvariantCulture)}.", "The time is in seconds from the start of the clip.");
                }

                var same = unused.FirstOrDefault(e => Math.Abs(e.time - source.Time) <= Epsilon && e.functionName == source.Function
                                                      && IsOptional(e) == (source.Optional ?? false) && SameArgument(ArgumentOf(context, e), source.Argument));
                if (same != null)
                {
                    unused.Remove(same);
                    result.Add(same);
                    continue;
                }

                var function = (source.Function ?? "").Trim();
                if (!FunctionName.IsMatch(function))
                {
                    throw Invalid($"{label}.function '{source.Function}' is not the name of a method.", "Give the name of a method of a script on the animated object, such as Footstep.");
                }

                var item = new AnimationEvent
                {
                    time = source.Time,
                    functionName = function,
                    messageOptions = source.Optional == true ? SendMessageOptions.DontRequireReceiver : SendMessageOptions.RequireReceiver
                };
                SetArgument(context, item, source.Argument, label + ".argument");
                result.Add(item);
            }

            return result.OrderBy(e => e.time).ToList();
        }

        private static void SetArgument(ToolContext context, AnimationEvent item, JToken? argument, string label)
        {
            switch (argument?.Type)
            {
                case null:
                case JTokenType.Null:
                    return;
                case JTokenType.String:
                    item.stringParameter = (string)argument!;
                    return;
                case JTokenType.Integer:
                case JTokenType.Float:
                    // The method takes one of them; Unity calls it with the one that matches its parameter.
                    item.floatParameter = (float)argument!;
                    item.intParameter = ToInt(item.floatParameter);
                    return;
                case JTokenType.Object:
                    foreach (var part in (JObject)argument!)
                    {
                        var isNumber = part.Value!.Type == JTokenType.Integer || part.Value.Type == JTokenType.Float;
                        switch (part.Key)
                        {
                            case StringKind when part.Value.Type == JTokenType.String:
                                item.stringParameter = (string)part.Value!;
                                break;
                            case IntKind when isNumber && (double)part.Value % 1 == 0 && Math.Abs((double)part.Value) <= int.MaxValue:
                                item.intParameter = (int)part.Value;
                                break;
                            case FloatKind when isNumber:
                                item.floatParameter = (float)part.Value;
                                break;
                            case ObjectKind when part.Value.Type == JTokenType.String:
                                item.objectReferenceParameter = EventObject(context, (string)part.Value!, label + "." + ObjectKind);
                                break;
                            default:
                                throw Invalid(
                                    $"{label}.{part.Key} is not known or has a value of another kind: {part.Value.ToString(Newtonsoft.Json.Formatting.None)}.",
                                    "Use {\"string\": text, \"int\": whole number, \"float\": number, \"object\": path of an asset}, one or several of them.");
                        }
                    }

                    return;
                default:
                    throw Invalid(
                        $"{label} must be a string, a number, an object such as {{\"object\": \"Assets/Sounds/Step.wav\"}}, or null.",
                        "An event passes one value to the method, or itself to a method that takes an AnimationEvent.");
            }
        }

        private static Object EventObject(ToolContext context, string reference, string label)
        {
            try
            {
                var found = ResolveObject(context, reference, typeof(Object), out var path);
                return path.Length > 0
                    ? found
                    : throw Invalid($"'{reference}' is not in a file, so the clip could not keep it.", "Give the path of an asset.");
            }
            catch (ToolException e)
            {
                throw new ToolException(e.Code, $"{label}: {e.Message}", e.Hint);
            }
        }

        private static bool SameArgument(JToken? shown, JToken? given)
        {
            if (shown == null || given == null || given.Type == JTokenType.Null)
            {
                return shown == null && (given == null || given.Type == JTokenType.Null);
            }

            if (shown is JObject all)
            {
                return given is JObject others && all.Count == others.Count && all.Properties().All(p => others[p.Name] is { } other && SameArgument(p.Value, other));
            }

            return shown.Type == JTokenType.String || given.Type == JTokenType.String
                ? given.Type == JTokenType.String && shown.Type == JTokenType.String && (string?)shown == (string?)given
                : (given.Type == JTokenType.Integer || given.Type == JTokenType.Float) && (double)shown == (double)given;
        }

        private static bool IsOptional(AnimationEvent item)
        {
            return item.messageOptions == SendMessageOptions.DontRequireReceiver;
        }

        private static int ToInt(float number)
        {
            return Math.Abs(number) < int.MaxValue ? (int)Math.Round(number) : 0;
        }

        private static string TangentOf(AnimationCurve curve, int index)
        {
            var start = AnimationUtility.GetKeyRightTangentMode(curve, index);
            if (index == curve.length - 1)
            {
                // Nothing follows, so whatever is set there does nothing.
                return start == AnimationUtility.TangentMode.Constant ? Constant : start == AnimationUtility.TangentMode.Linear ? Linear : Auto;
            }

            // The way to the next key is made by the right side of this one and the left side of the next.
            var end = AnimationUtility.GetKeyLeftTangentMode(curve, index + 1);
            if (float.IsInfinity(curve[index].outTangent) || float.IsInfinity(curve[index + 1].inTangent))
            {
                return Constant;
            }

            if ((curve[index].weightedMode & WeightedMode.Out) != 0 || (curve[index + 1].weightedMode & WeightedMode.In) != 0)
            {
                return Free;
            }

            if (start == AnimationUtility.TangentMode.Linear && end == AnimationUtility.TangentMode.Linear)
            {
                // Next to a smooth side Unity bends the straight one, and then it only has the name.
                var slope = SlopeTo(curve, index + 1);
                var tolerance = 1e-3f * Math.Max(1, Math.Abs(slope));
                return Math.Abs(curve[index].outTangent - slope) <= tolerance && Math.Abs(curve[index + 1].inTangent - slope) <= tolerance ? Linear : Free;
            }

            var smooth = new[] { AnimationUtility.TangentMode.Auto, AnimationUtility.TangentMode.ClampedAuto };
            return smooth.Contains(start) && smooth.Contains(end) ? Auto : Free;
        }

        // ----- small things -----

        public static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
        }

        private static void Alias(string shown, string stored)
        {
            Aliases[shown] = stored;
            AliasNames[stored] = shown;
        }

        // A RectTransform is a Transform: what both have is the same track under either class.
        private static string KeyOf(EditorCurveBinding binding)
        {
            var type = GroupOf(binding) != null ? typeof(Transform) : binding.type;
            return $"{binding.path}|{type.FullName}|{binding.propertyName}|{binding.isPPtrCurve}";
        }

        // Which of the three vectors of a Transform the curve is a part of; null for anything else. Unity plays the curves of a vector together.
        private static string? GroupOf(EditorCurveBinding binding)
        {
            var name = binding.propertyName;
            return !IsTransformLike(binding.type) ? null
                : name.StartsWith(PositionPrefix, StringComparison.Ordinal) ? "position"
                : name.StartsWith(ScalePrefix, StringComparison.Ordinal) ? "scale"
                : IsQuaternion(name) || OldEulerPrefixes.Append(EulerPrefix).Any(p => name.StartsWith(p, StringComparison.Ordinal)) ? RotationGroup
                : null;
        }

        private static bool IsQuaternion(string property)
        {
            return property.StartsWith(QuaternionPrefix, StringComparison.Ordinal);
        }

        private static void Remove(ClipPlan plan, PlannedRemoval removal)
        {
            if (!IsRemoved(plan, removal))
            {
                plan.Removals.Add(removal);
            }
        }

        private static bool IsRemoved(ClipPlan plan, PlannedRemoval track)
        {
            return plan.Removals.Any(r => r.Binding.path == track.Binding.path && r.Binding.type == track.Binding.type
                                          && r.Binding.propertyName == track.Binding.propertyName && r.IsReference == track.IsReference);
        }

        private static bool IsAssetPath(string text)
        {
            return text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                   || text.Equals("Assets", StringComparison.OrdinalIgnoreCase);
        }

        private static string Capitalize(string text)
        {
            return char.ToUpperInvariant(text[0]) + text.Substring(1);
        }

        private static string Format(float value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static float Round(float value)
        {
            return (float)Math.Round(value, 5);
        }

        private static string Normalize(string name)
        {
            var text = name.StartsWith("m_", StringComparison.Ordinal) ? name.Substring(2) : name;
            return new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        // Levenshtein distance.
        private static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var diagonal = row[0];
                row[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var replace = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                    diagonal = row[j];
                    row[j] = Math.Min(replace, Math.Min(row[j], row[j - 1]) + 1);
                }
            }

            return row[b.Length];
        }
    }
}
