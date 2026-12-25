using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// A script is written, compiled and attached by the real editor, and a reload of the scripts really happens in between:
    /// only the files and SessionState connect the two halves of the test. Only a compilation that ends with a reload can be had in a test:
    /// the one with errors is played in ScriptAttachTests.
    /// </summary>
    [Category("Slow")]
    public class ScriptCompilationTests
    {
        private const string Folder = "Assets/AiBridgeScriptCompileTests";
        private const string PrefsKey = "UnityAiBridge.tests.scriptcompile";
        private const string RootKey = "UnityAiBridge.tests.scriptcompile.root";
        private const string CompletionsKey = "UnityAiBridge.tests.scriptcompile.completions";
        private const float TimeoutSeconds = 120;

        [UnityTest]
        public IEnumerator Script_is_attached_after_the_reload_that_follows_its_compilation_and_undo_removes_it()
        {
            Clean(true);
            var root = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            SessionState.SetString(RootKey, root);
            SessionState.EraseString(CompletionsKey);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("Host");
            var store = new TestStore(root, CompletionsKey, "session-1", realProject: ProjectRoot());
            var bridge = new DispatcherHarness(PrefsKey, Candidates(), store);
            try
            {
                var path = Folder + "/AiBridgeAttached.cs";
                bridge.Enqueue("create", "create_script", JObject.FromObject(new
                {
                    path,
                    content = "using UnityEngine;\n\npublic class AiBridgeAttached : MonoBehaviour\n{\n    public int speed = 7;\n}\n"
                }));
                bridge.Update(3);
                Assert.That(bridge.Results.Single().Ok, Is.True, bridge.Results.Single().Error?.Message);
                bridge.Enqueue("attach", "attach_script", JObject.FromObject(new { target = "/Host", script = path }));
                bridge.Update(3);
                Assert.That(bridge.Results.Count, Is.EqualTo(1), "The call waits for the compilation.");
                Assert.That(bridge.Entry("attach").Status, Is.EqualTo(CommandStatus.Waiting));

                // What BridgeHost does when Unity is about to unload the domain.
                bridge.Dispatcher.Stop(EditorState.Reloading);
                store.Journal.Dispose();
            }
            catch
            {
                bridge.Dispose();
                Clean();
                throw;
            }

            yield return new WaitForDomainReload();

            store = new TestStore(SessionState.GetString(RootKey, ""), CompletionsKey, "session-1", realProject: ProjectRoot());
            bridge = new DispatcherHarness(PrefsKey, Candidates(), store);
            try
            {
                var inbox = new System.Collections.Generic.List<BridgeMessage>();
                Assert.That(bridge.Query("attach", inbox).Status, Is.EqualTo(CommandStatus.Waiting));
                var until = EditorApplication.timeSinceStartup + TimeoutSeconds;
                while (!inbox.OfType<ResultMessage>().Any() && EditorApplication.timeSinceStartup < until)
                {
                    bridge.Update();
                    yield return null;
                }

                var result = inbox.OfType<ResultMessage>().SingleOrDefault();
                Assert.That(result, Is.Not.Null, "The call did not end.");
                Assert.That(result.Ok, Is.True, result.Error?.Message);
                var host = GameObject.Find("Host");
                var attached = host.GetComponents<MonoBehaviour>().Single();
                Assert.That(attached.GetType().Name, Is.EqualTo("AiBridgeAttached"));
                Assert.That((string)result.Data["added"]["type"], Is.EqualTo("AiBridgeAttached"));
                Assert.That(attached.GetType().GetField("speed").GetValue(attached), Is.EqualTo(7));

                var report = new OperationUndo(store.Journal, store.Files, bridge.Policy).Revert("attach", false, false);
                Assert.That(report.Problems, Is.Null);
                Assert.That(host.GetComponents<MonoBehaviour>(), Is.Empty);
            }
            finally
            {
                bridge.Dispose();
                Clean();
                SessionState.EraseString(RootKey);
            }

            yield return WaitForEditor();
        }

        private static IEnumerator WaitForEditor()
        {
            var until = EditorApplication.timeSinceStartup + TimeoutSeconds;
            yield return null;
            while ((EditorApplication.isCompiling || EditorApplication.isUpdating) && EditorApplication.timeSinceStartup < until)
            {
                yield return null;
            }
        }

        private static void Clean(bool create = false)
        {
            AssetDatabase.DeleteAsset(Folder);
            if (create)
            {
                AssetDatabase.CreateFolder("Assets", "AiBridgeScriptCompileTests");
            }

            Undo.ClearAll();
        }

        private static System.Collections.Generic.List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(ScriptTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }
    }
}
