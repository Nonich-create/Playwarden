using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>No member has the number 0, which an asset that was never set has.</summary>
    public enum LinkRank
    {
        Low = 1,
        High = 2
    }

    /// <summary>No member has the number 0 or -1, which the writer takes all the same.</summary>
    [Flags]
    public enum LinkMarks
    {
        Red = 1,
        Blue = 2
    }

    [Serializable]
    public class LinkHolder
    {
        public Object icon;
        public int count;
    }

    [Serializable]
    public class LinkBox
    {
        public Object thing;
    }

    /// <summary>Game data with references at every depth, and with a field that is called as the key column of data tables.</summary>
    public class LinkProbe : ScriptableObject
    {
        public new string name;
        public Sprite sprite;
        public List<Object> links;
        public LinkHolder holder;
        public LinkRank rank;
        public LinkRank[] ranks;
        public LinkMarks[] marks;

        [SerializeReference]
        public LinkBox box;
    }
}
