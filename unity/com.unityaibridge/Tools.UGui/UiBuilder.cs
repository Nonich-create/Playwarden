#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>One element that the description has led to.</summary>
    public sealed class UiElementRef
    {
        public string Id { get; set; } = "";

        public string Name { get; set; } = "";

        public string Type { get; set; } = "";

        /// <summary>Null inside of a prefab, where the id tells the place.</summary>
        public string? Path { get; set; }

        /// <summary>False: the element was there before the call.</summary>
        public bool Created { get; set; }
    }

    public sealed class UiEventSystemRef
    {
        public string Id { get; set; } = "";

        public string? Module { get; set; }

        public bool Created { get; set; }
    }

    public sealed class UiBuildResult
    {
        public int CreatedCount { get; set; }

        public int UpdatedCount { get; set; }

        /// <summary>In the order of the description, every element before its children.</summary>
        public List<UiElementRef> Elements { get; set; } = new List<UiElementRef>();

        /// <summary>Only for a canvas in a scene.</summary>
        public UiEventSystemRef? EventSystem { get; set; }

        /// <summary>What the agent should know although the call has succeeded.</summary>
        public List<string>? Notes { get; set; }
    }

    /// <summary>
    /// Turns a description into objects. First <see cref="Plan"/> finds for every node what is there already and everything that is wrong,
    /// without changing anything; only then the objects are made.
    /// </summary>
    internal sealed class UiBuilder
    {
        private static readonly UiNodeType[] WithText =
        {
            UiNodeType.Text, UiNodeType.Button, UiNodeType.Toggle, UiNodeType.InputField, UiNodeType.Dropdown
        };

        private static readonly UiNodeType[] WithSprite =
        {
            UiNodeType.Panel, UiNodeType.Image, UiNodeType.Button, UiNodeType.InputField, UiNodeType.Dropdown, UiNodeType.ScrollView, UiNodeType.List
        };

        private static readonly UiNodeType[] WithLayout =
        {
            UiNodeType.Canvas, UiNodeType.Panel, UiNodeType.Image, UiNodeType.Empty, UiNodeType.ScrollView, UiNodeType.List
        };

        private readonly ToolContext _context;
        private readonly bool _update;
        private readonly UiProblems _problems = new UiProblems();
        private readonly UiBuildResult _result = new UiBuildResult();

        private UiBuilder(ToolContext context, bool update)
        {
            _context = context;
            _update = update;
        }

        /// <exception cref="ToolException">The description is wrong. Nothing was changed.</exception>
        public static UiBuildResult Build(ToolContext context, string? parent, JObject root, bool update)
        {
            return new UiBuilder(context, update).Build(parent, root);
        }

        private UiBuildResult Build(string? parent, JObject source)
        {
            var node = UiNode.Parse(source, _problems);
            var container = parent != null ? FindContainer(parent, node.Type) : null;
            if (container == null && node.HasType && node.Type != UiNodeType.Canvas)
            {
                _problems.Add(
                    node.Place,
                    $"without 'parent' the root must be of the type canvas, not {UiNode.NameOf(node.Type)}",
                    hint: "Give an object below a Canvas in 'parent', or put the elements into a canvas.");
            }

            var step = Plan(node, new Place(container, null, false, container != null && HasLayout(container)), new HashSet<string>(StringComparer.Ordinal));
            _problems.Throw();
            if (NeedsTextMeshPro(node))
            {
                TmpResources.Require();
            }

            var go = Make(step, container != null ? container.transform : null);
            if (container != null && container.GetComponentInParent<ScrollRect>(true) is { } scroll && scroll.content == container.transform)
            {
                GrowContent(scroll, true);
            }

            if (step.RootCanvas)
            {
                ConnectInput(go);
            }

            SceneAccess.MarkDirty(go);
            ToolLog.Trace($"UI '{ToolLog.Short(go.name)}': {_result.CreatedCount} elements created, {_result.UpdatedCount} updated, "
                          + $"EventSystem {(_result.EventSystem == null ? "none" : _result.EventSystem.Created ? "created" : "present")}.");
            return _result;
        }

        // ----- The plan: nothing here changes an object. -----

        private GameObject FindContainer(string parent, UiNodeType rootType)
        {
            var found = SceneAccess.Editable(_context, _context.Objects.Resolve<GameObject>(parent), parent);
            var container = UiControls.ContainerOf(found);
            if (rootType == UiNodeType.Canvas)
            {
                return container;
            }

            // The root of a prefab need not be a canvas: the prefab is placed into one.
            var inPrefab = EditorSceneManager.IsPreviewScene(container.scene);
            if (!(container.transform is RectTransform) || (!inPrefab && container.GetComponentInParent<Canvas>(true) == null))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{parent}' cannot hold elements of a UI: it {(container.transform is RectTransform ? "is not below a Canvas" : "has no RectTransform")}. Nothing was changed.",
                    "Give a Canvas or an element below it, or make the root of the description a canvas.");
            }

            return container;
        }

        private Step Plan(UiNode node, Place place, HashSet<string> siblings)
        {
            var step = new Step(node);
            Match(step, place, siblings);
            var existing = step.Existing;
            step.RootCanvas = node.Type == UiNodeType.Canvas && !place.InNew
                              && (place.Container == null || place.Container.GetComponentInParent<Canvas>(true) == null);
            if (existing != null && !(existing.transform is RectTransform))
            {
                _problems.Add(node.Place, "the object with this name is no element of a UI: it has no RectTransform");
                return step;
            }

            PlanRect(step, place);
            PlanContent(step);
            PlanLayout(step);
            if (existing != null && existing.TryGetComponent<ScrollRect>(out var scroll) && scroll.content == null && (node.Layout != null || node.Children.Count > 0))
            {
                _problems.Add(
                    node.Place,
                    "the present ScrollRect has no content, which would hold its layout and its children",
                    hint: "Give it an object below its viewport with set_component_property, property m_Content.");
            }

            if (step.IsPart && node.Children.Count > 0)
            {
                _problems.Add(
                    node.Place,
                    "the children of a part of a new element cannot be described in the same call",
                    hint: "Create the element first, then describe the children with updateExisting: true.");
                return step;
            }

            var container = existing != null ? UiControls.ContainerOf(existing) : null;
            var inside = new Place(
                container, PartsOf(node, existing), existing == null,
                node.Layout != null || (container == null ? node.Type == UiNodeType.List : HasLayout(container)), node);
            var names = new HashSet<string>(StringComparer.Ordinal);
            inside.Named.UnionWith(node.Children.Where(c => c.HasName).Select(c => c.Name));
            foreach (var child in node.Children)
            {
                step.Children.Add(Plan(child, inside, names));
            }

            return step;
        }

        // What will be there when the children are made: the parts of a new element, or the label that an old one gets.
        private static IReadOnlyDictionary<string, UiNodeType>? PartsOf(UiNode node, GameObject? existing)
        {
            return existing == null ? UiControls.PartsOf(node)
                : node.Text != null && (node.Type == UiNodeType.Button || node.Type == UiNodeType.Toggle) && UiControls.LabelsOf(existing).Count == 0
                    ? new Dictionary<string, UiNodeType> { [UiControls.Label] = UiNodeType.Text }
                    : null;
        }

        // What the node is about: an object that is there, a part that its parent will bring with it, or something new.
        private void Match(Step step, Place place, HashSet<string> siblings)
        {
            var node = step.Node;
            var present = place.Container != null ? SceneAccess.ChildrenOf(place.Container.transform)
                : place.InNew ? new List<Transform>()
                : SceneManager.GetActiveScene().GetRootGameObjects().Select(g => g.transform).ToList();
            var parts = place.Parts;
            if (!node.HasName)
            {
                if (_update)
                {
                    _problems.Add(node.Path, "'name' is missing, and updateExisting finds the elements by their names");
                }

                var made = node.Name;
                for (var i = 1; siblings.Contains(node.Name) || place.Named.Contains(node.Name) || present.Any(t => t.name == node.Name) || parts?.ContainsKey(node.Name) == true; i++)
                {
                    node.Name = $"{made} ({i})";
                }
            }

            if (!siblings.Add(node.Name))
            {
                _problems.Add(
                    node.Place, "another element of the same parent has this name too", ToolErrorCodes.AmbiguousObject, "Give every element of one parent its own name.");
                return;
            }

            if (parts != null && parts.TryGetValue(node.Name, out var partType))
            {
                step.IsPart = true;
                if (!IsSame(node.Type, partType))
                {
                    _problems.Add(
                        node.Place,
                        $"this is the name of a part that a {UiNode.NameOf(place.Parent!.Type)} brings with it, of the type {UiNode.NameOf(partType)}, not {UiNode.NameOf(node.Type)}",
                        hint: "Give the element another name, or describe the part with its own type.");
                }

                return;
            }

            var found = present.Where(t => t.name == node.Name).ToList();
            if (found.Count == 0)
            {
                if (_update && place.Container == null && !place.InNew)
                {
                    LookInOtherScenes(node);
                }

                return;
            }

            if (!_update)
            {
                Note($"'{node.Name}' is created next to another object with this name. With updateExisting: true the present one would be changed.");
                return;
            }

            if (found.Count > 1)
            {
                _problems.Add(
                    node.Place,
                    $"{found.Count} objects have this name: {string.Join(", ", found.Take(5).Select(t => _context.Objects.GetId(t.gameObject)))}",
                    ToolErrorCodes.AmbiguousObject,
                    "Rename the objects, or describe only what is inside of the right one, with its id as 'parent'.");
                return;
            }

            step.Existing = found[0].gameObject;
            var types = UiControls.TypesOf(step.Existing);
            if (node.HasType && step.Existing.transform is RectTransform && !types.Contains(node.Type))
            {
                _problems.Add(
                    node.Place,
                    $"the present element is {(types.Count > 0 ? "of the type " + string.Join(" or ", types.Select(UiNode.NameOf)) : "something that build_ui does not make")}, "
                    + $"and its type cannot be changed to {UiNode.NameOf(node.Type)}",
                    hint: "Delete the element with delete_game_object first, or give the new one another name.");
            }
        }

        // A new screen goes into the active scene, so one with the same name in another scene would get a double.
        private void LookInOtherScenes(UiNode node)
        {
            var active = SceneManager.GetActiveScene();
            var scenes = SceneAccess.Loaded().Where(s => s != active && s.GetRootGameObjects().Any(g => g.name == node.Name)).Select(s => $"'{SceneAccess.NameOf(s)}'").ToList();
            if (scenes.Count > 0)
            {
                _problems.Add(
                    node.Place,
                    $"there is no root with this name in the active scene '{SceneAccess.NameOf(active)}', but there is one in the open scene {string.Join(", ", scenes)}",
                    hint: "Call set_active_scene with that scene to change the object there, or use updateExisting: false to create another one.");
            }
        }

        private void PlanRect(Step step, Place place)
        {
            var node = step.Node;
            var rect = node.Rect;
            var current = step.Existing != null ? RectValues.Of((RectTransform)step.Existing.transform) : (RectValues?)null;
            // One in the world has a place and a size like any other object.
            step.CoversScreen = step.RootCanvas
                                && !(step.Existing != null && step.Existing.TryGetComponent<Canvas>(out var canvas) && canvas.renderMode == RenderMode.WorldSpace);
            if (step.CoversScreen)
            {
                if (!rect.IsEmpty)
                {
                    _problems.Add(node.Place, "the root canvas always covers the whole screen: leave out 'anchor', 'offset', 'size' and 'pivot'");
                }

                return;
            }

            step.InLayout = place.HasLayout && !step.IsPart
                            && !(step.Existing != null && step.Existing.TryGetComponent<LayoutElement>(out var element) && element.ignoreLayout);
            if (step.InLayout)
            {
                if (rect.Anchor != null || rect.Position != null || rect.HasMargins)
                {
                    _problems.Add(node.Place, "the layout of its parent gives it its place: leave out 'anchor' and 'offset'");
                }

                step.Anchor = current is { } now && now.Anchor.Min == now.Anchor.Max ? now.Anchor : AnchorPresets.Center;
                return;
            }

            if (step.IsPart)
            {
                if (rect.Anchor == null && (rect.Position != null || rect.HasMargins || rect.HasSize))
                {
                    // Its anchors are known only when it is there, and then it is too late for an error.
                    _problems.Add(node.Place, "for a part of a new element 'offset' and 'size' need 'anchor' too");
                    return;
                }

                step.Anchor = rect.Anchor;
            }
            else
            {
                step.Anchor = rect.Anchor ?? current?.Anchor ?? DefaultAnchor(node);
            }

            if (step.Anchor is { } anchor)
            {
                foreach (var problem in AnchorPresets.Check(rect, anchor))
                {
                    _problems.Add(node.Place, problem);
                }
            }
        }

        private void PlanContent(Step step)
        {
            var node = step.Node;
            var type = UiNode.NameOf(node.Type);
            var existing = step.Existing;
            var style = node.Style;
            if (node.Text != null && !WithText.Contains(node.Type))
            {
                _problems.Add(node.Place, $"'text' is not for the type {type}", hint: "Add a child of the type text.");
            }

            if (style.HasText && !WithText.Contains(node.Type))
            {
                _problems.Add(node.Place, $"'fontSize', 'fontStyle', 'alignment' and 'font' are not for the type {type}");
            }
            else if (existing != null)
            {
                PlanTexts(node, existing);
            }
            else if (style.HasText && node.Text == null && !step.IsPart && (node.Type == UiNodeType.Button || node.Type == UiNodeType.Toggle))
            {
                _problems.Add(node.Place, $"the {type} has no label to style: give 'text' too");
            }

            if (style.Color != null && (node.Type == UiNodeType.Canvas || node.Type == UiNodeType.Empty))
            {
                _problems.Add(node.Place, $"'style.color' is not for the type {type}, which shows nothing", hint: "Use a panel for a background.");
            }
            else if (style.RaycastTarget != null && (node.Type == UiNodeType.Canvas || node.Type == UiNodeType.Empty || node.Type == UiNodeType.Slider))
            {
                _problems.Add(node.Place, $"'style.raycastTarget' is not for the type {type}");
            }
            else if ((style.Color != null || style.RaycastTarget != null) && existing != null && UiControls.ColoredOf(existing, node.Type) == null)
            {
                _problems.Add(node.Place, "the present element has no Image or text of its own that 'style' could change");
            }

            if (style.Font != null)
            {
                step.Font = Resolve(node, () => _context.Objects.Resolve<TMP_FontAsset>(style.Font));
            }

            if (node.Sprite == null)
            {
                return;
            }

            if (!WithSprite.Contains(node.Type))
            {
                _problems.Add(node.Place, $"'sprite' is not for the type {type}");
            }
            else if (existing != null && !existing.TryGetComponent<Image>(out _))
            {
                _problems.Add(node.Place, "the present element has no Image for 'sprite'");
            }
            else
            {
                step.Sprite = Resolve(node, () => FindSprite(node.Sprite));
            }
        }

        // The elements of other authors may lack what those of build_ui have.
        private void PlanTexts(UiNode node, GameObject existing)
        {
            if ((node.Text == null && !node.Style.HasText) || !UiControls.TypesOf(existing).Contains(node.Type))
            {
                return;
            }

            var texts = UiControls.TextsOf(existing, node.Type);
            if (node.Type == UiNodeType.Button || node.Type == UiNodeType.Toggle)
            {
                if (texts.Count > 1)
                {
                    _problems.Add(
                        node.Place,
                        $"it has {texts.Count} texts, and none of them alone is called '{UiControls.Label}'",
                        ToolErrorCodes.AmbiguousObject,
                        "Describe the text that is meant as a child, by its name.");
                }
                else if (texts.Count == 0 && node.Text == null)
                {
                    _problems.Add(node.Place, "it has no label to style: give 'text' too");
                }
            }
            else if (node.Type == UiNodeType.InputField && node.Text != null && !(existing.GetComponent<TMP_InputField>().placeholder is TMP_Text))
            {
                _problems.Add(node.Place, "'text' is the hint of an input field, and this one has no Placeholder for it");
            }
            else if (node.Style.HasText && texts.Count == 0)
            {
                _problems.Add(node.Place, "the present element has no text that 'style' could change");
            }
        }

        private void PlanLayout(Step step)
        {
            var node = step.Node;
            if (node.Layout == null)
            {
                return;
            }

            if (!WithLayout.Contains(node.Type))
            {
                _problems.Add(node.Place, $"'layout' is not for the type {UiNode.NameOf(node.Type)}", hint: "Put a panel or an empty element with the layout into it.");
                return;
            }

            if (node.Layout.Type == UiLayoutType.Grid && node.Layout.Fit == UiFit.Expand)
            {
                _problems.Add(node.Place, "the fit expand is not for a grid: all its cells have one size, that of the biggest child");
            }

            if (node.Layout.Fit == UiFit.Content && !node.IsScroll)
            {
                if (step.RootCanvas)
                {
                    _problems.Add(node.Place, "the fit content is not for the root canvas, which always has the size of the screen");
                }
                else if (step.Anchor is { } anchor && anchor.Min.x != anchor.Max.x && anchor.Min.y != anchor.Max.y)
                {
                    _problems.Add(
                        node.Place, "the fit content needs an anchor that is not stretched in both directions, because the size follows from the parent otherwise");
                }
            }
        }

        private T? Resolve<T>(UiNode node, Func<T> find)
            where T : Object
        {
            try
            {
                return find();
            }
            catch (ToolException e)
            {
                _problems.Add(node.Place, e);
                return null;
            }
        }

        // The main object of a picture is its texture, and the sprites are below it.
        private Sprite FindSprite(string reference)
        {
            var path = reference.Trim();
            if (!AssetDatabase.AssetPathExists(path) || AssetDatabase.IsValidFolder(path))
            {
                return _context.Objects.Resolve<Sprite>(reference);
            }

            var sprites = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToList();
            return sprites.Count == 1 ? sprites[0] : throw (sprites.Count == 0
                ? new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{path}' has no Sprite",
                    "For a picture set textureType to Sprite with set_import_settings first.")
                : new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"'{path}' has {sprites.Count} sprites: {string.Join(", ", sprites.Take(20).Select(s => $"{s.name} ({_context.Objects.GetId(s)})"))}{(sprites.Count > 20 ? ", ..." : "")}",
                    "Give the id of one in 'sprite'."));
        }

        private static UiAnchor DefaultAnchor(UiNode node)
        {
            var fills = node.Type == UiNodeType.Panel || node.Type == UiNodeType.Empty || node.Type == UiNodeType.Canvas;
            return fills && !node.Rect.HasSize && node.Rect.Position == null && node.Layout?.Fit != UiFit.Content ? AnchorPresets.Stretch : AnchorPresets.Center;
        }

        private static bool HasLayout(GameObject container)
        {
            return container.TryGetComponent<LayoutGroup>(out var group) && group.enabled;
        }

        private static bool IsSame(UiNodeType a, UiNodeType b)
        {
            return a == b || (IsImage(a) && IsImage(b));

            static bool IsImage(UiNodeType type)
            {
                return type == UiNodeType.Image || type == UiNodeType.Panel;
            }
        }

        // Such an element asks TMP_Settings for the font, and without the resources Unity opens a window.
        private static bool NeedsTextMeshPro(UiNode node)
        {
            return node.Type == UiNodeType.Text || node.Type == UiNodeType.InputField || node.Type == UiNodeType.Dropdown
                   || node.Text != null || node.Style.HasText || node.Children.Any(NeedsTextMeshPro);
        }

        // ----- The changes. Everything that was asked for is possible now. -----

        private GameObject Make(Step step, Transform? parent)
        {
            var node = step.Node;
            var go = step.Existing;
            var isNew = go == null && !step.IsPart;
            if (go == null)
            {
                go = step.IsPart
                    ? SceneAccess.ChildrenOf(parent!).First(t => t.name == node.Name).gameObject
                    : UiControls.NewObject(node.Name, parent, !step.ParentIsNew);
                if (isNew)
                {
                    UiControls.Fill(go, node, step.RootCanvas);
                }
            }

            // What this call has made needs no steps of its own.
            var target = new Target(_context, go, step.Existing != null);
            ApplyRect(step, target, isNew);
            ApplyText(step, target);
            ApplyStyle(step, target, isNew);
            if (node.Layout != null || (isNew && node.IsScroll))
            {
                ApplyLayout(step, target, isNew);
            }

            if (isNew)
            {
                _result.CreatedCount++;
            }
            else
            {
                _result.UpdatedCount++;
            }

            var inPrefab = SceneAccess.IsInPrefab(go);
            _result.Elements.Add(new UiElementRef
            {
                Id = _context.Objects.GetId(go),
                Name = go.name,
                Type = UiNode.NameOf(node.Type),
                Path = inPrefab ? null : ScenePaths.Of(go.transform),
                Created = isNew
            });
            var container = UiControls.ContainerOf(go).transform;
            foreach (var child in step.Children)
            {
                child.ParentIsNew = step.Existing == null;
                child.ParentHasLayout = node.Layout != null;
                Make(child, container);
            }

            if (step.Children.Count > 0 && go.TryGetComponent<ScrollRect>(out var scroll))
            {
                GrowContent(scroll, step.Existing != null);
            }

            return go;
        }

        // Without a layout nothing makes the content as long as what is in it, and the player cannot scroll to the rest.
        private static void GrowContent(ScrollRect scroll, bool isOld)
        {
            var content = scroll.content;
            if (HasLayout(content.gameObject) || (content.TryGetComponent<ContentSizeFitter>(out var own) && own.enabled))
            {
                return;
            }

            var children = SceneAccess.ChildrenOf(content).OfType<RectTransform>().Where(c => c.gameObject.activeSelf).ToList();
            foreach (var child in children.Where(c => c.TryGetComponent<ILayoutController>(out _)))
            {
                // Such a child gets its size from its own children, otherwise only at the next frame.
                LayoutRebuilder.ForceRebuildLayoutImmediate(child);
            }

            for (var axis = 0; axis < 2; axis++)
            {
                if (!(axis == 0 ? scroll.horizontal : scroll.vertical) || children.Count == 0)
                {
                    continue;
                }

                var length = Mathf.Ceil(children.Max(c => LengthFor(c, axis)) - 0.01f);
                if (length > content.rect.size[axis] + 0.5f)
                {
                    if (isOld)
                    {
                        Undo.RecordObject(content, "Change " + content.name);
                    }

                    content.SetSizeWithCurrentAnchors((RectTransform.Axis)axis, length);
                }
            }
        }

        // How long the parent must be for the child to be inside of it. The child moves when the parent grows, unless it is anchored to the edge.
        private static float LengthFor(RectTransform child, int axis)
        {
            var (low, high) = (child.anchorMin[axis], child.anchorMax[axis]);
            var below = low > 0 ? -child.offsetMin[axis] / low : 0;
            var above = high < 1 ? child.offsetMax[axis] / (1 - high) : 0;
            return Mathf.Max(below, above);
        }

        private void ApplyRect(Step step, Target target, bool isNew)
        {
            var wanted = step.Node.Rect;
            if (step.CoversScreen || (!isNew && wanted.IsEmpty))
            {
                return;
            }

            var rect = target.Change((RectTransform)target.Go.transform);
            var current = isNew ? (RectValues?)null : RectValues.Of(rect);
            AnchorPresets.Place(wanted, step.Anchor ?? current!.Value.Anchor, current, rect.rect.size, UiControls.DefaultSize(step.Node.Type)).WriteTo(rect);
            if (!step.InLayout || !wanted.HasSize)
            {
                return;
            }

            if (UiRectEditor.SizeInLayout(rect, wanted, step.ParentHasLayout, step.Node.Name, target.GetOrAdd<LayoutElement>) is { } note)
            {
                Note(note);
            }
        }

        private static void ApplyText(Step step, Target target)
        {
            var node = step.Node;
            if (node.Text != null)
            {
                switch (node.Type)
                {
                    case UiNodeType.InputField:
                        target.Change((TMP_Text)target.Go.GetComponent<TMP_InputField>().placeholder).text = node.Text;
                        break;
                    case UiNodeType.Dropdown:
                        var dropdown = target.Change(target.Go.GetComponent<TMP_Dropdown>());
                        // The dropdown changes these three when it shows the chosen option.
                        foreach (var shown in new Graphic[] { dropdown.captionText, dropdown.captionImage, dropdown.placeholder }.Where(g => g != null))
                        {
                            target.Change(shown);
                        }

                        dropdown.options = OptionsOf(node.Text.Split('\n').Select(o => o.Trim()).Where(o => o.Length > 0).ToList(), dropdown.options);
                        dropdown.SetValueWithoutNotify(dropdown.value);
                        dropdown.RefreshShownValue();
                        break;
                    default:
                        var text = UiControls.TextsOf(target.Go, node.Type).FirstOrDefault();
                        text = text != null ? target.Change(text) : UiControls.AddLabel(target.Go, node.Type, target.IsOld);
                        text.text = node.Text;
                        break;
                }
            }

            var style = node.Style;
            if (!style.HasText)
            {
                return;
            }

            foreach (var text in UiControls.TextsOf(target.Go, node.Type))
            {
                target.Change(text);
                text.font = step.Font != null ? step.Font : text.font;
                text.fontSize = style.FontSize ?? text.fontSize;
                text.fontStyle = style.FontStyle ?? text.fontStyle;
                if (style.Alignment is { } point)
                {
                    text.horizontalAlignment = point.x == 0 ? HorizontalAlignmentOptions.Left : point.x == 1 ? HorizontalAlignmentOptions.Center : HorizontalAlignmentOptions.Right;
                    text.verticalAlignment = point.y == 0 ? VerticalAlignmentOptions.Bottom : point.y == 1 ? VerticalAlignmentOptions.Middle : VerticalAlignmentOptions.Top;
                }
            }

            if (target.Go.TryGetComponent<TMP_InputField>(out var field) && (step.Font != null || style.FontSize != null))
            {
                // The field has both values too, for its texts.
                target.Change(field);
                field.fontAsset = step.Font != null ? step.Font : field.fontAsset;
                field.pointSize = style.FontSize ?? field.pointSize;
            }
        }

        // An option has a picture and a color too, of which the description knows nothing. They stay with the same text, or with a new text in the same place.
        private static List<TMP_Dropdown.OptionData> OptionsOf(List<string> texts, List<TMP_Dropdown.OptionData> old)
        {
            return texts.Select((text, i) =>
            {
                var same = old.FirstOrDefault(o => o.text == text) ?? (i < old.Count && !texts.Contains(old[i].text) ? old[i] : null);
                return same != null ? new TMP_Dropdown.OptionData(text, same.image, same.color) : new TMP_Dropdown.OptionData(text);
            }).ToList();
        }

        private static void ApplyStyle(Step step, Target target, bool isNew)
        {
            var node = step.Node;
            if (step.Sprite != null)
            {
                var image = target.Change(target.Go.GetComponent<Image>());
                image.sprite = step.Sprite;
                if (isNew || image.type == Image.Type.Simple || image.type == Image.Type.Sliced)
                {
                    // One that is filled or tiled by a present element is meant so, such as the bar of the health.
                    image.type = step.Sprite.border.sqrMagnitude > 0 ? Image.Type.Sliced : Image.Type.Simple;
                }

                if (isNew && node.Style.Color == null)
                {
                    // Not through the dark color of a panel.
                    image.color = Color.white;
                }
            }

            if (node.Style.Color == null && node.Style.RaycastTarget == null)
            {
                return;
            }

            var graphic = target.Change(UiControls.ColoredOf(target.Go, node.Type)!);
            graphic.raycastTarget = node.Style.RaycastTarget ?? graphic.raycastTarget;
            if (!(node.Style.Color is { } color))
            {
                return;
            }

            graphic.color = color;
            if (isNew && (node.Type == UiNodeType.Button || node.Type == UiNodeType.InputField || node.Type == UiNodeType.Dropdown))
            {
                foreach (var text in UiControls.TextsOf(target.Go, node.Type).Where(t => !(node.Type == UiNodeType.Dropdown && t.name != UiControls.Label)))
                {
                    var readable = UiControls.Readable(color);
                    text.color = new Color(readable.r, readable.g, readable.b, text.color.a);
                }
            }
        }

        private static void ApplyLayout(Step step, Target element, bool isNew)
        {
            var node = step.Node;
            var layout = node.Layout ?? (node.Type == UiNodeType.List ? new UiLayout { Type = UiLayoutType.Vertical } : null);
            if (layout == null)
            {
                // As long as the view. It grows with what is put into it.
                var view = ((RectTransform)element.Go.transform).rect.height;
                UiControls.SetContent(
                    element.Go.GetComponent<ScrollRect>().content, false, view > 0 ? view : UiControls.DefaultSize(node.Type).y);
                return;
            }

            var scroll = node.IsScroll ? element.Go.GetComponent<ScrollRect>() : null;
            var target = scroll != null ? new Target(element.Context, scroll.content.gameObject, element.IsOld) : element;
            var group = GroupOf(layout.Type, target, out var madeNow);
            ApplyPadding(layout, group);
            if (isNew && node.Type == UiNodeType.List && !layout.HasPadding)
            {
                group.padding = new RectOffset(UiControls.ListPadding, UiControls.ListPadding, UiControls.ListPadding, UiControls.ListPadding);
            }

            if (layout.ChildAlignment is { } point)
            {
                group.childAlignment = (TextAnchor)((2 - point.y) * 3 + point.x);
            }

            var horizontal = layout.Type == UiLayoutType.Horizontal;
            if (scroll != null && madeNow)
            {
                element.Change(scroll);
                scroll.horizontal = horizontal;
                scroll.vertical = !horizontal;
                var content = target.Change(scroll.content);
                UiControls.SetContent(content, horizontal, horizontal ? content.rect.width : content.rect.height);
                var length = target.GetOrAdd<ContentSizeFitter>();
                length.horizontalFit = horizontal ? ContentSizeFitter.FitMode.PreferredSize : ContentSizeFitter.FitMode.Unconstrained;
                length.verticalFit = horizontal ? ContentSizeFitter.FitMode.Unconstrained : ContentSizeFitter.FitMode.PreferredSize;
            }

            if (group is GridLayoutGroup grid)
            {
                grid.spacing = layout.Spacing ?? grid.spacing;
                ApplyCells(node, grid, madeNow);
            }
            else if (group is HorizontalOrVerticalLayoutGroup line)
            {
                line.spacing = layout.Spacing?.x ?? line.spacing;
                // Items of a list are as wide as the list, unless something else is asked.
                var fit = layout.Fit ?? (madeNow ? node.Type == UiNodeType.List ? UiFit.Expand : UiFit.None : (UiFit?)null);
                if (fit != null)
                {
                    // Along the way of the scrolling nothing can be filled.
                    line.childControlWidth = line.childForceExpandWidth = fit == UiFit.Expand && !(scroll != null && horizontal);
                    line.childControlHeight = line.childForceExpandHeight = fit == UiFit.Expand && !(scroll != null && !horizontal);
                }
            }

            if (scroll == null && layout.Fit != null)
            {
                FitToContent(target, layout.Fit == UiFit.Content);
            }
        }

        private static LayoutGroup GroupOf(UiLayoutType type, Target target, out bool madeNow)
        {
            var wanted = type == UiLayoutType.Vertical ? typeof(VerticalLayoutGroup)
                : type == UiLayoutType.Horizontal ? typeof(HorizontalLayoutGroup)
                : typeof(GridLayoutGroup);
            var old = target.Go.GetComponent<LayoutGroup>();
            madeNow = old == null || !wanted.IsInstanceOfType(old);
            if (!madeNow)
            {
                return target.Change(old!);
            }

            RectOffset? padding = null;
            var alignment = TextAnchor.UpperLeft;
            if (old != null)
            {
                // Only one layout per object is allowed. What both kinds have goes over to the new one.
                padding = new RectOffset(old.padding.left, old.padding.right, old.padding.top, old.padding.bottom);
                alignment = old.childAlignment;
                ComponentAccess.Remove(target.Context, old);
            }

            var group = (LayoutGroup)target.Add(wanted);
            group.padding = padding ?? group.padding;
            group.childAlignment = alignment;
            return group;
        }

        private static void ApplyPadding(UiLayout layout, LayoutGroup group)
        {
            if (!layout.HasPadding)
            {
                return;
            }

            // Another object: the group notices only that.
            group.padding = new RectOffset(
                Whole(layout.Left, group.padding.left), Whole(layout.Right, group.padding.right),
                Whole(layout.Top, group.padding.top), Whole(layout.Bottom, group.padding.bottom));

            static int Whole(float? value, int old)
            {
                return value != null ? Mathf.RoundToInt(value.Value) : old;
            }
        }

        private static void ApplyCells(UiNode node, GridLayoutGroup grid, bool madeNow)
        {
            var sizes = node.Children.Where(c => madeNow || c.Rect.HasSize)
                .Select(c => new Vector2(
                    c.Rect.Width ?? (madeNow ? UiControls.DefaultSize(c.Type).x : grid.cellSize.x),
                    c.Rect.Height ?? (madeNow ? UiControls.DefaultSize(c.Type).y : grid.cellSize.y)))
                .ToList();
            if (sizes.Count > 0)
            {
                grid.cellSize = new Vector2(sizes.Max(s => s.x), sizes.Max(s => s.y));
            }
        }

        private static void FitToContent(Target target, bool fit)
        {
            var present = target.Go.GetComponent<ContentSizeFitter>();
            if (!fit && present == null)
            {
                return;
            }

            var rect = (RectTransform)target.Go.transform;
            var outer = rect.parent != null ? rect.parent.GetComponent<HorizontalOrVerticalLayoutGroup>() : null;
            var fitter = target.GetOrAdd<ContentSizeFitter>();
            // Not where the size follows from the parent: the two would fight.
            fitter.horizontalFit = fit && rect.anchorMin.x == rect.anchorMax.x && !(outer != null && outer.childControlWidth)
                ? ContentSizeFitter.FitMode.PreferredSize : ContentSizeFitter.FitMode.Unconstrained;
            fitter.verticalFit = fit && rect.anchorMin.y == rect.anchorMax.y && !(outer != null && outer.childControlHeight)
                ? ContentSizeFitter.FitMode.PreferredSize : ContentSizeFitter.FitMode.Unconstrained;
        }

        private void ConnectInput(GameObject canvas)
        {
            if (EditorSceneManager.IsPreviewScene(canvas.scene))
            {
                Note("A prefab gets no EventSystem. The scene that uses it needs one, or nothing in the UI reacts.");
                return;
            }

            var all = UiEventSystem.InScenes();
            var system = all.FirstOrDefault(s => s.isActiveAndEnabled) ?? all.FirstOrDefault();
            var created = system == null;
            if (system == null)
            {
                system = UiEventSystem.Create(canvas.scene);
            }
            else if (!system.isActiveAndEnabled)
            {
                Note($"The EventSystem '{system.name}' is switched off. No other one was created, and nothing in the UI reacts until it is switched on.");
            }

            if (UiEventSystem.ModuleProblem(system) is { } problem)
            {
                Note(problem);
            }

            var module = system.GetComponent<UnityEngine.EventSystems.BaseInputModule>();
            _result.EventSystem = new UiEventSystemRef
            {
                Id = _context.Objects.GetId(system.gameObject), Module = module != null ? module.GetType().Name : null, Created = created
            };
        }

        private void Note(string text)
        {
            (_result.Notes ??= new List<string>()).Add(text);
        }

        /// <summary>Where a node goes.</summary>
        private sealed class Place
        {
            public Place(
                GameObject? container, IReadOnlyDictionary<string, UiNodeType>? parts, bool inNew, bool hasLayout, UiNode? parent = null)
            {
                Container = container;
                Parts = parts;
                InNew = inNew;
                HasLayout = hasLayout;
                Parent = parent;
            }

            /// <summary>The object that gets the element as a child; null when it does not exist yet, and for a root of the scene.</summary>
            public GameObject? Container { get; }

            /// <summary>The element above does not exist yet.</summary>
            public bool InNew { get; }

            /// <summary>What the element above will have when its children are made, by name, although it is not there now.</summary>
            public IReadOnlyDictionary<string, UiNodeType>? Parts { get; }

            /// <summary>The names that the description gives to the children; those without a name get others.</summary>
            public HashSet<string> Named { get; } = new HashSet<string>(StringComparer.Ordinal);

            /// <summary>The element above; null for the root of the description.</summary>
            public UiNode? Parent { get; }

            public bool HasLayout { get; }
        }

        private sealed class Step
        {
            public Step(UiNode node)
            {
                Node = node;
            }

            public UiNode Node { get; }

            public GameObject? Existing { get; set; }

            /// <summary>It comes with its parent, which does not exist yet.</summary>
            public bool IsPart { get; set; }

            public bool RootCanvas { get; set; }

            /// <summary>Unity gives it the size of the screen.</summary>
            public bool CoversScreen { get; set; }

            public bool InLayout { get; set; }

            /// <summary>Null for a part that keeps its anchors.</summary>
            public UiAnchor? Anchor { get; set; }

            public Sprite? Sprite { get; set; }

            public TMP_FontAsset? Font { get; set; }

            /// <summary>Set when the parent is made.</summary>
            public bool ParentIsNew { get; set; }

            /// <summary>The description gives the parent a layout, set when the parent is made.</summary>
            public bool ParentHasLayout { get; set; }

            public List<Step> Children { get; } = new List<Step>();
        }

        /// <summary>An object that is changed; Undo has to learn of every change when the object was there before the call.</summary>
        private sealed class Target
        {
            public Target(ToolContext context, GameObject go, bool isOld)
            {
                Context = context;
                Go = go;
                IsOld = isOld;
            }

            public ToolContext Context { get; }

            public GameObject Go { get; }

            public bool IsOld { get; }

            public T Change<T>(T component)
                where T : Component
            {
                if (IsOld)
                {
                    Undo.RecordObject(component, "Change " + component.name);
                }

                return component;
            }

            public Component Add(Type type)
            {
                return IsOld ? ComponentAccess.Add(Context, Go, type) : Go.AddComponent(type);
            }

            public T GetOrAdd<T>()
                where T : Component
            {
                return Go.TryGetComponent<T>(out var present) ? Change(present) : (T)Add(typeof(T));
            }
        }
    }
}
