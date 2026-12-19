using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// What the end-to-end tests need from the editor and agents do not. The fixture copies this file
/// into the test project before it starts Unity and removes it afterwards.
/// </summary>
public static class E2ETools
{
    private const string CounterKey = "UnityAiBridge.e2e.interrupted";

    // Another one after every reload.
    private static readonly string Domain = Guid.NewGuid().ToString("N");

    // In EditorPrefs, so that the settings come back also after the editor was killed.
    private const string SavedAccessKey = "UnityAiBridge.e2e.access";
    private const string SavedPlayKey = "UnityAiBridge.e2e.play";

#if UNITY_EDITOR_WIN
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
#endif

    [BridgeTool("e2e_new_scene", "Opens a new scene with a camera and a light, without saving the old one.", UsesUndo = false)]
    public static ToolResult NewScene()
    {
        EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        return ToolResult.Ok();
    }

    [BridgeTool(
        "e2e_painting",
        "Opens a new scene with a painting before the camera and the Scene window: red above, blue below, a green stripe at the left.",
        UsesUndo = false)]
    public static ToolResult Painting()
    {
        EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        Camera.main.transform.SetPositionAndRotation(new Vector3(0, 0, -10), Quaternion.identity);
        var painting = new GameObject("Painting").transform;
        Paint(painting, "Red", new Vector3(0, 1.5f, 0), new Vector3(8, 3, 1), Color.red);
        Paint(painting, "Blue", new Vector3(0, -1.5f, 0), new Vector3(8, 3, 1), Color.blue);
        Paint(painting, "Green", new Vector3(-3.5f, 0, -0.1f), new Vector3(1, 6, 1), Color.green);
        var window = SceneView.lastActiveSceneView;
        if (window == null)
        {
            throw new InvalidOperationException("There is no Scene window.");
        }

        window.in2DMode = false;
        window.LookAt(Vector3.zero, Quaternion.identity, 8, false, true);
        return ToolResult.Ok();
    }

    private static void Paint(Transform parent, string name, Vector3 position, Vector3 scale, Color color)
    {
        var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        quad.name = name;
        quad.transform.SetParent(parent, false);
        quad.transform.localPosition = position;
        quad.transform.localScale = scale;
        quad.GetComponent<Renderer>().sharedMaterial = new Material(Shader.Find("Unlit/Color")) { color = color };
    }

    [BridgeTool("e2e_keep_object", "Creates an object with a child that outlives a change of scenes, as scripts of games do.", UsesUndo = false)]
    public static ToolResult KeepObject(string name, string child)
    {
        var go = new GameObject(name);
        new GameObject(child).transform.SetParent(go.transform, false);
        UnityEngine.Object.DontDestroyOnLoad(go);
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_user_change", "Creates an object the way a user does, outside of the Undo groups of the bridge.", UsesUndo = false)]
    public static ToolResult UserChange(string name)
    {
        Undo.IncrementCurrentGroup();
        var go = new GameObject(name);
        Undo.RegisterCreatedObjectUndo(go, "Create " + name);
        Undo.IncrementCurrentGroup();
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_interrupted", "Counts its calls and is interrupted by a script reload.", UsesUndo = false)]
    public static async Task<ToolResult> Interrupted()
    {
        SessionState.SetInt(CounterKey, SessionState.GetInt(CounterKey, 0) + 1);
        EditorUtility.RequestScriptReload();
        await new TaskCompletionSource<bool>().Task;
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_state", "What the tests check in the editor.", Access = AccessLevel.ReadOnly)]
    public static ToolResult State()
    {
        return ToolResult.Ok(new
        {
            Interrupted = SessionState.GetInt(CounterKey, 0),
            Domain,
            EditorApplication.isPlaying,
            Application.runInBackground,
            UndoGroup = Undo.GetCurrentGroup(),
            Focused = UnityEditorInternal.InternalEditorUtility.isApplicationActive,
            SceneDirty = EditorSceneManager.GetActiveScene().isDirty,
            ScenePath = EditorSceneManager.GetActiveScene().path
        });
    }

    [BridgeTool("e2e_lose_focus", "Makes the desktop the active window, as if the user had turned to another program.", UsesUndo = false)]
    public static ToolResult LoseFocus()
    {
#if UNITY_EDITOR_WIN
        // The user may be in another program already. Windows lets only the active program give the focus away.
        if (UnityEditorInternal.InternalEditorUtility.isApplicationActive)
        {
            SetForegroundWindow(GetShellWindow());
        }
#endif
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_fail_after_write", "Changes the file of the open scene and fails.", UsesUndo = false)]
    public static ToolResult FailAfterWrite(ToolContext context, bool throughUnity)
    {
        var scene = EditorSceneManager.GetActiveScene();
        context.Files.Backup(scene.path);
        if (throughUnity)
        {
            new GameObject("Saved by a failed tool");
            EditorSceneManager.SaveScene(scene);
        }
        else
        {
            File.AppendAllText(scene.path, "# changed behind the back of Unity\n");
        }

        throw new InvalidOperationException("on purpose");
    }

    [BridgeTool("e2e_set_access", "Turns an access level on or off, as the user does in Preferences.", Access = AccessLevel.ReadOnly)]
    public static ToolResult SetAccess(AccessLevel level, bool enabled)
    {
        var (policy, key) = Policy();
        if (!EditorPrefs.HasKey(SavedAccessKey))
        {
            EditorPrefs.SetString(SavedAccessKey, EditorPrefs.GetString(key, ""));
        }

        policy.GetType().GetMethod("SetLevel").Invoke(policy, new object[] { level, enabled });
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_restore_access", "Brings back the access settings from before e2e_set_access.", Access = AccessLevel.ReadOnly)]
    public static ToolResult RestoreAccess()
    {
        if (!EditorPrefs.HasKey(SavedAccessKey))
        {
            return ToolResult.Ok();
        }

        var (policy, key) = Policy();
        var saved = EditorPrefs.GetString(SavedAccessKey);
        if (saved.Length == 0)
        {
            EditorPrefs.DeleteKey(key);
        }
        else
        {
            EditorPrefs.SetString(key, saved);
        }

        // The running bridge reads the settings once.
        var rules = policy.GetType().GetField("_rules", BindingFlags.Instance | BindingFlags.NonPublic);
        rules.SetValue(policy, policy.GetType().GetMethod("Load", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { key }));
        EditorPrefs.DeleteKey(SavedAccessKey);
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_resume", "Continues a paused game, as the user does with the Pause button.", UsesUndo = false)]
    public static ToolResult Resume()
    {
        EditorApplication.isPaused = false;
        return ToolResult.Ok();
    }

    [BridgeTool(
        "e2e_set_play_options", "Sets what is reloaded when the game starts, as the user does in Project Settings > Editor.",
        Access = AccessLevel.ReadOnly)]
    public static ToolResult SetPlayOptions(bool reloadDomain, bool reloadScene)
    {
        if (!EditorPrefs.HasKey(SavedPlayKey))
        {
            EditorPrefs.SetString(SavedPlayKey, EditorSettings.enterPlayModeOptionsEnabled + "," + (int)EditorSettings.enterPlayModeOptions);
        }

        EditorSettings.enterPlayModeOptionsEnabled = true;
        EditorSettings.enterPlayModeOptions = (reloadDomain ? EnterPlayModeOptions.None : EnterPlayModeOptions.DisableDomainReload)
                                              | (reloadScene ? EnterPlayModeOptions.None : EnterPlayModeOptions.DisableSceneReload);
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_restore_play_options", "Brings back the settings from before e2e_set_play_options.", Access = AccessLevel.ReadOnly)]
    public static ToolResult RestorePlayOptions()
    {
        if (EditorPrefs.HasKey(SavedPlayKey))
        {
            var saved = EditorPrefs.GetString(SavedPlayKey).Split(',');
            EditorSettings.enterPlayModeOptionsEnabled = bool.Parse(saved[0]);
            EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)int.Parse(saved[1]);
            EditorPrefs.DeleteKey(SavedPlayKey);
        }

        return ToolResult.Ok();
    }

    [BridgeTool("e2e_user_play", "Starts the game as the user does with the Play button.", UsesUndo = false)]
    public static ToolResult UserPlay()
    {
        EditorApplication.EnterPlaymode();
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_user_tests", "Starts the tests of the game as the user does in the window Test Runner.", UsesUndo = false)]
    public static ToolResult UserTests(string assembly)
    {
        // Scripts without an assembly definition have no reference to the test framework.
        const string space = "UnityEditor.TestTools.TestRunner.Api.";
        var framework = Assembly.Load("UnityEditor.TestRunner");
        var filterType = framework.GetType(space + "Filter", true);
        var filter = Activator.CreateInstance(filterType);
        filterType.GetField("testMode").SetValue(filter, Enum.Parse(framework.GetType(space + "TestMode", true), "PlayMode"));
        filterType.GetField("assemblyNames").SetValue(filter, new[] { assembly });
        var filters = Array.CreateInstance(filterType, 1);
        filters.SetValue(filter, 0);
        var settings = Activator.CreateInstance(framework.GetType(space + "ExecutionSettings", true), new object[] { filters });
        var api = ScriptableObject.CreateInstance(framework.GetType(space + "TestRunnerApi", true));
        api.GetType().GetMethod("Execute").Invoke(api, new[] { settings });
        UnityEngine.Object.DestroyImmediate(api);
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_refuse_next_play", "Stops the next start of the game before it begins, as scripts of projects do.", UsesUndo = false)]
    public static ToolResult RefuseNextPlay()
    {
        void Refuse(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode)
            {
                EditorApplication.playModeStateChanged -= Refuse;
                EditorApplication.isPlaying = false;
            }
        }

        EditorApplication.playModeStateChanged += Refuse;
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_hold_next_play", "Holds the editor in the next start of the game until the file appears. Meanwhile there is a file with .held added to its name.", UsesUndo = false)]
    public static ToolResult HoldNextPlay(string file)
    {
        void Hold(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode)
            {
                EditorApplication.playModeStateChanged -= Hold;
                File.WriteAllText(file + ".held", "");
                WaitFor(file);
            }
        }

        EditorApplication.playModeStateChanged += Hold;
        return ToolResult.Ok();
    }

    [BridgeTool(
        "e2e_build", "Starts a build of the player that is stopped right after its preparation, when the file appears.",
        Access = AccessLevel.ReadOnly)]
    public static ToolResult Build(string file)
    {
        BuildStopper.File = file;
        try
        {
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { EditorSceneManager.GetActiveScene().path },
                target = BuildTarget.StandaloneWindows64,
                locationPathName = "Temp/E2EBuild/Game.exe"
            });
            return ToolResult.Ok(new { Result = report.summary.result.ToString(), BuildStopper.Reached });
        }
        finally
        {
            BuildStopper.File = null;
        }
    }

    [BridgeTool(
        "e2e_fail_next_build", "Makes the next build of the player fail in its preparation with this message, as a script of a project may do. An empty message cancels it.",
        Access = AccessLevel.ReadOnly, UsesUndo = false)]
    public static ToolResult FailNextBuild(string message)
    {
        BuildStopper.FailWith = string.IsNullOrEmpty(message) ? null : message;
        return ToolResult.Ok();
    }

    private static void WaitFor(string file)
    {
        var limit = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(file) && DateTime.UtcNow < limit)
        {
            Thread.Sleep(20);
        }
    }

    private sealed class BuildStopper : IPreprocessBuildWithReport
    {
        public static string File { get; set; }

        public static bool Reached { get; private set; }

        public static string FailWith { get; set; }

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            if (FailWith != null)
            {
                var message = FailWith;
                FailWith = null;
                throw new BuildFailedException(message);
            }

            if (File != null)
            {
                Reached = true;
                WaitFor(File);
                throw new BuildFailedException("stopped by the end-to-end tests");
            }
        }
    }

    [BridgeTool("e2e_terrain", "Creates a terrain with hills, 60 x 60 units, with its corner at the given point.", UsesUndo = false)]
    public static ToolResult CreateTerrain(Vector3 corner)
    {
        const int resolution = 65;
        var data = new TerrainData { heightmapResolution = resolution, size = new Vector3(60, 20, 60) };
        var heights = new float[resolution, resolution];
        for (var z = 0; z < resolution; z++)
        {
            for (var x = 0; x < resolution; x++)
            {
                heights[z, x] = 0.5f + 0.4f * Mathf.Sin(x * 0.2f) * Mathf.Cos(z * 0.15f);
            }
        }

        data.SetHeights(0, 0, heights);
        Terrain.CreateTerrainGameObject(data).transform.position = corner;
        return ToolResult.Ok();
    }

    [BridgeTool("e2e_trees", "Where the trees of a forest stand, and how high the terrain is there.", Access = AccessLevel.ReadOnly)]
    public static ToolResult Trees(ToolContext context, string target)
    {
        var ground = Terrain.activeTerrain;
        return ToolResult.Ok(new
        {
            Trees = context.Objects.Resolve<GameObject>(target).transform.Cast<Transform>().Select(t => new
            {
                t.position.x,
                t.position.y,
                t.position.z,
                Size = t.localScale.x,
                Ground = ground == null ? (float?)null : ground.SampleHeight(t.position) + ground.transform.position.y
            }).ToList()
        });
    }

    [BridgeTool("e2e_cancelled_forest", "Calls generate_forest with a call that is cancelled already.")]
    public static ToolResult CancelledForest(ToolContext context)
    {
        var cancelled = (ToolContext)Activator.CreateInstance(
            typeof(ToolContext), BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { context.RequestId, context.Objects, context.Properties, context.Types, context.Files, null, new CancellationToken(true) },
            null);
        var forest = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("UnityAiBridge.Samples.CustomTool.ForestTool")).First(t => t != null);
        try
        {
            forest.GetMethod("GenerateForest").Invoke(null, new object[] { cancelled, 30, 8f, null, 1 });
        }
        catch (TargetInvocationException e) when (e.InnerException is OperationCanceledException)
        {
            // The bridge has to revert what the sample has begun.
            throw new InvalidOperationException("The forest was cancelled, begun: " + (GameObject.Find("Forest") != null));
        }

        return ToolResult.Ok();
    }

    // Out of reach for tools on purpose, hence the reflection.
    private static (object Policy, string Key) Policy()
    {
        var type = Type.GetType("UnityAiBridge.Editor.Security.AccessPolicy, UnityAiBridge.Editor", true);
        var policy = type.GetProperty("Current").GetValue(null);
        return (policy, (string)type.GetField("_prefsKey", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(policy));
    }

    [BridgeTool("e2e_quit", "Closes the editor without questions about unsaved scenes.", UsesUndo = false)]
    public static ToolResult Quit()
    {
        // Later, so that the answer gets out.
        var updates = 0;
        EditorApplication.update += () =>
        {
            if (updates++ > 5)
            {
                EditorApplication.Exit(0);
            }
        };
        return ToolResult.Ok();
    }
}
