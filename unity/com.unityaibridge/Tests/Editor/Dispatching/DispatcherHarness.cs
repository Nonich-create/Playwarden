using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.History;
using UnityAiBridge.Editor.Journal;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Editor.Tests.Journal;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Tests.Dispatching
{
    /// <summary>
    /// A dispatcher with its journal in a temporary folder, and the ways to put it through a domain reload
    /// and a restart of the editor without doing either.
    /// </summary>
    internal sealed class DispatcherHarness : IDisposable
    {
        private const int Long = 60000;
        private const int WaitMs = 5000;

        private readonly string _prefsKey;
        private readonly bool _recordChanges;
        private readonly List<MainThreadDispatcher> _abandoned = new List<MainThreadDispatcher>();
        private int _wakes;

        /// <param name="tools">Tool methods with the attributes to register them with.</param>
        /// <param name="realProject">The folder of the open project, for tools that change its assets.</param>
        /// <param name="recordChanges">The dispatcher writes what the commands have changed into the journal.</param>
        public DispatcherHarness(
            string prefsKey, IEnumerable<(System.Reflection.MethodInfo, BridgeToolAttribute)> tools, string realProject = null,
            bool recordChanges = false)
        {
            _prefsKey = prefsKey;
            _recordChanges = recordChanges;
            EditorPrefs.DeleteKey(prefsKey);
            EditorPrefs.DeleteKey(prefsKey + ".stopped");
            Policy = new AccessPolicy(prefsKey);
            Invoker = new ToolInvoker(ToolRegistry.Build(tools), Policy);
            Store = new TestStore(realProject: realProject);
            Create();
        }

        /// <summary>For the second half of a test that really reloads the domain: the store of the first half, and its access settings.</summary>
        public DispatcherHarness(
            string prefsKey, IEnumerable<(System.Reflection.MethodInfo, BridgeToolAttribute)> tools, TestStore store, bool recordChanges = false)
        {
            _prefsKey = prefsKey;
            _recordChanges = recordChanges;
            Policy = new AccessPolicy(prefsKey);
            Invoker = new ToolInvoker(ToolRegistry.Build(tools), Policy);
            Store = store;
            Create();
        }

        public TestStore Store { get; }

        /// <summary>For the dispatcher of the next domain.</summary>
        public int TakeOverGraceMs { get; set; }

        /// <summary>For the dispatcher of the next domain.</summary>
        public int PollIntervalMs { get; set; }

        public AccessPolicy Policy { get; }

        public ToolInvoker Invoker { get; }

        public MainThreadDispatcher Dispatcher { get; private set; }

        /// <summary>The recorder of the changes of the commands; null when the harness was made without it.</summary>
        public ChangeRecorder Changes { get; private set; }

        /// <summary>The paths of the objects, shared by the recorder and by a feed of the changes that a test makes.</summary>
        public ObjectLabels Labels { get; private set; }

        public EditorStateTracker State { get; private set; }

        /// <summary>Everything that the senders of commands have got.</summary>
        public BlockingCollection<BridgeMessage> Answers { get; } = new BlockingCollection<BridgeMessage>();

        /// <summary>How many times the editor was asked for an update.</summary>
        public int Wakes => Volatile.Read(ref _wakes);

        public List<ResultMessage> Results => Answers.OfType<ResultMessage>().ToList();

        public void Enqueue(string requestId, string tool, JObject args = null, int timeoutMs = Long, string client = "", bool dryRun = false)
        {
            Dispatcher.Enqueue(requestId, Invoker.Prepare(tool, args, dryRun), timeoutMs, Answers.Add, client);
        }

        public void Update(int times = 1)
        {
            for (var i = 0; i < times; i++)
            {
                Dispatcher.Update();
            }
        }

        /// <summary>Waits for an answer that a background thread sends.</summary>
        public ResultMessage Take()
        {
            Assert.That(Answers.TryTake(out var message, WaitMs), Is.True, "No answer.");
            return (ResultMessage)message;
        }

        /// <summary>Asks about a command as a client that has nothing to do with it.</summary>
        public QueryResultMessage Query(string requestId, List<BridgeMessage> inbox = null)
        {
            inbox ??= new List<BridgeMessage>();
            var before = inbox.Count;
            Dispatcher.Query(requestId, inbox.Add);
            Assert.That(inbox.Count, Is.EqualTo(before + 1), "A query is answered at once.");
            return (QueryResultMessage)inbox[before];
        }

        public JournalEntry Entry(string requestId)
        {
            Assert.That(Store.Journal.TryGet(requestId, out var entry), Is.True, $"The journal does not know {requestId}.");
            return entry;
        }

        /// <summary>The domain is unloaded and loaded again: SessionState and the files are what is left.</summary>
        public void Reload()
        {
            Dispatcher.Stop(EditorState.Reloading);
            Store.Reload();
            Create();
        }

        /// <summary>The editor is closed and started again.</summary>
        public void Restart(string editorSessionId = "session-2")
        {
            Dispatcher.Stop(EditorState.ShuttingDown);
            Store.Restart(editorSessionId);
            Create();
        }

        /// <summary>The editor process dies: nothing gets a chance to stop.</summary>
        public void Crash(string editorSessionId = "session-2")
        {
            // Its events must not reach a journal that is closed.
            Changes?.Dispose();
            _abandoned.Add(Dispatcher);
            Store.Restart(editorSessionId);
            Create();
        }

        public void Dispose()
        {
            Dispatcher.Stop(EditorState.ShuttingDown);
            foreach (var dispatcher in _abandoned)
            {
                // Only for its timers.
                dispatcher.Stop(EditorState.ShuttingDown);
            }

            Store.Dispose();
            EditorPrefs.DeleteKey(_prefsKey);
            EditorPrefs.DeleteKey(_prefsKey + ".stopped");
        }

        private void Create()
        {
            State = new EditorStateTracker(() => Interlocked.Increment(ref _wakes));
            Labels = new ObjectLabels();
            Changes = _recordChanges ? new ChangeRecorder(Store.Journal, Store.Files, Labels) : null;
            Dispatcher = new MainThreadDispatcher(Invoker, State, Store.Journal, Store.Completions, Store.Files, PollIntervalMs, TakeOverGraceMs, Changes);
        }
    }
}
