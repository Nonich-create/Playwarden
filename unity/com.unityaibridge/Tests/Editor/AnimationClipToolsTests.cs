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
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Editor.Tests
{
    /// <summary>The clip tools go through the real dispatcher and change real assets, so that failures and undo are real too.</summary>
    public class AnimationClipToolsTests
    {
        private const string Folder = "Assets/AiBridgeAnimationClipTests";
        private const string PrefsKey = "UnityAiBridge.tests.animationclips";

        private DispatcherHarness _bridge;
        private int _number;

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
            AssetDatabase.CreateFolder("Assets", "AiBridgeAnimationClipTests");
            Undo.ClearAll();
            _bridge = new DispatcherHarness(PrefsKey, Candidates(typeof(AnimationClipTools)), ProjectRoot());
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
            var tools = Candidates(typeof(AnimationClipTools)).Select(c => c.Item2).ToList();

            Assert.That(tools.Select(t => t.Name), Is.EquivalentTo(new[] { "create_animation_clip", "update_animation_clip", "get_animation_clip" }));
            foreach (var tool in tools)
            {
                var reads = tool.Name.StartsWith("get_", StringComparison.Ordinal);
                Assert.That(tool.Access, Is.EqualTo(reads ? AccessLevel.ReadOnly : AccessLevel.AssetWrite), tool.Name);
                Assert.That(tool.Modes, Is.EqualTo(reads ? ToolModes.Any : ToolModes.Edit), tool.Name);
            }
        }

        // ----- create_animation_clip -----

        [Test]
        public void Created_clip_has_the_keys_the_length_and_the_loop_and_survives_a_reimport()
        {
            var hero = Hero();
            var path = Folder + "/Walk.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                length = 2f,
                loop = true,
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(2, 4)),
                    Track("Body/Arm", "Light", "m_Intensity", Key(0, 1), Key(1, 3))
                }
            }, out var data);

            Assert.That((string)data["asset"]["path"], Is.EqualTo(path));
            Assert.That((float)data["length"], Is.EqualTo(2f).Within(1e-4f));
            Assert.That((bool)data["loop"], Is.True);
            Assert.That((int)data["tracks"], Is.EqualTo(4));
            Assert.That(data["added"].Select(t => (string)t["property"]), Is.EquivalentTo(new[] { "position.x", "position.y", "position.z", "m_Intensity" }));

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(clip.length, Is.EqualTo(2f).Within(1e-4f));
            Assert.That(clip.isLooping, Is.True);
            var position = Curve(clip, "Body", typeof(Transform), "m_LocalPosition.x");
            Assert.That(position.Evaluate(2), Is.EqualTo(4f).Within(1e-4f));
            var intensity = Curve(clip, "Body/Arm", typeof(Light), "m_Intensity");
            Assert.That(intensity.keys.Select(k => k.time), Is.EqualTo(new[] { 0f, 1f, 2f }), "The track ends at 1 s: its last key is repeated at the end of the clip.");
            Assert.That(intensity.keys.Select(k => k.value), Is.EqualTo(new[] { 1f, 3f, 3f }));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Rotation_is_written_in_degrees_as_euler_curves_and_a_turn_of_360_degrees_turns()
        {
            var hero = Hero();
            var path = Folder + "/Spin.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "rotation.y", Key(0, 0, "linear"), Key(1, 360, "linear")) }
            }, out _);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            var bindings = AnimationUtility.GetCurveBindings(clip);
            Assert.That(bindings.Select(b => b.propertyName), Is.EquivalentTo(new[] { "localEulerAnglesRaw.x", "localEulerAnglesRaw.y", "localEulerAnglesRaw.z" }));
            var body = hero.transform.Find("Body");
            clip.SampleAnimation(hero, 0.25f);
            Assert.That(body.localEulerAngles.y, Is.EqualTo(90f).Within(0.01f), "Quaternion keys 0 and 360 degrees would not move at all.");
            clip.SampleAnimation(hero, 0.5f);
            Assert.That(body.localEulerAngles.y, Is.EqualTo(180f).Within(0.01f));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Rotation_replaces_the_quaternion_curves_of_the_same_object()
        {
            var hero = Hero();
            var path = Folder + "/Turn.anim";
            var clip = new AnimationClip();
            foreach (var axis in new[] { "x", "y", "z", "w" })
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Transform), "m_LocalRotation." + axis), AnimationCurve.Linear(0, 0, 1, 1));
            }

            AssetDatabase.CreateAsset(clip, path);

            Ok("update_animation_clip", new
            {
                clip = path,
                target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "rotation.z", Key(0, 0), Key(1, 90)), Track("Body", "Transform", "rotation.x", Key(0, 0)), Track("Body", "Transform", "rotation.y", Key(0, 0)) }
            }, out var data);

            Assert.That(data["removed"].Select(t => (string)t["property"]), Is.EquivalentTo(new[] { "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w" }));
            Assert.That(data["warnings"], Is.Not.Null);
            Assert.That(AnimationUtility.GetCurveBindings(AssetDatabase.LoadAssetAtPath<AnimationClip>(path)).Select(b => b.propertyName),
                Is.EquivalentTo(new[] { "localEulerAnglesRaw.x", "localEulerAnglesRaw.y", "localEulerAnglesRaw.z" }));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Sprites_are_written_as_a_track_of_references_and_play_by_their_keys()
        {
            var hero = Hero();
            var frames = new[] { SpriteTexture("Run0"), SpriteTexture("Run1"), SpriteTexture("Run2") };
            var path = Folder + "/Run.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                length = 0.5f,
                loop = true,
                tracks = new object[]
                {
                    Track("Body", "SpriteRenderer", "m_Sprite", Key(0, frames[0]), Key(0.1f, frames[1]), Key(0.2f, frames[2]))
                }
            }, out var data);

            Assert.That((float)data["length"], Is.EqualTo(0.5f).Within(1e-4f), "The length of a flipbook is given: the last frame is shown until it.");
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Body", typeof(SpriteRenderer), "m_Sprite"));
            Assert.That(keys.Select(k => k.time), Is.EqualTo(new[] { 0f, 0.1f, 0.2f, 0.5f - 1f / 60 }).Within(1e-4f), "A frame is shown for one more frame after its key, so the held key is one frame before the end.");
            Assert.That(keys.Select(k => AssetDatabase.GetAssetPath(k.value)), Is.EqualTo(new[] { frames[0], frames[1], frames[2], frames[2] }));
            var renderer = hero.transform.Find("Body").GetComponent<SpriteRenderer>();
            // A reference is sampled only on an object with an Animator, and in the animation mode of the editor, which the preview uses too.
            hero.AddComponent<Animator>();
            AnimationMode.StartAnimationMode();
            try
            {
                AnimationMode.SampleAnimationClip(hero, clip, 0.05f);
                Assert.That(AssetDatabase.GetAssetPath(renderer.sprite), Is.EqualTo(frames[0]), "A reference changes in steps.");
                AnimationMode.SampleAnimationClip(hero, clip, 0.15f);
                Assert.That(AssetDatabase.GetAssetPath(renderer.sprite), Is.EqualTo(frames[1]));
                AnimationMode.SampleAnimationClip(hero, clip, 0.3f);
                Assert.That(AssetDatabase.GetAssetPath(renderer.sprite), Is.EqualTo(frames[2]));
            }
            finally
            {
                AnimationMode.StopAnimationMode();
            }

            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_sprite_of_a_sheet_is_named_after_the_file_and_a_sheet_without_a_name_is_ambiguous()
        {
            var hero = Hero();
            var sheet = SpriteSheet("Sheet", 3);
            var path = Folder + "/Sheet.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[] { Track("Body", "SpriteRenderer", "m_Sprite", Key(0, sheet + "#Sheet_2"), Key(0.5f, sheet + "#Sheet_0")) }
            }, out _);

            var keys = AnimationUtility.GetObjectReferenceCurve(AssetDatabase.LoadAssetAtPath<AnimationClip>(path), EditorCurveBinding.PPtrCurve("Body", typeof(SpriteRenderer), "m_Sprite"));
            Assert.That(keys.Select(k => k.value.name), Is.EqualTo(new[] { "Sheet_2", "Sheet_0" }));
            var failure = Fails("create_animation_clip", new
            {
                path = Folder + "/Bad.anim",
                target = "/Hero",
                tracks = new object[] { Track("Body", "SpriteRenderer", "m_Sprite", Key(0, sheet)) }
            }, ToolErrorCodes.AmbiguousObject, "3 objects of the type Sprite");
            Assert.That(failure.Hint, Does.Contain(sheet + "#Sheet_0"));
            Assert.That(File.Exists(Full(Folder + "/Bad.anim")), Is.False);
            Fails("create_animation_clip", new
            {
                path = Folder + "/Late.anim",
                target = "/Hero",
                length = 1f,
                tracks = new object[] { Track("Body", "SpriteRenderer", "m_Sprite", Key(0, sheet + "#Sheet_0"), Key(1f, sheet + "#Sheet_1")) }
            }, ToolErrorCodes.InvalidArguments, "shown for one frame");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void The_length_is_that_of_the_latest_key_and_a_key_after_a_given_length_is_refused()
        {
            var hero = Hero();
            Ok("create_animation_clip", new
            {
                path = Folder + "/Auto.anim",
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.y", Key(0, 0), Key(1.5f, 1)),
                    Track("Body", "Transform", "position.x", Key(0.5f, 0), Key(0.25f, 1))
                }
            }, out var data);
            Assert.That((float)data["length"], Is.EqualTo(1.5f).Within(1e-4f));
            var x = Curve(AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/Auto.anim"), "Body", typeof(Transform), "m_LocalPosition.x");
            Assert.That(x.keys.Select(k => k.time), Is.EqualTo(new[] { 0.25f, 0.5f, 1.5f }), "Keys come in any order; the track is held up to the end.");

            Fails("create_animation_clip", new
            {
                path = Folder + "/Short.anim",
                target = "/Hero",
                length = 1f,
                tracks = new object[] { Track("Body", "Transform", "position.y", Key(0, 0), Key(1.5f, 1)) }
            }, ToolErrorCodes.InvalidArguments, "after the length 1 s");
            Assert.That(File.Exists(Full(Folder + "/Short.anim")), Is.False);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Events_are_written_sorted_and_an_event_after_the_end_is_refused()
        {
            Ok("create_animation_clip", new
            {
                path = Folder + "/Steps.anim",
                length = 1f,
                events = new object[]
                {
                    new { time = 0.75f, function = "Footstep", argument = "right" },
                    new { time = 0.25f, function = "Footstep", argument = "left" },
                    new { time = 0.5f, function = "Hit", argument = 7 }
                }
            }, out var data);

            Assert.That((int)data["events"], Is.EqualTo(3));
            var events = AnimationUtility.GetAnimationEvents(AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/Steps.anim"));
            Assert.That(events.Select(e => e.functionName + ":" + e.time.ToString(System.Globalization.CultureInfo.InvariantCulture)), Is.EqualTo(new[] { "Footstep:0.25", "Hit:0.5", "Footstep:0.75" }));
            Assert.That(events[0].stringParameter, Is.EqualTo("left"));
            Assert.That(events[1].intParameter, Is.EqualTo(7));
            Assert.That(events[1].floatParameter, Is.EqualTo(7f));

            Fails("create_animation_clip", new
            {
                path = Folder + "/Late.anim",
                length = 1f,
                events = new object[] { new { time = 1.5f, function = "Hit" } }
            }, ToolErrorCodes.InvalidArguments, "after the end of the clip");
            Fails("create_animation_clip", new
            {
                path = Folder + "/Name.anim",
                events = new object[] { new { time = 0.5f, function = "not a name" } }
            }, ToolErrorCodes.InvalidArguments, "not the name of a method");
        }

        [Test]
        public void A_wrong_path_component_or_property_is_refused_with_the_names_that_exist()
        {
            var hero = Hero();
            var before = Files(Folder);

            var path = Fails("create_animation_clip", new
            {
                path = Folder + "/A.anim", target = "/Hero",
                tracks = new object[] { Track("Bdy/Arm", "Light", "m_Intensity", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "There is no object at the path 'Bdy/Arm'");
            Assert.That(path.Hint, Does.Contain("Did you mean 'Body/Arm'?"));

            var component = Fails("create_animation_clip", new
            {
                path = Folder + "/B.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Light", "m_Intensity", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "has no Light");
            Assert.That(component.Message, Does.Contain("SpriteRenderer"));

            var property = Fails("create_animation_clip", new
            {
                path = Folder + "/C.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "SpriteRenderer", "color.a", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "has no animatable property 'color.a'");
            Assert.That(property.Hint, Does.Contain("Did you mean 'm_Color.a'?"));

            var alias = Fails("create_animation_clip", new
            {
                path = Folder + "/D.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "positon.x", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "no animatable property");
            Assert.That(alias.Hint, Does.Contain("Did you mean 'position.x'?"));

            Fails("create_animation_clip", new
            {
                path = Folder + "/E.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "m_LocalRotation.x", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "quaternion");
            Fails("create_animation_clip", new
            {
                path = Folder + "/F.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "NoSuchComponent", "m_Enabled", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "tracks[0].component");
            Fails("create_animation_clip", new
            {
                path = Folder + "/G.anim",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "need 'target'");
            Assert.That(Files(Folder), Is.EqualTo(before), "A refused call creates nothing.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Bad_keys_are_refused_before_anything_is_written()
        {
            var hero = Hero();
            var before = Files(Folder);

            Fails("create_animation_clip", new
            {
                path = Folder + "/A.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 1), Key(0, 2)) }
            }, ToolErrorCodes.InvalidArguments, "two keys at 0 s");
            Fails("create_animation_clip", new
            {
                path = Folder + "/B.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(-1, 1)) }
            }, ToolErrorCodes.InvalidArguments, "keys[0].time");
            Fails("create_animation_clip", new
            {
                path = Folder + "/C.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, "high")) }
            }, ToolErrorCodes.InvalidArguments, "must be a number");
            Fails("create_animation_clip", new
            {
                path = Folder + "/D.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 1, "wobbly")) }
            }, ToolErrorCodes.InvalidArguments, "tangent 'wobbly'");
            Fails("create_animation_clip", new
            {
                path = Folder + "/E.anim", target = "/Hero",
                tracks = new object[] { Track("Body", "SpriteRenderer", "m_Enabled", Key(0, 1, "linear")) }
            }, ToolErrorCodes.InvalidArguments, "its values are steps");
            Fails("create_animation_clip", new
            {
                path = Folder + "/F.anim", target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 1)),
                    Track("Body", "Transform", "position.x", Key(1, 1))
                }
            }, ToolErrorCodes.InvalidArguments, "twice");
            Fails("create_animation_clip", new { path = Folder + "/G.anim", length = 0f }, ToolErrorCodes.InvalidArguments, "'length' must be a number above 0");
            Fails("create_animation_clip", new { path = Folder + "/H.asset" }, ToolErrorCodes.InvalidArguments, ".anim");
            Assert.That(Files(Folder), Is.EqualTo(before));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Tangents_make_a_step_a_straight_line_or_a_smooth_curve()
        {
            var hero = Hero();
            var path = Folder + "/Tangents.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0, "constant"), Key(1, 10, "constant")),
                    Track("Body", "Transform", "position.y", Key(0, 0, "linear"), Key(1, 10, "linear")),
                    Track("Body", "Transform", "position.z", Key(0, 0), Key(1, 10)),
                    Track("Body", "SpriteRenderer", "m_Enabled", Key(0, true), Key(1, false))
                }
            }, out _);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.x").Evaluate(0.5f), Is.EqualTo(0f), "constant");
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.y").Evaluate(0.5f), Is.EqualTo(5f).Within(1e-3f), "linear");
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.z").Evaluate(0.25f), Is.LessThan(2.5f), "auto eases in");
            var enabled = Curve(clip, "Body", typeof(SpriteRenderer), "m_Enabled");
            Assert.That(enabled.Evaluate(0.5f), Is.EqualTo(1f), "A switch holds its value until the next key.");
            Assert.That(enabled.Evaluate(1f), Is.EqualTo(0f));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_sprite_key_may_be_null_and_a_track_without_a_path_animates_the_target_itself()
        {
            var hero = Hero();
            var frame = SpriteTexture("Blink");
            var path = Folder + "/Blink.anim";

            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                length = 1f,
                tracks = new object[]
                {
                    Track("Body", "SpriteRenderer", "m_Sprite", Key(0, frame), Key(0.5f, null)),
                    Track(null, "Transform", "scale.x", Key(0, 1), Key(1, 3))
                }
            }, out _);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("Body", typeof(SpriteRenderer), "m_Sprite"));
            Assert.That(keys.Select(k => k.value == null), Is.EqualTo(new[] { false, true, true }));
            Assert.That(Curve(clip, "", typeof(Transform), "m_LocalScale.x").Evaluate(1), Is.EqualTo(3f));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_path_that_is_taken_is_refused_and_the_clip_there_stays_as_it_is()
        {
            var path = Folder + "/Idle.anim";
            Ok("create_animation_clip", new { path, length = 1f, events = new object[] { new { time = 0.5f, function = "Blink" } } }, out _);
            var before = Files(Folder);

            Fails("create_animation_clip", new { path, length = 2f }, ToolErrorCodes.AssetExists, "already exists");

            Assert.That(Files(Folder), Is.EqualTo(before));
        }

        [Test]
        public void A_created_clip_goes_away_with_an_undo()
        {
            var id = Ok("create_animation_clip", new { path = Folder + "/Gone.anim", length = 1f }, out _);
            Assert.That(File.Exists(Full(Folder + "/Gone.anim")), Is.True);

            Revert(id);

            Assert.That(Files(Folder), Is.Empty);
        }

        [Test]
        public void An_update_that_could_not_be_saved_is_gone_from_the_file_and_from_the_memory()
        {
            var hero = Hero();
            var path = Folder + "/Kept.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 0), Key(2, 4)) }
            }, out _);
            var before = Files(Folder);

            RefusedSave.Path = path;
            RefusedSave.Allowed = 0;
            Fails("update_animation_clip", new
            {
                clip = path,
                target = "/Hero",
                length = 5f,
                loop = true,
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 9), Key(1, 9)) }
            }, ToolErrorCodes.ToolFailed, "could not save");
            RefusedSave.Path = null;

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(Files(Folder), Is.EqualTo(before));
            Assert.That(EditorUtility.IsDirty(clip), Is.False, "The changes of the failed call are not left in the memory.");
            Assert.That((clip.length, clip.isLooping), Is.EqualTo((2f, false)));
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.x").Evaluate(2), Is.EqualTo(4f).Within(1e-4f));
            AssetDatabase.SaveAssets();
            Assert.That(Files(Folder), Is.EqualTo(before), "Nothing of the failed call may come to the disk later.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_target_can_be_a_prefab_file()
        {
            var hero = Hero();
            PrefabUtility.SaveAsPrefabAsset(hero, Folder + "/Hero.prefab");
            Object.DestroyImmediate(hero);

            Ok("create_animation_clip", new
            {
                path = Folder + "/FromPrefab.anim",
                target = Folder + "/Hero.prefab",
                tracks = new object[] { Track("Body/Arm", "Light", "m_Intensity", Key(0, 1), Key(1, 2)) }
            }, out _);
            Fails("create_animation_clip", new
            {
                path = Folder + "/Wrong.anim",
                target = Folder + "/Hero.prefab",
                tracks = new object[] { Track("Arm", "Light", "m_Intensity", Key(0, 1)) }
            }, ToolErrorCodes.InvalidArguments, "no object at the path 'Arm'");
        }

        // ----- update_animation_clip -----

        [Test]
        public void An_update_replaces_a_track_that_is_given_again_adds_removes_and_changes_what_is_named()
        {
            var hero = Hero();
            var path = Folder + "/Move.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                loop = true,
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 1)),
                    Track("Body", "Transform", "position.y", Key(0, 0), Key(1, 5)),
                    Track("Body/Arm", "Light", "m_Intensity", Key(0, 1), Key(1, 2))
                }
            }, out _);
            var id = Ok("update_animation_clip", new
            {
                clip = path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 9)),
                    Track("Body", "SpriteRenderer", "m_Enabled", Key(0, 1), Key(1, 0))
                },
                removeTracks = new object[] { new { path = "Body/Arm", component = "Light", property = "m_Intensity" } }
            }, out var data);

            Assert.That(data["added"].Select(t => (string)t["property"]), Is.EqualTo(new[] { "m_Enabled" }));
            Assert.That(data["changed"].Select(t => (string)t["property"]), Is.EqualTo(new[] { "position.x" }));
            Assert.That(data["removed"].Select(t => (string)t["property"]), Is.EqualTo(new[] { "m_Intensity" }));
            Assert.That((bool)data["loop"], Is.True, "What is not named stays.");
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(AnimationUtility.GetCurveBindings(clip).Select(b => b.propertyName), Is.EquivalentTo(new[] { "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z", "m_Enabled" }));
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.x").Evaluate(1), Is.EqualTo(9f));

            Revert(id);

            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(AnimationUtility.GetCurveBindings(clip).Select(b => b.propertyName), Is.EquivalentTo(new[] { "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z", "m_Intensity" }));
            Assert.That(Curve(clip, "Body", typeof(Transform), "m_LocalPosition.x").Evaluate(1), Is.EqualTo(1f));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void An_update_with_a_length_holds_every_track_up_to_it_and_refuses_one_that_cuts_a_key()
        {
            var hero = Hero();
            var path = Folder + "/Len.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 1)),
                    Track("Body", "Transform", "position.y", Key(0, 0), Key(0.5f, 2))
                }
            }, out _);

            Ok("update_animation_clip", new { clip = path, length = 3f }, out var data);

            Assert.That((float)data["length"], Is.EqualTo(3f).Within(1e-4f));
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            foreach (var property in new[] { "m_LocalPosition.x", "m_LocalPosition.y" })
            {
                var curve = Curve(clip, "Body", typeof(Transform), property);
                Assert.That(curve.keys.Last().time, Is.EqualTo(3f).Within(1e-4f), property);
                Assert.That(curve.Evaluate(3f), Is.EqualTo(property.EndsWith("x", StringComparison.Ordinal) ? 1f : 2f).Within(1e-4f), property);
            }

            var before = Files(Folder);
            Fails("update_animation_clip", new { clip = path, length = 2f }, ToolErrorCodes.InvalidArguments, "after the length 2 s");
            Assert.That(Files(Folder), Is.EqualTo(before), "The track that would be cut is named and nothing is changed.");
            Ok("update_animation_clip", new
            {
                clip = path,
                length = 2f,
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 1)),
                    Track("Body", "Transform", "position.y", Key(0, 0), Key(0.5f, 2))
                },
                target = "/Hero"
            }, out data);
            Assert.That((float)data["length"], Is.EqualTo(2f).Within(1e-4f), "Giving the tracks again shortens them.");
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void An_update_sets_the_loop_flag_and_replaces_the_events_as_a_whole()
        {
            var path = Folder + "/Ev.anim";
            Ok("create_animation_clip", new
            {
                path,
                length = 2f,
                events = new object[] { new { time = 1f, function = "One" }, new { time = 2f, function = "Two" } }
            }, out _);

            Ok("update_animation_clip", new { clip = path, loop = true, events = new object[] { new { time = 0.5f, function = "Three", argument = "x" } } }, out var data);

            Assert.That((bool)data["loop"], Is.True);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(AnimationUtility.GetAnimationEvents(clip).Select(e => e.functionName), Is.EqualTo(new[] { "Three" }));

            Ok("update_animation_clip", new { clip = path, events = new object[0] }, out data);
            Assert.That((int)data["events"], Is.EqualTo(0));
            Ok("update_animation_clip", new { clip = path, loop = false }, out data);
            Assert.That((bool)data["loop"], Is.False);
        }

        [Test]
        public void A_refused_update_changes_nothing_not_even_the_tracks_before_the_wrong_one()
        {
            var hero = Hero();
            var path = Folder + "/Safe.anim";
            Ok("create_animation_clip", new { path, target = "/Hero", tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 1)) } }, out _);
            var before = Files(Folder);

            Fails("update_animation_clip", new
            {
                clip = path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.y", Key(0, 0), Key(1, 1)),
                    Track("Body/Missing", "Transform", "position.y", Key(0, 0))
                }
            }, ToolErrorCodes.InvalidArguments, "tracks[1]");
            Fails("update_animation_clip", new
            {
                clip = path,
                removeTracks = new object[] { new { path = "Body", component = "Transform", property = "scale.z" } }
            }, ToolErrorCodes.InvalidArguments, "no track");
            Fails("update_animation_clip", new { clip = path }, ToolErrorCodes.InvalidArguments, "Nothing to change");
            Fails("update_animation_clip", new
            {
                clip = path,
                target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 0)) },
                removeTracks = new object[] { new { path = "Body", component = "Transform", property = "position.x" } }
            }, ToolErrorCodes.InvalidArguments, "both in 'tracks' and in 'removeTracks'");

            Assert.That(Files(Folder), Is.EqualTo(before));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_component_without_a_property_removes_all_its_tracks_on_the_object()
        {
            var hero = Hero();
            var path = Folder + "/Group.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0), Key(1, 1)),
                    Track("Body", "Transform", "scale.y", Key(0, 1), Key(1, 2)),
                    Track("Body", "SpriteRenderer", "m_Enabled", Key(0, 1))
                }
            }, out _);

            Ok("update_animation_clip", new { clip = path, removeTracks = new object[] { new { path = "Body", component = "Transform" } } }, out var data);

            Assert.That(data["removed"].Count(), Is.EqualTo(6), "The three axes of the position and of the scale.");
            Assert.That(AnimationUtility.GetCurveBindings(AssetDatabase.LoadAssetAtPath<AnimationClip>(path)).Select(b => b.propertyName), Is.EqualTo(new[] { "m_Enabled" }));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_clip_of_a_model_is_refused_with_its_own_code_and_the_file_stays_as_it_is()
        {
            var model = Model("Hero");
            var before = File.ReadAllBytes(Full(model));

            var failure = Fails("update_animation_clip", new { clip = model + "#Take 001", loop = true }, ToolErrorCodes.ClipReadOnly, "comes from");
            Assert.That(failure.Hint, Does.Contain("create_animation_clip").And.Contain("'source'"));
            Fails("update_animation_clip", new { clip = model, length = 2f }, ToolErrorCodes.ClipReadOnly, "Unity makes it again");

            Assert.That(File.ReadAllBytes(Full(model)), Is.EqualTo(before));
            var read = Ok("get_animation_clip", new { clip = model }, out var data);
            Assert.That(read, Is.Not.Null);
            Assert.That((bool)data["readOnly"], Is.True);
            Assert.That((string)data["note"], Does.Contain("model file").And.Contain("'source'"));
            Assert.That(data["tracks"].Count(), Is.GreaterThan(0));
        }

        // ----- get_animation_clip -----

        [Test]
        public void A_clip_that_is_read_goes_back_into_create_as_it_is()
        {
            var hero = Hero();
            var frames = new[] { SpriteTexture("Walk0"), SpriteTexture("Walk1") };
            Ok("create_animation_clip", new
            {
                path = Folder + "/Source.anim",
                target = "/Hero",
                length = 1f,
                loop = true,
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 0, "linear"), Key(0.5f, 3, "linear")),
                    Track("Body", "Transform", "rotation.z", Key(0, 0), Key(1, 90, "constant")),
                    Track("Body", "SpriteRenderer", "m_Sprite", Key(0, frames[0]), Key(0.5f, frames[1])),
                    Track("Body", "SpriteRenderer", "m_Enabled", Key(0, true))
                },
                events = new object[] { new { time = 0.5f, function = "Step", argument = "left" }, new { time = 0.75f, function = "Hit", argument = 3 } }
            }, out _);

            Ok("get_animation_clip", new { clip = Folder + "/Source.anim" }, out var read);
            Assert.That((float)read["length"], Is.EqualTo(1f).Within(1e-4f));
            Assert.That((bool)read["loop"], Is.True);
            Assert.That((bool)read["readOnly"], Is.False);
            Assert.That(read["tracks"].Select(t => (string)t["property"]), Is.EquivalentTo(new[] { "position.x", "position.y", "position.z", "rotation.x", "rotation.y", "rotation.z", "m_Sprite", "m_Enabled" }));
            Assert.That(read["events"].Select(e => (string)e["function"] + ":" + (string)e["argument"]), Is.EqualTo(new[] { "Step:left", "Hit:3" }));
            Assert.That(Track(read, "position.x")["keys"].Select(k => (string)k["tangent"]), Is.All.EqualTo("linear"));
            Assert.That(Track(read, "rotation.z")["keys"].Select(k => (string)k["tangent"]), Is.EqualTo(new[] { "auto", "constant" }));
            Assert.That(Track(read, "m_Sprite")["keys"].Select(k => (string)k["value"]), Is.EqualTo(new[] { frames[0] + "#Walk0", frames[1] + "#Walk1", frames[1] + "#Walk1" }));

            Ok("create_animation_clip", new
            {
                path = Folder + "/Copy.anim",
                target = "/Hero",
                length = (float)read["length"],
                loop = (bool)read["loop"],
                tracks = read["tracks"].Select(t => new { path = (string)t["path"], component = (string)t["component"], property = (string)t["property"], keys = t["keys"] }).ToArray(),
                events = read["events"]
            }, out _);

            Ok("get_animation_clip", new { clip = Folder + "/Copy.anim" }, out var copy);
            Assert.That(copy["tracks"].ToString(), Is.EqualTo(read["tracks"].ToString()));
            Assert.That(copy["events"].ToString(), Is.EqualTo(read["events"].ToString()));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_root_shows_which_tracks_do_nothing_on_it_and_tracks_come_in_parts()
        {
            var hero = Hero();
            var path = Folder + "/Broken.anim";
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Bdy", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Light), "m_Intensity"), AnimationCurve.Linear(0, 0, 1, 1));
            AssetDatabase.CreateAsset(clip, path);

            Ok("get_animation_clip", new { clip = path, root = "/Hero" }, out var data);

            Assert.That((int)data["unboundTracks"], Is.EqualTo(2));
            Assert.That(data["tracks"].Where(t => t["problem"] != null).Select(t => (string)t["path"] + ":" + (string)t["component"]), Is.EquivalentTo(new[] { "Bdy:Transform", "Body:Light" }));
            Assert.That(Track(data, "position.x", "Body")["problem"], Is.Null);

            Ok("get_animation_clip", new { clip = path, limit = 2 }, out var first);
            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That(first["tracks"].Count(), Is.EqualTo(2));
            Assert.That((string)first["nextCursor"], Is.Not.Null);
            Ok("get_animation_clip", new { clip = path, limit = 2, cursor = (string)first["nextCursor"] }, out var second);
            Assert.That(second["tracks"].Count(), Is.EqualTo(1));
            Assert.That(second["nextCursor"] == null || second["nextCursor"].Type == JTokenType.Null);
            Fails("get_animation_clip", new { clip = Folder + "/Nothing.anim" }, ToolErrorCodes.ObjectNotFound, "There is no asset");
            Object.DestroyImmediate(hero);
        }

        // ----- source: a copy of another clip -----

        [Test]
        public void A_clip_of_a_model_is_copied_with_everything_and_tracks_are_applied_on_top()
        {
            var hero = Hero();
            var model = Model("Hero");
            var source = AssetDatabase.LoadAllAssetsAtPath(model).OfType<AnimationClip>().First(c => !c.name.StartsWith("__preview__", StringComparison.Ordinal));
            var path = Folder + "/Own.anim";

            var id = Ok("create_animation_clip", new
            {
                path,
                source = model + "#Take 001",
                target = "/Hero",
                tracks = new object[] { Track("Body/Arm", "Light", "m_Intensity", Key(0, 1), Key(1, 3)) }
            }, out var data);

            var copy = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That(copy.name, Is.EqualTo("Own"));
            Assert.That(copy.frameRate, Is.EqualTo(source.frameRate));
            Assert.That(copy.length, Is.EqualTo(source.length).Within(1e-4f));
            Assert.That(data["added"].Select(t => (string)t["property"]), Is.EqualTo(new[] { "m_Intensity" }));
            Assert.That((int)data["tracks"], Is.EqualTo(AnimationUtility.GetCurveBindings(source).Length + 1));
            foreach (var binding in AnimationUtility.GetCurveBindings(source))
            {
                Assert.That(AnimationUtility.GetEditorCurve(copy, binding).keys, Is.EqualTo(AnimationUtility.GetEditorCurve(source, binding).keys), binding.propertyName);
            }

            Ok("update_animation_clip", new { clip = path, length = 2f }, out data);
            Assert.That((float)data["length"], Is.EqualTo(2f).Within(1e-4f), "The copy can be changed.");
            Assert.That(id, Is.Not.Null);
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_copy_keeps_quaternions_free_tangents_many_keys_events_and_settings_and_a_refused_one_leaves_nothing()
        {
            var clip = new AnimationClip { frameRate = 24 };
            foreach (var axis in new[] { "x", "y", "z", "w" })
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Transform), "m_LocalRotation." + axis), AnimationCurve.Linear(0, 0, 1, axis == "w" ? 1 : 0.1f));
            }

            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body/Arm", typeof(Light), "m_Intensity"), new AnimationCurve(new Keyframe(0, 0, 5, 5), new Keyframe(1, 1, -3, -3)));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body/Arm", typeof(Light), "m_Range"), new AnimationCurve(Enumerable.Range(0, 450).Select(i => new Keyframe(i / 449f, i)).ToArray()));
            AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0.5f, functionName = "Step", stringParameter = "left" } });
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = true;
            settings.loopBlend = true;
            settings.cycleOffset = 0.25f;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            AssetDatabase.CreateAsset(clip, Folder + "/From.anim");
            var before = Files(Folder);

            Fails("create_animation_clip", new { path = Folder + "/To.anim", source = Folder + "/From.anim", length = 0.5f }, ToolErrorCodes.InvalidArguments, "after the length");
            Fails("create_animation_clip", new { path = Folder + "/To.anim", source = Folder + "/No.anim" }, ToolErrorCodes.ObjectNotFound, "No.anim");
            Assert.That(Files(Folder), Is.EqualTo(before));

            Ok("create_animation_clip", new { path = Folder + "/To.anim", source = Folder + "/From.anim" }, out var data);

            Assert.That((bool)data["loop"], Is.True, "The loop flag is that of the source.");
            string Text(string file) => File.ReadAllText(Full(Folder + "/" + file)).Replace("m_Name: From", "m_Name: To");
            Assert.That(Text("To.anim"), Is.EqualTo(Text("From.anim")), "The files differ only in the name.");
            Ok("create_animation_clip", new { path = Folder + "/Once.anim", source = Folder + "/From.anim", loop = false, events = new object[0] }, out data);
            Assert.That(((bool)data["loop"], (int)data["events"]), Is.EqualTo((false, 0)));
        }

        [Test]
        public void Keys_after_the_first_200_are_read_with_firstKey_and_free_tangents_name_the_way_out()
        {
            var hero = Hero();
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body/Arm", typeof(Light), "m_Range"), new AnimationCurve(Enumerable.Range(0, 450).Select(i => new Keyframe(i / 449f, i)).ToArray()));
            AssetDatabase.CreateAsset(clip, Folder + "/Long.anim");
            var values = new List<float>();
            for (var first = 0; ; first += 200)
            {
                Ok("get_animation_clip", new { clip = Folder + "/Long.anim", firstKey = first }, out var data);
                var track = data["tracks"].Single();
                values.AddRange(track["keys"].Select(k => (float)k["value"]));
                Assert.That((int)track["keyCount"], Is.EqualTo(450));
                if (track["keysTruncated"] == null)
                {
                    break;
                }
            }

            Assert.That(values, Is.EqualTo(Enumerable.Range(0, 450).Select(i => (float)i)));
            Fails("get_animation_clip", new { clip = Folder + "/Long.anim", firstKey = -1 }, ToolErrorCodes.InvalidArguments, "firstKey");
            var error = Fails("create_animation_clip", new
            {
                path = Folder + "/Free.anim", target = "/Hero", tracks = new object[] { Track("Body", "Transform", "position.x", Key(0, 1, "free")) }
            }, ToolErrorCodes.InvalidArguments, "'free'");
            Assert.That(error.Hint, Does.Contain("'source' of create_animation_clip"));
            Object.DestroyImmediate(hero);
        }

        // ----- vectors: the axes go together -----

        [Test]
        public void An_axis_without_a_track_holds_its_present_value_and_the_answer_says_so()
        {
            var hero = Hero();
            var body = hero.transform.Find("Body");
            void Put()
            {
                body.localPosition = new Vector3(5, 6, 7);
                body.localScale = new Vector3(2, 3, 4);
                body.localEulerAngles = new Vector3(10, 20, 30);
            }

            void Check(string way)
            {
                Assert.That(Vector3.Distance(body.localPosition, new Vector3(2, 6, 7)), Is.LessThan(1e-3f), way + " " + body.localPosition);
                Assert.That(Vector3.Distance(body.localScale, new Vector3(2, 5, 4)), Is.LessThan(1e-3f), way + " " + body.localScale);
                Assert.That(Quaternion.Angle(body.localRotation, Quaternion.Euler(10, 20, 45)), Is.LessThan(0.1f), way + " " + body.localEulerAngles);
            }

            Put();
            var path = Folder + "/Axes.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body", "Transform", "position.x", Key(0, 1, "linear"), Key(1, 3)),
                    Track("Body", "Transform", "scale.y", Key(0, 4, "linear"), Key(1, 6)),
                    Track("Body", "Transform", "rotation.z", Key(0, 30, "linear"), Key(1, 60))
                }
            }, out var data);

            Assert.That(data["added"].Select(t => (string)t["property"]), Is.EquivalentTo(new[] { "position", "rotation", "scale" }.SelectMany(p => new[] { p + ".x", p + ".y", p + ".z" })));
            var warnings = string.Join("\n", data["warnings"].Select(w => (string)w));
            Assert.That(warnings, Does.Contain("position.y = 6, position.z = 7").And.Contain("scale.x = 2, scale.z = 4").And.Contain("rotation.x = 10, rotation.y = 20"));
            Assert.That(warnings, Does.Contain("together"));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            AnimationMode.StartAnimationMode();
            try
            {
                AnimationMode.BeginSampling();
                AnimationMode.SampleAnimationClip(hero, clip, 0.5f);
                AnimationMode.EndSampling();
                Check("animation mode");
            }
            finally
            {
                AnimationMode.StopAnimationMode();
            }

            Put();
            var animator = hero.AddComponent<Animator>();
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.runtimeAnimatorController = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPathWithClip(Folder + "/Axes.controller", clip);
            animator.Update(0);
            animator.Update(0.5f);
            Check("animator");

            Ok("update_animation_clip", new { clip = path, removeTracks = new object[] { new { path = "Body", component = "Transform", property = "position.y" } } }, out data);
            Assert.That((string)data["warnings"].Single(), Does.Contain("still animates").And.Contain("position"));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void One_axis_does_not_take_the_place_of_a_quaternion_and_three_do()
        {
            var hero = Hero();
            var path = Folder + "/Quat.anim";
            QuaternionClip(path, "m_LocalRotation.");
            var before = Files(Folder);

            var error = Fails("update_animation_clip", new
            {
                clip = path, target = "/Hero", tracks = new object[] { Track("Body", "Transform", "rotation.z", Key(0, 0), Key(1, 90)) }
            }, ToolErrorCodes.InvalidArguments, "the motion of rotation.x and rotation.y would be lost");
            Assert.That(error.Hint, Does.Contain("removeTracks"));
            Assert.That(Files(Folder), Is.EqualTo(before));

            Ok("update_animation_clip", new
            {
                clip = path, target = "/Hero",
                tracks = new object[] { Track("Body", "Transform", "rotation.z", Key(0, 0), Key(1, 90)) },
                removeTracks = new object[] { new { path = "Body", component = "Transform", property = "rotation" } }
            }, out var data);

            Assert.That(data["removed"].Count(), Is.EqualTo(4));
            Assert.That(AnimationUtility.GetCurveBindings(AssetDatabase.LoadAssetAtPath<AnimationClip>(path)).Select(b => b.propertyName),
                Is.EquivalentTo(new[] { "localEulerAnglesRaw.x", "localEulerAnglesRaw.y", "localEulerAnglesRaw.z" }));
            Object.DestroyImmediate(hero);
        }

        // Unity lists these curves as quaternions, whatever the interpolation is called.
        [TestCase("localEulerAngles.")]
        [TestCase("localEulerAnglesBaked.")]
        public void Rotation_of_an_older_interpolation_is_one_group_in_reading_writing_and_removing(string prefix)
        {
            var hero = Hero();
            var path = Folder + "/Old.anim";
            var clip = new AnimationClip();
            foreach (var axis in new[] { "x", "y", "z" })
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Transform), prefix + axis), AnimationCurve.Linear(0, 0, 1, axis == "y" ? 80 : 0));
            }

            AssetDatabase.CreateAsset(clip, path);

            Ok("get_animation_clip", new { clip = path, root = "/Hero" }, out var read);
            Assert.That(read["tracks"].Select(t => (string)t["property"]), Is.EquivalentTo(new[] { "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w" }));
            Assert.That((int)read["unboundTracks"], Is.Zero);

            Ok("update_animation_clip", new { clip = path, length = 2f }, out var data);
            Assert.That((float)data["length"], Is.EqualTo(2f).Within(1e-4f));
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            clip.SampleAnimation(hero, 0.5f);
            Assert.That(hero.transform.Find("Body").localEulerAngles.y, Is.EqualTo(40f).Within(0.2f), "The longer clip turns as before.");
            clip.SampleAnimation(hero, 1.7f);
            Assert.That(hero.transform.Find("Body").localEulerAngles.y, Is.EqualTo(80f).Within(0.2f));

            Ok("update_animation_clip", new { clip = path, removeTracks = new object[] { new { path = "Body", component = "Transform", property = "m_LocalRotation.y" } } }, out data);
            Assert.That(data["removed"].Count(), Is.EqualTo(4), "A part of a quaternion goes with the others.");
            var saved = File.ReadAllText(Full(path));
            Assert.That(saved, Does.Not.Contain("attribute: localEulerAngles").And.Not.Contain("attribute: m_LocalRotation"));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void A_track_of_a_Transform_and_of_a_RectTransform_is_the_same_track()
        {
            var canvas = new GameObject("Ui", typeof(RectTransform));
            var kid = new GameObject("Kid", typeof(RectTransform));
            kid.transform.SetParent(canvas.transform, false);
            var path = Folder + "/Ui.anim";
            object[] Move(string component, float to) => new object[] { Track("Kid", component, "position.x", Key(0, 0, "linear"), Key(1, to)) };
            Ok("create_animation_clip", new { path, target = "/Ui", tracks = Move("Transform", 1) }, out _);

            Ok("update_animation_clip", new { clip = path, target = "/Ui", tracks = Move("RectTransform", 9) }, out var data);

            Assert.That(data["changed"].Select(t => (string)t["property"]), Is.EqualTo(new[] { "position.x" }));
            Assert.That(data["added"], Is.Empty);
            Assert.That((int)data["tracks"], Is.EqualTo(3));
            AssetDatabase.LoadAssetAtPath<AnimationClip>(path).SampleAnimation(canvas, 0.5f);
            Assert.That(kid.transform.localPosition.x, Is.EqualTo(4.5f).Within(1e-3f));
            Fails("create_animation_clip", new { path = Folder + "/Twice.anim", target = "/Ui", tracks = Move("Transform", 1).Concat(Move("RectTransform", 2)) }, ToolErrorCodes.InvalidArguments, "twice");

            // Under the RectTransform, as a clip made by hand may have them: Unity does not play x and y there.
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            foreach (var property in new[] { "m_LocalPosition.x", "m_LocalPosition.z" })
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Kid", typeof(Transform), property), null);
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Kid", typeof(RectTransform), property), AnimationCurve.Linear(0, 0, 1, 1));
            }

            AssetDatabase.SaveAssetIfDirty(clip);
            Ok("get_animation_clip", new { clip = path, root = "/Ui" }, out var read);
            Assert.That((string)read["tracks"].Single(t => t["problem"] != null)["property"], Is.EqualTo("position.x"));
            Ok("update_animation_clip", new { clip = path, target = "/Ui", tracks = Move("RectTransform", 5) }, out data);
            Assert.That(AnimationUtility.GetCurveBindings(clip).Select(b => b.type), Is.EqualTo(Enumerable.Repeat(typeof(Transform), 3)));
            clip.SampleAnimation(canvas, 0.5f);
            Assert.That(Vector3.Distance(kid.transform.localPosition, new Vector3(2.5f, 0, 0.5f)), Is.LessThan(1e-3f), "The other moving axis is kept: " + kid.transform.localPosition);
            Object.DestroyImmediate(canvas);
        }

        // ----- tangents -----

        [Test]
        public void A_tangent_is_about_the_way_to_the_next_key_only_and_is_read_back_so()
        {
            var hero = Hero();
            var path = Folder + "/Mixed.anim";
            Ok("create_animation_clip", new
            {
                path,
                target = "/Hero",
                tracks = new object[]
                {
                    Track("Body/Arm", "Light", "m_Intensity", Key(0, 0, "linear"), Key(1, 10, "constant"), Key(2, 20, "linear"), Key(3, 30)),
                    Track("Body/Arm", "Light", "m_Range", Key(0, 0, "linear"), Key(3, 360)),
                    Track("Body/Arm", "Light", "m_SpotAngle", Key(0, 0, "constant"), Key(1, 10, "auto"), Key(2, 40, "linear"), Key(3, 10, "constant"))
                }
            }, out _);

            void Check(string file)
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(file);
                var curve = Curve(clip, "Body/Arm", typeof(Light), "m_Intensity");
                Assert.That(curve.Evaluate(0.5f), Is.EqualTo(5f).Within(1e-3f), "The step of the second key does not reach back to the segment before it.");
                Assert.That(curve.Evaluate(1.5f), Is.EqualTo(10f).Within(1e-3f));
                Assert.That(curve.Evaluate(2.5f), Is.EqualTo(25f).Within(1e-3f));
                var spin = Curve(clip, "Body/Arm", typeof(Light), "m_Range");
                Assert.That(spin.Evaluate(0.3f), Is.EqualTo(36f).Within(1e-2f), "A last key without a tangent does not bend the line.");
                Assert.That(spin.Evaluate(2.7f), Is.EqualTo(324f).Within(1e-2f));
                var third = Curve(clip, "Body/Arm", typeof(Light), "m_SpotAngle");
                Assert.That(third.Evaluate(0.9f), Is.EqualTo(0f).Within(1e-3f));
                Assert.That(third.Evaluate(1.5f), Is.GreaterThan(10f).And.LessThan(40f));
                Assert.That(third.Evaluate(2.5f), Is.EqualTo(25f).Within(1e-3f));
            }

            Check(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            Ok("get_animation_clip", new { clip = path }, out var read);
            Assert.That(Track(read, "m_Intensity")["keys"].Select(k => (string)k["tangent"]), Is.EqualTo(new[] { "linear", "constant", "linear", "auto" }));
            Assert.That(Track(read, "m_Range")["keys"].Select(k => (string)k["tangent"]), Is.EqualTo(new[] { "linear", "auto" }));
            Assert.That(Track(read, "m_SpotAngle")["keys"].Select(k => (string)k["tangent"]), Is.EqualTo(new[] { "constant", "auto", "linear", "constant" }));
            Ok("create_animation_clip", new
            {
                path = Folder + "/MixedCopy.anim", target = "/Hero",
                tracks = read["tracks"].Select(t => new { path = (string)t["path"], component = (string)t["component"], property = (string)t["property"], keys = t["keys"] }).ToArray()
            }, out _);
            Check(Folder + "/MixedCopy.anim");
            Ok("get_animation_clip", new { clip = Folder + "/MixedCopy.anim" }, out var copy);
            Assert.That(copy["tracks"].ToString(), Is.EqualTo(read["tracks"].ToString()));
            Object.DestroyImmediate(hero);
        }

        // ----- events -----

        [Test]
        public void Events_with_assets_several_values_and_options_come_back_and_go_in_again_without_a_loss()
        {
            var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(SpriteTexture("Mark"));
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(Folder + "/Mark.png");
            var path = Folder + "/Events.anim";
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
            AnimationUtility.SetAnimationEvents(clip, new[]
            {
                new AnimationEvent { time = 0.1f, functionName = "Show", objectReferenceParameter = sprite },
                new AnimationEvent { time = 0.2f, functionName = "Paint", objectReferenceParameter = texture },
                new AnimationEvent { time = 0.3f, functionName = "Text", stringParameter = Folder + "/Mark.png" },
                new AnimationEvent { time = 0.4f, functionName = "All", stringParameter = "a", intParameter = 3, floatParameter = 0.5f, objectReferenceParameter = sprite, messageOptions = SendMessageOptions.DontRequireReceiver },
                new AnimationEvent { time = 1f / 3, functionName = "Float", floatParameter = 0.123456f },
                new AnimationEvent { time = 0.5f, functionName = "Int", intParameter = 4 },
                new AnimationEvent { time = 0.6f, functionName = "None" }
            });
            AssetDatabase.CreateAsset(clip, path);
            string State() => string.Join("\n", AnimationUtility.GetAnimationEvents(AssetDatabase.LoadAssetAtPath<AnimationClip>(path))
                .Select(e => $"{e.time:R} {e.functionName} '{e.stringParameter}' {e.intParameter} {e.floatParameter:R} {(e.objectReferenceParameter == null ? "-" : e.objectReferenceParameter.GetType().Name)} {e.messageOptions}"));
            var before = State();

            Ok("get_animation_clip", new { clip = path }, out var read);
            JToken Argument(string function) => read["events"].Single(e => (string)e["function"] == function)["argument"];
            Assert.That((string)Argument("Show")["object"], Is.EqualTo(Folder + "/Mark.png#Mark"));
            Assert.That(Argument("Text").Type, Is.EqualTo(JTokenType.String), "A text that looks like a path is still a text.");
            Assert.That(((string)Argument("All")["string"], (int)Argument("All")["int"], (float)Argument("All")["float"]), Is.EqualTo(("a", 3, 0.5f)));
            Assert.That((bool)read["events"].Single(e => (string)e["function"] == "All")["optional"], Is.True);

            Ok("update_animation_clip", new { clip = path, events = read["events"] }, out _);
            Assert.That(State(), Is.EqualTo(before), "What was read goes back as it was.");

            Ok("create_animation_clip", new { path = Folder + "/New.anim", length = 1f, events = read["events"] }, out _);
            Ok("get_animation_clip", new { clip = Folder + "/New.anim" }, out var copy);
            Assert.That(copy["events"].ToString(), Is.EqualTo(read["events"].ToString()), "In a new clip they are the same too.");
            var made = AnimationUtility.GetAnimationEvents(AssetDatabase.LoadAssetAtPath<AnimationClip>(Folder + "/New.anim"));
            Assert.That(made.Single(e => e.functionName == "Show").objectReferenceParameter, Is.SameAs(sprite));
            Assert.That(made.Single(e => e.functionName == "Paint").objectReferenceParameter, Is.SameAs(texture));

            object[] One(object argument) => new object[] { new { time = 0.5f, function = "Hit", argument } };
            Fails("update_animation_clip", new { clip = path, events = One(new { sound = "x" }) }, ToolErrorCodes.InvalidArguments, "events[0].argument.sound");
            Fails("update_animation_clip", new { clip = path, events = One(new { @object = Folder + "/Nothing.png" }) }, ToolErrorCodes.ObjectNotFound, "events[0].argument.object");
            Fails("update_animation_clip", new { clip = path, events = One(new[] { 1 }) }, ToolErrorCodes.InvalidArguments, "must be a string, a number");
            Assert.That(State(), Is.EqualTo(before));
        }

        [Test]
        public void An_event_after_the_last_key_keeps_the_clip_long_and_the_answer_says_so()
        {
            var hero = Hero();
            var path = Folder + "/Shorter.anim";
            Ok("create_animation_clip", new
            {
                path, target = "/Hero",
                tracks = new object[] { Track("Body/Arm", "Light", "m_Intensity", Key(0, 0), Key(2, 1)) },
                events = new object[] { new { time = 0.5f, function = "Early" }, new { time = 1.5f, function = "Late" } }
            }, out _);

            Ok("update_animation_clip", new { clip = path, target = "/Hero", tracks = new object[] { Track("Body/Arm", "Light", "m_Intensity", Key(0, 0), Key(1, 1)) } }, out var data);

            var animator = hero.AddComponent<Animator>();
            animator.runtimeAnimatorController = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPathWithClip(Folder + "/Late.controller", AssetDatabase.LoadAssetAtPath<AnimationClip>(path));
            animator.Update(0);
            Assert.That((float)data["length"], Is.EqualTo(1.5f).Within(1e-4f), "Unity counts the events, so the clip is not shorter at all.");
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).length, Is.EqualTo(1.5f).Within(1e-4f), "The event is inside of it and fires.");
            Assert.That((string)data["warnings"].Single(), Does.Contain("'Late' at 1.5 s").And.Contain("1.5 s long"));
            Ok("update_animation_clip", new { clip = path, events = new object[] { new { time = 0.5f, function = "Early" } } }, out data);
            Assert.That((float)data["length"], Is.EqualTo(1.5f).Within(1e-4f), "The track was held up to the end.");
            Object.DestroyImmediate(hero);
        }

        // ----- names and bindings -----

        [TestCase(" Body ")]
        [TestCase("Left/Right")]
        [TestCase("/Body")]
        public void A_name_with_a_slash_or_a_space_at_an_end_is_found(string name)
        {
            var hero = Hero();
            hero.transform.Find("Body").name = name;
            var path = Folder + "/Names.anim";

            Ok("create_animation_clip", new
            {
                path, target = "/Hero",
                tracks = new object[] { Track(name, "Transform", "position.x", Key(0, 1, "linear"), Key(1, 3)), Track(name + "/Arm", "Light", "m_Intensity", Key(0, 1, "linear"), Key(1, 3)) }
            }, out _);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            var animator = hero.AddComponent<Animator>();
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.runtimeAnimatorController = UnityEditor.Animations.AnimatorController.CreateAnimatorControllerAtPathWithClip(Folder + "/Names.controller", clip);
            animator.Update(0);
            animator.Update(0.5f);
            Assert.That(hero.transform.GetChild(0).localPosition.x, Is.EqualTo(2f).Within(1e-3f));
            Assert.That(hero.GetComponentInChildren<Light>().intensity, Is.EqualTo(2f).Within(1e-3f));
            Ok("get_animation_clip", new { clip = path, root = "/Hero" }, out var data);
            Assert.That((int)data["unboundTracks"], Is.Zero);
            Ok("update_animation_clip", new { clip = path, removeTracks = new object[] { new { path = name, component = "Transform" } } }, out data);
            Assert.That(data["removed"].Count(), Is.EqualTo(3));
            Object.DestroyImmediate(hero);
        }

        [Test]
        public void Tracks_of_an_Animator_are_not_called_broken()
        {
            var hero = Hero();
            var clip = new AnimationClip();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), "Spine Front-Back"), AnimationCurve.Linear(0, 0, 1, 1));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Gone", typeof(Transform), "m_LocalPosition.x"), AnimationCurve.Linear(0, 0, 1, 1));
            Assert.That(clip.isHumanMotion, Is.True, "The clip moves a muscle.");
            AssetDatabase.CreateAsset(clip, Folder + "/Human.anim");

            Ok("get_animation_clip", new { clip = Folder + "/Human.anim", root = "/Hero" }, out var data);

            Assert.That((int)data["unboundTracks"], Is.Zero);
            Assert.That(data["tracks"].All(t => t["problem"] == null), Is.True);
            Assert.That((string)data["note"], Does.Contain("2 tracks").And.Contain("not checked"));
            Object.DestroyImmediate(hero);
        }

        // ----- changes that the user has not saved -----

        [Test]
        public void Unsaved_work_of_the_user_is_saved_before_a_change_and_stops_it_when_it_cannot_be()
        {
            var path = Folder + "/Mine.anim";
            Ok("create_animation_clip", new { path, length = 1f, events = new object[] { new { time = 0.5f, function = "One" } } }, out _);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            clip.frameRate = 12;
            EditorUtility.SetDirty(clip);
            var before = Files(Folder);
            RefusedSave.Path = path;
            RefusedSave.Allowed = 0;

            var error = Fails("update_animation_clip", new { clip = path, loop = true }, ToolErrorCodes.WrongEditorState, "did not save them");

            Assert.That(error.Message, Does.Contain(path).And.Contain("nothing was changed"));
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That((clip.frameRate, EditorUtility.IsDirty(clip), clip.isLooping), Is.EqualTo((12f, true, false)), "The work of the user is still there, unsaved.");
            Assert.That(Files(Folder), Is.EqualTo(before));
            RefusedSave.Path = null;

            var id = Ok("update_animation_clip", new { clip = path, loop = true }, out _);
            Revert(id);
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Assert.That((clip.frameRate, clip.isLooping), Is.EqualTo((12f, false)), "The undo takes away only what the tool did.");
        }

        // ----- helpers -----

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

        private static object Track(string path, string component, string property, params object[] keys)
        {
            return new { path, component, property, keys };
        }

        private static object Key(float time, object value, string tangent = null)
        {
            return tangent == null ? (object)new { time, value } : new { time, value, tangent };
        }

        private static JToken Track(JToken clip, string property, string path = null)
        {
            return clip["tracks"].First(t => (string)t["property"] == property && (path == null || (string)t["path"] == path));
        }

        private static AnimationCurve Curve(AnimationClip clip, string path, Type type, string property)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, type, property));
            Assert.That(curve, Is.Not.Null, $"{path} {type.Name} {property}");
            return curve;
        }

        private static void QuaternionClip(string path, string prefix)
        {
            var clip = new AnimationClip();
            foreach (var axis in new[] { "x", "y", "z", "w" })
            {
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(Transform), prefix + axis), AnimationCurve.Linear(0, axis == "w" ? 1 : 0, 1, 0.5f));
            }

            AssetDatabase.CreateAsset(clip, path);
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

        private static string ProjectRoot()
        {
            return Path.GetDirectoryName(Application.dataPath);
        }

        private static string Full(string path)
        {
            return Path.Combine(ProjectRoot(), path);
        }

        private static List<string> Files(string folder)
        {
            return Directory.GetFiles(Full(folder), "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p.Substring(Full(folder).Length) + " = " + Convert.ToBase64String(File.ReadAllBytes(p))).ToList();
        }

        private static string SpriteTexture(string name)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(4, 4);
            File.WriteAllBytes(Full(path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return path;
        }

#pragma warning disable CS0618 // The sprite editor package, which replaces it, is not in this project.
        private static string SpriteSheet(string name, int count)
        {
            var path = $"{Folder}/{name}.png";
            var texture = new Texture2D(4 * count, 4);
            File.WriteAllBytes(Full(path), texture.EncodeToPNG());
            Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Multiple;
            importer.spritesheet = Enumerable.Range(0, count)
                .Select(i => new SpriteMetaData { name = $"{name}_{i}", rect = new Rect(4 * i, 0, 4, 4), pivot = new Vector2(0.5f, 0.5f), alignment = (int)SpriteAlignment.Center })
                .ToArray();
            importer.SaveAndReimport();
            return path;
        }
#pragma warning restore CS0618

        // A model file with one clip: an empty node that moves along X in one second.
        private static string Model(string name)
        {
            var path = $"{Folder}/{name}.fbx";
            const string Fbx = @"; FBX 7.4.0 project file
FBXHeaderExtension:  {
	FBXHeaderVersion: 1003
	FBXVersion: 7400
}
GlobalSettings:  {
	Version: 1000
	Properties70:  {
		P: ""UpAxis"", ""int"", ""Integer"", """",1
		P: ""UpAxisSign"", ""int"", ""Integer"", """",1
		P: ""FrontAxis"", ""int"", ""Integer"", """",2
		P: ""FrontAxisSign"", ""int"", ""Integer"", """",1
		P: ""CoordAxis"", ""int"", ""Integer"", """",0
		P: ""CoordAxisSign"", ""int"", ""Integer"", """",1
		P: ""UnitScaleFactor"", ""double"", ""Number"", """",1
		P: ""TimeMode"", ""enum"", """", """",6
	}
}
Definitions:  {
	Version: 100
	Count: 6
	ObjectType: ""Model"" {
		Count: 1
	}
	ObjectType: ""AnimationStack"" {
		Count: 1
	}
	ObjectType: ""AnimationLayer"" {
		Count: 1
	}
	ObjectType: ""AnimationCurveNode"" {
		Count: 1
	}
	ObjectType: ""AnimationCurve"" {
		Count: 1
	}
}
Objects:  {
	Model: 1000, ""Model::Hero"", ""Null"" {
		Version: 232
		Properties70:  {
			P: ""Lcl Translation"", ""Lcl Translation"", """", ""A"",0,0,0
		}
		Shading: T
		Culling: ""CullingOff""
	}
	AnimationStack: 2000, ""AnimStack::Take 001"", """" {
		Properties70:  {
			P: ""LocalStart"", ""KTime"", ""Time"", """",0
			P: ""LocalStop"", ""KTime"", ""Time"", """",46186158000
			P: ""ReferenceStart"", ""KTime"", ""Time"", """",0
			P: ""ReferenceStop"", ""KTime"", ""Time"", """",46186158000
		}
	}
	AnimationLayer: 2001, ""AnimLayer::BaseLayer"", """" {
	}
	AnimationCurveNode: 2002, ""AnimCurveNode::T"", """" {
		Properties70:  {
			P: ""d|X"", ""Number"", """", ""A"",0
			P: ""d|Y"", ""Number"", """", ""A"",0
			P: ""d|Z"", ""Number"", """", ""A"",0
		}
	}
	AnimationCurve: 2003, ""AnimCurve::"", """" {
		Default: 0
		KeyVer: 4008
		KeyTime: *2 {
			a: 0,46186158000
		}
		KeyValueFloat: *2 {
			a: 0,100
		}
		KeyAttrFlags: *1 {
			a: 24836
		}
		KeyAttrDataFloat: *4 {
			a: 0,0,218434821,0
		}
		KeyAttrRefCount: *1 {
			a: 2
		}
	}
}
Connections:  {
	C: ""OO"",1000,0
	C: ""OO"",2001,2000
	C: ""OO"",2002,2001
	C: ""OP"",2002,1000,""Lcl Translation""
	C: ""OP"",2003,2002,""d|X""
}
";
            File.WriteAllText(Full(path), Fbx);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            Assert.That(AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().Count(c => !c.name.StartsWith("__preview__", StringComparison.Ordinal)), Is.EqualTo(1),
                "The test model must have one clip.");
            return path;
        }
    }
}
