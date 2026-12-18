using System.Collections.Generic;
using NUnit.Framework;
using UnityAiBridge.Editor.Journal;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests.Journal
{
    public class UndoScopeTests
    {
        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (var gameObject in _created)
            {
                if (gameObject != null)
                {
                    Object.DestroyImmediate(gameObject);
                }
            }

            _created.Clear();
            Undo.ClearAll();
        }

        [Test]
        public void Scope_opens_a_group_named_after_the_tool()
        {
            Create("before");
            var before = Undo.GetCurrentGroup();

            var scope = UndoScope.Open("plant_tree");

            Assert.That(scope.Group, Is.GreaterThan(before));
            Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(scope.Group));
            Assert.That(Undo.GetCurrentGroupName(), Is.EqualTo("AI: plant_tree"));
        }

        [Test]
        public void Completed_scope_is_one_undo_step()
        {
            var before = Create("before");
            var scope = UndoScope.Open("plant");
            var first = Create("first");
            // A tool that opens groups of its own.
            Undo.IncrementCurrentGroup();
            var second = Create("second");
            scope.Complete();

            Undo.PerformUndo();

            Assert.That(first == null && second == null, Is.True, "One step reverts the whole command.");
            Assert.That(before != null, Is.True, "And nothing else.");
        }

        [Test]
        public void Changes_made_after_the_scope_do_not_join_it()
        {
            var scope = UndoScope.Open("plant");
            var inside = Create("inside");
            scope.Complete();
            var after = Create("after");

            Undo.PerformUndo();

            Assert.That(after == null, Is.True);
            Assert.That(inside != null, Is.True);
        }

        [Test]
        public void Rollback_reverts_what_the_scope_has_recorded_and_nothing_else()
        {
            var before = Create("before");
            var scope = UndoScope.Open("plant");
            var inside = Create("inside");
            Undo.RecordObject(before.transform, "Move");
            before.transform.position = Vector3.one;
            Undo.IncrementCurrentGroup();
            var second = Create("second");

            Assert.That(scope.Rollback(), Is.True);

            Assert.That(inside == null && second == null, Is.True);
            Assert.That(before != null, Is.True);
            Assert.That(before.transform.position, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void Rollback_of_a_scope_without_changes_keeps_what_was_done_before()
        {
            var before = Create("before");
            var scope = UndoScope.Open("look");

            Assert.That(scope.Rollback(), Is.True);

            Assert.That(before != null, Is.True);
        }

        [Test]
        public void Rollback_is_refused_when_others_have_recorded_changes_meanwhile()
        {
            var scope = UndoScope.Open("plant");
            var byTool = Create("by the tool");
            scope.Share();
            // The user clicks in the scene while the tool waits.
            Undo.IncrementCurrentGroup();
            var byUser = Create("by the user");

            Assert.That(scope.Rollback(), Is.False);

            Assert.That(byTool != null && byUser != null, Is.True, "Nothing is reverted.");
        }

        [Test]
        public void Shared_scope_that_nobody_else_has_used_is_rolled_back()
        {
            var scope = UndoScope.Open("plant");
            var byTool = Create("by the tool");
            scope.Share();

            Assert.That(scope.Rollback(), Is.True);

            Assert.That(byTool == null, Is.True);
        }

        [Test]
        public void Completed_scope_leaves_the_steps_of_others_alone()
        {
            var scope = UndoScope.Open("plant");
            var byTool = Create("by the tool");
            scope.Share();
            Undo.IncrementCurrentGroup();
            var byUser = Create("by the user");
            scope.Complete();

            Undo.PerformUndo();

            Assert.That(byUser == null, Is.True, "The step of the user is undone alone.");
            Assert.That(byTool != null, Is.True);
        }

        [Test]
        public void Closed_scope_does_nothing_more()
        {
            var scope = UndoScope.Open("plant");
            var inside = Create("inside");
            scope.Complete();

            Assert.That(scope.Rollback(), Is.False);

            Assert.That(inside != null, Is.True);
        }

        private GameObject Create(string name)
        {
            var gameObject = new GameObject(name);
            _created.Add(gameObject);
            Undo.RegisterCreatedObjectUndo(gameObject, "Create " + name);
            return gameObject;
        }
    }
}
