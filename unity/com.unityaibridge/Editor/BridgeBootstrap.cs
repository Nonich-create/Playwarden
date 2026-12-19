#nullable enable

using System;
using System.IO;
using System.Threading;
using UnityAiBridge.Editor.Connection;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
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
        private static bool _mayRun;
        private static bool _hooked;

        /// <summary>Undoes the commands of the running bridge; null when it does not run.</summary>
        internal static OperationUndo? Undo => _host == null ? null : new OperationUndo(_host.Journal, _host.Files, AccessPolicy.Current);

        /// <summary>The record of the commands of the running bridge; null when it does not run.</summary>
        internal static CommandJournal? Journal => _host?.Journal;
        internal static ChangeFeed? Feed => _host?.Feed;

        /// <summary>The checkpoints of the project; null when the bridge does not run.</summary>
        internal static CheckpointService? Checkpoints => _host?.Checkpoints;

        /// <summary>The running bridge; null when it does not run, for example because its start failed.</summary>
        internal static BridgeHost? Host => _host;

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

            _mayRun = true;
            AgentSignals.IsStopped = () => AccessPolicy.Current.IsStopped;
            AgentSignals.ShowNoticesWith(BridgeLog.Info);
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
            TryBegin();
        }

        /// <summary>
        /// Starts the bridge when it does not run, for the Start button of the window: its first start may have failed, and the
        /// reason is in the console. Main thread.
        /// </summary>
        /// <returns>True when the bridge runs.</returns>
        internal static bool TryBegin()
        {
            if (_host != null)
            {
                return true;
            }

            if (!_mayRun || ToolRegistry.Current == null)
            {
                return false;
            }

            var file = new InstanceFile(InstanceInfo.Directory, ProjectIdentity.InstanceId);
            var data = Path.Combine(ProjectIdentity.ProjectPath, "Library", "UnityAiBridge");
            _host = TryStart(
                () => new BridgeHost(
                    ToolRegistry.Current!, AccessPolicy.Current, file, data, CompletionRunner.DefaultKey, _signalTick),
                file);
            if (_host == null)
            {
                return false;
            }

            EditorApplication.update += _host.Update;
            if (!_hooked)
            {
                _hooked = true;
                AssemblyReloadEvents.beforeAssemblyReload += () => Stop(EditorState.Reloading);
                EditorApplication.quitting += () => Stop(EditorState.ShuttingDown);
            }

            BridgeActivity.Touch();
            return true;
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
                BridgeActivity.Touch();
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
