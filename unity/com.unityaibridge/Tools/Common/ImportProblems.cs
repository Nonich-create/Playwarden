#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.AssetImporters;

namespace UnityAiBridge.Tools
{
    /// <summary>One message of an importer about a file: where it is, and what is wrong.</summary>
    internal sealed class ImportProblem
    {
        /// <summary>The asset path of the file.</summary>
        public string File { get; set; } = "";

        /// <summary>Starts at 1; 0 when the importer does not say.</summary>
        public int Line { get; set; }

        public string Message { get; set; } = "";

        public bool IsError { get; set; }

        public override string ToString()
        {
            return Line > 0 ? $"{File} line {Line}: {Message}" : $"{File}: {Message}";
        }
    }

    /// <summary>
    /// What the importers of UXML and USS report: errors and warnings with a place in the file, which Unity words in several ways
    /// and sends together with the stack of an exception. This brings them to one line each.
    /// </summary>
    internal static class ImportProblems
    {
        // The importer of USS names file and line itself: "Assets/A.uss (line 2): warning: Unknown property 'colr'".
        private static readonly Regex Named = new Regex(
            @"^\s*(?<file>\S+?\.\w+)\s*\(line (?<line>\d+)(?:, column \d+)?\):\s*(?:warning|error):\s*", RegexOptions.CultureInvariant);

        // The importer of UXML puts the place in front: " (2,2): Semantic - The specified URI does not exist".
        private static readonly Regex Placed = new Regex(@"^\s*\((?<line>\d+),\s*\d+\)\s*:?\s*", RegexOptions.CultureInvariant);

        // The reader of XML names it at the end: "... Line 3, position 3."
        private static readonly Regex XmlPlace = new Regex(@"\bLine (?<line>\d+), position \d+", RegexOptions.CultureInvariant);

        private static readonly Regex Kind = new Regex(@"^(?:Syntax|Semantic) - ", RegexOptions.CultureInvariant);

        private static readonly Regex XmlFailure = new Regex(
            @"^Xml is not valid, exception during parsing:\s*(?:System\.Xml\.XmlException:\s*)?", RegexOptions.CultureInvariant);

        private static readonly Regex StackLine = new Regex(@"^\s+at \S", RegexOptions.CultureInvariant);

        /// <summary>What the importer has reported about the asset in its last import, errors first.</summary>
        public static List<ImportProblem> Of(string assetPath)
        {
            var log = AssetImporter.GetImportLog(assetPath);
            return log == null
                ? new List<ImportProblem>()
                : log.logEntries
                    .Where(e => (e.flags & (ImportLogFlags.Error | ImportLogFlags.Warning)) != 0)
                    .Select(e => Parse(assetPath, e.file, e.line, e.message, (e.flags & ImportLogFlags.Error) != 0))
                    .GroupBy(p => p.ToString())
                    .Select(g => g.First())
                    .OrderByDescending(p => p.IsError)
                    .ToList();
        }

        /// <param name="assetPath">The asset that was imported: the file when the message does not name one.</param>
        /// <param name="file">What the log entry names; may be empty.</param>
        /// <param name="line">What the log entry says; 0 for none.</param>
        public static ImportProblem Parse(string assetPath, string? file, int line, string? message, bool isError)
        {
            // The text after the first line is the place in the source for USS and the stack of an exception for everything else.
            var lines = (message ?? "").Replace("\r", "").Split('\n')
                .TakeWhile(l => !StackLine.IsMatch(l))
                .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("Parameter name:", StringComparison.Ordinal))
                .Select(l => l.Trim())
                .ToList();
            var text = lines.Count > 0 ? lines[0] : "";
            var source = lines.Count > 1 ? lines[1] : null;

            var named = Named.Match(text);
            if (named.Success)
            {
                file = string.IsNullOrEmpty(file) ? named.Groups["file"].Value : file;
                line = line > 0 ? line : int.Parse(named.Groups["line"].Value);
                text = text.Substring(named.Length);
            }
            else if (Placed.Match(text) is { Success: true } placed)
            {
                line = line > 0 ? line : int.Parse(placed.Groups["line"].Value);
                text = text.Substring(placed.Length);
            }

            text = XmlFailure.Replace(Kind.Replace(text.TrimStart().TrimStart(':').TrimStart(), ""), "Invalid XML: ");
            if (line <= 0 && XmlPlace.Match(text) is { Success: true } xml)
            {
                line = int.Parse(xml.Groups["line"].Value);
            }

            return new ImportProblem
            {
                File = string.IsNullOrEmpty(file) ? assetPath : file!,
                Line = line,
                Message = source != null ? $"{text} [{source}]" : text,
                IsError = isError
            };
        }
    }
}
