#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Tools
{
    /// <summary>A terrain of an open scene and the file with its relief, as they were when a tool has started. Main thread only.</summary>
    internal sealed class TerrainTarget
    {
        private readonly int _textures;
        private readonly int _grass;
        private readonly DetailScatterMode _scatterMode;

        public TerrainTarget(Terrain terrain, string path)
        {
            Terrain = terrain;
            Data = terrain.terrainData;
            Path = path;
            Position = terrain.transform.position;
            Size = Data.size;
            Resolution = Data.heightmapResolution;
            _textures = Data.alphamapResolution;
            _grass = Data.detailResolution;
            _scatterMode = Data.detailScatterMode;
        }

        public Terrain Terrain { get; }

        public TerrainData Data { get; }

        /// <summary>The asset file of <see cref="Data"/>.</summary>
        public string Path { get; }

        public Vector3 Position { get; }

        public Vector3 Size { get; }

        public int Resolution { get; }

        /// <summary>
        /// Brings the strokes of the user into the arrays that a tool reads. A brush works on the graphics card, and Unity reads its strokes back only when the button of
        /// the mouse is released. Until then the arrays are old, and writing one of them back would lose the stroke.
        /// </summary>
        public static void Sync(TerrainData data)
        {
            data.SyncHeightmap();
            if (data.alphamapTextureCount > 0)
            {
                data.SyncTexture(TerrainData.AlphamapTextureName);
            }
        }

        /// <summary>For the answer of every tool that changes the data: a terrain that was duplicated in the scene has the same file.</summary>
        public void WarnOfOthers(List<string> warnings)
        {
            const int MaxNamed = 10;
            var others = SceneAccess.AllRoots().SelectMany(r => r.GetComponentsInChildren<Terrain>(true)).Where(t => t != Terrain && t.terrainData == Data)
                .Select(t => ScenePaths.Of(t.transform) ?? t.name).ToList();
            if (others.Count > 0)
            {
                warnings.Add(
                    $"The file '{Path}' is also the data of {string.Join(", ", others.Take(MaxNamed))}{(others.Count > MaxNamed ? ", ..." : "")}: every change of one of these terrains shows on all of them. "
                    + "To part them, copy the file with copy_asset and set the copy as m_TerrainData of the Terrain and of the TerrainCollider of the other one.");
            }
        }

        /// <summary>For a tool that has waited: what it has calculated fits only the terrain that it has seen. Also <see cref="Sync"/>, for the comparison that follows.</summary>
        /// <exception cref="ToolException">The terrain is gone, is another one, or the editor plays. Call it before the first change.</exception>
        public void RequireSame()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "The editor has entered Play Mode while the terrain was being calculated. Nothing was changed.", "Call exit_play_mode first, then repeat the command.");
            }

            var change = Terrain == null || Data == null ? "its scene was closed, or it was deleted"
                : Terrain.terrainData != Data ? "it has got other terrain data"
                : AssetDatabase.GetAssetPath(Data) != Path ? "its terrain data was moved to another file"
                : Data.size != Size || Data.heightmapResolution != Resolution ? "its size or its resolution was changed"
                : Data.alphamapResolution != _textures ? "the resolution of its texture map was changed"
                : Data.detailResolution != _grass || Data.detailScatterMode != _scatterMode ? "the resolution or the scatter mode of its grass was changed"
                : Terrain.transform.position != Position ? "it was moved"
                : null;
            if (change != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, $"The terrain is not as it was when the calculation started: {change}. Nothing was changed.", "Look at the terrain again, then repeat the command.");
            }

            Sync(Data!);
        }
    }

    /// <summary>Finds the terrain that a tool works with. Shared by the tools of terrains.</summary>
    internal static class TerrainAccess
    {
        private const int MaxListed = 10;

        private static readonly string[] Modules = { "com.unity.modules.terrain", "com.unity.modules.terrainphysics" };

        /// <param name="reference">A terrain object of an open scene, or its Terrain component.</param>
        /// <exception cref="ToolException">There is no such terrain in the open scenes, or it has no terrain data.</exception>
        public static TerrainTarget Find(ToolContext context, string reference)
        {
            var found = context.Objects.Resolve<Object>(reference);
            var terrain = found as Terrain ?? (found is GameObject go ? go.GetComponent<Terrain>() : null);
            if (terrain == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{reference}' is {(found is GameObject ? "an object without a Terrain component" : "a " + found.GetType().Name)}, not a terrain.", Advice());
            }

            SceneAccess.RequireSceneObject(terrain.gameObject, reference);
            if (terrain.terrainData == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The terrain '{reference}' has no terrain data: its file is missing or was never set.", "create_terrain makes a new terrain with its data.");
            }

            TerrainTarget.Sync(terrain.terrainData);
            return new TerrainTarget(terrain, AssetDatabase.GetAssetPath(terrain.terrainData));
        }

        /// <summary><see cref="Find"/> for a tool that changes the terrain data.</summary>
        /// <exception cref="ToolException">There is no such terrain, or its data is in no file that may be changed.</exception>
        public static TerrainTarget FindEditable(ToolContext context, string reference)
        {
            var target = Find(context, reference);
            if (target.Path.Length == 0 || !AssetDatabase.IsNativeAsset(target.Data))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The terrain data of '{reference}' is not in an asset file of its own, so a change of it could not be undone.",
                    "create_terrain makes a terrain with such a file.");
            }

            AssetPaths.RequireInProject(target.Path, target.Path);
            AssetPaths.RequireWritable(target.Path);
            return target;
        }

        /// <summary>
        /// The editor has the classes of terrains also when the project has switched their modules off. The game then has none, and its scripts do not compile with them.
        /// </summary>
        /// <param name="isRegistered">Tells whether the project has a package; set only by tests.</param>
        /// <exception cref="ToolException">A module is switched off.</exception>
        public static void RequireModules(Func<string, bool>? isRegistered = null)
        {
            var missing = Modules.Where(m => !(isRegistered ?? PackageInfo.IsPackageRegistered)(m)).ToList();
            if (missing.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"The project has no terrains: it does not include {string.Join(" and ", missing)}. Nothing was created.",
                    "Ask the user to turn on Terrain and Terrain Physics: Window > Package Manager > Built-in.");
            }
        }

        private static string Advice()
        {
            var terrains = SceneAccess.AllRoots().SelectMany(r => r.GetComponentsInChildren<Terrain>(true)).Select(t => ScenePaths.Of(t.transform) ?? t.name).ToList();
            return terrains.Count == 0
                ? "The open scenes have no terrain. create_terrain makes one."
                : $"Terrains of the open scenes: {string.Join(", ", terrains.Take(MaxListed))}{(terrains.Count > MaxListed ? ", ..." : "")}.";
        }
    }
}
