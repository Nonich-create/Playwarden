#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine.UIElements;

namespace UnityAiBridge.Tools
{
    /// <summary>
    /// What the importer of UXML does not look at: Unity reads an element it does not know as a label that says so, and logs an error
    /// only when the screen is built. A scan of the text finds these before.
    /// </summary>
    internal static class UxmlScan
    {
        private static readonly HashSet<string> Directives = new HashSet<string>(StringComparer.Ordinal)
        {
            "UXML", "Style", "Template", "Instance", "AttributeOverrides"
        };

        private static Dictionary<string, Type>? _named;

        /// <param name="uxml">The text of the document. A document that is not XML gives nothing: the importer reports it.</param>
        /// <param name="styleName">The file name of the USS that was written together with the document; null when there is none.</param>
        /// <returns>One line per doubt, each with its line in the document.</returns>
        public static List<string> Check(string uxml, string? styleName)
        {
            XDocument document;
            try
            {
                document = XDocument.Parse(uxml, LoadOptions.SetLineInfo);
            }
            catch (XmlException)
            {
                return new List<string>();
            }

            var found = new List<string>();
            var unknown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in document.Descendants())
            {
                var name = element.Name.LocalName;
                var fullName = FullName(element);
                if (Directives.Contains(name) || IsObjectField(element, fullName) || FindClass(fullName) != null || !unknown.Add(fullName))
                {
                    continue;
                }

                var line = ((IXmlLineInfo)element).LineNumber;
                found.Add(
                    element.Name.NamespaceName.Length == 0
                        ? $"Line {line}: <{name}> has no namespace, so Unity does not know it and shows a label 'Unknown type'. "
                          + $"Declare xmlns:ui=\"UnityEngine.UIElements\" on the root and write <ui:{name}>."
                        : $"Line {line}: <{name}> is not an element of Unity: there is no class {fullName}. Unity shows a label 'Unknown type' there and logs an error.");
            }

            if (styleName != null && !document.Descendants().Any(e => e.Name.LocalName == "Style" && Names(e.Attribute("src")?.Value, styleName)))
            {
                found.Add($"The document has no <Style src=\"{styleName}\"/>, so the styles that were written with it are not used.");
            }

            return found;
        }

        /// <summary>
        /// The class of an element: elements are named after their class, or with the name in their <c>[UxmlElement]</c>. Null when there is none.
        /// </summary>
        private static Type? FindClass(string fullName)
        {
            _named ??= NamedClasses();
            return _named.TryGetValue(fullName, out var named)
                ? named
                : AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(fullName, false)).FirstOrDefault(t => t != null);
        }

        private static Dictionary<string, Type> NamedClasses()
        {
            var found = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (var type in TypeCache.GetTypesWithAttribute<UxmlElementAttribute>())
            {
                var name = type.GetCustomAttribute<UxmlElementAttribute>()?.name;
                if (!string.IsNullOrEmpty(name))
                {
                    found[string.IsNullOrEmpty(type.Namespace) ? name! : type.Namespace + "." + name] = type;
                }
            }

            return found;
        }

        // Such as <Bindings> in any element: it is no class, but the name of a field of its parent, which holds the objects in it.
        private static bool IsObjectField(XElement element, string name)
        {
            if (element.Parent == null)
            {
                return false;
            }

            // What stands for an empty place in a list of such objects.
            if (name == "null")
            {
                return true;
            }

            var owner = element.Parent.Name.LocalName == "Instance" ? typeof(TemplateContainer) : FindClass(FullName(element.Parent));
            // Unity keeps these fields in a class inside of the class of the element.
            return owner != null && TypeCache.GetFieldsWithAttribute<UxmlObjectReferenceAttribute>()
                .Any(f => f.GetCustomAttribute<UxmlObjectReferenceAttribute>()?.name == name
                          && (f.DeclaringType!.IsAssignableFrom(owner) || f.DeclaringType.DeclaringType?.IsAssignableFrom(owner) == true));
        }

        private static string FullName(XElement element)
        {
            var space = element.Name.NamespaceName;
            return space.Length == 0 ? element.Name.LocalName : space + "." + element.Name.LocalName;
        }

        private static bool Names(string? source, string fileName)
        {
            if (source == null)
            {
                return false;
            }

            var path = source.Split('?')[0].Replace('\\', '/');
            return string.Equals(path.Substring(path.LastIndexOf('/') + 1), fileName, StringComparison.OrdinalIgnoreCase);
        }
    }
}
