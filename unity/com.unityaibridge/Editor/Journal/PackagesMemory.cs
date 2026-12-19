#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.PackageManager;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// The Package Manager of Unity reads Packages/manifest.json when it starts, and when it is asked to: a file that is put back
    /// does not change the installed packages by itself. Main thread only.
    /// </summary>
    internal static class PackagesMemory
    {
        private static readonly string[] Files = { "Packages/manifest.json", "Packages/packages-lock.json" };

        /// <param name="restored">Paths relative to the project.</param>
        /// <returns>One of the files of the packages is among them.</returns>
        public static bool Concerns(IEnumerable<string> restored)
        {
            return restored.Any(f => Files.Contains(f, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Makes Unity read the packages again, when a file of them was restored in the open project.</summary>
        /// <param name="projectRoot">Only the open project has a Package Manager to ask.</param>
        public static void Resolve(string projectRoot, IEnumerable<string> restored)
        {
            if (!Concerns(restored) || !SettingsMemory.IsOpenProject(projectRoot))
            {
                return;
            }

            try
            {
                Client.Resolve();
                BridgeLog.Trace("The Package Manager is asked to read the restored files of the packages.");
            }
            catch (Exception e)
            {
                // The files are back: Unity reads them when the editor is started again, or on the next change of packages.
                BridgeLog.Error("The Package Manager could not be asked to read the restored files of the packages.", e);
            }
        }
    }
}
