#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Playwarden.Editor.History
{
    /// <summary>
    /// The bridge in the files that tell Unity which packages to load. A restore must not exchange the code that is doing it, and a package from git,
    /// a registry or a folder outside of the project is exchanged by its entry there: the present entry stays, whatever the checkpoint has.
    /// </summary>
    internal static class BridgePackage
    {
        public const string Name = "com.nonichcreate.playwarden";
        public const string Manifest = "Packages/manifest.json";
        public const string Lock = "Packages/packages-lock.json";

        private const string Dependencies = "dependencies";
        private const string Registries = "scopedRegistries";
        private const string Scopes = "scopes";

        /// <summary>One of the two files as it is to be restored.</summary>
        /// <param name="old">Its text in the checkpoint; null when it has none.</param>
        /// <param name="present">Its text now.</param>
        /// <returns>The text to restore; <paramref name="old"/> itself when the bridge is the same in both.</returns>
        /// <exception cref="JsonException">One of them cannot be read.</exception>
        public static string? Keep(string? old, string present)
        {
            var now = Parse(present);
            var entry = now[Dependencies]?[Name];
            if (entry == null)
            {
                // It is a part of the project, and its folder is not restored.
                return old;
            }

            if (old == null)
            {
                // Without the lock file Unity would take the newest version of a branch in git. The rest it finds itself.
                return IsFromGit(entry) ? Write(new JObject { [Dependencies] = new JObject { [Name] = entry.DeepClone() } }) : null;
            }

            var result = Parse(old);
            var before = result.DeepClone();
            Put(result, entry);
            if (entry.Type == JTokenType.String && !((string)entry!).Contains(":"))
            {
                // A version, not the address of a folder or of git.
                KeepRegistry(result, now);
            }

            // The same JSON in another form must not count as a change.
            return JToken.DeepEquals(result, before) ? old : JToken.DeepEquals(result, now) ? present : Write(result);
        }

        private static bool IsFromGit(JToken entry)
        {
            return entry is JObject locked && (string?)locked["source"] == "git";
        }

        // Unity writes the names in this order.
        private static void Put(JObject file, JToken entry)
        {
            if (!(file[Dependencies] is JObject dependencies))
            {
                file[Dependencies] = dependencies = new JObject();
            }

            if (dependencies.Property(Name) is { } property)
            {
                property.Value = entry.DeepClone();
            }
            else if (dependencies.Properties().FirstOrDefault(p => string.CompareOrdinal(p.Name, Name) > 0) is { } next)
            {
                next.AddBeforeSelf(new JProperty(Name, entry.DeepClone()));
            }
            else
            {
                dependencies.Add(Name, entry.DeepClone());
            }
        }

        // The place that the version comes from.
        private static void KeepRegistry(JObject file, JObject present)
        {
            if (!(FindRegistry(present) is { } registry))
            {
                return;
            }

            var url = (string?)registry["url"];
            if ((string?)FindRegistry(file)?["url"] == url)
            {
                return;
            }

            if (!(file[Registries] is JArray registries))
            {
                file[Registries] = registries = new JArray();
            }

            if (registries.OfType<JObject>().FirstOrDefault(r => (string?)r["url"] == url) is { } same)
            {
                // The name itself, which counts more than a part of it at another registry.
                ((JArray)(same[Scopes] ??= new JArray())).Add(Name);
                return;
            }

            var kept = (JObject)registry.DeepClone();
            kept[Scopes] = new JArray { Name };
            registries.Add(kept);
        }

        // The longest scope counts.
        private static JObject? FindRegistry(JObject file)
        {
            return (file[Registries] as JArray ?? new JArray()).OfType<JObject>()
                .SelectMany(r => (r[Scopes] as JArray ?? new JArray()).Select(s => (Registry: r, Scope: (string?)s ?? "")))
                .Where(s => s.Scope == Name || Name.StartsWith(s.Scope + ".", StringComparison.Ordinal))
                .OrderByDescending(s => s.Scope.Length).Select(s => s.Registry).FirstOrDefault();
        }

        private static JObject Parse(string text)
        {
            using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal })
            {
                return JObject.Load(reader);
            }
        }

        private static string Write(JObject file)
        {
            using (var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" })
            {
                using (var json = new JsonTextWriter(text) { Formatting = Formatting.Indented })
                {
                    file.WriteTo(json);
                }

                return text + "\n";
            }
        }
    }
}
