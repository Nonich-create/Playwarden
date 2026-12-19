#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEditor;

namespace UnityAiBridge.Tools
{
    /// <summary>What the samples of one counter say.</summary>
    internal readonly struct CounterStat
    {
        public CounterStat(double average, double worst, double last, int samples)
        {
            Average = average;
            Worst = worst;
            Last = last;
            Samples = samples;
        }

        public double Average { get; }

        public double Worst { get; }

        public double Last { get; }

        public int Samples { get; }
    }

    /// <summary>
    /// The counters of the Profiler for one measurement, read through ProfilerRecorder: one sample per frame, and the Profiler window
    /// does not have to record. A counter that this Unity or this machine does not give has no entry: its value is unknown, not 0.
    /// Nothing survives a reload of scripts: the recorders are freed before it, and the completion starts again. Main thread only.
    /// </summary>
    internal sealed class PerformanceSampler : IDisposable
    {
        public const string Cpu = "cpuMs";
        public const string Gpu = "gpuMs";
        public const string DrawCalls = "drawCalls";
        public const string Triangles = "triangles";
        public const string GcAlloc = "gcAllocPerFrame";
        public const string Memory = "totalMemoryMb";

        // The first name that this Unity has. The time of the main thread of the editor is the one that every version gives.
        private static readonly (string Field, string[] Names, bool PositiveOnly)[] Specs =
        {
            (Cpu, new[] { "Main Thread" }, true),
            // Unity gives 0 when the graphics driver cannot measure the GPU.
            (Gpu, new[] { "GPU Frame Time" }, true),
            (DrawCalls, new[] { "Draw Calls Count" }, false),
            (Triangles, new[] { "Triangles Count" }, false),
            (GcAlloc, new[] { "GC Allocated In Frame" }, false),
            (Memory, new[] { "Total Used Memory", "System Used Memory" }, false)
        };

        private static readonly Dictionary<string, PerformanceSampler> Active = new Dictionary<string, PerformanceSampler>(StringComparer.Ordinal);
        private static Dictionary<string, ProfilerRecorderHandle>? _handles;

        private readonly List<Counter> _counters = new List<Counter>();

        private PerformanceSampler(string id, int capacity)
        {
            Id = id;
            StartFrame = FrameClock.Now;
            StartTime = EditorApplication.timeSinceStartup;
            foreach (var spec in Specs)
            {
                var handle = Handles().TryGetValue(spec.Names.FirstOrDefault(n => Handles().ContainsKey(n)) ?? "", out var found) ? found : default;
                if (!handle.Valid)
                {
                    continue;
                }

                var recorder = new ProfilerRecorder(handle, capacity);
                if (!recorder.Valid)
                {
                    continue;
                }

                var unit = ProfilerRecorderHandle.GetDescription(handle).UnitType;
                recorder.Start();
                _counters.Add(new Counter(spec.Field, recorder, spec.PositiveOnly, ScaleOf(spec.Field, unit)));
            }
        }

        public string Id { get; }

        public int StartFrame { get; }

        public double StartTime { get; }

        /// <summary>The fields that this Unity gives no counter for.</summary>
        public IEnumerable<string> Missing => Specs.Select(s => s.Field).Where(f => _counters.All(c => c.Field != f));

        public static PerformanceSampler Start(string id, int capacity)
        {
            Stop(id);
            return Active[id] = new PerformanceSampler(id, capacity);
        }

        public static PerformanceSampler? Find(string id)
        {
            return Active.TryGetValue(id, out var found) ? found : null;
        }

        public static void Stop(string id)
        {
            if (Active.TryGetValue(id, out var found))
            {
                Active.Remove(id);
                found.Dispose();
            }
        }

        /// <summary>The last samples of a counter; null when there is no counter or no value.</summary>
        public CounterStat? Read(string field, int frames)
        {
            var counter = _counters.FirstOrDefault(c => c.Field == field);
            if (counter == null)
            {
                return null;
            }

            var values = new List<double>();
            var count = counter.Recorder.Count;
            for (var i = Math.Max(0, count - frames); i < count; i++)
            {
                values.Add(counter.Recorder.GetSample(i).Value * counter.Scale);
            }

            return Summarize(values, counter.PositiveOnly);
        }

        /// <summary>
        /// The average, the worst and the last of the samples. Null when there is nothing to say: no sample, or, for a time that no
        /// driver reports as 0, no sample above 0. A zero is no measurement there, and it must not become an average of 0 ms.
        /// </summary>
        internal static CounterStat? Summarize(IReadOnlyList<double> samples, bool positiveOnly)
        {
            var values = positiveOnly ? samples.Where(v => v > 0).ToList() : samples.ToList();
            return values.Count == 0 ? (CounterStat?)null : new CounterStat(values.Average(), values.Max(), values[values.Count - 1], values.Count);
        }

        public void Dispose()
        {
            foreach (var counter in _counters)
            {
                counter.Recorder.Dispose();
            }

            _counters.Clear();
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            // A recorder that is not freed stays in the native part of the editor.
            AssemblyReloadEvents.beforeAssemblyReload += StopAll;
        }

        /// <summary>Frees all recorders: what the reload of scripts does.</summary>
        internal static void StopAll()
        {
            foreach (var sampler in Active.Values.ToList())
            {
                sampler.Dispose();
            }

            Active.Clear();
        }

        private static Dictionary<string, ProfilerRecorderHandle> Handles()
        {
            if (_handles == null)
            {
                var all = new List<ProfilerRecorderHandle>();
                ProfilerRecorderHandle.GetAvailable(all);
                _handles = new Dictionary<string, ProfilerRecorderHandle>(StringComparer.Ordinal);
                foreach (var handle in all)
                {
                    var name = ProfilerRecorderHandle.GetDescription(handle).Name;
                    if (!_handles.ContainsKey(name))
                    {
                        _handles[name] = handle;
                    }
                }
            }

            return _handles;
        }

        private static double ScaleOf(string field, ProfilerMarkerDataUnit unit)
        {
            if (field == Cpu || field == Gpu)
            {
                // Milliseconds from nanoseconds.
                return unit == ProfilerMarkerDataUnit.TimeNanoseconds ? 1e-6 : 1;
            }

            return field == Memory ? 1.0 / (1024 * 1024) : 1;
        }

        private sealed class Counter
        {
            public Counter(string field, ProfilerRecorder recorder, bool positiveOnly, double scale)
            {
                Field = field;
                Recorder = recorder;
                PositiveOnly = positiveOnly;
                Scale = scale;
            }

            public string Field { get; }

            public ProfilerRecorder Recorder { get; }

            public bool PositiveOnly { get; }

            public double Scale { get; }
        }
    }
}
