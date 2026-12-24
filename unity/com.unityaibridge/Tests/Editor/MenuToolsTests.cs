using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <summary>Menu items that only these tests have.</summary>
    internal static class MenuProbe
    {
        public static int Runs { get; set; }

        [MenuItem("Tools/AI Bridge Tests/Warn")]
        private static void Warn()
        {
            Runs++;
            Debug.LogWarning("careful");
        }

        [MenuItem("Tools/AI Bridge Tests/Off")]
        private static void Off()
        {
            Runs++;
        }

        [MenuItem("Tools/AI Bridge Tests/Off", true)]
        private static bool OffIsOff()
        {
            return false;
        }
    }

    public class MenuToolsTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.menutools";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            MenuProbe.Runs = 0;
            _bridge = new DispatcherHarness(PrefsKey, Candidates());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
        }

        [Test]
        public void Running_an_item_needs_the_administrative_level_which_is_off_by_default_and_listing_only_reads()
        {
            var tools = Candidates().Select(c => c.Item2).ToDictionary(t => t.Name);

            Assert.That(tools["list_menu_items"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["execute_menu_item"].Access, Is.EqualTo(AccessLevel.Administrative));
            Assert.That(tools["execute_menu_item"].Destructive, Is.True);
            var denied = Assert.Throws<ToolException>(() => _bridge.Enqueue("r1", "execute_menu_item", JObject.FromObject(new { path = "Tools/AI Bridge Tests/Warn" })));
            Assert.That(denied.Code, Is.EqualTo(ToolErrorCodes.AccessDenied));
            Assert.That(MenuProbe.Runs, Is.Zero);
        }

        [Test]
        public void Items_below_a_menu_are_listed_with_their_paths_and_in_pages()
        {
            Ok("list_menu_items", new { prefix = "GameObject", limit = 500 }, out var data);
            var paths = data["items"].Select(i => (string)i["path"]).ToList();

            Assert.That(paths, Does.Contain("GameObject/Create Empty").And.Contain("GameObject/3D Object/Cube"));
            Assert.That(paths, Is.All.StartsWith("GameObject/"));
            Assert.That((int)data["total"], Is.EqualTo(paths.Count));
            Assert.That((string)data["prefix"], Is.EqualTo("GameObject"));

            Ok("list_menu_items", new { prefix = "/GameObject/", limit = 2 }, out data);
            Assert.That(data["items"].Count(), Is.EqualTo(2));
            Assert.That((int)data["total"], Is.EqualTo(paths.Count));
            Ok("list_menu_items", new { prefix = "GameObject", limit = 2, cursor = (string)data["nextCursor"] }, out var second);
            Assert.That(second["items"].Select(i => (string)i["path"]), Is.EqualTo(paths.Skip(2).Take(2)));
        }

        [Test]
        public void Without_a_prefix_the_standard_menus_are_listed_and_an_unknown_menu_has_nothing()
        {
            Ok("list_menu_items", new { limit = 500 }, out var data);
            var paths = data["items"].Select(i => (string)i["path"]).ToList();
            // With the menus of URP there are more than one page of them.
            while ((string)data["nextCursor"] != null)
            {
                Ok("list_menu_items", new { limit = 500, cursor = (string)data["nextCursor"] }, out data);
                paths.AddRange(data["items"].Select(i => (string)i["path"]));
            }

            Assert.That(paths, Does.Contain("File/New Scene").And.Contain("GameObject/Create Empty").And.Contain("Window/General/Console"));

            Ok("list_menu_items", new { prefix = "No Such Menu" }, out data);
            Assert.That((int)data["total"], Is.Zero);
        }

        [Test]
        public void Listing_fails_with_a_clear_error_when_this_unity_has_no_method_for_it()
        {
            var method = MenuTools.ListMethod;
            MenuTools.ListMethod = () => null;
            try
            {
                var error = Fails("list_menu_items", new { prefix = "GameObject" }, ToolErrorCodes.ToolFailed, "gives no list of menu items");
                Assert.That(error.Hint, Does.Contain("execute_menu_item"));
            }
            finally
            {
                MenuTools.ListMethod = method;
            }
        }

        [Test]
        public void Item_is_run_and_what_it_wrote_to_the_console_is_given()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, "careful");

            Ok("execute_menu_item", new { path = " Tools/AI Bridge Tests/Warn " }, out var data);

            Assert.That(MenuProbe.Runs, Is.EqualTo(1));
            Assert.That((string)data["path"], Is.EqualTo("Tools/AI Bridge Tests/Warn"));
            Assert.That(data["messages"].Select(m => (string)m), Is.EqualTo(new[] { "Warning: careful" }));
        }

        [Test]
        public void Item_of_the_editor_works_on_the_open_scene_and_undo_takes_back_its_work()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);

            var id = Ok("execute_menu_item", new { path = "GameObject/Create Empty" }, out _);

            Assert.That(UnityEngine.SceneManagement.SceneManager.GetActiveScene().rootCount, Is.EqualTo(1));

            new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(id, false, false);

            Assert.That(UnityEngine.SceneManagement.SceneManager.GetActiveScene().rootCount, Is.Zero);
        }

        [Test]
        public void Item_that_does_not_exist_or_is_off_is_reported_without_running_anything()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);

            var missing = Fails("execute_menu_item", new { path = "GameObject/Create Nothing" }, ToolErrorCodes.ObjectNotFound, "There is no menu item");
            var off = Fails("execute_menu_item", new { path = "Tools/AI Bridge Tests/Off" }, ToolErrorCodes.ToolFailed, "disabled");
            Fails("execute_menu_item", new { path = "  " }, ToolErrorCodes.InvalidArguments, "empty");

            Assert.That(missing.Hint, Does.Contain("list_menu_items"));
            Assert.That(off.Hint, Does.Contain("selection"));
            Assert.That(MenuProbe.Runs, Is.Zero);
        }

        [Test]
        public void Items_that_close_the_editor_or_the_project_or_confuse_undo_are_never_run()
        {
            _bridge.Policy.SetLevel(AccessLevel.Administrative, true);

            // Only the check: if it were gone, running these would close the editor.
            foreach (var path in new[] { "File/Exit", "file/exit", "File/Quit", "File/New Project", "File/New Project...", " File/Open Project ", "Edit/Undo", "Edit/Redo" })
            {
                Assert.That(MenuTools.RefusalOf(path), Is.Not.Null, path);
            }

            Assert.That(MenuTools.RefusalOf("File/New Scene"), Is.Null);
            Assert.That(MenuTools.RefusalOf("GameObject/Create Empty"), Is.Null);
            Fails("execute_menu_item", new { path = "Edit/Redo" }, ToolErrorCodes.InvalidArguments, "is not run");
            Fails("execute_menu_item", new { path = "edit/undo" }, ToolErrorCodes.InvalidArguments, "undo_operation");
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(MenuTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, tool + ": " + result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }
    }
}
