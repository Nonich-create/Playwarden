using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Playwarden.Server;
using Playwarden.Server.Mcp;

using var log = new ServerLog(BridgeServerSettings.LogDirectory, Console.OpenStandardError());
try
{
    var groups = GroupTools.AtStart(args, Environment.GetEnvironmentVariable("PWD_TOOL_GROUPS"));
    var server = new BridgeServer(new BridgeServerSettings { ToolGroups = groups }, log);
    await using var transport = new StdioServerTransport(server.Options, log);
    await server.RunAsync(transport);
    return 0;
}
catch (Exception e)
{
    log.CreateLogger(nameof(Program)).LogCritical(e, "The server has failed");
    return 1;
}
