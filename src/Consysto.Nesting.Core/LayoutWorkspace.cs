namespace Consysto.Nesting.Core;

/// <summary>A layout an external agent wants the operator to accept. It is held
/// aside and shown in the window; the live layout is untouched until the
/// operator presses Apply.</summary>
public sealed record LayoutProposal(Guid Id,Guid ExperimentId,string BaseRevision,
    NestingResult Layout,DateTimeOffset CreatedUtc,string? Note,
    string? ProposalRevision=null,
    IReadOnlyList<PartDefinition>? UpdatedParts=null,
    Action? OnApplied=null);

/// <summary>Owns the live session plus private experiment copies and the single
/// pending proposal. Used by the desktop window and by tests, so the rules are
/// identical in both.</summary>
public sealed class LayoutWorkspace
{
    public const int MaxExperiments=8;
    public static readonly TimeSpan ExperimentLifetime=TimeSpan.FromMinutes(30);

    private readonly Dictionary<Guid,LayoutExperiment> experiments=new();

    public LayoutSession Session { get; } = new();
    public LayoutProposal? Pending { get; private set; }

    /// <summary>Raised on the thread that changed the proposal state.</summary>
    public event Action? ProposalChanged;

    public IReadOnlyCollection<LayoutExperiment> Experiments => experiments.Values;

    public LayoutExperiment? Find(Guid id)
    {
        Prune();
        return experiments.TryGetValue(id,out var experiment)?experiment:null;
    }

    public LayoutExperiment CreateExperiment()
    {
        Prune();
        if(experiments.Count>=MaxExperiments)
            throw new InvalidOperationException(
                $"Одновременно можно держать не больше {MaxExperiments} экспериментов. "+
                "Отбросьте ненужные.");
        var experiment=LayoutExperiment.Create(Session);
        experiments[experiment.Id]=experiment;
        return experiment;
    }

    public bool DiscardExperiment(Guid id)=>experiments.Remove(id);

    /// <summary>Validates the copy and puts it in front of the operator. The
    /// revision must still match the live layout.</summary>
    public LayoutCommandResult Propose(Guid experimentId,string expectedRevision,
        string? note)
    {
        if(Pending!=null)
            return LayoutCommandResult.Fail(
                "Уже есть предложение, ожидающее решения оператора.");
        var experiment=Find(experimentId);
        if(experiment==null)
            return LayoutCommandResult.Fail("Эксперимент не найден или устарел.");
        if(Session.Layout==null)
            return LayoutCommandResult.Fail("Раскладка не создана.");
        if(!string.Equals(expectedRevision,Session.RevisionId,StringComparison.Ordinal))
            return LayoutCommandResult.Fail(
                "Раскладка изменилась с момента создания эксперимента. "+
                "Создайте новый эксперимент на текущей ревизии.");
        if(!string.Equals(experiment.BaseRevision,Session.RevisionId,
            StringComparison.Ordinal))
            return LayoutCommandResult.Fail(
                "Эксперимент посчитан на другой ревизии раскладки.");
        if(!SameOptions(experiment.Layout,Session.Layout))
            return LayoutCommandResult.Fail("Параметры листа изменились.");
        if(experiment.Layout.TotalCount!=Session.ExpectedCount)
            return LayoutCommandResult.Fail(
                "В эксперименте не совпадает количество деталей.");
        if(!LayoutSafety.ValidateAll(experiment.Layout,out string reason))
            return LayoutCommandResult.Fail("Раскладка содержит ошибки: "+reason);
        var snapshot=CloneLayout(experiment.Layout);
        string proposalRev=LayoutSession.ComputeRevision(Session.Parts,snapshot);
        experiment.Freeze();
        Pending=new LayoutProposal(Guid.NewGuid(),experiment.Id,experiment.BaseRevision,
            snapshot,DateTimeOffset.UtcNow,note,proposalRev);
        ProposalChanged?.Invoke();
        return LayoutCommandResult.Success;
    }

    /// <summary>Submits an optimizer-generated candidate layout as a revision-bound
    /// proposal for operator confirmation.</summary>
    public LayoutCommandResult ProposeLayout(NestingResult candidateLayout,
        string expectedRevision,string? note)
    {
        ArgumentNullException.ThrowIfNull(candidateLayout);
        if(Pending!=null)
            return LayoutCommandResult.Fail(
                "Уже есть предложение, ожидающее решения оператора.");
        if(Session.Layout==null)
            return LayoutCommandResult.Fail("Раскладка не создана.");
        if(!string.Equals(expectedRevision,Session.RevisionId,StringComparison.Ordinal))
            return LayoutCommandResult.Fail(
                "Раскладка изменилась с момента запуска расчёта.");
        if(!SameOptions(candidateLayout,Session.Layout))
            return LayoutCommandResult.Fail("Параметры листа изменились.");
        if(candidateLayout.TotalCount!=Session.ExpectedCount)
            return LayoutCommandResult.Fail(
                "В предложенной раскладке не совпадает количество деталей.");
        if(!LayoutSafety.ValidateAll(candidateLayout,out string reason))
            return LayoutCommandResult.Fail("Раскладка содержит ошибки: "+reason);
        var snapshot=CloneLayout(candidateLayout);
        string proposalRev=LayoutSession.ComputeRevision(Session.Parts,snapshot);
        Pending=new LayoutProposal(Guid.NewGuid(),Guid.Empty,expectedRevision,
            snapshot,DateTimeOffset.UtcNow,note,proposalRev);
        ProposalChanged?.Invoke();
        return LayoutCommandResult.Success;
    }

    /// <summary>Submits a candidate layout together with updated part quantities (e.g. kit_fill)
    /// for operator confirmation.</summary>
    public LayoutCommandResult ProposePartsAndLayout(IReadOnlyList<PartDefinition> updatedParts,
        NestingResult candidateLayout,string expectedRevision,string? note,Action? onApplied=null)
    {
        ArgumentNullException.ThrowIfNull(updatedParts);
        ArgumentNullException.ThrowIfNull(candidateLayout);
        if(Pending!=null)
            return LayoutCommandResult.Fail(
                "Уже есть предложение, ожидающее решения оператора.");
        if(Session.Layout==null)
            return LayoutCommandResult.Fail("Раскладка не создана.");
        if(!string.Equals(expectedRevision,Session.RevisionId,StringComparison.Ordinal))
            return LayoutCommandResult.Fail(
                "Раскладка изменилась с момента запуска расчёта.");
        if(!SameOptions(candidateLayout,Session.Layout))
            return LayoutCommandResult.Fail("Параметры листа изменились.");
        if(updatedParts.Count!=Session.LayerMaps.Count)
            return LayoutCommandResult.Fail("Состав деталей изменился.");
        if(candidateLayout.TotalCount!=updatedParts.Sum(p=>p.Quantity))
            return LayoutCommandResult.Fail(
                "В предложенной раскладке не совпадает количество деталей.");
        if(!LayoutSafety.ValidateAll(candidateLayout,out string reason))
            return LayoutCommandResult.Fail("Раскладка содержит ошибки: "+reason);
        var snapshot=CloneLayout(candidateLayout);
        var partsCopy=updatedParts.ToArray();
        string proposalRev=LayoutSession.ComputeRevision(partsCopy,snapshot);
        Pending=new LayoutProposal(Guid.NewGuid(),Guid.Empty,expectedRevision,
            snapshot,DateTimeOffset.UtcNow,note,proposalRev,partsCopy,onApplied);
        ProposalChanged?.Invoke();
        return LayoutCommandResult.Success;
    }

    /// <summary>Called only when the operator presses Apply in the window.</summary>
    public LayoutCommandResult ApplyPending()
    {
        var proposal=Pending;
        if(proposal==null)return LayoutCommandResult.Fail("Нет предложения.");
        if(Session.Layout==null||
           !string.Equals(proposal.BaseRevision,Session.RevisionId,StringComparison.Ordinal)||
           !SameOptions(proposal.Layout,Session.Layout))
        {
            ClearPending();
            Session.RecordAttempt("experiment-stale",
                "Предложение ИИ отклонено: раскладка изменилась",false,
                "ревизия предложения "+proposal.BaseRevision);
            return LayoutCommandResult.Fail(
                "Раскладка изменилась после создания предложения. Изменения не применены.");
        }
        var targetParts=proposal.UpdatedParts??Session.Parts;
        if(proposal.UpdatedParts!=null&&proposal.UpdatedParts.Count!=Session.LayerMaps.Count)
        {
            ClearPending();
            Session.RecordAttempt("experiment-stale",
                "Предложение ИИ отклонено: состав деталей изменился",false,
                "ревизия предложения "+proposal.BaseRevision);
            return LayoutCommandResult.Fail(
                "Состав деталей изменился после создания предложения. Изменения не применены.");
        }
        if(proposal.Layout.TotalCount!=targetParts.Sum(p=>p.Quantity))
        {
            ClearPending();
            Session.RecordAttempt("experiment-reject",
                "Предложение ИИ отклонено: несоответствие количества деталей",false,
                proposal.Note);
            return LayoutCommandResult.Fail(
                "Количество деталей в предложении не соответствует ожидаемому.");
        }
        if(proposal.ProposalRevision!=null&&
           !string.Equals(proposal.ProposalRevision,
               LayoutSession.ComputeRevision(targetParts,proposal.Layout),
               StringComparison.Ordinal))
        {
            ClearPending();
            Session.RecordAttempt("experiment-reject",
                "Предложение ИИ отклонено: содержимое предложения изменилось",false,
                proposal.Note);
            return LayoutCommandResult.Fail(
                "Содержимое предложения изменилось после создания. Изменения не применены.");
        }
        if(!LayoutSafety.ValidateAll(proposal.Layout,out string reason))
        {
            ClearPending();
            Session.RecordAttempt("experiment-reject",
                "Предложение ИИ отклонено: раскладка с ошибками",false,reason);
            return LayoutCommandResult.Fail("Раскладка содержит ошибки: "+reason);
        }
        var changed=ChangedIds(Session.Layout,proposal.Layout);
        var metrics=NestingQuality.Measure(proposal.Layout);
        if(proposal.UpdatedParts!=null)
        {
            proposal.OnApplied?.Invoke();
            Session.AdoptPartsAndLayout(proposal.UpdatedParts,proposal.Layout,"experiment-apply",
                $"Применено предложение ИИ: листов {proposal.Layout.Sheets.Count}, "+
                $"использование {Utilization(proposal.Layout):0.##}%, изменено размещений "+
                $"{changed.Length}",true,proposal.Note,changed);
        }
        else
        {
            Session.AdoptLayout(proposal.Layout,"experiment-apply",
                $"Применено предложение ИИ: листов {proposal.Layout.Sheets.Count}, "+
                $"использование {Utilization(proposal.Layout):0.##}%, изменено размещений "+
                $"{changed.Length}",true,proposal.Note,changed);
            proposal.OnApplied?.Invoke();
        }
        experiments.Remove(proposal.ExperimentId);
        ClearPending();
        return new LayoutCommandResult(true,
            $"Применено. Листов: {proposal.Layout.Sheets.Count}, "+
            $"занято {metrics.OccupiedEnvelopeMm2/1e6:0.000} м².");
    }

    public void RejectPending(string? reason=null)
    {
        var proposal=Pending;
        if(proposal==null)return;
        Session.RecordAttempt("experiment-reject",
            "Оператор отклонил предложение ИИ",false,
            string.IsNullOrWhiteSpace(reason)?proposal.Note:reason);
        experiments.Remove(proposal.ExperimentId);
        ClearPending();
    }

    private void ClearPending()
    {
        Pending=null;
        ProposalChanged?.Invoke();
    }

    private void Prune()
    {
        var limit=DateTimeOffset.UtcNow-ExperimentLifetime;
        foreach(var expired in experiments.Values
            .Where(e=>e.TouchedUtc<limit)
            .Select(e=>e.Id).ToArray())
            experiments.Remove(expired);
    }

    private static NestingResult CloneLayout(NestingResult source)
    {
        var copy=new NestingResult{Options=source.Options};
        foreach(var sheet in source.Sheets.OrderBy(s=>s.Index))
        {
            var target=new NestingSheet
            {
                Index=sheet.Index,
                Material=sheet.Material,
                ThicknessMm=sheet.ThicknessMm,
                Options=sheet.Options
            };
            target.Placements.AddRange(sheet.Placements);
            target.Graphics.AddRange(sheet.Graphics);
            copy.Sheets.Add(target);
        }
        return copy;
    }

    private static bool SameOptions(NestingResult a,NestingResult b)=>
        a.Options.SheetWidthMm==b.Options.SheetWidthMm&&
        a.Options.SheetHeightMm==b.Options.SheetHeightMm&&
        a.Options.GapMm==b.Options.GapMm&&
        a.Options.MarginMm==b.Options.MarginMm;

    private static double Utilization(NestingResult layout)
    {
        if(layout.Sheets.Count==0)return 0;
        double sheetArea=layout.Sheets.Count*layout.Options.SheetWidthMm*
            layout.Options.SheetHeightMm;
        if(sheetArea<=0)return 0;
        double material=layout.Sheets.SelectMany(s=>s.Placements)
            .GroupBy(p=>p.Part,PartTupleComparers.PartRef)
            .Sum(g=>PartArea(g.Key)*g.Count());
        return material/sheetArea*100;
    }

    private static double PartArea(PartDefinition part)
    {
        try{return NestingPolygonGeometry.Build(part,0,false).MaterialAreaMm2;}
        catch(Exception ex) when(ex is InvalidDataException or ArgumentException or
            OverflowException or InvalidOperationException){return 0;}
    }

    /// <summary>Ids whose sheet, position, angle or mirror flag differ. Newly
    /// appeared placements are included as well.</summary>
    public static Guid[] ChangedIds(NestingResult? before,NestingResult after)
    {
        var previous=before==null?new Dictionary<Guid,NestingPlacement>():
            before.Sheets.SelectMany(s=>s.Placements).ToDictionary(p=>p.Id);
        var changed=new List<Guid>();
        foreach(var sheet in after.Sheets)
        foreach(var placement in sheet.Placements)
        {
            if(!previous.TryGetValue(placement.Id,out var old)||
               old.SheetIndex!=placement.SheetIndex||
               old.OriginX!=placement.OriginX||old.OriginY!=placement.OriginY||
               old.RotationDegrees!=placement.RotationDegrees||
               old.Mirrored!=placement.Mirrored)
                changed.Add(placement.Id);
        }
        return changed.ToArray();
    }
}
