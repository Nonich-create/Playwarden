using UnityEngine;

namespace Playwarden.Tests.Components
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

namespace Playwarden.Tests.Components.First
{
    public class Twin : MonoBehaviour
    {
    }
}

namespace Playwarden.Tests.Components.Second
{
    public class Twin : MonoBehaviour
    {
        public class Nested : MonoBehaviour
        {
        }
    }
}
