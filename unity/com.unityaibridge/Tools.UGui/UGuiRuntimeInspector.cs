#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>
    /// The uGUI of the game: the Selectables on the screen. What covers an element is asked of the EventSystem, the way the input module
    /// asks it for the click of a player. This assembly exists only where the package com.unity.ugui does. Main thread only.
    /// </summary>
    internal sealed class UGuiRuntimeInspector : IRuntimeUiInspector, IUiEventSystemInfo
    {
        private const string InputSystemModule = "UnityEngine.InputSystem.UI.InputSystemUIInputModule";
        private const string TmpText = "TMP_Text";

        private static readonly List<RaycastResult> Hits = new List<RaycastResult>();
        private static readonly Dictionary<Type, PropertyInfo?> TmpTexts = new Dictionary<Type, PropertyInfo?>();

        public bool Owns(string target)
        {
            return !target.Contains("::");
        }

        public UiModuleInfo? Current()
        {
            var system = EventSystem.current;
            if (system == null)
            {
                return null;
            }

            // currentInputModule is set by the first update of the EventSystem.
            var module = system.currentInputModule ?? system.GetComponents<BaseInputModule>().FirstOrDefault(m => m.isActiveAndEnabled);
            return new UiModuleInfo
            {
                EventSystem = system.name,
                Module = module != null ? module.GetType().Name : null,
                InputSystem = module != null && IsDerivedFrom(module.GetType(), InputSystemModule)
            };
        }

        public void Collect(ToolContext context, List<RuntimeUiElement> into)
        {
            var ordered = Object.FindObjectsByType<Selectable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(s => s != null && s.transform is RectTransform && s.GetComponentInParent<Canvas>() != null)
                .Select(s => (Key: OrderOf(s.transform), Selectable: s))
                .OrderBy(s => s.Key, StringComparer.Ordinal);
            foreach (var (_, selectable) in ordered)
            {
                var element = Build(context, selectable.gameObject, (RectTransform)selectable.transform, selectable);
                if (element.Point != null)
                {
                    into.Add(element);
                }
            }
        }

        public RuntimeUiElement Find(ToolContext context, string target)
        {
            var found = context.Objects.Resolve<Object>(target);
            var go = found is Component component ? component.gameObject : found as GameObject;
            if (go == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"'{target}' is a {found.GetType().Name}, not an object of the scene.");
            }

            if (!(go.transform is RectTransform rect) || go.GetComponentInParent<Canvas>(true) == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is not a part of a UI: it has no RectTransform under a Canvas.",
                    "list_interactive_ui shows what can be clicked. To click an object of the scene, use simulate_input with a target.");
            }

            return Build(context, go, rect, go.GetComponentInParent<Selectable>(true) is { } owner && owner.gameObject == go ? owner : null);
        }

        private static RuntimeUiElement Build(ToolContext context, GameObject go, RectTransform rect, Selectable? selectable)
        {
            var path = PathOf(context, go);
            var interactable = go.activeInHierarchy && InteractableAt(go, selectable);
            var info = new UiElement
            {
                Path = path,
                Id = context.Objects.GetId(go),
                System = RuntimeUi.UGui,
                Kind = KindOf(selectable),
                Text = RuntimeUi.Clean(LabelOf(go)),
                Rect = RuntimeUi.ToRect(ScreenPoints.RectOf(rect)),
                Interactable = interactable
            };
            var problems = new List<string>();
            Vector2? point = null;
            if (!go.activeInHierarchy)
            {
                problems.Add("It is not active in the hierarchy: the player does not see it.");
            }
            else
            {
                try
                {
                    point = ScreenPoints.Locate(go, path);
                }
                catch (ToolException e)
                {
                    problems.Add(e.Message);
                }
            }

            if (point != null && EventSystem.current != null)
            {
                GameObject? top = null;
                VisualElement? panelElement = null;
                var failed = false;
                try
                {
                    var hit = TopHit(EventSystem.current, point.Value);
                    top = hit.gameObject;
                    panelElement = TopOfPanels(hit, point.Value);
                }
                catch (Exception e)
                {
                    // The game's own raycaster failed: the player's click would fail as well. One broken canvas must not hide the rest.
                    ToolLog.Trace($"Raycast at {path} failed: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                    problems.Add($"A raycast at its middle failed: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                    failed = true;
                }

                if (failed)
                {
                    // The problem is told already.
                }
                else if (panelElement != null)
                {
                    info.BlockedBy = UiToolkitInspector.PathOf(context, panelElement);
                    problems.Add($"It is covered by '{info.BlockedBy}'.");
                }
                else if (top == null)
                {
                    problems.Add("Nothing takes a click at its middle: it is clipped by a Mask or a RectMask2D, or none of its graphics has Raycast Target on.");
                }
                else if (!IsOwnedBy(top, go, selectable))
                {
                    if (go.transform.IsChildOf(top.transform))
                    {
                        problems.Add($"Nothing of the element takes a click at its middle: '{PathOf(context, top)}' that holds it does, so none of its graphics has Raycast Target on there.");
                    }
                    else
                    {
                        info.BlockedBy = PathOf(context, top);
                        problems.Add($"It is covered by '{info.BlockedBy}'.");
                    }
                }
            }
            else if (point != null)
            {
                problems.Add("The scene has no EventSystem: nothing in the UI reacts to a click.");
            }

            if (go.activeInHierarchy && !interactable)
            {
                problems.Add("It is not interactable: a disabled Selectable, or a CanvasGroup above it with Interactable off.");
            }

            info.Clickable = problems.Count == 0;
            info.Note = problems.Count > 0 ? string.Join(" ", problems) : null;
            return new RuntimeUiElement(info, point);
        }

        // The object that the click would reach is the element itself or a part of it, and not a Selectable of its own inside it.
        private static bool IsOwnedBy(GameObject top, GameObject go, Selectable? selectable)
        {
            if (!top.transform.IsChildOf(go.transform))
            {
                return false;
            }

            return selectable == null || top.GetComponentInParent<Selectable>() == selectable;
        }

        // Without the panels of UI Toolkit, for which the EventSystem has helper objects: they have no names that mean anything, and their raycaster
        // counts from Screen.height, which outside the frame of the game may be that of another window.
        private static RaycastResult TopHit(EventSystem system, Vector2 point)
        {
            Hits.Clear();
            system.RaycastAll(new PointerEventData(system) { position = point }, Hits);
            // RaycastAll sorts them: the first is what the input module would give the click.
            return Hits.FirstOrDefault(h => h.gameObject != null && !(h.module is PanelRaycaster));
        }

        // The element of UI Toolkit that gets the click before the hit of uGUI; null when there is none.
        private static VisualElement? TopOfPanels(RaycastResult hit, Vector2 point)
        {
            var raycasters = RaycastersOfPanels();
            var element = UiPanels.TopAt(point, raycasters.ContainsKey);
            return element != null && (hit.module == null || IsAbove(raycasters[element.panel], hit.module)) ? element : null;
        }

        public GameObject? ObjectOver(IPanel panel, Vector2 point)
        {
            if (EventSystem.current == null || !RaycastersOfPanels().TryGetValue(panel, out var raycaster))
            {
                return null;
            }

            try
            {
                var hit = TopHit(EventSystem.current, point);
                return hit.module != null && !IsAbove(raycaster, hit.module) ? hit.gameObject : null;
            }
            catch (Exception e)
            {
                // A raycaster of the game failed. That is told with the elements of uGUI.
                ToolLog.Trace($"Raycast over a panel of UI Toolkit failed: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                return null;
            }
        }

        // Only the panels that take their clicks from the EventSystem: a project can keep the two apart, and then a click goes to both.
        private static Dictionary<IPanel, PanelRaycaster> RaycastersOfPanels()
        {
            return Object.FindObjectsByType<PanelRaycaster>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(r => r.isActiveAndEnabled && r.panel != null)
                .GroupBy(r => r.panel)
                .ToDictionary(g => g.Key, g => g.First());
        }

        // As the EventSystem sorts the hits of two raycasters, of which the one of a panel has no camera.
        private static bool IsAbove(PanelRaycaster panel, BaseRaycaster other)
        {
            return panel.sortOrderPriority != other.sortOrderPriority
                ? panel.sortOrderPriority > other.sortOrderPriority
                : panel.renderOrderPriority >= other.renderOrderPriority;
        }

        private static bool InteractableAt(GameObject go, Selectable? selectable)
        {
            if (selectable != null)
            {
                return selectable.isActiveAndEnabled && selectable.IsInteractable();
            }

            // A part of something that is a Selectable: its state, which includes the groups above it.
            var owner = go.GetComponentInParent<Selectable>();
            if (owner != null)
            {
                return owner.isActiveAndEnabled && owner.IsInteractable();
            }

            for (var node = go.transform; node != null; node = node.parent)
            {
                if (node.TryGetComponent<CanvasGroup>(out var group) && !group.interactable)
                {
                    return false;
                }

                if (group != null && group.ignoreParentGroups)
                {
                    break;
                }
            }

            return true;
        }

        private static string PathOf(ToolContext context, GameObject go)
        {
            return ScenePaths.Of(go.transform) ?? context.Objects.GetId(go);
        }

        // The order of the hierarchy, scene by scene: stable from one call to the next, which paging needs.
        private static string OrderOf(Transform transform)
        {
            var parts = new List<string>();
            for (var node = transform; node != null; node = node.parent)
            {
                parts.Add(node.GetSiblingIndex().ToString("D6"));
            }

            parts.Reverse();
            var scene = transform.gameObject.scene;
            return scene.buildIndex.ToString("D6") + scene.name + "/" + string.Join("/", parts);
        }

        private static string KindOf(Selectable? selectable)
        {
            if (selectable == null)
            {
                return "element";
            }

            for (var type = selectable.GetType(); type != null && type != typeof(Selectable); type = type.BaseType)
            {
                switch (type.Name)
                {
                    case "Button":
                        return "button";
                    case "Toggle":
                        return "toggle";
                    case "Slider":
                        return "slider";
                    case "Scrollbar":
                        return "scrollbar";
                    case "Dropdown":
                    case "TMP_Dropdown":
                        return "dropdown";
                    case "InputField":
                    case "TMP_InputField":
                        return "inputField";
                }
            }

            return selectable.GetType() == typeof(Selectable) ? "selectable" : RuntimeUi.LowerFirst(selectable.GetType().Name);
        }

        // The first label in the element that has something written on it: Text or TextMeshPro, which this assembly does not know.
        private static string? LabelOf(GameObject go)
        {
            foreach (var graphic in go.GetComponentsInChildren<MaskableGraphic>(false))
            {
                var text = graphic is Text legacy ? legacy.text : TextOf(graphic);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }

            return null;
        }

        private static string? TextOf(Graphic graphic)
        {
            var type = graphic.GetType();
            if (!TmpTexts.TryGetValue(type, out var property))
            {
                property = IsDerivedFrom(type, TmpText, true) ? type.GetProperty("text", BindingFlags.Public | BindingFlags.Instance) : null;
                TmpTexts[type] = property;
            }

            try
            {
                return property?.GetValue(graphic) as string;
            }
            catch (TargetInvocationException)
            {
                return null;
            }
        }

        private static bool IsDerivedFrom(Type type, string name, bool shortName = false)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                if ((shortName ? t.Name : t.FullName) == name)
                {
                    return true;
                }
            }

            return false;
        }

        [InitializeOnLoadMethod]
        private static void Register()
        {
            // The import workers have no game, and many of them run.
            if (AssetDatabase.IsAssetImportWorkerProcess())
            {
                return;
            }

            RuntimeUi.Register(new UGuiRuntimeInspector());
        }
    }
}
