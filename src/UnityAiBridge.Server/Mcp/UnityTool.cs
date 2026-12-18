using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Protocol;
using UnityAiBridge.Server.Connection;

namespace UnityAiBridge.Server.Mcp;

/// <summary>An MCP tool that is executed by the editor.</summary>
internal sealed class UnityTool : McpServerTool
{
    private const string ReadOnlyAccess = "ReadOnly";

    private readonly EditorConnection _connection;
    private readonly bool _changes;
    private readonly bool _paged;

    /// <exception cref="ArgumentException">The schema of the arguments is not one of an object.</exception>
    public UnityTool(ToolDescriptor descriptor, EditorConnection connection)
    {
        _connection = connection;
        Descriptor = descriptor;
        _changes = descriptor.Access != ReadOnlyAccess;
        _paged = descriptor.InputSchema["properties"] is JObject properties && properties.ContainsKey("cursor");
        ProtocolTool = new Tool
        {
            Name = descriptor.Name,
            Description = descriptor.Description,
            InputSchema = JsonConversion.ToElement(descriptor.InputSchema),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = !_changes,
                // Without a value clients take every tool that writes for a destructive one.
                DestructiveHint = _changes && descriptor.Destructive,
                OpenWorldHint = false
            }
        };
    }

    public ToolDescriptor Descriptor { get; }

    public override Tool ProtocolTool { get; }

    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var arguments = JsonConversion.ToArguments(request.Params.Arguments);
        ResultMessage result;
        if (request.Params.ProgressToken is { } token)
        {
            // Sent one by one, and all of them before the answer.
            var queue = Channel.CreateUnbounded<ProgressMessage>();
            var sending = SendProgressAsync(request.Server, token, queue.Reader, cancellationToken);
            try
            {
                result = await _connection.CallAsync(
                    Descriptor.Name, arguments, p => queue.Writer.TryWrite(p), cancellationToken);
            }
            finally
            {
                queue.Writer.Complete();
            }

            await sending;
        }
        else
        {
            result = await _connection.CallAsync(Descriptor.Name, arguments, null, cancellationToken);
        }

        return ToolResults.FromEditor(result, _changes, _paged, Descriptor.Name);
    }

    private static async Task SendProgressAsync(
        McpServer server, ProgressToken token, ChannelReader<ProgressMessage> queue, CancellationToken cancellationToken)
    {
        await foreach (var progress in queue.ReadAllAsync(cancellationToken))
        {
            await server.NotifyProgressAsync(
                token,
                new ProgressNotificationValue { Progress = progress.Value, Total = 1, Message = progress.Message },
                cancellationToken: cancellationToken);
        }
    }
}
