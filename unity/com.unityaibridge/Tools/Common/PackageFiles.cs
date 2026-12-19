#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    internal enum PackageSpecKind
    {
        /// <summary>A name, with a version or without.</summary>
        Registry,

        /// <summary>A git URL.</summary>
        Git,

        /// <summary>A path with file: before it.</summary>
        Local
    }

    /// <summary>What the agent has asked to add.</summary>
    internal sealed class PackageSpec
    {
        private static readonly Regex NamePattern = new Regex("^[a-z0-9_-]+(\\.[a-z0-9_-]+)+$", RegexOptions.CultureInvariant);
        private static readonly Regex VersionPattern = new Regex("^[0-9]+\\.[0-9]+\\.[0-9]+([-+][0-9A-Za-z.+-]+)?$", RegexOptions.CultureInvariant);

        public string Text { get; private set; } = "";

        public PackageSpecKind Kind { get; private set; }

        /// <summary>Known for a package of the registry only.</summary>
        public string? Name { get; private set; }

        public string? Version { get; private set; }

        /// <summary>The package of the project that stands in the manifest with exactly this git URL: its newest commit is taken.</summary>
        public string? Update { get; set; }

        /// <summary>Tells an entry of the manifest that this spec has made, also after a reload: the text itself may have a password in it.</summary>
        public string Fingerprint { get; private set; } = "";

        /// <summary>The text for a message, the log and the journal.</summary>
        public string SafeText => Secrets.Hide(Text);

        public JObject ToState()
        {
            return new JObject
            {
                ["text"] = SafeText, ["kind"] = (int)Kind, ["name"] = Name, ["version"] = Version, ["update"] = Update, ["fingerprint"] = Secrets.Fingerprint(Text)
            };
        }

        public static PackageSpec FromState(JToken state)
        {
            return new PackageSpec
            {
                Text = (string)state["text"]!, Kind = (PackageSpecKind)(int)state["kind"]!, Name = (string?)state["name"], Version = (string?)state["version"],
                Update = (string?)state["update"], Fingerprint = (string)state["fingerprint"]!
            };
        }

        /// <summary>The form of a value of the manifest.</summary>
        public static PackageSpecKind KindOf(string value)
        {
            return value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? PackageSpecKind.Local
                : value.Contains("://") || value.StartsWith("git@", StringComparison.OrdinalIgnoreCase) ? PackageSpecKind.Git
                : PackageSpecKind.Registry;
        }

        /// <exception cref="ToolException">The text is none of the three forms.</exception>
        public static PackageSpec Parse(string? text)
        {
            var trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'add' has an empty entry.", Forms);
            }

            if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Length == "file:".Length)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, "'file:' has no path.", Forms);
                }

                return new PackageSpec { Text = trimmed, Kind = PackageSpecKind.Local };
            }

            if (trimmed.Contains("://") || trimmed.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
            {
                return new PackageSpec { Text = trimmed, Kind = PackageSpecKind.Git };
            }

            var at = trimmed.IndexOf('@');
            var name = at < 0 ? trimmed : trimmed.Substring(0, at);
            var version = at < 0 ? null : trimmed.Substring(at + 1);
            if (!NamePattern.IsMatch(name))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{ToolLog.Short(Secrets.Hide(trimmed))}' is not a package name, a git URL or a file: path. A name is in lower case with dots, such as com.unity.cinemachine.",
                    Forms);
            }

            if (version != null && !VersionPattern.IsMatch(version))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{ToolLog.Short(version)}' is not a version of a package.",
                    "A version is written as 2.1.0, or 2.1.0-pre.3. Leave it out to take the version that Unity recommends. " + Forms);
            }

            return new PackageSpec { Text = trimmed, Kind = PackageSpecKind.Registry, Name = name, Version = version };
        }

        public static bool IsName(string text)
        {
            return NamePattern.IsMatch(text);
        }

        private const string Forms = "Give 'name', 'name@version', a git URL, or file:path.";
    }

    /// <summary>
    /// Packages/manifest.json and Packages/packages-lock.json: what the project asks for, and what Unity has resolved. They are read here without
    /// the Package Manager, so that a call can check its arguments, and be judged afterwards, without a network and without waiting for Unity.
    /// </summary>
    internal static class PackageFiles
    {
        public const string Manifest = "Packages/manifest.json";
        public const string Lock = "Packages/packages-lock.json";

        private const string CopiesFolder = "Library/UnityAiBridge/PackageChanges";
        private const string NoLockMark = "no-lock";

        /// <summary>The folder with Assets, when it is not the open project; for tests.</summary>
        internal static string? RootOverride { get; set; }

        public static string Root => RootOverride ?? Path.GetDirectoryName(Application.dataPath)!;

        /// <summary>The folder with the copies of all changes.</summary>
        public static string AllCopies => Path.Combine(Root, CopiesFolder.Replace('/', Path.DirectorySeparatorChar));

        public static string Full(string relative)
        {
            return Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <exception cref="ToolException">The file is missing or is not json.</exception>
        public static JObject ReadManifest()
        {
            return Read(Full(Manifest), Manifest) ?? throw new ToolException(
                ToolErrorCodes.ToolFailed, $"{Manifest} is missing, so the packages of the project are not known.", "Unity writes it when it opens the project.");
        }

        /// <returns>Null when the project has none yet.</returns>
        /// <exception cref="ToolException">The file is not json.</exception>
        public static JObject? ReadLock()
        {
            return Read(Full(Lock), Lock);
        }

        public static Dictionary<string, string> Dependencies(JObject? manifest)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (manifest?["dependencies"] is JObject dependencies)
            {
                foreach (var entry in dependencies.Properties())
                {
                    result[entry.Name] = (string?)entry.Value ?? "";
                }
            }

            return result;
        }

        /// <summary>What a package of the lock file is: version (or the git URL, or the path), and where Unity has it from.</summary>
        public static (string Version, string Source)? Resolved(JObject? lockFile, string name)
        {
            if (lockFile?["dependencies"]?[name] is not JObject entry)
            {
                return null;
            }

            return ((string?)entry["version"] ?? "", SourceName((string?)entry["source"]));
        }

        /// <summary>The packages that cannot go: the ones that the bridge needs, with the reason.</summary>
        /// <param name="bridge">The name of the package of the bridge.</param>
        /// <param name="bridgeNeeds">The dependencies of the bridge itself.</param>
        public static Dictionary<string, string> NeededByBridge(JObject? lockFile, string bridge, IEnumerable<string> bridgeNeeds)
        {
            var reasons = new Dictionary<string, string>(StringComparer.Ordinal) { [bridge] = "it is the bridge that this agent works through" };
            var queue = new Queue<string>();
            foreach (var name in bridgeNeeds)
            {
                reasons[name] = "the bridge needs it";
                queue.Enqueue(name);
            }

            while (queue.Count > 0)
            {
                var package = queue.Dequeue();
                if (lockFile?["dependencies"]?[package]?["dependencies"] is not JObject needs)
                {
                    continue;
                }

                foreach (var next in needs.Properties().Select(p => p.Name).Where(n => !reasons.ContainsKey(n)))
                {
                    reasons[next] = $"the bridge needs it, through {package}";
                    queue.Enqueue(next);
                }
            }

            return reasons;
        }

        /// <summary>The packages of the lock file that need this one.</summary>
        public static List<string> NeededBy(JObject? lockFile, string name)
        {
            return lockFile?["dependencies"] is JObject all
                ? all.Properties().Where(p => p.Value["dependencies"]?[name] != null).Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList()
                : new List<string>();
        }

        /// <summary>
        /// What is wrong with the files when the change should be done: a package that was asked for and is not there, one that was to go and is
        /// still there. A package from a git URL or a path is known by its new place in the manifest.
        /// </summary>
        public static List<string> Problems(
            Dictionary<string, string> before, Dictionary<string, string> after, JObject? lockFile, IReadOnlyList<PackageSpec> added, IReadOnlyList<string> removed)
        {
            var problems = new List<string>();
            foreach (var spec in added.Where(s => s.Kind == PackageSpecKind.Registry))
            {
                if (!after.TryGetValue(spec.Name!, out var version))
                {
                    problems.Add($"{spec.Name} is not in the manifest");
                }
                else if (spec.Version != null && version != spec.Version)
                {
                    problems.Add($"{spec.Name} is {version} in the manifest, not {spec.Version}");
                }
                else if (Resolved(lockFile, spec.Name!) == null)
                {
                    problems.Add($"{spec.Name} is in the manifest, but Unity has not resolved it");
                }
            }

            foreach (var spec in added.Where(s => s.Update != null))
            {
                if (!after.ContainsKey(spec.Update!) || Resolved(lockFile, spec.Update!) == null)
                {
                    problems.Add($"{spec.Update} is not in the files any more");
                }
            }

            var others = added.Count(s => s.Kind != PackageSpecKind.Registry && s.Update == null);
            var appeared = Appeared(before, after).Where(n => added.All(s => s.Name != n)).ToList();
            if (appeared.Count < others)
            {
                problems.Add($"{others - appeared.Count} of the packages from a git URL or a path are not in the manifest");
            }

            problems.AddRange(appeared.Where(n => Resolved(lockFile, n) == null).Select(n => $"{n} is in the manifest, but Unity has not resolved it"));
            problems.AddRange(removed.Where(after.ContainsKey).Select(n => $"{n} is still in the manifest"));
            return problems;
        }

        /// <summary>The packages that the manifest has now, and did not have before or had in another version.</summary>
        public static List<string> Appeared(Dictionary<string, string> before, Dictionary<string, string> after)
        {
            return after.Where(a => !before.TryGetValue(a.Key, out var old) || old != a.Value).Select(a => a.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        /// <summary>The version and the commit that Unity has settled on.</summary>
        public static string LockKey(JObject? lockFile, string name)
        {
            var entry = lockFile?["dependencies"]?[name];
            return entry == null ? "" : (string?)entry["version"] + "|" + (string?)entry["hash"];
        }

        /// <summary>The full path of a file: entry; a relative one starts in the folder Packages.</summary>
        /// <returns>Null when it is no path at all.</returns>
        public static string? LocalPath(string value)
        {
            try
            {
                return Path.GetFullPath(Path.Combine(Root, "Packages", value.Substring("file:".Length))).TrimEnd('/', '\\');
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is IOException)
            {
                return null;
            }
        }

        // ----- the copy that a failed change is undone with -----

        /// <summary>Keeps the two files as they are, outside Assets.</summary>
        /// <exception cref="ToolException">A copy cannot be made.</exception>
        public static void Snapshot(string requestId)
        {
            var folder = CopyFolder(requestId);
            try
            {
                Directory.CreateDirectory(folder);
                File.Copy(Full(Manifest), Path.Combine(folder, "manifest.json"), true);
                var lockPath = Path.Combine(folder, "packages-lock.json");
                if (File.Exists(Full(Lock)))
                {
                    File.Copy(Full(Lock), lockPath, true);
                    File.Delete(Path.Combine(folder, NoLockMark));
                }
                else
                {
                    File.WriteAllText(Path.Combine(folder, NoLockMark), "");
                    File.Delete(lockPath);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"The copy of {Manifest} for a return cannot be made: {e.Message}. The packages are not changed.", "Check the disk and the rights of the folder Library.");
            }
        }

        /// <summary>The manifest as it was when <see cref="Snapshot"/> was called; null when there is no copy any more.</summary>
        public static JObject? SnapshotManifest(string requestId)
        {
            var path = Path.Combine(CopyFolder(requestId), "manifest.json");
            return File.Exists(path) ? Read(path, "the copy of " + Manifest) : null;
        }

        public static JObject? SnapshotLock(string requestId)
        {
            var path = Path.Combine(CopyFolder(requestId), "packages-lock.json");
            return File.Exists(path) ? Read(path, "the copy of " + Lock) : null;
        }

        /// <summary>
        /// Takes the change of one call back. Whatever somebody else has written into the manifest meanwhile stays; when nobody has, the two files are the
        /// same to the byte as before.
        /// </summary>
        /// <param name="foreign">Entries that the call has named, but that have another value now than it has asked for, or are gone: they stay so.</param>
        /// <returns>False: the files have other changes too, and those are kept.</returns>
        /// <exception cref="IOException">A file cannot be read or written. The copies stay.</exception>
        public static bool TakeBack(string requestId, IReadOnlyList<PackageSpec> added, IReadOnlyList<string> removed, out List<string> foreign)
        {
            foreign = new List<string>();
            var folder = CopyFolder(requestId);
            var before = SnapshotManifest(requestId) ?? throw new IOException("The copy of " + Manifest + " is gone.");
            if (File.Exists(Full(Manifest)))
            {
                string text;
                JObject now;
                try
                {
                    text = File.ReadAllText(Full(Manifest));
                    now = ParseExact(text);
                }
                catch (Newtonsoft.Json.JsonException e)
                {
                    throw new IOException($"{Manifest} was changed meanwhile and is not json now: {e.Message}", e);
                }

                var own = Own(Dependencies(before), Dependencies(now), added, removed, foreign);
                Return(now, before, own);
                if (!JToken.DeepEquals(now, ParseExact(File.ReadAllText(Path.Combine(folder, "manifest.json")))))
                {
                    FileSwap.Write(Full(Manifest), Encoding.UTF8.GetBytes(Format(now, text)));
                    if (File.Exists(Full(Lock)) && SnapshotLock(requestId) is { } lockBefore)
                    {
                        var lockText = File.ReadAllText(Full(Lock));
                        try
                        {
                            var lockNow = ParseExact(lockText);
                            Return(lockNow, lockBefore, own);
                            FileSwap.Write(Full(Lock), Encoding.UTF8.GetBytes(Format(lockNow, lockText)));
                        }
                        catch (Newtonsoft.Json.JsonException)
                        {
                            Put(Path.Combine(folder, "packages-lock.json"), Full(Lock));
                        }
                    }

                    return false;
                }
            }

            Put(Path.Combine(folder, "manifest.json"), Full(Manifest));
            if (File.Exists(Path.Combine(folder, NoLockMark)))
            {
                File.Delete(Full(Lock));
            }
            else
            {
                Put(Path.Combine(folder, "packages-lock.json"), Full(Lock));
            }

            return true;
        }

        // The entries that are as this call wanted them, or as they were before it.
        private static HashSet<string> Own(
            Dictionary<string, string> before, Dictionary<string, string> now, IReadOnlyList<PackageSpec> added, IReadOnlyList<string> removed, List<string> foreign)
        {
            var own = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in added.Where(s => s.Update != null).Select(s => s.Update!))
            {
                // The call itself has not changed the address, only the commit in the lock file.
                if (now.TryGetValue(name, out var value) && before.TryGetValue(name, out var old) && value == old)
                {
                    own.Add(name);
                }
                else
                {
                    foreign.Add(name);
                }
            }

            // Another version was asked for, and somebody has removed the package.
            foreign.AddRange(added.Where(s => s.Name != null && before.ContainsKey(s.Name) && !now.ContainsKey(s.Name)).Select(s => s.Name!));
            var appeared = Appeared(before, now);
            foreach (var spec in added.Where(s => s.Name != null && appeared.Contains(s.Name)))
            {
                if (spec.Version == null ? PackageSpec.KindOf(now[spec.Name!]) == PackageSpecKind.Registry : now[spec.Name!] == spec.Version)
                {
                    own.Add(spec.Name!);
                }
                else
                {
                    foreign.Add(spec.Name!);
                }
            }

            foreach (var name in removed)
            {
                if (!now.ContainsKey(name))
                {
                    own.Add(name);
                }
                else if (appeared.Contains(name))
                {
                    foreign.Add(name);
                }
            }

            // Such an entry has a name that only Unity knows. Unity may write the address in another form than it was given.
            foreach (var kind in new[] { PackageSpecKind.Git, PackageSpecKind.Local })
            {
                var specs = added.Where(s => s.Kind == kind && s.Update == null).ToList();
                var candidates = appeared.Where(n => !foreign.Contains(n) && !own.Contains(n) && PackageSpec.KindOf(now[n]) == kind).ToList();
                var exact = candidates.Where(n => specs.Any(s => s.Fingerprint == Secrets.Fingerprint(now[n]))).ToList();
                own.UnionWith(specs.Count == 0 || exact.Count >= specs.Count ? exact : candidates);
            }

            return own;
        }

        private static void Return(JObject now, JObject before, HashSet<string> names)
        {
            if (now["dependencies"] is not JObject entries)
            {
                now["dependencies"] = entries = new JObject();
            }

            foreach (var name in names)
            {
                if (before["dependencies"]?[name] is { } old)
                {
                    entries[name] = old.DeepClone();
                }
                else
                {
                    entries.Remove(name);
                }
            }
        }

        // A version that looks like a date stays a text.
        private static JObject ParseExact(string text)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(text)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
            {
                return JObject.Load(reader);
            }
        }

        private static string Format(JObject value, string like)
        {
            var text = value.ToString(Newtonsoft.Json.Formatting.Indented).Replace("\r\n", "\n") + (like.EndsWith("\n", StringComparison.Ordinal) ? "\n" : "");
            return like.Contains("\r\n") ? text.Replace("\n", "\r\n") : text;
        }

        public static void Discard(string requestId)
        {
            try
            {
                var folder = CopyFolder(requestId);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                ToolLog.Trace($"The copies of the package files of request {requestId} are not removed: {e.Message}");
            }
        }

        /// <summary>Where the copies of a call are kept, for a message.</summary>
        public static string CopyFolder(string requestId)
        {
            var safe = new string(requestId.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
            return Path.Combine(AllCopies, safe);
        }

        private static void Put(string from, string to)
        {
            // Unity reads the file while it is written: it must be whole at every moment.
            FileSwap.Write(to, File.ReadAllBytes(from));
        }

        private static JObject? Read(string path, string name)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                return ParseExact(File.ReadAllText(path));
            }
            catch (Exception e) when (e is Newtonsoft.Json.JsonException || e is IOException)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, $"{name} cannot be read: {e.Message}", "Packages are not changed while the file is broken: the user has to repair it, or bring it back from version control.");
            }
        }

        private static string SourceName(string? source)
        {
            switch (source)
            {
                case "registry":
                    return "Registry";
                case "builtin":
                    return "BuiltIn";
                case "embedded":
                    return "Embedded";
                case "local":
                    return "Local";
                case "local-tarball":
                    return "LocalTarball";
                case "git":
                    return "Git";
                default:
                    return source ?? "Unknown";
            }
        }
    }
}
