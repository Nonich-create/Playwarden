#nullable enable

using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Unity.AI.Navigation;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.Navigation
{
    public enum NavMeshCollect
    {
        All,
        Volume,
        Children
    }

    public sealed class NavMeshBakeResult
    {
        /// <summary>The object with the NavMeshSurface.</summary>
        public ObjectRef Surface { get; set; } = new ObjectRef();

        public bool CreatedSurface { get; set; }

        public string AgentType { get; set; } = "";

        /// <summary>all, volume, children or markedWithModifier.</summary>
        public string Collect { get; set; } = "";

        /// <summary>The asset with the baked data.</summary>
        public string Data { get; set; } = "";

        public bool CreatedData { get; set; }

        /// <summary>Triangles of the NavMesh of this surface; 0 when nothing in it can be walked on.</summary>
        public int Triangles { get; set; }

        /// <summary>Area that can be walked on, in square units.</summary>
        public float Area { get; set; }

        public float Seconds { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Baking with the NavMeshSurface of the package com.unity.ai.navigation; this assembly exists only where it is installed.</summary>
    public static class NavMeshBakeTools
    {
        private const string Category = "Navigation";

        // The data that each surface has put into use, as far as this assembly has seen it.
        private static readonly Dictionary<NavMeshSurface, NavMeshData?> InUse = new Dictionary<NavMeshSurface, NavMeshData?>();

        [BridgeTool(
            "bake_navmesh",
            "Bakes the NavMesh of a NavMeshSurface and keeps the data as an asset in the folder of the scene (Assets/Scenes/Level/ for Level.unity); "
            + "a later bake writes into the same asset. Without 'surface' the surface of the open scenes is used, or one is made. "
            + "The scene must have been saved once. Save it with save_scene afterwards, so that it refers to the data. Then check places with find_nav_path.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit)]
        public static NavMeshBakeResult BakeNavMesh(
            ToolContext context,
            [ToolParam("Id or path of the object with the NavMeshSurface; one is added to it when it has none. Default: the only surface, of the agent type if that is given.")] string? surface = null,
            [ToolParam("Name of the agent type, such as Humanoid. Default: as the surface has it.")] string? agentType = null,
            [ToolParam("Which objects count: all (of the scene), volume (inside the box of the surface), children (of its object). Default: as the surface has it.")] NavMeshCollect? collect = null)
        {
            var type = agentType != null ? NavAgentTypes.Find(agentType) : (int?)null;
            var component = Find(context, surface, type, out var go);
            var scene = go != null ? go.scene : SceneManager.GetActiveScene();
            if (scene.path.Length == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The scene has never been saved, so there is no folder for the NavMesh data.",
                    "Save it with save_scene, then repeat the call.");
            }

            AssetPaths.RequireInProject(scene.path, scene.path);
            context.Demand(AccessLevel.SceneWrite);

            var folder = scene.path.Substring(0, scene.path.Length - ".unity".Length);
            var previous = component != null ? component.navMeshData : null;
            var path = previous != null ? AssetDatabase.GetAssetPath(previous) : "";
            var reuse = previous != null && CanWriteInto(component!, previous, path, scene);
            if (reuse)
            {
                AssetPaths.RequireWritable(path);
                context.Files.Backup(path);
            }

            var createdSurface = component == null;
            if (go == null)
            {
                go = new GameObject("NavMesh Surface");
                Undo.RegisterCreatedObjectUndo(go, "Create NavMesh Surface");
            }

            if (component == null)
            {
                component = Undo.AddComponent<NavMeshSurface>(go);
                if (component == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not add a NavMeshSurface to '{go.name}'.", "See get_console_logs.");
                }
            }

            Undo.RecordObject(component, "Bake NavMesh");
            component.agentTypeID = type ?? component.agentTypeID;
            if (collect != null)
            {
                component.collectObjects = collect == NavMeshCollect.All ? CollectObjects.All
                    : collect == NavMeshCollect.Volume ? CollectObjects.Volume : CollectObjects.Children;
            }

            var watch = Stopwatch.StartNew();
            // The package leaves the data as it is when Unity gives none.
            component.RemoveData();
            component.navMeshData = null;
            component.BuildNavMesh();
            var built = component.navMeshData;
            if (built == null)
            {
                component.navMeshData = previous;
                Restart(component);
                throw new ToolException(ToolErrorCodes.ToolFailed, "Unity has not built any NavMesh data. Nothing was changed.", "See get_console_logs.");
            }

            var created = !reuse;
            if (reuse)
            {
                component.RemoveData();
                built.name = previous!.name;
                EditorUtility.CopySerialized(built, previous);
                Object.DestroyImmediate(built);
                component.navMeshData = previous;
                EditorUtility.SetDirty(previous);
                AssetDatabase.SaveAssetIfDirty(previous);
                Restart(component);
            }
            else
            {
                path = NewAsset(context, built, folder, go.name);
            }

            InUse[component] = component.navMeshData;
            SceneAccess.MarkDirty(go);
            var seconds = (float)watch.Elapsed.TotalSeconds;
            Measure(component, out var triangles, out var area);
            context.ReportChange(path, created ? null : "NavMesh data", "NavMesh data, baked");
            ToolLog.Trace($"bake_navmesh {context.RequestId}: '{go.name}' into {path}, {triangles} triangles in {seconds:F1} s.");

            var notes = new List<string>();
            if (triangles == 0)
            {
                notes.Add("Nothing can be walked on: check that there is ground with a mesh among the objects that count, wide enough for the agent.");
            }

            if (!component.isActiveAndEnabled)
            {
                notes.Add("The surface is not active, so this NavMesh is not in use.");
            }

            if (created && previous != null && AssetDatabase.Contains(previous))
            {
                notes.Add($"The data that the surface had ({AssetDatabase.GetAssetPath(previous)}) is used elsewhere and was left as it is.");
            }

            return new NavMeshBakeResult
            {
                Surface = ComponentTools.RefOf(context, go),
                CreatedSurface = createdSurface,
                AgentType = NavAgentTypes.NameOf(component.agentTypeID),
                Collect = RuntimeUi.LowerFirst(component.collectObjects.ToString()),
                Data = path,
                CreatedData = created,
                Triangles = triangles,
                Area = area,
                Seconds = seconds,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null
            };
        }

        /// <summary>Puts the data of the surfaces into use again after it was changed behind their back.</summary>
        internal static void RestartSurfaces()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return;
            }

            foreach (var surface in NavMeshSurface.activeSurfaces.ToList())
            {
                Restart(surface);
            }
        }

        // The undo of the user, or of undo_operation, puts back the reference or the file, not the NavMesh that is in use.
        [InitializeOnLoadMethod]
        private static void FollowUndo()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            Undo.undoRedoPerformed += RestartChanged;
        }

        // Only the surfaces whose data the undo or redo has changed, and those not seen since the last reload: a restart puts the NavMesh into the world again.
        private static void RestartChanged()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                return;
            }

            foreach (var gone in InUse.Keys.Where(s => s == null).ToList())
            {
                InUse.Remove(gone);
            }

            foreach (var surface in NavMeshSurface.activeSurfaces.ToList())
            {
                if (!InUse.TryGetValue(surface, out var data) || data != surface.navMeshData)
                {
                    Restart(surface);
                }
            }
        }

        private static void Restart(NavMeshSurface surface)
        {
            surface.RemoveData();
            if (surface.isActiveAndEnabled)
            {
                surface.AddData();
            }

            InUse[surface] = surface.navMeshData;
        }

        private static NavMeshSurface? Find(ToolContext context, string? reference, int? type, out GameObject? go)
        {
            if (reference != null)
            {
                go = context.Objects.Resolve<GameObject>(reference);
                SceneAccess.RequireSceneObject(go, reference);
                RequireOutsidePrefabs(go, reference);
                return go.TryGetComponent<NavMeshSurface>(out var named) ? named : null;
            }

            var all = Object.FindObjectsByType<NavMeshSurface>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Where(s => !EditorSceneManager.IsPreviewScene(s.gameObject.scene) && (type == null || s.agentTypeID == type))
                .ToList();
            if (all.Count > 1)
            {
                throw new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"There are {all.Count} NavMesh surfaces: {string.Join(", ", all.Select(s => $"{ScenePaths.Of(s.transform) ?? context.Objects.GetId(s.gameObject)} ({NavAgentTypes.NameOf(s.agentTypeID)})"))}.",
                    "Give the one to bake as 'surface'.");
            }

            go = all.Count == 1 ? all[0].gameObject : null;
            return all.Count == 1 ? all[0] : null;
        }

        private static void RequireOutsidePrefabs(GameObject go, string reference)
        {
            if (EditorSceneManager.IsPreviewScene(go.scene))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' is inside a prefab. A NavMesh is baked for a surface of an open scene.",
                    "Place the prefab in a scene and bake there.");
            }
        }

        // Not when another surface uses the data, nor when it lies in the folder of another scene: that of a scene which this one is a copy of.
        private static bool CanWriteInto(NavMeshSurface surface, NavMeshData data, string path, Scene scene)
        {
            if (path.Length == 0 || AssetDatabase.LoadMainAssetAtPath(path) != data || !AssetPaths.IsInProject(path))
            {
                return false;
            }

            var shared = NavMeshSurface.activeSurfaces.Any(s => s != surface && s.navMeshData == data);
            var directory = path.Substring(0, path.LastIndexOf('/'));
            var owner = directory + ".unity";
            return !shared && (owner == scene.path || AssetDatabase.AssetPathToGUID(owner, AssetPathToGUIDOptions.OnlyExistingAssets).Length == 0);
        }

        private static string NewAsset(ToolContext context, NavMeshData data, string folder, string name)
        {
            if (!AssetDatabase.IsValidFolder(folder))
            {
                var slash = folder.LastIndexOf('/');
                context.Files.RegisterCreated(folder);
                if (AssetDatabase.CreateFolder(folder.Substring(0, slash), folder.Substring(slash + 1)).Length == 0)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not create the folder '{folder}'.", "See get_console_logs.");
                }
            }

            var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            var path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/NavMesh-{safe}.asset");
            context.Files.RegisterCreated(path);
            AssetDatabase.CreateAsset(data, path);
            return path;
        }

        // Unity gives the triangles of all NavMeshes at once, so the other surfaces step aside for a moment.
        private static void Measure(NavMeshSurface surface, out int triangles, out float area)
        {
            var others = NavMeshSurface.activeSurfaces.Where(s => s != surface).ToList();
            foreach (var other in others)
            {
                other.RemoveData();
            }

            var mesh = NavMesh.CalculateTriangulation();
            foreach (var other in others)
            {
                Restart(other);
            }

            triangles = surface.isActiveAndEnabled ? mesh.indices.Length / 3 : 0;
            area = 0;
            for (var i = 0; i < triangles * 3; i += 3)
            {
                var a = mesh.vertices[mesh.indices[i]];
                area += Vector3.Cross(mesh.vertices[mesh.indices[i + 1]] - a, mesh.vertices[mesh.indices[i + 2]] - a).magnitude / 2;
            }
        }

        // undo_operation writes the old file back, and Unity loads it into the object that the surface has.
        private sealed class DataImport : AssetPostprocessor
        {
            private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (imported.Any(p => p.EndsWith(".asset", System.StringComparison.Ordinal) && AssetDatabase.GetMainAssetTypeAtPath(p) == typeof(NavMeshData)))
                {
                    RestartSurfaces();
                }
            }
        }
    }
}
