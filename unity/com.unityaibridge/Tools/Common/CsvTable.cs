#nullable enable

using System.Collections.Generic;
using System.Text;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools
{
    /// <summary>A row of a CSV table.</summary>
    internal readonly struct CsvRow
    {
        public CsvRow(int number, IReadOnlyList<string> cells)
        {
            Number = number;
            Cells = cells;
        }

        /// <summary>
        /// The row as a spreadsheet numbers it: from 1, the header included. Blank rows count, and a cell with line
        /// breaks does not add rows.
        /// </summary>
        public int Number { get; }

        public IReadOnlyList<string> Cells { get; }
    }

    /// <summary>CSV text as in RFC 4180, with a comma, a semicolon or a tab between the cells.</summary>
    internal static class CsvTable
    {
        private const char Quote = '"';
        private const char ByteOrderMark = (char)0xFEFF;

        /// <summary>
        /// The rows of the text. The delimiter is the one that the first row has most of. Rows with nothing but spaces in them
        /// are left out; all other rows have as many cells as the first.
        /// </summary>
        /// <exception cref="ToolException">A quoted cell is not closed or has text after it, or a row has another length.</exception>
        public static List<CsvRow> Parse(string text)
        {
            var rows = new List<CsvRow>();
            var position = text.Length > 0 && text[0] == ByteOrderMark ? 1 : 0;
            char? delimiter = null;
            var number = 0;
            while (position < text.Length)
            {
                number++;
                if (delimiter == null && !IsBlank(text, position))
                {
                    delimiter = DetectDelimiter(text, position);
                }

                var cells = ReadRow(text, ref position, delimiter, number);
                if (cells.TrueForAll(string.IsNullOrWhiteSpace))
                {
                    continue;
                }

                if (rows.Count > 0 && cells.Count != rows[0].Cells.Count)
                {
                    throw Invalid(
                        $"row {number}: {cells.Count} cells, but the first row has {rows[0].Cells.Count}.",
                        "Give every row the same number of cells, and put a cell that has the delimiter in it in quotes.");
                }

                rows.Add(new CsvRow(number, cells));
            }

            return rows;
        }

        /// <summary>The rows as CSV text with commas; a cell is quoted only when it could be read back otherwise.</summary>
        public static string Write(IEnumerable<IReadOnlyList<string>> rows)
        {
            // Semicolons and tabs too: unquoted in the first row, they could be taken for the delimiter.
            var special = new[] { ',', ';', '\t', Quote, '\r', '\n', ByteOrderMark };
            var text = new StringBuilder();
            foreach (var row in rows)
            {
                for (var i = 0; i < row.Count; i++)
                {
                    if (i > 0)
                    {
                        text.Append(',');
                    }

                    var cell = row[i];
                    if (cell.IndexOfAny(special) < 0)
                    {
                        text.Append(cell);
                    }
                    else
                    {
                        text.Append(Quote).Append(cell.Replace("\"", "\"\"")).Append(Quote);
                    }
                }

                text.Append("\r\n");
            }

            return text.ToString();
        }

        /// <summary>Only delimiters and spaces on the line, or nothing: nothing to tell the delimiter by.</summary>
        private static bool IsBlank(string text, int position)
        {
            while (position < text.Length && !IsLineEnd(text[position]))
            {
                if (!IsDelimiter(text[position]) && text[position] != ' ')
                {
                    return false;
                }

                position++;
            }

            return true;
        }

        private static char DetectDelimiter(string text, int position)
        {
            int commas = 0, semicolons = 0, tabs = 0;
            var quoted = false;
            var cellStart = true;
            for (; position < text.Length && (quoted || !IsLineEnd(text[position])); position++)
            {
                var c = text[position];
                if (quoted)
                {
                    // A doubled quote closes the cell here and opens it again with the next character.
                    quoted = c != Quote;
                    cellStart = !quoted;
                }
                else if (c == Quote && cellStart)
                {
                    quoted = true;
                }
                else
                {
                    cellStart = IsDelimiter(c);
                    commas += c == ',' ? 1 : 0;
                    semicolons += c == ';' ? 1 : 0;
                    tabs += c == '\t' ? 1 : 0;
                }
            }

            if (tabs > commas && tabs >= semicolons)
            {
                return '\t';
            }

            return semicolons > commas ? ';' : ',';
        }

        /// <summary>The cells from <paramref name="position"/> to the end of the row, and past the line break.</summary>
        /// <param name="delimiter">Null before the first row with text: such a row is only delimiters, any of them splits it.</param>
        private static List<string> ReadRow(string text, ref int position, char? delimiter, int number)
        {
            var cells = new List<string>();
            while (true)
            {
                cells.Add(position < text.Length && text[position] == Quote
                    ? ReadQuoted(text, ref position, number)
                    : ReadPlain(text, ref position, delimiter));

                if (position >= text.Length)
                {
                    return cells;
                }

                var end = text[position++];
                if (IsLineEnd(end))
                {
                    if (end == '\r' && position < text.Length && text[position] == '\n')
                    {
                        position++;
                    }

                    return cells;
                }

                if (!Separates(end, delimiter))
                {
                    throw Invalid(
                        $"row {number}: text after the closing quote of a cell.",
                        "Write a quote inside a quoted cell twice.");
                }
            }
        }

        private static string ReadPlain(string text, ref int position, char? delimiter)
        {
            var start = position;
            while (position < text.Length && !IsLineEnd(text[position]) && !Separates(text[position], delimiter))
            {
                position++;
            }

            return text.Substring(start, position - start);
        }

        private static string ReadQuoted(string text, ref int position, int number)
        {
            var cell = new StringBuilder();
            position++;
            while (position < text.Length)
            {
                var c = text[position++];
                if (c != Quote)
                {
                    cell.Append(c);
                }
                else if (position < text.Length && text[position] == Quote)
                {
                    cell.Append(Quote);
                    position++;
                }
                else
                {
                    return cell.ToString();
                }
            }

            throw Invalid($"row {number}: a quoted cell is not closed.", "Close the quote at the end of the cell.");
        }

        private static bool Separates(char c, char? delimiter) => delimiter == null ? IsDelimiter(c) : c == delimiter;

        private static bool IsDelimiter(char c) => c == ',' || c == ';' || c == '\t';

        private static bool IsLineEnd(char c) => c == '\r' || c == '\n';

        private static ToolException Invalid(string message, string hint) =>
            new ToolException(ToolErrorCodes.InvalidArguments, message, hint);
    }
}
