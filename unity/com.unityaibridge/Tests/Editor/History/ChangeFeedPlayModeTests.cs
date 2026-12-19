using System;
using System.Collections;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.History
{
    /// <summary>get_changes_since across Play Mode: the game changes thousands of objects a frame, and only what commands do is listed.</summary>
    public class ChangeFeedPlayModeTests
    {
        private const string PrefsKey = "UnityAiBridge.tests.feedplay";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private DispatcherHarness _bridge;
        private ChangeFeed _feed;
        private int _number;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(GameObjectTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute))));
            _bridge = new DispatcherHarness(PrefsKey, tools, recordChanges: true);
            _number = 0;
            yield return Frames(4);
            _feed = new ChangeFeed(_bridge.Changes, _bridge.Labels);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            _feed.Dispose();
            _bridge.Dispose();
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Play_Mode_ends_the_old_revisions_and_lists_only_the_commands_of_the_agent()
        {
            var old = _feed.Current;

            yield return new EnterPlayMode(false);
            yield return Frames(4);
            var start = _feed.Current;
            Assert.That(_feed.Read(old, 50, null).FullRefreshRequired, Is.True, "The objects of the game are other objects.");

            var game = new GameObject("Game");
            Undo.RegisterCreatedObjectUndo(game, "Create");
            yield return Frames();
            Run("create_game_object", new { name = "FromAgent" });
            yield return Settle();
            yield return Frames();

            var changes = _feed.Read(start, 50, null);
            Assert.That(changes.Created.Select(i => (i.Target, i.Source)), Is.EqualTo(new[] { ("/FromAgent", "agent") }), "The game itself is not listed.");

            yield return new ExitPlayMode();
            yield return Frames(4);
            Assert.That(_feed.Read(start, 50, null).FullRefreshRequired, Is.True, "The scene of the editor is back.");
            Assert.That(_feed.Count, Is.EqualTo(0), "What the scene holds again is not a change.");
        }

        private void Run(string tool, object args)
        {
            var id = "r" + ++_number;
            _bridge.Enqueue(id, tool, JObject.FromObject(args));
            _bridge.Update();
            Assert.That(_bridge.Results.Last(r => r.RequestId == id).Ok, Is.True, _bridge.Results.Last(r => r.RequestId == id).Error?.Message);
        }

        private IEnumerator Settle()
        {
            for (var frame = 0; frame < 30 && _bridge.Changes.IsClosing; frame++)
            {
                yield return null;
                _bridge.Update();
            }

            Assert.That(_bridge.Changes.IsClosing, Is.False, "The record is still open.");
        }

        private IEnumerator Frames(int count = 3)
        {
            for (var frame = 0; frame < count; frame++)
            {
                yield return null;
                _bridge.Update();
            }
        }
    }
}
