#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Tools
{
    public sealed class UiCaptureInfo
    {
        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>ugui or uitoolkit.</summary>
        public string System { get; set; } = "";

        /// <summary>The path, or the id, of the Canvas in the picture, or of the object of the UIDocument that was asked for.</summary>
        public string Root { get; set; } = "";

        /// <summary>Why the picture may not be what the player will see.</summary>
        public string? Note { get; set; }
    }

    /// <summary>A picture of a screen of the UI before the game runs, for a screen of any size.</summary>
    public static class CaptureUiTool
    {
        [BridgeTool(
            "capture_ui",
            "Takes a picture of one screen of the UI as it looks on a screen of the given size, without starting the game: a Canvas of uGUI or a UIDocument of UI Toolkit. "
            + "Call it for every size that matters, such as 1920x1080 and 1080x2400, after the UI was built or changed. It draws a copy: the scene, the Game window and its resolution stay as they are. "
            + "No script of the game runs on the copy, so what scripts set when the game starts (texts, lists, the safe area of a phone) is not in the picture; "
            + "get_game_screenshot shows that in the running game. All UIDocuments that share the PanelSettings are drawn together, as the player sees them; "
            + "other canvases and panels are not in the picture: the note names those that the player sees on the same display, with their sorting order. The background is plain grey where the UI draws nothing. A Canvas in World Space has no screen of its own and is refused. "
            + "validate_ui finds mistakes of uGUI that are easy to overlook in a picture.",
            Category = "UI", Access = AccessLevel.ReadOnly, Modes = ToolModes.Edit, UsesUndo = false, AllowInBatch = false)]
        public static ToolResult CaptureUi(
            ToolContext context,
            [ToolParam("Id or path of a Canvas, of an element below one (the whole topmost Canvas is drawn, and the element in it even if it is switched off), or of an object with a UIDocument (it is drawn even if it is switched off).")] string root,
            [ToolParam("The width of the screen in pixels, from 16 to 4096.")] int width = 1920,
            [ToolParam("The height of the screen in pixels, from 16 to 4096.")] int height = 1080)
        {
            UiScreens.CheckSize("'width' and 'height'", width, height);
            var found = context.Objects.Resolve<Object>(root);
            var go = found is Component component ? component.gameObject : found as GameObject;
            if (go == null)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{root}' is a {found.GetType().Name}, not an object of the scene.");
            }

            SceneAccess.RequireSceneObject(go, root);
            ScreenshotTools.RequireGraphics();
            if (go.TryGetComponent<UIDocument>(out var document))
            {
                return UiToolkitCapture.Begin(context, document, root, width, height);
            }

            if (go.GetComponentInParent<Canvas>(true) == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{root}' shows no UI: it has no UIDocument and is neither a Canvas nor below one.",
                    "Give a Canvas, an element below one, or an object with a UIDocument.");
            }

            return UiScreens.CaptureUGui != null
                ? UiScreens.CaptureUGui(context, go, root, width, height)
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{root}' belongs to uGUI, and this project does not have its package, com.unity.ugui.",
                    "Without the package the elements of the Canvas draw nothing.");
        }
    }

    /// <summary>What the tools that show a UI on a screen of a given size have in common.</summary>
    internal static class UiScreens
    {
        public const int MinSide = 16;
        public const int MaxSide = 4096;

        // A message of the bridge holds 32 MB, and the picture is a third bigger in it.
        private const int MaxBytes = 20 * 1024 * 1024;

        /// <summary>What is behind the UI: both a white and a black text can be read on it.</summary>
        public static readonly Color Background = new Color32(96, 96, 96, 255);

        /// <summary>Draws the Canvas that an object belongs to. Set by the assembly for uGUI, which exists only where the package does.</summary>
        public static Func<ToolContext, GameObject, string, int, int, ToolResult>? CaptureUGui { get; set; }

        /// <exception cref="ToolException">A side is out of range.</exception>
        public static void CheckSize(string what, int width, int height)
        {
            if (width < MinSide || width > MaxSide || height < MinSide || height > MaxSide)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments, $"{what} must be from {MinSide} to {MaxSide} pixels, got {width}x{height}.");
            }
        }

        /// <summary>The answer with the picture; one that is too big for a message is made smaller, and the note says so.</summary>
        public static ToolResult Answer(Texture2D picture, UiCaptureInfo info, IEnumerable<string?> notes, int maxBytes = MaxBytes)
        {
            var remarks = notes.Where(n => n != null).ToList();
            var size = new Vector2Int(picture.width, picture.height);
            var png = picture.EncodeToPNG();
            while (png.Length > maxBytes && Mathf.Min(size.x, size.y) > 1)
            {
                size = new Vector2Int(Mathf.Max(1, size.x / 2), Mathf.Max(1, size.y / 2));
                var small = SceneRenderer.Resize(picture, size.x, size.y);
                try
                {
                    png = small.EncodeToPNG();
                }
                finally
                {
                    Object.DestroyImmediate(small);
                }
            }

            if (size.x != picture.width || size.y != picture.height)
            {
                remarks.Insert(0, $"The picture would be too big, so it is {size.x}x{size.y}; the layout is that of a screen of {picture.width}x{picture.height}.");
            }

            info.Width = picture.width;
            info.Height = picture.height;
            info.Note = remarks.Count > 0 ? string.Join(" ", remarks) : null;
            return ToolResult.Image(png, info);
        }
    }
}
