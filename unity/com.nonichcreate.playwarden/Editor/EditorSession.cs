#nullable enable

using System;
using UnityEditor;

namespace Playwarden.Editor
{
    /// <summary>Tells apart the starts of the editor.</summary>
    internal static class EditorSession
    {
        private const string Key = "Playwarden.editorSessionId";

        private static string? _id;

        /// <summary>
        /// Survives domain reloads and changes when the editor is started again.
        /// The first read must be on the main thread.
        /// </summary>
        public static string Id => _id ??= Load();

        private static string Load()
        {
            var id = SessionState.GetString(Key, "");
            if (id.Length == 0)
            {
                id = Guid.NewGuid().ToString("N");
                SessionState.SetString(Key, id);
            }

            return id;
        }
    }
}
