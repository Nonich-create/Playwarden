using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.BuiltinTools;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>
    /// A checkpoint with an older version of a script is restored by the real editor, which compiles it and reloads the domain:
    /// only the files and SessionState connect the parts of the test.
    /// </summary>
    [Category("Slow")]
    public class CheckpointCompilationTests
    {
        private const string Folder = "Assets/AiBridgeCheckpointCompileTests";
        private const string Script = Folder + "/AiBridgeRestored.cs";
        private const string ScenePath = Folder + "/Level.unity";
        private const string PrefsKey = "UnityAiBridge.tests.checkpointcompile";
        private const string RootKey = "UnityAiBridge.tests.checkpointcompile.root";
        private const string IdKey = "UnityAiBridge.tests.checkpointcompile.id";
        private const string CompletionsKey = "UnityAiBridge.tests.checkpointcompile.completions";
        private const float TimeoutSeconds = 120;

        [UnityTest]
        public IEnumerator Scene_is_opened_after_the_reload_with_the_values_that_only_the_restored_script_has()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeCheckpointCompileTests");
            SessionState.SetString(RootKey, Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName()));
            SessionState.EraseString(CompletionsKey);
            WriteScript("public int speed; public int power;");
            yield return new WaitForDomainReload();

            var component = new GameObject("Host").AddComponent(ScriptType());
            ScriptType().GetField("power").SetValue(component, 42);
            EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), ScenePath);
            var bridge = Open();
            try
            {
                bridge.Enqueue("create", "create_checkpoint", JObject.FromObject(new { name = "with power" }));
                bridge.Update(3);
                Assert.That(bridge.Results.Single().Ok, Is.True, bridge.Results.Single().Error?.Message);
                SessionState.SetString(IdKey, (string)bridge.Results.Single().Data["checkpoint"]["id"]);
            }
            finally
            {
                Close(bridge);
            }

            WriteScript("public int speed;");
            yield return new WaitForDomainReload();

            Assert.That(ScriptType().GetField("power"), Is.Null);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            bridge = Open();
            try
            {
                bridge.Enqueue("restore", "restore_checkpoint", JObject.FromObject(new { id = SessionState.GetString(IdKey, "") }));
                bridge.Update(3);
                Assert.That(bridge.Results, Is.Empty, "The call waits for the compilation.");
                Assert.That(File.ReadAllText(Script), Does.Contain("power"));
                Assert.That(File.ReadAllText(ScenePath), Does.Contain("power: 42"));
            }
            finally
            {
                Close(bridge);
            }

            yield return new WaitForDomainReload();

            bridge = Open();
            try
            {
                var inbox = new List<BridgeMessage>();
                Assert.That(bridge.Query("restore", inbox).Status, Is.EqualTo(CommandStatus.Waiting));
                var until = EditorApplication.timeSinceStartup + TimeoutSeconds;
                while (!inbox.OfType<ResultMessage>().Any() && EditorApplication.timeSinceStartup < until)
                {
                    bridge.Update();
                    yield return null;
                }

                var result = inbox.OfType<ResultMessage>().SingleOrDefault();
                Assert.That(result, Is.Not.Null, "The call did not end.");
                Assert.That(result.Ok, Is.True, result.Error?.Message);
                Assert.That((int)result.Data["changedFiles"], Is.GreaterThanOrEqualTo(2));
                Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(ScenePath));
                var restored = GameObject.Find("Host").GetComponent(ScriptType());
                Assert.That(ScriptType().GetField("power").GetValue(restored), Is.EqualTo(42));
            }
            finally
            {
                bridge.Dispose();
            }
        }

        // Also after a failure in one of the parts: a script that stays would be compiled with every later test.
        [UnityTearDown]
        public IEnumerator Clean()
        {
            CheckpointTools.Service = () => BridgeBootstrap.Checkpoints;
            SessionState.EraseString(RootKey);
            SessionState.EraseString(IdKey);
            SessionState.EraseString(CompletionsKey);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();

            // The deleted script is compiled away before the next test begins.
            var end = EditorApplication.timeSinceStartup + TimeoutSeconds;
            yield return null;
            while ((EditorApplication.isCompiling || EditorApplication.isUpdating) && EditorApplication.timeSinceStartup < end)
            {
                yield return null;
            }
        }

        private static DispatcherHarness Open()
        {
            var project = Path.GetDirectoryName(Application.dataPath);
            var store = new TestStore(SessionState.GetString(RootKey, ""), CompletionsKey, "session-1", realProject: project);
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>().Where(m => m.DeclaringType == typeof(CheckpointTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
            var bridge = new DispatcherHarness(PrefsKey, tools, store);
            bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            var service = new CheckpointService(new CheckpointStore(project, Path.Combine(store.DataDirectory, "checkpoints")), store.Journal);

            // The next reload puts the real one back.
            CheckpointTools.Service = () => service;
            return bridge;
        }

        // What BridgeHost does when Unity is about to unload the domain.
        private static void Close(DispatcherHarness bridge)
        {
            bridge.Dispatcher.Stop(EditorState.Reloading);
            bridge.Store.Journal.Dispose();
        }

        private static void WriteScript(string fields)
        {
            File.WriteAllText(Script, $"using UnityEngine;\n\npublic class AiBridgeRestored : MonoBehaviour\n{{\n    {fields}\n}}\n");
            AssetDatabase.Refresh();
        }

        private static Type ScriptType()
        {
            return TypeCache.GetTypesDerivedFrom<MonoBehaviour>().Single(t => t.Name == "AiBridgeRestored");
        }
    }
}
