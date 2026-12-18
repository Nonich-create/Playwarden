#nullable enable

using System.Collections.Generic;
using System.Globalization;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools
{
    /// <summary>Which part of a list the agent asks for.</summary>
    internal readonly struct PageRequest
    {
        public PageRequest(int limit, int offset)
        {
            Limit = limit;
            Offset = offset;
        }

        public int Limit { get; }

        public int Offset { get; }
    }

    /// <summary>The <c>limit</c> and <c>cursor</c> of list tools; the answer carries <c>total</c> and <c>nextCursor</c>.</summary>
    internal static class Paging
    {
        public const int DefaultLimit = 50;
        public const int MaxLimit = 500;

        /// <exception cref="ToolException">The limit is out of range or the cursor is not one that a tool has given.</exception>
        public static PageRequest Parse(int limit, string? cursor)
        {
            if (limit < 1 || limit > MaxLimit)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'limit' must be from 1 to {MaxLimit}, got {limit}.",
                    "Ask for the next part with the 'cursor' from the previous answer.");
            }

            var offset = 0;
            if (!string.IsNullOrEmpty(cursor)
                && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset)))
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"'cursor' '{cursor}' is not valid.",
                    "Pass the 'nextCursor' of the previous answer as it is.");
            }

            return new PageRequest(limit, offset);
        }

        /// <param name="next">The cursor of the next part; null when this part is the last.</param>
        public static List<T> Slice<T>(IReadOnlyList<T> all, PageRequest page, out string? next)
        {
            var result = new List<T>();
            var end = page.Offset > all.Count ? all.Count : System.Math.Min(all.Count, page.Offset + page.Limit);
            for (var i = page.Offset; i < end; i++)
            {
                result.Add(all[i]);
            }

            next = end < all.Count ? end.ToString(CultureInfo.InvariantCulture) : null;
            return result;
        }
    }
}
