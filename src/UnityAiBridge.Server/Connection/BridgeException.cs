using UnityAiBridge.Protocol;

namespace UnityAiBridge.Server.Connection;

/// <summary>A failure that the agent has to see, with one of <see cref="ErrorCodes"/>.</summary>
internal sealed class BridgeException(ErrorInfo error) : Exception(error.Message)
{
    public BridgeException(string code, string message, string? hint = null)
        : this(new ErrorInfo { Code = code, Message = message, Hint = hint })
    {
    }

    public ErrorInfo Error { get; } = error;
}
