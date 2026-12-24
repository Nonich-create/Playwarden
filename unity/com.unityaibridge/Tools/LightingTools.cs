#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public enum LightKind
    {
        Directional,
        Point,
        Spot,

        /// <summary>A rectangle; it lights only when it is baked.</summary>
        Area,

        /// <summary>Lights the whole 2D scene equally; only for the 2D renderer.</summary>
        Global
    }

    public enum LightShadowKind
    {
        None,
        Hard,
        Soft
    }

    public enum LightBakeMode
    {
        /// <summary>Lights at run time, nothing is baked.</summary>
        Realtime,

        Mixed,

        /// <summary>Lights only through baked light.</summary>
        Baked
    }

    public sealed class LightResult
    {
        public ObjectRef Object { get; set; } = new ObjectRef();

        public string? Path { get; set; }

        public bool Created { get; set; }

        /// <summary>Light, or Light2D with the 2D renderer of URP.</summary>
        public string Component { get; set; } = "";

        public string Type { get; set; } = "";

        public Color Color { get; set; }

        public float Intensity { get; set; }

        public float? Range { get; set; }

        public float? SpotAngle { get; set; }

        public string Shadows { get; set; } = "";

        public string? Mode { get; set; }

        public List<string>? Warnings { get; set; }
    }

    public sealed class AmbientSpec
    {
        [ToolParam("Skybox (from the skybox), Flat (one colour), Trilight (sky, equator and ground colours). With 'color' only it is Flat, with the three colours Trilight.")]
        public AmbientMode? Mode { get; set; }

        [ToolParam("The flat colour, \"#336699\" or {r, g, b, a} from 0 to 1.")]
        public JToken? Color { get; set; }

        [ToolParam("The colour of the sky for Trilight.")]
        public JToken? SkyColor { get; set; }

        [ToolParam("The colour of the horizon for Trilight.")]
        public JToken? EquatorColor { get; set; }

        [ToolParam("The colour of the ground for Trilight.")]
        public JToken? GroundColor { get; set; }

        [ToolParam("How strong the skybox lights, from 0 to 8.")]
        public float? Intensity { get; set; }
    }

    public sealed class FogSpec
    {
        [ToolParam("Switches the fog on or off. Default: on when anything else is given.")]
        public bool? Enabled { get; set; }

        [ToolParam("The colour of the fog, \"#B0B8C0\" or {r, g, b, a} from 0 to 1.")]
        public JToken? Color { get; set; }

        [ToolParam("Linear (with start and end), Exponential or ExponentialSquared (with density).")]
        public FogMode? Mode { get; set; }

        [ToolParam("For Exponential and ExponentialSquared; 0.01 is thin, 0.1 is thick.")]
        public float? Density { get; set; }

        [ToolParam("For Linear: the distance where the fog starts.")]
        public float? Start { get; set; }

        [ToolParam("For Linear: the distance where the fog hides everything.")]
        public float? End { get; set; }
    }

    public sealed class AmbientInfo
    {
        public AmbientMode Mode { get; set; }

        public Color Color { get; set; }

        public Color SkyColor { get; set; }

        public Color EquatorColor { get; set; }

        public Color GroundColor { get; set; }

        public float Intensity { get; set; }
    }

    public sealed class FogInfo
    {
        public bool Enabled { get; set; }

        public Color Color { get; set; }

        public FogMode Mode { get; set; }

        public float Density { get; set; }

        public float Start { get; set; }

        public float End { get; set; }
    }

    public sealed class EnvironmentResult
    {
        /// <summary>The scene whose settings these are: the active one.</summary>
        public string Scene { get; set; } = "";

        public string? Skybox { get; set; }

        public AmbientInfo Ambient { get; set; } = new AmbientInfo();

        public FogInfo Fog { get; set; } = new FogInfo();

        public ObjectRef? Sun { get; set; }

        /// <summary>What this call has changed: skybox, ambient, fog, sun.</summary>
        public List<string> Changed { get; set; } = new List<string>();

        public List<string>? Warnings { get; set; }
    }

    public sealed class BakeResult
    {
        public string Scene { get; set; } = "";

        /// <summary>The asset with the baked data, next to the scene.</summary>
        public string? LightingData { get; set; }

        public int Lightmaps { get; set; }

        public double Seconds { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Lights, the environment of a scene and baked light.</summary>
    public static class LightingTools
    {
        private const string Category = "Rendering";

        // As a new Spot light of Unity.
        private const float DefaultSpotAngle = 30;

        // An angle of a 2D light from which on it lights all around.
        private const float FullCircle = 359.5f;

        private static readonly TimeSpan BakeTimeout = TimeSpan.FromMinutes(60);

        /// <summary>Starts the bake; a test replaces it to see what the tool does when Unity refuses.</summary>
        internal static Func<bool> StartBake { get; set; } = () => Lightmapping.BakeAsync();

        [BridgeTool(
            "set_light",
            "Changes a light, or makes a new one when 'target' is left out: Directional, Point, Spot or Area for a 3D scene, and Point or Global with the 2D renderer of URP, "
            + "which lights sprites with Light2D and not with Light. Gives what the light is now. What is left out stays as it is.",
            Category = Category, SupportsDryRun = true)]
        public static LightResult SetLight(
            ToolContext context,
            [ToolParam("Id or scene path of the object with the light, or of the light. An object without one gets one. Default: a new object is made.")] string? target = null,
            [ToolParam("The name of a new object. Default: such as Point Light.")] string? name = null,
            [ToolParam("Directional, Point, Spot, Area (3D) or Global (2D). Default: Point for a new light. With the 2D renderer Directional is Global and Spot is a Point light with an angle.")] LightKind? type = null,
            [ToolParam("The colour, \"#FFE0B0\" or {r, g, b, a} from 0 to 1.")] JToken? color = null,
            [ToolParam("How bright, 0 or more.")] float? intensity = null,
            [ToolParam("How far a Point or Spot light reaches, above 0; with 2D the outer radius.")] float? range = null,
            [ToolParam("The angle of a Spot light, degrees from 1 to 179. Default for a light that becomes a Spot light: 30.")] float? spotAngle = null,
            [ToolParam("None, Hard or Soft. With 2D shadows need ShadowCaster2D on the objects.")] LightShadowKind? shadows = null,
            [ToolParam("Realtime, Mixed or Baked; bake_lighting makes the baked light. Not for 2D lights.")] LightBakeMode? mode = null,
            [ToolParam("World position of a new object, or a new one for an old one. Default for a new one: 0, 3, 0.")] Vector3? position = null,
            [ToolParam("World rotation in Euler angles of a new object, or a new one for an old one. Default for a new Directional light 50, -30, 0 and for a Spot light 90, 0, 0.")] Vector3? rotation = null)
        {
            var parsedColor = color != null && color.Type != JTokenType.Null ? ViewTarget.Color("color", color) : (Color?)null;
            Require(intensity == null || (intensity >= 0 && !float.IsNaN(intensity.Value) && !float.IsInfinity(intensity.Value)), "'intensity' must be 0 or more.");
            Require(range == null || (range > 0 && !float.IsInfinity(range.Value)), "'range' must be above 0.");
            Require(spotAngle == null || (spotAngle >= 1 && spotAngle <= 179), "'spotAngle' must be from 1 to 179.");

            var go = ViewTarget.Existing(context, target);
            var pipeline = PipelineInfo.Current();
            var light3D = go != null && go.TryGetComponent<Light>(out var found3D) ? found3D : null;
            var light2D = go != null ? Light2DAccess.On(go) : null;
            var warnings = new List<string>();

            // Which kind of light: that of the object when it has one, otherwise that of the project.
            var is2D = light2D != null && (light3D == null || pipeline.Is2D) || (light2D == null && light3D == null && pipeline.Is2D && Light2DAccess.Available);
            if (is2D && !Light2DAccess.Available)
            {
                is2D = false;
            }

            if (is2D && type == LightKind.Area)
            {
                throw Invalid("The 2D renderer has no Area light.", "Use Point or Global; a sprite light has its own shape only through the Light2D component in the Inspector.");
            }

            if (!is2D && type == LightKind.Global)
            {
                throw Invalid("A Global light is only for the 2D renderer of URP.", "Use Directional for a light that lights everything.");
            }

            if (light3D != null && light2D == null && pipeline.Is2D)
            {
                warnings.Add("This object has a Light, which the 2D renderer of the project does not use. Sprites are lit by Light2D: call set_light without 'target' to make one.");
            }

            var current = is2D ? KindOf2D(light2D) : light3D != null ? KindOf(light3D.type) : (LightKind?)null;
            var effective = type ?? current ?? LightKind.Point;
            if (is2D)
            {
                effective = effective == LightKind.Directional ? LightKind.Global : effective;
            }

            if (mode != null && is2D)
            {
                warnings.Add("'mode' is ignored: a 2D light is always lit at run time.");
            }

            var hasRange = effective == LightKind.Point || effective == LightKind.Spot;
            if (range != null && !hasRange)
            {
                warnings.Add($"'range' is ignored: a {effective} light has none.");
            }

            if (spotAngle != null && effective != LightKind.Spot)
            {
                warnings.Add($"'spotAngle' is ignored: a {effective} light is not a Spot light.");
            }

            var created = go == null;
            if (created)
            {
                var defaultName = is2D ? effective == LightKind.Global ? "Global Light 2D" : "Point Light 2D" : effective + " Light";
                var defaultRotation = !is2D && effective == LightKind.Directional ? new Vector3(50, -30, 0)
                    : !is2D && effective == LightKind.Spot ? new Vector3(90, 0, 0) : (Vector3?)null;
                go = ViewTarget.Create(name ?? defaultName, position ?? (is2D ? Vector3.zero : new Vector3(0, 3, 0)), rotation ?? defaultRotation);
            }
            else if (name != null)
            {
                Undo.RecordObject(go!, "Rename");
                go!.name = name;
            }

            if (!created && (position != null || rotation != null))
            {
                Undo.RecordObject(go!.transform, "Move light");
                go.transform.position = position ?? go.transform.position;
                go.transform.eulerAngles = rotation ?? go.transform.eulerAngles;
            }

            ToolLog.Trace($"set_light: {(created ? "new " : "")}{(is2D ? "Light2D" : "Light")} {effective} on '{go!.name}' in the {pipeline.Label}.");
            LightResult result;
            if (is2D)
            {
                Component light;
                if (light2D != null)
                {
                    light = light2D;
                    Undo.RecordObject(light, "Set light");
                }
                else
                {
                    light = ComponentAccess.Add(context, go, Light2DAccess.Type);
                }

                Apply2D(light, effective, parsedColor, intensity, range, spotAngle, shadows, warnings);
                Light2DAccess.Refresh(light);
                result = Describe2D(light);
            }
            else
            {
                Light light;
                if (light3D != null)
                {
                    light = light3D;
                    Undo.RecordObject(light, "Set light");
                }
                else
                {
                    light = (Light)ComponentAccess.Add(context, go, typeof(Light));
                }

                Apply3D(light, type, created, parsedColor, intensity, range, spotAngle, shadows, mode, warnings);
                result = Describe3D(light);
            }

            SceneAccess.MarkDirty(go);
            result.Object = new ObjectRef { Id = context.Objects.GetId(go), Name = go.name };
            result.Path = ScenePaths.Of(go.transform);
            result.Created = created;
            result.Warnings = warnings.Count > 0 ? warnings : null;
            return result;
        }

        [BridgeTool(
            "set_environment",
            "Changes the skybox, the ambient light, the fog and the sun of the active scene (its Lighting settings). What is left out stays as it is. "
            + "Gives the settings as they are now. They belong to the scene, so they are saved with it; in Play Mode they cannot be changed.",
            Category = Category, Modes = ToolModes.Edit, SupportsDryRun = true)]
        public static EnvironmentResult SetEnvironment(
            ToolContext context,
            [ToolParam("The path or guid of a material with a skybox shader (such as Skybox/Procedural), not the name of the shader; \"none\" removes the skybox.")] string? skybox = null,
            [ToolParam("The ambient light.")] AmbientSpec? ambient = null,
            [ToolParam("The fog.")] FogSpec? fog = null,
            [ToolParam("Id or scene path of the Directional light of the active scene that makes the sun of the skybox; \"none\" leaves it to Unity.")] string? sun = null)
        {
            var warnings = new List<string>();
            Material? skyMaterial = null;
            var clearSky = string.Equals(skybox, "none", StringComparison.OrdinalIgnoreCase);
            if (skybox != null && !clearSky)
            {
                skyMaterial = context.Objects.Resolve<Material>(skybox);
                if (skyMaterial.shader.name.IndexOf("skybox", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    warnings.Add($"The shader '{skyMaterial.shader.name}' of '{skybox}' is not a skybox shader; the sky may be drawn wrongly.");
                }
            }

            var clearSun = string.Equals(sun, "none", StringComparison.OrdinalIgnoreCase);
            Light? sunLight = null;
            if (sun != null && !clearSun)
            {
                var found = context.Objects.Resolve<Object>(sun);
                // Not "??": Unity gives a placeholder for a missing component, which is not null for C#.
                sunLight = found as Light;
                if (sunLight == null && found is GameObject sunObject && sunObject.TryGetComponent<Light>(out var own))
                {
                    sunLight = own;
                }

                if (sunLight == null)
                {
                    throw Invalid($"'{sun}' has no Light.", "Give an object with a Directional light.");
                }

                var active = SceneManager.GetActiveScene();
                if (EditorUtility.IsPersistent(sunLight) || sunLight.gameObject.scene != active)
                {
                    throw Invalid(
                        $"'{sun}' is not a light of the active scene '{SceneAccess.NameOf(active)}': the settings of a scene refer only to its own objects.",
                        "Give a Directional light of the active scene, or make its scene the active one.");
                }

                if (sunLight.type != LightType.Directional)
                {
                    warnings.Add($"'{sun}' is a {sunLight.type} light; the sun is normally a Directional one.");
                }
            }

            var plan = new EnvironmentPlan(ambient, fog);
            var scene = SceneManager.GetActiveScene();
            var settings = RenderSettingsObject();
            Undo.RecordObject(settings, "Set environment");
            var changed = new List<string>();
            if (skybox != null)
            {
                RenderSettings.skybox = skyMaterial;
                changed.Add("skybox");
            }

            if (ambient != null)
            {
                plan.ApplyAmbient();
                changed.Add("ambient");
            }

            if (fog != null)
            {
                plan.ApplyFog();
                changed.Add("fog");
            }

            if (sun != null)
            {
                RenderSettings.sun = sunLight;
                changed.Add("sun");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            ToolLog.Trace($"set_environment: {string.Join(", ", changed)} in '{SceneAccess.NameOf(scene)}'.");
            return new EnvironmentResult
            {
                Scene = SceneAccess.NameOf(scene),
                Skybox = RenderSettings.skybox != null ? AssetDatabase.GetAssetPath(RenderSettings.skybox) is { Length: > 0 } skyPath ? skyPath : RenderSettings.skybox.name : null,
                Ambient = new AmbientInfo
                {
                    Mode = RenderSettings.ambientMode,
                    Color = RenderSettings.ambientLight,
                    SkyColor = RenderSettings.ambientSkyColor,
                    EquatorColor = RenderSettings.ambientEquatorColor,
                    GroundColor = RenderSettings.ambientGroundColor,
                    Intensity = RenderSettings.ambientIntensity
                },
                Fog = new FogInfo
                {
                    Enabled = RenderSettings.fog,
                    Color = RenderSettings.fogColor,
                    Mode = RenderSettings.fogMode,
                    Density = RenderSettings.fogDensity,
                    Start = RenderSettings.fogStartDistance,
                    End = RenderSettings.fogEndDistance
                },
                Sun = RenderSettings.sun != null ? new ObjectRef { Id = context.Objects.GetId(RenderSettings.sun.gameObject), Name = RenderSettings.sun.name } : null,
                Changed = changed,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }

        [BridgeTool(
            "bake_lighting",
            "Bakes the light of the open scene into lightmaps, next to the scene file; it can take minutes. Waits until the bake ends, and cancel_operation stops it. "
            + "The scene must be saved first (save_scene), and it must be the only open one, because Unity bakes all open scenes together. At the end the scene is saved, "
            + "because it refers to the baked data. Lights and objects must be marked for it: set_light with mode Baked or Mixed, and static objects.",
            Category = Category, Access = AccessLevel.AssetWrite, Modes = ToolModes.Edit, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult BakeLighting(ToolContext context)
        {
            ProjectActivity.RequireFree("The light cannot be baked now");
            if (Lightmapping.isRunning)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState, "A bake is already running (the user may have started it in the Lighting window).", "Wait until it ends, then repeat the call.");
            }

            var scene = SceneManager.GetActiveScene();
            var loaded = SceneAccess.Loaded().ToList();
            if (loaded.Count > 1)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"{loaded.Count} scenes are open: {SceneAccess.NamesWithPaths(loaded)}. Unity bakes the open scenes together and changes each of them, and this tool bakes one scene. Nothing was changed.",
                    "Close the other scenes with close_scene, then repeat the call; or bake them together in the Lighting window.");
            }

            if (scene.path.Length > 0)
            {
                // The data goes next to the scene: in a package from another place that would be outside the project.
                AssetPaths.RequireInProject(scene.path, scene.path);
            }

            var unsaved = loaded.Where(s => s.isDirty || s.path.Length == 0).ToList();
            if (unsaved.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCodes.SceneDirty,
                    $"The baked data is kept next to the scene file, so the scenes must be saved first. Not saved: {SceneAccess.NamesWithPaths(unsaved)}. Nothing was changed.",
                    "Call save_scene, then repeat the call.");
            }

            var folder = Path.ChangeExtension(scene.path, null);
            var hadFolder = AssetDatabase.IsValidFolder(folder);
            var lightingBefore = Lightmapping.lightingDataAsset != null ? AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset) : "";
            // The bake changes the scene, and the call saves it.
            context.Demand(AccessLevel.SceneWrite);
            context.Files.Backup(scene.path);
            if (hadFolder)
            {
                context.Files.Backup(folder);
            }
            else
            {
                context.Files.RegisterCreated(folder);
            }

            var existing = FilesIn(folder);
            LightBakeWatcher.Forget();
            if (!StartBake())
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity did not start the bake of '{SceneAccess.NameOf(scene)}'.",
                    "The reason is in the Unity console (get_console_logs). A scene without anything to bake still bakes, so look for a message about the lighting settings or the lightmapper.");
            }

            ToolLog.Trace($"bake_lighting: the bake of '{scene.path}' starts; data before: '{lightingBefore}'.");
            return ToolResult.CompleteWhen<LightBakeCompletion>(
                new { scene = scene.path, startedAt = DateTime.UtcNow.Ticks, existing }, BakeTimeout);
        }

        /// <summary>The assets in a folder, with the folder itself; none for a folder that is not there.</summary>
        internal static string[] FilesIn(string folder)
        {
            return AssetDatabase.IsValidFolder(folder)
                ? AssetDatabase.FindAssets("", new[] { folder }).Select(AssetDatabase.GUIDToAssetPath).Distinct().ToArray()
                : Array.Empty<string>();
        }

        private static ToolException Invalid(string message, string? hint = null)
        {
            return new ToolException(ToolErrorCodes.InvalidArguments, message + " Nothing was changed.", hint);
        }

        private static void Require(bool ok, string message)
        {
            if (!ok)
            {
                throw Invalid(message);
            }
        }

        private static LightKind KindOf(LightType type)
        {
            return type switch
            {
                LightType.Directional => LightKind.Directional,
                LightType.Spot => LightKind.Spot,
                LightType.Rectangle => LightKind.Area,
                LightType.Disc => LightKind.Area,
                _ => LightKind.Point
            };
        }

        private static LightKind? KindOf2D(Component? light)
        {
            return light == null ? (LightKind?)null
                : Light2DAccess.Get<object>(light, "lightType").ToString() == "Global" ? LightKind.Global
                : IsSpot2D(light) ? LightKind.Spot : LightKind.Point;
        }

        // A Point light of the 2D renderer with an angle below a full circle.
        private static bool IsSpot2D(Component light)
        {
            return Light2DAccess.Get<float>(light, "pointLightOuterAngle") < FullCircle;
        }

        private static void Apply3D(
            Light light, LightKind? type, bool created, Color? color, float? intensity, float? range, float? spotAngle, LightShadowKind? shadows, LightBakeMode? mode, List<string> warnings)
        {
            if (type != null)
            {
                light.type = type.Value switch
                {
                    LightKind.Directional => LightType.Directional,
                    LightKind.Spot => LightType.Spot,
                    LightKind.Area => LightType.Rectangle,
                    _ => LightType.Point
                };
            }

            if (color != null)
            {
                light.color = color.Value;
            }

            if (intensity != null)
            {
                light.intensity = intensity.Value;
            }

            if (range != null && light.type != LightType.Directional)
            {
                light.range = range.Value;
            }

            if (spotAngle != null && light.type == LightType.Spot)
            {
                light.spotAngle = spotAngle.Value;
            }

            if (shadows != null)
            {
                light.shadows = shadows == LightShadowKind.None ? LightShadows.None : shadows == LightShadowKind.Hard ? LightShadows.Hard : LightShadows.Soft;
            }

            var area = light.type == LightType.Rectangle || light.type == LightType.Disc;
            if (mode != null)
            {
                light.lightmapBakeType = mode == LightBakeMode.Realtime ? LightmapBakeType.Realtime : mode == LightBakeMode.Mixed ? LightmapBakeType.Mixed : LightmapBakeType.Baked;
            }
            else if (area && created)
            {
                light.lightmapBakeType = LightmapBakeType.Baked;
            }

            if (area && light.lightmapBakeType != LightmapBakeType.Baked)
            {
                warnings.Add("An Area light lights nothing until it is baked: use mode Baked, then bake_lighting.");
            }
        }

        private static void Apply2D(
            Component light, LightKind kind, Color? color, float? intensity, float? range, float? spotAngle, LightShadowKind? shadows, List<string> warnings)
        {
            // A parametric or freeform light that the user has made keeps its shape.
            var shape = Light2DAccess.Get<object>(light, "lightType").ToString();
            if (shape != "Global" && shape != "Point" && kind != LightKind.Global)
            {
                warnings.Add($"The light has the shape '{shape}'; 'type' did not change it.");
            }
            else
            {
                Light2DAccess.Set(light, "lightType", kind == LightKind.Global ? "Global" : "Point");
            }

            if (color != null)
            {
                Light2DAccess.Set(light, "color", color.Value);
            }

            if (intensity != null)
            {
                Light2DAccess.Set(light, "intensity", intensity.Value);
            }

            if (kind != LightKind.Global)
            {
                if (range != null)
                {
                    Light2DAccess.Set(light, "pointLightOuterRadius", range.Value);
                    Light2DAccess.Set(light, "pointLightInnerRadius", Mathf.Min(Light2DAccess.Get<float>(light, "pointLightInnerRadius"), range.Value));
                }
                else if (Light2DAccess.Get<float>(light, "pointLightOuterRadius") <= 0)
                {
                    Light2DAccess.Set(light, "pointLightOuterRadius", 5f);
                }

                var angle = kind == LightKind.Spot ? spotAngle ?? (IsSpot2D(light) ? (float?)null : DefaultSpotAngle)
                    : kind == LightKind.Point && IsSpot2D(light) ? 360f : (float?)null;
                if (angle != null)
                {
                    Light2DAccess.Set(light, "pointLightOuterAngle", angle.Value);
                    Light2DAccess.Set(light, "pointLightInnerAngle", kind == LightKind.Point ? 360f : Mathf.Min(Light2DAccess.Get<float>(light, "pointLightInnerAngle"), angle.Value));
                }
            }

            if (shadows != null)
            {
                Light2DAccess.Set(light, "shadowsEnabled", shadows != LightShadowKind.None);
                if (shadows != LightShadowKind.None)
                {
                    Light2DAccess.Set(light, "shadowIntensity", 1f);
                    Light2DAccess.Set(light, "shadowSoftness", shadows == LightShadowKind.Soft ? 0.5f : 0f);
                }
            }
        }

        private static LightResult Describe3D(Light light)
        {
            var directional = light.type == LightType.Directional;
            return new LightResult
            {
                Component = "Light",
                Type = KindOf(light.type).ToString(),
                Color = light.color,
                Intensity = light.intensity,
                Range = directional ? (float?)null : light.range,
                SpotAngle = light.type == LightType.Spot ? light.spotAngle : (float?)null,
                Shadows = light.shadows.ToString(),
                Mode = light.lightmapBakeType.ToString()
            };
        }

        private static LightResult Describe2D(Component light)
        {
            var global = Light2DAccess.Get<object>(light, "lightType").ToString() == "Global";
            var spot = !global && IsSpot2D(light);
            return new LightResult
            {
                Component = "Light2D",
                Type = global ? "Global" : spot ? "Spot" : "Point",
                Color = Light2DAccess.Get<Color>(light, "color"),
                Intensity = Light2DAccess.Get<float>(light, "intensity"),
                Range = global ? (float?)null : Light2DAccess.Get<float>(light, "pointLightOuterRadius"),
                SpotAngle = spot ? Light2DAccess.Get<float>(light, "pointLightOuterAngle") : (float?)null,
                Shadows = Light2DAccess.Get<bool>(light, "shadowsEnabled") ? Light2DAccess.Get<float>(light, "shadowSoftness") > 0 ? "Soft" : "Hard" : "None"
            };
        }

        // The settings of the active scene as an object, so that Undo can follow them. Unity gives it to its own Lighting window the same way.
        internal static Object RenderSettingsObject()
        {
            var method = typeof(RenderSettings).GetMethod("GetRenderSettings", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return (Object?)method?.Invoke(null, null)
                ?? throw new ToolException(ToolErrorCodes.ToolFailed, "This version of Unity does not give the settings of the scene to Undo.", "Change them in the Lighting window.");
        }

        // Checks all values before the first of them is written.
        private sealed class EnvironmentPlan
        {
            private readonly AmbientSpec? _ambient;
            private readonly FogSpec? _fog;
            private readonly Dictionary<string, Color> _colors = new Dictionary<string, Color>();

            public EnvironmentPlan(AmbientSpec? ambient, FogSpec? fog)
            {
                _ambient = ambient;
                _fog = fog;
                if (ambient != null)
                {
                    Read("ambient.color", ambient.Color);
                    Read("ambient.skyColor", ambient.SkyColor);
                    Read("ambient.equatorColor", ambient.EquatorColor);
                    Read("ambient.groundColor", ambient.GroundColor);
                    Require(ambient.Mode != AmbientMode.Custom, "The ambient mode Custom needs a cubemap, which this tool does not set.");
                    Require(ambient.Intensity == null || (ambient.Intensity >= 0 && ambient.Intensity <= 8), "'ambient.intensity' must be from 0 to 8.");
                }

                if (fog != null)
                {
                    Read("fog.color", fog.Color);
                    Require(fog.Density == null || (fog.Density >= 0 && !float.IsNaN(fog.Density.Value)), "'fog.density' must be 0 or more.");
                    Require(fog.Start == null || fog.Start >= 0, "'fog.start' must be 0 or more.");
                    var end = fog.End ?? RenderSettings.fogEndDistance;
                    Require(end > (fog.Start ?? RenderSettings.fogStartDistance), "'fog.end' must be greater than 'fog.start'.");
                }
            }

            public void ApplyAmbient()
            {
                var a = _ambient!;
                var mode = a.Mode ?? (a.SkyColor != null || a.EquatorColor != null || a.GroundColor != null ? AmbientMode.Trilight : a.Color != null ? AmbientMode.Flat : RenderSettings.ambientMode);
                RenderSettings.ambientMode = mode;
                if (_colors.TryGetValue("ambient.color", out var flat))
                {
                    RenderSettings.ambientLight = flat;
                }

                if (_colors.TryGetValue("ambient.skyColor", out var sky))
                {
                    RenderSettings.ambientSkyColor = sky;
                }

                if (_colors.TryGetValue("ambient.equatorColor", out var equator))
                {
                    RenderSettings.ambientEquatorColor = equator;
                }

                if (_colors.TryGetValue("ambient.groundColor", out var ground))
                {
                    RenderSettings.ambientGroundColor = ground;
                }

                if (a.Intensity != null)
                {
                    RenderSettings.ambientIntensity = a.Intensity.Value;
                }
            }

            public void ApplyFog()
            {
                var f = _fog!;
                RenderSettings.fog = f.Enabled ?? true;
                if (_colors.TryGetValue("fog.color", out var color))
                {
                    RenderSettings.fogColor = color;
                }

                if (f.Mode != null)
                {
                    RenderSettings.fogMode = f.Mode.Value;
                }

                if (f.Density != null)
                {
                    RenderSettings.fogDensity = f.Density.Value;
                }

                if (f.Start != null)
                {
                    RenderSettings.fogStartDistance = f.Start.Value;
                }

                if (f.End != null)
                {
                    RenderSettings.fogEndDistance = f.End.Value;
                }
            }

            private void Read(string name, JToken? value)
            {
                if (value != null && value.Type != JTokenType.Null)
                {
                    _colors[name] = ViewTarget.Color(name, value);
                }
            }
        }
    }

    /// <summary>
    /// What Unity says about a bake. The events arrive in the editor, which a reload of the scripts empties, so they are subscribed again
    /// after each reload and the outcome is kept in the session of the editor.
    /// </summary>
    internal static class LightBakeWatcher
    {
        public const string Completed = "completed";
        public const string Cancelled = "cancelled";

        private const string Key = "UnityAiBridge.bake.outcome";

        public static string? Outcome
        {
            get
            {
                var value = SessionState.GetString(Key, "");
                return value.Length == 0 ? null : value;
            }
        }

        public static void Forget()
        {
            SessionState.EraseString(Key);
        }

        [InitializeOnLoadMethod]
        private static void Watch()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            Lightmapping.bakeCompleted -= OnCompleted;
            Lightmapping.bakeCompleted += OnCompleted;
            Lightmapping.bakeCancelled -= OnCancelled;
            Lightmapping.bakeCancelled += OnCancelled;
        }

        private static void OnCompleted()
        {
            // Unity may also call it after a cancel.
            if (Outcome == null)
            {
                SessionState.SetString(Key, Completed);
            }
        }

        private static void OnCancelled()
        {
            SessionState.SetString(Key, Cancelled);
        }
    }

    /// <summary>Waits for the end of a bake.</summary>
    internal sealed class LightBakeCompletion : IResumableCompletion
    {
        // Between the end of the bake and the event, and after a reload that swallowed the event, the lightmapper looks idle.
        private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(3);

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var outcome = LightBakeWatcher.Outcome;
            var running = Lightmapping.isRunning;
            if (outcome == null && running)
            {
                state.Remove("idleSince");
                ctx.ReportProgress(Mathf.Clamp01(Lightmapping.buildProgress), "Baking the light.");
                return false;
            }

            if (outcome == null)
            {
                var now = DateTime.UtcNow.Ticks;
                state["idleSince"] ??= now;
                if (now - (long)state["idleSince"]! < IdleLimit.Ticks)
                {
                    return false;
                }
            }

            var scenePath = (string)state["scene"]!;
            var folder = Path.ChangeExtension(scenePath, null);
            // The files that the bake has made, so that an undo of the call takes them away, also after a cancel.
            var before = new HashSet<string>(state["existing"]!.Select(f => (string)f!));
            foreach (var file in LightingTools.FilesIn(folder).Where(f => !before.Contains(f)))
            {
                ctx.Files.RegisterCreated(file);
            }

            if (outcome == LightBakeWatcher.Cancelled)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The bake of '{scenePath}' was cancelled before it ended.",
                    "Call bake_lighting again. undo_operation brings back the files of the scene from before the call.");
            }

            // By its path: the user may have opened another scene meanwhile.
            var scene = SceneManager.GetSceneByPath(scenePath);
            var data = DataOf(scene, folder);
            if (outcome == null && !WrittenSince(data, (long)state["startedAt"]!))
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The bake of '{scenePath}' ended without a result: Unity reported neither an end nor a cancel, and wrote no lighting data after the start.",
                    "Read the console with get_console_logs.");
            }

            if (!scene.isLoaded)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"The scene '{scenePath}' was closed before the bake ended, so it does not refer to the baked data.",
                    "Open it with open_scene and call bake_lighting again. undo_operation takes away the files that the bake has made.");
            }

            string? note = null;
            if (scene.isDirty)
            {
                // The scene refers to its new data. What else was changed in it during the bake cannot be told apart, so it is saved too,
                // and the undo of the call keeps a copy of the file before it brings back the old one.
                ctx.Files.KeepOnUndo(scenePath);
                if (!EditorSceneManager.SaveScene(scene))
                {
                    throw new ToolException(
                        ToolErrorCodes.ToolFailed,
                        $"The light of '{scenePath}' is baked, but Unity could not save the scene, which refers to the data.",
                        "The reason is in the Unity console (get_console_logs). Save the scene with save_scene.");
                }

                note = "The scene was saved, because it refers to the baked data. Changes made in it during the bake were saved with it; "
                       + "undo_operation keeps a copy of the scene before it brings back the one from before the call.";
            }

            var seconds = (DateTime.UtcNow.Ticks - (long)state["startedAt"]!) / (double)TimeSpan.TicksPerSecond;
            ToolLog.Trace($"bake_lighting: '{scenePath}' baked in {seconds:F1} s, outcome {outcome ?? "inferred"}, {LightmapSettings.lightmaps.Length} lightmaps.");
            result = ToolResult.Ok(new BakeResult
            {
                Scene = scenePath,
                LightingData = data.Length > 0 ? data : null,
                Lightmaps = LightmapSettings.lightmaps.Length,
                Seconds = Math.Round(seconds, 1),
                Note = note ?? (data.Length == 0 ? "The scene has nothing that is baked, so Unity made no lighting data." : null)
            });
            return true;
        }

        // Unity tells the data only of the active scene; that of another one lies in its folder.
        private static string DataOf(Scene scene, string folder)
        {
            if (scene.IsValid() && scene == SceneManager.GetActiveScene())
            {
                return Lightmapping.lightingDataAsset != null ? AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset) : "";
            }

            return LightingTools.FilesIn(folder).FirstOrDefault(f => AssetDatabase.GetMainAssetTypeAtPath(f) == typeof(LightingDataAsset)) ?? "";
        }

        // Old data is no result of this bake.
        private static bool WrittenSince(string path, long startedAt)
        {
            var full = path.Length > 0 ? AssetPaths.FullPath(path) : "";
            return full.Length > 0 && File.Exists(full) && File.GetLastWriteTimeUtc(full).Ticks >= startedAt;
        }

        public void Cancel(JObject state)
        {
            if (Lightmapping.isRunning)
            {
                Lightmapping.Cancel();
                ToolLog.Trace("bake_lighting: cancelled with Lightmapping.Cancel.");
            }
        }
    }
}
