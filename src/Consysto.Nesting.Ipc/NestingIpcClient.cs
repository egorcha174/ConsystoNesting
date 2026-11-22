using System.IO.Pipes;
using System.Text.Json;

namespace Consysto.Nesting.Ipc;

/// <summary>Read-only client used by the MCP process. It never starts the
/// desktop application and never mutates a layout.</summary>
public sealed class NestingIpcClient
{
    public string PipeName { get; }

    public NestingIpcClient(string? pipeName=null)=>PipeName=pipeName??NestingProtocol.PipeName;

    public bool IsAvailable()
    {
        try
        {
            using var pipe=Connect(TimeSpan.FromMilliseconds(250));
            return pipe.IsConnected;
        }
        catch{return false;}
    }

    public async Task<string> CallRawAsync(string operation,object? arguments=null,
        CancellationToken cancellationToken=default)
    {
        var request=new NestingRequest(NestingProtocol.Version,operation,
            Guid.NewGuid().ToString("N"),arguments==null?null:
                JsonSerializer.SerializeToElement(arguments,NestingProtocol.Json));
        using var pipe=Connect(TimeSpan.FromSeconds(3));
        await NestingProtocol.WriteAsync(pipe,request,cancellationToken)
            .ConfigureAwait(false);
        var response=await NestingProtocol.ReadAsync<NestingResponse>(pipe,cancellationToken)
            .ConfigureAwait(false)
            ?? throw new NestingIpcException("Мост нестинга закрыл соединение без ответа.");
        if(response.V!=NestingProtocol.Version)
            throw new NestingIpcException("Несовместимая версия моста нестинга.");
        if(!response.Ok)
            throw new NestingIpcException(response.Error??"Неизвестная ошибка моста.");
        return response.Data?.GetRawText()??"null";
    }

    private NamedPipeClientStream Connect(TimeSpan timeout)
    {
        var pipe=new NamedPipeClientStream(".",PipeName,PipeDirection.InOut,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(checked((int)timeout.TotalMilliseconds));
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }
}
