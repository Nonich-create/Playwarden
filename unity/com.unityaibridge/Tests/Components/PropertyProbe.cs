using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A component with a field of every kind that Unity serializes.</summary>
    public class PropertyProbe : MonoBehaviour
    {
        public int whole = 1;
        public byte small = 2;
        public long large = 3;
        public ulong huge = 4;
        public float real = 1.5f;
        public double precise = 2.5;
        public bool flag;
        public string text = "old";
        public char letter = 'a';
        public Mood mood = Mood.Calm;
        public Sides sides = Sides.Left;
        public LayerMask layers;
        public RenderingLayerMask renderingLayers;
        public Vector2 v2;
        public Vector3 v3 = new Vector3(1, 2, 3);
        public Vector4 v4;
        public Vector2Int v2Int;
        public Vector3Int v3Int;
        public Quaternion rotation = Quaternion.identity;
        public Color color = Color.red;
        public Rect rect;
        public RectInt rectInt;
        public Bounds bounds;
        public BoundsInt boundsInt;
        public AnimationCurve curve = AnimationCurve.Linear(0, 0, 1, 1);
        public Gradient gradient = new Gradient();
        public Hash128 hash;
        public ExposedReference<GameObject> exposed;
        public EntityId entity;

        public GameObject friend;
        public Rigidbody body;
        public Material material;
        public ProbeAsset asset;
        public List<GameObject> friends = new List<GameObject>();

        public Stats stats = new Stats();
        public List<Item> items = new List<Item>();
        public int[] numbers = Array.Empty<int>();

        public Slots slots;
        public List<Slots> racks = new List<Slots>();

        [SerializeReference] public IShape shape;
        [SerializeReference] public List<IShape> shapes = new List<IShape>();

        [HideInInspector] public int hidden = 7;

        private void OnValidate()
        {
            whole = Mathf.Min(whole, 1000);
        }
    }

    public enum Mood
    {
        Calm = 10,
        Angry = 20,
        Sad = 30
    }

    [Flags]
    public enum Sides
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 4
    }

    [Serializable]
    public class Stats
    {
        public int health = 100;
        public Resistance resistance = new Resistance();
    }

    [Serializable]
    public class Resistance
    {
        public float fire = 0.5f;
        public Deep deep = new Deep();
    }

    [Serializable]
    public class Deep
    {
        public int level = 3;
    }

    [Serializable]
    public struct Item
    {
        public string name;
        public int count;
        public Vector3 offset;
        public GameObject prefab;
        public List<int> codes;
    }

    /// <summary>A buffer of a fixed size. C# allows it only in a struct.</summary>
    [Serializable]
    public unsafe struct Slots
    {
        public const int Size = 3;

        public fixed int cells[Size];

        /// <summary>For code that is not unsafe.</summary>
        public int[] ToArray()
        {
            var copy = new int[Size];
            for (var i = 0; i < Size; i++)
            {
                copy[i] = cells[i];
            }

            return copy;
        }
    }

    public interface IShape
    {
    }

    [Serializable]
    public class Circle : IShape
    {
        public float radius = 1;
        public string label = "circle";
    }

    [Serializable]
    public class Group : IShape
    {
        public int size;
        [SerializeReference] public IShape inner;
    }

    [Serializable]
    public abstract class AbstractShape : IShape
    {
    }

    public class ProbeAsset : ScriptableObject
    {
        public int value;
    }
}
