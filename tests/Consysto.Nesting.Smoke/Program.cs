using Consysto.Nesting.Core;
using Consysto.FlatPattern.Geometry;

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
        TimeSpan.FromMilliseconds(350),seed:93421);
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
        }        Console.WriteLine($"CNEST compatibility: {project.Parts.Count} sources, "+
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
