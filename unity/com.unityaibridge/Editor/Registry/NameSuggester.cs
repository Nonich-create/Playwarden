#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>Guesses which name was meant by a mistyped one.</summary>
    internal static class NameSuggester
    {
        public static string? Closest(string name, IEnumerable<string> known)
        {
            var wanted = Normalize(name);
            return known
                .Select(k => (Name: k, Normalized: Normalize(k)))
                .Select(k => (k.Name, Distance: Distance(wanted, k.Normalized), Length: Math.Max(wanted.Length, k.Normalized.Length)))
                .Where(k => k.Distance == 0 || k.Distance * 2 < k.Length)
                .OrderBy(k => k.Distance)
                .Select(k => k.Name)
                .FirstOrDefault();
        }

        // tree_count, TreeCount and treeCount are the same name in different styles.
        private static string Normalize(string name)
        {
            return name.Replace("_", "").Replace("-", "").ToLowerInvariant();
        }

        // Levenshtein distance.
        private static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (var i = 1; i <= a.Length; i++)
            {
                var diagonal = row[0];
                row[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var replace = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                    diagonal = row[j];
                    row[j] = Math.Min(replace, Math.Min(row[j], row[j - 1]) + 1);
                }
            }

            return row[b.Length];
        }
    }
}
