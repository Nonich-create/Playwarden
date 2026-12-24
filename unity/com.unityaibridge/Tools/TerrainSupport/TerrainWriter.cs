#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Puts calculated heights into a terrain, a part per editor update, so that a big map does not hold the editor. Main thread only.
    /// </summary>
    /// <remarks>
    /// The user may paint the same terrain at any moment between the parts. Nothing of that is ever lost: before each part, and once more at the
    /// end, the heights are compared with what they have to be, and any difference takes the whole command back and leaves the change of the user.
    /// What the user changes outside of the written samples, such as the textures, is saved together with the command, and an undo keeps a copy.
    /// Until the end the file holds the old relief: nobody can save the half-written one.
    /// </remarks>
    internal sealed class TerrainWriter
    {
        // So many rows of the widest map take about 10 ms.
        private const int BlockRows = 64;

        private const string WhileWriting = "was writing. The command is taken back, and the change is kept; it is not saved yet.";

        private const string ChangedWhile = "The heights of the terrain were changed in the editor, such as by the user with a brush, while the command ";

        private readonly ToolContext _context;
        private readonly TerrainTarget _target;
        private readonly TerrainData _data;
        private readonly SampleRect _rect;
        private readonly float[,] _before;

        // What to write. The part that is written holds what Unity has made of it: heights are kept with 16 bits.
        private readonly float[,] _heights;
        private readonly Stopwatch _sinceBreath = Stopwatch.StartNew();
        private int _writtenRows;
        private int _dirtyCount;
        private bool _foreign;
        private bool _takenBack;
        private bool _saved;
        private bool _open;

        /// <param name="before">The heights of the samples when the calculation started, from 0 to 1.</param>
        /// <param name="heights">The new ones. The writer changes this array.</param>
        public TerrainWriter(ToolContext context, TerrainTarget target, SampleRect rect, float[,] before, float[,] heights)
        {
            _context = context;
            _target = target;
            _data = target.Data;
            _rect = rect;
            _before = before;
            _heights = heights;
        }

        /// <summary>How long the main thread works before it lets the editor run. Set only by tests; with 0 it lets go after every part.</summary>
        internal static int BudgetMs { get; set; } = 40;

        /// <summary>Called after every part with the number of rows that are written. Set only by tests.</summary>
        internal static Action<int>? Written { get; set; }

        /// <summary>Somebody else has changed something of the terrain data meanwhile, and it is saved together with the heights.</summary>
        public bool HasForeignChanges => _foreign;

        /// <summary>Saves what is not saved yet, copies the file, writes the heights and saves them. Call <see cref="TerrainTarget.RequireSame"/> right before it.</summary>
        /// <exception cref="ToolException">Somebody else has changed the heights, or the file cannot be saved. The relief is as before, with the change of the other.</exception>
        /// <exception cref="OperationCanceledException">Cancelled. The relief is as before.</exception>
        public async Task WriteAsync()
        {
            Require(_before, 0, _rect.Rows, "was calculating. Nothing was changed, and the change is kept.");
            // Also the last stroke of the user: it belongs to the state that an undo brings back.
            AssetEditTools.SavePending(_target.Path);
            Open();
            try
            {
                await BreatheAsync();
                _context.Files.Backup(_target.Path);
                foreach (var (row, rows) in Blocks(0, _rect.Rows))
                {
                    await BreatheAsync();
                    WriteBlock(row, rows);
                    Written?.Invoke(_writtenRows);
                }

                await BreatheAsync();
                NoteForeign();
                _data.SyncHeightmap();
                CountOwn();
                await BreatheAsync();
                // From here to the end without a pause: nobody can get between the last look and the file.
                NoteForeign();
                Require(_heights, 0, _rect.Rows, WhileWriting);
                if (_foreign)
                {
                    _context.Files.KeepOnUndo(_target.Path);
                }

                TerrainSaveGuard.Path = null;
                AssetEditTools.Save(_data, _target.Path);
                _saved = true;
                if (_sinceBreath.ElapsedMilliseconds >= BudgetMs)
                {
                    // The dispatcher reads the file now, which takes its time too. Nothing can fail or be cancelled any more.
                    await NextUpdate();
                }
            }
            catch (Exception e)
            {
                ToolLog.Trace($"Terrain {_target.Path}, request {_context.RequestId}: {_writtenRows} of {_rect.Rows} rows were written and are taken back: {ToolLog.Short(e.Message)}");
                TakeBack();
                throw;
            }
            finally
            {
                Close();
            }
        }

        private void Open()
        {
            _open = true;
            CountOwn();
            TerrainSaveGuard.Path = _target.Path;
            EditorApplication.LockReloadAssemblies();
            AssemblyReloadEvents.beforeAssemblyReload += OnReload;
        }

        private void Close()
        {
            if (_open)
            {
                _open = false;
                AssemblyReloadEvents.beforeAssemblyReload -= OnReload;
                TerrainSaveGuard.Path = null;
                EditorApplication.UnlockReloadAssemblies();
            }
        }

        // The lock does not stop everything, and nothing of this class lives on after a reload. The lock itself would.
        private void OnReload()
        {
            if (!_saved)
            {
                ToolLog.Trace($"Terrain {_target.Path}, request {_context.RequestId}: scripts are reloaded in the middle of the writing, {_writtenRows} rows are taken back.");
                TakeBack();
            }

            Close();
        }

        private async Task BreatheAsync()
        {
            _context.CancellationToken.ThrowIfCancellationRequested();
            if (_sinceBreath.ElapsedMilliseconds < BudgetMs)
            {
                return;
            }

            _context.ReportProgress(0.5f + 0.5f * _writtenRows / _rect.Rows, "Writing the heights");
            await NextUpdate();
            _sinceBreath.Restart();
            _context.CancellationToken.ThrowIfCancellationRequested();
            if (_takenBack || _data == null || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    "The editor has "
                    + (_data == null ? "unloaded the terrain" : EditorApplication.isPlayingOrWillChangePlaymode ? "entered Play Mode" : "begun to reload scripts")
                    + " while the heights were being written. The relief is as it was before the command.",
                    "Repeat the command when the editor is in Edit Mode with the scene of the terrain open.");
            }
        }

        // Task.Yield would not do: Unity runs what waits there several times in one update.
        internal static Task NextUpdate()
        {
            var next = new TaskCompletionSource<bool>();
            void Tick()
            {
                EditorApplication.update -= Tick;
                next.SetResult(true);
            }

            EditorApplication.update += Tick;
            return next.Task;
        }

        private void WriteBlock(int row, int rows)
        {
            NoteForeign();
            Require(_before, row, rows, WhileWriting);
            var block = new float[rows, _rect.Columns];
            Copy(_heights, row, block, 0, rows);
            _data.SetHeightsDelayLOD(_rect.Column, _rect.Row + row, block);
            Copy(Read(row, rows), 0, _heights, row, rows);
            _writtenRows = row + rows;
            CountOwn();
        }

        // Every change of a terrain, whoever makes it, adds to the count of its asset or of the textures in it.
        private void NoteForeign()
        {
            if (DirtyCount() == _dirtyCount)
            {
                return;
            }

            // A stroke of a brush may still be on the graphics card only.
            TerrainTarget.Sync(_data);
            if (!_foreign)
            {
                _foreign = true;
                ToolLog.Trace($"Terrain {_target.Path}, request {_context.RequestId}: somebody else changes the terrain data while the heights are written, {_writtenRows} rows so far.");
            }
        }

        private void CountOwn()
        {
            _dirtyCount = DirtyCount();
        }

        private int DirtyCount()
        {
            var count = EditorUtility.GetDirtyCount(_data);
            foreach (var texture in _data.alphamapTextures)
            {
                count += EditorUtility.GetDirtyCount(texture);
            }

            return count;
        }

        private void Require(float[,] expected, int row, int rows, string what)
        {
            foreach (var (first, count) in Blocks(row, rows))
            {
                var now = Read(first, count);
                for (var r = 0; r < count; r++)
                {
                    for (var c = 0; c < _rect.Columns; c++)
                    {
                        if (now[r, c] != expected[first + r, c])
                        {
                            throw new ToolException(
                                ToolErrorCodes.WrongEditorState, ChangedWhile + what, "Look at the terrain again, then repeat the command when nobody works on it.");
                        }
                    }
                }
            }
        }

        // Small arrays: a big one makes the garbage collector hold the editor.
        private static IEnumerable<(int First, int Count)> Blocks(int row, int rows)
        {
            for (var first = row; first < row + rows; first += BlockRows)
            {
                yield return (first, Math.Min(BlockRows, row + rows - first));
            }
        }

        private float[,] Read(int row, int rows)
        {
            return _data.GetHeights(_rect.Column, _rect.Row + row, _rect.Columns, rows);
        }

        // Safe to call twice. Holds the editor: it must also work right before a reload.
        private void TakeBack()
        {
            if (_takenBack)
            {
                return;
            }

            _takenBack = true;
            if (_writtenRows == 0 || _data == null)
            {
                return;
            }

            NoteForeign();
            var kept = 0;
            foreach (var (row, rows) in Blocks(0, _writtenRows))
            {
                var now = Read(row, rows);
                var isReplaced = IsReplaced(now, row);
                for (var r = 0; r < rows; r++)
                {
                    for (var c = 0; c < _rect.Columns; c++)
                    {
                        var height = now[r, c];
                        var written = _heights[row + r, c];
                        var before = _before[row + r, c];
                        if (height == written)
                        {
                            now[r, c] = before;
                            continue;
                        }

                        // Somebody else. A brush has worked on the new relief, so its stroke moves to the old one.
                        kept++;
                        if (!isReplaced)
                        {
                            now[r, c] = Mathf.Clamp01(before + height - written);
                        }
                    }
                }

                _data.SetHeightsDelayLOD(_rect.Column, _rect.Row + row, now);
            }

            _data.SyncHeightmap();
            if (!_foreign && kept == 0)
            {
                // The same as in the file. Otherwise it would pass for unsaved work of the user.
                EditorUtility.ClearDirty(_data);
            }

            ToolLog.Trace($"Terrain {_target.Path}, request {_context.RequestId}: the old heights are back in {_writtenRows} rows; {kept} samples with changes of somebody else are kept.");
        }

        // These rows were exchanged as a whole, as by an Undo of the user, which brings back all that was there before his last stroke:
        // nothing in them belongs to the command any more.
        private bool IsReplaced(float[,] now, int row)
        {
            int old = 0, ours = 0;
            for (var r = 0; r < now.GetLength(0); r++)
            {
                for (var c = 0; c < _rect.Columns; c++)
                {
                    var before = _before[row + r, c];
                    var written = _heights[row + r, c];
                    if (before != written)
                    {
                        old += now[r, c] == before ? 1 : 0;
                        ours += now[r, c] == written ? 1 : 0;
                    }
                }
            }

            return old > ours;
        }

        private static void Copy(float[,] from, int fromRow, float[,] to, int toRow, int rows)
        {
            var columns = from.GetLength(1);
            Buffer.BlockCopy(from, fromRow * columns * sizeof(float), to, toRow * columns * sizeof(float), rows * columns * sizeof(float));
        }
    }

    /// <summary>Keeps Unity from saving a terrain whose heights are half written, for example when the user saves the project at that moment.</summary>
    internal sealed class TerrainSaveGuard : AssetModificationProcessor
    {
        /// <summary>The asset that must not be saved now; null when there is none.</summary>
        public static string? Path { get; set; }

        private static string[] OnWillSaveAssets(string[] paths)
        {
            if (Path == null || !paths.Contains(Path))
            {
                return paths;
            }

            ToolLog.Trace($"Terrain {Path} is not saved now: its heights are being written. The command saves it at its end.");
            return paths.Where(p => p != Path).ToArray();
        }
    }
}
