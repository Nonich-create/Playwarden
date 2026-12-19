using System.Diagnostics;
using Unity.Profiling;
using UnityEngine;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A game object that is slow on purpose, for the tests of the Profiler tools.</summary>
    public class SlowProbe : MonoBehaviour
    {
        public const string MarkerName = "UabSlowWork";

        private static readonly ProfilerMarker Marker = new ProfilerMarker(MarkerName);

        public double milliseconds = 3;

        private void Update()
        {
            Burn(Marker, milliseconds);
        }

        public static void Burn(ProfilerMarker marker, double milliseconds)
        {
            using (marker.Auto())
            {
                var garbage = new byte[4096];
                garbage[0] = 1;
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed.TotalMilliseconds < milliseconds)
                {
                }
            }
        }
    }
}
