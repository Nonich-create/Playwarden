using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using UnityAiBridge.Server;

using var log = new ServerLog(BridgeServerSettings.LogDirectory, Console.OpenStandardError());
try
{
    var server = new BridgeServer(new BridgeServerSettings(), log);
    await using var transport = new StdioServerTransport(server.Options, log);
    await server.RunAsync(transport);
    return 0;
}
catch (Exception e)
{
    log.CreateLogger(nameof(Program)).LogCritical(e, "The server has failed");
    return 1;
}
