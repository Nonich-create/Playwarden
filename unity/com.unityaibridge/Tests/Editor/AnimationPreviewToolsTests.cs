using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>set_animator, validate_animation and preview_animation go through the real dispatcher against real assets and scenes.</summary>
    public class AnimationPreviewToolsTests
    {
        private const string Folder = "Assets/AiBridgeAnimationPreviewTests";
        private const string PrefsKey = "UnityAiBridge.tests.animationpreview";
        private const string ControllerPath = Folder + "/Hero.controller";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAnimationPreviewTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(
                PrefsKey, Candidates(typeof(AnimationPreviewTools), typeof(AnimatorTools), typeof(AnimationClipTools)), ProjectRoot());
            _number = 0;
        }

        [TearDown]
        public void TearDown()
        {
            AnimationPreviewTools.AfterSample = null;
            if (AnimationMode.InAnimationMode())
            {
                AnimationMode.StopAnimationMode();
            }

            _bridge.Dispose();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            Undo.ClearAll();
        }

        [Test]
        public void Tools_have_the_levels_and_modes_of_their_work()
        {
            var tools = Candidates(typeof(AnimationPreviewTools), typeof(AnimatorTools)).ToDictionary(c => c.Item2.Name, c => c.Item2);

            foreach (var name in new[] { "validate_animation", "preview_animation" })
            {
                Assert.That(tools[name].Access, Is.EqualTo(AccessLevel.ReadOnly), name);
                Assert.That(tools[name].Modes, Is.EqualTo(ToolModes.Edit), name);
            }

            Assert.That(tools["set_animator"].Access, Is.EqualTo(AccessLevel.SceneWrite));
            Assert.That(tools["set_animator"].Modes, Is.EqualTo(ToolModes.Edit));
        }

        // ----- set_animator -----

        [Test]
        public void An_object_gets_an_Animator_with_its_controller_and_avatar_and_an_undo_takes_them_away()
        {
            var hero = Hero();
            var controller = Controller(out _);
            var avatar = AvatarAsset(hero);

            var id = Ok("set_animator", new { target = "/Hero", controller = ControllerPath, avatar }, out var data);

            var animator = hero.GetComponent<Animator>();
            Assert.That(animator, Is.Not.Null);
            Assert.That(animator.runtimeAnimatorController, Is.SameAs(controller));
            Assert.That(AssetDatabase.GetAssetPath(animator.avatar), Is.EqualTo(avatar));
            Assert.That((bool)data["added"], Is.True);
            Assert.That((string)data["controller"], Is.EqualTo(ControllerPath));
            Assert.That((string)data["avatar"], Is.EqualTo(avatar));
            Assert.That(data["warnings"], Is.Null);

            Revert(id);

            Assert.That(hero.GetComponent<Animator>(), Is.Null);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void An_Animator_that_is_there_is_changed_and_only_what_is_given()
        {
            var hero = Hero();
            var controller = Controller(out _);
            var animator = hero.AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;
            var avatar = AvatarAsset(hero);

            Ok("set_animator", new { target = "/Hero", avatar }, out var data);

            Assert.That((bool)data["added"], Is.False);
            Assert.That(animator.runtimeAnimatorController, Is.SameAs(controller), "The controller was not named, so it stays.");
            Assert.That(AssetDatabase.GetAssetPath(animator.avatar), Is.EqualTo(avatar));

            Ok("set_animator", new { target = "/Hero", controller = "" }, out data);

            Assert.That(animator.runtimeAnimatorController, Is.Null, "An empty string takes the controller away.");
            Assert.That(data["controller"], Is.Null);
            Assert.That(animator.avatar, Is.Not.Null);
            Fails("set_animator", new { target = "/Hero" }, ToolErrorCodes.InvalidArguments, "both left out");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void An_Animator_can_be_added_without_a_controller_and_an_override_controller_is_taken()
        {
            var hero = Hero();
            Controller(out _);
            var overrides = new AnimatorOverrideController { name = "Over" };
            AssetDatabase.CreateAsset(overrides, Folder + "/Over.overrideController");

            Ok("set_animator", new { target = "/Hero" }, out var data);

            Assert.That(hero.GetComponent<Animator>().runtimeAnimatorController, Is.Null);
            Assert.That((bool)data["added"], Is.True);

            Ok("set_animator", new { target = "/Hero", controller = Folder + "/Over.overrideController" }, out data);

            Assert.That(hero.GetComponent<Animator>().runtimeAnimatorController, Is.SameAs(overrides));
            Assert.That(data["warnings"].Single().ToString(), Does.Contain("no controller of its own"));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_wrong_controller_or_avatar_is_refused_and_nothing_is_added()
        {
            var hero = Hero();
            var clip = Folder + "/Clip.anim";
            AssetDatabase.CreateAsset(new AnimationClip(), clip);

            Fails("set_animator", new { target = "/Hero", controller = clip }, ToolErrorCodes.ObjectNotFound, "RuntimeAnimatorController");
            Fails("set_animator", new { target = "/Hero", controller = Folder + "/Nothing.controller" }, ToolErrorCodes.ObjectNotFound, "Nothing.controller");
            Controller(out _);
            Fails("set_animator", new { target = "/Hero", controller = ControllerPath, avatar = ControllerPath }, ToolErrorCodes.ObjectNotFound, "Avatar");
            Fails("set_animator", new { target = "/Missing", controller = ControllerPath }, ToolErrorCodes.ObjectNotFound, "Missing");

            Assert.That(hero.GetComponent<Animator>(), Is.Null, "Everything is checked before the component is added.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void An_object_in_a_prefab_file_gets_the_controller_in_the_file()
        {
            var hero = Hero();
            hero.AddComponent<Animator>();
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");
            Object.DestroyImmediate(hero);
            var controller = Controller(out _);

            Ok("set_animator", new { target = Folder + "/Hero.prefab", controller = ControllerPath }, out _);

            var saved = AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hero.prefab");
            Assert.That(saved.GetComponent<Animator>().runtimeAnimatorController, Is.SameAs(controller));
        }

        [Test]
        public void The_controller_of_a_prefab_instance_is_an_override_of_the_instance()
        {
            var hero = Hero();
            hero.AddComponent<Animator>();
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");
            Object.DestroyImmediate(hero);
            var controller = Controller(out _);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hero.prefab"));

            Ok("set_animator", new { target = "/Hero", controller = ControllerPath }, out _);

            Assert.That(instance.GetComponent<Animator>().runtimeAnimatorController, Is.SameAs(controller));
            Assert.That(PrefabUtility.GetObjectOverrides(instance, false).Count, Is.GreaterThan(0), "The change is an override of the instance.");
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hero.prefab").GetComponent<Animator>().runtimeAnimatorController, Is.Null);
            Object.DestroyImmediate(instance);
        }

        // ----- validate_animation: the codes -----

        [Test]
        public void A_track_of_a_wrong_path_component_or_property_is_MISSING_BINDING_and_a_right_one_is_not()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            var clip = Clip(
                "Run",
                ("Body", typeof(Transform), "m_LocalPosition.x"),
                ("Bodyy", typeof(Transform), "m_LocalPosition.x"),
                ("Bodyy", typeof(Transform), "m_LocalPosition.y"),
                ("Body", typeof(Light), "m_Intensity"),
                ("Body", typeof(SpriteRenderer), "m_Nope"));
            machine.AddState("Run").motion = clip;
            Assign(hero, controller);

            var data = Validate("/Hero");

            Assert.That((bool)data["ok"], Is.False);
            Assert.That(Codes(data), Is.EqualTo(new[] { "MISSING_BINDING", "MISSING_BINDING", "MISSING_BINDING" }));
            var gone = data["issues"].First(i => (string)i["path"] == "Bodyy");
            Assert.That((int)gone["tracks"], Is.EqualTo(2), "One issue for the object that is not there, not one for each track.");
            Assert.That((string)gone["hint"], Does.Contain("'Body'"));
            Assert.That((string)gone["clip"], Is.EqualTo(Folder + "/Run.anim"));
            Assert.That(gone["usedBy"].Select(u => (string)u), Is.EqualTo(new[] { "Base Layer/Run" }));
            var noComponent = data["issues"].First(i => (string)i["component"] == "Light");
            Assert.That((string)noComponent["message"], Does.Contain("has no Light"));
            var noProperty = data["issues"].First(i => (string)i["property"] == "m_Nope");
            Assert.That((string)noProperty["hint"], Does.Contain("m_Sprite"));
            Assert.That((int)data["byCode"]["MISSING_BINDING"], Is.EqualTo(3));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_state_that_nothing_leads_to_is_UNREACHABLE_STATE_and_one_reached_by_Entry_or_Any_is_not()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            var idle = machine.AddState("Idle");
            var run = machine.AddState("Run");
            var hit = machine.AddState("Hit");
            var intro = machine.AddState("Intro");
            var orphan = machine.AddState("Orphan");
            var island = machine.AddState("Island");
            machine.defaultState = idle;
            idle.AddTransition(run);
            machine.AddAnyStateTransition(hit);
            machine.AddEntryTransition(intro);
            orphan.AddTransition(island);
            island.AddTransition(idle);
            foreach (var state in new[] { idle, run, hit, intro, orphan, island })
            {
                state.motion = Clip(state.name);
            }

            Assign(hero, controller);

            var data = Validate("/Hero");

            Assert.That(data["issues"].Select(i => (string)i["state"]), Is.EquivalentTo(new[] { "Orphan", "Island" }));
            Assert.That(Codes(data), Is.All.EqualTo("UNREACHABLE_STATE"));
            Assert.That((string)data["issues"][0]["message"], Does.Contain("default state 'Idle'"));
            Assert.That((int)data["states"], Is.EqualTo(6));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void States_in_a_state_machine_inside_are_reached_through_it_and_left_alone_otherwise()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            var idle = machine.AddState("Idle");
            idle.motion = Clip("Idle");
            var combat = machine.AddStateMachine("Combat");
            var strike = combat.AddState("Strike");
            var recover = combat.AddState("Recover");
            var lost = combat.AddState("Lost");
            strike.motion = Clip("Strike");
            recover.motion = Clip("Recover");
            lost.motion = Clip("Lost");
            combat.defaultState = strike;
            strike.AddTransition(recover);
            idle.AddTransition(combat);
            Assign(hero, controller);

            var data = Validate("/Hero");

            Assert.That(data["issues"].Select(i => (string)i["state"]), Is.EqualTo(new[] { "Combat/Lost" }));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_state_without_a_motion_and_a_blend_tree_without_one_are_MISSING_MOTION()
        {
            var hero = Hero();
            var controller = Controller(out var machine, "Speed");
            machine.AddState("Empty");
            var ok = machine.AddState("Fine");
            ok.motion = Clip("Fine");
            controller.CreateBlendTreeInController("Walk", out var tree, 0);
            tree.blendParameter = "Speed";
            tree.AddChild(Clip("A"), 0);
            tree.AddChild(null, 1);
            controller.CreateBlendTreeInController("Nothing", out var bare, 0);
            bare.blendParameter = "Speed";
            Assign(hero, controller);

            var data = Validate("/Hero");

            var issues = data["issues"].Where(i => (string)i["code"] == "MISSING_MOTION").ToList();
            Assert.That(issues.Select(i => (string)i["state"]), Is.EquivalentTo(new[] { "Empty", "Walk", "Nothing" }));
            Assert.That(issues.First(i => (string)i["state"] == "Walk")["message"].ToString(), Does.Contain("child 1"));
            Assert.That(issues.First(i => (string)i["state"] == "Nothing")["message"].ToString(), Does.Contain("no children"));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_parameter_that_the_controller_does_not_have_is_UNKNOWN_PARAMETER_in_a_condition_a_state_and_a_blend_tree()
        {
            var hero = Hero();
            var controller = Controller(out var machine, "Speed", "Jump");
            var idle = machine.AddState("Idle");
            var run = machine.AddState("Run");
            idle.motion = Clip("Idle");
            run.motion = Clip("Run");
            idle.AddTransition(run).AddCondition(AnimatorConditionMode.Greater, 0.1f, "Speeed");
            machine.AddAnyStateTransition(idle).AddCondition(AnimatorConditionMode.If, 0, "Jump");
            run.speedParameterActive = true;
            run.speedParameter = "Pace";
            controller.CreateBlendTreeInController("Walk", out var tree, 0);
            tree.blendParameter = "Direction";
            tree.AddChild(Clip("W"), 0);
            // Unity itself reports a parameter that does not exist, when the controller is given to the Animator.
            LogAssert.ignoreFailingMessages = true;
            try
            {
                Assign(hero, controller);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            var data = Validate("/Hero");

            var issues = data["issues"].Where(i => (string)i["code"] == "UNKNOWN_PARAMETER").ToList();
            Assert.That(issues.Count, Is.EqualTo(3), "Jump exists and is not reported.");
            var condition = issues.First(i => i["message"].ToString().Contains("'Speeed'"));
            Assert.That((string)condition["state"], Is.EqualTo("Idle"));
            Assert.That((string)condition["message"], Does.Contain("transition Idle -> Run"));
            Assert.That((string)condition["hint"], Does.Contain("Did you mean 'Speed'?"));
            Assert.That(issues.Any(i => i["message"].ToString().Contains("speed of the state 'Run'") && i["message"].ToString().Contains("'Pace'")), Is.True);
            Assert.That(issues.Any(i => i["message"].ToString().Contains("blend tree of the state 'Walk'") && i["message"].ToString().Contains("'Direction'")), Is.True);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_sound_animation_has_no_issues_and_the_clips_are_counted()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            var idle = machine.AddState("Idle");
            var run = machine.AddState("Run");
            idle.motion = Clip("Idle", ("Body", typeof(Transform), "m_LocalPosition.x"), ("Body/Arm", typeof(Light), "m_Intensity"));
            run.motion = Clip("Run", ("", typeof(Transform), "m_LocalPosition.y"));
            idle.AddTransition(run);
            Assign(hero, controller);

            var data = Validate("/Hero");

            Assert.That((bool)data["ok"], Is.True);
            Assert.That((int)data["total"], Is.EqualTo(0));
            Assert.That((int)data["clips"], Is.EqualTo(2));
            Assert.That((string)data["controller"]["path"], Is.EqualTo(ControllerPath));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void The_clips_of_an_override_controller_are_the_ones_that_are_checked()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            var original = Clip("Walk", ("Body", typeof(Transform), "m_LocalPosition.x"));
            var replacement = Clip("Limp", ("Leg", typeof(Transform), "m_LocalPosition.x"));
            machine.AddState("Walk").motion = original;
            var overrides = new AnimatorOverrideController(controller) { name = "Over" };
            overrides[original] = replacement;
            AssetDatabase.CreateAsset(overrides, Folder + "/Over.overrideController");
            hero.AddComponent<Animator>().runtimeAnimatorController = overrides;

            var data = Validate("/Hero");

            Assert.That(Codes(data), Is.EqualTo(new[] { "MISSING_BINDING" }));
            Assert.That((string)data["issues"][0]["clip"], Is.EqualTo(Folder + "/Limp.anim"), "The replacement is checked, the original is not played.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Issues_come_in_parts_and_a_prefab_file_can_be_the_target()
        {
            var hero = Hero();
            var controller = Controller(out var machine);
            foreach (var name in new[] { "A", "B", "C", "D" })
            {
                machine.AddState(name).motion = Clip(name);
            }

            Assign(hero, controller);
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");
            Object.DestroyImmediate(hero);

            var first = Validate(Folder + "/Hero.prefab", limit: 2);

            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That(first["issues"].Count(), Is.EqualTo(2));
            var second = Validate(Folder + "/Hero.prefab", limit: 2, cursor: (string)first["nextCursor"]);
            Assert.That(second["issues"].Count(), Is.EqualTo(1));
            Assert.That(second["nextCursor"], Is.Null);
        }

        [Test]
        public void An_object_without_an_Animator_or_a_controller_is_refused_with_what_to_do()
        {
            var hero = Hero();

            var none = Fails("validate_animation", new { target = "/Hero" }, ToolErrorCodes.InvalidArguments, "no Animator");
            Assert.That(none.Hint, Does.Contain("set_animator"));
            hero.transform.Find("Body").gameObject.AddComponent<Animator>();
            Assert.That(Fails("validate_animation", new { target = "/Hero" }, ToolErrorCodes.InvalidArguments, "no Animator").Hint, Does.Contain("Body"));
            Fails("validate_animation", new { target = "/Hero/Body" }, ToolErrorCodes.InvalidArguments, "no controller");
            Object.DestroyImmediate(hero);
        }

        // ----- preview_animation -----

        [Test]
        public void The_pictures_show_the_clip_at_the_moments_and_differ()
        {
            var hero = Hero();
            var red = SpriteTexture("Red", Color.red);
            hero.transform.Find("Body").GetComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(red);
            var clip = MoveClip("Slide", "Body", -2, 2);

            var result = Preview(new { target = "/Hero", clip, times = new[] { 0f, 0.5f, 1f } }, out var data);

            var info = Grid(data, 3);
            Assert.That(data["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0f, 0.5f, 1f }));
            var picture = Picture(result);
            var centers = Enumerable.Range(0, 3).Select(i => Center(picture, info, i, c => c.r > 0.6f && c.g < 0.3f && c.b < 0.3f)).ToList();
            Object.DestroyImmediate(picture);
            Assert.That(centers.All(c => !float.IsNaN(c)), Is.True, "The sprite is in every picture: " + string.Join(", ", centers));
            Assert.That(centers[1], Is.GreaterThan(centers[0] + 5), "The sprite moves to the right.");
            Assert.That(centers[2], Is.GreaterThan(centers[1] + 5));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_model_is_seen_from_a_corner_and_moves_too()
        {
            var hero = new GameObject("Hero");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Body";
            cube.transform.SetParent(hero.transform, false);
            cube.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = Color.red };
            var clip = MoveClip("Roll", "Body", -3, 3);

            var result = Preview(new { target = "/Hero", clip, times = new[] { 0f, 1f } }, out var data);

            var info = Grid(data, 2);
            var picture = Picture(result);
            var first = Center(picture, info, 0, c => c.r > 0.6f && c.g < 0.3f && c.b < 0.3f);
            var second = Center(picture, info, 1, c => c.r > 0.6f && c.g < 0.3f && c.b < 0.3f);
            Object.DestroyImmediate(picture);
            Assert.That(float.IsNaN(first) || float.IsNaN(second), Is.False);
            Assert.That(Math.Abs(second - first), Is.GreaterThan(10));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_sprite_that_a_clip_changes_is_seen_when_the_object_has_an_Animator()
        {
            var hero = Hero();
            var red = SpriteTexture("Red", Color.red);
            var blue = SpriteTexture("Blue", Color.blue);
            var body = hero.transform.Find("Body").GetComponent<SpriteRenderer>();
            body.sprite = AssetDatabase.LoadAssetAtPath<Sprite>(red);
            var path = Folder + "/Flip.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                length = 1f,
                tracks = new object[] { new { path = "Body", component = "SpriteRenderer", property = "m_Sprite", keys = new object[] { new { time = 0, value = red }, new { time = 0.5f, value = blue } } } }
            }, out _);

            var error = Fails("preview_animation", new { target = "/Hero", clip = path }, ToolErrorCodes.InvalidArguments, "has none");
            Assert.That(error.Hint, Does.Contain("set_animator"));
            hero.AddComponent<Animator>();
            var result = Preview(new { target = "/Hero", clip = path, times = new[] { 0.1f, 0.9f } }, out var data);

            var info = Grid(data, 2);
            var picture = Picture(result);
            Assert.That(Center(picture, info, 0, c => c.r > 0.6f && c.b < 0.3f), Is.Not.NaN, "The first picture has the red sprite.");
            Assert.That(Center(picture, info, 0, c => c.b > 0.6f && c.r < 0.3f), Is.NaN);
            Assert.That(Center(picture, info, 1, c => c.b > 0.6f && c.r < 0.3f), Is.Not.NaN, "The second one has the blue sprite.");
            Assert.That(Center(picture, info, 1, c => c.r > 0.6f && c.b < 0.3f), Is.NaN);
            Object.DestroyImmediate(picture);
            Assert.That(body.sprite, Is.SameAs(AssetDatabase.LoadAssetAtPath<Sprite>(red)), "The sprite is back.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void After_the_preview_the_object_stands_where_it_stood_and_the_scene_is_not_changed()
        {
            var hero = Hero();
            var body = hero.transform.Find("Body");
            body.localPosition = new Vector3(5, 6, 0);
            body.localRotation = Quaternion.Euler(0, 0, 20);
            var clip = MoveClip("Slide", "Body", -2, 2);
            var scenePath = Folder + "/Scene.unity";
            Assert.That(EditorSceneManager.SaveScene(hero.scene, scenePath), Is.True);
            Assert.That(hero.scene.isDirty, Is.False);
            var undoGroup = Undo.GetCurrentGroup();

            Preview(new { target = "/Hero", clip, times = new[] { 0f, 0.5f, 1f } }, out _);

            Assert.That(body.localPosition, Is.EqualTo(new Vector3(5, 6, 0)));
            Assert.That(body.localRotation.eulerAngles.z, Is.EqualTo(20f).Within(1e-3f));
            Assert.That(AnimationMode.InAnimationMode(), Is.False);
            Assert.That(hero.scene.isDirty, Is.False, "The scene is not marked as changed.");
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroup), "No step of the undo.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_failure_between_the_moments_still_ends_the_animation_mode_and_puts_the_object_back()
        {
            var hero = Hero();
            var body = hero.transform.Find("Body");
            body.localPosition = new Vector3(5, 6, 0);
            var clip = MoveClip("Slide", "Body", -2, 2);
            AnimationPreviewTools.AfterSample = index =>
            {
                if (index == 1)
                {
                    throw new InvalidOperationException("The test fails the second picture.");
                }
            };
            LogAssert.Expect(LogType.Error, new Regex("Tool 'preview_animation' failed"));

            Fails("preview_animation", new { target = "/Hero", clip, times = new[] { 0f, 0.5f, 1f } }, ToolErrorCodes.ToolFailed, "second picture");

            Assert.That(AnimationMode.InAnimationMode(), Is.False);
            Assert.That(body.localPosition, Is.EqualTo(new Vector3(5, 6, 0)));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_preview_is_refused_while_the_editor_is_in_animation_mode_and_that_mode_is_left_alone()
        {
            var hero = Hero();
            var body = hero.transform.Find("Body");
            body.localPosition = new Vector3(5, 6, 0);
            var clip = MoveClip("Slide", "Body", -2, 2);
            AnimationMode.StartAnimationMode();

            var error = Fails("preview_animation", new { target = "/Hero", clip }, ToolErrorCodes.WrongEditorState, "animation mode");

            Assert.That(error.Hint, Does.Contain("Animation window"));
            Assert.That(AnimationMode.InAnimationMode(), Is.True, "What the user started is not ended by the tool.");
            AnimationMode.StopAnimationMode();
            Preview(new { target = "/Hero", clip }, out _);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_camera_of_the_scene_takes_the_pictures_and_stays_as_it_is()
        {
            var hero = Hero();
            var red = SpriteTexture("Red", Color.red);
            hero.transform.Find("Body").GetComponent<SpriteRenderer>().sprite = AssetDatabase.LoadAssetAtPath<Sprite>(red);
            var cam = new GameObject("Cam").AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 3;
            cam.transform.position = new Vector3(0, 0, -10);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            var clip = MoveClip("Slide", "Body", -2, 2);

            var result = Preview(new { target = "/Hero", clip, times = new[] { 0f, 1f }, camera = "/Cam" }, out var data);

            Assert.That((string)data["camera"], Is.EqualTo("Cam"));
            var info = Grid(data, 2);
            var picture = Picture(result);
            var first = Center(picture, info, 0, c => c.r > 0.6f && c.g < 0.3f);
            var second = Center(picture, info, 1, c => c.r > 0.6f && c.g < 0.3f);
            Object.DestroyImmediate(picture);
            Assert.That(second, Is.GreaterThan(first + 20), "The camera does not follow the sprite: it moves across the picture.");
            Assert.That(cam.targetTexture, Is.Null);
            Assert.That(cam.transform.position, Is.EqualTo(new Vector3(0, 0, -10)));
            Object.DestroyImmediate(cam.gameObject);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Without_times_the_clip_is_spread_over_six_moments_and_a_loop_does_not_show_its_end_again()
        {
            var hero = Hero();
            var plain = MoveClip("Plain", "Body", 0, 1, length: 1);
            var loop = MoveClip("Loop", "Body", 0, 1, length: 1.2f, loop: true);

            Preview(new { target = "/Hero", clip = plain }, out var data);
            Assert.That(data["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0f, 0.2f, 0.4f, 0.6f, 0.8f, 1f }).Within(1e-3f));
            Assert.That(((int)data["columns"], (int)data["rows"]), Is.EqualTo((3, 2)));
            Preview(new { target = "/Hero", clip = loop }, out data);
            Assert.That(data["moments"].Select(m => (float)m["time"]), Is.EqualTo(new[] { 0f, 0.2f, 0.4f, 0.6f, 0.8f, 1f }).Within(1e-3f));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Wrong_moments_targets_and_clips_are_refused_before_anything_is_started()
        {
            var hero = Hero();
            var clip = MoveClip("Slide", "Body", -2, 2);
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");

            Fails("preview_animation", new { target = "/Hero", clip, times = new float[0].Concat(Enumerable.Repeat(0f, 10)).ToArray() }, ToolErrorCodes.InvalidArguments, "10 moments");
            Fails("preview_animation", new { target = "/Hero", clip, times = new[] { 0.5f, 1.5f } }, ToolErrorCodes.InvalidArguments, "outside of the clip");
            Fails("preview_animation", new { target = "/Hero", clip, times = new[] { -1f } }, ToolErrorCodes.InvalidArguments, "outside of the clip");
            Fails("preview_animation", new { target = Folder + "/Hero.prefab", clip }, ToolErrorCodes.InvalidArguments, "asset");
            Fails("preview_animation", new { target = "/Hero", clip = Folder + "/Nothing.anim" }, ToolErrorCodes.ObjectNotFound, "Nothing.anim");
            Fails("preview_animation", new { target = "/Hero", clip, maxSize = 10 }, ToolErrorCodes.InvalidArguments, "maxSize");
            Fails("preview_animation", new { target = "/Hero", clip, camera = "/Hero" }, ToolErrorCodes.InvalidArguments, "no camera");
            Assert.That(AnimationMode.InAnimationMode(), Is.False);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Tracks_that_do_nothing_on_the_object_are_counted_in_the_answer()
        {
            var hero = Hero();
            var clip = Clip("Mixed", ("Body", typeof(Transform), "m_LocalPosition.x"), ("Nobody", typeof(Transform), "m_LocalPosition.x"));

            Preview(new { target = "/Hero", clip = AssetDatabase.GetAssetPath(clip), times = new[] { 0f } }, out var data);

            Assert.That((int)data["unboundTracks"], Is.EqualTo(1));
            Assert.That((string)data["note"], Does.Contain("validate_animation"));
            Object.DestroyImmediate(hero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void A_skinned_mesh_is_seen_in_the_pose_of_each_moment(bool hasRoot)
        {
            var hero = Skinned(hasRoot);
            var scenePath = Folder + "/Skin.unity";
            EditorSceneManager.SaveScene(hero.scene, scenePath);
            var clip = MoveClip("Bend", "Bone", -3, 3);

            var result = Preview(new { target = "/Hero", clip, times = new[] { 0f, 0.5f, 1f } }, out var data);

            var info = Grid(data, 3);
            var picture = Picture(result);
            var centers = Enumerable.Range(0, 3).Select(i => Center(picture, info, i, c => c.r > 0.6f && c.g < 0.3f && c.b < 0.3f)).ToList();
            Object.DestroyImmediate(picture);
            Assert.That(centers.All(c => !float.IsNaN(c)), Is.True, string.Join(", ", centers));
            Assert.That(Math.Abs(centers[1] - centers[0]), Is.GreaterThan(10), "The same pose twice: " + string.Join(", ", centers));
            Assert.That(Math.Abs(centers[2] - centers[1]), Is.GreaterThan(10), "The same pose twice: " + string.Join(", ", centers));
            Assert.That(hero.GetComponentInChildren<SkinnedMeshRenderer>().forceMatrixRecalculationPerRender, Is.False);
            Assert.That(hero.scene.isDirty, Is.False);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Everything_that_a_clip_changes_is_back_after_the_preview_also_in_a_prefab_instance()
        {
            var made = Hero();
            made.transform.Find("Body").GetComponent<SpriteRenderer>().color = new Color(0.1f, 0.2f, 0.3f, 1);
            made.transform.Find("Body").gameObject.AddComponent<InputProbe>();
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Cube";
            cube.transform.SetParent(made.transform, false);
            var material = new Material(Shader.Find("Unlit/Color")) { color = Color.red };
            AssetDatabase.CreateAsset(material, Folder + "/Red.mat");
            cube.GetComponent<Renderer>().sharedMaterial = material;
            PrefabUtility.SaveAsPrefabAsset(made, Folder + "/Hero.prefab");
            Object.DestroyImmediate(made);
            var hero = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + "/Hero.prefab"));
            hero.AddComponent<Animator>();
            hero.transform.Find("Body").localPosition = new Vector3(1, 2, 3);
            var scenePath = Folder + "/Back.unity";
            EditorSceneManager.SaveScene(hero.scene, scenePath);
            AssetDatabase.SaveAssets();
            var clip = new AnimationClip();
            void Curve(string path, Type type, string property, float from, float to) =>
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, type, property), AnimationCurve.Linear(0, from, 1, to));
            Curve("Body", typeof(Transform), "m_LocalPosition.x", 5, 9);
            Curve("Body/Arm", typeof(GameObject), "m_IsActive", 0, 0);
            Curve("Body", typeof(SpriteRenderer), "m_Color.a", 0.5f, 0.7f);
            Curve("Cube", typeof(MeshRenderer), "material._Color.g", 0.5f, 1);
            Curve("Body", typeof(InputProbe), "trigger", 5, 9);
            AssetDatabase.CreateAsset(clip, Folder + "/All.anim");
            string State() => EditorJsonUtility.ToJson(hero.transform.Find("Body").GetComponent<Transform>()) + EditorJsonUtility.ToJson(hero.transform.Find("Body").GetComponent<SpriteRenderer>())
                              + EditorJsonUtility.ToJson(hero.transform.Find("Body").GetComponent<InputProbe>()) + hero.transform.Find("Body/Arm").gameObject.activeSelf
                              + EditorJsonUtility.ToJson(hero.transform.Find("Cube").GetComponent<MeshRenderer>()) + hero.transform.Find("Cube").GetComponent<MeshRenderer>().HasPropertyBlock() + material.color;
            string Overrides() => string.Join("\n", PrefabUtility.GetPropertyModifications(hero).Select(m => $"{m.target} {m.propertyPath} {m.value} {m.objectReference}"));
            var state = State();
            var overrides = Overrides();
            var changed = new List<string>();
            AnimationPreviewTools.AfterSample = _ => changed.Add(State());

            Preview(new { target = "/Hero", clip = Folder + "/All.anim", times = new[] { 0f, 1f } }, out var data);

            Assert.That(data["unboundTracks"], Is.Null);
            Assert.That(changed.Distinct().Count(), Is.EqualTo(2), "The clip did change the object.");
            Assert.That(changed[0], Does.Contain("False"));
            Assert.That(State(), Is.EqualTo(state));
            Assert.That(Overrides(), Is.EqualTo(overrides));
            Assert.That(hero.scene.isDirty, Is.False);
            Assert.That(EditorUtility.IsDirty(material), Is.False);
            var saved = File.ReadAllText(Full(scenePath));
            EditorSceneManager.MarkSceneDirty(hero.scene);
            EditorSceneManager.SaveScene(hero.scene);
            Assert.That(File.ReadAllText(Full(scenePath)), Is.EqualTo(saved));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void The_temporary_camera_is_not_stopped_by_a_wall_and_a_camera_of_the_scene_is()
        {
            var hero = new GameObject("Hero");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Body";
            cube.transform.SetParent(hero.transform, false);
            cube.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = Color.red };
            // A closed room around the object, close to it.
            var walls = new List<Renderer>();
            foreach (var side in new[] { Vector3.left, Vector3.right, Vector3.up, Vector3.down, Vector3.forward, Vector3.back })
            {
                var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
                wall.name = "Wall";
                wall.transform.position = side * 3;
                wall.transform.localScale = new Vector3(8, 8, 8) - 7.9f * new Vector3(Math.Abs(side.x), Math.Abs(side.y), Math.Abs(side.z));
                wall.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = Color.green };
                walls.Add(wall.GetComponent<Renderer>());
            }

            walls[0].forceRenderingOff = true;
            var cam = new GameObject("Cam").AddComponent<Camera>();
            cam.transform.position = new Vector3(0, 0, -10);
            var scenePath = Folder + "/Room.unity";
            EditorSceneManager.SaveScene(hero.scene, scenePath);
            var clip = MoveClip("Roll", "Body", -0.5f, 0.5f);
            bool Red(Color c) => c.r > 0.6f && c.g < 0.3f;

            var own = Preview(new { target = "/Hero", clip, times = new[] { 0f, 1f } }, out var data);

            var picture = Picture(own);
            var info = Grid(data, 2);
            Assert.That(Center(picture, info, 0, Red), Is.Not.NaN, "The wall hides the object.");
            Assert.That(Center(picture, info, 1, Red), Is.Not.NaN);
            Assert.That(Center(picture, info, 0, c => c.g > 0.6f && c.r < 0.3f), Is.NaN, "Only the object is drawn.");
            Object.DestroyImmediate(picture);
            Assert.That(walls.Select(w => w.forceRenderingOff), Is.EqualTo(new[] { true, false, false, false, false, false }));
            Assert.That(hero.scene.isDirty, Is.False);

            picture = Picture(Preview(new { target = "/Hero", clip, times = new[] { 0f }, camera = "/Cam" }, out data));
            Assert.That(Center(picture, Grid(data, 1), 0, Red), Is.NaN, "A camera of the scene shows what it sees.");
            Object.DestroyImmediate(picture);
        }

        // ----- helpers -----

        // A square that only its bone moves.
        private static GameObject Skinned(bool hasRoot)
        {
            var hero = new GameObject("Hero");
            var bone = new GameObject("Bone");
            bone.transform.SetParent(hero.transform, false);
            var body = new GameObject("Body");
            body.transform.SetParent(hero.transform, false);
            hero.transform.localScale = new Vector3(2, 1, 1);
            var mesh = new Mesh
            {
                vertices = new[] { new Vector3(-0.5f, -0.5f), new Vector3(-0.5f, 0.5f), new Vector3(0.5f, 0.5f), new Vector3(0.5f, -0.5f) },
                triangles = new[] { 0, 1, 2, 0, 2, 3, 2, 1, 0, 3, 2, 0 },
                boneWeights = Enumerable.Repeat(new BoneWeight { boneIndex0 = 0, weight0 = 1 }, 4).ToArray(),
                bindposes = new[] { Matrix4x4.identity }
            };
            mesh.RecalculateBounds();
            var skin = body.AddComponent<SkinnedMeshRenderer>();
            skin.sharedMesh = mesh;
            skin.bones = new[] { bone.transform };
            skin.rootBone = hasRoot ? bone.transform : null;
            skin.sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = Color.red };
            return hero;
        }

        private JToken Validate(string target, int? limit = null, string cursor = null)
        {
            Ok("validate_animation", limit == null ? (object)new { target } : new { target, limit, cursor }, out var data);
            return data;
        }

        private static string[] Codes(JToken data)
        {
            return data["issues"].Select(i => (string)i["code"]).ToArray();
        }

        private ResultMessage Preview(object args, out JToken data)
        {
            Ok("preview_animation", args, out data);
            return _bridge.Results.Last();
        }

        private static Texture2D Picture(ResultMessage result)
        {
            var texture = new Texture2D(2, 2);
            Assert.That(result.Images, Is.Not.Null.And.Count.EqualTo(1));
            Assert.That(texture.LoadImage(Convert.FromBase64String(result.Images[0].Base64)), Is.True);
            return texture;
        }

        private static (int Columns, int Rows, int Width, int Height) Grid(JToken data, int count)
        {
            var info = ((int)data["columns"], (int)data["rows"], (int)data["width"] / (int)data["columns"], (int)data["height"] / (int)data["rows"]);
            Assert.That(info.Item1 * info.Item2, Is.GreaterThanOrEqualTo(count));
            return info;
        }

        // The middle of the pixels in the picture number 'index' that the color takes, from the left edge of the picture; NaN for none.
        private static float Center(Texture2D picture, (int Columns, int Rows, int Width, int Height) grid, int index, Func<Color, bool> takes)
        {
            var column = index % grid.Columns;
            var row = index / grid.Columns;
            var pixels = picture.GetPixels(column * grid.Width, (grid.Rows - 1 - row) * grid.Height, grid.Width, grid.Height);
            double sum = 0;
            var count = 0;
            for (var i = 0; i < pixels.Length; i++)
            {
                if (takes(pixels[i]))
                {
                    sum += i % grid.Width;
                    count++;
                }
            }

            return count < 4 ? float.NaN : (float)(sum / count);
        }

        private string MoveClip(string name, string path, float from, float to, float length = 1, bool loop = false)
        {
            var clip = new AnimationClip { name = name };
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, from, length, to));
            AnimationUtility.SetAnimationClipSettings(clip, new AnimationClipSettings { loopTime = loop, stopTime = length });
            var file = $"{Folder}/{name}.anim";
            AssetDatabase.CreateAsset(clip, file);
            return file;
        }

        private static AnimationClip Clip(string name, params (string Path, Type Type, string Property)[] tracks)
        {
            var clip = new AnimationClip { name = name };
            foreach (var track in tracks)
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(track.Path, track.Type, track.Property), AnimationCurve.Linear(0, 0, 1, 1));
            }

            AssetDatabase.CreateAsset(clip, $"{Folder}/{name}.anim");
            return clip;
        }

        private static AnimatorController Controller(out AnimatorStateMachine machine, params string[] parameters)
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(ControllerPath);
            foreach (var parameter in parameters)
            {
                controller.AddParameter(parameter, AnimatorControllerParameterType.Float);
            }

            machine = controller.layers[0].stateMachine;
            return controller;
        }

        private static void Assign(GameObject hero, RuntimeAnimatorController controller)
        {
            AssetDatabase.SaveAssets();
            hero.AddComponent<Animator>().runtimeAnimatorController = controller;
        }

        private static string AvatarAsset(GameObject hero)
        {
            var path = Folder + "/Hero.avatar.asset";
            AssetDatabase.CreateAsset(AvatarBuilder.BuildGenericAvatar(hero, ""), path);
            return path;
        }

        private static GameObject Hero()
        {
            var hero = new GameObject("Hero");
            var body = new GameObject("Body");
            body.transform.SetParent(hero.transform);
            body.AddComponent<SpriteRenderer>();
            var arm = new GameObject("Arm");
            arm.transform.SetParent(body.transform);
            arm.AddComponent<Light>();
            return hero;
        }

        // A solid square of one unit.
        private static string SpriteTexture(string name, Color color)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(8, 8);
            texture.SetPixels(Enumerable.Repeat(color, 64).ToArray());
            File.WriteAllBytes(Full(path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.spritePixelsPerUnit = 8;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.SaveAndReimport();
            return path;
        }

        private static List<(System.Reflection.MethodInfo, BridgeToolAttribute)> Candidates(params Type[] types)
        {
            return TypeCache.GetMethodsWithAttribute<BridgeToolAttribute>()
                .Where(m => types.Contains(m.DeclaringType))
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
        private void Revert(string requestId)
        {
            var report = new OperationUndo(_bridge.Store.Journal, _bridge.Store.Files, _bridge.Policy).Revert(requestId, false, false);
            AssetDatabase.Refresh();
            Assert.That(report.Problems, Is.Null);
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
