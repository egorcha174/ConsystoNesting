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
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
    public bool UsedSoftImport { get; init; } = false;
}

public static class DxfLayerMapping
{
    public const double DefaultMicroGapStitchMm = 0.05;

    public static DxfLayerInspection Inspect(string path, bool softImport = false)
    {
        if (!File.Exists(path) || !path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Требуется существующий файл DXF.");
        if (new FileInfo(path).Length > 24L * 1024 * 1024)
            throw new InvalidDataException("DXF превышает допустимый размер 24 МБ.");
        var notes = new List<string>();
        string source = ReadText(path, softImport, notes);
        int? insUnits = null;
        string headerSlice = source.Length <= 262144 ? source : source.Substring(0, 262144);
        var unitMatch = Regex.Match(headerSlice, @"(?m)^\s*9\s*\r?\n\s*\$INSUNITS\s*\r?\n\s*70\s*\r?\n\s*(-?\d+)\s*(?:\r?\n|$)");
        if (unitMatch.Success && int.TryParse(unitMatch.Groups[1].Value, out int parsedUnit))
            insUnits = parsedUnit;
        if (!softImport && insUnits != 4)
            throw new InvalidDataException("DXF без подтверждённых единиц измерения в миллиметрах ($INSUNITS=4).");
        var drawing = DxfParser.Parse(source, softImport: softImport);
        if (drawing.Warnings.Count > 0)
            throw new InvalidDataException("DXF содержит неподдерживаемые элементы: " + string.Join("; ", drawing.Warnings.Take(4)));
        notes.AddRange(drawing.Notes);

        if (softImport && drawing.Elements.Count > 0)
        {
            double scale = ResolveSoftUnitScale(insUnits, drawing.Elements, notes);
            if (Math.Abs(scale - 1.0) > 1e-9)
            {
                for (int i = 0; i < drawing.Elements.Count; i++)
                {
                    var el = drawing.Elements[i];
                    drawing.Elements[i] = el with
                    {
                        X = el.X * scale,
                        Y = el.Y * scale,
                        X2 = el.X2 * scale,
                        Y2 = el.Y2 * scale,
                        Radius = el.Radius * scale
                    };
                }
            }
        }

        var layers = drawing.Elements.GroupBy(e => e.Layer, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new DxfSourceLayer(g.Key, g.Count(), Suggestion(g.Key))).ToArray();
        if (layers.Length == 0) throw new InvalidDataException("Не обнаружена поддерживаемая геометрия DXF.");
        return new DxfLayerInspection
        {
            Path = System.IO.Path.GetFullPath(path),
            Source = drawing,
            Layers = layers,
            Notes = notes,
            UsedSoftImport = softImport
        };
    }

    private static double ResolveSoftUnitScale(int? insUnits, IReadOnlyList<DxfElement> elements, List<string> notes)
    {
        if (insUnits == 4) return 1.0;
        var bounds = GeometryBounds.Of(elements);
        double rawMax = Math.Max(bounds.Width, bounds.Height);
        switch (insUnits)
        {
            case null:
            case 0:
                notes.Add("Единицы DXF не указаны — приняты мм.");
                return 1.0;
            case 1:
                if (rawMax * 25.4 <= 25000.0)
                {
                    notes.Add("Единицы DXF: дюймы ($INSUNITS=1) → переведено в мм (×25.4).");
                    return 25.4;
                }
                notes.Add("Единицы DXF=1 (дюймы), но габарит уже крупный — оставлено 1:1 как мм.");
                return 1.0;
            case 2:
                if (rawMax * 304.8 <= 25000.0)
                {
                    notes.Add("Единицы DXF: футы ($INSUNITS=2) → переведено в мм (×304.8).");
                    return 304.8;
                }
                notes.Add("Единицы DXF=2 (футы), но габарит уже крупный — оставлено 1:1 как мм.");
                return 1.0;
            case 5:
                if (rawMax * 10.0 <= 25000.0)
                {
                    notes.Add("Единицы DXF: см ($INSUNITS=5) → переведено в мм (×10).");
                    return 10.0;
                }
                notes.Add("Единицы DXF=5 (см), но габарит уже крупный — оставлено 1:1 как мм.");
                return 1.0;
            case 6:
                if (rawMax < 25.0 && rawMax * 1000.0 <= 25000.0)
                {
                    notes.Add("Единицы DXF: метры ($INSUNITS=6) → переведено в мм (×1000).");
                    return 1000.0;
                }
                notes.Add("Единицы DXF=6 (метры), но числа уже в миллиметрах — оставлено 1:1.");
                return 1.0;
            default:
                notes.Add($"Единицы DXF ($INSUNITS={insUnits}) — оставлено 1:1 как мм.");
                return 1.0;
        }
    }

    private static string ReadText(string path, bool softImport, List<string> notes)
    {
        // Many Russian CAD files are ANSI_1251 DXFs. Preserve their layer names.
        // Read the ASCII-compatible DXF header before decoding localized text.
        byte[] bytes = File.ReadAllBytes(path);
        var probe = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 262144));
        var m = Regex.Match(probe,
            @"(?m)^\s*9\s*\r?\n\s*\$DWGCODEPAGE\s*\r?\n\s*3\s*\r?\n\s*ANSI_(\d+)\s*(?:\r?\n|$)");
        var acadMatch = Regex.Match(probe,
            @"(?m)^\s*9\s*\r?\n\s*\$ACADVER\s*\r?\n\s*1\s*\r?\n\s*(AC\d+)\s*(?:\r?\n|$)");
        bool utf8Spec = acadMatch.Success && acadMatch.Groups[1].Value is "AC1021" or "AC1024" or "AC1027" or "AC1032" or "AC1035";
        var utf8Strict = new UTF8Encoding(false, true);

        if (softImport && utf8Spec)
        {
            try { return utf8Strict.GetString(bytes); }
            catch (DecoderFallbackException) { }
        }

        Encoding enc;
        if (m.Success)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            if (!int.TryParse(m.Groups[1].Value, out int page))
            {
                if (!softImport) throw new InvalidDataException("Некорректная кодировка DXF.");
                page = 1251;
            }
            try { enc = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                if (!softImport) throw new InvalidDataException("Неподдерживаемая кодировка DXF: ANSI_" + page, ex);
                enc = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
        }
        else enc = utf8Strict;

        try { return enc.GetString(bytes); }
        catch (DecoderFallbackException ex)
        {
            if (!softImport) throw new InvalidDataException("Не удалось определить кодировку текста DXF.", ex);
            try { return utf8Strict.GetString(bytes); }
            catch (DecoderFallbackException) { }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            notes.Add("Кодировка DXF определена как Windows-1251.");
            return Encoding.GetEncoding(1251).GetString(bytes);
        }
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
        IReadOnlyDictionary<string,LayerOperation>? assignments=null,
        double stitchToleranceMm=DefaultMicroGapStitchMm,
        bool allowInteriorOpenCuts=false,
        bool softImport=false)
        => BuildCore(inspection, quantity, assignments, stitchToleranceMm, allowInteriorOpenCuts, autoTryOpenCuts: false, softImport, out _);

    public static PartDefinition BuildAuto(DxfLayerInspection inspection,int quantity,
        IReadOnlyDictionary<string,LayerOperation>? assignments,
        double stitchToleranceMm,
        out bool usedInteriorOpenCuts,
        bool softImport=false)
        => BuildCore(inspection, quantity, assignments, stitchToleranceMm, allowInteriorOpenCuts: false, autoTryOpenCuts: true, softImport, out usedInteriorOpenCuts);

    private static PartDefinition BuildCore(DxfLayerInspection inspection,int quantity,
        IReadOnlyDictionary<string,LayerOperation>? assignments,
        double stitchToleranceMm,
        bool allowInteriorOpenCuts,
        bool autoTryOpenCuts,
        bool softImport,
        out bool usedInteriorOpenCuts)
    {
        if(quantity is <1 or >10000)throw new ArgumentOutOfRangeException(nameof(quantity));
        usedInteriorOpenCuts=false;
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
            if(!Valid(e, softImport))
            {
                if(softImport) continue;
                throw new InvalidDataException($"Некорректный примитив на слое «{e.Layer}».");
            }
            mapped.Elements.Add(e with {Layer=canonical});
        }
        if(softImport)
            DeduplicateCutElements(mapped.Elements);
        StitchMicroGaps(mapped.Elements,stitchToleranceMm);
        var cutting=new DxfDrawing();
        cutting.Elements.AddRange(mapped.Elements.Where(e=>e.Layer=="CUT"));
        if(cutting.Elements.Count==0)
            throw new InvalidDataException("На слое резки (CUT) не осталось пригодных элементов.");
        bool effectiveOpenCuts=allowInteriorOpenCuts||softImport;
        bool skipHeavy=softImport&&cutting.Elements.Count>3000;
        var report=DxfContourValidator.Validate(cutting, allowInteriorOpenCuts: effectiveOpenCuts, skipHeavyCrossCheck: skipHeavy);
        if(!report.CanExport && autoTryOpenCuts && !effectiveOpenCuts)
        {
            var openReport=DxfContourValidator.Validate(cutting, allowInteriorOpenCuts: true, skipHeavyCrossCheck: skipHeavy);
            if(openReport.CanExport)
            {
                effectiveOpenCuts=true;
                report=openReport;
            }
        }
        if(!report.CanExport && softImport && report.Issues.Any(i=>i.Code=="OPEN") && stitchToleranceMm<0.25)
        {
            var stitchedElements=new List<DxfElement>(mapped.Elements);
            StitchMicroGaps(stitchedElements,0.25);
            var stitchedCut=new DxfDrawing();
            stitchedCut.Elements.AddRange(stitchedElements.Where(e=>e.Layer=="CUT"));
            var retryReport=DxfContourValidator.Validate(stitchedCut, allowInteriorOpenCuts: effectiveOpenCuts, skipHeavyCrossCheck: softImport&&stitchedCut.Elements.Count>3000);
            int curErrs=report.Issues.Count(i=>i.Severity==ContourSeverity.Error);
            int retryErrs=retryReport.Issues.Count(i=>i.Severity==ContourSeverity.Error);
            if(retryReport.CanExport || retryErrs<curErrs)
            {
                mapped.Elements.Clear();
                mapped.Elements.AddRange(stitchedElements);
                cutting=stitchedCut;
                report=retryReport;
            }
        }
        bool softContours=false;
        if(!report.CanExport)
        {
            if(softImport)
            {
                var closedCut=DxfContourValidator.FilterClosedCutElements(cutting.Elements);
                if(closedCut.Count>0)
                {
                    var softBounds=GeometryBounds.Of(cutting.Elements);
                    if(softBounds.Width>0&&softBounds.Height>0&&double.IsFinite(softBounds.Width)&&double.IsFinite(softBounds.Height))
                    {
                        var candidate=new PartDefinition(
                            inspection.Path,System.IO.Path.GetFileNameWithoutExtension(inspection.Path),
                            mapped,softBounds,quantity,
                            AllowInteriorOpenCuts:true,SoftContours:true,UsedSoftImport:true);
                        try
                        {
                            var shape=NestingPolygonGeometry.AuditForNesting(candidate);
                            if(shape.MaterialAreaMm2>0)
                            {
                                softContours=true;
                                usedInteriorOpenCuts=true;
                                return AlignAncillaryAndBuild(candidate,mapped,softBounds,softImport);
                            }
                        }
                        catch { }
                    }
                }
            }
            throw new InvalidDataException("Контур резки не прошёл проверку: "+
                string.Join("; ",report.Issues.Where(i=>i.Severity==ContourSeverity.Error).Take(4).Select(i=>i.Message))+
                $" (Текущий порог автосшивки микроразрывов: {stitchToleranceMm:0.###} мм — можно изменить в «Настройки → Импорт и вид».)");
        }
        var bounds=GeometryBounds.Of(cutting.Elements);
        if(bounds.Width<=0||bounds.Height<=0||!double.IsFinite(bounds.Width)||!double.IsFinite(bounds.Height))
            throw new InvalidDataException("Неверный габарит режущего контура.");
        usedInteriorOpenCuts=report.OpenInteriorContours>0;
        var result=new PartDefinition(inspection.Path,System.IO.Path.GetFileNameWithoutExtension(inspection.Path),mapped,bounds,quantity,
            AllowInteriorOpenCuts: report.OpenInteriorContours > 0, SoftContours: softContours, UsedSoftImport: softImport);
        NestingPolygonGeometry.AuditForNesting(result);
        return AlignAncillaryAndBuild(result,mapped,bounds,softImport);
    }

    private static PartDefinition AlignAncillaryAndBuild(PartDefinition part, DxfDrawing mapped, Bounds2D bounds, bool softImport)
    {
        var ancillary=mapped.Elements.Where(e=>e.Layer is "ENGRAVE" or "BEND").ToArray();
        if(ancillary.Length>0 && !softImport)
        {
            var allBounds=GeometryBounds.Of(ancillary);
            const double tol=0.0001;
            if(allBounds.MinX<bounds.MinX-tol||allBounds.MinY<bounds.MinY-tol||
                allBounds.MaxX>bounds.MaxX+tol||allBounds.MaxY>bounds.MaxY+tol)
                throw new InvalidDataException("Гравировка или линии гиба выходят за габарит режущего контура. Измените назначение слоя или исправьте файл.");
        }
        int bendLines = mapped.Elements.Count(e => e.Layer == "BEND" && e.Kind == ElementKind.Line);
        if (bendLines > 0 && part.BendCount == 0)
            part = part with { BendCount = bendLines };
        return part;
    }

    private static void DeduplicateCutElements(List<DxfElement> elements)
    {
        const double Tol = 0.0001;
        var seenLines = new HashSet<(long, long, long, long)>();
        var seenCircles = new HashSet<(long, long, long)>();
        var seenArcs = new HashSet<(long, long, long, long, long)>();
        static long Q(double v) => (long)Math.Round(v / Tol);
        for (int i = 0; i < elements.Count;)
        {
            var e = elements[i];
            if (e.Layer != "CUT") { i++; continue; }
            bool keep = true;
            if (e.Kind == ElementKind.Line)
            {
                long x1 = Q(e.X), y1 = Q(e.Y), x2 = Q(e.X2), y2 = Q(e.Y2);
                var key = (x1 < x2 || (x1 == x2 && y1 <= y2)) ? (x1, y1, x2, y2) : (x2, y2, x1, y1);
                keep = seenLines.Add(key);
            }
            else if (e.Kind == ElementKind.Circle)
            {
                keep = seenCircles.Add((Q(e.X), Q(e.Y), Q(e.Radius)));
            }
            else if (e.Kind == ElementKind.Arc)
            {
                double startNorm = ((e.StartDegrees % 360.0) + 360.0) % 360.0;
                long sQ = (long)Math.Round(startNorm * 100.0);
                long wQ = (long)Math.Round(e.SweepDegrees * 100.0);
                keep = seenArcs.Add((Q(e.X), Q(e.Y), Q(e.Radius), sQ, wQ));
            }
            if (keep) i++;
            else elements.RemoveAt(i);
        }
    }

    private sealed record CutEndpoint(int ElementIndex,bool IsEnd,bool IsArc,double X,double Y);

    private static void StitchMicroGaps(IList<DxfElement> elements,double toleranceMm)
    {
        double baseTol=DxfContourValidator.DefaultTolerance;
        if(!double.IsFinite(toleranceMm)||toleranceMm<=baseTol)return;
        double tolSq=toleranceMm*toleranceMm;
        double baseTolSq=baseTol*baseTol;

        var endpoints=new List<CutEndpoint>();
        for(int i=0;i<elements.Count;i++)
        {
            var e=elements[i];
            if(e.Layer!="CUT")continue;
            if(e.Kind==ElementKind.Line)
            {
                endpoints.Add(new CutEndpoint(i,false,false,e.X,e.Y));
                endpoints.Add(new CutEndpoint(i,true,false,e.X2,e.Y2));
            }
            else if(e.Kind==ElementKind.Arc)
            {
                double a1=e.StartDegrees*Math.PI/180.0;
                double a2=(e.StartDegrees+e.SweepDegrees)*Math.PI/180.0;
                endpoints.Add(new CutEndpoint(i,false,true,e.X+e.Radius*Math.Cos(a1),e.Y+e.Radius*Math.Sin(a1)));
                endpoints.Add(new CutEndpoint(i,true,true,e.X+e.Radius*Math.Cos(a2),e.Y+e.Radius*Math.Sin(a2)));
            }
        }
        if(endpoints.Count<2)return;

        // Identify genuinely open endpoints (degree == 0 within baseTol to any other element)
        var grid=new Dictionary<(long,long),List<int>>(endpoints.Count);
        for(int i=0;i<endpoints.Count;i++)
        {
            long gx=(long)Math.Floor(endpoints[i].X/baseTol);
            long gy=(long)Math.Floor(endpoints[i].Y/baseTol);
            if(!grid.TryGetValue((gx,gy),out var list))grid[(gx,gy)]=list=new List<int>(4);
            list.Add(i);
        }
        var openIndices=new List<int>();
        for(int i=0;i<endpoints.Count;i++)
        {
            var a=endpoints[i];
            long gx=(long)Math.Floor(a.X/baseTol);
            long gy=(long)Math.Floor(a.Y/baseTol);
            bool connected=false;
            for(long dxCell=-1;dxCell<=1&&!connected;dxCell++)
            for(long dyCell=-1;dyCell<=1&&!connected;dyCell++)
            {
                if(!grid.TryGetValue((gx+dxCell,gy+dyCell),out var bucket))continue;
                foreach(int j in bucket)
                {
                    if(i==j)continue;
                    var b=endpoints[j];
                    double dx=a.X-b.X,dy=a.Y-b.Y;
                    if(dx*dx+dy*dy<=baseTolSq){connected=true;break;}
                }
            }
            if(!connected)openIndices.Add(i);
        }
        if(openIndices.Count<2)return;

        // Find all candidate pairs within stitch tolerance and greedily close shortest gaps first
        var candidates=new List<(int A,int B,double DistSq)>();
        for(int ia=0;ia<openIndices.Count;ia++)
        for(int ib=ia+1;ib<openIndices.Count;ib++)
        {
            int idxA=openIndices[ia],idxB=openIndices[ib];
            var a=endpoints[idxA];var b=endpoints[idxB];
            if(a.ElementIndex==b.ElementIndex)continue;
            if(a.IsArc&&b.IsArc)continue;
            double dx=a.X-b.X,dy=a.Y-b.Y;
            double dSq=dx*dx+dy*dy;
            if(dSq>baseTolSq&&dSq<=tolSq)
                candidates.Add((idxA,idxB,dSq));
        }

        var used=new HashSet<int>();
        foreach(var (idxA,idxB,_) in candidates.OrderBy(c=>c.DistSq))
        {
            if(!used.Add(idxA)||!used.Add(idxB))continue;
            var a=endpoints[idxA];var b=endpoints[idxB];
            double mx=a.IsArc?a.X:(b.IsArc?b.X:(a.X+b.X)*0.5);
            double my=a.IsArc?a.Y:(b.IsArc?b.Y:(a.Y+b.Y)*0.5);
            if(!a.IsArc)
            {
                var ea=elements[a.ElementIndex];
                elements[a.ElementIndex]=a.IsEnd?ea with{X2=mx,Y2=my}:ea with{X=mx,Y=my};
            }
            if(!b.IsArc)
            {
                var eb=elements[b.ElementIndex];
                elements[b.ElementIndex]=b.IsEnd?eb with{X2=mx,Y2=my}:eb with{X=mx,Y=my};
            }
        }
    }

    private static bool Valid(DxfElement e, bool softImport = false)
    {
        var numbers=new[]{e.X,e.Y,e.X2,e.Y2,e.Radius,e.StartDegrees,e.SweepDegrees};
        if(numbers.Any(n=>!double.IsFinite(n)||Math.Abs(n)>=1e12))return false;
        double minLen = softImport ? DxfContourValidator.DefaultTolerance : 1e-6;
        return e.Kind switch
        {
            ElementKind.Line=>Math.Sqrt((e.X2-e.X)*(e.X2-e.X)+(e.Y2-e.Y)*(e.Y2-e.Y))>minLen,
            ElementKind.Circle=>e.Radius>minLen,
            ElementKind.Arc=>e.Radius>minLen&&Math.Abs(e.SweepDegrees)>1e-7&&Math.Abs(e.SweepDegrees)<=360 &&
                (!softImport || e.Radius * Math.Abs(e.SweepDegrees) * Math.PI / 180.0 > minLen),
            _=>false
        };
    }
}



