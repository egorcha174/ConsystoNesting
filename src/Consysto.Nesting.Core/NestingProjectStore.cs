using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Consysto.Nesting.Core;

public sealed record LoadedNestingProject(
    IReadOnlyList<PartDefinition> Parts,
    IReadOnlyList<Dictionary<string,LayerOperation>> LayerMaps,
    NestingResult Layout);

/// <summary>Portable project manifest. Source DXFs are referenced (not overwritten),
/// fingerprinted and revalidated when reopened.</summary>
public static class NestingProjectStore
{
    private const int FormatVersion=1;
    private static readonly JsonSerializerOptions Json=new()
    {
        WriteIndented=true,
        Converters={new JsonStringEnumConverter()}
    };
    private sealed record Source(string RelativePath,string Sha256,int Quantity,
        string Material,double ThicknessMm,Dictionary<string,LayerOperation> LayerMap,bool AllowAutoMirror=false);
    private sealed record Placement(int SourceIndex,int Instance,double X,double Y,double Angle,bool Mirrored=false,Guid? Id=null);
    private sealed record Sheet(int Index,List<Placement> Placements);
    private sealed record Document(int Version,NestingOptions Options,
        List<Source> Sources,List<Sheet> Sheets,bool Draft=false);

    public static void Save(string path,IReadOnlyList<PartDefinition> parts,
        IReadOnlyList<Dictionary<string,LayerOperation>> layerMaps,NestingResult layout,bool allowDraft=false)
    {
        if(parts.Count==0||parts.Count!=layerMaps.Count)
            throw new InvalidDataException("Некорректный перечень деталей проекта.");
        if(!allowDraft && !LayoutSafety.ValidateAll(layout,out string reason))
            throw new InvalidDataException("Раскладка не прошла проверку: "+reason);
        var target=Path.GetFullPath(path);
        string folder=Path.GetDirectoryName(target)!;
        var entries=new List<Source>();
        for(int i=0;i<parts.Count;i++)
        {
            var p=parts[i];
            if(!File.Exists(p.SourcePath))
                throw new FileNotFoundException("Исходный DXF недоступен",p.SourcePath);
            entries.Add(new Source(
                Path.GetRelativePath(folder,p.SourcePath),
                Hash(p.SourcePath),p.Quantity,p.Material,p.ThicknessMm,
                new Dictionary<string,LayerOperation>(layerMaps[i],StringComparer.OrdinalIgnoreCase),p.AllowAutoMirror));
        }
        var placements=new List<Sheet>();
        foreach(var sheet in layout.Sheets)
        {
            var list=new List<Placement>();
            foreach(var p in sheet.Placements)
            {
                int index=-1;
                for(int i=0;i<parts.Count;i++)if(ReferenceEquals(parts[i],p.Part)){index=i;break;}
                if(index<0)throw new InvalidDataException("Раскладка содержит неизвестную деталь.");
                list.Add(new Placement(index,p.Instance,p.OriginX,p.OriginY,p.RotationDegrees,p.Mirrored,p.Id));
            }
            placements.Add(new Sheet(sheet.Index,list));
        }
        if(layout.TotalCount!=parts.Sum(p=>p.Quantity))
            throw new InvalidDataException("Число размещенных экземпляров не совпадает с заданным.");
        var draft=allowDraft && !LayoutSafety.ValidateAll(layout,out _);
        var manifest=new Document(FormatVersion,layout.Options,entries,placements,draft);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(manifest,Json);
        if(bytes.Length>4*1024*1024)throw new InvalidDataException("Слишком большой файл проекта.");
        Directory.CreateDirectory(folder);
        var temp=Path.Combine(folder,"."+Path.GetFileName(target)+"."+Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temp,target,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }

    public static LoadedNestingProject Load(string path)
    {
        var file=Path.GetFullPath(path);
        if(new FileInfo(file).Length>4*1024*1024)
            throw new InvalidDataException("Слишком большой файл проекта.");
        Document d;
        try{d=JsonSerializer.Deserialize<Document>(File.ReadAllBytes(file),Json)
               ?? throw new InvalidDataException("Пустой проект.");}
        catch(JsonException ex){throw new InvalidDataException("Некорректный файл проекта.",ex);}
        if(d.Version!=FormatVersion||d.Options==null||d.Sources==null||d.Sheets==null||
           d.Sources.Count is <1 or >500||d.Sheets.Count is <1 or >10000)
            throw new InvalidDataException("Неизвестная версия или неверное содержимое проекта.");
        string folder=Path.GetDirectoryName(file)!;
        var parts=new List<PartDefinition>();
        var maps=new List<Dictionary<string,LayerOperation>>();
        foreach(var entry in d.Sources)
        {
            if(entry==null||string.IsNullOrWhiteSpace(entry.RelativePath)||entry.LayerMap==null||
               string.IsNullOrWhiteSpace(entry.Sha256))
                throw new InvalidDataException("В проекте повреждена информация об источниках.");
            string source=Path.GetFullPath(Path.Combine(folder,entry.RelativePath));
            if(!File.Exists(source))throw new FileNotFoundException("Не найден исходный DXF проекта",source);
            if(!Hash(source).Equals(entry.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Файл изменился после сохранения проекта: "+Path.GetFileName(source));
            var mapping=new Dictionary<string,LayerOperation>(entry.LayerMap,StringComparer.OrdinalIgnoreCase);
            var part=DxfLayerMapping.Build(DxfLayerMapping.Inspect(source),entry.Quantity,mapping);
            parts.Add(part with{Material=entry.Material,ThicknessMm=entry.ThicknessMm,AllowAutoMirror=entry.AllowAutoMirror});
            maps.Add(mapping);
        }
        var result=new NestingResult{Options=d.Options};
        int total=0;
        var ids=new HashSet<Guid>();
        for(int i=0;i<d.Sheets.Count;i++)
        {
            var saved=d.Sheets[i];
            if(saved==null||saved.Index!=i||saved.Placements==null)
                throw new InvalidDataException("Нарушена нумерация листов.");
            var sheet=new NestingSheet{Index=i};
            foreach(var entry in saved.Placements)
            {
                if(entry==null||entry.SourceIndex<0||entry.SourceIndex>=parts.Count||
                   entry.Instance<1||entry.Instance>parts[entry.SourceIndex].Quantity)
                    throw new InvalidDataException("Неверное размещение детали.");
                if(++total>10000)throw new InvalidDataException("В проекте более 10000 размещений.");
                if(!double.IsFinite(entry.X)||!double.IsFinite(entry.Y)||
                   !double.IsFinite(entry.Angle)||Math.Abs(entry.X)>1e8||
                   Math.Abs(entry.Y)>1e8)
                    throw new InvalidDataException("Недопустимые координаты в проекте.");
                var id=entry.Id is { } savedId&&savedId!=Guid.Empty?savedId:Guid.NewGuid();
                if(!ids.Add(id))
                    throw new InvalidDataException("Повторяющийся идентификатор размещения в проекте.");
                sheet.Placements.Add(new NestingPlacement(parts[entry.SourceIndex],entry.Instance,
                    entry.X,entry.Y,i,entry.Angle,entry.Mirrored){Id=id});
            }
            result.Sheets.Add(sheet);
        }
        if(total!=parts.Sum(p=>p.Quantity)) throw new InvalidDataException("Число размещений не соответствует количеству деталей.");
        if(!d.Draft && !LayoutSafety.ValidateAll(result,out var reason))
            throw new InvalidDataException("Раскладка проекта не прошла проверку: "+reason);
        return new LoadedNestingProject(parts,maps,result);
    }

    private static string Hash(string path)
    {
        using var input=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}


