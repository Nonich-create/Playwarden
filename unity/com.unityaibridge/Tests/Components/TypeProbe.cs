using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A component with fields that Unity serializes and fields that it does not; for the tools that describe classes.</summary>
    public class TypeProbe : MonoBehaviour, IDisposable
    {
        public const int Max = 3;
        public static int Count;

        public int speed = 1;
        public List<string> names = new List<string>();
        public readonly int fixedValue = 5;
        public Dictionary<string, int> map = new Dictionary<string, int>();
        public event Action Died;

        [SerializeField] private string label = "x";
        [NonSerialized] public int skipped;
        [HideInInspector] public float hid;
        [SerializeReference] private object reference;
        private int hiddenState;

        public int Health { get; set; }

        public static void ResetCount()
        {
            Count = 0;
        }

        public void Heal(int amount)
        {
            Health += amount;
            hiddenState = label.Length;
            reference = null;
            Died?.Invoke();
        }

        public void Dispose()
        {
        }
    }

    public class TypeProbeChild : TypeProbe
    {
        public Vector3 offset;
    }
}
