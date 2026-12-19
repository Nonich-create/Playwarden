using UnityEngine.UI;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A picture that a game has made its own class for.</summary>
    public class UiImageProbe : Image
    {
        public int extra = 3;

        public static int Calls { get; set; }

        protected override void OnEnable()
        {
            Calls++;
            base.OnEnable();
        }

        protected override void OnPopulateMesh(VertexHelper toFill)
        {
            Calls++;
            base.OnPopulateMesh(toFill);
        }
    }
}
