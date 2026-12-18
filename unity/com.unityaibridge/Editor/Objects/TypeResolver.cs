#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Editor.Objects
{
    /// <summary>Finds classes by the names that agents use.</summary>
    internal sealed class TypeResolver : ITypeResolver
    {
        private const int MaxCandidates = 10;

        /// <param name="name">
        /// Short or full name, in any case. A nested class is <c>Outer+Inner</c> or <c>Outer.Inner</c>;
        /// <c>Name, Assembly</c> chooses between classes that differ only in the assembly.
        /// </param>
        /// <param name="baseType">A class or an interface; it is itself a possible answer, and so are abstract classes.</param>
        public Type Resolve(string name, Type baseType)
        {
            var comma = (name ?? "").IndexOf(',');
            var wanted = Normalize(comma < 0 ? name ?? "" : name!.Substring(0, comma));
            var assembly = comma < 0 ? null : name!.Substring(comma + 1).Trim();
            var kind = baseType == typeof(Component) ? "component type" : $"{baseType.Name} type";
            if (wanted.Length == 0)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"The name of the {kind} is empty.");
            }

            var all = TypeCache.GetTypesDerivedFrom(baseType).Append(baseType)
                .Where(t => assembly == null || string.Equals(t.Assembly.GetName().Name, assembly, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // The closest kind of match wins, so that a class can always be named exactly.
            var matches = Match(all, t => Normalize(t.FullName ?? t.Name), wanted);
            if (matches.Count == 0)
            {
                matches = Match(all, t => t.Name, wanted);
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            if (matches.Count > 1)
            {
                var sameName = matches.Select(t => t.FullName).Distinct().Count() < matches.Count;
                var shown = matches.Take(MaxCandidates).Select(t => sameName ? $"{t.FullName}, {t.Assembly.GetName().Name}" : t.FullName);
                throw new ToolException(
                    ToolErrorCodes.AmbiguousObject,
                    $"{matches.Count} classes match the {kind} '{name}': {string.Join(sameName ? "; " : ", ", shown)}"
                    + $"{(matches.Count > MaxCandidates ? ", ..." : "")}.",
                    sameName ? "Use the full name with the assembly, as listed." : "Use the full name with the namespace.");
            }

            var closest = NameSuggester.Closest(wanted.Substring(wanted.LastIndexOf('.') + 1), all.Select(t => t.Name).Distinct());
            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"There is no {kind} '{name}'.",
                (closest != null ? $"Did you mean '{closest}'? " : "")
                + "Use the class name, for example BoxCollider or MyGame.Health. A script must be compiled before it can be found.");
        }

        private static List<Type> Match(List<Type> types, Func<Type, string> nameOf, string wanted)
        {
            var sameCase = types.Where(t => nameOf(t) == wanted).ToList();
            return sameCase.Count > 0
                ? sameCase
                : types.Where(t => string.Equals(nameOf(t), wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private static string Normalize(string name)
        {
            return name.Trim().Replace('+', '.').Replace('/', '.');
        }
    }
}
