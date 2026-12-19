using UnityEngine.UI;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A graphic that only the code of a game can draw.</summary>
    public class UiShapeProbe : MaskableGraphic
    {
        public static int Calls { get; set; }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            Calls++;
            base.OnPopulateMesh(vh);
        }
    }
}
