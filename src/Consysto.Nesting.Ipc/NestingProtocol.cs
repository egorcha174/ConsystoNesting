using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Consysto.Nesting.Ipc;

/// <summary>Local read-only bridge between a running Consysto Nesting window and
/// an MCP process. One request per named-pipe connection, newline-framed JSON.
/// The pipe is restricted to the current Windows user.</summary>
public static class NestingProtocol
{
    public const int Version=1;
    public const int MaxMessageBytes=4*1024*1024;

    public static string PipeName=>
        "Consysto.Nesting.Session."+Process.GetCurrentProcess().SessionId;

    public static JsonSerializerOptions Json { get; }=new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task WriteAsync<T>(Stream stream,T message,
        CancellationToken cancellationToken)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message,Json);
        if(bytes.Length>MaxMessageBytes)
            throw new InvalidDataException("Сообщение моста нестинга больше 4 МБ.");
        var framed=new byte[bytes.Length+1];
        bytes.CopyTo(framed,0);
        framed[^1]=(byte)'\n';
        await stream.WriteAsync(framed,cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream,
        CancellationToken cancellationToken) where T:class
    {
        var buffer=new MemoryStream();
        var one=new byte[1];
        while(true)
        {
            int read=await stream.ReadAsync(one,cancellationToken).ConfigureAwait(false);
            if(read==0)return null;
            if(one[0]==(byte)'\n')break;
            buffer.WriteByte(one[0]);
            if(buffer.Length>MaxMessageBytes)
                throw new InvalidDataException("Ответ моста нестинга больше 4 МБ.");
        }
        return JsonSerializer.Deserialize<T>(buffer.ToArray(),Json);
    }
}

public sealed record NestingRequest(int V,string Op,string RequestId,
    JsonElement? Args=null);

public sealed record NestingResponse(int V,string RequestId,bool Ok,
    JsonElement? Data=null,string? Error=null);

public static class NestingOperations
{
    public const string Status="status";
    public const string Session="session";
    public const string Geometry="geometry";
    public const string Conflicts="conflicts";
    public const string History="history";
    public const string Evaluate="evaluate";
    public const string RenderSheet="render-sheet";
    public const string ProductionReport="production-report";
    public const string CalculateCost="calculate-cost";
    public const string ExportFiles="export-files";
    public const string EstimateFolderQuote="estimate-folder-quote";
    public const string OpenProject="open-project";
    public const string SaveProject="save-project";
    public const string ImportParts="import-parts";
    public const string UpdatePart="update-part";
    public const string RemoveParts="remove-parts";
    public const string SetSheetOptions="set-sheet-options";
    public const string RunNesting="run-nesting";
    public const string CancelNesting="cancel-nesting";
    public const string ResetKitQuantities="reset-kit-quantities";
    public const string ExperimentCreate="experiment-create";
    public const string ExperimentMove="experiment-move";
    public const string ExperimentRotate="experiment-rotate";
    public const string ExperimentMirror="experiment-mirror";
    public const string ExperimentSet="experiment-set";
    public const string ExperimentBatchSet="experiment-batch-set";
    public const string ExperimentAddSheet="experiment-add-sheet";
    public const string ExperimentRemoveEmptySheets="experiment-remove-empty-sheets";
    public const string ExperimentEvaluate="experiment-evaluate";
    public const string ExperimentDiscard="experiment-discard";
    public const string ExperimentPropose="experiment-propose";
    public const string PartPermission="part-permission";
}

public sealed class NestingIpcException:Exception
{
    public NestingIpcException(string message):base(message){}
}
