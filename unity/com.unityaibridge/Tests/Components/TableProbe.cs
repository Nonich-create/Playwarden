using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tests.Components
{
    public enum TableKind
    {
        Melee,
        Ranged
    }

    [Serializable]
    public class TableStats
    {
        public int health;
        public float weight;
    }

    /// <summary>An asset of game data, for the tests of data tables.</summary>
    public class TableProbe : ScriptableObject
    {
        public int damage;
        public float speed;
        public string title;
        public bool rare;
        public TableKind kind;
        public int[] levels;
        public List<string> tags;
        public Object icon;
        public TableStats stats;
    }
}
