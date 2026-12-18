using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Editor.Tests.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine.TestTools;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>
    /// The other tests replace the dispatcher to play a domain reload. Here Unity really unloads the domain:
    /// only the files and SessionState connect the two halves of the test.
    /// </summary>
    public class DomainReloadTests
    {
        private const string RootKey = "UnityAiBridge.tests.reload.root";
        private const string CompletionsKey = "UnityAiBridge.tests.reload.completions";
        private const string PrefsKey = "UnityAiBridge.tests.reload";

        [UnityTest]
        public IEnumerator Waiting_operation_is_finished_and_a_running_tool_is_interrupted_after_a_script_reload()
        {
            var root = Path.Combine(Path.GetTempPath(), "UnityAiBridge.tests", Path.GetRandomFileName());
            SessionState.SetString(RootKey, root);
            SessionState.EraseString(CompletionsKey);
            var store = new TestStore(root, CompletionsKey, "session-1");
            var invoker = CreateInvoker();
            var dispatcher = new MainThreadDispatcher(
                invoker, new EditorStateTracker(null), store.Journal, store.Completions, store.Files, 0);
            var answers = new List<BridgeMessage>();
            dispatcher.Enqueue("r1", invoker.Prepare(nameof(Methods.Begin), null), 60000, answers.Add);
            dispatcher.Enqueue("r2", invoker.Prepare(nameof(Methods.Hang), null), 60000, answers.Add);
            dispatcher.Update();
            dispatcher.Update();
            dispatcher.Update();
            Assert.That(GateCompletion.Attempts, Is.EqualTo(1), "The first one waits for its completion, the second one runs.");

            // What BridgeHost does when Unity is about to unload the domain.
            dispatcher.Stop(EditorState.Reloading);
            store.Journal.Dispose();
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();

            // Everything above is gone, and static fields are back to their defaults.
            Assert.That(GateCompletion.Attempts, Is.Zero, "The domain was not reloaded.");
            store = new TestStore(SessionState.GetString(RootKey, ""), CompletionsKey, "session-1");
            try
            {
                dispatcher = new MainThreadDispatcher(
                    CreateInvoker(), new EditorStateTracker(null), store.Journal, store.Completions, store.Files, 0);
                var inbox = new List<BridgeMessage>();
                dispatcher.Query("r1", inbox.Add);
                dispatcher.Query("r2", inbox.Add);
                var fates = inbox.Cast<QueryResultMessage>().ToList();
                Assert.That(fates[0].Status, Is.EqualTo(CommandStatus.Waiting));
                Assert.That(fates[1].Status, Is.EqualTo(CommandStatus.Interrupted));
                Assert.That(fates[1].Result.Error.Code, Is.EqualTo(ErrorCodes.OutcomeUnknown));
                Assert.That(fates[1].Result.Error.Message, Does.Contain("interrupted by a script reload"));

                GateCompletion.Open = true;
                dispatcher.Update();

                var result = inbox.OfType<ResultMessage>().Single();
                Assert.That(result.RequestId, Is.EqualTo("r1"));
                Assert.That(result.Ok, Is.True);
                Assert.That((string)result.Data["label"], Is.EqualTo("reload"));
                Assert.That((int)result.Data["attempts"], Is.EqualTo(2), "One attempt before the reload and one after it.");
                Assert.That(store.Journal.Entries.Select(e => e.Status), Is.EqualTo(
                    new[] { CommandStatus.Succeeded, CommandStatus.Interrupted }));
                Assert.That(SessionState.GetString(CompletionsKey, ""), Is.Empty);
                dispatcher.Stop(EditorState.ShuttingDown);
            }
            finally
            {
                store.Dispose();
                SessionState.EraseString(RootKey);
                EditorPrefs.DeleteKey(PrefsKey);
            }
        }

        private static ToolInvoker CreateInvoker()
        {
            var tools = new[] { nameof(Methods.Begin), nameof(Methods.Hang) }
                .Select(name => ToolTestHelper.Candidate(typeof(Methods), name));
            return new ToolInvoker(ToolRegistry.Build(tools), new AccessPolicy(PrefsKey));
        }

        private static class Methods
        {
            public static ToolResult Begin()
            {
                return ToolResult.CompleteWhen<GateCompletion>(new { Label = "reload" }, TimeSpan.FromSeconds(600));
            }

            public static async Task<ToolResult> Hang()
            {
                await new TaskCompletionSource<bool>().Task;
                return ToolResult.Ok();
            }
        }
    }
}
