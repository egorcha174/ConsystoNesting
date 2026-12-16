using Consysto.FlatPattern.Geometry;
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
        Converters={new JsonStringEnumConverter(),new FlexibleGuidConverter()}
    };
    private sealed class FlexibleGuidConverter:JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader,Type typeToConvert,JsonSerializerOptions options)
        {
            string? value=reader.GetString();
            if(Guid.TryParse(value,out var guid))return guid;
            throw new JsonException($"Invalid Guid value: '{value}'.");
        }
        public override void Write(Utf8JsonWriter writer,Guid value,JsonSerializerOptions options)=>
            writer.WriteStringValue(value.ToString("D"));
    }
    private sealed record Source(string RelativePath,string Sha256,int Quantity,
        string Material,double ThicknessMm,Dictionary<string,LayerOperation> LayerMap,
        bool AllowAutoMirror=false,string? EmbeddedName=null,List<DxfElement>? EmbeddedElements=null,
        bool AllowInteriorOpenCuts=false,bool SoftContours=false,bool UsedSoftImport=false,int BendCount=0);
    private sealed record Placement(int SourceIndex,int Instance,double X,double Y,double Angle,bool Mirrored=false,Guid? Id=null,Guid? GroupId=null,PlacementCamSettings? Cam=null);
    private sealed record Sheet(int Index,List<Placement> Placements,List<SheetGraphicItem>? Graphics=null,double ThicknessMm=0,string? Material=null,NestingOptions? Options=null);
    private sealed record Document(int Version,NestingOptions Options,
        List<Source> Sources,List<Sheet> Sheets,bool Draft=false);

    public static void Save(string path,IReadOnlyList<PartDefinition> parts,
        IReadOnlyList<Dictionary<string,LayerOperation>> layerMaps,NestingResult layout,bool allowDraft=false)
    {
        if((parts.Count==0 && !layout.Sheets.Any(s=>s.Graphics.Count>0))||parts.Count!=layerMaps.Count)
            throw new InvalidDataException("Некорректный перечень деталей проекта.");
        if(!allowDraft && !LayoutSafety.ValidateAll(layout,out string reason))
            throw new InvalidDataException("Раскладка не прошла проверку: "+reason);
        var target=Path.GetFullPath(path);
        string folder=Path.GetDirectoryName(target)!;
        var entries=new List<Source>();
        for(int i=0;i<parts.Count;i++)
        {
            var p=parts[i];
            if(p.SourcePath.StartsWith("embedded://",StringComparison.OrdinalIgnoreCase))
            {
                entries.Add(new Source(
                    p.SourcePath,"EMBEDDED",p.Quantity,p.Material,p.ThicknessMm,
                    new Dictionary<string,LayerOperation>(layerMaps[i],StringComparer.OrdinalIgnoreCase),
                    p.AllowAutoMirror,p.Name,p.Geometry.Elements.ToList(),p.AllowInteriorOpenCuts,p.SoftContours,p.UsedSoftImport,p.BendCount));
                continue;
            }
            if(!File.Exists(p.SourcePath))
                throw new FileNotFoundException("Исходный DXF недоступен",p.SourcePath);
            entries.Add(new Source(
                Path.GetRelativePath(folder,p.SourcePath),
                Hash(p.SourcePath),p.Quantity,p.Material,p.ThicknessMm,
                new Dictionary<string,LayerOperation>(layerMaps[i],StringComparer.OrdinalIgnoreCase),p.AllowAutoMirror,
                AllowInteriorOpenCuts:p.AllowInteriorOpenCuts,SoftContours:p.SoftContours,UsedSoftImport:p.UsedSoftImport,BendCount:p.BendCount));
        }
        var placements=new List<Sheet>();
        var seenIds=new HashSet<Guid>();
        foreach(var sheet in layout.Sheets)
        {
            var list=new List<Placement>();
            foreach(var p in sheet.Placements)
            {
                int index=-1;
                for(int i=0;i<parts.Count;i++)if(ReferenceEquals(parts[i],p.Part)){index=i;break;}
                if(index<0)throw new InvalidDataException("Раскладка содержит неизвестную деталь.");
                var id=p.Id!=Guid.Empty?p.Id:Guid.NewGuid();
                while(!seenIds.Add(id))id=Guid.NewGuid();
                list.Add(new Placement(index,p.Instance,p.OriginX,p.OriginY,p.RotationDegrees,p.Mirrored,id,p.GroupId,p.Cam));
            }
            placements.Add(new Sheet(sheet.Index,list,sheet.Graphics.Count>0?sheet.Graphics.ToList():null,sheet.ThicknessMm,string.IsNullOrWhiteSpace(sheet.Material)?null:sheet.Material,sheet.Options));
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
           d.Sources.Count is <0 or >500||d.Sheets.Count is <1 or >10000)
            throw new InvalidDataException("Неизвестная версия или неверное содержимое проекта.");
        string folder=Path.GetDirectoryName(file)!;
        var parts=new List<PartDefinition>();
        var maps=new List<Dictionary<string,LayerOperation>>();
        foreach(var entry in d.Sources)
        {
            if(entry==null||string.IsNullOrWhiteSpace(entry.RelativePath)||entry.LayerMap==null||
               string.IsNullOrWhiteSpace(entry.Sha256))
                throw new InvalidDataException("В проекте повреждена информация об источниках.");
            var mapping=new Dictionary<string,LayerOperation>(entry.LayerMap,StringComparer.OrdinalIgnoreCase);
            if(entry.RelativePath.StartsWith("embedded://",StringComparison.OrdinalIgnoreCase)&&entry.EmbeddedElements!=null)
            {
                var embDrawing=new DxfDrawing();
                embDrawing.Elements.AddRange(entry.EmbeddedElements);
                var embPart=new PartDefinition(
                    entry.RelativePath,entry.EmbeddedName??"Фигура",embDrawing,
                    GeometryBounds.Of(embDrawing.Elements),entry.Quantity,
                    entry.Material,entry.ThicknessMm,entry.AllowAutoMirror,entry.AllowInteriorOpenCuts,entry.SoftContours,entry.UsedSoftImport,Math.Max(0,entry.BendCount));
                parts.Add(embPart);
                maps.Add(mapping);
                continue;
            }
            string source=Path.GetFullPath(Path.Combine(folder,entry.RelativePath));
            if(!File.Exists(source))throw new FileNotFoundException("Не найден исходный DXF проекта",source);
            if(!Hash(source).Equals(entry.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Файл изменился после сохранения проекта: "+Path.GetFileName(source));
            var part=DxfLayerMapping.Build(DxfLayerMapping.Inspect(source,softImport:entry.UsedSoftImport),entry.Quantity,mapping,
                allowInteriorOpenCuts:entry.AllowInteriorOpenCuts,softImport:entry.UsedSoftImport);
            parts.Add(part with{Material=entry.Material,ThicknessMm=entry.ThicknessMm,AllowAutoMirror=entry.AllowAutoMirror,BendCount=Math.Max(0,entry.BendCount)});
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
            var sheet=new NestingSheet{Index=i,ThicknessMm=saved.ThicknessMm,Material=saved.Material??"",Options=saved.Options};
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
                while(!ids.Add(id))id=Guid.NewGuid();
                sheet.Placements.Add(new NestingPlacement(parts[entry.SourceIndex],entry.Instance,
                    entry.X,entry.Y,i,entry.Angle,entry.Mirrored){Id=id,GroupId=entry.GroupId,Cam=entry.Cam});
            }
            if(saved.Graphics!=null)sheet.Graphics.AddRange(saved.Graphics);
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


