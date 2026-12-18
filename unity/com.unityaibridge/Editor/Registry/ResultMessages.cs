#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using UnityAiBridge.Protocol;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Editor.Registry
{
    /// <summary>Turns the outcome of a tool into the protocol's <c>result</c> message.</summary>
    internal static class ResultMessages
    {
        /// <summary>Main thread only: reading the returned object may call Unity.</summary>
        /// <param name="access">The level of the tool. The tool itself may be gone after a script reload.</param>
        /// <param name="usesUndo">The tool changes objects and not only the state of the editor.</param>
        /// <param name="playMode">The tool was called in Play Mode.</param>
        /// <exception cref="Newtonsoft.Json.JsonException">The returned object cannot be written as JSON.</exception>
        public static ResultMessage Success(string requestId, AccessLevel access, bool usesUndo, bool playMode, ToolResult result)
        {
            if (result.Completion != null)
            {
                throw new ArgumentException("The operation is not finished yet.", nameof(result));
            }

            return new ResultMessage
            {
                RequestId = requestId,
                Ok = true,
                Data = result.Data == null ? null : ToolJson.ToToken(result.Data),
                Images = result.Png == null ? null : new List<ImageData>
                {
                    new ImageData { MimeType = "image/png", Base64 = Convert.ToBase64String(result.Png) }
                },
                PlayMode = playMode,
                // Leaving Play Mode restores the scene, but not files, settings and the editor itself.
                Persistent = access != AccessLevel.ReadOnly && !(playMode && usesUndo && access == AccessLevel.SceneWrite)
            };
        }

        /// <summary>Also writes unexpected exceptions to the console: the answer carries no stack trace.</summary>
        public static ResultMessage Failure(
            string requestId, string toolName, bool playMode, Exception exception, CancellationToken cancellationToken)
        {
            return new ResultMessage
            {
                RequestId = requestId,
                Ok = false,
                Error = Describe(requestId, toolName, exception, cancellationToken),
                PlayMode = playMode
            };
        }

        private static ErrorInfo Describe(
            string requestId, string toolName, Exception exception, CancellationToken cancellationToken)
        {
            if (exception is ToolException expected)
            {
                return new ErrorInfo { Code = expected.Code, Message = expected.Message, Hint = expected.Hint };
            }

            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                return new ErrorInfo { Code = ErrorCodes.Cancelled, Message = $"Tool '{toolName}' was cancelled." };
            }

            BridgeLog.Error($"Tool '{toolName}' failed, request {requestId}.", exception);
            return new ErrorInfo
            {
                Code = ErrorCodes.ToolFailed,
                Message = $"{exception.GetType().Name}: {exception.Message}",
                Hint = "The stack trace is in the Unity console."
            };
        }
    }
}
