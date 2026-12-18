using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    [RequireComponent(typeof(Rigidbody))]
    public class NeedsBody : MonoBehaviour
    {
    }

    [DisallowMultipleComponent]
    public class OnlyOne : MonoBehaviour
    {
    }

    public class OnlyOneChild : OnlyOne
    {
    }

    public abstract class AbstractProbe : MonoBehaviour
    {
    }

    public class ConcreteProbe : AbstractProbe
    {
    }
}

namespace UnityAiBridge.Tests.Components.First
{
    public class Twin : MonoBehaviour
    {
    }
}

namespace UnityAiBridge.Tests.Components.Second
{
    public class Twin : MonoBehaviour
    {
        public class Nested : MonoBehaviour
        {
        }
    }
}
