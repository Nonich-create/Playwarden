using System;
using System.Reflection;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// Gives the test runner back its lock on the reload of the scripts after a test has entered Play Mode. EnterPlayMode of the test framework takes the
    /// lock away, and when the domain is kept nothing takes it again: a script that a later test imports then reloads the domain in the middle of the run,
    /// and the runner stops with "Unexpected assembly reload". Only while a run is active: Play Mode of the user in this project is left alone.
    /// </summary>
    [InitializeOnLoad]
    internal static class ReloadLockKeeper
    {
        private static readonly Func<bool> CanReload = Method(typeof(EditorApplication), "CanReloadAssemblies");
        private static readonly Func<bool> RunActive = Method(typeof(TestRunnerApi), "IsRunActive");

        static ReloadLockKeeper()
        {
            if (!AssetDatabase.IsAssetImportWorkerProcess())
            {
                EditorApplication.playModeStateChanged += Restore;
            }
        }

        /// <summary>Something holds the reload of the scripts back.</summary>
        internal static bool IsLocked => CanReload != null && !CanReload();

        private static void Restore(PlayModeStateChange change)
        {
            if ((change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.EnteredEditMode)
                && RunActive != null && RunActive() && CanReload != null && CanReload())
            {
                EditorApplication.LockReloadAssemblies();
            }
        }

        private static Func<bool> Method(Type type, string name)
        {
            var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            return method != null && method.ReturnType == typeof(bool) ? (Func<bool>)method.CreateDelegate(typeof(Func<bool>)) : null;
        }
    }
}
