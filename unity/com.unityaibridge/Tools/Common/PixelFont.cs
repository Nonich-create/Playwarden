#nullable enable

using System.Collections.Generic;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Writes short labels into pixels. The editor has no way to draw text into a texture without a window, and a label is
    /// only digits and a few letters, so a font of 5 by 7 pixels is enough.
    /// </summary>
    internal static class PixelFont
    {
        public const int GlyphWidth = 5;
        public const int GlyphHeight = 7;
        private const int Padding = 2;

        private static readonly Dictionary<char, string[]> Glyphs = new Dictionary<char, string[]>
        {
            ['0'] = new[] { ".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###." },
            ['1'] = new[] { "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###." },
            ['2'] = new[] { ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####" },
            ['3'] = new[] { ".###.", "#...#", "....#", "..##.", "....#", "#...#", ".###." },
            ['4'] = new[] { "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#." },
            ['5'] = new[] { "#####", "#....", "####.", "....#", "....#", "#...#", ".###." },
            ['6'] = new[] { ".###.", "#....", "#....", "####.", "#...#", "#...#", ".###." },
            ['7'] = new[] { "#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..." },
            ['8'] = new[] { ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###." },
            ['9'] = new[] { ".###.", "#...#", "#...#", ".####", "....#", "....#", ".###." },
            ['#'] = new[] { ".#.#.", ".#.#.", "#####", ".#.#.", "#####", ".#.#.", ".#.#." },
            ['f'] = new[] { "..##.", ".#..#", ".#...", "###..", ".#...", ".#...", ".#..." },
            ['t'] = new[] { ".#...", ".#...", "####.", ".#...", ".#...", ".#..#", "..##." },
            ['s'] = new[] { ".####", "#....", "#....", ".###.", "....#", "....#", "####." },
            ['='] = new[] { ".....", ".....", "#####", ".....", "#####", ".....", "....." },
            ['.'] = new[] { ".....", ".....", ".....", ".....", ".....", ".##..", ".##.." },
            [':'] = new[] { ".....", ".##..", ".##..", ".....", ".##..", ".##..", "....." },
            ['/'] = new[] { "....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...." },
            ['-'] = new[] { ".....", ".....", ".....", "#####", ".....", ".....", "....." },
            [' '] = new[] { ".....", ".....", ".....", ".....", ".....", ".....", "....." }
        };

        public static bool Has(char c)
        {
            return Glyphs.ContainsKey(c);
        }

        /// <summary>The size in pixels of the label with its padding.</summary>
        public static Vector2Int SizeOf(string text, int scale)
        {
            return new Vector2Int(
                (text.Length * (GlyphWidth + 1) - 1) * scale + 2 * Padding * scale,
                GlyphHeight * scale + 2 * Padding * scale);
        }

        /// <summary>
        /// Puts the text on a darkened box in the top left corner of the picture. The rows of the pixels go from the bottom up,
        /// as in a texture. What does not fit is cut off.
        /// </summary>
        public static void DrawLabel(Color32[] pixels, int width, int height, string text, int scale)
        {
            var box = SizeOf(text, scale);
            for (var y = 0; y < box.y && y < height; y++)
            {
                for (var x = 0; x < box.x && x < width; x++)
                {
                    ref var pixel = ref pixels[((height - 1 - y) * width) + x];
                    pixel = new Color32((byte)(pixel.r / 4), (byte)(pixel.g / 4), (byte)(pixel.b / 4), 255);
                }
            }

            var left = Padding * scale;
            foreach (var c in text)
            {
                if (Glyphs.TryGetValue(c, out var glyph))
                {
                    for (var row = 0; row < GlyphHeight; row++)
                    {
                        for (var column = 0; column < GlyphWidth; column++)
                        {
                            if (glyph[row][column] == '#')
                            {
                                Fill(pixels, width, height, left + (column * scale), (Padding + row) * scale, scale);
                            }
                        }
                    }
                }

                left += (GlyphWidth + 1) * scale;
            }
        }

        private static void Fill(Color32[] pixels, int width, int height, int x, int y, int size)
        {
            for (var dy = 0; dy < size; dy++)
            {
                for (var dx = 0; dx < size; dx++)
                {
                    if (x + dx < width && y + dy < height)
                    {
                        pixels[((height - 1 - (y + dy)) * width) + x + dx] = new Color32(255, 255, 255, 255);
                    }
                }
            }
        }
    }
}
