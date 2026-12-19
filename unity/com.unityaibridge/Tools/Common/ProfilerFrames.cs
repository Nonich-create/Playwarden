#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor.Profiling;
using UnityEditorInternal;

namespace UnityAiBridge.Tools
{
    /// <summary>The time that one place of the call tree took, over the frames that were measured.</summary>
    internal sealed class HotspotTotals
    {
        public string Path { get; set; } = "";

        public double SelfMs { get; set; }

        public double TotalMs { get; set; }

        public double Calls { get; set; }

        public double GcBytes { get; set; }

        public double WorstSelfMs { get; set; }
    }

    /// <summary>Reads the frames that the Profiler has recorded: the main thread, the samples with the same name joined. Main thread only.</summary>
    internal static class ProfilerFrames
    {
        /// <summary>The totals of every place of the call tree, summed over the frames from <paramref name="first"/> to <paramref name="last"/>.</summary>
        public static List<HotspotTotals> Collect(int first, int last)
        {
            var byPath = new Dictionary<string, HotspotTotals>(StringComparer.Ordinal);
            var children = new List<int>();
            var stack = new Stack<int>();
            for (var frame = first; frame <= last; frame++)
            {
                using var view = ProfilerDriver.GetHierarchyFrameDataView(
                    frame, 0, HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName, HierarchyFrameDataView.columnTotalTime, false);
                if (view == null || !view.valid)
                {
                    continue;
                }

                stack.Clear();
                var root = view.GetRootItemID();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var id = stack.Pop();
                    children.Clear();
                    view.GetItemChildren(id, children);
                    foreach (var child in children)
                    {
                        stack.Push(child);
                    }

                    if (id == root)
                    {
                        continue;
                    }

                    var self = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnSelfTime);
                    var total = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnTotalTime);
                    var calls = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnCalls);
                    var gc = view.GetItemColumnDataAsFloat(id, HierarchyFrameDataView.columnGcMemory);
                    if (self <= 0 && total <= 0 && gc <= 0)
                    {
                        continue;
                    }

                    var path = view.GetItemPath(id);
                    if (!byPath.TryGetValue(path, out var totals))
                    {
                        byPath[path] = totals = new HotspotTotals { Path = path };
                    }

                    totals.SelfMs += self;
                    totals.TotalMs += total;
                    totals.Calls += calls;
                    totals.GcBytes += gc;
                    totals.WorstSelfMs = Math.Max(totals.WorstSelfMs, self);
                }
            }

            return byPath.Values.ToList();
        }
    }
}
