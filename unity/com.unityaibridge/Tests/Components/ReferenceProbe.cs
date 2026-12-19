using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>An asset that points to another object, to make chains and cycles of references.</summary>
    public class ReferenceProbe : ScriptableObject
    {
        public Object target;
    }
}
