#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TextCore;
using UnityEngine.TextCore.LowLevel;

namespace Playwarden.Tools.UGui
{
    /// <summary>Which letters a font asset of TextMesh Pro cannot draw. validate_ui and check_font_glyphs share it.</summary>
    internal static class FontGlyphs
    {
        // Only what looks like a tag: TextMesh Pro draws '<50 HP>' and 'HP < 50' as they are.
        private static readonly Regex Tag = new Regex(@"</?(?:[A-Za-z][A-Za-z0-9-]*|#[0-9A-Fa-f]+)(?:[\s=][^<>]*)?>", RegexOptions.CultureInvariant);

        /// <summary>The code points of the text that have something to draw, one for every place; without the rich text tags when there are some.</summary>
        public static IEnumerable<uint> Letters(string? text, bool richText)
        {
            var written = string.IsNullOrEmpty(text) ? "" : richText ? Tag.Replace(text!, "") : text!;
            for (var i = 0; i < written.Length; i++)
            {
                var pair = char.IsHighSurrogate(written[i]) && i + 1 < written.Length && char.IsLowSurrogate(written[i + 1]);
                var letter = pair ? (uint)char.ConvertToUtf32(written[i], written[++i]) : written[i];
                if (!IsInvisible(letter))
                {
                    yield return letter;
                }
            }
        }

        /// <summary>
        /// Those of the letters that neither the font nor anything that TextMesh Pro searches after it can draw, each of them once. The source
        /// files of dynamic fonts count too: they have letters that no text has needed yet, also after a text was drawn, because an upper case
        /// or bold text asks for other glyphs than it is written with. Nothing is added to any atlas. Needs the resources of TextMesh Pro.
        /// </summary>
        /// <param name="unreadable">Gets the dynamic fonts whose source could not be read.</param>
        public static List<uint> Missing(TMP_FontAsset font, IEnumerable<uint> letters, ICollection<TMP_FontAsset>? unreadable = null)
        {
            var lost = letters.Distinct().ToList();
            if (lost.Count == 0)
            {
                return lost;
            }

            // The font engine has one loaded face for everybody, and the tables of a dynamic font load its own when they are first read.
            var previous = FontEngine.GetFaceInfo();
            var chain = Chain(font);
            // TextMesh Pro looks for emoji, and for nothing else, in these too.
            var emojiAssets = TMP_Settings.emojiFallbackTextAssets ?? new List<TMP_Asset>();
            var emojiFonts = WithFallbacks(emojiAssets.OfType<TMP_FontAsset>());
            var emojiSprites = emojiAssets.OfType<TMP_SpriteAsset>().ToList();
            try
            {
                lost.RemoveAll(c => chain.Any(f => HasOwn(f, c)) || InSprites(TMP_Settings.defaultSpriteAsset, c)
                                    || (MayBeEmoji(c) && (emojiFonts.Any(f => HasOwn(f, c)) || emojiSprites.Any(s => InSprites(s, c)))));
                RemoveWhatSourcesHave(chain, lost, _ => true, unreadable);
                RemoveWhatSourcesHave(emojiFonts, lost, MayBeEmoji, unreadable);
            }
            finally
            {
                Restore(previous, chain.Concat(emojiFonts).Where(IsDynamic));
            }

            return lost;
        }

        /// <summary>
        /// The font and everything that is searched after it when a text is drawn: its fallbacks and theirs, the fallbacks of the settings and
        /// the default font. Empty places of a list are skipped; TMP_FontAsset.HasCharacters would stop there.
        /// </summary>
        public static List<TMP_FontAsset> Chain(TMP_FontAsset font)
        {
            return WithFallbacks(new[] { font }.Concat(TMP_Settings.fallbackFontAssets ?? new List<TMP_FontAsset>()).Append(TMP_Settings.defaultFontAsset));
        }

        // Each font followed by its fallbacks and theirs.
        private static List<TMP_FontAsset> WithFallbacks(IEnumerable<TMP_FontAsset> fonts)
        {
            var found = new List<TMP_FontAsset>();
            var seen = new HashSet<TMP_FontAsset>();
            AddAll(fonts);
            return found;

            void AddAll(IEnumerable<TMP_FontAsset>? assets)
            {
                foreach (var asset in assets ?? Enumerable.Empty<TMP_FontAsset>())
                {
                    if (asset != null && seen.Add(asset))
                    {
                        found.Add(asset);
                        AddAll(asset.fallbackFontAssetTable);
                    }
                }
            }
        }

        public static bool IsDynamic(TMP_FontAsset font)
        {
            return font.atlasPopulationMode == AtlasPopulationMode.Dynamic || font.atlasPopulationMode == AtlasPopulationMode.DynamicOS;
        }

        // Drawing puts the letters of other fonts into this table too, and they stay there when a fallback is taken away.
        private static bool HasOwn(TMP_FontAsset font, uint letter)
        {
            return font.characterLookupTable is { } table && table.TryGetValue(letter, out var character) && character.textAsset == font;
        }

        private static bool InSprites(TMP_SpriteAsset? sprites, uint letter)
        {
            return sprites != null && TMP_FontAssetUtilities.GetSpriteCharacterFromSpriteAsset(letter, sprites, true) != null;
        }

        // Characters that have nothing to draw, so no font lacks them.
        private static bool IsInvisible(uint letter)
        {
            return letter > 0x10FFFF || (letter >= 0xD800 && letter <= 0xDFFF)
                   || letter < 0x21 || letter == 0xA0 || letter == 0xAD || (letter >= 0x7F && letter < 0xA0) || (letter >= 0x2000 && letter <= 0x200F)
                   || (letter >= 0x2028 && letter <= 0x202F) || (letter >= 0x205F && letter <= 0x206F) || (letter >= 0xFE00 && letter <= 0xFE0F) || letter == 0xFEFF
                   || (letter >= 0xE0000 && letter <= 0xE0FFF)
                   // Where TextMesh Pro keeps the pictures inside of a text.
                   || (letter >= 0xE000 && letter <= 0xF8FF);
        }

        // The blocks that have emoji: the lists of TextMesh Pro are not public. It takes some of them, such as U+26A0, from the emoji fallbacks only
        // when U+FE0F follows; without it a letter that nothing else has is overlooked here.
        private static bool MayBeEmoji(uint letter)
        {
            return (letter >= 0x2190 && letter <= 0x2BFF) || letter == 0x3030 || letter == 0x303D || letter == 0x3297 || letter == 0x3299
                   || (letter >= 0x1F000 && letter <= 0x1FAFF);
        }

        private static void RemoveWhatSourcesHave(List<TMP_FontAsset> fonts, List<uint> lost, Func<uint, bool> isAskedFor, ICollection<TMP_FontAsset>? unreadable)
        {
            foreach (var asset in fonts.Where(IsDynamic))
            {
                if (!lost.Any(isAskedFor))
                {
                    return;
                }

                var error = Load(asset, asset.faceInfo.pointSize);
                if (error != FontEngineError.Success)
                {
                    ToolLog.Trace($"The source of the dynamic font '{ToolLog.Short(asset.name)}' cannot be read: {error}.");
                    unreadable?.Add(asset);
                    continue;
                }

                // Like TextMesh Pro, which draws a hyphen for the non-breaking hyphen that a file does not have.
                lost.RemoveAll(c => isAskedFor(c) && (InFace(c) || (c == 0x2011 && InFace('-'))));
            }

            static bool InFace(uint letter)
            {
                return FontEngine.TryGetGlyphIndex(letter, out var index) && index != 0;
            }
        }

        // The places where TMP_FontAsset.LoadFontFace looks for the source in the editor, in its order.
        private static FontEngineError Load(TMP_FontAsset font, float pointSize)
        {
            // Neither the number of the face in its file nor the origin of the file is public.
            using var serialized = new SerializedObject(font);
            var index = serialized.FindProperty("m_FaceInfo.m_FaceIndex")?.intValue ?? 0;
            var source = font.sourceFontFile;
            if (source == null)
            {
                source = AssetDatabase.LoadAssetAtPath<Font>(AssetDatabase.GUIDToAssetPath(serialized.FindProperty("m_SourceFontFileGUID")?.stringValue ?? ""));
            }

            if (source != null && FontEngine.LoadFontFace(source, pointSize, index) == FontEngineError.Success)
            {
                return FontEngineError.Success;
            }

            if (font.atlasPopulationMode == AtlasPopulationMode.DynamicOS)
            {
                return FontEngine.LoadFontFace(font.faceInfo.familyName, font.faceInfo.styleName, pointSize);
            }

            // A font asset that was made from a file path has no Font object.
            var path = serialized.FindProperty("m_SourceFontFilePath")?.stringValue;
            return string.IsNullOrEmpty(path) ? FontEngineError.Invalid_Face : FontEngine.LoadFontFace(path, pointSize, index);
        }

        // TextMesh Pro loads its own face before every use; others find the one that was loaded before.
        private static void Restore(FaceInfo previous, IEnumerable<TMP_FontAsset> read)
        {
            var now = FontEngine.GetFaceInfo();
            if (now.familyName == previous.familyName && now.styleName == previous.styleName && now.pointSize.Equals(previous.pointSize))
            {
                return;
            }

            if (string.IsNullOrEmpty(previous.familyName))
            {
                FontEngine.UnloadFontFace();
                return;
            }

            var own = read.FirstOrDefault(f => f.faceInfo.familyName == previous.familyName && f.faceInfo.styleName == previous.styleName);
            var error = own != null ? Load(own, previous.pointSize) : FontEngine.LoadFontFace(previous.familyName, previous.styleName, previous.pointSize);
            if (error != FontEngineError.Success)
            {
                ToolLog.Trace($"The font face '{ToolLog.Short(previous.familyName)}' that was loaded before is not loaded again: {error}.");
            }
        }
    }
}
