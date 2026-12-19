#nullable enable

using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>The picture of a screen of uGUI, drawn from a copy.</summary>
    internal static class UGuiCapture
    {
        /// <exception cref="ToolException">The object is not on a screen, or the project cannot draw its texts.</exception>
        public static ToolResult Capture(ToolContext context, GameObject element, string reference, int width, int height)
        {
            var canvas = UGuiCopy.ScreenOf(element, reference);
            if (UGuiCopy.HasTexts(canvas))
            {
                TmpResources.Require();
            }

            var hidden = IsHidden(element, canvas);
            Texture2D? picture = null;
            try
            {
                using var copy = UGuiCopy.Make(canvas, element, width, height);
                picture = copy.Draw();
                ToolLog.Trace($"capture_ui '{ToolLog.Short(canvas.name)}' (uGUI) {width}x{height}: {copy.Originals.Count} elements, request {context.RequestId}.");
                return UiScreens.Answer(
                    picture,
                    new UiCaptureInfo { System = RuntimeUi.UGui, Root = ScenePaths.Of(canvas.transform) ?? context.Objects.GetId(canvas.gameObject) },
                    new[] { hidden ? $"'{element.name}' is switched off in the scene; the picture shows it as if it was on." : null, copy.Remark(), OtherScreens.Note(canvas, OtherScreens.NotInPicture) });
            }
            catch (System.Exception e) when (!(e is ToolException))
            {
                ToolLog.Trace($"capture_ui '{ToolLog.Short(canvas.name)}' (uGUI) {width}x{height} failed, request {context.RequestId}: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                throw;
            }
            finally
            {
                if (picture != null)
                {
                    Object.DestroyImmediate(picture);
                }
            }
        }

        /// <summary>Whether the copy shows an element, or its canvas, that the scene does not.</summary>
        public static bool IsHidden(GameObject element, Canvas canvas)
        {
            return !canvas.enabled || element.GetComponentsInParent<Transform>(true).Any(t => !t.gameObject.activeSelf);
        }

        [InitializeOnLoadMethod]
        private static void Register()
        {
            UiScreens.CaptureUGui = Capture;
        }
    }
}
