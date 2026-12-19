#nullable enable

using System.Threading;

namespace UnityAiBridge.Editor
{
    /// <summary>
    /// A counter that grows whenever something that the window of the bridge shows has changed: a command, a client, a switch,
    /// the log. The window compares it with the number it has drawn, so a window that nothing happens to costs a comparison.
    /// Any thread.
    /// </summary>
    internal static class BridgeActivity
    {
        private static int _version;

        public static int Version => Volatile.Read(ref _version);

        public static void Touch()
        {
            Interlocked.Increment(ref _version);
        }
    }
}
