#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Editor.Security;
using UnityAiBridge.Sdk;
using UnityEditor;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>A call that passed all checks that do not depend on the moment of execution.</summary>
    internal sealed class PreparedCall
    {
        public PreparedCall(ToolDefinition tool, object?[] arguments, JObject? args, bool dryRun = false, bool byUser = false)
        {
            Tool = tool;
            Arguments = arguments;
            Args = args;
            DryRun = dryRun;
            ByUser = byUser;
        }

        public ToolDefinition Tool { get; }

        /// <summary>Places of injected parameters are null.</summary>
        public object?[] Arguments { get; }

        /// <summary>What the agent sent, for the journal.</summary>
        public JObject? Args { get; }

        /// <summary>What the call does is reverted before the answer.</summary>
        public bool DryRun { get; }

        /// <summary>A button of the window, not an agent: neither the levels nor the Emergency Stop limit it.</summary>
        public bool ByUser { get; }
    }

    /// <summary>
    /// Calls tools in two steps: <see cref="Prepare"/> before the call enters the queue,
    /// <see cref="InvokeAsync"/> when its turn comes.
    /// </summary>
    internal sealed class ToolInvoker
    {
        private readonly AccessPolicy _policy;

        // Replaced as a whole when the tools are looked for again.
        private volatile ToolRegistry _registry;

        public ToolInvoker(ToolRegistry registry, AccessPolicy policy)
        {
            _registry = registry;
            _policy = policy;
        }

        /// <summary>The tools that calls are matched with.</summary>
        public ToolRegistry Registry => _registry;

        /// <summary>The user has stopped the agents. Any thread.</summary>
        public bool IsStopped => _policy.IsStopped;

        /// <summary>Calls from now on find their tools in this registry; those on their way keep theirs.</summary>
        public void Use(ToolRegistry registry)
        {
            _registry = registry;
        }

        /// <summary>The first check of every call, also of those that no tool of the list stands for. Any thread.</summary>
        /// <exception cref="ToolException">The user has stopped the agents.</exception>
        public void CheckNotStopped()
        {
            _policy.CheckNotStopped();
        }

        /// <summary>Finds the tool, checks access and arguments. Uses no Unity API, safe on any thread.</summary>
        /// <param name="dryRun">The call is only to be tried, which the tool has to support.</param>
        /// <exception cref="ToolException">The call is refused.</exception>
        public PreparedCall Prepare(string toolName, JObject? args, bool dryRun = false)
        {
            var tool = Find(toolName);
            if (dryRun && !tool.SupportsDryRun)
            {
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"Tool '{toolName}' does not support a dry run. Nothing was changed.",
                    tool.Access == AccessLevel.ReadOnly
                        ? "It changes nothing: call it without dryRun."
                        : "Only the tools with the argument 'dryRun' can be tried without a trace.");
            }

            return new PreparedCall(tool, ArgumentBinder.Bind(tool, args), tool.ForJournal(args), dryRun);
        }

        /// <summary>A call that the user makes with a button. No message of a client leads here.</summary>
        /// <exception cref="ToolException">There is no such tool, or an argument is wrong.</exception>
        public PreparedCall PrepareForUser(string toolName, JObject args)
        {
            if (!_registry.TryGet(toolName, out var tool))
            {
                throw new ToolException(ToolErrorCodes.WrongEditorState, $"The editor has no tool '{toolName}': see the Unity console.");
            }

            return new PreparedCall(tool, ArgumentBinder.Bind(tool, args), tool.ForJournal(args), byUser: true);
        }

        /// <summary>Finds a tool that the user allows. Uses no Unity API, safe on any thread.</summary>
        /// <exception cref="ToolException">There is no such tool, or it is turned off.</exception>
        public ToolDefinition Find(string toolName)
        {
            if (!_registry.TryGet(toolName, out var tool))
            {
                var closest = NameSuggester.Closest(toolName, _registry.Tools.Where(t => !t.IsServerPart).Select(t => t.Name));
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"This editor has no tool '{toolName}'.",
                    closest != null
                        ? $"Did you mean '{closest}'?"
                        : "The tool list may be out of date, or the tool was excluded: see the Unity console.");
            }

            _policy.Demand(tool);
            return tool;
        }

        /// <summary>
        /// Runs the tool on the main thread. Exceptions of the tool come out as they are;
        /// <see cref="ResultMessages.Failure"/> turns them into an answer.
        /// </summary>
        public async Task<ToolResult> InvokeAsync(PreparedCall call, ToolContext context)
        {
            var tool = call.Tool;
            // Once more: the user may have turned the tool off while the call was waiting.
            if (!call.ByUser)
            {
                _policy.Demand(tool);
            }

            CheckMode(tool, EditorApplication.isPlaying);

            var arguments = (object?[])call.Arguments.Clone();
            for (var i = 0; i < arguments.Length; i++)
            {
                if (tool.Parameters[i].Injected)
                {
                    arguments[i] = Inject(tool.Parameters[i].Type, context);
                }
            }

            var returned = Call(tool.Method, arguments);
            if (typeof(Task).IsAssignableFrom(tool.Method.ReturnType))
            {
                var task = returned as Task
                           ?? throw new InvalidOperationException($"Tool '{tool.Name}' returned null instead of a task.");
                await task;
                returned = tool.Method.ReturnType.GetProperty(nameof(Task<object>.Result))!.GetValue(task);
            }

            return returned as ToolResult ?? ToolResult.Ok(returned);
        }

        /// <summary>Checks a level that a running call turned out to need, see <see cref="ToolContext.Demand"/>.</summary>
        /// <exception cref="ToolException">The user does not allow it.</exception>
        public void Demand(string toolName, AccessLevel level)
        {
            _policy.Demand(toolName, level);
        }

        internal static void CheckMode(ToolDefinition tool, bool isPlaying)
        {
            if ((tool.Modes & (isPlaying ? ToolModes.Play : ToolModes.Edit)) == 0)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Tool '{tool.Name}' does not work in {(isPlaying ? "Play" : "Edit")} Mode.",
                    isPlaying ? "Call exit_play_mode first." : "Call enter_play_mode first.");
            }
        }

        private static object Inject(Type type, ToolContext context)
        {
            return type == typeof(ToolContext) ? context
                : type == typeof(CancellationToken) ? context.CancellationToken
                : ToolServices.Get(type);
        }

        private static object? Call(MethodInfo method, object?[] arguments)
        {
            try
            {
                return method.Invoke(null, arguments);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                // The tool's own exception, with its stack trace.
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
    }
}
