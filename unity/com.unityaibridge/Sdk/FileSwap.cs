#nullable enable

using System;
using System.IO;
using System.Threading;

namespace UnityAiBridge.Sdk
{
    /// <summary>Puts a finished file in the place of another one in one step. Any thread.</summary>
    internal static class FileSwap
    {
        private const int Attempts = 8;
        private const int Pause = 25;

        /// <summary>
        /// The target is whole at every moment: the old file or the new one. Windows refuses for a moment while another program, such as an
        /// antivirus or a search index, has one of the files open, so the step is tried again for less than a second.
        /// </summary>
        /// <param name="staged">The finished file, on the same disk. It is gone afterwards.</param>
        /// <exception cref="IOException">The file stays locked. The old file is still there.</exception>
        public static void Put(string staged, string target)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(target))
                    {
                        File.Replace(staged, target, null);
                    }
                    else
                    {
                        File.Move(staged, target);
                    }

                    return;
                }
                catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < Attempts && File.Exists(staged))
                {
                    Thread.Sleep(Pause * attempt);
                }
            }
        }

        /// <summary>Writes the bytes next to the target and puts them in its place.</summary>
        /// <exception cref="IOException">The file cannot be written. The old file is still there.</exception>
        public static void Write(string target, byte[] bytes)
        {
            var staged = target + ".uab-tmp";
            try
            {
                File.WriteAllBytes(staged, bytes);
                Put(staged, target);
            }
            catch
            {
                try
                {
                    File.Delete(staged);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // The error that counts is the first one.
                }

                throw;
            }
        }
    }
}
