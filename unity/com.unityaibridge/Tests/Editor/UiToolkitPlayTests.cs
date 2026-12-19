using System;
using System.Collections;
using System.Collections.Generic;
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
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>A screen that the tools made has to come up in the game, with its text, its styles and the look of its theme.</summary>
    public class UiToolkitPlayTests
    {
        private const string Folder = UiToolkitToolsTests.Folder;
        private const string PrefsKey = "UnityAiBridge.tests.uitoolkit.play";

        private DispatcherHarness _bridge;
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private int _number;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            // A script that an earlier test has left or removed still waits for its reload: it would come in the middle of the game and break the run.
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(UiToolkitToolsTests.DefaultFolder);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeUiToolkitTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(UiToolkitTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath));
            _number = 0;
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
            AssetDatabase.DeleteAsset(UiToolkitToolsTests.DefaultFolder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Document_that_the_tools_made_comes_up_in_the_game_with_its_text_style_and_theme()
        {
            Ok("write_ui_document", new
            {
                path = Folder + "/Menu.uxml",
                uxml = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\n    <Style src=\"Menu.uss\"/>\n    <ui:Label name=\"title\" text=\"Main menu\" class=\"title\"/>\n    <ui:Button name=\"play\" text=\"Play\"/>\n</ui:UXML>\n",
                uss = ".title { color: rgb(255, 0, 0); font-size: 32px; }\n"
            });
            var screen = new GameObject("Screen");
            Ok("add_ui_document", new { target = "/Screen", uxml = Folder + "/Menu.uxml" });

            yield return new EnterPlayMode(false);

            UIDocument document = null;
            for (var frame = 0; frame < 60 && (document == null || document.rootVisualElement?.Q<Label>("title")?.resolvedStyle.color.r < 1); frame++)
            {
                yield return null;
                document = Object.FindFirstObjectByType<UIDocument>();
            }

            Assert.That(document, Is.Not.Null);
            var title = document.rootVisualElement.Q<Label>("title");
            var play = document.rootVisualElement.Q<Button>("play");
            Assert.That(title.text, Is.EqualTo("Main menu"));
            Assert.That(play.text, Is.EqualTo("Play"));
            Assert.That(title.resolvedStyle.color, Is.EqualTo(Color.red), "The style sheet of the document.");
            Assert.That(title.resolvedStyle.fontSize, Is.EqualTo(32f));
            Assert.That(play.resolvedStyle.backgroundColor.a, Is.GreaterThan(0f), "The theme gives a button its look.");
            Assert.That(document.panelSettings.referenceResolution, Is.EqualTo(new Vector2Int(1920, 1080)));
            Assert.That(document.panelSettings.themeStyleSheet, Is.Not.Null);
        }

        private string Ok(string tool, object args)
        {
            var id = "p" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update(3);
            var result = _bridge.Results.Single(r => r.RequestId == id);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            return id;
        }
    }
}
