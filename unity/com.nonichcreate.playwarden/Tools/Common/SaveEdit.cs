#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Playwarden.Sdk;

namespace Playwarden.Tools
{
    /// <summary>A file or a key that was changed.</summary>
    internal sealed class SaveChange
    {
        /// <summary>Relative to the root, with '/'; left out for a key.</summary>
        public string? File { get; set; }

        /// <summary>A key of PlayerPrefs; left out for a file.</summary>
        public string? Key { get; set; }

        // The values of Change.
        public const string Created = "created";
        public const string Changed = "changed";
        public const string Deleted = "deleted";

        /// <summary>created, changed or deleted.</summary>
        public string Change { get; set; } = "";
    }

    /// <summary>
    /// The changes of one call to files and keys of the game. <see cref="Plan"/> checks everything and changes nothing; <see cref="Apply"/> makes all
    /// changes or none. Main thread only.
    /// </summary>
    internal sealed class SaveEdit
    {
        private const string PrefForm = "Give {\"type\": \"int\", \"value\": 5}, with the type int, float or string, or null to delete the key.";

        // It refuses half of a pair of surrogates instead of writing another character.
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private readonly List<FileEdit> _files = new List<FileEdit>();
        private readonly List<PrefEdit> _prefs = new List<PrefEdit>();

        private SaveEdit()
        {
        }

        /// <summary>All that was to be deleted is not there.</summary>
        public bool IsEmpty => _files.Count == 0 && _prefs.Count == 0;

        public List<string> Keys => _prefs.Select(p => p.Key).ToList();

        /// <summary>Counts and sizes for the log, without contents.</summary>
        public string Summary =>
            $"{_files.Count(f => f.Bytes != null)} files with {_files.Sum(f => (long)(f.Bytes?.Length ?? 0))} bytes to write, {_files.Count(f => f.Bytes == null)} to delete, "
            + $"{_prefs.Count(p => p.Pref != null)} keys to set, {_prefs.Count(p => p.Pref == null)} to delete";

        /// <param name="files">The new text of a file by its path; null deletes the file.</param>
        /// <param name="prefs">The type and the value by the key; null deletes the key.</param>
        /// <exception cref="ToolException">A path, a type or a value is wrong.</exception>
        public static SaveEdit Plan(Dictionary<string, JToken?>? files, Dictionary<string, JToken?>? prefs)
        {
            if ((files?.Count ?? 0) == 0 && (prefs?.Count ?? 0) == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "There is nothing to change.", "Give 'files' or 'prefs' or both.");
            }

            var edit = new SaveEdit();
            var paths = new List<string>();
            foreach (var pair in files ?? new Dictionary<string, JToken?>())
            {
                var file = PlanFile(pair.Key, pair.Value);
                if (paths.FirstOrDefault(p => SaveSnapshots.IsAtOrBelow(p, file.Path) || SaveSnapshots.IsAtOrBelow(file.Path, p)) is { } other)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{file.Path}' and '{other}' cannot be changed together: they are the same file, or one is a folder of the other. Nothing was changed.",
                        "Upper and lower case do not count. Give each file once.");
                }

                paths.Add(file.Path);
                if (file.Bytes != null || file.Exists)
                {
                    edit._files.Add(file);
                }
            }

            foreach (var pair in prefs ?? new Dictionary<string, JToken?>())
            {
                var pref = PlanPref(pair.Key, pair.Value);
                if (pref.Pref != null || pref.Before != null)
                {
                    edit._prefs.Add(pref);
                }
            }

            return edit;
        }

        /// <param name="snapshot">The id of the snapshot that has the saves from before; null when nothing is to be changed.</param>
        /// <exception cref="ToolException">Something cannot be written. The message says whether all is as it was before.</exception>
        public List<SaveChange> Apply(string requestId, string? snapshot)
        {
            var undo = new Stack<Action>();
            var what = "";
            try
            {
                // All files first: one that the game is writing stops the call before anything is changed.
                foreach (var file in _files.Where(f => f.Exists))
                {
                    what = $"The file '{file.Path}'";
                    file.Before = File.ReadAllBytes(file.Full);
                }

                foreach (var file in _files)
                {
                    what = $"The file '{file.Path}'";
                    Write(file, undo);
                }

                if (_prefs.Count > 0)
                {
                    var store = SavePrefs.Store;
                    // The last step back, after all keys.
                    undo.Push(store.Save);
                    foreach (var pref in _prefs)
                    {
                        what = $"The key '{ToolLog.Short(pref.Key)}'";
                        Put(pref.Key, pref.Pref);
                        undo.Push(() => Put(pref.Key, pref.Before));
                    }

                    what = "The list of the keys";
                    store.Save();
                }
            }
            catch (Exception e)
            {
                // Any error: the saves must not stay half changed.
                var reason = SaveSnapshots.Reason(e);
                var left = Revert(undo, out var steps);
                if (left != null)
                {
                    SaveSnapshots.MarkEdited(snapshot);
                }

                ToolLog.Trace(
                    $"save data not set: {e.GetType().Name} after {steps} steps, reverted {left == null}, request {requestId}: {ToolLog.Short(what)}: {ToolLog.Short(reason)}");
                throw left == null
                    ? new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"{what} of the saves cannot be changed: {reason} The saves are as they were before.",
                        "The game or another program may hold a file open. Try again later or end the game.")
                    : new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"{what} of the saves cannot be changed: {reason} What was changed before could not all be brought back: {left}",
                        "Tell the user. restore_saves brings back what the snapshot has; get_save_data lists the snapshots.");
            }

            if (!IsEmpty)
            {
                SaveSnapshots.MarkEdited(snapshot);
            }

            return _files.Select(f => new SaveChange { File = f.Path, Change = Word(f.Exists, f.Bytes != null) })
                .Concat(_prefs.Select(p => new SaveChange { Key = p.Key, Change = Word(p.Before != null, p.Pref != null) }))
                .ToList();
        }

        private static string Word(bool before, bool after)
        {
            return !after ? SaveChange.Deleted : before ? SaveChange.Changed : SaveChange.Created;
        }

        // ----- checks -----

        private static FileEdit PlanFile(string path, JToken? value)
        {
            var (relative, full) = SaveStore.Resolve(path);
            if (Directory.Exists(full))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{relative}' is a folder. Nothing was changed.", "Give the paths of the files in it: folders are neither written nor deleted.");
            }

            for (var end = relative.LastIndexOf('/'); end > 0; end = relative.LastIndexOf('/', end - 1))
            {
                var parent = relative.Substring(0, end);
                if (File.Exists(SaveStore.Resolve(parent).Full))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, $"'{relative}' cannot be a file: '{parent}' is a file and not a folder. Nothing was changed.");
                }
            }

            var info = new FileInfo(full);
            if (info.Exists && info.IsReadOnly)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The file '{relative}' of the saves is marked as read-only. Nothing was changed.",
                    "Trying again does not help. Ask the user whether it may be changed; the user has to remove the mark.");
            }

            var file = new FileEdit(relative, full, info.Exists);
            if (IsNull(value))
            {
                return file;
            }

            if (value!.Type != JTokenType.String)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The value of the file '{relative}' must be a text or null. Nothing was changed.",
                    "Give the whole new contents as one text, also for a file with JSON in it; null deletes the file.");
            }

            try
            {
                file.Bytes = Utf8.GetBytes((string)value!);
            }
            catch (EncoderFallbackException)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The text of the file '{relative}' has half of a surrogate pair, which UTF-8 cannot keep. Nothing was changed.");
            }

            return file;
        }

        private static PrefEdit PlanPref(string key, JToken? value)
        {
            if (key.Length == 0 || !IsText(key))
            {
                throw Wrong(key, "the name of a key must not be empty and must be a valid text without zero characters");
            }

            var before = SavePrefs.Store.Get(key);
            if (IsNull(value))
            {
                return new PrefEdit(key, null, before);
            }

            if (!(value is JObject body))
            {
                throw Wrong(key, "it has neither an object with 'type' and 'value' nor null");
            }

            if (body.Properties().FirstOrDefault(p => p.Name != "type" && p.Name != "value") is { } unknown)
            {
                throw Wrong(key, $"'{ToolLog.Short(unknown.Name)}' is unknown");
            }

            var type = body["type"]?.Type == JTokenType.String ? (string?)body["type"] : null;
            var given = body["value"];
            object? converted;
            switch (type)
            {
                case SavePref.Int:
                    converted = ToInt(given) ?? throw Wrong(key, $"an int must be a whole number from {int.MinValue} to {int.MaxValue}");
                    break;
                case SavePref.Float:
                    converted = ToFloat(given) ?? throw Wrong(key, "a float must be a number, and not a larger one than a float can be");
                    break;
                case SavePref.String:
                    converted = given?.Type == JTokenType.String && IsText((string)given!)
                        ? (string)given!
                        : throw Wrong(key, "a string must be a valid text without zero characters");
                    break;
                default:
                    throw Wrong(key, "'type' must be int, float or string");
            }

            return new PrefEdit(key, new SavePref { Key = key, Type = type!, Value = converted }, before);
        }

        // The value itself is not in the text: it may be private.
        private static ToolException Wrong(string key, string why)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, $"The key '{ToolLog.Short(key)}' cannot be set: {why}. Nothing was changed.", PrefForm);
        }

        private static object? ToInt(JToken? value)
        {
            // 5.0 is a whole number too. A double holds every int as it is.
            return IsNumber(value) && (double)value! is var number && number % 1 == 0 && number >= int.MinValue && number <= int.MaxValue ? (int)number : (object?)null;
        }

        private static object? ToFloat(JToken? value)
        {
            return IsNumber(value) && (float)(double)value! is var number && !float.IsNaN(number) && !float.IsInfinity(number) ? number : (object?)null;
        }

        private static bool IsNumber(JToken? value)
        {
            return value?.Type == JTokenType.Integer || value?.Type == JTokenType.Float;
        }

        private static bool IsNull(JToken? value)
        {
            return value == null || value.Type == JTokenType.Null;
        }

        private static bool IsText(string text)
        {
            try
            {
                Utf8.GetByteCount(text);
                return text.IndexOf('\0') < 0;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }

        // ----- changes -----

        private static void Write(FileEdit file, Stack<Action> undo)
        {
            if (file.Before != null)
            {
                file.Attributes = File.GetAttributes(file.Full);
                file.Modified = File.GetLastWriteTimeUtc(file.Full);
            }

            if (file.Bytes == null)
            {
                File.Delete(file.Full);
            }
            else
            {
                var missing = new Stack<string>();
                for (var folder = Path.GetDirectoryName(file.Full); folder != null && !Directory.Exists(folder); folder = Path.GetDirectoryName(folder))
                {
                    missing.Push(folder);
                }

                foreach (var folder in missing)
                {
                    Directory.CreateDirectory(folder);
                    undo.Push(() => Directory.Delete(folder));
                }

                FileSwap.Write(file.Full, file.Bytes);
            }

            undo.Push(() => PutBack(file));
        }

        private static void PutBack(FileEdit file)
        {
            if (file.Before == null)
            {
                File.Delete(file.Full);
                return;
            }

            FileSwap.Write(file.Full, file.Before);
            File.SetLastWriteTimeUtc(file.Full, file.Modified);
            File.SetAttributes(file.Full, file.Attributes);
        }

        private static void Put(string key, SavePref? pref)
        {
            if (pref == null)
            {
                SavePrefs.Store.Delete(key);
            }
            else
            {
                SavePrefs.Store.Set(pref);
            }
        }

        /// <returns>What could not be brought back; null when all is as it was.</returns>
        private static string? Revert(Stack<Action> undo, out int steps)
        {
            steps = undo.Count;
            var left = new List<string>();
            foreach (var step in undo)
            {
                try
                {
                    step();
                }
                catch (Exception e)
                {
                    left.Add(SaveSnapshots.Reason(e));
                }
            }

            return left.Count == 0 ? null : string.Join(" ", left);
        }

        private sealed class FileEdit
        {
            public FileEdit(string path, string full, bool exists)
            {
                Path = path;
                Full = full;
                Exists = exists;
            }

            /// <summary>Relative to the root, with '/'.</summary>
            public string Path { get; }

            public string Full { get; }

            public bool Exists { get; }

            /// <summary>Null to delete the file.</summary>
            public byte[]? Bytes { get; set; }

            /// <summary>Null when there was no file.</summary>
            public byte[]? Before { get; set; }

            public DateTime Modified { get; set; }

            public FileAttributes Attributes { get; set; }
        }

        private sealed class PrefEdit
        {
            public PrefEdit(string key, SavePref? pref, SavePref? before)
            {
                Key = key;
                Pref = pref;
                Before = before;
            }

            public string Key { get; }

            /// <summary>Null to delete the key.</summary>
            public SavePref? Pref { get; }

            /// <summary>Null when there was no such key.</summary>
            public SavePref? Before { get; }
        }
    }
}
