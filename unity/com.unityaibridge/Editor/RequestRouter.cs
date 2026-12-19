#nullable enable

using System;
using System.Linq;
using System.Text.RegularExpressions;
using UnityAiBridge.Editor.Dispatching;
using UnityAiBridge.Editor.Registry;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor
{
    /// <summary>Decides what to do with a message of a client. Any thread, never blocks, uses no Unity API.</summary>
    internal sealed class RequestRouter
    {
        // The id also names files of the command.
        private static readonly Regex ValidRequestId = new Regex("^[a-zA-Z0-9_-]{1,64}$");

        private readonly ToolInvoker _invoker;
        private readonly MainThreadDispatcher _dispatcher;
        private readonly EditorStateTracker _state;

        // Replaced as a whole when the tools are looked for again.
        private volatile ToolListMessage _toolList;

        public RequestRouter(
            ToolRegistry registry, ToolInvoker invoker, MainThreadDispatcher dispatcher, EditorStateTracker state)
        {
            _invoker = invoker;
            _dispatcher = dispatcher;
            _state = state;
            _toolList = Describe(registry);
        }

        /// <summary>The next list of tools that a client asks for is made of this registry.</summary>
        public void Use(ToolRegistry registry)
        {
            _toolList = Describe(registry);
        }

        /// <param name="send">Sends a message back to the client.</param>
        /// <param name="client">The name and the session of the client, for the history of commands.</param>
        public void Handle(BridgeMessage message, Action<BridgeMessage> send, string client = "")
        {
            switch (message)
            {
                case PingMessage _:
                    send(new PongMessage { State = _state.State, MainThreadLagMs = _state.MainThreadLagMs });
                    // The next ping shows whether the main thread has responded.
                    _state.Wake();
                    break;
                case ListToolsMessage _:
                    // The list of tools is not a command, and it is how a stopped server learns what the editor has.
                    send(_toolList);
                    break;
                case CallMessage call:
                    Call(call, send, client);
                    break;
                case CancelMessage cancel:
                    _dispatcher.Cancel(cancel.RequestId);
                    break;
                case QueryMessage query:
                    _dispatcher.Query(query.RequestId, send);
                    break;
                default:
                    BridgeLog.Error($"The editor does not handle the message '{message.Kind}'.");
                    break;
            }
        }

        private static ToolListMessage Describe(ToolRegistry registry)
        {
            return new ToolListMessage { Tools = registry.Tools.Where(t => !t.IsServerPart).Select(t => t.ToDescriptor()).ToList() };
        }

        private void Call(CallMessage call, Action<BridgeMessage> send, string client)
        {
            PreparedCall prepared;
            try
            {
                // Before everything, also before the answer to a used id and before the tools that only the server asks for:
                // a stopped agent gets nothing done, and it learns why.
                _invoker.CheckNotStopped();
                if (!ValidRequestId.IsMatch(call.RequestId))
                {
                    throw new ToolException(
                        ToolErrorCodes.InvalidArguments, "The request id must be 1 to 64 letters, digits, '_' or '-'.");
                }

                // Before the other checks: the answer of a used id does not depend on what the call asks for now,
                // and after a script reload its tool may be gone.
                if (_dispatcher.TryRepeat(call.RequestId, send))
                {
                    return;
                }

                if (call.TimeoutMs <= 0)
                {
                    throw new ToolException(ToolErrorCodes.InvalidArguments, "The time limit of a command must be positive.");
                }

                prepared = _invoker.Prepare(call.Tool, call.Args, call.DryRun);
            }
            catch (Exception e)
            {
                // The user sees why an agent got nothing done, such as a level that is off. Calls of a stopped agent are counted instead:
                // it may repeat them without end.
                if (e is ToolException refused && refused.Code != ToolErrorCodes.InvalidArguments && refused.Code != ToolErrorCodes.AgentStopped)
                {
                    BridgeLog.Notice($"{(client.Length == 0 ? "A client" : client)}: '{call.Tool}' was refused, {refused.Code}: {refused.Message}");
                }

                send(ResultMessages.Failure(call.RequestId, call.Tool, _state.IsPlaying, e, default));
                return;
            }

            _dispatcher.Enqueue(call.RequestId, prepared, call.TimeoutMs, send, client);
        }
    }
}
