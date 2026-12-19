#nullable enable

using UnityEditor;

namespace UnityAiBridge.Editor.Journal
{
    /// <summary>
    /// The Undo group of one step of the agent: a tool call, or one attempt to finish a long operation.
    /// Main thread only.
    /// </summary>
    /// <remarks>
    /// Unity has one linear Undo stack, shared with the user. The scope keeps the changes of a tool apart from
    /// what was done before and after it, so that they can be undone as one step and reverted when the tool fails.
    /// It cannot tell who has recorded a change, only that somebody else has opened a group in the meantime.
    /// </remarks>
    internal sealed class UndoScope
    {
        public const string NamePrefix = "AI: ";

        private readonly string _name;
        private bool _shared;
        private bool _closed;

        private UndoScope(string name, int group)
        {
            _name = name;
            Group = group;
        }

        /// <summary>The number of the group. It is valid until the editor is closed.</summary>
        public int Group { get; }

        // While the tool was waiting, the user or another script has started an action of their own.
        private bool HasForeignGroups => _shared && Undo.GetCurrentGroup() != Group;

        public static UndoScope Open(string toolName)
        {
            // Ends the group that is open now: the changes of the tool must not join an action of the user.
            Undo.IncrementCurrentGroup();
            var name = NamePrefix + toolName;
            Undo.SetCurrentGroupName(name);
            return new UndoScope(name, Undo.GetCurrentGroup());
        }

        /// <summary>
        /// Call when the tool has returned control without finishing. From now on the editor runs,
        /// and changes of others can get between the changes of the tool.
        /// </summary>
        public void Share()
        {
            _shared = true;
        }

        /// <summary>Closes the group after a success.</summary>
        public void Complete()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            // Changes announced with Undo.RecordObject are written only now; later they would get into the next group.
            Undo.FlushUndoRecordObjects();
            if (!HasForeignGroups)
            {
                // A tool may have opened groups of its own. One Undo step must revert the whole command.
                Undo.CollapseUndoOperations(Group);
                if (Undo.GetCurrentGroup() == Group)
                {
                    // The records of the tool have given the group their own names.
                    Undo.SetCurrentGroupName(_name);
                }
            }

            Undo.IncrementCurrentGroup();
        }

        /// <summary>Reverts what was recorded since the scope was opened.</summary>
        /// <param name="all">Also groups with another name: nobody else could record anything, so the tool has opened them itself.</param>
        /// <returns>
        /// False when nothing was reverted: others have changed something in the meantime,
        /// and their changes would be reverted too.
        /// </returns>
        public bool Rollback(bool all = false)
        {
            if (_closed)
            {
                return false;
            }

            _closed = true;
            Undo.FlushUndoRecordObjects();
            var foreign = !all && HasForeignGroups;
            if (!foreign)
            {
                Undo.RevertAllDownToGroup(Group);
            }

            Undo.IncrementCurrentGroup();
            return !foreign;
        }
    }
}
