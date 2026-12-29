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
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>create_sprite_atlas goes through the real dispatcher and really packs; the sprite packer mode of the project is put back.</summary>
    public class SpriteAtlasToolsTests
    {
        private const string Folder = "Assets/PlaywardenSpriteAtlasTests";
        private const string Frames = Folder + "/Frames";
        private const string Sheet = Frames + "/Hero.png";
        private const string Coin = Folder + "/Coin.png";
        private const string Atlas = Folder + "/Hero.spriteatlasv2";
        private const string PrefsKey = "Playwarden.tests.spriteatlases";
        private const string Tool = "create_sprite_atlas";

        private DispatcherHarness _bridge;
        private SpritePackerMode _mode;
        private int _number;
        private string _lastId;

        [SetUp]
        public void SetUp()
        {
            _mode = EditorSettings.spritePackerMode;
            EditorSettings.spritePackerMode = SpritePackerMode.SpriteAtlasV2;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "PlaywardenSpriteAtlasTests");
            AssetDatabase.CreateFolder(Folder, "Frames");
            // A sheet of two sprites in the folder, and a single sprite outside of it.
            Picture(Sheet, SpriteImportMode.Multiple);
            Picture(Coin, SpriteImportMode.Single);
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(SpriteAtlasTools)), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            // The mode of the project comes back first: nothing below may keep it from that.
            EditorSettings.spritePackerMode = _mode;
            _bridge?.Dispose();
            _bridge = null;
            // A test leaves an object in the open scene.
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void The_tool_writes_assets_and_works_in_edit_mode()
        {
            var tool = Candidates(typeof(SpriteAtlasTools)).Single().Item2;

            Assert.That((tool.Name, tool.Access, tool.Modes), Is.EqualTo((Tool, AccessLevel.AssetWrite, ToolModes.Edit)));
        }

        [Test]
        public void An_atlas_of_a_folder_is_packed_with_all_of_its_sprites()
        {
            var data = Ok(new { path = Atlas, packables = new[] { Frames } });

            Assert.That((string)data["path"], Is.EqualTo(Atlas));
            Assert.That((int)data["sprites"], Is.EqualTo(2));
            Assert.That((string)data["packerMode"], Is.EqualTo("SpriteAtlasV2"));
            Assert.That((bool)data["packed"], Is.True);
            var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(Atlas);
            Assert.That(atlas, Is.Not.Null);
            Assert.That(atlas.spriteCount, Is.EqualTo(2));
            foreach (var sprite in Sprites(Sheet))
            {
                Assert.That(atlas.CanBindTo(sprite), Is.True, sprite.name);
            }

            Assert.That(atlas.CanBindTo(Sprites(Coin).Single()), Is.False);
        }

        [Test]
        public void An_atlas_of_sprites_holds_only_those_and_takes_the_packing_settings()
        {
            var data = Ok(new { path = Atlas, packables = new[] { Sheet + "#Hero_1", Coin, Sheet + "#Hero_1" }, padding = 8, rotation = false, tightPacking = false });

            Assert.That((int)data["sprites"], Is.EqualTo(2));
            var atlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(Atlas);
            Assert.That(atlas.spriteCount, Is.EqualTo(2));
            Assert.That(atlas.CanBindTo(Sprites(Sheet).Single(s => s.name == "Hero_0")), Is.False);
            Assert.That(atlas.CanBindTo(Sprites(Sheet).Single(s => s.name == "Hero_1")), Is.True);
            var settings = ((SpriteAtlasImporter)AssetImporter.GetAtPath(Atlas)).packingSettings;
            Assert.That((settings.padding, settings.enableRotation, settings.enableTightPacking), Is.EqualTo((8, false, false)));
        }

        [Test]
        public void A_packing_setting_that_is_not_given_stays_as_Unity_has_it()
        {
            var plain = Folder + "/Plain.spriteatlasv2";
            Ok(new { path = plain, packables = new[] { Coin } });
            var usual = ((SpriteAtlasImporter)AssetImporter.GetAtPath(plain)).packingSettings;
            var padding = usual.padding == 8 ? 2 : 8;

            Ok(new { path = Atlas, packables = new[] { Frames }, padding });

            var settings = ((SpriteAtlasImporter)AssetImporter.GetAtPath(Atlas)).packingSettings;
            Assert.That(
                (settings.padding, settings.enableRotation, settings.enableTightPacking),
                Is.EqualTo((padding, usual.enableRotation, usual.enableTightPacking)));
        }

        [Test]
        public void With_a_disabled_packer_the_atlas_is_created_but_not_packed()
        {
            EditorSettings.spritePackerMode = SpritePackerMode.Disabled;

            var data = Ok(new { path = Atlas, packables = new[] { Frames } });

            Assert.That((bool)data["packed"], Is.False);
            Assert.That((string)data["packerMode"], Is.EqualTo("Disabled"));
            Assert.That((string)data["note"], Does.Contain("set_settings"));
            Assert.That(File.Exists(Full(Atlas)), Is.True);
        }

        [Test]
        public void Packing_settings_are_stored_with_a_disabled_packer_or_the_answer_says_that_they_are_not()
        {
            EditorSettings.spritePackerMode = SpritePackerMode.Disabled;

            var data = Ok(new { path = Atlas, packables = new[] { Frames }, padding = 8 });

            Assert.That((string)data["note"], Does.Contain("delete this file"));
            if (AssetImporter.GetAtPath(Atlas) is SpriteAtlasImporter importer)
            {
                Assert.That(importer.packingSettings.padding, Is.EqualTo(8));
            }
            else
            {
                Assert.That((string)data["note"], Does.Contain("were not stored"));
            }
        }

        [Test]
        public void A_folder_without_sprites_is_taken_but_not_packed()
        {
            AssetDatabase.CreateFolder(Folder, "Later");

            var data = Ok(new { path = Atlas, packables = new[] { AssetDatabase.AssetPathToGUID(Folder + "/Later") } });

            Assert.That(((int)data["sprites"], (bool)data["packed"]), Is.EqualTo((0, false)));
            Assert.That((string)data["note"], Does.Contain("no sprites"));
            Assert.That(File.Exists(Full(Atlas)), Is.True);
        }

        [Test]
        public void The_mode_for_builds_only_is_taken_too()
        {
            EditorSettings.spritePackerMode = SpritePackerMode.SpriteAtlasV2Build;

            var data = Ok(new { path = Atlas, packables = new[] { Frames } });

            Assert.That(((string)data["packerMode"], (bool)data["packed"]), Is.EqualTo(("SpriteAtlasV2Build", true)));
        }

        [Test]
        public void With_atlases_of_the_old_format_the_user_is_to_switch_the_mode()
        {
            EditorSettings.spritePackerMode = (SpritePackerMode)3;
            AssetDatabase.CreateAsset(new SpriteAtlas(), Folder + "/Old.spriteatlas");

            var error = Fails(new { path = Atlas, packables = new[] { Frames } }, ErrorCodes.InvalidArguments, "BuildTimeOnlyAtlas");

            Assert.That(error.Hint, Does.Contain(Folder + "/Old.spriteatlas"));
            Assert.That(error.Hint, Does.Contain("Project Settings > Editor"));
        }

        [Test]
        public void A_packer_of_the_old_version_is_refused()
        {
            // BuildTimeOnlyAtlas, a V1 mode.
            EditorSettings.spritePackerMode = (SpritePackerMode)3;

            var error = Fails(new { path = Atlas, packables = new[] { Frames } }, ErrorCodes.InvalidArguments, "BuildTimeOnlyAtlas");

            Assert.That(error.Hint, Does.Contain("set_settings"));
            Assert.That(File.Exists(Full(Atlas)), Is.False);
        }

        [Test]
        public void Wrong_packables_and_arguments_create_nothing()
        {
            AssetDatabase.CreateAsset(new Material(Shader.Find("Sprites/Default")), Folder + "/Mat.mat");
            Picture(Folder + "/Plain.png", null);
            new GameObject("Scene object");

            Fails(new { path = Atlas, packables = new string[0] }, ErrorCodes.InvalidArguments, "empty");
            Fails(new { path = Atlas, packables = new[] { Frames, Folder + "/Mat.mat" } }, ErrorCodes.InvalidArguments, "Material");
            Fails(new { path = Atlas, packables = new[] { "/Scene object" } }, ErrorCodes.InvalidArguments, "GameObject");
            Fails(new { path = Atlas, packables = new[] { Frames, " " } }, ErrorCodes.InvalidArguments, "empty entry");
            Fails(new { path = Atlas, packables = new[] { Folder + "/Plain.png" } }, ErrorCodes.InvalidArguments, "no sprites");
            Fails(new { path = Atlas, packables = new[] { Sheet + "#Hero_9" } }, "OBJECT_NOT_FOUND", "Hero_9");
            Fails(new { path = Atlas, packables = new[] { Folder + "/Missing.png" } }, "OBJECT_NOT_FOUND", "Missing.png");
            Fails(new { path = Atlas, packables = new[] { Frames }, padding = 3 }, ErrorCodes.InvalidArguments, "padding");
            Fails(new { path = Folder + "/Missing/Hero.spriteatlasv2", packables = new[] { Frames } }, ErrorCodes.InvalidArguments, "does not exist");
            Fails(new { path = Folder + "/Hero.spriteatlas", packables = new[] { Frames } }, ErrorCodes.InvalidArguments, ".spriteatlasv2");

            Assert.That(File.Exists(Full(Atlas)), Is.False);
            Assert.That(File.Exists(Full(Folder + "/Hero.spriteatlas")), Is.False);
        }

        [Test]
        public void A_taken_path_is_refused()
        {
            Ok(new { path = Atlas, packables = new[] { Frames } });
            var bytes = File.ReadAllBytes(Full(Atlas));

            Fails(new { path = Atlas, packables = new[] { Coin } }, "ASSET_EXISTS", Atlas);

            Assert.That(File.ReadAllBytes(Full(Atlas)), Is.EqualTo(bytes));
        }

        [Test]
        public void Undo_removes_the_atlas()
        {
            Ok(new { path = Atlas, packables = new[] { Frames }, padding = 2 });

            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(_lastId, false, false);
            AssetDatabase.Refresh();

            Assert.That(report.Problems, Is.Null);
            Assert.That(File.Exists(Full(Atlas)), Is.False);
            Assert.That(File.Exists(Full(Atlas + ".meta")), Is.False);
        }

        // An opaque picture of 16x8; as sprites, of two cells or as one, or left as Default when there is no mode.
        private static void Picture(string path, SpriteImportMode? mode)
        {
            var texture = new Texture2D(16, 8, TextureFormat.RGBA32, false);
            texture.SetPixels32(Enumerable.Repeat(new Color32(200, 80, 40, 255), 16 * 8).ToArray());
            File.WriteAllBytes(Full(path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = mode == null ? TextureImporterType.Default : TextureImporterType.Sprite;
            if (mode != null)
            {
                importer.spriteImportMode = mode.Value;
                importer.mipmapEnabled = false;
                importer.npotScale = TextureImporterNPOTScale.None;
            }

            if (mode == SpriteImportMode.Multiple)
            {
#pragma warning disable CS0618 // The sprite editor package is not a dependency.
                importer.spritesheet = Enumerable.Range(0, 2)
                    .Select(i => new SpriteMetaData { name = "Hero_" + i, rect = new Rect(i * 8, 0, 8, 8) })
                    .ToArray();
#pragma warning restore CS0618
            }

            importer.SaveAndReimport();
        }

        private static List<Sprite> Sprites(string path)
        {
            return AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToList();
        }

        private JToken Ok(object args)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private ErrorInfo Fails(object args, string code, string text)
        {
            var result = Call(args);
            Assert.That(result.Ok, Is.False, $"{JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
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
