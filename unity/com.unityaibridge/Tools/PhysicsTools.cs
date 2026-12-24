#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public enum PhysicsQueryKind
    {
        Ray,
        Box,
        Sphere,
        Overlap,
        Ray2D,
        Overlap2D
    }

    public enum BodyConstraint
    {
        None,
        FreezePositionX,
        FreezePositionY,
        FreezePositionZ,
        FreezePosition,
        FreezeRotationX,
        FreezeRotationY,
        FreezeRotationZ,
        FreezeRotation,
        FreezeAll
    }

    public sealed class LayerPair
    {
        [JsonRequired]
        [ToolParam("The name of a layer, or its number.")]
        public string A { get; set; } = "";

        [JsonRequired]
        [ToolParam("The name of the other layer, or its number; it can be the same one.")]
        public string B { get; set; } = "";

        [JsonRequired]
        [ToolParam("True: objects of the two layers collide. False: they pass through each other.")]
        public bool Collide { get; set; }
    }

    public sealed class AddedCollider
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        /// <summary>The id of the new component.</summary>
        public string Id { get; set; } = "";

        public string Component { get; set; } = "";

        /// <summary>The shape as 'shape' of the tool names it.</summary>
        public ColliderShape Shape { get; set; }

        /// <summary>What the shape was chosen or measured by.</summary>
        public string Reason { get; set; } = "";
    }

    public sealed class AddColliderResult
    {
        public List<AddedCollider> Added { get; set; } = new List<AddedCollider>();

        public List<string>? Warnings { get; set; }
    }

    public sealed class RigidbodyResult
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        /// <summary>The id of the component.</summary>
        public string Id { get; set; } = "";

        public string Component { get; set; } = "";

        /// <summary>The call has added the component.</summary>
        public bool Added { get; set; }

        public float Mass { get; set; }

        public bool IsKinematic { get; set; }

        public bool UseGravity { get; set; }

        /// <summary>What cannot change; empty when everything can.</summary>
        public List<BodyConstraint> Constraints { get; set; } = new List<BodyConstraint>();

        public List<string>? Warnings { get; set; }
    }

    public sealed class LayerCollision
    {
        public string A { get; set; } = "";

        public string B { get; set; } = "";

        public bool Collide { get; set; }

        /// <summary>Whether they collided before the call.</summary>
        public bool Before { get; set; }
    }

    public sealed class LayerCollisionsResult
    {
        /// <summary>The changed file.</summary>
        public string File { get; set; } = "";

        public List<LayerCollision> Pairs { get; set; } = new List<LayerCollision>();
    }

    public sealed class PhysicsHit
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        public string Collider { get; set; } = "";

        public string Layer { get; set; } = "";

        public bool Trigger { get; set; }

        /// <summary>Null when the query starts inside of the collider, or when Unity cannot tell it for this kind of collider.</summary>
        public Vector3? Point { get; set; }

        public Vector3? Normal { get; set; }

        public float Distance { get; set; }

        /// <summary>The shape touches the collider already where it starts.</summary>
        public bool? AtStart { get; set; }
    }

    public sealed class PhysicsHits
    {
        public List<PhysicsHit> Hits { get; set; } = new List<PhysicsHit>();

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public string? Note { get; set; }
    }

    public sealed class SimulatedBody
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        public Vector3 Position { get; set; }

        public Vector3 Rotation { get; set; }

        /// <summary>At rest.</summary>
        public bool Sleeping { get; set; }

        /// <summary>From the place in the scene, in units.</summary>
        public float Moved { get; set; }

        /// <summary>In units per second at the end.</summary>
        public float Speed { get; set; }

        /// <summary>It goes down at the end and nothing holds it.</summary>
        public bool? Falling { get; set; }
    }

    public sealed class SimulatedContact
    {
        public ObjectRef A { get; set; } = new ObjectRef();

        public ObjectRef B { get; set; } = new ObjectRef();

        public bool Trigger { get; set; }

        /// <summary>Seconds from the start to the first touch.</summary>
        public float Time { get; set; }
    }

    public sealed class SimulationResult
    {
        /// <summary>How much time has passed for the bodies.</summary>
        public float Seconds { get; set; }

        /// <summary>Everything was at rest then, and the simulation ended; null when something still moves.</summary>
        public float? SettledAt { get; set; }

        /// <summary>The scene has the new places.</summary>
        public bool Kept { get; set; }

        /// <summary>Those that moved the farthest first.</summary>
        public List<SimulatedBody> Bodies { get; set; } = new List<SimulatedBody>();

        public int BodiesTotal { get; set; }

        /// <summary>In the order in which they happened, each pair once.</summary>
        public List<SimulatedContact> Contacts { get; set; } = new List<SimulatedContact>();

        public int ContactsTotal { get; set; }

        public List<string>? Warnings { get; set; }
    }

    /// <summary>Colliders, bodies, questions to the physics, and what would move if the game ran.</summary>
    public static class PhysicsTools
    {
        private const string Category = "Physics";
        private const float MaxSeconds = 30;
        private const int MaxNamed = 10;

        private const string SecondsText = "How long the bodies move, in seconds of the game, from 0 to 30. It ends early when everything is at rest.";

        private const string MovingText =
            "Ids or scene paths of the objects whose bodies move, with the bodies below them; all other bodies stand still like walls. Default: every body of the open scenes moves.";

        private const string LimitText = "How many bodies and how many contacts the answer lists at most, from 1 to 500. Name 'targets' to ask about some bodies.";

        private static readonly BodyConstraint[] Single3D =
        {
            BodyConstraint.FreezePositionX, BodyConstraint.FreezePositionY, BodyConstraint.FreezePositionZ, BodyConstraint.FreezeRotationX, BodyConstraint.FreezeRotationY, BodyConstraint.FreezeRotationZ
        };

        private static readonly BodyConstraint[] Single2D = { BodyConstraint.FreezePositionX, BodyConstraint.FreezePositionY, BodyConstraint.FreezeRotation };

        /// <summary>The editor stands still while the bodies move. Set by tests.</summary>
        internal static TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(10);

        [BridgeTool(
            "add_collider",
            "Adds a collider that fits the object: 'auto' looks at the mesh or the sprite and takes a box, sphere, capsule, convex mesh or mesh, or box2D, circle2D or polygon2D for a sprite; "
            + "the answer tells which and why. An object that shows nothing itself gets a box around everything drawn below it. "
            + "3D and 2D physics do not see each other, and one object cannot have both. physics_query and simulate_physics check the result.",
            Category = Category, SupportsDryRun = true)]
        public static AddColliderResult AddCollider(
            ToolContext context,
            [ToolParam("Ids or scene paths of the objects.")] string[] targets,
            [ToolParam("Auto, Box, Sphere, Capsule, Mesh (only for what stands still), ConvexMesh, Box2D, Circle2D or Polygon2D.")] ColliderShape shape = ColliderShape.Auto,
            [ToolParam("True: it stops nothing and only tells scripts what comes in.")] bool isTrigger = false,
            [ToolParam("Asset path of a physics material: friction and bounce. 3D and 2D have different kinds.")] string? physicsMaterial = null)
        {
            if (targets.Length == 0)
            {
                throw Invalid("'targets' is empty.", "Give at least one object.");
            }

            var objects = Editable(context, targets);
            var plans = objects.Select(o => (o.Go, Fit: Plan(o.Go, shape, isTrigger, o.Reference), o.Reference)).ToList();
            var material = physicsMaterial != null ? MaterialOf(context, physicsMaterial, plans.Select(p => ColliderFit.Is2D(p.Fit.Shape)).Distinct().ToList()) : null;

            var result = new AddColliderResult();
            var warnings = new List<string>();
            foreach (var (go, fit, _) in plans)
            {
                var present = go.GetComponents<Component>().Where(c => c is Collider || c is Collider2D).Select(c => c.GetType().Name).ToList();
                if (present.Count > 0)
                {
                    warnings.Add($"'{go.name}' already had {string.Join(", ", present)}; now both work. Take one away with remove_component if that is not meant.");
                }

                var scale = go.transform.lossyScale;
                if (fit.Shape == ColliderShape.Box && (scale.x < 0 || scale.y < 0 || scale.z < 0))
                {
                    warnings.Add($"'{go.name}' has a negative scale, with which Unity does not support a box: it may have another size than it shows.");
                }

                if (ColliderFit.Is2D(fit.Shape) && go.GetComponentInParent<Rigidbody>(true) is { } body && body != null)
                {
                    warnings.Add($"'{go.name}' is below the 3D Rigidbody of '{body.name}', which does not see 2D colliders.");
                }

                if (!ColliderFit.Is2D(fit.Shape) && go.GetComponentInParent<Rigidbody2D>(true) is { } flat && flat != null)
                {
                    warnings.Add($"'{go.name}' is below the Rigidbody2D of '{flat.name}', which does not see 3D colliders.");
                }

                var added = Add(context, go, fit, isTrigger, material);
                SceneAccess.MarkDirty(go);
                result.Added.Add(new AddedCollider
                {
                    Object = ComponentTools.RefOf(context, go), Path = PathOf(go), Id = context.Objects.GetId(added), Component = added.GetType().Name, Shape = fit.Shape, Reason = fit.Reason
                });
            }

            ToolLog.Trace($"add_collider, request {context.RequestId}: asked {shape}, added {string.Join(", ", result.Added.Take(MaxNamed).Select(a => $"{a.Component} to '{a.Object.Name}' ({a.Reason})"))}"
                + $"{(result.Added.Count > MaxNamed ? $" and {result.Added.Count - MaxNamed} more" : "")}.");
            result.Warnings = warnings.Count > 0 ? warnings : null;
            return result;
        }

        [BridgeTool(
            "set_rigidbody",
            "Makes an object a body that the physics moves, or changes the body that it has: Rigidbody, or Rigidbody2D in 2D. What is left out stays as it is. "
            + "A body needs a collider on itself or below it, or it falls through everything: add_collider.",
            Category = Category, SupportsDryRun = true)]
        public static RigidbodyResult SetRigidbody(
            ToolContext context,
            [ToolParam("Id or scene path of the object.")] string target,
            [ToolParam("True for Rigidbody2D, false for Rigidbody. Default: what the object already has or shows; a sprite is 2D.")] bool? mode2D = null,
            [ToolParam("Above 0.")] float? mass = null,
            [ToolParam("True: forces and collisions do not move it, only scripts and animations do.")] bool? isKinematic = null,
            [ToolParam("Whether it falls. In 2D this sets the gravity scale to 1 or 0.")] bool? useGravity = null,
            [ToolParam("What cannot change, such as [\"FreezeRotation\"]; [\"None\"] frees everything. It replaces what was there. In 2D there are only X and Y of the position and one rotation.")] BodyConstraint[]? constraints = null)
        {
            if (mass != null && !(mass > 0 && mass <= 1e9f))
            {
                throw Invalid($"'mass' must be above 0, got {mass}.");
            }

            var go = Editable(context, new[] { target })[0].Go;
            var has3D = PhysicsKinds.First3D(go);
            var has2D = PhysicsKinds.First2D(go);
            var flat = mode2D ?? (has2D != null || (has3D == null && (go.TryGetComponent<SpriteRenderer>(out _) || PipelineInfo.Current().Is2D)));
            RequireOneKind(go, flat, flat ? "Rigidbody2D" : "Rigidbody", target);
            if (flat && constraints != null && constraints.FirstOrDefault(c => c is BodyConstraint.FreezePositionZ or BodyConstraint.FreezeRotationX or BodyConstraint.FreezeRotationY) is var wrong && wrong != BodyConstraint.None)
            {
                throw Invalid($"'{wrong}' is not for 2D: a Rigidbody2D moves only along X and Y and turns only around Z.", "Use FreezePositionX, FreezePositionY, FreezeRotation or FreezeAll.");
            }

            var warnings = new List<string>();
            var result = flat
                ? Set2D(context, go, mass, isKinematic, useGravity, constraints)
                : Set3D(context, go, mass, isKinematic, useGravity, constraints, warnings);
            if (!(flat ? go.GetComponentsInChildren<Collider2D>(true).Length > 0 : go.GetComponentsInChildren<Collider>(true).Length > 0))
            {
                warnings.Add($"Neither '{go.name}' nor anything below it has a {(flat ? "2D" : "3D")} collider: nothing will stop it. add_collider adds one.");
            }

            result.Object = ComponentTools.RefOf(context, go);
            result.Path = PathOf(go);
            result.Warnings = warnings.Count > 0 ? warnings : null;
            SceneAccess.MarkDirty(go);
            ToolLog.Trace($"set_rigidbody, request {context.RequestId}: {(result.Added ? "added" : "changed")} {result.Component} of '{go.name}', mass {result.Mass}, "
                + $"kinematic {result.IsKinematic}, gravity {result.UseGravity}, constraints {string.Join(", ", result.Constraints)}.");
            return result;
        }

        [BridgeTool(
            "set_layer_collisions",
            "Sets which layers collide with each other, in Project Settings > Physics or Physics 2D, and saves the file. It is for the whole project, not for one scene. "
            + "The two tables are separate: 'mode2D' says which one. undo_operation brings it back. New layers are added with set_settings in TagsAndLayers.",
            Category = Category, Access = AccessLevel.ProjectSettingsWrite, Modes = ToolModes.Edit)]
        public static LayerCollisionsResult SetLayerCollisions(
            ToolContext context,
            [ToolParam("The pairs of layers, such as [{\"a\": \"Player\", \"b\": \"Enemy\", \"collide\": false}]. The order in a pair does not matter.")] LayerPair[] pairs,
            [ToolParam("True for the table of 2D physics, false for the one of 3D.")] bool mode2D = false)
        {
            if (pairs.Length == 0)
            {
                throw Invalid("'pairs' is empty.", "Give at least one pair of layers.");
            }

            var wanted = new Dictionary<(int, int), bool>();
            foreach (var pair in pairs)
            {
                int a = NamedValues.Layer(pair.A), b = NamedValues.Layer(pair.B);
                var key = (Math.Min(a, b), Math.Max(a, b));
                if (wanted.TryGetValue(key, out var other) && other != pair.Collide)
                {
                    throw Invalid($"'pairs' says both that '{pair.A}' and '{pair.B}' collide and that they do not.");
                }

                wanted[key] = pair.Collide;
            }

            var section = SettingsSections.Find(mode2D ? "Physics2D" : "Physics");
            SettingsSections.Live(section);
            SettingsFiles.RequireCurrent(section.File);
            var target = SettingsSections.Live(section);

            // The user's own changes first: the copy for an undo must have them.
            SettingsSections.Save(target, section);
            context.Files.Backup(section.File);
            var result = new LayerCollisionsResult
            {
                File = section.File,
                Pairs = wanted.Select(w => new LayerCollision
                {
                    A = NamedValues.LayerName(w.Key.Item1),
                    B = NamedValues.LayerName(w.Key.Item2),
                    Collide = w.Value,
                    Before = !(mode2D ? Physics2D.GetIgnoreLayerCollision(w.Key.Item1, w.Key.Item2) : Physics.GetIgnoreLayerCollision(w.Key.Item1, w.Key.Item2))
                }).ToList()
            };
            string before = Describe(result.Pairs, p => p.Before), after = Describe(result.Pairs, p => p.Collide);
            context.ReportChange(section.File, before, after);
            foreach (var pair in wanted)
            {
                if (mode2D)
                {
                    Physics2D.IgnoreLayerCollision(pair.Key.Item1, pair.Key.Item2, !pair.Value);
                }
                else
                {
                    Physics.IgnoreLayerCollision(pair.Key.Item1, pair.Key.Item2, !pair.Value);
                }
            }

            SettingsSections.Save(target, section);
            ToolLog.Trace($"set_layer_collisions {section.Name}, request {context.RequestId}: {after}; before {before}.");
            return result;
        }

        [BridgeTool(
            "physics_query",
            "Asks the physics of the open scenes what a ray, a moving box or sphere hits, or what is in a box: is there ground below, is a place free, what blocks the way. "
            + "Gives the objects, nearest first, with points, normals and distances. It sees colliders, not meshes or sprites: an object without a collider is not found. "
            + "Ray, Box, Sphere and Overlap ask 3D physics; Ray2D and Overlap2D ask 2D physics.",
            Category = Category, Access = AccessLevel.ReadOnly, UsesUndo = false)]
        public static PhysicsHits PhysicsQuery(
            ToolContext context,
            [ToolParam("Ray, Box and Sphere go from 'origin' along 'direction'; Overlap and Overlap2D look around 'origin' without moving.")] PhysicsQueryKind kind,
            [ToolParam("World position: where it starts, or the centre of the box of an overlap. 2D ignores z.")] Vector3 origin,
            [ToolParam("World direction, such as {\"x\": 0, \"y\": -1, \"z\": 0} for down; its length does not matter. Not for overlaps.")] Vector3? direction = null,
            [ToolParam("The whole size, as one number or {x, y, z}: of the box of Box and of overlaps, or the diameter of Sphere. An overlap without it asks about the point.")] JToken? size = null,
            [ToolParam("How far it goes, in units. Default: without an end. Not for overlaps.")] float? distance = null,
            [ToolParam("The names of the layers to look at. Default: all of them.")] string[]? layers = null,
            [ToolParam("Whether triggers are found too.")] bool triggers = true,
            [ToolParam("How many hits to give, from 1 to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The 'nextCursor' of the previous answer.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var overlap = kind is PhysicsQueryKind.Overlap or PhysicsQueryKind.Overlap2D;
            var flat = kind is PhysicsQueryKind.Ray2D or PhysicsQueryKind.Overlap2D;
            var mask = layers != null ? CameraTools.MaskOf(layers) : ~0;
            var along = direction ?? Vector3.zero;
            if (flat)
            {
                along.z = 0;
            }

            if (overlap ? direction != null || distance != null : along.sqrMagnitude < 1e-12f)
            {
                throw Invalid(
                    overlap ? $"{kind} does not move, so it takes no 'direction' and no 'distance'." : $"{kind} needs a 'direction' that is not zero{(flat ? " in X and Y" : "")}.",
                    overlap ? "Use Ray, Box or Sphere for a way, or give 'size' for a larger place." : "Down is {\"x\": 0, \"y\": -1, \"z\": 0}.");
            }

            if (distance != null && !(distance > 0))
            {
                throw Invalid("'distance' must be above 0.");
            }

            var extent = SizeOf(kind, size);
            along = along.normalized;

            // What was moved since the last frame is not where the physics has it.
            Physics.SyncTransforms();
            Physics2D.SyncTransforms();
            var length = distance ?? Mathf.Infinity;
            string? note = null;
            var hits = flat
                ? Query2D(context, kind, origin, along, extent, length, mask, triggers)
                : Query3D(context, kind, origin, along, extent, length, mask, triggers, out note);
            var sorted = hits.OrderBy(h => h.Distance).ToList();
            var answer = new PhysicsHits { Total = sorted.Count, Note = note };
            answer.Hits = Paging.Slice(sorted, page, out var next);
            answer.NextCursor = next;
            return answer;
        }

        [BridgeTool(
            "simulate_physics",
            "Shows where the bodies of the open scenes would be after some seconds, without running the game and without changing anything: what falls through the floor, what tips over, what touches what. "
            + "A copy of the physics is moved, and the scenes stay as they are. Bodies start at rest. Scripts, animations and navigation do not run, so it is the physics alone. "
            + "Gives the bodies with their places at the end, whether they are at rest or still falling, and the contacts with the first time of each. "
            + "settle_physics does the same and leaves the bodies where they end. The editor stands still meanwhile, for 10 seconds at most.",
            Category = Category, Access = AccessLevel.ReadOnly, UsesUndo = false, Modes = ToolModes.Edit)]
        public static SimulationResult SimulatePhysics(
            ToolContext context,
            [ToolParam(SecondsText)] float seconds = 5,
            [ToolParam(MovingText)] string[]? targets = null,
            [ToolParam(LimitText)] int limit = Paging.DefaultLimit)
        {
            return Simulate(context, seconds, targets, limit, false);
        }

        [BridgeTool(
            "settle_physics",
            "Lets bodies fall and moves the objects of the scene to where they come to rest, such as things that should lie on a floor. It is simulate_physics with the result kept: "
            + "only the places of the objects with a body change, joints and speeds do not. With 'targets' only these objects move. "
            + "Look at the end with simulate_physics first. Undone with one undo.",
            Category = Category, Modes = ToolModes.Edit, SupportsDryRun = true)]
        public static SimulationResult SettlePhysics(
            ToolContext context,
            [ToolParam(SecondsText)] float seconds = 5,
            [ToolParam(MovingText)] string[]? targets = null,
            [ToolParam(LimitText)] int limit = Paging.DefaultLimit)
        {
            return Simulate(context, seconds, targets, limit, true);
        }

        // ----- colliders -----

        private static ColliderFit Plan(GameObject go, ColliderShape shape, bool isTrigger, string reference)
        {
            // In its own file and in Prefab Mode too: the body may be above the object.
            var body = go.GetComponentInParent<Rigidbody>(true);
            var moves = body != null && !body.isKinematic;
            if (shape == ColliderShape.Mesh && (moves || isTrigger))
            {
                throw Invalid(
                    $"'{reference}' {(isTrigger ? "is to be a trigger" : $"is moved by the Rigidbody of '{body!.name}'")}, and Unity does that only with a convex mesh.",
                    "Use convexMesh, or auto.");
            }

            var fit = ColliderFit.Of(go, shape, moves || isTrigger, reference);
            RequireOneKind(go, ColliderFit.Is2D(fit.Shape), "a collider of the shape " + fit.Shape, reference);
            return fit;
        }

        private static Component Add(ToolContext context, GameObject go, ColliderFit fit, bool isTrigger, Object? material)
        {
            var added = ComponentAccess.Add(context, go, fit.Shape switch
            {
                ColliderShape.Box => typeof(BoxCollider),
                ColliderShape.Sphere => typeof(SphereCollider),
                ColliderShape.Capsule => typeof(CapsuleCollider),
                ColliderShape.Mesh => typeof(MeshCollider),
                ColliderShape.ConvexMesh => typeof(MeshCollider),
                ColliderShape.Box2D => typeof(BoxCollider2D),
                ColliderShape.Circle2D => typeof(CircleCollider2D),
                _ => typeof(PolygonCollider2D)
            });
            switch (added)
            {
                case BoxCollider box:
                    box.center = fit.Center;
                    box.size = fit.Size;
                    break;
                case SphereCollider sphere:
                    sphere.center = fit.Center;
                    sphere.radius = fit.Radius;
                    break;
                case CapsuleCollider capsule:
                    capsule.center = fit.Center;
                    capsule.direction = fit.Axis;
                    capsule.radius = fit.Radius;
                    capsule.height = fit.Height;
                    break;
                case MeshCollider mesh:
                    mesh.convex = fit.Shape == ColliderShape.ConvexMesh;
                    mesh.sharedMesh = fit.Mesh;
                    break;
                case BoxCollider2D box:
                    box.offset = fit.Center;
                    box.size = fit.Size;
                    break;
                case CircleCollider2D circle:
                    circle.offset = fit.Center;
                    circle.radius = fit.Radius;
                    break;
                case PolygonCollider2D polygon:
                    polygon.offset = Vector2.zero;
                    polygon.pathCount = fit.Paths!.Count;
                    for (var i = 0; i < fit.Paths.Count; i++)
                    {
                        polygon.SetPath(i, fit.Paths[i]);
                    }

                    break;
            }

            if (added is Collider collider)
            {
                collider.isTrigger = isTrigger;
                collider.sharedMaterial = (PhysicsMaterial?)material;
            }
            else
            {
                ((Collider2D)added).isTrigger = isTrigger;
                ((Collider2D)added).sharedMaterial = (PhysicsMaterial2D?)material;
            }

            return added;
        }

        private static Object MaterialOf(ToolContext context, string reference, List<bool> kinds)
        {
            var found = ClipBuilder.ResolveObject(context, reference, typeof(Object), out _);
            if (kinds.Count > 1)
            {
                throw Invalid("'targets' get 2D and 3D colliders, and one physics material is only for one of them.", "Use one call for each kind.");
            }

            var wanted = kinds[0] ? typeof(PhysicsMaterial2D) : typeof(PhysicsMaterial);
            return wanted.IsInstanceOfType(found)
                ? found
                : throw Invalid($"'{reference}' is a {found.GetType().Name}, and a {(kinds[0] ? "2D" : "3D")} collider takes a {wanted.Name}.");
        }

        // ----- bodies -----

        private static RigidbodyResult Set3D(ToolContext context, GameObject go, float? mass, bool? isKinematic, bool? useGravity, BodyConstraint[]? constraints, List<string> warnings)
        {
            var added = !go.TryGetComponent<Rigidbody>(out var body);
            if (added)
            {
                body = (Rigidbody)ComponentAccess.Add(context, go, typeof(Rigidbody));
            }

            Undo.RecordObject(body, "Set Rigidbody");
            body.mass = mass ?? body.mass;
            body.isKinematic = isKinematic ?? body.isKinematic;
            body.useGravity = useGravity ?? body.useGravity;
            if (constraints != null)
            {
                body.constraints = constraints.Aggregate(RigidbodyConstraints.None, (all, one) => all | Constraint3D(one));
            }

            var hollow = body.isKinematic ? null : go.GetComponentsInChildren<MeshCollider>(true).FirstOrDefault(m => !m.convex && m.GetComponentInParent<Rigidbody>(true) == body);
            if (hollow != null)
            {
                warnings.Add($"The MeshCollider of '{hollow.name}' is not convex, and Unity does not let such a collider move by forces: it would pass through things. "
                    + "Set its m_Convex to true, or make the body kinematic.");
            }

            return new RigidbodyResult
            {
                Id = context.Objects.GetId(body), Component = nameof(Rigidbody), Added = added, Mass = body.mass, IsKinematic = body.isKinematic, UseGravity = body.useGravity,
                Constraints = Single3D.Where(c => (body.constraints & Constraint3D(c)) != 0).ToList()
            };
        }

        private static RigidbodyResult Set2D(ToolContext context, GameObject go, float? mass, bool? isKinematic, bool? useGravity, BodyConstraint[]? constraints)
        {
            var added = !go.TryGetComponent<Rigidbody2D>(out var body);
            if (added)
            {
                body = (Rigidbody2D)ComponentAccess.Add(context, go, typeof(Rigidbody2D));
            }

            Undo.RecordObject(body, "Set Rigidbody2D");
            if (mass != null)
            {
                // Otherwise the colliders decide the mass, and the value is lost.
                body.useAutoMass = false;
                body.mass = mass.Value;
            }

            if (isKinematic != null)
            {
                body.bodyType = isKinematic.Value ? RigidbodyType2D.Kinematic : RigidbodyType2D.Dynamic;
            }

            if (useGravity != null && useGravity.Value != (body.gravityScale != 0))
            {
                body.gravityScale = useGravity.Value ? 1 : 0;
            }

            if (constraints != null)
            {
                body.constraints = constraints.Aggregate(RigidbodyConstraints2D.None, (all, one) => all | Constraint2D(one));
            }

            return new RigidbodyResult
            {
                Id = context.Objects.GetId(body), Component = nameof(Rigidbody2D), Added = added, Mass = body.mass, IsKinematic = body.bodyType == RigidbodyType2D.Kinematic,
                UseGravity = body.gravityScale != 0, Constraints = Single2D.Where(c => (body.constraints & Constraint2D(c)) != 0).ToList()
            };
        }

        private static RigidbodyConstraints Constraint3D(BodyConstraint constraint)
        {
            return (RigidbodyConstraints)Enum.Parse(typeof(RigidbodyConstraints), constraint.ToString());
        }

        private static RigidbodyConstraints2D Constraint2D(BodyConstraint constraint)
        {
            return constraint == BodyConstraint.FreezeRotationZ
                ? RigidbodyConstraints2D.FreezeRotation
                : (RigidbodyConstraints2D)Enum.Parse(typeof(RigidbodyConstraints2D), constraint.ToString());
        }

        // ----- questions -----

        private static Vector3 SizeOf(PhysicsQueryKind kind, JToken? size)
        {
            if (size == null || size.Type == JTokenType.Null)
            {
                return kind is PhysicsQueryKind.Box or PhysicsQueryKind.Sphere ? throw Invalid($"{kind} needs a 'size'.", "Give one number, or {x, y, z} for a box.") : Vector3.zero;
            }

            if (kind is PhysicsQueryKind.Ray or PhysicsQueryKind.Ray2D)
            {
                throw Invalid($"{kind} has no 'size'.", "Use Box or Sphere for something that has a width.");
            }

            Vector3 value;
            if (size.Type is JTokenType.Integer or JTokenType.Float)
            {
                value = Vector3.one * (float)size;
            }
            else if (size is JObject parts && kind != PhysicsQueryKind.Sphere && parts.Properties().All(p => p.Name is "x" or "y" or "z" && p.Value.Type is JTokenType.Integer or JTokenType.Float)
                     && parts["x"] != null && parts["y"] != null && (parts["z"] != null || kind == PhysicsQueryKind.Overlap2D))
            {
                value = new Vector3((float)parts["x"]!, (float)parts["y"]!, (float?)parts["z"] ?? 1);
            }
            else
            {
                throw Invalid($"'size' of {kind} is {ToolLog.Short(size.ToString(Formatting.None))}.", kind == PhysicsQueryKind.Sphere ? "Give one number: the diameter." : "Give one number, or {x, y, z}.");
            }

            return value.x > 0 && value.y > 0 && value.z > 0 && !float.IsInfinity(value.sqrMagnitude) ? value : throw Invalid("'size' must be above 0.");
        }

        private static List<PhysicsHit> Query3D(
            ToolContext context, PhysicsQueryKind kind, Vector3 origin, Vector3 direction, Vector3 size, float distance, int mask, bool triggers, out string? note)
        {
            var also = triggers ? QueryTriggerInteraction.Collide : QueryTriggerInteraction.Ignore;
            note = null;
            if (kind == PhysicsQueryKind.Overlap)
            {
                var found = size == Vector3.zero ? Physics.OverlapSphere(origin, 0.0001f, mask, also) : Physics.OverlapBox(origin, size / 2, Quaternion.identity, mask, also);
                return found.Select(c =>
                {
                    // Unity has no nearest point for a mesh that is not convex, and none for a terrain.
                    var point = c is BoxCollider || c is SphereCollider || c is CapsuleCollider || c is MeshCollider { convex: true } ? c.ClosestPoint(origin) : (Vector3?)null;
                    return HitOf(context, c.gameObject, c.GetType().Name, c.isTrigger, point, null, point != null ? Vector3.Distance(origin, point.Value) : 0, null);
                }).ToList();
            }

            var hits = kind switch
            {
                PhysicsQueryKind.Box => Physics.BoxCastAll(origin, size / 2, direction, Quaternion.identity, distance, mask, also),
                PhysicsQueryKind.Sphere => Physics.SphereCastAll(origin, size.x / 2, direction, distance, mask, also),
                _ => Physics.RaycastAll(origin, direction, distance, mask, also)
            };
            if (kind == PhysicsQueryKind.Ray)
            {
                var around = Physics.OverlapSphere(origin, 0.0001f, mask, also);
                if (around.Length > 0)
                {
                    note = $"'origin' is inside of {string.Join(", ", around.Take(MaxNamed).Select(c => $"'{c.name}'"))}: a ray does not hit the collider that it starts in.";
                }
            }

            // A box or a sphere that touches something where it starts has no point: Unity gives zeros.
            return hits.Select(h => kind != PhysicsQueryKind.Ray && h.distance <= 0 && h.point == Vector3.zero
                ? HitOf(context, h.collider.gameObject, h.collider.GetType().Name, h.collider.isTrigger, null, null, 0, true)
                : HitOf(context, h.collider.gameObject, h.collider.GetType().Name, h.collider.isTrigger, h.point, h.normal, h.distance, null)).ToList();
        }

        private static List<PhysicsHit> Query2D(ToolContext context, PhysicsQueryKind kind, Vector2 origin, Vector2 direction, Vector2 size, float distance, int mask, bool triggers)
        {
            var filter = new ContactFilter2D { useTriggers = triggers };
            filter.SetLayerMask(mask);
            if (kind == PhysicsQueryKind.Overlap2D)
            {
                var found = new List<Collider2D>();
                if (size == Vector2.zero)
                {
                    Physics2D.OverlapPoint(origin, filter, found);
                }
                else
                {
                    Physics2D.OverlapBox(origin, size, 0, filter, found);
                }

                return found.Select(c =>
                {
                    var point = c.OverlapPoint(origin) ? origin : c.ClosestPoint(origin);
                    return HitOf(context, c.gameObject, c.GetType().Name, c.isTrigger, point, null, Vector2.Distance(origin, point), null);
                }).ToList();
            }

            var hits = new List<RaycastHit2D>();
            Physics2D.Raycast(origin, direction, filter, hits, distance);
            return hits.Select(h => HitOf(
                context, h.collider.gameObject, h.collider.GetType().Name, h.collider.isTrigger, h.point, h.distance > 0 ? h.normal : (Vector3?)null, h.distance, h.distance > 0 ? (bool?)null : true)).ToList();
        }

        private static PhysicsHit HitOf(ToolContext context, GameObject go, string collider, bool trigger, Vector3? point, Vector3? normal, float distance, bool? atStart)
        {
            return new PhysicsHit
            {
                Object = ComponentTools.RefOf(context, go), Path = PathOf(go), Collider = collider, Layer = NamedValues.LayerName(go.layer), Trigger = trigger,
                Point = point, Normal = normal, Distance = distance, AtStart = atStart
            };
        }

        // ----- the simulation -----

        private static SimulationResult Simulate(ToolContext context, float seconds, string[]? targets, int limit, bool keep)
        {
            if (!(seconds >= 0 && seconds <= MaxSeconds))
            {
                throw Invalid($"'seconds' must be from 0 to {MaxSeconds}, got {seconds}.");
            }

            Paging.Parse(limit, null);
            var warnings = new List<string>();
            var moving = targets != null ? Moving(context, targets, warnings) : null;
            var watch = Stopwatch.StartNew();
            using var sandbox = PhysicsSandbox.Make(SceneAccess.AllRoots(), moving, context.CancellationToken);
            var copied = watch.ElapsedMilliseconds;
            sandbox.Run(seconds, UnityEngine.Time.fixedDeltaTime, TimeLimit, context.CancellationToken);
            ToolLog.Trace($"{(keep ? "settle_physics" : "simulate_physics")}, request {context.RequestId}: {sandbox.Bodies.Count(b => b.Moves)} of {sandbox.Bodies.Count} bodies moved for {sandbox.Time:0.##} of {seconds:0.##} s, "
                + $"{(sandbox.Settled != null ? "at rest" : sandbox.OutOfTime ? "out of time" : "not at rest")}, {sandbox.Contacts.Count} contacts; copied in {copied} ms, done in {watch.ElapsedMilliseconds} ms.");
            if (sandbox.OutOfTime)
            {
                var late = $"The editor had worked on it for {TimeLimit.TotalSeconds:0.#} seconds when {sandbox.Time:0.##} of {seconds:0.##} seconds of the game were done";
                if (keep)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, late + ". Nothing was changed.", "Name fewer objects in 'targets', or ask for fewer seconds.");
                }

                warnings.Add(late + ": the answer shows the bodies at that moment. Name fewer objects in 'targets' to get further.");
            }

            var moved = sandbox.Bodies.Where(b => b.Moves).ToList();
            var listed = moved.Select(b => (Body: b, Distance: Vector3.Distance(b.Start, b.Position), Falling: sandbox.IsFalling(b))).OrderByDescending(b => b.Distance).ToList();
            var result = new SimulationResult
            {
                Seconds = sandbox.Time,
                SettledAt = sandbox.Settled,
                Kept = keep,
                BodiesTotal = listed.Count,
                Bodies = listed.Take(limit).Select(b => new SimulatedBody
                {
                    Object = ComponentTools.RefOf(context, b.Body.Original.gameObject),
                    Path = PathOf(b.Body.Original.gameObject),
                    Position = b.Body.Position,
                    Rotation = b.Body.Rotation.eulerAngles,
                    Sleeping = b.Body.Sleeping,
                    Moved = b.Distance,
                    Speed = b.Body.Velocity.magnitude,
                    Falling = b.Falling ? true : (bool?)null
                }).ToList(),
                ContactsTotal = sandbox.Contacts.Count,
                Contacts = sandbox.Contacts.Take(limit).Select(c => new SimulatedContact
                {
                    A = ComponentTools.RefOf(context, c.A), B = ComponentTools.RefOf(context, c.B), Trigger = c.Trigger, Time = c.Time
                }).ToList()
            };
            Warn(sandbox, moved, listed.Where(b => b.Falling).Select(b => b.Body.Original.gameObject).ToList(), warnings);
            if (keep)
            {
                Keep(sandbox);
            }

            result.Warnings = warnings.Count > 0 ? warnings : null;
            return result;
        }

        private static void Warn(PhysicsSandbox sandbox, List<SandboxBody> moved, List<GameObject> falling, List<string> warnings)
        {
            if (moved.Count == 0)
            {
                warnings.Add("Nothing can move: there is no active body that is not kinematic. set_rigidbody makes one.");
            }

            if (falling.Count > 0)
            {
                warnings.Add($"Still falling at the end with nothing below to hold them: {Names(falling)}. A floor needs a collider, and the two layers have to collide.");
            }

            var hollow = moved.Select(b => b.Original.gameObject).Where(go => go.GetComponentsInChildren<MeshCollider>().Any(
                m => m.enabled && !m.convex && !m.isTrigger && m.attachedRigidbody != null && m.attachedRigidbody.gameObject == go)).ToList();
            if (hollow.Count > 0)
            {
                warnings.Add($"A MeshCollider that is not convex cannot move by forces, so these pass through things: {Names(hollow)}. Set m_Convex to true.");
            }

            var broken = sandbox.BrokenJoints();
            if (broken.Count > 0)
            {
                warnings.Add($"Joints that broke on the way; in the scene they are whole: {Names(broken)}.");
            }

            if (sandbox.ModifiedContacts > 0)
            {
                warnings.Add($"{sandbox.ModifiedContacts} colliders let a script change their contacts (hasModifiableContacts). It did not run, so the game may differ.");
            }
        }

        private static HashSet<GameObject> Moving(ToolContext context, string[] targets, List<string> warnings)
        {
            if (targets.Length == 0)
            {
                throw Invalid("'targets' is empty.", "Leave it out to let every body move.");
            }

            var moving = new HashSet<GameObject>();
            foreach (var target in targets)
            {
                var go = ObjectOf(context, target);
                SceneAccess.RequireSceneObject(go, target);
                if (!SceneAccess.Loaded().Contains(go.scene))
                {
                    throw Invalid($"'{target}' is in Prefab Mode, not in an open scene.", "Place an instance of the prefab in a scene and use that.");
                }

                var bodies = go.GetComponentsInChildren<Component>().Where(c => c is Rigidbody || c is Rigidbody2D || c is ArticulationBody).ToList();
                if (bodies.Count == 0)
                {
                    throw Invalid($"'{target}' has no active Rigidbody or Rigidbody2D, and nothing below it has one, so physics does not move it.", "Add one with set_rigidbody.");
                }

                var still = bodies.Where(b => b is Rigidbody { isKinematic: true } || (b is Rigidbody2D flat && flat.bodyType != RigidbodyType2D.Dynamic)).Select(b => b.gameObject).ToList();
                if (still.Count > 0)
                {
                    warnings.Add($"Kinematic or static, so forces do not move them: {Names(still)}.");
                }

                moving.UnionWith(bodies.Select(b => b.gameObject));
            }

            return moving;
        }

        private static void Keep(PhysicsSandbox sandbox)
        {
            // Parents first: moving one takes along what is below it, and that has a place of its own.
            foreach (var body in sandbox.Bodies.OrderBy(b => DepthOf(b.Original.transform)))
            {
                if (PhysicsSandbox.HasMoved(body))
                {
                    var transform = body.Original.transform;
                    Undo.RecordObject(transform, "Settle physics");
                    transform.SetPositionAndRotation(body.Position, body.Rotation);
                    SceneAccess.MarkDirty(transform.gameObject);
                }
            }
        }

        private static int DepthOf(Transform transform)
        {
            var depth = 0;
            for (var node = transform.parent; node != null; node = node.parent)
            {
                depth++;
            }

            return depth;
        }

        // ----- shared -----

        private static List<(GameObject Go, string Reference)> Editable(ToolContext context, string[] targets)
        {
            var found = targets.Select(t => (Go: ObjectOf(context, t), Reference: t)).GroupBy(f => f.Go).Select(g => g.First()).ToList();
            if (found.Select(f => EditorUtility.IsPersistent(f.Go)).Distinct().Count() > 1)
            {
                throw Invalid("'targets' has objects of a scene and of a prefab file.", "Use one call for the scene and another one for the prefabs.");
            }

            // All of them before the first change.
            return found.Select(f => (SceneAccess.Editable(context, f.Go, f.Reference), f.Reference)).ToList();
        }

        private static GameObject ObjectOf(ToolContext context, string reference)
        {
            var found = context.Objects.Resolve<Object>(reference);
            return found switch
            {
                GameObject own => own,
                Component component => component.gameObject,
                _ => throw Invalid($"'{reference}' is a {found.GetType().Name}, not an object of a scene.", "Give the id or the scene path of an object.")
            };
        }

        private static void RequireOneKind(GameObject go, bool flat, string what, string reference)
        {
            var other = flat ? PhysicsKinds.First3D(go) : PhysicsKinds.First2D(go);
            if (other != null)
            {
                throw Invalid(
                    $"'{reference}' has {other.GetType().Name}, which is {(flat ? "3D" : "2D")} physics, so it cannot get {what}: the two do not see each other, and Unity does not let one object have both.",
                    $"Use the {(flat ? "3D" : "2D")} kind here too, or take the present components away with remove_component first.");
            }
        }

        private static string Describe(IEnumerable<LayerCollision> pairs, Func<LayerCollision, bool> value)
        {
            return string.Join(", ", pairs.Select(p => $"{p.A} - {p.B}: {(value(p) ? "collide" : "pass")}"));
        }

        private static string Names(List<GameObject> objects)
        {
            return string.Join(", ", objects.Take(MaxNamed).Select(o => PathOf(o) ?? $"'{o.name}'")) + (objects.Count > MaxNamed ? $" and {objects.Count - MaxNamed} more" : "");
        }

        private static string? PathOf(GameObject go)
        {
            return go.scene.IsValid() && !SceneAccess.IsInPrefab(go) ? ScenePaths.Of(go.transform) : null;
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.", hint);
        }
    }
}
