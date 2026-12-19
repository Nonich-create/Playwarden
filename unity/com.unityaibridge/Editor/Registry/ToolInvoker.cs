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
        public PreparedCall(ToolDefinition tool, object?[] arguments, JObject? args)
        {
            Tool = tool;
            Arguments = arguments;
            Args = args;
        }

        public ToolDefinition Tool { get; }

        /// <summary>Places of injected parameters are null.</summary>
        public object?[] Arguments { get; }

        /// <summary>What the agent sent, for the journal.</summary>
        public JObject? Args { get; }
    }

    /// <summary>
    /// Calls tools in two steps: <see cref="Prepare"/> before the call enters the queue,
    /// <see cref="InvokeAsync"/> when its turn comes.
    /// </summary>
    internal sealed class ToolInvoker
    {
        private readonly ToolRegistry _registry;
        private readonly AccessPolicy _policy;

        public ToolInvoker(ToolRegistry registry, AccessPolicy policy)
        {
            _registry = registry;
            _policy = policy;
        }

        /// <summary>Finds the tool, checks access and arguments. Uses no Unity API, safe on any thread.</summary>
        /// <exception cref="ToolException">The call is refused.</exception>
        public PreparedCall Prepare(string toolName, JObject? args)
        {
            if (!_registry.TryGet(toolName, out var tool))
            {
                var closest = NameSuggester.Closest(toolName, _registry.Tools.Select(t => t.Name));
                throw new ToolException(
                    ToolErrorCodes.InvalidArguments,
                    $"This editor has no tool '{toolName}'.",
                    closest != null
                        ? $"Did you mean '{closest}'?"
                        : "The tool list may be out of date, or the tool was excluded: see the Unity console.");
            }

            _policy.Demand(tool);
            return new PreparedCall(tool, ArgumentBinder.Bind(tool, args), args);
        }

        /// <summary>
        /// Runs the tool on the main thread. Exceptions of the tool come out as they are;
        /// <see cref="ResultMessages.Failure"/> turns them into an answer.
        /// </summary>
        public async Task<ToolResult> InvokeAsync(PreparedCall call, ToolContext context)
        {
            var tool = call.Tool;
            // Once more: the user may have turned the tool off while the call was waiting.
            _policy.Demand(tool);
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
