#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Tools
{
    /// <summary>A PanelSettings asset that was made, with what Unity made together with it.</summary>
    internal sealed class MadePanelSettings
    {
        public PanelSettings Settings { get; set; } = null!;

        /// <summary>The folders and files besides the asset itself, such as the theme.</summary>
        public List<string> Created { get; set; } = new List<string>();

        /// <summary>The path of the theme style sheet of the panel; empty for none.</summary>
        public string Theme { get; set; } = "";
    }

    /// <summary>
    /// Makes PanelSettings assets. Unity gives every new one the first theme style sheet of the project and, when there is none,
    /// writes the default one into Assets/UI Toolkit by itself; without a theme nothing of the screen is drawn well.
    /// </summary>
    internal static class PanelSettingsFactory
    {
        public const string DefaultFolder = "Assets/UI Toolkit";
        public const string DefaultPath = DefaultFolder + "/PanelSettings.asset";
        public const int DefaultWidth = 1920;
        public const int DefaultHeight = 1080;
        public const float DefaultMatch = 0.5f;
        public const int MaxSide = 16384;

        private const string ThemeFolder = DefaultFolder + "/UnityThemes";
        private const string ThemePath = ThemeFolder + "/UnityDefaultRuntimeTheme.tss";

        /// <summary>The paths of all PanelSettings assets of the project, in the order of the paths.</summary>
        public static List<string> Existing()
        {
            return AssetDatabase.FindAssets("t:PanelSettings", new[] { "Assets" })
                .Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal).ToList();
        }

        /// <summary>Makes the folder for the settings that nobody has named a place for; reports it for the undo.</summary>
        public static void EnsureDefaultFolder(ToolContext context)
        {
            if (!AssetDatabase.IsValidFolder(DefaultFolder))
            {
                AssetPaths.RequireFree(DefaultFolder);
                context.Files.RegisterCreated(DefaultFolder);
                AssetDatabase.CreateFolder("Assets", "UI Toolkit");
            }
        }

        /// <summary>Checks a size, so that a wrong one is refused before anything is made.</summary>
        /// <exception cref="ToolException">The size is not a whole number of pixels from 1 to <see cref="MaxSide"/>, or the match is outside of 0 to 1.</exception>
        public static (int Width, int Height) CheckSize(Vector2? referenceResolution, float match)
        {
            var size = referenceResolution ?? new Vector2(DefaultWidth, DefaultHeight);
            foreach (var side in new[] { size.x, size.y })
            {
                if (side < 1 || side > MaxSide || Mathf.Abs(side - Mathf.Round(side)) > 1e-4f)
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments,
                        $"'referenceResolution' must be whole pixels from 1 to {MaxSide} on each side, got {size.x} x {size.y}.",
                        "Give the size of the screen the layout is made for, such as {x: 1920, y: 1080}.");
                }
            }

            if (float.IsNaN(match) || match < 0 || match > 1)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'match' must be from 0 to 1, got {match}.", "0 follows the width of the screen, 1 its height.");
            }

            return (Mathf.RoundToInt(size.x), Mathf.RoundToInt(size.y));
        }

        /// <param name="path">A free path of a .asset file in a folder that exists.</param>
        /// <exception cref="ToolException">Unity could not make the asset.</exception>
        public static MadePanelSettings Create(ToolContext context, string path, int width, int height, float match)
        {
            var made = new MadePanelSettings();
            var themes = new HashSet<string>(
                AssetDatabase.FindAssets("t:ThemeStyleSheet").Select(AssetDatabase.GUIDToAssetPath), StringComparer.OrdinalIgnoreCase);
            if (themes.Count == 0)
            {
                // Unity writes it while it makes the settings, and the undo has to remove it.
                foreach (var folder in new[] { DefaultFolder, ThemeFolder }.Where(f => !AssetDatabase.IsValidFolder(f)))
                {
                    context.Files.RegisterCreated(folder);
                    made.Created.Add(folder);
                }

                context.Files.RegisterCreated(ThemePath);
                made.Created.Add(ThemePath);
            }

            context.Files.RegisterCreated(path);
            var settings = ScriptableObject.CreateInstance<PanelSettings>();
            settings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            settings.referenceResolution = new Vector2Int(width, height);
            settings.screenMatchMode = PanelScreenMatchMode.MatchWidthOrHeight;
            settings.match = match;
            AssetDatabase.CreateAsset(settings, path);
            if (!AssetDatabase.Contains(settings))
            {
                UnityEngine.Object.DestroyImmediate(settings);
                throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity could not create '{path}'.", "The reason is in the Unity console.");
            }

            AssetDatabase.SaveAssetIfDirty(settings);
            made.Settings = settings;
            made.Theme = settings.themeStyleSheet != null ? AssetDatabase.GetAssetPath(settings.themeStyleSheet) : "";
            if (made.Theme.StartsWith("Assets/", StringComparison.Ordinal) && !themes.Contains(made.Theme) && !made.Created.Contains(made.Theme))
            {
                // Not where it was expected: still a file of this call.
                context.Files.RegisterCreated(made.Theme);
                made.Created.Add(made.Theme);
            }

            ToolLog.Trace($"PanelSettings {path}: {width}x{height}, match {match}, theme '{(made.Theme.Length > 0 ? made.Theme : "none")}'"
                          + (made.Created.Count > 0 ? $", created with it: {string.Join(", ", made.Created)}" : ""));
            return made;
        }
    }
}
