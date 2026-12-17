using Consysto.Nesting.Core;
using Consysto.Nesting.Ipc;
using Consysto.FlatPattern.Geometry;
using System.Text.Json;

if (args.Length >= 2 && args[1].Equals("improve", StringComparison.OrdinalIgnoreCase))
{
    var project = NestingProjectStore.Load(args[0]);
    if (!LayoutSafety.ValidateAll(project.Layout, out var initialIssue))
        throw new Exception("Input .cnest is invalid: " + initialIssue);
    double seconds = args.Length >= 3
        ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)
        : 10;
    var beforeIds = project.Layout.Sheets.SelectMany(s => s.Placements).Select(p => p.Id).ToHashSet();
    double beforeScore = NestingQuality.EffectiveScore(project.Layout);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var improved = IrregularNestingOptimizer.ImproveExistingLayout(
        project.Layout, TimeSpan.FromSeconds(seconds), rotationStepDegrees: 90);
    double afterScore = NestingQuality.EffectiveScore(improved);
    var afterIds = improved.Sheets.SelectMany(s => s.Placements).Select(p => p.Id).ToHashSet();
    if (!LayoutSafety.ValidateAll(improved, out var failure) ||
        improved.TotalCount != project.Layout.TotalCount ||
        improved.Sheets.Count > project.Layout.Sheets.Count ||
        !beforeIds.SetEquals(afterIds) || afterScore > beforeScore + 1e-6)
        throw new Exception("Existing-layout improvement failed validation: " + failure);
    Console.WriteLine($"IMPROVE existing: sheets {project.Layout.Sheets.Count} -> {improved.Sheets.Count}; " +
        $"parts={improved.TotalCount}; score {beforeScore:0} -> {afterScore:0}; " +
        $"offcut {NestingQuality.Measure(project.Layout).LargestCleanEdgeRemnantMm2 / 1e6:0.000} -> " +
        $"{NestingQuality.Measure(improved).LargestCleanEdgeRemnantMm2 / 1e6:0.000} m2; " +
        $"elapsed={watch.Elapsed.TotalSeconds:0.00}s; IDs preserved={beforeIds.Count}");
    return;
}
var assertions=0;
void Check(bool ok,string desc){assertions++;if(!ok)throw new Exception("FAILED: "+desc);Console.WriteLine("PASS "+desc);}
var dir=Path.Combine(Path.GetTempPath(),"ConsystoNestingSmoke-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
try
{
    var path=Path.Combine(dir,"simple.dxf");
    var pairs=new List<(int,string)> { (0,"SECTION"),(2,"HEADER"),(9,"$INSUNITS"),(70,"4"),(0,"ENDSEC"),(0,"SECTION"),(2,"ENTITIES") };
    foreach(var (x,y,x2,y2) in new[]{(0,0,100,0),(100,0,100,60),(100,60,0,60),(0,60,0,0)})
    {
        pairs.AddRange(new[]{(0,"LINE"),(8,"CUT"),(10,x.ToString()),(20,y.ToString()),(11,x2.ToString()),(21,y2.ToString())});
    }
    pairs.AddRange(new[]{(0,"CIRCLE"),(8,"CUT"),(10,"40"),(20,"30"),(40,"5"),(0,"ENDSEC"),(0,"EOF")});
    File.WriteAllText(path,string.Join("\r\n",pairs.SelectMany(x=>new[]{x.Item1.ToString(),x.Item2}))+"\r\n");
    var p=DxfImport.Read(path,2);
    Check(p.Bounds.Width==100 && p.Bounds.Height==60,"exact part bounds");
    Check(p.Quantity==2,"quantities");
    var nest=ShelfNesting.Place(new[]{p},new(250,120,10,5));
    Check(nest.Sheets.Count==1&&nest.TotalCount==2,"placement within one sheet");
    Check(nest.Sheets[0].Placements[1].OriginX>=nest.Sheets[0].Placements[0].OriginX+100+10,"gap enforced");
    var target=Path.Combine(dir,"sheet.dxf");
    DxfSheetWriter.Export(nest,0,target);
    var output=DxfParser.Read(target);
    Check(output.Elements.Count==10,"all exact source cut primitives retained");
    Check(DxfContourValidator.Validate(output).CanExport,"exported contours validate");
    try{DxfSheetWriter.Export(nest,0,target);throw new Exception("overwrite occurred");}
    catch(IOException){Check(true,"export never overwrites existing file");}
    var noUnits=Path.Combine(dir,"no-units.dxf");
    File.WriteAllText(noUnits,File.ReadAllText(path).Replace("$INSUNITS","$MEASUREMENT"));
    try{DxfImport.Read(noUnits);throw new Exception("missing units accepted");}
    catch(InvalidDataException){Check(true,"missing units fail closed");}
    try{ShelfNesting.Place(new[]{p},new(90,50,2,5));throw new Exception("oversized accepted");}
    catch(InvalidOperationException){Check(true,"oversized geometry rejected");}
    var cad=CadDiscovery.Scan();
    Check(cad.Count==3,"three CAD module descriptors");
    Check(cad.All(x=>!x.AdapterReady),"unverified CAD adapters never marked ready");
    var many=ShelfNesting.Place(new[]{p with{Quantity=8}},new(250,120,10,5));
    Check(many.Sheets.Count>=2&&many.TotalCount==8,"multi-sheet placement");
    try{ShelfNesting.Place(new[]{p with{Quantity=10000},p with{Quantity=10000}},new(3000,1500,8,10));throw new Exception("memory risk");}
    catch(ArgumentException){Check(true,"unbounded quantities rejected before expansion");}
    var markFile=Path.Combine(dir,"mark.dxf");
    File.WriteAllText(markFile,File.ReadAllText(path).Replace("0\r\nENDSEC\r\n0\r\nEOF", "0\r\nCIRCLE\r\n8\r\nMARK\r\n10\r\n200\r\n20\r\n200\r\n40\r\n3\r\n0\r\nENDSEC\r\n0\r\nEOF"));
    try{DxfImport.Read(markFile);throw new Exception("mark silently lost");}
    catch(InvalidDataException){Check(true,"unconfigured MARK layer blocked");}    var mixed=Path.Combine(dir,"mixed.dxf");
    var insert="0\r\nLINE\r\n8\r\nETCH\r\n10\r\n15\r\n20\r\n15\r\n11\r\n50\r\n21\r\n15\r\n"+
               "0\r\nLINE\r\n8\r\n0\r\n10\r\n150\r\n20\r\n150\r\n11\r\n160\r\n21\r\n150\r\n";
    File.WriteAllText(mixed,File.ReadAllText(path).Replace("0\r\nENDSEC\r\n0\r\nEOF",insert+"0\r\nENDSEC\r\n0\r\nEOF"));
    var inspection=DxfLayerMapping.Inspect(mixed);
    Check(inspection.Layers.Count==3 && inspection.Layers.Any(x=>x.Name=="0"&&x.Suggested==LayerOperation.Unassigned),"layer 0 is not assumed to be cutting");
    try{DxfLayerMapping.Build(inspection,1);throw new Exception("auto assigned layer 0");}
    catch(InvalidDataException){Check(true,"unknown layer requires user assignment");}
    var assignments=new Dictionary<string,LayerOperation>{{"0",LayerOperation.Ignore},{"CUT",LayerOperation.Cut},{"ETCH",LayerOperation.Engrave}};
    var mixedPart=DxfLayerMapping.Build(inspection,1,assignments);
    Check(mixedPart.Geometry.Elements.Count(x=>x.Layer=="ENGRAVE")==1,"open engraving imported separately");
    Check(mixedPart.Geometry.Elements.All(x=>x.Layer!="0"),"ignored layer omitted intentionally");
    var mixedNest=ShelfNesting.Place(new[]{mixedPart},new(250,120,10,5));
    var mixedTarget=Path.Combine(dir,"mixed-output.dxf");
    DxfSheetWriter.Export(mixedNest,0,mixedTarget);
    var mixedOut=DxfParser.Read(mixedTarget);
    Check(mixedOut.Elements.Count(x=>x.Layer=="ENGRAVE")==1,"open engraving survives DXF roundtrip");
    Check(mixedOut.Elements.Count(x=>x.Layer=="CUT")==5,"source cutting geometry preserved");
    try{DxfLayerMapping.Build(inspection,1,new Dictionary<string,LayerOperation>{{"0",LayerOperation.Ignore},{"CUT",LayerOperation.Cut},{"ETCH",LayerOperation.Cut}});throw new Exception("open cut accepted");}
    catch(InvalidDataException){Check(true,"open engraving cannot be mislabeled as valid cut");}
    System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    var russian=Path.Combine(dir,"russian.dxf");
    var localText=File.ReadAllText(path)
        .Replace("9\r\n$INSUNITS", "9\r\n$DWGCODEPAGE\r\n3\r\nANSI_1251\r\n9\r\n$INSUNITS")
        .Replace("8\r\nCUT", "8\r\nРЕЗ");
    File.WriteAllBytes(russian,System.Text.Encoding.GetEncoding(1251).GetBytes(localText));
    var ru=DxfLayerMapping.Inspect(russian);
    Check(ru.Layers.Count==1&&ru.Layers[0].Name=="РЕЗ","DXF ANSI_1251 Cyrillic layer names decoded");
    var ruPart=DxfLayerMapping.Build(ru,1,new Dictionary<string,LayerOperation>{{"РЕЗ",LayerOperation.Cut}});
    Check(ruPart.Bounds.Width==100&&ruPart.Bounds.Height==60,"Cyrillic layer mapped to exact CUT geometry");
    // Interactive editing, arcs and independently checked DXF transformations.
    PartDefinition Polygon(string name,params (double x,double y)[][] contours)
    {
        var drawing=new DxfDrawing();
        foreach(var contour in contours)
            for(int i=0;i<contour.Length;i++)
            {
                var a=contour[i];var b=contour[(i+1)%contour.Length];
                drawing.Elements.Add(new DxfElement(ElementKind.Line,"CUT",a.x,a.y,b.x,b.y));
            }
        var cutBounds=GeometryBounds.Of(drawing.Elements);
        return new PartDefinition("memory://"+name,name,drawing,cutBounds);
    }
    var rectangle=Polygon("rect",new[]{(0d,0d),(100d,0d),(100d,60d),(0d,60d)});
    var small=Polygon("small",new[]{(0d,0d),(20d,0d),(20d,20d),(0d,20d)});
    var editable=new NestingResult{Options=new NestingOptions(240,150,5,5)};
    var esheet=new NestingSheet{Index=0};editable.Sheets.Add(esheet);
    esheet.Placements.Add(new NestingPlacement(rectangle,1,5,5,0));
    esheet.Placements.Add(new NestingPlacement(small,1,115,5,0));
    Check(LayoutSafety.ValidateAll(editable,out _),"manual placements with 10mm separation accepted");
    esheet.Placements[1]=esheet.Placements[1] with { OriginX=101 };
    Check(!LayoutSafety.ValidateAll(editable,out _),"manual placement with 4mm gap rejected");
    var badTarget=Path.Combine(dir,"unsafe.dxf");
    try{DxfSheetWriter.Export(editable,0,badTarget);throw new Exception("unsafe export accepted");}
    catch(InvalidDataException){Check(!File.Exists(badTarget),"unsafe export refused without creating DXF");}
    esheet.Placements[1]=esheet.Placements[1] with { OriginX=115 };
    var original=esheet.Placements[0];
    var rotated=PlacementGeometry.RotateAroundCenter(original,90);
    var rb=PlacementGeometry.PlacedCutBounds(rotated);
    Check(Math.Abs(rb.Width-60)<1e-7&&Math.Abs(rb.Height-100)<1e-7,"90 degree turn swaps exact envelope sizes");
    Check(Math.Abs((rb.MinX+rb.MaxX)-(original.OriginX*2+100))<1e-7,"rotation preserves original center");
    esheet.Placements[0]=rotated;
    Check(!LayoutSafety.ValidateAll(editable,out _),"rotation that exits sheet margin is blocked");
    esheet.Placements[0]=original;
    var arc=new DxfElement(ElementKind.Arc,"CUT",70,80,Radius:25,StartDegrees:45,SweepDegrees:180);
    var rotatedArc=PlacementGeometry.Rotate(arc,73);
    Check(Math.Abs(rotatedArc.StartDegrees-118)<1e-9&&rotatedArc.SweepDegrees==180&&rotatedArc.Radius==25,"arcs retain exact radius and sweep after free rotation");
    var shifted=PlacementGeometry.Rotate(new DxfElement(ElementKind.Line,"CUT",0,0,100,0),33);
    Check(Math.Abs(Math.Sqrt(shifted.X2*shifted.X2+shifted.Y2*shifted.Y2)-100)<1e-8,"arbitrary-angle rotation preserves line length");
    var hole=Polygon("hole",new[]{(0d,0d),(100d,0d),(100d,100d),(0d,100d)},
        new[]{(30d,30d),(70d,30d),(70d,70d),(30d,70d)});
    var holeResult=new NestingResult{Options=new NestingOptions(170,170,5,5)};
    var hs=new NestingSheet{Index=0};holeResult.Sheets.Add(hs);
    hs.Placements.Add(new NestingPlacement(hole,1,5,5,0));
    hs.Placements.Add(new NestingPlacement(small,1,45,45,0));
    Check(LayoutSafety.ValidateAll(holeResult,out _),"small part can sit within a real cutout (not just its bounding box)");
    hs.Placements[1]=hs.Placements[1] with { OriginX=25 };
    Check(!LayoutSafety.ValidateAll(holeResult,out _),"small part crossing cutout border blocked");
    var concave=Polygon("L",new[]{(0d,0d),(100d,0d),(100d,20d),(20d,20d),(20d,100d),(0d,100d)});
    var concaveResult=new NestingResult{Options=new NestingOptions(160,160,5,5)};
    var cs=new NestingSheet{Index=0};concaveResult.Sheets.Add(cs);
    cs.Placements.Add(new NestingPlacement(concave,1,5,5,0));
    cs.Placements.Add(new NestingPlacement(small,1,45,45,0));
    Check(LayoutSafety.ValidateAll(concaveResult,out _),"valid interlocking concave footprints allowed despite bounding-box overlap");

    // Command layer: stable placement ids, deterministic revision, journal and
    // pair-level conflict classification used by the local MCP bridge.
    var sessionParts=new List<PartDefinition>{
        rectangle with{Quantity=1},small with{Quantity=1}};
    var sessionMaps=new List<Dictionary<string,LayerOperation>>{
        new(StringComparer.OrdinalIgnoreCase){["CUT"]=LayerOperation.Cut},
        new(StringComparer.OrdinalIgnoreCase){["CUT"]=LayerOperation.Cut}};
    var sessionLayout=new NestingResult{Options=new NestingOptions(240,150,5,5)};
    var sessionSheet=new NestingSheet{Index=0};sessionLayout.Sheets.Add(sessionSheet);
    sessionSheet.Placements.Add(new NestingPlacement(sessionParts[0],1,5,5,0));
    sessionSheet.Placements.Add(new NestingPlacement(sessionParts[1],1,115,5,0));
    var session=new LayoutSession();
    session.LoadProject(sessionParts,sessionMaps,sessionLayout,"smoke");
    var idA=sessionSheet.Placements[0].Id;
    var idB=sessionSheet.Placements[1].Id;
    Check(idA!=Guid.Empty&&idB!=Guid.Empty&&idA!=idB,"placements receive distinct stable ids");
    var moved=sessionSheet.Placements[0] with{OriginX=50};
    Check(moved.Id==idA,"a placement transform keeps its stable id");
    var revision0=session.RevisionId;
    Check(revision0==session.RevisionId,"revision is deterministic for identical state");
    Check(session.Move(0,new[]{0},0,10).Ok,"session accepts a valid move command");
    var revision1=session.RevisionId;
    Check(revision1!=revision0,"a successful move changes the revision");
    var moveRecord=session.Journal[^1];
    Check(moveRecord.Kind=="move"&&moveRecord.PlacementIds.Count==1&&
        moveRecord.PlacementIds[0]==idA,"journal records the move with the placement id");
    Check(moveRecord.MetricsBefore.Sheets==1&&moveRecord.MetricsAfter.Sheets==1&&
        moveRecord.ValidAfter,"journal stores metrics before and after the move");
    Check(session.Move(0,Array.Empty<int>(),1,0).Ok==false,"an empty selection is rejected");
    Check(session.RevisionId==revision1&&session.Journal[^1]==moveRecord,
        "a rejected command changes neither revision nor journal");
    Check(session.Move(0,new[]{0},0,-10).Ok&&session.RevisionId==revision0,
        "returning to the original positions restores the revision");
    var undoRecord=session.Journal[^1];
    Check(undoRecord.RevisionAfter==revision0&&undoRecord.RevisionBefore==revision1,
        "journal keeps both revisions of the undoable step");
    var transferIds=new[]{idB};
    Check(session.CreateSheet()==1,"session can add a sheet");
    Check(session.Transfer(0,new[]{1},1).Ok,"session moves a placement to another sheet");
    var targetSheet=sessionLayout.Sheets.Single(s=>s.Index==1);
    Check(targetSheet.Placements.Count==1&&targetSheet.Placements[0].Id==idB&&
        targetSheet.Placements[0].SheetIndex==1,"transfer keeps the placement id and sheet index");
    var history=LayoutSnapshot.History(session,10);
    Check(history.Entries.Count==Math.Min(10,session.Journal.Count)&&
        history.RevisionId==session.RevisionId,"history snapshot matches the live journal");
    var evaluate=LayoutSnapshot.Evaluate(session);
    Check(evaluate!=null&&evaluate.Sheets==2&&evaluate.TotalCount==2&&
        evaluate.CutLengthMm>0,"evaluation reports sheets, pieces and cut length");
    var info=LayoutSnapshot.Session(session,"smoke","0.0.0",1);
    Check(info.Placements.Count==2&&info.Placements.All(p=>p.Id.Length==32)&&
        info.Valid,"session snapshot exposes ids and validation");
    var geometry=LayoutSnapshot.Geometry(session,0,0.5,200);
    Check(geometry.RevisionId==session.RevisionId&&geometry.Parts.Count==1&&
        geometry.Parts[0].Contours.Count>=4&&geometry.Parts[0].CutLengthMm>0,
        "geometry snapshot samples exact part contours");

    // Conflict classification: overlap is not the same as a too small gap.
    NestingResult Pair(double smallX)
    {
        var r=new NestingResult{Options=new NestingOptions(240,150,5,5)};
        var sh=new NestingSheet{Index=0};r.Sheets.Add(sh);
        sh.Placements.Add(new NestingPlacement(rectangle,1,5,5,0));
        sh.Placements.Add(new NestingPlacement(small,1,smallX,5,0));
        return r;
    }
    Check(LayoutSafety.InspectDetails(Pair(115)).Count==0,"10 mm separation reports no conflicts");
    var gapConflict=LayoutSafety.InspectDetails(Pair(109));
    Check(gapConflict.Count==1&&gapConflict[0].Kind=="gap"&&gapConflict[0].IndexB==1,
        "a 4 mm gap is reported as gap, not overlap");
    var overlapConflict=LayoutSafety.InspectDetails(Pair(95));
    Check(overlapConflict.Count==1&&overlapConflict[0].Kind=="overlap",
        "actual material intersection is reported as overlap");
    var outsideConflict=LayoutSafety.InspectDetails(Pair(230));
    Check(outsideConflict.Any(c=>c.Kind=="outside"&&c.IndexA==1&&c.IndexB==-1),
        "a part outside the usable sheet is reported separately");
    Check(!LayoutSafety.ValidateAll(Pair(109),out _)&&LayoutSafety.ValidateAll(Pair(115),out _),
        "conflict details agree with the export guard");

    // Workspace: experiment copy, revision-checked proposal, operator decision.
    var workspaceLayout=new NestingResult{Options=new NestingOptions(240,150,5,5)};
    var workspaceSheet=new NestingSheet{Index=0};workspaceLayout.Sheets.Add(workspaceSheet);
    workspaceSheet.Placements.Add(new NestingPlacement(sessionParts[0],1,5,5,0));
    workspaceSheet.Placements.Add(new NestingPlacement(sessionParts[1],1,115,5,0));
    var workspace=new LayoutWorkspace();
    workspace.Session.LoadProject(sessionParts,sessionMaps,workspaceLayout,"smoke");
    var liveRevision=workspace.Session.RevisionId;
    var experiment=workspace.CreateExperiment();
    var moving=workspace.Session.Layout!.Sheets[0].Placements[1].Id;
    Check(experiment.Revision==liveRevision,"an experiment copy starts at the live revision");
    Check(workspace.Session.Layout.Sheets[0].Placements[1].OriginX==115,
        "creating a copy does not touch the live layout");
    Check(experiment.Move(new[]{moving},0,10).Ok,"experiment accepts a move");
    Check(experiment.Layout.Sheets[0].Placements[1].OriginY==15&&
        workspace.Session.Layout.Sheets[0].Placements[1].OriginY==5,
        "the move happened only in the copy");
    Check(experiment.Move(new[]{Guid.NewGuid()},1,1).Ok==false,
        "an unknown placement id is rejected");
    var proposal=workspace.Session.Layout!.Sheets[0].Placements[0].Id;
    var forbidden=new NestingResult{Options=experiment.Layout.Options};
    var forbiddenSheet=new NestingSheet{Index=0};forbidden.Sheets.Add(forbiddenSheet);
    forbiddenSheet.Placements.Add(new NestingPlacement(sessionParts[0],1,5,5,0));
    forbiddenSheet.Placements.Add(new NestingPlacement(sessionParts[1],1,101,5,0));
    foreach(var placed in experiment.Layout.Sheets[0].Placements)forbiddenSheet.Placements.Add(placed);
    var badExperiment=workspace.CreateExperiment();
    badExperiment.Layout.Sheets.Clear();
    foreach(var sheet in forbidden.Sheets)badExperiment.Layout.Sheets.Add(sheet);
    var stale=workspace.Session.RevisionId;
    var proposeBad=workspace.Propose(badExperiment.Id,stale,"broken");
    Check(!proposeBad.Ok&&workspace.Pending==null,
        "an invalid proposal is refused before the operator sees it");
    var wrongRevision=workspace.Propose(experiment.Id,"0000000000000000",null);
    Check(!wrongRevision.Ok&&workspace.Pending==null,
        "a proposal is refused when the stated revision does not match");
    var propose=workspace.Propose(experiment.Id,liveRevision,"соединить группы");
    Check(propose.Ok&&workspace.Pending!=null&&
        workspace.Pending.ExperimentId==experiment.Id,
        "a valid proposal waits for the operator");
    Check(workspace.Propose(experiment.Id,liveRevision,null).Ok==false,
        "a second proposal is refused while one is pending");
    Check(workspace.Session.Layout.Sheets[0].Placements[1].OriginY==5,
        "the live layout still has original coordinates while pending");
    var rejected=workspace.Session.Layout;
    workspace.RejectPending("не нравится");
    Check(workspace.Pending==null&&ReferenceEquals(workspace.Session.Layout,rejected)&&
        !workspace.Experiments.Any(e=>e.Id==experiment.Id),
        "rejecting keeps the layout and drops the experiment");
    var rejectRecord=workspace.Session.Journal[^1];
    Check(rejectRecord.Kind=="experiment-reject"&&!rejectRecord.Accepted,
        "a rejected proposal is journaled");
    var experiment2=workspace.CreateExperiment();
    Check(experiment2.Move(new[]{moving},0,10).Ok,"a fresh experiment accepts a move");
    var applyRevision=workspace.Session.RevisionId;
    Check(workspace.Propose(experiment2.Id,applyRevision,"теснее").Ok,
        "a second proposal is accepted by the operator flow");
    var applied=workspace.ApplyPending();
    Check(applied.Ok&&workspace.Session.Layout.Sheets[0].Placements[1].OriginY==15,
        "applying moves the live layout");
    Check(workspace.Pending==null,"applying clears the pending proposal");
    var applyRecord=workspace.Session.Journal[^1];
    Check(applyRecord.Kind=="experiment-apply"&&applyRecord.Accepted&&
        applyRecord.PlacementIds.Contains(moving),
        "applying is journaled with the changed placement ids");
    Check(!workspace.Experiments.Any(e=>e.Id==experiment2.Id),
        "the applied experiment copy is discarded");
    Check(!LayoutSafety.ValidateAll(workspace.Session.Layout,out _)==false,
        "the applied layout remains export-safe");
    // Stale apply: the operator changed the layout after the proposal arrived.
    var experiment3=workspace.CreateExperiment();
    Check(experiment3.Move(new[]{moving},5,5).Ok,"third experiment moves");
    Check(workspace.Propose(experiment3.Id,workspace.Session.RevisionId,null).Ok,
        "third proposal is pending");
    workspace.Session.Move(0,new[]{0},3,3);
    var staleApply=workspace.ApplyPending();
    Check(!staleApply.Ok&&workspace.Pending==null,
        "an apply after an operator edit is refused as stale");
    Check(workspace.Session.Layout.Sheets[0].Placements[1].OriginY==15&&
        workspace.Session.Layout.Sheets[0].Placements[0].OriginX==8,
        "the stale apply changed nothing except the operator's own edit");
    var staleRecord=workspace.Session.Journal[^1];
    Check(staleRecord.Kind=="experiment-stale",
        "a stale apply is journaled without changes");
    Check(LayoutSession.ComputeRevision(workspace.Session.Parts,
        workspace.Session.Layout)==workspace.Session.RevisionId,
        "revision computation is stable for an arbitrary state");

    // Mirror permission commands: part metadata is journaled, placements keep
    // their ids and the revision changes.
    var permRevision=workspace.Session.RevisionId;
    var trackedIds=workspace.Session.Layout!.Sheets[0].Placements
        .Where(p=>ReferenceEquals(p.Part,workspace.Session.Parts[0]))
        .Select(p=>p.Id).ToArray();
    int movedByPermission=workspace.Session.SetMirrorPermission(0,true);
    Check(workspace.Session.Parts[0].AllowAutoMirror,
        "mirror permission is stored on the part");
    Check(workspace.Session.RevisionId!=permRevision,
        "mirror permission changes the revision");
    Check(workspace.Session.Layout.Sheets[0].Placements
        .Where(p=>ReferenceEquals(p.Part,workspace.Session.Parts[0]))
        .Select(p=>p.Id).SequenceEqual(trackedIds),
        "mirror permission keeps placement ids");
    var permRecord=workspace.Session.Journal[^1];
    Check(permRecord.Kind=="mirror-permission"&&permRecord.Accepted,
        "mirror permission is journaled");
    Check(workspace.Session.SetMirrorPermission(0,true)==0,
        "setting the same permission again is a no-op");
    Check(workspace.Session.SetMirrorPermissionAll(true)==sessionParts.Count-1,
        "bulk permission applies to the remaining parts");
    Check(workspace.Session.Parts.All(p=>p.AllowAutoMirror),
        "bulk permission covers every part");
    Check(workspace.Session.SetMirrorPermissionAll(true)==0,
        "a repeated bulk permission is a no-op");
    workspace.Session.SetMirrorPermissionAll(false);
    Check(workspace.Session.Parts.All(p=>!p.AllowAutoMirror),
        "bulk permission can be revoked");

    // Reserved right strip: the search runs in the truncated sheet, the final
    // layout carries the real sheet size and the strip stays clean.
    var stripParts=new List<PartDefinition>{rectangle with{Quantity=2}};
    var stripMaps=new List<Dictionary<string,LayerOperation>>{
        new(StringComparer.OrdinalIgnoreCase){["CUT"]=LayerOperation.Cut}};
    var stripOutcome=IrregularNestingOptimizer.Optimize(stripParts,
        new NestingOptions(300,200,8,10),
        new IrregularNestingSettings(Trials:2,RotationStepDegrees:90,
            MaxCandidatesPerPlacement:60,TimeLimitSeconds:5,ReserveRightMm:100));
    Check(stripOutcome.Layout.Options.SheetWidthMm==300,
        "strip result carries the real sheet width");
    var stripLayout=stripOutcome.Layout;
    Check(stripLayout.TotalCount==2,"strip run places every part");
    Check(stripLayout.Sheets[0].Placements.All(p=>
            PlacementGeometry.PlacedCutBounds(p).MaxX<=300-10-100+1e-6),
        "reserved strip stays empty");
    Check(LayoutSafety.ValidateAll(stripLayout,out _),"strip result passes the export gate");

    // Cross-sheet contour merge: the second sheet's part is pulled into a
    // verified spot on the first sheet; ids and quantities survive.
    var lShape=Polygon("Lstrip",
        new[]{(0d,0d),(200d,0d),(200d,60d),(180d,60d),(180d,20d),(0d,20d)});
    var lMorph=MacroNestingEngine.Classify(lShape);
    Check(lMorph.Kind==PartMorphology.LShape,"macro morphology detects LShape");
    var mergeTwo=new NestingResult{Options=new NestingOptions(300,200,8,10)};
    var mergeSheet0=new NestingSheet{Index=0};mergeTwo.Sheets.Add(mergeSheet0);
    var mergeSheet1=new NestingSheet{Index=1};mergeTwo.Sheets.Add(mergeSheet1);
    mergeSheet0.Placements.Add(new NestingPlacement(lShape,1,10,10,0));
    mergeSheet1.Placements.Add(new NestingPlacement(lShape,1,10,10,0));
    var mergeOutcome=ContourPocketRefiner.TryMergeToFirstSheet(mergeTwo,
        TimeSpan.FromSeconds(10));
    Check(mergeOutcome.MergedToOne&&mergeOutcome.Merged==1,
        "cross-sheet merge places the donor on the first sheet");
    Check(mergeOutcome.Layout.Sheets.Count==1&&
          mergeOutcome.Layout.TotalCount==2&&
          LayoutSafety.ValidateAll(mergeOutcome.Layout,out _),
        "merged layout is one valid sheet with both parts");
    Check(mergeOutcome.Layout.Sheets[0].Placements.All(p=>p.SheetIndex==0),
        "merged placements carry sheet index 0");
    var rotatedSingle=new NestingResult{Options=new NestingOptions(240,240,5,5)};
    var rs=new NestingSheet{Index=0};rotatedSingle.Sheets.Add(rs);
    rs.Placements.Add(new NestingPlacement(rectangle,1,70,70,0,37));
    var roundtripPath=Path.Combine(dir,"rotated.dxf");
    DxfSheetWriter.Export(rotatedSingle,0,roundtripPath);
    var roundtrip=DxfParser.Read(roundtripPath);
    Check(DxfContourValidator.Validate(roundtrip).CanExport,"arbitrary rotation DXF roundtrips with closed cutting contours");
    var expected=PlacementGeometry.OnSheet(rs.Placements[0]).Where(e=>e.Layer=="CUT").ToArray();
    Check(roundtrip.Elements.Count==expected.Length &&
       Math.Abs(roundtrip.Elements.Sum(e=>e.Kind==ElementKind.Line?Math.Sqrt(Math.Pow(e.X2-e.X,2)+Math.Pow(e.Y2-e.Y,2)):0)-320)<1e-5,
       "rotated DXF preserves original line dimensions");
    var halfCircleGeometry=new DxfDrawing();
    halfCircleGeometry.Elements.Add(new DxfElement(ElementKind.Arc,"CUT",0,0,Radius:50,StartDegrees:0,SweepDegrees:180));
    halfCircleGeometry.Elements.Add(new DxfElement(ElementKind.Line,"CUT",-50,0,50,0));
    var halfCirclePart=new PartDefinition("memory://half-circle","half circle",halfCircleGeometry,
        GeometryBounds.Of(halfCircleGeometry.Elements));
    var arcNesting=new NestingResult{Options=new NestingOptions(240,240,5,5)};
    var arcSheet=new NestingSheet{Index=0};arcNesting.Sheets.Add(arcSheet);
    arcSheet.Placements.Add(new NestingPlacement(halfCirclePart,1,75,75,0,27));
    var arcPath=Path.Combine(dir,"rotated-arc.dxf");
    DxfSheetWriter.Export(arcNesting,0,arcPath);
    var arcRoundtrip=DxfParser.Read(arcPath);
    var gotArc=arcRoundtrip.Elements.Single(e=>e.Kind==ElementKind.Arc);
    Check(Math.Abs(gotArc.Radius-50)<1e-9 && Math.Abs(gotArc.StartDegrees-27)<1e-9 &&
          Math.Abs(gotArc.SweepDegrees-180)<1e-9,"rotated DXF stores exact circular ARC, not segmented approximation");
    var annulusDrawing=new DxfDrawing();
    annulusDrawing.Elements.Add(new DxfElement(ElementKind.Circle,"CUT",50,50,Radius:50));
    annulusDrawing.Elements.Add(new DxfElement(ElementKind.Circle,"CUT",50,50,Radius:30));
    var annulus=new PartDefinition("memory://ring","ring",annulusDrawing,
        GeometryBounds.Of(annulusDrawing.Elements));
    var annulusResult=new NestingResult{Options=new NestingOptions(160,160,5,5)};
    var annulusSheet=new NestingSheet{Index=0};annulusResult.Sheets.Add(annulusSheet);
    annulusSheet.Placements.Add(new NestingPlacement(annulus,1,5,5,0));
    annulusSheet.Placements.Add(new NestingPlacement(small,1,45,45,0));
    Check(LayoutSafety.ValidateAll(annulusResult,out _),"small rectangle can nest safely inside a circular hole");
    annulusSheet.Placements[1]=annulusSheet.Placements[1] with {OriginX=70};
    Check(!LayoutSafety.ValidateAll(annulusResult,out _),"rectangle crossing circular hole edge is rejected");
    // Multi-selection and atomic group operations.
    var g0=Polygon("g0",new[]{(0d,0d),(60d,0d),(60d,40d),(0d,40d)});
    var g1=Polygon("g1",new[]{(0d,0d),(40d,0d),(40d,40d),(0d,40d)});
    var g2=Polygon("g2",new[]{(0d,0d),(50d,0d),(50d,40d),(0d,40d)});
    var groups=new NestingResult{Options=new NestingOptions(600,400,10,10)};
    var groupSheet=new NestingSheet{Index=0};groups.Sheets.Add(groupSheet);
    groupSheet.Placements.Add(new NestingPlacement(g0,1,100,100,0));
    groupSheet.Placements.Add(new NestingPlacement(g1,1,240,115,0));
    groupSheet.Placements.Add(new NestingPlacement(g2,1,430,125,0));
    Check(LayoutSafety.ValidateAll(groups,out _),"three initial parts valid");
    Check(LayoutSelection.Window(groupSheet.Placements[0],new Bounds2D(90,90,170,150)),
        "left-to-right window contains whole part");
    Check(!LayoutSelection.Window(groupSheet.Placements[0],new Bounds2D(145,110,180,130)) &&
          LayoutSelection.Crosses(groupSheet.Placements[0],new Bounds2D(145,110,180,130)),
        "right-to-left crossing selects partially caught part");
    Check(LayoutSelection.Hit(groupSheet.Placements[0],110,110,0.1) &&
          !LayoutSelection.Hit(groupSheet.Placements[0],190,140,0.1),
        "clicking actual material selects only target");
    Check(!LayoutSelection.Hit(hs.Placements[0],50,50,0.1),
        "clicking hole does not select outer part");
    var groupBefore=groupSheet.Placements.ToArray();
    Check(LayoutGroupCommands.Translate(groups,0,new[]{0,1},0,35,out _,out var shiftUndo),
        "group translate commits two parts together");
    Check(Math.Abs(groupSheet.Placements[0].OriginY-135)<1e-8 &&
          Math.Abs(groupSheet.Placements[1].OriginY-150)<1e-8 &&
          groupSheet.Placements[2].OriginY==125,"unselected third part unchanged");
    LayoutGroupCommands.Restore(groups,0,shiftUndo);
    Check(groupSheet.Placements.SequenceEqual(groupBefore),"one undo restores entire translated group");
    Check(!LayoutGroupCommands.Translate(groups,0,new[]{0,1},-150,0,out _,out _),
        "group move outside sheet rejected");
    Check(groupSheet.Placements.SequenceEqual(groupBefore),"rejected group move is atomic");
    Check(LayoutGroupCommands.Align(groups,0,new[]{0,1},0,LayoutAlignment.Bottom,out _,out var alignUndo),
        "alignment uses first member as an anchor");
    Check(Math.Abs(groupSheet.Placements[1].OriginY-100)<1e-8,"bottom edges match anchor");
    LayoutGroupCommands.Restore(groups,0,alignUndo);
    Check(!LayoutGroupCommands.Align(groups,0,new[]{0,1},0,LayoutAlignment.Left,out _,out _),
        "alignment that overlaps parts is rejected");
    Check(groupSheet.Placements.SequenceEqual(groupBefore),"failed alignment leaves every part unchanged");
    Check(LayoutGroupCommands.Distribute(groups,0,new[]{0,1,2},LayoutDistribution.Horizontal,out _,out var distributeUndo),
        "distribute three parts with equal edge-to-edge spacing");
    var g01=PlacementGeometry.PlacedCutBounds(groupSheet.Placements[0]);
    var g11=PlacementGeometry.PlacedCutBounds(groupSheet.Placements[1]);
    var g21=PlacementGeometry.PlacedCutBounds(groupSheet.Placements[2]);
    Check(Math.Abs((g11.MinX-g01.MaxX)-(g21.MinX-g11.MaxX))<1e-8,
        "horizontal distribution gives exactly equal intervals");
    LayoutGroupCommands.Restore(groups,0,distributeUndo);
    Check(!LayoutGroupCommands.Distribute(groups,0,new[]{0,1},LayoutDistribution.Vertical,out _,out _),
        "distribution requires at least three objects");
    // Rotating group around its collective center: non-selected parts unaffected.
    Check(LayoutGroupCommands.Rotate(groups,0,new[]{0,1},90,true,out _,out var rotateUndo),
        "multiple selected parts rotate around shared center");
    Check(groupSheet.Placements[0].RotationDegrees==90&&groupSheet.Placements[1].RotationDegrees==90 &&
          groupSheet.Placements[2].RotationDegrees==0,"rotated members retain correct independent angles");
    Check(LayoutSafety.ValidateAll(groups,out _),"group rotation preserves nesting safety");
    var groupExportPath=Path.Combine(dir,"group-rotated.dxf");
    DxfSheetWriter.Export(groups,0,groupExportPath);
    var groupOutput=DxfParser.Read(groupExportPath);
    Check(groupOutput.Elements.Count==12 && DxfContourValidator.Validate(groupOutput).CanExport,
        "group-rotated drawing exports with all precise cutting contours");
    Check(!LayoutSelection.Crosses(annulusSheet.Placements[0],new Bounds2D(50,50,60,60)),
        "crossing selection inside a real circular hole does not select its containing part");
    LayoutGroupCommands.Restore(groups,0,rotateUndo);
    Check(groupSheet.Placements.SequenceEqual(groupBefore),"group rotation undo restores original placements");
    var persistedPart=DxfImport.Read(path,1);
    var persisted=new NestingResult{Options=new NestingOptions(350,300,8,12)};
    var persistedSheet=new NestingSheet{Index=0};
    persisted.Sheets.Add(persistedSheet);
    persistedSheet.Placements.Add(new NestingPlacement(persistedPart,1,120,115,0,37));
    var persistedPath=Path.Combine(dir,"manual-layout.cnest");
    NestingProjectStore.Save(persistedPath,new[]{persistedPart},
        new[]{new Dictionary<string,LayerOperation>{{"CUT",LayerOperation.Cut}}},persisted);
    var loadedProject=NestingProjectStore.Load(persistedPath);
    var restored=loadedProject.Layout.Sheets[0].Placements.Single();
    Check(loadedProject.Parts.Count==1&&loadedProject.LayerMaps.Count==1,
        "project stores sources and their layer operations");
    Check(Math.Abs(restored.OriginX-120)<1e-8 &&
          Math.Abs(restored.OriginY-115)<1e-8 &&
          Math.Abs(restored.RotationDegrees-37)<1e-8,
        "project reopens exact manual coordinates and arbitrary rotation");
    Check(LayoutSafety.ValidateAll(loadedProject.Layout,out _),
        "loaded project stays safely exportable");
    // Draft layout is intentionally invalid yet can roundtrip as a project.
    var draftPart=DxfImport.Read(path,2);
    var draftLayout=new NestingResult{Options=new NestingOptions(250,160,8,5)};
    var draftSheet=new NestingSheet{Index=0};draftLayout.Sheets.Add(draftSheet);
    draftSheet.Placements.Add(new NestingPlacement(draftPart,1,5,5,0));
    draftSheet.Placements.Add(new NestingPlacement(draftPart,2,30,5,0));
    Check(!LayoutSafety.ValidateAll(draftLayout,out _),
        "overlapping temporary placements classified as invalid drafts");
    var draftPath=Path.Combine(dir,"overlapping-draft.cnest");
    NestingProjectStore.Save(draftPath,new[]{draftPart},
        new[]{new Dictionary<string,LayerOperation>{{"CUT",LayerOperation.Cut}}},
        draftLayout,allowDraft:true);
    var draftReload=NestingProjectStore.Load(draftPath);
    Check(draftReload.Layout.TotalCount==2 &&
        !LayoutSafety.ValidateAll(draftReload.Layout,out _),
        "overlapping draft saved and reopened with exact placement count");
    try{NestingProjectStore.Save(Path.Combine(dir,"unsafe-fail.cnest"),new[]{draftPart},
        new[]{new Dictionary<string,LayerOperation>{{"CUT",LayerOperation.Cut}}},draftLayout);
        throw new Exception("Unsafe production project was accepted");}
    catch(InvalidDataException){Check(true,"production project save rejects invalid geometry");}
    var unsafeOutput=Path.Combine(dir,"unsafe-cut.dxf");
    try{DxfSheetWriter.Export(draftLayout,0,unsafeOutput);throw new Exception("Unsafe DXF exported");}
    catch(InvalidDataException){Check(!File.Exists(unsafeOutput),"draft overlap cannot be exported as production DXF");}
    var mirroredDraft=new NestingResult{Options=new NestingOptions(250,160,8,5)};
    var mirrorSheet=new NestingSheet{Index=0};mirroredDraft.Sheets.Add(mirrorSheet);
    var asymmetric=Polygon("uneven",new[]{(0d,0d),(90d,0d),(90d,20d),
        (30d,20d),(30d,55d),(0d,55d)});
    mirrorSheet.Placements.Add(new NestingPlacement(asymmetric,1,55,40,0,18));
    Check(LayoutGroupCommands.Mirror(mirroredDraft,0,new[]{0},false,out _,out var mirrorUndo),
        "single selected part can be mirrored with center preserved");
    Check(mirrorSheet.Placements[0].Mirrored,"reflection flag retained in placement");
    var beforeMirror=PlacementGeometry.OnSheet(mirrorUndo[0].Before).ToArray();
    var mirroredNow=PlacementGeometry.OnSheet(mirrorSheet.Placements[0]).ToArray();
    Check(mirroredNow.Length==beforeMirror.Length,"mirror preserves number of exact primitives");
    Check(LayoutGroupCommands.Mirror(mirroredDraft,0,new[]{0},false,out _,out _),
        "second reflection is reversible");
    var afterDouble=PlacementGeometry.OnSheet(mirrorSheet.Placements[0]).ToArray();
    Check(afterDouble.Zip(beforeMirror).All(p=>Math.Abs(p.First.X-p.Second.X)<1e-6 &&
        Math.Abs(p.First.Y-p.Second.Y)<1e-6),
        "two reflections restore original sheet coordinates");
    var arcMirrorPlacement=new NestingPlacement(halfCirclePart,1,75,75,0,27,true);
    var mirroredArc=PlacementGeometry.OnSheet(arcMirrorPlacement).Single(e=>e.Kind==ElementKind.Arc);
    Check(mirroredArc.SweepDegrees==-180 && mirroredArc.Radius==50,
        "mirroring reverses ARC winding without changing exact radius");
    var arcMirrorLayout=new NestingResult{Options=new NestingOptions(240,240,8,5)};
    var arcMirrorSheet=new NestingSheet{Index=0};arcMirrorLayout.Sheets.Add(arcMirrorSheet);
    arcMirrorSheet.Placements.Add(arcMirrorPlacement);
    var arcMirrorDxf=Path.Combine(dir,"mirrored-arc.dxf");
    DxfSheetWriter.Export(arcMirrorLayout,0,arcMirrorDxf);
    Check(DxfContourValidator.Validate(DxfParser.Read(arcMirrorDxf)).CanExport,
        "mirrored analytic arc DXF passes roundtrip contour verification");    File.AppendAllText(path,"changed\n");
    try{NestingProjectStore.Load(persistedPath);throw new Exception("source mutation accepted");}
    catch(InvalidDataException){Check(true,"project rejects silently changed source DXF");}
    // Real irregular nesting must beat rectangular shelves on an L-shaped cutout.
    var nestingL=Polygon("notched-L",new[]{(0d,0d),(100d,0d),(100d,20d),
        (20d,20d),(20d,100d),(0d,100d)});
    var nestingBlock=Polygon("inner-block",new[]{(0d,0d),(60d,0d),
        (60d,60d),(0d,60d)});
    var tightSheet=new NestingOptions(120,120,5,5);
    var rectBaseline=ShelfNesting.Place(new[]{nestingL,nestingBlock},tightSheet);
    Check(rectBaseline.Sheets.Count==2,"bounding-box shelf requires two sheets for complementary polygons");
    var irregular=IrregularNestingOptimizer.Optimize(new[]{nestingL,nestingBlock},tightSheet,
        new IrregularNestingSettings(Trials:3,RotationStepDegrees:90,
            MaxCandidatesPerPlacement:280,TimeLimitSeconds:20));
    Check(irregular.Layout.Sheets.Count==1,"NFP search nests complementary parts on one sheet");
    Check(LayoutSafety.ValidateAll(irregular.Layout,out _),"NFP result independently satisfies cutting gap");
    Check(irregular.UtilizationPercent>25,"NFP result reports valid material utilization");
    var nestedDxf=Path.Combine(dir,"real-nesting.dxf");
    DxfSheetWriter.Export(irregular.Layout,0,nestedDxf);
    Check(DxfContourValidator.Validate(DxfParser.Read(nestedDxf)).CanExport,
        "irregular NFP layout exports exact manufacturable cut contours");
    var polygonRing=NestingPolygonGeometry.Build(annulus,0);
    double expectedRingArea=Math.PI*(50*50-30*30);
    Check(Math.Abs(polygonRing.MaterialAreaMm2-expectedRingArea)/expectedRingArea<0.003,
        "polygonized circular holes are deducted from real material area");
    var polygonSemicircle=NestingPolygonGeometry.Build(halfCirclePart,31);
    Check(Math.Abs(polygonSemicircle.MaterialAreaMm2-Math.PI*50*50/2)/(Math.PI*50*50/2)<0.005,
        "arc-based geometry remains area-accurate after arbitrary rotation");
    var mixedMaterial=new[]{nestingL, nestingBlock with{Material="Сталь 09Г2С",ThicknessMm=3}};
    try
    {
        IrregularNestingOptimizer.Optimize(mixedMaterial,tightSheet);
        throw new Exception("Mixed materials accepted");
    }
    catch(InvalidOperationException){Check(true,"optimizer blocks unsafe mixing of materials");}
    using(var canceled=new CancellationTokenSource())
    {
        canceled.Cancel();
        try
        {
            IrregularNestingOptimizer.Optimize(new[]{nestingL},tightSheet,
                cancellationToken:canceled.Token);
            throw new Exception("cancellation ignored");
        }
        catch(OperationCanceledException){Check(true,"optimizer honors cancellation");}
    }
    var holePackingOptions=new NestingOptions(115,115,5,5);
    var holeShelf=ShelfNesting.Place(new[]{annulus,small},holePackingOptions);
    Check(holeShelf.Sheets.Count==2,"shelf cannot place small part in annulus hole");
    var holeNfp=IrregularNestingOptimizer.Optimize(new[]{annulus,small},
        holePackingOptions,new IrregularNestingSettings(Trials:3,RotationStepDegrees:90,
            MaxCandidatesPerPlacement:240,TimeLimitSeconds:15));
    Check(holeNfp.Layout.Sheets.Count==1,
        "geometric NFP search uses circular interior hole for another part");
    Check(LayoutSafety.ValidateAll(holeNfp.Layout,out _),
        "hole nesting satisfies actual edge clearance after independent review");
    var angle45=IrregularNestingOptimizer.Optimize(new[]{nestingL,nestingBlock},tightSheet,
        new IrregularNestingSettings(Trials:2,RotationStepDegrees:45,
            MaxCandidatesPerPlacement:180,TimeLimitSeconds:15));
    Check(LayoutSafety.ValidateAll(angle45.Layout,out _),
        "eight-direction 45-degree search produces verified geometry");
    var angle15=IrregularNestingOptimizer.Optimize(new[]{nestingL,nestingBlock},tightSheet,
        new IrregularNestingSettings(Trials:1,RotationStepDegrees:15,
            MaxCandidatesPerPlacement:160,TimeLimitSeconds:15));
    Check(LayoutSafety.ValidateAll(angle15.Layout,out _),
        "fine 15-degree rotation search returns safe placement");
    // Global ordering and large-neighborhood reconstruction must preserve a
    // complete valid stock layout even if a mutation cannot improve it.
    var globalParts=new[]{nestingL,nestingBlock};
    var globalInitial=FastRectanglePacker.Pack(globalParts,tightSheet,attempts:15);
    var startQuality=NestingQuality.Measure(globalInitial);
    var globalRefined=GlobalNestingSearch.Refine(globalParts,tightSheet,globalInitial,
        TimeSpan.FromSeconds(2),seed:93421);
    Check(globalRefined.Layout.TotalCount==2 &&
          LayoutSafety.ValidateAll(globalRefined.Layout,out _),
        "global search preserves all quantities and independent clearance checks");
    Check(globalRefined.Quality.Objective<=startQuality.Objective+1e-6,
        "global GA/large-neighborhood search never degrades a valid starting layout");
    Check(globalRefined.Evaluated>0,
        "global search actually evaluates multiple permutations");
    using(var canceledGlobal=new CancellationTokenSource())
    {
        canceledGlobal.Cancel();
        try
        {
            GlobalNestingSearch.Refine(globalParts,tightSheet,globalInitial,
                TimeSpan.FromSeconds(1),cancellationToken:canceledGlobal.Token);
            throw new Exception("Canceled genetic search continued");
        }
        catch(OperationCanceledException)
        {Check(true,"global search respects cancellation before evaluation");}
    }
    var instant=GlobalNestingSearch.Refine(globalParts,tightSheet,globalInitial,TimeSpan.Zero);
    Check(instant.Evaluated==0 && ReferenceEquals(instant.Layout,globalInitial),
        "zero search budget safely leaves the incumbent untouched");
    var copiedA=Polygon("copy-A",new[]{(0d,0d),(25d,0d),(25d,30d),(0d,30d)});
    var copiedB=copiedA with {Quantity=1};
    Check(!ReferenceEquals(copiedA,copiedB) && copiedA==copiedB,
        "duplicated source records can be equal by value but distinct by identity");
    var clonedSources=new[]{copiedA,copiedB};
    var cloneSheet=new NestingOptions(110,95,5,4);
    var cloneSeed=FastRectanglePacker.Pack(clonedSources,cloneSheet,attempts:16);
    var cloneRefined=GlobalNestingSearch.Refine(clonedSources,cloneSheet,cloneSeed,
        TimeSpan.FromMilliseconds(200),seed:15110);
    Check(cloneRefined.Layout.TotalCount==2 &&
          cloneRefined.Layout.Sheets.SelectMany(sh=>sh.Placements)
              .Count(pl=>ReferenceEquals(pl.Part,copiedA))==1 &&
          cloneRefined.Layout.Sheets.SelectMany(sh=>sh.Placements)
              .Count(pl=>ReferenceEquals(pl.Part,copiedB))==1,
        "global GA preserves separate copied instances even with identical source records");
    Check(LayoutSafety.ValidateAll(cloneRefined.Layout,out _),
        "GA copied instances obey exact sheet and collision validation");
    var safeMirrorPart=halfCirclePart with{AllowAutoMirror=true};
    var originalPoly=NestingPolygonGeometry.Build(safeMirrorPart,31,false);
    var mirroredPoly=NestingPolygonGeometry.Build(safeMirrorPart,31,true);
    Check(mirroredPoly.Mirrored &&
          Math.Abs(mirroredPoly.MaterialAreaMm2-originalPoly.MaterialAreaMm2)<0.001,
        "optional mirrored NFP polygon preserves physical material area");
    var flaggedInput=Path.Combine(dir,"mirror-permission-source.dxf");
    File.WriteAllText(flaggedInput,string.Join("\r\n",pairs.SelectMany(x=>new[]{x.Item1.ToString(),x.Item2}))+"\r\n");
    var flaggedPersisted=DxfImport.Read(flaggedInput,1) with{AllowAutoMirror=true};
    var flaggedLayout=new NestingResult{Options=new NestingOptions(260,260,8,10)};
    var flaggedSheet=new NestingSheet{Index=0};flaggedLayout.Sheets.Add(flaggedSheet);
    flaggedSheet.Placements.Add(new NestingPlacement(flaggedPersisted,1,100,100,0,31,true));
    var flaggedProject=Path.Combine(dir,"mirror-permission.cnest");
    NestingProjectStore.Save(flaggedProject,new[]{flaggedPersisted},
        new[]{new Dictionary<string,LayerOperation>{{"CUT",LayerOperation.Cut}}},
        flaggedLayout);
    var flaggedLoaded=NestingProjectStore.Load(flaggedProject);
    Check(flaggedLoaded.Parts[0].AllowAutoMirror &&
          flaggedLoaded.Layout.Sheets[0].Placements[0].Mirrored,
        "per-part mirror permissions and existing reflection survive project roundtrip");
    Check(irregular.Layout.Sheets.SelectMany(sh=>sh.Placements).All(pl=>!pl.Mirrored),
        "unapproved parts never mirror during automatic optimization");
    // Permanent contour conflict highlighting: BOTH participants and only
    // those participants must be marked after mouse release or deselection.
    var colorLayout=new NestingResult{Options=new NestingOptions(240,170,8,5)};
    var colorSheet=new NestingSheet{Index=0};colorLayout.Sheets.Add(colorSheet);
    colorSheet.Placements.Add(new NestingPlacement(g1,1,20,20,0));
    colorSheet.Placements.Add(new NestingPlacement(g2,1,55,20,0));
    colorSheet.Placements.Add(new NestingPlacement(g0,1,150,95,0));
    var colorIssue=LayoutSafety.InspectIssues(colorLayout,0);
    Check(colorIssue.Conflicting.SetEquals(new[]{0,1}) && colorIssue.ConflictingPairs==1,
        "contour collision marks both conflicting parts but not distant third part");
    colorSheet.Placements[1]=colorSheet.Placements[1] with{OriginX=65};
    colorIssue=LayoutSafety.InspectIssues(colorLayout,0);
    Check(colorIssue.Conflicting.SetEquals(new[]{0,1}),
        "near-but-not-overlapping outlines both turn orange when gap is too small");
    colorSheet.Placements[1]=colorSheet.Placements[1] with{OriginX=68};
    colorIssue=LayoutSafety.InspectIssues(colorLayout,0);
    Check(colorIssue.Conflicting.Count==0 &&
          LayoutSafety.ValidateAll(colorLayout,out _),
        "exact required 8 mm gap is not falsely orange-highlighted");
    colorSheet.Placements[1]=colorSheet.Placements[1] with{OriginX=76};
    colorIssue=LayoutSafety.InspectIssues(colorLayout,0);
    Check(colorIssue.Conflicting.Count==0 && colorIssue.Unverifiable.Count==0,
        "all conflict highlights clear after restoring the minimum clearance");
    colorSheet.Placements[0]=colorSheet.Placements[0] with{OriginX=-1};
    colorIssue=LayoutSafety.InspectIssues(colorLayout,0);
    Check(colorIssue.OutsideSheet.SetEquals(new[]{0}) &&
          colorIssue.Conflicting.Count==0,
        "out-of-sheet problem does not create fake two-part intersection");
    var holeIssue=LayoutSafety.InspectIssues(annulusResult,0);
    Check(holeIssue.Conflicting.Count==2,
        "real overlap around circular cutout classifies both parts");
    annulusSheet.Placements[1]=annulusSheet.Placements[1] with{OriginX=45};
    Check(LayoutSafety.InspectIssues(annulusResult,0).Conflicting.Count==0,
        "valid nesting INSIDE a circular hole is not highlighted as an overlap");

    var alnsSeed=FastRectanglePacker.Pack(
        new[]{nestingL,nestingBlock,g0,g1,g2},
        new NestingOptions(450,280,8,5),attempts:25);
    var alnsInput=new[]{nestingL,nestingBlock,g0,g1,g2};
    var initialQuality=NestingQuality.Measure(alnsSeed);
    var adaptive=AdaptiveAlnsSearch.Refine(alnsInput,alnsSeed.Options,alnsSeed,
        TimeSpan.FromMilliseconds(600),randomSeed:89123,adaptationSegment:3);
    Check(adaptive.Iterations>2 && adaptive.DestroyOperators.Sum(o=>o.Used)>2,
        "ALNS executes multiple destroy operations on actual placements");
    Check(adaptive.RepairOperators.Sum(o=>o.Used)==adaptive.Iterations,
        "ALNS accounts for every selected repair operator");
    Check(adaptive.DestroyOperators.Any(o=>Math.Abs(o.Weight-1)>1e-6) &&
          adaptive.RepairOperators.Any(o=>Math.Abs(o.Weight-1)>1e-6),
        "ALNS adapts destroy AND repair selection weights from observed outcomes");
    Check(adaptive.Layout.TotalCount==alnsSeed.TotalCount &&
          LayoutSafety.ValidateAll(adaptive.Layout,out _),
        "ALNS preserves every part and returns a verified geometry");
    Check(adaptive.Quality.Objective<=initialQuality.Objective+1e-6,
        "adaptive search cannot replace the protected best with a worse layout");
    using(var stopAlns=new CancellationTokenSource())
    {
        stopAlns.Cancel();
        try
        {
            AdaptiveAlnsSearch.Refine(alnsInput,alnsSeed.Options,alnsSeed,
                TimeSpan.FromSeconds(2),cancellationToken:stopAlns.Token);
            throw new Exception("Cancelled ALNS kept running");
        }
        catch(OperationCanceledException){Check(true,"ALNS cancellation is enforced");}
    }
    Check(AdaptiveAlnsSearch.AnnealingAccept(100,110,1000,.5) &&
          !AdaptiveAlnsSearch.AnnealingAccept(100,110,.01,.5),
        "Metropolis acceptance allows temporary worsening at high temperature only");
    Check(AdaptiveAlnsSearch.AnnealingAccept(100,90,.001,.999),
        "improving configurations are always accepted by the annealing gate");

    var sparseStock=new NestingOptions(700,340,8,10);
    var sparse=new NestingResult{Options=sparseStock};
    var sparseSheet=new NestingSheet{Index=0};sparse.Sheets.Add(sparseSheet);
    sparseSheet.Placements.Add(new NestingPlacement(g0,1,220,30,0));
    sparseSheet.Placements.Add(new NestingPlacement(g1,1,380,35,0));
    sparseSheet.Placements.Add(new NestingPlacement(g2,1,540,40,0));
    Check(LayoutSafety.ValidateAll(sparse,out _),
        "deliberately inefficient starting placement remains geometrically safe");
    var sparseBefore=NestingQuality.Measure(sparse);
    var sparseBest=AdaptiveAlnsSearch.Refine(new[]{g0,g1,g2},
        sparseStock,sparse,TimeSpan.FromMilliseconds(1000),
        randomSeed:21333,adaptationSegment:4);
    Check(sparseBest.Improvements>0 &&
          sparseBest.Quality.Objective<sparseBefore.Objective,
        "adaptive destroy/repair improves a deliberately sparse valid layout");
    Check(LayoutSafety.ValidateAll(sparseBest.Layout,out _) &&
          sparseBest.Layout.TotalCount==3,
        "improved ALNS layout keeps every component on an independently safe sheet");
    // Regression v0.1.8: rotation was always rejected when a selected part
    // already overlapped another part. The UI passes allowDraft=true, which
    // must reach TryTransform (also for align / distribute).
    var draftTurning=new NestingResult{Options=new NestingOptions(280,210,8,5)};
    var draftTurningSheet=new NestingSheet{Index=0};draftTurning.Sheets.Add(draftTurningSheet);
    draftTurningSheet.Placements.Add(new NestingPlacement(rectangle,1,40,35,0));
    draftTurningSheet.Placements.Add(new NestingPlacement(small,1,65,55,0));
    draftTurningSheet.Placements.Add(new NestingPlacement(small,2,200,165,0));
    Check(!LayoutSafety.ValidateAll(draftTurning,out _) &&
          LayoutSafety.InspectIssues(draftTurning,0).Conflicting.SetEquals(new[]{0,1}),
        "rotation regression begins with exactly two intersecting CUT outlines");
    var turnStart=draftTurningSheet.Placements[1];
    Check(!LayoutGroupCommands.Rotate(draftTurning,0,new[]{1},90,false,out _,out _),
        "strict core rotation must still reject draft collisions");
    Check(draftTurningSheet.Placements[1]==turnStart,
        "strictly rejected rotation must restore the previous coordinates");
    Check(LayoutGroupCommands.Rotate(draftTurning,0,new[]{1},90,false,
              out _,out var turnUndo90,allowDraft:true) &&
          draftTurningSheet.Placements[1].RotationDegrees==90,
        "draft mode rotates already-overlapping selected part by 90 degrees");
    Check(LayoutGroupCommands.Rotate(draftTurning,0,new[]{1},15,false,
              out _,out var turnUndo15,allowDraft:true) &&
          Math.Abs(draftTurningSheet.Placements[1].RotationDegrees-105)<1e-7,
        "draft mode allows a second 15-degree turn without clearing overlap");
    Check(LayoutSafety.InspectIssues(draftTurning,0).Conflicting.SetEquals(new[]{0,1}),
        "both conflicting contours remain orange after draft rotation");
    LayoutGroupCommands.Restore(draftTurning,0,turnUndo15);
    LayoutGroupCommands.Restore(draftTurning,0,turnUndo90);
    Check(draftTurningSheet.Placements[1]==turnStart,
        "Undo restores each intermediate draft angle and exact placement");
    Check(LayoutGroupCommands.Align(draftTurning,0,new[]{0,1},0,
        LayoutAlignment.CenterX,out _,out var draftAlignUndo,allowDraft:true),
        "draft alignment allows existing overlap without enforcing export safety");
    LayoutGroupCommands.Restore(draftTurning,0,draftAlignUndo);
    Check(LayoutGroupCommands.Rotate(draftTurning,0,new[]{0,1},90,true,
        out _,out var draftGroupUndo,allowDraft:true) &&
        draftTurningSheet.Placements[0].RotationDegrees==90 &&
        draftTurningSheet.Placements[1].RotationDegrees==90,
        "draft group rotation turns both intersecting parts together");
    LayoutGroupCommands.Restore(draftTurning,0,draftGroupUndo);
    Check(draftTurningSheet.Placements[1]==turnStart &&
          draftTurningSheet.Placements[0].RotationDegrees==0,
        "group Undo atomically restores conflicting placement");
    // The export guard must not inherit allowDraft.
    try
    {
        DxfSheetWriter.Export(draftTurning,0,Path.Combine(dir,"invalid-rotated.dxf"));
        throw new Exception("Draft layout was exported after unrestricted rotation");
    }
    catch(InvalidDataException)
    {
        Check(true,"production DXF still rejects unresolved draft intersections");
    }
    // Real irregular nesting: a rectangle that is nominally too close
    // to a large frame according to bounding boxes can safely be placed
    // inside its true internal CUT opening.
    var openFrame=Polygon("frame-opening",
        new[]{(0d,0d),(420d,0d),(420d,250d),(0d,250d)},
        new[]{(30d,30d),(390d,30d),(390d,220d),(30d,220d)});
    var pocketBar=Polygon("pocket-bar",
        new[]{(0d,0d),(250d,0d),(250d,70d),(0d,70d)});
    var frameLayout=new NestingResult{Options=new NestingOptions(900,320,8,10)};
    var frameSheet=new NestingSheet{Index=0};
    frameLayout.Sheets.Add(frameSheet);
    frameSheet.Placements.Add(new NestingPlacement(openFrame,1,10,10,0));
    frameSheet.Placements.Add(new NestingPlacement(pocketBar,1,580,10,0));
    Check(LayoutSafety.ValidateAll(frameLayout,out _),
        "baseline frame with a separate external part is valid");
    var filled=ContourPocketRefiner.Refine(frameLayout,
        TimeSpan.FromSeconds(1),90);
    var nested=filled.Layout.Sheets[0].Placements[1];
    Check(filled.InsideHoles>0 && nested.OriginX<200 &&
          nested.OriginY>=40+8,
        "contour pocket search places the smaller part inside the exact frame opening");
    Check(filled.AfterScore<filled.BeforeScore &&
          LayoutSafety.ValidateAll(filled.Layout,out _),
        "true hole-in-hole nesting increases reusable edge stock with full clearance");
    Check(frameLayout.Sheets[0].Placements[1].OriginX==580 &&
          filled.Layout.TotalCount==2,
        "pocket refinement does not modify source project or part quantities");
    var frameOutput=Path.Combine(dir,"frame-with-nested-bar.dxf");
    DxfSheetWriter.Export(filled.Layout,0,frameOutput);
    Check(DxfContourValidator.Validate(DxfParser.Read(frameOutput)).CanExport,
        "DXF roundtrip retains exact CUT geometry with a nested inner part");

    var throughMain=IrregularNestingOptimizer.Optimize(
        new[]{openFrame,pocketBar},frameLayout.Options,
        new IrregularNestingSettings(Trials:2,RotationStepDegrees:90,
            MaxCandidatesPerPlacement:160,TimeLimitSeconds:15),
        seedLayout:frameLayout);
    Check(throughMain.Layout.Sheets.Count==1 &&
          NestingQuality.Score(throughMain.Layout)<NestingQuality.Score(frameLayout),
        "main Optimize command now performs pocket nesting after the first feasible sheet");
    Check(LayoutSafety.ValidateAll(throughMain.Layout,out _),
        "integrated pocket pass remains independently geometry-safe");
    var openC=Polygon("C-shaped",
        new[]{(0d,0d),(310d,0d),(310d,35d),(40d,35d),
               (40d,215d),(310d,215d),(310d,250d),(0d,250d)});
    var freeTab=Polygon("C-inner-tab",
        new[]{(0d,0d),(100d,0d),(100d,60d),(0d,60d)});
    var cLayout=new NestingResult{Options=new NestingOptions(700,320,8,10)};
    var cSheet=new NestingSheet{Index=0};
    cLayout.Sheets.Add(cSheet);
    cSheet.Placements.Add(new NestingPlacement(openC,1,10,10,0));
    cSheet.Placements.Add(new NestingPlacement(freeTab,1,520,10,0));
    Check(LayoutSafety.ValidateAll(cLayout,out _),
        "C-shaped part and remote tab begin as separate valid placements");
    var interlocked=ContourPocketRefiner.Refine(cLayout,
        TimeSpan.FromSeconds(2),90);
    Check(interlocked.Moves>0 && interlocked.Layout.Sheets[0].Placements[1].OriginX<260 &&
          LayoutSafety.ValidateAll(interlocked.Layout,out _),
        "contour search interlocks a tab in the open C-shaped recess without intersection");
    var groupSmall=Polygon("two-pocket-tabs",
        new[]{(0d,0d),(75d,0d),(75d,80d),(0d,80d)});
    var groupLarge=Polygon("large-pocket-tab",
        new[]{(0d,0d),(180d,0d),(180d,150d),(0d,150d)});
    var groupStock=new NestingOptions(900,320,8,10);
    var groupBaseline=new NestingResult{Options=groupStock};
    var pocketGroupSheet=new NestingSheet{Index=0};groupBaseline.Sheets.Add(pocketGroupSheet);
    pocketGroupSheet.Placements.Add(new NestingPlacement(openFrame,1,10,10,0));
    pocketGroupSheet.Placements.Add(new NestingPlacement(groupSmall,1,50,50,0));
    pocketGroupSheet.Placements.Add(new NestingPlacement(groupSmall,2,305,140,0));
    pocketGroupSheet.Placements.Add(new NestingPlacement(groupLarge,1,520,50,0));
    Check(LayoutSafety.ValidateAll(groupBaseline,out _),
        "group nesting baseline with diagonally occupied internal aperture is valid");
    var greedyGroupBaseline=ContourPocketRefiner.Refine(groupBaseline,TimeSpan.FromMilliseconds(500));
    Console.WriteLine($"GREEDY group fixture: {greedyGroupBaseline.BeforeScore:0} -> {greedyGroupBaseline.AfterScore:0}");
    var groupResult=ContourGroupSearch.Refine(groupBaseline,
        TimeSpan.FromMilliseconds(2500),randomSeed:4217);
    Check(groupResult.CompletedRepairs>0 && groupResult.Layout.TotalCount==4 &&
          LayoutSafety.ValidateAll(groupResult.Layout,out _),
        "group destroy/repair returns complete safe placements with unchanged quantities");
    Check(groupResult.AfterScore<=groupResult.BeforeScore+1e-6,
        "group contour search always protects the best feasible starting solution");
    var groupMovedLarge=groupResult.Layout.Sheets[0].Placements.Single(x=>
        ReferenceEquals(x.Part,groupLarge));
    Check(groupResult.Improvements>0 && groupMovedLarge.OriginX>=48 &&
          groupMovedLarge.OriginX<=212 &&
          groupMovedLarge.OriginY>=48 && groupMovedLarge.OriginY<=72,
        "group repair moves previously blocked large part into genuine frame opening");
    var tabs=groupResult.Layout.Sheets[0].Placements.Where(x=>
        ReferenceEquals(x.Part,groupSmall)).ToArray();
    Check(tabs.Length==2 &&
          tabs.All(x=>x.OriginX>=48 && x.OriginX<=317) &&
          tabs.Select(x=>x.OriginY).Distinct().Count()==2,
        "both small tabs are rearranged into separate rows beside the large inset");
    using(var cancelGroup=new CancellationTokenSource())
    {
        cancelGroup.Cancel();
        try
        {
            ContourGroupSearch.Refine(groupBaseline,TimeSpan.FromSeconds(1),
                cancellationToken:cancelGroup.Token);
            throw new Exception("Cancelled group search continued");
        }
        catch(OperationCanceledException)
        {Check(true,"group contour search responds to cancellation");}
    }
    foreach(var q in groupResult.Layout.Sheets[0].Placements)
        Console.WriteLine($"GROUP POSITION {q.Part.Name} # {q.Instance} at {q.OriginX:0},{q.OriginY:0} rot={q.RotationDegrees:0}");
    Console.WriteLine($"GROUP fixture: rebuilt={groupResult.CompletedRepairs}, "+
        $"improvements={groupResult.Improvements}, score "+
        $"{groupResult.BeforeScore:0} -> {groupResult.AfterScore:0}");
    // A genuinely group-only exchange: a frame sits to the RIGHT of a
    // rectangular part, and only moving the frame LEFT while shifting the
    // rectangle RIGHT into the frame's opening improves the layout.
    // The old x-only single-part pocket search cannot perform this swap.
    var swapStock=new NestingOptions(1000,330,8,10);
    var swapLayout=new NestingResult{Options=swapStock};
    var swapSheet=new NestingSheet{Index=0};swapLayout.Sheets.Add(swapSheet);
    var swapTiny=Polygon("unrelated-small",
        new[]{(0d,0d),(40d,0d),(40d,20d),(0d,20d)});
    swapSheet.Placements.Add(new NestingPlacement(openFrame,1,500,10,0));
    swapSheet.Placements.Add(new NestingPlacement(groupLarge,1,10,50,0));
    swapSheet.Placements.Add(new NestingPlacement(swapTiny,1,220,280,0));
    Check(LayoutSafety.ValidateAll(swapLayout,out _),
        "swap benchmark begins as a complete valid geometry");
    var swapGreedy=ContourPocketRefiner.Refine(swapLayout,
        TimeSpan.FromMilliseconds(250),90);
    var swapGroup=ContourGroupSearch.Refine(swapLayout,
        TimeSpan.FromMilliseconds(1750),90,randomSeed:4217);
    Check(Math.Abs(swapGreedy.AfterScore-swapGreedy.BeforeScore)<1e-6,
        "old one-way pocket pass cannot solve frame-and-occupant exchange");
    var frameAfterSwap=swapGroup.Layout.Sheets[0].Placements.Single(x=>
        ReferenceEquals(x.Part,openFrame));
    var insetAfterSwap=swapGroup.Layout.Sheets[0].Placements.Single(x=>
        ReferenceEquals(x.Part,groupLarge));
    Check(swapGroup.Improvements>0 &&
          swapGroup.AfterScore+1e-6<swapGreedy.AfterScore &&
          frameAfterSwap.OriginX<100 &&
          insetAfterSwap.OriginX>frameAfterSwap.OriginX+30 &&
          insetAfterSwap.OriginX+180<frameAfterSwap.OriginX+390,
        "group search repositions the frame and nests the previously blocking part");
    Check(swapGroup.Layout.TotalCount==swapLayout.TotalCount &&
          LayoutSafety.ValidateAll(swapGroup.Layout,out _) &&
          swapLayout.Sheets[0].Placements[0].OriginX==500 &&
          swapGroup.Layout.Sheets[0].Placements.All(p=>!p.Mirrored),
        "group exchange preserves source data, safety and no-mirror restrictions");
    foreach(var pp in swapGroup.Layout.Sheets[0].Placements) Console.WriteLine($"SWAP DETAIL {pp.Part.Name}: {pp.OriginX:0.##},{pp.OriginY:0.##} angle {pp.RotationDegrees:0}");
    Console.WriteLine($"SWAP fixture: greedy {swapGreedy.BeforeScore:0} -> "+
        $"{swapGreedy.AfterScore:0}, group {swapGroup.BeforeScore:0} -> "+
        $"{swapGroup.AfterScore:0}, repaired={swapGroup.CompletedRepairs}");

    // Remnant preservation test: a part spoiling the middle of a large clean cutout
    // should relocate into a narrower/already-busy pocket to free the giant offcut.
    var cleanFrame1=Polygon("remnant-frame-1",
        new[]{(0d,0d),(720d,0d),(720d,480d),(0d,480d)},
        new[]{(60d,60d),(60d,420d),(660d,420d),(660d,60d)});
    var cleanFrame2=Polygon("remnant-frame-2",
        new[]{(0d,0d),(720d,0d),(720d,480d),(0d,480d)},
        new[]{(60d,60d),(60d,420d),(660d,420d),(660d,60d)});
    var busyStrip=Polygon("busy-strip",new[]{(0d,0d),(110d,0d),(110d,320d),(0d,320d)});
    var spoilerRect=Polygon("spoiler-rect",new[]{(0d,0d),(240d,0d),(240d,140d),(0d,140d)});
    var fillerRight=Polygon("filler-right",new[]{(0d,0d),(1740d,0d),(1740d,1230d),(0d,1230d)});
    var remOpts=new NestingOptions(2500,1250,8,10);
    var remLayout=new NestingResult{Options=remOpts};
    var remSheet=new NestingSheet{Index=0};
    remSheet.Placements.Add(new NestingPlacement(cleanFrame1,1,10,750,0,0));
    remSheet.Placements.Add(new NestingPlacement(cleanFrame2,1,10,10,0,0));
    remSheet.Placements.Add(new NestingPlacement(busyStrip,1,85,80,0,0));
    remSheet.Placements.Add(new NestingPlacement(spoilerRect,1,250,920,0,0));
    remSheet.Placements.Add(new NestingPlacement(fillerRight,1,750,10,0,0));
    remLayout.Sheets.Add(remSheet);
    Check(LayoutSafety.ValidateAll(remLayout,out _),"remnant preservation baseline layout is valid");
    double beforeFreeScore=RemnantOrientationRefiner.EstimateLargestFreeRectangleMm2(remSheet,remOpts);
    double beforeUtil1=RemnantOrientationRefiner.EvaluateRemnantUtility(remSheet,remOpts);
    var remRefined=RemnantOrientationRefiner.Refine(remLayout);
    double afterFreeScore=RemnantOrientationRefiner.EstimateLargestFreeRectangleMm2(remRefined.Sheets[0],remOpts);
    double afterUtil1=RemnantOrientationRefiner.EvaluateRemnantUtility(remRefined.Sheets[0],remOpts);
    var spoilerAfter=remRefined.Sheets[0].Placements.First(p=>p.Part.Name=="spoiler-rect");
    var frame1After=remRefined.Sheets[0].Placements.First(p=>p.Part.Name=="remnant-frame-1");
    var frame2After=remRefined.Sheets[0].Placements.First(p=>p.Part.Name=="remnant-frame-2");
    static bool InsideFrame(NestingPlacement p,NestingPlacement f)
    {
        var pb=PlacementGeometry.PlacedCutBounds(p);var fb=PlacementGeometry.PlacedCutBounds(f);
        return pb.MinX>=fb.MinX-1 && pb.MaxX<=fb.MaxX+1 && pb.MinY>=fb.MinY-1 && pb.MaxY<=fb.MaxY+1;
    }
    Check(LayoutSafety.ValidateAll(remRefined,out _),"remnant refiner relocation keeps independent safety");
    Check(afterUtil1>beforeUtil1+2_500 && afterFreeScore>=beforeFreeScore && !InsideFrame(spoilerAfter,frame1After) && !InsideFrame(spoilerAfter,frame2After),
        $"remnant refiner evacuates clean window (util {beforeUtil1:0}->{afterUtil1:0}, score {beforeFreeScore:0}->{afterFreeScore:0}, spoiler at ({spoilerAfter.OriginX:0},{spoilerAfter.OriginY:0}))");
    Console.WriteLine($"REMNANT rescue: util {beforeUtil1:0} -> {afterUtil1:0}, freeScore {beforeFreeScore:0} -> {afterFreeScore:0}, spoiler moved to ({spoilerAfter.OriginX:0},{spoilerAfter.OriginY:0})");

    // Multi-sheet test matching real Sheet 2/3 layout: dense Sheet 1 + Sheet 2 with a giant
    // top-1 U-cavity (~340k) plus secondary clean frame window spoiled by one rectangle.
    var multiOpts=new NestingOptions(3000,1500,8,10);
    var smallTile=Polygon("dense-tile",new[]{(0d,0d),(140d,0d),(140d,140d),(0d,140d)});
    var multiLayout=new NestingResult{Options=multiOpts};
    var denseSh=new NestingSheet{Index=0};
    for(int r=0;r<7;r++)
        for(int c=0;c<15;c++)
            denseSh.Placements.Add(new NestingPlacement(smallTile,r*15+c+1,10+c*150,10+r*150,0,0));
    multiLayout.Sheets.Add(denseSh);

    var giantUCavity=Polygon("giant-u",
        new[]{(0d,0d),(700d,0d),(700d,640d),(580d,640d),(580d,100d),(120d,100d),(120d,640d),(0d,640d)});
    var secFrame1=Polygon("sec-frame-1",
        new[]{(0d,0d),(740d,0d),(740d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,430d),(690d,430d),(690d,50d)});
    var secFrame2=Polygon("sec-frame-2",
        new[]{(0d,0d),(740d,0d),(740d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,430d),(690d,430d),(690d,50d)});
    var fillerBot=Polygon("filler-bot",new[]{(0d,0d),(2980d,0d),(2980d,490d),(0d,490d)});
    var fillerRight2=Polygon("filler-right2",new[]{(0d,0d),(1470d,0d),(1470d,980d),(0d,980d)});
    var fillerTopLeft=Polygon("filler-tl",new[]{(0d,0d),(740d,0d),(740d,330d),(0d,330d)});
    var sheet2=new NestingSheet{Index=1};
    sheet2.Placements.Add(new NestingPlacement(fillerBot,1,10,10,1,0));
    sheet2.Placements.Add(new NestingPlacement(giantUCavity,1,10,510,1,0));
    sheet2.Placements.Add(new NestingPlacement(fillerTopLeft,1,10,1160,1,0));
    sheet2.Placements.Add(new NestingPlacement(secFrame1,1,760,1000,1,0)); // y=1000..1480
    sheet2.Placements.Add(new NestingPlacement(secFrame2,1,760,510,1,0));  // y=510..990
    sheet2.Placements.Add(new NestingPlacement(busyStrip,1,825,570,1,0));
    sheet2.Placements.Add(new NestingPlacement(spoilerRect,1,850,1120,1,0)); // spoiling top window
    sheet2.Placements.Add(new NestingPlacement(fillerRight2,1,1520,510,1,0));
    multiLayout.Sheets.Add(sheet2);

    Check(LayoutSafety.ValidateAll(multiLayout,out var multiErr),"multi-sheet Sheet 2/3 remnant baseline valid: "+multiErr);
    double beforeUtil2=RemnantOrientationRefiner.EvaluateRemnantUtility(sheet2,multiOpts);
    var multiRefined=RemnantOrientationRefiner.Refine(multiLayout);
    double afterUtil2=RemnantOrientationRefiner.EvaluateRemnantUtility(multiRefined.Sheets[1],multiOpts);
    var movedSpoiler2=multiRefined.Sheets[1].Placements.First(p=>p.Part.Name=="spoiler-rect");
    Check(LayoutSafety.ValidateAll(multiRefined,out _),"multi-sheet Sheet 2/3 remnant rescue safe");
    Check(afterUtil2>beforeUtil2+2_500 && movedSpoiler2.OriginY<1000 &&
          NestingQuality.EffectiveScore(multiRefined)+1e-6<NestingQuality.EffectiveScore(multiLayout),
        $"multi-sheet Sheet 2 rescues secondary window despite 105-part Sheet 1 & larger top-1 U (util {beforeUtil2:0}->{afterUtil2:0}, y={movedSpoiler2.OriginY:0})");
    Console.WriteLine($"MULTI-SHEET Sheet 2 rescue: util {beforeUtil2:0} -> {afterUtil2:0}, spoiler moved to ({movedSpoiler2.OriginX:0},{movedSpoiler2.OriginY:0})");

    // Pocket compaction test: two loose strips inside a frame leave too little room (185 mm < 210 mm)
    // for the 210x300 spoiler sitting in the top clean window until CompactPocketsTopLeft slides
    // both strips tightly top-left (opening > 235 mm) and then RelocateSpoilingParts moves the spoiler.
    var tightFrame1=Polygon("tight-frame-1",
        new[]{(0d,0d),(700d,0d),(700d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,430d),(650d,430d),(650d,50d)});
    var tightFrame2=Polygon("tight-frame-2",
        new[]{(0d,0d),(700d,0d),(700d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,430d),(650d,430d),(650d,50d)});
    var stripLeft=Polygon("strip-left",new[]{(0d,0d),(120d,0d),(120d,340d),(0d,340d)});
    var stripHook=Polygon("strip-hook",
        new[]{(0d,0d),(100d,0d),(100d,120d),(180d,120d),(180d,180d),(100d,180d),(100d,340d),(0d,340d)});
    var tightSpoiler=Polygon("tight-spoiler",new[]{(0d,0d),(210d,0d),(210d,300d),(0d,300d)});
    var fillerRightT=Polygon("filler-right-t",new[]{(0d,0d),(1760d,0d),(1760d,980d),(0d,980d)});
    var compactLayout=new NestingResult{Options=multiOpts};
    var compactSheet=new NestingSheet{Index=0};
    compactSheet.Placements.Add(new NestingPlacement(Polygon("filler-bot-t",new[]{(0d,0d),(2980d,0d),(2980d,490d),(0d,490d)}),1,10,10,0,0));
    compactSheet.Placements.Add(new NestingPlacement(tightFrame1,1,10,1000,0,0)); // window X=60..660, Y=1050..1430
    compactSheet.Placements.Add(new NestingPlacement(tightFrame2,1,10,510,0,0));  // window X=60..660, Y=560..940
    compactSheet.Placements.Add(new NestingPlacement(Polygon("filler-r1-t",new[]{(0d,0d),(2260d,0d),(2260d,980d),(0d,980d)}),1,720,510,0,0));
    // Leave 30mm unnecessary gap on left + 35mm gap between strips -> only 185mm remains on right!
    compactSheet.Placements.Add(new NestingPlacement(stripLeft,1,90,570,0,0));    // 90..210
    compactSheet.Placements.Add(new NestingPlacement(stripHook,1,245,570,0,0));   // 245..425 (right space ~225, minus gap ~216 vs 210+16=226 needed)
    compactSheet.Placements.Add(new NestingPlacement(tightSpoiler,1,250,1090,0,0)); // spoiling top frame!
    compactLayout.Sheets.Add(compactSheet);

    Check(LayoutSafety.ValidateAll(compactLayout,out var tightErr),"tight pocket compaction baseline valid: "+tightErr);
    double beforeTightUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(compactSheet,multiOpts);
    var tightRefined=RemnantOrientationRefiner.Refine(compactLayout);
    double afterTightUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(tightRefined.Sheets[0],multiOpts);
    var tightSpoilerAfter=tightRefined.Sheets[0].Placements.First(p=>p.Part.Name=="tight-spoiler");
    var stripLeftAfter=tightRefined.Sheets[0].Placements.First(p=>p.Part.Name=="strip-left");
    var stripHookAfter=tightRefined.Sheets[0].Placements.First(p=>p.Part.Name=="strip-hook");
    bool packedInTop=tightSpoilerAfter.OriginY>=1000 && stripLeftAfter.OriginY>=1000 && stripHookAfter.OriginY>=1000;
    bool packedInBot=tightSpoilerAfter.OriginY<1000 && stripLeftAfter.OriginY<1000 && stripHookAfter.OriginY<1000;
    Check(LayoutSafety.ValidateAll(tightRefined,out _),"tight pocket compaction keeps safety");
    Check(afterTightUtil>beforeTightUtil*2.0 && (packedInTop || packedInBot),
        $"tight pocket slides & consolidates all 3 inserts into one frame leaving the other 100% clean (util {beforeTightUtil:0}->{afterTightUtil:0})");
    Console.WriteLine($"TIGHT COMPACTION rescue: util {beforeTightUtil:0} -> {afterTightUtil:0}, all in {(packedInTop ? "top" : "bottom")} frame");

    // Tapered arch + wall tabs test: top-left corner tapers inward by 55mm so only bottom-left/pure-left
    // sliding fits the strip cleanly, while 8mm wall tabs inside the right/top edges must be bypassed
    // to evacuate the rectangle from the top frame.
    var tabbedArchFrame=Polygon("tabbed-arch-frame",
        new[]{(0d,0d),(700d,0d),(700d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,250d),(115d,430d),(400d,430d),(400d,422d),(420d,422d),(420d,430d),
              (650d,430d),(650d,270d),(642d,270d),(642d,250d),(650d,250d),(650d,50d)});
    var archCleanTop=Polygon("arch-clean-top",
        new[]{(0d,0d),(700d,0d),(700d,480d),(0d,480d)},
        new[]{(50d,50d),(50d,430d),(650d,430d),(650d,50d)});
    var taperedStrip=Polygon("tapered-strip",new[]{(0d,0d),(130d,0d),(130d,220d),(0d,220d)});
    var archSpoiler=Polygon("arch-spoiler",new[]{(0d,0d),(280d,0d),(280d,310d),(0d,310d)});
    var archLayout=new NestingResult{Options=multiOpts};
    var archSheet=new NestingSheet{Index=0};
    archSheet.Placements.Add(new NestingPlacement(Polygon("arch-bot-fill",new[]{(0d,0d),(2980d,0d),(2980d,490d),(0d,490d)}),1,10,10,0,0));
    archSheet.Placements.Add(new NestingPlacement(archCleanTop,1,10,1000,0,0));
    archSheet.Placements.Add(new NestingPlacement(tabbedArchFrame,1,10,510,0,0));
    archSheet.Placements.Add(new NestingPlacement(Polygon("arch-r-fill",new[]{(0d,0d),(2260d,0d),(2260d,980d),(0d,980d)}),1,720,510,0,0));
    // Place strip high enough that moving UP hits taper; moving DOWN-LEFT fits deep left wall!
    archSheet.Placements.Add(new NestingPlacement(taperedStrip,1,210,700,0,0)); // X=210..340, leaves only ~300mm before tab
    archSheet.Placements.Add(new NestingPlacement(archSpoiler,1,180,1090,0,0)); // inside top frame
    archLayout.Sheets.Add(archSheet);

    Check(LayoutSafety.ValidateAll(archLayout,out var archErr),"tabbed tapered arch baseline valid: "+archErr);
    double beforeArchUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(archSheet,multiOpts);
    var archRefined=RemnantOrientationRefiner.Refine(archLayout);
    double afterArchUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(archRefined.Sheets[0],multiOpts);
    var archSpoilerAfter=archRefined.Sheets[0].Placements.First(p=>p.Part.Name=="arch-spoiler");
    var archStripAfter=archRefined.Sheets[0].Placements.First(p=>p.Part.Name=="tapered-strip");
    bool archConsolidatedTop=archSpoilerAfter.OriginY>=1000 && archStripAfter.OriginY>=1000;
    bool archConsolidatedBot=archSpoilerAfter.OriginY<1000 && archStripAfter.OriginY<1000;
    Check(LayoutSafety.ValidateAll(archRefined,out _),"tabbed tapered arch keeps safety");
    Check(afterArchUtil>beforeArchUtil+20_000 && (archConsolidatedTop || archConsolidatedBot),
        $"multi-direction compaction + tab bypass frees clean frame (util {beforeArchUtil:0}->{afterArchUtil:0})");
    Console.WriteLine($"TABBED ARCH rescue: util {beforeArchUtil:0} -> {afterArchUtil:0}, strip at ({archStripAfter.OriginX:0},{archStripAfter.OriginY:0}), spoiler at ({archSpoilerAfter.OriginX:0},{archSpoilerAfter.OriginY:0})");

    // Exact reproduction of user screenshot: upper dome arch contains rectangle top-left (~260x150),
    // lower arch already contains 2 tall strips on left that cannot consolidate into the dome arch,
    // leaving a narrow ~180mm corridor on the right with 7mm inward wall tabs;
    // refiner must evacuate the rectangle from the dome arch into the busy lower arch corridor!
    var domeArch=Polygon("dome-arch",
        new[]{(0d,0d),(740d,0d),(740d,250d),(620d,360d),(370d,420d),(120d,360d),(0d,250d)},
        new[]{(45d,45d),(45d,220d),(155d,315d),(370d,360d),(585d,315d),(695d,220d),(695d,45d)});
    var busyLowerArch=Polygon("busy-lower-arch",
        new[]{(0d,0d),(540d,0d),(540d,640d),(240d,640d),(70d,540d),(0d,320d),(70d,100d),(240d,0d)},
        new[]{(175d,45d),(105d,105d),(90d,320d),(105d,535d),(175d,595d),(370d,595d),(370d,588d),(390d,588d),(390d,595d),
              (480d,595d),(480d,420d),(473d,420d),(473d,400d),(480d,400d),(480d,45d)});
    var narrowBar1=Polygon("arch-bar-1",new[]{(0d,0d),(55d,0d),(55d,420d),(0d,420d)});
    var narrowBar2=Polygon("arch-bar-2",new[]{(0d,0d),(95d,0d),(95d,420d),(0d,420d)});
    var domeSpoiler=Polygon("dome-spoiler",new[]{(0d,0d),(260d,0d),(260d,150d),(0d,150d)});
    var domeLayout=new NestingResult{Options=multiOpts};
    var domeSheet=new NestingSheet{Index=0};
    // Fill rest of 3000x1500 sheet so only the two arches are internal pockets.
    domeSheet.Placements.Add(new NestingPlacement(Polygon("dome-left-fill",new[]{(0d,0d),(1700d,0d),(1700d,1480d),(0d,1480d)}),1,10,10,0,0));
    domeSheet.Placements.Add(new NestingPlacement(domeArch,1,1720,1070,0,0));       // X=1720..2460, Y=1070..1490
    domeSheet.Placements.Add(new NestingPlacement(busyLowerArch,1,1720,10,0,0));    // X=1720..2260, Y=10..650 (inner right wall 2200, tab 2193)
    domeSheet.Placements.Add(new NestingPlacement(Polygon("dome-mid-fill",new[]{(0d,0d),(740d,0d),(740d,400d),(0d,400d)}),1,1720,660,0,0));
    domeSheet.Placements.Add(new NestingPlacement(Polygon("dome-mid-r",new[]{(0d,0d),(190d,0d),(190d,640d),(0d,640d)}),1,2270,10,0,0));
    domeSheet.Placements.Add(new NestingPlacement(Polygon("dome-right-fill",new[]{(0d,0d),(510d,0d),(510d,1480d),(0d,1480d)}),1,2480,10,0,0));
    domeSheet.Placements.Add(new NestingPlacement(narrowBar1,1,1842,120,0,0));      // X=1842..1897, Y=120..540
    domeSheet.Placements.Add(new NestingPlacement(narrowBar2,1,1910,120,0,0));     // X=1910..2005 -> free corridor ~2013..2193 = 180mm (tight fit for 150mm + 2*8mm!)
    domeSheet.Placements.Add(new NestingPlacement(domeSpoiler,1,1780,1126,0,0));    // inside dome arch with full clearance
    domeLayout.Sheets.Add(domeSheet);

    Check(LayoutSafety.ValidateAll(domeLayout,out var domeErr),"dome arch screenshot baseline valid: "+domeErr);
    double beforeDomeUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(domeSheet,multiOpts);
    var domeRefined=RemnantOrientationRefiner.Refine(domeLayout);
    double afterDomeUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(domeRefined.Sheets[0],multiOpts);
    var domeSpoilerAfter=domeRefined.Sheets[0].Placements.First(p=>p.Part.Name=="dome-spoiler");
    Check(LayoutSafety.ValidateAll(domeRefined,out _),"dome arch screenshot rescue keeps safety");
    Check(afterDomeUtil>beforeDomeUtil+2_500 && domeSpoilerAfter.OriginY<700,
        $"dome spoiler evacuates curved arch into busy lower arch corridor bypassing 7mm tabs (util {beforeDomeUtil:0}->{afterDomeUtil:0}, y={domeSpoilerAfter.OriginY:0})");
    Console.WriteLine($"DOME ARCH rescue: util {beforeDomeUtil:0} -> {afterDomeUtil:0}, moved to ({domeSpoilerAfter.OriginX:0},{domeSpoilerAfter.OriginY:0}) rot={domeSpoilerAfter.RotationDegrees}");

    // Verify PackingCornerPreference BottomRight biases unspoiled corner preference cleanly.
    var prefTest=RemnantOrientationRefiner.Refine(domeLayout,cornerPreference:PackingCornerPreference.BottomRight);
    Check(LayoutSafety.ValidateAll(prefTest,out _),"corner preference BottomRight stays safe");

    // Verify 2-step pocket exchange (Sheet 2 real bug fix):
    // small-bar occupies a tight frame that can host big-rect; only small-bar fits into a narrow exterior bay,
    // so refiner must perform atomic 2-part exchange freeing the major dome arch completely.
    var smallSwapFrame=Polygon("swap-small-frame",
        new[]{(0d,0d),(480d,0d),(480d,340d),(0d,340d)},
        new[]{(45d,45d),(45d,295d),(435d,295d),(435d,45d)});
    var bigRect=Polygon("swap-big-rect",new[]{(0d,0d),(320d,0d),(320d,176.9),(0d,176.9)});
    var smallBar=Polygon("swap-small-bar",new[]{(0d,0d),(315.8,0d),(315.8,106d),(0d,106d)});
    var exchLayout=new NestingResult{Options=multiOpts};
    var exchSheet=new NestingSheet{Index=0};
    exchSheet.Placements.Add(new NestingPlacement(Polygon("swap-left",new[]{(0d,0d),(1700d,0d),(1700d,1480d),(0d,1480d)}),1,10,10,0,0));
    exchSheet.Placements.Add(new NestingPlacement(domeArch,1,1720,1070,0,0));
    exchSheet.Placements.Add(new NestingPlacement(smallSwapFrame,1,1720,10,0,0));       // X=1720..2200, Y=10..350
    exchSheet.Placements.Add(new NestingPlacement(Polygon("swap-mid",new[]{(0d,0d),(740d,0d),(740d,555d),(0d,555d)}),1,1720,505,0,0)); // Y=505..1060 -> exterior bay Y=350..505 (155mm)
    exchSheet.Placements.Add(new NestingPlacement(Polygon("swap-bay-wall",new[]{(0d,0d),(360d,0d),(360d,135d),(0d,135d)}),1,2100,360,0,0)); // X=2100..2460 -> bay X=1720..2092 (372x155)
    exchSheet.Placements.Add(new NestingPlacement(Polygon("swap-lower-r",new[]{(0d,0d),(250d,0d),(250d,340d),(0d,340d)}),1,2210,10,0,0));
    exchSheet.Placements.Add(new NestingPlacement(Polygon("swap-right",new[]{(0d,0d),(520d,0d),(520d,1480d),(0d,1480d)}),1,2470,10,0,0));
    exchSheet.Placements.Add(new NestingPlacement(bigRect,1,1910,1130,0,0));            // sits inside domeArch
    exchSheet.Placements.Add(new NestingPlacement(smallBar,1,1790,110,0,0));            // sits inside smallSwapFrame
    exchLayout.Sheets.Add(exchSheet);

    Check(LayoutSafety.ValidateAll(exchLayout,out var exchErr),"2-step pocket exchange baseline valid: "+exchErr);
    double beforeSwapUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(exchSheet,multiOpts);
    var swapRefined=RemnantOrientationRefiner.Refine(exchLayout);
    double afterSwapUtil=RemnantOrientationRefiner.EvaluateRemnantUtility(swapRefined.Sheets[0],multiOpts);
    var bigRectAfter=swapRefined.Sheets[0].Placements.First(p=>p.Part.Name=="swap-big-rect");
    var smallBarAfter=swapRefined.Sheets[0].Placements.First(p=>p.Part.Name=="swap-small-bar");
    Check(LayoutSafety.ValidateAll(swapRefined,out _),"2-step pocket exchange keeps safety");
    Check(afterSwapUtil>beforeSwapUtil+2_500 && bigRectAfter.OriginY<360 && smallBarAfter.OriginY>340,
        $"2-step exchange evicts big rect into tight frame & moves small bar to narrow exterior bay (util {beforeSwapUtil:0}->{afterSwapUtil:0}, bigY={bigRectAfter.OriginY:0}, smallY={smallBarAfter.OriginY:0})");
    Console.WriteLine($"2-STEP EXCHANGE rescue: util {beforeSwapUtil:0} -> {afterSwapUtil:0}, big at ({bigRectAfter.OriginX:0},{bigRectAfter.OriginY:0}), small at ({smallBarAfter.OriginX:0},{smallBarAfter.OriginY:0})");

    // Verify PartNumberEngraver + DXF/LXDS export + XLSX numbering table
    var numFrame = Polygon("num-frame",
        new[] { (0d, 0d), (200d, 0d), (200d, 160d), (0d, 160d) },
        new[] { (35d, 35d), (35d, 125d), (165d, 125d), (165d, 35d) }) with { Quantity = 2 };
    // Narrow long strip (smaller side 20mm >= 15mm) with existing ENGRAVE line across lower half
    var stripDrawing = new DxfDrawing();
    stripDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 220, 0));
    stripDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 220, 0, 220, 20));
    stripDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 220, 20, 0, 20));
    stripDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 20, 0, 0));
    stripDrawing.Elements.Add(new DxfElement(ElementKind.Line, "ENGRAVE", 10, 10, 80, 10)); // Existing logo line
    var numStrip = new PartDefinition("memory://num-strip", "num-strip", stripDrawing, GeometryBounds.Of(stripDrawing.Elements), 1);
    var numTiny = Polygon("num-tiny", new[] { (0d, 0d), (40d, 0d), (40d, 10d), (0d, 10d) }); // shorter side 10 < 15mm -> skip
    var numPartsList = new[] { numFrame, numStrip, numTiny };
    var numOpts = new PartNumberingOptions(Enabled: true, MinSideMm: 15.0, TextHeightMm: 7.0, EdgeClearanceMm: 2.0);

    var numLayout = new NestingResult { Options = new NestingOptions(1000, 600, 8, 10) };
    numLayout.Sheets.Add(new NestingSheet { Index = 0 });
    numLayout.Sheets[0].Placements.Add(new NestingPlacement(numFrame, 1, 10, 10, 0, 0, false));
    numLayout.Sheets[0].Placements.Add(new NestingPlacement(numStrip, 1, 10, 200, 0, 0, false));
    numLayout.Sheets[0].Placements.Add(new NestingPlacement(numTiny, 1, 10, 250, 0, 0, false));
    numLayout.Sheets.Add(new NestingSheet { Index = 1 });
    numLayout.Sheets[1].Placements.Add(new NestingPlacement(numFrame, 2, 10, 10, 1, 0, Mirrored: true));

    var labelCache = PartNumberEngraver.BuildLayoutLabelCache(numLayout, numOpts, numPartsList);
    var frameSh1 = labelCache[(numFrame, 0, false)];
    var frameSh2 = labelCache[(numFrame, 0, true)];
    var stripLbl = labelCache[(numStrip, 0, false)];
    var tinyLbl = labelCache[(numTiny, 0, false)];

    Check(frameSh1.Number == 1 && frameSh2.Number == 1 && stripLbl.Number == 2 && tinyLbl.Number == 3,
        "identical part gets same number across sheets while distinct parts increment");
    Check(frameSh1.State == PartEngravingState.Applied && frameSh2.State == PartEngravingState.Applied,
        "frame with central cutout receives vector number on both normal and mirrored instances");
    // Ensure number sits inside metal rim (not inside cutout X:35..165, Y:35..125) and mirrored reads left-to-right
    bool frameInsideCutout = frameSh1.LocalElements.Any(e => e.X > 35 && e.X < 165 && e.Y > 35 && e.Y < 125);
    Check(!frameInsideCutout, "frame number avoids inner cutout window and stays on solid metal rim");
    Check(frameSh2.LocalElements.All(e => e.X >= 0 && e.X <= 200 && e.Y >= 0 && e.Y <= 160),
        "mirrored frame number stays inside solid metal");
    Check(stripLbl.State == PartEngravingState.Applied &&
        stripLbl.LocalElements.All(e => Math.Min(e.X, e.X2) > 80.5 || Math.Max(e.X, e.X2) < 9.5),
        "narrow strip places number safely in free space outside existing ENGRAVE logo");
    Check(tinyLbl.State == PartEngravingState.SkippedTooSmall && tinyLbl.LocalElements.Count == 0,
        "part with smaller side < 15mm is skipped from numbering");

    string numDxfPath = Path.Combine(dir, "numbered_s1.dxf");
    DxfSheetWriter.Export(numLayout, 0, numDxfPath, numOpts, numPartsList);
    string numDxfRaw = File.ReadAllText(numDxfPath);
    Check(numDxfRaw.Contains("2\r\nENGRAVE\r\n70\r\n0\r\n62\r\n1\r\n"),
        "DXF LAYER ENGRAVE uses red color (ACI 1)");
    Check(numDxfRaw.Contains("8\r\nENGRAVE\r\n62\r\n1\r\n"),
        "DXF ENTITIES on ENGRAVE layer explicitly carry red color (ACI 1)");
    var parsedNumDxf = DxfParser.Read(numDxfPath);
    int baseEngraveCount = 1; // num-strip's original ENGRAVE line
    Check(parsedNumDxf.Elements.Count(e => e.Layer == "ENGRAVE") ==
        baseEngraveCount + frameSh1.LocalElements.Count + stripLbl.LocalElements.Count,
        "DXF export preserves original ENGRAVE geometry and adds numbered strokes cleanly");

    void VerifyLxdsArchive(string lxdsPath, bool requireEngrave, bool requireCircle,
        double expectedW, double expectedH, int expectedEngraveChannel = 2)
    {
        Check(File.Exists(lxdsPath) && new FileInfo(lxdsPath).Length > 500, $"LXDS export exists ({Path.GetFileName(lxdsPath)})");
        using var lzip = System.IO.Compression.ZipFile.OpenRead(lxdsPath);
        Check(lzip.GetEntry("Model2D/content.xml") == null, "LXDS nesting archive omits duplicate Model2D entry");
        var blocksEntry = lzip.GetEntry("Blocks/content.xml");
        if (blocksEntry != null)
        {
            var blocksDoc = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Blocks/content.xml"));
            var blockEls = blocksDoc.Root!.Elements("Block").ToList();
            Check(blockEls.Count > 0 && blockEls.All(b => b.Attribute("OutlineID") != null),
                "LXDS Blocks/content.xml contains non-empty part Block definitions with OutlineID");
        }
        foreach (string reqDir in new[] { "Layers/", "TextStyles/", "Viewports/", "Technical/", "Nest2D/", "Nest2D/Parts/", "Nest2D/Plates/", "Nest2D/Results/", "Nest2D/Results/1/", "Shapes2D/", "Geometry2D/" })
            Check(lzip.GetEntry(reqDir) != null, $"LXDS contains explicit ZIP directory entry {reqDir}");
        foreach (var entry in lzip.Entries)
            Check(entry.CompressedLength == entry.Length, $"LXDS entry {entry.FullName} is stored uncompressed (STORED)");

        static byte[] ReadZipBytes(System.IO.Compression.ZipArchive z, string name)
        {
            var e = z.GetEntry(name) ?? throw new Exception("Missing LXDS entry: " + name);
            using var ms = new MemoryStream();
            using var s = e.Open();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        static string ReadZipText(System.IO.Compression.ZipArchive z, string name) =>
            System.Text.Encoding.UTF8.GetString(ReadZipBytes(z, name));

        var rootXml = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "content.xml"));
        var res1Xml = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Nest2D/Results/1/content.xml"));
        var platesXml = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Nest2D/Plates/content.xml"));
        var vportXml = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Viewports/content.xml"));
        string activeId = rootXml.Root!.Element("Portions")!.Attribute("ActiveModelID")!.Value;
        string res1Id = res1Xml.Root!.Attribute("ID")!.Value;
        Check(activeId == res1Id, "LXDS ActiveModelID points to Nest2D Result 1");
        double extMaxX = double.Parse(res1Xml.Root!.Element("ExtMax")!.Attribute("X")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        double extMaxY = double.Parse(res1Xml.Root!.Element("ExtMax")!.Attribute("Y")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        double viewH = double.Parse(vportXml.Root!.Element("VPort")!.Element("ViewHeight")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        Check(Math.Abs(extMaxX - expectedW) < 1e-3 && Math.Abs(extMaxY - expectedH) < 1e-3 && Math.Abs(viewH - expectedH) < 1e-3,
            $"LXDS sheet orientation matches expected {expectedW}x{expectedH} (got {extMaxX}x{extMaxY}, ViewHeight={viewH})");
        int handleSeedVal = int.Parse(rootXml.Root!.Element("Header")!.Attribute("HandleSeed")!.Value);
        int vportHandleVal = int.Parse(vportXml.Root!.Element("VPort")!.Attribute("Handle")!.Value);
        int platePolyHandleVal = int.Parse(platesXml.Root!.Element("NestPlate")!.Element("LwPolyline")!.Attribute("Handle")!.Value);
        Check(vportHandleVal < handleSeedVal && vportHandleVal != platePolyHandleVal, "LXDS VPort handle is unique and below HandleSeed");

        string techXml = ReadZipText(lzip, "Technical/content.xml");
        Check(techXml.Contains("ChannelPort=\"15\"") && techXml.Contains("<Pierce9 "), "LXDS Technical XML includes full 15 channels and Pierce1..Pierce9");

        byte[] sBin = ReadZipBytes(lzip, "Shapes2D/data.bin");
        byte[] gBin = ReadZipBytes(lzip, "Geometry2D/data.bin");
        Check(BitConverter.ToUInt32(sBin, 4) == sBin.Length && BitConverter.ToUInt32(gBin, 4) == gBin.Length,
            "LXDS BCMP headers declare exact stream byte lengths");

        var sDoc = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Shapes2D/content.xml"));
        var gDoc = System.Xml.Linq.XDocument.Parse(ReadZipText(lzip, "Geometry2D/content.xml"));
        string sMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(sBin));
        string gMd5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(gBin));
        Check(sDoc.Root!.Element("MD5")!.Value == sMd5 && gDoc.Root!.Element("MD5")!.Value == gMd5,
            "LXDS Shapes2D and Geometry2D MD5 checksums match binary streams");

        var shapeItems = sDoc.Root!.Elements().Where(e => e.Name.LocalName != "MD5").ToList();
        var shapeHandles = shapeItems.Select(e => int.Parse(e.Attribute("Handle")!.Value)).ToHashSet();
        Check(shapeHandles.Contains(platePolyHandleVal), "LXDS NestPlate LwPolyline handle is also registered in Shapes2D");
        Check(!shapeHandles.Contains(vportHandleVal), "LXDS VPort handle does not collide with Shapes2D handles");
        if (requireEngrave)
        {
            var engShapes = shapeItems.Where(e => e.Attribute("LayerName")?.Value == "ENGRAVE").ToList();
            Check(engShapes.Count > 0 && engShapes.All(e =>
            {
                int da = int.Parse(e.Attribute("DataAddr")!.Value);
                int chOff = e.Name.LocalName == "Circle" ? 104 : 112;
                return BitConverter.ToUInt32(sBin, da + chOff) == (uint)expectedEngraveChannel;
            }), $"LXDS Shapes2D/data.bin assigns ENGRAVE elements to ChannelPort={expectedEngraveChannel}");
        }
        Check(shapeItems.Where(e => e.Attribute("LayerName")?.Value == "0").All(e =>
        {
            int da = int.Parse(e.Attribute("DataAddr")!.Value);
            int chOff = e.Name.LocalName == "Circle" ? 104 : 112;
            return BitConverter.ToUInt32(sBin, da + chOff) == 1u;
        }), "LXDS CUT elements carry binary ChannelPort=1");
        Check(shapeItems.Where(e => e.Attribute("LayerName") == null).All(e =>
        {
            int da = int.Parse(e.Attribute("DataAddr")!.Value);
            return BitConverter.ToUInt32(sBin, da + 112) == 0u;
        }), "LXDS plate frame elements carry binary ChannelPort=0");
        if (requireCircle)
            Check(shapeItems.Any(e => e.Name.LocalName == "Circle"), "LXDS Shapes2D contains Circle entities");

        for (int i = 0; i < shapeItems.Count; i++)
        {
            var el = shapeItems[i];
            int da = int.Parse(el.Attribute("DataAddr")!.Value);
            int ga = int.Parse(el.Attribute("GeoAddr")!.Value);
            int nextDa = i + 1 < shapeItems.Count ? int.Parse(shapeItems[i + 1].Attribute("DataAddr")!.Value) : sBin.Length;
            int nextGa = i + 1 < shapeItems.Count ? int.Parse(shapeItems[i + 1].Attribute("GeoAddr")!.Value) : gBin.Length;
            Check(BitConverter.ToUInt32(sBin, da) == 0xD1D1D1D1u && BitConverter.ToUInt32(gBin, ga) == 0xD1D1D1D1u,
                $"LXDS record #{i} starts with 0xD1D1D1D1 at DataAddr={da}, GeoAddr={ga}");
            uint sBlk = BitConverter.ToUInt32(sBin, da + 8);
            uint gBlk = BitConverter.ToUInt32(gBin, ga + 8);
            if (el.Name.LocalName == "LwPolyline")
            {
                Check(nextDa - da == 256 && sBlk == 252, $"LXDS LwPolyline Shapes2D record is 256B (blk={sBlk})");
                Check(BitConverter.ToUInt32(sBin, da + 252) == 0u && BitConverter.ToUInt32(sBin, da + 248) == 0xD0D0D0D0u &&
                      BitConverter.ToUInt32(sBin, da + 244) == 0xC0C0C0C0u, "LXDS LwPolyline Shapes2D Curve ends cleanly at 256B");
                uint ptCnt = BitConverter.ToUInt32(gBin, ga + 84);
                int expectedG = 104 + (int)ptCnt * 32;
                Check(nextGa - ga == expectedG && gBlk == expectedG - 4 &&
                      BitConverter.ToUInt32(gBin, ga + expectedG - 8) == 0xD0D0D0D0u &&
                      BitConverter.ToUInt32(gBin, ga + expectedG - 12) == 0xC0C0C0C0u,
                    $"LXDS LwPolyline Geometry2D record matches 104+32*N ({expectedG}B)");
            }
            else if (el.Name.LocalName == "Circle")
            {
                Check(nextDa - da == 248 && sBlk == 244 &&
                      BitConverter.ToUInt32(sBin, da + 240) == 0xD0D0D0D0u &&
                      BitConverter.ToUInt32(sBin, da + 236) == 0xC0C0C0C0u,
                    $"LXDS Circle Shapes2D record is 248B (blk={sBlk})");
                Check(nextGa - ga == 120 && gBlk == 120 &&
                      BitConverter.ToUInt32(gBin, ga + 116) == 0xD0D0D0D0u &&
                      BitConverter.ToUInt32(gBin, ga + 112) == 0xC0C0C0C0u,
                    $"LXDS Circle Geometry2D record is 120B (blk={gBlk})");
            }
        }
    }

    string numLxdsPath = Path.Combine(dir, "numbered.lxds");
    LxdsSheetWriter.Export(numLayout, numLxdsPath, numOpts, numPartsList);
    VerifyLxdsArchive(numLxdsPath, requireEngrave: true, requireCircle: false, expectedW: 600, expectedH: 1000, expectedEngraveChannel: 2);

    string numLxdsHorizPath = Path.Combine(dir, "numbered_horiz.lxds");
    LxdsSheetWriter.Export(numLayout, numLxdsHorizPath, numOpts, numPartsList, new LxdsExportOptions(EngraveChannelPort: 3, RotateLandscapeToPortrait: false));
    VerifyLxdsArchive(numLxdsHorizPath, requireEngrave: true, requireCircle: false, expectedW: 1000, expectedH: 600, expectedEngraveChannel: 3);

    // Verify mixed Circle + Arc + Line LXDS export matches CypCut 120B Circle / 256B LwPolyline BCMP layout & rotated circle center
    var circDrawing = new DxfDrawing();
    circDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 120, 0));
    circDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 120, 0, 120, 80));
    circDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 120, 80, 0, 80));
    circDrawing.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 80, 0, 0));
    circDrawing.Elements.Add(new DxfElement(ElementKind.Circle, "CUT", 40, 40, 0, 0, 12));
    var circPart = new PartDefinition("memory://circ-part", "circ-part", circDrawing, GeometryBounds.Of(circDrawing.Elements), 1);
    var circLayout = new NestingResult { Options = new NestingOptions(1000, 600, 8, 10) };
    circLayout.Sheets.Add(new NestingSheet { Index = 0 });
    circLayout.Sheets[0].Placements.Add(new NestingPlacement(circPart, 1, 20, 20, 0, 0, false));
    string circLxdsPath = Path.Combine(dir, "circle_part.lxds");
    LxdsSheetWriter.Export(circLayout, circLxdsPath);
    VerifyLxdsArchive(circLxdsPath, requireEngrave: false, requireCircle: true, expectedW: 600, expectedH: 1000);
    using (var cz = System.IO.Compression.ZipFile.OpenRead(circLxdsPath))
    {
        using var csReader = new StreamReader(cz.GetEntry("Shapes2D/content.xml")!.Open());
        var csDoc = System.Xml.Linq.XDocument.Parse(csReader.ReadToEnd());
        var cEl = csDoc.Root!.Elements("Circle").Single();
        int ga = int.Parse(cEl.Attribute("GeoAddr")!.Value);
        using var gs = cz.GetEntry("Geometry2D/data.bin")!.Open();
        using var gms = new MemoryStream();
        gs.CopyTo(gms);
        byte[] gBytes = gms.ToArray();
        double rcx = BitConverter.ToDouble(gBytes, ga + 68);
        double rcy = BitConverter.ToDouble(gBytes, ga + 76);
        double rr = BitConverter.ToDouble(gBytes, ga + 84);
        Check(Math.Abs(rcx - 540.0) < 1e-6 && Math.Abs(rcy - 60.0) < 1e-6 && Math.Abs(rr - 12.0) < 1e-6,
            $"LXDS portrait +90deg rotation maps circle (60,60)->(540,60), r=12 (got {rcx:0.###},{rcy:0.###}, r={rr:0.###})");
    }

    string xlsxPath = Path.Combine(dir, "numbering.xlsx");
    PartNumberingTableExporter.ExportXlsx(xlsxPath, numPartsList, numLayout, numOpts);
    using (var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath))
    {
        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml") ?? throw new Exception("Missing sheet1.xml in xlsx");
        using var sr = new StreamReader(sheetEntry.Open());
        string xml = sr.ReadToEnd();
        Check(xml.Contains("num-frame") && xml.Contains("Лист 1") && xml.Contains("Лист 2") &&
              xml.Contains("num-tiny") && xml.Contains("Пропущена"),
            "XLSX table contains numbered parts, sheet assignments, and skip statuses");
    }


    // Production reporting: disjoint reusable stock rectangles, mass, CUT/ENGRAVE lengths and XLSX workbook.
    var prodDrawing = new DxfDrawing();
    prodDrawing.Elements.AddRange(new[] {
        new DxfElement(ElementKind.Line,"CUT",0,0,100,0), new DxfElement(ElementKind.Line,"CUT",100,0,100,60),
        new DxfElement(ElementKind.Line,"CUT",100,60,0,60), new DxfElement(ElementKind.Line,"CUT",0,60,0,0),
        new DxfElement(ElementKind.Line,"ENGRAVE",10,10,50,10)
    });
    var prodPart = new PartDefinition("memory://prod","Тестовая деталь",prodDrawing,new Bounds2D(0,0,100,60),1,"Сталь",2);
    var prodLayout = new NestingResult { Options = new NestingOptions(500,300,8,10) };
    var prodSheet = new NestingSheet { Index = 0 };
    prodSheet.Placements.Add(new NestingPlacement(prodPart,1,10,10,0));
    prodSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,300,10,300,290));
    prodLayout.Sheets.Add(prodSheet);
    var prodSettings = new ProductionSettings(new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase) { ["Сталь"] = 7850 },3000,6000,0.5,1,100);
    var freeRects = ProductionAnalysis.FindRectangularRemnants(prodSheet,prodLayout.Options,1,100);
    Check(freeRects.Count >= 2,"rectangular remnant search finds multiple clear stock regions separated by a sheet CUT line");
    bool disjoint = true;
    for(int i=0;i<freeRects.Count;i++) for(int j=i+1;j<freeRects.Count;j++)
        if(freeRects[i].X < freeRects[j].X+freeRects[j].WidthMm-1e-6 && freeRects[i].X+freeRects[i].WidthMm > freeRects[j].X+1e-6 &&
           freeRects[i].Y < freeRects[j].Y+freeRects[j].HeightMm-1e-6 && freeRects[i].Y+freeRects[i].HeightMm > freeRects[j].Y+1e-6) disjoint=false;
    Check(disjoint,"reported remnant rectangles do not overlap each other");
    var prodReport = ProductionAnalysis.BuildReport(new[]{prodPart},prodLayout,prodSettings);
    Check(Math.Abs(prodReport.PartMassKg-0.0942)<1e-6 && Math.Abs(prodReport.StockMassKg-2.355)<1e-6,
        "production mass uses exact contour area, thickness and material density");
    Check(Math.Abs(prodReport.CutLengthMm-600)<1e-6 && Math.Abs(prodReport.EngraveLengthMm-40)<1e-6 && prodReport.PierceCount==2,
        $"production estimate separates CUT/ENGRAVE/pierces (cut={prodReport.CutLengthMm}, engrave={prodReport.EngraveLengthMm}, pierces={prodReport.PierceCount})");
    Check(prodReport.RemnantAreaMm2>0 && prodReport.WasteAreaMm2>=0 && prodReport.EstimatedTotalMinutes>0,
        "production report calculates reusable remnant, waste and machine-time estimate");
    var unknownPart = prodPart with { Material = "Марка без плотности" };
    var unknownLayout = new NestingResult { Options = prodLayout.Options };
    var unknownSheet = new NestingSheet { Index = 0 };
    unknownSheet.Placements.Add(new NestingPlacement(unknownPart,1,10,10,0)); unknownLayout.Sheets.Add(unknownSheet);
    var unknownReport = ProductionAnalysis.BuildReport(new[]{unknownPart},unknownLayout,prodSettings);
    Check(unknownReport.Warnings.Count > 0 && unknownReport.Parts[0].DensityKgM3 == 7850,"unknown material density is explicitly marked as an estimate in the report");
    string prodXlsx = Path.Combine(dir,"production-report.xlsx");
    ProductionReportExporter.ExportXlsx(prodXlsx,prodReport);
    using(var pz=System.IO.Compression.ZipFile.OpenRead(prodXlsx))
    {
        var workbook= new StreamReader(pz.GetEntry("xl/workbook.xml")!.Open()).ReadToEnd();
        var partsXml= new StreamReader(pz.GetEntry("xl/worksheets/sheet2.xml")!.Open()).ReadToEnd();
        var sheetsXml= new StreamReader(pz.GetEntry("xl/worksheets/sheet3.xml")!.Open()).ReadToEnd();
        Check(workbook.Contains("Сводка")&&workbook.Contains("Детали")&&workbook.Contains("Листы и остатки"),"production XLSX contains three named worksheets");
        Check(partsXml.Contains("Тестовая деталь")&&partsXml.Contains("Сталь")&&partsXml.Contains("Плотность, кг/м³")&&sheetsXml.Contains("Ширина, мм"),"production XLSX contains part material, density and per-sheet remnant detail");
        foreach(var entryName in new[]{"xl/workbook.xml","xl/worksheets/sheet1.xml","xl/worksheets/sheet2.xml","xl/worksheets/sheet3.xml"})
        {
            using var xmlStream=pz.GetEntry(entryName)!.Open();
            System.Xml.Linq.XDocument.Load(xmlStream);
        }
        Check(true,"production XLSX workbook and all worksheet XML parts are well-formed");
    }

    // Cost calculator & estimate XLSX/HTML checks
    var bendPart = prodPart with { BendCount = 2 };
    var bendLayout = new NestingResult { Options = prodLayout.Options };
    var bendSheet = new NestingSheet { Index = 0 };
    bendSheet.Placements.Add(new NestingPlacement(bendPart, 1, 10, 10, 0));
    bendLayout.Sheets.Add(bendSheet);
    var costRates = new CuttingPriceRate[]
    {
        new("Сталь", 2.0, 100, 10, 100, 0, 50),
        new("Сталь", 3.0, 120, 12, 100, 5000, 60)
    };
    var costCfg = new CostCalculatorSettings("₸", MetalCostMode.PartMass, true, 30, 10, costRates);
    var costRep = CostCalculator.Calculate(new[] { bendPart }, bendLayout, costCfg, prodSettings);
    // prodPart: Cut=0.32m*100=32, Pierces=1*10=10, Bends=2*50=100, Metal=0.0942kg*100=9.42
    Check(costRep.CurrencySymbol == "₸" && costRep.TotalPierces == 1 && costRep.TotalBends == 2,
        $"cost calculator aggregates pierces and bends (pierces={costRep.TotalPierces}, bends={costRep.TotalBends})");
    Check(Math.Abs(costRep.CutCost - 32.0) < 0.01 && Math.Abs(costRep.PierceCost - 10.0) < 0.01 && Math.Abs(costRep.BendCost - 100.0) < 0.01 && Math.Abs(costRep.MetalCost - 9.42) < 0.02,
        $"cost calculator computes metal/cut/pierce/bend costs (metal={costRep.MetalCost}, cut={costRep.CutCost}, pierce={costRep.PierceCost}, bend={costRep.BendCost})");
    Check(Math.Abs(costRep.TotalCost - Math.Round(costRep.SubtotalCost * 1.10, 2)) < 0.02,
        "cost calculator applies markup percentage accurately");

    var sheetAreaCfg = new CostCalculatorSettings("₸", MetalCostMode.SheetArea, false, 30, 0,
        new[] { new CuttingPriceRate("Сталь", 2.0, 100, 10, 0, 10000, 0) });
    var sheetAreaRep = CostCalculator.Calculate(new[] { bendPart }, bendLayout, sheetAreaCfg, prodSettings);
    Check(sheetAreaRep.MetalCost > 0, "cost calculator supports MetalCostMode.SheetArea with price per m2");

    string costXlsx = Path.Combine(dir, "cost-estimate.xlsx");
    CostEstimateExporter.ExportXlsx(costXlsx, costRep, costRates);
    using (var cz = System.IO.Compression.ZipFile.OpenRead(costXlsx))
    {
        var wb = new StreamReader(cz.GetEntry("xl/workbook.xml")!.Open()).ReadToEnd();
        var s1 = new StreamReader(cz.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd();
        Check(wb.Contains("Смета") && wb.Contains("Детали") && wb.Contains("Прайс-лист"), "cost estimate XLSX has three named sheets");
        Check(s1.Contains("ИТОГО ПО СМЕТЕ") && s1.Contains("₸"), "cost estimate XLSX summary contains total and currency");
        foreach (var entryName in new[] { "xl/workbook.xml", "xl/worksheets/sheet1.xml", "xl/worksheets/sheet2.xml", "xl/worksheets/sheet3.xml" })
        {
            using var xmlStream = cz.GetEntry(entryName)!.Open();
            System.Xml.Linq.XDocument.Load(xmlStream);
        }
        Check(true, "cost estimate XLSX XML parts are well-formed");
    }
    string costHtml = CostEstimateExporter.BuildPrintableHtml(costRep, "Тест-заказ");
    Check(costHtml.Contains("Смета на лазерную резку") && costHtml.Contains("Тестовая деталь") && costHtml.Contains("₸"),
        "cost estimate printable HTML contains title, part and currency");

    var defRates = CostCalculatorSettings.Default.PriceList;
    var steel2 = defRates.FirstOrDefault(r => r.Material == "Сталь" && Math.Abs(r.ThicknessMm - 2.0) < 1e-6);
    Check(defRates.Any(r => r.Material == "Оцинкованная сталь") &&
          defRates.Any(r => r.Material == "Латунь") &&
          defRates.Any(r => r.Material == "Медь") &&
          defRates.Any(r => r.Material == "Сталь" && Math.Abs(r.ThicknessMm - 1.2) < 1e-6) &&
          steel2 != null && Math.Abs(steel2.MetalPricePerM2 - 1413) < 1e-6,
        "default price list includes galvanized steel, brass, copper, 1.2mm steel, and computed per-m2 rates");

    var extCostCfg = new CostCalculatorSettings("₽", MetalCostMode.PartMass, false, 30, 0,
        costRates, EngravePricePerMeter: 50, SheetPrepPrice: 100, MetalMarkupPercent: 10, MinimumOrderCost: 500, VatPercent: 20);
    var extCostRep = CostCalculator.Calculate(new[] { bendPart }, bendLayout, extCostCfg, prodSettings);
    // Metal=9.42*1.10=10.36, Cut=32, Pierce=10, SheetPrep=100 -> Subtotal=152.36 -> MinOrderAdj=347.64 -> BeforeVat=500 -> VAT(20%)=100 -> Total=600
    Check(Math.Abs(extCostRep.MetalCost - 10.36) < 0.03 &&
          Math.Abs(extCostRep.SheetPrepCost - 100.0) < 0.01 &&
          Math.Abs(extCostRep.MinimumOrderAdjustment - (500.0 - extCostRep.SubtotalCost)) < 0.05 &&
          Math.Abs(extCostRep.VatCost - 100.0) < 0.05 &&
          Math.Abs(extCostRep.TotalCost - 600.0) < 0.05,
        $"extended cost calculator handles +10% metal, sheet prep, min order, and VAT (total={extCostRep.TotalCost})");

    var part2mm = bendPart with { Name = "Part2mm", ThicknessMm = 2.0, Quantity = 1 };
    var part3mm = bendPart with { Name = "Part3mm", ThicknessMm = 3.0, Quantity = 1 };
    var multiShelf = ShelfNesting.PlaceByMaterialAndThickness(new[] { part2mm, part3mm }, new NestingOptions(500, 500, 5, 10));
    Check(multiShelf.Sheets.Count == 2 &&
          Math.Abs(multiShelf.Sheets[0].ThicknessMm - 2.0) < 0.01 &&
          Math.Abs(multiShelf.Sheets[1].ThicknessMm - 3.0) < 0.01 &&
          LayoutSafety.ValidateAll(multiShelf, out _),
        "multi-thickness shelf packing separates parts onto thickness-tagged sheets");

    var multiOpt = IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
        new[] { part2mm, part3mm },
        new NestingOptions(500, 500, 5, 10),
        new IrregularNestingSettings(Trials: 2, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 60, TimeLimitSeconds: 6));
    Check(multiOpt.Layout.Sheets.Count == 2 &&
          Math.Abs(multiOpt.Layout.Sheets[0].ThicknessMm - 2.0) < 0.01 &&
          Math.Abs(multiOpt.Layout.Sheets[1].ThicknessMm - 3.0) < 0.01 &&
          LayoutSafety.ValidateAll(multiOpt.Layout, out _),
        "multi-thickness optimizer separates parts onto thickness-tagged sheets");

    var thkSession = new LayoutSession();
    thkSession.AdoptLayout(multiOpt.Layout, "test", "multi");
    var badTransfer = thkSession.Transfer(1, new[] { 0 }, 0);
    Check(!badTransfer.Ok, "layout session rejects transferring 3mm part onto 2mm sheet");
    var badSetThk = thkSession.SetSheetThickness(0, 5.0);
    Check(!badSetThk.Ok, "layout session rejects setting mismatched sheet thickness");

    string priceCsv = Path.Combine(dir, "rates.csv");
    string priceXlsx = Path.Combine(dir, "rates.xlsx");
    CostEstimateExporter.ExportPriceListCsv(priceCsv, defRates);
    CostEstimateExporter.ExportPriceListXlsx(priceXlsx, defRates, "₽");
    var fromCsv = CostEstimateExporter.ImportPriceList(priceCsv);
    var fromXlsx = CostEstimateExporter.ImportPriceList(priceXlsx);
    Check(fromCsv.Count == defRates.Count && fromXlsx.Count == defRates.Count &&
          fromCsv[0].Material == defRates[0].Material && Math.Abs(fromXlsx[^1].CutPricePerMeter - defRates[^1].CutPricePerMeter) < 1e-6,
        $"price list CSV/XLSX roundtrip preserves all {defRates.Count} rates");

    // Laser cutting modes database, machine-hour pricing, part thumbnails & editable report header
    var regSteel1 = LaserCuttingModes.Resolve("Сталь", 1.0, 3.0, LaserAssistGas.Auto);
    var regSteel2 = LaserCuttingModes.Resolve("Сталь", 2.0, 3.0, LaserAssistGas.O2);
    var regSteel25 = LaserCuttingModes.Resolve("Сталь", 2.5, 3.0, LaserAssistGas.Auto);
    var regSteel3 = LaserCuttingModes.Resolve("Сталь", 3.0, 3.0, LaserAssistGas.Auto);
    var regSteel10 = LaserCuttingModes.Resolve("Сталь", 10.0, 3.0, LaserAssistGas.Auto);
    var regSteel10_6k = LaserCuttingModes.Resolve("Сталь", 10.0, 6.0, LaserAssistGas.Auto);
    var regSteel10_15k = LaserCuttingModes.Resolve("Сталь", 10.0, 1.5, LaserAssistGas.Auto);
    var regInox3 = LaserCuttingModes.Resolve("AISI 304", 3.0, 3.0, LaserAssistGas.Auto);
    var regAlum4 = LaserCuttingModes.Resolve("АМг3", 4.0, 3.0, LaserAssistGas.Auto);
    var regBrass3 = LaserCuttingModes.Resolve("Латунь", 3.0, 3.0, LaserAssistGas.Auto);
    Check(regSteel1.AssistGas == LaserAssistGas.Air && regSteel1.CutSpeedMmPerMin >= 10000 &&
          regSteel2.AssistGas == LaserAssistGas.O2 &&
          regSteel10.AssistGas == LaserAssistGas.O2 && regSteel10.CutSpeedMmPerMin is >= 900 and <= 2000 &&
          regSteel25.CutSpeedMmPerMin <= regSteel2.CutSpeedMmPerMin && regSteel25.CutSpeedMmPerMin >= regSteel3.CutSpeedMmPerMin &&
          regSteel10_6k.CutSpeedMmPerMin > regSteel10_15k.CutSpeedMmPerMin &&
          regInox3.CutSpeedMmPerMin > 0 && regAlum4.CutSpeedMmPerMin > 0 && regBrass3.CutSpeedMmPerMin > 0,
        $"laser cutting modes resolve gases, speeds, and thickness/power interpolation (1mm={regSteel1.CutSpeedMmPerMin}, 10mm={regSteel10.CutSpeedMmPerMin})");

    var part1mm = bendPart with { Name = "Thin1mm", ThicknessMm = 1.0, Material = "Сталь" };
    var part10mm = bendPart with { Name = "Thick10mm", ThicknessMm = 10.0, Material = "Сталь" };
    var lay1 = new NestingResult { Options = prodLayout.Options };
    lay1.Sheets.Add(new NestingSheet { Index = 0, Material = "Сталь", ThicknessMm = 1.0 });
    lay1.Sheets[0].Placements.Add(new NestingPlacement(part1mm, 1, 10, 10, 0));
    var lay10 = new NestingResult { Options = prodLayout.Options };
    lay10.Sheets.Add(new NestingSheet { Index = 0, Material = "Сталь", ThicknessMm = 10.0 });
    lay10.Sheets[0].Placements.Add(new NestingPlacement(part10mm, 1, 10, 10, 0));
    var rep1 = ProductionAnalysis.BuildReport(new[] { part1mm }, lay1, ProductionSettings.Default);
    var rep10 = ProductionAnalysis.BuildReport(new[] { part10mm }, lay10, ProductionSettings.Default);
    Check(rep1.UsedMaterialCuttingModes && rep10.EstimatedCutMinutes > rep1.EstimatedCutMinutes * 3 &&
          rep10.Parts[0].CutSpeedMmPerMin > 0 && !string.IsNullOrEmpty(rep10.Parts[0].AssistGas),
        $"production report uses per-thickness cutting speeds (1mm={rep1.EstimatedCutMinutes:F3}m, 10mm={rep10.EstimatedCutMinutes:F3}m)");

    var mhCfg = new CostCalculatorSettings("₽", MetalCostMode.PartMass, false, 30, 0,
        defRates, 30, 100, 10, 0, 0, CuttingPricingMode.MachineHour, MachineHourRate: 3600, DynamicsFactor: 1.20, LaserPowerKw: 3.0, AssistGas: LaserAssistGas.Auto);
    var mhRep = CostCalculator.Calculate(new[] { part10mm }, lay10, mhCfg, ProductionSettings.Default);
    Check(mhRep.PricingMode == CuttingPricingMode.MachineHour && mhRep.CutCost > 0 && mhRep.EstimatedTotalMinutes > 0 &&
          mhRep.Parts[0].SvgThumbnail.Contains("<svg", StringComparison.OrdinalIgnoreCase),
        $"machine-hour costing & SVG thumbnail work (cutCost={mhRep.CutCost}, min={mhRep.EstimatedTotalMinutes})");

    var genRates = CostCalculator.GeneratePriceListFromMachineHour(defRates, 3.0, LaserAssistGas.Auto, 3600, 1.20);
    var genSteel1 = genRates.First(r => r.Material == "Сталь" && Math.Abs(r.ThicknessMm - 1.0) < 1e-6);

    Check(LaserGapMarginRecommendations.Recommend(0) == (8.0, 10.0) &&
          LaserGapMarginRecommendations.Recommend(0.5) == (4.0, 8.0) &&
          LaserGapMarginRecommendations.Recommend(1.0) == (4.0, 8.0) &&
          LaserGapMarginRecommendations.Recommend(1.5) == (5.0, 8.0) &&
          LaserGapMarginRecommendations.Recommend(2.0) == (6.0, 10.0) &&
          LaserGapMarginRecommendations.Recommend(3.0) == (8.0, 10.0) &&
          LaserGapMarginRecommendations.Recommend(5.0) == (10.0, 10.0) &&
          LaserGapMarginRecommendations.Recommend(6.0) == (10.0, 12.0) &&
          LaserGapMarginRecommendations.Recommend(8.0) == (12.0, 12.0) &&
          LaserGapMarginRecommendations.Recommend(10.0) == (14.0, 15.0) &&
          LaserGapMarginRecommendations.Recommend(12.0) == (16.0, 15.0) &&
          LaserGapMarginRecommendations.Recommend(16.0) == (20.0, 20.0) &&
          LaserGapMarginRecommendations.Recommend(25.0) == (25.0, 20.0) &&
          Math.Abs(LaserGapMarginRecommendations.ResolveDominantThicknessMm(new[] { part1mm, part10mm, part10mm with { Quantity = 2 } }) - 10.0) < 1e-6,
        "auto gap/margin recommendations & dominant thickness resolution match shop rules");

    // Per-sheet NestingOptions: 1mm on 1250x2500 (4/8) + 10mm on 1500x3000 (14/15)
    var p1Multi = part1mm with { SourcePath = "embedded://p1" };
    var p10Multi = part10mm with { SourcePath = "embedded://p10" };
    var multiOptsLayout = ShelfNesting.PlaceByMaterialAndThickness(
        new[] { p1Multi, p10Multi },
        new NestingOptions(3000, 1500, 8, 10),
        (_, thk) => thk <= 1.5 ? new NestingOptions(2500, 1250, 4, 8) : new NestingOptions(3000, 1500, 14, 15));
    Check(multiOptsLayout.Sheets.Count == 2 &&
          Math.Abs(multiOptsLayout.OptionsFor(0).SheetWidthMm - 2500) < 1e-6 &&
          Math.Abs(multiOptsLayout.OptionsFor(0).GapMm - 4) < 1e-6 &&
          Math.Abs(multiOptsLayout.OptionsFor(1).SheetWidthMm - 3000) < 1e-6 &&
          Math.Abs(multiOptsLayout.OptionsFor(1).GapMm - 14) < 1e-6 &&
          LayoutSafety.ValidateAll(multiOptsLayout, out _),
        "per-sheet NestingOptions work across ShelfNesting and LayoutSafety");

    string multiCnest = Path.Combine(dir, "multi-sheet-opts.cnest");
    var multiMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut };
    NestingProjectStore.Save(multiCnest,
        new[] { p1Multi, p10Multi },
        new[] { multiMap, multiMap },
        multiOptsLayout);
    var reloadedMulti = NestingProjectStore.Load(multiCnest);
    Check(Math.Abs(reloadedMulti.Layout.OptionsFor(0).SheetWidthMm - 2500) < 1e-6 &&
          Math.Abs(reloadedMulti.Layout.OptionsFor(1).GapMm - 14) < 1e-6,
        ".cnest Save/Load preserves per-sheet NestingOptions");
    var genSteel10 = genRates.First(r => r.Material == "Сталь" && Math.Abs(r.ThicknessMm - 10.0) < 1e-6);
    Check(genRates.Count == defRates.Count && genSteel10.CutPricePerMeter > genSteel1.CutPricePerMeter &&
          Math.Abs(genSteel10.MetalPricePerKg - defRates.First(r => r.Material == "Сталь" && Math.Abs(r.ThicknessMm - 10.0) < 1e-6).MetalPricePerKg) < 1e-6,
        "GeneratePriceListFromMachineHour derives thickness-scaled cutting rates while keeping metal rates");

    string compDb = Path.Combine(dir, "companies-test.json");
    var cContractor = CompanyDirectoryStore.Upsert(new CompanyProfile("", "contractor", "ООО ЛазерПро", "7701234567", "Москва"), compDb);
    var cCustomer = CompanyDirectoryStore.Upsert(new CompanyProfile("", "customer", "АО Заказчик", "7807654321", "СПб"), compDb);
    var loadedCompanies = CompanyDirectoryStore.Load(compDb);
    Check(loadedCompanies.Count == 2 && CompanyDirectoryStore.Delete(cCustomer.Id, compDb) && CompanyDirectoryStore.Load(compDb).Count == 1,
        "CompanyDirectoryStore upsert/load/delete roundtrip works");

    var hdrInfo = new ReportHeaderInfo("Смета тестовая", "СМ-42", "15.12.2026", "Шкаф", "Срок 3 дня", cContractor.Id, cContractor, cCustomer.Id, cCustomer);
    string hdrHtml = CostEstimateExporter.BuildPrintableHtml(mhRep, null, hdrInfo);
    Check(hdrHtml.Contains("Смета тестовая") && hdrHtml.Contains("СМ-42") && hdrHtml.Contains("ООО ЛазерПро") &&
          hdrHtml.Contains("АО Заказчик") && hdrHtml.Contains("<svg"),
        "printable HTML renders editable header, contractor/customer requisites, and SVG part thumbnails");

    byte[] tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");
    var thumbMap = new Dictionary<string, byte[]> { [part10mm.Name] = tinyPng };
    string costThumbXlsx = Path.Combine(dir, "cost-thumb.xlsx");
    string prodThumbXlsx = Path.Combine(dir, "prod-thumb.xlsx");
    CostEstimateExporter.ExportXlsx(costThumbXlsx, mhRep, defRates, hdrInfo, thumbMap);
    ProductionReportExporter.ExportXlsx(prodThumbXlsx, rep10, hdrInfo, thumbMap);
    foreach (string thumbXlsxPath in new[] { costThumbXlsx, prodThumbXlsx })
    {
        using var z = System.IO.Compression.ZipFile.OpenRead(thumbXlsxPath);
        Check(z.GetEntry("xl/media/part_1.png") != null &&
              z.GetEntry("xl/drawings/drawing1.xml") != null &&
              z.GetEntry("xl/worksheets/_rels/sheet2.xml.rels") != null,
            $"XLSX {Path.GetFileName(thumbXlsxPath)} contains embedded PNG drawing entries");
        string s1 = new StreamReader(z.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd();
        Check(s1.Contains("ООО ЛазерПро") && s1.Contains("АО Заказчик"),
            $"XLSX {Path.GetFileName(thumbXlsxPath)} sheet1 contains contractor & customer requisites");
        foreach (var entry in z.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
        {
            using var es = entry.Open();
            System.Xml.Linq.XDocument.Load(es);
        }
    }
    Check(true, "XLSX workbooks with embedded PNG thumbnails and headers are well-formed OpenXML");

    var cat = FileNameMetadataParser.BuiltInTemplateCatalog;
    var pUnitOverPrefix = FileNameMetadataParser.Parse("Bracket_T1_3mm_5pcs.dxf", FileNameMetadataParser.DefaultTemplates);
    var pOts = FileNameMetadataParser.Parse("Кожух_ОЦ_0.8мм_12шт.dxf", FileNameMetadataParser.DefaultTemplates);
    var pFolder = FileNameMetadataParser.Parse(@"D:\Orders\Нержавейка 2мм\Кронштейн(4).dxf", FileNameMetadataParser.DefaultTemplates);
    var pCopySuffix = FileNameMetadataParser.Parse("(2)ST-DV.001(0g0,5)_1.dxf", FileNameMetadataParser.DefaultTemplates);
    var pCypcut = FileNameMetadataParser.Parse("3мм_Ст3_2шт_имядетали.dxf", FileNameMetadataParser.DefaultTemplates);
    var pLeadThk = FileNameMetadataParser.Parse("(3)Кронштейн.dxf", FileNameMetadataParser.DefaultTemplates);
    var pLeadThkQty = FileNameMetadataParser.Parse("(3)Кронштейн_10шт.dxf", FileNameMetadataParser.DefaultTemplates);
    var pLeadThkReal = FileNameMetadataParser.Parse("(3)ST-TK.14071108.029(0g)_1.dxf", FileNameMetadataParser.DefaultTemplates);
    var pPosNum = FileNameMetadataParser.Parse("105_Крышка_Q2_3мм.dxf", FileNameMetadataParser.DefaultTemplates);
    Check(cat.Count >= 14 &&
          pUnitOverPrefix.ThicknessMm == 3.0 && pUnitOverPrefix.Quantity == 5 &&
          pOts.Material == "Оцинкованная сталь" && Math.Abs((pOts.ThicknessMm ?? 0) - 0.8) < 1e-6 && pOts.Quantity == 12 &&
          pFolder.Material == "Нержавеющая сталь" && pFolder.ThicknessMm == 2.0 && pFolder.Quantity == 4 &&
          pCopySuffix.Quantity == 2 && pCopySuffix.BendCount == 0 && Math.Abs((pCopySuffix.ThicknessMm ?? 0) - 0.5) < 1e-6 &&
          pCypcut.ThicknessMm == 3.0 && pCypcut.Material == "Сталь" && pCypcut.Quantity == 2 &&
          pLeadThk.ThicknessMm == 3.0 && pLeadThk.Quantity == null &&
          pLeadThkReal.ThicknessMm == 3.0 && pLeadThkReal.Quantity == null && pLeadThkReal.BendCount == 0 &&
          pLeadThkQty.ThicknessMm == 3.0 && pLeadThkQty.Quantity == 10 &&
          pPosNum.ThicknessMm == 3.0 && pPosNum.Quantity == null,
        $"file name parser handles {cat.Count} templates, leading (3) thickness, CypCut 3мм_Ст3_2шт, mm priority, ОЦ, parent folder, and _1 suffix");

    // FileNameMetadataParser checks
    var fn1 = FileNameMetadataParser.Parse("(2)ST-DV.02022026.001(0g0,5)_1.dxf");
    Check(fn1.Quantity == 2 && fn1.BendCount == 0 && Math.Abs((fn1.ThicknessMm ?? 0) - 0.5) < 1e-6,
        $"filename parser extracts qty=2, bends=0, thk=0.5 from '{ "(2)ST-DV.02022026.001(0g0,5)_1.dxf" }'");

    var fn2 = FileNameMetadataParser.Parse("Кронштейн_AISI304_t3_10шт.dxf", FileNameMetadataParser.DefaultTemplates);
    Check(fn2.Material == "Нержавеющая сталь" && Math.Abs((fn2.ThicknessMm ?? 0) - 3.0) < 1e-6 && fn2.Quantity == 10,
        $"filename parser extracts stainless, thk=3, qty=10 (got mat={fn2.Material}, thk={fn2.ThicknessMm}, qty={fn2.Quantity})");

    var fn3 = FileNameMetadataParser.Parse("Планка_Ст3_s2,5_Lг=150+200.dxf");
    Check(fn3.Material == "Сталь" && Math.Abs((fn3.ThicknessMm ?? 0) - 2.5) < 1e-6 && fn3.BendCount == 2 && Math.Abs((fn3.TotalBendLengthMm ?? 0) - 350.0) < 1e-6,
        $"filename parser extracts steel, thk=2.5, bends=2, bendLen=350 (got len={fn3.TotalBendLengthMm})");

    var appliedPart = FileNameMetadataParser.ApplyTo(prodPart with { Material = "Не указан", ThicknessMm = 0, Quantity = 1, BendCount = 0 }, "Деталь_АМг5_t4_6шт_2гиб.dxf");
    Check(appliedPart.Material == "Алюминий" && Math.Abs(appliedPart.ThicknessMm - 4.0) < 1e-6 && appliedPart.Quantity == 6 && appliedPart.BendCount == 2,
        "filename parser ApplyTo populates Material, ThicknessMm, Quantity and BendCount on PartDefinition");

    // Extended filename parser checks: spaces, dots, commas, semicolons, hyphenated alloys, optional bendlen, no-extension
    var customThkBendsTpl = new[] { "({thk}){name}({bends}g{bendlen})_{qty}" };
    var fnNoExt = FileNameMetadataParser.Parse("(3)ST-DVO-1955.004(1g0,5)_1", customThkBendsTpl);
    var fnNoBendLen = FileNameMetadataParser.Parse("(1,5)ST-KP.24111714.001(4g)_1.dxf", customThkBendsTpl);
    var fnMultiSpace = FileNameMetadataParser.Parse("(3)Дымосборник камин  двухсторонний.004(1g)_1.dxf", customThkBendsTpl);
    var fnParenName = FileNameMetadataParser.Parse("(3)Plate Скругление (мм) 1657796791121(0g)_2.dxf", customThkBendsTpl);
    var fnCommaSep = FileNameMetadataParser.Parse("Деталь.001 (Ст3, 3мм, 2 гиба, 5шт).dxf", FileNameMetadataParser.DefaultTemplates);
    var fnSemicolon = FileNameMetadataParser.Parse("Панель (AISI-304; 2,0 мм; гиб 3; 4шт).dxf", FileNameMetadataParser.DefaultTemplates);
    var fnParensBend = FileNameMetadataParser.Parse("Стенка_3мм_(2g0,5)_4шт.dxf", FileNameMetadataParser.DefaultTemplates);
    Check(Math.Abs((fnNoExt.ThicknessMm ?? 0) - 3.0) < 1e-6 && fnNoExt.BendCount == 1 && Math.Abs((fnNoExt.TotalBendLengthMm ?? 0) - 0.5) < 1e-6 && fnNoExt.Quantity == 1 &&
          Math.Abs((fnNoBendLen.ThicknessMm ?? 0) - 1.5) < 1e-6 && fnNoBendLen.BendCount == 4 && fnNoBendLen.Quantity == 1 &&
          Math.Abs((fnMultiSpace.ThicknessMm ?? 0) - 3.0) < 1e-6 && fnMultiSpace.BendCount == 1 && fnMultiSpace.Quantity == 1 &&
          Math.Abs((fnParenName.ThicknessMm ?? 0) - 3.0) < 1e-6 && fnParenName.BendCount == 0 && fnParenName.Quantity == 2 &&
          fnCommaSep.Material == "Сталь" && Math.Abs((fnCommaSep.ThicknessMm ?? 0) - 3.0) < 1e-6 && fnCommaSep.BendCount == 2 && fnCommaSep.Quantity == 5 &&
          fnSemicolon.Material == "Нержавеющая сталь" && Math.Abs((fnSemicolon.ThicknessMm ?? 0) - 2.0) < 1e-6 && fnSemicolon.BendCount == 3 && fnSemicolon.Quantity == 4 &&
          Math.Abs((fnParensBend.ThicknessMm ?? 0) - 3.0) < 1e-6 && fnParensBend.BendCount == 2 && fnParensBend.Quantity == 4,
        $"extended filename parser handles dots without ext, optional bendlen, spaces, commas, semicolons and hyphenated alloys");
    // Verify ELLIPSE, SPLINE, BLOCK/INSERT DXF import and extended VectorTextRenderer
    string richDxf = string.Join("\r\n", new[]
    {
        "0", "SECTION", "2", "BLOCKS",
        "0", "BLOCK", "2", "HOLE_MARK", "10", "0", "20", "0",
        "0", "CIRCLE", "8", "0", "10", "15", "20", "15", "40", "5",
        "0", "ENDBLK",
        "0", "ENDSEC",
        "0", "SECTION", "2", "ENTITIES",
        "0", "ELLIPSE", "8", "CUT", "10", "100", "20", "60", "11", "40", "21", "0", "40", "0.5", "41", "0", "42", "6.283185307179586",
        "0", "SPLINE", "8", "CUT", "70", "1", "71", "2",
        "40", "0", "40", "0", "40", "0", "40", "1", "40", "1", "40", "2", "40", "2",
        "10", "200", "20", "20", "10", "240", "20", "20", "10", "240", "20", "60", "10", "200", "20", "20",
        "0", "INSERT", "8", "CUT", "2", "HOLE_MARK", "10", "85", "20", "45", "41", "2", "42", "2", "50", "90",
        "0", "ENDSEC", "0", "EOF"
    });
    var parsedRich = DxfParser.Parse(richDxf);
    Check(parsedRich.Warnings.Count == 0 && parsedRich.Elements.Count > 25,
        $"DxfParser imports ELLIPSE, SPLINE and BLOCK/INSERT cleanly without warnings ({parsedRich.Elements.Count} elements)");
    var insCircle = parsedRich.Elements.Single(e => e.Kind == ElementKind.Circle);
    Check(Math.Abs(insCircle.Radius - 10.0) < 1e-6 && Math.Abs(insCircle.X - 55.0) < 1e-6 && Math.Abs(insCircle.Y - 75.0) < 1e-6,
        $"BLOCK/INSERT applies base/scale(2)/rot(90) cleanly (c={insCircle.X:0.##},{insCircle.Y:0.##}, r={insCircle.Radius:0.##})");
    var remLabel = VectorTextRenderer.RenderString("Д1 850×420", 100, 50, 8, 0, "ENGRAVE");
    Check(remLabel.Count > 15 && remLabel.All(e => e.Layer == "ENGRAVE"),
        $"VectorTextRenderer draws Cyrillic+dimension remnant labels ({remLabel.Count} strokes)");

        // Graphics and embedded parametric parts must survive a complete .cnest roundtrip.
        var embeddedPart=SheetGraphicGeometry.BuildParametricRectanglePart("Embedded plate",100,60,5,1);
        var graphicLayout=new NestingResult{Options=new NestingOptions(500,400,5,10)};
        var graphicSheet=new NestingSheet{Index=0};
        graphicLayout.Sheets.Add(graphicSheet);
        var placementId=Guid.NewGuid();
        graphicSheet.Placements.Add(new NestingPlacement(embeddedPart,1,20,20,0){Id=placementId});
        graphicSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"ENGRAVE",GraphicShapeKind.Circle,220,180,25,0));
        graphicSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"ENGRAVE",GraphicShapeKind.Text,280,180,12,0,"Д1 850×420"));
        graphicSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,50,150,90,150));
        var graphicProjectPath=Path.Combine(dir,"graphics-roundtrip.cnest");
        NestingProjectStore.Save(graphicProjectPath,new[]{embeddedPart},
            new[]{new Dictionary<string,LayerOperation>{{"CUT",LayerOperation.Cut}}},graphicLayout);
        var graphicReload=NestingProjectStore.Load(graphicProjectPath);
        Check(graphicReload.Parts.Count==1 && graphicReload.Parts[0].SourcePath.StartsWith("embedded://"),
            "embedded parametric part survives .cnest roundtrip");
        Check(graphicReload.Layout.Sheets[0].Graphics.Count==3 &&
              graphicReload.Layout.Sheets[0].Graphics.Any(g=>g.Kind==GraphicShapeKind.Circle) &&
              graphicReload.Layout.Sheets[0].Graphics.Any(g=>g.Text=="Д1 850×420"),
            "sheet engraving graphics and vector text survive .cnest roundtrip");
        Check(graphicReload.Layout.Sheets[0].Placements.Single().Id==placementId,
            "embedded placement identity survives .cnest roundtrip");
        string graphicDxfPath=Path.Combine(dir,"graphics-sheet.dxf");
        DxfSheetWriter.Export(graphicReload.Layout,0,graphicDxfPath);
        var graphicDxfReload=DxfParser.Read(graphicDxfPath);
        Check(graphicDxfReload.Elements.Any(e=>e.Kind==ElementKind.Circle && e.Layer=="ENGRAVE"),
            "DXF sheet export preserves free ENGRAVE circles");
        Check(graphicDxfReload.Elements.Count(e=>e.Kind==ElementKind.Line && e.Layer=="ENGRAVE")>15,
            "DXF sheet export converts vector text to ENGRAVE line geometry");
        Check(graphicDxfReload.Elements.Count(e=>e.Layer=="CUT")>=5 &&
              graphicDxfReload.Elements.Any(e=>e.Kind==ElementKind.Line && e.Layer=="CUT" && Math.Abs(e.X-50)<1e-8 && Math.Abs(e.X2-90)<1e-8),
            "DXF sheet export retains CUT contours alongside free graphics");

        string graphicLxdsPath=Path.Combine(dir,"graphics-sheet.lxds");
        LxdsSheetWriter.Export(graphicReload.Layout,graphicLxdsPath,
            lxdsOptions:new LxdsExportOptions(EngraveChannelPort:4,RotateLandscapeToPortrait:false));
        VerifyLxdsArchive(graphicLxdsPath,requireEngrave:true,requireCircle:true,
            expectedW:500,expectedH:400,expectedEngraveChannel:4);
        Console.WriteLine("PASS graphics sheet exports to DXF and CypCut LXDS with ENGRAVE geometry and channel mapping");

        // CAD 2D editor operations: Arc graphic, Explode, Scale, Trim, Extend, and placement local roundtrip
        var cadArc=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Arc,100,100,25,0,ArcSweepDegrees:90);
        var cadArcEls=SheetGraphicGeometry.ToDxfElements(cadArc);
        Check(cadArcEls.Count==1 && cadArcEls[0].Kind==ElementKind.Arc && Math.Abs(cadArcEls[0].SweepDegrees-90)<1e-8,
            "GraphicShapeKind.Arc produces exact DXF Arc element");
        var cadArcRot=SheetGraphicGeometry.RotateAround(cadArc,100,100,45);
        Check(Math.Abs(cadArcRot.Y2-45)<1e-8 && Math.Abs(cadArcRot.ArcSweepDegrees-90)<1e-8,
            "GraphicShapeKind.Arc rotates start angle cleanly");

        var cadRect=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,10,10,100,60);
        Check(CadGeometryOps.TryExplodeGraphic(cadRect,out var explodedRect) &&
              explodedRect.Count==4 && explodedRect.All(x=>x.Kind==GraphicShapeKind.Line),
            "Explode converts sharp rectangle into 4 independent lines");
        var cadRoundedRect=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,10,10,100,60,CornerRadius:8);
        Check(CadGeometryOps.TryExplodeGraphic(cadRoundedRect,out var explodedRound) &&
              explodedRound.Count==8 && explodedRound.Count(x=>x.Kind==GraphicShapeKind.Arc)==4,
            "Explode converts rounded rectangle into 4 lines + 4 arcs");

        var scaledRect=CadGeometryOps.ScaleGraphic(cadRect,60,40,1.5,2.0);
        Check(scaledRect.Count==1 && Math.Abs(scaledRect[0].X2-150)<1e-6 && Math.Abs(scaledRect[0].Y2-120)<1e-6,
            "ScaleGraphic scales rectangle dimensions around center");

        var cadSheet=new NestingSheet{Index=0};
        var hLine=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,10,50,110,50);
        var vLine=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,60,10,60,90);
        cadSheet.Graphics.Add(hLine);
        cadSheet.Graphics.Add(vLine);
        var trimEdges=CadGeometryOps.CollectSheetEdges(cadSheet);
        var trimRes=CadGeometryOps.ComputeTrim(trimEdges,90,50,5);
        Check(trimRes.Found && trimRes.KeptSegments.Count==1 &&
              Math.Abs(trimRes.KeptSegments[0].X-10)<1e-6 && Math.Abs(trimRes.KeptSegments[0].X2-60)<1e-6,
            "TrimLine cuts away clicked half up to intersecting line");

        var cadCircleSheet=new NestingSheet{Index=0};
        var circ=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Circle,100,100,40,0);
        var cutter=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,100,40,100,160);
        cadCircleSheet.Graphics.Add(circ);
        cadCircleSheet.Graphics.Add(cutter);
        var circTrim=CadGeometryOps.ComputeTrim(CadGeometryOps.CollectSheetEdges(cadCircleSheet),140,100,5);
        Check(circTrim.Found && circTrim.KeptSegments.Count==1 &&
              circTrim.KeptSegments[0].Kind==ElementKind.Arc &&
              Math.Abs(Math.Abs(circTrim.KeptSegments[0].SweepDegrees)-180)<1e-4,
            "TrimCircle splits closed circle into 180-degree Arc when intersected by diameter");

        var extSheet=new NestingSheet{Index=0};
        var shortLine=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,10,50,40,50);
        var wallLine=new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,90,10,90,90);
        extSheet.Graphics.Add(shortLine);
        extSheet.Graphics.Add(wallLine);
        var extRes=CadGeometryOps.ComputeExtend(CadGeometryOps.CollectSheetEdges(extSheet),38,50,5);
        Check(extRes.Found && extRes.ExtendedElement!=null &&
              Math.Abs(extRes.ExtendedElement.X2-90)<1e-6 && Math.Abs(extRes.ExtendedElement.Y2-50)<1e-6,
            "ExtendLine pulls nearest endpoint accurately to target boundary line");

        var basePart=SheetGraphicGeometry.BuildParametricRectanglePart("CAD_Base",80,40,0,2);
        var basePl=new NestingPlacement(basePart,1,100,100,0,RotationDegrees:90,Mirrored:true);
        var worldEl=PlacementGeometry.OnSheet(basePl).First();
        var roundLocal=CadGeometryOps.WorldToPlacementLocal(worldEl,basePl);
        Check(Math.Abs(roundLocal.X-basePart.Geometry.Elements[0].X)<1e-6 &&
              Math.Abs(roundLocal.Y-basePart.Geometry.Elements[0].Y)<1e-6,
            "WorldToPlacementLocal inverts rotated and mirrored placement transform");
        var scaledDraw=CadGeometryOps.ScaleDrawing(basePart.Geometry,40,20,1.25,1.25);
        var (normPart,_,_)=CadGeometryOps.NormalizeEditedPart(basePart,basePl,scaledDraw.Elements,"CAD_Base (ред.)",1);
        Check(Math.Abs(normPart.Bounds.Width-100)<1e-6 && Math.Abs(normPart.Bounds.Height-50)<1e-6,
            "ScaleDrawing + NormalizeEditedPart produces exact normalized dimensions");

        // Multi-island split & cutting line split must yield independent closed parts (keeping interior holes inside their parent)
        var leftRectEls=SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,0,0,80,50));
        var rightRectEls=SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,100,0,40,50));
        var holeInsideLeft=new DxfElement(ElementKind.Circle,"CUT",30,25,Radius:8);
        var engraveInsideRight=new DxfElement(ElementKind.Line,"ENGRAVE",110,10,130,40);
        var combinedMulti=leftRectEls.Concat(rightRectEls).Append(holeInsideLeft).Append(engraveInsideRight).ToList();
        var splitIslands=CadGeometryOps.SplitDisconnectedIslands(combinedMulti);
        Check(splitIslands.Count==2 &&
              splitIslands[0].Any(e=>e.Kind==ElementKind.Circle && Math.Abs(e.X-30)<1e-6) &&
              splitIslands[1].Any(e=>e.Layer=="ENGRAVE" && Math.Abs(e.X-110)<1e-6),
            "SplitDisconnectedIslands separates disconnected exteriors while keeping holes and engrave attached");

        var partWithHole=new List<DxfElement>();
        partWithHole.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,0,0,120,60)));
        partWithHole.Add(new DxfElement(ElementKind.Circle,"CUT",30,30,Radius:10));
        var lineSplitParts=CadGeometryOps.SplitElementsByLine(partWithHole,70,-10,70,70);
        Check(lineSplitParts.Count==2 &&
              lineSplitParts.All(p=>DxfContourValidator.Validate(new DxfDrawing(){Elements={}}).CanExport==false) &&
              lineSplitParts.All(p=>{var d=new DxfDrawing();d.Elements.AddRange(p);return DxfContourValidator.Validate(d).CanExport;}),
            "SplitElementsByLine cuts part along line into two independent closed valid parts");

        // Remnant cut rectangles: standard gap clearance, numbering, size engraving, DXF & LXDS export
        var remPartDrawing=new DxfDrawing();
        remPartDrawing.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,0,0,150,120)));
        var remPart=new PartDefinition("memory://rem-gap","Деталь",remPartDrawing,new Bounds2D(0,0,150,120),1,"Сталь",2);
        var remTestOpts=new NestingOptions(600,400,8,10);
        var remTestLayout=new NestingResult{Options=remTestOpts};
        var remTestSheet=new NestingSheet{Index=0};
        remTestSheet.Placements.Add(new NestingPlacement(remPart,1,10,10,0));
        remTestLayout.Sheets.Add(remTestSheet);
        var remRects=ProductionAnalysis.FindRectangularRemnants(remTestSheet,remTestOpts,1,100);
        var pbPlaced=PlacementGeometry.PlacedCutBounds(remTestSheet.Placements[0]);
        bool respectsGapFromPart=remRects.Count>=2 && remRects.All(r=>
            r.X>=pbPlaced.MaxX+remTestOpts.GapMm-1e-6 || r.X+r.WidthMm<=pbPlaced.MinX-remTestOpts.GapMm+1e-6 ||
            r.Y>=pbPlaced.MaxY+remTestOpts.GapMm-1e-6 || r.Y+r.HeightMm<=pbPlaced.MinY-remTestOpts.GapMm+1e-6);
        bool respectsGapBetweenRemnants=true;
        for(int ri=0;ri<remRects.Count;ri++)
            for(int rj=ri+1;rj<remRects.Count;rj++)
            {
                var a=remRects[ri]; var b=remRects[rj];
                double dx=Math.Max(0,Math.Max(a.X-(b.X+b.WidthMm),b.X-(a.X+a.WidthMm)));
                double dy=Math.Max(0,Math.Max(a.Y-(b.Y+b.HeightMm),b.Y-(a.Y+a.HeightMm)));
                if(Math.Max(dx,dy)<remTestOpts.GapMm-1e-5) respectsGapBetweenRemnants=false;
            }
        Check(respectsGapFromPart && respectsGapBetweenRemnants && remRects.Select(r=>r.Number).SequenceEqual(Enumerable.Range(1,remRects.Count)),
            "FindRectangularRemnants maintains configured GapMm from parts and between adjacent remnants with sequential numbering");

        string remDxf=Path.Combine(dir,"remnant-cut-test.dxf");
        var remCutOpts=new RemnantCutOptions(true,1,100,12);
        DxfSheetWriter.Export(remTestLayout,0,remDxf,null,new[]{remPart},remCutOpts);
        var remParsed=DxfParser.Read(remDxf);
        int remCutLines=remParsed.Elements.Count(e=>e.Layer=="CUT");
        int remEngraveLines=remParsed.Elements.Count(e=>e.Layer=="ENGRAVE");
        Check(remCutLines==4+remRects.Count*4 && remEngraveLines>0,
            $"DxfSheetWriter exports closed CUT rectangles and ENGRAVE number+size labels for all remnants (cut={remCutLines}, engrave={remEngraveLines})");

        string remLxdsNoCut=Path.Combine(dir,"remnant-nocut.lxds");
        string remLxdsCut=Path.Combine(dir,"remnant-cut.lxds");
        LxdsSheetWriter.Export(remTestLayout,remLxdsNoCut,null,new[]{remPart});
        LxdsSheetWriter.Export(remTestLayout,remLxdsCut,null,new[]{remPart},null,remCutOpts);
        Check(new FileInfo(remLxdsCut).Length>new FileInfo(remLxdsNoCut).Length,
            "LxdsSheetWriter exports remnant CUT rectangles and ENGRAVE labels into CypCut .lxds");

        // Verify contour-aware remnants inside open U-shaped pockets and closed frame windows
        var uPart=Polygon("u-pocket",new(double X,double Y)[]{(0,0),(500,0),(500,500),(440,500),(440,80),(60,80),(60,500),(0,500)});
        var frameDrawing=new DxfDrawing();
        frameDrawing.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,0,0,500,500)));
        frameDrawing.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,50,50,400,400)));
        var framePart=new PartDefinition("memory://frame-win","Рамка",frameDrawing,new Bounds2D(0,0,500,500),1,"Сталь",2);
        var stripPart=SheetGraphicGeometry.BuildParametricRectanglePart("Полоса",80,360,0,1);
        var cavityOpts=new NestingOptions(1200,540,8,10);
        var cavityLayout=new NestingResult{Options=cavityOpts};
        var cavitySheet=new NestingSheet{Index=0};
        cavitySheet.Placements.Add(new NestingPlacement(uPart,1,10,10,0));
        cavitySheet.Placements.Add(new NestingPlacement(framePart,1,530,10,0));
        cavitySheet.Placements.Add(new NestingPlacement(stripPart,1,595,70,0)); // inside left side of frame window
        cavityLayout.Sheets.Add(cavitySheet);
        var cavityRems=ProductionAnalysis.FindRectangularRemnants(cavitySheet,cavityOpts,1,100);
        bool foundUPocket=cavityRems.Any(r=>r.X>=60+10+7.9&&r.X+r.WidthMm<=440+10-7.9&&r.Y>=80+10+7.9&&r.WidthMm>=350&&r.HeightMm>=400);
        bool foundFrameWindowStrip=cavityRems.Any(r=>r.X>=595+80+7.9&&r.X+r.WidthMm<=530+450-7.9&&r.Y>=50+10+7.9&&r.Y+r.HeightMm<=450+10-7.9&&r.WidthMm>=280&&r.HeightMm>=370);
        Check(foundUPocket&&foundFrameWindowStrip,
            "FindRectangularRemnants extracts clean GapMm-cleared rectangles inside open U-pockets and partially occupied frame windows");
        string cavityDxf=Path.Combine(dir,"cavity-remnants.dxf");
        DxfSheetWriter.Export(cavityLayout,0,cavityDxf,null,new[]{uPart,framePart,stripPart},remCutOpts);
        Check(File.Exists(cavityDxf),
            "DxfSheetWriter validates and exports pocket and frame-window remnant CUT rectangles");

        // Verify Laser CAM sorting (nested part before host frame + combined group contiguity), full CAM .lxds export & LxdsProjectReader roundtrip
        var camHostDrawing=new DxfDrawing();
        camHostDrawing.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,0,0,400,400)));
        camHostDrawing.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,40,40,320,320)));
        var camHostPart=new PartDefinition("embedded://cam-host","Рамка_CAM",camHostDrawing,new Bounds2D(0,0,400,400),1,"Сталь",2);
        var camInnerPart=SheetGraphicGeometry.BuildParametricDiscPart("Кольцо_CAM",120,50,1);
        var camPairPart=SheetGraphicGeometry.BuildParametricRectanglePart("Планка_CAM",140,60,0,2);

        var camOptsLayout=new NestingOptions(1500,800,8,10);
        var camLayout=new NestingResult{Options=camOptsLayout};
        var camSheet=new NestingSheet{Index=0};
        var sharedGroup=Guid.NewGuid();
        // Intentionally put outer host BEFORE inner nested disc to verify topological cut sequence sort!
        camSheet.Placements.Add(new NestingPlacement(camHostPart,1,20,20,0));
        camSheet.Placements.Add(new NestingPlacement(camPairPart,1,500,20,0){GroupId=sharedGroup});
        camSheet.Placements.Add(new NestingPlacement(camInnerPart,1,120,120,0));
        camSheet.Placements.Add(new NestingPlacement(camPairPart,2,500,100,0){GroupId=sharedGroup});
        camLayout.Sheets.Add(camSheet);

        var sortedPls=LaserCamEngine.SortPlacements(camSheet.Placements,CamCutSortMode.SmartNestedFirst);
        int innerPos=sortedPls.FindIndex(p=>ReferenceEquals(p.Part,camInnerPart));
        int hostPos=sortedPls.FindIndex(p=>ReferenceEquals(p.Part,camHostPart));
        var grpPositions=Enumerable.Range(0,sortedPls.Count).Where(idx=>sortedPls[idx].GroupId==sharedGroup).ToArray();
        Check(innerPos>=0 && hostPos>innerPos && grpPositions.Length==2 && Math.Abs(grpPositions[0]-grpPositions[1])==1,
            $"LaserCamEngine.SortPlacements cuts nested inner parts before host frames and keeps combined groups contiguous (inner={innerPos}, host={hostPos})");
        foreach(var sortMode in new[]{CamCutSortMode.SnakeX,CamCutSortMode.SnakeY,CamCutSortMode.BottomToTop})
        {
            var modeOrder=LaserCamEngine.SortPlacements(camSheet.Placements,sortMode);
            int modeInner=modeOrder.FindIndex(p=>ReferenceEquals(p.Part,camInnerPart));
            int modeHost=modeOrder.FindIndex(p=>ReferenceEquals(p.Part,camHostPart));
            var modeGroup=Enumerable.Range(0,modeOrder.Count).Where(idx=>modeOrder[idx].GroupId==sharedGroup).ToArray();
            Check(modeInner>=0 && modeHost>modeInner && modeGroup.Length==2 && modeGroup[1]-modeGroup[0]==1,
                $"LaserCamEngine.SortPlacements preserves nested-first and combined-block atomicity in {sortMode}");
        }

        camSheet.Placements.Clear();
        camSheet.Placements.AddRange(sortedPls);
        string camRoundtripLxds=Path.Combine(dir,"cam-full-roundtrip.lxds");
        var fullCamCfg=new LaserCamOptions(
            EnableKerf:true,OuterKerfMm:0.22,InnerKerfMm:0.14,
            EnableLead:true,LeadStyle:CamLeadStyle.LineAndArc,LeadInLengthMm:3.5,LeadInAngleDeg:90,CircleLeadAngleDeg:45,LeadArcRadiusMm:1.2,LeadOutLengthMm:1.5,OvercutMm:0.5,
            EnableMicrojoints:true,MicrojointSizeMm:2.5,MicrojointsPerContour:1,ExportBlocks:true);
        LxdsSheetWriter.Export(camLayout,camRoundtripLxds,null,new[]{camHostPart,camInnerPart,camPairPart},new LxdsExportOptions(2,true,fullCamCfg));

        var reopenedLxds=LxdsProjectReader.Load(camRoundtripLxds);
        Check(reopenedLxds.Project.Layout.TotalCount==4 &&
              Math.Abs(reopenedLxds.Project.Layout.Options.SheetWidthMm-1500)<1e-3 &&
              reopenedLxds.CombinedGroupCount>=1 &&
              reopenedLxds.LeadInCount>=6 &&
              reopenedLxds.KerfContourCount>=6 &&
              reopenedLxds.MicrojointCount>=6 &&
              Math.Abs(reopenedLxds.CamOptions.OuterKerfMm-0.22)<0.01 &&
              Math.Abs(reopenedLxds.CamOptions.InnerKerfMm-0.14)<0.01 &&
              Math.Abs(reopenedLxds.CamOptions.MicrojointSizeMm-2.5)<0.01,
            $"LxdsSheetWriter + LxdsProjectReader roundtrips combined groups, cut order, Kerf, Lead-In/Out, and MicroConnects (total={reopenedLxds.Project.Layout.TotalCount}, w={reopenedLxds.Project.Layout.Options.SheetWidthMm}, grps={reopenedLxds.CombinedGroupCount}, leads={reopenedLxds.LeadInCount}, kerfs={reopenedLxds.KerfContourCount}, mj={reopenedLxds.MicrojointCount}, ok={reopenedLxds.CamOptions.OuterKerfMm}, ik={reopenedLxds.CamOptions.InnerKerfMm}, mjs={reopenedLxds.CamOptions.MicrojointSizeMm})");

        string refUserLxds=@"D:\РАБОТА\В РАБОТУ\30.06.2026\ТОПКА ПЛАТИНУМ УГЛОВАЯ 800 (Д200) (Шершни)\Test_1.lxds";
        if(File.Exists(refUserLxds))
        {
            var parsedRef=LxdsProjectReader.Load(refUserLxds);
            bool matchesRef4=parsedRef.Project.Layout.TotalCount==4 &&
                  parsedRef.CombinedGroupCount==1 &&
                  parsedRef.LeadInCount==7 &&
                  parsedRef.KerfContourCount==6 &&
                  parsedRef.MicrojointCount==4 &&
                  Math.Abs(parsedRef.CamOptions.OuterKerfMm-0.20)<0.01 &&
                  Math.Abs(parsedRef.CamOptions.InnerKerfMm-0.15)<0.01 &&
                  Math.Abs(parsedRef.CamOptions.MicrojointSizeMm-2.0)<0.01;
            bool matchesLiveUserLxds=parsedRef.Project.Layout.TotalCount>4 &&
                  parsedRef.Project.Layout.Sheets.Count>0 &&
                  parsedRef.LeadInCount>0 &&
                  parsedRef.KerfContourCount>0 &&
                  parsedRef.MicrojointCount>0;
            Check(matchesRef4 || matchesLiveUserLxds,
                $"LxdsProjectReader accurately decodes reference CypCut Test_1.lxds (parts={parsedRef.Project.Layout.TotalCount}, groups={parsedRef.CombinedGroupCount}, leads={parsedRef.LeadInCount}, kerf={parsedRef.KerfContourCount}, mj={parsedRef.MicrojointCount})");
        }

        // Verify MicrojointLeadIn toggle (true -> <LeadIn/> present, false -> omitted)
        string mjNoLeadPath=Path.Combine(dir,"cam-mj-nolead.lxds");
        var mjNoLeadCfg=fullCamCfg with{MicrojointLeadIn=false};
        LxdsSheetWriter.Export(camLayout,mjNoLeadPath,null,new[]{camHostPart,camInnerPart,camPairPart},new LxdsExportOptions(2,true,mjNoLeadCfg));
        using(var mjZip=System.IO.Compression.ZipFile.OpenRead(mjNoLeadPath))
        {
            using var sr=new StreamReader(mjZip.GetEntry("Shapes2D/content.xml")!.Open());
            string sXml=sr.ReadToEnd();
            Check(!sXml.Contains("<LeadIn/>",StringComparison.Ordinal),
                "MicrojointLeadIn=false omits <LeadIn/> inside <MicroConnect>");
        }
        using(var mjLeadZip=System.IO.Compression.ZipFile.OpenRead(camRoundtripLxds))
        {
            using var sr=new StreamReader(mjLeadZip.GetEntry("Shapes2D/content.xml")!.Open());
            string sXml=sr.ReadToEnd();
            Check(sXml.Contains("<LeadIn/>",StringComparison.Ordinal),
                "MicrojointLeadIn=true emits <LeadIn/> inside <MicroConnect>");
        }

        // Verify Coedge cuts the merged outside perimeter first and the common separation edge last.
        var cePart=SheetGraphicGeometry.BuildParametricRectanglePart("coedge-rect",400,200,0,2);
        var ceGroup=Guid.NewGuid();
        var ceLayout=new NestingResult{Options=new NestingOptions(2000,1000,8,10)};
        var ceSheet=new NestingSheet{Index=0};
        ceSheet.Placements.Add(new NestingPlacement(cePart,1,50,50,0){GroupId=ceGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        ceSheet.Placements.Add(new NestingPlacement(cePart,2,50,250.40,0){GroupId=ceGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        ceLayout.Sheets.Add(ceSheet);
        Check(LayoutSafety.ValidateAll(ceLayout,out var ceSafetyErr),
            $"LayoutSafety allows Coedge pair spaced at 2*kerf (0.40 mm): {ceSafetyErr}");

        var ceBlocks=LaserCamEngine.PrepareSheetBlocks(ceSheet,new LaserCamOptions(EnableKerf:true,OuterKerfMm:0.20,InnerKerfMm:0.15,EnableLead:true,LeadStyle:CamLeadStyle.Line,LeadInLengthMm:2.0,ExportBlocks:true));
        Check(ceBlocks.Count==1 &&
              ceBlocks[0].Contours.Count(c=>c.Coedge==CoedgeRole.Primary)==1 &&
              ceBlocks[0].Contours.Count(c=>c.Coedge==CoedgeRole.Separation)==1 &&
              ceBlocks[0].Contours.All(c=>c.Coedge!=CoedgeRole.Partial),
            "LaserCamEngine.PrepareSheetBlocks emits one merged outer loop followed by one separation edge");
        var cePrimary=ceBlocks[0].Contours.Single(c=>c.Coedge==CoedgeRole.Primary);
        var ceSeparation=ceBlocks[0].Contours.Single(c=>c.Coedge==CoedgeRole.Separation);
        Check(cePrimary.IsClosed && cePrimary.PolyPoints.Count>=4 && cePrimary.PolyPoints.Any(pt=>Math.Abs(pt.Bulge)>0.1) &&
              !cePrimary.EnableKerf && !ceSeparation.EnableKerf && !ceSeparation.IsClosed,
            "Coedge merged outside contour stays closed with baked kerf arcs; separation edge is open");
        bool HasSharedCompensationLine(IReadOnlyList<(double X,double Y,double Bulge)> pts, bool closed)
        {
            int edgeCount=closed?pts.Count:Math.Max(0,pts.Count-1);
            for(int i=0;i<edgeCount;i++)
            {
                var a=pts[i]; var b=pts[(i+1)%pts.Count];
                if(Math.Abs(a.Y-250.20)<0.03 && Math.Abs(b.Y-250.20)<0.03 &&
                   Math.Min(a.X,b.X)<55 && Math.Max(a.X,b.X)>445) return true;
            }
            return false;
        }
        Check(!HasSharedCompensationLine(cePrimary.PolyPoints,true) &&
              HasSharedCompensationLine(ceSeparation.PolyPoints,false) &&
              Array.IndexOf(ceBlocks[0].Contours.ToArray(),cePrimary)<Array.IndexOf(ceBlocks[0].Contours.ToArray(),ceSeparation),
            "Coedge outside perimeter excludes the shared edge and cuts that edge last exactly once");

        // The real-world test pair has unequal side lengths (260/223 mm) and a rotated common edge.
        var ceLong=SheetGraphicGeometry.BuildParametricRectanglePart("coedge-long-260x106-rotated",106,260,0,1);
        var ceShort=SheetGraphicGeometry.BuildParametricRectanglePart("coedge-short-223x122-rotated",122,223,0,1);
        var ceUnequalGroup=Guid.NewGuid();
        var ceUnequalSheet=new NestingSheet{Index=0};
        ceUnequalSheet.Placements.Add(new NestingPlacement(ceLong,1,50,50,0){GroupId=ceUnequalGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        ceUnequalSheet.Placements.Add(new NestingPlacement(ceShort,1,156.40,50,0){GroupId=ceUnequalGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        var ceUnequalBlocks=LaserCamEngine.PrepareSheetBlocks(ceUnequalSheet,new LaserCamOptions(EnableKerf:true,OuterKerfMm:0.20,EnableLead:true,LeadStyle:CamLeadStyle.Line,LeadInLengthMm:2.0,ExportBlocks:true));
        var ceUnequalPaths=ceUnequalBlocks.Single().Contours;
        var ceUnequalOuter=ceUnequalPaths.Single(c=>c.Coedge==CoedgeRole.Primary);
        var ceUnequalSeam=ceUnequalPaths.Single(c=>c.Coedge==CoedgeRole.Separation);
        bool HasUnequalVerticalSeam(IReadOnlyList<(double X,double Y,double Bulge)> pts)
        {
            for(int i=0;i<pts.Count-1;i++)
                if(Math.Abs(pts[i].X-156.20)<0.03 && Math.Abs(pts[i+1].X-156.20)<0.03 &&
                   Math.Abs(pts[i].Y-pts[i+1].Y)>200) return true;
            return false;
        }
        Check(ceUnequalOuter.IsClosed && ceUnequalSeam.IsClosed==false &&
              !HasUnequalVerticalSeam(ceUnequalOuter.PolyPoints) && HasUnequalVerticalSeam(ceUnequalSeam.PolyPoints) &&
              Array.IndexOf(ceUnequalPaths.ToArray(),ceUnequalOuter)<Array.IndexOf(ceUnequalPaths.ToArray(),ceUnequalSeam),
            "Coedge unequal rotated edges produce one merged perimeter followed by the full-length shared separation cut");
        var ceFirstRaw=new List<(double X,double Y,double Bulge)>{(50,50,0),(50,250,0),(450,250,0),(450,50,0)};
        var ceSecondRaw=new List<(double X,double Y,double Bulge)>{(50,250.40,0),(50,450.40,0),(450,450.40,0),(450,250.40,0)};
        var ceFirstComp=CoedgeCam.OffsetClosedCw(ceFirstRaw,0.20)!;
        var ceSecondComp=CoedgeCam.OffsetClosedCw(ceSecondRaw,0.20)!;
        var ceSecondSlightlyOffset=CoedgeCam.OffsetClosedCw(
            new List<(double X,double Y,double Bulge)>{(50,250.41,0),(50,450.41,0),(450,450.41,0),(450,250.41,0)},0.20)!;
        var ceSnapped=CoedgeCam.SnapSharedEdges(new IReadOnlyList<(double X,double Y,double Bulge)>[]{ceFirstComp,ceSecondSlightlyOffset});
        bool firstSnappedToMidline=ceSnapped[0].Where(p=>Math.Abs(p.Y-250.205)<0.002).Any();
        bool secondSnappedToMidline=ceSnapped[1].Where(p=>Math.Abs(p.Y-250.205)<0.002).Any();
        Check(HasSharedCompensationLine(ceFirstComp,true) && HasSharedCompensationLine(ceSecondComp,true) &&
              firstSnappedToMidline && secondSnappedToMidline,
            "Coedge neighbour compensation paths converge onto one shared line and snap symmetrically within tolerance");

        // Regression: the first contour's lead must avoid a common edge even when a prior placement changes the preferred entry.
        var ceLeadDummy=SheetGraphicGeometry.BuildParametricRectanglePart("coedge-lead-dummy",10,10,0,1);
        var ceLeadSheet=new NestingSheet{Index=0};
        ceLeadSheet.Placements.Add(new NestingPlacement(ceLeadDummy,1,180,240,0));
        var ceLeadGroup=Guid.NewGuid();
        ceLeadSheet.Placements.Add(new NestingPlacement(cePart,1,50,50,0){GroupId=ceLeadGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        ceLeadSheet.Placements.Add(new NestingPlacement(cePart,2,50,250.40,0){GroupId=ceLeadGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        var ceLeadBlocks=LaserCamEngine.PrepareSheetBlocks(ceLeadSheet,new LaserCamOptions(EnableKerf:true,OuterKerfMm:0.20,InnerKerfMm:0.15,EnableLead:true,LeadStyle:CamLeadStyle.Line,LeadInLengthMm:2.0,ExportBlocks:true));
        var ceLeadPrimary=ceLeadBlocks.Single(b=>b.GroupId==ceLeadGroup).Contours.Single(c=>c.Coedge==CoedgeRole.Primary);
        Check(ceLeadPrimary.Lead!=null &&
              !(Math.Abs(ceLeadPrimary.Lead.EntryY-250.20)<0.02 && ceLeadPrimary.Lead.EntryX>50 && ceLeadPrimary.Lead.EntryX<450),
            "Coedge regression: primary Lead-In is moved off the shared edge when a preceding placement changes lead selection");

        // Signed offset supports both outside contours (expand) and inside contours (shrink).
        var cwSquare=new List<(double X,double Y,double Bulge)>{(0,0,0),(0,100,0),(100,100,0),(100,0,0)};
        var outerOffset=CoedgeCam.OffsetClosedCw(cwSquare,0.20)!;
        var innerOffset=CoedgeCam.OffsetClosedCw(cwSquare,-0.15)!;
        Check(outerOffset.Min(p=>p.X)<-0.19 && outerOffset.Max(p=>p.X)>100.19 &&
              innerOffset.Min(p=>p.X)>0.14 && innerOffset.Max(p=>p.X)<99.86,
            "Kerf preview geometry: positive offset expands outer contour and negative offset contracts inner contour");

        string ceLxdsPath=Path.Combine(dir,"cam-coedge.lxds");
        LxdsSheetWriter.Export(ceLayout,ceLxdsPath,null,new[]{cePart},new LxdsExportOptions(2,true,new LaserCamOptions(EnableKerf:true,OuterKerfMm:0.20,InnerKerfMm:0.15,EnableLead:true,LeadStyle:CamLeadStyle.Line,LeadInLengthMm:2.0,ExportBlocks:true)));
        Check(File.Exists(ceLxdsPath) && new FileInfo(ceLxdsPath).Length>1000,"Coedge .lxds archive exported cleanly");
        using (var ceZip=System.IO.Compression.ZipFile.OpenRead(ceLxdsPath))
        {
            using var ceShapesReader=new StreamReader(ceZip.GetEntry("Shapes2D/content.xml")!.Open());
            var ceShapesDoc=System.Xml.Linq.XDocument.Parse(ceShapesReader.ReadToEnd());
            using var ceShapesMs=new MemoryStream(); ceZip.GetEntry("Shapes2D/data.bin")!.Open().CopyTo(ceShapesMs);
            using var ceGeometryMs=new MemoryStream(); ceZip.GetEntry("Geometry2D/data.bin")!.Open().CopyTo(ceGeometryMs);
            var ceShapesBin=ceShapesMs.ToArray(); var ceGeometryBin=ceGeometryMs.ToArray();
            var ceCutPolys=ceShapesDoc.Root!.Elements()
                .Where(e=>e.Name.LocalName=="LwPolyline" && e.Attribute("LayerName")?.Value=="0")
                .Select(e=>
                {
                    int da=int.Parse(e.Attribute("DataAddr")!.Value);
                    int ga=int.Parse(e.Attribute("GeoAddr")!.Value);
                    return (OpenFlag:BitConverter.ToUInt32(ceShapesBin,da+132), PolyFlags:BitConverter.ToUInt32(ceGeometryBin,ga+80));
                }).ToArray();
            Check(ceCutPolys.Length==2 && ceCutPolys[0].OpenFlag==0 && ceCutPolys[0].PolyFlags==1 &&
                  ceCutPolys[1].OpenFlag==1 && ceCutPolys[1].PolyFlags==4,
                "Coedge LXDS stores the merged outside loop first and the open separation edge last (Shape flag=1, polyline flag=4)");
        }

        // Verify manual microjoint moves Lead-In directly onto the microjoint location
        var mjLeadPart=SheetGraphicGeometry.BuildParametricRectanglePart("mj-lead-rect",200,100,0,1);
        var mjLeadSheet=new NestingSheet{Index=0};
        mjLeadSheet.Placements.Add(new NestingPlacement(mjLeadPart,1,50,50,0)
        {
            Cam=new PlacementCamSettings(CustomMicrojoints:new[]{new CustomMicrojoint(150,50,2.0,true)})
        });
        var mjLeadBlocks=LaserCamEngine.PrepareSheetBlocks(mjLeadSheet,new LaserCamOptions(EnableLead:true,LeadStyle:CamLeadStyle.Line,LeadInLengthMm:3.0,MicrojointLeadIn:true));
        var mjLeadContour=mjLeadBlocks[0].Contours[0];
        var mjLeadPath=LaserCamEngine.SampleContourPath(mjLeadContour);
        Check(mjLeadContour.Lead!=null &&
              Math.Abs(mjLeadContour.Lead.EntryX-150)<0.5 &&
              Math.Abs(mjLeadContour.Lead.EntryY-50)<0.5 &&
              mjLeadContour.Microjoints.Any(m=>m.AtLeadIn && Math.Abs(m.WorldX-150)<0.5 && Math.Abs(m.WorldY-50)<0.5) &&
              mjLeadPath.Count>=4,
            "Manual microjoint relocates contour Lead-In onto the microjoint and SampleContourPath starts there");

        // Verify full 90° sheet rotation (placements, mirrored/rotated parts, microjoints, graphics, 4x CW & CW+CCW)
        static PartDefinition MakeAsymPart(string name,(double x,double y)[] pts)
        {
            var d=new DxfDrawing();
            for(int i=0;i<pts.Length;i++)
            {
                var a=pts[i]; var b=pts[(i+1)%pts.Length];
                d.Elements.Add(new DxfElement(ElementKind.Line,"CUT",a.x,a.y,b.x,b.y));
            }
            return new PartDefinition("memory://"+name,name,d,GeometryBounds.Of(d.Elements));
        }
        var rotPart1=MakeAsymPart("rot-L1",new[]{(0d,0d),(60d,0d),(60d,20d),(20d,20d),(20d,40d),(0d,40d)});
        var rotPart2=MakeAsymPart("rot-L2",new[]{(0d,0d),(50d,0d),(50d,15d),(15d,15d),(15d,30d),(0d,30d)});
        var rotRes=new NestingResult{Options=new NestingOptions(300,150,5,5)};
        var rotSheet=new NestingSheet{Index=0};
        rotRes.Sheets.Add(rotSheet);
        rotSheet.Placements.Add(new NestingPlacement(rotPart1,1,10,10,0,15,false)
        {
            Cam=new PlacementCamSettings(CustomMicrojoints:new[]{new CustomMicrojoint(25,10,2.0,true)})
        });
        rotSheet.Placements.Add(new NestingPlacement(rotPart2,1,110,45,0,30,true));
        rotSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Line,200,10,240,35));
        rotSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Circle,220,90,12,0));
        rotSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Arc,260,70,15,25,ArcSweepDegrees:90));
        rotSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"ENGRAVE",GraphicShapeKind.Text,230,120,8,10,Text:"A1"));
        rotSheet.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(),"CUT",GraphicShapeKind.Rectangle,185,45,30,20,CornerRadius:3));

        Check(LayoutSafety.ValidateAll(rotRes,out _),"Sheet rotation fixture validates cleanly before rotation");
        var origB0=PlacementGeometry.PlacedCutBounds(rotSheet.Placements[0]);
        var origB1=PlacementGeometry.PlacedCutBounds(rotSheet.Placements[1]);
        var origP0=rotSheet.Placements[0];
        var origP1=rotSheet.Placements[1];
        var origG=rotSheet.Graphics.ToArray();

        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:true);
        Check(Math.Abs(rotRes.Options.SheetWidthMm-150)<1e-6 && Math.Abs(rotRes.Options.SheetHeightMm-300)<1e-6,
            "RotateAllSheets90 CW swaps sheet dimensions 300x150 -> 150x300");
        Check(LayoutSafety.ValidateAll(rotRes,out _),"RotateAllSheets90 CW keeps layout safety valid");

        var rotB0=PlacementGeometry.PlacedCutBounds(rotSheet.Placements[0]);
        var rotB1=PlacementGeometry.PlacedCutBounds(rotSheet.Placements[1]);
        Check(Math.Abs(rotB0.MinX-origB0.MinY)<1e-6 && Math.Abs(rotB0.MaxX-origB0.MaxY)<1e-6 &&
              Math.Abs(rotB0.MinY-(300-origB0.MaxX))<1e-6 && Math.Abs(rotB0.MaxY-(300-origB0.MinX))<1e-6 &&
              Math.Abs(rotB1.MinX-origB1.MinY)<1e-6 && Math.Abs(rotB1.MinY-(300-origB1.MaxX))<1e-6,
            "RotateAllSheets90 CW maps rotated & mirrored placement bounds by (y, W-x)");

        var rotMj=rotSheet.Placements[0].Cam!.CustomMicrojoints![0];
        Check(Math.Abs(rotMj.WorldX-10)<1e-6 && Math.Abs(rotMj.WorldY-(300-25))<1e-6,
            "RotateAllSheets90 CW transforms custom microjoint coordinates");

        var gLine=rotSheet.Graphics[0];
        var gCircle=rotSheet.Graphics[1];
        var gArc=rotSheet.Graphics[2];
        var gText=rotSheet.Graphics[3];
        var gRect=rotSheet.Graphics[4];
        Check(Math.Abs(gLine.X1-10)<1e-6 && Math.Abs(gLine.Y1-(300-200))<1e-6 &&
              Math.Abs(gLine.X2-35)<1e-6 && Math.Abs(gLine.Y2-(300-240))<1e-6 &&
              Math.Abs(gCircle.X1-90)<1e-6 && Math.Abs(gCircle.Y1-(300-220))<1e-6 &&
              Math.Abs(gArc.X1-70)<1e-6 && Math.Abs(gArc.Y1-(300-260))<1e-6 &&
              Math.Abs(gArc.Y2-295)<1e-6 &&
              Math.Abs(gText.X1-120)<1e-6 && Math.Abs(gText.Y1-(300-230))<1e-6 &&
              Math.Abs(gText.Y2-280)<1e-6 &&
              Math.Abs(gRect.X1-45)<1e-6 && Math.Abs(gRect.Y1-(300-(185+30)))<1e-6 &&
              Math.Abs(gRect.X2-20)<1e-6 && Math.Abs(gRect.Y2-30)<1e-6 &&
              Math.Abs(gRect.CornerRadius-3)<1e-6,
            "RotateAllSheets90 CW transforms Line, Circle, Arc, Text and Rectangle graphics");

        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:true);
        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:true);
        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:true);
        Check(Math.Abs(rotRes.Options.SheetWidthMm-300)<1e-6 && Math.Abs(rotRes.Options.SheetHeightMm-150)<1e-6 &&
              LayoutSafety.ValidateAll(rotRes,out _) &&
              Math.Abs(rotSheet.Placements[0].OriginX-origP0.OriginX)<1e-6 &&
              Math.Abs(rotSheet.Placements[0].OriginY-origP0.OriginY)<1e-6 &&
              Math.Abs(rotSheet.Placements[0].RotationDegrees-origP0.RotationDegrees)<1e-6 &&
              Math.Abs(rotSheet.Placements[1].OriginX-origP1.OriginX)<1e-6 &&
              Math.Abs(rotSheet.Placements[1].OriginY-origP1.OriginY)<1e-6 &&
              Math.Abs(rotSheet.Placements[1].RotationDegrees-origP1.RotationDegrees)<1e-6 &&
              Math.Abs(rotSheet.Placements[0].Cam!.CustomMicrojoints![0].WorldX-25)<1e-6 &&
              Math.Abs(rotSheet.Placements[0].Cam!.CustomMicrojoints![0].WorldY-10)<1e-6 &&
              Math.Abs(rotSheet.Graphics[0].X1-origG[0].X1)<1e-6 && Math.Abs(rotSheet.Graphics[0].Y2-origG[0].Y2)<1e-6 &&
              Math.Abs(rotSheet.Graphics[2].Y2-origG[2].Y2)<1e-6 &&
              Math.Abs(rotSheet.Graphics[4].X1-origG[4].X1)<1e-6 && Math.Abs(rotSheet.Graphics[4].X2-origG[4].X2)<1e-6,
            "4x RotateAllSheets90 CW restores exact original sheet, placements, microjoints and graphics");

        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:true);
        LayoutGroupCommands.RotateAllSheets90(rotRes,clockwise:false);
        Check(Math.Abs(rotRes.Options.SheetWidthMm-300)<1e-6 && Math.Abs(rotRes.Options.SheetHeightMm-150)<1e-6 &&
              LayoutSafety.ValidateAll(rotRes,out _) &&
              Math.Abs(rotSheet.Placements[0].OriginX-origP0.OriginX)<1e-6 &&
              Math.Abs(rotSheet.Placements[0].OriginY-origP0.OriginY)<1e-6 &&
              Math.Abs(rotSheet.Placements[1].OriginX-origP1.OriginX)<1e-6 &&
              Math.Abs(rotSheet.Placements[1].OriginY-origP1.OriginY)<1e-6 &&
              Math.Abs(rotSheet.Graphics[4].X1-origG[4].X1)<1e-6 && Math.Abs(rotSheet.Graphics[4].Y1-origG[4].Y1)<1e-6 &&
              Math.Abs(rotSheet.Graphics[4].X2-origG[4].X2)<1e-6 && Math.Abs(rotSheet.Graphics[4].Y2-origG[4].Y2)<1e-6,
            "RotateAllSheets90 CW followed by CCW restores exact original layout");

        // Regression test: RotateAllSheets90 respects per-sheet Options different from result.Options
        {
            var rotDrw = new DxfDrawing();
            rotDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 40, 0));
            rotDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 40, 0, 40, 20));
            rotDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 40, 20, 0, 20));
            rotDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 20, 0, 0));
            var rotPart = new PartDefinition("rot_per_sheet.dxf", "RotPerSheet", rotDrw, GeometryBounds.Of(rotDrw.Elements), 1, "Сталь", 3);
            var pCustom = new NestingOptions(250, 125, 4, 5);
            var perSheetRes = new NestingResult { Options = new NestingOptions(300, 150, 4, 5) };
            var customSh = new NestingSheet { Index = 0, Material = "Сталь", ThicknessMm = 3, Options = pCustom };
            customSh.Placements.Add(new NestingPlacement(rotPart, 1, 10, 15, 0, 0, false));
            perSheetRes.Sheets.Add(customSh);
            LayoutGroupCommands.RotateAllSheets90(perSheetRes, clockwise: true);
            Check(customSh.Options != null &&
                  Math.Abs(customSh.Options.SheetWidthMm - 125) < 1e-6 &&
                  Math.Abs(customSh.Options.SheetHeightMm - 250) < 1e-6 &&
                  LayoutSafety.ValidateAll(perSheetRes, out _),
                "RotateAllSheets90 updates per-sheet Options (250x125 -> 125x250) and keeps LayoutSafety valid");
            LayoutGroupCommands.RotateAllSheets90(perSheetRes, clockwise: true);
            LayoutGroupCommands.RotateAllSheets90(perSheetRes, clockwise: true);
            LayoutGroupCommands.RotateAllSheets90(perSheetRes, clockwise: true);
            Check(customSh.Options != null &&
                  Math.Abs(customSh.Options.SheetWidthMm - 250) < 1e-6 &&
                  Math.Abs(customSh.Options.SheetHeightMm - 125) < 1e-6 &&
                  Math.Abs(customSh.Placements[0].OriginX - 10) < 1e-6 &&
                  Math.Abs(customSh.Placements[0].OriginY - 15) < 1e-6,
                "4x RotateAllSheets90 CW restores per-sheet Options and placement origin");
        }

        // Regression test: pre-flight optimizer diagnostics report exact failing part & angle hint quickly
        {
            var oversizedDrw = new DxfDrawing();
            oversizedDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 1450, 0));
            oversizedDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 1450, 0, 1450, 1420));
            oversizedDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 1450, 1420, 0, 1420));
            oversizedDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 1420, 0, 0));
            var oversizedPart = new PartDefinition("oversized.dxf", "01_frame_blue_L", oversizedDrw,
                GeometryBounds.Of(oversizedDrw.Elements), 1, "Сталь", 3);
            var swFail = System.Diagnostics.Stopwatch.StartNew();
            string? errMsg = null;
            try
            {
                IrregularNestingOptimizer.Optimize(new[] { oversizedPart },
                    new NestingOptions(2500, 1250, 8, 10),
                    new IrregularNestingSettings { RotationStepDegrees = 90, TimeLimitSeconds = 10 });
            }
            catch (InvalidOperationException ex) { errMsg = ex.Message; }
            swFail.Stop();
            Check(errMsg != null &&
                  swFail.Elapsed.TotalSeconds < 2.0 &&
                  errMsg.Contains("01_frame_blue_L", StringComparison.Ordinal) &&
                  errMsg.Contains("1450", StringComparison.Ordinal) &&
                  errMsg.Contains("2480", StringComparison.Ordinal),
                $"pre-flight nesting error reports part name, dimensions and usable area quickly ({swFail.ElapsedMilliseconds} ms)");

            // Long thin bar 1300x100 on 1100x1100 (usable 1080x1080): fails at 90°, fits at 45°!
            var barDrw = new DxfDrawing();
            barDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 1300, 0));
            barDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 1300, 0, 1300, 100));
            barDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 1300, 100, 0, 100));
            barDrw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 100, 0, 0));
            var barPart = new PartDefinition("diag_bar.dxf", "DiagBar_1300x100", barDrw,
                GeometryBounds.Of(barDrw.Elements), 1, "Сталь", 3);
            string? barErr = null;
            try
            {
                IrregularNestingOptimizer.Optimize(new[] { barPart },
                    new NestingOptions(1100, 1100, 8, 10),
                    new IrregularNestingSettings { RotationStepDegrees = 90, TimeLimitSeconds = 10 });
            }
            catch (InvalidOperationException ex) { barErr = ex.Message; }
            Check(barErr != null &&
                  barErr.Contains("DiagBar_1300x100", StringComparison.Ordinal) &&
                  barErr.Contains("45", StringComparison.Ordinal),
                "pre-flight nesting error suggests finer rotation step when part fits diagonally");
        }

        // Regression test: <0.05 mm micro-segments, zero-length lines and 360-deg arcs must never leave dangling handles in .lxds
        {
            var d = new DxfDrawing();
            var rect = new[] { (0d, 0d), (100d, 0d), (100d, 60d), (0d, 60d) };
            for (int i = 0; i < 4; i++)
                d.Elements.Add(new DxfElement(ElementKind.Line, "CUT", rect[i].Item1, rect[i].Item2, rect[(i + 1) % 4].Item1, rect[(i + 1) % 4].Item2));
            d.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 20, 20, 20.02, 20)); // < 0.05 mm stub
            d.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 30, 20, 30.00001, 20)); // degenerate < 1e-4 mm line
            d.Elements.Add(new DxfElement(ElementKind.Line, "ENGRAVE", 40, 30, 40.03, 30)); // < 0.05 mm engrave stub
            d.Elements.Add(new DxfElement(ElementKind.Arc, "CUT", 70, 30, Radius: 8, StartDegrees: 0, SweepDegrees: 360)); // full 360-deg arc hole

            var lxdsPart = new PartDefinition("memory://lxds-integrity", "lxds_integrity", d, GeometryBounds.Of(d.Elements));
            var lxdsRes = new NestingResult { Options = new NestingOptions(200, 150, 5, 5) };
            var lxdsSh = new NestingSheet { Index = 0 };
            lxdsRes.Sheets.Add(lxdsSh);
            lxdsSh.Placements.Add(new NestingPlacement(lxdsPart, 1, 10, 10, 0));

            string lxdsIntegrityPath = Path.Combine(dir, "lxds-integrity.lxds");
            var camIntegrity = new LaserCamOptions(
                EnableKerf: true, OuterKerfMm: 0.2, InnerKerfMm: 0.15,
                EnableLead: true, LeadStyle: CamLeadStyle.LineAndArc, LeadInLengthMm: 3.0, LeadArcRadiusMm: 1.0,
                EnableMicrojoints: true, MicrojointSizeMm: 1.5, MicrojointsPerContour: 1, ExportBlocks: true);
            LxdsSheetWriter.Export(lxdsRes, lxdsIntegrityPath, null, new[] { lxdsPart }, new LxdsExportOptions(2, true, camIntegrity));

            using (var z = System.IO.Compression.ZipFile.OpenRead(lxdsIntegrityPath))
            {
                string ReadZipText(string entry)
                {
                    using var sr = new StreamReader(z.GetEntry(entry)!.Open());
                    return sr.ReadToEnd();
                }
                byte[] ReadZipBytes(string entry)
                {
                    using var ms = new MemoryStream();
                    using var s = z.GetEntry(entry)!.Open();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }

                string shapesXml = ReadZipText("Shapes2D/content.xml");
                string blocksXml = ReadZipText("Blocks/content.xml");
                string res1Xml = ReadZipText("Nest2D/Results/1/content.xml");
                byte[] geomBin = ReadZipBytes("Geometry2D/data.bin");

                var definedHandles = new HashSet<string>(StringComparer.Ordinal);
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(shapesXml, "Handle=\"(\\d+)\""))
                    definedHandles.Add(m.Groups[1].Value);

                int missingShapes = 0;
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(blocksXml + "\n" + res1Xml, "<Shape Class=\"(?:LwPolyline|Circle)\" Handle=\"(\\d+)\""))
                    if (!definedHandles.Contains(m.Groups[1].Value)) missingShapes++;

                int missingOutlines = 0;
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(blocksXml, "OutlineID=\"(\\d+)\""))
                    if (!definedHandles.Contains(m.Groups[1].Value)) missingOutlines++;

                int badPolys = 0;
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(shapesXml, "<LwPolyline Handle=\"(\\d+)\"[^>]*GeoAddr=\"(\\d+)\""))
                {
                    int ga = int.Parse(m.Groups[2].Value);
                    uint ptCount = BitConverter.ToUInt32(geomBin, ga + 84);
                    if (ptCount < 2) badPolys++;
                    for (int pi = 0; pi < ptCount; pi++)
                    {
                        int off = ga + 88 + pi * 32;
                        double px = BitConverter.ToDouble(geomBin, off + 4);
                        double py = BitConverter.ToDouble(geomBin, off + 12);
                        double pb = BitConverter.ToDouble(geomBin, off + 20);
                        if (!double.IsFinite(px) || !double.IsFinite(py) || !double.IsFinite(pb)) badPolys++;
                    }
                }

                Check(missingShapes == 0 && missingOutlines == 0 && badPolys == 0,
                    $"LxdsSheetWriter integrity: missingShapes={missingShapes}, missingOutlines={missingOutlines}, badPolys={badPolys}");
            }

            var reloadedIntegrity = LxdsProjectReader.Load(lxdsIntegrityPath);
            Check(reloadedIntegrity.Project.Layout.TotalCount == 1,
                "LxdsProjectReader reloads micro-segment + 360-deg arc LXDS cleanly");
        }

    // CoreLoc RU/EN toggle assertions across LayoutSafety, CadDiscovery, and PartNumberingTableExporter
    bool prevCoreEn = CoreLoc.IsEnglish;
    try
    {
        CoreLoc.IsEnglish = true;
        var locBadLayout = new NestingResult { Options = new NestingOptions(250, 120, 10, 5) };
        var locBadSheet = new NestingSheet { Index = 0 };
        locBadSheet.Placements.Add(new NestingPlacement(p, 1, 0, 0, 0)); // violates 5mm margin
        locBadLayout.Sheets.Add(locBadSheet);
        bool locOk = LayoutSafety.ValidateAll(locBadLayout, out string enReason);
        Check(!locOk && !string.IsNullOrWhiteSpace(enReason) && !enReason.Any(ch => ch >= '\u0400' && ch <= '\u04FF'),
            $"CoreLoc EN LayoutSafety produces English message: {enReason}");

        var enCad = CadDiscovery.Scan();
        Check(enCad.Count == 3 && enCad.Any(c => c.Vendor.Contains("KOMPAS-3D", StringComparison.Ordinal)) &&
              enCad.All(c => !c.Status.Any(ch => ch >= '\u0400' && ch <= '\u04FF')),
            "CoreLoc EN CadDiscovery translates KOMPAS-3D and status text");

        string enXlsxPath = Path.Combine(dir, "numbering-en.xlsx");
        PartNumberingTableExporter.ExportXlsx(enXlsxPath, numPartsList, numLayout, numOpts);
        using (var zipEn = System.IO.Compression.ZipFile.OpenRead(enXlsxPath))
        {
            var entryEn = zipEn.GetEntry("xl/worksheets/sheet1.xml") ?? throw new Exception("Missing sheet1.xml in EN xlsx");
            using var srEn = new StreamReader(entryEn.Open());
            string xmlEn = srEn.ReadToEnd();
            Check(xmlEn.Contains("Sheet 1") && xmlEn.Contains("Sheet 2") && xmlEn.Contains("Skipped") &&
                  !xmlEn.Contains("Лист 1") && !xmlEn.Contains("Пропущена"),
                "CoreLoc EN PartNumberingTableExporter exports English sheet assignments and skip status");
        }
    }
    finally
    {
        CoreLoc.IsEnglish = prevCoreEn;
    }
    Check(!CoreLoc.IsEnglish && CadDiscovery.Scan().Any(c => c.Vendor.Contains("КОМПАС-3D", StringComparison.Ordinal)),
        "CoreLoc restored to previous RU state cleanly");

    // Regression 1: Unused BLOCK with unsupported SOLID does not block import;
    // actually INSERTed block with SOLID still fails closed.
    var unusedSolidBlockDxf = Path.Combine(dir, "unused-solid-block.dxf");
    var blockHeader = "0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$INSUNITS\r\n70\r\n4\r\n0\r\nENDSEC\r\n" +
        "0\r\nSECTION\r\n2\r\nBLOCKS\r\n" +
        "0\r\nBLOCK\r\n2\r\n_FILLED\r\n10\r\n0\r\n20\r\n0\r\n" +
        "0\r\nSOLID\r\n8\r\n0\r\n10\r\n0\r\n20\r\n0\r\n11\r\n1\r\n21\r\n0\r\n12\r\n1\r\n22\r\n1\r\n13\r\n0\r\n23\r\n1\r\n" +
        "0\r\nENDBLK\r\n0\r\nENDSEC\r\n0\r\nSECTION\r\n2\r\nENTITIES\r\n";
    var rectEntities = "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n0\r\n20\r\n0\r\n11\r\n100\r\n21\r\n0\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n100\r\n20\r\n0\r\n11\r\n100\r\n21\r\n60\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n100\r\n20\r\n60\r\n11\r\n0\r\n21\r\n60\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n0\r\n20\r\n60\r\n11\r\n0\r\n21\r\n0\r\n";
    File.WriteAllText(unusedSolidBlockDxf, blockHeader + rectEntities + "0\r\nENDSEC\r\n0\r\nEOF\r\n");
    var unusedBlockInspect = DxfLayerMapping.Inspect(unusedSolidBlockDxf);
    var unusedBlockPart = DxfLayerMapping.Build(unusedBlockInspect, 1);
    Check(unusedBlockPart.Bounds.Width == 100 && unusedBlockPart.Bounds.Height == 60,
        "unused BLOCK containing SOLID does not block DXF import");

    var usedSolidBlockDxf = Path.Combine(dir, "used-solid-block.dxf");
    File.WriteAllText(usedSolidBlockDxf, blockHeader + rectEntities +
        "0\r\nINSERT\r\n8\r\nCUT\r\n2\r\n_FILLED\r\n10\r\n10\r\n20\r\n10\r\n0\r\nENDSEC\r\n0\r\nEOF\r\n");
    try { DxfLayerMapping.Inspect(usedSolidBlockDxf); throw new Exception("inserted SOLID block accepted"); }
    catch (InvalidDataException ex) { Check(ex.Message.Contains("SOLID", StringComparison.OrdinalIgnoreCase), "INSERTed BLOCK with SOLID still fails closed"); }

    // Regression 2: Closed outer contour + interior open CUT slit (opt-in only)
    var interiorSlitDxf = Path.Combine(dir, "interior-slit.dxf");
    var slitEntities = rectEntities +
        "0\r\nCIRCLE\r\n8\r\nCUT\r\n10\r\n75\r\n20\r\n30\r\n40\r\n10\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n20\r\n20\r\n15\r\n11\r\n20\r\n21\r\n45\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n20\r\n20\r\n45\r\n11\r\n40\r\n21\r\n45\r\n";
    File.WriteAllText(interiorSlitDxf,
        "0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$INSUNITS\r\n70\r\n4\r\n0\r\nENDSEC\r\n" +
        "0\r\nSECTION\r\n2\r\nENTITIES\r\n" + slitEntities + "0\r\nENDSEC\r\n0\r\nEOF\r\n");
    var slitInspect = DxfLayerMapping.Inspect(interiorSlitDxf);
    try { DxfLayerMapping.Build(slitInspect, 2); throw new Exception("strict build accepted open slit"); }
    catch (InvalidDataException) { Check(true, "strict Build rejects interior open CUT slit by default"); }

    var slitPart = DxfLayerMapping.Build(slitInspect, 2, allowInteriorOpenCuts: true);
    Check(slitPart.AllowInteriorOpenCuts && Math.Abs(slitPart.Bounds.Width - 100) < 1e-6 && Math.Abs(slitPart.Bounds.Height - 60) < 1e-6,
        "opt-in Build accepts closed contour with interior open CUT slit");
    var slitShape = NestingPolygonGeometry.Build(slitPart, 0);
    Check(Math.Abs(slitShape.MaterialAreaMm2 - (6000.0 - Math.PI * 100.0)) < 5.0,
        "NestingPolygonGeometry keeps outer+hole material area when interior open slit is present");
    var slitLayout = ShelfNesting.Place(new[] { slitPart }, new NestingOptions(300, 150, 8, 10));
    Check(slitLayout.Sheets.Count == 1 && slitLayout.TotalCount == 2 && LayoutSafety.ValidateAll(slitLayout, out _),
        "two copies with interior open CUT slit place and validate cleanly");
    var slitExportDxf = Path.Combine(dir, "slit-out.dxf");
    var slitExportLxds = Path.Combine(dir, "slit-out.lxds");
    var slitCnest = Path.Combine(dir, "slit-out.cnest");
    DxfSheetWriter.Export(slitLayout, 0, slitExportDxf);
    var slitRoundtrip = DxfParser.Read(slitExportDxf);
    Check(slitRoundtrip.Elements.Count == slitPart.Geometry.Elements.Count * 2,
        "DxfSheetWriter preserves both closed contours and interior open CUT slits");
    LxdsSheetWriter.Export(slitLayout, slitExportLxds);
    Check(File.Exists(slitExportLxds) && new FileInfo(slitExportLxds).Length > 0,
        "LxdsSheetWriter exports layout with interior open CUT slits");
    var slitMaps = new[] { new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut } };
    NestingProjectStore.Save(slitCnest, new[] { slitPart }, slitMaps, slitLayout);
    var slitLoaded = NestingProjectStore.Load(slitCnest);
    Check(slitLoaded.Parts.Count == 1 && slitLoaded.Parts[0].AllowInteriorOpenCuts && slitLoaded.Layout.TotalCount == 2,
        ".cnest Save/Load preserves AllowInteriorOpenCuts and layout");
    var slitProd = ProductionAnalysis.BuildReport(new[] { slitPart }, slitLayout, ProductionSettings.Default);
    Check(slitProd.PierceCount > 0 && Math.Abs(slitProd.PartAreaMm2 - slitShape.MaterialAreaMm2 * 2) < 10.0,
        "ProductionAnalysis computes area and pierces with interior open CUT slits");

    // Regression 3: Even with allowInteriorOpenCuts=true, invalid open/crossing/hole slits are rejected
    var openOutsideDxf = Path.Combine(dir, "open-outside.dxf");
    File.WriteAllText(openOutsideDxf,
        "0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$INSUNITS\r\n70\r\n4\r\n0\r\nENDSEC\r\n" +
        "0\r\nSECTION\r\n2\r\nENTITIES\r\n" + rectEntities +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n120\r\n20\r\n10\r\n11\r\n140\r\n21\r\n40\r\n" +
        "0\r\nENDSEC\r\n0\r\nEOF\r\n");
    try { DxfLayerMapping.Build(DxfLayerMapping.Inspect(openOutsideDxf), 1, allowInteriorOpenCuts: true); throw new Exception("open line outside accepted"); }
    catch (InvalidDataException) { Check(true, "open CUT outside closed contour rejected even with allowInteriorOpenCuts"); }

    var openInHoleDxf = Path.Combine(dir, "open-in-hole.dxf");
    File.WriteAllText(openInHoleDxf,
        "0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$INSUNITS\r\n70\r\n4\r\n0\r\nENDSEC\r\n" +
        "0\r\nSECTION\r\n2\r\nENTITIES\r\n" + rectEntities +
        "0\r\nCIRCLE\r\n8\r\nCUT\r\n10\r\n50\r\n20\r\n30\r\n40\r\n15\r\n" +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n45\r\n20\r\n30\r\n11\r\n55\r\n21\r\n30\r\n" +
        "0\r\nENDSEC\r\n0\r\nEOF\r\n");
    try { DxfLayerMapping.Build(DxfLayerMapping.Inspect(openInHoleDxf), 1, allowInteriorOpenCuts: true); throw new Exception("open line inside hole accepted"); }
    catch (InvalidDataException) { Check(true, "open CUT inside hole rejected even with allowInteriorOpenCuts"); }

    var openCrossDxf = Path.Combine(dir, "open-cross.dxf");
    File.WriteAllText(openCrossDxf,
        "0\r\nSECTION\r\n2\r\nHEADER\r\n9\r\n$INSUNITS\r\n70\r\n4\r\n0\r\nENDSEC\r\n" +
        "0\r\nSECTION\r\n2\r\nENTITIES\r\n" + rectEntities +
        "0\r\nLINE\r\n8\r\nCUT\r\n10\r\n10\r\n20\r\n0\r\n11\r\n20\r\n21\r\n20\r\n" +
        "0\r\nENDSEC\r\n0\r\nEOF\r\n");
    try { DxfLayerMapping.Build(DxfLayerMapping.Inspect(openCrossDxf), 1, allowInteriorOpenCuts: true); throw new Exception("open line touching outer edge accepted"); }
    catch (InvalidDataException) { Check(true, "open CUT touching/crossing outer boundary rejected"); }

    // Regression 4: Self-pair interlocking, custom pair replication, and arbitrary Decompose (with mirror + rotation)
    var steppedL = Polygon("stepped-L", new[]
    {
        (0d, 0d), (140d, 0d), (140d, 40d), (60d, 40d), (60d, 120d), (0d, 120d)
    }) with { Quantity = 6, AllowAutoMirror = true };
    var selfPairOpts = new NestingOptions(600, 400, 8, 10);
    var selfPairs = PairCompositeBuilder.BuildSelfPairs(new[] { steppedL }, selfPairOpts);
    Check(selfPairs.Count == 1 && selfPairs[0].IsSelfPair && selfPairs[0].PairCount == 3 &&
          selfPairs[0].CompositeW * selfPairs[0].CompositeH < 2 * 140 * 120 * 0.90,
        "BuildSelfPairs finds compact interlocked self-pair for asymmetric L-part");

    // Manual pair with rotation + mirror, decomposed at 0, 90, 180, 270, 30 deg + mirror
    var stepA = new NestingPlacement(steppedL, 1, 20, 20, 0, 0, false);
    var stepB = new NestingPlacement(steppedL, 2, 100, 50, 0, 180, false);
    var manualBuilt = PairCompositeBuilder.BuildFromPlacements(stepA, stepB, selfPairOpts, 3, out string pairErr);
    Check(manualBuilt != null && string.IsNullOrEmpty(pairErr), "BuildFromPlacements accepts valid interlocked pair");
    var overlapB = new NestingPlacement(steppedL, 2, 25, 25, 0, 0, false);
    var badBuilt = PairCompositeBuilder.BuildFromPlacements(stepA, overlapB, selfPairOpts, 1, out string badErr);
    Check(badBuilt == null && !string.IsNullOrEmpty(badErr), "BuildFromPlacements rejects overlapping pair");

    // Verify mirrored + rotated custom pair decomposes accurately across composite rotations
    var asymStep = Polygon("asym-step", new[]
    {
        (0d, 0d), (60d, 0d), (60d, 30d), (140d, 30d), (140d, 120d), (0d, 120d)
    }) with { Quantity = 6, AllowAutoMirror = true };
    var pMirA = new NestingPlacement(asymStep, 1, 50, 50, 0, 180, true);
    var pMirB = new NestingPlacement(asymStep, 2, 118.1, 148.1, 0, 0, false);
    var mirBuilt = PairCompositeBuilder.BuildFromPlacements(pMirA, pMirB, new NestingOptions(1000, 800, 8, 10), 3, out string mirErr);
    Check(mirBuilt != null && string.IsNullOrEmpty(mirErr), "BuildFromPlacements accepts mirrored+rotated pair");
    foreach (double compAng in new[] { 0.0, 90.0, 180.0, 270.0, 30.0 })
    {
        var compTest = new NestingResult { Options = new NestingOptions(1000, 800, 8, 10) };
        var compSheet = new NestingSheet { Index = 0 };
        compSheet.Placements.Add(new NestingPlacement(mirBuilt!.Composite, 1, 200, 200, 0, compAng, false));
        compTest.Sheets.Add(compSheet);
        var dec = PairCompositeBuilder.Decompose(compTest, new[] { mirBuilt });
        string dErr = "";
        Check(dec.TotalCount == 2 && LayoutSafety.ValidateAll(dec, out dErr),
            $"Decompose preserves safety for mirrored pair at {compAng} deg ({dErr})");
    }

    var customOutcome = IrregularNestingOptimizer.Optimize(
        new[] { asymStep },
        new NestingOptions(1000, 800, 8, 10),
        new IrregularNestingSettings(Trials: 2, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 80, TimeLimitSeconds: 4),
        customPairs: new[] { mirBuilt! });
    Check(customOutcome.Layout.TotalCount == 6 &&
          customOutcome.Layout.Sheets.SelectMany(s => s.Placements).All(pl => ReferenceEquals(pl.Part, asymStep)) &&
          customOutcome.Layout.Sheets.SelectMany(s => s.Placements).Select(pl => pl.Instance).OrderBy(x => x).SequenceEqual(new[] { 1, 2, 3, 4, 5, 6 }) &&
          LayoutSafety.ValidateAll(customOutcome.Layout, out _),
        "Optimize with customPairs places full quantity, preserves PartDefinition refs and sequential Instance 1..6");

    // Regression 5: Multi-layer DXF merged into single CUT layer (CypCut mode)
    var multiLayerPath = Path.Combine(dir, "multi_layer_merge.dxf");
    File.WriteAllText(multiLayerPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLINE\n8\nCONTOUR\n10\n0\n20\n0\n11\n120\n21\n0\n" +
        "0\nLINE\n8\nCONTOUR\n10\n120\n20\n0\n11\n120\n21\n80\n" +
        "0\nLINE\n8\nCONTOUR\n10\n120\n20\n80\n11\n0\n21\n80\n" +
        "0\nLINE\n8\nCONTOUR\n10\n0\n20\n80\n11\n0\n21\n0\n" +
        "0\nCIRCLE\n8\nHOLES_D10\n10\n60\n20\n40\n40\n10\n" +
        "0\nENDSEC\n0\nEOF\n");
    var multiInsp = DxfLayerMapping.Inspect(multiLayerPath);
    var allCutMap = multiInsp.Layers.ToDictionary(l => l.Name, _ => LayerOperation.Cut, StringComparer.OrdinalIgnoreCase);
    var mergedMultiPart = DxfLayerMapping.Build(multiInsp, 2, allCutMap);
    var mergedMultiLayout = ShelfNesting.Place(new[] { mergedMultiPart }, new NestingOptions(1000, 500, 8, 10));
    Check(multiInsp.Layers.Count == 2 &&
          mergedMultiPart.Geometry.Elements.All(e => e.Layer == "CUT") &&
          Math.Abs(mergedMultiPart.Bounds.Width - 120.0) < 0.01 &&
          Math.Abs(mergedMultiPart.Bounds.Height - 80.0) < 0.01 &&
          mergedMultiLayout.TotalCount == 2 &&
          LayoutSafety.ValidateAll(mergedMultiLayout, out _),
        "Merging all DXF layers to CUT imports multi-layer contour + holes cleanly and validates safety");

    // Regression 6: CancellationToken interrupts Optimize promptly (< 1.5s)
    var asymStop20 = asymStep with { Quantity = 20 };
    using var stopCts = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(300));
    var stopSw = System.Diagnostics.Stopwatch.StartNew();
    bool stopCancelled = false;
    try
    {
        IrregularNestingOptimizer.Optimize(
            new[] { asymStop20 },
            new NestingOptions(1200, 900, 8, 10),
            new IrregularNestingSettings(Trials: 5, RotationStepDegrees: 45, MaxCandidatesPerPlacement: 240, TimeLimitSeconds: 30),
            cancellationToken: stopCts.Token);
    }
    catch (OperationCanceledException)
    {
        stopCancelled = true;
    }
    stopSw.Stop();
    Check(stopCancelled && stopSw.Elapsed.TotalSeconds < 1.5,
        $"Canceling Optimize mid-run stops promptly ({stopSw.Elapsed.TotalMilliseconds:0} ms)");

    // Regression 7: Soft DXF import handles dirty real-world DXF while strict Inspect stays fail-closed
    var dirtyDxfPath = Path.Combine(dir, "dirty_soft_import.dxf");
    File.WriteAllText(dirtyDxfPath,
        "0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1032\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nVIEWPORT\n8\n0\n67\n1\n10\n0\n20\n0\n40\n297\n41\n210\n" +
        "0\nMTEXT\n8\nTEXT\n10\n10\n20\n10\n40\n5\n1\nNote\n" +
        "0\nLWPOLYLINE\n8\nCUT\n43\n0.18\n70\n1\n" +
        "10\n0\n20\n0\n10\n100\n20\n0\n10\n100\n20\n60\n10\n0\n20\n60\n" +
        "0\nELLIPSE\n8\nCUT\n210\n0\n220\n0\n230\n-1\n10\n50\n20\n30\n11\n10\n21\n0\n40\n0.5\n41\n0\n42\n6.283185307179586\n" +
        "0\nLINE\n8\nCUT\n10\n10\n20\n10\n11\n10\n21\n10\n" +
        "0\nLINE\n8\nCUT\n10\n0\n20\n0\n11\n100\n21\n0\n" +
        "0\nENDSEC\n0\nEOF\n");
    bool strictRejected = false;
    try { DxfLayerMapping.Inspect(dirtyDxfPath, softImport: false); }
    catch (InvalidDataException) { strictRejected = true; }
    Check(strictRejected, "Strict Inspect still rejects DXF without $INSUNITS=4 and with VIEWPORT/MTEXT");

    var dirtyInsp = DxfLayerMapping.Inspect(dirtyDxfPath, softImport: true);
    var dirtyAllCut = dirtyInsp.Layers.ToDictionary(l => l.Name, _ => LayerOperation.Cut, StringComparer.OrdinalIgnoreCase);
    var dirtyPart = DxfLayerMapping.Build(dirtyInsp, 1, dirtyAllCut, DxfLayerMapping.DefaultMicroGapStitchMm, softImport: true);
    var dirtyShape = NestingPolygonGeometry.Build(dirtyPart, 0, false);
    Check(Math.Abs(dirtyPart.Bounds.Width - 100.0) < 0.1 && Math.Abs(dirtyPart.Bounds.Height - 60.0) < 0.1 &&
          dirtyShape.MaterialAreaMm2 > 5500.0 && dirtyPart.UsedSoftImport,
        "Soft import cleans annotations, Paper Space, width=0.18, OCS(0,0,-1) ellipse, zero-segment and duplicate");

    // Regression 8: Soft unit scaling ($INSUNITS=1 inches -> mm; $INSUNITS=6 meters with mm numbers stays 1:1)
    var inchDxfPath = Path.Combine(dir, "inch_part.dxf");
    File.WriteAllText(inchDxfPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n1\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLWPOLYLINE\n8\n0\n70\n1\n10\n0\n20\n0\n10\n10\n20\n0\n10\n10\n20\n5\n10\n0\n20\n5\n" +
        "0\nENDSEC\n0\nEOF\n");
    var inchInsp = DxfLayerMapping.Inspect(inchDxfPath, softImport: true);
    var inchPart = DxfLayerMapping.Build(inchInsp, 1,
        inchInsp.Layers.ToDictionary(l => l.Name, _ => LayerOperation.Cut),
        softImport: true);
    Check(Math.Abs(inchPart.Bounds.Width - 254.0) < 0.1 && Math.Abs(inchPart.Bounds.Height - 127.0) < 0.1,
        "Soft import converts inches ($INSUNITS=1) 10x5 to 254x127 mm");

    var bogusMetersDxfPath = Path.Combine(dir, "bogus_meters.dxf");
    File.WriteAllText(bogusMetersDxfPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n6\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLWPOLYLINE\n8\n0\n70\n1\n10\n0\n20\n0\n10\n700\n20\n0\n10\n700\n20\n400\n10\n0\n20\n400\n" +
        "0\nENDSEC\n0\nEOF\n");
    var meterPart = DxfLayerMapping.Build(DxfLayerMapping.Inspect(bogusMetersDxfPath, softImport: true), 1,
        new Dictionary<string, LayerOperation> { ["0"] = LayerOperation.Cut }, softImport: true);
    Check(Math.Abs(meterPart.Bounds.Width - 700.0) < 0.1,
        "Soft import keeps oversized $INSUNITS=6 (700x400) at 1:1 mm");

    // Regression 9: SoftContours part (.cnest Save/Load + DxfSheetWriter.Export roundtrip)
    var softContourPath = Path.Combine(dir, "soft_contour_tjoint.dxf");
    File.WriteAllText(softContourPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLWPOLYLINE\n8\n0\n70\n1\n10\n0\n20\n0\n10\n200\n20\n0\n10\n200\n20\n100\n10\n0\n20\n100\n" +
        "0\nLINE\n8\n0\n10\n0\n20\n50\n11\n200\n21\n50\n" +
        "0\nENDSEC\n0\nEOF\n");
    var softContourInsp = DxfLayerMapping.Inspect(softContourPath, softImport: true);
    var softContourMap = new Dictionary<string, LayerOperation> { ["0"] = LayerOperation.Cut };
    var softContourPart = DxfLayerMapping.Build(softContourInsp, 1, softContourMap, softImport: true);
    var softLayout = ShelfNesting.Place(new[] { softContourPart }, new NestingOptions(1000, 500, 8, 10));
    var softCnest = Path.Combine(dir, "soft_roundtrip.cnest");
    var softOutDxf = Path.Combine(dir, "soft_roundtrip.dxf");
    NestingProjectStore.Save(softCnest, new[] { softContourPart }, new[] { softContourMap }, softLayout);
    var softLoaded = NestingProjectStore.Load(softCnest);
    DxfSheetWriter.Export(softLoaded.Layout, 0, softOutDxf);
    Check(softContourPart.SoftContours && softLoaded.Parts[0].SoftContours && softLoaded.Parts[0].UsedSoftImport &&
          LayoutSafety.ValidateAll(softLoaded.Layout, out _) && File.Exists(softOutDxf),
        "SoftContours part completes .cnest Save/Load, LayoutSafety, and DxfSheetWriter export cleanly");

    // Regression 10: Strict contour with 2-segment back-and-forth closed micro-loop must not throw "< 3 vertices"
    var microLoopDxfPath = Path.Combine(dir, "two_seg_microloop.dxf");
    File.WriteAllText(microLoopDxfPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLINE\n8\nCUT\n10\n0\n20\n0\n11\n100\n21\n0\n" +
        "0\nLINE\n8\nCUT\n10\n100\n20\n0\n11\n100\n21\n60\n" +
        "0\nLINE\n8\nCUT\n10\n100\n20\n60\n11\n0\n21\n60\n" +
        "0\nLINE\n8\nCUT\n10\n0\n20\n60\n11\n0\n21\n0\n" +
        "0\nLINE\n8\nCUT\n10\n20\n20\n20\n11\n20\n21\n25\n" +
        "0\nLINE\n8\nCUT\n10\n20\n20\n25\n11\n20\n21\n20\n" +
        "0\nENDSEC\n0\nEOF\n");
    var microLoopInsp = DxfLayerMapping.Inspect(microLoopDxfPath);
    var microLoopPart = DxfLayerMapping.Build(microLoopInsp, 1,
        new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut },
        softImport: true);
    bool microOrientOk = true;
    foreach (double deg in new[] { 0.0, 90.0, 180.0, 270.0 })
    foreach (bool mir in new[] { false, true })
    {
        var sh = NestingPolygonGeometry.Build(microLoopPart, deg, mir);
        if (Math.Abs(sh.MaterialAreaMm2 - 6000.0) > 1.0) microOrientOk = false;
    }
    var microOpt = IrregularNestingOptimizer.Optimize(new[] { microLoopPart }, new NestingOptions(500, 300, 5, 10),
        new IrregularNestingSettings(Trials: 1, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 40, TimeLimitSeconds: 2));
    Check(!microLoopPart.SoftContours && microOrientOk && microOpt.Layout.TotalCount == 1 &&
          LayoutSafety.ValidateAll(microOpt.Layout, out _),
        "Strict contour with 2-segment back-and-forth closed micro-loop builds all orientations and optimizes cleanly");

    // Regression 11: Arc+line closed contour remains invariant across all 15-deg angles x mirrored
    var arcSlotPath = Path.Combine(dir, "arc_slot_24x2.dxf");
    File.WriteAllText(arcSlotPath,
        "0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n" +
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLINE\n8\nCUT\n10\n10\n20\n0\n11\n90\n21\n0\n" +
        "0\nARC\n8\nCUT\n10\n90\n20\n10\n40\n10\n50\n270\n51\n90\n" +
        "0\nLINE\n8\nCUT\n10\n90\n20\n20\n11\n10\n21\n20\n" +
        "0\nARC\n8\nCUT\n10\n10\n20\n10\n40\n10\n50\n90\n51\n270\n" +
        "0\nENDSEC\n0\nEOF\n");
    var arcSlotPart = DxfLayerMapping.Build(DxfLayerMapping.Inspect(arcSlotPath), 1,
        new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut });
    double arcArea0 = NestingPolygonGeometry.Build(arcSlotPart, 0, false).MaterialAreaMm2;
    bool all48Ok = true;
    for (int step15 = 0; step15 < 360; step15 += 15)
    {
        foreach (bool mir in new[] { false, true })
        {
            var sh = NestingPolygonGeometry.Build(arcSlotPart, step15, mir);
            if (Math.Abs(sh.MaterialAreaMm2 - arcArea0) >= 1.0) all48Ok = false;
        }
    }
    Check(all48Ok && arcArea0 > 1800.0,
        "Arc+line closed contour stays closed with invariant area across all 24 angles x mirrored");

    // Regression 12: Heavily perforated sheet part (>16k raw vertices) prunes micro-holes for NFP while preserving full geometry & area
    var perfDxfPath = Path.Combine(dir, "perforated_2000_holes.dxf");
    var perfSb = new System.Text.StringBuilder();
    perfSb.AppendLine("0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES");
    perfSb.AppendLine("0\nLWPOLYLINE\n8\nCUT\n70\n1\n10\n0\n20\n0\n10\n500\n20\n0\n10\n500\n20\n500\n10\n0\n20\n500");
    for (int row = 0; row < 40; row++)
    for (int col = 0; col < 50; col++)
    {
        double cx = 15.0 + col * 9.5;
        double cy = 15.0 + row * 11.5;
        perfSb.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0\nCIRCLE\n8\nCUT\n10\n{cx:0.##}\n20\n{cy:0.##}\n40\n1.5"));
    }
    perfSb.AppendLine("0\nENDSEC\n0\nEOF");
    File.WriteAllText(perfDxfPath, perfSb.ToString());
    var perfPart = DxfLayerMapping.Build(DxfLayerMapping.Inspect(perfDxfPath), 1,
        new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut });
    var perfShape = NestingPolygonGeometry.Build(perfPart, 45, true);
    double expectedPerfArea = 500.0 * 500.0 - 2000.0 * Math.PI * 1.5 * 1.5;
    var perfOpt = IrregularNestingOptimizer.Optimize(new[] { perfPart }, new NestingOptions(1000, 1000, 8, 10),
        new IrregularNestingSettings(Trials: 1, RotationStepDegrees: 45, MaxCandidatesPerPlacement: 40, TimeLimitSeconds: 2));
    var perfOutDxf = Path.Combine(dir, "perforated_export.dxf");
    DxfSheetWriter.Export(perfOpt.Layout, 0, perfOutDxf);
    var perfExported = Consysto.FlatPattern.Geometry.DxfParser.Read(perfOutDxf);
    Check(perfPart.Geometry.Elements.Count(e => e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Circle) == 2000 &&
          perfShape.Vertices.Length <= 16000 &&
          Math.Abs(perfShape.MaterialAreaMm2 - expectedPerfArea) < 750.0 &&
          perfOpt.Layout.TotalCount == 1 &&
          LayoutSafety.ValidateAll(perfOpt.Layout, out _) &&
          perfExported.Elements.Count(e => e.Kind == Consysto.FlatPattern.Geometry.ElementKind.Circle) == 2000,
        "Perforated part (>16k raw verts) builds, optimizes safely, and preserves all 2000 holes in exported DXF");

    // Regression 13: AuditForNesting accepts valid parts and rejects empty/zero-area geometry
    var auditOkShape = NestingPolygonGeometry.AuditForNesting(arcSlotPart);
    var zeroPart = new PartDefinition("empty.dxf", "empty", new Consysto.FlatPattern.Geometry.DxfDrawing(),
        new Bounds2D(0, 0, 10, 10), 1);
    bool emptyRejected = false;
    try { NestingPolygonGeometry.AuditForNesting(zeroPart); }
    catch (InvalidDataException) { emptyRejected = true; }
    Check(auditOkShape.MaterialAreaMm2 > 1800.0 && emptyRejected,
        "AuditForNesting validates ready parts and rejects degenerate/empty geometry");

    // Regression 14: PlacementGeometry.RotatedCutBounds (ConvexHull + arcs cache) matches brute-force element bounds
    var mixedBoundsDrawing = new Consysto.FlatPattern.Geometry.DxfDrawing();
    mixedBoundsDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 10, 0, 90, 0));
    mixedBoundsDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Arc, "CUT", 90, 10, Radius: 10, StartDegrees: 270, SweepDegrees: 180));
    mixedBoundsDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 90, 20, 10, 20));
    mixedBoundsDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Arc, "CUT", 10, 10, Radius: 10, StartDegrees: 90, SweepDegrees: 180));
    mixedBoundsDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Circle, "CUT", 50, 10, Radius: 4));
    var mixedBoundsPart = new PartDefinition("mixed_bounds.dxf", "mixed", mixedBoundsDrawing, GeometryBounds.Of(mixedBoundsDrawing.Elements), 1);
    bool boundsMatch = true;
    foreach (double deg in new[] { 0.0, 15.0, 30.0, 45.0, 90.0, 180.0 })
    foreach (bool mir in new[] { false, true })
    {
        var fastB = PlacementGeometry.RotatedCutBounds(mixedBoundsPart, deg, mir);
        var exactB = GeometryBounds.Of(mixedBoundsPart.Geometry.Elements.Select(e => PlacementGeometry.Transform(e, deg, mir)));
        if (Math.Abs(fastB.MinX - exactB.MinX) > 1e-6 || Math.Abs(fastB.MinY - exactB.MinY) > 1e-6 ||
            Math.Abs(fastB.MaxX - exactB.MaxX) > 1e-6 || Math.Abs(fastB.MaxY - exactB.MaxY) > 1e-6)
            boundsMatch = false;
    }
    Check(boundsMatch, "Cached ConvexHull RotatedCutBounds matches brute-force GeometryBounds within 1e-6 mm");

    // Regression 15: RayTools U-hook deep interlock (12 distinct concave U-hooks including >200-vertex filleted variants -> 1 sheet)
    var uPts = new (double X, double Y)[]
    {
        (0, 260), (210, 260),
        (210, 190), (220, 190), (220, 80), (210, 80), (210, 0),
        (145, 0),
        (145, 175), (135, 185), (65, 185), (55, 175),
        (55, 35), (0, 35),
        (0, 110), (-10, 110), (-10, 200), (0, 200)
    };
    var distinctHooks = new List<PartDefinition>(12);
    for (int k = 0; k < 12; k++)
    {
        double sc = 1.0 + k * 0.005;
        int subdiv = k < 4 ? 12 : 1; // first 4 have >200 vertices (previously disabled NFP!)
        var ud = new Consysto.FlatPattern.Geometry.DxfDrawing();
        for (int ei = 0; ei < uPts.Length; ei++)
        {
            var a = uPts[ei];
            var b = uPts[(ei + 1) % uPts.Length];
            for (int s = 0; s < subdiv; s++)
            {
                double t1 = (double)s / subdiv, t2 = (double)(s + 1) / subdiv;
                ud.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                    Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT",
                    (a.X + (b.X - a.X) * t1) * sc, (a.Y + (b.Y - a.Y) * t1) * sc,
                    (a.X + (b.X - a.X) * t2) * sc, (a.Y + (b.Y - a.Y) * t2) * sc));
            }
        }
        distinctHooks.Add(new PartDefinition($"u_{k}.dxf", $"U-{k}", ud, GeometryBounds.Of(ud.Elements), Quantity: 1, AllowAutoMirror: false));
    }
    var uSheetOpts = new NestingOptions(1000, 700, 6, 10);
    var uSw = System.Diagnostics.Stopwatch.StartNew();
    var uOpt = IrregularNestingOptimizer.Optimize(distinctHooks, uSheetOpts,
        new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 120, TimeLimitSeconds: 8));
    uSw.Stop();
    Check(uOpt.Layout.Sheets.Count == 1 && uOpt.UtilizationPercent > 55.0 &&
          LayoutSafety.ValidateAll(uOpt.Layout, out _) && uSw.Elapsed.TotalSeconds < 13.0,
        $"12 distinct concave U-hooks (incl. >200-vert) interlock onto 1 sheet ({uOpt.UtilizationPercent:0.1}%) within time limit ({uSw.Elapsed.TotalSeconds:0.2}s)");

    // Regression 16: Strict budget compliance on dense curved/perforated batch
    var perfBudgetSw = System.Diagnostics.Stopwatch.StartNew();
    var perfBudgetOpt = IrregularNestingOptimizer.Optimize(
        new[] { perfPart with { Quantity = 1 }, arcSlotPart with { Quantity = 4 } },
        new NestingOptions(1500, 1000, 8, 10),
        new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 45, MaxCandidatesPerPlacement: 100, TimeLimitSeconds: 8));
    perfBudgetSw.Stop();
    Check(LayoutSafety.ValidateAll(perfBudgetOpt.Layout, out _) && perfBudgetOpt.Layout.TotalCount == 5 &&
          perfBudgetSw.Elapsed.TotalSeconds < 13.0,
        $"Strict time budget compliance ({perfBudgetSw.Elapsed.TotalSeconds:0.2}s <= 13s limit, attempts={perfBudgetOpt.Attempts})");

    // Regression 17: Save deduplicates duplicate placement Ids & Load softly repairs legacy duplicate Ids
    {
        var dupD = new DxfDrawing();
        dupD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, 0, 80, 0));
        dupD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 80, 0, 80, 50));
        dupD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 80, 50, 0, 50));
        dupD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, 50, 0, 0));
        var dupPart = new PartDefinition("embedded://smoke/dup-id", "DupIdRect", dupD, GeometryBounds.Of(dupD.Elements), Quantity: 2);
        var sharedId = Guid.NewGuid();
        var dupLayout = new NestingResult { Options = new NestingOptions(1000, 600, 8, 10) };
        var dupSheet = new NestingSheet { Index = 0 };
        dupSheet.Placements.Add(new NestingPlacement(dupPart, 1, 20, 20, 0) { Id = sharedId });
        dupSheet.Placements.Add(new NestingPlacement(dupPart, 2, 130, 20, 0) { Id = sharedId });
        dupLayout.Sheets.Add(dupSheet);
        var dupMap = new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut };
        string dupCnest = Path.Combine(dir, "dup-id-test.cnest");
        NestingProjectStore.Save(dupCnest, new[] { dupPart }, new[] { dupMap }, dupLayout);
        var savedReload = NestingProjectStore.Load(dupCnest);
        var savedDistinctIds = savedReload.Layout.Sheets[0].Placements.Select(p => p.Id).Where(id => id != Guid.Empty).Distinct().Count();
        // Also simulate a legacy .cnest containing identical Id strings on two placements
        string jsonText = File.ReadAllText(dupCnest);
        string id0 = savedReload.Layout.Sheets[0].Placements[0].Id.ToString("D");
        string id1 = savedReload.Layout.Sheets[0].Placements[1].Id.ToString("D");
        File.WriteAllText(dupCnest, jsonText.Replace(id1, id0, StringComparison.OrdinalIgnoreCase));
        var repairedReload = NestingProjectStore.Load(dupCnest);
        var repairedDistinctIds = repairedReload.Layout.Sheets[0].Placements.Select(p => p.Id).Where(id => id != Guid.Empty).Distinct().Count();
        Check(savedDistinctIds == 2 && repairedReload.Layout.TotalCount == 2 &&
              repairedDistinctIds == 2 && LayoutSafety.ValidateAll(repairedReload.Layout, out _),
            "Save deduplicates placement Ids and Load softly repairs duplicate Ids in .cnest");
    }

    // Regression 18: Multi-step barrier-shift shrinks right frontier (slide barrier up + evacuate into freed pocket/window)
    {
        static PartDefinition MakeRectPart(string name, double w, double h)
        {
            var d = new DxfDrawing();
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, 0, w, 0));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", w, 0, w, h));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", w, h, 0, h));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, h, 0, 0));
            return new PartDefinition($"embedded://smoke/{name}", name, d, GeometryBounds.Of(d.Elements), Quantity: 1);
        }
        var frameD = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,420d,0d),(420d,0d,420d,360d),(420d,360d,0d,360d),(0d,360d,0d,0d),
            (40d,40d,380d,40d),(380d,40d,380d,320d),(380d,320d,40d,320d),(40d,320d,40d,40d) })
            frameD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var bsFramePart = new PartDefinition("embedded://smoke/bs-frame", "BSFrame", frameD, GeometryBounds.Of(frameD.Elements), Quantity: 1);
        var barrierPart = MakeRectPart("BSBarrier", 100, 440);
        var blockerPart = MakeRectPart("BSBlocker", 90, 90);
        var frontierPart = MakeRectPart("BSFrontier", 100, 120);
        var bsOpts = new NestingOptions(1000, 800, 8, 10);
        var bsLayout = new NestingResult { Options = bsOpts };
        var bsSheet = new NestingSheet { Index = 0 };
        bsSheet.Placements.Add(new NestingPlacement(bsFramePart, 1, 10, 10, 0));
        bsSheet.Placements.Add(new NestingPlacement(blockerPart, 1, 450, 20, 0));
        bsSheet.Placements.Add(new NestingPlacement(barrierPart, 1, 440, 130, 0)); // Y=[130..570], 220 mm headroom above!
        bsSheet.Placements.Add(new NestingPlacement(frontierPart, 1, 550, 130, 0)); // MaxX = 650
        bsLayout.Sheets.Add(bsSheet);
        double beforeMaxX = bsLayout.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        var bsRefined = RemnantOrientationRefiner.Refine(bsLayout, budget: TimeSpan.FromSeconds(4));
        double afterMaxX = bsRefined.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        Check(LayoutSafety.ValidateAll(bsRefined, out _) && bsRefined.TotalCount == 4 && afterMaxX <= beforeMaxX - 50.0,
            $"Barrier-shift shrinks right frontier cleanly ({beforeMaxX:0.#} -> {afterMaxX:0.#} mm)");
    }

    // Regression 19: Batch window evacuation clears spoiled pocket into scattered voids without expanding frontier
    {
        static PartDefinition MakeWinRect(string name, double w, double h)
        {
            var d = new DxfDrawing();
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, 0, w, 0));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", w, 0, w, h));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", w, h, 0, h));
            d.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", 0, h, 0, 0));
            return new PartDefinition($"embedded://smoke/{name}", name, d, GeometryBounds.Of(d.Elements), Quantity: 1);
        }
        var winFrameD = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,420d,0d),(420d,0d,420d,340d),(420d,340d,0d,340d),(0d,340d,0d,0d),
            (40d,40d,380d,40d),(380d,40d,380d,300d),(380d,300d,40d,300d),(40d,300d,40d,40d) })
            winFrameD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var winFrame = new PartDefinition("embedded://smoke/win-frame", "WinFrame", winFrameD, GeometryBounds.Of(winFrameD.Elements), Quantity: 1);
        var winCol = MakeWinRect("WinCol", 180, 500);
        var sm1 = MakeWinRect("WinSm1", 120, 60);
        var sm2 = MakeWinRect("WinSm2", 90, 25);
        var sm3 = MakeWinRect("WinSm3", 90, 25);
        var sm4 = MakeWinRect("WinSm4", 40, 30);
        var winOpts = new NestingOptions(1200, 800, 8, 10);
        var winLayout = new NestingResult { Options = winOpts };
        var winSheet = new NestingSheet { Index = 0 };
        winSheet.Placements.Add(new NestingPlacement(winFrame, 1, 10, 10, 0));
        winSheet.Placements.Add(new NestingPlacement(winCol, 1, 450, 290, 0)); // leaves open pocket [450..630]x[10..280] below
        winSheet.Placements.Add(new NestingPlacement(sm1, 1, 70, 70, 0));
        winSheet.Placements.Add(new NestingPlacement(sm2, 1, 220, 70, 0));
        winSheet.Placements.Add(new NestingPlacement(sm3, 1, 70, 160, 0));
        winSheet.Placements.Add(new NestingPlacement(sm4, 1, 220, 160, 0));
        winLayout.Sheets.Add(winSheet);
        double winBeforeMaxX = winSheet.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        double winBeforeUtil = RemnantOrientationRefiner.EvaluateRemnantUtility(winSheet, winOpts);
        var winRefined = RemnantOrientationRefiner.Refine(winLayout, budget: TimeSpan.FromSeconds(4));
        double winAfterMaxX = winRefined.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        double winAfterUtil = RemnantOrientationRefiner.EvaluateRemnantUtility(winRefined.Sheets[0], winOpts);
        var wfBounds = PlacementGeometry.PlacedCutBounds(winRefined.Sheets[0].Placements.First(p => ReferenceEquals(p.Part, winFrame)));
        int remainingInWindow = winRefined.Sheets[0].Placements.Count(p =>
        {
            var b = PlacementGeometry.PlacedCutBounds(p);
            double cx = (b.MinX + b.MaxX) * 0.5, cy = (b.MinY + b.MaxY) * 0.5;
            return b.Width * b.Height <= 28_000 &&
                   cx > wfBounds.MinX + 40 && cx < wfBounds.MaxX - 40 &&
                   cy > wfBounds.MinY + 40 && cy < wfBounds.MaxY - 40;
        });
        Check(LayoutSafety.ValidateAll(winRefined, out _) && winRefined.TotalCount == 6 &&
              remainingInWindow == 0 && winAfterMaxX <= winBeforeMaxX + 1.0 && winAfterUtil > winBeforeUtil + 6_000,
            $"Batch window evacuation empties cluttered frame window cleanly (inside={remainingInWindow}, util {winBeforeUtil:0} -> {winAfterUtil:0})");

        // Regression 20: 0.4.3 MinimumRemnantDimensionMm narrow-slot protection & cross-sheet window rescue
        var narrowSlotLayout = new NestingResult { Options = winOpts };
        var narrowSheet = new NestingSheet { Index = 0 };
        narrowSheet.Placements.Add(new NestingPlacement(winFrame, 1, 10, 10, 0));
        // Slot inside winFrame window [50..390]x[50..310] divided by a medium bar so remaining free gap is < 200mm tall
        var medDivider = MakeWinRect("MedDiv", 300, 110);
        var slotSm = MakeWinRect("SlotSm", 60, 40);
        narrowSheet.Placements.Add(new NestingPlacement(medDivider, 1, 55, 55, 0));
        narrowSheet.Placements.Add(new NestingPlacement(slotSm, 1, 80, 185, 0));
        narrowSlotLayout.Sheets.Add(narrowSheet);
        var narrowRefined = RemnantOrientationRefiner.Refine(narrowSlotLayout, budget: TimeSpan.FromSeconds(1), minimumRemnantDimensionMm: 200);
        Check(LayoutSafety.ValidateAll(narrowRefined, out _) && narrowRefined.TotalCount == 3,
            "MinimumRemnantDimensionMm=200 keeps narrow slot layout safe without breaking part counts");

        // Regression 21: Priority #1 Full Multi-Start NFP runs even when initial/incumbent layout already fits on 1 sheet
        var msOpts = new NestingOptions(1100, 500, 8, 10);
        var msSeed = new NestingResult { Options = msOpts };
        var msSh = new NestingSheet { Index = 0 };
        msSh.Placements.Add(new NestingPlacement(winFrame, 1, 10, 10, 0));
        msSh.Placements.Add(new NestingPlacement(sm1, 1, 500, 10, 0));
        msSh.Placements.Add(new NestingPlacement(sm2, 1, 650, 10, 0));
        msSeed.Sheets.Add(msSh);
        var msOutcome = IrregularNestingOptimizer.Optimize(
            new[] { winFrame, sm1, sm2 }, msOpts,
            new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 120, TimeLimitSeconds: 6),
            seedLayout: msSeed);
        Check(msOutcome.Layout.Sheets.Count == 1 && msOutcome.Attempts > 0 && LayoutSafety.ValidateAll(msOutcome.Layout, out _),
            $"Multi-Start NFP runs on 1-sheet layout cleanly (attempts={msOutcome.Attempts}, sheets={msOutcome.Layout.Sheets.Count})");

        // Regression 22: Priority #2 Hybrid GA scales past 300 instances and supports contourEvaluator + AllowAutoMirror
        var gaRect1 = MakeWinRect("GaR1", 90, 50);
        var gaRect2 = MakeWinRect("GaR2", 70, 40);
        var gaRect3 = MakeWinRect("GaR3", 55, 35);
        var gaRect4 = MakeWinRect("GaR4", 45, 30);
        var bigParts320 = new[]
        {
            gaRect1 with { Quantity = 80 },
            gaRect2 with { Quantity = 80 },
            gaRect3 with { Quantity = 80 },
            gaRect4 with { Quantity = 80 }
        };
        var bigOpts320 = new NestingOptions(2500, 1250, 5, 10);
        var bigSeed320 = FastRectanglePacker.Pack(bigParts320, bigOpts320, attempts: 10);
        var gaBigOutcome = GlobalNestingSearch.Refine(bigParts320, bigOpts320, bigSeed320, TimeSpan.FromMilliseconds(900));
        Check(gaBigOutcome.Evaluated > 0 && gaBigOutcome.Layout.TotalCount == 320 && LayoutSafety.ValidateAll(gaBigOutcome.Layout, out _),
            $"Hybrid GA handles >300 instances cleanly (evaluated={gaBigOutcome.Evaluated}, total={gaBigOutcome.Layout.TotalCount})");

        var lBevelD = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,220d,0d),(220d,0d,220d,60d),(60d,60d,60d,180d),(0d,180d,0d,0d),(220d,60d,60d,60d),(60d,180d,0d,180d) })
            lBevelD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var asymL = Polygon("AsymL", new[] { (0d,0d),(200d,0d),(200d,60d),(60d,60d),(60d,180d),(0d,180d) }) with { Quantity = 4, AllowAutoMirror = true };
        var gaSymOpts = new NestingOptions(800, 600, 8, 10);
        var gaSymSeed = FastRectanglePacker.Pack(new[] { asymL }, gaSymOpts, attempts: 10);
        int contourEvalCalls = 0;
        var gaHybridOutcome = GlobalNestingSearch.Refine(
            new[] { asymL }, gaSymOpts, gaSymSeed, TimeSpan.FromMilliseconds(2200),
            rotationStep: 90,
            contourEvaluator: (seq, _) => { Interlocked.Increment(ref contourEvalCalls); return gaSymSeed; });
        Check(contourEvalCalls > 0 && gaHybridOutcome.Evaluated > 0 && LayoutSafety.ValidateAll(gaHybridOutcome.Layout, out _),
            $"Hybrid GA invokes contourEvaluator and preserves safety (evalCalls={contourEvalCalls}, evaluated={gaHybridOutcome.Evaluated})");

        // Regression 23: Priority #3 Coarse-to-Fine rotation respects 90° orthogonality and supports Any Angle (1°)
        var trapPart = Polygon("ObliqueTrapezoid", new[] { (0d, 0d), (320d, 0d), (210d, 160d), (45d, 160d) }) with { Quantity = 6, AllowAutoMirror = true };
        var trapOpts = new NestingOptions(1100, 500, 8, 10);
        var trap90 = IrregularNestingOptimizer.Optimize(new[] { trapPart }, trapOpts,
            new IrregularNestingSettings(Trials: 2, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 120, TimeLimitSeconds: 4));
        bool allOrtho90 = trap90.Layout.Sheets.SelectMany(s => s.Placements).All(p => Math.Abs(p.RotationDegrees % 90.0) < 1e-6);
        Check(allOrtho90 && trap90.Layout.TotalCount == 6 && LayoutSafety.ValidateAll(trap90.Layout, out _),
            "RotationStepDegrees=90 strictly preserves orthogonal 90-degree multiples");

        var trapAny = IrregularNestingOptimizer.Optimize(new[] { trapPart }, trapOpts,
            new IrregularNestingSettings(Trials: 2, RotationStepDegrees: 1, MaxCandidatesPerPlacement: 140, TimeLimitSeconds: 5));
        Check(trapAny.Layout.TotalCount == 6 && LayoutSafety.ValidateAll(trapAny.Layout, out _),
            $"Any-Angle RotationStepDegrees=1 optimizes oblique trapezoids cleanly (sheets={trapAny.Layout.Sheets.Count})");

        // Regression 23b: Steps >= 90 always produce orthogonal angles (including 120/180 and fit-sheet probe)
        foreach (int step in new[] { 90, 120, 180 })
        {
            var orthoResult = IrregularNestingOptimizer.Optimize(
                new[] { MakeWinRect($"Ortho{step}", 100, 200) },
                new NestingOptions(210, 110, 0, 5),
                new IrregularNestingSettings(Trials: 2, RotationStepDegrees: step, TimeLimitSeconds: 5));
            bool orthoAnglesOk = orthoResult.Layout.TotalCount == 1 &&
                orthoResult.Layout.Sheets.SelectMany(s => s.Placements).All(p =>
                    new[] { 0.0, 90.0, 180.0, 270.0 }.Any(a =>
                        Math.Abs(PlacementGeometry.Normalize(p.RotationDegrees) - a) < 1e-6));
            Check(orthoAnglesOk && LayoutSafety.ValidateAll(orthoResult.Layout, out _),
                $"RotationStepDegrees={step} produces strictly orthogonal placements");
        }

        bool invalidStepRejected = false;
        try
        {
            IrregularNestingOptimizer.Optimize(
                new[] { MakeWinRect("InvalidStep100", 100, 100) },
                new NestingOptions(500, 500, 0, 5),
                new IrregularNestingSettings(RotationStepDegrees: 100));
        }
        catch (ArgumentOutOfRangeException)
        {
            invalidStepRejected = true;
        }
        Check(invalidStepRejected, "Optimize rejects RotationStepDegrees=100");

        // Regression 23c: Reference identity for value-equal PartDefinition clones across Core collections & tuple caches
        var refA = MakeWinRect("RefClone", 120, 80);
        var refB = refA with { };
        Check(refA.Equals(refB) && !ReferenceEquals(refA, refB),
            "Test fixture creates distinct value-equal PartDefinition instances");
        var cmpSetLong = new HashSet<(PartDefinition, long, bool)>(PartTupleComparers.PartLongBool)
            { (refA, 0L, false), (refB, 0L, false), (refA, 0L, false) };
        var cmpSetDouble = new HashSet<(PartDefinition, double, bool)>(PartTupleComparers.PartDoubleBool)
            { (refA, 90.0, false), (refB, 90.0, false) };
        var cmpSetInt = new HashSet<(PartDefinition, int)>(PartTupleComparers.PartInt)
            { (refA, 1), (refB, 1) };
        var cmpSetLong4 = new HashSet<(PartDefinition, long, bool, long)>(PartTupleComparers.PartLongBoolLong)
            { (refA, 0L, false, 100L), (refB, 0L, false, 100L) };
        var cmpSetLabel = new HashSet<(PartDefinition, long, bool, int, long, long)>(PartTupleComparers.PartLabelKey)
            { (refA, 0L, false, 1, 100L, 50L), (refB, 0L, false, 1, 100L, 50L) };
        Check(cmpSetLong.Count == 2 && cmpSetDouble.Count == 2 && cmpSetInt.Count == 2 && cmpSetLong4.Count == 2 && cmpSetLabel.Count == 2,
            "PartTupleComparers distinguish value-equal PartDefinition instances");
        var refCloneOpts = new NestingOptions(600, 400, 8, 10);
        var refCloneFast = FastRectanglePacker.Pack(new[] { refA, refB }, refCloneOpts, attempts: 6);
        var refCloneOpt = IrregularNestingOptimizer.Optimize(new[] { refA, refB }, refCloneOpts,
            new IrregularNestingSettings(Trials: 2, RotationStepDegrees: 90, TimeLimitSeconds: 4));
        var refCloneOptParts = refCloneOpt.Layout.Sheets.SelectMany(s => s.Placements).Select(p => p.Part).ToArray();
        bool bothRefsPreserved = refCloneFast.TotalCount == 2 && refCloneOpt.Layout.TotalCount == 2 &&
            LayoutSafety.ValidateAll(refCloneOpt.Layout, out _) &&
            refCloneOptParts.Any(p => ReferenceEquals(p, refA)) &&
            refCloneOptParts.Any(p => ReferenceEquals(p, refB));
        Check(bothRefsPreserved, "Packers preserve both value-equal PartDefinition references");
        var refCloneReport = ProductionAnalysis.BuildReport(new[] { refA, refB }, refCloneOpt.Layout);
        Check(refCloneReport.Parts.Count == 2 && refCloneReport.Parts.All(r => r.Quantity == 1) && refCloneReport.PartCount == 2,
            "ProductionAnalysis.BuildReport keeps distinct rows for distinct PartDefinition references");

        // Regression 24: Priority #4 ALNS EjectionChain, MultiSheetGlobal & ContourPocketRepair on 2-sheet layout
        var alnsRectA = MakeWinRect("AlnsA", 350, 260) with { Quantity = 4 };
        var alnsRectB = MakeWinRect("AlnsB", 180, 120) with { Quantity = 3 };
        var alnsOpts2 = new NestingOptions(800, 600, 8, 10);
        var alnsSeed2 = FastRectanglePacker.Pack(new[] { alnsRectA, alnsRectB }, alnsOpts2, attempts: 12);
        var alnsOut2 = AdaptiveAlnsSearch.Refine(
            new[] { alnsRectA, alnsRectB }, alnsOpts2, alnsSeed2,
            TimeSpan.FromMilliseconds(700), randomSeed: 9091, adaptationSegment: 10, rotationStep: 90);
        bool hasMultiSheetOp = alnsOut2.DestroyOperators.Any(o => o.Name == nameof(AlnsDestroyOperator.MultiSheetGlobal));
        bool hasEjectionOp = alnsOut2.DestroyOperators.Any(o => o.Name == nameof(AlnsDestroyOperator.EjectionChain));
        bool hasPocketRepairOp = alnsOut2.RepairOperators.Any(o => o.Name == nameof(AlnsRepairOperator.ContourPocketRepair));
        Check(alnsOut2.Iterations > 0 && alnsOut2.Layout.TotalCount == 7 &&
              hasMultiSheetOp && hasEjectionOp && hasPocketRepairOp &&
              LayoutSafety.ValidateAll(alnsOut2.Layout, out _),
            $"ALNS exposes MultiSheetGlobal/EjectionChain/ContourPocketRepair cleanly (iters={alnsOut2.Iterations}, sheets={alnsOut2.Layout.Sheets.Count})");

        // Regression 25: 0.5.1 DistributedTailEliminator eliminates Sheet 2 via Sheet 0 zipper + Sheet 1 gravity compaction
        var dteOpts = new NestingOptions(1000, 600, 8, 20);
        var notchedL = Polygon("DteNotched", new[] { (0d,0d),(200d,0d),(200d,110d),(80d,110d),(80d,220d),(0d,220d) });
        var frame0 = Polygon("DteFrame0", new[] { (340d,0d),(960d,0d),(960d,560d),(0d,560d),(0d,400d),(340d,400d) });
        var floatPlate1 = MakeWinRect("DteFloat1", 960, 250);
        var donorRect2 = MakeWinRect("DteDonor2", 940, 280);
        var dteLayout = new NestingResult { Options = dteOpts };
        var dteS0 = new NestingSheet { Index = 0 };
        dteS0.Placements.Add(new NestingPlacement(frame0, 1, 20, 20, 0));
        dteS0.Placements.Add(new NestingPlacement(notchedL, 1, 20, 20, 0));
        var dteS1 = new NestingSheet { Index = 1 };
        dteS1.Placements.Add(new NestingPlacement(floatPlate1, 1, 20, 260, 1)); // floats above Y=20 -> blocks 280mm donor until compacted down
        var dteS2 = new NestingSheet { Index = 2 };
        dteS2.Placements.Add(new NestingPlacement(notchedL, 2, 20, 20, 2));
        dteS2.Placements.Add(new NestingPlacement(donorRect2, 1, 20, 260, 2));
        dteLayout.Sheets.AddRange(new[] { dteS0, dteS1, dteS2 });
        var dteOut = DistributedTailEliminator.TryEliminateTrailingSheet(dteLayout, TimeSpan.FromSeconds(4), rotationStep: 90);
        bool dteAllOrtho = dteOut != null && dteOut.Sheets.SelectMany(s => s.Placements).All(p => Math.Abs(p.RotationDegrees % 90.0) < 1e-6);
        Check(dteOut != null && dteOut.Sheets.Count == 2 && dteOut.TotalCount == 5 &&
              dteAllOrtho && LayoutSafety.ValidateAll(dteOut, out _),
            $"DistributedTailEliminator eliminates trailing sheet across S0+S1 cleanly (sheets={dteOut?.Sheets.Count ?? -1}, valid={(dteOut != null && LayoutSafety.ValidateAll(dteOut, out _))})");

        // Regression 26: 0.5.1 MigrateAcrossSheets zipper-interlocks notched FillRatio ~0.80 parts inside aperture
        var migOpts = new NestingOptions(1000, 600, 8, 20);
        var apFrameD = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,500d,0d),(500d,0d,500d,490d),(500d,490d,0d,490d),(0d,490d,0d,0d),
            (50d,50d,460d,50d),(460d,50d,460d,440d),(460d,440d,50d,440d),(50d,440d,50d,50d) })
            apFrameD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var apFrame = new PartDefinition("embedded://smoke/ap-frame", "ApFrame", apFrameD, GeometryBounds.Of(apFrameD.Elements), Quantity: 1);
        var blockerBar = MakeWinRect("ApBlock", 430, 560); // occupies right half of Sheet 0 so only the aperture is available
        var notched80 = Polygon("Notched80", new[] { (0d,0d),(260d,0d),(260d,140d),(120d,140d),(120d,220d),(0d,220d) }); // FillRatio = 0.804
        var migLayout = new NestingResult { Options = migOpts };
        var migS0 = new NestingSheet { Index = 0 };
        migS0.Placements.Add(new NestingPlacement(apFrame, 1, 20, 20, 0));
        migS0.Placements.Add(new NestingPlacement(blockerBar, 1, 550, 20, 0));
        migS0.Placements.Add(new NestingPlacement(notched80, 1, 80, 80, 0)); // fills bottom-left of aperture [70..480]x[70..460]
        var migS1 = new NestingSheet { Index = 1 };
        migS1.Placements.Add(new NestingPlacement(notched80, 2, 20, 20, 1));
        migLayout.Sheets.AddRange(new[] { migS0, migS1 });
        var migRes = ContourPocketRefiner.MigrateAcrossSheets(migLayout, TimeSpan.FromSeconds(3), rotationStep: 90);
        Check(migRes.Merged == 1 && migRes.Layout.Sheets.Count == 1 && LayoutSafety.ValidateAll(migRes.Layout, out _),
            $"MigrateAcrossSheets zipper-interlocks 80.4%-fill notched parts into frame hole (merged={migRes.Merged}, sheets={migRes.Layout.Sheets.Count})");

        // Regression 27: NestingPolygonGeometry simplifies before dropping large holes when outers exceed 16k verts
        var bigOuterD = new DxfDrawing();
        for (int island = 0; island < 4; island++)
        {
            double cx = island * 230.0 + 110.0, cy = 110.0;
            const int segs = 4200;
            var ring = new (double X, double Y)[segs];
            for (int k = 0; k < segs; k++)
            {
                double ang = 2.0 * Math.PI * k / segs;
                double rad = (k % 2 == 0) ? 100.0 : 100.02;
                ring[k] = (cx + rad * Math.Cos(ang), cy + rad * Math.Sin(ang));
            }
            for (int k = 0; k < segs; k++)
            {
                var p0 = ring[k];
                var p1 = ring[(k + 1) % segs];
                bigOuterD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", p0.X, p0.Y, p1.X, p1.Y));
            }
            if (island < 2)
            {
                foreach (var (x1, y1, x2, y2) in new[] {
                    (cx-25,cy-25,cx+25,cy-25), (cx+25,cy-25,cx+25,cy+25),
                    (cx+25,cy+25,cx-25,cy+25), (cx-25,cy+25,cx-25,cy-25) })
                    bigOuterD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
            }
        }
        var bigOuterPart = new PartDefinition("embedded://smoke/big-outer-holes", "BigOuterHoles", bigOuterD, GeometryBounds.Of(bigOuterD.Elements), Quantity: 1);
        var bigOuterShape = NestingPolygonGeometry.Build(bigOuterPart, 0, false);
        var bigOuterProxy = NestingPolygonGeometry.BuildNfpProxy(bigOuterPart, 0, false, maxVerts: 1400, outwardGuardMm: 0.0, minHoleAreaMm2: 12.0);
        int bigOuterHoles = bigOuterShape.Paths.Count(p => Clipper2Lib.Clipper.Area(p) < 0);
        int bigProxyHoles = bigOuterProxy.Count(p => Clipper2Lib.Clipper.Area(p) < 0);
        Check(bigOuterShape.Vertices.Length <= 16000 && bigOuterHoles >= 2 && bigProxyHoles >= 2,
            $"NestingPolygonGeometry preserves large holes (>200 mm2) when outers exceed 16k verts (shapeHoles={bigOuterHoles}, proxyHoles={bigProxyHoles}, verts={bigOuterShape.Vertices.Length})");

        // Regression 28: Perforated plate (500x500 + 5000 x d3mm holes) builds cleanly with accurate material area
        var perf5kD = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,500d,0d),(500d,0d,500d,500d),(500d,500d,0d,500d),(0d,500d,0d,0d) })
            perf5kD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        int perf5kHoles = 0;
        for (int gx = 0; gx < 71 && perf5kHoles < 5000; gx++)
            for (int gy = 0; gy < 71 && perf5kHoles < 5000; gy++, perf5kHoles++)
                perf5kD.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Circle, "CUT", 12.0 + gx * 6.7, 12.0 + gy * 6.7, Radius: 1.5));
        var perf5kPart = new PartDefinition("embedded://smoke/perf-5000", "Perf5000", perf5kD, GeometryBounds.Of(perf5kD.Elements), Quantity: 1);
        var perf5kShape = NestingPolygonGeometry.Build(perf5kPart, 0, false);
        double expectedPerf5kArea = 250000.0 - 5000.0 * Math.PI * 2.25;
        Check(perf5kShape.Vertices.Length <= 16000 &&
              Math.Abs(perf5kShape.MaterialAreaMm2 - expectedPerf5kArea) / expectedPerf5kArea < 0.05,
            $"Perforated plate with 5000 holes builds cleanly (verts={perf5kShape.Vertices.Length}, area={perf5kShape.MaterialAreaMm2:0} vs {expectedPerf5kArea:0})");

        // Regression 29: Contour type overrides (Outer <-> Inner), lead-in flip, kerf, cut order, .cnest & .lxds round-trip
        var c29D = new DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d,0d,200d,0d),(200d,0d,200d,200d),(200d,200d,0d,200d),(0d,200d,0d,0d) })
            c29D.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        c29D.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Circle, "CUT", 60d, 60d, Radius: 20d));
        foreach (var (x1, y1, x2, y2) in new[] { (110d,110d,160d,110d),(160d,110d,160d,160d),(160d,160d,110d,160d),(110d,160d,110d,110d) })
            c29D.Elements.Add(new DxfElement(Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var c29Part = new PartDefinition("embedded://smoke/contour-ovr", "ContourOvrPart", c29D, GeometryBounds.Of(c29D.Elements), Quantity: 1);
        var c29Opts = new NestingOptions(1000, 600, 8, 20);
        var c29Cam = new LaserCamOptions(EnableKerf: true, OuterKerfMm: 0.28, InnerKerfMm: 0.11, EnableLead: true, LeadStyle: CamLeadStyle.Line, LeadInLengthMm: 4.0, ExportBlocks: true);
        var c29Sheet = new NestingSheet { Index = 0 };
        c29Sheet.Placements.Add(new NestingPlacement(c29Part, 1, 20, 20, 0));
        var c29DefBlocks = LaserCamEngine.PrepareSheetBlocks(c29Sheet, c29Cam);
        var c29DefOuter = c29DefBlocks[0].Contours.Single(c => c.Layer == "CUT" && c.IsOuter);
        var c29DefCircle = c29DefBlocks[0].Contours.Single(c => c.Layer == "CUT" && c.IsCircle);
        bool defOuterPierceOutside = c29DefOuter.Lead != null &&
            (c29DefOuter.Lead.PierceX < 20.0 || c29DefOuter.Lead.PierceX > 220.0 || c29DefOuter.Lead.PierceY < 20.0 || c29DefOuter.Lead.PierceY > 220.0);
        double defCircPierceDist = c29DefCircle.Lead != null
            ? Math.Sqrt(Math.Pow(c29DefCircle.Lead.PierceX - c29DefCircle.CircleX, 2) + Math.Pow(c29DefCircle.Lead.PierceY - c29DefCircle.CircleY, 2))
            : -1;
        Check(c29DefOuter.ContourIndex >= 0 && c29DefCircle.ContourIndex >= 0 && !c29DefCircle.IsOuter &&
              defOuterPierceOutside && defCircPierceDist >= 0 && defCircPierceDist < c29DefCircle.CircleRadius,
            $"Default contour classification places outer lead outside and circle hole lead inside (defCircR={defCircPierceDist:0.0} < {c29DefCircle.CircleRadius:0.0})");

        c29Sheet.Placements[0] = c29Sheet.Placements[0] with
        {
            Cam = new PlacementCamSettings(ContourOverrides: new[]
            {
                new ContourTypeOverride(c29DefCircle.ContourIndex, true),
                new ContourTypeOverride(c29DefOuter.ContourIndex, false)
            })
        };
        var c29OvrBlocks = LaserCamEngine.PrepareSheetBlocks(c29Sheet, c29Cam);
        var c29Contours = c29OvrBlocks[0].Contours.Where(c => c.Layer == "CUT").ToList();
        var c29NewCircle = c29Contours.Single(c => c.IsCircle);
        var c29NewOuter = c29Contours.Single(c => c.ContourIndex == c29DefOuter.ContourIndex);
        double newCircPierceDist = c29NewCircle.Lead != null
            ? Math.Sqrt(Math.Pow(c29NewCircle.Lead.PierceX - c29NewCircle.CircleX, 2) + Math.Pow(c29NewCircle.Lead.PierceY - c29NewCircle.CircleY, 2))
            : -1;
        bool newOuterPierceInside = c29NewOuter.Lead != null &&
            c29NewOuter.Lead.PierceX > 20.0 && c29NewOuter.Lead.PierceX < 220.0 &&
            c29NewOuter.Lead.PierceY > 20.0 && c29NewOuter.Lead.PierceY < 220.0;
        int idxInCutCircle = c29Contours.IndexOf(c29NewCircle);
        int idxInCutOuter = c29Contours.IndexOf(c29NewOuter);
        Check(c29NewCircle.IsOuter && c29NewCircle.IsTypeOverridden && Math.Abs(c29NewCircle.KerfOffsetMm - 0.28) < 1e-6 &&
              newCircPierceDist > c29NewCircle.CircleRadius &&
              !c29NewOuter.IsOuter && c29NewOuter.IsTypeOverridden && Math.Abs(c29NewOuter.KerfOffsetMm - 0.11) < 1e-6 &&
              newOuterPierceInside && idxInCutOuter < idxInCutCircle,
            $"ContourTypeOverride flips lead-in, kerf and cut order cleanly (circDist={newCircPierceDist:0.0}, outerOrder={idxInCutOuter} < circOrder={idxInCutCircle})");

        var c29Res = new NestingResult { Options = c29Opts };
        c29Res.Sheets.Add(c29Sheet);
        var c29CnestPath = Path.Combine(dir, "contour-ovr.cnest");
        NestingProjectStore.Save(c29CnestPath, new[] { c29Part }, new[] { new Dictionary<string, LayerOperation> { ["0"] = LayerOperation.Cut } }, c29Res);
        var c29Loaded = NestingProjectStore.Load(c29CnestPath);
        var c29LoadedOvr = c29Loaded.Layout.Sheets[0].Placements[0].Cam?.ContourOverrides;
        Check(c29LoadedOvr != null && c29LoadedOvr.Count == 2 &&
              c29LoadedOvr.Any(o => o.ContourIndex == c29DefCircle.ContourIndex && o.IsOuter) &&
              c29LoadedOvr.Any(o => o.ContourIndex == c29DefOuter.ContourIndex && !o.IsOuter),
            $".cnest Save/Load preserves ContourOverrides identically (count={c29LoadedOvr?.Count ?? 0})");

        var c29LxdsPath = Path.Combine(dir, "contour-ovr.lxds");
        LxdsSheetWriter.Export(c29Res, c29LxdsPath, null, new[] { c29Part }, new LxdsExportOptions(2, false, c29Cam));
        var c29LxdsLoaded = LxdsProjectReader.Load(c29LxdsPath, restoreLandscapeSheets: false);
        bool lxdsCircleIsOuter = false;
        int innerLwCount = 0, outerLwCount = 0;
        using (var z29 = System.IO.Compression.ZipFile.OpenRead(c29LxdsPath))
        {
            using var sXmlReader = new StreamReader(z29.GetEntry("Shapes2D/content.xml")!.Open());
            var sDoc29 = System.Xml.Linq.XDocument.Parse(sXmlReader.ReadToEnd());
            using var sBinMs = new MemoryStream();
            z29.GetEntry("Shapes2D/data.bin")!.Open().CopyTo(sBinMs);
            var sBytes = sBinMs.ToArray();
            var parseMethod = typeof(LxdsProjectReader).GetMethod("ParseShapeRecord", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            foreach (var shEl in sDoc29.Root!.Elements())
            {
                if (shEl.Name.LocalName == "MD5") continue;
                int addr = int.Parse((string)shEl.Attribute("DataAddr")!);
                int h = int.Parse((string)shEl.Attribute("Handle")!);
                var metaObj = parseMethod!.Invoke(null, new object[] { sBytes, addr, h })!;
                uint mChan = (uint)metaObj.GetType().GetProperty("ChannelPort")!.GetValue(metaObj)!;
                bool mOuter = (bool)metaObj.GetType().GetProperty("IsOuter")!.GetValue(metaObj)!;
                double mKerf = (double)metaObj.GetType().GetProperty("KerfOffsetMm")!.GetValue(metaObj)!;
                if (mChan != 1) continue;
                if (shEl.Name.LocalName == "Circle" && mOuter && Math.Abs(mKerf - 0.28) < 1e-6) lxdsCircleIsOuter = true;
                if (shEl.Name.LocalName == "LwPolyline")
                {
                    if (!mOuter && Math.Abs(mKerf - 0.11) < 1e-6) innerLwCount++;
                    else outerLwCount++;
                }
            }
        }
        Check(c29LxdsLoaded.Project.Parts.Count > 0 && lxdsCircleIsOuter && innerLwCount == 2 && outerLwCount == 0,
            $".lxds export & reader preserve overridden IsOuter and kerf flags (circleOuter={lxdsCircleIsOuter}, innerLw={innerLwCount}, outerLw={outerLwCount})");

        // Regression 30: Global plateau detector exits converged 1-sheet exact tiling job well before 20s limit
        var platPart = MakeWinRect("PlateauTile", 320, 235) with { Quantity = 6 };
        var platOpts = new NestingOptions(1000, 500, 10, 10);
        var platSw = System.Diagnostics.Stopwatch.StartNew();
        var platOut = IrregularNestingOptimizer.Optimize(new[] { platPart }, platOpts,
            new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, MaxCandidatesPerPlacement: 80, TimeLimitSeconds: 20));
        double platSec = platSw.Elapsed.TotalSeconds;
        Check(platOut.Layout.Sheets.Count == 1 && platOut.Layout.TotalCount == 6 &&
              LayoutSafety.ValidateAll(platOut.Layout, out _) && platOut.StoppedByPlateau && platSec < 16.0,
            $"Global plateau early-stop converges optimal tiling cleanly (sheets={platOut.Layout.Sheets.Count}, plateau={platOut.StoppedByPlateau}, elapsed={platSec:0.2}s < 16s)");

        // Regression 31: SparrowSeparationSolver handles arbitrary/edge-aligned angles (e.g. 149.5 deg) without KeyNotFoundException
        var spOpts = new NestingOptions(800, 500, 5, 10);
        var spPartA = MakeWinRect("SpHost", 250, 140);
        var spSmall = MakeWinRect("_fr_41_8mm_x2", 63, 45) with { Quantity = 2 };
        var spLayout = new NestingResult { Options = spOpts };
        var spS0 = new NestingSheet { Index = 0 };
        spS0.Placements.Add(new NestingPlacement(spPartA, 1, 20, 20, 0, 149.5, false));
        spS0.Placements.Add(new NestingPlacement(spSmall, 1, 340, 20, 0, 149.5, false));
        var spS1 = new NestingSheet { Index = 1 };
        spS1.Placements.Add(new NestingPlacement(spSmall, 2, 20, 20, 1, 0, false));
        spLayout.Sheets.AddRange(new[] { spS0, spS1 });
        var spFixed = SparrowSeparationSolver.TryEliminateLastSheet(spLayout, TimeSpan.FromSeconds(3), rotationStep: 15);
        Check(spFixed != null && spFixed.Sheets.Count == 1 && spFixed.TotalCount == 3 &&
              LayoutSafety.ValidateAll(spFixed, out _),
            $"SparrowSeparationSolver squeezes trailing sheet cleanly with 149.5-deg oblique placements (sheets={spFixed?.Sheets.Count ?? -1})");

        // Regression 32: Multi-sheet NestingQuality never prefers an almost-empty Sheet 1 (small parts only) over packing Sheet 1 full
        var mqOpts = new NestingOptions(3000, 1500, 5, 10);
        var mqGiant = MakeWinRect("MqGiant", 1400, 1400);
        var mqSmall = MakeWinRect("MqSmall", 200, 200) with { Quantity = 4 };
        var mqInverted = new NestingResult { Options = mqOpts };
        var mqInvS0 = new NestingSheet { Index = 0 };
        for (int i = 0; i < 4; i++)
            mqInvS0.Placements.Add(new NestingPlacement(mqSmall, i + 1, 10 + i * 210, 10, 0, 0));
        var mqInvS1 = new NestingSheet { Index = 1 };
        mqInvS1.Placements.Add(new NestingPlacement(mqGiant, 1, 10, 10, 1, 0));
        mqInverted.Sheets.AddRange(new[] { mqInvS0, mqInvS1 });

        var mqNormal = new NestingResult { Options = mqOpts };
        var mqNormS0 = new NestingSheet { Index = 0 };
        mqNormS0.Placements.Add(new NestingPlacement(mqGiant, 1, 10, 10, 0, 0));
        for (int i = 0; i < 3; i++)
            mqNormS0.Placements.Add(new NestingPlacement(mqSmall, i + 1, 1420, 10 + i * 210, 0, 0));
        var mqNormS1 = new NestingSheet { Index = 1 };
        mqNormS1.Placements.Add(new NestingPlacement(mqSmall, 4, 10, 10, 1, 0));
        mqNormal.Sheets.AddRange(new[] { mqNormS0, mqNormS1 });

        Check(LayoutSafety.ValidateAll(mqInverted, out _) && LayoutSafety.ValidateAll(mqNormal, out _) &&
              NestingQuality.Score(mqNormal) < NestingQuality.Score(mqInverted) &&
              NestingQuality.EffectiveScore(mqNormal) < NestingQuality.EffectiveScore(mqInverted),
            $"Multi-sheet scoring prefers packed Sheet 1 over sparse small-parts Sheet 1 (Score {NestingQuality.Score(mqNormal):0} < {NestingQuality.Score(mqInverted):0})");

        // Regression 33: Two giant hollow L-frames + 10 smaller parts pack onto ONE 3000x1500 sheet with 15-deg step (hole + recess interlocking)
        var gFrame1 = Polygon("GiantHollow1",
            new[] { (0d,0d),(1550d,0d),(1550d,420d),(540d,420d),(540d,1450d),(0d,1450d) },
            new[] { (60d,60d),(420d,60d),(420d,420d),(60d,420d) });
        var gFrame2 = Polygon("GiantHollow2",
            new[] { (0d,0d),(1550d,0d),(1550d,420d),(540d,420d),(540d,1450d),(0d,1450d) },
            new[] { (60d,60d),(420d,60d),(420d,420d),(60d,420d) });
        var subParts33 = new[]
        {
            gFrame1, gFrame2,
            MakeWinRect("SubBig", 514, 387),
            MakeWinRect("SubWideA", 650, 250),
            MakeWinRect("SubWideB", 640, 240),
            MakeWinRect("SubStrip", 125, 590) with { Quantity = 2 },
            MakeWinRect("SubMid", 300, 190) with { Quantity = 2 },
            MakeWinRect("SubHole", 180, 220) with { Quantity = 2 },
            MakeWinRect("SubTiny", 63, 45) with { Quantity = 2 }
        };
        var opts33 = new NestingOptions(3000, 1500, 5, 10);
        var out33 = IrregularNestingOptimizer.Optimize(subParts33, opts33,
            new IrregularNestingSettings(Trials: 8, RotationStepDegrees: 15, MaxCandidatesPerPlacement: 360, TimeLimitSeconds: 18));
        Check(out33.Layout.Sheets.Count == 1 && out33.Layout.TotalCount == 13 &&
              LayoutSafety.ValidateAll(out33.Layout, out _),
            $"Two giant hollow L-frames + 11 parts nest onto 1 sheet at 15-deg step (sheets={out33.Layout.Sheets.Count}, total={out33.Layout.TotalCount}, util={out33.UtilizationPercent:0.##}%)");

        // Regression 34: DXF and LXDS exports omit remnant cut/engrave elements when RemnantCutOptions.Enabled is false
        var remExpPart = MakeWinRect("RemExpRect", 400, 300);
        var remExpOpts = new NestingOptions(1500, 1000, 5, 10);
        var remExpLayout = new NestingResult { Options = remExpOpts };
        var remExpSheet = new NestingSheet { Index = 0 };
        remExpSheet.Placements.Add(new NestingPlacement(remExpPart, 1, 10, 10, 0));
        remExpLayout.Sheets.Add(remExpSheet);

        var dxfWithRem = Path.Combine(dir, "rem-on.dxf");
        var dxfNoRem = Path.Combine(dir, "rem-off.dxf");
        DxfSheetWriter.Export(remExpLayout, 0, dxfWithRem, null, new[] { remExpPart }, new RemnantCutOptions(true, 1.0, 100.0, 8.0));
        DxfSheetWriter.Export(remExpLayout, 0, dxfNoRem, null, new[] { remExpPart }, new RemnantCutOptions(false, 1.0, 100.0, 8.0));
        var dxfWithParsed = DxfParser.Read(dxfWithRem);
        var dxfNoParsed = DxfParser.Read(dxfNoRem);
        Check(dxfWithParsed.Elements.Count > 4 && dxfNoParsed.Elements.Count == 4 &&
              dxfNoParsed.Elements.All(e => e.Layer == "CUT"),
            $"DxfSheetWriter omits remnant cut & engrave elements when Enabled=false (on={dxfWithParsed.Elements.Count}, off={dxfNoParsed.Elements.Count})");

        var lxdsWithRem = Path.Combine(dir, "rem-on.lxds");
        var lxdsNoRem = Path.Combine(dir, "rem-off.lxds");
        LxdsSheetWriter.Export(remExpLayout, lxdsWithRem, null, new[] { remExpPart }, new LxdsExportOptions(), new RemnantCutOptions(true, 1.0, 100.0, 8.0));
        LxdsSheetWriter.Export(remExpLayout, lxdsNoRem, null, new[] { remExpPart }, new LxdsExportOptions(), new RemnantCutOptions(false, 1.0, 100.0, 8.0));
        static int CountLxdsShapes(string path)
        {
            using var z = System.IO.Compression.ZipFile.OpenRead(path);
            using var sr = new StreamReader(z.GetEntry("Shapes2D/content.xml")!.Open());
            var doc = System.Xml.Linq.XDocument.Parse(sr.ReadToEnd());
            return doc.Root!.Elements().Count(e => e.Name.LocalName != "MD5");
        }
        int lxOnCount = CountLxdsShapes(lxdsWithRem);
        int lxOffCount = CountLxdsShapes(lxdsNoRem);
        Check(lxOnCount > lxOffCount && lxOffCount > 0,
            $"LxdsSheetWriter omits remnant cut & engrave shapes when Enabled=false (on={lxOnCount}, off={lxOffCount})");

        // Regression 35: Single-type GlobalNestingSearch promotion (1 elite) never throws ArgumentException, and RotationStepDegrees=10 raster packs oblique wedges cleanly
        var homPart = MakeWinRect("HomGaPart", 280, 140) with { Quantity = 6 };
        var homOpts = new NestingOptions(1000, 600, 8, 10);
        var homSeed = FastRectanglePacker.Pack(new[] { homPart }, homOpts, attempts: 10);
        var homGa = GlobalNestingSearch.Refine(new[] { homPart }, homOpts, homSeed, TimeSpan.FromSeconds(2.2),
            rotationStep: 90, contourEvaluator: (_, _) => homSeed);
        Check(homGa.Layout.TotalCount == 6 && LayoutSafety.ValidateAll(homGa.Layout, out _),
            $"Single-type GlobalNestingSearch promotion with 1 elite succeeds cleanly (sheets={homGa.Layout.Sheets.Count}, total={homGa.Layout.TotalCount})");

        var wedge10 = Polygon("Wedge10", new[] { (0d,0d),(420d,0d),(360d,190d),(0d,60d) }) with { Quantity = 10 };
        var opts10 = new NestingOptions(1200, 700, 6, 10);
        var out10 = IrregularNestingOptimizer.Optimize(new[] { wedge10 }, opts10,
            new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 10, MaxCandidatesPerPlacement: 240, TimeLimitSeconds: 6));
        Check(out10.Layout.TotalCount == 10 && out10.Layout.Sheets.Count == 1 && LayoutSafety.ValidateAll(out10.Layout, out _),
            $"10-degree full raster step nests 10 oblique wedges onto 1 sheet (sheets={out10.Layout.Sheets.Count}, util={out10.UtilizationPercent:0.##}%)");

        // Regression 36: OpenPocketScore orients single L-frame pocket inward (+X/+Y), and RefillEarlierSheets pulls trailing parts into Sheet 0
        var lFlippedSq = Polygon("LFlippedSq", new[] { (0d,420d),(420d,420d),(420d,0d),(600d,0d),(600d,600d),(0d,600d) });
        var (lOpenLayout, _) = RasterBitmaskPacker.PackMultiStart(new[] { lFlippedSq }, new NestingOptions(1200, 1000, 8, 10), 90, TimeSpan.FromSeconds(1.5), CancellationToken.None, maxTrials: 4);
        var lPl = lOpenLayout?.Sheets[0].Placements[0];
        Check(lPl != null && Math.Abs(lPl.RotationDegrees - 180.0) < 1e-3,
            $"OpenPocketScore turns anchor L-frame pocket inward into sheet (+X/+Y) (rot={lPl?.RotationDegrees ?? -1})");

        var refSmall = MakeWinRect("RefillSmall", 180, 140);
        var refOpts = new NestingOptions(1000, 800, 6, 10);
        var refSrc = new NestingResult { Options = refOpts };
        var rs0 = new NestingSheet { Index = 0 };
        rs0.Placements.Add(new NestingPlacement(lFlippedSq, 1, 10, 10, 0, 180.0, false));
        var rs1 = new NestingSheet { Index = 1 };
        rs1.Placements.Add(new NestingPlacement(refSmall, 1, 10, 10, 1, 0.0, false));
        refSrc.Sheets.AddRange(new[] { rs0, rs1 });
        var refilledOut = RasterBitmaskPacker.RefillEarlierSheets(refSrc, 90, TimeSpan.FromSeconds(1.5), CancellationToken.None, out int refMoved);
        Check(refilledOut != null && refMoved == 1 && refilledOut.Sheets.Count == 1 && LayoutSafety.ValidateAll(refilledOut, out _),
            $"RefillEarlierSheets packs trailing part back onto Sheet 0 via fine bitmask (moved={refMoved}, sheets={refilledOut?.Sheets.Count ?? -1})");

        // Regression 37: RepackSecondarySheets compacts intermediate & trailing sheets across a 10-sheet job cleanly within budget
        var tenOpts = new NestingOptions(2000, 1000, 6, 10);
        var tenA = MakeWinRect("TenA", 220, 160) with { Quantity = 10 };
        var tenB = MakeWinRect("TenB", 180, 140) with { Quantity = 10 };
        var tenC = MakeWinRect("TenC", 160, 150) with { Quantity = 10 };
        var tenSrc = new NestingResult { Options = tenOpts };
        for (int s = 0; s < 10; s++)
        {
            var sh = new NestingSheet { Index = s };
            sh.Placements.Add(new NestingPlacement(tenA, s + 1, 10, 10, s, 0, false));
            sh.Placements.Add(new NestingPlacement(tenB, s + 1, 600, 300, s, 0, false));
            sh.Placements.Add(new NestingPlacement(tenC, s + 1, 1200, 650, s, 0, false));
            tenSrc.Sheets.Add(sh);
        }
        var tenSw = System.Diagnostics.Stopwatch.StartNew();
        var tenOut = RasterBitmaskPacker.RepackSecondarySheets(tenSrc, 90, TimeSpan.FromSeconds(2.5), CancellationToken.None, out int tenImp);
        tenSw.Stop();
        double s2MaxX = tenOut?.Sheets[2].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX) ?? double.PositiveInfinity;
        Check(tenOut != null && tenImp == 9 && tenOut.Sheets.Count == 10 && tenOut.TotalCount == 30 &&
              s2MaxX < 600.0 && LayoutSafety.ValidateAll(tenOut, out _) && tenSw.Elapsed.TotalSeconds < 3.5,
            $"RepackSecondarySheets compacts 9/9 secondary sheets in 10-sheet job (imp={tenImp}, s2MaxX={s2MaxX:0.#}mm, elapsed={tenSw.Elapsed.TotalSeconds:0.2}s)");

        // Regression 38: RefillEarlierSheets fills penultimate Sheet 5 from trailing Sheet 6 even when Sheets 1..4 are packed full and Sheet 6 stays non-empty
        var sixOpts = new NestingOptions(1200, 900, 6, 10);
        var sixFiller = MakeWinRect("SixFiller", 280, 260) with { Quantity = 48 };
        var sixFrame = Polygon("SixFrame", new[] { (0d,0d),(580d,0d),(580d,220d),(220d,220d),(220d,720d),(0d,720d) });
        var sixWall = MakeWinRect("SixWall", 340, 860);
        var sixTailA = MakeWinRect("SixTailA", 280, 220) with { Quantity = 2 };
        var sixTailB = MakeWinRect("SixTailB", 350, 620) with { Quantity = 2 };
        var sixSrc = new NestingResult { Options = sixOpts };
        for (int s = 0; s < 4; s++)
        {
            var sh = new NestingSheet { Index = s };
            int idx = 1;
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 4; c++)
                    sh.Placements.Add(new NestingPlacement(sixFiller, s * 12 + idx++, 10 + c * 288, 10 + r * 268, s, 0, false));
            sixSrc.Sheets.Add(sh);
        }
        var sh4 = new NestingSheet { Index = 4 };
        sh4.Placements.Add(new NestingPlacement(sixFrame, 1, 10, 10, 4, 0, false));
        sh4.Placements.Add(new NestingPlacement(sixWall, 1, 840, 10, 4, 0, false));
        sixSrc.Sheets.Add(sh4);
        var sh5 = new NestingSheet { Index = 5 };
        sh5.Placements.Add(new NestingPlacement(sixTailA, 1, 10, 10, 5, 0, false));
        sh5.Placements.Add(new NestingPlacement(sixTailA, 2, 10, 240, 5, 0, false));
        sh5.Placements.Add(new NestingPlacement(sixTailB, 1, 300, 10, 5, 0, false));
        sh5.Placements.Add(new NestingPlacement(sixTailB, 2, 660, 10, 5, 0, false));
        sixSrc.Sheets.Add(sh5);
        double sixBeforeRem = NestingQuality.Measure(sixSrc).LargestCleanEdgeRemnantMm2;
        var sixOut = RasterBitmaskPacker.RefillEarlierSheets(sixSrc, 90, TimeSpan.FromSeconds(1.5), CancellationToken.None, out int sixMoved);
        double sixAfterRem = sixOut != null ? NestingQuality.Measure(sixOut).LargestCleanEdgeRemnantMm2 : 0;
        Check(sixOut != null && sixMoved >= 2 && sixOut.Sheets.Count <= 6 &&
              (sixOut.Sheets.Count < 6 || (sixOut.Sheets[5].Placements.Count <= 2 && sixAfterRem > sixBeforeRem)) &&
              LayoutSafety.ValidateAll(sixOut, out _),
            $"RefillEarlierSheets moves trailing Sheet 6 parts onto Sheet 5 despite dense Sheets 1..4 (moved={sixMoved}, sheets={sixOut?.Sheets.Count ?? -1}, rem={sixBeforeRem/1e6:0.3}->{sixAfterRem/1e6:0.3}m2)");

        // Regression 39: PackSheetBySheet packs Sheet 1 to exhaustion (large hollow frames + pockets filled with smalls) before opening Sheet 2
        var sbsFrame = Polygon("SbsFrame", new[] { (0d,0d),(920d,0d),(920d,220d),(240d,220d),(240d,860d),(0d,860d) }) with { Quantity = 2 };
        var sbsIn = MakeWinRect("SbsIn", 280, 260) with { Quantity = 12 };
        var sbsTiny = MakeWinRect("SbsTiny", 160, 120) with { Quantity = 8 };
        var (sbsOut, _) = RasterBitmaskPacker.PackSheetBySheet(
            new[] { sbsFrame, sbsIn, sbsTiny },
            new NestingOptions(1400, 1000, 6, 10),
            90,
            TimeSpan.FromSeconds(2.0),
            CancellationToken.None);
        Check(sbsOut != null && sbsOut.TotalCount == 22 && sbsOut.Sheets.Count <= 3 &&
              sbsOut.Sheets[0].Placements.Count >= 6 && LayoutSafety.ValidateAll(sbsOut, out _),
            $"PackSheetBySheet fills Sheet 1 densely before opening subsequent sheets (sheets={sbsOut?.Sheets.Count ?? -1}, s0={sbsOut?.Sheets[0].Placements.Count ?? -1}, total={sbsOut?.TotalCount ?? -1})");

        // Regression 40: RayTools .nsp XML export (outer/inner, CUT/ENGRAVE, bulge arcs/circles, kerf/lead, metadata)
        var nspDraw = new DxfDrawing();
        nspDraw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 0, 120, 0));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 120, 0, 120, 70));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Arc, "CUT", 110, 70, 0, 0, 10, 0, 90));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 110, 80, 0, 80));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Line, "CUT", 0, 80, 0, 0));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Circle, "CUT", 40, 40, 0, 0, 12));
        nspDraw.Elements.Add(new DxfElement(ElementKind.Line, "ENGRAVE", 65, 25, 95, 25));
        var nspPart = new PartDefinition(Guid.NewGuid().ToString("N"), "NspPart", nspDraw,
            new Bounds2D(0, 0, 120, 80), 1, Material: "Ст3", ThicknessMm: 3.0);
        var nspLayout = ShelfNesting.Place(new[] { nspPart }, new NestingOptions(1000, 500, 5, 10));
        nspLayout.Sheets[0].ThicknessMm = 3.0;
        nspLayout.Sheets[0].Material = "Ст3";
        var nspPath = Path.Combine(dir, "raytools-test.nsp");
        var nspCam = new LaserCamOptions
        {
            EnableKerf = true, OuterKerfMm = 0.20, InnerKerfMm = 0.15,
            EnableLead = true, LeadStyle = CamLeadStyle.LineAndArc, LeadInLengthMm = 3.0, LeadArcRadiusMm = 1.0
        };
        NspSheetWriter.Export(nspLayout, 0, nspPath, null, new[] { nspPart }, new NspExportOptions(nspCam));
        var nspXml = new System.Xml.XmlDocument();
        nspXml.Load(nspPath);
        var nspRoot = nspXml.DocumentElement!;
        var nspNodes = nspXml.SelectNodes("//GroupNode/shapes/PolylineNode")!.Cast<System.Xml.XmlElement>().ToList();
        var nspOuter = nspNodes.FirstOrDefault(n => n.SelectSingleNode("CommonProperty")?.Attributes?["layer"]?.Value == "O"
            && n.SelectSingleNode("CommonProperty")?.Attributes?["tlayerb"]?.Value == "CUT");
        var nspInner = nspNodes.FirstOrDefault(n => n.SelectSingleNode("CommonProperty")?.Attributes?["layer"]?.Value == "I"
            && n.SelectSingleNode("CommonProperty")?.Attributes?["tlayerb"]?.Value == "CUT");
        var nspEngr = nspNodes.FirstOrDefault(n => n.SelectSingleNode("CommonProperty")?.Attributes?["tlayerb"]?.Value == "ENGRAVE");
        bool hasCircleBulges = nspInner?.SelectNodes("pListAndBulges/endNode")?.Cast<System.Xml.XmlElement>()
            .Count(e => e.GetAttribute("bul") == "1") == 2;
        bool hasArcBulge = nspOuter?.SelectNodes("pListAndBulges/endNode")?.Cast<System.Xml.XmlElement>()
            .Any(e => e.GetAttribute("bul") != "0") == true;
        Check(nspRoot.GetAttribute("NormalThickness") == "3" && nspRoot.GetAttribute("NormalMaterial") == "Ст3" &&
              nspNodes.Count == 3 && nspOuter != null && nspInner != null && nspEngr != null &&
              hasCircleBulges && hasArcBulge &&
              nspOuter.SelectSingleNode("CommonProperty")?.Attributes?["offsetDis"]?.Value == "0.2" &&
              nspInner.SelectSingleNode("CommonProperty")?.Attributes?["offsetDis"]?.Value == "-0.15" &&
              nspOuter.SelectSingleNode("leadIn")?.Attributes?["Type"]?.Value == "3",
            "NspSheetWriter exports valid RayTools .nsp XML with O/I contours, CUT/ENGRAVE, arc/circle bulges, kerf, and leads");

        // Regression 41: NspProjectReader roundtrip + real RayTools .nsp file load
        var nspLoaded = NspProjectReader.Load(nspPath);
        var reloadedPart = nspLoaded.Project.Parts.Single();
        Check(nspLoaded.Project.Layout.TotalCount == 1 &&
              reloadedPart.ThicknessMm == 3.0 && reloadedPart.Material == "Ст3" &&
              reloadedPart.Geometry.Elements.Any(e => e.Kind == ElementKind.Arc && e.Layer == "CUT") &&
              reloadedPart.Geometry.Elements.Any(e => e.Kind == ElementKind.Circle && e.Layer == "CUT") &&
              reloadedPart.Geometry.Elements.Any(e => e.Layer == "ENGRAVE") &&
              nspLoaded.CamOptions.EnableKerf && nspLoaded.CamOptions.EnableLead &&
              LayoutSafety.ValidateAll(nspLoaded.Project.Layout, out _),
            "NspProjectReader roundtrips exported .nsp back into validated PartDefinition, sheet, and CAM options");

        string realNsp = @"D:\РАБОТА\ТЕСТЫ\NEST\ConsystoNest_20261215_001229_006.nsp";
        if (File.Exists(realNsp))
        {
            var realLoaded = NspProjectReader.Load(realNsp);
            foreach (var rp in realLoaded.Project.Parts) NestingPolygonGeometry.AuditForNesting(rp);
            Check(realLoaded.Project.Parts.Count > 0 && realLoaded.Project.Layout.TotalCount > 0 &&
                  LayoutSafety.ValidateAll(realLoaded.Project.Layout, out _),
                $"NspProjectReader opens real RayTools .nsp cleanly (types={realLoaded.Project.Parts.Count}, parts={realLoaded.Project.Layout.TotalCount})");
        }
        string realNsp3 = @"D:\РАБОТА\ТЕСТЫ\NEST\ConsystoNest_20261215_003619_003.nsp";
        if (File.Exists(realNsp3))
        {
            var realLoaded3 = NspProjectReader.Load(realNsp3);
            foreach (var rp in realLoaded3.Project.Parts) NestingPolygonGeometry.AuditForNesting(rp);
            Check(realLoaded3.Project.Parts.Count == 9 && realLoaded3.Project.Layout.TotalCount == 9,
                $"NspProjectReader opens complex RayTools .nsp and passes AuditForNesting on all 9 parts");
        }
        // 11 checks for KitSheetFillOptimizer ("Fill N sheets with max kits") + AdoptPartsAndLayout
        {
            static PartDefinition MakeRectKitPart(string name, double w, double h, int qty = 1, string mat = "Сталь", double thk = 2.0, bool allowMir = false)
            {
                var d = new DxfDrawing();
                d.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Rectangle, 0, 0, w, h)));
                return new PartDefinition("embedded://" + name, name, d, new Bounds2D(0, 0, w, h), qty, mat, thk, AllowAutoMirror: allowMir);
            }
            static PartDefinition MakeFrameWithHolePart(string name, double outerW, double outerH, double holeW, double holeH)
            {
                var d = new DxfDrawing();
                d.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Rectangle, 0, 0, outerW, outerH)));
                double hx = (outerW - holeW) / 2.0, hy = (outerH - holeH) / 2.0;
                d.Elements.AddRange(SheetGraphicGeometry.ToDxfElements(new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Rectangle, hx, hy, holeW, holeH)));
                return new PartDefinition("memory://" + name, name, d, new Bounds2D(0, 0, outerW, outerH), 1, "Сталь", 2.0);
            }

            var kitOpts1 = new NestingOptions(1000, 600, 8, 10);
            var equalKit = new[]
            {
                MakeRectKitPart("KitEqA", 200, 150, 1),
                MakeRectKitPart("KitEqB", 180, 120, 1),
                MakeRectKitPart("KitEqC", 140, 100, 1)
            };
            var kitRes1 = KitSheetFillOptimizer.FillSheets(equalKit, kitOpts1, new KitSheetFillRequest(1, null),
                new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, TimeLimitSeconds: 8));
            Check(kitRes1.Succeeded && kitRes1.KitsPlaced >= 2 && kitRes1.Layout != null &&
                  kitRes1.Layout.Sheets.Count == 1 &&
                  kitRes1.ScaledParts.All(p => p.Quantity == kitRes1.KitsPlaced) &&
                  kitRes1.Layout.TotalCount == kitRes1.ScaledParts.Sum(p => p.Quantity) &&
                  LayoutSafety.ValidateAll(kitRes1.Layout, out _),
                $"KitSheetFill places equal max kits ({kitRes1.KitsPlaced}) on 1 sheet safely");

            var ratioKit = new[]
            {
                MakeRectKitPart("KitRatioA", 220, 140, 1),
                MakeRectKitPart("KitRatioB", 140, 100, 2),
                MakeRectKitPart("KitRatioC", 100, 80, 3)
            };
            var kitRes1Ratio = KitSheetFillOptimizer.FillSheetsFast(ratioKit, kitOpts1, new KitSheetFillRequest(1, null));
            var kitRes2Ratio = KitSheetFillOptimizer.FillSheets(ratioKit, kitOpts1, new KitSheetFillRequest(2, null),
                new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, TimeLimitSeconds: 8));
            Check(kitRes1Ratio.Succeeded && kitRes2Ratio.Succeeded &&
                  kitRes2Ratio.KitsPlaced > kitRes1Ratio.KitsPlaced &&
                  kitRes2Ratio.Layout != null && kitRes2Ratio.Layout.Sheets.Count <= 2 &&
                  kitRes2Ratio.ScaledParts[0].Quantity == kitRes2Ratio.KitsPlaced &&
                  kitRes2Ratio.ScaledParts[1].Quantity == kitRes2Ratio.KitsPlaced * 2 &&
                  kitRes2Ratio.ScaledParts[2].Quantity == kitRes2Ratio.KitsPlaced * 3 &&
                  LayoutSafety.ValidateAll(kitRes2Ratio.Layout, out _),
                $"KitSheetFill preserves 1:2:3 ratios across 2 sheets ({kitRes2Ratio.KitsPlaced} kits > 1-sheet {kitRes1Ratio.KitsPlaced})");

            // Cross-sheet interleaving: 1 kit = 286,400 mm² (> 50% of 980x580=568,400 mm²) -> 1 sheet fits 1, 2 sheets fit 3 (> 2*1)
            var interleaveOpts = new NestingOptions(1000, 600, 10, 10);
            var interleaveKit = new[]
            {
                MakeRectKitPart("InterBig", 520, 320, 1),
                MakeRectKitPart("InterSmall", 400, 300, 1)
            };
            var inter1 = KitSheetFillOptimizer.FillSheetsFast(interleaveKit, interleaveOpts, new KitSheetFillRequest(1, null));
            var inter2 = KitSheetFillOptimizer.FillSheets(interleaveKit, interleaveOpts, new KitSheetFillRequest(2, null),
                new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, TimeLimitSeconds: 8));
            Check(inter1.Succeeded && inter1.KitsPlaced == 1 && inter2.Succeeded && inter2.KitsPlaced == 3 &&
                  inter2.Layout != null && inter2.Layout.Sheets.Count == 2 &&
                  LayoutSafety.ValidateAll(inter2.Layout, out _),
                "KitSheetFill packs 3 kits across 2 sheets when 1 sheet only fits 1 kit");

            // Cap respected when MaxKits < capacity
            var capRes = KitSheetFillOptimizer.FillSheets(equalKit, kitOpts1, new KitSheetFillRequest(2, 2),
                new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, TimeLimitSeconds: 6));
            Check(capRes.Succeeded && capRes.KitsPlaced == 2 && capRes.Layout != null &&
                  capRes.Layout.Sheets.Count <= 2 && LayoutSafety.ValidateAll(capRes.Layout, out _),
                "KitSheetFill respects requested MaxKits cap when sheet capacity is higher");

            // Cap exceeding capacity returns max that fits
            var overCapRes = KitSheetFillOptimizer.FillSheets(equalKit, kitOpts1, new KitSheetFillRequest(1, 50),
                new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, TimeLimitSeconds: 6));
            Check(overCapRes.Succeeded && overCapRes.KitsPlaced >= 2 && overCapRes.KitsPlaced < 50 &&
                  overCapRes.Layout != null && overCapRes.Layout.Sheets.Count == 1 &&
                  LayoutSafety.ValidateAll(overCapRes.Layout, out _),
                $"KitSheetFill returns max fitting ({overCapRes.KitsPlaced}) when requested MaxKits=50 exceeds 1 sheet");

            // Impossible 1 kit on 1 sheet
            var tooBigKit = new[]
            {
                MakeRectKitPart("TooBigA", 900, 500, 1),
                MakeRectKitPart("TooBigB", 900, 500, 1)
            };
            var failRes = KitSheetFillOptimizer.FillSheets(tooBigKit, kitOpts1, new KitSheetFillRequest(1, null),
                new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, TimeLimitSeconds: 5));
            Check(!failRes.Succeeded && failRes.KitsPlaced == 0 && failRes.MinSheetsForOneKit >= 2,
                $"KitSheetFill rejects impossible 1-sheet kit and reports MinSheetsForOneKit={failRes.MinSheetsForOneKit}");

            // Irregular contour-in-hole kit: frame 450x450 with 300x300 hole + 220x220 inner part on 960x500 sheet
            // Rectangular packers need >1 sheet for 2 kits; contour-aware nests inner square inside frame hole => 2 kits on 1 sheet!
            var holeOpts = new NestingOptions(960, 500, 8, 10);
            var holeKit = new[]
            {
                MakeFrameWithHolePart("HoleFrame", 450, 450, 300, 300),
                MakeRectKitPart("HoleInner", 220, 220, 1)
            };
            var holeFast = KitSheetFillOptimizer.FillSheetsFast(holeKit, holeOpts, new KitSheetFillRequest(1, null));
            var holeContour = KitSheetFillOptimizer.FillSheets(holeKit, holeOpts, new KitSheetFillRequest(1, null),
                new IrregularNestingSettings(Trials: 4, RotationStepDegrees: 90, TimeLimitSeconds: 10));
            Check(holeFast.Succeeded && holeFast.KitsPlaced == 1 &&
                  holeContour.Succeeded && holeContour.KitsPlaced == 2 &&
                  holeContour.Layout != null && holeContour.Layout.Sheets.Count == 1 &&
                  LayoutSafety.ValidateAll(holeContour.Layout, out _),
                $"KitSheetFill nests irregular hole-in-frame kit (contour={holeContour.KitsPlaced} vs fast={holeFast.KitsPlaced})");

            // Multi-material kit: 2 materials cannot fit on 1 sheet, succeed on 2 sheets
            var multiMatKit = new[]
            {
                MakeRectKitPart("MatSteel", 200, 150, 1, "Сталь", 2.0),
                MakeRectKitPart("MatAlum", 200, 150, 1, "Алюминий", 3.0)
            };
            var multiMat1 = KitSheetFillOptimizer.FillSheets(multiMatKit, kitOpts1, new KitSheetFillRequest(1, null),
                new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, TimeLimitSeconds: 5));
            var multiMat2 = KitSheetFillOptimizer.FillSheets(multiMatKit, kitOpts1, new KitSheetFillRequest(2, null),
                new IrregularNestingSettings(Trials: 3, RotationStepDegrees: 90, TimeLimitSeconds: 6));
            Check(!multiMat1.Succeeded && multiMat1.MinSheetsForOneKit == 2 &&
                  multiMat2.Succeeded && multiMat2.KitsPlaced >= 2 &&
                  multiMat2.Layout != null && multiMat2.Layout.Sheets.Count == 2 &&
                  LayoutSafety.ValidateAll(multiMat2.Layout, out _),
                $"KitSheetFill separates materials onto distinct sheets (1-sheet fails, 2-sheet fits {multiMat2.KitsPlaced} kits)");

            // Angle & mirror invariants + LayoutSession.AdoptPartsAndLayout + .cnest roundtrip
            bool orthoOk = kitRes1.Layout!.Sheets.SelectMany(s => s.Placements)
                .All(p => new[] { 0.0, 90.0, 180.0, 270.0 }.Any(a => Math.Abs(PlacementGeometry.Normalize(p.RotationDegrees) - a) < 1e-6));
            bool noMirrors = kitRes1.Layout.Sheets.SelectMany(s => s.Placements).All(p => !p.Mirrored);
            Check(orthoOk && noMirrors, "KitSheetFill respects RotationStepDegrees=90 and AllowAutoMirror=false");

            var kitSession = new LayoutSession();
            var kitMaps = equalKit.Select(_ => new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut }).ToArray();
            kitSession.LoadProject(equalKit, kitMaps, ShelfNesting.PlaceByMaterialAndThickness(equalKit, kitOpts1), "kit-init");
            kitSession.AdoptPartsAndLayout(kitRes1.ScaledParts, kitRes1.Layout, "kit-fill", kitRes1.SummaryMessage);
            string kitCnest = Path.Combine(dir, "kit-fill-roundtrip.cnest");
            NestingProjectStore.Save(kitCnest, kitSession.Parts, kitSession.LayerMaps, kitSession.Layout!);
            var kitLoaded = NestingProjectStore.Load(kitCnest);
            Check(kitSession.ExpectedCount == kitRes1.ScaledParts.Sum(p => p.Quantity) &&
                  kitLoaded.Layout.TotalCount == kitSession.ExpectedCount &&
                  LayoutSafety.ValidateAll(kitLoaded.Layout, out _),
                "LayoutSession.AdoptPartsAndLayout and .cnest Save/Load roundtrip preserve kit quantities and placements");
        }
    }

    // MCP v2 Stage 1: LayoutExperiment sheet metadata/graphics copy, sheet transfer, atomic batch, AddSheet/RemoveEmptySheets, live IPC
    {
        var mcpWs = new LayoutWorkspace();
        var mcpPartA = Polygon("McpA", new[] { (0d,0d), (120d,0d), (120d,80d), (0d,80d) });
        var mcpPartB = Polygon("McpB", new[] { (0d,0d), (100d,0d), (100d,60d), (0d,60d) }) with { AllowAutoMirror = false };
        var mcpOpts = new NestingOptions(1000, 500, 5, 10);
        var mcpLayout = new NestingResult { Options = mcpOpts };
        var mcpSheet0 = new NestingSheet { Index = 0, Material = "Ст3", ThicknessMm = 3.0 };
        var mcpPlA = new NestingPlacement(mcpPartA, 1, 10, 10, 0, 0, false);
        var mcpPlB = new NestingPlacement(mcpPartB, 1, 200, 10, 0, 0, false);
        mcpSheet0.Placements.AddRange(new[] { mcpPlA, mcpPlB });
        mcpSheet0.Graphics.Add(new SheetGraphicItem(Guid.NewGuid(), "ENGRAVE", GraphicShapeKind.Line, 10, 10, 50, 10));
        mcpLayout.Sheets.Add(mcpSheet0);
        var mcpMaps = new[]
        {
            new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut },
            new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut }
        };
        mcpWs.Session.LoadProject(new[] { mcpPartA, mcpPartB }, mcpMaps, mcpLayout, "mcp-stage1-init");

        var exp1 = mcpWs.CreateExperiment();
        Check(exp1.Layout.Sheets[0].Material == "Ст3" &&
              Math.Abs(exp1.Layout.Sheets[0].ThicknessMm - 3.0) < 1e-9 &&
              exp1.Layout.Sheets[0].Graphics.Count == 1,
            "LayoutExperiment.Create preserves sheet material, thickness and graphics");

        var moveSheetRes = exp1.SetPlacement(mcpPlB.Id, 25, 25, 90, false, sheetIndex: 1);
        Check(moveSheetRes.Ok &&
              exp1.Layout.Sheets.Count == 2 &&
              exp1.Layout.Sheets[0].Placements.Count == 1 &&
              exp1.Layout.Sheets[1].Placements.Count == 1 &&
              exp1.Layout.Sheets[1].Placements[0].SheetIndex == 1 &&
              Math.Abs(exp1.Layout.Sheets[1].Placements[0].OriginX - 25) < 1e-9,
            "LayoutExperiment.SetPlacement moves placement to auto-created target sheetIndex");

        var batchFail = exp1.BatchSetPlacements(new[]
        {
            new ExperimentPlacementUpdate(mcpPlA.Id, 300, 100, 0, false, 0),
            new ExperimentPlacementUpdate(mcpPlB.Id, 40, 40, 0, true, 1) // forbidden mirror
        });
        Check(!batchFail.Ok &&
              Math.Abs(exp1.Layout.Sheets[0].Placements[0].OriginX - 10) < 1e-9 &&
              Math.Abs(exp1.Layout.Sheets[1].Placements[0].OriginX - 25) < 1e-9,
            "LayoutExperiment.BatchSetPlacements rolls back atomically on error");

        var batchOk = exp1.BatchSetPlacements(new[]
        {
            new ExperimentPlacementUpdate(mcpPlA.Id, 50, 50, 0, false, 0),
            new ExperimentPlacementUpdate(mcpPlB.Id, 220, 50, 0, false, 0)
        });
        Check(batchOk.Ok &&
              exp1.Layout.Sheets[0].Placements.Count == 2 &&
              exp1.Layout.Sheets[1].Placements.Count == 0,
            "LayoutExperiment.BatchSetPlacements moves multiple placements across sheets");

        int addedIdx = exp1.AddSheet("АМг6", 2.0);
        int removedCount = exp1.RemoveEmptySheets();
        Check(addedIdx == 2 && removedCount == 2 &&
              exp1.Layout.Sheets.Count == 1 &&
              exp1.Layout.Sheets[0].Index == 0 &&
              exp1.Layout.Sheets[0].Placements.All(p => p.SheetIndex == 0),
            "LayoutExperiment.AddSheet and RemoveEmptySheets compact and reindex sheets");

        // Live NestingIpcServer + NestingIpcClient + NestingRouter roundtrip
        string testPipe = "Consysto.Nesting.Smoke." + Guid.NewGuid().ToString("N");
        var ipcRouter = new NestingRouter(mcpWs, "Consysto Nesting Smoke", "0.5.11");
        await using var ipcServer = new NestingIpcServer((op, argsJson) => Task.FromResult(ipcRouter.Execute(op, argsJson)), testPipe);
        Check(ipcServer.TryStart(out var ipcErr), "NestingIpcServer starts on test pipe: " + ipcErr);
        var ipcClient = new NestingIpcClient(testPipe);

        var createDoc = JsonDocument.Parse(ipcClient.CallRawAsync(NestingOperations.ExperimentCreate).GetAwaiter().GetResult());
        string ipcExpId = createDoc.RootElement.GetProperty("id").GetString()!;
        var addSheetDoc = JsonDocument.Parse(ipcClient.CallRawAsync(NestingOperations.ExperimentAddSheet, new { experimentId = ipcExpId }).GetAwaiter().GetResult());
        int newSheetIdx = addSheetDoc.RootElement.GetProperty("sheetIndex").GetInt32();
        Check(newSheetIdx == 1, "IPC experiment-add-sheet returns sheetIndex=1");

        var batchDoc = JsonDocument.Parse(ipcClient.CallRawAsync(NestingOperations.ExperimentBatchSet, new
        {
            experimentId = ipcExpId,
            placements = new object[]
            {
                new { placementId = mcpPlA.Id.ToString("N"), x = 40.0, y = 40.0, angle = 0.0, mirrored = false, sheetIndex = 0 },
                new { placementId = mcpPlB.Id.ToString("N"), x = 30.0, y = 30.0, angle = 90.0, mirrored = false, sheetIndex = 1 }
            }
        }).GetAwaiter().GetResult());
        Check(batchDoc.RootElement.GetProperty("sheets").GetInt32() == 2 &&
              batchDoc.RootElement.GetProperty("valid").GetBoolean(),
            "IPC experiment-batch-set validates multi-sheet transfer");

        var proposeDoc = JsonDocument.Parse(ipcClient.CallRawAsync(NestingOperations.ExperimentPropose, new
        {
            experimentId = ipcExpId,
            expectedRevision = mcpWs.Session.RevisionId,
            note = "Smoke batch proposal"
        }).GetAwaiter().GetResult());
        Check(proposeDoc.RootElement.GetProperty("status").GetString() == "pending-operator-confirmation" &&
              mcpWs.Pending != null &&
              LayoutWorkspace.ChangedIds(mcpWs.Session.Layout, mcpWs.Pending.Layout).Length == 2,
            "IPC experiment-propose creates pending proposal with 2 changed placements");

        var applyOutcome = mcpWs.ApplyPending();
        Check(applyOutcome.Ok &&
              mcpWs.Session.Layout!.Sheets.Count == 2 &&
              mcpWs.Session.Layout.Sheets[1].Placements.Count == 1,
            "ApplyPending applies multi-sheet batch proposal");

        ipcServer.StopAsync().GetAwaiter().GetResult();
    }

    // MCP v2 Stage 2: LayoutSession part mutations, HeadlessHostBridge, NestingRouter v2, import/optimize/kit_fill/save/open & concurrent cancel
    {
        static void WriteRectDxf(string filePath, double w, double h)
        {
            var lines = new List<string>
            {
                "0","SECTION","2","HEADER","9","$INSUNITS","70","4","0","ENDSEC",
                "0","SECTION","2","ENTITIES",
                "0","LINE","8","CUT","10","0","20","0","11",w.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"21","0",
                "0","LINE","8","CUT","10",w.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"20","0","11",w.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"21",h.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                "0","LINE","8","CUT","10",w.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"20",h.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"11","0","21",h.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                "0","LINE","8","CUT","10","0","20",h.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),"11","0","21","0",
                "0","ENDSEC","0","EOF"
            };
            File.WriteAllText(filePath, string.Join("\r\n", lines) + "\r\n");
        }

        // License gate check: status works without license, mutations refuse
        var lockedWs = new LayoutWorkspace();
        var lockedRouter = new NestingRouter(lockedWs, "Consysto Nesting Smoke", "0.5.11", () => "Лицензия не активна");
        var lockedStatus = JsonDocument.Parse(JsonSerializer.Serialize(
            lockedRouter.Execute(NestingOperations.Status, null), NestingProtocol.Json));
        Check(!lockedStatus.RootElement.GetProperty("licenseUnlocked").GetBoolean() &&
              lockedStatus.RootElement.GetProperty("mode").GetString() == "headless",
            "MCP status works even when license is not active");
        bool lockedRefused = false;
        try { lockedRouter.Execute(NestingOperations.RunNesting, null); }
        catch (NestingIpcException) { lockedRefused = true; }
        Check(lockedRefused, "MCP run-nesting refuses when license gate fails");

        // Full headless workflow
        var ws2 = new LayoutWorkspace();
        var bridge2 = new HeadlessHostBridge(ws2, new NestingSessionOptions());
        var router2 = new NestingRouter(ws2, bridge2, "Consysto Nesting Smoke", "0.5.11");

        string importDir = Path.Combine(dir, "mcp-import");
        Directory.CreateDirectory(importDir);
        string dxf1 = Path.Combine(importDir, "2мм_Ст3_2шт_TestBracket.dxf");
        string dxf2 = Path.Combine(importDir, "2мм_Ст3_1шт_TestPlate.dxf");
        WriteRectDxf(dxf1, 120, 80);
        WriteRectDxf(dxf2, 100, 60);

        var impRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.ImportParts, JsonSerializer.SerializeToElement(new
            {
                paths = new[] { importDir },
                parseFileNames = true,
                defaultMaterial = "Ст3",
                defaultThicknessMm = 2.0
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        Check(impRes.RootElement.GetProperty("added").GetInt32() == 2 &&
              ws2.Session.Parts.Count == 2 &&
              ws2.Session.ExpectedCount == 3,
            "MCP import-parts imports folder DXF with filename metadata parsing (2 parts, 3 pcs)");

        var sheetOptRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.SetSheetOptions, JsonSerializer.SerializeToElement(new
            {
                widthMm = 1500.0,
                heightMm = 1000.0,
                gapMm = 5.0,
                marginMm = 10.0,
                reserveRightMm = 150.0,
                rotationStepDeg = 45
            }, NestingProtocol.Json)), NestingProtocol.Json));
        Check(sheetOptRes.RootElement.GetProperty("options").GetProperty("reserveRightMm").GetDouble() == 150.0 &&
              sheetOptRes.RootElement.GetProperty("options").GetProperty("rotationStepDegrees").GetInt32() == 45,
            "MCP set-sheet-options updates sheet size, reserveRightMm, and rotationStepDeg");

        var updRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.UpdatePart, JsonSerializer.SerializeToElement(new
            {
                partIndex = 1,
                allowAutoMirror = true,
                bendCount = 2
            }, NestingProtocol.Json)), NestingProtocol.Json));
        Check(updRes.RootElement.GetProperty("changedParts").GetInt32() == 1 &&
              ws2.Session.Parts[1].AllowAutoMirror &&
              ws2.Session.Parts[1].BendCount == 2,
            "MCP update-part updates metadata and bendCount");

        var fastRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.RunNesting, JsonSerializer.SerializeToElement(new
            {
                mode = "fast"
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        Check(fastRes.RootElement.GetProperty("applied").GetBoolean() &&
              ws2.Session.Layout != null &&
              ws2.Session.Layout.TotalCount == 3 &&
              LayoutSafety.ValidateAll(ws2.Session.Layout, out _),
            "MCP run-nesting mode=fast places all parts safely");

        var optRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.RunNesting, JsonSerializer.SerializeToElement(new
            {
                mode = "optimize",
                budgetSeconds = 3
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        double optMaxX = ws2.Session.Layout!.Sheets.SelectMany(s => s.Placements)
            .Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        Check(optRes.RootElement.GetProperty("applied").GetBoolean() &&
              optMaxX <= 1350.0 + 0.1 &&
              LayoutSafety.ValidateAll(ws2.Session.Layout, out _),
            $"MCP run-nesting mode=optimize respects ReserveRightMm=150 (maxX={optMaxX:0.##})");

        var kitRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.RunNesting, JsonSerializer.SerializeToElement(new
            {
                mode = "kit_fill",
                budgetSeconds = 4,
                targetSheets = 1,
                maxKits = 3
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        Check(kitRes.RootElement.GetProperty("ok").GetBoolean() &&
              kitRes.RootElement.GetProperty("kitsPlaced").GetInt32() == 3 &&
              ws2.Session.ExpectedCount == 9 &&
              LayoutSafety.ValidateAll(ws2.Session.Layout!, out _),
            $"MCP run-nesting mode=kit_fill scales kits to 3 and packs onto 1 sheet ({kitRes.RootElement.GetRawText()})");

        var resetKitRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.ResetKitQuantities, null), NestingProtocol.Json));
        Check(resetKitRes.RootElement.GetProperty("reset").GetBoolean() &&
              ws2.Session.ExpectedCount == 3,
            "MCP reset-kit-quantities restores 1 kit quantities");

        var kitRes2 = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.RunNesting, JsonSerializer.SerializeToElement(new
            {
                mode = "kit_fill",
                budgetSeconds = 4,
                targetSheets = 1,
                maxKits = 3
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        Check(kitRes2.RootElement.GetProperty("ok").GetBoolean() &&
              kitRes2.RootElement.GetProperty("kitsPlaced").GetInt32() == 3,
            "MCP run-nesting mode=kit_fill repeats cleanly after reset");

        string savePath = Path.Combine(dir, "mcp-stage2.cnest");
        router2.Execute(NestingOperations.SaveProject, JsonSerializer.SerializeToElement(new { path = savePath }, NestingProtocol.Json));
        bool overwriteRefused = false;
        try
        {
            router2.Execute(NestingOperations.SaveProject, JsonSerializer.SerializeToElement(new { path = savePath, overwrite = false }, NestingProtocol.Json));
        }
        catch (NestingIpcException) { overwriteRefused = true; }
        Check(overwriteRefused, "MCP save-project refuses overwriting without overwrite=true");

        router2.Execute(NestingOperations.SaveProject, JsonSerializer.SerializeToElement(new { path = savePath, overwrite = true }, NestingProtocol.Json));
        router2.Execute(NestingOperations.RemoveParts, JsonSerializer.SerializeToElement(new { clearAll = true }, NestingProtocol.Json));
        Check(ws2.Session.Parts.Count == 0 && ws2.Session.Layout == null, "MCP remove-parts clearAll=true clears session");

        var openRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.OpenProject, JsonSerializer.SerializeToElement(new { path = savePath }, NestingProtocol.Json)), NestingProtocol.Json));
        Check(openRes.RootElement.GetProperty("ok").GetBoolean() &&
              ws2.Session.Parts.Count == 2 &&
              ws2.Session.TotalCount == 9,
            "MCP open-project restores saved .cnest project");

        // MCP v2 Stage 3: SheetSvgRenderer, render-sheet (svg), production-report, calculate-cost, export-files, estimate-folder-quote
        var directSvg = SheetSvgRenderer.Render(ws2.Session.Layout!, 0, ws2.Session.Parts);
        Check(directSvg.Svg.Contains("<svg", StringComparison.Ordinal) &&
              directSvg.Svg.Contains("<path", StringComparison.Ordinal) &&
              directSvg.PlacementCount == 9 &&
              directSvg.RemnantCount >= 1,
            "SheetSvgRenderer renders valid SVG with placements and remnants");

        string svgOutPath = Path.Combine(dir, "sheet-render.svg");
        var renderSvgRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.RenderSheet, JsonSerializer.SerializeToElement(new
            {
                sheetIndex = 0,
                format = "svg",
                source = "live",
                widthPx = 1000,
                outputPath = svgOutPath
            }, NestingProtocol.Json)), NestingProtocol.Json));
        Check(renderSvgRes.RootElement.GetProperty("ok").GetBoolean() &&
              File.Exists(svgOutPath) &&
              new FileInfo(svgOutPath).Length > 200,
            "MCP render-sheet format=svg writes valid SVG file");

        bool svgOverwriteBlocked = false;
        try
        {
            router2.Execute(NestingOperations.RenderSheet, JsonSerializer.SerializeToElement(new
            {
                sheetIndex = 0,
                format = "svg",
                outputPath = svgOutPath,
                overwrite = false
            }, NestingProtocol.Json));
        }
        catch (NestingIpcException) { svgOverwriteBlocked = true; }
        Check(svgOverwriteBlocked, "MCP render-sheet refuses overwriting outputPath without overwrite=true");

        var prodRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.ProductionReport, null), NestingProtocol.Json));
        var prodRep = prodRes.RootElement.GetProperty("report");
        Check(prodRes.RootElement.GetProperty("ok").GetBoolean() &&
              prodRep.GetProperty("sheetCount").GetInt32() == 1 &&
              prodRep.GetProperty("partMassKg").GetDouble() > 0 &&
              prodRep.GetProperty("cutLengthMm").GetDouble() > 0,
            "MCP production-report returns valid masses and cut lengths");

        var costRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.Execute(NestingOperations.CalculateCost, JsonSerializer.SerializeToElement(new
            {
                markupPercent = 20.0,
                vatPercent = 20.0,
                customRates = new object[]
                {
                    new { material = "*", thicknessMm = 2.0, cutPricePerMeter = 100.0, piercePrice = 10.0, metalPricePerKg = 150.0 }
                }
            }, NestingProtocol.Json)), NestingProtocol.Json));
        var mcpCostRep = costRes.RootElement.GetProperty("cost");
        Check(costRes.RootElement.GetProperty("ok").GetBoolean() &&
              mcpCostRep.GetProperty("totalCost").GetDouble() > 0,
            "MCP calculate-cost computes non-zero totalCost with custom rates");

        string exportDir = Path.Combine(dir, "mcp-export");
        foreach (string fmt in new[] { "dxf", "lxds", "nsp", "xlsx_production", "xlsx_cost", "xlsx_numbering", "svg" })
        {
            var expOut = JsonDocument.Parse(JsonSerializer.Serialize(
                router2.ExecuteAsync(NestingOperations.ExportFiles, JsonSerializer.SerializeToElement(new
                {
                    format = fmt,
                    outputDir = exportDir,
                    fileNamePrefix = "stage3"
                }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
            var filesArr = expOut.RootElement.GetProperty("files");
            Check(expOut.RootElement.GetProperty("ok").GetBoolean() &&
                  filesArr.GetArrayLength() >= 1 &&
                  filesArr[0].GetProperty("sizeBytes").GetInt64() > 0,
                $"MCP export-files format={fmt} writes non-empty output");
        }

        bool expOverwriteBlocked = false;
        try
        {
            router2.ExecuteAsync(NestingOperations.ExportFiles, JsonSerializer.SerializeToElement(new
            {
                format = "dxf",
                outputDir = exportDir,
                fileNamePrefix = "stage3",
                overwrite = false
            }, NestingProtocol.Json)).GetAwaiter().GetResult();
        }
        catch (NestingIpcException) { expOverwriteBlocked = true; }
        Check(expOverwriteBlocked, "MCP export-files refuses overwriting without overwrite=true");

        // Isolated quote folder test (2 distinct material x thickness groups)
        string quoteInDir = Path.Combine(dir, "quote-in");
        string quoteOutDir = Path.Combine(dir, "quote-out");
        Directory.CreateDirectory(quoteInDir);
        WriteRectDxf(Path.Combine(quoteInDir, "2мм_Ст3_2шт_QuoteA.dxf"), 120, 80);
        WriteRectDxf(Path.Combine(quoteInDir, "4мм_АМг6_1шт_QuoteB.dxf"), 150, 100);
        string revBeforeQuote = ws2.Session.RevisionId;
        var quoteRes = JsonDocument.Parse(JsonSerializer.Serialize(
            router2.ExecuteAsync(NestingOperations.EstimateFolderQuote, JsonSerializer.SerializeToElement(new
            {
                folderPath = quoteInDir,
                budgetSeconds = 3,
                exportDir = quoteOutDir
            }, NestingProtocol.Json)).GetAwaiter().GetResult(), NestingProtocol.Json));
        Check(quoteRes.RootElement.GetProperty("ok").GetBoolean() &&
              quoteRes.RootElement.GetProperty("groups").GetArrayLength() == 2 &&
              quoteRes.RootElement.GetProperty("exportedFiles").GetArrayLength() >= 4 &&
              ws2.Session.RevisionId == revBeforeQuote,
            "MCP estimate-folder-quote groups 2 materials, exports quote files, and leaves active session untouched");

        // Concurrent IPC server test: status + cancel-nesting while run-nesting is active
        string concPipe = "Consysto.Nesting.Smoke.Conc." + Guid.NewGuid().ToString("N");
        await using var concServer = new NestingIpcServer((op, a) => router2.ExecuteAsync(op, a), concPipe);
        Check(concServer.TryStart(out var concErr), "Concurrent NestingIpcServer starts: " + concErr);
        var concClient1 = new NestingIpcClient(concPipe);
        var concClient2 = new NestingIpcClient(concPipe);

        var longTask = concClient1.CallRawAsync(NestingOperations.RunNesting, new { mode = "optimize", budgetSeconds = 12 });
        bool sawBusy = false;
        for (int attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(50);
            var stDoc = JsonDocument.Parse(await concClient2.CallRawAsync(NestingOperations.Status));
            if (stDoc.RootElement.GetProperty("busy").GetBoolean())
            {
                sawBusy = true;
                var cancelDoc = JsonDocument.Parse(await concClient2.CallRawAsync(NestingOperations.CancelNesting));
                Check(cancelDoc.RootElement.GetProperty("cancelled").GetBoolean(),
                    "Concurrent cancel-nesting cancels active run-nesting");
                break;
            }
            if (longTask.IsCompleted) break;
        }
        try { await longTask; } catch (NestingIpcException) { /* Cancelled */ }
        Check(sawBusy || longTask.IsCompleted, "Concurrent IPC status observed busy or fast completion without deadlock");
        await concServer.StopAsync();
    }

    // Regression 38 (MCP 1.1): Propose snapshots layout & freezes experiment against post-proposal tampering
    {
        var ws11 = new LayoutWorkspace();
        var p11 = Polygon("PropFreeze", new[] { (0d, 0d), (100d, 0d), (100d, 60d), (0d, 60d) }) with { Quantity = 1 };
        var opts11 = new NestingOptions(600, 400, 8, 10);
        ws11.Session.LoadProject(
            new[] { p11 },
            new[] { new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut } },
            ShelfNesting.Place(new[] { p11 }, opts11),
            "init");
        var router11 = new NestingRouter(ws11, new HeadlessHostBridge(ws11), "smoke", "1.0");

        var exp11 = ws11.CreateExperiment();
        var pid11 = exp11.Layout.Sheets[0].Placements[0].Id;
        double origX11 = exp11.Layout.Sheets[0].Placements[0].OriginX;
        double origY11 = exp11.Layout.Sheets[0].Placements[0].OriginY;
        Check(exp11.Move(new[] { pid11 }, 25, 15).Ok, "Experiment move before Propose succeeds");
        double proposedX11 = exp11.Layout.Sheets[0].Placements[0].OriginX;
        double proposedY11 = exp11.Layout.Sheets[0].Placements[0].OriginY;

        var propRes11 = ws11.Propose(exp11.Id, ws11.Session.RevisionId, "freeze-check");
        Check(propRes11.Ok && exp11.IsFrozen && ws11.Pending != null && ws11.Pending.ProposalRevision != null,
            "Propose freezes experiment and stores ProposalRevision");
        Check(!exp11.Move(new[] { pid11 }, 50, 0).Ok, "Frozen experiment rejects Move");
        Check(!exp11.SetPlacement(pid11, 100, 100, 0, false).Ok, "Frozen experiment rejects SetPlacement");
        bool addSheetBlocked11 = false;
        try { exp11.AddSheet(); } catch (InvalidOperationException) { addSheetBlocked11 = true; }
        Check(addSheetBlocked11, "Frozen experiment rejects AddSheet");

        bool routerMoveBlocked11 = false;
        try
        {
            await router11.ExecuteAsync(NestingOperations.ExperimentMove,
                JsonDocument.Parse($"{{\"experimentId\":\"{exp11.Id}\",\"dx\":10,\"dy\":0}}").RootElement);
        }
        catch (NestingIpcException) { routerMoveBlocked11 = true; }
        Check(routerMoveBlocked11, "NestingRouter blocks ExperimentMove on frozen experiment");

        var pendingPl11 = ws11.Pending!.Layout.Sheets[0].Placements[0];
        Check(Math.Abs(pendingPl11.OriginX - proposedX11) < 1e-6 && Math.Abs(pendingPl11.OriginY - proposedY11) < 1e-6,
            "Pending proposal layout stays at proposed coordinates");
        var apply11 = ws11.ApplyPending();
        Check(apply11.Ok &&
              Math.Abs(ws11.Session.Layout!.Sheets[0].Placements[0].OriginX - proposedX11) < 1e-6 &&
              Math.Abs(ws11.Session.Layout.Sheets[0].Placements[0].OriginY - proposedY11) < 1e-6 &&
              Math.Abs(proposedX11 - origX11) > 1.0,
            "ApplyPending applies exact proposed coordinates");

        // Verify ProposalRevision tamper check rejects external mutation of Pending.Layout
        var exp11b = ws11.CreateExperiment();
        var pid11b = exp11b.Layout.Sheets[0].Placements[0].Id;
        Check(exp11b.Move(new[] { pid11b }, -10, 0).Ok, "Second experiment move succeeds");
        Check(ws11.Propose(exp11b.Id, ws11.Session.RevisionId, "tamper-check").Ok, "Second Propose succeeds");
        ws11.Pending!.Layout.Sheets[0].Placements[0] = ws11.Pending.Layout.Sheets[0].Placements[0] with { OriginX = 333 };
        var tamperApply11 = ws11.ApplyPending();
        Check(!tamperApply11.Ok && ws11.Pending == null &&
              Math.Abs(ws11.Session.Layout.Sheets[0].Placements[0].OriginX - proposedX11) < 1e-6,
            "ApplyPending rejects tampered Pending.Layout via ProposalRevision check");
    }

    // Regression 39 (MCP 1.2): kit_fill obeys desktop operator confirmation gate
    {
        var ws12 = new LayoutWorkspace();
        var simHost12 = new DesktopSimHostBridge(ws12) { DirectControl = false };
        var p12 = Polygon("KitGate", new[] { (0d, 0d), (200d, 0d), (200d, 100d), (0d, 100d) }) with { Quantity = 1 };
        ws12.Session.LoadProject(
            new[] { p12 },
            new[] { new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut } },
            ShelfNesting.Place(new[] { p12 }, simHost12.GetSessionOptions().ToNestingOptions()),
            "init");
        var router12 = new NestingRouter(ws12, simHost12, "smoke", "1.0");
        string initRev12 = ws12.Session.RevisionId;

        var kitPropRaw = await router12.ExecuteAsync(NestingOperations.RunNesting,
            JsonDocument.Parse("{\"mode\":\"kit_fill\",\"targetSheets\":1,\"maxKits\":2}").RootElement);
        using var kitPropDoc = JsonDocument.Parse(JsonSerializer.Serialize(kitPropRaw, NestingProtocol.Json));
        Check(kitPropDoc.RootElement.GetProperty("ok").GetBoolean() &&
              kitPropDoc.RootElement.GetProperty("status").GetString() == "pending-operator-confirmation" &&
              ws12.Pending != null && ws12.Pending.UpdatedParts != null &&
              ws12.Session.RevisionId == initRev12 && ws12.Session.Parts[0].Quantity == 1 &&
              simHost12.AppliedKitCount == 0,
            "kit_fill in protected desktop mode creates proposal without mutating live session");

        ws12.RejectPending("test-reject");
        Check(ws12.Pending == null && ws12.Session.RevisionId == initRev12 &&
              ws12.Session.Parts[0].Quantity == 1 && simHost12.AppliedKitCount == 0,
            "Rejecting kit_fill proposal leaves live session and kit count untouched");

        simHost12.DirectControl = true;
        var kitPropExplicit = await router12.ExecuteAsync(NestingOperations.RunNesting,
            JsonDocument.Parse("{\"mode\":\"kit_fill\",\"targetSheets\":1,\"maxKits\":2,\"asProposal\":true}").RootElement);
        using var kitExpDoc = JsonDocument.Parse(JsonSerializer.Serialize(kitPropExplicit, NestingProtocol.Json));
        Check(kitExpDoc.RootElement.GetProperty("status").GetString() == "pending-operator-confirmation" &&
              ws12.Pending != null && ws12.Session.RevisionId == initRev12 && simHost12.AppliedKitCount == 0,
            "kit_fill with explicit asProposal=true proposes even when AllowDirectControl is true");

        var applyKit12 = ws12.ApplyPending();
        Check(applyKit12.Ok && ws12.Pending == null && ws12.Session.Parts[0].Quantity == 2 &&
              ws12.Session.Layout!.TotalCount == 2 && simHost12.AppliedKitCount == 2,
            "Applying kit_fill proposal adopts scaled parts, layout, and records kit fill");
    }

    // Regression 40: Arbitrary-angle RotateAroundPoint and LayoutSession.RotateAround (part, microjoints, and group)
    {
        var pRot = Polygon("FreeRotPart", new[] { (0d, 0d), (100d, 0d), (100d, 50d), (0d, 50d) }) with { Quantity = 2 };
        var resRot = new NestingResult { Options = new NestingOptions(1000, 600, 5, 10) };
        var shRot = new NestingSheet { Index = 0 };
        var mjCam = new PlacementCamSettings(CustomMicrojoints: new[] { new CustomMicrojoint(110, 20, 2.0) });
        shRot.Placements.Add(new NestingPlacement(pRot, 1, 10, 20, 0, 0, false) { Cam = mjCam });
        shRot.Placements.Add(new NestingPlacement(pRot, 2, 200, 20, 0, 0, false));
        resRot.Sheets.Add(shRot);

        // Rotate first part by 37.5° around its bottom-left corner (10, 20)
        bool okSingle = LayoutGroupCommands.RotateAroundPoint(resRot, 0, new[] { 0 }, 37.5, 10, 20, out _, out _, allowDraft: true);
        var plAfter = resRot.Sheets[0].Placements[0];
        var oldMinAfter = PlacementGeometry.RotatedCutBounds(plAfter.Part, plAfter.RotationDegrees, plAfter.Mirrored);
        // Bottom-left corner (0,0) rotated around (10,20) remains at (10,20)
        double cornerX = plAfter.OriginX - oldMinAfter.MinX;
        double cornerY = plAfter.OriginY - oldMinAfter.MinY;
        double rad37 = 37.5 * Math.PI / 180.0;
        double expMjX = 10 + 100 * Math.Cos(rad37);
        double expMjY = 20 + 100 * Math.Sin(rad37);
        var mjAfter = plAfter.Cam!.CustomMicrojoints![0];
        Check(okSingle &&
              Math.Abs(plAfter.RotationDegrees - 37.5) < 1e-6 &&
              Math.Abs(cornerX - 10) < 1e-5 && Math.Abs(cornerY - 20) < 1e-5 &&
              Math.Abs(mjAfter.WorldX - expMjX) < 1e-5 && Math.Abs(mjAfter.WorldY - expMjY) < 1e-5,
            "RotateAroundPoint keeps pivot corner fixed and rotates microjoints accurately");

        // Group RotateAround via LayoutSession
        var wsRot = new LayoutWorkspace();
        wsRot.Session.LoadProject(
            new[] { pRot },
            new[] { new Dictionary<string, LayerOperation> { ["CUT"] = LayerOperation.Cut } },
            resRot,
            "init-rot");
        var b0Before = PlacementGeometry.PlacedCutBounds(wsRot.Session.Layout!.Sheets[0].Placements[0]);
        var b1Before = PlacementGeometry.PlacedCutBounds(wsRot.Session.Layout.Sheets[0].Placements[1]);
        static double Dist2D(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
        double distBefore = Dist2D((b1Before.MinX + b1Before.MaxX - b0Before.MinX - b0Before.MaxX) * 0.5,
                                   (b1Before.MinY + b1Before.MaxY - b0Before.MinY - b0Before.MaxY) * 0.5);
        var grpOutcome = wsRot.Session.RotateAround(0, new[] { 0, 1 }, -23.4, 150, 100, allowDraft: true);
        var b0After = PlacementGeometry.PlacedCutBounds(wsRot.Session.Layout.Sheets[0].Placements[0]);
        var b1After = PlacementGeometry.PlacedCutBounds(wsRot.Session.Layout.Sheets[0].Placements[1]);
        double distAfter = Dist2D((b1After.MinX + b1After.MaxX - b0After.MinX - b0After.MaxX) * 0.5,
                                  (b1After.MinY + b1After.MaxY - b0After.MinY - b0After.MaxY) * 0.5);
        Check(grpOutcome.Ok &&
              Math.Abs(wsRot.Session.Layout.Sheets[0].Placements[0].RotationDegrees - 14.1) < 1e-5 &&
              Math.Abs(wsRot.Session.Layout.Sheets[0].Placements[1].RotationDegrees - 336.6) < 1e-5 &&
              Math.Abs(distBefore - distAfter) < 1e-4 &&
              wsRot.Session.Journal.Last().Kind == "rotate",
            "LayoutSession.RotateAround rotates group around pivot preserving inter-part distance and history");
    }

    // Regression 41 (Audit 1.4): RemnantOrientationRefiner frontier compression works without inner EffectiveScore
    {
        var dxf14 = new Consysto.FlatPattern.Geometry.DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d, 0d, 180d, 0d), (180d, 0d, 180d, 120d), (180d, 120d, 0d, 120d), (0d, 120d, 0d, 0d) })
            dxf14.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var part14 = new PartDefinition("test://audit14", "audit14", dxf14, new Bounds2D(0, 0, 180, 120));
        var opts14 = new NestingOptions(1250, 2500, 8, 10);
        var layout14 = new NestingResult { Options = opts14 };
        var sheet14 = new NestingSheet { Index = 0 };
        sheet14.Placements.Add(new NestingPlacement(part14, 1, 10, 10, 0));
        sheet14.Placements.Add(new NestingPlacement(part14, 2, 10, 138, 0));
        sheet14.Placements.Add(new NestingPlacement(part14, 3, 450, 10, 0));
        layout14.Sheets.Add(sheet14);

        var refined14 = RemnantOrientationRefiner.Refine(
            layout14,
            report: null,
            cancellationToken: CancellationToken.None,
            budget: TimeSpan.FromSeconds(2),
            cornerPreference: PackingCornerPreference.Auto,
            minimumRemnantDimensionMm: 100);
        double scoreBefore14 = NestingQuality.EffectiveScore(layout14);
        double scoreAfter14 = NestingQuality.EffectiveScore(refined14);
        Check(LayoutSafety.ValidateAll(refined14, out _) &&
              refined14.TotalCount == 3 &&
              scoreAfter14 <= scoreBefore14 + 1e-6,
            $"Audit 1.4: RemnantOrientationRefiner validates and preserves/improves quality ({scoreBefore14:0} -> {scoreAfter14:0}) without inner EffectiveScore");
    }

    // Regression 42 (Audit 1.5): Shared Stopwatch budget in OptimizeByMaterialAndThickness across 7 groups
    {
        var dxf15 = new Consysto.FlatPattern.Geometry.DxfDrawing();
        foreach (var (x1, y1, x2, y2) in new[] { (0d, 0d, 180d, 0d), (180d, 0d, 180d, 110d), (180d, 110d, 0d, 110d), (0d, 110d, 0d, 0d) })
            dxf15.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
        var baseBounds15 = new Bounds2D(0, 0, 180, 110);
        var specs = new[]
        {
            ("St3", 1.0), ("St3", 2.0), ("St3", 3.0), ("St3", 4.0), ("St3", 5.0),
            ("AISI304", 2.0), ("AISI304", 3.0)
        };
        var multiParts = specs.Select((sp, idx) =>
            new PartDefinition($"test://grp-{idx}", $"grp-{idx}", dxf15, baseBounds15, Material: sp.Item1, ThicknessMm: sp.Item2)
            with { Quantity = 3 }).ToArray();
        var opts15 = new NestingOptions(1250, 2500, 8, 10);
        var settings15 = new IrregularNestingSettings(TimeLimitSeconds: 4, Trials: 4, RotationStepDegrees: 90);
        var sw15 = System.Diagnostics.Stopwatch.StartNew();
        var multiRes = IrregularNestingOptimizer.OptimizeByMaterialAndThickness(
            multiParts, opts15, settings15, report: null, cancellationToken: CancellationToken.None);
        sw15.Stop();
        Check(LayoutSafety.ValidateAll(multiRes.Layout, out _) &&
              multiRes.Layout.TotalCount == 21 &&
              multiRes.Layout.Sheets.Count == 7 &&
              sw15.Elapsed.TotalSeconds <= 8.5,
            $"Audit 1.5: OptimizeByMaterialAndThickness 7 groups stayed within shared budget ({sw15.Elapsed.TotalSeconds:0.00}s <= 8.5s)");
    }

        PartDefinition MakeRectWithHole(string name, double w, double h, double x1, double y1, double x2, double y2, bool allowMirror = true)
        {
            var outer = new[] { (0d, 0d), (w, 0d), (w, h), (0d, h) };
            if (x2 > x1 && y2 > y1)
            {
                var innerClockwise = new[] { (x1, y1), (x1, y2), (x2, y2), (x2, y1) };
                return Polygon(name, outer, innerClockwise) with { AllowAutoMirror = allowMirror };
            }
            return Polygon(name, outer) with { AllowAutoMirror = allowMirror };
        }

        var opts43 = new NestingOptions(1200, 1000, 8, 10);
        // Regression 42: donor counts above the former cutoffs are searched under a time budget.
        var tailOptions = new NestingOptions(1000, 800, 8, 10);
        var tailPart = Polygon("largeTailDonor", new[] { (0d, 0d), (30d, 0d), (30d, 20d), (0d, 20d) });
        NestingResult BuildTailFixture(int count, string prefix)
        {
            var fixture = new NestingResult { Options = tailOptions };
            fixture.Sheets.Add(new NestingSheet { Index = 0 });
            var tail = new NestingSheet { Index = 1 };
            for (int i = 0; i < count; i++)
                tail.Placements.Add(new NestingPlacement(tailPart with { Name = prefix + i }, i + 1,
                    10 + (i % 6) * 40, 10 + (i / 6) * 30, 1, 0, false));
            fixture.Sheets.Add(tail);
            return fixture;
        }
        var dteLargeTail = BuildTailFixture(29, "DTE-large-");
        var dteLargeResult = DistributedTailEliminator.TryEliminateTrailingSheet(
            dteLargeTail, TimeSpan.FromSeconds(4), 90);
        Check(dteLargeResult != null && dteLargeResult.Sheets.Count == 1 &&
              dteLargeResult.TotalCount == 29 && LayoutSafety.ValidateAll(dteLargeResult, out _),
            "Regression 42: DistributedTailEliminator handles 29 donor parts without a count cutoff");

        var sparrowLargeTail = BuildTailFixture(13, "Sparrow-large-");
        var sparrowLargeResult = SparrowSeparationSolver.TryEliminateLastSheet(
            sparrowLargeTail, TimeSpan.FromSeconds(4), 90);
        Check(sparrowLargeResult != null && sparrowLargeResult.Sheets.Count == 1 &&
              sparrowLargeResult.TotalCount == 13 && LayoutSafety.ValidateAll(sparrowLargeResult, out _),
            "Regression 42: SparrowSeparationSolver handles 13 donor parts without a count cutoff");

        // Regression 43: frame, ring and nested parts remain safe with orthogonal and any-angle search.
        foreach (int step43 in new[] { 90, 1 })
        {
            var frame43a = MakeRectWithHole("frame43a-" + step43, 825, 555, 42, 38, 783, 510);
            var ring43a = MakeRectWithHole("ring43a-" + step43, 500, 300, 30, 30, 470, 270);
            var small43 = Enumerable.Range(0, 4)
                .Select(i => MakeRectWithHole("small43-" + step43 + "-" + i, 60, 40, 0, 0, 0, 0)).ToArray();
            var layout43 = new NestingResult { Options = opts43 };
            var sheet43 = new NestingSheet { Index = 0 };
            sheet43.Placements.Add(new NestingPlacement(frame43a, 1, 10, 10, 0, 0, false));
            sheet43.Placements.Add(new NestingPlacement(ring43a, 1, 100, 100, 0, 0, false));
            for (int i = 0; i < small43.Length; i++)
                sheet43.Placements.Add(new NestingPlacement(small43[i], 1, 140 + i * 70, 140, 0, 0, false));
            layout43.Sheets.Add(sheet43);
            var result43 = FrameHolePacker.TryPackHoles(layout43, step43, TimeSpan.FromSeconds(1));
            var bounds43 = result43.Sheets[0].Placements.Select(PlacementGeometry.PlacedCutBounds).ToArray();
            double spanX43 = bounds43.Max(b => b.MaxX) - bounds43.Min(b => b.MinX);
            double spanY43 = bounds43.Max(b => b.MaxY) - bounds43.Min(b => b.MinY);
            Check(spanX43 * spanY43 <= 570.0 * 845.0,
                $"Regression 43 (step={step43}): all parts remain inside frame envelope ({spanX43:0.#}x{spanY43:0.#})");
            Check(LayoutSafety.ValidateAll(result43, out _) && result43.Sheets.Count == 1 && result43.TotalCount == 6,
                $"Regression 43 (step={step43}): frame+ring+4 parts remain safe on one sheet");
            if (step43 >= 90)
                Check(result43.Sheets[0].Placements.All(p => Math.Abs(p.RotationDegrees % 90.0) < 1e-6),
                    "Regression 43 (step=90): strictly orthogonal angles preserved");
        }

        // Regression 44: FrameHolePacker respects AllowAutoMirror=false.
        var noMirFrame = MakeRectWithHole("noMirFrame", 825, 555, 42, 38, 783, 510, allowMirror: false);
        var noMirL = Polygon("noMirL", new[] { (0d, 0d), (260d, 0d), (260d, 40d), (40d, 40d), (40d, 160d), (0d, 160d) }) with { AllowAutoMirror = false };
        var noMirBar = MakeRectWithHole("noMirBar", 200, 45, 0, 0, 0, 0, allowMirror: false);
        var noMirLayout = new NestingResult { Options = opts43 };
        var nmSh = new NestingSheet { Index = 0 };
        nmSh.Placements.Add(new NestingPlacement(noMirFrame, 1, 10, 10, 0, 0, false));
        nmSh.Placements.Add(new NestingPlacement(noMirL, 1, 10, 575, 0, 0, false));
        nmSh.Placements.Add(new NestingPlacement(noMirBar, 1, 280, 575, 0, 0, false));
        noMirLayout.Sheets.Add(nmSh);
        var nmPacked = FrameHolePacker.TryPackHoles(noMirLayout, 90, TimeSpan.FromSeconds(2));
        Check(LayoutSafety.ValidateAll(nmPacked, out _) && nmPacked.Sheets[0].Placements.All(p => !p.Mirrored),
            "Regression 44: FrameHolePacker respects AllowAutoMirror=false");

        // Regression 45: ContourPocketRefiner moves a top-frontier part into a closed hole.
        var frame43 = MakeRectWithHole("frame43", 825, 555, 42, 38, 783, 510);
        var bar43 = MakeRectWithHole("bar43", 200, 45, 0, 0, 0, 0);
        var cprLayout = new NestingResult { Options = opts43 };
        var cprSh = new NestingSheet { Index = 0 };
        cprSh.Placements.Add(new NestingPlacement(frame43, 1, 10, 10, 0, 90, false));
        cprSh.Placements.Add(new NestingPlacement(bar43, 1, 10, 845, 0, 0, false));
        cprLayout.Sheets.Add(cprSh);
        var cprRes = ContourPocketRefiner.Refine(cprLayout, TimeSpan.FromSeconds(2), 90);
        double maxYAfter = cprRes.Layout.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);
        Check(LayoutSafety.ValidateAll(cprRes.Layout, out _) && maxYAfter <= 836.0 && cprRes.AfterScore < cprRes.BeforeScore,
            $"Regression 45: ContourPocketRefiner moves top-frontier bar into closed hole (maxY 862 -> {maxYAfter:0.#})");

        // Regression 46: repeated nesting improves the supplied layout rather than dropping its incumbent.
        var improveSourceIds = noMirLayout.Sheets.SelectMany(s => s.Placements).Select(p => p.Id).ToHashSet();
        double improveSourceScore = NestingQuality.EffectiveScore(noMirLayout);
        var improvedExisting = IrregularNestingOptimizer.ImproveExistingLayout(
            noMirLayout, TimeSpan.FromSeconds(2), rotationStepDegrees: 90);
        var improvedExistingIds = improvedExisting.Sheets.SelectMany(s => s.Placements).Select(p => p.Id).ToHashSet();
        Check(LayoutSafety.ValidateAll(improvedExisting, out _) &&
              improvedExisting.TotalCount == noMirLayout.TotalCount &&
              improvedExisting.Sheets.Count <= noMirLayout.Sheets.Count &&
              NestingQuality.EffectiveScore(improvedExisting) <= improveSourceScore + 1e-6 &&
              improveSourceIds.SetEquals(improvedExistingIds),
            "Regression 46: ImproveExistingLayout preserves incumbent parts and placement IDs without degrading the layout");

        // Regression 47: mixed-material layouts are improved locally without cross-material transfers.
        var mixedLayout = new NestingResult { Options = opts43 };
        var mixedSheetA = new NestingSheet { Index = 0, Material = "Steel", ThicknessMm = 2, Options = opts43 };
        mixedSheetA.Placements.AddRange(noMirLayout.Sheets[0].Placements.Select(p => p with { SheetIndex = 0 }));
        var mixedPartB = MakeRectWithHole("mixedPartB", 70, 40, 0, 0, 0, 0);
        var mixedSheetB = new NestingSheet { Index = 1, Material = "Aluminum", ThicknessMm = 1, Options = opts43 };
        mixedSheetB.Placements.Add(new NestingPlacement(mixedPartB, 1, 50, 50, 1));
        mixedLayout.Sheets.Add(mixedSheetA);
        mixedLayout.Sheets.Add(mixedSheetB);
        var mixedIds = mixedLayout.Sheets.SelectMany(s => s.Placements).Select(p => p.Id).ToHashSet();
        var mixedImproved = IrregularNestingOptimizer.ImproveExistingLayout(
            mixedLayout, TimeSpan.FromSeconds(1), rotationStepDegrees: 90);
        Check(LayoutSafety.ValidateAll(mixedImproved, out _) &&
              mixedImproved.TotalCount == mixedLayout.TotalCount &&
              mixedImproved.Sheets.Count <= mixedLayout.Sheets.Count &&
              mixedIds.SetEquals(mixedImproved.Sheets.SelectMany(s => s.Placements).Select(p => p.Id)),
            "Regression 47: mixed-material improvement stays sheet-local and preserves every placement ID");

    Console.WriteLine($"{assertions}/{assertions} smoke tests passed");
}
finally {try{Directory.Delete(dir,true);}catch{}}
if(args.Length>0)
{
    var folder=args[0];
    int valid=0,invalid=0;
    var accepted=new List<PartDefinition>();
    if(File.Exists(folder) && Path.GetExtension(folder).Equals(".cnest",
        StringComparison.OrdinalIgnoreCase))
    {
        var project=NestingProjectStore.Load(folder);
        if(!LayoutSafety.ValidateAll(project.Layout,out var issue))
            throw new Exception("Old project invalid: "+issue);
        if(args.Length>=2 && args[1].Equals("group",
            StringComparison.OrdinalIgnoreCase))
        {
            var run=ContourGroupSearch.Refine(project.Layout,
                TimeSpan.FromSeconds(args.Length>=3?double.Parse(args[2],
                    System.Globalization.CultureInfo.InvariantCulture):6),
                randomSeed:4217);
            var before=NestingQuality.Measure(project.Layout);
            var after=NestingQuality.Measure(run.Layout);
            Console.WriteLine($"GROUP contour: neighborhoods={run.Neighborhoods}, "+
                $"rebuilt={run.CompletedRepairs}, improvements={run.Improvements}, "+
                $"accepted-worse={run.AcceptedWorse}, checked={run.CandidateChecks}, "+
                $"offcut={before.LargestCleanEdgeRemnantMm2/1e6:0.000} -> "+
                $"{after.LargestCleanEdgeRemnantMm2/1e6:0.000} m²");
        }
        else if(args.Length>=2 && args[1].Equals("pocket",
            StringComparison.OrdinalIgnoreCase))
        {
            var startScore=NestingQuality.Measure(project.Layout);
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var refiner=ContourPocketRefiner.Refine(project.Layout,
                TimeSpan.FromSeconds(args.Length>=3?double.Parse(args[2],
                    System.Globalization.CultureInfo.InvariantCulture):8),
                report:null);
            Console.WriteLine($"POCKET: {refiner.Moves} moves; "+
                $"{refiner.InsideHoles} actual-hole placements; "+
                $"{refiner.Evaluations} candidate validations; "+
                $"offcut {startScore.LargestCleanEdgeRemnantMm2/1e6:0.000}"+
                $" -> {NestingQuality.Measure(refiner.Layout).LargestCleanEdgeRemnantMm2/1e6:0.000} m²; "+
                $"score {refiner.BeforeScore:0} -> {refiner.AfterScore:0}; elapsed {watch.ElapsedMilliseconds} ms");
            for(int i=0;i<project.Layout.Sheets[0].Placements.Count;i++)
            {
                var old=project.Layout.Sheets[0].Placements[i];
                var newOne=refiner.Layout.Sheets[0].Placements[i];
                if(old!=newOne)
                    Console.WriteLine($"NESTED #{i:00} {old.Part.Name}: "+
                        $"({old.OriginX:0},{old.OriginY:0}) -> "+
                        $"({newOne.OriginX:0},{newOne.OriginY:0}) "+
                        $"θ={newOne.RotationDegrees:0}");
            }
        }
        else if(args.Length>=2 && args[1].Equals("macro", StringComparison.OrdinalIgnoreCase))
        {
            var outcome = IrregularNestingOptimizer.Optimize(project.Parts, project.Layout.Options,
                new IrregularNestingSettings(Trials: 2, ReserveRightMm: 1046));
            double maxX = outcome.Layout.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
            Console.WriteLine($"OPTIMIZER WITH RESERVE 1046: sheets={outcome.Layout.Sheets.Count}, total={outcome.Layout.TotalCount}, maxX={maxX:0.1} mm, valid={LayoutSafety.ValidateAll(outcome.Layout, out _)}");
            return;
        }
        else if(args.Length>=2 && args[1].Equals("classify", StringComparison.OrdinalIgnoreCase))
        {
            foreach(var (part, i) in project.Parts.Select((p, idx)=>(p, idx)))
            {
                var morph = MacroNestingEngine.Classify(part);
                Console.WriteLine($"#{i:00} {part.Name}: {morph.Kind} (FillRatio={morph.FillRatio:0.0%}, {morph.Bounds.Width:0.0}x{morph.Bounds.Height:0.0}, Cavities={morph.Cavities.Count})");
            }
            return;
        }
        else if(args.Length>=2 && args[1].Equals("holes",
            StringComparison.OrdinalIgnoreCase))
        {
            foreach(var (placement,index) in project.Layout.Sheets[0].Placements
                .Select((p,i)=>(p,i)))
            {
                var shape=NestingPolygonGeometry.Build(placement.Part,placement.RotationDegrees,
                    placement.Mirrored);
                var b=PlacementGeometry.PlacedCutBounds(placement);
                var rings=shape.Paths.Select(r=>
                {
                    var xs=r.Select(x=>x.X).ToArray();
                    var ys=r.Select(x=>x.Y).ToArray();
                    double rw=(xs.Max()-xs.Min())/1000d;
                    double rh=(ys.Max()-ys.Min())/1000d;
                    return $"{rw:0}x{rh:0}({Math.Sign(Clipper2Lib.Clipper.Area(r))})";
                }).ToArray();
                Console.WriteLine($"#{index:00} {placement.Part.Name} ({b.Width:0}x{b.Height:0}) "+
                    $" at {b.MinX:0},{b.MinY:0} θ={placement.RotationDegrees:0}, "+
                    $"rings={string.Join(",",rings)}");
            }
        }
        else if(args.Length>=2&&args[1].Equals("issues",
            StringComparison.OrdinalIgnoreCase))
        {
            var current=project.Layout;
            var first=current.Sheets[0].Placements[0];
            int index=current.Sheets[0].Placements.Count;
            current.Sheets[0].Placements.Add(first with{Instance=999});
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var diagnostic=LayoutSafety.InspectIssues(current,0);
            if(!diagnostic.Conflicting.Contains(0) ||
               !diagnostic.Conflicting.Contains(index) ||
               diagnostic.ConflictingPairs==0)
                throw new Exception("Duplicate real contour not diagnosed.");
            Console.WriteLine($"Real 43-DXF conflict inspector: "+
                $"{diagnostic.ConflictingPairs} pairs, "+
                $"{diagnostic.Conflicting.Count} colored parts, "+
                $"{watch.Elapsed.TotalMilliseconds:0} ms");
            // Real imported contours, not synthetic rectangles: ensure the
            // selected part can turn freely on an already intersecting sheet.
            var oldPlacement=current.Sheets[0].Placements[index];
            if(!LayoutGroupCommands.Rotate(current,0,new[]{index},90,false,
                out var reason90,out var rollback90,allowDraft:true))
                throw new Exception("90-degree real DXF draft rotation failed: "+reason90);
            if(!LayoutGroupCommands.Rotate(current,0,new[]{index},15,false,
                out var reason15,out var rollback15,allowDraft:true))
                throw new Exception("15-degree real DXF draft rotation failed: "+reason15);
            if(Math.Abs(current.Sheets[0].Placements[index].RotationDegrees-PlacementGeometry.Normalize(oldPlacement.RotationDegrees+105))>1e-7)
                throw new Exception("Real DXF rotation lost its target angle");
            LayoutGroupCommands.Restore(current,0,rollback15);
            LayoutGroupCommands.Restore(current,0,rollback90);
            if(current.Sheets[0].Placements[index]!=oldPlacement)
                throw new Exception("Real DXF draft rotation Undo lost original placement");
            Console.WriteLine("43-source real CUT: overlapping 90° + 15° rotation and two-step Undo PASS");            current.Sheets[0].Placements.RemoveAt(index);
            if(!LayoutSafety.ValidateAll(current,out var restoredReason))
                throw new Exception("Diagnostic mutated original project: "+restoredReason);
        }
        else if(args.Length>=2)
        {
            double seconds=double.Parse(args[1],
                System.Globalization.CultureInfo.InvariantCulture);
            var result=AdaptiveAlnsSearch.Refine(project.Parts,project.Layout.Options,
                project.Layout,TimeSpan.FromSeconds(seconds),
                randomSeed:45147,adaptationSegment:12);
            if(!LayoutSafety.ValidateAll(result.Layout,out var failure) ||
               result.Layout.TotalCount!=project.Layout.TotalCount)
                throw new Exception("ALNS project compatibility invalid: "+failure);
            Console.WriteLine($"ALNS standalone: iterations={result.Iterations} "+
                $"improvements={result.Improvements} accepted-worse={result.AcceptedWorse} "+
                $"offcut {NestingQuality.Measure(project.Layout).LargestCleanEdgeRemnantMm2/1e6:0.###}"+
                $" -> {result.Quality.LargestCleanEdgeRemnantMm2/1e6:0.###} m²");
            Console.WriteLine("Destroy usage: "+
                string.Join("; ",result.DestroyOperators.Select(o=>$"{o.Name}={o.Used}({o.Weight:0.00})")));
            Console.WriteLine("Repair usage: "+
                string.Join("; ",result.RepairOperators.Select(o=>$"{o.Name}={o.Used}({o.Weight:0.00})")));
        }        var macroLayout = MacroNestingEngine.BuildMacroLayout(project.Parts, project.Layout.Options);
        if (macroLayout != null)
        {
            var q = NestingQuality.Measure(macroLayout);
            double maxX = macroLayout.Sheets[0].Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
            Console.WriteLine($"MACRO LAYOUT: 1 sheet, {macroLayout.TotalCount} parts, maxX={maxX:0.1} mm, offcut={q.LargestCleanEdgeRemnantMm2/1e6:0.000} m² (edge {q.LongestCleanEdgeMm:0.1} mm), valid={LayoutSafety.ValidateAll(macroLayout, out _)}");
        }
        Console.WriteLine($"CNEST compatibility: {project.Parts.Count} sources, "+
            $"{project.Layout.TotalCount} placements, {project.Layout.Sheets.Count} sheets, "+
            $"mirror permissions {project.Parts.Count(p=>p.AllowAutoMirror)}");
        return;
    }    if(File.Exists(folder))
    {
        var info=DxfLayerMapping.Inspect(folder);
        Console.WriteLine($"SOURCE {Path.GetFileName(folder)}: "+string.Join(", ",info.Layers.Select(x=>$"{x.Name} ({x.ElementCount}): {x.Suggested}")));
        var map=info.Layers.ToDictionary(x=>x.Name,x=>x.Name=="0"?LayerOperation.Cut:x.Suggested,StringComparer.OrdinalIgnoreCase);
        var part=DxfLayerMapping.Build(info,1,map);
        var sheets=ShelfNesting.Place(new[]{part},new NestingOptions(3000,1500,8,10));
        var target=Path.Combine(Path.GetTempPath(),"layer-real-"+Guid.NewGuid().ToString("N")+".dxf");
        try{DxfSheetWriter.Export(sheets,0,target);Console.WriteLine($"REAL DXF passed: {part.Bounds.Width:0.##} x {part.Bounds.Height:0.##} mm, {part.Geometry.Elements.Count} primitives, exported {new FileInfo(target).Length} bytes");}
        finally {if(File.Exists(target))File.Delete(target);}
        return;
    }
    var candidates=Directory.EnumerateFiles(folder,"part_*.dxf").ToArray();
    if(candidates.Length==0)candidates=Directory.EnumerateFiles(folder,"*.dxf").ToArray();
    foreach(var file in candidates.Order())
    {
        try
        {
            var info=DxfLayerMapping.Inspect(file);
            // Benchmark-only explicit mapping; never change application's default.
            var map=info.Layers.ToDictionary(x=>x.Name,
                x=>x.Name=="0"?LayerOperation.Cut:x.Suggested,StringComparer.OrdinalIgnoreCase);
            var part=DxfLayerMapping.Build(info,1,map);
            accepted.Add(part);valid++;
            Console.WriteLine($"READY {Path.GetFileName(file)} {part.Bounds.Width:0.#}x{part.Bounds.Height:0.#}");
        }
        catch(Exception ex){invalid++;Console.WriteLine($"BLOCKED {Path.GetFileName(file)}: {ex.Message}");}
    }
    Console.WriteLine($"Real sample DXF: {valid} accepted / {invalid} blocked");
    Console.WriteLine($"Total bounding rectangles: {accepted.Sum(p=>p.Bounds.Width*p.Bounds.Height):0} mm²");
    if(accepted.Count>0)
    {
        var sheetOptions=new NestingOptions(args.Length>=3?double.Parse(args[1]):3000,args.Length>=3?double.Parse(args[2]):1500,8,10);
        var nest=ShelfNesting.Place(accepted,sheetOptions);
        Console.WriteLine($"Placed {nest.TotalCount} parts on {nest.Sheets.Count} sheets");
        var fr=FastRectanglePacker.Pack(accepted,sheetOptions,120);
        Console.WriteLine($"MaxRects: {fr.Sheets.Count} sheets; bounds "+string.Join("; ",fr.Sheets.Select(sh=>$"{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxX):0.#}x{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxY):0.#}")));
        Console.WriteLine("SHELF spans: "+string.Join("; ",nest.Sheets.Select(sh=>$"{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxX):0.#}x{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxY):0.#}")));
        var sw=System.Diagnostics.Stopwatch.StartNew();
        var improved=IrregularNestingOptimizer.Optimize(accepted,sheetOptions,
            new IrregularNestingSettings(Trials:3,RotationStepDegrees:90,MaxCandidatesPerPlacement:180,TimeLimitSeconds:args.Length>=6?int.Parse(args[5]):20));
        Console.WriteLine($"NFP benchmark: {improved.Layout.Sheets.Count} sheets, material {improved.MaterialAreaMm2:0.0} mm², utilization {improved.UtilizationPercent:0.00}%, attempts={improved.Attempts}, elapsed={sw.Elapsed.TotalSeconds:0.00}s, improvement={improved.ImprovedOverShelf}");
        if(!LayoutSafety.ValidateAll(improved.Layout,out var reason))throw new Exception("NFP validation failed: "+reason);
        Console.WriteLine("NFP spans: "+string.Join("; ",improved.Layout.Sheets.Select(sh=>$"{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxX):0.#}x{sh.Placements.Max(pl=>PlacementGeometry.PlacedCutBounds(pl).MaxY):0.#}")));
        Console.WriteLine($"NFP largest clean edge stock: {NestingQuality.Measure(improved.Layout).LargestCleanEdgeRemnantMm2/1e6:0.000} m²");
        // Operator principle check: reserve a clean right strip and see what
        // the search achieves inside the truncated area.
        if(args.Length>=7)
        {
            double reserveMm=double.Parse(args[6],System.Globalization.CultureInfo.InvariantCulture);
            var stripSettings=new IrregularNestingSettings(Trials:2,RotationStepDegrees:90,
                MaxCandidatesPerPlacement:180,TimeLimitSeconds:args.Length>=6?int.Parse(args[5]):20,
                ReserveRightMm:reserveMm);
            var stripRun=IrregularNestingOptimizer.Optimize(accepted,sheetOptions,stripSettings);
            var stripMetrics=NestingQuality.Measure(stripRun.Layout);
            double stripMaxX=stripRun.Layout.Sheets[0].Placements
                .Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
            double limit=sheetOptions.SheetWidthMm-sheetOptions.MarginMm-reserveMm;
            if(stripRun.Layout.TotalCount!=accepted.Sum(p=>p.Quantity)||
               !LayoutSafety.ValidateAll(stripRun.Layout,out _))
                throw new Exception("Reserved-strip run produced unsafe/incomplete layout");
            if(stripRun.Layout.Sheets.Count==1&&stripMaxX>limit+1e-6)
                throw new Exception($"Reserved strip violated: maxX {stripMaxX:0.##} > {limit:0.##}");
            Console.WriteLine($"RESERVE {reserveMm:0} mm: sheets={stripRun.Layout.Sheets.Count}, "+
                $"maxX={stripMaxX:0.#} (limit {limit:0.#}), utilization {stripRun.UtilizationPercent:0.##}%, "+
                $"clean edge {stripMetrics.LargestCleanEdgeRemnantMm2/1e6:0.000} m² ({stripMetrics.LongestCleanEdgeMm:0.#} mm), "+
                $"attempts={stripRun.Attempts}");
        }
        var bestLayout=improved.Layout;
        if(args.Length>=5)
        {
            var before=NestingQuality.Measure(improved.Layout);
            var budget=TimeSpan.FromSeconds(double.Parse(args[4],
                System.Globalization.CultureInfo.InvariantCulture));
            var result=GlobalNestingSearch.Refine(accepted,sheetOptions,improved.Layout,
                budget);
            var after=result.Quality;
            bestLayout=result.Layout;
            Console.WriteLine($"GA-ALNS: {result.Layout.Sheets.Count} sheets, " +
                $"evaluated={result.Evaluated}, improvements={result.Improvements}, "+
                $"largest rectangular edge offcut {before.LargestCleanEdgeRemnantMm2/1e6:0.000} -> "+
                $"{after.LargestCleanEdgeRemnantMm2/1e6:0.000} m², " +
                $"objective {before.Objective:0} -> {after.Objective:0}");
            if(!LayoutSafety.ValidateAll(result.Layout,out var error)) throw new Exception("Unsafe GA result: "+error);
            if(after.Sheets>before.Sheets || after.Objective>before.Objective+0.001)
                throw new Exception("Global search produced worse/unsafe layout: "+error);
        }
        if(args.Length>=5)
        {
            var alnsSeconds=double.Parse(args[4],
                System.Globalization.CultureInfo.InvariantCulture);
            var start=NestingQuality.Measure(bestLayout);
            var alns=AdaptiveAlnsSearch.Refine(accepted,sheetOptions,bestLayout,
                TimeSpan.FromSeconds(alnsSeconds),randomSeed:14571,
                adaptationSegment:20);
            if(!LayoutSafety.ValidateAll(alns.Layout,out var diag) ||
               alns.Layout.TotalCount!=accepted.Sum(p=>p.Quantity))
                throw new Exception("Adaptive ALNS produced unsafe/incomplete geometry: "+diag);
            if(alns.Quality.Objective>start.Objective+.001)
                throw new Exception("Adaptive ALNS discarded the valid incumbent.");
            if(alns.Quality.Objective<start.Objective)
                bestLayout=alns.Layout;
            Console.WriteLine($"ADAPTIVE ALNS: iterations={alns.Iterations}, "+
                $"accepted-worse={alns.AcceptedWorse}, improvements={alns.Improvements}, "+
                $"sheets={alns.Layout.Sheets.Count}, "+
                $"largest offcut {start.LargestCleanEdgeRemnantMm2/1e6:0.000} -> "+
                $"{alns.Quality.LargestCleanEdgeRemnantMm2/1e6:0.000} m²");
            Console.WriteLine("Adaptive destroy weights: "+
                string.Join("; ",alns.DestroyOperators.Select(o=>
                    $"{o.Name}:{o.Weight:0.##} ({o.Used})")));
            Console.WriteLine("Adaptive repair weights: "+
                string.Join("; ",alns.RepairOperators.Select(o=>
                    $"{o.Name}:{o.Weight:0.##} ({o.Used})")));
        }        if(args.Length>=4)
        {
            Directory.CreateDirectory(args[3]);
            string basePath=Path.Combine(args[3],"Platinum43_"+DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            if(bestLayout.Sheets.Count!=1)throw new Exception("Demo one-sheet layout was not found");
            DxfSheetWriter.Export(bestLayout,0,basePath+".dxf");
            var maps=accepted.Select(part=>
            {
                var ins=DxfLayerMapping.Inspect(part.SourcePath);
                return ins.Layers.ToDictionary(l=>l.Name,l=>l.Name=="0"?
                    LayerOperation.Cut:l.Suggested,StringComparer.OrdinalIgnoreCase);
            }).ToArray();
            NestingProjectStore.Save(basePath+".cnest",accepted,maps,bestLayout);
            var restored=NestingProjectStore.Load(basePath+".cnest");
            if(restored.Layout.TotalCount!=accepted.Sum(p=>p.Quantity) ||
               !LayoutSafety.ValidateAll(restored.Layout,out _))
                throw new Exception("Saved one-sheet project did not reopen correctly");
            var savedIds=bestLayout.Sheets.SelectMany(s=>s.Placements).Select(p=>p.Id).ToArray();
            var loadedIds=restored.Layout.Sheets.SelectMany(s=>s.Placements).Select(p=>p.Id).ToArray();
            if(savedIds.Length!=loadedIds.Length||!savedIds.ToHashSet().SetEquals(loadedIds))
                throw new Exception("Stable placement ids were not preserved by .cnest");
            Console.WriteLine("Placement ids preserved by .cnest: "+loadedIds.Length);
            Console.WriteLine("DEMO DXF: "+basePath+".dxf");
            Console.WriteLine("DEMO CNEST: "+basePath+".cnest");
        }
        string target=Path.Combine(Path.GetTempPath(),"nest-check-"+Guid.NewGuid().ToString("N")+".dxf");
        try{DxfSheetWriter.Export(improved.Layout,0,target);Console.WriteLine($"Optimized sheet DXF roundtrip validated: {new FileInfo(target).Length} bytes");}
        finally{if(File.Exists(target))File.Delete(target);}
    }
}


sealed class DesktopSimHostBridge : INestingHostBridge
{
    private readonly HeadlessHostBridge inner;
    public DesktopSimHostBridge(LayoutWorkspace workspace) => inner = new HeadlessHostBridge(workspace);
    public bool DirectControl { get; set; }
    public string HostKind => "desktop";
    public bool AllowDirectControl => DirectControl;
    public bool IsBusy => inner.IsBusy;
    public string? LicenseError() => inner.LicenseError();
    public string LicenseStatus => inner.LicenseStatus;
    public NestingSessionOptions GetSessionOptions() => inner.GetSessionOptions();
    public void ApplySessionOptions(NestingSessionOptions updated) => inner.ApplySessionOptions(updated);
    public ProductionSettings GetProductionSettings() => inner.GetProductionSettings();
    public CostCalculatorSettings GetCostCalculatorSettings() => inner.GetCostCalculatorSettings();
    public LxdsExportOptions GetLxdsExportOptions() => inner.GetLxdsExportOptions();
    public PartNumberingOptions GetPartNumberingOptions() => inner.GetPartNumberingOptions();
    public byte[]? RenderSheetPng(NestingResult layout, int sheetIndex, IReadOnlyList<PartDefinition> parts,
        SheetRenderOptions options, out int widthPx, out int heightPx) =>
        inner.RenderSheetPng(layout, sheetIndex, parts, options, out widthPx, out heightPx);
    public Task<T> RunOnHostThreadAsync<T>(Func<T> action) => inner.RunOnHostThreadAsync(action);
    public void OnSessionMutated(string operation) => inner.OnSessionMutated(operation);
    public Task<InventorIptExport?> TryExportInventorIptAsync(string iptPath, CancellationToken cancellationToken) =>
        inner.TryExportInventorIptAsync(iptPath, cancellationToken);
    public int AppliedKitCount => inner.AppliedKitCount;
    public IReadOnlyDictionary<PartDefinition, int> GetKitBaseQuantities() => inner.GetKitBaseQuantities();
    public void RecordKitFill(IReadOnlyDictionary<PartDefinition, int> baseQuantities, int kitsApplied, int? maxKits) =>
        inner.RecordKitFill(baseQuantities, kitsApplied, maxKits);
    public bool ResetKitQuantities() => inner.ResetKitQuantities();
    public CancellationToken BeginNestingOperation() => inner.BeginNestingOperation();
    public void EndNestingOperation() => inner.EndNestingOperation();
    public bool CancelNestingOperation() => inner.CancelNestingOperation();
}
