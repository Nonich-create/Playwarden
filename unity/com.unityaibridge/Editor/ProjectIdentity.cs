#nullable enable

using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace UnityAiBridge.Editor
{
    /// <summary>Tells apart the Unity projects on this machine.</summary>
    internal static class ProjectIdentity
    {
        private static string? _instanceId;

        /// <summary>Main thread only.</summary>
        public static string ProjectPath => Path.GetDirectoryName(Application.dataPath)!;

        /// <summary>The same for every start of the same project. The first read must be on the main thread.</summary>
        public static string InstanceId => _instanceId ??= ComputeId(
            ProjectPath,
            Application.platform == RuntimePlatform.WindowsEditor);

        internal static string ComputeId(string projectPath, bool ignoreCase)
        {
            var path = Path.GetFullPath(projectPath).Replace('\\', '/').TrimEnd('/');
            if (ignoreCase)
            {
                path = path.ToLowerInvariant();
            }

            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path));
                var id = new StringBuilder(12);
                for (var i = 0; i < 6; i++)
                {
                    id.Append(hash[i].ToString("x2"));
                }

                return id.ToString();
            }
        }
    }
}
