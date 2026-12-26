#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityAiBridge.Tools
{
    /// <summary>The size of the screen of the game, in pixels.</summary>
    internal sealed class RecordingScreen
    {
        public int W { get; set; }

        public int H { get; set; }
    }

    /// <summary>The meta.json of a recording of input.</summary>
    internal sealed class RecordingMeta
    {
        /// <summary>A stream of events of real devices, in <see cref="InputRecordings.EventsFile"/>.</summary>
        public const string Events = "events";

        /// <summary>Steps of a scenario of an agent, in <see cref="InputRecordings.StepsFile"/>.</summary>
        public const string Steps = "steps";

        public const string Recording = "recording";
        public const string Done = "done";
        public const string Truncated = "truncated";

        // Why a recording of events ended: the values of StopReason.
        public const string StoppedByTool = "stopInputRecording";
        public const string GameEnded = "playModeExited";
        public const string TimeLimit = "maxSeconds";
        public const string BufferFull = "bufferFull";
        public const string ScriptsReloaded = "scriptsReloaded";

        /// <summary>The editor stopped or crashed while it was made: what was written last is kept.</summary>
        public const string Interrupted = "interrupted";

        public string Kind { get; set; } = "";

        /// <summary><see cref="Recording"/>, <see cref="Done"/> or <see cref="Truncated"/>.</summary>
        public string State { get; set; } = "";

        public string? StopReason { get; set; }

        public string Scene { get; set; } = "";

        public RecordingScreen? Screen { get; set; }

        public double Seconds { get; set; }

        /// <summary>UTC.</summary>
        public DateTime Created { get; set; }

        public string UnityVersion { get; set; } = "";

        public List<string> Devices { get; set; } = new List<string>();

        /// <summary>
        /// For events: seconds from the beginning of the recording to its first event. The time stamps of the events have the clock of
        /// the game they were made in, and every game has another one, so a replay counts from the first event and waits this long before it.
        /// </summary>
        public double? FirstEventAt { get; set; }

        /// <summary>
        /// For events: the devices that the Input System put to rest while the recording was made (the Game view lost the focus, for one).
        /// The reset is no event of the device, so it is not in the stream of events.
        /// </summary>
        public List<RecordedReset>? Resets { get; set; }

        /// <summary>What the recording knows at its beginning: the scene, the screen, the time and the version of Unity.</summary>
        public static RecordingMeta Begin(string kind, string state)
        {
            return new RecordingMeta
            {
                Kind = kind,
                State = state,
                Scene = InputRecordings.CurrentScene(),
                Screen = new RecordingScreen { W = (int)ScreenPoints.Size.x, H = (int)ScreenPoints.Size.y },
                Created = DateTime.UtcNow,
                UnityVersion = Application.unityVersion
            };
        }
    }

    /// <summary>A recorded device that was put to rest, and when.</summary>
    internal sealed class RecordedReset
    {
        /// <summary>The id of the device in the recorded events.</summary>
        public int Device { get; set; }

        /// <summary>Seconds from the beginning of the recording.</summary>
        public double At { get; set; }

        /// <summary>Also the controls that a reset leaves alone, such as the position of a mouse.</summary>
        public bool Hard { get; set; }
    }

    /// <summary>
    /// The recordings of input, in the project's Library: a folder for each, named after it, with meta.json and the data. They are not part of the project,
    /// so they get into no build and into no version control. Main thread only.
    /// </summary>
    internal static class InputRecordings
    {
        public const string MetaFile = "meta.json";
        public const string EventsFile = "events.inputtrace";
        public const string StepsFile = "steps.json";

        // \z and not $: a line break at the end is not a part of a name. No dot and no separator, so a name is never a path.
        private static readonly Regex NamePattern = new Regex(@"^[A-Za-z0-9_-]{1,64}\z");

        // Names of devices on Windows: a folder cannot have them.
        private static readonly Regex ReservedName = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase);

        private static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            NullValueHandling = NullValueHandling.Ignore,
            Formatting = Formatting.Indented
        };

        /// <summary>The folder with Assets, when it is not the open project; for tests.</summary>
        internal static string? RootOverride { get; set; }

        private static string Folder =>
            Path.Combine(RootOverride ?? Path.GetDirectoryName(Application.dataPath)!, "Library", "UnityAiBridge", "Recordings");

        /// <exception cref="ToolException">The text cannot be the name of a recording.</exception>
        public static void RequireName(string? name)
        {
            if (name == null || !NamePattern.IsMatch(name) || ReservedName.IsMatch(name))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{ToolLog.Short(name)}' is not a name of a recording.",
                    "Use 1 to 64 letters A-Z and a-z, digits, '_' and '-'; not a name of a device of Windows such as CON or NUL.");
            }
        }

        /// <summary>For a new recording: call before anything is done.</summary>
        /// <exception cref="ToolException">The name is not valid, or a recording has it already.</exception>
        public static void RequireFree(string? name)
        {
            RequireName(name);
            if (Directory.Exists(Path.Combine(Folder, name!)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"There is a recording '{name}' already.",
                    "Use another name, or delete the old one with delete_input_recording.");
            }
        }

        /// <summary>The scene of a recording: the path of the active one, or its name while it has not been saved.</summary>
        public static string CurrentScene()
        {
            var scene = SceneManager.GetActiveScene();
            return scene.path.Length > 0 ? scene.path : scene.name;
        }

        /// <summary>Keeps a new recording of steps. Nothing is left of it when it cannot be written whole.</summary>
        /// <param name="steps">The steps as <c>simulate_input</c> takes them.</param>
        /// <exception cref="ToolException">The name is not valid, or a recording has it already.</exception>
        public static void SaveSteps(string name, RecordingMeta meta, JArray steps)
        {
            RequireFree(name);
            var folder = FolderOf(name);
            var whole = false;
            try
            {
                Directory.CreateDirectory(folder);
                FileSwap.Write(Path.Combine(folder, StepsFile), Encoding.UTF8.GetBytes(steps.ToString(Formatting.Indented)));
                // The last one: without it the folder is not a recording.
                Save(name, meta);
                whole = true;
            }
            finally
            {
                if (!whole && Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }

            ToolLog.Trace($"input recording '{name}' saved: {steps.Count} steps, {meta.Seconds:F1} s, scene '{meta.Scene}'");
        }

        /// <summary>Writes the events of a recording whole, in the place of those written before.</summary>
        /// <param name="trace">What InputEventTrace.WriteTo gives.</param>
        /// <exception cref="IOException">The file cannot be written; the one before is still there.</exception>
        public static void SaveEvents(string name, byte[] trace)
        {
            SaveEvents(name, stream => stream.Write(trace, 0, trace.Length));
        }

        /// <summary>Writes the events of a recording whole, in the place of those written before, straight to the disk.</summary>
        /// <param name="write">Writes what InputEventTrace.WriteTo gives.</param>
        /// <exception cref="IOException">The file cannot be written; the one before is still there.</exception>
        public static void SaveEvents(string name, Action<Stream> write)
        {
            var folder = FolderOf(name);
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, EventsFile);
            var staged = target + ".uab-tmp";
            try
            {
                using (var stream = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    write(stream);
                }

                FileSwap.Put(staged, target);
            }
            catch
            {
                try
                {
                    File.Delete(staged);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    // The error that counts is the first one.
                }

                throw;
            }
        }

        /// <summary>
        /// Recordings that still say they are being made, while nobody makes them: the editor was closed or crashed meanwhile. They become
        /// truncated, with what was written last.
        /// </summary>
        /// <remarks>Only when the scripts are loaded: nothing can be recorded yet.</remarks>
        /// <returns>The names of those that were changed.</returns>
        public static List<string> TruncateAbandoned()
        {
            var changed = new List<string>();
            foreach (var (name, meta) in List(out _))
            {
                if (meta.State != RecordingMeta.Recording)
                {
                    continue;
                }

                meta.State = RecordingMeta.Truncated;
                meta.StopReason = RecordingMeta.Interrupted;
                try
                {
                    Save(name, meta);
                    changed.Add(name);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    ToolLog.Trace($"input recording '{name}' is left in the state '{RecordingMeta.Recording}': cannot write it: {ToolLog.Short(e.Message)}");
                }
            }

            if (changed.Count > 0)
            {
                ToolLog.Trace($"input recordings that nobody makes any more are truncated: {string.Join(", ", changed)}");
            }

            return changed;
        }

        /// <summary>The file of the events of a recording, whether it is there or not.</summary>
        /// <exception cref="ToolException">The name is not valid.</exception>
        public static string EventsPathOf(string name)
        {
            return Path.Combine(FolderOf(name), EventsFile);
        }

        /// <summary>The steps of a recording of the kind <see cref="RecordingMeta.Steps"/>, as simulate_input took them.</summary>
        /// <exception cref="ToolException">There is no such recording, or its steps cannot be read.</exception>
        public static InputStep[] LoadSteps(string name)
        {
            var path = Path.Combine(RequireFolder(name), StepsFile);
            try
            {
                // Texts that look like dates stay texts, as the agent wrote them.
                using (var reader = new JsonTextReader(new StringReader(File.ReadAllText(path))) { DateParseHandling = DateParseHandling.None })
                {
                    var steps = JToken.ReadFrom(reader).ToObject<InputStep[]>(JsonSerializer.Create());
                    if (steps != null && steps.Length > 0 && steps.All(s => s != null))
                    {
                        return steps;
                    }
                }

                ToolLog.Trace($"input recording '{name}' cannot be played: no steps in {path}");
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                ToolLog.Trace($"input recording '{name}' cannot be played: cannot read {path}: {ToolLog.Short(e.Message)}");
            }

            throw new ToolException(
                ToolErrorCodes.ToolFailed,
                $"The {StepsFile} of the recording '{name}' is missing or broken.",
                "Delete it with delete_input_recording and save the scenario again with simulate_input saveAs.");
        }

        /// <summary>The folder of the recording, whether it is there or not.</summary>
        /// <exception cref="ToolException">The name is not valid.</exception>
        public static string FolderOf(string name)
        {
            RequireName(name);
            return Path.Combine(Folder, name);
        }

        /// <summary>Makes the folder of the recording when needed, and writes its meta.json whole.</summary>
        public static void Save(string name, RecordingMeta meta)
        {
            var folder = FolderOf(name);
            Directory.CreateDirectory(folder);
            FileSwap.Write(Path.Combine(folder, MetaFile), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(meta, Json)));
        }

        /// <exception cref="ToolException">There is no such recording, or its meta.json cannot be read.</exception>
        public static RecordingMeta Require(string name)
        {
            var folder = RequireFolder(name);
            return Read(folder)
                   ?? throw new ToolException(
                       ToolErrorCodes.ToolFailed,
                       $"The {MetaFile} of the recording '{name}' is missing or broken.",
                       "Delete it with delete_input_recording and record again.");
        }

        /// <param name="broken">The names of the folders without a meta.json that can be read; they are not in the list.</param>
        /// <returns>The newest first.</returns>
        public static List<(string Name, RecordingMeta Meta)> List(out List<string> broken)
        {
            var found = new List<(string Name, RecordingMeta Meta)>();
            broken = new List<string>();
            if (!Directory.Exists(Folder))
            {
                return found;
            }

            foreach (var folder in Directory.GetDirectories(Folder))
            {
                var name = Path.GetFileName(folder);
                if (!NamePattern.IsMatch(name))
                {
                    continue;
                }

                if (Read(folder) is { } meta)
                {
                    found.Add((name, meta));
                }
                else
                {
                    broken.Add(name);
                }
            }

            broken.Sort(StringComparer.Ordinal);
            return found.OrderByDescending(r => r.Meta.Created).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Removes the recording, a broken one too.</summary>
        /// <exception cref="ToolException">There is no such recording.</exception>
        public static void Delete(string name)
        {
            Directory.Delete(RequireFolder(name), true);
            ToolLog.Trace($"input recording '{name}' deleted");
        }

        private static string RequireFolder(string name)
        {
            var folder = FolderOf(name);
            if (!Directory.Exists(folder))
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound, $"There is no recording '{name}'.", "list_input_recordings gives the names.");
            }

            return folder;
        }

        // Null when meta.json is missing, is not JSON of a recording, or cannot be opened.
        private static RecordingMeta? Read(string folder)
        {
            var path = Path.Combine(folder, MetaFile);
            try
            {
                var meta = JsonConvert.DeserializeObject<RecordingMeta>(File.ReadAllText(path), Json);
                if (meta != null && (meta.Kind == RecordingMeta.Events || meta.Kind == RecordingMeta.Steps))
                {
                    return meta;
                }

                ToolLog.Trace($"input recording skipped: no known kind in {path}");
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"input recording skipped: cannot read {path}: {ToolLog.Short(e.Message)}");
            }

            return null;
        }
    }
}
