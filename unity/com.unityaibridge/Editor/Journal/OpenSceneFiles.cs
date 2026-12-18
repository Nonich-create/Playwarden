#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// The files that Unity itself watches. When the file of an open scene changes, Unity asks the user in a modal window
    /// whether to load it, and until the answer the editor does nothing for the agent. A file that is gone and comes back
    /// does not cause the question: the open scene stays as it is and counts as not saved.
    /// </summary>
    internal interface IOpenFiles
    {
        /// <summary>Paths relative to the project.</summary>
        ISet<string> GetPaths();

        /// <summary>Makes Unity look at the disk, so that it learns that files are gone.</summary>
        void Refresh();
    }

    /// <summary>The files of the scenes that are open in the editor. Main thread only.</summary>
    internal sealed class OpenSceneFiles : IOpenFiles
    {
        public ISet<string> GetPaths()
        {
            var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                open.Add(SceneManager.GetSceneAt(i).path);
            }

            return open;
        }

        public void Refresh()
        {
            AssetDatabase.Refresh();
        }
    }
}
