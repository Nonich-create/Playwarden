using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    public enum RuntimeMood
    {
        Calm,
        Angry
    }

    [Serializable]
    public struct RuntimeItem
    {
        public string name;
        public int count;
    }

    [Serializable]
    public class RuntimeInventory
    {
        public List<RuntimeItem> items = new List<RuntimeItem> { new RuntimeItem { name = "Sword", count = 1 }, new RuntimeItem { name = "Shield", count = 2 } };
        public int gold = 10;
    }

    public class RuntimeConfig : ScriptableObject
    {
        public float gravity = 9.8f;
        public RuntimeItem featured;
        public RuntimeInventory stash = new RuntimeInventory();
    }

    /// <summary>A key whose text cannot be made.</summary>
    public class RuntimeMute
    {
        public override string ToString()
        {
            throw new InvalidOperationException("mute");
        }
    }

    /// <summary>Members that fail only when their value is looked at, next to one that does not.</summary>
    public class RuntimeTrap
    {
        public int fine = 1;

        public Dictionary<RuntimeMute, int> mute = new Dictionary<RuntimeMute, int> { [new RuntimeMute()] = 1 };

        public IEnumerable<int> Broken
        {
            get
            {
                yield return 1;
                throw new InvalidOperationException("changed meanwhile");
            }
        }
    }

    /// <summary>A component whose setter throws.</summary>
    public class RuntimeThrower : MonoBehaviour
    {
        public int Value
        {
            get => 0;
            set => throw new InvalidOperationException("no");
        }
    }

    /// <summary>The state of a game: what a tool reads and writes in Play Mode, with everything that Unity does not serialize.</summary>
    public class RuntimeProbe : MonoBehaviour
    {
        public int score = 5;
        public float speed = 1.5f;
        public bool alive = true;
        public RuntimeMood mood = RuntimeMood.Calm;
        public Vector3 offset = new Vector3(1, 2, 3);
        public Color tint = Color.red;
        public RuntimeInventory inventory = new RuntimeInventory();
        public int[] numbers = { 10, 20, 30 };
        public RuntimeItem[] stock = { new RuntimeItem { name = "Arrow", count = 3 } };
        public RuntimeConfig config;
        public GameObject friend;
        public RuntimeProbe twin;
        public string empty;
        public readonly int constant = 7;

        // Not serialized: a game keeps its state like this.
        public Dictionary<string, int> slots = new Dictionary<string, int> { ["head"] = 1, ["hand"] = 2 };
        public List<int> hundred = new List<int>();
        public RuntimeItem[,] board = { { new RuntimeItem { name = "A", count = 1 }, new RuntimeItem { name = "B", count = 2 } },
            { new RuntimeItem { name = "C", count = 3 }, new RuntimeItem { name = "D", count = 4 } },
            { new RuntimeItem { name = "E", count = 5 }, new RuntimeItem { name = "F", count = 6 } } };

        public int[][] rows = { new[] { 1, 2 }, new[] { 3, 4, 5 } };
        public RuntimeTrap trap = new RuntimeTrap();
        public NativeArray<int> native;
        public int updates;
        public bool flash;

        private int _secret = 42;
        private string _title = "Level 1";
        private int _flashFrame;
        private bool _flashRequested;

        public int Doubled => score * 2;

        public string Describe()
        {
            return _title + _secret;
        }

        public int Exploding => throw new InvalidOperationException("boom");

        public string Greeting { get; private set; } = "hi";

        public int Open { get; set; } = 3;

        public static int Counter { get; set; }

        /// <summary>Raises the flag in the next frame, and lowers it in the one after: it is up for one frame.</summary>
        public void FlashNextFrame()
        {
            _flashRequested = true;
        }

        private void Awake()
        {
            for (var i = 0; i < 120; i++)
            {
                hundred.Add(i);
            }
        }

        private void Update()
        {
            updates++;
            if (_flashRequested)
            {
                _flashRequested = false;
                flash = true;
                _flashFrame = Time.frameCount;
            }
            else if (flash && Time.frameCount > _flashFrame)
            {
                flash = false;
            }
        }
    }
}
