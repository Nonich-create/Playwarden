#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Unity.Collections;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>Which components are physics, and of which of the two kinds that know nothing of each other.</summary>
    internal static class PhysicsKinds
    {
        private static readonly Type[] Kinds3D = { typeof(Rigidbody), typeof(ArticulationBody), typeof(Collider), typeof(Joint), typeof(ConstantForce) };

        // PhysicsUpdateBehaviour2D is the base class of ConstantForce2D.
        private static readonly Type[] Kinds2D = { typeof(Rigidbody2D), typeof(Collider2D), typeof(Joint2D), typeof(Effector2D), typeof(PhysicsUpdateBehaviour2D) };

        public static IEnumerable<Type> All => Kinds3D.Concat(Kinds2D);

        public static Component? First3D(GameObject go)
        {
            return First(go, Kinds3D);
        }

        public static Component? First2D(GameObject go)
        {
            return First(go, Kinds2D);
        }

        private static Component? First(GameObject go, Type[] kinds)
        {
            foreach (var kind in kinds)
            {
                if (go.TryGetComponent(kind, out var found))
                {
                    return found;
                }
            }

            return null;
        }
    }

    /// <summary>A body that moves in the sandbox.</summary>
    internal sealed class SandboxBody
    {
        public SandboxBody(Component original, Component copy, bool moves)
        {
            Original = original;
            Copy = copy;
            Moves = moves;
            Start = original.transform.position;
        }

        public Component Original { get; }

        public Component Copy { get; }

        /// <summary>False for a body that something else than forces moves: it is kinematic or static, or it was not asked for.</summary>
        public bool Moves { get; }

        public Vector3 Start { get; }

        public Vector3 Position => Copy.transform.position;

        public Quaternion Rotation => Copy.transform.rotation;

        public bool Sleeping => Copy switch
        {
            Rigidbody body => body.IsSleeping(),
            ArticulationBody body => body.IsSleeping(),
            Rigidbody2D body => !body.simulated || body.IsSleeping(),
            _ => true
        };

        public Vector3 Velocity => Copy switch
        {
            Rigidbody body => body.linearVelocity,
            ArticulationBody body => body.linearVelocity,
            Rigidbody2D body => body.linearVelocity,
            _ => Vector3.zero
        };

        public bool UsesGravity => Copy switch
        {
            Rigidbody body => body.useGravity,
            ArticulationBody body => body.useGravity,
            Rigidbody2D body => body.gravityScale > 0,
            _ => false
        };
    }

    /// <summary>Two objects that have touched, the first time that they did.</summary>
    internal sealed class SandboxContact
    {
        public SandboxContact(GameObject a, GameObject b, bool trigger, float time)
        {
            A = a;
            B = b;
            Trigger = trigger;
            Time = time;
        }

        public GameObject A { get; }

        public GameObject B { get; }

        public bool Trigger { get; }

        public float Time { get; }
    }

    /// <summary>
    /// The physics of the open scenes in a world of its own: bodies, colliders, joints and forces are copied into a preview scene, which has its own
    /// physics, and only the copy moves. So nothing has to be put back, whatever happens on the way: positions, velocities, joints that break, Undo
    /// and the unsaved marks of the scenes stay as they are. The copy has no script, so no code of the game runs. Main thread only.
    /// </summary>
    internal sealed class PhysicsSandbox : IDisposable
    {
        private const float MovedDistance = 0.0001f;
        private const float TurnedAngle = 0.01f;
        private const float FallingSpeed = 1;
        private const int FirstOverlaps = 64;

        // The parts of a tilemap that its collider takes its shape from. By name: the module is not needed for anything else.
        private static readonly string[] TilemapParts = { "UnityEngine.Grid", "UnityEngine.Tilemaps.Tilemap" };

        private static readonly FieldInfo? ContactEventField = typeof(Physics).GetField("ContactEvent", BindingFlags.NonPublic | BindingFlags.Static);

        private readonly Dictionary<Transform, Transform> _transforms = new Dictionary<Transform, Transform>();
        private readonly Dictionary<Object, Object> _copies = new Dictionary<Object, Object>();
        private readonly Dictionary<Object, Component> _originals = new Dictionary<Object, Component>();
        private readonly List<Collider> _triggers = new List<Collider>();
        private readonly List<Collider2D> _colliders2D = new List<Collider2D>();
        private readonly List<(Component Original, Component Copy)> _joints = new List<(Component, Component)>();
        private readonly HashSet<(GameObject, GameObject, bool)> _met = new HashSet<(GameObject, GameObject, bool)>();
        private readonly HashSet<Component> _touching = new HashSet<Component>();
        private readonly List<Collider2D> _found2D = new List<Collider2D>();
        private Collider[] _overlaps = new Collider[FirstOverlaps];
        private Scene _scene;
        private PhysicsScene _physics;
        private PhysicsScene2D _physics2D;
        private GameObject? _holder;
        private GameObject? _blank;
        private bool _has3D;
        private bool _has2D;
        private bool _asked;

        private PhysicsSandbox()
        {
        }

        /// <summary>Called after every step with its number. For tests.</summary>
        internal static Action<int>? Stepped { get; set; }

        public List<SandboxBody> Bodies { get; } = new List<SandboxBody>();

        public List<SandboxContact> Contacts { get; } = new List<SandboxContact>();

        /// <summary>Seconds that have passed in the copy.</summary>
        public float Time { get; private set; }

        /// <summary>When the last body came to rest; null when one still moves.</summary>
        public float? Settled { get; private set; }

        /// <summary>The limit of real time ended the simulation.</summary>
        public bool OutOfTime { get; private set; }

        /// <summary>Contacts of these objects are changed by a script, which does not run here.</summary>
        public int ModifiedContacts { get; private set; }

        /// <param name="roots">The roots of the open scenes.</param>
        /// <param name="moving">The objects whose bodies move; the other bodies stand still. Null: all of them move.</param>
        public static PhysicsSandbox Make(IEnumerable<Transform> roots, ICollection<GameObject>? moving, CancellationToken token)
        {
            var sandbox = new PhysicsSandbox();
            try
            {
                sandbox.Build(roots, moving, token);
                return sandbox;
            }
            catch
            {
                sandbox.Dispose();
                throw;
            }
        }

        /// <summary>Moves the copy on. It ends early when every body sleeps: nothing would change any more.</summary>
        /// <param name="limit">Real time: the editor stands still meanwhile.</param>
        public void Run(float seconds, float step, TimeSpan limit, CancellationToken token)
        {
            var steps = Mathf.CeilToInt((seconds / step) - 0.001f);
            var watch = Stopwatch.StartNew();
            var others = ContactEventField?.GetValue(null) as Delegate;

            // Code of the project that listens for contacts in the editor would get those of the copy.
            ContactEventField?.SetValue(null, null);
            Physics.ContactEvent += Listen;
            try
            {
                for (var i = 0; i < steps; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (watch.Elapsed > limit)
                    {
                        OutOfTime = true;
                        return;
                    }

                    Step(step, i + 1);
                    Stepped?.Invoke(i);
                    if (Bodies.All(b => !b.Moves || b.Sleeping))
                    {
                        Settled = Time;
                        return;
                    }
                }
            }
            finally
            {
                Physics.ContactEvent -= Listen;
                if (others != null)
                {
                    ContactEventField!.SetValue(null, others);
                }
            }
        }

        public static bool HasMoved(SandboxBody body)
        {
            var now = body.Original.transform;
            return Vector3.Distance(now.position, body.Position) > MovedDistance || Quaternion.Angle(now.rotation, body.Rotation) > TurnedAngle;
        }

        /// <summary>The body goes down, touches nothing and will not stop by itself.</summary>
        public bool IsFalling(SandboxBody body)
        {
            var gravity = body.Copy is Rigidbody2D ? (Vector3)Physics2D.gravity : Physics.gravity;
            return body.Moves && body.UsesGravity && !body.Sleeping && !_touching.Contains(body.Copy)
                && Vector3.Dot(body.Velocity, gravity.normalized) > FallingSpeed;
        }

        /// <summary>The objects whose joints have broken.</summary>
        public List<GameObject> BrokenJoints()
        {
            return _joints.Where(j => j.Copy == null || (j.Copy is Joint2D { enabled: false })).Select(j => j.Original.gameObject).Distinct().ToList();
        }

        public void Dispose()
        {
            foreach (var go in new[] { _holder, _blank })
            {
                if (go != null)
                {
                    Object.DestroyImmediate(go);
                }
            }

            if (_scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(_scene);
            }
        }

        // ----- the copy -----

        private void Build(IEnumerable<Transform> roots, ICollection<GameObject>? moving, CancellationToken token)
        {
            _asked = moving != null;
            _scene = EditorSceneManager.NewPreviewScene();
            _physics = _scene.GetPhysicsScene();
            _physics2D = _scene.GetPhysicsScene2D();
            if (_physics == Physics.defaultPhysicsScene || _physics2D == Physics2D.defaultPhysicsScene)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, "Unity gave no separate physics to simulate in. Nothing was changed.", "Let the game run instead: enter_play_mode, then wait_game_time.");
            }

            // Nothing wakes up below an inactive object, so the copy is complete when the physics learns of it.
            _holder = NewRoot("AI Bridge Physics");
            _holder.SetActive(false);
            _blank = NewRoot("AI Bridge Blank");

            var sources = new List<GameObject>();
            var known = new HashSet<GameObject>();
            foreach (var root in roots)
            {
                foreach (var kind in PhysicsKinds.All)
                {
                    foreach (var component in root.GetComponentsInChildren(kind, false))
                    {
                        if (known.Add(component.gameObject))
                        {
                            sources.Add(component.gameObject);
                        }
                    }
                }
            }

            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                CopyPhysics(source, moving == null || moving.Contains(source));
            }

            foreach (var copy in _copies.Values)
            {
                Redirect(copy);
            }

            _holder.SetActive(true);
        }

        private GameObject NewRoot(string name)
        {
            // Created this way it is in no open scene, not even for a moment.
            var go = EditorUtility.CreateGameObjectWithHideFlags(name, HideFlags.HideAndDontSave);
            SceneManager.MoveGameObjectToScene(go, _scene);
            return go;
        }

        // With everything above it: a scale or a turn of a parent can give a collider a shape that no single object has.
        private Transform CopyOf(Transform source)
        {
            if (_transforms.TryGetValue(source, out var known))
            {
                return known;
            }

            var parent = source.parent != null ? CopyOf(source.parent) : _holder!.transform;
            var go = Object.Instantiate(_blank!, parent, false);
            go.name = source.name;
            go.layer = source.gameObject.layer;
            var copy = go.transform;
            copy.localPosition = source.localPosition;
            copy.localRotation = source.localRotation;
            copy.localScale = source.localScale;
            _transforms[source] = copy;
            _copies[source] = copy;
            _copies[source.gameObject] = go;

            foreach (var name in TilemapParts)
            {
                if (source.GetComponent(name.Substring(name.LastIndexOf('.') + 1)) is { } part && part != null && part.GetType().FullName == name)
                {
                    CopyComponent(part, go);
                }
            }

            return copy;
        }

        private void CopyPhysics(GameObject source, bool moves)
        {
            var target = CopyOf(source.transform).gameObject;

            // The body first: a joint and a composite collider would add one of their own.
            if (source.TryGetComponent<Rigidbody>(out var body))
            {
                var copy = (Rigidbody)CopyComponent(body, target);
                copy.interpolation = RigidbodyInterpolation.None;
                copy.isKinematic |= !moves;
                _has3D = true;
                Bodies.Add(new SandboxBody(body, copy, !copy.isKinematic));
            }

            if (source.TryGetComponent<Rigidbody2D>(out var body2D))
            {
                var copy = (Rigidbody2D)CopyComponent(body2D, target);
                copy.interpolation = RigidbodyInterpolation2D.None;
                if (!moves && copy.bodyType == RigidbodyType2D.Dynamic)
                {
                    copy.bodyType = RigidbodyType2D.Kinematic;
                }

                _has2D = true;
                Bodies.Add(new SandboxBody(body2D, copy, copy.bodyType == RigidbodyType2D.Dynamic));
            }

            // Without its body an articulation that has to stand still is nothing but colliders.
            if (moves && source.TryGetComponent<ArticulationBody>(out var link) && link.enabled)
            {
                _has3D = true;
                Bodies.Add(new SandboxBody(link, CopyComponent(link, target), !link.immovable || !IsRoot(link)));
            }

            foreach (var component in source.GetComponents<Component>())
            {
                switch (component)
                {
                    case Collider { enabled: true } collider:
                        var shape = (Collider)CopyComponent(collider, target);
                        if (shape.hasModifiableContacts)
                        {
                            ModifiedContacts++;
                            shape.hasModifiableContacts = false;
                        }

                        shape.providesContacts = true;
                        _has3D = true;
                        if (shape.isTrigger)
                        {
                            _triggers.Add(shape);
                        }

                        break;
                    case Collider2D { enabled: true } collider2D:
                        _colliders2D.Add((Collider2D)CopyComponent(collider2D, target));
                        _has2D = true;
                        break;
                    case Joint _:
                    case Joint2D { enabled: true }:
                        _joints.Add((component, CopyComponent(component, target)));
                        break;
                    case ConstantForce { enabled: true }:
                    case Effector2D { enabled: true }:
                    case PhysicsUpdateBehaviour2D { enabled: true }:
                        CopyComponent(component, target);
                        break;
                }
            }
        }

        private static bool IsRoot(ArticulationBody body)
        {
            return body.transform.parent == null || body.transform.parent.GetComponentInParent<ArticulationBody>() == null;
        }

        private Component CopyComponent(Component source, GameObject target)
        {
            var copy = target.AddComponent(source.GetType());
            if (copy == null)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not copy the {source.GetType().Name} of '{source.name}' to simulate it. Nothing was changed.");
            }

            EditorUtility.CopySerialized(source, copy);
            _copies[source] = copy;
            _originals[copy] = source;
            return copy;
        }

        // A joint of the copy holds the copy of the other body, never the body in the scene.
        private void Redirect(Object copy)
        {
            if (copy is Transform || !(copy is Component))
            {
                return;
            }

            using var serialized = new SerializedObject(copy);
            var property = serialized.GetIterator();
            while (property.Next(true))
            {
                if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_GameObject"
                    || !(property.objectReferenceValue is { } value) || value == null || EditorUtility.IsPersistent(value) || !(value is Component || value is GameObject))
                {
                    continue;
                }

                property.objectReferenceValue = _copies.TryGetValue(value, out var other) ? other : null;
            }

            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        // ----- the steps -----

        private void Step(float step, int number)
        {
            _touching.Clear();
            Time = step * number;
            if (_has3D)
            {
                _physics.Simulate(step);
                FindTriggers();
            }

            if (_has2D)
            {
                _physics2D.Simulate(step);
                FindContacts2D();
            }
        }

        private void Listen(PhysicsScene scene, NativeArray<ContactPairHeader>.ReadOnly headers)
        {
            if (scene != _physics)
            {
                return;
            }

            for (var i = 0; i < headers.Length; i++)
            {
                var header = headers[i];
                for (var k = 0; k < header.pairCount; k++)
                {
                    ref readonly var pair = ref header.GetContactPair(k);
                    if (!pair.isCollisionExit)
                    {
                        Meet(pair.collider, pair.otherCollider, false);
                    }
                }
            }
        }

        // Unity tells only scripts about triggers, so the overlaps are looked for.
        private void FindTriggers()
        {
            foreach (var trigger in _triggers)
            {
                if (trigger == null)
                {
                    continue;
                }

                var bounds = trigger.bounds;
                int count;
                while ((count = _physics.OverlapBox(bounds.center, bounds.extents, _overlaps, Quaternion.identity, ~0, QueryTriggerInteraction.Collide)) == _overlaps.Length)
                {
                    _overlaps = new Collider[_overlaps.Length * 2];
                }

                for (var i = 0; i < count; i++)
                {
                    var other = _overlaps[i];
                    var body = BodyOf(trigger);
                    var otherBody = BodyOf(other);
                    if (other != trigger && (body != null || otherBody != null) && body != otherBody && Collide(trigger, other)
                        && Physics.ComputePenetration(
                            trigger, trigger.transform.position, trigger.transform.rotation, other, other.transform.position, other.transform.rotation, out _, out _))
                    {
                        Meet(trigger, other, true);
                    }
                }
            }
        }

        private void FindContacts2D()
        {
            var all = ContactFilter2D.noFilter;
            foreach (var collider in _colliders2D)
            {
                if (collider == null || collider.attachedRigidbody == null)
                {
                    continue;
                }

                collider.GetContacts(all, _found2D);
                foreach (var other in _found2D)
                {
                    Meet(collider, other, collider.isTrigger || other.isTrigger);
                }
            }
        }

        private void Meet(Component? a, Component? b, bool trigger)
        {
            if (a == null || b == null || !_originals.TryGetValue(a, out var first) || !_originals.TryGetValue(b, out var second))
            {
                return;
            }

            var firstBody = BodyOf(a);
            var secondBody = BodyOf(b);
            if (!trigger)
            {
                foreach (var body in new[] { firstBody, secondBody })
                {
                    if (body != null)
                    {
                        _touching.Add(body);
                    }
                }
            }

            // With targets what the other bodies touch is not what was asked for.
            if (_asked && !Moves(firstBody) && !Moves(secondBody))
            {
                return;
            }

            // The one that moves is named first.
            if (!Moves(firstBody) && Moves(secondBody))
            {
                (first, second) = (second, first);
            }

            var pair = (first.gameObject, second.gameObject, trigger);
            if (!_met.Contains((second.gameObject, first.gameObject, trigger)) && _met.Add(pair))
            {
                Contacts.Add(new SandboxContact(pair.Item1, pair.Item2, trigger, Time));
            }
        }

        private static Component? BodyOf(Component collider)
        {
            return collider switch
            {
                Collider2D shape => shape.attachedRigidbody,
                Collider shape when shape.attachedRigidbody != null => shape.attachedRigidbody,
                Collider shape => shape.attachedArticulationBody,
                _ => null
            };
        }

        private static bool Moves(Component? body)
        {
            return body switch
            {
                Rigidbody own => own != null && !own.isKinematic,
                Rigidbody2D own => own != null && own.bodyType == RigidbodyType2D.Dynamic,
                _ => body != null
            };
        }

        // As Unity decides it: the overrides of the colliders and their bodies win over the table of the project, and of two the one with the higher priority.
        private static bool Collide(Collider a, Collider b)
        {
            var first = Override(a, b);
            var second = Override(b, a);
            if (a.layerOverridePriority != b.layerOverridePriority)
            {
                var strong = a.layerOverridePriority > b.layerOverridePriority ? first : second;
                return strong ?? !Physics.GetIgnoreLayerCollision(a.gameObject.layer, b.gameObject.layer);
            }

            return first != false && second != false
                && (first == true || second == true || !Physics.GetIgnoreLayerCollision(a.gameObject.layer, b.gameObject.layer));
        }

        private static bool? Override(Collider collider, Collider other)
        {
            var body = collider.attachedRigidbody;
            var bit = 1 << other.gameObject.layer;
            var exclude = collider.excludeLayers | (body != null ? (int)body.excludeLayers : 0);
            var include = collider.includeLayers | (body != null ? (int)body.includeLayers : 0);
            return (exclude & bit) != 0 ? false : (include & bit) != 0 ? true : (bool?)null;
        }
    }
}
