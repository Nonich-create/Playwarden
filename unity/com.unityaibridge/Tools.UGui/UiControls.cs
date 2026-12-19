#nullable enable

using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>
    /// The objects and components of which each type of element is made, and the way to recognize them again. The parts are those of the menu
    /// GameObject > UI of Unity, with sizes for a screen of 1920 x 1080. Creating them by that menu would register every part with Undo in
    /// the active scene, also for an element of a prefab.
    /// </summary>
    internal static class UiControls
    {
        public const string Label = "Label";

        public const float TextSize = 32;

        /// <summary>In a new list, so that the items do not stand at the very edge of its background.</summary>
        public const int ListPadding = 8;

        private const float LabelSize = 28;
        private const float BoxSize = 40;
        private const float ItemHeight = 52;

        private static readonly Color Dark = new Color32(50, 50, 50, 255);
        private static readonly Color PanelColor = new Color(0, 0, 0, 0.6f);

        private static readonly Dictionary<string, UiNodeType> NoParts = new Dictionary<string, UiNodeType>();

        /// <summary>The size of a new element where the description gives none.</summary>
        public static Vector2 DefaultSize(UiNodeType type)
        {
            switch (type)
            {
                case UiNodeType.Panel:
                    return new Vector2(400, 300);
                case UiNodeType.Text:
                    return new Vector2(400, 50);
                case UiNodeType.Button:
                    return new Vector2(240, 64);
                case UiNodeType.Toggle:
                    return new Vector2(240, BoxSize);
                case UiNodeType.Slider:
                    return new Vector2(320, 30);
                case UiNodeType.InputField:
                case UiNodeType.Dropdown:
                    return new Vector2(320, 60);
                case UiNodeType.ScrollView:
                case UiNodeType.List:
                    return new Vector2(400, 400);
                default:
                    return new Vector2(100, 100);
            }
        }

        /// <summary>The objects that a new element brings with it directly below it. A child with such a name describes the part.</summary>
        public static IReadOnlyDictionary<string, UiNodeType> PartsOf(UiNode node)
        {
            switch (node.Type)
            {
                case UiNodeType.Button when node.Text != null:
                    return new Dictionary<string, UiNodeType> { [Label] = UiNodeType.Text };
                case UiNodeType.Toggle:
                    var parts = new Dictionary<string, UiNodeType> { ["Background"] = UiNodeType.Image };
                    if (node.Text != null)
                    {
                        parts[Label] = UiNodeType.Text;
                    }

                    return parts;
                case UiNodeType.Slider:
                    return new Dictionary<string, UiNodeType>
                    {
                        ["Background"] = UiNodeType.Image, ["Fill Area"] = UiNodeType.Empty, ["Handle Slide Area"] = UiNodeType.Empty
                    };
                case UiNodeType.InputField:
                    return new Dictionary<string, UiNodeType> { ["Text Area"] = UiNodeType.Empty };
                case UiNodeType.Dropdown:
                    return new Dictionary<string, UiNodeType>
                    {
                        [Label] = UiNodeType.Text, ["Arrow"] = UiNodeType.Image, ["Template"] = UiNodeType.ScrollView
                    };
                default:
                    return NoParts;
            }
        }

        /// <summary>What an existing object can be; an image and a panel are made of the same component. Empty for something that build_ui does not make.</summary>
        public static IReadOnlyList<UiNodeType> TypesOf(GameObject go)
        {
            if (go.TryGetComponent<Canvas>(out _))
            {
                return new[] { UiNodeType.Canvas };
            }

            if (go.TryGetComponent<ScrollRect>(out var scroll))
            {
                return scroll.content != null && scroll.content.TryGetComponent<LayoutGroup>(out _)
                    ? new[] { UiNodeType.ScrollView, UiNodeType.List }
                    : new[] { UiNodeType.ScrollView };
            }

            if (go.TryGetComponent<Selectable>(out var selectable))
            {
                return selectable switch
                {
                    Button _ => new[] { UiNodeType.Button },
                    Toggle _ => new[] { UiNodeType.Toggle },
                    Slider _ => new[] { UiNodeType.Slider },
                    TMP_InputField _ => new[] { UiNodeType.InputField },
                    TMP_Dropdown _ => new[] { UiNodeType.Dropdown },
                    _ => new UiNodeType[0]
                };
            }

            if (go.TryGetComponent<Graphic>(out var graphic))
            {
                return graphic switch
                {
                    TMP_Text _ => new[] { UiNodeType.Text },
                    Image _ => new[] { UiNodeType.Panel, UiNodeType.Image },
                    _ => new UiNodeType[0]
                };
            }

            return new[] { UiNodeType.Empty };
        }

        /// <summary>The object that holds the children of an element: for something that scrolls its content.</summary>
        public static GameObject ContainerOf(GameObject go)
        {
            return go.TryGetComponent<ScrollRect>(out var scroll) && scroll.content != null ? scroll.content.gameObject : go;
        }

        /// <summary>The texts of which 'style' sets the font; more than one for an input field and a dropdown.</summary>
        public static List<TMP_Text> TextsOf(GameObject go, UiNodeType type)
        {
            var texts = new List<TMP_Text?>();
            switch (type)
            {
                case UiNodeType.Text:
                    texts.Add(go.GetComponent<TMP_Text>());
                    break;
                case UiNodeType.Button:
                case UiNodeType.Toggle:
                    texts.AddRange(LabelsOf(go));
                    break;
                case UiNodeType.InputField when go.TryGetComponent<TMP_InputField>(out var field):
                    texts.Add(field.textComponent);
                    texts.Add(field.placeholder as TMP_Text);
                    break;
                case UiNodeType.Dropdown when go.TryGetComponent<TMP_Dropdown>(out var dropdown):
                    texts.Add(dropdown.captionText);
                    texts.Add(dropdown.itemText);
                    break;
            }

            return texts.Where(t => t != null).Select(t => t!).ToList();
        }

        /// <summary>The label of a button or a toggle: the one with that name, or else every text directly below it.</summary>
        public static List<TMP_Text> LabelsOf(GameObject go)
        {
            var texts = SceneAccess.ChildrenOf(go.transform).Select(c => c.GetComponent<TMP_Text>()).Where(t => t != null).ToList();
            var named = texts.Where(t => t.name == Label).ToList();
            return named.Count == 1 ? named : texts;
        }

        /// <summary>What 'style.color' changes. Null when an object made by somebody else has nothing of the kind.</summary>
        public static Graphic? ColoredOf(GameObject go, UiNodeType type)
        {
            switch (type)
            {
                case UiNodeType.Toggle:
                    return go.TryGetComponent<Toggle>(out var toggle) ? toggle.targetGraphic : null;
                case UiNodeType.Slider:
                    return go.TryGetComponent<Slider>(out var slider) && slider.fillRect != null ? slider.fillRect.GetComponent<Graphic>() : null;
                default:
                    return go.GetComponent<Graphic>();
            }
        }

        /// <summary>A new object with a RectTransform only.</summary>
        /// <param name="name">The name of the object.</param>
        /// <param name="parent">Null for a root of the active scene.</param>
        /// <param name="register">Needed for the topmost new object: an undo removes everything below with it.</param>
        public static GameObject NewObject(string name, Transform? parent, bool register)
        {
            var go = new GameObject(name, typeof(RectTransform));
            if (parent != null && go.scene != parent.gameObject.scene)
            {
                // Before Undo learns of it: the active scene must not count as changed.
                SceneManager.MoveGameObjectToScene(go, parent.gameObject.scene);
            }

            if (register)
            {
                Undo.RegisterCreatedObjectUndo(go, "Create " + name);
            }

            if (parent != null)
            {
                go.transform.SetParent(parent, false);
                go.layer = parent.gameObject.layer;
            }

            return go;
        }

        /// <summary>Gives a new object the components and the parts of its type.</summary>
        /// <param name="go">The new object.</param>
        /// <param name="node">Its description, of which only what decides about the parts is read.</param>
        /// <param name="rootCanvas">A canvas that is not inside of another one.</param>
        public static void Fill(GameObject go, UiNode node, bool rootCanvas)
        {
            switch (node.Type)
            {
                case UiNodeType.Canvas:
                    FillCanvas(go, rootCanvas);
                    break;
                case UiNodeType.Panel:
                    AddImage(go, "Background", PanelColor);
                    break;
                case UiNodeType.Image:
                    go.AddComponent<Image>();
                    break;
                case UiNodeType.Text:
                    AddText(go, "", TextSize, Color.white);
                    break;
                case UiNodeType.Button:
                    go.AddComponent<Button>().targetGraphic = AddImage(go, "UISprite", Color.white);
                    break;
                case UiNodeType.Toggle:
                    FillToggle(go);
                    break;
                case UiNodeType.Slider:
                    FillSlider(go);
                    break;
                case UiNodeType.InputField:
                    FillInputField(go);
                    break;
                case UiNodeType.Dropdown:
                    FillDropdown(go);
                    break;
                case UiNodeType.ScrollView:
                case UiNodeType.List:
                    FillScroll(go);
                    break;
            }
        }

        /// <summary>The label of a button or a toggle that has none yet.</summary>
        public static TMP_Text AddLabel(GameObject go, UiNodeType type, bool register)
        {
            var label = NewObject(Label, go.transform, register);
            var toggle = type == UiNodeType.Toggle;
            Stretch(label, toggle ? BoxSize + 12 : 8, 4, toggle ? 0 : 8, 4);
            var text = AddText(label, "", LabelSize, toggle ? Color.white : Dark);
            text.alignment = toggle ? TextAlignmentOptions.Left : TextAlignmentOptions.Center;
            // A click on the label of a toggle counts; behind that of a button is its picture.
            text.raycastTarget = toggle;
            return text;
        }

        /// <summary>White on a dark color, dark on a light one.</summary>
        public static Color Readable(Color background)
        {
            return background.grayscale < 0.5f ? Color.white : Dark;
        }

        private static void FillCanvas(GameObject go, bool rootCanvas)
        {
            var canvas = go.AddComponent<Canvas>();
            if (rootCanvas)
            {
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                var scaler = go.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);
                scaler.matchWidthOrHeight = 0.5f;
                if (LayerMask.NameToLayer("UI") is var layer && layer >= 0)
                {
                    go.layer = layer;
                }
            }

            go.AddComponent<GraphicRaycaster>();
        }

        private static void FillToggle(GameObject go)
        {
            var box = Part("Background", go);
            Put(box, new Vector2(0, 0.5f), new Vector2(0, 0.5f), Vector2.zero, new Vector2(BoxSize, BoxSize));
            var mark = Part("Checkmark", box);
            Stretch(mark, 6, 6, 6, 6);
            var toggle = go.AddComponent<Toggle>();
            toggle.targetGraphic = AddImage(box, "UISprite", Color.white);
            toggle.graphic = AddImage(mark, "Checkmark", Color.white, Image.Type.Simple);
            toggle.isOn = true;
        }

        private static void FillSlider(GameObject go)
        {
            var background = Part("Background", go);
            Span(background, new Vector2(0, 0.25f), new Vector2(1, 0.75f), Vector2.zero);
            AddImage(background, "Background", Color.white);
            var fillArea = Part("Fill Area", go);
            Span(fillArea, new Vector2(0, 0.25f), new Vector2(1, 0.75f), new Vector2(-20, 0));
            fillArea.GetComponent<RectTransform>().anchoredPosition = new Vector2(-5, 0);
            var fill = Part("Fill", fillArea);
            fill.GetComponent<RectTransform>().sizeDelta = new Vector2(10, 0);
            AddImage(fill, "UISprite", Color.white);
            var handleArea = Part("Handle Slide Area", go);
            Span(handleArea, Vector2.zero, Vector2.one, new Vector2(-20, 0));
            var handle = Part("Handle", handleArea);
            handle.GetComponent<RectTransform>().sizeDelta = new Vector2(30, 0);

            var slider = go.AddComponent<Slider>();
            slider.targetGraphic = AddImage(handle, "Knob", Color.white, Image.Type.Simple);
            slider.fillRect = fill.GetComponent<RectTransform>();
            slider.handleRect = handle.GetComponent<RectTransform>();
            slider.direction = Slider.Direction.LeftToRight;
        }

        private static void FillInputField(GameObject go)
        {
            var image = AddImage(go, "InputFieldBackground", Color.white);
            var area = Part("Text Area", go);
            Stretch(area, 12, 8, 12, 8);
            area.AddComponent<RectMask2D>().padding = new Vector4(-8, -5, -8, -5);

            var hint = Part("Placeholder", area);
            Stretch(hint, 0, 0, 0, 0);
            var placeholder = AddText(hint, "", LabelSize, new Color(Dark.r, Dark.g, Dark.b, 0.5f));
            placeholder.fontStyle = FontStyles.Italic;
            placeholder.textWrappingMode = TextWrappingModes.NoWrap;
            placeholder.alignment = TextAlignmentOptions.Left;
            // The field measures what is typed, not the hint.
            hint.AddComponent<LayoutElement>().ignoreLayout = true;

            var typed = Part("Text", area);
            Stretch(typed, 0, 0, 0, 0);
            var text = AddText(typed, "", LabelSize, Dark);
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.alignment = TextAlignmentOptions.Left;

            var field = go.AddComponent<TMP_InputField>();
            field.targetGraphic = image;
            field.textViewport = area.GetComponent<RectTransform>();
            field.textComponent = text;
            field.placeholder = placeholder;
            field.fontAsset = text.font;
            field.pointSize = LabelSize;
        }

        private static void FillDropdown(GameObject go)
        {
            var image = AddImage(go, "UISprite", Color.white);
            var label = Part(Label, go);
            Stretch(label, 14, 4, 44, 4);
            var caption = AddText(label, "", LabelSize, Dark);
            caption.alignment = TextAlignmentOptions.Left;
            var arrow = Part("Arrow", go);
            Put(arrow, new Vector2(1, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-24, 0), new Vector2(28, 28));
            AddImage(arrow, "DropdownArrow", Color.white, Image.Type.Simple);

            // The list that opens. TMP_Dropdown copies it and makes an item for every option.
            var template = Part("Template", go);
            var templateRect = template.GetComponent<RectTransform>();
            templateRect.anchorMin = Vector2.zero;
            templateRect.anchorMax = new Vector2(1, 0);
            templateRect.pivot = new Vector2(0.5f, 1);
            templateRect.sizeDelta = new Vector2(0, ItemHeight * 5);
            AddImage(template, "UISprite", Color.white);
            var viewport = Part("Viewport", template);
            Stretch(viewport, 4, 4, 4, 4);
            viewport.AddComponent<RectMask2D>();
            var content = Part("Content", viewport);
            SetContent(content.GetComponent<RectTransform>(), false, ItemHeight + 8);
            var scroll = template.AddComponent<ScrollRect>();
            scroll.content = content.GetComponent<RectTransform>();
            scroll.viewport = viewport.GetComponent<RectTransform>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = ItemHeight;

            var item = Part("Item", content);
            var itemRect = item.GetComponent<RectTransform>();
            itemRect.anchorMin = new Vector2(0, 0.5f);
            itemRect.anchorMax = new Vector2(1, 0.5f);
            itemRect.sizeDelta = new Vector2(0, ItemHeight);
            var itemBackground = Part("Item Background", item);
            Stretch(itemBackground, 0, 0, 0, 0);
            var itemMark = Part("Item Checkmark", item);
            Put(itemMark, new Vector2(0, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(22, 0), new Vector2(28, 28));
            var itemLabel = Part("Item Label", item);
            Stretch(itemLabel, 44, 2, 10, 2);
            var itemText = AddText(itemLabel, "", LabelSize, Dark);
            itemText.alignment = TextAlignmentOptions.Left;
            var toggle = item.AddComponent<Toggle>();
            toggle.targetGraphic = itemBackground.AddComponent<Image>();
            toggle.targetGraphic.color = new Color32(245, 245, 245, 255);
            toggle.graphic = AddImage(itemMark, "Checkmark", Color.white, Image.Type.Simple);
            toggle.isOn = true;

            var dropdown = go.AddComponent<TMP_Dropdown>();
            dropdown.targetGraphic = image;
            dropdown.template = templateRect;
            dropdown.captionText = caption;
            dropdown.itemText = itemText;
            template.SetActive(false);
        }

        private static void FillScroll(GameObject go)
        {
            AddImage(go, "Background", PanelColor);
            var viewport = Part("Viewport", go);
            Stretch(viewport, 0, 0, 0, 0);
            viewport.AddComponent<RectMask2D>();
            var content = Part("Content", viewport);
            SetContent(content.GetComponent<RectTransform>(), false, DefaultSize(UiNodeType.ScrollView).y);
            var scroll = go.AddComponent<ScrollRect>();
            scroll.content = content.GetComponent<RectTransform>();
            scroll.viewport = viewport.GetComponent<RectTransform>();
            scroll.horizontal = false;
            scroll.scrollSensitivity = 30;
        }

        /// <summary>As wide as the view and as long as needed, or the other way round.</summary>
        public static void SetContent(RectTransform content, bool horizontal, float length)
        {
            var anchor = horizontal ? AnchorPresets.StretchLeft : AnchorPresets.StretchTop;
            new RectValues { Anchor = anchor, Pivot = anchor.Pivot, SizeDelta = horizontal ? new Vector2(length, 0) : new Vector2(0, length) }.WriteTo(content);
        }

        private static GameObject Part(string name, GameObject parent)
        {
            return NewObject(name, parent.transform, false);
        }

        private static Image AddImage(GameObject go, string sprite, Color color, Image.Type type = Image.Type.Sliced)
        {
            var image = go.AddComponent<Image>();
            image.sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>($"UI/Skin/{sprite}.psd");
            image.type = type;
            image.color = color;
            return image;
        }

        private static TextMeshProUGUI AddText(GameObject go, string value, float size, Color color)
        {
            var text = go.AddComponent<TextMeshProUGUI>();
            text.text = value;
            text.fontSize = size;
            text.color = color;
            // A text that takes clicks takes them from what is behind it.
            text.raycastTarget = false;
            return text;
        }

        private static void Stretch(GameObject go, float left, float top, float right, float bottom)
        {
            AnchorPresets.Place(
                new UiRect { Left = left, Top = top, Right = right, Bottom = bottom }, AnchorPresets.Stretch, null, default, default)
                .WriteTo(go.GetComponent<RectTransform>());
        }

        private static void Span(GameObject go, Vector2 min, Vector2 max, Vector2 sizeDelta)
        {
            new RectValues { Anchor = new UiAnchor(min, max), Pivot = new Vector2(0.5f, 0.5f), SizeDelta = sizeDelta }.WriteTo(go.GetComponent<RectTransform>());
        }

        private static void Put(GameObject go, Vector2 anchor, Vector2 pivot, Vector2 position, Vector2 size)
        {
            new RectValues { Anchor = new UiAnchor(anchor, anchor), Pivot = pivot, Position = position, SizeDelta = size }
                .WriteTo(go.GetComponent<RectTransform>());
        }
    }
}
