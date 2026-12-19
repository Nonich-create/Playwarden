#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UnityAiBridge.Editor.History
{
    /// <summary>A checkpoint as the agent sees it.</summary>
    internal sealed class CheckpointSummary
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>UTC.</summary>
        public DateTime Created { get; set; }

        /// <summary>True when the bridge has made it itself before a restore; left out otherwise.</summary>
        public bool? Automatic { get; set; }

        public int Files { get; set; }

        /// <summary>The size of these files. Equal contents are stored once, see the size of the store.</summary>
        public long Bytes { get; set; }

        public string UnityVersion { get; set; } = "";

        public static CheckpointSummary Of(CheckpointInfo info)
        {
            return new CheckpointSummary
            {
                Id = info.Id,
                Name = info.Name,
                Created = info.Created,
                Automatic = info.Automatic ? true : (bool?)null,
                Files = info.FileCount,
                Bytes = info.Bytes,
                UnityVersion = info.UnityVersion
            };
        }
    }

    internal sealed class CreatedCheckpoint
    {
        public CheckpointSummary Checkpoint { get; set; } = new CheckpointSummary();

        /// <summary>How much this checkpoint has added to the store.</summary>
        public long AddedBytes { get; set; }

        /// <summary>Scenes and assets with unsaved changes that were saved first.</summary>
        public List<string>? Saved { get; set; }

        /// <summary>Links and folders that the checkpoint does not have and a restore will not touch.</summary>
        public List<string>? NotIncluded { get; set; }

        /// <summary>The oldest checkpoints, which were deleted to make place.</summary>
        public List<CheckpointSummary>? Removed { get; set; }
    }

    internal sealed class CheckpointList
    {
        /// <summary>The newest first.</summary>
        public List<CheckpointSummary> Checkpoints { get; set; } = new List<CheckpointSummary>();

        /// <summary>What all of them take on the disk.</summary>
        public long StoreBytes { get; set; }

        /// <summary>The ids of those whose list of files cannot be read.</summary>
        public List<string>? Damaged { get; set; }

        public UnfinishedRestore? UnfinishedRestore { get; set; }
    }

    /// <summary>A restore that is going on, or that has stopped half-way.</summary>
    internal sealed class UnfinishedRestore
    {
        public string Checkpoint { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>The checkpoint with the state from before the restore.</summary>
        public string AutomaticCheckpoint { get; set; } = "";

        /// <summary>UTC.</summary>
        public DateTime Started { get; set; }

        public string Note { get; set; } = "";
    }

    internal sealed class RestoredCheckpoint
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        /// <summary>
        /// The last whole state from before the restore: after restores that have stopped half-way, the one from before the first of them. Null when
        /// there was nothing to change, or when this is the state that was restored.
        /// </summary>
        public string? AutomaticCheckpoint { get; set; }

        /// <summary>
        /// Set when a restore before this one had stopped half-way: the files as that one had left them, with what was done since.
        /// </summary>
        public string? HalfRestoredCheckpoint { get; set; }

        /// <summary>Files that did not exist and are back.</summary>
        public int CreatedFiles { get; set; }

        /// <summary>Files that have their old content back.</summary>
        public int ChangedFiles { get; set; }

        /// <summary>Files that had appeared after the checkpoint.</summary>
        public int DeletedFiles { get; set; }

        /// <summary>Scenes and assets with unsaved changes that were saved into the automatic checkpoint first.</summary>
        public List<string>? Saved { get; set; }

        /// <summary>The scenes that are open now.</summary>
        public List<string> OpenScenes { get; set; } = new List<string>();

        public List<CheckpointSummary>? Removed { get; set; }

        public List<string>? Notes { get; set; }
    }

    /// <summary>What a restore keeps while Unity compiles the restored scripts and reloads the domain.</summary>
    internal sealed class RestoreProgress
    {
        public RestoredCheckpoint Result { get; set; } = new RestoredCheckpoint();

        /// <summary>The scenes that were open before the restore.</summary>
        public List<CheckpointScene> Scenes { get; set; } = new List<CheckpointScene>();

        /// <summary>The scenes of the checkpoint, for when none of the others is left.</summary>
        public List<CheckpointScene> CheckpointScenes { get; set; } = new List<CheckpointScene>();

        public bool MayCompile { get; set; }

        public bool HasPackages { get; set; }

        /// <summary>Set when the files are a mixture of two states.</summary>
        public string? Failure { get; set; }
    }

    /// <summary>
    /// Checkpoints of the open project: what has to happen in the editor around the copying of files. Unsaved work is saved into the files
    /// before they are copied, or the call is refused; nothing here makes Unity ask the user. Main thread only.
    /// </summary>
    internal sealed class CheckpointService
    {
        public const int MaxNameLength = 100;

        private const int MaxListed = 5;
        private const int MaxReported = 1000;

        // The editor stands still. After this time the user sees why.
        private const int ShowProgressMs = 1000;

        private const string BridgeNote = "The bridge itself stays the version that it is: its entries in Packages/manifest.json and packages-lock.json are the present ones.";

        private static readonly string[] CodeExtensions = { ".cs", ".dll", ".asmdef", ".asmref", ".rsp" };

        private readonly CheckpointStore _store;
        private readonly CommandJournal _journal;

        // For the window, which asks often: the note about a restore is read again only when it has changed.
        private RestoreState? _noted;
        private int _notedVersion = -1;

        public CheckpointService(CheckpointStore store, CommandJournal journal)
        {
            _store = store;
            _journal = journal;
        }

        /// <summary>Another one whenever <see cref="List"/> would give something else.</summary>
        public int Version => _store.Version;

        /// <summary>Whether Unity compiles or imports. Replaced by tests: there a compilation may wait until the last of them has ended.</summary>
        internal Func<bool> IsBusy { get; set; } = () => EditorApplication.isCompiling || EditorApplication.isUpdating;

        /// <summary>The version that counts as the one of this editor. Set only by tests.</summary>
        internal string UnityVersion { get; set; } = Application.unityVersion;

        /// <summary>Makes Unity look at the list of packages again. Replaced by tests.</summary>
        internal Action ResolvePackages { get; set; } = Client.Resolve;

        /// <summary>
        /// The folder of the bridge when it is a part of the project. A restore would replace the code that is doing it, perhaps with code
        /// that cannot finish it, so the bridge is neither copied nor restored.
        /// </summary>
        public static IReadOnlyList<string> FindBridgeFolder()
        {
            var package = PackageInfo.FindForAssembly(typeof(CheckpointService).Assembly);
            return package == null ? Array.Empty<string>() : RelativeFolder(ProjectIdentity.ProjectPath, package.resolvedPath);
        }

        internal static IReadOnlyList<string> RelativeFolder(string project, string folder)
        {
            // Mono keeps the slashes that a path came with.
            var root = Path.GetFullPath(project).Replace('\\', '/').TrimEnd('/') + "/";
            var full = Path.GetFullPath(folder).Replace('\\', '/');
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? new[] { full.Substring(root.Length).TrimEnd('/') }
                : Array.Empty<string>();
        }

        /// <exception cref="ToolException">No checkpoint was made.</exception>
        public CreatedCheckpoint Create(string name, ToolContext context)
        {
            var title = (name ?? "").Trim();
            if (title.Length == 0 || title.Length > MaxNameLength || title.Any(char.IsControl))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'name' must be one line of 1 to {MaxNameLength} characters.", "Say what the state is, such as 'before the new enemies'.");
            }

            const string Outcome = "No checkpoint was made.";
            var unfinished = RequireNoRestore(Outcome);
            var saved = SaveWork("a checkpoint is made of the files, which do not have them", Outcome);
            using var progress = new Progress(context);
            var checkpoint = Describe(title, false, context);
            var added = Copy(checkpoint, progress, context, Outcome, saved);
            var removed = Prune(checkpoint.Id, unfinished?.Automatic ?? "", unfinished?.HalfRestored ?? "");
            var missing = checkpoint.Links.Concat(checkpoint.Excluded).ToList();
            return new CreatedCheckpoint
            {
                Checkpoint = CheckpointSummary.Of(checkpoint),
                AddedBytes = added,
                Saved = NullIfEmpty(saved),
                NotIncluded = NullIfEmpty(missing),
                Removed = NullIfEmpty(removed)
            };
        }

        // An agent that makes many checkpoints must not push out the one from before its work: the oldest of this run of the editor stays.
        private List<CheckpointSummary> Prune(params string[] keep)
        {
            var first = _store.List(out _).LastOrDefault(c => c.Session == EditorSession.Id)?.Id ?? "";
            var removed = _store.Prune(keep.Append(first).ToList()).Select(CheckpointSummary.Of).ToList();
            if (removed.Count > 0)
            {
                BridgeLog.Notice($"Only {CheckpointStore.MaxKept} checkpoints are kept, so the oldest ones were deleted: "
                                + string.Join(", ", removed.Select(c => $"'{c.Name}' of {c.Created.ToLocalTime():g} ({c.Id})")) + ".");
            }

            return removed;
        }

        public CheckpointList List()
        {
            var infos = _store.List(out var damaged);
            var state = Look(out var running);
            return new CheckpointList
            {
                Checkpoints = infos.Select(CheckpointSummary.Of).ToList(),
                StoreBytes = _store.StoredBytes(),
                Damaged = NullIfEmpty(damaged),
                UnfinishedRestore = state == null ? null : new UnfinishedRestore
                {
                    Checkpoint = state.Checkpoint,
                    Name = state.Name,
                    AutomaticCheckpoint = state.Automatic,
                    Started = state.Started,
                    Note = running
                        ? "It is going on: wait for it with get_operation."
                        : "It stopped half-way, so some files are restored and some are not. Ask the user, then call restore_checkpoint with the "
                          + "automatic checkpoint to get the state from before it back, or with this checkpoint to finish it."
                }
            };
        }

        /// <summary>The restore that has stopped half-way and is not going on, for the window; null when there is none. Cheap, may be called often.</summary>
        public RestoreState? FindStopped()
        {
            if (_notedVersion != _store.Version)
            {
                _notedVersion = _store.Version;
                _noted = _store.ReadState();
            }

            return _noted?.Phase == RestorePhase.Changing && !IsRunning(_noted) ? _noted : null;
        }

        /// <returns>How many bytes are free now.</returns>
        /// <exception cref="ToolException">It was not deleted.</exception>
        public long Delete(string id)
        {
            const string Outcome = "Nothing was deleted.";
            var unfinished = RequireNoRestore(Outcome);
            RequireExists(id, Outcome);
            // Without the way back there is nothing left to offer. First the note, so that it never leads to a checkpoint that is gone.
            var forget = unfinished?.Automatic == id;
            if (forget && !_store.ClearState())
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The checkpoint '{id}' belongs to a restore that is not finished, and the note about it could not be deleted. {Outcome}");
            }

            try
            {
                var freed = _store.Delete(id);
                if (forget)
                {
                    BridgeLog.Trace($"The unfinished restore of checkpoint {unfinished!.Checkpoint} is forgotten together with its automatic checkpoint {id}.");
                }

                return freed;
            }
            catch (IOException e)
            {
                if (forget)
                {
                    TryWriteState(unfinished!);
                }

                throw new ToolException(ToolErrorCodes.ToolFailed, $"The checkpoint '{id}' could not be deleted: {e.Message}");
            }
        }

        /// <summary>Replaces the files. What has to wait for the compilation is done by <see cref="Finish"/>.</summary>
        /// <param name="progress">What to pass to it; null when there was nothing to change.</param>
        /// <exception cref="ToolException">The files are as they were, apart from the unsaved work that was saved into them.</exception>
        public RestoredCheckpoint Restore(string id, ToolContext context, out RestoreProgress? progress)
        {
            const string Outcome = "No file was restored or deleted.";
            progress = null;
            var unfinished = RequireNoRestore(Outcome);
            RequireExists(id, Outcome);
            RequireIdle(context.RequestId, Outcome);
            var target = ReadTarget(id, Outcome);

            var saved = SaveWork("they would be lost", Outcome);
            using var show = new Progress(context);
            // The state from before the first restore that has stopped half-way is worth more than a copy of what that one has left.
            string? good = null;
            if (unfinished != null)
            {
                _store.RemoveLeftovers();
                good = _store.IsSound(unfinished.Automatic, show.Report, context.CancellationToken) ? unfinished.Automatic : null;
            }

            // As a whole and on the disk before the first file is changed: without another one it is the only way back.
            var before = Describe(
                unfinished != null ? $"Half-restored files, before the restore of '{target.Name}'" : $"Before the restore of '{target.Name}'", true, context);
            Copy(before, show, context, Outcome, saved);
            var wayBack = good ?? before.Id;
            var result = new RestoredCheckpoint
            {
                Id = target.Id, Name = target.Name, AutomaticCheckpoint = wayBack, HalfRestoredCheckpoint = good != null ? before.Id : null,
                Saved = NullIfEmpty(saved)
            };
            var lost = unfinished != null && good == null
                ? $"The automatic checkpoint {unfinished.Automatic} of the restore that had stopped half-way is gone or damaged: {before.Id} has the files as that one had left them."
                : null;

            RestorePlan plan;
            List<string> left;
            List<CheckpointScene> scenes;
            var bridgeKept = false;
            try
            {
                bridgeKept = KeepBridge(before, target);
                plan = CheckpointStore.Compare(before, target);
                if (plan.IsEmpty)
                {
                    if (_store.ClearState())
                    {
                        TryDiscard(before.Id);
                    }

                    // Somebody has finished the last restore by hand: the way back from it is still of use.
                    result.AutomaticCheckpoint = good == target.Id ? null : good;
                    result.HalfRestoredCheckpoint = null;
                    result.OpenScenes = OpenPaths();
                    result.Notes = new List<string> { "The files of the project are already those of the checkpoint. Nothing was changed, and the open scenes stay as they are." };
                    if (bridgeKept)
                    {
                        result.Notes.Add(BridgeNote);
                    }

                    return result;
                }

                RequireFreePlaces(before, target, Outcome);
                OpenUiDocuments.RequireClosed(plan.Delete.Select(f => f.Path), Outcome);
                _store.Check(plan, show.Report, context.CancellationToken);
                context.CancellationToken.ThrowIfCancellationRequested();

                _store.WriteState(new RestoreState
                {
                    Checkpoint = target.Id,
                    Name = target.Name,
                    Automatic = wayBack,
                    HalfRestored = result.HalfRestoredCheckpoint,
                    RequestId = context.RequestId,
                    Started = DateTime.UtcNow,
                    Phase = RestorePhase.Changing
                });

                // Unity asks the user in a modal window when the file of an open scene changes.
                scenes = DescribeScenes();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                try
                {
                    left = _store.Apply(plan, show.Report);
                }
                catch (IOException)
                {
                    AssetDatabase.Refresh();
                    Open(scenes, new List<string>());
                    throw;
                }
            }
            catch (HalfRestoredException e)
            {
                _journal.EndUndo(context.RequestId);
                BridgeLog.Error($"The restore of checkpoint {target.Id} '{target.Name}' stopped half-way, request {context.RequestId}. "
                                + $"The state from before it is checkpoint {wayBack}."
                                + (good != null ? $" Checkpoint {before.Id} has only what the restore before this one had left." : lost != null ? " " + lost : ""), e);
                AssetDatabase.Refresh();
                progress = new RestoreProgress
                {
                    Failure = $"The restore stopped half-way: {e.Message}. Some files are those of the checkpoint '{target.Name}', and some are not. "
                              + $"No scene of the project is open. {TellWayBack(result)}"
                              + (lost != null ? " " + lost : "")
                };
                progress.Result = result;
                return result;
            }
            catch (Exception e)
            {
                // The project is as it was, so this copy of it is of no use, and it would push out an older checkpoint. It goes only when nothing
                // leads to it any more.
                if (unfinished != null ? TryWriteState(unfinished) : _store.ClearState())
                {
                    TryDiscard(before.Id);
                }
                else
                {
                    BridgeLog.Error($"The restore of checkpoint {target.Id} '{target.Name}' was taken back as a whole, but the note about it could not be changed. "
                                    + $"The bridge may tell later that it stopped half-way: the project is as it was before, and checkpoint {before.Id} is kept.");
                }

                if (e is IOException)
                {
                    BridgeLog.Trace($"Checkpoint {target.Id} '{target.Name}' is not restored, request {context.RequestId}: {e.Message}");
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed, $"The checkpoint '{target.Name}' was not restored: {e.Message}. {Outcome}{Tell(saved)}",
                        "Remove the cause and call again. Another program, version control or the editor itself may hold a file, such as a loaded plugin.");
                }

                throw;
            }

            _journal.EndUndo(context.RequestId);
            // The steps of Unity itself lead to objects of the old state too.
            Undo.ClearAll();
            // A note that tells more than the disk has would hide a half restore after a loss of power.
            if (_store.Flush(plan, show.Report))
            {
                MarkImporting();
            }

            result.CreatedFiles = plan.Write.Count(f => !plan.Present.ContainsKey(f.Path));
            result.ChangedFiles = plan.Write.Count - result.CreatedFiles;
            result.DeletedFiles = plan.Delete.Count;
            result.Notes = DescribeLeft(left, before, target);
            if (lost != null)
            {
                result.Notes.Add(lost);
            }

            if (good == target.Id)
            {
                result.AutomaticCheckpoint = null;
            }

            if (bridgeKept)
            {
                result.Notes.Add(BridgeNote);
            }
            ReportChanges(plan, context);
            BridgeLog.Trace($"Checkpoint {target.Id} '{target.Name}' is restored, request {context.RequestId}: {result.CreatedFiles} files created, "
                            + $"{result.ChangedFiles} changed, {result.DeletedFiles} deleted. {TellWayBack(result)}"
                            + (good != null ? $" Checkpoint {before.Id} has what the restore before this one had left." : ""));

            show.Report(1, "Importing the restored files.");
            var paths = plan.Write.Concat(plan.Delete).Select(f => f.Path).Concat(plan.CreateFolders).Concat(plan.DeleteFolders).ToList();
            progress = new RestoreProgress
            {
                Result = result,
                Scenes = scenes,
                CheckpointScenes = target.Scenes,
                HasPackages = paths.Any(p => p.StartsWith("Packages/", StringComparison.Ordinal)),
                // The settings have the defines of the compiler.
                MayCompile = paths.Any(p => !p.StartsWith("Assets/", StringComparison.Ordinal) || CodeExtensions.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            };
            AssetDatabase.Refresh();
            if (progress.HasPackages)
            {
                // Unity does not look at the manifest by itself before the window of the editor gets the focus.
                ResolvePackages();
            }

            return result;
        }

        /// <summary>Opens the scenes when the restored scripts are loaded: with the old classes Unity would drop values that only the new ones have.</summary>
        public RestoredCheckpoint Finish(RestoreProgress progress)
        {
            var result = progress.Result;
            var notes = result.Notes ?? new List<string>();
            if (EditorUtility.scriptCompilationFailed)
            {
                notes.Add("The scripts do not compile now: see get_compilation_status. The editor works with the code from before the restore, "
                          + "so do not save the scenes until it compiles.");
            }

            if (!IsPlaceholder())
            {
                notes.Add($"Other scenes were opened or changed while Unity imported the files, so these were not opened: {Shorten(progress.Scenes.Select(s => s.Path).ToList())}. "
                          + "Use open_scene.");
            }
            else
            {
                var exist = ScenesToOpen(progress);
                var gone = progress.Scenes.Where(s => !Exists(s)).Select(s => s.Path).ToList();
                if (gone.Count > 0)
                {
                    notes.Add($"These scenes were open before and do not exist in the checkpoint: {Shorten(gone)}."
                              + (exist.Count > 0 ? "" : " An empty scene is open."));
                }

                Open(exist, notes);
            }

            result.OpenScenes = OpenPaths();
            result.Notes = NullIfEmpty(notes);
            _store.ClearState();
            result.Removed = NullIfEmpty(Prune(result.Id, result.AutomaticCheckpoint ?? "", result.HalfRestoredCheckpoint ?? ""));
            return result;
        }

        /// <summary>Which checkpoint has the state from before the restore, a sentence.</summary>
        public static string TellWayBack(RestoredCheckpoint result)
        {
            return result.AutomaticCheckpoint != null
                ? $"The state from before the restore is the automatic checkpoint '{result.AutomaticCheckpoint}'."
                : "This is the state from before the restore that had stopped half-way.";
        }

        private static List<CheckpointScene> ScenesToOpen(RestoreProgress progress)
        {
            var exist = progress.Scenes.Where(Exists).ToList();
            return exist.Count > 0 ? exist : progress.CheckpointScenes.Where(Exists).ToList();
        }

        /// <summary>Nobody will call <see cref="Finish"/>. The files are restored, and only the scenes may have to stay closed.</summary>
        /// <param name="progress">What <see cref="Restore"/> gave.</param>
        /// <param name="loaded">The restored scripts are loaded, or there were none.</param>
        /// <returns>What became of the scenes, a sentence. The user is told too when they are not open.</returns>
        public string Abandon(RestoreProgress progress, bool loaded)
        {
            _store.ClearState();
            var scenes = ScenesToOpen(progress);
            if (scenes.Count == 0)
            {
                return "No scene was open before that still exists.";
            }

            if (!IsPlaceholder())
            {
                return "The open scenes stay as they are.";
            }

            var paths = string.Join(", ", scenes.Select(s => s.Path));
            var failures = new List<string>();
            if (loaded && !IsBusy() && !EditorUtility.scriptCompilationFailed)
            {
                Open(scenes, failures);
                if (failures.Count == 0)
                {
                    return $"The scenes are open again: {paths}.";
                }
            }

            BridgeLog.Notice($"The restore of checkpoint '{progress.Result.Name}' was stopped while Unity imported and compiled the files. All files are those of the checkpoint, "
                            + $"but an empty scene is open. When the compilation has ended, open these scenes: {paths}. "
                            + TellWayBack(progress.Result));
            return failures.Count > 0 ? string.Join(" ", failures) : $"An empty scene is open: open these with open_scene when the compilation has ended: {paths}.";
        }

        /// <summary>Tells the user about a restore that the editor did not survive. Call when the bridge starts.</summary>
        public void ReportUnfinished()
        {
            var state = Look(out var running);
            if (state == null || running)
            {
                return;
            }

            // Once for each start of the editor, not after every reload.
            var key = "UnityAiBridge.unfinishedRestore." + state.RequestId;
            if (!SessionState.GetBool(key, false))
            {
                SessionState.SetBool(key, true);
                BridgeLog.Error($"The restore of checkpoint {state.Checkpoint} '{state.Name}' stopped half-way, so some files of the project are restored and some are not. "
                                + $"Restore checkpoint {state.Automatic} to get the state from before it back, or {state.Checkpoint} to finish it.");
            }
        }

        // ----- checks -----

        // The restore that is not finished; "running" tells whether a command is still at it.
        private RestoreState? Look(out bool running)
        {
            running = false;
            var state = _store.ReadState();
            if (state == null)
            {
                return null;
            }

            running = IsRunning(state);
            if (running || state.Phase == RestorePhase.Changing)
            {
                return state;
            }

            // The editor was closed or the operation was dropped after all files were in their places.
            BridgeLog.Trace($"The restore of checkpoint {state.Checkpoint}, request {state.RequestId}, has restored all files and did not open the scenes. "
                            + $"The state from before it is checkpoint {state.Automatic}.");
            _store.ClearState();
            return null;
        }

        private bool IsRunning(RestoreState state)
        {
            return _journal.TryGet(state.RequestId, out var entry) && !entry.IsFinished;
        }

        private RestoreState? RequireNoRestore(string outcome)
        {
            var state = Look(out var running);
            return !running ? state : throw new ToolException(
                ToolErrorCodes.WrongEditorState,
                $"The checkpoint '{state!.Name}' is still being restored, request {state.RequestId}. {outcome}",
                "Wait for it with get_operation.");
        }

        private void RequireExists(string id, string outcome)
        {
            if (!_store.Exists(id ?? ""))
            {
                throw new ToolException(ToolErrorCodes.ObjectNotFound, $"There is no checkpoint '{id}'. {outcome}", "list_checkpoints gives the ids. The oldest ones are deleted.");
            }
        }

        private void RequireIdle(string requestId, string outcome)
        {
            if (IsBusy() || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, $"The editor is compiling, importing or changing to Play Mode. {outcome}", "Check get_editor_status and call again when it is Ready.");
            }

            var other = _journal.Entries.FirstOrDefault(e => !e.IsFinished && e.RequestId != requestId);
            if (other != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{other.Tool}' is not finished, request {other.RequestId}, and may depend on the present files. {outcome}",
                    "Wait for it with get_operation, or stop it with cancel_operation.");
            }
        }

        private Checkpoint ReadTarget(string id, string outcome)
        {
            Checkpoint target;
            try
            {
                target = _store.Read(id);
            }
            catch (IOException e)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"The checkpoint '{id}' is damaged: {e.Message} {outcome}", "Choose another one from list_checkpoints.");
            }

            return target.UnityVersion == UnityVersion ? target : throw new ToolException(
                ToolErrorCodes.WrongEditorState,
                $"The checkpoint '{target.Name}' was made with Unity {target.UnityVersion}, and this is Unity {UnityVersion}: the files of one version may not work in another. {outcome}",
                $"Only the user can open the project with Unity {target.UnityVersion}; the checkpoint can be restored there.");
        }

        private static void RequireFreePlaces(Checkpoint before, Checkpoint target, string outcome)
        {
            var behind = target.Files.Select(f => f.Path).Concat(target.Folders).FirstOrDefault(p => CheckpointStore.IsInside(p, before.Links));
            if (behind != null)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"'{behind}' of the checkpoint is now a link to another place, or is behind one, and files there must not be changed. {outcome}",
                    "Ask the user to remove the link.");
            }
        }

        // Gives the checkpoint the present entries of the bridge. True when they were others.
        private bool KeepBridge(Checkpoint before, Checkpoint target)
        {
            var kept = false;
            foreach (var path in new[] { BridgePackage.Manifest, BridgePackage.Lock })
            {
                var present = before.Files.Find(f => f.Path == path);
                var index = target.Files.FindIndex(f => f.Path == path);
                if (present == null || (index >= 0 && target.Files[index].Hash == present.Hash))
                {
                    continue;
                }

                string? text;
                var old = index >= 0 ? _store.ReadText(target.Files[index]) : null;
                var now = _store.ReadText(present);
                try
                {
                    text = BridgePackage.Keep(old, now);
                }
                catch (JsonException e)
                {
                    throw new IOException($"{path} of the project or of the checkpoint is not valid JSON, so nobody knows which version of the bridge itself would be loaded: {e.Message}", e);
                }

                if (text == old)
                {
                    continue;
                }

                kept = true;
                var file = text == now ? present : _store.StoreText(path, text!);
                if (index >= 0)
                {
                    target.Files[index] = file;
                }
                else
                {
                    target.Files.Add(file);
                }
            }

            return kept;
        }

        // ----- unsaved work -----

        // Everything is checked before the first save, so that a refused call has changed nothing.
        private static List<string> SaveWork(string reason, string outcome)
        {
            PrefabMode.RequireSaved(reason);
            OpenUiDocuments.RequireSaved(new[] { "Assets", "Packages" }, reason, outcome);

            var scenes = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (NeedsSave(scene))
                {
                    RequireCanSave(scene, outcome);
                    scenes.Add(scene);
                }
            }

            var assets = UnsavedAssets.Find(IsInProject);
            var locked = assets.SelectMany(a => new[] { a, a + ".meta" }).Where(IsReadOnly).ToList();
            if (locked.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"These assets have unsaved changes, and their files are read-only on the disk: {Shorten(locked)}. {outcome}",
                    "A version control system may lock them until they are checked out. Ask the user.");
            }

            var saved = new List<string>();
            foreach (var scene in scenes)
            {
                if (!EditorSceneManager.SaveScene(scene))
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed, $"Unity could not save the scene '{scene.path}'. {outcome}{Tell(saved)}", "The reason is in the Unity console.");
                }

                saved.Add(scene.path);
            }

            // Also the settings of the project, which are not assets.
            AssetDatabase.SaveAssets();
            assets.ForEach(a => AssetDatabase.WriteImportSettingsIfDirty(a));
            var unsaved = UnsavedAssets.Find(IsInProject);
            saved.AddRange(assets.Except(unsaved));
            if (unsaved.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"These assets have unsaved changes, and Unity did not save them: {Shorten(unsaved)}. {outcome}{Tell(saved)}",
                    "Version control or a script of the project may have refused the save; the reason may be in the Unity console. "
                    + "Ask the user to save or to discard these changes.");
            }

            if (saved.Count > 0)
            {
                BridgeLog.Trace($"Unsaved changes are saved before a checkpoint: {string.Join(", ", saved)}.");
            }

            return saved;
        }

        private static bool NeedsSave(Scene scene)
        {
            // An empty scene without a file has nothing that could be lost.
            return scene.path.Length == 0 ? scene.isDirty || scene.rootCount > 0
                : scene.isLoaded && (scene.isDirty || !File.Exists(Path.GetFullPath(scene.path)));
        }

        private static void RequireCanSave(Scene scene, string outcome)
        {
            if (scene.path.Length == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The open scene '{(scene.name.Length > 0 ? scene.name : "Untitled")}' has never been saved, so there is no file to copy. {outcome}",
                    "Call save_scene with a path first, or open another scene with open_scene.");
            }

            var problem = !IsInProject(scene.path) ? "it is in a package that is installed from another place"
                : !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(scene.path))!) ? "its folder is gone"
                : IsReadOnly(scene.path) ? "its file is read-only on the disk, version control may have locked it"
                : null;
            if (problem != null)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The scene '{scene.path}' has unsaved changes and cannot be saved to its file: {problem}. {outcome}",
                    "Ask the user, or call save_scene with another path.");
            }
        }

        private static bool IsInProject(string path)
        {
            return path.StartsWith("Assets/", StringComparison.Ordinal)
                   || (path.StartsWith("Packages/", StringComparison.Ordinal) && PackageInfo.FindForAssetPath(path)?.source == PackageSource.Embedded);
        }

        private static bool IsReadOnly(string path)
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReadOnly) != 0;
        }

        private static string Tell(List<string> saved)
        {
            return saved.Count == 0 ? "" : $" Unsaved changes of {Shorten(saved)} were saved before that and stay so.";
        }

        // ----- scenes -----

        private static List<CheckpointScene> DescribeScenes()
        {
            return EditorSceneManager.GetSceneManagerSetup().Where(s => !string.IsNullOrEmpty(s.path))
                .Select(s => new CheckpointScene { Path = s.path, Loaded = s.isLoaded, Active = s.isActive }).ToList();
        }

        private static List<string> OpenPaths()
        {
            return DescribeScenes().Select(s => s.Path).ToList();
        }

        private static bool Exists(CheckpointScene scene)
        {
            return File.Exists(Path.GetFullPath(scene.Path));
        }

        // What Restore has opened, as it was then.
        private static bool IsPlaceholder()
        {
            var scene = SceneManager.GetActiveScene();
            return SceneManager.sceneCount == 1 && scene.path.Length == 0 && !scene.isDirty && scene.rootCount == 0
                   && !EditorApplication.isPlayingOrWillChangePlaymode;
        }

        private static void Open(List<CheckpointScene> scenes, List<string> notes)
        {
            if (scenes.Count == 0)
            {
                return;
            }

            // Unity needs exactly one active scene, and a loaded one.
            var active = scenes.FindIndex(s => s.Active && s.Loaded);
            active = active >= 0 ? active : Math.Max(0, scenes.FindIndex(s => s.Loaded));
            try
            {
                EditorSceneManager.RestoreSceneManagerSetup(scenes.Select((s, i) => new SceneSetup
                {
                    path = s.Path, isLoaded = s.Loaded || i == active, isActive = i == active
                }).ToArray());
            }
            catch (Exception e)
            {
                // The files are restored whatever Unity thinks of the scenes.
                var paths = string.Join(", ", scenes.Select(s => s.Path));
                BridgeLog.Error($"These scenes were not opened after a restore: {paths}.", e);
                notes.Add($"Unity could not open the scenes {paths}: {e.Message}");
            }
        }

        // ----- the rest -----

        private Checkpoint Describe(string name, bool automatic, ToolContext context)
        {
            return new Checkpoint
            {
                Name = name,
                Automatic = automatic,
                UnityVersion = UnityVersion,
                RequestId = context.RequestId,
                Sequence = _journal.TryGet(context.RequestId, out var entry) ? entry.Sequence : null,
                Session = EditorSession.Id,
                Scenes = DescribeScenes()
            };
        }

        private long Copy(Checkpoint checkpoint, Progress progress, ToolContext context, string outcome, List<string> saved)
        {
            try
            {
                return _store.Create(checkpoint, progress.Report, context.CancellationToken);
            }
            catch (IOException e)
            {
                BridgeLog.Trace($"The checkpoint '{checkpoint.Name}' is not made, request {context.RequestId}: {e.Message}");
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The files of the project could not be copied: {e.Message}. {outcome}{Tell(saved)}",
                    "Remove the cause and call again. delete_checkpoint frees space.");
            }
        }

        private void TryDiscard(string id)
        {
            try
            {
                _store.Delete(id);
            }
            catch (IOException e)
            {
                BridgeLog.Trace($"The automatic checkpoint {id} is not needed and is not deleted: {e.Message}");
            }
        }

        private void MarkImporting()
        {
            var state = _store.ReadState();
            if (state == null)
            {
                return;
            }

            // Without it the restore would count as half done after a crash. Doing it again does no harm.
            state.Phase = RestorePhase.Importing;
            TryWriteState(state);
        }

        private bool TryWriteState(RestoreState state)
        {
            try
            {
                _store.WriteState(state);
                return true;
            }
            catch (IOException e)
            {
                BridgeLog.Trace($"The state of the restore of checkpoint {state.Checkpoint} is not written: {e.Message}");
                return false;
            }
        }

        private static List<string> DescribeLeft(List<string> left, Checkpoint before, Checkpoint target)
        {
            var notes = new List<string>();
            if (left.Count > 0)
            {
                notes.Add($"These folders are not in the checkpoint and stay, because something in them is in no checkpoint or is in use: {Shorten(left)}.");
            }

            var links = target.Links.Union(before.Links).ToList();
            if (links.Count > 0)
            {
                notes.Add($"Links to other places are not a part of checkpoints and were not touched: {Shorten(links)}.");
            }

            var bridge = target.Excluded.Union(before.Excluded).ToList();
            if (bridge.Count > 0)
            {
                notes.Add($"The package of the bridge itself is never restored: {Shorten(bridge)} is as it was.");
            }

            return notes;
        }

        private static void ReportChanges(RestorePlan plan, ToolContext context)
        {
            // The history lists only some of them, and counts the rest.
            foreach (var file in plan.Delete.Take(MaxReported))
            {
                context.ReportChange(file.Path, "present", null);
            }

            foreach (var file in plan.Write.Take(MaxReported))
            {
                context.ReportChange(file.Path, plan.Present.ContainsKey(file.Path) ? "changed" : null, "as in the checkpoint");
            }
        }

        private static List<T>? NullIfEmpty<T>(List<T> list)
        {
            return list.Count > 0 ? list : null;
        }

        private static string Shorten(List<string> list)
        {
            return string.Join(", ", list.Take(MaxListed)) + (list.Count > MaxListed ? $" and {list.Count - MaxListed} more" : "");
        }

        /// <summary>Tells the agent, and after a while the user, what the editor is busy with.</summary>
        private sealed class Progress : IDisposable
        {
            private readonly ToolContext _context;
            private readonly Stopwatch _watch = Stopwatch.StartNew();
            private bool _shown;

            public Progress(ToolContext context)
            {
                _context = context;
            }

            public void Report(float value, string text)
            {
                _context.ReportProgress(value, text);
                if (!Application.isBatchMode && _watch.ElapsedMilliseconds > ShowProgressMs)
                {
                    _shown = true;
                    EditorUtility.DisplayProgressBar("AI Bridge", text, value);
                }
            }

            public void Dispose()
            {
                if (_shown)
                {
                    EditorUtility.ClearProgressBar();
                }
            }
        }
    }
}
