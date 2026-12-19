#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>
    /// A copy of a canvas in a preview scene, laid out for a screen of a given size. It is put together anew from the components of uGUI and
    /// TextMesh Pro, and not cloned: a clone would run the constructors, OnValidate and, with [ExecuteAlways], everything else of the
    /// scripts of the game. Nothing of the copy refers to an object of the scene. Main thread only.
    /// </summary>
    internal sealed class UGuiCopy : IDisposable
    {
        // Far enough for elements that are turned in 3D.
        private const float Distance = 1000;

        private readonly Dictionary<Object, Object> _copies = new Dictionary<Object, Object>();
        private readonly SortedSet<string> _notDrawn = new SortedSet<string>(StringComparer.Ordinal);
        private readonly SortedSet<string> _simplified = new SortedSet<string>(StringComparer.Ordinal);
        private readonly bool _withTexts;
        private Scene _scene;
        private GameObject? _cameraObject;
        private GameObject? _holder;
        private GameObject? _blank;
        private RenderTexture? _screen;
        private int _scripts;

        private UGuiCopy(bool withTexts)
        {
            _withTexts = withTexts;
        }

        /// <summary>Called when the copy is ready to be drawn. For tests.</summary>
        internal static Action<UGuiCopy>? Made { get; set; }

        public Camera Camera { get; private set; } = null!;

        /// <summary>The copy of the canvas.</summary>
        public RectTransform Root { get; private set; } = null!;

        /// <summary>The object of the scene for every object of the copy.</summary>
        public Dictionary<RectTransform, RectTransform> Originals { get; } = new Dictionary<RectTransform, RectTransform>();

        /// <param name="element">A canvas, or an element below one.</param>
        /// <param name="reference">What the agent calls it.</param>
        /// <returns>The topmost canvas: the one that a screen has.</returns>
        /// <exception cref="ToolException">The object is not a part of a UI that is on a screen.</exception>
        public static Canvas ScreenOf(GameObject element, string reference)
        {
            var canvas = element.GetComponentsInParent<Canvas>(true).LastOrDefault();
            if (canvas == null || !(element.transform is RectTransform))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{reference}' is not a part of a UI: it has no RectTransform under a Canvas.",
                    "Give a Canvas or an element below one.");
            }

            return canvas.renderMode != RenderMode.WorldSpace
                ? canvas
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"The Canvas '{canvas.name}' is in World Space: it is a thing in the 3D world, and the size of the screen changes nothing in it.",
                    "Look at it with get_scene_screenshot, view Camera.");
        }

        /// <param name="canvas">A canvas from <see cref="ScreenOf"/>.</param>
        /// <param name="shown">An element that has to be active in the copy, with everything above it.</param>
        /// <param name="width">Of the screen, in pixels.</param>
        /// <param name="height">Of the screen, in pixels.</param>
        /// <param name="withTexts">False where the project lacks the resources of TextMesh Pro: a text would open a window that asks for them.</param>
        public static UGuiCopy Make(Canvas canvas, GameObject shown, int width, int height, bool withTexts = true)
        {
            var copy = new UGuiCopy(withTexts);
            try
            {
                copy.Build(canvas, shown, width, height);
                Made?.Invoke(copy);
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        public static bool HasTexts(Canvas canvas)
        {
            return canvas.GetComponentsInChildren<TextMeshProUGUI>(true).Any(t => !IsGenerated(t.gameObject));
        }

        /// <summary>What the copy lacks because the scripts of the project do not run, as a sentence; null when it lacks nothing.</summary>
        public string? Remark()
        {
            var parts = new List<string>();
            if (_notDrawn.Count > 0)
            {
                parts.Add($"Left out, because only code of the project or of a package can draw or place it: {string.Join(", ", _notDrawn)}.");
            }

            if (_simplified.Count > 0)
            {
                parts.Add($"Taken for the class of uGUI it is made from: {string.Join(", ", _simplified)}.");
            }

            if (_scripts > 0)
            {
                parts.Add($"{_scripts} {(_scripts == 1 ? "script" : "scripts")} on the elements did not run, so what they do when the game starts is missing.");
            }

            return parts.Count > 0 ? string.Join(" ", parts) : null;
        }

        /// <summary>The caller destroys the result.</summary>
        public Texture2D Draw()
        {
            return SceneRenderer.Capture(Camera, _screen!.width, _screen.height);
        }

        public void Dispose()
        {
            // The objects first: they let go of the fonts, the materials and the lists of uGUI.
            foreach (var go in new[] { _holder, _blank, _cameraObject })
            {
                if (go != null)
                {
                    Object.DestroyImmediate(go);
                }
            }

            if (_screen != null)
            {
                RenderTexture.ReleaseTemporary(_screen);
                _screen = null;
            }

            if (_scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(_scene);
            }
        }

        private void Build(Canvas canvas, GameObject shown, int width, int height)
        {
            _scene = EditorSceneManager.NewPreviewScene();
            _cameraObject = NewRoot("AI Bridge Camera", typeof(Camera));
            _screen = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            Camera = _cameraObject.GetComponent<Camera>();
            Camera.enabled = false;
            Camera.scene = _scene;
            Camera.clearFlags = CameraClearFlags.SolidColor;
            Camera.backgroundColor = UiScreens.Background;
            Camera.cullingMask = ~0;
            Camera.targetTexture = _screen;
            Camera.nearClipPlane = 1;
            Camera.farClipPlane = Distance * 2;
            Camera.orthographic = true;
            Camera.allowHDR = false;

            // Nothing wakes up below an inactive object, so the copy is complete when its components learn of it.
            _holder = NewRoot("AI Bridge UI");
            _holder.SetActive(false);
            _blank = NewRoot("AI Bridge Blank", typeof(RectTransform));
            Root = Copy((RectTransform)canvas.transform, _holder.transform);
            foreach (var pair in _copies.Where(p => p.Value is MonoBehaviour).ToList())
            {
                Redirect((MonoBehaviour)pair.Value);
            }

            for (var node = shown.transform; node != null; node = node == canvas.transform ? null : node.parent)
            {
                ((GameObject)_copies[node.gameObject]).SetActive(true);
            }

            var copy = Root.GetComponent<Canvas>();
            copy.enabled = true;
            copy.renderMode = RenderMode.ScreenSpaceCamera;
            copy.worldCamera = Camera;
            copy.planeDistance = Distance;
            copy.targetDisplay = 0;
            _holder.SetActive(true);

            // A size that depends on the size of a child that depends on its own child needs more than one pass, as it takes more than one frame in the game.
            for (var pass = 0; pass < 3; pass++)
            {
                Canvas.ForceUpdateCanvases();
                LayoutRebuilder.ForceRebuildLayoutImmediate(Root);
            }

            Canvas.ForceUpdateCanvases();
        }

        private GameObject NewRoot(string name, params Type[] components)
        {
            // Created this way it is in no open scene, not even for a moment.
            var go = EditorUtility.CreateGameObjectWithHideFlags(name, HideFlags.HideAndDontSave, components);
            SceneManager.MoveGameObjectToScene(go, _scene);
            return go;
        }

        private RectTransform Copy(RectTransform source, Transform parent)
        {
            var go = Object.Instantiate(_blank!, parent, false);
            go.name = source.name;
            go.layer = source.gameObject.layer;
            go.SetActive(source.gameObject.activeSelf);
            var rect = (RectTransform)go.transform;
            rect.anchorMin = source.anchorMin;
            rect.anchorMax = source.anchorMax;
            rect.pivot = source.pivot;
            rect.sizeDelta = source.sizeDelta;
            rect.anchoredPosition3D = source.anchoredPosition3D;
            rect.localRotation = source.localRotation;
            rect.localScale = source.localScale;
            _copies[source.gameObject] = go;
            _copies[source] = rect;
            Originals[rect] = source;

            foreach (var component in source.GetComponents<Component>())
            {
                CopyComponent(component, go);
            }

            foreach (Transform child in source)
            {
                if (child is RectTransform childRect && !IsGenerated(child.gameObject))
                {
                    Copy(childRect, rect);
                }
            }

            return rect;
        }

        private void CopyComponent(Component source, GameObject target)
        {
            // Null: the script is missing.
            if (source == null || source is Transform || source is CanvasRenderer)
            {
                return;
            }

            if (source is MonoBehaviour)
            {
                var type = source.GetType();
                var drawn = ClassOf(type);
                if (drawn != null && (_withTexts || !typeof(TMP_Text).IsAssignableFrom(drawn)))
                {
                    if (drawn != type)
                    {
                        _scripts++;
                        if (IsVisual(type))
                        {
                            _simplified.Add(type.Name);
                        }
                    }

                    var copy = target.AddComponent(drawn);
                    if (copy == null)
                    {
                        return;
                    }

                    if (drawn == type)
                    {
                        EditorUtility.CopySerialized(source, copy);
                    }
                    else
                    {
                        CopyCommon(source, copy);
                    }

                    _copies[source] = copy;
                }
                else if (drawn == null && !IsOfUGui(type))
                {
                    _scripts++;
                    if (IsVisual(type))
                    {
                        _notDrawn.Add(type.Name);
                    }
                }
            }
            else if (source is Canvas || source is CanvasGroup)
            {
                var copy = target.AddComponent(source.GetType());
                EditorUtility.CopySerialized(source, copy);
                _copies[source] = copy;
            }
        }

        /// <summary>The class that stands for a component in the copy: the component itself when it is of uGUI, or the class of uGUI that a class of the project is made from.</summary>
        private static Type? ClassOf(Type type)
        {
            for (var candidate = type; candidate != null && candidate != typeof(MonoBehaviour); candidate = candidate.BaseType)
            {
                if (IsOfUGui(candidate))
                {
                    // What handles input has no part in the picture, and a raycaster or an EventSystem would be seen by the rest of the editor.
                    return candidate.IsAbstract || typeof(BaseRaycaster).IsAssignableFrom(candidate) || typeof(EventSystem).IsAssignableFrom(candidate)
                           || typeof(BaseInputModule).IsAssignableFrom(candidate) || typeof(EventTrigger).IsAssignableFrom(candidate)
                           || typeof(TextMeshPro).IsAssignableFrom(candidate) || typeof(TMP_SubMeshUI).IsAssignableFrom(candidate)
                        ? null
                        : candidate;
                }
            }

            return null;
        }

        private static bool IsOfUGui(Type type)
        {
            return type.Assembly == typeof(Graphic).Assembly || type.Assembly == typeof(TMP_Text).Assembly;
        }

        private static bool IsVisual(Type type)
        {
            return typeof(Graphic).IsAssignableFrom(type) || typeof(ILayoutElement).IsAssignableFrom(type) || typeof(ILayoutController).IsAssignableFrom(type)
                   || typeof(IMeshModifier).IsAssignableFrom(type) || typeof(IMaterialModifier).IsAssignableFrom(type);
        }

        // TextMesh Pro makes such children for the letters of other fonts; the text of the copy makes its own.
        private static bool IsGenerated(GameObject go)
        {
            return (go.hideFlags & HideFlags.DontSaveInEditor) != 0 || go.TryGetComponent<TMP_SubMeshUI>(out _);
        }

        private static void CopyCommon(Component source, Component target)
        {
            var from = new SerializedObject(source);
            var to = new SerializedObject(target);
            var property = from.GetIterator();
            for (var more = property.Next(true); more; more = property.Next(false))
            {
                if (!IsOfUnity(property) && to.FindProperty(property.propertyPath) != null)
                {
                    to.CopyFromSerializedProperty(property);
                }
            }

            to.ApplyModifiedPropertiesWithoutUndo();
        }

        // References inside of the canvas lead to the copies, and those to other objects of the scenes nowhere: a Toggle, for one, changes its group when it wakes up.
        private void Redirect(MonoBehaviour copy)
        {
            var serialized = new SerializedObject(copy);
            var property = serialized.GetIterator();
            var deeper = true;
            while (property.Next(deeper))
            {
                deeper = property.propertyType == SerializedPropertyType.Generic;
                if (property.isArray && property.name == "m_Calls")
                {
                    // Listeners of events can be allowed to run in the editor.
                    property.ClearArray();
                    deeper = false;
                }
                else if (property.propertyType == SerializedPropertyType.ObjectReference && !IsOfUnity(property)
                         && property.objectReferenceValue is { } value && value != null
                         && (value is Component || value is GameObject) && !EditorUtility.IsPersistent(value))
                {
                    property.objectReferenceValue = _copies.TryGetValue(value, out var other) ? other : null;
                }
            }

            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        // What ties a component to its object, script and prefab.
        private static bool IsOfUnity(SerializedProperty property)
        {
            switch (property.propertyPath)
            {
                case "m_ObjectHideFlags":
                case "m_CorrespondingSourceObject":
                case "m_PrefabInstance":
                case "m_PrefabAsset":
                case "m_GameObject":
                case "m_EditorHideFlags":
                case "m_Script":
                case "m_EditorClassIdentifier":
                    return true;
                default:
                    return false;
            }
        }
    }
}
