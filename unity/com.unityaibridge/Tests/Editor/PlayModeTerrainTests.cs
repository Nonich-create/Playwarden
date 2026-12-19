using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>A terrain is shaped for seconds, and the user may start the game meanwhile. The class runs before the tests that leave scripts to be compiled.</summary>
    public class PlayModeTerrainTests
    {
        private const string Folder = "Assets/AiBridgeTerrainPlayTests";
        private const string Island = Folder + "/Island.asset";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private DispatcherHarness _bridge;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeTerrainPlayTests");
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>().Where(m => m.DeclaringType == typeof(TerrainTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))));
            _bridge = new DispatcherHarness("UnityAiBridge.tests.terrainPlay", tools, Path.GetDirectoryName(Application.dataPath));
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
        }

        [UnityTest]
        public IEnumerator Game_that_starts_during_the_calculation_refuses_the_command()
        {
            _bridge.Enqueue("r1", "create_terrain", JObject.FromObject(new { path = Island, heightmapResolution = 1025 }));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Single().Ok, Is.True, _bridge.Results.Single().Error?.Message);
            var file = File.ReadAllBytes(Island);
            var smooth = Enumerable.Repeat(new { kind = "smooth", iterations = 50 }, 10).Cast<object>().Prepend(new { kind = "noise", scale = 50, amplitude = 20 });

            _bridge.Enqueue("r2", "sculpt_terrain", JObject.FromObject(new { terrain = "/Island", operations = smooth }));
            _bridge.Update();
            Assert.That(_bridge.Results.Count, Is.EqualTo(1), "It is still calculating.");
            yield return new EnterPlayMode(false);
            var watch = Stopwatch.StartNew();
            while (_bridge.Results.Count == 1)
            {
                Assert.That(watch.ElapsedMilliseconds, Is.LessThan(60000), "No answer.");
                yield return null;
                _bridge.Update();
            }

            Assert.That(EditorApplication.isPlaying, Is.True);
            var error = _bridge.Results[1].Error;
            Assert.That(error?.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(error.Message, Does.Contain("entered Play Mode while the terrain was being calculated. Nothing was changed."));
            Assert.That(File.ReadAllBytes(Island), Is.EqualTo(file));
            Assert.That(EditorUtility.IsDirty(AssetDatabase.LoadAssetAtPath<TerrainData>(Island)), Is.False);
        }
    }
}
