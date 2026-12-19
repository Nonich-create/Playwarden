using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>The target of the listeners that add_ui_listener adds: every method keeps what it was called with.</summary>
    public class UiListenerProbe : MonoBehaviour
    {
        public int Clicks;
        public float LastValue;
        public string LastText;
        public int LastCount;
        public bool LastFlag;
        public GameObject LastObject;
        public string LastOverload;

        public string Caption { get; set; }

        public void Click()
        {
            Clicks++;
        }

        public void SetValue(float value)
        {
            LastValue = value;
        }

        public void Say(string text)
        {
            LastText = text;
        }

        public void SetCount(int count)
        {
            LastCount = count;
        }

        public void SetFlag(bool flag)
        {
            LastFlag = flag;
        }

        public void Show(GameObject target)
        {
            LastObject = target;
        }

        public void Overload(int value)
        {
            LastOverload = "int " + value;
        }

        public void Overload(float value)
        {
            LastOverload = "float " + value;
        }

        public void Refresh()
        {
            LastOverload = "nothing";
        }

        public void Refresh(float value)
        {
            LastOverload = "float " + value;
        }

        public void Pick(GameObject target)
        {
            LastOverload = "object";
        }

        public void Pick(Transform target)
        {
            LastOverload = "transform";
        }

        public int Returns()
        {
            return 1;
        }

        public void TwoValues(int first, int second)
        {
            LastCount = first + second;
        }

        public static void Static()
        {
        }
    }
}
