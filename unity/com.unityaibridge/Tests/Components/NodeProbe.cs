using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tests.Components
{
    [Serializable]
    public class ProbeNode
    {
        public Object thing;

        [SerializeReference]
        public ProbeNode next;
    }

    /// <summary>Game data with objects that may refer to each other, a list of classes, and numbers at the limits.</summary>
    public class NodeProbe : ScriptableObject
    {
        [SerializeReference]
        public ProbeNode first;

        public List<LinkHolder> holders;
        public int[] heights;
        public double ratio;
        public long big;
        public float limit;
    }
}
