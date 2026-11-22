using Consysto.Nesting.Ipc;
using Consysto.Nesting.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Read-only MCP server for Consysto Nesting. It never starts or drives the
// desktop application: every request is answered by the window that is already
// open, over a per-user named pipe. Logs go to stderr only, because stdout
// carries the MCP protocol.
string? Option(string name)
{
    int index=Array.IndexOf(args,name);
    return index<0?null:index+1<args.Length?args[index+1]:
        throw new ArgumentException($"Не задано значение для {name}.");
}

try
{
    var pipe=Option("--pipe")??NestingProtocol.PipeName;
    var client=new NestingIpcClient(pipe);
    var builder=Host.CreateEmptyApplicationBuilder(settings:null);
    builder.Services.AddSingleton(client);
    builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<NestingTools>();
    await builder.Build().RunAsync();
}
catch(Exception ex)
{
    Console.Error.WriteLine("Consysto Nesting MCP: "+ex.GetType().Name+": "+ex.Message);
    Environment.ExitCode=1;
}
