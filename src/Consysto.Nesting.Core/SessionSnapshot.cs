using System.Globalization;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

// Transport-neutral read models. They are serialised by the local MCP bridge
// and can also be written to disk for benchmark and learning records.
public sealed record NestingOptionsDto(double SheetWidthMm,double SheetHeightMm,
    double GapMm,double MarginMm,double ReserveRightMm=0,int RotationStepDegrees=90,
    double MinimumRemnantDimensionMm=100);

public sealed record PartInfoDto(int Index,string Name,string SourcePath,
    double WidthMm,double HeightMm,int Quantity,string Material,double ThicknessMm,
    bool AllowAutoMirror,double? MaterialAreaMm2,double CutLengthMm,int BendCount=0);

public sealed record PlacementDto(string Id,int PartIndex,int Instance,int Sheet,
    double X,double Y,double Angle,bool Mirrored,
    double MinX,double MinY,double MaxX,double MaxY);

public sealed record SheetInfoDto(int Index,int Count,double MaxX,double MaxY);

public sealed record EvaluationDto(int Sheets,int TotalCount,double SheetAreaMm2,
    double MaterialAreaMm2,double UtilizationPercent,double OccupiedEnvelopeMm2,
    double LargestCleanEdgeRemnantMm2,double LongestCleanEdgeMm,
    double TotalClearStripMm2,double CutLengthMm);

public sealed record ConflictDto(string Kind,int Sheet,int IndexA,int IndexB,
    string? PartA,string? PartB,string Reason);

/// <summary>State of a private experiment copy. Placements carry the same stable
/// ids as the live layout.</summary>
public sealed record ExperimentDto(string Id,string BaseRevision,string Revision,
    string CreatedUtc,string TouchedUtc,int Sheets,int PlacementCount,
    NestingOptionsDto Options,EvaluationDto? Evaluation,bool Valid,
    string? ValidationReason,IReadOnlyList<ConflictDto> Conflicts,
    IReadOnlyList<PlacementDto> Placements);

/// <summary>A proposal waiting for the operator's decision in the window.</summary>
public sealed record ProposalDto(string Id,string ExperimentId,string BaseRevision,
    string CreatedUtc,string? Note,int Sheets,int PlacementCount,
    EvaluationDto? Evaluation,IReadOnlyList<ConflictDto> Conflicts);

public sealed record SessionInfoDto(string App,string Version,int ProcessId,
    string RevisionId,bool HasLayout,NestingOptionsDto? Options,int PartCount,
    int PlacementCount,int ExpectedCount,IReadOnlyList<PartInfoDto> Parts,
    IReadOnlyList<SheetInfoDto> Sheets,IReadOnlyList<PlacementDto> Placements,
    EvaluationDto? Evaluation,bool Valid,string? ValidationReason,
    IReadOnlyList<ConflictDto> Conflicts,ProposalDto? Proposal);

public sealed record ContourDto(string Layer,string Kind,bool Closed,
    IReadOnlyList<double> Points);

public sealed record PartGeometryDto(int Index,string Name,double WidthMm,double HeightMm,
    double CutLengthMm,double? MaterialAreaMm2,IReadOnlyList<ContourDto> Contours);

public sealed record GeometryDto(string RevisionId,double ToleranceMm,
    int MaxPointsPerContour,IReadOnlyList<PartGeometryDto> Parts,
    IReadOnlyList<PlacementDto> Placements);

public sealed record HistoryEntryDto(int Sequence,string AtUtc,string Kind,
    string Description,IReadOnlyList<string> PlacementIds,int SheetsBefore,int SheetsAfter,
    bool ValidAfter,bool Accepted,string RevisionBefore,string RevisionAfter,string? Note);

public sealed record HistoryDto(string RevisionId,int Total,
    IReadOnlyList<HistoryEntryDto> Entries);

/// <summary>Builds read-only views of a layout session. Sampling here is for
/// inspection only; manufacturing DXF geometry stays analytic.</summary>
public static class LayoutSnapshot
{
    public static SessionInfoDto Session(LayoutSession session,string app,string version,
        int processId,LayoutProposal? pending=null,NestingSessionOptions? sessionOptions=null)
    {
        var layout=session.Layout;
        var index=PartIndex(session);
        var parts=session.Parts.Select((p,i)=>Part(p,i)).ToArray();
        var placements=layout==null?Array.Empty<PlacementDto>():layout.Sheets
            .SelectMany(sheet=>sheet.Placements.Select(p=>Placement(p,index,sheet.Index)))
            .ToArray();
        var sheets=layout==null?Array.Empty<SheetInfoDto>():layout.Sheets.Select(sheet=>
        {
            double maxX=sheet.Placements.Count==0?0:sheet.Placements.Max(p=>
                PlacementGeometry.PlacedCutBounds(p).MaxX);
            double maxY=sheet.Placements.Count==0?0:sheet.Placements.Max(p=>
                PlacementGeometry.PlacedCutBounds(p).MaxY);
            return new SheetInfoDto(sheet.Index,sheet.Placements.Count,maxX,maxY);
        }).ToArray();
        bool valid=false;string? reason=null;
        if(layout==null)reason="Раскладка не создана.";
        else valid=LayoutSafety.ValidateAll(layout,out reason);
        var conflicts=layout==null?Array.Empty<ConflictDto>():LayoutSafety
            .InspectDetails(layout)
            .Select(c=>new ConflictDto(c.Kind,c.SheetIndex,c.IndexA,c.IndexB,
                c.PartA,c.PartB,c.Reason))
            .ToArray();
        NestingOptionsDto? optionsDto=layout!=null
            ?new NestingOptionsDto(
                layout.Options.SheetWidthMm,
                layout.Options.SheetHeightMm,
                layout.Options.GapMm,
                layout.Options.MarginMm,
                sessionOptions?.ReserveRightMm??0,
                sessionOptions?.RotationStepDegrees??90,
                sessionOptions?.MinimumRemnantDimensionMm??100)
            :(sessionOptions!=null
                ?new NestingOptionsDto(
                    sessionOptions.SheetWidthMm,
                    sessionOptions.SheetHeightMm,
                    sessionOptions.GapMm,
                    sessionOptions.MarginMm,
                    sessionOptions.ReserveRightMm,
                    sessionOptions.RotationStepDegrees,
                    sessionOptions.MinimumRemnantDimensionMm)
                :null);
        return new SessionInfoDto(app,version,processId,session.RevisionId,
            layout!=null,optionsDto,
            session.Parts.Count,session.TotalCount,session.ExpectedCount,parts,sheets,
            placements,layout==null?null:Evaluate(session),valid,
            string.IsNullOrEmpty(reason)?null:reason,conflicts,
            pending==null?null:Proposal(pending));
    }

    public static EvaluationDto? Evaluate(LayoutSession session)=>
        session.Layout==null?null:Evaluate(session.Parts,session.Layout);

    public static EvaluationDto Evaluate(IReadOnlyList<PartDefinition> parts,
        NestingResult layout)
    {
        var areas=new Dictionary<PartDefinition,double?>(ReferenceEqualityComparer.Instance);
        var lengths=new Dictionary<PartDefinition,double>(ReferenceEqualityComparer.Instance);
        foreach(var part in parts)
        {
            areas[part]=PartArea(part);
            lengths[part]=CutLength(part);
        }
        double material=0,cut=0;
        foreach(var sheet in layout.Sheets)
        foreach(var placement in sheet.Placements)
        {
            if(areas.TryGetValue(placement.Part,out double? area)&&area.HasValue)
                material+=area.Value;
            if(lengths.TryGetValue(placement.Part,out double length))cut+=length;
        }
        var m=NestingQuality.Measure(layout);
        double sheetArea=layout.Sheets.Count*layout.Options.SheetWidthMm*
            layout.Options.SheetHeightMm;
        return new EvaluationDto(layout.Sheets.Count,layout.TotalCount,sheetArea,
            Math.Round(material,3),sheetArea>0?Math.Round(material/sheetArea*100,3):0,
            Math.Round(m.OccupiedEnvelopeMm2,3),Math.Round(m.LargestCleanEdgeRemnantMm2,3),
            Math.Round(m.LongestCleanEdgeMm,3),Math.Round(m.TotalClearStripMm2,3),
            Math.Round(cut,3));
    }

    /// <summary>Read-only view of an experiment copy, including its placements.</summary>
    public static ExperimentDto Experiment(LayoutExperiment experiment)
    {
        var index=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        for(int i=0;i<experiment.Parts.Count;i++)index[experiment.Parts[i]]=i;
        var layout=experiment.Layout;
        var placements=layout.Sheets.SelectMany(sheet=>sheet.Placements
            .Select(p=>Placement(p,index,sheet.Index))).ToArray();
        var conflicts=Conflicts(layout);
        bool valid=LayoutSafety.ValidateAll(layout,out string reason);
        return new ExperimentDto(experiment.Id.ToString("N"),experiment.BaseRevision,
            experiment.Revision,experiment.CreatedUtc.ToString("O"),
            experiment.TouchedUtc.ToString("O"),layout.Sheets.Count,layout.TotalCount,
            new NestingOptionsDto(layout.Options.SheetWidthMm,layout.Options.SheetHeightMm,
                layout.Options.GapMm,layout.Options.MarginMm),
            Evaluate(experiment.Parts,layout),valid,
            string.IsNullOrEmpty(reason)?null:reason,conflicts,placements);
    }

    public static ProposalDto Proposal(LayoutProposal proposal)
    {
        var layout=proposal.Layout;
        return new ProposalDto(proposal.Id.ToString("N"),
            proposal.ExperimentId.ToString("N"),proposal.BaseRevision,
            proposal.CreatedUtc.ToString("O"),proposal.Note,layout.Sheets.Count,
            layout.TotalCount,EvaluateForParts(layout),Conflicts(layout));
    }

    private static EvaluationDto? EvaluateForParts(NestingResult layout)
    {
        var parts=layout.Sheets.SelectMany(s=>s.Placements).Select(p=>p.Part)
            .Distinct(ReferenceEqualityComparer.Instance)
            .Cast<PartDefinition>().ToArray();
        return parts.Length==0?null:Evaluate(parts,layout);
    }

    private static ConflictDto[] Conflicts(NestingResult layout)=>LayoutSafety
        .InspectDetails(layout)
        .Select(c=>new ConflictDto(c.Kind,c.SheetIndex,c.IndexA,c.IndexB,
            c.PartA,c.PartB,c.Reason))
        .ToArray();

    public static GeometryDto Geometry(LayoutSession session,int? partIndex,
        double toleranceMm,int maxPointsPerContour)
    {
        if(!double.IsFinite(toleranceMm)||toleranceMm is <0.001 or >20)
            throw new ArgumentOutOfRangeException(nameof(toleranceMm),
                "Допуск выборки должен быть от 0,001 до 20 мм.");
        if(maxPointsPerContour is <8 or >20000)
            throw new ArgumentOutOfRangeException(nameof(maxPointsPerContour),
                "Число точек на контур должно быть от 8 до 20000.");
        var index=PartIndex(session);
        var parts=session.Parts.Select((p,i)=>i)
            .Where(i=>partIndex==null||partIndex==i)
            .Select(i=>PartGeometry(session.Parts[i],i,toleranceMm,maxPointsPerContour))
            .ToArray();
        var layout=session.Layout;
        var placements=layout==null?Array.Empty<PlacementDto>():layout.Sheets
            .SelectMany(sheet=>sheet.Placements.Select(p=>Placement(p,index,sheet.Index)))
            .ToArray();
        return new GeometryDto(session.RevisionId,toleranceMm,maxPointsPerContour,
            parts,placements);
    }

    public static HistoryDto History(LayoutSession session,int limit)
    {
        limit=Math.Clamp(limit,1,2000);
        var entries=session.Journal.Skip(Math.Max(0,session.Journal.Count-limit))
            .Select(entry=>new HistoryEntryDto(entry.Sequence,entry.AtUtc.ToString("O"),
                entry.Kind,entry.Description,entry.PlacementIds.Select(id=>id.ToString("N"))
                    .ToArray(),
                entry.MetricsBefore.Sheets,entry.MetricsAfter.Sheets,entry.ValidAfter,
                entry.Accepted,entry.RevisionBefore,entry.RevisionAfter,entry.Note))
            .ToArray();
        return new HistoryDto(session.RevisionId,session.Journal.Count,entries);
    }

    private static Dictionary<PartDefinition,int> PartIndex(LayoutSession session)
    {
        var index=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        for(int i=0;i<session.Parts.Count;i++)index[session.Parts[i]]=i;
        return index;
    }

    private static PartInfoDto Part(PartDefinition part,int index)=>new(index,part.Name,
        part.SourcePath,Math.Round(part.Bounds.Width,3),Math.Round(part.Bounds.Height,3),
        part.Quantity,part.Material,part.ThicknessMm,part.AllowAutoMirror,
        PartArea(part),Math.Round(CutLength(part),3),part.BendCount);

    private static PlacementDto Placement(NestingPlacement placement,
        IReadOnlyDictionary<PartDefinition,int> index,int sheet)
    {
        var bounds=PlacementGeometry.PlacedCutBounds(placement);
        // Full precision on purpose: a capture must restore the exact state the
        // validator saw, down to the last bit of the gap clearance.
        return new PlacementDto(placement.Id.ToString("N"),
            index.TryGetValue(placement.Part,out int partIndex)?partIndex:-1,
            placement.Instance,sheet,placement.OriginX,
            placement.OriginY,placement.RotationDegrees,
            placement.Mirrored,bounds.MinX,bounds.MinY,bounds.MaxX,bounds.MaxY);
    }

    private static PartGeometryDto PartGeometry(PartDefinition part,int index,
        double tolerance,int maxPoints)
    {
        var contours=new List<ContourDto>();
        foreach(var element in part.Geometry.Elements)
        {
            if(element.Layer is not ("CUT" or "ENGRAVE"))continue;
            var (points,closed)=Sample(element,tolerance,maxPoints);
            if(points.Count>=4)
                contours.Add(new ContourDto(element.Layer,element.Kind.ToString(),closed,points));
        }
        return new PartGeometryDto(index,part.Name,Math.Round(part.Bounds.Width,3),
            Math.Round(part.Bounds.Height,3),Math.Round(CutLength(part),3),PartArea(part),
            contours);
    }

    private static (List<double> Points,bool Closed) Sample(DxfElement element,
        double tolerance,int maxPoints)
    {
        var points=new List<double>();
        if(element.Kind==ElementKind.Line)
        {
            points.Add(Math.Round(element.X,4));points.Add(Math.Round(element.Y,4));
            points.Add(Math.Round(element.X2,4));points.Add(Math.Round(element.Y2,4));
            return (points,false);
        }
        double radius=element.Radius;
        if(!double.IsFinite(radius)||radius<=0)return (points,false);
        double sweep=element.Kind==ElementKind.Circle?360:element.SweepDegrees;
        if(!double.IsFinite(sweep)||sweep==0)return (points,false);
        double step=2*Math.Acos(Math.Clamp(1-tolerance/radius,-1d,1d));
        int count=Math.Max(2,(int)Math.Ceiling(Math.Abs(sweep)*Math.PI/180/Math.Max(step,1e-9)));
        count=Math.Min(count,maxPoints);
        double start=element.Kind==ElementKind.Circle?0:element.StartDegrees;
        for(int i=0;i<=count;i++)
        {
            double angle=(start+sweep*i/count)*Math.PI/180;
            points.Add(Math.Round(element.X+radius*Math.Cos(angle),4));
            points.Add(Math.Round(element.Y+radius*Math.Sin(angle),4));
        }
        return (points,element.Kind==ElementKind.Circle);
    }

    private static double CutLength(PartDefinition part)
    {
        double total=0;
        foreach(var element in part.Geometry.Elements)
        {
            if(element.Layer is not ("CUT" or "ENGRAVE"))continue;
            total+=element.Kind switch
            {
                ElementKind.Line=>Math.Sqrt((element.X2-element.X)*(element.X2-element.X)+
                    (element.Y2-element.Y)*(element.Y2-element.Y)),
                ElementKind.Circle=>2*Math.PI*element.Radius,
                ElementKind.Arc=>element.Radius*Math.Abs(element.SweepDegrees)*Math.PI/180,
                _=>0
            };
        }
        return total;
    }

    private static double? PartArea(PartDefinition part)
    {
        try{return Math.Round(NestingPolygonGeometry.Build(part,0,false).MaterialAreaMm2,3);}
        catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
            OverflowException or InvalidOperationException){return null;}
    }
}
