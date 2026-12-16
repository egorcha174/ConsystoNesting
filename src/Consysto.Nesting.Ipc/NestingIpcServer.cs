using System.IO.Pipes;
using System.Text.Json;

namespace Consysto.Nesting.Ipc;

/// <summary>Hosts the per-user named pipe inside the desktop application.
/// Only the supplied handler can answer; this server itself has no commands.</summary>
public sealed class NestingIpcServer:IAsyncDisposable
{
    private readonly Func<string,JsonElement?,Task<object?>> handler;
    private readonly CancellationTokenSource cancellation=new();
    private Task? loop;

    public string PipeName { get; }
    public bool IsRunning { get; private set; }

    public NestingIpcServer(Func<string,JsonElement?,Task<object?>> handler,
        string? pipeName=null)
    {
        this.handler=handler??throw new ArgumentNullException(nameof(handler));
        PipeName=pipeName??NestingProtocol.PipeName;
    }

    public bool TryStart(out string? error)
    {
        error=null;
        if(IsRunning)return true;
        NamedPipeServerStream first;
        try{first=Create();}
        catch(Exception ex)
        {
            error=ex.Message;
            IsRunning=false;
            return false;
        }
        IsRunning=true;
        loop=Task.Run(()=>AcceptLoopAsync(first,cancellation.Token));
        return true;
    }

    private NamedPipeServerStream Create()=>new(PipeName,PipeDirection.InOut,8,
        PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);

    private async Task AcceptLoopAsync(NamedPipeServerStream? current,
        CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            if(current==null)
            {
                try{current=Create();}
                catch(Exception){IsRunning=false;break;}
            }
            try
            {
                await current.WaitForConnectionAsync(token).ConfigureAwait(false);
                var connected=current;
                current=null;
                _ = Task.Run(()=>ServeAndDisposeAsync(connected,token),CancellationToken.None);
            }
            catch(OperationCanceledException)
            {
                current?.Dispose();
                break;
            }
            catch(Exception)
            {
                current?.Dispose();
                current=null;
            }
        }
        IsRunning=false;
    }

    private async Task ServeAndDisposeAsync(NamedPipeServerStream pipe,CancellationToken token)
    {
        using(pipe)
        {
            try{await ServeAsync(pipe,token).ConfigureAwait(false);}
            catch(OperationCanceledException){}
            catch(Exception){}
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe,CancellationToken token)
    {
        NestingResponse response;
        try
        {
            var request=await NestingProtocol.ReadAsync<NestingRequest>(pipe,token)
                .ConfigureAwait(false);
            if(request==null)
            {
                response=new NestingResponse(NestingProtocol.Version,"",false,
                    Error:"Пустой запрос.");
            }
            else if(request.V!=NestingProtocol.Version)
            {
                response=new NestingResponse(NestingProtocol.Version,request.RequestId,
                    false,Error:"Несовместимая версия протокола моста нестинга.");
            }
            else
            {
                object? data=await handler(request.Op,request.Args).ConfigureAwait(false);
                JsonElement? element=data==null?null:
                    JsonSerializer.SerializeToElement(data,NestingProtocol.Json);
                response=new NestingResponse(NestingProtocol.Version,request.RequestId,
                    true,element);
            }
        }
        catch(Exception ex)
        {
            string message=ex is NestingIpcException?ex.Message:
                ex.GetType().Name+": "+ex.Message;
            response=new NestingResponse(NestingProtocol.Version,"",false,
                Error:message);
        }
        await NestingProtocol.WriteAsync(pipe,response,token).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        cancellation.Cancel();
        if(loop!=null)
        {
            try{await loop.ConfigureAwait(false);}
            catch(OperationCanceledException){}
        }
        IsRunning=false;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        cancellation.Dispose();
    }
}
