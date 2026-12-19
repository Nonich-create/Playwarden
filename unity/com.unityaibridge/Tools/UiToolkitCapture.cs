#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// Pictures of a UIDocument: a copy of it on a copy of its PanelSettings that draws into a texture. Unity draws such a panel
    /// later, not in the call, so the objects live for a while; they are in no scene. Main thread only.
    /// </summary>
    internal static class UiToolkitCapture
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private static readonly Dictionary<string, UiToolkitShot> Shots = new Dictionary<string, UiToolkitShot>(StringComparer.Ordinal);

        /// <summary>Called before every look at the picture. For tests.</summary>
        internal static Action? Looking { get; set; }

        /// <summary>Finds a method of the panel of Unity by its name and the number of its parameters. For tests.</summary>
        internal static Func<Type, string, int, MethodInfo?> MethodOf { get; set; } = FindMethod;

        public static int Count => Shots.Count;

        /// <exception cref="ToolException">The document shows nothing on a screen.</exception>
        public static ToolResult Begin(ToolContext context, UIDocument document, string reference, int width, int height)
        {
            Start(context.RequestId, document, reference, width, height);
            return ToolResult.CompleteWhen<UiToolkitCaptureCompletion>(
                new { RequestId = context.RequestId, Root = context.Objects.GetId(document.gameObject), Reference = reference, Width = width, Height = height }, Timeout);
        }

        public static void Start(string key, UIDocument document, string reference, int width, int height)
        {
            if (document.visualTreeAsset == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"The UIDocument of '{reference}' has no UXML document, so there is nothing to draw.", "add_ui_document gives it one.");
            }

            var settings = OtherScreens.SettingsOf(document)
                           ?? throw new ToolException(
                               ToolErrorCodes.InvalidArguments,
                               $"The UIDocument of '{reference}' has no PanelSettings, so nothing draws it, in the game neither.",
                               "add_ui_document gives it one.");
            if (!OtherScreens.IsOnScreen(settings))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The PanelSettings of '{reference}' put the panel into the 3D world, where it has no screen of its own.",
                    "Look at it with get_scene_screenshot, view Camera.");
            }

            End(key);
            var shot = new UiToolkitShot();
            Shots[key] = shot;
            try
            {
                shot.Make(document, PanelOf(document, settings), settings, width, height);
            }
            catch
            {
                End(key);
                throw;
            }

            ToolLog.Trace($"capture_ui '{ToolLog.Short(document.name)}' (UI Toolkit) {width}x{height}: waiting for the panel, request {key}.");
        }

        public static UiToolkitShot? Find(string key)
        {
            return Shots.TryGetValue(key, out var shot) ? shot : null;
        }

        public static void End(string key)
        {
            if (Shots.TryGetValue(key, out var shot))
            {
                Shots.Remove(key);
                shot.Dispose();
            }
        }

        /// <summary>The documents that the player sees in one panel with this one, the lowest first, without the nested ones; the one this document is nested in also when it is switched off.</summary>
        public static List<UIDocument> PanelOf(UIDocument document, PanelSettings settings)
        {
            var own = document.GetComponentsInParent<UIDocument>(true).Last();
            return InOrder(OtherScreens.RootDocuments(false).Where(d => d != own && d.isActiveAndEnabled && d.panelSettings == settings).Append(own));
        }

        /// <summary>The order in which Unity draws documents: by their number and, where it is the same, as they are in the panel now.</summary>
        public static List<UIDocument> InOrder(IEnumerable<UIDocument> documents)
        {
            return documents.OrderBy(d => d.sortingOrder).ThenBy(d => d.rootVisualElement is { parent: { } parent } root ? parent.IndexOf(root) : int.MaxValue).ToList();
        }

        internal static MethodInfo? FindMethod(Type type, string name, int parameters)
        {
            return type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters && !m.IsGenericMethodDefinition);
        }

        internal static void EndAll()
        {
            foreach (var key in Shots.Keys.ToList())
            {
                End(key);
            }
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            // Objects that are in no scene outlive the reload, but nothing would remember them. The completion makes new ones after it.
            AssemblyReloadEvents.beforeAssemblyReload += EndAll;
        }
    }

    /// <summary>The temporary objects of one picture.</summary>
    internal sealed class UiToolkitShot : IDisposable
    {
        // The first time some textures and letters may not be ready yet.
        private const int EnoughDraws = 2;

        // Unity draws the panels in its player loop, which does not always run in an editor that nobody looks at.
        private const int PatientLooks = 5;

        private GameObject? _holder;
        private PanelSettings? _settings;
        private RenderTexture? _texture;
        private int _draws;
        private int _looks;

        /// <param name="document">The one that is asked for: it is in the picture also when it is switched off.</param>
        /// <param name="panel">All documents of the panel, the lowest first, without the nested ones.</param>
        /// <param name="settings">Of the panel.</param>
        /// <param name="width">Of the screen, in pixels.</param>
        /// <param name="height">Of the screen, in pixels.</param>
        public void Make(UIDocument document, List<UIDocument> panel, PanelSettings settings, int width, int height)
        {
            _texture = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "AI Bridge UI", hideFlags = HideFlags.HideAndDontSave
            };
            _texture.Create();
            Empty();
            _settings = Object.Instantiate(settings);
            _settings.hideFlags = HideFlags.HideAndDontSave;
            _settings.name = "AI Bridge UI";
            _settings.targetTexture = _texture;
            _settings.clearColor = true;
            _settings.clearDepthStencil = true;
            // The panel clears with the plain numbers, and in the linear color space the texture takes them as linear.
            _settings.colorClearValue = QualitySettings.activeColorSpace == ColorSpace.Linear ? UiScreens.Background.linear : UiScreens.Background;
            _settings.forceGammaRendering = false;

            _holder = EditorUtility.CreateGameObjectWithHideFlags("AI Bridge UI", HideFlags.HideAndDontSave);
            _holder.SetActive(false);
            var shown = new HashSet<Transform>(document.GetComponentsInParent<Transform>(true));
            foreach (var root in panel)
            {
                Copy(root, _holder.transform, shown);
            }

            _holder.SetActive(true);
        }

        /// <summary>Whether the panel has been drawn; draws it when Unity does not.</summary>
        public bool Look()
        {
            UiToolkitCapture.Looking?.Invoke();
            if (_texture == null || !_texture.IsCreated())
            {
                throw new ToolException(ToolErrorCodes.ToolFailed, "The graphics device has lost the picture.", "Call capture_ui again.");
            }

            if (!IsDrawn())
            {
                _looks++;
                if (_looks > PatientLooks)
                {
                    DrawNow();
                }
            }

            if (IsDrawn())
            {
                _draws++;
                if (_draws >= EnoughDraws)
                {
                    return true;
                }

                Empty();
            }

            EditorApplication.QueuePlayerLoopUpdate();
            return false;
        }

        /// <summary>The caller destroys the result.</summary>
        public Texture2D Read()
        {
            return SceneRenderer.ReadPixels(_texture!);
        }

        public void Dispose()
        {
            if (_holder != null)
            {
                Object.DestroyImmediate(_holder);
            }

            if (_settings != null)
            {
                _settings.targetTexture = null;
                Object.DestroyImmediate(_settings);
            }

            if (_texture != null)
            {
                _texture.Release();
                Object.DestroyImmediate(_texture);
            }
        }

        // Documents below this one are parts of its screen.
        private void Copy(UIDocument source, Transform parent, HashSet<Transform> shown)
        {
            var go = EditorUtility.CreateGameObjectWithHideFlags(source.name, HideFlags.HideAndDontSave);
            go.transform.SetParent(parent, false);
            var copy = go.AddComponent<UIDocument>();
            copy.panelSettings = _settings;
            copy.visualTreeAsset = source.visualTreeAsset;
            copy.sortingOrder = source.sortingOrder;
            var nested = source.GetComponentsInChildren<UIDocument>(true)
                .Where(d => d != source && d.transform.parent.GetComponentInParent<UIDocument>(true) == source && IsShown(d, source.transform, shown));
            foreach (var child in UiToolkitCapture.InOrder(nested))
            {
                Copy(child, go.transform, shown);
            }
        }

        private static bool IsShown(UIDocument document, Transform top, HashSet<Transform> shown)
        {
            for (var node = document.transform; node != top; node = node.parent)
            {
                if (!node.gameObject.activeSelf && !shown.Contains(node))
                {
                    return false;
                }
            }

            return document.enabled || shown.Contains(document.transform);
        }

        // The panel is cleared to a color that covers; until then the texture is transparent.
        internal void Empty()
        {
            var active = RenderTexture.active;
            RenderTexture.active = _texture;
            GL.Clear(true, true, Color.clear);
            RenderTexture.active = active;
        }

        private bool IsDrawn()
        {
            var active = RenderTexture.active;
            var pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = _texture;
                pixel.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                return pixel.GetPixel(0, 0).a > 0;
            }
            finally
            {
                RenderTexture.active = active;
                Object.DestroyImmediate(pixel);
            }
        }

        // What the player loop does for every panel.
        private void DrawNow()
        {
            var panel = _holder != null ? _holder.GetComponentInChildren<UIDocument>().rootVisualElement?.panel : null;
            if (panel == null)
            {
                return;
            }

            var type = panel.GetType();
            var update = UiToolkitCapture.MethodOf(type, "Update", 0);
            // Its parameter is an event of IMGUI, a module that this assembly does not use; outside of a window there is none.
            var repaint = UiToolkitCapture.MethodOf(type, "Repaint", 1);
            var render = UiToolkitCapture.MethodOf(type, "Render", 0);
            if (update == null || repaint == null || render == null)
            {
                var missing = update == null ? "Update" : repaint == null ? "Repaint" : "Render";
                var problem = $"Unity has not drawn the panel, and the bridge cannot do it: the class {type.Name} of Unity {Application.unityVersion} has no method '{missing}' that it knows.";
                Debug.LogWarning($"[AI Bridge] capture_ui: {problem}");
                throw new ToolException(
                    ToolErrorCodes.ToolFailed, problem, "Look at the UI in the running game with get_game_screenshot, and tell the user that the bridge does not know this version of Unity.");
            }

            var camera = Camera.current;
            var active = RenderTexture.active;
            try
            {
                update.Invoke(panel, null);
                repaint.Invoke(panel, new object?[] { null });
                render.Invoke(panel, null);
            }
            finally
            {
                Camera.SetupCurrent(camera);
                RenderTexture.active = active;
            }
        }
    }

    /// <summary>Ends when the panel is in the texture.</summary>
    internal sealed class UiToolkitCaptureCompletion : IResumableCompletion
    {
        private const int MaxNames = 12;

        public bool TryComplete(ToolContext ctx, JObject state, out ToolResult? result)
        {
            result = null;
            var key = (string)state["requestId"]!;
            try
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    throw new ToolException(ToolErrorCodes.WrongEditorState, "The game was started before the picture was taken.", "Use get_game_screenshot in the running game.");
                }

                if (!ctx.Objects.Resolve<GameObject>((string)state["root"]!).TryGetComponent<UIDocument>(out var document))
                {
                    throw new ToolException(ToolErrorCodes.ObjectNotFound, $"'{(string)state["reference"]!}' has lost its UIDocument before the picture was taken.");
                }

                var shot = UiToolkitCapture.Find(key);
                if (shot == null)
                {
                    // The scripts were reloaded meanwhile.
                    UiToolkitCapture.Start(key, document, (string)state["reference"]!, (int)state["width"]!, (int)state["height"]!);
                    return false;
                }

                if (!shot.Look())
                {
                    return false;
                }

                var picture = shot.Read();
                try
                {
                    result = UiScreens.Answer(picture, new UiCaptureInfo
                    {
                        System = RuntimeUi.UiToolkit,
                        Root = ScenePaths.Of(document.transform) ?? ctx.Objects.GetId(document.gameObject)
                    }, Notes(document));
                }
                finally
                {
                    Object.DestroyImmediate(picture);
                }
            }
            catch (Exception e)
            {
                ToolLog.Trace($"capture_ui (UI Toolkit) failed, request {key}: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                UiToolkitCapture.End(key);
                throw;
            }

            UiToolkitCapture.End(key);
            return true;
        }

        public void Cancel(JObject state)
        {
            UiToolkitCapture.End((string)state["requestId"]!);
        }

        private static IEnumerable<string?> Notes(UIDocument document)
        {
            yield return !document.isActiveAndEnabled ? "The UIDocument is switched off in the scene; the picture shows it as if it was on." : null;
            var settings = OtherScreens.SettingsOf(document);
            var panel = settings != null ? UiToolkitCapture.PanelOf(document, settings) : new List<UIDocument>();
            yield return panel.Count > 1
                ? $"The picture shows the {panel.Count} UIDocuments of the panel together, the lowest first: "
                  + string.Join(", ", panel.Take(MaxNames).Select(d => $"'{OtherScreens.NameOf(d)}' ({OtherScreens.Order(d.sortingOrder)})")) + (panel.Count > MaxNames ? ", ..." : "") + "."
                : null;
            yield return settings != null ? OtherScreens.Note(settings, document, OtherScreens.NotInPicture) : null;
            yield return settings != null && settings.themeStyleSheet == null
                ? "The PanelSettings have no theme style sheet, so buttons and other controls have no look of their own."
                : null;
        }
    }
}
