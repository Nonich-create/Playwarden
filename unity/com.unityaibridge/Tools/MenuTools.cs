#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    public sealed class MenuItemEntry
    {
        public string Path { get; set; } = "";
    }

    public sealed class MenuItemList
    {
        public string Prefix { get; set; } = "";

        public int Total { get; set; }

        public string? NextCursor { get; set; }

        public List<MenuItemEntry> Items { get; set; } = new List<MenuItemEntry>();
    }

    public sealed class MenuExecution
    {
        public string Path { get; set; } = "";

        /// <summary>Warnings and errors that the item wrote to the console while it ran. They are data of the project.</summary>
        public List<string>? Messages { get; set; }
    }

    /// <summary>The menu bar of the editor.</summary>
    public static class MenuTools
    {
        private const string Category = "Menu";
        private const int MaxMessages = 10;

        // The standard menus: Unity lists only below a given one.
        private static readonly string[] Roots = { "File", "Edit", "Assets", "GameObject", "Component", "Window", "Help", "Tools" };

        // Items that end the editor or leave the project, and those that would confuse the undo of the bridge.
        private static readonly Dictionary<string, string> Refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "File/Exit", "it closes the editor" },
            { "File/Quit", "it closes the editor" },
            { "File/New Project", "it closes the project" },
            { "File/Open Project", "it closes the project" },
            { "Edit/Undo", "it would undo what the bridge did without its notes; use undo_operation" },
            { "Edit/Redo", "it would redo what the bridge did without its notes" }
        };

        /// <summary>The internal method of Unity that lists the items; null when this version has none. Replaced by tests.</summary>
        internal static Func<MethodInfo?> ListMethod { get; set; } = () => typeof(Menu).GetMethod(
            "GetMenuItems", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(string), typeof(bool), typeof(bool) }, null);

        [BridgeTool(
            "list_menu_items",
            "Lists the items of the menu bar of the editor below a menu, such as GameObject or Assets/Create, with the paths that execute_menu_item takes. "
            + "Without a prefix it lists the standard menus, not those that only the project adds.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static MenuItemList ListMenuItems(
            [ToolParam("The menu or the beginning of a path, such as GameObject/3D Object. Default: the standard menus.")] string? prefix = null,
            [ToolParam("The most items to return, up to 500.")] int limit = Paging.DefaultLimit,
            [ToolParam("The nextCursor of the previous answer, to get the next part.")] string? cursor = null)
        {
            var page = Paging.Parse(limit, cursor);
            var text = (prefix ?? "").Trim().Trim('/');
            var items = (text.Length == 0 ? Roots : new[] { text }).SelectMany(Items).Distinct().ToList();
            return new MenuItemList
            {
                Prefix = text,
                Total = items.Count,
                Items = Paging.Slice(items, page, out var next).Select(p => new MenuItemEntry { Path = p }).ToList(),
                NextCursor = next
            };
        }

        [BridgeTool(
            "execute_menu_item",
            "Runs an item of the menu bar of the editor, as if the user had chosen it, with the present selection. Not for items that end the editor or leave the project. "
            + "An item may open a window that waits for the user, and then the editor does not answer: use it only when no other tool does the work. "
            + "Gives the warnings and errors that the item has written to the console.",
            Category = Category, Access = AccessLevel.Administrative, Destructive = true)]
        public static MenuExecution ExecuteMenuItem(
            [ToolParam("The path as list_menu_items gives it, such as GameObject/Create Empty.")] string path)
        {
            var text = (path ?? "").Trim().Trim('/');
            if (text.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, "The path of the menu item is empty.", "Find the path with list_menu_items.");
            }

            if (RefusalOf(text) is { } why)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{text}' is not run: {why}.", "Choose another item, or ask the user to do it.");
            }

            if (!Exists(text))
            {
                var root = text.Contains('/') ? text.Substring(0, text.LastIndexOf('/')) : text;
                throw new ToolException(
                    ToolErrorCodes.ObjectNotFound,
                    $"There is no menu item '{text}'.",
                    $"list_menu_items with the prefix '{root}' shows what is there. An item is without its keyboard shortcut and written as the menu shows it.");
            }

            var messages = new List<string>();
            void Listen(string message, string stackTrace, LogType type)
            {
                if (type != LogType.Log && messages.Count < MaxMessages)
                {
                    messages.Add($"{type}: {message}");
                }
            }

            bool done;
            Application.logMessageReceived += Listen;
            try
            {
                done = EditorApplication.ExecuteMenuItem(text);
            }
            finally
            {
                Application.logMessageReceived -= Listen;
            }

            if (!done)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    $"Unity did not run '{text}': the item is disabled now.",
                    "An item is disabled when its conditions are not met, such as nothing selected. Change the selection with set_selection." + Tail(messages));
            }

            return new MenuExecution { Path = text, Messages = messages.Count > 0 ? messages : null };
        }

        /// <returns>Why the item must not be run; null when it may be.</returns>
        internal static string? RefusalOf(string path)
        {
            return Refused.TryGetValue(path.Trim().TrimEnd('.').TrimEnd(), out var why) ? why : null;
        }

        private static string Tail(List<string> messages)
        {
            return messages.Count == 0 ? "" : " Console: " + string.Join(" | ", messages);
        }

        private static bool Exists(string path)
        {
            // Unity writes an error to the console for a path that is not there, so it is looked up first.
            var exists = typeof(Menu).GetMethod("MenuItemExists", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(string) }, null);
            return exists == null ? Items(path.Contains('/') ? path.Substring(0, path.LastIndexOf('/')) : path).Contains(path) : (bool)exists.Invoke(null, new object[] { path });
        }

        /// <exception cref="ToolException">This version of Unity has no way to list the items.</exception>
        private static IEnumerable<string> Items(string prefix)
        {
            // Only Unity itself calls this method, so it is found by what it is and not by a contract.
            var list = ListMethod();
            var path = list?.ReturnType.GetElementType()?.GetProperty("path", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (list == null || path == null || !list.ReturnType.IsArray)
            {
                throw new ToolException(
                    ToolErrorCodes.ToolFailed,
                    "This version of Unity gives no list of menu items.",
                    "Give execute_menu_item the path of an item as it is in the menu bar, or ask the user.");
            }

            var items = (Array?)list.Invoke(null, new object[] { prefix, false, false });
            return (items ?? Array.CreateInstance(typeof(object), 0)).Cast<object>().Select(i => (string)path.GetValue(i)).Where(p => !string.IsNullOrEmpty(p)).ToList();
        }
    }
}
