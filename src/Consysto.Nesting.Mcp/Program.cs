using Consysto.Nesting.Ipc;
using Consysto.Nesting.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Hybrid MCP server for Consysto Nesting.
// In "auto" mode (default), connects to a running Desktop window over a
// per-user named pipe, or transparently runs an in-process headless session
// when the window is closed. Logs go to stderr only (stdout is MCP stdio).
string? Option(string name)
{
    int index = Array.IndexOf(args, name);
    return index < 0 ? null : index + 1 < args.Length ? args[index + 1] :
        throw new ArgumentException($"Не задано значение для {name}.");
}

try
{
    var pipe = Option("--pipe") ?? NestingProtocol.PipeName;
    string initialMode = Array.IndexOf(args, "--headless") >= 0
        ? "headless"
        : (Array.IndexOf(args, "--desktop") >= 0 ? "desktop" : "auto");

    var client = new NestingIpcClient(pipe);
    var transport = new HybridNestingTransport(client, initialMode);
    var builder = Host.CreateEmptyApplicationBuilder(settings: null);
    builder.Services.AddSingleton(client);
    builder.Services.AddSingleton(transport);
    builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<NestingTools>();
    await builder.Build().RunAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine("Consysto Nesting MCP: " + ex.GetType().Name + ": " + ex.Message);
    Environment.ExitCode = 1;
}
