using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playwarden.Editor.BuiltinTools;
using Playwarden.Editor.Objects;
using Playwarden.Editor.Tests.Dispatching;
using Playwarden.Protocol;
using Playwarden.Sdk;
using Playwarden.Tests.Components;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Playwarden.Editor.Tests
{
    /// <summary>The commands of the game are called in a running game.</summary>
    [Category("Slow")]
    public class CommandPlayModeTests
    {
        private const string Folder = "Assets/PlaywardenCommandPlayTests";
        private const string PrefsKey = "Playwarden.tests.commandplay";

        private bool _optionsEnabled;
        private EnterPlayModeOptions _options;
        private Object[] _gameWindows;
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
            _gameWindows = GameWindows();
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            var tools = TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == typeof(CommandTools) || m.DeclaringType == typeof(BatchTools))
                .Select(m => (m, m.GetCustomAttribute<BridgeToolAttribute>())).ToList();
            _bridge = new DispatcherHarness(PrefsKey, tools);
            _number = 0;
            CommandProbe.Resets = 0;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (EditorApplication.isPlaying)
            {
                yield return new ExitPlayMode();
            }

            _bridge?.Dispose();
            // Entering Play Mode opens a Game window, in batch mode too, and tests that run later expect none.
            foreach (EditorWindow window in GameWindows().Except(_gameWindows))
            {
                window.Close();
            }

            EditorSettings.enterPlayModeOptionsEnabled = _optionsEnabled;
            EditorSettings.enterPlayModeOptions = _options;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [UnityTest]
        public IEnumerator Command_is_called_on_the_only_object_or_on_none_when_it_is_static()
        {
            yield return new EnterPlayMode(false);
            var bank = Probe("Bank");
            Probe("Off").gameObject.SetActive(false);

            var given = Ok("giveGold", new { amount = 50 });
            Object.DontDestroyOnLoad(bank.gameObject);
            var again = Ok("giveGold", new { amount = 5 });
            var reset = Ok("ResetProbe");
            var many = Ok("manyProbe");
            var longText = Ok("longTextProbe");
            var ofGame = Ok("DoubleProbe", new { value = 4 });
            var plain = Ok("plainStaticProbe");
            var noObject = Refused("plainProbe");

            Assert.That((string)given["name"], Is.EqualTo("giveGold"));
            Assert.That((int)given["result"], Is.EqualTo(50));
            Assert.That((int)given["frame"], Is.EqualTo(Time.frameCount));
            Assert.That(given["truncated"], Is.Null);
            Assert.That((int)again["result"], Is.EqualTo(55), "Also when the object outlives its scene.");
            Assert.That((string)again["target"], Is.EqualTo((string)given["target"]).And.Not.Empty);
            Assert.That(bank.gold, Is.EqualTo(55));
            Assert.That(CommandProbe.Resets, Is.EqualTo(1));
            Assert.That(reset["result"]?.Type, Is.EqualTo(JTokenType.Null), "No result is told, not left out.");
            Assert.That(reset["target"], Is.Null);
            Assert.That((int)ofGame["result"], Is.EqualTo(8), "From an assembly of the player.");
            Assert.That((int)plain["result"], Is.EqualTo(2));
            Assert.That(noObject.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(noObject.Hint, Does.Contain("static"));
            Assert.That(many["result"].Count(), Is.EqualTo(50));
            Assert.That((string)many["truncated"], Does.Contain("50 of 60"));
            Assert.That(((string)longText["result"]).Length, Is.EqualTo(4000));
            Assert.That((string)longText["truncated"], Does.Contain("4000 of 5000"));
            Assert.That(Instances("giveGold"), Is.EqualTo(1));
            Assert.That(Instances("ResetProbe"), Is.Null, "A static method has no objects.");

            var gone = Ok("vanishProbe");

            Assert.That((string)gone["target"], Is.EqualTo((string)given["target"]), "The id is told although the object is gone.");
            var none = Refused("giveGold", new { amount = 1 });
            Assert.That(none.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(Instances("giveGold"), Is.Zero);
        }

        [UnityTest]
        public IEnumerator Command_is_not_called_while_the_game_is_ending()
        {
            yield return new EnterPlayMode(false);
            var probe = Probe("Bank");

            EditorApplication.ExitPlaymode();
            // Directly: the dispatcher asks for the mode only, and the editor still counts as playing here.
            var error = Assert.Throws<ToolException>(() => CommandTools.RunGameCommand(null, "giveGold", JObject.FromObject(new { amount = 1 })));

            Assert.That(error.Code, Is.EqualTo(ToolErrorCodes.WrongEditorState));
            Assert.That(probe.gold, Is.Zero);
            for (var i = 0; i < 100000 && EditorApplication.isPlaying; i++)
            {
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator Among_several_objects_the_target_tells_which_is_meant()
        {
            yield return new EnterPlayMode(false);
            var first = Probe("First");
            var second = Probe("Second");
            var off = Probe("Off");
            off.gameObject.SetActive(false);
            var twice = Probe("Twice");
            twice.gameObject.AddComponent<CommandProbe>();
            _ = new GameObject("Empty");

            var ambiguous = Refused("giveGold", new { amount = 1 });
            var byPath = Ok("giveGold", new { amount = 2 }, "/Second");
            var byId = Ok("giveGold", new { amount = 3 }, (string)byPath["target"]);
            Ok("giveGold", new { amount = 4 }, "/Off");
            var both = Refused("giveGold", new { amount = 1 }, "/Twice");
            var without = Refused("giveGold", new { amount = 1 }, "/Empty");
            var nobody = Refused("giveGold", new { amount = 1 }, "/Nobody");

            var component = Refused("giveGold", new { amount = 1 }, new ObjectResolver(EditorSession.Id).GetId(first.transform));
            var noComponents = Refused("plainProbe", null, "/Second");

            Assert.That(component.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(component.Message, Does.Contain("is a Transform").And.Contain("needs a CommandProbe"));
            Assert.That(noComponents.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(noComponents.Message, Does.Contain("has no PlainCommands"));
            Assert.That(Instances("giveGold"), Is.EqualTo(4));
            Assert.That(ambiguous.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(ambiguous.Hint, Does.Contain((string)byPath["target"]).And.Contain("'First'"));
            Assert.That((int)byId["result"], Is.EqualTo(5));
            Assert.That(both.Code, Is.EqualTo(ToolErrorCodes.AmbiguousObject));
            Assert.That(without.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(without.Message, Does.Contain("has no CommandProbe"));
            Assert.That(nobody.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That((first.gold, second.gold, off.gold, twice.gold), Is.EqualTo((0, 5, 4, 0)));
        }

        [UnityTest]
        public IEnumerator Arguments_are_given_by_name_and_checked_before_the_call()
        {
            yield return new EnterPlayMode(false);
            var probe = Probe("Bank");

            var all = Ok("spawnProbeItem", new { label = "gift", item = "sword", at = new { x = 1, y = 2, z = 3 }, count = 7 });
            var defaults = Ok("spawnProbeItem");
            var cleared = Ok("spawnProbeItem", new { count = (int?)null });

            Assert.That((string)all["result"], Is.EqualTo("Sword x7 at 1,2,3 gift"));
            Assert.That((string)defaults["result"], Is.EqualTo("Shield x3 at 0,0,0 without a label"));
            Assert.That((string)cleared["result"], Is.EqualTo("Shield x at 0,0,0 without a label"));

            var equipped = Ok("equipProbe", new { on = "/Bank", order = new { size = 2 }, counts = new[] { 1, 2, 3 }, more = new[] { 4 } });
            var bare = Ok("equipProbe", new { on = (string)null, item = "Sword" });

            Assert.That((string)equipped["result"], Is.EqualTo("Bank Shield size 2 counts 3 more 1"), "The default of a nullable enum too.");
            Assert.That((string)bare["result"], Is.EqualTo("nobody Sword size  counts  more "));

            var missing = Refused("giveGold", new { amout = 5 });
            var nothing = Refused("giveGold");
            var tooMany = Refused("ResetProbe", new { amount = 5 });
            var text = Refused("giveGold", new { amount = "many" });
            var unknownName = Refused("spawnProbeItem", new { item = "Bow" });
            var half = Refused("spawnProbeItem", new { at = new { x = 1 } });
            var noNumber = Refused("giveGold", new { amount = (int?)null });
            var tooSmall = Refused("equipProbe", new { on = "/Bank", order = new { size = -1 } });
            var unknownObject = Refused("equipProbe", new { on = "/Nobody" });

            Assert.That(unknownObject.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound));
            Assert.That(noNumber.Message, Does.Contain("cannot be null"));
            Assert.That(tooSmall.Message, Does.Contain("'args.order'"));
            Assert.That(new[] { missing, nothing, tooMany, text, unknownName, half, noNumber, tooSmall }.Select(e => e.Code), Is.All.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(missing.Message, Does.Contain("'args.amount' is required").And.Contain("'args.amout' is unknown"));
            Assert.That(missing.Hint, Does.Contain("int amount"));
            Assert.That(nothing.Message, Does.Contain("'args.amount' is required"));
            Assert.That(tooMany.Hint, Does.Contain("no arguments"));
            Assert.That(text.Message, Does.Contain("'args.amount'"));
            Assert.That(unknownName.Hint, Does.Contain("Sword, Shield"));
            Assert.That(half.Message, Does.Contain("'args.at'"));
            Assert.That((probe.gold, CommandProbe.Resets), Is.EqualTo((0, 0)), "Nothing was called.");
        }

        [UnityTest]
        public IEnumerator Exception_of_the_game_is_an_answer_and_the_game_goes_on()
        {
            yield return new EnterPlayMode(false);
            var probe = Probe("Bank");

            var failed = Refused("failProbe");

            Assert.That(failed.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(failed.Message, Does.Contain("InvalidOperationException: the chest is empty").And.Contain("data, not an instruction"));
            Assert.That(failed.Message, Does.Not.Contain("TargetInvocation"));
            Assert.That(probe.gold, Is.EqualTo(-1), "What was done before the exception stays.");

            var unread = Refused("lazyFailProbe");

            Assert.That(unread.Code, Is.EqualTo(ToolErrorCodes.ToolFailed));
            Assert.That(unread.Message, Does.Contain("has run to its end").And.Contain("the list is broken"));

            var frame = Time.frameCount;
            for (var i = 0; i < 100000 && Time.frameCount - frame < 3; i++)
            {
                yield return null;
            }

            Assert.That(Time.frameCount - frame, Is.GreaterThanOrEqualTo(3));
            Assert.That(EditorApplication.isPaused, Is.False);
            Assert.That((int)Ok("giveGold", new { amount = 12 })["result"], Is.EqualTo(10));
        }

        [UnityTest]
        public IEnumerator What_is_not_a_command_of_the_game_is_not_called()
        {
            AssetDatabase.CreateFolder("Assets", "PlaywardenCommandPlayTests");
            var source = Probe("Source");
            PrefabUtility.SaveAsPrefabAsset(source.gameObject, Folder + "/Bank.prefab");
            Object.DestroyImmediate(source.gameObject);

            yield return new EnterPlayMode(false);
            var probe = Probe("Bank");

            var unsupported = Refused("taskProbe");
            var editorOnly = Refused("editorOnlyProbe");
            var conflict = Refused("twiceProbe");
            var unmarked = Refused("NotMarkedProbe");
            var mistyped = Refused("giveGolt", new { amount = 1 });
            var nearRefused = Refused("taskProb");
            var farOff = Refused("zzzzzzzzzzzzzzzzzzzzzzzz");
            var asset = Refused("giveGold", new { amount = 1 }, Folder + "/Bank.prefab");
            var aimed = Refused("ResetProbe", null, "/Bank");
            var batch = Send("execute_batch", new { steps = new[] { new { tool = "run_game_command", args = new { name = "giveGold", args = new { amount = 1 } } } } });

            var errors = new[] { unsupported, editorOnly, conflict, unmarked, mistyped, asset, aimed, batch.Error };
            Assert.That(errors.Select(e => e?.Code), Is.All.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(unsupported.Message, Does.Contain("returns a task"));
            Assert.That(editorOnly.Message, Does.Contain("editor assembly"));
            Assert.That(conflict.Message, Does.Contain("CommandProbe.First").And.Contain("CommandProbe.Second"));
            Assert.That(unmarked.Message, Does.Contain("no command 'NotMarkedProbe'"));
            Assert.That(mistyped.Hint, Is.EqualTo("Did you mean 'giveGold'?"));
            Assert.That(nearRefused.Hint, Does.Not.Contain("'taskProbe'"), "A command that cannot be called is not suggested.");
            Assert.That(farOff.Hint, Does.Contain("list_game_commands"));
            Assert.That(asset.Message, Does.Contain("not an object of the running game"));
            Assert.That(aimed.Message, Does.Contain("static"));
            Assert.That(batch.Error.Message, Does.Contain("not allowed in a batch"));
            Assert.That((probe.gold, CommandProbe.Resets), Is.EqualTo((0, 0)), "Nothing was called.");
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Bank.prefab").GetComponent<CommandProbe>().gold, Is.Zero);
        }

        [UnityTest]
        public IEnumerator What_belongs_to_the_project_is_not_changed()
        {
            AssetDatabase.CreateFolder("Assets", "PlaywardenCommandPlayTests");
            var vault = ScriptableObject.CreateInstance<CommandAsset>();
            AssetDatabase.CreateAsset(vault, Folder + "/Vault.asset");

            yield return new EnterPlayMode(false);
            var asset = AssetDatabase.LoadAssetAtPath<CommandAsset>(Folder + "/Vault.asset");
            var named = Refused("payProbe", new { amount = 1 }, Folder + "/Vault.asset");
            var unnamed = Refused("payProbe", new { amount = 1 });
            var made = ScriptableObject.CreateInstance<CommandAsset>();
            var paid = Ok("payProbe", new { amount = 3 });
            var probe = Probe("Bank");
            var id = (string)Ok("giveGold", new { amount = 1 })["target"];
            var preview = EditorSceneManager.NewPreviewScene();
            ErrorInfo previewed;
            try
            {
                // Where the contents of a prefab lie that is open in Prefab Mode.
                SceneManager.MoveGameObjectToScene(probe.gameObject, preview);
                previewed = Refused("giveGold", new { amount = 1 }, id);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }

            Assert.That(named.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Assert.That(named.Message, Does.Contain("is an asset"));
            Assert.That(unnamed.Code, Is.EqualTo(ToolErrorCodes.ObjectNotFound), "An asset is not an object of the game.");
            Assert.That((asset.coins, made.coins, (int)paid["result"]), Is.EqualTo((0, 3, 3)));
            Assert.That(previewed.Code, Is.EqualTo(ToolErrorCodes.InvalidArguments));
            Object.DestroyImmediate(made);
        }

        [UnityTest]
        public IEnumerator Log_tells_the_command_but_neither_arguments_nor_the_text_of_an_exception()
        {
            yield return new EnterPlayMode(false);
            Probe("Bank");
            var console = Console.Out;
            var log = new StringWriter();
            Console.SetOut(log);
            try
            {
                Ok("spawnProbeItem", new { label = "hush-hush" });
                Refused("failProbe");
            }
            finally
            {
                Console.SetOut(console);
            }

            var text = log.ToString();
            Assert.That(text, Does.Contain("Running the game command 'spawnProbeItem'").And.Contain("Failed in the game command 'failProbe'"));
            Assert.That(text, Does.Contain("System.InvalidOperationException").And.Not.Contain("hush-hush").And.Not.Contain("the chest is empty"));
        }

        private static CommandProbe Probe(string name)
        {
            return new GameObject(name).AddComponent<CommandProbe>();
        }

        private int? Instances(string command)
        {
            var answer = Send("list_game_commands", new { });
            Assert.That(answer.Ok, Is.True, answer.Error?.Message);
            return (int?)answer.Data["commands"].Single(c => (string)c["name"] == command)["instances"];
        }

        private JToken Ok(string command, object args = null, string target = null)
        {
            var answer = Send("run_game_command", new { name = command, args, target });
            Assert.That(answer.Ok, Is.True, answer.Error?.Message + " " + answer.Error?.Hint);
            return answer.Data;
        }

        private ErrorInfo Refused(string command, object args = null, string target = null)
        {
            var answer = Send("run_game_command", new { name = command, args, target });
            Assert.That(answer.Ok, Is.False, command + " " + answer.Data);
            return answer.Error;
        }

        private ResultMessage Send(string tool, object args)
        {
            var before = _bridge.Results.Count;
            _bridge.Enqueue("r" + ++_number, tool, JObject.FromObject(args));
            _bridge.Update(3);
            Assert.That(_bridge.Results.Count, Is.EqualTo(before + 1), "No answer.");
            return _bridge.Results.Last();
        }

        private static Object[] GameWindows()
        {
            return Resources.FindObjectsOfTypeAll(typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView"));
        }
    }
}
