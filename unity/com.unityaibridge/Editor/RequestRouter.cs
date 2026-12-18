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
        private readonly ToolListMessage _toolList;

        public RequestRouter(
            ToolRegistry registry, ToolInvoker invoker, MainThreadDispatcher dispatcher, EditorStateTracker state)
        {
            _invoker = invoker;
            _dispatcher = dispatcher;
            _state = state;
            _toolList = new ToolListMessage { Tools = registry.Tools.Select(t => t.ToDescriptor()).ToList() };
        }

        /// <param name="send">Sends a message back to the client.</param>
        public void Handle(BridgeMessage message, Action<BridgeMessage> send)
        {
            switch (message)
            {
                case PingMessage _:
                    send(new PongMessage { State = _state.State, MainThreadLagMs = _state.MainThreadLagMs });
                    // The next ping shows whether the main thread has responded.
                    _state.Wake();
                    break;
                case ListToolsMessage _:
                    send(_toolList);
                    break;
                case CallMessage call:
                    Call(call, send);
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

        private void Call(CallMessage call, Action<BridgeMessage> send)
        {
            PreparedCall prepared;
            try
            {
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

                prepared = _invoker.Prepare(call.Tool, call.Args);
            }
            catch (Exception e)
            {
                send(ResultMessages.Failure(call.RequestId, call.Tool, _state.IsPlaying, e, default));
                return;
            }

            _dispatcher.Enqueue(call.RequestId, prepared, call.TimeoutMs, send);
        }
    }
}
