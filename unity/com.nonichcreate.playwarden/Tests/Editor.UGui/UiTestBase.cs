using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.TextCore.LowLevel;

namespace Playwarden.Tools.UGui.Tests
{
    /// <summary>
    /// Imports the resources of TextMesh Pro for the tests that need them, and removes them after the last test: they do not belong to
    /// the repository. Resources that the project had before are left alone.
    /// </summary>
    [SetUpFixture]
    public sealed class TmpTestResources
    {
        internal const string Folder = "Assets/TextMesh Pro";

        // Survives a domain reload in the middle of the run.
        private const string OwnKey = "Playwarden.tests.tmpResources";

        internal static bool AreOwn
        {
            get => SessionState.GetBool(OwnKey, false);
            set => SessionState.SetBool(OwnKey, value);
        }

        internal static IEnumerator Import()
        {
            if (TmpResources.Settings() != null)
            {
                yield break;
            }

            Assert.That(AssetDatabase.IsValidFolder(Folder), Is.False, $"'{Folder}' is incomplete.");
            AreOwn = true;
            TmpResources.StartImport(TmpResources.PackageFile());
            for (var end = DateTime.UtcNow.AddMinutes(3); TmpResources.Settings() == null && DateTime.UtcNow < end;)
            {
                Assert.That(TmpResources.Failure(), Is.Null);
                yield return null;
            }

            Assert.That(TmpResources.Settings(), Is.Not.Null, "The import did not end.");
        }

        [OneTimeTearDown]
        public void Remove()
        {
            if (AreOwn)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Delete();
            }
        }

        /// <summary>The font engine holds the file of the font that was loaded last, and Windows does not delete an open file.</summary>
        internal static void Delete()
        {
            FontEngine.UnloadAllFontFaces();
            Assert.That(AssetDatabase.DeleteAsset(Folder), Is.True, $"'{Folder}' was not deleted.");
            AreOwn = false;
        }
    }

    /// <summary>The tools go through the real dispatcher, so that failures and undo are real too.</summary>
    public abstract class UiTestBase
    {
        protected const string Folder = "Assets/PlaywardenUiTests";
        private const string PrefsKey = "Playwarden.tests.ui";

        private int _number;

        internal DispatcherHarness Bridge { get; private set; }

        [SetUp]
        public void SetUpBridge()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenUiTests");
            Undo.ClearAll();
            Bridge = new DispatcherHarness(PrefsKey, Candidates().Concat(ToolsWhere(t => t == typeof(RuntimeUiTools))).ToList(), Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDownBridge()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            Bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        internal static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return ToolsWhere(t => t.Assembly == typeof(UiTools).Assembly || t == typeof(CaptureUiTool));
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> ToolsWhere(Func<Type, bool> declaredBy)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => declaredBy(m.DeclaringType))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        internal ResultMessage Call(string tool, object args)
        {
            var id = "ui-" + ++_number;
            Bridge.Enqueue(id, tool, args as JObject ?? JObject.FromObject(args));
            Bridge.Update();
            return Bridge.Results.Single(r => r.RequestId == id);
        }

        protected string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        protected string Fails(string tool, object args, string code, params string[] parts)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, "The call has succeeded.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            foreach (var part in parts)
            {
                Assert.That(result.Error.Message, Does.Contain(part));
            }

            return result.Error.Message + " " + result.Error.Hint;
        }

        /// <param name="root">JSON; the quotes may be single.</param>
        protected JToken Build(string root, string parent = null, bool update = false)
        {
            Ok("build_ui", Arguments(root, parent, update), out var data);
            return data;
        }

        protected string Refuse(string root, string code, string parent = null, bool update = false, params string[] parts)
        {
            return Fails("build_ui", Arguments(root, parent, update), code, parts);
        }

        protected static JObject Arguments(string root, string parent, bool update)
        {
            return new JObject { ["root"] = JObject.Parse(root), ["parent"] = parent, ["updateExisting"] = update };
        }

        protected void Revert(string requestId)
        {
            var report = new OperationUndo(Bridge.Store.Journal, Bridge.Store.Files, Bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        /// <summary>One unit of the canvas is one pixel of the screen, so that places can be compared with the sizes of the description.</summary>
        protected static void UsePixels(string canvas = "UI")
        {
            var scaler = At<UnityEngine.UI.CanvasScaler>(canvas);
            scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1;
        }

        protected JToken Layout(string root)
        {
            Ok("get_ui_layout", new JObject { ["root"] = root, ["limit"] = 500 }, out var data);
            return data;
        }

        /// <summary>The rectangle of an element as get_ui_layout gives it: x, y from the bottom left, width, height.</summary>
        protected static RectInt ScreenRect(JToken layout, string path)
        {
            var element = layout["elements"].SingleOrDefault(e => (string)e["path"] == path);
            Assert.That(element, Is.Not.Null, path);
            var rect = element["screenRect"];
            return new RectInt((int)rect["x"], (int)rect["y"], (int)rect["width"], (int)rect["height"]);
        }

        /// <summary>The place of an element in its frame, whose size does not depend on the screen.</summary>
        protected static RectInt InFrame(JToken layout, string path, string frame = "/UI/Frame")
        {
            var frameRect = ScreenRect(layout, frame);
            var rect = ScreenRect(layout, path);
            return new RectInt(rect.x - frameRect.x, rect.y - frameRect.y, rect.width, rect.height);
        }

        protected static void AssertSame(RectInt actual, RectInt expected, int tolerance = 1)
        {
            Assert.That(
                Mathf.Abs(actual.x - expected.x) <= tolerance && Mathf.Abs(actual.y - expected.y) <= tolerance
                && Mathf.Abs(actual.width - expected.width) <= tolerance && Mathf.Abs(actual.height - expected.height) <= tolerance,
                $"{actual} is not {expected}");
        }

        protected static int RootCount()
        {
            return SceneManager.GetActiveScene().rootCount;
        }

        protected static RectTransform At(string path)
        {
            var parts = path.Split('/');
            var root = SceneManager.GetActiveScene().GetRootGameObjects().Single(g => g.name == parts[0]).transform;
            var found = parts.Length == 1 ? root : root.Find(string.Join("/", parts.Skip(1)));
            Assert.That(found, Is.Not.Null, path);
            return (RectTransform)found;
        }

        protected static T At<T>(string path)
            where T : Component
        {
            var found = At(path).GetComponent<T>();
            Assert.That(found, Is.Not.Null, $"{path} has no {typeof(T).Name}");
            return found;
        }
    }
}
