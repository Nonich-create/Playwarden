using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Materials through the real dispatcher, in the Built-in Render Pipeline and in URP.</summary>
    [Category("Slow")]
    public class MaterialToolsTests
    {
        private const string Folder = "Assets/AiBridgeMaterialTests";
        private const string PrefsKey = "UnityAiBridge.tests.material";
        private const string Glass = Folder + "/Glass.mat";
        private const string UrpLit = "Universal Render Pipeline/Lit";
        private const int Side = 64;

        private DispatcherHarness _bridge;
        private TestPipeline _pipeline;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeMaterialTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(), Path.GetDirectoryName(Application.dataPath));
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            _pipeline?.Dispose();
            _pipeline = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
            ReferenceIndex.Invalidate();
        }

        // ----- get_render_pipeline -----

        [TestCase("BuiltIn", "BuiltIn", null, "Standard")]
        [TestCase("URP", "URP", "UniversalRenderer", UrpLit)]
        [TestCase("URP2D", "URP", "Renderer2D", "Universal Render Pipeline/2D/Sprite-Lit-Default")]
        public void Pipeline_is_told_with_its_renderer_and_shader(string pipeline, string kind, string renderer, string shader)
        {
            _pipeline = TestPipeline.Use(pipeline);

            Ok("get_render_pipeline", new { }, out var data);

            Assert.That((string)data["kind"], Is.EqualTo(kind));
            Assert.That((string)data["renderer"], Is.EqualTo(renderer));
            Assert.That((string)data["defaultShader"], Is.EqualTo(shader));
            Assert.That((string)data["colorSpace"], Is.EqualTo(PlayerSettings.colorSpace.ToString()));
            Assert.That((string)data["asset"], Is.EqualTo(pipeline == "BuiltIn" ? null : "Test pipeline"));
            Assert.That(data["note"] != null, Is.EqualTo(pipeline == "URP2D"), "Light2D lights a 2D project.");
        }

        [Test]
        public void Pipeline_of_the_quality_level_counts_also_without_one_in_the_graphics_settings()
        {
            _pipeline = TestPipeline.Use("URP");
            GraphicsSettings.defaultRenderPipeline = null;

            Ok("get_render_pipeline", new { }, out var data);

            Assert.That((string)data["kind"], Is.EqualTo("URP"));
            Assert.That((string)data["assetFrom"], Does.Contain("quality level"));
        }

        // ----- create_material -----

        [Test]
        public void One_command_makes_a_see_through_blue_material([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);

            Ok("create_material", new { path = Glass, surface = new { color = "#0000FF80", transparent = true } }, out var data);
            Ok("create_material", new { path = Folder + "/Paint.mat", surface = new { color = "#0000FF" } }, out _);

            Assert.That((string)data["shader"], Is.EqualTo(pipeline == "URP" ? UrpLit : "Standard"));
            Assert.That((int)data["renderQueue"], Is.EqualTo(3000));
            Assert.That(data["warnings"], Is.Null);
            Assert.That(Load(Glass).GetTag("RenderType", false), Is.EqualTo("Transparent"));
            Assert.That(Load(Glass).GetColor(pipeline == "URP" ? "_BaseColor" : "_Color").b, Is.EqualTo(1));

            MakeWall("Red", Unlit(Color.red), 1);
            var front = MakeWall("Front", Load(Glass), 0);
            var through = Look();
            front.sharedMaterial = Load(Folder + "/Paint.mat");
            var painted = Look();

            Assert.That(through.b, Is.GreaterThan(0.2f), "The blue is there.");
            Assert.That(through.r, Is.GreaterThan(0.3f), "The red wall shows through.");
            Assert.That(painted.b, Is.GreaterThan(0.2f));
            Assert.That(painted.r, Is.LessThan(0.25f), "An opaque material hides the wall.");
        }

        [Test]
        public void Emission_shines_without_light_and_stays_when_the_Inspector_looks_at_the_material([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);

            Ok("create_material", new { path = Glass, surface = new { color = "#000000", emission = "#00FF00" } }, out var data);

            Assert.That(data["keywords"].Select(k => (string)k), Does.Contain("_EMISSION"));
            var material = Load(Glass);
            SurfaceMapper.Validate(material);
            Assert.That(material.IsKeywordEnabled("_EMISSION"), Is.True, "After the next validation.");
            AssetDatabase.ImportAsset(Glass, ImportAssetOptions.ForceUpdate);
            Assert.That(Load(Glass).IsKeywordEnabled("_EMISSION"), Is.True, "In the file.");
            MakeWall("Lamp", Load(Glass), 0);
            Assert.That(Look(false).g, Is.GreaterThan(0.8f));

            Ok("set_material", new { material = Glass, surface = new { emission = "#000000" }, changeShared = true }, out data);

            Assert.That(data["keywords"].Select(k => (string)k), Does.Not.Contain("_EMISSION"));
            Assert.That(Look(false).g, Is.LessThan(0.2f));
        }

        [Test]
        public void Emission_by_the_exact_name_shines_too()
        {
            Ok("create_material", new { path = Glass, properties = new { _EmissionColor = new { r = 0, g = 2, b = 0 } } }, out var data);

            Assert.That(data["keywords"].Select(k => (string)k), Does.Contain("_EMISSION"));
            Assert.That((float)data["changes"]["_EmissionColor"]["after"]["g"], Is.EqualTo(2));
        }

        [TestCase(ColorSpace.Gamma, 1f)]
        [TestCase(ColorSpace.Linear, 0.428f)]
        public void Emission_looks_as_given_also_with_linear_colours(ColorSpace space, float expected)
        {
            TestPipeline.Use("URP")?.Dispose();
            var material = new Material(Shader.Find(UrpLit));
            try
            {
                var surface = new SurfaceSpec { Emission = "#800000", EmissionIntensity = 2 };

                SurfaceMapper.Plan(null, material, surface, null, UrpLit, space).Apply(material);

                Assert.That(material.GetColor("_EmissionColor").r, Is.EqualTo(expected).Within(0.01f), "Unity does not convert an HDR colour.");
            }
            finally
            {
                Object.DestroyImmediate(material);
            }
        }

        [Test]
        public void Metal_texture_and_tiling_go_to_the_properties_of_the_pipeline([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);
            var picture = Texture("Wood", Color.yellow);

            Ok("create_material", new
            {
                path = Glass, surface = new { texture = picture, metallic = 0.75, smoothness = 0.25, normalMap = picture, tiling = new { x = 2, y = 3 } }
            }, out var data);

            var material = Load(Glass);
            var isUrp = pipeline == "URP";
            Assert.That(AssetDatabase.GetAssetPath(material.GetTexture(isUrp ? "_BaseMap" : "_MainTex")), Is.EqualTo(picture));
            Assert.That(material.GetTextureScale(isUrp ? "_BaseMap" : "_MainTex"), Is.EqualTo(new Vector2(2, 3)));
            Assert.That(material.GetFloat("_Metallic"), Is.EqualTo(0.75f));
            Assert.That(material.GetFloat(isUrp ? "_Smoothness" : "_Glossiness"), Is.EqualTo(0.25f));
            Assert.That(material.IsKeywordEnabled("_NORMALMAP"), Is.True);
            Assert.That((string)data["warnings"].Single(), Does.Contain("not imported as a normal map"));
        }

        [Test]
        public void Cut_out_material_drops_pixels_and_can_go_back([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);
            Ok("create_material", new { path = Glass, surface = new { color = "#0000FF40", alphaClip = 0.5 } }, out var data);
            Assert.That((int)data["renderQueue"], Is.EqualTo(2450));
            Assert.That(Load(Glass).IsKeywordEnabled("_ALPHATEST_ON"), Is.True);
            MakeWall("Red", Unlit(Color.red), 1);
            MakeWall("Front", Load(Glass), 0);
            Assert.That(Look().r, Is.GreaterThan(0.9f), "All of it is cut out.");

            Ok("set_material", new { material = Glass, surface = new { alphaClip = 0 } }, out data);

            Assert.That(Load(Glass).IsKeywordEnabled("_ALPHATEST_ON"), Is.False);
            Assert.That(Load(Glass).renderQueue, Is.EqualTo(2000));
            Assert.That((string)data["warnings"].Single(), Does.Contain("alpha below 1"));
            Assert.That(Look().r, Is.LessThan(0.25f));
        }

        [Test]
        public void Transparent_and_opaque_again_is_the_same_as_before([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);
            Ok("create_material", new { path = Glass }, out _);
            var keywords = Load(Glass).shaderKeywords;

            Ok("set_material", new { material = Glass, surface = new { transparent = true } }, out var data);
            Assert.That((string)data["warnings"].Single(), Does.Contain("nothing shows through"));
            Ok("set_material", new { material = Glass, surface = new { transparent = false } }, out data);

            Assert.That((int)data["renderQueue"], Is.EqualTo(2000));
            Assert.That(Load(Glass).shaderKeywords, Is.EquivalentTo(keywords));
            Assert.That(Load(Glass).GetFloat("_ZWrite"), Is.EqualTo(1));
        }

        [TestCase("BuiltIn", UrpLit, "Built-in Render Pipeline", "'Standard'")]
        [TestCase("BuiltIn", "Universal Render Pipeline/Unlit", "Built-in Render Pipeline", "'Unlit/Color'")]
        [TestCase("BuiltIn", "Universal Render Pipeline/2D/Sprite-Lit-Default", "Built-in Render Pipeline", "'Sprites/Default'")]
        [TestCase("URP", "Standard", "URP", "'Universal Render Pipeline/Lit'")]
        [TestCase("URP", "Mobile/Diffuse", "URP", "'Universal Render Pipeline/Lit'")]
        [TestCase("URP2D", "Sprites/Diffuse", "URP", "'Universal Render Pipeline/2D/Sprite-Lit-Default'")]
        public void Shader_of_another_pipeline_is_refused_with_the_right_one(string pipeline, string shader, string current, string better)
        {
            TestPipeline.Use("URP")?.Dispose();
            _pipeline = TestPipeline.Use(pipeline);

            var error = Fails("create_material", new { path = Glass, shader }, ToolErrorCodes.WrongPipelineShader, shader);

            Assert.That(error.Message, Does.Contain(current).And.Contain("magenta"));
            Assert.That(error.Hint, Does.Contain(better));
            Assert.That(AssetDatabase.AssetPathExists(Glass), Is.False);
        }

        [Test]
        public void Shaders_that_every_pipeline_draws_are_taken([Values("BuiltIn", "URP", "URP2D")] string pipeline, [Values("Unlit/Color", "Sprites/Default", "UI/Default", "Lit", "Unlit", "Sprite")] string shader)
        {
            _pipeline = TestPipeline.Use(pipeline);

            Ok("create_material", new { path = Glass, shader }, out var data);

            var warning = (string)data["warnings"]?.Single();
            Assert.That(warning, pipeline == "URP2D" && shader == "Lit" ? Does.Contain("without any light") : Is.Null);
        }

        [Test]
        public void Project_with_the_2D_renderer_gets_the_material_of_sprites()
        {
            _pipeline = TestPipeline.Use("URP2D");

            Ok("create_material", new { path = Glass, surface = new { color = "#0000FF80", transparent = true } }, out var data);

            Assert.That((string)data["shader"], Is.EqualTo("Universal Render Pipeline/2D/Sprite-Lit-Default"));
            var error = Fails("set_material", new { material = Glass, surface = new { metallic = 1, transparent = false } }, ToolErrorCodes.ShaderPropertyMissing, "'metallic', 'transparent'");
            Assert.That(error.Hint, Does.Contain(UrpLit));
        }

        [Test]
        public void Sprite_of_a_2D_project_shows_its_material()
        {
            _pipeline = TestPipeline.Use("URP2D");
            Ok("create_material", new { path = Glass, shader = "Universal Render Pipeline/2D/Sprite-Unlit-Default", surface = new { color = "#0000FF80" } }, out _);
            Ok("create_material", new { path = Folder + "/Lit.mat", surface = new { color = "#0000FF80" } }, out _);
            MakeWall("Red", Unlit(Color.red), 1);
            var sprite = new GameObject("Sprite").AddComponent<SpriteRenderer>();
            var picture = new Texture2D(8, 8);
            picture.SetPixels(Enumerable.Repeat(Color.white, 64).ToArray());
            picture.Apply();
            sprite.sprite = Sprite.Create(picture, new Rect(0, 0, 8, 8), Vector2.one / 2, 8);
            try
            {
                Ok("assign_material", new { targets = new[] { "/Sprite" }, material = Glass }, out _);
                var unlit = Look();
                Ok("assign_material", new { targets = new[] { "/Sprite" }, material = Folder + "/Lit.mat" }, out _);
                var lit = Look();

                Assert.That(unlit.b, Is.GreaterThan(0.3f));
                Assert.That(lit.b, Is.GreaterThan(0.3f), "Without any Light2D too.");
                Assert.That(unlit.r, Is.GreaterThan(0.3f), "The red wall shows through.");
            }
            finally
            {
                Object.DestroyImmediate(sprite.sprite);
                Object.DestroyImmediate(picture);
            }
        }

        [Test]
        public void Taken_path_wrong_extension_and_missing_folder_are_refused()
        {
            Ok("create_material", new { path = Glass }, out _);
            var before = File.ReadAllText(Glass);

            Fails("create_material", new { path = Glass, surface = new { color = "#FF0000" } }, ToolErrorCodes.AssetExists, Glass);
            Fails("create_material", new { path = Folder + "/Glass.asset" }, ToolErrorCodes.InvalidArguments, ".mat");
            Fails("create_material", new { path = Folder + "/No/Glass.mat" }, ToolErrorCodes.InvalidArguments, "does not exist");

            Assert.That(File.ReadAllText(Glass), Is.EqualTo(before));
        }

        [Test]
        public void Wrong_names_and_values_make_no_file()
        {
            var error = Fails("create_material", new { path = Glass, properties = new { _BaseColor = "#FF0000", _Glossines = 1 } }, ToolErrorCodes.ShaderPropertyMissing, "'_BaseColor'");
            Assert.That(error.Message, Does.Contain("did you mean '_Glossiness'?"), "All of them at once.");
            Fails("create_material", new { path = Glass, shader = "Unlit/Color", surface = new { color = "#FF0000", emission = "#FF0000" } }, ToolErrorCodes.ShaderPropertyMissing, "'emission'");
            Fails("create_material", new { path = Glass, shader = "Standart" }, ToolErrorCodes.ObjectNotFound, "Standart");
            foreach (var (surface, text) in new (object, string)[]
                     {
                         (new { metallic = 1.5 }, "'metallic'"), (new { color = new { r = 2, g = 0, b = 0, a = 1 } }, "'color'"), (new { emissionIntensity = 2 }, "needs 'emission'"),
                         (new { transparent = true, alphaClip = 0.5 }, "not both")
                     })
            {
                Fails("create_material", new { path = Glass, surface }, ToolErrorCodes.InvalidArguments, text);
            }

            foreach (var (properties, text) in new (object, string)[]
                     {
                         (new { _Metallic = 3 }, "from 0 to 1"), (new { _Metallic = "much" }, "a number"), (new { _Color = "redd" }, "a colour"), (new { _Color = new { r = 1 } }, "a colour"),
                         (new { _MainTex = 5 }, "path of a texture")
                     })
            {
                Fails("create_material", new { path = Glass, properties }, ToolErrorCodes.InvalidArguments, text);
            }

            Fails("create_material", new { path = Glass, surface = new { texture = Folder + "/None.png" } }, ToolErrorCodes.ObjectNotFound, "None.png");
            Assert.That(Directory.GetFiles(Folder), Is.Empty);
        }

        // ----- set_material -----

        [Test]
        public void Failed_change_leaves_the_file_as_it_was([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);
            Ok("create_material", new { path = Glass }, out _);
            var before = File.ReadAllText(Glass);

            Fails("set_material", new { material = Glass, surface = new { color = "#FF0000" }, properties = new { _Nothing = 1 } }, ToolErrorCodes.ShaderPropertyMissing, "_Nothing");
            Fails("set_material", new { material = Glass }, ToolErrorCodes.InvalidArguments, "nothing to change");

            Assert.That(File.ReadAllText(Glass), Is.EqualTo(before));
            Assert.That(EditorUtility.IsDirty(Load(Glass)), Is.False);
        }

        [Test]
        public void Change_is_complete_in_the_file_and_goes_back([Values("BuiltIn", "URP")] string pipeline)
        {
            _pipeline = TestPipeline.Use(pipeline);
            Ok("create_material", new { path = Glass, surface = new { color = "#00FF00" } }, out _);
            Assert.That(UnsavedAssets.Find(p => p == Glass), Is.Empty, "Saved later, it would look like the work of somebody else.");
            var before = File.ReadAllText(Glass);

            var id = Ok("set_material", new { material = AssetDatabase.AssetPathToGUID(Glass), surface = new { color = "#FF0000", transparent = true } }, out var data);

            Assert.That(UnsavedAssets.Find(p => p == Glass), Is.Empty);
            var color = pipeline == "URP" ? "_BaseColor" : "_Color";
            Assert.That((float)data["changes"][color]["before"]["g"], Is.EqualTo(1));
            Assert.That((float)data["changes"][color]["after"]["r"], Is.EqualTo(1));
            var after = File.ReadAllText(Glass);
            AssetDatabase.SaveAssets();
            Assert.That(File.ReadAllText(Glass), Is.EqualTo(after), "Nothing was left to save.");

            Revert(id);

            Assert.That(File.ReadAllText(Glass), Is.EqualTo(before));
            Assert.That(Load(Glass).GetColor(color), Is.EqualTo(Color.green));
        }

        [Test]
        public void Material_of_create_asset_is_complete_in_the_file_too()
        {
            _pipeline = TestPipeline.Use("URP");

            Ok("create_asset", new { type = "Material", path = Glass }, out _);

            Assert.That(Load(Glass).shader.name, Is.EqualTo(UrpLit));
            Assert.That(UnsavedAssets.Find(p => p == Glass), Is.Empty);
        }

        [Test]
        public void Property_that_the_shader_derives_is_told()
        {
            Ok("create_material", new { path = Glass, properties = new { _SrcBlend = 5 } }, out var data);

            Assert.That((string)data["warnings"].Single(), Does.Contain("'_SrcBlend' does not have the given value"));
            Assert.That(Load(Glass).GetFloat("_SrcBlend"), Is.EqualTo(1));
        }

        [Test]
        public void Null_removes_a_texture_and_a_switch_takes_true_and_false()
        {
            Ok("create_material", new { path = Glass, surface = new { texture = Texture("Wood", Color.yellow) } }, out _);

            Ok("set_material", new { material = Glass, properties = new { _MainTex = (string)null, _SpecularHighlights = false } }, out _);

            Assert.That(Load(Glass).mainTexture, Is.Null);
            Assert.That(Load(Glass).IsKeywordEnabled("_SPECULARHIGHLIGHTS_OFF"), Is.True, "A [ToggleOff] of the shader.");
        }

        [Test]
        public void Material_of_several_objects_is_changed_only_when_it_is_meant()
        {
            Ok("create_material", new { path = Glass }, out _);
            MakeWall("One", Load(Glass), 0);
            Ok("set_material", new { material = Glass, surface = new { color = "#00FF00" } }, out var data);
            Assert.That((int)data["usedByObjects"], Is.EqualTo(1));
            MakeWall("Two", Load(Glass), 1);
            var before = File.ReadAllText(Glass);

            var error = Fails("set_material", new { material = Glass, surface = new { color = "#FF0000" } }, ToolErrorCodes.AssetInUse, "2 objects");

            Assert.That(error.Message, Does.Contain("/One").And.Contain("/Two"));
            Assert.That(error.Hint, Does.Contain("changeShared: true").And.Contain("copy_asset"));
            Assert.That(File.ReadAllText(Glass), Is.EqualTo(before));
            Ok("set_material", new { material = Glass, surface = new { color = "#FF0000" }, changeShared = true }, out data);
            Assert.That((int)data["usedByObjects"], Is.EqualTo(2));
        }

        [Test]
        public void Material_of_several_closed_scenes_is_changed_only_when_it_is_meant()
        {
            Ok("create_material", new { path = Glass }, out _);
            foreach (var name in new[] { "A", "B" })
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                MakeWall("Wall", Load(Glass), 0);
                EditorSceneManager.SaveScene(UnityEngine.SceneManagement.SceneManager.GetActiveScene(), $"{Folder}/{name}.unity");
            }

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            Fails("set_material", new { material = Glass, surface = new { color = "#FF0000" } }, ToolErrorCodes.AssetInUse, $"{Folder}/A.unity, {Folder}/B.unity");
        }

        [Test]
        public void Material_that_is_no_file_of_the_project_is_not_changed()
        {
            var builtIn = GameObject.CreatePrimitive(PrimitiveType.Cube).GetComponent<Renderer>().sharedMaterial;
            var id = GlobalObjectId.GetGlobalObjectIdSlow(builtIn).ToString();

            Fails("set_material", new { material = id, surface = new { color = "#FF0000" } }, ToolErrorCodes.InvalidArguments, "built into Unity");
        }

        // ----- assign_material -----

        [Test]
        public void Assigned_material_is_shared_and_leaves_no_copy_in_the_scene()
        {
            Ok("create_material", new { path = Glass }, out _);
            var one = MakeWall("One", Load(Glass), 0);
            var old = one.sharedMaterial;
            var two = GameObject.CreatePrimitive(PrimitiveType.Sphere).GetComponent<Renderer>();
            Ok("create_material", new { path = Folder + "/New.mat" }, out _);
            var copies = InMemory();

            var id = Ok("assign_material", new { targets = new[] { "/One", "/Sphere", "/One" }, material = Folder + "/New.mat" }, out var data);

            var asset = Load(Folder + "/New.mat");
            Assert.That(one.sharedMaterial, Is.SameAs(asset));
            Assert.That(two.sharedMaterial, Is.SameAs(asset));
            Assert.That(InMemory(), Is.EqualTo(copies));
            Assert.That(data["assigned"].Count(), Is.EqualTo(2), "One of them was given twice.");
            Assert.That((string)data["assigned"][0]["before"], Is.EqualTo(Glass));

            Revert(id);

            Assert.That(one.sharedMaterial, Is.SameAs(old));
        }

        [Test]
        public void Only_the_named_slot_changes_and_a_wrong_one_is_refused()
        {
            Ok("create_material", new { path = Glass }, out _);
            var wall = MakeWall("Wall", Unlit(Color.red), 0);
            wall.sharedMaterials = new[] { wall.sharedMaterial, wall.sharedMaterial };
            var first = wall.sharedMaterial;

            Ok("assign_material", new { targets = new[] { "/Wall" }, material = Glass, slot = 1 }, out var data);

            Assert.That(wall.sharedMaterials, Is.EqualTo(new[] { first, Load(Glass) }));
            Assert.That((int)data["assigned"][0]["slots"], Is.EqualTo(2));
            foreach (var slot in new[] { 2, -1 })
            {
                Fails("assign_material", new { targets = new[] { "/Wall" }, material = Glass, slot }, ToolErrorCodes.InvalidArguments, "2 material slots");
            }
        }

        [Test]
        public void One_wrong_target_changes_none()
        {
            Ok("create_material", new { path = Glass }, out _);
            var wall = MakeWall("Wall", Unlit(Color.red), 0);
            var old = wall.sharedMaterial;
            wall.transform.SetParent(new GameObject("House").transform);

            var error = Fails("assign_material", new { targets = new[] { "/House/Wall", "/House" }, material = Glass }, ToolErrorCodes.InvalidArguments, "'/House' has no Renderer");

            Assert.That(error.Hint, Does.Contain("Wall ("));
            Assert.That(wall.sharedMaterial, Is.SameAs(old));
        }

        [Test]
        public void Material_goes_into_a_prefab_file_and_back()
        {
            Ok("create_material", new { path = Glass }, out _);
            var wall = MakeWall("Wall", Unlit(Color.red), 0);
            var prefab = Folder + "/Wall.prefab";
            PrefabUtility.SaveAsPrefabAsset(wall.gameObject, prefab);

            var id = Ok("assign_material", new { targets = new[] { prefab + "#/Wall" }, material = Glass }, out _);

            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefab).GetComponent<Renderer>().sharedMaterial, Is.SameAs(Load(Glass)));
            Fails("assign_material", new { targets = new[] { prefab + "#/Wall", "/Wall" }, material = Glass }, ToolErrorCodes.InvalidArguments, "of a scene and of a prefab");
            Revert(id);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(prefab).GetComponent<Renderer>().sharedMaterial, Is.Not.SameAs(Load(Glass)));
        }

        [Test]
        public void Material_of_another_pipeline_is_assigned_with_a_warning()
        {
            Ok("create_material", new { path = Glass }, out _);
            MakeWall("Wall", null, 0);
            _pipeline = TestPipeline.Use("URP");

            Ok("assign_material", new { targets = new[] { "/Wall" }, material = Glass }, out var data);

            Assert.That((string)data["warnings"].Single(), Does.Contain("magenta"));
        }

        // ----- get_shader_properties -----

        [Test]
        public void Shader_properties_come_with_ranges_and_the_words_of_surface()
        {
            TestPipeline.Use("URP")?.Dispose();

            Ok("get_shader_properties", new { shader = UrpLit, limit = 500 }, out var data);

            Assert.That((string)data["problem"], Does.Contain("cannot draw"), "The project uses the Built-in Render Pipeline.");
            Assert.That(((JObject)data["surface"]).Properties().Select(p => p.Name),
                Is.EquivalentTo(new[] { "color", "texture", "metallic", "smoothness", "normalMap", "emission", "transparent", "alphaClip", "tiling" }));
            Assert.That((string)data["surface"]["color"], Is.EqualTo("_BaseColor"));
            var metallic = data["properties"].Single(p => (string)p["name"] == "_Metallic");
            Assert.That(((string)metallic["type"], (float)metallic["min"], (float)metallic["max"]), Is.EqualTo(("Range", 0f, 1f)));
            Assert.That(data["properties"].Select(p => (string)p["name"]), Does.Not.Contain("_SrcBlend"));
            Assert.That(data["properties"].Count(), Is.EqualTo((int)data["total"]));

            Ok("get_shader_properties", new { shader = UrpLit, includeHidden = true, limit = 5 }, out var all);
            Assert.That((int)all["total"], Is.EqualTo((int)data["total"] + (int)data["hiddenTotal"]));
            Assert.That((string)all["nextCursor"], Is.EqualTo("5"));
        }

        [Test]
        public void Properties_of_a_material_come_with_their_values()
        {
            Ok("create_material", new { path = Glass, surface = new { metallic = 0.5 } }, out _);

            Ok("get_shader_properties", new { shader = Glass }, out var data);

            Assert.That((string)data["shader"], Is.EqualTo("Standard"));
            Assert.That((float)data["properties"].Single(p => (string)p["name"] == "_Metallic")["value"], Is.EqualTo(0.5f));
        }

        // ----- pictures for the one who looks at them -----

        [Test]
        public void Pictures_of_four_materials([Values("BuiltIn", "URP", "URP2D")] string pipeline)
        {
            var folder = Environment.GetEnvironmentVariable("UAB_MATERIAL_PICTURES");
            if (string.IsNullOrEmpty(folder))
            {
                Assert.Ignore("Only when UAB_MATERIAL_PICTURES names a folder.");
            }

            _pipeline = TestPipeline.Use(pipeline);
            var picture = Texture("Wood", Color.yellow, true);
            MakeWall("Back", Unlit(new Color(0.8f, 0.8f, 0.7f)), 3).transform.localScale = new Vector3(8, 2, 1);
            MakeWall("Stripe", Unlit(Color.red), 2).transform.localScale = new Vector3(8, 0.3f, 1);
            var surfaces = new object[]
            {
                new { color = "#0040FF60", transparent = true }, new { color = "#FFD080", metallic = 1, smoothness = 0.8 },
                new { color = "#202020", emission = "#FF8000" }, new { texture = picture, tiling = new { x = 4, y = 4 } }
            };
            for (var i = 0; i < surfaces.Length; i++)
            {
                var path = $"{Folder}/M{i}.mat";
                Ok("create_material", new { path, shader = "Lit", surface = surfaces[i] }, out _);
                var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                ball.name = "Ball" + i;
                ball.transform.position = new Vector3(i * 1.3f - 1.95f, 0, 0);
                Ok("assign_material", new { targets = new[] { "/Ball" + i }, material = path }, out _);
            }

            var light = new GameObject("Sun").AddComponent<Light>();
            light.type = LightType.Directional;
            light.transform.rotation = Quaternion.Euler(40, 30, 0);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"{pipeline}-{PlayerSettings.colorSpace}.png"), SceneRenderer.WithCamera(camera =>
            {
                camera.transform.position = new Vector3(0, 0, -5);
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.gray;
                return SceneRenderer.Render(camera, 960, 400);
            }));
        }

        // ----- helpers -----

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates()
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(MaterialTools) || m.DeclaringType == typeof(AssetEditTools))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }

        private ResultMessage Call(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private string Ok(string tool, object args, out JToken data)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.True, result.Error?.Message);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            Assert.That(result.Error.Message, Does.Contain(text));
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static Material Load(string path)
        {
            return AssetDatabase.LoadAssetAtPath<Material>(path);
        }

        private static int InMemory()
        {
            return Resources.FindObjectsOfTypeAll<Material>().Count(m => !EditorUtility.IsPersistent(m));
        }

        // A colour that does not depend on light. The asset goes with the folder.
        private static Material Unlit(Color color)
        {
            var material = new Material(Shader.Find("Unlit/Color")) { color = color };
            AssetDatabase.CreateAsset(material, AssetDatabase.GenerateUniqueAssetPath(Folder + "/Unlit.mat"));
            return material;
        }

        private static Renderer MakeWall(string name, Material material, float z)
        {
            var wall = GameObject.CreatePrimitive(PrimitiveType.Quad);
            wall.name = name;
            wall.transform.position = new Vector3(0, 0, z);
            wall.GetComponent<Renderer>().sharedMaterial = material;
            return wall.GetComponent<Renderer>();
        }

        // The colour in the middle of a picture from the front.
        private static Color Look(bool withLight = true)
        {
            var sun = new GameObject("Sun");
            var light = sun.AddComponent<Light>();
            light.type = LightType.Directional;
            light.enabled = withLight;
            // From above: its reflection does not go into the camera.
            light.transform.rotation = Quaternion.Euler(50, 0, 0);
            var (mode, ambient) = (RenderSettings.ambientMode, RenderSettings.ambientLight);
            try
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = Color.black;
                return SceneRenderer.WithCamera(camera =>
                {
                    camera.transform.position = new Vector3(0, 0, -2);
                    camera.orthographic = true;
                    camera.orthographicSize = 0.4f;
                    camera.clearFlags = CameraClearFlags.SolidColor;
                    camera.backgroundColor = Color.black;
                    var picture = SceneRenderer.Capture(camera, Side, Side);
                    try
                    {
                        return picture.GetPixel(Side / 2, Side / 2);
                    }
                    finally
                    {
                        Object.DestroyImmediate(picture);
                    }
                });
            }
            finally
            {
                (RenderSettings.ambientMode, RenderSettings.ambientLight) = (mode, ambient);
                Object.DestroyImmediate(sun);
            }
        }

        private static string Texture(string name, Color color, bool striped = false)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(4, 4);
            texture.SetPixels(Enumerable.Range(0, 16).Select(i => striped && i % 4 > 1 ? Color.blue : color).ToArray());
            File.WriteAllBytes(path, texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            return path;
        }
    }
}
