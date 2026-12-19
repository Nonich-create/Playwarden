using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A script of a game on an element of the UI. It also runs in the editor, and tells when it does.</summary>
    [ExecuteAlways]
    public class UiScriptProbe : MonoBehaviour
    {
        public GameObject target;

        public UiScriptProbe()
        {
            Calls++;
        }

        public static int Calls { get; set; }

        public void Click()
        {
            Calls++;
        }

        private void Awake()
        {
            Calls++;
        }

        private void OnEnable()
        {
            Calls++;
        }

        private void OnDisable()
        {
            Calls++;
        }

        private void OnDestroy()
        {
            Calls++;
        }

        private void OnValidate()
        {
            Calls++;
        }
    }
}
