#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TMPro;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>One probable mistake of a screen.</summary>
    public sealed class UiFinding
    {
        /// <summary>OFF_SCREEN, OVERLAP, TEXT_OVERFLOW, NO_EVENT_SYSTEM, WRONG_INPUT_MODULE, MISSING_FONT or ZERO_SIZE.</summary>
        public string Code { get; set; } = "";

        /// <summary>The path of the object in the scene, as other tools take it; the id when no path leads to it.</summary>
        public string Path { get; set; } = "";

        public string Id { get; set; } = "";

        /// <summary>For OVERLAP the element that lies below.</summary>
        public string? Other { get; set; }

        /// <summary>What is wrong, with the numbers of the first of the resolutions.</summary>
        public string Message { get; set; } = "";

        /// <summary>The resolutions at which it happens, such as 1080x2400; left out when it does not depend on them.</summary>
        public List<string>? Resolutions { get; set; }
    }

    public sealed class UiValidationResult
    {
        /// <summary>The topmost Canvas that was laid out.</summary>
        public string Canvas { get; set; } = "";

        /// <summary>How many elements were looked at.</summary>
        public int Checked { get; set; }

        /// <summary>How many findings there are; 0 means that no mistake of these kinds was found.</summary>
        public int Total { get; set; }

        public List<UiFinding> Findings { get; set; } = new List<UiFinding>();

        public string? NextCursor { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Finds mistakes of layout in a copy of a uGUI screen. It rather overlooks a doubtful case than reports what is deliberate.</summary>
    internal static class UiValidator
    {
        public const string OffScreen = "OFF_SCREEN";
        public const string Overlap = "OVERLAP";
        public const string TextOverflow = "TEXT_OVERFLOW";
        public const string NoEventSystem = "NO_EVENT_SYSTEM";
        public const string WrongInputModule = "WRONG_INPUT_MODULE";
        public const string MissingFont = "MISSING_FONT";
        public const string ZeroSize = "ZERO_SIZE";

        public const int MaxResolutions = 10;

        // Pixels that nobody sees.
        private const float Tolerance = 2;

        // Elements may touch: an overlap counts from this part of the smaller one.
        private const float MinOverlap = 0.05f;

        // An element with this many times the area of another one is a ground for it.
        private const float Ground = 4;

        // A ground this opaque divides what is below from what is above it, such as the dimmer of a popup; one of the other kind hides it.
        private const float Dims = 0.3f;
        private const float Hides = 0.9f;

        // Parts of the size of the font. Above the letters and below them is empty space that may stick out.
        private const float TextToleranceX = 0.05f;
        internal const float TextToleranceY = 0.2f;

        public static UiValidationResult Validate(
            ToolContext context, GameObject root, string reference, IReadOnlyList<Vector2Int> resolutions, int limit, string? cursor, bool? textsWork = null)
        {
            var page = Paging.Parse(limit, cursor);
            var canvas = UGuiCopy.ScreenOf(root, reference);
            var withTexts = textsWork ?? (!UGuiCopy.HasTexts(canvas) || TmpResources.Settings() != null);
            var findings = new FindingList(context);
            var count = 0;
            string? remark = null;
            for (var i = 0; i < resolutions.Count; i++)
            {
                var size = resolutions[i];
                using var copy = UGuiCopy.Make(canvas, root, size.x, size.y, withTexts);
                var screen = new CopiedScreen(copy, size, root.transform);
                if (i == 0)
                {
                    remark = copy.Remark();
                    count = screen.Elements.Count(e => e.Asked);
                    CheckInput(screen, canvas, findings);
                    CheckFonts(screen, withTexts, findings);
                }

                findings.Resolution = $"{size.x}x{size.y}";
                CheckZeroSize(screen, findings);
                CheckOffScreen(screen, findings);
                CheckTextOverflow(screen, findings);
                CheckOverlap(screen, findings);
                findings.Resolution = null;
            }

            ToolLog.Trace($"validate_ui '{ToolLog.Short(canvas.name)}': {count} elements at {resolutions.Count} resolutions, {findings.All.Count} findings "
                          + $"({string.Join(", ", findings.All.GroupBy(f => f.Code).Select(g => $"{g.Key} {g.Count()}"))}), request {context.RequestId}.");
            var notes = new[]
            {
                UGuiCapture.IsHidden(root, canvas) ? $"'{root.name}' is switched off in the scene; it was checked as if it was on." : null,
                withTexts ? null : "Without the resources of TextMesh Pro the sizes of the texts are not known, so the places of other elements may be wrong too.",
                remark,
                OtherScreens.Note(canvas, "Checked alone, though the player sees on the same display also")
            }.Where(n => n != null).ToList();
            return new UiValidationResult
            {
                Canvas = ScenePaths.Of(canvas.transform) ?? context.Objects.GetId(canvas.gameObject),
                Checked = count,
                Total = findings.All.Count,
                Findings = Paging.Slice(findings.All, page, out var next),
                NextCursor = next,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null
            };
        }

        // ----- what does not depend on the resolution -----

        private static void CheckInput(CopiedScreen screen, Canvas canvas, FindingList findings)
        {
            if (!screen.Elements.Any(e => e.Asked && (e.Control != null || e.Scroll != null)))
            {
                return;
            }

            var all = UiEventSystem.InScenes();
            var working = all.Where(s => s.isActiveAndEnabled).ToList();
            if (working.Count == 0)
            {
                findings.Add(NoEventSystem, (RectTransform)canvas.transform, all.Count == 0
                    ? "The open scenes have no EventSystem, so nothing on this screen reacts to a click or a touch, unless another scene that the game loads brings one. build_ui adds it with a new canvas."
                    : $"The EventSystem '{all[0].name}' is switched off, so nothing on this screen reacts to a click or a touch.");
                return;
            }

            var problems = working.Select(s => (System: s, Problem: UiEventSystem.ModuleProblem(s))).ToList();
            if (problems.All(p => p.Problem != null))
            {
                findings.Add(WrongInputModule, problems[0].System.transform, problems[0].Problem!);
            }
        }

        private static void CheckFonts(CopiedScreen screen, bool withTexts, FindingList findings)
        {
            if (!withTexts)
            {
                foreach (var element in screen.Elements.Where(e => e.Original.TryGetComponent<TMP_Text>(out _)))
                {
                    findings.Add(MissingFont, element, "The project does not have the resources of TextMesh Pro, so this text is not drawn. import_tmp_resources adds them.");
                }
            }

            foreach (var element in screen.Elements.Where(e => e.Asked && e.IsVisible))
            {
                switch (element.Graphic)
                {
                    case Text legacy when legacy.font == null:
                        findings.Add(MissingFont, element.Original, "The Text has no font, so nothing of it is drawn.");
                        break;
                    case TMP_Text text when text.font == null:
                        findings.Add(MissingFont, element.Original, "The text has no font asset, and TextMesh Pro has no default one, so nothing of it is drawn.");
                        break;
                    case TMP_Text text:
                        var missing = MissingLetters(text);
                        if (missing.Count > 0)
                        {
                            findings.Add(
                                MissingFont, element.Original,
                                $"The font '{text.font.name}' and its fallbacks have no {(missing.Count == 1 ? "letter" : "letters")} {string.Join(" ", missing.Take(10))}"
                                + $"{(missing.Count > 10 ? " ..." : "")}: a square is drawn instead. Use a font asset that has them, or add one to its fallbacks.");
                        }

                        break;
                }
            }
        }

        // The text was drawn already, so a dynamic font has by now every letter it can have.
        private static List<string> MissingLetters(TMP_Text text)
        {
            // Not GetParsedText: the squares have replaced the letters there.
            var written = text.richText ? Regex.Replace(text.text, "<[^<>]+>", "") : text.text;
            if (string.IsNullOrEmpty(written) || text.font.HasCharacters(written, out uint[] missing, true) || missing == null)
            {
                return new List<string>();
            }

            var emoji = TMP_Settings.emojiFallbackTextAssets is { Count: > 0 };
            return missing.Distinct().Where(c => !IsInvisible(c) && !(emoji && c >= 0x2190))
                .Select(c => $"{char.ConvertFromUtf32((int)c)} (U+{c:X4})").ToList();
        }

        private static bool IsInvisible(uint letter)
        {
            return letter > 0x10FFFF || (letter >= 0xD800 && letter <= 0xDFFF)
                   || letter < 0x21 || letter == 0xA0 || letter == 0xAD || (letter >= 0x7F && letter < 0xA0) || (letter >= 0x2000 && letter <= 0x200F)
                   || (letter >= 0x2028 && letter <= 0x202F) || (letter >= 0x205F && letter <= 0x206F) || (letter >= 0xFE00 && letter <= 0xFE0F) || letter == 0xFEFF
                   // Where TextMesh Pro keeps the pictures inside of a text.
                   || (letter >= 0xE000 && letter <= 0xF8FF);
        }

        // ----- what depends on it -----

        private static void CheckZeroSize(CopiedScreen screen, FindingList findings)
        {
            var stretched = new HashSet<RectTransform?>(screen.Elements.SelectMany(e => e.Control switch
            {
                // The value of the control gives them their size.
                Slider slider => new[] { slider.fillRect, slider.handleRect },
                Scrollbar bar => new[] { bar.handleRect },
                _ => new RectTransform?[0]
            }));
            foreach (var element in screen.Elements.Where(e => e.LacksSize && !stretched.Contains(e.Rect)))
            {
                if (element.IsTopmost(e => e.LacksSize))
                {
                    var size = element.Rect.rect.size;
                    findings.Add(
                        ZeroSize, element,
                        $"The size is {Round(size.x)}x{Round(size.y)}, so it is not seen and cannot be clicked."
                        + (size.x < 0 || size.y < 0 ? " The margins are bigger than the parent." : ""));
                }
            }
        }

        private static void CheckOffScreen(CopiedScreen screen, FindingList findings)
        {
            var outside = new HashSet<ScreenElement>();
            // Where a thing without a size has its label says nothing.
            foreach (var element in screen.Elements.Where(e => e.IsSeen && !e.LacksSize && e.IsTopmost(a => a.LacksSize)))
            {
                var box = element.Box;
                var sides = Beyond(box, new Rect(Vector2.zero, screen.Size));
                var isOutside = box.xMax <= 0 || box.yMax <= 0 || box.xMin >= screen.Size.x || box.yMin >= screen.Size.y;
                // A picture may be bigger than the screen on purpose, but what is read or used must be on it.
                if ((isOutside || (element.IsContent && sides[0].Pixels > Tolerance)) && element.IsTopmost(outside.Contains))
                {
                    outside.Add(element);
                    findings.Add(
                        OffScreen, element,
                        isOutside ? $"It is entirely outside of the screen, beyond the {sides[0].Name} edge." : $"It sticks out of the screen: {List(sides)}.");
                }
            }

            // What is scrolled away is on no screen now, but the player must be able to bring it there.
            foreach (var element in screen.Elements.Where(e => e.Reach != null && e.IsContent && e.IsShown && !e.IsFlat && e.IsTopmost(a => a.LacksSize)))
            {
                // Letters that leave their own element are another mistake.
                var sides = Beyond(Shared(element.Letters, element.Whole), element.Reach!.Value);
                if (sides[0].Pixels > Tolerance && element.IsTopmost(outside.Contains))
                {
                    outside.Add(element);
                    findings.Add(
                        OffScreen, element,
                        $"The player cannot scroll to all of it: it sticks out of the content of '{element.ReachedBy!.name}' by {List(sides)}. Make the content longer, or let a layout do it.");
                }
            }

            static string List(IEnumerable<(string Name, float Pixels)> sides)
            {
                return string.Join(", ", sides.Where(s => s.Pixels > Tolerance).Select(s => $"{Round(s.Pixels)} pixels at the {s.Name}"));
            }
        }

        // How far the box goes over each of the edges, the farthest first.
        private static List<(string Name, float Pixels)> Beyond(Rect box, Rect area)
        {
            return new[]
            {
                ("left", area.xMin - box.xMin), ("right", box.xMax - area.xMax), ("top", box.yMax - area.yMax), ("bottom", area.yMin - box.yMin)
            }.OrderByDescending(s => s.Item2).ToList();
        }

        private static void CheckTextOverflow(CopiedScreen screen, FindingList findings)
        {
            // What is typed into a field scrolls in it.
            var typed = new HashSet<Graphic?>(screen.Elements.Select(e => e.Control switch
            {
                TMP_InputField field => (Graphic?)field.textComponent,
                InputField field => field.textComponent,
                _ => null
            }));
            foreach (var element in screen.Elements.Where(e => e.IsVisible && e.CanBeSeen && !e.IsFlat && e.IsText && !typed.Contains(e.Graphic)))
            {
                var has = element.Rect.rect.size;
                var needs = element.Graphic switch
                {
                    TMP_Text text when Overflows(text, element.Drawn) =>
                        text.textWrappingMode == TextWrappingModes.NoWrap ? text.GetPreferredValues() : text.GetPreferredValues(Mathf.Max(1, has.x), float.PositiveInfinity),
                    Text text when Overflows(text) => new Vector2(text.preferredWidth, text.preferredHeight),
                    _ => (Vector2?)null
                };
                if (needs == null)
                {
                    continue;
                }

                var how = element.Graphic is TMP_Text { overflowMode: TextOverflowModes.Ellipsis } ? "it is cut short with dots"
                    : element.Graphic is TMP_Text { overflowMode: TextOverflowModes.Truncate } || element.Graphic is Text { verticalOverflow: VerticalWrapMode.Truncate } ? "a part of it is not drawn"
                    : "it sticks out of its element";
                findings.Add(
                    TextOverflow, element,
                    $"The text '{RuntimeUi.Clean(element.Graphic is TMP_Text tmp ? tmp.text : ((Text)element.Graphic!).text)}' does not fit, {how}: it needs about {Mathf.Ceil(needs.Value.x)}x{Mathf.Ceil(needs.Value.y)} "
                    + $"and has {Round(has.x)}x{Round(has.y)} (units of the canvas, as for 'size').");
            }
        }

        private static bool Overflows(TMP_Text text, Rect? drawn)
        {
            switch (text.overflowMode)
            {
                case TextOverflowModes.Overflow:
                    if (drawn == null)
                    {
                        return false;
                    }

                    var rect = text.rectTransform.rect;
                    var x = Mathf.Max(0.5f, text.fontSize * TextToleranceX);
                    var y = Mathf.Max(0.5f, text.fontSize * TextToleranceY);
                    return drawn.Value.xMin < rect.xMin - x || drawn.Value.xMax > rect.xMax + x || drawn.Value.yMin < rect.yMin - y || drawn.Value.yMax > rect.yMax + y;
                case TextOverflowModes.Ellipsis:
                case TextOverflowModes.Truncate:
                case TextOverflowModes.Masking:
                    return text.isTextOverflowing || text.isTextTruncated;
                default:
                    // Pages, linked texts and scrolling are there for texts that do not fit.
                    return false;
            }
        }

        private static bool Overflows(Text text)
        {
            var size = text.rectTransform.rect.size;
            return !text.resizeTextForBestFit
                   && (text.preferredHeight > size.y + (text.fontSize * TextToleranceY * 2)
                       || (text.horizontalOverflow == HorizontalWrapMode.Overflow && text.preferredWidth > size.x + (text.fontSize * TextToleranceX * 2)));
        }

        private static void CheckOverlap(CopiedScreen screen, FindingList findings)
        {
            // A turned element covers less than its box, and the bar of a list lies over the list.
            var candidates = screen.InOrder.Where(e => e.IsSeen && e.IsContent && !e.IsTurned && !(e.Control is Scrollbar) && !(e.IsText && e.Ancestors().Any(a => a.Control != null))).ToList();
            var found = new HashSet<(ScreenElement, ScreenElement)>();
            for (var i = 1; i < candidates.Count; i++)
            {
                var upper = candidates[i];
                ScreenElement? worst = null;
                var area = 0f;
                for (var j = 0; j < i; j++)
                {
                    var lower = candidates[j];
                    if ((!upper.Asked && !lower.Asked) || upper.Ancestors().Contains(lower))
                    {
                        continue;
                    }

                    var shared = Shared(lower.Box, upper.Box);
                    if (!Counts(shared.width, lower.Box.width, upper.Box.width) || !Counts(shared.height, lower.Box.height, upper.Box.height)
                        || IsDeliberate(screen, lower, upper, shared) || lower.Ancestors().Any(a => found.Contains((a, upper)))
                        || upper.Ancestors().Any(a => found.Contains((lower, a)) || lower.Ancestors().Any(b => found.Contains((b, a)))))
                    {
                        continue;
                    }

                    found.Add((lower, upper));
                    if (shared.width * shared.height > area)
                    {
                        area = shared.width * shared.height;
                        worst = lower;
                    }
                }

                if (worst != null)
                {
                    var shared = Shared(worst.Box, upper.Box);
                    findings.Add(
                        Overlap, upper.Asked ? upper : worst,
                        $"{(upper.Asked ? "It lies over" : "It lies under")} '{(upper.Asked ? worst : upper).Original.name}': they share {Round(shared.width)}x{Round(shared.height)} pixels.",
                        upper.Asked ? worst : upper);
                }
            }
        }

        private static bool Counts(float shared, float lower, float upper)
        {
            return shared > Mathf.Max(Tolerance, MinOverlap * Mathf.Min(lower, upper));
        }

        private static bool IsDeliberate(CopiedScreen screen, ScreenElement lower, ScreenElement upper, Rect shared)
        {
            // A text on a button, though it is not its child; a cross on a card.
            if ((upper.IsText && !lower.IsText && Contains(lower.Box, upper.Letters)) || (Contains(lower.Box, upper.Box) && Area(lower.Box) >= Ground * Area(upper.Box)))
            {
                return true;
            }

            // A window over the menu: its own ground hides what is below. Two panels that run into each other on a narrow screen are no such thing.
            var common = upper.Ancestors().FirstOrDefault(a => lower.Ancestors().Contains(a));
            var below = BlockOf(lower, common);
            if (upper.Ancestors().TakeWhile(a => a != common).Any(a => a.IsVisible && Contains(a.Box, shared) && (Contains(a.Box, below.Box) || Contains(below.Box, a.Box))))
            {
                return true;
            }

            // The ground can be beside the window too, or hide only a part of the menu.
            var whole = new Rect(Vector2.zero, screen.Size);
            return screen.InOrder.SkipWhile(e => e != lower).TakeWhile(e => e != upper)
                .Where(e => e.Opacity >= Dims && !e.IsText && !e.IsTurned && e != lower && !e.Ancestors().Contains(lower))
                .Any(e => (Contains(e.Box, Shared(below.Box, whole)) && Contains(e.Box, Shared(lower.Box, whole)))
                          || (e.Opacity >= Hides && Contains(e.Box, shared) && !AreOpposite(below.Rect, BlockOf(e, common).Rect)));
        }

        // What is directly below the common parent, with the element in it.
        private static ScreenElement BlockOf(ScreenElement element, ScreenElement? common)
        {
            return element.Ancestors().TakeWhile(a => a != common).LastOrDefault() ?? element;
        }

        // Held by opposite edges of the screen, so it is the screen that is too small for both.
        private static bool AreOpposite(RectTransform a, RectTransform b)
        {
            var first = a.anchorMin + a.anchorMax - Vector2.one;
            var second = b.anchorMin + b.anchorMax - Vector2.one;
            return first.x * second.x < 0 || first.y * second.y < 0;
        }

        private static bool Contains(Rect outer, Rect inner)
        {
            return inner.xMin >= outer.xMin - Tolerance && inner.xMax <= outer.xMax + Tolerance && inner.yMin >= outer.yMin - Tolerance && inner.yMax <= outer.yMax + Tolerance;
        }

        private static float Area(Rect rect)
        {
            return rect.width * rect.height;
        }

        internal static Rect Shared(Rect a, Rect b)
        {
            var min = Vector2.Max(a.min, b.min);
            var max = Vector2.Min(a.max, b.max);
            return new Rect(min, Vector2.Max(Vector2.zero, max - min));
        }

        private static string Round(float value)
        {
            return Mathf.RoundToInt(value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>The findings of all resolutions: the same one at several of them is one entry.</summary>
    internal sealed class FindingList
    {
        private readonly ToolContext _context;
        private readonly Dictionary<(string, Transform, Transform?), UiFinding> _byPlace = new Dictionary<(string, Transform, Transform?), UiFinding>();

        public FindingList(ToolContext context)
        {
            _context = context;
        }

        public List<UiFinding> All { get; } = new List<UiFinding>();

        /// <summary>The one that is checked now; null for what does not depend on it.</summary>
        public string? Resolution { get; set; }

        /// <summary>Only for an element that was asked for.</summary>
        public void Add(string code, ScreenElement element, string message, ScreenElement? other = null)
        {
            if (element.Asked)
            {
                Add(code, element.Original, message, other?.Original);
            }
        }

        public void Add(string code, Transform element, string message, Transform? other = null)
        {
            if (!_byPlace.TryGetValue((code, element, other), out var finding))
            {
                finding = new UiFinding
                {
                    Code = code, Path = PathOf(element), Id = _context.Objects.GetId(element.gameObject), Other = other != null ? PathOf(other) : null, Message = message
                };
                _byPlace[(code, element, other)] = finding;
                All.Add(finding);
            }

            if (Resolution != null && finding.Resolutions?.Contains(Resolution) != true)
            {
                (finding.Resolutions ??= new List<string>()).Add(Resolution);
            }
        }

        private string PathOf(Transform element)
        {
            return ScenePaths.Of(element) ?? _context.Objects.GetId(element.gameObject);
        }
    }

    /// <summary>One active element of the copy, with what the checks need to know of it.</summary>
    internal sealed class ScreenElement
    {
        public const float Transparent = 0.01f;

        private readonly ScreenElement? _parent;

        public ScreenElement(ScreenElement? parent, RectTransform rect, RectTransform original)
        {
            _parent = parent;
            Rect = rect;
            Original = original;
        }

        public RectTransform Rect { get; }

        public RectTransform Original { get; }

        /// <summary>It is the element that the call is about, or below it.</summary>
        public bool Asked { get; set; }

        public Graphic? Graphic { get; set; }

        public Selectable? Control { get; set; }

        public ScrollRect? Scroll { get; set; }

        /// <summary>It draws something itself that is not transparent.</summary>
        public bool IsVisible => Opacity > Transparent;

        /// <summary>From 0 to 1, with that of the groups above it; 0 when it draws nothing itself.</summary>
        public float Opacity { get; set; }

        /// <summary>It or something below it is visible.</summary>
        public bool ShowsSomething { get; set; }

        /// <summary>The part of it on the screen that no mask cuts away, in pixels from the bottom left; not cut to the screen. For a text only where its letters are.</summary>
        public Rect Box { get; set; }

        /// <summary>Like <see cref="Box"/>, but of a text without the empty space above and below the letters, and not cut by any mask.</summary>
        public Rect Letters { get; set; }

        /// <summary>The rectangle of the element on the screen.</summary>
        public Rect Whole { get; set; }

        /// <summary>Some part of it is cut away by no mask, or only by the view of something that scrolls.</summary>
        public bool CanBeSeen { get; set; }

        /// <summary>Where the player can scroll to, on the screen of now; null when nothing above scrolls.</summary>
        public Rect? Reach { get; set; }

        /// <summary>The object that scrolls it.</summary>
        public Transform? ReachedBy { get; set; }

        /// <summary>Where the letters of a text are, in units of its own.</summary>
        public Rect? Drawn { get; set; }

        public bool IsTurned { get; set; }

        /// <summary>A CanvasGroup makes it invisible, as a window that is not open.</summary>
        public bool IsTransparent { get; set; }

        public bool IsText => Graphic is TMP_Text || Graphic is Text;

        /// <summary>It has no area, or a negative one.</summary>
        public bool IsFlat => Rect.rect.width < 0.01f || Rect.rect.height < 0.01f;

        /// <summary>There should be something to see or to click, but it has no area.</summary>
        public bool LacksSize => IsFlat && (IsVisible || (Control != null && !IsTransparent));

        /// <summary>The player reads it or uses it, so it has to be free and on the screen.</summary>
        public bool IsContent => Control != null || Scroll != null || IsText;

        /// <summary>The player sees it, if it is on the screen. A control without any picture, such as an area for touches, is hidden on purpose.</summary>
        public bool IsSeen => IsShown && Box.width > 0 && Box.height > 0;

        /// <summary>It has something to show, wherever it is.</summary>
        public bool IsShown => IsVisible || ((Control != null || Scroll != null) && ShowsSomething);

        /// <summary>The canvas that it belongs to is drawn by this order, and in the same one by the hierarchy.</summary>
        public (int Layer, int Order) Order { get; set; }

        public IEnumerable<ScreenElement> Ancestors()
        {
            for (var node = _parent; node != null; node = node._parent)
            {
                yield return node;
            }
        }

        /// <summary>Nothing above it has the property, and so it is not only a consequence.</summary>
        public bool IsTopmost(Func<ScreenElement, bool> property)
        {
            return !Ancestors().Any(property);
        }
    }

    /// <summary>The active elements of a copy.</summary>
    internal sealed class CopiedScreen
    {
        private readonly UGuiCopy _copy;
        private readonly Transform _asked;

        public CopiedScreen(UGuiCopy copy, Vector2Int size, Transform asked)
        {
            _copy = copy;
            _asked = asked;
            Size = size;
            Add(copy.Root, null, 1, default);
            InOrder = Elements.OrderBy(e => e.Order).ToList();
        }

        public Vector2Int Size { get; }

        /// <summary>As in the hierarchy.</summary>
        public List<ScreenElement> Elements { get; } = new List<ScreenElement>();

        /// <summary>As they are drawn: a later one lies over an earlier one.</summary>
        public List<ScreenElement> InOrder { get; }

        private bool Add(RectTransform rect, ScreenElement? parent, float alpha, Cut cut)
        {
            // Something that is switched off, or shrunk to nothing until it pops up, is hidden on purpose, with all that is below it.
            if (!rect.gameObject.activeSelf || !_copy.Originals.TryGetValue(rect, out var original)
                || Mathf.Abs(rect.localScale.x) < 0.001f || Mathf.Abs(rect.localScale.y) < 0.001f
                || (rect.TryGetComponent<Canvas>(out var canvas) && !canvas.enabled))
            {
                return false;
            }

            foreach (var group in rect.GetComponents<CanvasGroup>().Where(g => g.enabled))
            {
                alpha = group.ignoreParentGroups ? group.alpha : alpha * group.alpha;
            }

            var element = new ScreenElement(parent, rect, original) { Asked = original == _asked || (parent != null && parent.Asked) };
            Elements.Add(element);
            element.Order = parent?.Order ?? default;
            if (canvas != null && (parent == null || canvas.overrideSorting))
            {
                element.Order = (SortingLayer.GetLayerValueFromID(canvas.sortingLayerID), canvas.sortingOrder);
                // Unity does not let masks work across such a canvas.
                cut = new Cut { Reach = cut.Reach, ReachedBy = cut.ReachedBy, Scroll = cut.Scroll };
            }

            if (cut.Scroll != null && cut.Scroll.content == rect)
            {
                cut.Reach = ReachOf(cut.Scroll);
                cut.ReachedBy = cut.Scroll.transform;
            }

            element.Control = rect.TryGetComponent<Selectable>(out var control) && control.enabled ? control : null;
            element.Scroll = rect.TryGetComponent<ScrollRect>(out var scroll) && scroll.enabled ? scroll : null;
            element.IsTurned = IsTurned(rect);
            element.IsTransparent = alpha <= ScreenElement.Transparent;
            var own = ScreenPoints.RectOf(rect);
            var box = own;
            var letters = own;
            if (rect.TryGetComponent<Graphic>(out var graphic) && graphic.enabled)
            {
                element.Graphic = graphic;
                element.Drawn = graphic is TMP_Text text ? LettersOf(text) : null;
                var isEmpty = graphic is TMP_Text tmp ? string.IsNullOrWhiteSpace(tmp.text) : graphic is Text legacy && string.IsNullOrWhiteSpace(legacy.text);
                element.Opacity = isEmpty ? 0 : alpha * graphic.color.a * graphic.canvasRenderer.GetColor().a;
                if (element.Drawn is { } drawn)
                {
                    box = OnScreen(rect, drawn);
                    var empty = Mathf.Min(((TMP_Text)graphic).fontSize * UiValidator.TextToleranceY, drawn.height / 2);
                    letters = OnScreen(rect, Rect.MinMaxRect(drawn.xMin, drawn.yMin + empty, drawn.xMax, drawn.yMax - empty));
                }
            }

            element.Box = cut.Window != null ? UiValidator.Shared(box, cut.Window.Value) : box;
            element.Letters = letters;
            element.Whole = own;
            var kept = cut.Fixed != null ? UiValidator.Shared(box, cut.Fixed.Value) : box;
            element.CanBeSeen = kept.width > 0 && kept.height > 0;
            element.Reach = cut.Reach;
            element.ReachedBy = cut.ReachedBy;
            if (element.Scroll != null)
            {
                cut.Scroll = element.Scroll;
            }

            if ((rect.TryGetComponent<RectMask2D>(out var rectMask) && rectMask.enabled) || (rect.TryGetComponent<Mask>(out var mask) && mask.enabled && element.Graphic != null))
            {
                cut.Window = cut.Window != null ? UiValidator.Shared(own, cut.Window.Value) : own;
                if (cut.Scroll == null || cut.Scroll.content == null || rect == cut.Scroll.content || !cut.Scroll.content.IsChildOf(rect))
                {
                    cut.Fixed = cut.Fixed != null ? UiValidator.Shared(own, cut.Fixed.Value) : own;
                }
            }

            element.ShowsSomething = element.IsVisible;
            foreach (Transform child in rect)
            {
                if (child is RectTransform childRect && Add(childRect, element, alpha, cut))
                {
                    element.ShowsSomething = true;
                }
            }

            return element.ShowsSomething;
        }

        // The view goes from one end of the content to the other. A content that is shorter stays where it is.
        private static Rect? ReachOf(ScrollRect scroll)
        {
            if (scroll.movementType == ScrollRect.MovementType.Unrestricted)
            {
                return null;
            }

            var view = ScreenPoints.RectOf(scroll.viewport != null ? scroll.viewport : (RectTransform)scroll.transform);
            var content = ScreenPoints.RectOf(scroll.content);
            var x = scroll.horizontal && content.width > view.width ? content : view;
            var y = scroll.vertical && content.height > view.height ? content : view;
            return Rect.MinMaxRect(x.xMin, y.yMin, x.xMax, y.yMax);
        }

        private static bool IsTurned(RectTransform rect)
        {
            var angles = rect.rotation.eulerAngles;
            return new[] { angles.x, angles.y, angles.z }.Any(a => Mathf.Abs(Mathf.DeltaAngle(Mathf.Round(a / 90) * 90, a)) > 1);
        }

        /// <summary>What cuts and moves the elements below.</summary>
        private struct Cut
        {
            /// <summary>What all masks together leave; null when there is none.</summary>
            public Rect? Window { get; set; }

            /// <summary>The same without the views of what scrolls.</summary>
            public Rect? Fixed { get; set; }

            public ScrollRect? Scroll { get; set; }

            public Rect? Reach { get; set; }

            public Transform? ReachedBy { get; set; }
        }

        private static Rect? LettersOf(TMP_Text text)
        {
            Rect? all = null;
            for (var i = 0; i < text.textInfo.characterCount; i++)
            {
                var letter = text.textInfo.characterInfo[i];
                if (letter.isVisible)
                {
                    var box = Rect.MinMaxRect(letter.origin, letter.descender, letter.xAdvance, letter.ascender);
                    all = all == null
                        ? box
                        : Rect.MinMaxRect(Mathf.Min(all.Value.xMin, box.xMin), Mathf.Min(all.Value.yMin, box.yMin), Mathf.Max(all.Value.xMax, box.xMax), Mathf.Max(all.Value.yMax, box.yMax));
                }
            }

            return all;
        }

        private Rect OnScreen(RectTransform rect, Rect local)
        {
            var points = new[] { local.min, local.max, new Vector2(local.xMin, local.yMax), new Vector2(local.xMax, local.yMin) }
                .Select(p => (Vector2)_copy.Camera.WorldToScreenPoint(rect.TransformPoint(p))).ToList();
            return Rect.MinMaxRect(points.Min(p => p.x), points.Min(p => p.y), points.Max(p => p.x), points.Max(p => p.y));
        }
    }
}
