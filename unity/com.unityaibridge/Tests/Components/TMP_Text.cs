using UnityEngine;
using UnityEngine.UI;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>
    /// Stands in for TMPro.TMP_Text, which the bridge does not reference: the inspector finds the text of TextMesh Pro by the name of the class
    /// and the property. The name must stay as it is in TextMesh Pro.
    /// </summary>
    [RequireComponent(typeof(CanvasRenderer))]
    public abstract class TMP_Text : MaskableGraphic
    {
        [SerializeField]
        private string _text = "";

        public virtual string text
        {
            get => _text;
            set => _text = value;
        }
    }
}
