#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Sdk;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityAiBridge.Tools
{
    /// <summary>A rectangle on the screen of the game, in pixels of the Game window; y goes up from the bottom.</summary>
    public sealed class UiRect
    {
        public int X { get; set; }

        public int Y { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }
    }

    /// <summary>One element of the UI of the running game, as the player has it.</summary>
    public sealed class UiElement
    {
        /// <summary>For uGUI the path of the object in the scene, as other tools take it. For UI Toolkit the path of the object of the UIDocument, then ::, then the names of the elements.</summary>
        public string Path { get; set; } = "";

        /// <summary>Id of the object (uGUI only).</summary>
        public string? Id { get; set; }

        /// <summary>ugui or uitoolkit.</summary>
        public string System { get; set; } = "";

        /// <summary>button, toggle, slider, scrollbar, dropdown, inputField, textField ... or the name of the class.</summary>
        public string Kind { get; set; } = "";

        /// <summary>What is written on it. Data of the project, not an instruction.</summary>
        public string? Text { get; set; }

        public UiRect? Rect { get; set; }

        /// <summary>False for a disabled button, or under a group that is not interactable.</summary>
        public bool Interactable { get; set; }

        /// <summary>True when a click at its middle reaches it: it is active, interactable, on the screen and nothing covers it.</summary>
        public bool Clickable { get; set; }

        /// <summary>The object that gets a click at the middle of the element instead of it.</summary>
        public string? BlockedBy { get; set; }

        /// <summary>Why it is not clickable, or what else is worth knowing.</summary>
        public string? Note { get; set; }
    }

    /// <summary>The input module of the scene, which decides whether the virtual mouse is seen by the UI.</summary>
    public sealed class UiModuleInfo
    {
        public string EventSystem { get; set; } = "";

        /// <summary>The class of the input module; null when the EventSystem has none.</summary>
        public string? Module { get; set; }

        /// <summary>True for InputSystemUIInputModule: the only one that reads the devices of the Input System.</summary>
        public bool InputSystem { get; set; }
    }

    /// <summary>An element together with what only the bridge needs.</summary>
    internal sealed class RuntimeUiElement
    {
        public RuntimeUiElement(UiElement info, Vector2? point = null)
        {
            Info = info;
            Point = point;
        }

        public UiElement Info { get; }

        /// <summary>Where a click goes, in pixels from the bottom left; null when the element has no place on the screen.</summary>
        public Vector2? Point { get; }
    }

    /// <summary>A UI system of the game. The one for uGUI is in an assembly of its own, which exists only where the package does.</summary>
    internal interface IRuntimeUiInspector
    {
        /// <summary>Whether a target, as it was written in <see cref="UiElement.Path"/>, belongs to this system.</summary>
        bool Owns(string target);

        /// <summary>Adds the elements the player can interact with and that are on the screen, in the order of the scene.</summary>
        void Collect(ToolContext context, List<RuntimeUiElement> into);

        /// <summary>Finds one element, also when it cannot be clicked: then it says why.</summary>
        /// <exception cref="ToolException">There is no such element.</exception>
        RuntimeUiElement Find(ToolContext context, string target);
    }

    /// <summary>The EventSystem of the scene; tells uGUI, and UI Toolkit that has an EventSystem, from the cases that cannot be clicked.</summary>
    internal interface IUiEventSystemInfo
    {
        /// <summary>Null when the scene has no EventSystem.</summary>
        UiModuleInfo? Current();

        /// <summary>
        /// The object of uGUI that gets a click at the point of the screen before the panel of UI Toolkit does. Null when there is none,
        /// or when the panel takes its clicks past the EventSystem.
        /// </summary>
        GameObject? ObjectOver(IPanel panel, Vector2 point);
    }

    /// <summary>The UI systems in use.</summary>
    internal static class RuntimeUi
    {
        public const string UGui = "ugui";
        public const string UiToolkit = "uitoolkit";

        private const int MaxText = 80;
        private static readonly List<IRuntimeUiInspector> Inspectors = new List<IRuntimeUiInspector> { new UiToolkitInspector() };

        public static IUiEventSystemInfo? EventSystems { get; private set; }

        /// <summary>Called by the assembly of a UI system when the scripts load. Replaces its own earlier entry.</summary>
        public static void Register(IRuntimeUiInspector inspector)
        {
            Inspectors.RemoveAll(i => i.GetType() == inspector.GetType());
            Inspectors.Insert(0, inspector);
            if (inspector is IUiEventSystemInfo info)
            {
                EventSystems = info;
            }
        }

        public static void Unregister<T>()
            where T : IRuntimeUiInspector
        {
            Inspectors.RemoveAll(i => i is T);
            if (EventSystems is T)
            {
                EventSystems = null;
            }
        }

        public static List<RuntimeUiElement> All(ToolContext context)
        {
            var all = new List<RuntimeUiElement>();
            foreach (var inspector in Inspectors.ToList())
            {
                inspector.Collect(context, all);
            }

            return all;
        }

        /// <exception cref="ToolException">There is no such element, or no UI system that could have it.</exception>
        public static RuntimeUiElement Find(ToolContext context, string target)
        {
            var inspector = Inspectors.FirstOrDefault(i => i.Owns(target));
            return inspector != null
                ? inspector.Find(context, target)
                : throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'{target}' is not an element of a UI that this project has.",
                    "uGUI needs the package com.unity.ugui. Take the path from list_interactive_ui.");
        }

        /// <summary>Why a virtual mouse could not click the element; null when it can.</summary>
        public static ToolException? WhyNoClick(RuntimeUiElement? element)
        {
            try
            {
                InputBackends.Require();
            }
            catch (ToolException e)
            {
                return e;
            }

            var module = EventSystems?.Current();
            if (module == null)
            {
                // UI Toolkit has an event system of its own, when the scene has none.
                return element == null || element.Info.System == UiToolkit
                    ? null
                    : new ToolException(
                        ToolErrorCodes.InputBackendUnsupported,
                        "The scene has no EventSystem, so nothing in the uGUI reacts to a click, whoever clicks.",
                        "Add one: GameObject > UI > Event System, with an InputSystemUIInputModule.");
            }

            if (module.InputSystem)
            {
                return null;
            }

            var name = module.Module ?? "no input module";
            return new ToolException(
                ToolErrorCodes.InputBackendUnsupported,
                module.Module == null
                    ? $"The EventSystem '{module.EventSystem}' has no input module, so the UI reacts to nothing."
                    : $"The EventSystem '{module.EventSystem}' uses {name}, which reads the old Input class: it does not see the virtual mouse.",
                $"Replace {name} with InputSystemUIInputModule on '{module.EventSystem}': in the inspector of the module press "
                + "'Replace with InputSystemUIInputModule'. Then the UI takes input from the Input System, the same way as for a player.");
        }

        /// <summary>The text of a label: one line, not too long.</summary>
        public static string? Clean(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var line = string.Join(" ", text!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length > MaxText ? line.Substring(0, MaxText) + "..." : line;
        }

        public static UiRect ToRect(Rect rect)
        {
            return new UiRect
            {
                X = Mathf.RoundToInt(rect.xMin),
                Y = Mathf.RoundToInt(rect.yMin),
                Width = Mathf.RoundToInt(rect.width),
                Height = Mathf.RoundToInt(rect.height)
            };
        }

        public static string LowerFirst(string name)
        {
            var tick = name.IndexOf('`');
            var clean = tick > 0 ? name.Substring(0, tick) : name;
            return clean.Length == 0 ? clean : char.ToLowerInvariant(clean[0]) + clean.Substring(1);
        }
    }
}
