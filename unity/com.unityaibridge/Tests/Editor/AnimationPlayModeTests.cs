using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>
    /// An animation that the tools have made, in the running game. The test enters Play Mode from Edit Mode, and the domain is kept:
    /// that is the only way to stay in the test, and it is a setting that projects use.
    /// </summary>
    public class AnimationPlayModeTests
    {
        private const string Folder = "Assets/AiBridgeAnimationPlayTests";
        private const string PrefsKey = "UnityAiBridge.tests.animationplay";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAnimationPlayTests");
            Undo.ClearAll();
            _number = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            _bridge?.Dispose();
            _bridge = null;
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator A_flipbook_made_by_the_tools_shows_its_sprites_in_the_game_in_the_order_of_the_keys()
        {
            var frames = new[] { SpriteTexture("Run0", Color.red), SpriteTexture("Run1", Color.green), SpriteTexture("Run2", Color.blue) };
            var hero = new GameObject("Hero");
            var body = new GameObject("Body");
            body.transform.SetParent(hero.transform);
            body.AddComponent<SpriteRenderer>();
            var clip = Folder + "/Run.anim";
            var controller = Folder + "/Hero.controller";
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(AnimationClipTools), typeof(AnimatorTools), typeof(AnimationPreviewTools)), Path.GetDirectoryName(Application.dataPath));
            Ok("create_animation_clip", new
            {
                path = clip,
                target = "/Hero",
                length = 0.6f,
                loop = true,
                tracks = new object[]
                {
                    new
                    {
                        path = "Body",
                        component = "SpriteRenderer",
                        property = "m_Sprite",
                        keys = new object[] { new { time = 0f, value = frames[0] }, new { time = 0.2f, value = frames[1] }, new { time = 0.4f, value = frames[2] } }
                    }
                }
            });
            Ok("apply_animator_controller", new
            {
                path = controller,
                spec = JObject.FromObject(new { layers = new object[] { new { name = "Base Layer", states = new object[] { new { name = "Run", motion = clip, isDefault = true } } } } })
            });
            Ok("set_animator", new { target = "/Hero", controller });
            var check = Ok("validate_animation", new { target = "/Hero" });
            Assert.That((bool)check["ok"], Is.True, check.ToString());
            _bridge.Dispose();
            _bridge = null;

            yield return new EnterPlayMode(false);

            var renderer = GameObject.Find("Hero/Body").GetComponent<SpriteRenderer>();
            var seen = new List<string>();
            var start = Time.time;
            for (var i = 0; i < 3000 && Time.time - start < 1.0f; i++)
            {
                var name = renderer.sprite == null ? null : AssetDatabase.GetAssetPath(renderer.sprite);
                if (name != null && (seen.Count == 0 || seen[seen.Count - 1] != name))
                {
                    seen.Add(name);
                }

                yield return null;
            }

            Assert.That(seen.Take(4), Is.EqualTo(new[] { frames[0], frames[1], frames[2], frames[0] }), "The sprites follow the keys, and the loop starts again.");
        }

        [UnityTest]
        public IEnumerator The_axes_without_a_key_of_their_own_stay_where_they_are_in_the_game()
        {
            var hero = new GameObject("Hero");
            var body = new GameObject("Body");
            body.transform.SetParent(hero.transform);
            body.transform.localPosition = new Vector3(5, 6, 7);
            body.transform.localScale = new Vector3(2, 3, 4);
            var clip = Folder + "/Move.anim";
            var controller = Folder + "/Hero.controller";
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(AnimationClipTools), typeof(AnimatorTools)), Path.GetDirectoryName(Application.dataPath));
            object[] Keys(float from, float to) => new object[] { new { time = 0f, value = from, tangent = "linear" }, new { time = 0.2f, value = to } };
            Ok("create_animation_clip", new
            {
                path = clip,
                target = "/Hero",
                tracks = new object[]
                {
                    new { path = "Body", component = "Transform", property = "position.x", keys = Keys(1, 3) },
                    new { path = "Body", component = "Transform", property = "scale.z", keys = Keys(4, 8) }
                }
            });
            Ok("apply_animator_controller", new
            {
                path = controller,
                spec = JObject.FromObject(new { layers = new object[] { new { name = "Base Layer", states = new object[] { new { name = "Move", motion = clip } } } } })
            });
            Ok("set_animator", new { target = "/Hero", controller });
            _bridge.Dispose();
            _bridge = null;

            yield return new EnterPlayMode(false);

            var moved = GameObject.Find("Hero/Body").transform;
            var start = Time.time;
            for (var i = 0; i < 3000 && Time.time - start < 0.5f; i++)
            {
                yield return null;
            }

            Assert.That(Vector3.Distance(moved.localPosition, new Vector3(3, 6, 7)), Is.LessThan(1e-3f), moved.localPosition.ToString());
            Assert.That(Vector3.Distance(moved.localScale, new Vector3(2, 3, 8)), Is.LessThan(1e-3f), moved.localScale.ToString());
        }

        private JToken Ok(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            var result = _bridge.Results.Last();
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            return result.Data;
        }

        private static string SpriteTexture(string name, Color color)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(8, 8);
            texture.SetPixels(Enumerable.Repeat(color, 64).ToArray());
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Application.dataPath), path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return path;
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(params Type[] types)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => types.Contains(m.DeclaringType))
                .Select(m => (m, (BridgeToolAttribute)Attribute.GetCustomAttribute(m, typeof(BridgeToolAttribute)))).ToList();
        }
    }
}
