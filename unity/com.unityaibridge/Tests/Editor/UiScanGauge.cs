using System.Collections.Generic;
using UnityEngine.UIElements;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>An element whose name in UXML is not the name of its class, with a list of objects in an element of its own.</summary>
    [UxmlElement("bridge-gauge")]
    public partial class UiScanGauge : VisualElement
    {
        [UxmlObjectReference("ranges")]
        public List<UiScanRange> Ranges { get; set; } = new List<UiScanRange>();
    }

    [UxmlObject]
    public partial class UiScanRange
    {
        [UxmlAttribute("from")]
        public int From { get; set; }
    }
}
