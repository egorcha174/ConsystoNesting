using Consysto.FlatPattern.Geometry;
using System.Text;
using System.Text.RegularExpressions;

namespace Consysto.Nesting.Core;

/// <summary>Technological semantics are user-assigned, never inferred from DXF layer 0.</summary>
public enum LayerOperation { Unassigned, Cut, Engrave, Bend, Ignore }
public sealed record DxfSourceLayer(string Name, int ElementCount, LayerOperation Suggested);

public sealed class DxfLayerInspection
{
    public required string Path { get; init; }
    public required DxfDrawing Source { get; init; }
    public required IReadOnlyList<DxfSourceLayer> Layers { get; init; }
}

public static class DxfLayerMapping
{
    public static DxfLayerInspection Inspect(string path)
    {
        if (!File.Exists(path) || !path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Требуется существующий файл DXF.");
        if (new FileInfo(path).Length > 24L * 1024 * 1024)
            throw new InvalidDataException("DXF превышает допустимый размер 24 МБ.");
        string source=ReadText(path);
        if (!System.Text.RegularExpressions.Regex.IsMatch(source,
            @"(?m)^\s*9\s*\r?\n\s*\$INSUNITS\s*\r?\n\s*70\s*\r?\n\s*4\s*(?:\r?\n|$)"))
            throw new InvalidDataException("DXF без подтверждённых единиц измерения в миллиметрах ($INSUNITS=4).");
        var drawing=DxfParser.Parse(source);
        if(drawing.Warnings.Count>0)
            throw new InvalidDataException("DXF содержит неподдерживаемые элементы: "+string.Join("; ",drawing.Warnings.Take(4)));
        var layers=drawing.Elements.GroupBy(e=>e.Layer,StringComparer.OrdinalIgnoreCase)
            .OrderBy(g=>g.Key,StringComparer.OrdinalIgnoreCase)
            .Select(g=>new DxfSourceLayer(g.Key,g.Count(),Suggestion(g.Key))).ToArray();
        if (layers.Length==0) throw new InvalidDataException("Не обнаружена поддерживаемая геометрия DXF.");
        return new DxfLayerInspection{Path=System.IO.Path.GetFullPath(path),Source=drawing,Layers=layers};
    }

    private static string ReadText(string path)
    {
        // Many Russian CAD files are ANSI_1251 DXFs. Preserve their layer names.
        // Read the ASCII-compatible DXF header before decoding localized text.
        byte[] bytes=File.ReadAllBytes(path);
        var probe=Encoding.Latin1.GetString(bytes);
        var m=Regex.Match(probe,
            @"(?m)^\s*9\s*\r?\n\s*\$DWGCODEPAGE\s*\r?\n\s*3\s*\r?\n\s*ANSI_(\d+)\s*(?:\r?\n|$)");
        Encoding enc;
        if(m.Success)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            if(!int.TryParse(m.Groups[1].Value,out int page))
                throw new InvalidDataException("Некорректная кодировка DXF.");
            try{enc=Encoding.GetEncoding(page,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);}
            catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
            {throw new InvalidDataException("Неподдерживаемая кодировка DXF: ANSI_"+page,ex);}
        }
        else enc=new UTF8Encoding(false,true);
        try{return enc.GetString(bytes);}
        catch(DecoderFallbackException ex){throw new InvalidDataException("Не удалось определить кодировку текста DXF.",ex);}
    }
    public static LayerOperation Suggestion(string layer)
    {
        // Layer 0 or arbitrary customer layer names never default to cutting.
        if (layer.Equals("ENGRAVE",StringComparison.OrdinalIgnoreCase) ||
            layer.Equals("ENGRAVING",StringComparison.OrdinalIgnoreCase)) return LayerOperation.Engrave;
        return DxfContourValidator.LayerKind(layer) switch
        {
            "cut" => LayerOperation.Cut,
            "mark" => LayerOperation.Engrave,
            "bend" => LayerOperation.Bend,
            "feature" => LayerOperation.Ignore,
            _ => LayerOperation.Unassigned
        };
    }

    public static PartDefinition Build(DxfLayerInspection inspection,int quantity,
        IReadOnlyDictionary<string,LayerOperation>? assignments=null)
    {
        if(quantity is <1 or >10000)throw new ArgumentOutOfRangeException(nameof(quantity));
        var map=new Dictionary<string,LayerOperation>(StringComparer.OrdinalIgnoreCase);
        foreach(var layer in inspection.Layers)
        {
            var operation=layer.Suggested;
            if(assignments!=null && assignments.TryGetValue(layer.Name,out var chosen))operation=chosen;
            if(operation==LayerOperation.Unassigned)
                throw new InvalidDataException($"Не назначена операция слою «{layer.Name}».");
            map[layer.Name]=operation;
        }
        var mapped=new DxfDrawing();
        foreach(var e in inspection.Source.Elements)
        {
            var operation=map[e.Layer];
            if(operation==LayerOperation.Ignore)continue;
            var canonical=operation switch
            {
                LayerOperation.Cut=>"CUT",
                LayerOperation.Engrave=>"ENGRAVE",
                LayerOperation.Bend=>"BEND",
                _=>throw new InvalidDataException("Неизвестная операция.")
            };
            if(!Valid(e))throw new InvalidDataException($"Некорректный примитив на слое «{e.Layer}».");
            mapped.Elements.Add(e with {Layer=canonical});
        }
        var cutting=new DxfDrawing();
        cutting.Elements.AddRange(mapped.Elements.Where(e=>e.Layer=="CUT"));
        var report=DxfContourValidator.Validate(cutting);
        if(!report.CanExport)
            throw new InvalidDataException("Контур резки не прошёл проверку: "+
                string.Join("; ",report.Issues.Where(i=>i.Severity==ContourSeverity.Error).Take(4).Select(i=>i.Message)));
        var bounds=GeometryBounds.Of(cutting.Elements);
        if(bounds.Width<=0||bounds.Height<=0||!double.IsFinite(bounds.Width)||!double.IsFinite(bounds.Height))
            throw new InvalidDataException("Неверный габарит режущего контура.");
        var ancillary=mapped.Elements.Where(e=>e.Layer is "ENGRAVE" or "BEND").ToArray();
        if(ancillary.Length>0)
        {
            var allBounds=GeometryBounds.Of(ancillary);
            const double tol=0.0001;
            if(allBounds.MinX<bounds.MinX-tol||allBounds.MinY<bounds.MinY-tol||
                allBounds.MaxX>bounds.MaxX+tol||allBounds.MaxY>bounds.MaxY+tol)
                throw new InvalidDataException("Гравировка или линии гиба выходят за габарит режущего контура. Измените назначение слоя или исправьте файл.");
        }
        return new PartDefinition(inspection.Path,System.IO.Path.GetFileNameWithoutExtension(inspection.Path),mapped,bounds,quantity);
    }

    private static bool Valid(DxfElement e)
    {
        var numbers=new[]{e.X,e.Y,e.X2,e.Y2,e.Radius,e.StartDegrees,e.SweepDegrees};
        if(numbers.Any(n=>!double.IsFinite(n)||Math.Abs(n)>=1e12))return false;
        return e.Kind switch
        {
            ElementKind.Line=>Math.Sqrt((e.X2-e.X)*(e.X2-e.X)+(e.Y2-e.Y)*(e.Y2-e.Y))>1e-6,
            ElementKind.Circle=>e.Radius>1e-6,
            ElementKind.Arc=>e.Radius>1e-6&&Math.Abs(e.SweepDegrees)>1e-7&&Math.Abs(e.SweepDegrees)<=360,
            _=>false
        };
    }
}



