#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>One step that Undo can revert.</summary>
    internal sealed class UndoStep
    {
        public UndoStep(int group, string name)
        {
            Group = group;
            Name = name;
        }

        /// <summary>The number that <see cref="Undo.GetCurrentGroup"/> had when the step was recorded.</summary>
        public int Group { get; }

        public string Name { get; }
    }

    /// <summary>
    /// What is on the Undo stack. Unity shows it in the window Undo History and has no public API for it.
    /// Main thread only.
    /// </summary>
    internal static class UndoStack
    {
        private const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private delegate void ReadRecords(List<string> records, out int cursor);

        private delegate void ReadSteps(List<string> steps, out int cursor, bool serialized);

        private static readonly ReadRecords? Records = Find<ReadRecords>("GetRecords");
        private static readonly ReadSteps? Names = Find<ReadSteps>("GetUndoList");
        private static readonly Func<int, int>? GroupOf = Find<Func<int, int>>("GetGroupFromStack");

        /// <summary>The steps that can be undone, the oldest first. Those that can only be redone are not among them.</summary>
        /// <returns>Null when this version of Unity does not tell.</returns>
        public static IReadOnlyList<UndoStep>? Read()
        {
            if (Records == null || Names == null || GroupOf == null)
            {
                return null;
            }

            Undo.FlushUndoRecordObjects();
            var records = new List<string>();
            Records(records, out var recordCursor);
            var groups = new List<int>();
            // Never beyond the list: Unity does not check the index and crashes.
            for (var i = 0; i < Math.Min(recordCursor, records.Count); i++)
            {
                var group = GroupOf(i);
                if (groups.Count == 0 || groups[groups.Count - 1] != group)
                {
                    groups.Add(group);
                }
            }

            // This list has one name for every group; its cursor is the index of the last step that can be undone.
            var names = new List<string>();
            Names(names, out _, false);
            return groups.Select((group, i) => new UndoStep(group, i < names.Count ? names[i].Trim() : "")).ToList();
        }

        /// <summary>There are steps that were undone and can be redone. Unity forgets them as soon as anything new is recorded.</summary>
        /// <returns>Null when this version of Unity does not tell.</returns>
        public static bool? HasRedo()
        {
            if (Records == null)
            {
                return null;
            }

            Undo.FlushUndoRecordObjects();
            var records = new List<string>();
            Records(records, out var cursor);
            return cursor < records.Count;
        }

        /// <summary>Something that was recorded in this group or after it can be undone. True when this version of Unity does not tell.</summary>
        public static bool HasStepsSince(int group)
        {
            return Read()?.Any(s => s.Group >= group) ?? true;
        }

        private static T? Find<T>(string name)
            where T : Delegate
        {
            var parameters = typeof(T).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType).ToArray();
            return typeof(Undo).GetMethod(name, Any, null, parameters, null)?.CreateDelegate(typeof(T), null) as T;
        }
    }
}
