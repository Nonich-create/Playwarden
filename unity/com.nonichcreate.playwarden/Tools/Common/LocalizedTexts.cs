#nullable enable

using System.Collections.Generic;
using Playwarden.Sdk;

namespace Playwarden.Tools
{
    /// <summary>One translated string of a string table.</summary>
    internal sealed class LocalizedText
    {
        public LocalizedText(string key, string locale, string text)
        {
            Key = key;
            Locale = locale;
            Text = text;
        }

        public string Key { get; }

        /// <summary>The code of the language, such as ru or en-US.</summary>
        public string Locale { get; }

        public string Text { get; }
    }

    /// <summary>The string tables of the game. Implemented by an assembly of its own, which exists only where the Localization package does.</summary>
    internal interface ILocalizedTextSource
    {
        /// <summary>The strings that have a translation, of one string table collection.</summary>
        /// <param name="locales">The codes of the languages; all of them when null.</param>
        /// <exception cref="ToolException">There is no such collection or language.</exception>
        IReadOnlyList<LocalizedText> Read(ToolContext context, string table, IReadOnlyList<string>? locales);
    }

    /// <summary>Gives the tools that need no Localization package the texts of the string tables, where there are some.</summary>
    internal static class LocalizedTexts
    {
        public static ILocalizedTextSource? Source { get; private set; }

        /// <summary>Called when the scripts load. Replaces the earlier source; null removes it.</summary>
        public static void Register(ILocalizedTextSource? source)
        {
            Source = source;
        }

        /// <exception cref="ToolException">There is no source, or the source refuses.</exception>
        public static IReadOnlyList<LocalizedText> Read(ToolContext context, string table, IReadOnlyList<string>? locales)
        {
            if (Source == null)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    "String tables cannot be read in this project, so 'table' cannot be used.",
                    "'table' needs the package com.unity.localization 1.5 or newer and the tools of the bridge for it. Give the strings themselves in 'texts'.");
            }

            return Source.Read(context, table, locales);
        }
    }
}
