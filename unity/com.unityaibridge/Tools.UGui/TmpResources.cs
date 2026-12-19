#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools.UGui
{
    public sealed class TmpResourcesResult
    {
        /// <summary>True: the resources were there already, and nothing was changed.</summary>
        public bool AlreadyPresent { get; set; }

        /// <summary>The asset with the settings and the default font of TextMesh Pro.</summary>
        public string Settings { get; set; } = "";

        /// <summary>How many files and folders are new.</summary>
        public int CreatedCount { get; set; }

        /// <summary>Files that were there and have the content of the package now; undo_operation brings the old ones back.</summary>
        public List<string>? Replaced { get; set; }
    }

    /// <summary>
    /// The resources that TextMesh Pro needs in the project: its settings, the default font and the shaders. Never ask TMP_Settings.instance
    /// whether they are there: without them it opens the importer window.
    /// </summary>
    internal static class TmpResources
    {
        internal const string PackageName = "TMP Essential Resources";

        private const string FailureKey = "UnityAiBridge.tmpImportFailure";

        public static TMP_Settings? Settings()
        {
            var settings = Resources.Load<TMP_Settings>("TMP Settings");
            return settings != null ? settings : null;
        }

        /// <exception cref="ToolException">The project does not have the resources.</exception>
        public static void Require()
        {
            if (Settings() == null)
            {
                throw new ToolException(
                    ToolErrorCodes.TmpResourcesMissing,
                    "The project does not have the resources of TextMesh Pro (TMP Essential Resources), without which no text is visible. Nothing was changed.",
                    "Call import_tmp_resources, which adds them to Assets/TextMesh Pro, then call again.");
            }
        }

        /// <exception cref="ToolException">The installed package has no such file.</exception>
        public static string PackageFile()
        {
            var package = PackageInfo.FindForAssembly(typeof(TMP_Settings).Assembly);
            var file = package != null ? Path.Combine(package.resolvedPath, "Package Resources", PackageName + ".unitypackage") : null;
            return file != null && File.Exists(file)
                ? file
                : throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The installed package of TextMesh Pro has no '{PackageName}.unitypackage'.",
                    "Ask the user to import it: Window > TextMeshPro > Import TMP Essential Resources.");
        }

        /// <summary>Starts the import, which goes on after the call.</summary>
        public static void StartImport(string file)
        {
            SessionState.EraseString(FailureKey);
            AssetDatabase.importPackageFailed -= OnFailed;
            AssetDatabase.importPackageFailed += OnFailed;
            AssetDatabase.ImportPackage(file, false);
        }

        /// <summary>The reason why the import has failed; null when it has not.</summary>
        public static string? Failure()
        {
            var text = SessionState.GetString(FailureKey, "");
            return text.Length > 0 ? text : null;
        }

        private static void OnFailed(string package, string error)
        {
            if (package == PackageName)
            {
                SessionState.SetString(FailureKey, string.IsNullOrEmpty(error) ? "no reason given" : error);
            }
        }
    }

    /// <summary>The list of contents of a .unitypackage: an archive with a folder for every asset, which is named by the guid of the asset.</summary>
    internal static class UnityPackageFile
    {
        private const int Block = 512;

        /// <returns>The guids with the paths that the assets have when they are new.</returns>
        /// <exception cref="InvalidDataException">The file is damaged.</exception>
        public static Dictionary<string, string> ReadPaths(string file)
        {
            var paths = new Dictionary<string, string>();
            using var stream = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            var header = new byte[Block];
            while (Fill(stream, header) && header[0] != 0)
            {
                var name = Text(header, 0, 100);
                var size = Convert.ToInt64(Text(header, 124, 12).Trim() is { Length: > 0 } octal ? octal : "0", 8);
                var content = new byte[(size + Block - 1) / Block * Block];
                if (!Fill(stream, content))
                {
                    throw new InvalidDataException($"'{file}' ends in the middle of '{name}'.");
                }

                // A '0' is a file. Others are folders and extended headers.
                var parts = name.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
                if ((header[156] == '0' || header[156] == 0) && parts.Length == 2 && parts[1] == "pathname")
                {
                    paths[parts[0]] = Encoding.UTF8.GetString(content, 0, (int)size).Split('\n')[0].Trim();
                }
            }

            return paths;
        }

        private static string Text(byte[] header, int start, int length)
        {
            var end = Array.IndexOf(header, (byte)0, start, length);
            return Encoding.ASCII.GetString(header, start, (end < 0 ? start + length : end) - start);
        }

        private static bool Fill(Stream stream, byte[] buffer)
        {
            for (var done = 0; done < buffer.Length;)
            {
                var read = stream.Read(buffer, done, buffer.Length - done);
                if (read == 0)
                {
                    return false;
                }

                done += read;
            }

            return true;
        }
    }

    /// <summary>Waits until the settings of TextMesh Pro can be loaded.</summary>
    internal sealed class ImportTmpResourcesCompletion : IResumableCompletion
    {
        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            if (TmpResources.Failure() is { } failure)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity could not import the resources of TextMesh Pro: {failure}",
                    "Some files may have been imported already: undo_operation removes them.");
            }

            if (EditorApplication.isUpdating || EditorApplication.isCompiling || !(TmpResources.Settings() is { } settings))
            {
                return false;
            }

            var replaced = state["replaced"]!.ToObject<List<string>>()!;
            result = ToolResult.Ok(new TmpResourcesResult
            {
                Settings = AssetDatabase.GetAssetPath(settings),
                CreatedCount = (int)state["created"]!,
                Replaced = replaced.Count > 0 ? replaced : null
            });
            return true;
        }

        public void Cancel(JObject state)
        {
            // Unity cannot stop an import. It goes on, and nobody waits for it.
        }
    }
}
