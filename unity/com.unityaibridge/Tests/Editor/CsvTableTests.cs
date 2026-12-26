using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;

namespace UnityAiBridge.Editor.Tests
{
    public class CsvTableTests
    {
        private static readonly string Bom = ((char)0xFEFF).ToString();

        [Test]
        public void Quoted_cells_keep_delimiters_and_quotes()
        {
            var rows = Parse("name,note\r\n\"Sword, long\",\"the \"\"best\"\"\"\r\nBow,5\" wide\r\n\"\",x");

            Assert.That(rows, Is.EqualTo(new[]
            {
                new[] { "name", "note" },
                new[] { "Sword, long", "the \"best\"" },
                new[] { "Bow", "5\" wide" },
                new[] { "", "x" },
            }));
        }

        [Test]
        public void A_quoted_cell_keeps_line_breaks_and_counts_as_one_row()
        {
            var rows = CsvTable.Parse("name,note\nSword,\"one\r\ntwo\nthree\"\nBow,x\n");

            Assert.That(rows.Select(row => row.Number), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(rows[1].Cells[1], Is.EqualTo("one\r\ntwo\nthree"));
        }

        [TestCase("a;b;c\n1,5;2;\"x;y\"", "1,5", "x;y", TestName = "Delimiter_semicolon")]
        [TestCase("a\tb\tc\n1,5\t2\tx;y", "1,5", "x;y", TestName = "Delimiter_tab")]
        [TestCase("\"a,b,c\";b;c\n1;2;3", "1", "3", TestName = "Delimiter_not_counted_in_quotes")]
        [TestCase("a \"x;y;z,b,c\n1,2,3", "1", "3", TestName = "Delimiter_after_a_quote_inside_a_cell")]
        public void The_delimiter_is_taken_from_the_first_row(string text, string first, string last)
        {
            var rows = Parse(text);

            Assert.That(rows[0], Has.Length.EqualTo(3));
            Assert.That(rows[1][0], Is.EqualTo(first));
            Assert.That(rows[1][2], Is.EqualTo(last));
        }

        [TestCase("a;b,c\n1,2", 2, "a;b", TestName = "Delimiter_tie_of_comma_and_semicolon")]
        [TestCase("a\tb,c\n1,2", 2, "a\tb", TestName = "Delimiter_tie_of_comma_and_tab")]
        [TestCase("a\tb;c\n1\t2", 2, "a", TestName = "Delimiter_tie_of_tab_and_semicolon")]
        [TestCase("\"a\"\"x;;\",b\n1,2", 2, "a\"x;;", TestName = "Delimiter_after_a_doubled_quote")]
        [TestCase("a,b\r1,2\r", 2, "a", TestName = "Delimiter_with_lines_ended_by_CR")]
        public void The_delimiter_is_chosen_in_the_hard_cases(string text, int columns, string first)
        {
            var rows = Parse(text);

            Assert.That(rows, Has.Count.EqualTo(2));
            Assert.That(rows[0], Has.Length.EqualTo(columns));
            Assert.That(rows[0][0], Is.EqualTo(first));
        }

        [Test]
        public void A_table_of_one_column_has_one_cell_in_a_row()
        {
            Assert.That(Parse("name\nSword\n"), Is.EqualTo(new[] { new[] { "name" }, new[] { "Sword" } }));
        }

        [Test]
        public void The_byte_order_mark_is_not_part_of_the_first_cell()
        {
            Assert.That(Parse(Bom + "name,damage\nSword,5")[0], Is.EqualTo(new[] { "name", "damage" }));
        }

        [Test]
        public void Rows_with_nothing_in_them_are_left_out_but_counted()
        {
            var rows = CsvTable.Parse("\n;;\r\nname;damage\r\n\r\nSword;\r\n;\r\n\r\n");

            Assert.That(rows.Select(row => row.Number), Is.EqualTo(new[] { 3, 5 }));
            Assert.That(rows[1].Cells, Is.EqualTo(new[] { "Sword", "" }));
        }

        [Test]
        public void Rows_of_only_spaces_are_left_out_too()
        {
            var rows = CsvTable.Parse("  \nname,damage\nSword,5\n   \n , \n");

            Assert.That(rows.Select(row => row.Number), Is.EqualTo(new[] { 2, 3 }));
            Assert.That(rows[0].Cells, Is.EqualTo(new[] { "name", "damage" }));
        }

        [Test]
        public void Text_without_cells_has_no_rows()
        {
            Assert.That(CsvTable.Parse(""), Is.Empty);
            Assert.That(CsvTable.Parse(Bom), Is.Empty);
            Assert.That(CsvTable.Parse("\r\n\n"), Is.Empty);
        }

        [TestCase("a,b\n1,2\n1", "row 3: 1 cells, but the first row has 2.", TestName = "Broken_short_row")]
        [TestCase("a,b\n1,2,3", "row 2: 3 cells, but the first row has 2.", TestName = "Broken_long_row")]
        [TestCase("a,b\n\"1,2\n3,4", "row 2: a quoted cell is not closed.", TestName = "Broken_open_quote")]
        [TestCase("a,b\n\"1\"x,2", "row 2: text after the closing quote of a cell.", TestName = "Broken_text_after_a_quote")]
        public void A_broken_table_is_refused_with_its_row(string text, string message)
        {
            var error = Assert.Throws<ToolException>(() => CsvTable.Parse(text));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(error.Message, Is.EqualTo(message));
        }

        [Test]
        public void Only_cells_that_need_it_are_quoted()
        {
            var text = CsvTable.Write(new[]
            {
                new[] { "name", "note" },
                new[] { "Sword, long", "say \"hi\"" },
                new[] { " Bow ", "" },
            });

            Assert.That(text, Is.EqualTo("name,note\r\n\"Sword, long\",\"say \"\"hi\"\"\"\r\n Bow ,\r\n"));
        }

        [Test]
        public void Written_cells_are_read_back_as_they_were()
        {
            var table = new[]
            {
                new[] { "a;b;c;d", "tab\there\tand\there", Bom + "mark" },
                new[] { "line\nbreak", "cr\ronly", "\"quoted\"" },
                new[] { "Меч", "[1,2]", "" },
            };

            Assert.That(Parse(CsvTable.Write(table)), Is.EqualTo(table));
        }

        private static List<string[]> Parse(string text) => CsvTable.Parse(text).Select(row => row.Cells.ToArray()).ToList();
    }
}
