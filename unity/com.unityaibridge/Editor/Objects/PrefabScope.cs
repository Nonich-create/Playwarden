#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>
    /// The prefab files that one command changes. Their contents are loaded apart from the open scenes and from Prefab Mode,
    /// so nothing that the user has open changes but the instances. The one who runs the command calls <see cref="Save"/> after
    /// a success and <see cref="Dispose"/> in any case. Main thread only.
    /// </summary>
    /// <remarks>
    /// Unloading removes from the Undo stack every step that has a change of the contents, so an undo does not meet objects
    /// that are gone. The files come back from their copies.
    /// </remarks>
    internal sealed class PrefabScope : IPrefabEditor, IDisposable
    {
        private const int MaxListed = 5;

        // Of all scopes: commands run one at a time, but the resolver and the property writer are shared.
        private static readonly List<Contents> Loaded = new List<Contents>();

        private readonly string _requestId;
        private readonly IFileJournal _files;
        private readonly Action<AccessLevel> _demand;
        private readonly bool _dryRun;
        private readonly List<Contents> _own = new List<Contents>();

        /// <param name="demand">Throws when the user does not allow the level.</param>
        /// <param name="dryRun">What the command does is reverted, so no prefab can be changed: it would have to be saved first.</param>
        public PrefabScope(string requestId, IFileJournal files, Action<AccessLevel> demand, bool dryRun = false)
        {
            _dryRun = dryRun;
            _requestId = requestId;
            _files = files;
            _demand = demand;
        }

        /// <summary>The prefab file whose loaded contents are in the scene, or null.</summary>
        public static string? FileOf(Scene scene)
        {
            return Find(scene)?.Path;
        }

        /// <summary>
        /// References lead to the objects of the file. For an owner in the loaded contents of the same file its own objects are
        /// meant: otherwise the prefab would refer to what it was before the change.
        /// </summary>
        public static Object Localize(Object owner, Object value)
        {
            return GameObjectOf(owner) is { } go && Find(go.scene) is { } contents && contents.TryGet(value, out var own) ? own : value;
        }

        /// <summary>The user has the prefab open in Prefab Mode and has not saved it. A change of the file makes Unity ask in a modal window.</summary>
        public static bool HasUnsavedStage(string path)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return stage != null && string.Equals(stage.assetPath, path, StringComparison.OrdinalIgnoreCase) && stage.scene.isDirty;
        }

        public T Edit<T>(T target)
            where T : Object
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            var go = GameObjectOf(target);
            if (go == null || !EditorUtility.IsPersistent(go))
            {
                return target;
            }

            var path = AssetDatabase.GetAssetPath(go);
            var contents = _own.FirstOrDefault(c => c.Path == path) ?? Load(path);
            return contents.TryGet(target, out var own)
                ? (T)own
                : throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"'{target.name}' is not found in the contents of '{path}'.", "Unity may have made it itself. Change another object.");
        }

        public void Prepare(string path)
        {
            Check(path);
            // What the user has changed in the Inspector of the asset is not in the file yet, and the copy would not have it.
            AssetDatabase.SaveAssetIfDirty(AssetDatabase.LoadMainAssetAtPath(path));
            AssetDatabase.WriteImportSettingsIfDirty(path);
            _files.Backup(path);
        }

        public void Check(string path)
        {
            if (_dryRun)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"A dry run works only with objects of open scenes, and this one would change the prefab '{path}'. Nothing was changed.",
                    "Make the change without dryRun: undo_operation brings the file back.");
            }

            RequireEditable(path, AssetDatabase.LoadMainAssetAtPath(path));
            if (EditorApplication.isPlaying)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, $"The prefab '{path}' cannot be changed in Play Mode.", "Call exit_play_mode first, or change its instance in the scene.");
            }

            if (HasUnsavedStage(path))
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"'{path}' is open in Prefab Mode with unsaved changes. Nothing was changed.",
                    "Ask the user to save or to discard them.");
            }

            var full = Path.GetFullPath(path);
            var locked = new[] { full, full + ".meta" }.Where(f => File.Exists(f) && (File.GetAttributes(f) & FileAttributes.ReadOnly) != 0).ToList();
            if (locked.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The file of '{path}' is read-only on the disk. Nothing was changed.",
                    "A version control system may lock it until it is checked out. Ask the user.");
            }

            _demand(AccessLevel.AssetWrite);
        }

        /// <summary>Writes the loaded contents into their files.</summary>
        /// <exception cref="ToolException">A file is not saved.</exception>
        public void Save()
        {
            if (_own.Count == 0)
            {
                return;
            }

            // Changes of a nested instance that are only announced would not become its overrides.
            Undo.FlushUndoRecordObjects();
            foreach (var contents in _own)
            {
                if (contents.Root == null || contents.Scene.rootCount != 1)
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        contents.Root == null
                            ? $"The root of '{contents.Path}' was deleted, and a prefab cannot be without one."
                            : $"An object was left outside of the root of '{contents.Path}', and a prefab has only one root.");
                }

                Save(contents);
                BridgeLog.Trace($"Request {_requestId}: the prefab {contents.Path} is changed and saved.");
            }
        }

        /// <summary>Unloads the contents. What is not saved is lost. Never throws.</summary>
        public void Dispose()
        {
            foreach (var contents in _own)
            {
                Loaded.Remove(contents);
                try
                {
                    if (contents.Scene.IsValid())
                    {
                        EditorSceneManager.ClosePreviewScene(contents.Scene);
                    }
                }
                catch (Exception e)
                {
                    BridgeLog.Error($"The contents of {contents.Path} were not unloaded, request {_requestId}.", e);
                }
            }

            _own.Clear();
        }

        private static GameObject? GameObjectOf(Object target)
        {
            return target is Component component ? component.gameObject : target as GameObject;
        }

        private static Contents? Find(Scene scene)
        {
            return scene.IsValid() ? Loaded.FirstOrDefault(c => c.Scene == scene) : null;
        }

        private static void RequireEditable(string path, Object? asset)
        {
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    ToolErrorCodes.PrefabImmutable,
                    $"'{path}' is not a prefab file: Unity makes its objects from the file at every import. Nothing was changed.",
                    "Make a variant with create_prefab_variant and change that, or change the import settings with set_import_settings.");
            }

            if (!(asset is GameObject))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"'{path}' cannot be loaded as a prefab.", "The file may be damaged, or the base of the variant deleted. The reason is in the Unity console.");
            }

            if ((path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) && PackageInfo.FindForAssetPath(path)?.source != PackageSource.Embedded)
                || PrefabUtility.IsPartOfImmutablePrefab(asset))
            {
                throw new ToolException(
                    ToolErrorCodes.PrefabImmutable,
                    $"'{path}' cannot be changed: it is in a package that is installed from another place, or in a read-only folder. Nothing was changed.",
                    "Make a variant in Assets with create_prefab_variant, or a copy with copy_asset, and change that.");
            }
        }

        private Contents Load(string path)
        {
            Prepare(path);
            GameObject root;
            try
            {
                root = PrefabUtility.LoadPrefabContents(path);
            }
            catch (ArgumentException e)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not load the contents of '{path}': {e.Message}");
            }

            var contents = new Contents(path, root);
            // First, so that it is unloaded whatever happens next.
            _own.Add(contents);
            Loaded.Add(contents);
            contents.Match(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform, root.transform);
            return contents;
        }

        private static void Save(Contents contents)
        {
            string? reason = null;
            void Listen(string message, string stackTrace, LogType type)
            {
                reason ??= type == LogType.Log || type == LogType.Warning ? null : message.Trim();
            }

            var saved = false;
            Application.logMessageReceived += Listen;
            try
            {
                PrefabUtility.SaveAsPrefabAsset(contents.Root, contents.Path, out saved);
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
            {
                reason = e.Message;
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }

            if (saved)
            {
                return;
            }

            var broken = contents.Root.GetComponentsInChildren<Transform>(true)
                .Where(t => GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(t.gameObject) > 0).Select(t => PrefabPaths.Of(t.gameObject)).ToList();
            throw new ToolException(
                ToolErrorCodes.ToolFailed,
                $"Unity did not save '{contents.Path}'{(reason != null ? ": " + reason : ".")}"
                + (broken.Count > 0
                    ? $" Objects with a component whose script is missing: {string.Join(", ", broken.Take(MaxListed))}{(broken.Count > MaxListed ? ", ..." : "")}."
                    : ""),
                broken.Count > 0
                    ? "Unity saves no prefab with a missing script. Bring the script back with its .meta file, or ask the user to remove these components."
                    : "More may be in the Unity console.");
        }

        private sealed class Contents
        {
            private readonly Dictionary<Object, Object> _byAsset = new Dictionary<Object, Object>();

            public Contents(string path, GameObject root)
            {
                Path = path;
                Root = root;
                Scene = root.scene;
            }

            public string Path { get; }

            public GameObject Root { get; }

            public Scene Scene { get; }

            public bool TryGet(Object asset, out Object own)
            {
                return _byAsset.TryGetValue(asset, out own) && own != null;
            }

            /// <summary>Both are made from the same file, so they have the same objects in the same order.</summary>
            public void Match(Transform asset, Transform own)
            {
                _byAsset[asset.gameObject] = own.gameObject;
                var components = asset.GetComponents<Component>();
                var counterparts = own.GetComponents<Component>();
                for (var i = 0; i < Math.Min(components.Length, counterparts.Length); i++)
                {
                    // Null is a component whose script is missing.
                    if (components[i] != null && counterparts[i] != null && components[i].GetType() == counterparts[i].GetType())
                    {
                        _byAsset[components[i]] = counterparts[i];
                    }
                }

                for (var i = 0; i < Math.Min(asset.childCount, own.childCount); i++)
                {
                    Match(asset.GetChild(i), own.GetChild(i));
                }
            }
        }
    }
}
