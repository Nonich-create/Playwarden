using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.Journal;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>slice_sprite_sheet goes through the real dispatcher and imports real pictures, so that ids, failures and undo are real too.</summary>
    public class SpriteSheetToolsTests
    {
        private const string Folder = "Assets/PlaywardenSpriteSheetTests";
        private const string PrefsKey = "Playwarden.tests.spritesheets";
        private const string Tool = "slice_sprite_sheet";
        private const string Sheet = Folder + "/Hero.png";
        private const string Level = Folder + "/Level.unity";

        private DispatcherHarness _bridge;
        private int _number;
        private string _lastId;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenSpriteSheetTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(SpriteSheetTools)), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _bridge.Dispose();
            if (PrefabStageUtility.GetCurrentPrefabStage() is { } stage)
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void The_tool_writes_assets_and_works_in_edit_mode()
        {
            var tool = Candidates(typeof(SpriteSheetTools)).Single().Item2;

            Assert.That((tool.Name, tool.Access, tool.Modes), Is.EqualTo((Tool, AccessLevel.AssetWrite, ToolModes.Edit)));
        }

        // ----- grid -----

        [Test]
        public void Cells_of_a_size_are_named_row_by_row_from_the_top()
        {
            Picture(32, 16, new RectInt(0, 0, 32, 16));

            var data = Ok(new { texture = Sheet, grid = new { cellSize = new { x = 8, y = 8 } } });

            Assert.That((string)data["texture"], Is.EqualTo(Sheet));
            Assert.That(data["sprites"].Select(s => (string)s["name"]), Is.EqualTo(Enumerable.Range(0, 8).Select(i => "Hero_" + i)));
            Assert.That(Rect(data, 0), Is.EqualTo(new RectInt(0, 8, 8, 8)));
            Assert.That(Rect(data, 3), Is.EqualTo(new RectInt(24, 8, 8, 8)));
            Assert.That(Rect(data, 4), Is.EqualTo(new RectInt(0, 0, 8, 8)));
            Assert.That(data["kept"], Is.Empty);
            Assert.That(data["removed"], Is.Empty);
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            Assert.That((importer.textureType, importer.spriteImportMode, importer.mipmapEnabled), Is.EqualTo((TextureImporterType.Sprite, SpriteImportMode.Multiple, false)));
            var sprites = Sprites();
            Assert.That(sprites.Count, Is.EqualTo(8));
            Assert.That(sprites["Hero_5"].rect, Is.EqualTo(new Rect(8, 0, 8, 8)));
            Assert.That(sprites["Hero_5"].pivot, Is.EqualTo(new Vector2(4, 4)));
        }

        [Test]
        public void Cells_by_their_number_leave_the_offset_and_the_padding()
        {
            // Left and top 2 and 1, between the cells 1 and 2: cells of 4x4 in a picture of 11x11.
            Picture(11, 11, new RectInt(0, 0, 11, 11));

            var data = Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2, offset = new { x = 2, y = 1 }, padding = new { x = 1, y = 2 } } });

            Assert.That(Enumerable.Range(0, 4).Select(i => Rect(data, i)), Is.EqualTo(new[]
            {
                new RectInt(2, 6, 4, 4), new RectInt(7, 6, 4, 4), new RectInt(2, 0, 4, 4), new RectInt(7, 0, 4, 4)
            }));
            Assert.That(Sprites()["Hero_1"].rect, Is.EqualTo(new Rect(7, 6, 4, 4)));
            Assert.That(data["note"], Is.Null, "Nothing is left over.");

            var bySize = Ok(new { texture = Sheet, grid = new { cellSize = new { x = 4, y = 4 }, offset = new { x = 2, y = 1 }, padding = new { x = 1, y = 2 } } });

            Assert.That(JToken.DeepEquals(bySize["sprites"], data["sprites"]), Is.True, bySize["sprites"].ToString());
            Assert.That(bySize["kept"].Count(), Is.EqualTo(4));
            Assert.That(bySize["moved"], Is.Empty);
        }

        [Test]
        public void Pixels_outside_of_the_cells_and_a_picture_that_is_scaled_down_are_told()
        {
            Picture(64, 32, new RectInt(0, 0, 64, 32));

            // 64 / 3 = 21, and one pixel is left.
            var uneven = Ok(new { texture = Sheet, grid = new { columns = 3, rows = 1 } });

            Assert.That((string)uneven["note"], Does.Contain("3x1 cells of 21x32 pixels leave 1 pixels at the right and 0 at the bottom"));

            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            importer.maxTextureSize = 32;
            importer.SaveAndReimport();

            var scaled = Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 }, allowRemove = true });

            Assert.That((string)scaled["note"], Does.Contain("maxTextureSize 32"));
            Assert.That((string)scaled["note"], Does.Not.Contain("leave"));
        }

        [Test]
        public void A_sprite_whose_picture_was_stretched_is_cut_by_the_pixels_of_its_file()
        {
            Picture(11, 11, new RectInt(0, 0, 11, 11));
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            importer.npotScale = TextureImporterNPOTScale.ToNearest;
            importer.SaveAndReimport();
            Assert.That(AssetDatabase.LoadAssetAtPath<Texture2D>(Sheet).width, Is.Not.EqualTo(11), "The test needs a stretched picture.");

            Ok(new { texture = Sheet, grid = new { cellSize = new { x = 11, y = 11 } }, allowRemove = true });

            Assert.That(((TextureImporter)AssetImporter.GetAtPath(Sheet)).npotScale, Is.EqualTo(TextureImporterNPOTScale.None));
            Assert.That(Sprites()["Hero_0"].rect, Is.EqualTo(new Rect(0, 0, 11, 11)));
        }

        [Test]
        public void A_gap_or_a_margin_left_after_the_last_cell_is_not_told()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));

            // Left over: the padding, the offset, and both of them.
            foreach (var (offset, padding, size) in new[] { (0, 1, 7), (2, 0, 6), (2, 1, 5) })
            {
                var data = Ok(new
                {
                    texture = Sheet,
                    grid = new { cellSize = new { x = size, y = size }, offset = new { x = offset, y = offset }, padding = new { x = padding, y = padding } }
                });

                Assert.That(data["note"], Is.Null, $"offset {offset}, padding {padding}, cell {size}");
            }

            var lower = Ok(new { texture = Sheet, grid = new { cellSize = new { x = 8, y = 7 } } });

            Assert.That((string)lower["note"], Does.Contain("leave 0 pixels at the right and 2 at the bottom"));
        }

        [Test]
        public void A_jpg_is_read_and_pixels_per_unit_stay_when_none_are_given()
        {
            var path = Folder + "/Photo.jpg";
            var texture = new Texture2D(16, 16, TextureFormat.RGBA32, false);
            texture.SetPixels32(Enumerable.Repeat(new Color32(200, 80, 40, 255), 16 * 16).ToArray());
            File.WriteAllBytes(Full(path), texture.EncodeToJPG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.spritePixelsPerUnit = 32;
            importer.SaveAndReimport();

            var data = Ok(new { texture = path, auto = new { } });

            Assert.That(data["sprites"].Count(), Is.EqualTo(1));
            Assert.That(Rect(data, 0), Is.EqualTo(new RectInt(0, 0, 16, 16)));
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(path)).spritePixelsPerUnit, Is.EqualTo(32));
        }

        [Test]
        public void Too_many_sprites_and_wrong_numbers_of_cells_are_refused()
        {
            Picture(64, 64, new RectInt(0, 0, 64, 64));

            Fails(new { texture = Sheet, grid = new { cellSize = new { x = 1, y = 1 } } }, "2048 is the limit");
            Fails(new { texture = Sheet, grid = new { columns = 0, rows = 2 } }, "from 1 to");
            Fails(new { texture = Sheet, grid = new { columns = 200, rows = 1 } }, "does not fit");

            Assert.That(Sprites(), Is.Empty);
        }

        [Test]
        public void A_picture_whose_pixels_cannot_be_read_is_cut_only_with_its_empty_cells()
        {
            var path = Folder + "/Old.tga";
            var texture = new Texture2D(16, 8, TextureFormat.RGBA32, false);
            File.WriteAllBytes(Full(path), texture.EncodeToTGA());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);

            Fails(new { texture = path, auto = new { } }, "PNG and JPG");
            var error = Fails(new { texture = path, grid = new { columns = 2, rows = 1 } }, "PNG and JPG");
            Assert.That(error.Hint, Does.Contain("skipEmpty: false"));

            var data = Ok(new { texture = path, grid = new { columns = 2, rows = 1, skipEmpty = false } });

            Assert.That(data["sprites"].Select(s => (string)s["name"]), Is.EqualTo(new[] { "Old_0", "Old_1" }));
        }

        [Test]
        public void Transparent_cells_become_no_sprite_unless_they_are_kept()
        {
            Picture(24, 8, new RectInt(10, 2, 3, 3));

            var skipped = Ok(new { texture = Sheet, grid = new { cellSize = new { x = 8, y = 8 } } });
            Assert.That(skipped["sprites"].Count(), Is.EqualTo(1));
            Assert.That(Rect(skipped, 0), Is.EqualTo(new RectInt(8, 0, 8, 8)));

            var all = Ok(new { texture = Sheet, grid = new { cellSize = new { x = 8, y = 8 }, skipEmpty = false } });
            Assert.That(all["sprites"].Count(), Is.EqualTo(3));
            // The first cell has the number of the only one before: whatever refers to it shows another frame now.
            Assert.That(all["kept"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_0" }));
            Assert.That(all["moved"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_0" }));
            Assert.That(Rect(all, 0), Is.EqualTo(new RectInt(0, 0, 8, 8)));
            Assert.That(Sprites().Count, Is.EqualTo(3));
        }

        [Test]
        public void Pivot_and_pixels_per_unit_are_those_of_every_sprite()
        {
            Picture(16, 8, new RectInt(0, 0, 16, 8));

            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 }, pivot = new { x = 0.5, y = 0 }, pixelsPerUnit = 8 });

            foreach (var sprite in Sprites().Values)
            {
                Assert.That(sprite.pivot, Is.EqualTo(new Vector2(4, 0)), sprite.name);
                Assert.That(sprite.pixelsPerUnit, Is.EqualTo(8), sprite.name);
            }
        }

        // ----- islands -----

        [Test]
        public void Islands_become_tight_sprites_in_reading_order_and_small_ones_are_left_out()
        {
            Picture(32, 16, new RectInt(1, 9, 6, 6), new RectInt(10, 8, 8, 7), new RectInt(2, 1, 5, 5), new RectInt(29, 2, 2, 2));

            var data = Ok(new { texture = Sheet, auto = new { } });

            Assert.That(Enumerable.Range(0, data["sprites"].Count()).Select(i => Rect(data, i)), Is.EqualTo(new[]
            {
                new RectInt(1, 9, 6, 6), new RectInt(10, 8, 8, 7), new RectInt(2, 1, 5, 5)
            }));

            var small = Ok(new { texture = Sheet, auto = new { minSize = 2 } });

            Assert.That(small["sprites"].Count(), Is.EqualTo(4));
            Assert.That(Rect(small, 3), Is.EqualTo(new RectInt(29, 2, 2, 2)));
            Assert.That(small["kept"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_0", "Hero_1", "Hero_2" }));
        }

        [Test]
        public void Pixels_that_touch_by_a_corner_and_parts_inside_of_the_bounds_are_one_sprite()
        {
            // An L with a block inside of its bounds, and two squares that touch by a corner.
            Picture(24, 12, new RectInt(0, 0, 2, 10), new RectInt(0, 0, 10, 2), new RectInt(5, 5, 3, 3), new RectInt(12, 0, 4, 4), new RectInt(16, 4, 4, 4));

            var data = Ok(new { texture = Sheet, auto = new { } });

            Assert.That(data["sprites"].Count(), Is.EqualTo(2));
            Assert.That(Rect(data, 0), Is.EqualTo(new RectInt(0, 0, 10, 10)));
            Assert.That(Rect(data, 1), Is.EqualTo(new RectInt(12, 0, 8, 8)));
        }

        [Test]
        public void Frames_of_one_row_are_numbered_from_left_to_right_whatever_their_height()
        {
            // The right one is higher; the third is in the row below.
            Picture(24, 24, new RectInt(1, 14, 6, 6), new RectInt(10, 15, 6, 8), new RectInt(4, 2, 6, 6));

            var data = Ok(new { texture = Sheet, auto = new { } });

            Assert.That(Enumerable.Range(0, data["sprites"].Count()).Select(i => Rect(data, i)), Is.EqualTo(new[]
            {
                new RectInt(1, 14, 6, 6), new RectInt(10, 15, 6, 8), new RectInt(4, 2, 6, 6)
            }));
        }

        [Test]
        public void Parts_that_meet_only_further_up_are_one_sprite()
        {
            // Two legs of different length under a body, and next to it steps that go up to the left by corners only.
            Picture(
                32, 14, new RectInt(0, 4, 2, 8), new RectInt(8, 0, 2, 12), new RectInt(0, 12, 10, 2),
                new RectInt(24, 0, 4, 4), new RectInt(20, 4, 4, 4), new RectInt(16, 8, 4, 4));

            var data = Ok(new { texture = Sheet, auto = new { } });

            Assert.That(Enumerable.Range(0, data["sprites"].Count()).Select(i => Rect(data, i)), Is.EqualTo(new[]
            {
                new RectInt(0, 0, 10, 14), new RectInt(16, 0, 12, 12)
            }));
        }

        // ----- references -----

        [Test]
        public void A_sheet_of_32_frames_cut_again_leaves_the_sprite_that_a_scene_shows()
        {
            Picture(32, 16, new RectInt(0, 0, 32, 16));
            var grid = new { columns = 8, rows = 4 };
            var data = Ok(new { texture = Sheet, grid });
            Assert.That(data["sprites"].Count(), Is.EqualTo(32));
            Assert.That(Sprites().Count, Is.EqualTo(32));
            var id = IdOf(Sprites()["Hero_17"]);
            var rect = Sprites()["Hero_17"].rect;
            var renderer = Renderer("Hero_17");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);

            // Another pivot, so that there is something to import again.
            var again = Ok(new { texture = Sheet, grid, pivot = new { x = 0.5, y = 0 } });

            Assert.That(again["kept"].Count(), Is.EqualTo(32));
            Assert.That(again["moved"], Is.Empty);
            Assert.That(again["removed"], Is.Empty);
            Assert.That(renderer.sprite, Is.EqualTo(Sprites()["Hero_17"]));
            EditorSceneManager.OpenScene(Level);
            var shown = Object.FindFirstObjectByType<SpriteRenderer>().sprite;
            Assert.That(shown, Is.Not.Null);
            Assert.That((shown.name, IdOf(shown), shown.rect), Is.EqualTo(("Hero_17", id, rect)));
        }

        [Test]
        public void Cutting_again_keeps_the_references_of_scenes_and_clips_to_sprites_with_the_same_name()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var ids = Sprites().ToDictionary(p => p.Key, p => IdOf(p.Value));
            var renderer = Renderer("Hero_1");
            var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
            var clip = new AnimationClip();
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[] { new ObjectReferenceKeyframe { time = 0, value = Sprites()["Hero_2"] } });
            AssetDatabase.CreateAsset(clip, Folder + "/Walk.anim");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);

            var data = Ok(new { texture = Sheet, grid = new { columns = 4, rows = 2 } });

            Assert.That(data["kept"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_0", "Hero_1", "Hero_2", "Hero_3" }));
            Assert.That(data["moved"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_0", "Hero_1", "Hero_2", "Hero_3" }), "The cells are narrower.");
            Assert.That(data["removed"], Is.Empty);
            var sprites = Sprites();
            foreach (var pair in ids)
            {
                Assert.That(IdOf(sprites[pair.Key]), Is.EqualTo(pair.Value), pair.Key);
            }

            Assert.That(renderer.sprite, Is.Not.Null);
            Assert.That(renderer.sprite.name, Is.EqualTo("Hero_1"));
            EditorSceneManager.OpenScene(Level);
            Assert.That(Object.FindFirstObjectByType<SpriteRenderer>().sprite, Is.EqualTo(Sprites()["Hero_1"]));
            var key = AnimationUtility.GetObjectReferenceCurve(AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/Walk.anim"), binding).Single();
            Assert.That(key.value, Is.Not.Null);
            Assert.That(key.value.name, Is.EqualTo("Hero_2"));
        }

        [Test]
        public void Removing_a_sprite_that_a_saved_scene_uses_needs_allowRemove()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var renderer = Renderer("Hero_3");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);
            var meta = File.ReadAllBytes(Full(Sheet + ".meta"));
            var smaller = new { texture = Sheet, grid = new { columns = 2, rows = 1 } };

            var error = Fails(smaller, "Hero_3");

            Assert.That(error.Message, Does.Contain(Level));
            Assert.That(error.Message, Does.Not.Contain("Hero_2"), "Nothing uses it.");
            Assert.That(error.Hint, Does.Contain("allowRemove"));
            Assert.That(File.ReadAllBytes(Full(Sheet + ".meta")), Is.EqualTo(meta));

            var data = Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 }, allowRemove = true });

            Assert.That(data["removed"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_2", "Hero_3" }));
            Assert.That(Sprites().Keys, Is.EquivalentTo(new[] { "Hero_0", "Hero_1" }));
        }

        [Test]
        public void Removing_sprites_that_nothing_uses_needs_nothing()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var renderer = Renderer("Hero_0");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);

            var data = Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 } });

            Assert.That(data["removed"].Select(n => (string)n), Is.EqualTo(new[] { "Hero_2", "Hero_3" }));
        }

        [Test]
        public void An_unsaved_scene_and_an_unsaved_asset_count_as_users()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var renderer = Renderer("Hero_3");
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);
            var clip = new AnimationClip();
            AssetDatabase.CreateAsset(clip, Folder + "/Walk.anim");
            // The file of the clip refers to a sprite that stays, the clip in memory also to one that goes.
            var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[] { new ObjectReferenceKeyframe { time = 0, value = Sprites()["Hero_0"] } });
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssetIfDirty(clip);
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[] { new ObjectReferenceKeyframe { time = 0, value = Sprites()["Hero_2"] } });
            EditorUtility.SetDirty(clip);

            var error = Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "Hero_3");

            Assert.That(error.Message, Does.Contain("Untitled"));
            Assert.That(error.Message, Does.Contain("Walk.anim (Hero_2)"));
        }

        [Test]
        public void A_clip_that_refers_to_the_picture_only_in_memory_counts_as_a_user()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var clip = new AnimationClip();
            AssetDatabase.CreateAsset(clip, Folder + "/Walk.anim");
            AssetDatabase.SaveAssetIfDirty(clip);
            AnimationUtility.SetObjectReferenceCurve(
                clip, EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite"), new[] { new ObjectReferenceKeyframe { time = 0, value = Sprites()["Hero_3"] } });
            EditorUtility.SetDirty(clip);

            Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "Walk.anim (Hero_3)");
        }

        [Test]
        public void A_prefab_that_is_open_and_not_saved_counts_with_what_it_shows_now()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var hero = Renderer("Hero_0").gameObject;
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");
            Object.DestroyImmediate(hero);
            // The file refers to a sprite that stays, the open prefab to one that goes.
            var stage = PrefabStageUtility.OpenPrefab(Folder + "/Hero.prefab");
            stage.prefabContentsRoot.GetComponent<SpriteRenderer>().sprite = Sprites()["Hero_3"];
            EditorSceneManager.MarkSceneDirty(stage.scene);

            Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "Hero.prefab (Hero_3)");
        }

        [Test]
        public void A_style_sheet_counts_as_a_user_of_the_sprite_that_it_names()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var style = Folder + "/Hud.uss";
            var url = $"project://database/{Sheet}?fileID={IdOf(Sprites()["Hero_3"])}&guid={AssetDatabase.AssetPathToGUID(Sheet)}&type=3#Hero_3";
            File.WriteAllText(Full(style), ".hero { background-image: url(\"" + url + "\"); }\n");
            AssetDatabase.ImportAsset(style);

            Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "Hud.uss (Hero_3)");
        }

        [Test]
        public void A_style_sheet_that_names_a_sprite_without_its_id_counts_for_that_name_only()
        {
            Picture(32, 16, new RectInt(0, 0, 32, 16));
            Ok(new { texture = Sheet, grid = new { columns = 8, rows = 4 } });
            var style = Folder + "/Hud.uss";
            File.WriteAllText(Full(style), ".hero { background-image: url(\"Hero.png#Hero_30\"); }\n");
            AssetDatabase.ImportAsset(style);

            // Hero_3 goes as well, and its name is the start of the one that is used.
            var error = Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "Hud.uss (Hero_30)");

            Assert.That(error.Message, Does.Not.Contain("Hero_3,"));
        }

        [Test]
        public void A_saved_scene_with_unsaved_changes_counts_with_what_it_shows_now()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var renderer = Renderer("Hero_0");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);
            var smaller = new { texture = Sheet, grid = new { columns = 2, rows = 1 } };
            renderer.sprite = Sprites()["Hero_3"];
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);

            var error = Fails(smaller, "Hero_3");

            Assert.That(error.Message, Does.Contain(Level));

            // And the other way round: the file uses a sprite that the open scene has given up.
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);
            renderer.sprite = Sprites()["Hero_0"];
            EditorSceneManager.MarkSceneDirty(renderer.gameObject.scene);

            Ok(smaller);
        }

        [Test]
        public void A_file_of_the_project_settings_counts_as_a_user()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            // A file of its own: the real settings of the project stay as they are.
            var settings = "ProjectSettings/PlaywardenSpriteSheetTest.asset";
            try
            {
                File.WriteAllText(
                    Full(settings),
                    $"%YAML 1.1\n  m_Sprite: {{fileID: {IdOf(Sprites()["Hero_3"])}, guid: {AssetDatabase.AssetPathToGUID(Sheet)}, type: 3}}\n");

                Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "PlaywardenSpriteSheetTest.asset (Hero_3)");
            }
            finally
            {
                File.Delete(Full(settings));
            }
        }

        [Test]
        public void The_sprites_have_guids_of_their_own_and_keep_them_by_name()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 } });
            var first = SpriteGuids();

            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });

            var second = SpriteGuids();
            Assert.That(second.Count, Is.EqualTo(4));
            Assert.That(second.Values, Is.Unique);
            Assert.That(second.Values.Any(g => new GUID(g).Empty()), Is.False);
            Assert.That((second["Hero_0"], second["Hero_1"]), Is.EqualTo((first["Hero_0"], first["Hero_1"])));
        }

        [Test]
        public void The_sprite_of_a_single_picture_counts_as_removed()
        {
            Picture(16, 8, new RectInt(0, 0, 16, 8));
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            var renderer = Renderer("Hero");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);

            var error = Fails(new { texture = Sheet, grid = new { columns = 2, rows = 1 } }, "(Hero)");

            Assert.That(error.Message, Does.Contain(Level));
        }

        // ----- refusals -----

        [Test]
        public void A_normal_map_is_refused()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            importer.textureType = TextureImporterType.NormalMap;
            importer.SaveAndReimport();
            var meta = File.ReadAllBytes(Full(Sheet + ".meta"));

            Fails(new { texture = Sheet, grid = new { columns = 2, rows = 2 } }, "NormalMap");

            Assert.That(File.ReadAllBytes(Full(Sheet + ".meta")), Is.EqualTo(meta));
        }

        [Test]
        public void Wrong_arguments_change_nothing()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/Mat.mat");
            var meta = File.ReadAllBytes(Full(Sheet + ".meta"));
            var cell = new { x = 8, y = 8 };

            Fails(new { texture = Sheet }, "exactly one");
            Fails(new { texture = Sheet, grid = new { cellSize = cell }, auto = new { } }, "exactly one");
            Fails(new { texture = Sheet, grid = new { } }, "cellSize");
            Fails(new { texture = Sheet, grid = new { columns = 2 } }, "cellSize");
            Fails(new { texture = Sheet, grid = new { cellSize = cell, columns = 2, rows = 2 } }, "cellSize");
            Fails(new { texture = Sheet, grid = new { cellSize = new { x = 32, y = 8 } } }, "does not fit");
            Fails(new { texture = Sheet, grid = new { cellSize = new { x = 7.5, y = 8 } } }, "whole numbers");
            Fails(new { texture = Sheet, grid = new { columns = 2, rows = 2, padding = new { x = -1, y = 0 } } }, "grid.padding");
            Fails(new { texture = Sheet, auto = new { minSize = 0 } }, "minSize");
            Fails(new { texture = Sheet, auto = new { minSize = 20 } }, "Nothing to cut");
            Fails(new { texture = Sheet, grid = new { cellSize = cell }, pivot = new { x = 8, y = 0 } }, "pivot");
            Fails(new { texture = Sheet, grid = new { cellSize = cell }, pixelsPerUnit = 0 }, "pixelsPerUnit");
            Fails(new { texture = Folder + "/Mat.mat", grid = new { cellSize = cell } }, "not a picture");

            Assert.That(File.ReadAllBytes(Full(Sheet + ".meta")), Is.EqualTo(meta));
        }

        [Test]
        public void A_picture_with_a_read_only_meta_file_is_refused()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            var meta = Full(Sheet + ".meta");
            var bytes = File.ReadAllBytes(meta);
            File.SetAttributes(meta, File.GetAttributes(meta) | FileAttributes.ReadOnly);
            try
            {
                var result = Call(new { texture = Sheet, grid = new { columns = 2, rows = 1 } });

                Assert.That(result.Ok, Is.False);
                Assert.That(result.Error.Message, Does.Contain("read-only"));
                Assert.That(File.ReadAllBytes(meta), Is.EqualTo(bytes));
            }
            finally
            {
                File.SetAttributes(meta, File.GetAttributes(meta) & ~FileAttributes.ReadOnly);
            }
        }

        // ----- undo -----

        [Test]
        public void Undo_keeps_the_import_settings_that_were_not_saved_before_the_call()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            importer.filterMode = FilterMode.Point;
            EditorUtility.SetDirty(importer);
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(_lastId, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(Sheet)).filterMode, Is.EqualTo(FilterMode.Point));
        }

        [Test]
        public void Undo_brings_the_import_settings_back()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            var meta = File.ReadAllBytes(Full(Sheet + ".meta"));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            Assert.That(Sprites().Count, Is.EqualTo(4));

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(_lastId, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(File.ReadAllBytes(Full(Sheet + ".meta")), Is.EqualTo(meta));
            Assert.That(Sprites(), Is.Empty);
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(Sheet)).textureType, Is.EqualTo(TextureImporterType.Default));
        }

        [Test]
        public void Undo_of_a_second_slicing_brings_the_removed_sprites_back_with_their_ids()
        {
            Picture(16, 16, new RectInt(0, 0, 16, 16));
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 2 } });
            var id = IdOf(Sprites()["Hero_3"]);
            var renderer = Renderer("Hero_3");
            EditorSceneManager.SaveScene(renderer.gameObject.scene, Level);
            Ok(new { texture = Sheet, grid = new { columns = 2, rows = 1 }, allowRemove = true });

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(_lastId, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(IdOf(Sprites()["Hero_3"]), Is.EqualTo(id));
            EditorSceneManager.OpenScene(Level);
            Assert.That(Object.FindFirstObjectByType<SpriteRenderer>().sprite, Is.EqualTo(Sprites()["Hero_3"]));
        }

        // A picture that is transparent except for the given blocks, imported as Unity does by itself.
        private static void Picture(int width, int height, params RectInt[] opaque)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            var pixels = new Color32[width * height];
            foreach (var block in opaque)
            {
                for (var y = block.yMin; y < block.yMax; y++)
                {
                    for (var x = block.xMin; x < block.xMax; x++)
                    {
                        pixels[y * width + x] = new Color32(200, 80, 40, 255);
                    }
                }
            }

            texture.SetPixels32(pixels);
            File.WriteAllBytes(Full(Sheet), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(Sheet);
            var importer = (TextureImporter)AssetImporter.GetAtPath(Sheet);
            if (importer.textureType != TextureImporterType.Default)
            {
                // A project of the 2D kind imports pictures as sprites.
                importer.textureType = TextureImporterType.Default;
                importer.SaveAndReimport();
            }
        }

        private static Dictionary<string, Sprite> Sprites()
        {
            return AssetDatabase.LoadAllAssetsAtPath(Sheet).OfType<Sprite>().ToDictionary(s => s.name);
        }

        // By name, what the Sprite Editor of Unity knows the sprites by.
        private static Dictionary<string, string> SpriteGuids()
        {
            using var importer = new SerializedObject(AssetImporter.GetAtPath(Sheet));
            var sprites = importer.FindProperty("m_SpriteSheet.m_Sprites");
            return Enumerable.Range(0, sprites.arraySize).Select(sprites.GetArrayElementAtIndex)
                .ToDictionary(s => s.FindPropertyRelative("m_Name").stringValue, s => s.FindPropertyRelative("m_SpriteID").stringValue);
        }

        private static long IdOf(Object sprite)
        {
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out _, out long id), Is.True);
            return id;
        }

        private static SpriteRenderer Renderer(string sprite)
        {
            var renderer = new GameObject("Hero").AddComponent<SpriteRenderer>();
            renderer.sprite = Sprites()[sprite];
            return renderer;
        }

        private static RectInt Rect(JToken data, int index)
        {
            var rect = data["sprites"][index]["rect"];
            return new RectInt((int)rect["x"], (int)rect["y"], (int)rect["width"], (int)rect["height"]);
        }

        private JToken Ok(object args)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private ErrorInfo Fails(object args, string text)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(ErrorCodes.InvalidArguments), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        private ResultMessage Call(object args)
        {
            var before = _bridge.Results.Count;
            _lastId = "o" + ++_number;
            _bridge.Enqueue(_lastId, Tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private static List<(MethodInfo, BridgeToolAttribute)> Candidates(params Type[] types)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => types.Contains(m.DeclaringType))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }
    }
}
