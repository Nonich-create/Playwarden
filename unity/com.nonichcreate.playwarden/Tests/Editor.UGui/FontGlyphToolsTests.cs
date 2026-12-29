using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Sdk;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.TextCore.LowLevel;

namespace Playwarden.Tools.UGui.Tests
{
    /// <summary>check_font_glyphs with fonts that are made here, so that what each of them has is known.</summary>
    public class FontGlyphToolsTests : UiTestBase
    {
        private const string Latin = " ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        private const string Cyrillic = "АБВГДЕЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯабвгдежзийклмнопрстуфхцчшщъыьэюя";

        private TMP_FontAsset _defaultFont;
        private List<TMP_FontAsset> _generalFallbacks;
        private List<TMP_Asset> _emojiFallbacks;
        private TMP_SpriteAsset _defaultSprites;
        private bool _isolated;
        private ILocalizedTextSource _source;

        [UnitySetUp]
        public IEnumerator ImportTextMeshPro()
        {
            yield return TmpTestResources.Import();
        }

        // The default font and its dynamic fallback have Cyrillic, and both are searched after every font.
        [SetUp]
        public void Isolate()
        {
            _defaultFont = TMP_Settings.defaultFontAsset;
            _generalFallbacks = TMP_Settings.fallbackFontAssets;
            _emojiFallbacks = TMP_Settings.emojiFallbackTextAssets;
            _defaultSprites = TMP_Settings.defaultSpriteAsset;
            TMP_Settings.defaultFontAsset = null;
            TMP_Settings.fallbackFontAssets = new List<TMP_FontAsset>();
            TMP_Settings.emojiFallbackTextAssets = new List<TMP_Asset>();
            _source = LocalizedTexts.Source;
            LocalizedTexts.Register(null);
            _isolated = true;
        }

        [TearDown]
        public void Restore()
        {
            if (_isolated)
            {
                TMP_Settings.defaultFontAsset = _defaultFont;
                TMP_Settings.fallbackFontAssets = _generalFallbacks;
                TMP_Settings.emojiFallbackTextAssets = _emojiFallbacks;
                TMP_Settings.defaultSpriteAsset = _defaultSprites;
                LocalizedTexts.Register(_source);
                _isolated = false;
            }
        }

        [Test]
        public void Latin_is_there_and_Cyrillic_is_not()
        {
            var font = MakeFont("Latin", Latin);

            var result = Check(new { font, texts = new[] { "Start", "Жук", "Жаба Жук" } });

            Assert.That((string)result["font"], Is.EqualTo(font));
            Assert.That((bool)result["dynamic"], Is.False);
            Assert.That(result["checkedFallbacks"], Is.Empty);
            Assert.That((int)result["checked"], Is.EqualTo(3));
            Assert.That((int)result["total"], Is.EqualTo(5));
            // Ordered by how often they occur, then by the code.
            Assert.That(Codes(result), Is.EqualTo(new[] { "U+0416", "U+0430", "U+043A", "U+0443", "U+0431" }));
            var first = result["missing"][0];
            Assert.That((string)first["char"], Is.EqualTo("Ж"));
            Assert.That((int)first["count"], Is.EqualTo(3));
            Assert.That(first["examples"].Select(e => (string)e), Is.EqualTo(new[] { "texts[1]", "texts[2]" }));
            Assert.That(result["note"], Is.Null);
        }

        [Test]
        public void Tags_of_rich_text_and_invisible_characters_are_not_letters()
        {
            var font = MakeFont("Latin", Latin);
            // A zero width space, a no-break space, a soft hyphen, a word joiner and a variation selector.
            var invisible = new string(new[] { 0x200B, 0xA0, 0xAD, 0x2060, 0xFE0F }.Select(c => (char)c).ToArray());

            var result = Check(new { font, texts = new[] { "<color=#FF0000><b><size=120%>Start</size></b></color><#00FF00>\n\t" + invisible } });

            Assert.That((int)result["total"], Is.Zero);
            Assert.That(result["missing"], Is.Empty);
        }

        [Test]
        public void Brackets_that_are_no_tags_do_not_hide_letters()
        {
            var result = Check(new { font = MakeFont("Latin", Latin), texts = new[] { "<Жук>", "HP < 50 и > 10" } });

            Assert.That(Codes(result), Is.SupersetOf(new[] { "U+0416", "U+0443", "U+043A", "U+0438" }));
        }

        [Test]
        public void Letter_beyond_the_basic_plane_is_one_letter_and_the_default_sprites_are_drawn()
        {
            var font = MakeFont("Latin", Latin);
            var face = char.ConvertFromUtf32(0x1F600);
            var rare = char.ConvertFromUtf32(0x20000);
            Assert.That(TMP_Settings.defaultSpriteAsset, Is.Not.Null);

            var result = Check(new { font, texts = new[] { face + rare, rare, rare, rare } });

            var letter = result["missing"].Single();
            Assert.That((string)letter["char"], Is.EqualTo(rare));
            Assert.That((string)letter["code"], Is.EqualTo("U+20000"));
            Assert.That((int)letter["count"], Is.EqualTo(4));
            Assert.That(letter["examples"].Select(e => (string)e), Is.EqualTo(new[] { "texts[0]", "texts[1]", "texts[2]" }));
        }

        [Test]
        public void Emoji_fallbacks_are_searched_for_emoji_and_for_nothing_else()
        {
            var font = MakeFont("Latin", Latin);
            // U+FE0F asks for the emoji form of U+263A; the others have only this form.
            var texts = new[] { "Ж開" + (char)0x263A + (char)0xFE0F + char.ConvertFromUtf32(0x1F600) + char.ConvertFromUtf32(0x1F634) };
            // They have U+1F600, but not U+1F634. As the default ones they would be searched for every letter.
            var sprites = TMP_Settings.defaultSpriteAsset;
            Assert.That(sprites, Is.Not.Null);
            TMP_Settings.defaultSpriteAsset = null;
            Assert.That(Codes(Check(new { font, texts })), Is.EqualTo(new[] { "U+0416", "U+263A", "U+958B", "U+1F600", "U+1F634" }));

            TMP_Settings.emojiFallbackTextAssets = new List<TMP_Asset> { null, sprites };
            Assert.That(Codes(Check(new { font, texts })), Is.EqualTo(new[] { "U+0416", "U+958B", "U+1F634" }));

            // The file of this font has U+0416 and U+263A.
            TMP_Settings.emojiFallbackTextAssets = new List<TMP_Asset> { Load(MakeFont("Dynamic", "", true)) };
            Assert.That(Codes(Check(new { font, texts })), Is.EqualTo(new[] { "U+0416", "U+958B", "U+1F600", "U+1F634" }));
        }

        [Test]
        public void Letters_of_a_fallback_and_of_the_general_fonts_are_not_missing()
        {
            var font = MakeFont("Latin", Latin);
            var cyrillic = MakeFont("Cyrillic", Cyrillic);
            var texts = new[] { "Start Жук" };
            SetFallbacks(font, cyrillic);

            var result = Check(new { font, texts });

            Assert.That((int)result["total"], Is.Zero);
            Assert.That(result["checkedFallbacks"].Select(f => (string)f), Is.EqualTo(new[] { cyrillic }));

            SetFallbacks(font);
            TMP_Settings.fallbackFontAssets = new List<TMP_FontAsset> { Load(cyrillic) };
            Assert.That((int)Check(new { font, texts })["total"], Is.Zero);

            TMP_Settings.fallbackFontAssets = new List<TMP_FontAsset>();
            TMP_Settings.defaultFontAsset = Load(cyrillic);
            Assert.That((int)Check(new { font, texts })["total"], Is.Zero);
        }

        [Test]
        public void Dynamic_font_is_read_from_its_source_and_not_changed()
        {
            var font = MakeFont("Dynamic", "", true);
            var asset = Load(font);
            var characters = asset.characterTable.Count;
            var glyphs = asset.glyphTable.Count;
            EditorUtility.ClearDirty(asset);

            // A font without a non-breaking hyphen draws its hyphen instead.
            var result = Check(new { font, texts = new[] { "Start Жук 開" + (char)0x2011 } });

            Assert.That((bool)result["dynamic"], Is.True);
            // The source file has Latin and Cyrillic, but no Chinese.
            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));
            Assert.That(EditorUtility.IsDirty(asset), Is.False);
            Assert.That(asset.characterTable.Count, Is.EqualTo(characters));
            Assert.That(asset.glyphTable.Count, Is.EqualTo(glyphs));
        }

        [Test]
        public void Source_of_a_dynamic_fallback_is_read_too()
        {
            var font = MakeFont("Latin", Latin);
            var fallback = MakeFont("Dynamic", "", true);
            SetFallbacks(font, fallback);
            var asset = Load(fallback);
            var characters = asset.characterTable.Count;
            EditorUtility.ClearDirty(asset);

            var result = Check(new { font, texts = new[] { "Жук 開" } });

            Assert.That((bool)result["dynamic"], Is.False);
            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));
            Assert.That(EditorUtility.IsDirty(asset), Is.False);
            Assert.That(asset.characterTable.Count, Is.EqualTo(characters));
        }

        [Test]
        public void Every_fallback_is_searched_also_behind_an_empty_place()
        {
            var font = MakeFont("Latin", Latin);
            var middle = MakeFont("Middle", "АБВ");
            var dynamic = MakeFont("Dynamic", "", true);
            var texts = new[] { "Жук 開" };
            Load(font).fallbackFontAssetTable = new List<TMP_FontAsset> { null, Load(middle) };
            // The first font again: a circle must end.
            SetFallbacks(middle, dynamic, font);

            var result = Check(new { font, texts });

            Assert.That(result["checkedFallbacks"].Select(f => (string)f), Is.EqualTo(new[] { middle, dynamic }));
            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));

            SetFallbacks(font);
            TMP_Settings.fallbackFontAssets = new List<TMP_FontAsset> { null, Load(dynamic) };
            Assert.That(Codes(Check(new { font, texts })), Is.EqualTo(new[] { "U+958B" }));

            TMP_Settings.fallbackFontAssets = new List<TMP_FontAsset>();
            TMP_Settings.defaultFontAsset = Load(dynamic);
            Assert.That(Codes(Check(new { font, texts })), Is.EqualTo(new[] { "U+958B" }));
        }

        [Test]
        public void Letter_that_an_earlier_text_took_from_another_font_is_missing()
        {
            var font = MakeFont("Latin", Latin);
            var cyrillic = MakeFont("Cyrillic", Cyrillic);
            // What TextMesh Pro does when it draws the letter with a fallback, which is taken away later.
            Load(font).characterLookupTable['Ж'] = Load(cyrillic).characterLookupTable['Ж'];

            Assert.That(Codes(Check(new { font, texts = new[] { "Ж" } })), Is.EqualTo(new[] { "U+0416" }));
        }

        [Test]
        public void Dynamic_os_font_is_read_from_the_file_that_the_editor_knows()
        {
            var font = MakeFont("Dynamic", "", true);
            Load(font).atlasPopulationMode = AtlasPopulationMode.DynamicOS;
            Assert.That(Load(font).sourceFontFile, Is.Null);

            var result = Check(new { font, texts = new[] { "Start Жук 開" } });

            Assert.That((bool)result["dynamic"], Is.True);
            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));
            Assert.That((string)result["note"], Does.Contain("Dynamic OS").And.Not.Contain("could not be read"));
        }

        [Test]
        public void Source_that_cannot_be_read_is_noted_and_the_next_font_is_still_read()
        {
            var font = MakeFont("Lost", "", true);
            var texts = new[] { "Жук" };
            Assert.That(Load(font).characterLookupTable, Is.Not.Null);
            using (var serialized = new SerializedObject(Load(font)))
            {
                serialized.FindProperty("m_SourceFontFile").objectReferenceValue = null;
                serialized.FindProperty("m_SourceFontFileGUID").stringValue = "";
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }

            var alone = Check(new { font, texts });
            SetFallbacks(font, MakeFont("Dynamic", "", true));
            var together = Check(new { font, texts });

            Assert.That((int)alone["total"], Is.EqualTo(3));
            Assert.That((string)alone["note"], Does.Contain("'Lost'").And.Contain("could not be read"));
            Assert.That((int)together["total"], Is.Zero);
            Assert.That((string)together["note"], Does.Contain("'Lost'").And.Not.Contain("'Dynamic'"));
        }

        [Test]
        public void Face_that_was_loaded_before_is_loaded_again()
        {
            var font = MakeFont("Dynamic", "", true);
            var source = AssetDatabase.LoadAssetAtPath<Font>(TmpTestResources.Folder + "/Fonts/LiberationSans.ttf");
            // Another size than that of the font asset.
            Assert.That(FontEngine.LoadFontFace(source, 37), Is.EqualTo(FontEngineError.Success));
            var before = FontEngine.GetFaceInfo();

            Check(new { font, texts = new[] { "Жук" } });

            var after = FontEngine.GetFaceInfo();
            Assert.That(after.familyName, Is.EqualTo(before.familyName));
            Assert.That(after.styleName, Is.EqualTo(before.styleName));
            Assert.That(after.pointSize, Is.EqualTo(before.pointSize));
        }

        [Test]
        public void Notes_tell_of_one_atlas_and_of_no_texts()
        {
            var font = MakeFont("Dynamic", "", true);
            Load(font).isMultiAtlasTexturesEnabled = false;
            LocalizedTexts.Register(new FakeSource());

            var result = Check(new { font, table = "UI" });

            Assert.That((int)result["checked"], Is.Zero);
            Assert.That((int)result["total"], Is.Zero);
            Assert.That((string)result["note"], Does.Contain("no texts").And.Contain("Multi Atlas Textures"));
        }

        [Test]
        public void Letters_are_paged()
        {
            var font = MakeFont("Latin", Latin);
            var texts = new[] { "ааа бб в" };

            var first = Check(new { font, texts, limit = 2 });
            var second = Check(new { font, texts, limit = 2, cursor = (string)first["nextCursor"] });

            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That(Codes(first).Concat(Codes(second)), Is.EqualTo(new[] { "U+0430", "U+0431", "U+0432" }));
            Assert.That(second["nextCursor"], Is.Null);
        }

        [Test]
        public void Table_without_a_source_of_tables_is_refused()
        {
            var message = Fails("check_font_glyphs", new { font = MakeFont("Latin", Latin), table = "UI" }, ToolErrorCodes.InvalidArguments, "'table'");

            Assert.That(message, Does.Contain("com.unity.localization"));
        }

        [Test]
        public void Texts_of_a_table_are_named_by_key_and_language()
        {
            var font = MakeFont("Latin", Latin);
            var source = new FakeSource(new LocalizedText("menu.start", "ru", "Жми"), new LocalizedText("menu.start", "en", "Press"));
            LocalizedTexts.Register(source);

            var result = Check(new { font, table = "UI", locales = new[] { "ru", "en" } });

            Assert.That(source.Table, Is.EqualTo("UI"));
            Assert.That(source.Locales, Is.EqualTo(new[] { "ru", "en" }));
            Assert.That((int)result["checked"], Is.EqualTo(2));
            Assert.That((int)result["total"], Is.EqualTo(3));
            Assert.That(result["missing"][0]["examples"].Select(e => (string)e), Is.EqualTo(new[] { "menu.start (ru)" }));

            Check(new { font, table = "UI" });
            Assert.That(source.Locales, Is.Null);
        }

        [Test]
        public void Wrong_arguments_are_refused()
        {
            var font = MakeFont("Latin", Latin);
            var texts = new[] { "A" };

            Fails("check_font_glyphs", new { font }, ToolErrorCodes.InvalidArguments, "Neither");
            Fails("check_font_glyphs", new { font, texts, table = "UI" }, ToolErrorCodes.InvalidArguments, "Both");
            Fails("check_font_glyphs", new { font, texts = new string[0] }, ToolErrorCodes.InvalidArguments, "'texts' is empty");
            Fails("check_font_glyphs", new { font, table = " " }, ToolErrorCodes.InvalidArguments, "'table' is empty");
            Fails("check_font_glyphs", new { font, texts, locales = new[] { "ru" } }, ToolErrorCodes.InvalidArguments, "'locales'");
            Fails("check_font_glyphs", new { font, texts, limit = 0 }, ToolErrorCodes.InvalidArguments, "'limit'");
            Fails("check_font_glyphs", new { font = Folder + "/No.asset", texts }, ToolErrorCodes.ObjectNotFound);
            Fails("check_font_glyphs", new { font = TmpTestResources.Folder + "/Fonts/LiberationSans.ttf", texts }, ToolErrorCodes.InvalidArguments, "TMP_FontAsset");
        }

        [Test]
        public void Validate_ui_names_the_same_letters_for_the_same_text()
        {
            var font = MakeFont("Latin", Latin);
            const string text = "Start Жук";
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'Title', 'size': [900, 200], 'text': '" + text + "', 'style': {'font': '" + font + "'}}]}");

            Ok("validate_ui", new { root = "/UI", resolutions = new[] { new { width = 1920, height = 1080 } } }, out var screen);
            var checkedTexts = Check(new { font, texts = new[] { text } });

            Assert.That(Named(screen), Is.EquivalentTo(Codes(checkedTexts)));
            Assert.That(Codes(checkedTexts).Count(), Is.EqualTo(3));
        }

        // Such a text asks a dynamic font for capitals only, so the letters it is written with do not get into the atlas.
        [Test]
        public void Validate_ui_names_the_same_letters_for_an_upper_case_text_in_a_dynamic_font()
        {
            var font = MakeFont("Dynamic", "", true);
            const string text = "Start Жук 開";
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'Title', 'size': [900, 200], 'text': '" + text + "', 'style': {'font': '" + font + "'}}]}");
            At<TMP_Text>("UI/Title").fontStyle = FontStyles.UpperCase;

            Ok("validate_ui", new { root = "/UI", resolutions = new[] { new { width = 1920, height = 1080 } } }, out var screen);

            Assert.That(Named(screen), Is.EqualTo(new[] { "U+958B" }));
            Assert.That(Codes(Check(new { font, texts = new[] { text } })), Is.EqualTo(new[] { "U+958B" }));
        }

        [Test]
        public void Font_made_from_a_file_path_is_read_from_that_file()
        {
            var file = Path.GetFullPath(TmpTestResources.Folder + "/Fonts/LiberationSans.ttf");
            var font = SaveFont(TMP_FontAsset.CreateFontAsset(file, 0, 90, 9, GlyphRenderMode.SDFAA, 1024, 1024), "FromPath");
            Assert.That(Load(font).sourceFontFile, Is.Null);

            var result = Check(new { font, texts = new[] { "Start Жук 開" } });

            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));
            Assert.That(result["note"], Is.Null);
        }

        // Arial is installed wherever the tests run; nothing but its family name leads to it.
        [Test]
        public void Dynamic_os_font_without_a_file_is_read_from_the_installed_family()
        {
            var font = MakeFont("Dynamic", "", true);
            var asset = Load(font);
            Assert.That(asset.characterLookupTable, Is.Not.Null);
            asset.atlasPopulationMode = AtlasPopulationMode.DynamicOS;
            using (var serialized = new SerializedObject(asset))
            {
                serialized.FindProperty("m_SourceFontFileGUID").stringValue = "";
                serialized.FindProperty("m_FaceInfo.m_FamilyName").stringValue = "Arial";
                serialized.FindProperty("m_FaceInfo.m_StyleName").stringValue = "Regular";
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }

            var result = Check(new { font, texts = new[] { "Start Жук 開" } });

            Assert.That(Codes(result), Is.EqualTo(new[] { "U+958B" }));
            Assert.That((string)result["note"], Does.Not.Contain("could not be read"));
        }

        [Test]
        public void Face_of_no_searched_font_is_loaded_again()
        {
            var font = MakeFont("Dynamic", "", true);
            Assert.That(FontEngine.LoadFontFace("Arial", "Regular", 37), Is.EqualTo(FontEngineError.Success));
            var before = FontEngine.GetFaceInfo();

            Check(new { font, texts = new[] { "Жук" } });

            var after = FontEngine.GetFaceInfo();
            Assert.That(after.familyName, Is.EqualTo(before.familyName));
            Assert.That(after.pointSize, Is.EqualTo(before.pointSize));
        }

        [Test]
        public void No_face_is_left_loaded_when_none_was()
        {
            var font = MakeFont("Dynamic", "", true);
            FontEngine.UnloadFontFace();
            var before = FontEngine.GetFaceInfo();

            Check(new { font, texts = new[] { "Жук" } });

            Assert.That(FontEngine.GetFaceInfo().familyName, Is.EqualTo(before.familyName));
        }

        [Test]
        public void Letters_leave_out_what_has_nothing_to_draw()
        {
            // Controls, private use, halves of pairs and a tag character; their neighbours are letters.
            var codes = new[] { 0x7F, 0x9F, 0xA1, 0xE000, 0xF8FF, 0xF900, 0xD800, 'a', 0xDC00 };
            var text = new string(codes.Select(c => (char)c).ToArray()) + char.ConvertFromUtf32(0xE0041);

            Assert.That(FontGlyphs.Letters(text, false), Is.EqualTo(new uint[] { 0xA1, 0xF900, 'a' }));
            Assert.That(FontGlyphs.Letters("<b>a</b>", true), Is.EqualTo(new uint[] { 'a' }));
            Assert.That(FontGlyphs.Letters("<b>", false), Is.EqualTo(new uint[] { '<', 'b', '>' }));
            Assert.That(FontGlyphs.Letters(null, true), Is.Empty);
        }

        [Test]
        public void Empty_text_and_no_languages_are_accepted()
        {
            var font = MakeFont("Latin", Latin);
            var source = new FakeSource();

            var result = Check(new { font, texts = new[] { "" } });
            LocalizedTexts.Register(source);
            Check(new { font, table = "UI", locales = new string[0] });

            Assert.That((int)result["checked"], Is.EqualTo(1));
            Assert.That((int)result["total"], Is.Zero);
            Assert.That(source.Table, Is.EqualTo("UI"));
            Assert.That(source.Locales, Is.Null);
        }

        // Without rich text the player sees what looks like a tag, so its letters count.
        [Test]
        public void Validate_ui_reads_tags_as_letters_in_a_text_without_rich_text()
        {
            var font = MakeFont("Latin", Latin);
            Build("{'type': 'canvas', 'name': 'UI', 'children': [{'type': 'text', 'name': 'Title', 'size': [900, 200], 'text': 'Start <color=Жук>', 'style': {'font': '" + font + "'}}]}");
            At<TMP_Text>("UI/Title").richText = false;

            Ok("validate_ui", new { root = "/UI", resolutions = new[] { new { width = 1920, height = 1080 } } }, out var screen);

            // The font has no punctuation.
            Assert.That(Named(screen), Is.EquivalentTo(new[] { "U+003C", "U+003D", "U+003E", "U+0416", "U+0443", "U+043A" }));
        }

        [Test]
        public void Tool_only_reads()
        {
            var tool = Candidates().Select(c => c.Item2).Single(t => t.Name == "check_font_glyphs");

            Assert.That(tool.Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tool.UsesUndo, Is.False);
        }

        private JToken Check(object args)
        {
            Ok("check_font_glyphs", args, out var data);
            return data;
        }

        private static IEnumerable<string> Codes(JToken result)
        {
            return result["missing"].Select(m => (string)m["code"]).ToList();
        }

        // The codes of the letters in the only MISSING_FONT of validate_ui.
        private static IEnumerable<string> Named(JToken screen)
        {
            var message = (string)screen["findings"].Single(f => (string)f["code"] == "MISSING_FONT")["message"];
            return Regex.Matches(message, "U[+][0-9A-F]+").Cast<Match>().Select(m => m.Value).ToList();
        }

        /// <summary>A font asset from the font file of the resources of TextMesh Pro, which has Latin and Cyrillic and no Chinese.</summary>
        /// <returns>The path of the asset.</returns>
        private static string MakeFont(string name, string letters, bool dynamic = false)
        {
            var source = AssetDatabase.LoadAssetAtPath<Font>(TmpTestResources.Folder + "/Fonts/LiberationSans.ttf");
            Assert.That(source, Is.Not.Null);
            var font = TMP_FontAsset.CreateFontAsset(source);
            if (letters.Length > 0)
            {
                Assert.That(font.TryAddCharacters(letters), Is.True, name);
            }

            if (!dynamic)
            {
                font.atlasPopulationMode = AtlasPopulationMode.Static;
            }

            return SaveFont(font, name);
        }

        private static string SaveFont(TMP_FontAsset font, string name)
        {
            Assert.That(font, Is.Not.Null, name);
            var path = Folder + "/" + name + ".asset";
            AssetDatabase.CreateAsset(font, path);
            foreach (var texture in font.atlasTextures.Where(t => t != null))
            {
                AssetDatabase.AddObjectToAsset(texture, font);
            }

            AssetDatabase.AddObjectToAsset(font.material, font);
            AssetDatabase.SaveAssets();
            return path;
        }

        private static TMP_FontAsset Load(string path)
        {
            return AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(path);
        }

        private static void SetFallbacks(string font, params string[] fallbacks)
        {
            Load(font).fallbackFontAssetTable = fallbacks.Select(Load).ToList();
        }

        private sealed class FakeSource : ILocalizedTextSource
        {
            private readonly LocalizedText[] _texts;

            public FakeSource(params LocalizedText[] texts)
            {
                _texts = texts;
            }

            public string Table { get; private set; }

            public IReadOnlyList<string> Locales { get; private set; }

            public IReadOnlyList<LocalizedText> Read(ToolContext context, string table, IReadOnlyList<string> locales)
            {
                Table = table;
                Locales = locales;
                return _texts;
            }
        }
    }
}
