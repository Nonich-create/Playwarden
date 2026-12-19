using System;
using UnityEngine;
using UnityEngine.Events;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>Events that Unity saves under another name than the one in code, and one that it does not save at all.</summary>
    public class UiEventProbe : MonoBehaviour
    {
        [SerializeField]
        private UnityEvent _whenHit = new UnityEvent();

        [SerializeField]
        private Group _group = new Group();

        public UnityEvent Hit => _whenHit;

        public UnityEvent Healed => _group.First;

        public UnityEvent Lost { get; } = new UnityEvent();

        [Serializable]
        public class Group
        {
            public UnityEvent First = new UnityEvent();
        }
    }
}
