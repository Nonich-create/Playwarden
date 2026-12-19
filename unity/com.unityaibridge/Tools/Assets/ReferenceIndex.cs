#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools
{
    /// <summary>What kind of place refers to an asset.</summary>
    internal static class ReferenceKinds
    {
        /// <summary>A saved asset: a scene, a prefab, a material and so on.</summary>
        public const string Asset = "asset";

        /// <summary>A file of ProjectSettings that is not part of the asset database.</summary>
        public const string ProjectSettings = "projectSettings";

        /// <summary>The list of scenes of the build.</summary>
        public const string BuildSettings = "buildSettings";

        /// <summary>An open scene with changes that are not saved: what it refers to now may differ from its file.</summary>
        public const string UnsavedScene = "unsavedScene";

        /// <summary>
        /// An asset that refers to it only in the memory of the editor: one with changes that are not saved, or a prefab that is open
        /// in Prefab Mode with such changes.
        /// </summary>
        public const string UnsavedAsset = "unsavedAsset";
    }

    internal readonly struct Referrer
    {
        public Referrer(string path, string kind)
        {
            Path = path;
            Kind = kind;
        }

        /// <summary>The asset path, the ProjectSettings file, or the name of an open scene that has no file yet.</summary>
        public string Path { get; }

        public string Kind { get; }
    }

    internal readonly struct IndexStats
    {
        public IndexStats(int assets, bool builtNow, long buildMs)
        {
            Assets = assets;
            BuiltNow = builtNow;
            BuildMs = buildMs;
        }

        /// <summary>How many assets were read.</summary>
        public int Assets { get; }

        /// <summary>False when the index of an earlier call was used.</summary>
        public bool BuiltNow { get; }

        /// <summary>How long the walk over the dependencies took; 0 when it was not made.</summary>
        public long BuildMs { get; }
    }

    /// <summary>
    /// Who refers to an asset. The walk over the dependencies of all assets is made once, in parts, and kept until the
    /// next import; what is not in the asset database (changes that are not saved, the build settings, the files of
    /// ProjectSettings) is looked at on each question. Main thread only.
    /// </summary>
    internal static class ReferenceIndex
    {
        public const int ChunkSize = 200;

        private const string BuildSettingsFile = "ProjectSettings/EditorBuildSettings.asset";
        private const string UntitledScene = "Untitled (unsaved scene)";

        private static readonly Regex GuidPattern = new Regex("guid:\\s*([0-9a-f]{32})", RegexOptions.CultureInvariant);
        private static readonly string[] ScriptExtensions = { ".cs", ".dll", ".asmdef", ".asmref", ".rsp" };
        private static readonly Dictionary<string, SettingsGuids> SettingsCache = new Dictionary<string, SettingsGuids>(StringComparer.Ordinal);

        // Every scene has one of each. The last two have no class of their own in C#.
        private static readonly string[] SceneSettings = { "RenderSettings", "LightmapSettings", "NavMeshSettings", "OcclusionCullingSettings" };

        // What each asset is referred by: asset path -> paths of the assets that have it among their dependencies.
        private static Dictionary<string, List<string>>? _reverse;
        private static int _assetCount;

        private sealed class SettingsGuids
        {
            public DateTime Stamp { get; set; }

            public long Length { get; set; }

            public HashSet<string> Guids { get; set; } = new HashSet<string>(StringComparer.Ordinal);
        }

        private sealed class OpenScene
        {
            public string Path { get; set; } = "";

            public string Label { get; set; } = "";

            public HashSet<string> Dependencies { get; set; } = new HashSet<string>(StringComparer.Ordinal);
        }

        public static bool IsBuilt => _reverse != null;

        /// <summary>The next question builds the index again. Called after each import.</summary>
        public static void Invalidate()
        {
            _reverse = null;
        }

        /// <summary>Scripts and the files that only configure compilation. They are not something to delete as unused.</summary>
        public static bool IsScriptLike(string path)
        {
            return ScriptExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        }

        public static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath)!;
        }

        /// <summary>Reads the dependencies of the assets of the project, in parts of <paramref name="chunkSize"/>, unless that is done.</summary>
        /// <param name="progress">Called before each part with the done share, from 0 to 1, and a message.</param>
        /// <exception cref="OperationCanceledException">
        /// The token was cancelled between two parts; what was read is thrown away and the next call starts again.
        /// </exception>
        public static IndexStats Ensure(Action<float, string?>? progress, CancellationToken token, int chunkSize = ChunkSize)
        {
            if (_reverse != null)
            {
                return new IndexStats(_assetCount, false, 0);
            }

            var watch = Stopwatch.StartNew();
            var folders = SearchedFolders();
            var sources = AssetDatabase.GetAllAssetPaths()
                .Where(p => IsIn(folders, p) && !IsScriptLike(p) && !AssetDatabase.IsValidFolder(p))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            var reverse = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var i = 0; i < sources.Count; i++)
            {
                if (i % Math.Max(1, chunkSize) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Invoke((float)i / sources.Count, $"Reading dependencies of assets: {i} of {sources.Count}.");
                }

                foreach (var dependency in AssetDatabase.GetDependencies(sources[i], false))
                {
                    if (dependency == sources[i])
                    {
                        continue;
                    }

                    if (!reverse.TryGetValue(dependency, out var list))
                    {
                        reverse[dependency] = list = new List<string>();
                    }

                    list.Add(sources[i]);
                }
            }

            token.ThrowIfCancellationRequested();
            progress?.Invoke(1f, $"Read dependencies of {sources.Count} assets.");
            _reverse = reverse;
            _assetCount = sources.Count;
            return new IndexStats(sources.Count, true, watch.ElapsedMilliseconds);
        }

        /// <summary>
        /// The places that refer to any of the assets, except the assets themselves; sorted by path. Needs <see cref="Ensure"/> first.
        /// </summary>
        /// <param name="targets">Asset paths; for a folder, the paths of everything in it, so that its inside does not count.</param>
        /// <param name="projectRoot">The folder that has ProjectSettings; the project itself when null.</param>
        public static List<Referrer> ReferencesTo(IReadOnlyCollection<string> targets, string? projectRoot = null)
        {
            if (_reverse == null)
            {
                throw new InvalidOperationException("The index is not built: call Ensure first.");
            }

            var set = new HashSet<string>(targets, StringComparer.Ordinal);
            var found = new Dictionary<string, Referrer>(StringComparer.Ordinal);
            var loaded = Resources.FindObjectsOfTypeAll<Object>();
            var open = OpenDirtyScenes(loaded);

            // The file of such a scene says what it referred to when it was saved; what the open scene refers to is below.
            var stale = new HashSet<string>(open.Where(s => s.Path.Length > 0).Select(s => s.Path), StringComparer.Ordinal);
            foreach (var target in set)
            {
                if (!_reverse.TryGetValue(target, out var sources))
                {
                    continue;
                }

                foreach (var source in sources.Where(s => !set.Contains(s) && !stale.Contains(s)))
                {
                    found[source] = new Referrer(source, ReferenceKinds.Asset);
                }
            }

            foreach (var scene in open.Where(s => !set.Contains(s.Path) && s.Dependencies.Any(set.Contains)))
            {
                found[scene.Label] = new Referrer(scene.Label, ReferenceKinds.UnsavedScene);
            }

            // Their files still count: whether a reference in a file is really given up is known only when the asset is saved.
            foreach (var (path, dependencies) in UnsavedAssets(loaded))
            {
                if (!set.Contains(path) && !found.ContainsKey(path) && dependencies.Any(set.Contains))
                {
                    var isSettings = path.StartsWith("ProjectSettings/", StringComparison.Ordinal);
                    found[path] = new Referrer(path, isSettings ? ReferenceKinds.ProjectSettings : ReferenceKinds.UnsavedAsset);
                }
            }

            // The build settings are in memory as well, and the file may be older than the list.
            if (EditorBuildSettings.scenes.Any(s => set.Contains(s.path)))
            {
                found[BuildSettingsFile] = new Referrer(BuildSettingsFile, ReferenceKinds.BuildSettings);
            }

            foreach (var file in SettingsFiles(projectRoot))
            {
                if (GuidsOf(file).Select(AssetDatabase.GUIDToAssetPath).Any(set.Contains))
                {
                    var name = "ProjectSettings/" + Path.GetFileName(file);
                    found[name] = new Referrer(name, ReferenceKinds.ProjectSettings);
                }
            }

            return found.Values.OrderBy(r => r.Path, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Everything that a player would get without code looking for it by name: the enabled scenes of the build with
        /// what they use, everything in Resources and StreamingAssets folders, what ProjectSettings refers to.
        /// </summary>
        public static HashSet<string> ReachableFromBuild(string? projectRoot = null)
        {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scene in EditorBuildSettings.scenes.Where(s => s.enabled && s.path.Length > 0))
            {
                roots.Add(scene.path);
            }

            var folders = SearchedFolders();
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if ((path.Contains("/Resources/") || path.StartsWith("Assets/StreamingAssets/", StringComparison.Ordinal))
                    && IsIn(folders, path)
                    && !AssetDatabase.IsValidFolder(path))
                {
                    roots.Add(path);
                }
            }

            foreach (var file in SettingsFiles(projectRoot))
            {
                foreach (var path in GuidsOf(file).Select(AssetDatabase.GUIDToAssetPath).Where(p => p.Length > 0))
                {
                    roots.Add(path);
                }
            }

            var reachable = new HashSet<string>(AssetDatabase.GetDependencies(roots.ToArray(), true), StringComparer.Ordinal);
            reachable.UnionWith(roots);
            return reachable;
        }

        /// <summary>The asset guids that a text asset of Unity names, such as a file of ProjectSettings.</summary>
        internal static IEnumerable<string> GuidsIn(string text)
        {
            return GuidPattern.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value).Distinct();
        }

        // Where assets may refer to assets of the project: Assets, the packages in the folder of the project, and those that are taken
        // from another folder of the disk. Nobody changes the ones from a registry, git or an archive.
        private static List<string> SearchedFolders()
        {
            return PackageInfo.GetAllRegisteredPackages()
                .Where(p => p.source == PackageSource.Embedded || p.source == PackageSource.Local)
                .Select(p => p.assetPath + "/")
                .Prepend("Assets/")
                .ToList();
        }

        private static bool IsIn(List<string> folders, string path)
        {
            return folders.Any(f => path.StartsWith(f, StringComparison.Ordinal));
        }

        private static IEnumerable<string> SettingsFiles(string? projectRoot)
        {
            var folder = Path.Combine(projectRoot ?? ProjectRoot(), "ProjectSettings");
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*.asset").Where(f => !string.Equals(Path.GetFileName(f), "EditorBuildSettings.asset", StringComparison.OrdinalIgnoreCase))
                : Enumerable.Empty<string>();
        }

        private static HashSet<string> GuidsOf(string file)
        {
            var info = new FileInfo(file);
            if (SettingsCache.TryGetValue(file, out var cached) && cached.Stamp == info.LastWriteTimeUtc && cached.Length == info.Length)
            {
                return cached.Guids;
            }

            var guids = new HashSet<string>(GuidsIn(File.ReadAllText(file)), StringComparer.Ordinal);
            SettingsCache[file] = new SettingsGuids { Stamp = info.LastWriteTimeUtc, Length = info.Length, Guids = guids };
            return guids;
        }

        // Also what they refer to through other assets.
        private static HashSet<string> DependenciesOf(IEnumerable<Object> objects)
        {
            return new HashSet<string>(
                EditorUtility.CollectDependencies(objects.ToArray()).Where(o => o != null && EditorUtility.IsPersistent(o)).Select(AssetDatabase.GetAssetPath),
                StringComparer.Ordinal);
        }

        // Assets that are changed only in memory, such as by the user in the Inspector, by path.
        private static IEnumerable<(string Path, HashSet<string> Dependencies)> UnsavedAssets(Object[] loaded)
        {
            var roots = new[] { "Assets/", "Packages/", "ProjectSettings/" };
            foreach (var asset in loaded.Where(o => EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o)).GroupBy(AssetDatabase.GetAssetPath))
            {
                if (roots.Any(r => asset.Key.StartsWith(r, StringComparison.Ordinal)))
                {
                    yield return (asset.Key, DependenciesOf(asset));
                }
            }

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty && stage.prefabContentsRoot != null)
            {
                yield return (stage.assetPath, DependenciesOf(new[] { stage.prefabContentsRoot }));
            }
        }

        private static List<OpenScene> OpenDirtyScenes(Object[] loaded)
        {
            // The sky, the light, the navigation and so on. Unity does not tell which scene such an object belongs to, so what any open
            // scene has counts for each that is not saved: rather one reference too many than one that is missed.
            HashSet<string>? settings = null;
            var scenes = new List<OpenScene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || !scene.isDirty)
                {
                    continue;
                }

                settings ??= DependenciesOfSettings(loaded.Where(o => !EditorUtility.IsPersistent(o) && IsSceneSettings(o)).ToList());
                var dependencies = DependenciesOf(scene.GetRootGameObjects());
                dependencies.UnionWith(settings);
                scenes.Add(new OpenScene
                {
                    Path = scene.path,
                    Label = scene.path.Length > 0 ? scene.path : UntitledScene,
                    Dependencies = dependencies
                });
            }

            return scenes;
        }

        private static HashSet<string> DependenciesOfSettings(List<Object> settings)
        {
            var found = DependenciesOf(settings);
            // Unity leaves the baked lighting data out.
            foreach (var target in settings)
            {
                using var serialized = new SerializedObject(target);
                var property = serialized.GetIterator();
                while (property.Next(true))
                {
                    if (property.propertyType == SerializedPropertyType.ObjectReference && EditorUtility.IsPersistent(property.objectReferenceValue))
                    {
                        found.Add(AssetDatabase.GetAssetPath(property.objectReferenceValue));
                    }
                }
            }

            return found;
        }

        private static bool IsSceneSettings(Object target)
        {
            return target is RenderSettings || target is LightmapSettings || (target.GetType() == typeof(Object) && SceneSettings.Contains(target.name));
        }
    }

    /// <summary>Throws the index away when assets are imported, moved or deleted.</summary>
    internal sealed class ReferenceIndexInvalidator : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(
            string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (importedAssets.Length + deletedAssets.Length + movedAssets.Length > 0)
            {
                ReferenceIndex.Invalidate();
            }
        }
    }
}
