using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The run keeps the reload of the scripts held back after Play Mode: ReloadLockKeeper.</summary>
    public class ReloadLockTests
    {
        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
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
        }

        [UnityTest]
        public IEnumerator Test_runner_still_holds_the_reload_of_scripts_after_play_mode()
        {
            Assert.That(ReloadLockKeeper.IsLocked, Is.True, "The runner holds the reload back while it runs.");

            yield return new EnterPlayMode(false);
            yield return new ExitPlayMode();

            Assert.That(ReloadLockKeeper.IsLocked, Is.True, "A script that a later test imports would reload the domain in the middle of the run.");
        }
    }
}
