#nullable enable

using System;
using Newtonsoft.Json.Linq;
using Object = UnityEngine.Object;

namespace UnityAiBridge.Sdk
{
    /// <summary>Turns references that agents use into objects and back.</summary>
    public interface IObjectResolver
    {
        /// <param name="reference">
        /// An id from an earlier result, a scene path such as <c>/Root/Child[1]</c>, an asset path or a GlobalObjectId.
        /// </param>
        /// <exception cref="ToolException">Nothing or more than one object matches.</exception>
        T Resolve<T>(string reference)
            where T : Object;

        string GetId(Object target);
    }

    /// <summary>
    /// Reads and writes serialized properties of any object. A path looks like <c>m_Mass</c>, <c>stats.health</c> or
    /// <c>items[0].name</c>; an empty path means the whole object.
    /// </summary>
    public interface IPropertyAccessor
    {
        /// <param name="target">The object, such as a component.</param>
        /// <param name="path">The property to read.</param>
        /// <param name="depth">How many levels of nested objects to show below the first one.</param>
        /// <returns>
        /// <c>value</c> in the form that <see cref="Write"/> accepts, its <c>type</c>, the <c>types</c> of the nested
        /// properties by path, and in <c>truncated</c> what was left out and why.
        /// </returns>
        /// <exception cref="ToolException">There is no such property.</exception>
        JObject Read(Object target, string path, int depth);

        /// <summary>
        /// Changes the object with Undo. When something is wrong, nothing is changed. Nested objects keep the members
        /// that are not given; an array gets exactly the given elements.
        /// </summary>
        /// <param name="target">The object, such as a component.</param>
        /// <param name="path">The property to write.</param>
        /// <param name="value">The value; for an empty path an object of paths and values, which are written together.</param>
        /// <exception cref="ToolException">There is no such property, or the value does not fit it.</exception>
        void Write(Object target, string path, JToken value);
    }

    public interface ITypeResolver
    {
        /// <param name="name">Short or full type name.</param>
        /// <param name="baseType">The found type must derive from it.</param>
        /// <exception cref="ToolException">Nothing or more than one type matches.</exception>
        Type Resolve(string name, Type baseType);
    }

    /// <summary>
    /// Makes file changes undoable. Unity's Undo does not cover files, so a tool reports them here.
    /// </summary>
    public interface IFileJournal
    {
        /// <summary>Call before changing or deleting a file.</summary>
        void Backup(string path);

        /// <summary>Call for a file that the tool has created.</summary>
        void RegisterCreated(string path);
    }
}
