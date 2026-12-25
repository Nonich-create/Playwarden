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
using UnityAiBridge.Tests.Components;
using UnityAiBridge.Tools;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The controller tools go through the real dispatcher and change real assets, so that failures and undo are real too.</summary>
    [Category("Slow")]
    public class AnimatorToolsTests
    {
        private const string Folder = "Assets/AiBridgeAnimatorTests";
        private const string PrefsKey = "UnityAiBridge.tests.animator";
        private const string Hero = Folder + "/Hero.controller";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAnimatorTests");
            foreach (var name in new[] { "Idle", "Walk", "Run", "Jump" })
            {
                Clip(name);
            }

            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(AnimatorTools)), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            RefusedSave.Path = null;
            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_and_modes_of_their_work()
        {
            var tools = Candidates(typeof(AnimatorTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            Assert.That(tools.Keys, Is.EquivalentTo(new[] { "apply_animator_controller", "get_animator_controller", "set_animator" }));
            Assert.That(tools["apply_animator_controller"].Access, Is.EqualTo(AccessLevel.AssetWrite));
            Assert.That(tools["apply_animator_controller"].Modes, Is.EqualTo(ToolModes.Edit));
            Assert.That(tools["get_animator_controller"].Access, Is.EqualTo(AccessLevel.ReadOnly));
            Assert.That(tools["get_animator_controller"].Modes, Is.EqualTo(ToolModes.Any));
        }

        // ----- creating -----

        [Test]
        public void One_call_makes_a_controller_that_is_whole_after_it_is_read_from_the_disk_and_plays()
        {
            Apply(HeroSpec(), out var data);

            Assert.That((bool)data["created"], Is.True);
            Assert.That(Names(data["added"], "state"), Is.EqualTo(new[] { "Idle", "Move", "Jump" }));
            Assert.That(Names(data["added"], "transition"), Is.EqualTo(new[] { "Idle -> Move", "Move -> Idle", "Jump -> Idle", "Any -> Jump" }));
            Assert.That(data["changed"], Is.Empty);

            var controller = Reload(Hero);
            Assert.That(controller.parameters.Select(p => p.name + ":" + p.type), Is.EqualTo(new[] { "Speed:Float", "Jump:Trigger", "Lives:Int", "Alive:Bool" }));
            Assert.That(controller.parameters[2].defaultInt, Is.EqualTo(3));
            Assert.That(controller.parameters[3].defaultBool, Is.True);
            Assert.That(controller.layers.Length, Is.EqualTo(1));
            Assert.That(controller.layers[0].defaultWeight, Is.EqualTo(1f));
            var machine = controller.layers[0].stateMachine;
            Assert.That(machine.defaultState.name, Is.EqualTo("Idle"));
            Assert.That(State(controller, "Idle").motion, Is.SameAs(LoadClip("Idle")));
            Assert.That(State(controller, "Jump").speed, Is.EqualTo(1.5f));
            Assert.That(State(controller, "Idle").speed, Is.EqualTo(1f));
            var tree = (BlendTree)State(controller, "Move").motion;
            Assert.That(tree.children.Select(c => c.threshold), Is.EqualTo(new[] { 0f, 3f }));
            var go = State(controller, "Idle").transitions.Single();
            Assert.That(go.destinationState, Is.SameAs(State(controller, "Move")));
            Assert.That(go.hasExitTime, Is.False);
            Assert.That(go.duration, Is.EqualTo(0.25f));
            Assert.That(go.hasFixedDuration, Is.True);
            Assert.That(go.conditions.Single().threshold, Is.EqualTo(0.1f));
            var land = State(controller, "Jump").transitions.Single();
            Assert.That(land.hasExitTime, Is.True);
            Assert.That(land.exitTime, Is.EqualTo(0.9f));
            Assert.That(AssetDatabase.LoadAllAssetsAtPath(Hero).Where(o => !(o is AnimatorController)).Select(o => o.hideFlags), Is.All.EqualTo(HideFlags.HideInHierarchy));

            var animator = Play(controller);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Idle"), Is.True);
            animator.SetFloat("Speed", 3);
            Advance(animator, 1);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Move"), Is.True);
            Assert.That(animator.transform.localPosition.x, Is.EqualTo(3f).Within(0.01f), "Only the run clip plays at its threshold.");
            animator.SetFloat("Speed", 1.5f);
            Advance(animator, 0.1f);
            Assert.That(animator.transform.localPosition.x, Is.EqualTo(2.5f).Within(0.01f), "Half of walk (2) and half of run (3).");
            animator.SetTrigger("Jump");
            Advance(animator, 0.5f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Jump"), Is.True);
        }

        [Test]
        public void The_same_description_again_changes_nothing()
        {
            Apply(HeroSpec(), out _);
            var before = Files();

            Apply(HeroSpec(), out var again);
            Ok("apply_animator_controller", new { path = Hero, spec = Read(Hero)["spec"], removeMissing = true }, out var own);

            foreach (var data in new[] { again, own })
            {
                Assert.That((bool)data["created"], Is.False);
                foreach (var list in new[] { "added", "changed", "removed", "unmatched" })
                {
                    Assert.That(data[list], Is.Empty, list);
                }

                Assert.That((string)data["note"], Does.Contain("Nothing was changed"));
            }

            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void What_is_read_makes_the_same_controller_again()
        {
            var mask = new AvatarMask();
            AssetDatabase.CreateAsset(mask, Folder + "/Arms.mask");
            var spec = HeroSpec();
            ((JArray)spec["layers"]).Add(J(new
            {
                name = "Arms",
                weight = 0.5,
                blending = "additive",
                mask = Folder + "/Arms.mask",
                states = new object[] { new { name = "None", motion = "" }, new { name = "Wave", motion = ClipPath("Walk"), speed = -1 } },
                transitions = new object[]
                {
                    new { from = "None", to = "Wave", conditions = new[] { new { parameter = "Alive", op = "if" } }, duration = 0.5, fixedDuration = false },
                    new { from = "Wave", to = "Exit", conditions = new[] { new { parameter = "Alive", op = "ifNot" } } },
                    new { from = "Entry", to = "Wave", conditions = new[] { new { parameter = "Lives", op = "notEqual", value = 3 } } }
                }
            }));
            Apply(spec, out _);
            var read = Read(Hero);
            Assert.That(read["unsupported"], Is.Empty);

            Ok("apply_animator_controller", new { path = Folder + "/Copy.controller", spec = read["spec"] }, out _);
            Reload(Folder + "/Copy.controller");

            Assert.That(Read(Folder + "/Copy.controller")["spec"].ToString(), Is.EqualTo(read["spec"].ToString()));
            var layer = read["spec"]["layers"][1];
            Assert.That((float)layer["weight"], Is.EqualTo(0.5f));
            Assert.That((string)layer["blending"], Is.EqualTo("additive"));
            Assert.That((string)layer["mask"], Is.EqualTo(Folder + "/Arms.mask"));
            Assert.That((string)layer["states"][0]["motion"], Is.Empty);
            Assert.That((bool)layer["states"][0]["isDefault"], Is.True, "The first state of a new layer is the default one.");
            Assert.That((bool)layer["transitions"][0]["fixedDuration"], Is.False);
            Assert.That((string)layer["transitions"][1]["to"], Is.EqualTo("Exit"));
            Assert.That((string)layer["transitions"][2]["from"], Is.EqualTo("Entry"));
        }

        [TestCase("2DSimple", BlendTreeType.SimpleDirectional2D)]
        [TestCase("2DFreeform", BlendTreeType.FreeformDirectional2D)]
        [TestCase("2DCartesian", BlendTreeType.FreeformCartesian2D)]
        public void A_tree_of_two_parameters_plays_the_motion_of_its_place(string type, BlendTreeType expected)
        {
            Apply(TreeSpec(new
            {
                type,
                parameters = new[] { "X", "Y" },
                children = new[]
                {
                    new { motion = ClipPath("Idle"), position = new { x = 0, y = 0 } },
                    new { motion = ClipPath("Walk"), position = new { x = 0, y = 1 } },
                    new { motion = ClipPath("Run"), position = new { x = 1, y = 0 } },
                    new { motion = ClipPath("Jump"), position = new { x = 0, y = -1 } },
                    new { motion = ClipPath("Jump"), position = new { x = -1, y = 0 } }
                }
            }), out _);

            var controller = Reload(Hero);
            var tree = (BlendTree)State(controller, "Move").motion;
            Assert.That(tree.blendType, Is.EqualTo(expected));
            Assert.That(new[] { tree.blendParameter, tree.blendParameterY }, Is.EqualTo(new[] { "X", "Y" }));
            var animator = Play(controller);
            animator.SetFloat("X", 1);
            Advance(animator, 0.1f);
            Assert.That(animator.transform.localPosition.x, Is.EqualTo(3f).Within(0.01f));
            animator.SetFloat("X", 0);
            animator.SetFloat("Y", 1);
            Advance(animator, 0.1f);
            Assert.That(animator.transform.localPosition.x, Is.EqualTo(2f).Within(0.01f));
            var read = Read(Hero)["spec"]["layers"][0]["states"][0]["blendTree"];
            Assert.That((string)read["type"], Is.EqualTo(type));
            Assert.That((float)read["children"][2]["position"]["x"], Is.EqualTo(1f));
        }

        [Test]
        public void A_tree_of_one_parameter_is_sorted_and_keeps_the_given_thresholds()
        {
            Apply(TreeSpec(new
            {
                type = "1D",
                parameters = new[] { "X" },
                children = new[] { new { motion = ClipPath("Run"), threshold = 10 }, new { motion = ClipPath("Walk"), threshold = 1 }, new { motion = ClipPath("Idle"), threshold = 0 } }
            }), out _);

            var tree = (BlendTree)State(Reload(Hero), "Move").motion;
            Assert.That(tree.blendType, Is.EqualTo(BlendTreeType.Simple1D));
            Assert.That(tree.useAutomaticThresholds, Is.False);
            Assert.That(tree.children.Select(c => c.threshold), Is.EqualTo(new[] { 0f, 1f, 10f }));
            Assert.That(tree.children.Select(c => c.motion.name), Is.EqualTo(new[] { "Idle", "Walk", "Run" }));
            Assert.That(tree.children.Select(c => c.timeScale), Is.All.EqualTo(1f), "A time scale of 0 would stop the motion.");
        }

        [Test]
        public void A_state_entered_from_Any_plays_to_its_end_while_the_condition_stays_met()
        {
            var transition = Transition("Any", "Jump", Condition("Alive", "if"));
            var spec = HeroSpec();
            spec["layers"][0]["transitions"] = new JArray(transition);
            Apply(spec, out _);
            Assert.That((bool)Read(Hero)["spec"]["layers"][0]["transitions"][0]["canTransitionToSelf"], Is.False);
            var animator = Play(Load(Hero));
            Advance(animator, 2);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).normalizedTime, Is.GreaterThan(2f), "The state has started again.");

            transition["canTransitionToSelf"] = true;
            Apply(Layer(transitions: new object[] { transition }), out var data);

            Assert.That(data["changed"].Single()["fields"].Select(f => (string)f), Is.EqualTo(new[] { "canTransitionToSelf" }));
            Advance(animator, 2);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).normalizedTime, Is.LessThan(2f));
        }

        // ----- changing -----

        [Test]
        public void A_new_threshold_changes_the_transition_that_is_there()
        {
            Apply(HeroSpec(), out _);
            var old = State(Load(Hero), "Idle").transitions.Single();

            Apply(Layer(transitions: new object[] { Transition("Idle", "Move", Condition("Speed", "greater", 0.5f)) }), out var data);

            Assert.That(data["added"], Is.Empty);
            Assert.That(data["changed"].Single().ToString(), Is.EqualTo(
                J(new { kind = "transition", layer = "Base Layer", name = "Idle -> Move", fields = new[] { "conditions" } }).ToString()));
            var transition = State(Reload(Hero), "Idle").transitions.Single();
            Assert.That(transition, Is.SameAs(old));
            Assert.That(transition.conditions.Single().threshold, Is.EqualTo(0.5f));
        }

        [Test]
        public void Transitions_of_one_pair_are_matched_by_their_order()
        {
            var one = Transition("Idle", "Move", Condition("Speed", "greater", 1));
            var two = Transition("Idle", "Move", Condition("Lives", "equals", 1));
            Apply(HeroSpec(), out _);

            Apply(Layer(transitions: new object[] { one, two }), out var added);
            Apply(Layer(transitions: new object[] { one, Transition("Idle", "Move", Condition("Lives", "equals", 2)) }), out var changed);
            Apply(Layer(transitions: new object[] { one }), out var less);

            Assert.That(Names(added["added"], "transition"), Is.EqualTo(new[] { "Idle -> Move #2" }));
            Assert.That(Names(changed["changed"], "transition"), Is.EqualTo(new[] { "Idle -> Move #2" }));
            Assert.That(changed["added"], Is.Empty);
            Assert.That(Names(less["unmatched"], "transition"), Does.Contain("Idle -> Move #2"));
            Assert.That(State(Load(Hero), "Idle").transitions.Select(t => t.conditions.Single().threshold), Is.EqualTo(new[] { 1f, 2f }));
        }

        [Test]
        public void What_was_set_by_hand_stays()
        {
            Apply(HeroSpec(), out _);
            var controller = Load(Hero);
            var machine = controller.layers[0].stateMachine;
            var states = machine.states;
            states[0].position = new Vector3(-400, 333);
            machine.states = states;
            var idle = State(controller, "Idle");
            idle.iKOnFeet = true;
            idle.tag = "Calm";
            idle.transitions[0].interruptionSource = TransitionInterruptionSource.Source;
            idle.transitions[0].offset = 0.3f;
            var tree = (BlendTree)State(controller, "Move").motion;
            var children = tree.children;
            children[1].timeScale = 2;
            tree.children = children;
            // Not saved: it is in the memory only.

            var spec = Layer(
                states: new object[]
                {
                    new { name = "Idle", motion = ClipPath("Walk"), speed = 2 },
                    new
                    {
                        name = "Move",
                        blendTree = new { children = new[] { new { motion = ClipPath("Walk"), threshold = 0 }, new { motion = ClipPath("Run"), threshold = 5 } } }
                    },
                    new { name = "Fall", motion = ClipPath("Jump") }
                },
                transitions: new object[] { Transition("Idle", "Move", Condition("Speed", "greater", 1)), Transition("Idle", "Fall", Condition("Lives", "less", 1)) });
            var id = Apply(spec, out var data);

            Assert.That(data["changed"].First(c => (string)c["name"] == "Idle")["fields"].Select(f => (string)f), Is.EqualTo(new[] { "speed", "motion" }));
            Assert.That(data["changed"].First(c => (string)c["name"] == "Move")["fields"].Select(f => (string)f), Is.EqualTo(new[] { "blendTree" }));
            controller = Reload(Hero);
            machine = controller.layers[0].stateMachine;
            idle = State(controller, "Idle");
            Assert.That(machine.states.First(s => s.state == idle).position, Is.EqualTo(new Vector3(-400, 333)));
            Assert.That(idle.iKOnFeet, Is.True);
            Assert.That(idle.tag, Is.EqualTo("Calm"));
            Assert.That(idle.transitions[0].interruptionSource, Is.EqualTo(TransitionInterruptionSource.Source));
            Assert.That(idle.transitions[0].offset, Is.EqualTo(0.3f));
            Assert.That(((BlendTree)State(controller, "Move").motion).children.Select(c => (c.threshold, c.timeScale)), Is.EqualTo(new[] { (0f, 1f), (5f, 2f) }));
            Assert.That(machine.defaultState, Is.SameAs(idle));

            Revert(id);

            idle = State(Load(Hero), "Idle");
            Assert.That(idle.motion.name, Is.EqualTo("Idle"));
            Assert.That(idle.tag, Is.EqualTo("Calm"), "The undo takes back the command, not what the user had not saved before it.");
            Assert.That(((BlendTree)State(Load(Hero), "Move").motion).children.Select(c => (c.threshold, c.timeScale)), Is.EqualTo(new[] { (0f, 1f), (3f, 2f) }));
        }

        [Test]
        public void New_states_get_free_places()
        {
            Apply(HeroSpec(), out _);
            var before = Load(Hero).layers[0].stateMachine.states.ToDictionary(s => s.state.name, s => s.position);

            Apply(Layer(states: Enumerable.Range(0, 10).Select(i => (object)new { name = "New" + i }).ToArray()), out _);

            var machine = Load(Hero).layers[0].stateMachine;
            foreach (var pair in before)
            {
                Assert.That(machine.states.First(s => s.state.name == pair.Key).position, Is.EqualTo(pair.Value));
            }

            var places = machine.states.Select(s => s.position).Concat(new[] { machine.anyStatePosition, machine.entryPosition, machine.exitPosition }).ToList();
            for (var i = 0; i < places.Count; i++)
            {
                Assert.That(places.Skip(i + 1).Any(p => Math.Abs(p.x - places[i].x) < 200 && Math.Abs(p.y - places[i].y) < 40), Is.False, "Two nodes lie on each other at " + places[i]);
            }
        }

        [Test]
        public void The_order_of_the_description_is_the_order_in_which_Unity_tries_the_transitions()
        {
            Apply(HeroSpec(), out _);
            Apply(Layer(transitions: new object[] { Transition("Idle", "Jump", Condition("Lives", "less", 1)) }), out _);
            Assert.That(Targets("Idle"), Is.EqualTo(new[] { "Move", "Jump" }), "A new one is put after the others.");

            var spec = Layer(transitions: new object[] { new { from = "Idle", to = "Jump" }, new { from = "Idle", to = "Move" } });
            Apply(spec, out var data);

            Assert.That(data["changed"].Single().ToString(), Is.EqualTo(
                J(new { kind = "state", layer = "Base Layer", name = "Idle", fields = new[] { "transitionOrder" } }).ToString()));
            Assert.That(Targets("Idle"), Is.EqualTo(new[] { "Jump", "Move" }));
            Apply(spec, out var again);
            Assert.That(again["changed"], Is.Empty);
        }

        [Test]
        public void A_new_transition_goes_before_the_next_described_one_and_the_order_of_the_others_stays()
        {
            var spec = HeroSpec();
            ((JArray)spec["layers"][0]["states"]).Add(J(new { name = "Crouch" }));
            spec["layers"][0]["transitions"] = new JArray(Transition("Idle", "Move", Condition("Alive", "if")), Transition("Idle", "Jump", Condition("Alive", "if")));
            Apply(spec, out _);

            Apply(Layer(transitions: new object[] { Transition("Idle", "Crouch", Condition("Alive", "if")), new { from = "Idle", to = "Move" } }), out var data);

            Assert.That(Targets("Idle"), Is.EqualTo(new[] { "Crouch", "Move", "Jump" }), "Jump is not named, so it keeps its place after Move.");
            Assert.That(data["changed"], Is.Empty);

            Apply(Layer(transitions: new object[]
            {
                new { from = "Idle", to = "Jump" }, Transition("Idle", "Exit", Condition("Alive", "if")), new { from = "Idle", to = "Move" }, Transition("Idle", "Idle", Condition("Alive", "if"))
            }), out data);

            Assert.That(State(Load(Hero), "Idle").transitions.Select(t => t.isExit ? "Exit" : t.destinationState.name), Is.EqualTo(new[] { "Crouch", "Jump", "Exit", "Move", "Idle" }));
            Assert.That(data["changed"].Single()["fields"].Select(f => (string)f), Is.EqualTo(new[] { "transitionOrder" }), "Jump and Move have changed places.");
        }

        [Test]
        public void Settings_without_a_field_in_the_description_are_told_and_do_not_stop_removeMissing()
        {
            Apply(HeroSpec(), out _);
            Assert.That(Read(Hero)["notDescribed"], Is.Null, "Nothing to tell about a controller made by the tool.");
            var controller = Load(Hero);
            var jump = State(controller, "Jump");
            jump.speedParameterActive = true;
            jump.speedParameter = "Speed";
            jump.timeParameter = "Speed";
            jump.writeDefaultValues = false;
            jump.iKOnFeet = true;
            jump.mirror = true;
            jump.cycleOffset = 0.5f;
            jump.tag = "Air";
            var go = State(controller, "Idle").transitions[0];
            go.offset = 0.25f;
            go.interruptionSource = TransitionInterruptionSource.Source;
            go.mute = true;
            var tree = (BlendTree)State(controller, "Move").motion;
            var children = tree.children;
            children[1].timeScale = 2;
            children[1].mirror = true;
            tree.children = children;
            var layers = controller.layers;
            layers[0].iKPass = true;
            controller.layers = layers;

            var items = Read(Hero)["notDescribed"].Select(i => $"{i["kind"]} {i["name"]}{(i["child"] == null ? "" : "/" + i["child"])}: {i["settings"].ToString(Newtonsoft.Json.Formatting.None)}");

            Assert.That(items, Is.EquivalentTo(new[]
            {
                "layer Base Layer: {\"ikPass\":true}",
                "state Jump: {\"speedParameter\":\"Speed\",\"mirror\":true,\"cycleOffset\":0.5,\"writeDefaultValues\":false,\"footIK\":true,\"tag\":\"Air\"}",
                "transition Idle -> Move: {\"mute\":true,\"offset\":0.25,\"interruptionSource\":\"Source\"}",
                "blendTreeChild Move/1: {\"timeScale\":2.0,\"mirror\":true}"
            }));
            Ok("apply_animator_controller", new { path = Hero, spec = Read(Hero)["spec"], removeMissing = true }, out var same);
            Assert.That((string)same["note"], Does.Contain("Nothing was changed"));

            Apply(Layer(new object[]
            {
                new { name = "Move", blendTree = new { children = new[] { new { motion = ClipPath("Walk"), threshold = 0 }, new { motion = ClipPath("Jump"), threshold = 3 } } } }
            }), out _);

            var child = ((BlendTree)State(Reload(Hero), "Move").motion).children[1];
            Assert.That((child.motion.name, child.timeScale, child.mirror), Is.EqualTo(("Jump", 2f, true)), "Another clip at the same place keeps the settings of the child.");
        }

        [TestCase("an empty blend tree")]
        [TestCase("names with a space at an end")]
        [TestCase("names with dots")]
        [TestCase("a legacy clip")]
        [TestCase("numbers out of the range")]
        [TestCase("two motions at one place")]
        [TestCase("a transition that is never taken")]
        public void What_the_controller_has_already_passes_although_it_could_not_be_made(string what)
        {
            Apply(HeroSpec(), out _);
            var controller = Load(Hero);
            var layers = controller.layers;
            var machine = layers[0].stateMachine;
            switch (what)
            {
                case "an empty blend tree":
                    ((BlendTree)State(controller, "Move").motion).children = new ChildMotion[0];
                    break;
                case "names with a space at an end":
                    State(controller, "Idle").name = " Idle ";
                    var parameters = controller.parameters;
                    parameters[3].name = "Alive ";
                    controller.parameters = parameters;
                    layers[0].name = "Base ";
                    controller.layers = layers;
                    AssetDatabase.RenameAsset(ClipPath("Jump"), "Jump .anim");
                    break;
                case "names with dots":
                    State(controller, "Idle").name = "Idle.Calm";
                    layers[0].name = "Base.Layer";
                    controller.layers = layers;
                    break;
                case "a legacy clip":
                    LoadClip("Idle").legacy = true;
                    LoadClip("Run").legacy = true;
                    break;
                case "numbers out of the range":
                    controller.AddLayer(new AnimatorControllerLayer { name = "Arms", defaultWeight = 1.5f, stateMachine = machine });
                    State(controller, "Idle").transitions[0].duration = -0.5f;
                    State(controller, "Jump").transitions[0].exitTime = -1;
                    break;
                case "two motions at one place":
                    var tree = (BlendTree)State(controller, "Move").motion;
                    var children = tree.children;
                    children[1].threshold = 0;
                    tree.useAutomaticThresholds = false;
                    tree.children = children;
                    break;
                case "a transition that is never taken":
                    State(controller, "Idle").transitions[0].conditions = new AnimatorCondition[0];
                    break;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            var before = Files();

            Ok("apply_animator_controller", new { path = Hero, spec = Read(Hero)["spec"] }, out var data);

            Assert.That((string)data["note"], Does.Contain("Nothing was changed"), what + ": " + data);
            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void A_motion_and_a_tree_replace_each_other_and_leave_nothing_behind_in_the_file()
        {
            Apply(HeroSpec(), out _);
            Assert.That(Parts<BlendTree>(), Is.EqualTo(1));

            Apply(Layer(states: new object[] { new { name = "Move", motion = ClipPath("Run") } }), out _);
            Assert.That(State(Reload(Hero), "Move").motion, Is.SameAs(LoadClip("Run")));
            Assert.That(Parts<BlendTree>(), Is.EqualTo(0));

            Apply(Layer(states: new object[]
            {
                new { name = "Move", blendTree = new { type = "1D", parameters = new[] { "Speed" }, children = new[] { new { motion = ClipPath("Run"), threshold = 1 } } } }
            }), out _);
            Assert.That(State(Reload(Hero), "Move").motion, Is.InstanceOf<BlendTree>());
            Assert.That(Parts<BlendTree>(), Is.EqualTo(1));
        }

        [Test]
        public void A_tree_changes_its_type_only_together_with_the_places_of_its_motions()
        {
            Apply(HeroSpec(), out _);
            var states = new object[] { new { name = "Move", blendTree = new { type = "2DSimple" } } };
            Fails(new { path = Hero, spec = Layer(states) }, "needs two parameters and a 'position'");

            var children = new[] { new { motion = ClipPath("Walk"), position = new { x = 0, y = 1 } }, new { motion = ClipPath("Run"), position = new { x = 1, y = 0 } } };
            Apply(new JObject
            {
                ["parameters"] = new JArray(J(new { name = "Side", type = "float" })),
                ["layers"] = Layer(new object[] { new { name = "Move", blendTree = new { type = "2DSimple", parameters = new[] { "Side", "Speed" }, children } } })["layers"]
            }, out var data);

            Assert.That(Names(data["changed"], "state"), Is.EqualTo(new[] { "Move" }));
            var tree = (BlendTree)State(Reload(Hero), "Move").motion;
            Assert.That(tree.blendType, Is.EqualTo(BlendTreeType.SimpleDirectional2D));
            Assert.That(tree.children.Select(c => c.position), Is.EqualTo(new[] { new Vector2(0, 1), new Vector2(1, 0) }));
            Assert.That(Parts<BlendTree>(), Is.EqualTo(1));
        }

        [Test]
        public void The_default_state_and_the_values_of_parameters_and_layers_are_changed()
        {
            Apply(HeroSpec(), out _);

            Apply(new JObject
            {
                ["parameters"] = new JArray(J(new { name = "Lives", @default = 5 }), J(new { name = "Speed" })),
                ["layers"] = new JArray(J(new { name = "Base Layer", blending = "additive", states = new[] { new { name = "Jump", isDefault = true } } }))
            }, out var data);

            Assert.That(data["changed"].Select(c => $"{c["kind"]} {c["name"]}: {string.Join(" ", c["fields"])}"),
                Is.EqualTo(new[] { "parameter Lives: default", "layer Base Layer: blending", "layer Base Layer: defaultState" }));
            var controller = Reload(Hero);
            Assert.That(controller.parameters[2].defaultInt, Is.EqualTo(5));
            Assert.That(controller.layers[0].stateMachine.defaultState.name, Is.EqualTo("Jump"));
            Assert.That(controller.layers[0].blendingMode, Is.EqualTo(AnimatorLayerBlendingMode.Additive));
            Fails(new { path = Hero, spec = Layer(new object[] { new { name = "Jump", isDefault = false } }) }, "starts in the state 'Jump'");
        }

        // ----- removing -----

        [Test]
        public void What_is_not_named_stays_until_removeMissing_takes_it_away_with_all_its_parts()
        {
            var spec = HeroSpec();
            ((JArray)spec["layers"]).Add(J(new { name = "Arms", states = new[] { new { name = "Wave" } } }));
            Apply(spec, out _);
            var smaller = new JObject
            {
                ["parameters"] = new JArray(J(new { name = "Jump" })),
                ["layers"] = Layer(
                    new object[] { new { name = "Jump" }, new { name = "Idle" } },
                    new object[] { new { from = "Any", to = "Jump" }, new { from = "Jump", to = "Idle" } })["layers"]
            };

            Apply(smaller, out var kept);

            Assert.That(kept["removed"], Is.Empty);
            Assert.That(kept["unmatched"].Select(u => (string)u["kind"] + " " + (string)u["name"]), Is.EquivalentTo(new[]
            {
                "parameter Speed", "parameter Lives", "parameter Alive", "layer Arms", "state Move", "transition Idle -> Move", "transition Move -> Idle"
            }));
            Assert.That(State(Load(Hero), "Move"), Is.Not.Null);

            var id = Ok("apply_animator_controller", new { path = Hero, spec = smaller, removeMissing = true }, out var data);

            Assert.That(data["unmatched"], Is.Empty);
            Assert.That(data["removed"].Select(u => u.ToString()), Is.EquivalentTo(kept["unmatched"].Select(u => u.ToString())));
            var controller = Reload(Hero);
            Assert.That(controller.parameters.Select(p => p.name), Is.EqualTo(new[] { "Jump" }));
            Assert.That(controller.layers.Select(l => l.name), Is.EqualTo(new[] { "Base Layer" }));
            Assert.That(controller.layers[0].stateMachine.states.Select(s => s.state.name), Is.EqualTo(new[] { "Idle", "Jump" }));
            Assert.That(State(controller, "Idle").transitions, Is.Empty);
            Assert.That(new[] { Parts<AnimatorStateMachine>(), Parts<AnimatorState>(), Parts<AnimatorStateTransition>(), Parts<BlendTree>() }, Is.EqualTo(new[] { 1, 2, 2, 0 }),
                "The file must hold nothing that the graph does not use.");

            Revert(id);

            Assert.That(Load(Hero).layers.Length, Is.EqualTo(2));
            Assert.That(State(Load(Hero), "Move").motion, Is.InstanceOf<BlendTree>());
            Assert.That(Targets("Idle"), Is.EqualTo(new[] { "Move" }));
        }

        [Test]
        public void A_removed_state_takes_its_transitions_along_and_a_list_that_is_left_out_removes_nothing()
        {
            Apply(HeroSpec(), out _);

            Ok("apply_animator_controller", new { path = Hero, spec = Layer(new object[] { new { name = "Jump" }, new { name = "Move" } }), removeMissing = true }, out var data);

            Assert.That(data["removed"].Select(u => (string)u["name"]), Is.EquivalentTo(new[] { "Idle", "Idle -> Move", "Move -> Idle", "Jump -> Idle" }));
            Assert.That(Names(data["unmatched"], "transition"), Is.EqualTo(new[] { "Any -> Jump" }));
            Assert.That(Names(data["unmatched"], "parameter").Length, Is.EqualTo(4));
            var controller = Reload(Hero);
            Assert.That(controller.layers[0].stateMachine.defaultState.name, Is.EqualTo("Jump"), "The default state was removed, so the first described one takes its place.");
            Assert.That(State(controller, "Move").transitions, Is.Empty);
            Assert.That(Parts<AnimatorStateTransition>(), Is.EqualTo(1));
        }

        [Test]
        public void RemoveMissing_is_refused_while_there_is_a_state_machine_inside()
        {
            Apply(HeroSpec(), out _);
            var machine = Load(Hero).layers[0].stateMachine;
            var inner = machine.AddStateMachine("Attacks");
            var hit = inner.AddState("Hit");
            State(Load(Hero), "Idle").AddTransition(hit).AddCondition(AnimatorConditionMode.If, 0, "Jump");
            AssetDatabase.SaveAssetIfDirty(Load(Hero));
            Undo.ClearAll();
            var before = Files();
            var spec = Layer(new object[] { new { name = "Idle" } });

            Fails(new { path = Hero, spec, removeMissing = true }, "subStateMachine Base Layer/Attacks");
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(Read(Hero)["unsupported"].Select(u => (string)u["kind"]), Is.EqualTo(new[] { "subStateMachine", "transition" }));

            Apply(Layer(new object[] { new { name = "Idle", speed = 3 } }, new object[] { Transition("Idle", "Move", Condition("Speed", "greater", 9)) }), out _);

            machine = Reload(Hero).layers[0].stateMachine;
            Assert.That(machine.stateMachines.Single().stateMachine.states.Single().state.name, Is.EqualTo("Hit"));
            Assert.That(Targets("Idle"), Is.EqualTo(new[] { "Move", "Hit" }));
        }

        [Test]
        public void What_the_description_cannot_hold_is_listed_and_is_not_replaced()
        {
            Apply(HeroSpec(), out _);
            var controller = Load(Hero);
            var machine = controller.layers[0].stateMachine;
            var direct = Tree(controller, "Direct", BlendTreeType.Direct);
            machine.AddState("Direct").motion = direct;
            var outer = Tree(controller, "Outer", BlendTreeType.Simple1D);
            outer.AddChild(Tree(controller, "Inner", BlendTreeType.Simple1D));
            machine.AddState("Nested").motion = outer;
            var shared = Tree(controller, "Shared", BlendTreeType.Simple1D);
            machine.AddState("One").motion = shared;
            machine.AddState("Two").motion = shared;
            machine.AddState("Scripted").AddStateMachineBehaviour<TestStateBehaviour>();
            machine.AddState("Exit");
            machine.AddState("Same").name = "Twin";
            machine.AddState("Same").name = "Twin";
            controller.AddLayer(new AnimatorControllerLayer { name = "Follower", syncedLayerIndex = 0, defaultWeight = 1, stateMachine = new AnimatorStateMachine() });
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            Undo.ClearAll();

            var read = Read(Hero);

            Assert.That(read["unsupported"].Select(u => (string)u["kind"] + " " + (string)u["name"]), Is.EquivalentTo(new[]
            {
                "directBlendTree Direct", "nestedBlendTree Nested", "sharedBlendTree One", "sharedBlendTree Two", "stateMachineBehaviour Scripted",
                "stateName Exit", "stateName Twin", "stateName Twin", "syncedLayer Follower"
            }));
            var state = read["spec"]["layers"][0]["states"].First(s => (string)s["name"] == "Direct");
            Assert.That(state["motion"], Is.Null);
            Assert.That(state["blendTree"], Is.Null);

            var before = Files();
            Ok("apply_animator_controller", new { path = Hero, spec = read["spec"] }, out var data);
            Assert.That(data["changed"], Is.Empty);
            Fails(new { path = Hero, spec = Layer(new object[] { new { name = "Direct", motion = ClipPath("Run") } }) }, "blend tree that the description cannot hold");
            Fails(new { path = Hero, spec = Layer(new object[] { new { name = "Twin" } }) }, "does not lead to one state");
            Fails(new { path = Hero, spec = J(new { layers = new[] { new { name = "Follower", states = new[] { new { name = "New" } } } } }) }, "takes its states from another layer");
            Assert.That(Files(), Is.EqualTo(before));

            Apply(Layer(new object[] { new { name = "Direct", speed = 2 } }), out _);
            Assert.That(State(Reload(Hero), "Direct").motion, Is.InstanceOf<BlendTree>());
        }

        [Test]
        public void A_parameter_that_something_still_uses_is_not_removed_or_changed_into_another_type()
        {
            Apply(HeroSpec(), out _);
            State(Load(Hero), "Jump").speedParameterActive = true;
            State(Load(Hero), "Jump").speedParameter = "Speed";
            var spec = Read(Hero)["spec"];
            ((JArray)spec["parameters"]).RemoveAt(0);
            spec["layers"][0]["transitions"] = new JArray();
            spec["layers"][0]["states"][1] = J(new { name = "Move", motion = "" });

            Fails(new { path = Hero, spec, removeMissing = true }, "the settings of the state 'Jump'");
            State(Load(Hero), "Jump").speedParameterActive = false;
            Fails(new { path = Hero, spec = J(new { parameters = new[] { new { name = "Speed", type = "bool" } } }) }, "would become a bool");
            spec["layers"][0]["states"][1] = J(new { name = "Move" });
            Fails(new { path = Hero, spec, removeMissing = true }, "the blend tree of the state 'Move'");

            spec["layers"][0]["states"][1] = J(new { name = "Move", motion = "" });
            Ok("apply_animator_controller", new { path = Hero, spec, removeMissing = true }, out var data);
            Assert.That(Names(data["removed"], "parameter"), Is.EqualTo(new[] { "Speed" }));

            Apply(new JObject
            {
                ["parameters"] = new JArray(J(new { name = "Lives", type = "float", @default = 0.5 })),
                ["layers"] = Layer(transitions: new object[] { Transition("Idle", "Jump", Condition("Lives", "less", 0.5f)) })["layers"]
            }, out var retyped);
            Assert.That(retyped["changed"].Single()["fields"].Select(f => (string)f), Is.EqualTo(new[] { "type", "default" }));
            Assert.That(Reload(Hero).parameters.First(p => p.name == "Lives").defaultFloat, Is.EqualTo(0.5f));
        }

        // ----- failures and undo -----

        [Test]
        public void A_failure_after_the_changes_brings_the_whole_controller_back_also_in_the_memory()
        {
            Apply(HeroSpec(), out _);
            var before = Files();
            var read = Read(Hero).ToString();
            var spec = new JObject
            {
                ["parameters"] = new JArray(J(new { name = "Speed", type = "float", @default = 7 }), J(new { name = "Extra", type = "bool" })),
                ["layers"] = new JArray(
                    Layer(
                        new object[] { new { name = "Idle", motion = "", speed = 5 }, new { name = "Fall" } },
                        new object[] { Transition("Idle", "Fall", Condition("Extra", "if")) })["layers"][0],
                    J(new { name = "Arms", states = new[] { new { name = "Wave" } } }))
            };

            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 0;
            var error = Fails(new { path = Hero, spec, removeMissing = true }, "could not save", ToolErrorCodes.ToolFailed);
            RefusedSave.Path = null;

            Assert.That(error.Message, Does.Not.Contain("not restored"));
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(Read(Hero).ToString(), Is.EqualTo(read));
            Assert.That(EditorUtility.IsDirty(Load(Hero)), Is.False);
            AssetDatabase.SaveAssets();
            Assert.That(Files(), Is.EqualTo(before), "Nothing of the failed call may come to the disk later.");
            Assert.That(State(Load(Hero), "Idle").transitions.Single().destinationState.name, Is.EqualTo("Move"));
        }

        [Test]
        public void An_undo_is_right_also_when_Unity_refused_to_take_the_removed_parts_out_of_the_file()
        {
            Apply(HeroSpec(), out _);
            var before = Files();
            var read = Read(Hero).ToString();
            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 1;

            var id = Ok("apply_animator_controller", new { path = Hero, spec = Layer(new object[] { new { name = "Idle" }, new { name = "Jump" } }), removeMissing = true }, out var data);

            RefusedSave.Path = null;
            Assert.That(Names(data["removed"], "state"), Is.EqualTo(new[] { "Move" }));
            Assert.That((string)data["note"], Does.Contain("refused the second save"));
            Assert.That(Load(Hero).layers[0].stateMachine.states.Select(s => s.state.name), Is.EqualTo(new[] { "Idle", "Jump" }));
            Assert.That(Assert.Throws<ToolException>(() => Revert(id)).Message, Does.Contain("not saved"));

            Revert(id, true);

            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(Read(Hero).ToString(), Is.EqualTo(read));
            AssetDatabase.SaveAssets();
            Assert.That(Files(), Is.EqualTo(before), "What is in the memory is what the file has.");
        }

        [Test]
        public void Removed_parts_go_with_the_next_save_when_the_second_one_was_refused()
        {
            Apply(HeroSpec(), out _);
            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 1;
            Ok("apply_animator_controller", new { path = Hero, spec = Layer(new object[] { new { name = "Idle" }, new { name = "Jump" } }), removeMissing = true }, out _);
            RefusedSave.Path = null;

            AssetDatabase.SaveAssets();

            Assert.That(EditorUtility.IsDirty(Load(Hero)), Is.False);
            Assert.That(Reload(Hero).layers[0].stateMachine.states.Select(s => s.state.name), Is.EqualTo(new[] { "Idle", "Jump" }));
            Assert.That(new[] { Parts<AnimatorState>(), Parts<BlendTree>() }, Is.EqualTo(new[] { 2, 0 }));
        }

        [Test]
        public void Unsaved_work_in_the_Animator_window_stops_the_call_when_it_cannot_be_saved()
        {
            Apply(HeroSpec(), out _);
            var before = Files();
            var idle = State(Load(Hero), "Idle");
            idle.speed = 4;
            EditorUtility.SetDirty(idle);
            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 0;

            Fails(new { path = Hero, spec = Layer(new object[] { new { name = "Jump", speed = 9 } }) }, "did not save them", ToolErrorCodes.WrongEditorState);

            Assert.That(State(Load(Hero), "Idle"), Is.SameAs(idle));
            Assert.That((idle.speed, EditorUtility.IsDirty(idle), State(Load(Hero), "Jump").speed), Is.EqualTo((4f, true, 1.5f)), "The work is still there, unsaved.");
            Assert.That(Files(), Is.EqualTo(before));
        }

        [Test]
        public void An_undo_finds_work_that_is_not_saved_and_keeps_a_copy_of_it()
        {
            Apply(HeroSpec(), out _);
            var id = Apply(Layer(new object[] { new { name = "Jump", speed = 9 } }), out _);
            var idle = State(Load(Hero), "Idle");
            idle.speed = 4;
            EditorUtility.SetDirty(idle);
            var undo = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy);
            var files = Files();

            var refused = Assert.Throws<ToolException>(() => undo.Revert(id, false, false));
            Assert.That(refused.Message, Does.Contain("not saved").And.Contain(Hero));
            Assert.That(refused.Hint, Does.Contain("includeLater").And.Contain("ask the user"));

            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 0;
            Assert.That(Assert.Throws<ToolException>(() => undo.Revert(id, true, false)).Message, Does.Contain("Nothing was undone"));
            RefusedSave.Path = null;
            Assert.That((State(Load(Hero), "Idle").speed, State(Load(Hero), "Jump").speed), Is.EqualTo((4f, 9f)));
            Assert.That(Files(), Is.EqualTo(files));

            var report = undo.Revert(id, true, false);

            AssetDatabase.Refresh();
            Assert.That((State(Load(Hero), "Idle").speed, State(Load(Hero), "Jump").speed), Is.EqualTo((1f, 1.5f)));
            Assert.That(File.ReadAllText(Path.Combine(ProjectRoot(), report.ReplacedFiles.Single().KeptIn)), Does.Contain("m_Speed: 4"), "The copy has the work that was not saved.");
        }

        [Test]
        public void A_controller_that_could_not_be_saved_is_not_left_in_the_project()
        {
            var before = Files();
            RefusedSave.Path = Hero;
            RefusedSave.Allowed = 0;

            Fails(new { path = Hero, spec = HeroSpec() }, "could not save", ToolErrorCodes.ToolFailed);

            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(Hero), Is.Null);
        }

        [Test]
        public void An_undo_removes_a_new_controller()
        {
            var before = Files();
            var id = Apply(HeroSpec(), out _);

            Revert(id);

            Assert.That(Files(), Is.EqualTo(before));
        }

        // ----- refusals -----

        [Test]
        public void A_wrong_description_is_refused_before_anything_is_made()
        {
            var before = Files();
            var cases = new (object Spec, string Text)[]
            {
                (J(new { parameters = new[] { new { name = "A", type = "float" } } }), "would have no layer"),
                (J(new { parameters = new[] { new { name = "A" } } }), "is new and needs a 'type'"),
                (J(new { parameters = new[] { new { name = "A", type = "double" } } }), "'double' is unknown"),
                (J(new { parameters = new[] { new { name = "A", type = "int", @default = 1.5 } } }), "is not a value for the int parameter"),
                (J(new { parameters = new[] { new { name = "A", type = "trigger", @default = true } } }), "cannot have a 'default'"),
                (J(new { parameters = new[] { new { name = "A", type = "int" }, new { name = "A", type = "int" } } }), "described twice"),
                (J(new { layers = new[] { new { name = " " } } }), "is empty"),
                (J(new { layers = new[] { new { name = "L", weight = 2 } } }), "must be from 0 to 1"),
                (With(new object[] { new { name = "A" }, new { name = "A" } }), "the state 'A' is described twice"),
                (With(new object[] { new { name = "Any" } }), "cannot be named 'Any'"),
                (With(new object[] { new { name = "A.B" } }), "has a dot"),
                (With(new object[] { new { name = "A", isDefault = true }, new { name = "B", isDefault = true } }), "several states are marked"),
                (With(new object[] { new { name = "A", isDefault = false } }), "'isDefault' is false"),
                (With(new object[] { new { name = "A", motion = "", blendTree = new { type = "1D" } } }), "both 'motion' and 'blendTree'"),
                (With(new object[] { new { name = "A", blendTree = new { type = "1D" } } }), "is new and needs"),
                (With(Tree1D(new[] { "I" }, 0, 1)), "'I' has the type int, but a blend tree needs a float"),
                (With(Tree1D(new[] { "F", "F" }, 0, 1)), "needs one parameter, got 2"),
                (With(Tree1D(new[] { "F" }, 1, 1)), "several children have the threshold 1"),
                (With(Tree1D(new[] { "F" })), "children is empty"),
                (With(AB, Transition("A", "C", Condition("T", "if"))), "has no state 'C'"),
                (With(AB, Transition("A", "Any", Condition("T", "if"))), "there is no transition"),
                (With(AB, Transition("Any", "Exit", Condition("T", "if"))), "must lead to a state"),
                (With(AB, Transition("A", "B")), "neither conditions nor an exit time"),
                (With(AB, Transition("A", "B", Condition("Q", "if"))), "no parameter 'Q'"),
                (With(AB, Transition("A", "B", Condition("T", "is"))), "'is' is unknown"),
                (With(AB, Transition("A", "B", Condition("T", "greater", 1))), "'T' has the type trigger"),
                (With(AB, Transition("A", "B", Condition("F", "equals", 1))), "needs an int"),
                (With(AB, Transition("A", "B", Condition("I", "equals", 1.5f))), "a whole number"),
                (With(AB, Transition("A", "B", Condition("I", "equals"))), "needs a 'value'"),
                (With(AB, Transition("A", "B", Condition("T", "if", 1))), "has no 'value'"),
                (With(AB, new { from = "A", to = "B", hasExitTime = true, duration = -1 }), "must not be negative"),
                (With(AB, new { from = "A", to = "B", hasExitTime = true, canTransitionToSelf = true }), "only for transitions from Any"),
                (With(AB, new { from = "A", to = "B", exitTime = 0.5, conditions = new[] { Condition("T", "if") } }), "'exitTime' does nothing"),
                (With(AB, new { from = "Entry", to = "B", duration = 0.5 }), "only 'conditions'")
            };

            foreach (var (spec, text) in cases)
            {
                Fails(new { path = Hero, spec }, text);
            }

            Fails(new { path = Hero, spec = With(new object[] { new { name = "A", motion = Folder + "/Nothing.anim" } }) }, "states[0].motion: There is no asset", ToolErrorCodes.ObjectNotFound);
            Assert.That(Files(), Is.EqualTo(before));
            Fails(new { path = Folder + "/Hero.asset", spec = With(AB) }, "must have the extension");
            Fails(new { path = ClipPath("Run"), spec = With(AB) }, "is a AnimationClip, not an Animator controller");
            Assert.That(Resources.FindObjectsOfTypeAll<AnimatorController>().Where(c => c.name == "Hero"), Is.Empty, "A refused call must not leave objects in the memory.");
        }

        [Test]
        public void A_wrong_entry_at_the_end_leaves_an_existing_controller_as_it_is()
        {
            Apply(HeroSpec(), out _);
            var before = Files();

            var error = Fails(
                new { path = Hero, spec = Layer(new object[] { new { name = "Idle", speed = 9 }, new { name = "New" } }, new object[] { Transition("New", "Mov", Condition("Speed", "less", 1)) }) },
                "has no state 'Mov'");

            Assert.That(error.Hint, Does.Contain("Did you mean 'Move'?"));
            Assert.That(Files(), Is.EqualTo(before));
            Assert.That(State(Load(Hero), "Idle").speed, Is.EqualTo(1f));
            Assert.That(EditorUtility.IsDirty(Load(Hero)), Is.False);
        }

        [Test]
        public void Reading_takes_one_layer_or_all_and_tells_about_other_assets()
        {
            var spec = HeroSpec();
            ((JArray)spec["layers"]).Add(J(new { name = "Arms", states = new[] { new { name = "Wave" } } }));
            Apply(spec, out _);
            AssetDatabase.CreateAsset(new AnimatorOverrideController(Load(Hero)), Folder + "/Other.overrideController");

            Ok("get_animator_controller", new { controller = AssetDatabase.AssetPathToGUID(Hero), layer = "Arms" }, out var arms);

            Assert.That(arms["spec"]["layers"].Select(l => (string)l["name"]), Is.EqualTo(new[] { "Arms" }));
            Assert.That(arms["spec"]["parameters"].Count(), Is.EqualTo(4));
            Assert.That((string)arms["note"], Does.Contain("removeMissing"));
            Fails("get_animator_controller", new { controller = Hero, layer = "Legs" }, ToolErrorCodes.ObjectNotFound, "no layer 'Legs'");
            var error = Fails("get_animator_controller", new { controller = Folder + "/Other.overrideController" }, ToolErrorCodes.InvalidArguments, "override controller");
            Assert.That(error.Hint, Does.Contain(Hero));
        }

        // ----- helpers -----

        // Refuses to save a file, as a version control system may do.
        private sealed class RefusedSave : AssetModificationProcessor
        {
            public static string Path { get; set; }

            public static int Allowed { get; set; }

            private static string[] OnWillSaveAssets(string[] paths)
            {
                return !paths.Contains(Path) || Allowed-- > 0 ? paths : paths.Where(p => p != Path).ToArray();
            }
        }

        private static object[] AB => new object[] { new { name = "A" }, new { name = "B" } };

        private static JObject J(object value)
        {
            return JObject.FromObject(value);
        }

        private static JObject HeroSpec()
        {
            return J(new
            {
                parameters = new object[]
                {
                    new { name = "Speed", type = "float" }, new { name = "Jump", type = "trigger" }, new { name = "Lives", type = "int", @default = 3 },
                    new { name = "Alive", type = "bool", @default = true }
                },
                layers = new object[]
                {
                    new
                    {
                        name = "Base Layer",
                        states = new object[]
                        {
                            new { name = "Idle", motion = ClipPath("Idle"), isDefault = true },
                            new
                            {
                                name = "Move",
                                blendTree = new
                                {
                                    type = "1D",
                                    parameters = new[] { "Speed" },
                                    children = new[] { new { motion = ClipPath("Walk"), threshold = 0 }, new { motion = ClipPath("Run"), threshold = 3 } }
                                }
                            },
                            new { name = "Jump", motion = ClipPath("Jump"), speed = 1.5 }
                        },
                        transitions = new object[]
                        {
                            Transition("Idle", "Move", Condition("Speed", "greater", 0.1f)),
                            Transition("Move", "Idle", Condition("Speed", "less", 0.1f)),
                            new { from = "Jump", to = "Idle", hasExitTime = true, exitTime = 0.9 },
                            Transition("Any", "Jump", Condition("Jump", "if"))
                        }
                    }
                }
            });
        }

        private static JObject TreeSpec(object blendTree)
        {
            return J(new
            {
                parameters = new[] { new { name = "X", type = "float" }, new { name = "Y", type = "float" } },
                layers = new[] { new { name = "Base Layer", states = new[] { new { name = "Move", blendTree } } } }
            });
        }

        private static JObject Layer(object[] states = null, object[] transitions = null)
        {
            var layer = new JObject { ["name"] = "Base Layer" };
            if (states != null)
            {
                layer["states"] = JArray.FromObject(states);
            }

            if (transitions != null)
            {
                layer["transitions"] = JArray.FromObject(transitions);
            }

            return new JObject { ["layers"] = new JArray(layer) };
        }

        private static JObject With(object[] states, params object[] transitions)
        {
            var spec = Layer(states, transitions);
            spec["parameters"] = JArray.FromObject(new[] { new { name = "F", type = "float" }, new { name = "I", type = "int" }, new { name = "T", type = "trigger" } });
            return spec;
        }

        private static object[] Tree1D(string[] parameters, params float[] thresholds)
        {
            return new object[]
            {
                new { name = "A", blendTree = new { type = "1D", parameters, children = thresholds.Select(t => new { motion = ClipPath("Run"), threshold = t }).ToArray() } }
            };
        }

        private static JObject Transition(string from, string to, params JObject[] conditions)
        {
            return new JObject { ["from"] = from, ["to"] = to, ["conditions"] = new JArray(conditions.Cast<object>().ToArray()) };
        }

        private static JObject Condition(string parameter, string op, float? value = null)
        {
            var condition = new JObject { ["parameter"] = parameter, ["op"] = op };
            if (value != null)
            {
                condition["value"] = value;
            }

            return condition;
        }

        private string Apply(JObject spec, out JToken data)
        {
            return Ok("apply_animator_controller", new { path = Hero, spec }, out data);
        }

        private JToken Read(string path)
        {
            Ok("get_animator_controller", new { controller = path }, out var data);
            return data;
        }

        private ErrorInfo Fails(object args, string text, string code = ToolErrorCodes.InvalidArguments)
        {
            return Fails("apply_animator_controller", args, code, text);
        }

        private static AnimatorController Load(string path)
        {
            return AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        }

        // As after a restart: the objects are made again from the file.
        private static AnimatorController Reload(string path)
        {
            Resources.UnloadAsset(Load(path));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return Load(path);
        }

        private static AnimatorState State(AnimatorController controller, string name)
        {
            return controller.layers[0].stateMachine.states.Select(s => s.state).First(s => s.name == name);
        }

        private static string[] Targets(string state)
        {
            return State(Load(Hero), state).transitions.Select(t => t.destinationState.name).ToArray();
        }

        private static int Parts<T>()
        {
            return AssetDatabase.LoadAllAssetsAtPath(Hero).Count(o => o is T);
        }

        private static string[] Names(JToken items, string kind)
        {
            return items.Where(i => (string)i["kind"] == kind).Select(i => (string)i["name"]).ToArray();
        }

        private static BlendTree Tree(AnimatorController controller, string name, BlendTreeType type)
        {
            var tree = new BlendTree { name = name, blendType = type, blendParameter = "Speed", hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(tree, controller);
            tree.AddChild(LoadClip("Run"));
            return tree;
        }

        private static Animator Play(AnimatorController controller)
        {
            var animator = new GameObject("Hero").AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.Update(0);
            return animator;
        }

        private static void Advance(Animator animator, float seconds)
        {
            for (var time = 0f; time < seconds; time += 0.05f)
            {
                animator.Update(0.05f);
            }
        }

        private static string ClipPath(string name)
        {
            return $"{Folder}/{name}.anim";
        }

        private static AnimationClip LoadClip(string name)
        {
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(ClipPath(name));
        }

        // Every clip holds the object at a place of its own, so the place tells which one plays.
        private static void Clip(string name)
        {
            var place = Array.IndexOf(new[] { "Idle", "Walk", "Run", "Jump" }, name) switch { 0 => 0f, 1 => 2f, 2 => 3f, _ => 10f };
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Constant(0, 1, place));
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            AssetDatabase.CreateAsset(clip, ClipPath(name));
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(Type type)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => m.DeclaringType == type)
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
            Assert.That(result.Ok, Is.True, result.Error?.Message + " " + result.Error?.Hint);
            data = result.Data;
            return result.RequestId;
        }

        private ErrorInfo Fails(string tool, object args, string code, string text)
        {
            var result = Call(tool, args);
            Assert.That(result.Ok, Is.False, $"{tool} {JObject.FromObject(args)} should fail.");
            Assert.That(result.Error.Message, Does.Contain(text));
            Assert.That(result.Error.Code, Is.EqualTo(code), result.Error.Message);
            return result.Error;
        }

        // As undo_operation does it.
        private void Revert(string requestId, bool includeLater = false)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, includeLater, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
        }

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static List<string> Files()
        {
            var root = Path.Combine(ProjectRoot(), Folder);
            return Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p.Substring(root.Length) + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }
    }
}
