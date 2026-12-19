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

    /// <summary>
    /// Reads and writes fields and properties of live objects, also private ones and those that Unity does not serialize.
    /// A path looks like <c>score</c>, <c>inventory.items[0].count</c> or <c>slots["head"].name</c>.
    /// </summary>
    /// <remarks>It runs the code of the game: a getter may change the state of the game.</remarks>
    public interface IMemberAccessor
    {
        /// <summary>
        /// Reads a member. What the game does wrong, such as a getter that throws or a null in the middle of the path,
        /// is in the reading: the other members can still be read.
        /// </summary>
        /// <param name="target">The object, such as a component.</param>
        /// <param name="path">The member to read; not empty.</param>
        /// <exception cref="ToolException">The path is wrong: no such member, or a part of it cannot be indexed.</exception>
        MemberReading Read(Object target, string path);

        /// <summary>
        /// Writes a member. Nothing is changed when the path or the value is wrong, and also when the path leads into an
        /// asset: a game must not change the project.
        /// </summary>
        /// <exception cref="ToolException">The path is wrong, the value does not fit, the member cannot be written, or it is in an asset.</exception>
        void Write(Object target, string path, JToken value);
    }

    /// <summary>What <see cref="IMemberAccessor.Read"/> found.</summary>
    public sealed class MemberReading
    {
        public MemberReading(JToken value, bool failed, string? truncated = null)
        {
            Value = value;
            Failed = failed;
            Truncated = truncated;
        }

        /// <summary>The value as JSON. When <see cref="Failed"/>, an object <c>{"error": "..."}</c>.</summary>
        public JToken Value { get; }

        /// <summary>The game threw an exception, or the path leads through null or past the end of a list.</summary>
        public bool Failed { get; }

        /// <summary>What is left out of the value, and how to read it; null when the value is whole.</summary>
        public string? Truncated { get; }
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
