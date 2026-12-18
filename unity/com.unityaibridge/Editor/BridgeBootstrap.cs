#nullable enable

using System;
using System.IO;
using System.Threading;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.MPE;
using UnityEngine;

namespace UnityAiBridge.Editor
{
    /// <summary>Starts the bridge after every domain load and stops it before the domain is unloaded.</summary>
    internal static class BridgeBootstrap
    {
        private const string BatchModeVariable = "UNITY_AI_BRIDGE";

        private static Action? _signalTick;
        private static Timer? _startPulse;
        private static BridgeHost? _host;

        /// <summary>Undoes the commands of the running bridge; null when it does not run.</summary>
        internal static OperationUndo? Undo => _host == null ? null : new OperationUndo(_host.Journal, _host.Files, AccessPolicy.Current);

        internal static void RefreshState()
        {
            _host?.RefreshState();
        }

        /// <param name="helperProcess">Imports assets or shows a separate window for the main editor of the same project.</param>
        internal static bool ShouldRun(bool helperProcess, bool batchMode, string? batchModeVariable)
        {
            return !helperProcess && (!batchMode || batchModeVariable == "1");
        }

        [InitializeOnLoadMethod]
        private static void Initialize()
        {
            var helperProcess = AssetDatabase.IsAssetImportWorkerProcess() || ProcessService.level == ProcessLevel.Secondary;
            if (!ShouldRun(helperProcess, Application.isBatchMode, Environment.GetEnvironmentVariable(BatchModeVariable)))
            {
                return;
            }

            _signalTick = EditorStateTracker.FindSignalTick();
            if (_signalTick == null)
            {
                BridgeLog.Info($"Unity {Application.unityVersion} has no EditorApplication.SignalTick. "
                               + "Agents may wait for the editor while its window has no focus.");
            }

            // The first update builds the registry, and without focus the editor may be late with it.
            _startPulse = new Timer(_ => _signalTick?.Invoke(), null, 0, 100);
            ToolRegistry.Loaded += Start;
        }

        private static void Start()
        {
            _startPulse?.Dispose();
            var file = new InstanceFile(InstanceInfo.Directory, ProjectIdentity.InstanceId);
            var data = Path.Combine(ProjectIdentity.ProjectPath, "Library", "UnityAiBridge");
            _host = TryStart(
                () => new BridgeHost(
                    ToolRegistry.Current!, AccessPolicy.Current, file, data, CompletionRunner.DefaultKey, _signalTick),
                file);
            if (_host == null)
            {
                return;
            }

            EditorApplication.update += _host.Update;
            AssemblyReloadEvents.beforeAssemblyReload += () => Stop(EditorState.Reloading);
            EditorApplication.quitting += () => Stop(EditorState.ShuttingDown);
        }

        /// <returns>Null when the bridge has not started. The reason is in the console then.</returns>
        internal static BridgeHost? TryStart(Func<BridgeHost> create, InstanceFile file)
        {
            try
            {
                var host = create();
                host.Start();
                return host;
            }
            catch (Exception e)
            {
                BridgeLog.Error("The bridge did not start, agents cannot connect to this editor.", e);
            }

            try
            {
                // It is from before the reload and says that the bridge is about to come back.
                file.Delete();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                BridgeLog.Error("The instance file was not deleted, servers go on waiting for this editor.", e);
            }

            return null;
        }

        private static void Stop(EditorState reason)
        {
            if (_host != null)
            {
                EditorApplication.update -= _host.Update;
                _host.Stop(reason);
                _host = null;
            }
        }
    }

    /// <summary>A build holds the main thread, so the state has to be published before it.</summary>
    internal sealed class BuildWatcher : IPreprocessBuildWithReport
    {
        public int callbackOrder => int.MinValue;

        public void OnPreprocessBuild(BuildReport report)
        {
            BridgeBootstrap.RefreshState();
        }
    }
}
