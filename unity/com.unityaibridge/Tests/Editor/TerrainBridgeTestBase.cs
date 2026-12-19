using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Terrain tools through the real dispatcher: a new scene with a folder of assets, calls that are waited for, and undo as undo_operation does it.</summary>
    public abstract class TerrainBridgeTestBase
    {
        protected const string Folder = "Assets/AiBridgeTerrainPaintTests";
        protected const string Island = Folder + "/Island.asset";
        private const string PrefsKey = "UnityAiBridge.tests.terrainpaint";
        private const int TimeoutMs = 60000;

        private DispatcherHarness _bridge;
        private int _number;

        protected ResultMessage Result { get; private set; }

        private protected DispatcherHarness Bridge => _bridge;

        /// <summary>The id of the command that was sent last.</summary>
        protected string LastRequestId => "r" + _number;

        [SetUp]
        public void SetUpTerrain()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeTerrainPaintTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath), true);
            _number = 0;
            Result = null;
        }

        [TearDown]
        public void TearDownTerrain()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        protected static List<(MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TerrainTools) || m.DeclaringType == typeof(TerrainPaintTools) || m.DeclaringType == typeof(TerrainScatterTools) || m.DeclaringType == typeof(TerrainAnalysisTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        // ----- calls -----

        // Until the tool gives the editor back.
        protected void Start(string tool, object args)
        {
            Result = _bridge.Results.LastOrDefault();
            // The record of the command before this one waits for the events of Unity.
            _bridge.Update(4);
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args), TimeoutMs);
            _bridge.Update();
        }

        protected IEnumerator Finish()
        {
            var watch = Stopwatch.StartNew();
            while (_bridge.Results.All(r => r.RequestId != "r" + _number))
            {
                Assert.That(watch.ElapsedMilliseconds, Is.LessThan(TimeoutMs), "No answer.");
                yield return null;
                _bridge.Update();
            }

            Result = _bridge.Results.Last();
        }

        protected IEnumerator Call(string tool, object args)
        {
            Start(tool, args);
            var rest = Finish();
            while (rest.MoveNext())
            {
                yield return rest.Current;
            }
        }

        protected IEnumerator Ok(string tool, object args)
        {
            var call = Call(tool, args);
            while (call.MoveNext())
            {
                yield return call.Current;
            }

            Assert.That(Result.Ok, Is.True, Result.Error?.Message + " " + Result.Error?.Hint);
        }

        protected IEnumerator Fails(string tool, object args, string text, string code = ToolErrorCodes.InvalidArguments)
        {
            var call = Call(tool, args);
            while (call.MoveNext())
            {
                yield return call.Current;
            }

            Refused(text, code);
        }

        protected void Refused(string text, string code)
        {
            Assert.That(Result.Ok, Is.False, "It should fail.");
            Assert.That(Result.Error.Message, Does.Contain(text));
            Assert.That(Result.Error.Code, Is.EqualTo(code), Result.Error.Message);
        }

        // As undo_operation does it.
        private protected UndoReport Revert(string requestId)
        {
            _bridge.Update(4);
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
            return report;
        }

        // ----- terrain -----

        // 200 x 100 x 200 m, 129 samples, the bottom at 0 and the ground at 25.
        protected IEnumerator Small()
        {
            return Ok("create_terrain", new { path = Island, size = V(200, 100, 200), heightmapResolution = 129, position = V(0, 0, 0) });
        }

        protected IEnumerator SetLayers(params string[] names)
        {
            return Ok("set_terrain_layers", new { terrain = "/Island", layers = names.Select(n => (object)new { diffuse = Texture(n, Color.green) }).ToArray() });
        }

        protected IEnumerator PaintRules(object[] rules, object region = null, int seed = 1, bool keepExisting = false)
        {
            return Ok("paint_terrain", new { terrain = "/Island", rules, region, seed, keepExisting });
        }

        protected static TerrainData Load()
        {
            return AssetDatabase.LoadAssetAtPath<TerrainData>(Island);
        }

        protected static Terrain Find()
        {
            return GameObject.Find("Island").GetComponent<Terrain>();
        }

        protected static float[,,] Weights()
        {
            var resolution = Load().alphamapResolution;
            return Load().GetAlphamaps(0, 0, resolution, resolution);
        }

        /// <summary>The layer with the greatest weight where a world place is, on a terrain at 0, 0 of the size 200 x 200.</summary>
        protected static int Dominant(float[,,] weights, float x, float z)
        {
            var resolution = weights.GetLength(0);
            var row = Math.Min((int)(z / 200 * resolution), resolution - 1);
            var column = Math.Min((int)(x / 200 * resolution), resolution - 1);
            var best = 0;
            for (var layer = 1; layer < weights.GetLength(2); layer++)
            {
                if (weights[row, column, layer] > weights[row, column, best])
                {
                    best = layer;
                }
            }

            return best;
        }

        protected static float At(int column, int row)
        {
            return Load().GetHeights(column, row, 1, 1)[0, 0];
        }

        // As a brush of the user with the size of one sample. Gives what Unity has made of the height.
        protected static float Brush(int column, int row, float height)
        {
            Load().SetHeights(column, row, new[,] { { height } });
            return At(column, row);
        }

        /// <summary>A small picture in the test folder; the same name gives the same file.</summary>
        protected static string Texture(string name, Color color, bool isNormalMap = false)
        {
            var path = $"{Folder}/{name}.png";
            if (!File.Exists(path))
            {
                var texture = new Texture2D(4, 4);
                texture.SetPixels(Enumerable.Repeat(color, 16).ToArray());
                File.WriteAllBytes(path, texture.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(texture);
                AssetDatabase.ImportAsset(path);
                if (isNormalMap)
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                    importer.textureType = TextureImporterType.NormalMap;
                    importer.SaveAndReimport();
                }
            }

            return path;
        }

        protected static object P(float x, float z)
        {
            return new { x, z };
        }

        protected static object V(float x, float y, float z)
        {
            return new { x, y, z };
        }
    }
}
