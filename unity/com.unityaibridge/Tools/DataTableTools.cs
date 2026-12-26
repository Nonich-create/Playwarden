#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>One row of the table and what the import does with its asset.</summary>
    public sealed class DataTableAsset
    {
        public string Key { get; set; } = "";

        public string Path { get; set; } = "";

        /// <summary>created, updated or unchanged.</summary>
        public string Change { get; set; } = "";
    }

    public sealed class ImportDataTableResult
    {
        public int Created { get; set; }

        public int Updated { get; set; }

        public int Unchanged { get; set; }

        /// <summary>The first 50 rows, in the order of the table.</summary>
        public List<DataTableAsset> Assets { get; set; } = new List<DataTableAsset>();

        /// <summary>Assets of the class in the folder that no row names, at most 50; nothing is deleted.</summary>
        public List<string> NotInTable { get; set; } = new List<string>();

        public int NotInTableTotal { get; set; }

        /// <summary>Columns that are no property of the class; their cells are not used.</summary>
        public List<string>? UnknownColumns { get; set; }

        /// <summary>True when only the check was made: the numbers tell what an import would do.</summary>
        public bool? ValidateOnly { get; set; }

        public string? Note { get; set; }
    }

    public sealed class ExportDataTableResult
    {
        /// <summary>The number of assets, which is the number of rows.</summary>
        public int Total { get; set; }

        /// <summary>The column with the file names of the assets: the 'key' for import_data_table.</summary>
        public string Key { get; set; } = "";

        /// <summary>csv or json.</summary>
        public string Format { get; set; } = "";

        /// <summary>The file that was written.</summary>
        public string? Path { get; set; }

        /// <summary>True when a file was there before and was replaced.</summary>
        public bool? Overwritten { get; set; }

        /// <summary>The columns of the written file; a table in the answer names them itself.</summary>
        public List<string>? Columns { get; set; }

        /// <summary>The table as CSV text, when no 'path' is given.</summary>
        public string? Csv { get; set; }

        /// <summary>The table as objects of column and value, when no 'path' is given and the format is json.</summary>
        public JArray? Rows { get; set; }

        /// <summary>The first 20 cells that are left empty because their value could not be written back, with the reasons.</summary>
        public List<string>? Skipped { get; set; }

        public int? SkippedTotal { get; set; }

        public string? Note { get; set; }
    }

    public sealed class DataReference
    {
        public string Asset { get; set; } = "";

        public string Property { get; set; } = "";

        /// <summary>null: the reference is empty; missing: what it pointed to is gone.</summary>
        public string Problem { get; set; } = "";
    }

    public sealed class CheckDataReferencesResult
    {
        /// <summary>How many assets were looked at.</summary>
        public int Assets { get; set; }

        /// <summary>How many empty and broken references they have.</summary>
        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<DataReference> References { get; set; } = new List<DataReference>();

        /// <summary>The first 20 .asset files that Unity could not load, so their references are not known.</summary>
        public List<string>? Unreadable { get; set; }
    }

    /// <summary>
    /// Game data in ScriptableObject assets, one asset for each row of a table. The whole table is checked on copies before
    /// the first file is written.
    /// </summary>
    public static class DataTableTools
    {
        internal const int MaxRows = 1000;
        internal const int MaxListed = 50;

        private const string Category = "Asset";
        private const int MaxProblems = 20;
        private const int CompareDepth = 10;
        private const string AssetExtension = ".asset";

        // The server cuts the text of an answer at 40 000 characters; the rest of the answer needs a part of them.
        private const int MaxTableText = 36000;
        private const int MaxNesting = 16;
        private const string DefaultKey = "name";
        private const string ReferencePrefix = "reference to ";
        private const string SceneHint = "An asset can refer only to assets, such as a prefab or a sprite.";

        private static readonly Regex Indexes = new Regex("(?<!\\.Array\\.data)\\[([0-9]+)\\]", RegexOptions.CultureInvariant);

        private static readonly Regex GuidPattern = new Regex("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant);

        [BridgeTool(
            "import_data_table",
            "Creates and updates ScriptableObject assets from a table, one asset for each row: a .csv or .json file in Assets, or rows given in the call. "
            + "A column is a property path of the class, such as damage, stats.speed or icon; the key column names the file in the folder. "
            + "An array is a JSON cell such as [1,2] or values with '|' between them; a reference is an asset path; numbers use a dot. "
            + "An empty cell leaves the property as it is. Every row is checked before anything is written, and an asset that the table does not change "
            + "is not written. Assets of the class that the table does not name are listed and kept. At most 1000 rows.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static ImportDataTableResult ImportDataTable(
            ToolContext context,
            [ToolParam("The short or full name of the ScriptableObject class.")] string type,
            [ToolParam("The folder of the assets, such as Assets/Data/Weapons; it is created when it does not exist.")] string folder,
            [ToolParam("A .csv or .json file in Assets with the table. CSV: the first row names the columns; the delimiter is a comma, a semicolon or a tab. "
                       + "JSON: an array of objects. Give either this or 'rows'.")]
            string? source = null,
            [ToolParam("The rows as objects of column and value, such as [{\"name\": \"Sword\", \"damage\": 10}]. Give either this or 'source'.")]
            JObject[]? rows = null,
            [ToolParam("The column whose value is the file name of the asset, without the extension. When it is also a property, it is written too.")]
            string key = DefaultKey,
            [ToolParam("csv or json, when the extension of 'source' does not tell it.")] string? format = null,
            [ToolParam("True: only check the table and tell what an import would do; no file is created or changed.")] bool validateOnly = false)
        {
            var assetType = ResolveType(context, type);
            var folderPath = NormalizeFolder(folder);
            var keyColumn = (key ?? "").Trim();
            if (keyColumn.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "'key' is empty.", "Name the column whose values are the file names, such as name.");
            }

            var table = Load(source, rows, format);
            if (!table.Columns.Contains(keyColumn))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The table has no column '{keyColumn}' for the names of the files. Its columns: {string.Join(", ", table.Columns.Take(MaxProblems))}.",
                    "Add the column, or name another one in 'key'.");
            }

            var import = new Import(context, assetType, folderPath, keyColumn, table);
            try
            {
                import.Check();
                var result = import.Describe();
                if (validateOnly)
                {
                    result.ValidateOnly = true;
                    result.Note = "Nothing was written: the table is correct, and the numbers tell what an import would do.";
                    ToolLog.Trace($"import_data_table checked {table.Rows.Count} rows of {assetType.Name} for {folderPath}: "
                                  + $"{result.Created} to create, {result.Updated} to update, {result.Unchanged} unchanged.");
                    return result;
                }

                context.CancellationToken.ThrowIfCancellationRequested();
                import.Write();
                ToolLog.Trace($"import_data_table wrote {assetType.Name} into {folderPath} from {table.Origin}: {result.Created} created, "
                              + $"{result.Updated} updated, {result.Unchanged} unchanged, {result.NotInTableTotal} not in the table"
                              + (result.UnknownColumns == null ? "." : $", unknown columns {ToolLog.Short(string.Join(", ", result.UnknownColumns))}."));
                return result;
            }
            finally
            {
                import.Dispose();
            }
        }

        // ----- the export -----

        [BridgeTool(
            "export_data_table",
            "Writes the ScriptableObject assets of a class in a folder as a table that import_data_table takes back: one row for each asset, "
            + "the first column the file name, then the properties that the Inspector shows, the fields of a nested class as columns such as stats.health. "
            + "Arrays, vectors and deeper classes are JSON cells; a reference is an asset path, or a GlobalObjectId for a part of a file that no path names. "
            + "Assets in subfolders are not taken. Without 'path' the table is in the answer; with it, a .csv or .json file in Assets is written or replaced.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false)]
        public static ExportDataTableResult ExportDataTable(
            ToolContext context,
            [ToolParam("The short or full name of the ScriptableObject class; assets of classes derived from it are taken too.")] string type,
            [ToolParam("The folder of the assets, such as Assets/Data/Weapons.")] string folder,
            [ToolParam("csv or json. Default: what the extension of 'path' tells, otherwise csv.")] string? format = null,
            [ToolParam("The .csv or .json file in Assets to write. Without it the table is in the answer.")] string? path = null,
            [ToolParam("Only these properties, in this order, such as [\"damage\", \"stats\"]; a nested class gives all its columns. Default: all.")]
            string[]? columns = null)
        {
            var assetType = ResolveType(context, type);
            var folderPath = NormalizeFolder(folder);
            RequireFolder(folderPath);
            var target = path == null ? null : ExportTarget(path);
            var kind = ExportFormat(format, target);
            var assets = AssetsOf(assetType, folderPath);
            if (assets.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"There is no {assetType.Name} asset in '{folderPath}'.",
                    "Give the folder that has the .asset files itself; its subfolders are not searched.");
            }

            var table = new Export(context, assets);
            table.FindColumns(columns);
            table.Read();
            var result = new ExportDataTableResult
            {
                Total = assets.Count,
                Key = table.Key,
                Format = kind,
                Skipped = table.Skipped.Count > 0 ? table.Skipped.Take(MaxProblems).ToList() : null,
                SkippedTotal = table.Skipped.Count > 0 ? table.Skipped.Count : (int?)null,
                Note = table.Note()
            };

            if (target == null)
            {
                var length = kind == "json"
                    ? (result.Rows = table.Json()).ToString(Formatting.None).Length
                    : JsonConvert.ToString(result.Csv = table.Csv()).Length;
                if (length > MaxTableText)
                {
                    ToolLog.Trace($"export_data_table refused to answer with {length} characters for {assets.Count} {assetType.Name} of {folderPath}.");
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The table of {assets.Count} assets has {length} characters, more than the {MaxTableText} that an answer can carry.",
                        "Give 'path' to write it to a file in Assets, or ask for fewer 'columns'.");
                }
            }
            else
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                result.Path = target;
                result.Columns = table.Header;
                result.Overwritten = WriteTable(context, target, kind == "json"
                    ? new UTF8Encoding(false).GetBytes(table.Json().ToString(Formatting.Indented))
                    // Spreadsheet programs take a file without this mark for one in the code page of the system.
                    : Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(table.Csv())).ToArray()) ? true : (bool?)null;
            }

            ToolLog.Trace($"export_data_table read {assets.Count} {assetType.Name} of {folderPath}: {table.Header.Count} columns, {table.Skipped.Count} cells "
                          + $"left empty, {(target == null ? "answered" : "written to " + target)} as {kind}.");
            return result;
        }

        // ----- the check of references -----

        [BridgeTool(
            "check_data_references",
            "Finds empty and broken references in the ScriptableObject assets of a folder and its subfolders: fields, array elements and fields of nested "
            + "classes that point to nothing (null) or to an object that is gone (missing). Only the main object of each .asset file is looked at, "
            + "and only what the Inspector shows.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static CheckDataReferencesResult CheckDataReferences(
            ToolContext context,
            [ToolParam("The folder of the assets, such as Assets/Data.")] string folder,
            [ToolParam("Only assets of this ScriptableObject class and of classes derived from it.")] string? type = null,
            [ToolParam("The most references to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var folderPath = NormalizeFolder(folder);
            RequireFolder(folderPath);
            var assetType = string.IsNullOrWhiteSpace(type)
                ? typeof(ScriptableObject)
                : context.Types.Resolve(type!.Trim(), typeof(ScriptableObject));
            var paths = AssetDatabase.FindAssets("", new[] { folderPath })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(AssetExtension, StringComparison.OrdinalIgnoreCase)
                            && AssetDatabase.GetMainAssetTypeAtPath(p) is { } t && assetType.IsAssignableFrom(t))
                .Distinct()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            var found = new List<DataReference>();
            var unreadable = new List<string>();
            var looked = 0;
            for (var i = 0; i < paths.Count; i++)
            {
                if (i % 50 == 0)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    context.ReportProgress((float)i / paths.Count, $"Checking asset {i + 1} of {paths.Count}");
                }

                var asset = AssetDatabase.LoadMainAssetAtPath(paths[i]);
                if (asset == null)
                {
                    ToolLog.Trace($"check_data_references could not load {paths[i]}.");
                    unreadable.Add(paths[i]);
                    continue;
                }

                looked++;
                FindBroken(context, asset, paths[i], found);
            }

            var part = Paging.Slice(found, page, out var next);
            ToolLog.Trace($"check_data_references looked at {looked} {assetType.Name} assets of {folderPath}: {found.Count} empty or missing references.");
            return new CheckDataReferencesResult
            {
                Assets = looked, Total = found.Count, NextCursor = next, References = part,
                Unreadable = unreadable.Count > 0 ? unreadable.Take(MaxProblems).ToList() : null
            };
        }

        private static void FindBroken(ToolContext context, Object asset, string path, List<DataReference> found)
        {
            using var owner = new SerializedObject(asset);
            var property = owner.GetIterator();
            var seen = new HashSet<long>();
            var enter = true;
            while (property.NextVisible(enter))
            {
                enter = MayHoldReferences(property, seen);
                if (property.propertyType != SerializedPropertyType.ObjectReference || property.propertyPath == "m_Script"
                    || property.objectReferenceValue != null)
                {
                    continue;
                }

                var value = context.Properties.Read(asset, property.propertyPath, 0)["value"];
                var problem = value == null || value.Type == JTokenType.Null ? "null"
                    : value is JObject body && body["missing"] != null ? "missing"
                    : null;
                if (problem != null)
                {
                    found.Add(new DataReference { Asset = path, Property = property.propertyPath.Replace(".Array.data[", "["), Problem = problem });
                }
            }
        }

        private static bool MayHoldReferences(SerializedProperty property, HashSet<long> seen)
        {
            if (property.propertyType == SerializedPropertyType.ManagedReference)
            {
                // Objects may refer to each other in a circle: each is looked at once.
                return property.managedReferenceValue != null && seen.Add(property.managedReferenceId);
            }

            if (property.propertyType != SerializedPropertyType.Generic)
            {
                return false;
            }

            if (!property.isArray || property.arraySize == 0)
            {
                return true;
            }

            // Long arrays of numbers, such as the heights of a map, are not walked through.
            var element = property.GetArrayElementAtIndex(0).propertyType;
            return element == SerializedPropertyType.Generic || element == SerializedPropertyType.ObjectReference
                   || element == SerializedPropertyType.ManagedReference;
        }

        // ----- the arguments -----

        private static Type ResolveType(ToolContext context, string type)
        {
            var found = context.Types.Resolve((type ?? "").Trim(), typeof(ScriptableObject));
            if (found == typeof(ScriptableObject) || found.IsAbstract || found.ContainsGenericParameters
                || typeof(EditorWindow).IsAssignableFrom(found) || typeof(UnityEditor.Editor).IsAssignableFrom(found))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"There can be no data asset of the class {found.FullName}.",
                    "Choose a ScriptableObject class of the project that is not abstract.");
            }

            return found;
        }

        private static string NormalizeFolder(string folder)
        {
            var text = (folder ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            var path = string.Equals(text, "Assets", StringComparison.OrdinalIgnoreCase) ? "Assets" : AssetPaths.Normalize(text);
            if (path != "Assets" && !path.StartsWith("Assets/", StringComparison.Ordinal))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{folder}' is not in Assets.", "Data assets are kept in a folder in Assets.");
            }

            if (File.Exists(AssetPaths.FullPath(path)))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is a file, not a folder.");
            }

            // The folder may be given in another case than it has.
            return AssetDatabase.IsValidFolder(path) ? AssetDatabase.GUIDToAssetPath(AssetDatabase.AssetPathToGUID(path)) : path;
        }

        private static void RequireFolder(string folder)
        {
            if (!AssetDatabase.IsValidFolder(folder))
            {
                throw new ToolException(ToolErrorCodes.ObjectNotFound, $"There is no folder '{folder}'.", "Give a folder of the project, such as Assets/Data.");
            }
        }

        // The .asset files right in the folder by their name without the extension, as import_data_table takes them.
        private static Dictionary<string, string> AssetFiles(string folder)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var full = AssetPaths.FullPath(folder);
            if (!AssetDatabase.IsValidFolder(folder) || !Directory.Exists(full))
            {
                return files;
            }

            foreach (var file in Directory.GetFiles(full, "*" + AssetExtension, SearchOption.TopDirectoryOnly))
            {
                var name = System.IO.Path.GetFileName(file);
                files[System.IO.Path.GetFileNameWithoutExtension(file)] = folder + "/" + name;
            }

            return files;
        }

        private static List<(string Name, Object Asset)> AssetsOf(Type type, string folder)
        {
            var assets = new List<(string Name, Object Asset)>();
            foreach (var file in AssetFiles(folder).OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (AssetDatabase.GetMainAssetTypeAtPath(file.Value) is { } found && type.IsAssignableFrom(found)
                    && AssetDatabase.LoadMainAssetAtPath(file.Value) is { } asset && asset != null)
                {
                    assets.Add((file.Key, asset));
                }
            }

            return assets;
        }

        /// <summary>The path of the table file to write; a file that is there is replaced.</summary>
        private static string ExportTarget(string path)
        {
            var target = AssetPaths.Normalize(path);
            var extension = System.IO.Path.GetExtension(target).ToLowerInvariant();
            if (!target.StartsWith("Assets/", StringComparison.Ordinal) || (extension != ".csv" && extension != ".json"))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{path}' is not a .csv or .json file in Assets.", "Give a path such as Assets/Data/weapons.csv.");
            }

            var full = AssetPaths.FullPath(target);
            if (Directory.Exists(full))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{target}' is a folder, not a file.");
            }

            if (File.Exists(full))
            {
                AssetPaths.RequireWritable(target);
            }
            else
            {
                AssetPaths.RequireFree(target);
            }

            return target;
        }

        private static string ExportFormat(string? format, string? target)
        {
            var fromPath = target == null ? null : System.IO.Path.GetExtension(target).TrimStart('.').ToLowerInvariant();
            var kind = string.IsNullOrWhiteSpace(format) ? fromPath ?? "csv" : format!.Trim().ToLowerInvariant();
            if (kind != "csv" && kind != "json")
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'format' must be csv or json, not '{format}'.");
            }

            if (fromPath != null && kind != fromPath)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'format' is {kind}, but '{target}' ends with .{fromPath}.",
                    "Leave 'format' out, or give 'path' the matching extension.");
            }

            return kind;
        }

        /// <returns>True when the file was there before.</returns>
        private static bool WriteTable(ToolContext context, string path, byte[] content)
        {
            var folder = path.Substring(0, path.LastIndexOf('/'));
            if (!AssetDatabase.IsValidFolder(folder))
            {
                AssetEditTools.CreateFolder(context, folder);
            }

            var full = AssetPaths.FullPath(path);
            var existed = File.Exists(full);
            if (existed)
            {
                context.Files.Backup(path);
            }
            else
            {
                context.Files.RegisterCreated(path);
            }

            try
            {
                FileSwap.Write(full, content);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{path}' could not be written: {e.Message}", "Close the program that holds the file.");
            }

            AssetDatabase.ImportAsset(path);
            return existed;
        }

        private static Table Load(string? source, JObject[]? rows, string? format)
        {
            if ((source == null) == (rows == null))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    source == null ? "Neither 'source' nor 'rows' is given." : "Both 'source' and 'rows' are given.",
                    "Give the path of a table file in 'source', or the rows themselves in 'rows'.");
            }

            var table = rows != null ? FromObjects(rows, "rows") : FromFile(source!, format);
            if (table.Rows.Count == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The table in {table.Origin} has no rows.", "Give at least one row under the header.");
            }

            if (table.Rows.Count > MaxRows)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The table in {table.Origin} has {table.Rows.Count} rows, more than {MaxRows}. Nothing was changed.",
                    $"Split it into tables of at most {MaxRows} rows, such as by folder.");
            }

            return table;
        }

        private static Table FromFile(string source, string? format)
        {
            var path = AssetPaths.Normalize(source);
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{source}' is not in Assets.", "Put the table file into Assets first, such as with import_asset.");
            }

            var full = AssetPaths.FullPath(path);
            if (!File.Exists(full))
            {
                throw new ToolException(ToolErrorCodes.ObjectNotFound, $"There is no file '{path}'.", "Give the path of a .csv or .json file in Assets.");
            }

            var kind = (string.IsNullOrWhiteSpace(format) ? System.IO.Path.GetExtension(path).TrimStart('.') : format!).Trim().ToLowerInvariant();
            if (kind != "csv" && kind != "json")
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    string.IsNullOrWhiteSpace(format) ? $"'{path}' is neither a .csv nor a .json file." : $"'format' must be csv or json, not '{format}'.",
                    "Give 'format': csv or json.");
            }

            string text;
            try
            {
                text = File.ReadAllText(full);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, $"'{path}' could not be read: {e.Message}");
            }

            if (kind == "csv")
            {
                return FromCsv(text, path);
            }

            JToken parsed;
            try
            {
                parsed = ParseJson(text);
            }
            catch (JsonReaderException e)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{path}' is not valid JSON: {e.Message}");
            }

            if (!(parsed is JArray array) || array.Any(item => !(item is JObject)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{path}' must be an array of objects, one for each row.", "Write it as [{\"name\": \"Sword\", \"damage\": 10}, ...].");
            }

            return FromObjects(array.Cast<JObject>().ToArray(), path);
        }

        private static Table FromCsv(string text, string origin)
        {
            var parsed = CsvTable.Parse(text);
            var table = new Table(origin);
            if (parsed.Count == 0)
            {
                return table;
            }

            var header = parsed[0].Cells.Select(c => c.Trim()).ToList();
            var duplicate = header.Where(h => h.Length > 0).GroupBy(h => h, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The column '{duplicate.Key}' is in the header of {origin} twice.");
            }

            table.Columns.AddRange(header.Where(h => h.Length > 0));
            foreach (var row in parsed.Skip(1))
            {
                var values = new Dictionary<string, JToken>(StringComparer.Ordinal);
                for (var i = 0; i < header.Count; i++)
                {
                    // An empty cell leaves the property as it is.
                    if (header[i].Length > 0 && row.Cells[i].Length > 0)
                    {
                        values[header[i]] = new JValue(row.Cells[i]);
                    }
                }

                table.Rows.Add(new TableRow(row.Number, values));
            }

            return table;
        }

        private static Table FromObjects(IReadOnlyList<JObject> rows, string origin)
        {
            var table = new Table(origin);
            for (var i = 0; i < rows.Count; i++)
            {
                var values = new Dictionary<string, JToken>(StringComparer.Ordinal);
                foreach (var member in rows[i].Properties())
                {
                    var name = member.Name.Trim();
                    if (name.Length == 0 || member.Value.Type == JTokenType.Null)
                    {
                        continue;
                    }

                    if (!table.Columns.Contains(name))
                    {
                        table.Columns.Add(name);
                    }

                    values[name] = member.Value;
                }

                table.Rows.Add(new TableRow(i + 1, values));
            }

            return table;
        }

        // As JToken.Parse, but a text that looks like a date stays the text that it is.
        private static JToken ParseJson(string text)
        {
            using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
            var parsed = JToken.ReadFrom(reader);
            while (reader.Read())
            {
                // Throws for anything but a comment after the value.
            }

            return parsed;
        }

        // ----- the table -----

        private sealed class Table
        {
            public Table(string origin)
            {
                Origin = origin;
            }

            /// <summary>The file, or "rows" for rows of the call.</summary>
            public string Origin { get; }

            public List<string> Columns { get; } = new List<string>();

            public List<TableRow> Rows { get; } = new List<TableRow>();
        }

        private sealed class TableRow
        {
            public TableRow(int number, Dictionary<string, JToken> values)
            {
                Number = number;
                Values = values;
            }

            /// <summary>As a spreadsheet numbers it, the header being 1; in an array of objects, from 1.</summary>
            public int Number { get; }

            /// <summary>By column; what is empty is left out.</summary>
            public Dictionary<string, JToken> Values { get; }
        }

        private enum Kind
        {
            Other,
            String,
            Integer,
            Real,
            Boolean,
            Enum,
            Reference,
            Array
        }

        private sealed class Column
        {
            public Column(string name, Kind kind, Kind element)
            {
                Name = name;
                Kind = kind;
                Element = element;
            }

            public string Name { get; }

            public Kind Kind { get; }

            /// <summary>The kind of the elements of an array.</summary>
            public Kind Element { get; }
        }

        private sealed class Planned
        {
            public Planned(TableRow row, string key, string path, Object copy, Object? existing)
            {
                Row = row;
                Key = key;
                Path = path;
                Copy = copy;
                Existing = existing;
            }

            public TableRow Row { get; }

            public string Key { get; }

            public string Path { get; }

            /// <summary>The new asset itself, or a copy of the existing one with the values of the row.</summary>
            public Object Copy { get; }

            public Object? Existing { get; }

            public bool Changed { get; set; }

            public string Change => Existing == null ? "created" : Changed ? "updated" : "unchanged";
        }

        /// <summary>One call: the check of every row on copies, then the writing.</summary>
        private sealed class Import : IDisposable
        {
            private readonly ToolContext _context;
            private readonly Type _type;
            private readonly string _folder;
            private readonly string _key;
            private readonly Table _table;
            private readonly List<Column> _columns = new List<Column>();
            private readonly List<string> _unknown = new List<string>();
            private readonly List<Planned> _planned = new List<Planned>();
            private readonly List<string> _problems = new List<string>();
            private readonly List<string> _hints = new List<string>();
            private readonly List<string> _notInTable = new List<string>();
            private ScriptableObject? _scratch;

            public Import(ToolContext context, Type type, string folder, string key, Table table)
            {
                _context = context;
                _type = type;
                _folder = folder;
                _key = key;
                _table = table;
            }

            /// <exception cref="ToolException">Something in the table is wrong; nothing was changed.</exception>
            public void Check()
            {
                _scratch = NewInstance();
                FindColumns();
                var existing = AssetFiles(_folder);
                var conflicts = new List<string>();
                var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < _table.Rows.Count; i++)
                {
                    if (i % 50 == 0)
                    {
                        _context.CancellationToken.ThrowIfCancellationRequested();
                        _context.ReportProgress(0.9f * i / _table.Rows.Count, $"Checking row {i + 1} of {_table.Rows.Count}");
                    }

                    var row = _table.Rows[i];
                    var key = KeyOf(row);
                    if (key == null)
                    {
                        continue;
                    }

                    if (keys.TryGetValue(key, out var first))
                    {
                        Problem(row, _key, $"'{key}' is the key of row {first} too; keys must differ also in the case of letters.");
                        continue;
                    }

                    keys[key] = row.Number;
                    var path = existing.TryGetValue(key, out var found) ? found : _folder + "/" + key + AssetExtension;
                    Object? asset = null;
                    if (found != null)
                    {
                        var mainType = AssetDatabase.GetMainAssetTypeAtPath(found);
                        asset = mainType != null && _type.IsAssignableFrom(mainType) ? AssetDatabase.LoadMainAssetAtPath(found) : null;
                        if (asset == null)
                        {
                            conflicts.Add($"row {row.Number}: '{found}' is {(mainType == null ? "not an asset that Unity knows" : $"a {mainType.Name}")}, not a {_type.Name}");
                            continue;
                        }
                    }
                    else
                    {
                        try
                        {
                            AssetPaths.RequireFree(path);
                        }
                        catch (ToolException e)
                        {
                            conflicts.Add($"row {row.Number}: {e.Message}");
                            continue;
                        }
                    }

                    var copy = asset != null ? CopyOf(asset) : NewInstance();
                    var planned = new Planned(row, key, path, copy, asset);
                    _planned.Add(planned);
                    Fill(planned);

                    // An asset that the table does not change is not written, so it may be locked by version control.
                    if (planned.Changed)
                    {
                        AssetPaths.RequireWritable(path);
                    }
                }

                // The writes of the check are no work that the user could undo.
                foreach (var planned in _planned)
                {
                    Undo.ClearUndo(planned.Copy);
                }

                if (conflicts.Count > 0)
                {
                    ToolLog.Trace($"import_data_table refused {_table.Origin} for {_folder}: {conflicts.Count} files in the way, the first: {ToolLog.Short(conflicts[0])}");
                    throw new ToolException(
                        ToolErrorCodes.AssetExists,
                        $"{Listed(conflicts)}. Nothing was changed.",
                        "Give these rows other keys, or move the files that are in the way.");
                }

                if (_problems.Count > 0)
                {
                    ToolLog.Trace($"import_data_table refused {_table.Origin} for {_folder}: {_problems.Count} problems, the first: {ToolLog.Short(_problems[0])}");
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The table has {_problems.Count} {(_problems.Count == 1 ? "problem" : "problems")}, so nothing was changed: {Listed(_problems)}.",
                        _hints.Count > 0 ? string.Join(" ", _hints.Distinct().Take(3)) : null);
                }

                var named = new HashSet<string>(_planned.Select(p => p.Path), StringComparer.OrdinalIgnoreCase);
                _notInTable.AddRange(existing.Values
                    .Where(p => !named.Contains(p) && AssetDatabase.GetMainAssetTypeAtPath(p) is { } t && _type.IsAssignableFrom(t))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            }

            public ImportDataTableResult Describe()
            {
                return new ImportDataTableResult
                {
                    Created = _planned.Count(p => p.Existing == null),
                    Updated = _planned.Count(p => p.Existing != null && p.Changed),
                    Unchanged = _planned.Count(p => p.Existing != null && !p.Changed),
                    Assets = _planned.Take(MaxListed).Select(p => new DataTableAsset { Key = p.Key, Path = p.Path, Change = p.Change }).ToList(),
                    NotInTable = _notInTable.Take(MaxListed).ToList(),
                    NotInTableTotal = _notInTable.Count,
                    UnknownColumns = _unknown.Count > 0 ? _unknown : null
                };
            }

            /// <exception cref="ToolException">Unity has failed to write an asset; the message names those that were written before.</exception>
            public void Write()
            {
                var created = _planned.Where(p => p.Existing == null).ToList();
                var updated = _planned.Where(p => p.Existing != null && p.Changed).ToList();
                if (created.Count == 0 && updated.Count == 0)
                {
                    return;
                }

                // What the user has changed in these assets and not saved goes into the copies for the undo.
                AssetEditTools.SavePending(updated.Select(p => p.Path).ToArray());
                if (!AssetDatabase.IsValidFolder(_folder))
                {
                    AssetEditTools.CreateFolder(_context, _folder);
                }

                var written = new List<string>();
                foreach (var planned in updated)
                {
                    _context.Files.Backup(planned.Path);
                    var asset = planned.Existing!;
                    try
                    {
                        planned.Copy.name = asset.name;
                        EditorUtility.CopySerialized(planned.Copy, asset);
                        EditorUtility.SetDirty(asset);
                        Save(asset, planned.Path, written);
                    }
                    catch (Exception)
                    {
                        // The file on the disk is as it was, so after the restore of the copy Unity would not read it again, and the values would stay in the memory.
                        Resources.UnloadAsset(asset);
                        AssetDatabase.ImportAsset(planned.Path, ImportAssetOptions.ForceUpdate);
                        throw;
                    }

                    written.Add(planned.Path);
                }

                AssetDatabase.StartAssetEditing();
                try
                {
                    for (var i = 0; i < created.Count; i++)
                    {
                        if (i % 50 == 0)
                        {
                            _context.ReportProgress(0.9f + 0.1f * i / created.Count, $"Creating {created[i].Path}");
                        }

                        _context.Files.RegisterCreated(created[i].Path);
                        AssetDatabase.CreateAsset(created[i].Copy, created[i].Path);
                        written.Add(created[i].Path);
                    }
                }
                finally
                {
                    AssetDatabase.StopAssetEditing();
                }

                // Until the editing stops, Unity does not import what it has created.
                foreach (var planned in created)
                {
                    if (!AssetDatabase.Contains(planned.Copy))
                    {
                        throw Failed(planned.Path, "create", written);
                    }

                    // As create_asset does: otherwise undo_operation would take what Unity has not saved for the work of the user.
                    Save(planned.Copy, planned.Path, written);
                }
            }

            public void Dispose()
            {
                foreach (var copy in _planned.Select(p => p.Copy).Append(_scratch))
                {
                    // A copy that has become an asset belongs to the project now, even when a later one has failed.
                    if (copy != null && !EditorUtility.IsPersistent(copy))
                    {
                        Undo.ClearUndo(copy);
                        Object.DestroyImmediate(copy);
                    }
                }
            }

            // ----- the check -----

            private ScriptableObject NewInstance()
            {
                var instance = ScriptableObject.CreateInstance(_type);
                if (instance == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create an object of the class {_type.FullName}.", "The reason is in the Unity console.");
                }

                if (MonoScript.FromScriptableObject(instance) == null)
                {
                    Object.DestroyImmediate(instance);
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"Unity finds no script file for the class {_type.FullName}, so its assets could not be loaded again.",
                        "The class must be in a file with the same name.");
                }

                return instance;
            }

            // Not Object.Instantiate: it would point a reference of the asset to itself at the copy, and the copy would be written back.
            private static ScriptableObject CopyOf(Object asset)
            {
                var copy = ScriptableObject.CreateInstance(asset.GetType());
                EditorUtility.CopySerialized(asset, copy);
                return copy;
            }

            private void FindColumns()
            {
                foreach (var name in _table.Columns)
                {
                    if (name == "m_Script" || name == "m_Name")
                    {
                        throw new ToolException(
                            ToolErrorCodes.InvalidArguments,
                            $"The column '{name}' cannot be written: {(name == "m_Name" ? "the name of an asset is its file name, which the key column gives" : "the class is given by 'type'")}.",
                            "Remove the column.");
                    }

                    JObject reading;
                    try
                    {
                        reading = _context.Properties.Read(_scratch!, name, 0);
                    }
                    catch (ToolException)
                    {
                        if (name != _key)
                        {
                            _unknown.Add(name);
                        }

                        continue;
                    }

                    var kind = KindOf(reading);
                    _columns.Add(new Column(name, kind, kind == Kind.Array ? ElementKind(name) : Kind.Other));
                }
            }

            private static Kind KindOf(JObject reading)
            {
                var type = (string?)reading["type"] ?? "";
                var value = reading["value"];
                return type == "string" || type == "char" ? Kind.String
                    : type.StartsWith(ReferencePrefix, StringComparison.Ordinal) ? Kind.Reference
                    : type.StartsWith("enum:", StringComparison.Ordinal) ? Kind.Enum
                    : type.EndsWith("[]", StringComparison.Ordinal) ? Kind.Array
                    : type == "float" || type == "double" ? Kind.Real
                    : value?.Type == JTokenType.Integer ? Kind.Integer
                    : value?.Type == JTokenType.Float ? Kind.Real
                    : value?.Type == JTokenType.Boolean ? Kind.Boolean
                    : Kind.Other;
            }

            // Unity tells the type of the elements only of one that exists: the scratch object gets one.
            private Kind ElementKind(string column)
            {
                try
                {
                    _context.Properties.Write(_scratch!, column + ".Array.size", 1);
                    var kind = KindOf(_context.Properties.Read(_scratch!, column + "[0]", 0));
                    return kind == Kind.Array ? Kind.Other : kind;
                }
                catch (ToolException)
                {
                    return Kind.Other;
                }
            }

            private string? KeyOf(TableRow row)
            {
                if (!row.Values.TryGetValue(_key, out var token))
                {
                    Problem(row, _key, "the key is empty.");
                    return null;
                }

                var key = token.Type == JTokenType.String ? ((string)token!).Trim()
                    : token.Type == JTokenType.Integer ? Convert.ToString(((JValue)token).Value, CultureInfo.InvariantCulture)!
                    : null;
                if (key == null || key.Length == 0)
                {
                    Problem(row, _key, key == null ? $"the key must be text, not {Short(token)}." : "the key is empty.");
                    return null;
                }

                if (key.IndexOf('/') >= 0 || key.IndexOf('\\') >= 0)
                {
                    Problem(row, _key, $"'{key}' cannot be a file name: it has a '{(key.IndexOf('/') >= 0 ? '/' : '\\')}'.", "A key names a file in the folder, not a folder.");
                    return null;
                }

                try
                {
                    AssetPaths.Normalize(_folder + "/" + key + AssetExtension);
                }
                catch (ToolException e)
                {
                    Problem(row, _key, $"'{key}' cannot be a file name. {e.Message}");
                    return null;
                }

                return key;
            }

            private void Fill(Planned planned)
            {
                var row = planned.Row;
                var values = new Dictionary<string, JToken?>(StringComparer.Ordinal);
                foreach (var column in _columns)
                {
                    if (!row.Values.TryGetValue(column.Name, out var given))
                    {
                        continue;
                    }

                    try
                    {
                        var value = ValueOf(given, column.Kind, column.Element);
                        if (value != null)
                        {
                            CheckReferences(value, column);
                            values[column.Name] = value;
                        }
                    }
                    catch (ToolException e)
                    {
                        Problem(row, column.Name, e.Message, e.Hint);
                    }
                }

                if (values.Count == 0)
                {
                    return;
                }

                var before = _problems.Count;
                try
                {
                    PropertyWrites.Write(_context, planned.Copy, values);
                }
                catch (ToolException all)
                {
                    // Nothing was written: once more one by one, to tell the column of each mistake.
                    foreach (var value in values)
                    {
                        try
                        {
                            _context.Properties.Write(planned.Copy, value.Key, value.Value ?? JValue.CreateNull());
                        }
                        catch (ToolException e)
                        {
                            Problem(row, value.Key, e.Message, e.Hint);
                        }
                    }

                    if (_problems.Count == before)
                    {
                        Problem(row, string.Join(", ", values.Keys), all.Message, all.Hint);
                    }
                }

                if (_problems.Count == before)
                {
                    CheckWrittenReferences(planned, values.Keys);
                }

                if (planned.Existing != null && _problems.Count == before)
                {
                    planned.Changed = values.Keys.Any(path => Differs(planned.Copy, planned.Existing, path));
                }
            }

            // A JSON cell, such as of a nested class, may hold references too, and the writer lets them into an object that is no asset yet.
            private void CheckWrittenReferences(Planned planned, IEnumerable<string> columns)
            {
                using var written = new SerializedObject(planned.Copy);
                foreach (var column in columns)
                {
                    var property = written.FindProperty(Indexes.Replace(column.Trim(), ".Array.data[$1]"));
                    if (property == null)
                    {
                        continue;
                    }

                    var end = property.GetEndProperty();
                    var seen = new HashSet<long>();
                    do
                    {
                        if (property.propertyType == SerializedPropertyType.ObjectReference && property.objectReferenceValue is { } target && target != null
                            && !EditorUtility.IsPersistent(target))
                        {
                            Problem(planned.Row, column, $"'{target.name}' in it is an object of a scene, and an asset cannot keep a reference to it.", SceneHint);
                            break;
                        }
                    }
                    while (property.Next(property.propertyType == SerializedPropertyType.ManagedReference
                                             ? property.managedReferenceValue != null && seen.Add(property.managedReferenceId)
                                             : property.propertyType == SerializedPropertyType.Generic)
                           && !SerializedProperty.EqualContents(property, end));
                }
            }

            private bool Differs(Object copy, Object existing, string path)
            {
                var after = _context.Properties.Read(copy, path, CompareDepth);
                var before = _context.Properties.Read(existing, path, CompareDepth);
                if (!JToken.DeepEquals(after["value"], before["value"]))
                {
                    return true;
                }

                if (after["truncated"] == null)
                {
                    return false;
                }

                // The reading shows only a part of a long array or text: Unity compares the whole.
                var property = Indexes.Replace(path.Trim(), ".Array.data[$1]");
                using var changed = new SerializedObject(copy);
                using var original = new SerializedObject(existing);
                return !SerializedProperty.DataEquals(changed.FindProperty(property), original.FindProperty(property));
            }

            /// <returns>Null when the value leaves the property as it is.</returns>
            private static JToken? ValueOf(JToken given, Kind kind, Kind element)
            {
                if (given.Type != JTokenType.String || kind == Kind.String)
                {
                    return given;
                }

                var text = (string)given!;
                if (text.Length == 0)
                {
                    return null;
                }

                var trimmed = text.Trim();
                if (kind != Kind.Reference && (trimmed.StartsWith("[", StringComparison.Ordinal) || trimmed.StartsWith("{", StringComparison.Ordinal)))
                {
                    try
                    {
                        return ParseJson(trimmed);
                    }
                    catch (JsonReaderException e)
                    {
                        throw new ToolException(ToolErrorCodes.InvalidArguments, $"{Quoted(text)} is not valid JSON: {e.Message}");
                    }
                }

                return kind == Kind.Array ? new JArray(text.Split('|').Select(part => Cell(part, element))) : Cell(text, kind);
            }

            private static JToken Cell(string text, Kind kind)
            {
                var trimmed = text.Trim();
                switch (kind)
                {
                    case Kind.Integer:
                        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                        {
                            return new JValue(whole);
                        }

                        // The property tells that it wants a whole number, and which.
                        return decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                            ? new JValue(number)
                            : throw NotANumber(text);
                    case Kind.Real:
                        if (trimmed == "Infinity" || trimmed == "-Infinity")
                        {
                            return new JValue(trimmed);
                        }

                        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)
                            ? new JValue(real)
                            : throw NotANumber(text);
                    case Kind.Boolean:
                        return trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1" ? new JValue(true)
                            : trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0" ? new JValue(false)
                            : throw new ToolException(ToolErrorCodes.InvalidArguments, $"{Quoted(text)} is not true or false.");
                    case Kind.Enum:
                        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? new JValue(index) : new JValue(trimmed);
                    case Kind.Reference:
                        return trimmed == "null" ? JValue.CreateNull() : new JValue(trimmed);
                    default:
                        return new JValue(text);
                }
            }

            // The tool writes assets: a reference to an object of a scene would be lost when the asset is saved.
            private void CheckReferences(JToken value, Column column)
            {
                if (column.Kind == Kind.Reference)
                {
                    CheckReference(value is JObject body ? body["id"] : value);
                }
                else if (column.Kind == Kind.Array && column.Element == Kind.Reference && value is JArray items)
                {
                    foreach (var item in items)
                    {
                        CheckReference(item is JObject body ? body["id"] : item);
                    }
                }
            }

            private void CheckReference(JToken? reference)
            {
                if (reference == null || reference.Type != JTokenType.String)
                {
                    // The property itself tells what is wrong with it.
                    return;
                }

                var text = ((string)reference!).Trim();
                if (GuidPattern.IsMatch(text))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{text}' is a guid; a reference is the path of an asset.",
                        "Give the asset path, such as Assets/Art/Sword.png, or a place in a prefab, such as Assets/Enemy.prefab#/Enemy/Weapon.");
                }

                var found = _context.Objects.Resolve<Object>(text);
                if (!EditorUtility.IsPersistent(found))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'{text}' is an object of a scene, and an asset cannot keep a reference to it.",
                        SceneHint);
                }
            }

            private void Problem(TableRow row, string column, string message, string? hint = null)
            {
                _problems.Add($"row {row.Number}, column {column}: {message.TrimEnd('.')}");
                if (hint != null)
                {
                    _hints.Add(hint);
                }
            }

            private void Save(Object asset, string path, List<string> written)
            {
                AssetDatabase.SaveAssetIfDirty(asset);
                if (EditorUtility.IsDirty(asset))
                {
                    throw Failed(path, "save", written);
                }
            }

            /// <param name="written">The files written in this call; the one that failed is left out of the message.</param>
            private ToolException Failed(string path, string verb, List<string> written)
            {
                var others = written.Where(w => w != path).ToList();
                ToolLog.Trace($"import_data_table could not {verb} {path} from {_table.Origin}; {others.Count} other files of {_folder} were written in this call.");
                return new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity could not {verb} '{path}'. Other files written in this call, {others.Count} in all: "
                    + (others.Count == 0 ? "none" : string.Join(", ", others.Take(MaxProblems)) + (others.Count > MaxProblems ? ", ..." : "")) + ".",
                    "The reason is in the Unity console.");
            }
        }

        // ----- the table of an export -----

        private sealed class Export
        {
            private readonly ToolContext _context;
            private readonly List<(string Name, Object Asset)> _assets;
            private readonly List<string> _columns = new List<string>();

            // By asset, then by column; a cell that stays empty is not there.
            private readonly List<Dictionary<string, JToken>> _rows = new List<Dictionary<string, JToken>>();

            public Export(ToolContext context, List<(string Name, Object Asset)> assets)
            {
                _context = context;
                _assets = assets;
            }

            public string Key { get; private set; } = DefaultKey;

            public List<string> Skipped { get; } = new List<string>();

            public List<string> Header => _columns.Prepend(Key).ToList();

            public void FindColumns(string[]? wanted)
            {
                var all = new List<string>();
                var taken = new HashSet<string>(StringComparer.Ordinal);
                var keys = new List<string> { DefaultKey, "file", "fileName", "assetFile" };
                foreach (var (_, asset) in _assets)
                {
                    using var owner = new SerializedObject(asset);

                    // A property of the class cannot name the files too: import_data_table would write them into it.
                    keys.RemoveAll(key => owner.FindProperty(key) != null);
                    foreach (var field in ChildrenOf(owner.GetIterator()))
                    {
                        if (field.propertyPath == "m_Script" || field.propertyPath == "m_Name" || !field.editable)
                        {
                            continue;
                        }

                        var nested = field.propertyType == SerializedPropertyType.Generic && !field.isArray && !field.isFixedBuffer;
                        foreach (var column in nested ? ChildrenOf(field).Select(c => c.propertyPath) : new[] { field.propertyPath })
                        {
                            if (taken.Add(column))
                            {
                                all.Add(column);
                            }
                        }
                    }
                }

                Key = keys.Count > 0
                    ? keys[0]
                    : throw new ToolException(ToolErrorCodes.InvalidArguments, "The class has properties with all the names of the column for the file names.");
                if (wanted == null)
                {
                    _columns.AddRange(all);
                    return;
                }

                var unknown = new List<string>();
                foreach (var name in wanted.Select(n => (n ?? "").Trim()).Where(n => n != Key))
                {
                    var matches = all.Where(c => c == name || c.StartsWith(name + ".", StringComparison.Ordinal)).ToList();
                    if (matches.Count == 0)
                    {
                        unknown.Add(name);
                    }

                    _columns.AddRange(matches.Where(c => !_columns.Contains(c)));
                }

                if (unknown.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"The assets have no property {string.Join(", ", unknown.Take(MaxProblems).Select(n => $"'{n}'"))} to export.",
                        $"Properties: {string.Join(", ", all.Take(MaxListed))}{(all.Count > MaxListed ? ", ..." : "")}.");
                }
            }

            public void Read()
            {
                for (var i = 0; i < _assets.Count; i++)
                {
                    if (i % 50 == 0)
                    {
                        _context.CancellationToken.ThrowIfCancellationRequested();
                        _context.ReportProgress((float)i / _assets.Count, $"Reading asset {i + 1} of {_assets.Count}");
                    }

                    var (name, asset) = _assets[i];
                    var row = new Dictionary<string, JToken>(StringComparer.Ordinal);
                    using var owner = new SerializedObject(asset);
                    foreach (var column in _columns)
                    {
                        // A class derived from the given one may have more properties than others.
                        var property = owner.FindProperty(column);
                        if (property == null)
                        {
                            continue;
                        }

                        if (!TryValue(asset, property, 0, out var value, out var why))
                        {
                            Skipped.Add($"{AssetDatabase.GetAssetPath(asset)}, column {column}: {why}");
                        }
                        else if (value.Type != JTokenType.Null)
                        {
                            row[column] = value;
                        }
                    }

                    _rows.Add(row);
                }
            }

            public string Csv()
            {
                var lines = new List<IReadOnlyList<string>> { Header };
                for (var i = 0; i < _rows.Count; i++)
                {
                    var row = _rows[i];
                    lines.Add(_columns.Select(c => row.TryGetValue(c, out var value) ? CellText(value) : "").Prepend(_assets[i].Name).ToList());
                }

                return CsvTable.Write(lines);
            }

            public JArray Json()
            {
                return new JArray(_rows.Select((row, i) => new JObject(
                    _columns.Where(row.ContainsKey).Select(c => new JProperty(c, row[c])).Prepend(new JProperty(Key, _assets[i].Name)))));
            }

            public string? Note()
            {
                var notes = new List<string>();
                if (Key != DefaultKey)
                {
                    notes.Add($"The class has a property '{DefaultKey}', so the column with the file names is '{Key}': give it as 'key' to import_data_table.");
                }

                var classes = _assets.Select(a => a.Asset.GetType()).Distinct().Count();
                if (classes > 1)
                {
                    notes.Add($"The assets are of {classes} classes: import_data_table writes only the columns of the class given as its 'type', "
                              + "and lists the others as unknown columns.");
                }

                if (_assets.Count > MaxRows)
                {
                    notes.Add($"import_data_table takes at most {MaxRows} rows: split the table before the import.");
                }

                return notes.Count > 0 ? string.Join(" ", notes) : null;
            }

            /// <returns>False, with the reason, when the value could not be written back as it is.</returns>
            private bool TryValue(Object asset, SerializedProperty property, int level, out JToken value, out string why)
            {
                value = JValue.CreateNull();
                why = "";
                if (level > MaxNesting)
                {
                    why = "it is nested too deep";
                    return false;
                }

                if (property.propertyType == SerializedPropertyType.String)
                {
                    // The whole text: a reading would cut a long one.
                    value = new JValue(property.stringValue ?? "");
                    return true;
                }

                var generic = property.propertyType == SerializedPropertyType.Generic;
                if (generic && property.isArray)
                {
                    // Element by element: a reading would cut a long array.
                    var items = new JArray();
                    for (var i = 0; i < property.arraySize; i++)
                    {
                        if (!TryValue(asset, property.GetArrayElementAtIndex(i), level + 1, out var item, out why))
                        {
                            return false;
                        }

                        items.Add(item);
                    }

                    value = items;
                    return true;
                }

                if ((generic && !property.isFixedBuffer) || property.propertyType == SerializedPropertyType.ManagedReference)
                {
                    var members = new JObject();
                    if (!generic)
                    {
                        var instance = property.managedReferenceValue;
                        if (instance == null)
                        {
                            return true;
                        }

                        members["$type"] = instance.GetType().FullName;
                    }

                    foreach (var child in ChildrenOf(property))
                    {
                        if (!TryValue(asset, child, level + 1, out var member, out why))
                        {
                            return false;
                        }

                        members[child.name] = member;
                    }

                    value = members;
                    return true;
                }

                var reading = _context.Properties.Read(asset, property.propertyPath, 0);
                var read = reading["value"] ?? JValue.CreateNull();
                if (reading["truncated"] != null)
                {
                    why = "it cannot be read in full";
                    return false;
                }

                if (property.propertyType == SerializedPropertyType.ObjectReference || property.propertyType == SerializedPropertyType.ExposedReference
                    || property.propertyType == SerializedPropertyType.EntityId)
                {
                    return TryReference(read, (string?)reading["type"] ?? "", out value, out why);
                }

                // A number instead of names, such as 0 in an enum that starts at 1, is refused when it is written. An empty cell
                // leaves 0 as it is; inside a JSON cell it cannot be left out. A [Flags] enum takes 0 and -1 without names.
                if (property.propertyType == SerializedPropertyType.Enum && read.Type == JTokenType.Integer)
                {
                    var number = (long)read;
                    if ((number == 0 || number == -1) && IsFlags(property))
                    {
                        value = read;
                        return true;
                    }

                    why = "it has no name in the enum";
                    return level == 0 && number == 0;
                }

                // The 9 digits of the greatest float read back as a number beyond it, which the writer refuses.
                if (property.propertyType == SerializedPropertyType.Float && property.type == "float" && Math.Abs(property.floatValue) == float.MaxValue)
                {
                    read = new JValue((double)property.floatValue);
                }

                value = read;
                return true;
            }

            private bool TryReference(JToken read, string type, out JToken value, out string why)
            {
                value = JValue.CreateNull();
                why = "";
                if (!(read is JObject body))
                {
                    return true;
                }

                if (body["missing"] != null)
                {
                    why = "the reference is broken, see check_data_references";
                    return false;
                }

                Object target;
                try
                {
                    target = _context.Objects.Resolve<Object>((string)body["id"]!);
                }
                catch (ToolException e)
                {
                    why = e.Message.TrimEnd('.');
                    return false;
                }

                if (!EditorUtility.IsPersistent(target))
                {
                    why = "it refers to an object that is not an asset";
                    return false;
                }

                var declared = type.StartsWith(ReferencePrefix, StringComparison.Ordinal) ? type.Substring(ReferencePrefix.Length) : type;
                value = new JValue(ReferenceText(target, declared));
                return true;
            }

            // What import_data_table resolves to exactly this object again.
            private string ReferenceText(Object target, string declared)
            {
                var path = AssetDatabase.GetAssetPath(target);
                if (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    if (AssetDatabase.IsMainAsset(target))
                    {
                        return path;
                    }

                    // An object in a prefab has a place for its id.
                    var id = _context.Objects.GetId(target);
                    if (id.IndexOf('#') >= 0)
                    {
                        return id;
                    }

                    // The path of a file stands for its only part that fits the property, such as the one sprite of a texture.
                    var kind = target.GetType();
                    var main = AssetDatabase.GetMainAssetTypeAtPath(path);
                    if (kind.Name == declared && main != null && main.Name != declared && main != typeof(GameObject)
                        && AssetDatabase.LoadAllAssetsAtPath(path).Count(o => o != null && o.GetType() == kind) == 1)
                    {
                        return path;
                    }
                }

                return GlobalObjectId.GetGlobalObjectIdSlow(target).ToString();
            }

            // The type of the field by the path of the property; a field that is not found, such as in a [SerializeReference] object, is no [Flags] enum.
            private static bool IsFlags(SerializedProperty property)
            {
                Type? type = property.serializedObject.targetObject.GetType();
                foreach (var part in property.propertyPath.Replace(".Array.data[", "[").Split('.'))
                {
                    var bracket = part.IndexOf('[');
                    var name = bracket < 0 ? part : part.Substring(0, bracket);
                    var field = FieldOf(type, name);
                    if (field == null)
                    {
                        return false;
                    }

                    type = field.FieldType;
                    if (bracket >= 0)
                    {
                        type = type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[0] : null;
                    }

                    if (type == null)
                    {
                        return false;
                    }
                }

                return type.IsEnum && type.IsDefined(typeof(FlagsAttribute), false);
            }

            private static System.Reflection.FieldInfo? FieldOf(Type? type, string name)
            {
                const System.Reflection.BindingFlags Fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                                                             | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
                for (; type != null; type = type.BaseType)
                {
                    if (type.GetField(name, Fields) is { } field)
                    {
                        return field;
                    }
                }

                return null;
            }

            private static IEnumerable<SerializedProperty> ChildrenOf(SerializedProperty parent)
            {
                var node = parent.Copy();
                var depth = node.depth;
                var enter = true;
                while (node.NextVisible(enter) && node.depth > depth)
                {
                    enter = false;
                    yield return node.Copy();
                }
            }

            private static string CellText(JToken value)
            {
                switch (value.Type)
                {
                    case JTokenType.String:
                        return (string)value!;
                    case JTokenType.Boolean:
                        return (bool)value ? "true" : "false";
                    case JTokenType.Integer:
                        return Convert.ToString(((JValue)value).Value, CultureInfo.InvariantCulture)!;
                    case JTokenType.Float:
                        return NumberText(((JValue)value).Value);
                    default:
                        return value.ToString(Formatting.None);
                }
            }

            // Short, and read back as the same number.
            private static string NumberText(object? number)
            {
                if (number is float single)
                {
                    var text = single.ToString("R", CultureInfo.InvariantCulture);
                    return float.Parse(text, CultureInfo.InvariantCulture).Equals(single) ? text : single.ToString("G9", CultureInfo.InvariantCulture);
                }

                var real = Convert.ToDouble(number, CultureInfo.InvariantCulture);
                var shortest = real.ToString("R", CultureInfo.InvariantCulture);
                return double.Parse(shortest, CultureInfo.InvariantCulture).Equals(real) ? shortest : real.ToString("G17", CultureInfo.InvariantCulture);
            }
        }

        // ----- texts -----

        private static string Listed(List<string> items)
        {
            return string.Join("; ", items.Take(MaxProblems)) + (items.Count > MaxProblems ? $"; and {items.Count - MaxProblems} more" : "");
        }

        private static ToolException NotANumber(string text)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, $"{Quoted(text)} is not a number.", "Numbers have a dot before the fraction, such as 1.5.");
        }

        private static string Quoted(string text)
        {
            return "'" + (text.Length > 60 ? text.Substring(0, 60) + "..." : text) + "'";
        }

        private static string Short(JToken token)
        {
            var text = token.ToString(Formatting.None);
            return text.Length > 60 ? text.Substring(0, 60) + "..." : text;
        }
    }
}
