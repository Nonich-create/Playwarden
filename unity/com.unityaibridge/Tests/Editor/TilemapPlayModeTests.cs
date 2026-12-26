using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Tests.Dispatching;
using UnityAiBridge.Sdk;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.Tilemaps;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>Tile maps with colliders in the game: bodies stand on them.</summary>
    public class TilemapPlayModeTests
    {
        private const string Folder = "Assets/AiBridgeTilemapPlayTests";
        private const string PrefsKey = "UnityAiBridge.tests.tilemapplay";
        private const string Map = "/Grid/Ground";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private DispatcherHarness _bridge;
        private int _number;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            // A script that an earlier test has left or removed still waits for its reload: it would come in the middle of the game and break the run.
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            _optionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _options = EditorSettings.enterPlayModeOptions;
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeTilemapPlayTests");
            Undo.ClearAll();
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(TilemapTools))
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools, Path.GetDirectoryName(Application.dataPath), recordChanges: true);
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
            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator A_body_stands_on_the_floor_of_a_composite_map_in_the_game()
        {
            Ok("create_tiles", new { sprites = new[] { TileTestSprites.Make(Folder, "Floor") }, folder = Folder });
            var tile = AssetDatabase.LoadAssetAtPath<Tile>(Folder + "/Floor.asset");
            Ok("create_tilemap", new { name = "Ground", collider = "composite" });
            // The floor is the row of cells below y = 0.
            var map = GameObject.Find(Map).GetComponent<Tilemap>();
            for (var x = 0; x < 6; x++)
            {
                map.SetTile(new Vector3Int(x, -1, 0), tile);
            }

            var crate = new GameObject("Crate", typeof(Rigidbody2D), typeof(BoxCollider2D));
            crate.transform.position = new Vector3(3, 1.5f, 0);

            yield return new EnterPlayMode(false);

            var body = GameObject.Find("Crate").GetComponent<Rigidbody2D>();
            var frame = Time.frameCount;
            var time = Time.time;
            for (var i = 0; i < 100000 && (Time.frameCount - frame < 60 || Time.time - time < 1.5f); i++)
            {
                yield return null;
            }

            Assert.That(Time.frameCount - frame, Is.GreaterThanOrEqualTo(60));
            Assert.That(body.position.y, Is.EqualTo(0.5f).Within(0.05f), "The box of 1 x 1 rests on the top of the floor.");
        }

        [UnityTest]
        public IEnumerator A_box_level_built_in_three_calls_holds_a_falling_body()
        {
            Ok("create_tilemap", new { name = "Ground", collider = "composite" });
            Ok("create_tiles", new { sprites = new[] { TileTestSprites.Make(Folder, "Wall") }, folder = Folder });
            var data = Ok("paint_tiles", new
            {
                target = Map,
                ops = new[] { new { kind = "rect", tile = Folder + "/Wall.asset", from = new { x = 0, y = 0 }, to = new { x = 29, y = 9 }, outline = true } }
            });

            Assert.That((int)data["changed"], Is.EqualTo(76), "the walls, the floor and the ceiling of 30 x 10");
            var crate = new GameObject("Crate", typeof(Rigidbody2D), typeof(BoxCollider2D));
            crate.transform.position = new Vector3(15, 5, 0);

            yield return new EnterPlayMode(false);

            var body = GameObject.Find("Crate").GetComponent<Rigidbody2D>();
            var frame = Time.frameCount;
            var time = Time.time;
            for (var i = 0; i < 100000 && (Time.frameCount - frame < 60 || Time.time - time < 2f); i++)
            {
                yield return null;
            }

            Assert.That(body.position.y, Is.EqualTo(1.5f).Within(0.05f), "The box of 1 x 1 rests on the floor, the cells of the row y = 0.");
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
    }
}
