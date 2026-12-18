#nullable enable

using System;
using System.IO;
using System.Text;
using System.Threading;
using UnityAiBridge.Protocol;

namespace UnityAiBridge.Editor.Connection
{
    /// <summary>The file by which servers find this editor.</summary>
    internal sealed class InstanceFile
    {
        private const int Attempts = 50;
        private const int PauseMs = 20;

        private readonly string _path;

        public InstanceFile(string directory, string instanceId)
        {
            _path = Path.Combine(directory, instanceId + ".json");
        }

        /// <summary>Readers see either the old text or the new one, never a part of it.</summary>
        /// <exception cref="IOException">The file cannot be written.</exception>
        public void Write(InstanceInfo info)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, info.ToJson(), new UTF8Encoding(false));
            Retry(() =>
            {
                if (File.Exists(_path))
                {
                    File.Replace(temporary, _path, null);
                }
                else
                {
                    File.Move(temporary, _path);
                }
            });
        }

        /// <exception cref="IOException">The file cannot be deleted.</exception>
        public void Delete()
        {
            Retry(() =>
            {
                // File.Delete fails when even the folder is missing.
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            });
        }

        // On Windows the file cannot be replaced in the instant when a server reads it.
        private static void Retry(Action action)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception e) when (attempt < Attempts && (e is IOException || e is UnauthorizedAccessException))
                {
                    Thread.Sleep(PauseMs);
                }
            }
        }
    }
}
