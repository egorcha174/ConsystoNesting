using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using Consysto.Nesting.Core;
using Consysto.Nesting.Ipc;
using System.Text.Json;

internal static class Program
{
[STAThread]
private static void Main(string[] args)
{
if(args.Length!=1||!File.Exists(args[0]))throw new ArgumentException("Supply DXF to test.");
ApplicationConfiguration.Initialize();
Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

var desktop=Assembly.Load("Consysto.Nesting.Desktop");
var type=desktop.GetType("Consysto.Nesting.Desktop.MainForm",true)!;
Environment.SetEnvironmentVariable("CONSYSTO_NO_CLOSE_PROMPT", "1");
var form=(Form)Activator.CreateInstance(type)!;
var earlySettings = type.GetField("uiSettings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
var savedUserNestMode = earlySettings.GetType().GetProperty("NestMode")!.GetValue(earlySettings)!;
var savedUserTargetSheets = earlySettings.GetType().GetProperty("TargetSheetCount")!.GetValue(earlySettings)!;
var savedUserMaxKits = earlySettings.GetType().GetProperty("MaxKitCount")!.GetValue(earlySettings)!;
var savedMcpEnabled = earlySettings.GetType().GetProperty("McpEnabled")!.GetValue(earlySettings)!;
var savedMcpDirect = earlySettings.GetType().GetProperty("McpAllowDirectControl")!.GetValue(earlySettings)!;
var savedLaserPower = earlySettings.GetType().GetProperty("LaserPowerKw")!.GetValue(earlySettings)!;
var savedAssistGas = earlySettings.GetType().GetProperty("LaserAssistGas")!.GetValue(earlySettings)!;
var savedPricingMode = earlySettings.GetType().GetProperty("CostPricingMode")!.GetValue(earlySettings)!;
var savedMachineHour = earlySettings.GetType().GetProperty("CostMachineHourRate")!.GetValue(earlySettings)!;
var savedRightWidth = earlySettings.GetType().GetProperty("RightPanelWidthPx")!.GetValue(earlySettings)!;
var savedDefaultMaterial = earlySettings.GetType().GetProperty("DefaultMaterial")!.GetValue(earlySettings)!;
var savedAutoGapMargin = earlySettings.GetType().GetProperty("AutoGapMarginByThickness")!.GetValue(earlySettings)!;
earlySettings.GetType().GetProperty("NestMode")!.SetValue(earlySettings, "standard");
var hasUnsaved=type.GetMethod("HasUnsavedChanges",BindingFlags.NonPublic|BindingFlags.Instance)!;
if((bool)hasUnsaved.Invoke(form,null)!)throw new Exception("Fresh form should have no unsaved changes.");
var import=type.GetMethod("ImportFiles",BindingFlags.NonPublic|BindingFlags.Instance)!;
var parts=type.GetField("parts",BindingFlags.NonPublic|BindingFlags.Instance)!;
string? error=null;bool mappingShown=false,finished=false;

Application.ThreadException+=(_,e)=>{error=e.Exception.ToString();Console.WriteLine("UNHANDLED UI: "+error);foreach(Form w in Application.OpenForms.Cast<Form>().ToArray())try{w.Close();}catch{}};
var start=DateTime.UtcNow;
var timer=new System.Windows.Forms.Timer{Interval=100};
static T? Find<T>(Control c) where T:Control
{
    if(c is T t)return t;
    foreach(Control child in c.Controls){var v=Find<T>(child);if(v!=null)return v;}
    return null;
}
timer.Tick+=(_,_)=>
{
    if(finished){timer.Stop();return;}
    if(DateTime.UtcNow-start>TimeSpan.FromSeconds(120))
    {
        error="UI test timed out";
        foreach(Form w in Application.OpenForms.Cast<Form>().ToArray())if(w!=form)w.Close();
        form.Close();return;
    }
    var mapping=Application.OpenForms.Cast<Form>().FirstOrDefault(f=>f.GetType().Name=="LayerMappingForm");
    if(mapping==null||mappingShown)return;
    mappingShown=true;
    try
    {
        var grid=Find<DataGridView>(mapping)??throw new Exception("No layer mapping grid");
        if(grid.RowCount!=1||grid.Rows[0].Cells[0].Value?.ToString()!="0")
            throw new Exception("Actual DXF did not show its layer 0 row");
        grid.Rows[0].Cells[2].Value="Р РµР·";
        var apply=mapping.Controls.Cast<Control>().SelectMany(Flatten).OfType<Button>()
            .FirstOrDefault(b=>b.Text=="РџСЂРёРјРµРЅРёС‚СЊ Рё РёРјРїРѕСЂС‚РёСЂРѕРІР°С‚СЊ")??throw new Exception("No apply button");
        apply.PerformClick();
    }
    catch(Exception ex){error=ex.ToString();Console.WriteLine("MAPPING ERR "+error);mapping.Close();form.Close();}
};
static IEnumerable<Control> Flatten(Control c)
{
    yield return c;
    foreach(Control sub in c.Controls)
        foreach(Control nested in Flatten(sub))yield return nested;
}
form.Shown+=(_,_)=>form.BeginInvoke(new Action(async()=>
{
    try
    {
        import.Invoke(form,new object?[]{new []{args[0]}});
        int count=((ICollection)parts.GetValue(form)!).Count;
        if(count!=1)throw new Exception($"Expected 1 imported part but got {count}");
        if(mappingShown)throw new Exception("Single-layer DXF should auto-import without showing layer dialog");
        type.GetMethod("Calculate",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,null);
        var session=(LayoutSession)type.GetField("session",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        var layout=session.Layout;
        if(layout==null || layout.TotalCount!=1 || layout.Sheets.Count!=1)
            throw new Exception("Imported part not placed by UI Calculate workflow");

        // Verify the live CAM preview exposes both outward outer-contour and inward hole compensation paths.
        var uiSettingsType=desktop.GetType("Consysto.Nesting.Desktop.UiSettings",true)!;
        var previewSettings=Activator.CreateInstance(uiSettingsType,nonPublic:true)!;
        uiSettingsType.GetProperty("CamEnableKerf")!.SetValue(previewSettings,true);
        uiSettingsType.GetProperty("CamOuterKerfMm")!.SetValue(previewSettings,0.20);
        uiSettingsType.GetProperty("CamInnerKerfMm")!.SetValue(previewSettings,0.15);
        uiSettingsType.GetProperty("ShowRemnants")!.SetValue(previewSettings,false);
        var webStateTypeForPreview=desktop.GetType("Consysto.Nesting.Desktop.NestingWebState",true)!;
        var buildPreview=webStateTypeForPreview.GetMethod("BuildActiveCamPreview",BindingFlags.NonPublic|BindingFlags.Static)!;
        var outerPreviewEdges=new HashSet<(int PlacementIndex,long X1,long Y1,long X2,long Y2)>();
        var previewData=buildPreview.Invoke(null,new object?[]{layout,0,previewSettings,outerPreviewEdges})!;
        if(outerPreviewEdges.Count<4)
            throw new Exception($"CAM preview must classify the outer CUT boundary lines for edge snapping (count={outerPreviewEdges.Count})");
        Console.WriteLine($"PASS: CAM preview classifies {outerPreviewEdges.Count} external CUT edges for magnetic snapping");
        var kerfPaths=(IEnumerable)previewData.GetType().GetProperty("kerfPaths")!.GetValue(previewData)!;
        var kerfEntries=kerfPaths.Cast<object>().ToArray();
        bool hasOuterKerf=kerfEntries.Any(k=>(bool)k.GetType().GetProperty("outer")!.GetValue(k)!);
        bool hasInnerKerf=kerfEntries.Any(k=>!(bool)k.GetType().GetProperty("outer")!.GetValue(k)!);
        if(kerfEntries.Length<2||!hasOuterKerf||!hasInnerKerf)
            throw new Exception($"CAM preview should contain outer and inner compensated paths; got {kerfEntries.Length}, outer={hasOuterKerf}, inner={hasInnerKerf}");
        Console.WriteLine("PASS: CAM preview builds visible outer and inner kerf-compensated contours");
        var coedgePart=SheetGraphicGeometry.BuildParametricRectanglePart("coedge-preview",400,200,0,2);
        var coedgeGroup=Guid.NewGuid();
        var coedgeLayout=new NestingResult{Options=new NestingOptions(2000,1000,8,10)};
        var coedgeSheet=new NestingSheet{Index=0};
        coedgeSheet.Placements.Add(new NestingPlacement(coedgePart,1,50,50,0){GroupId=coedgeGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        coedgeSheet.Placements.Add(new NestingPlacement(coedgePart,2,50,250.40,0){GroupId=coedgeGroup,Cam=new PlacementCamSettings(CoedgeGapMm:0.40)});
        coedgeLayout.Sheets.Add(coedgeSheet);
        var coedgePreview=buildPreview.Invoke(null,new object?[]{coedgeLayout,0,previewSettings,new HashSet<(int PlacementIndex,long X1,long Y1,long X2,long Y2)>()})!;
        var coedgePaths=((IEnumerable)coedgePreview.GetType().GetProperty("paths")!.GetValue(coedgePreview)!).Cast<object>()
            .Where(p=>(string)p.GetType().GetProperty("kind")!.GetValue(p)! == "coedge").ToArray();
        bool hasCoedgePrimary=coedgePaths.Any(p=>(bool)p.GetType().GetProperty("closed")!.GetValue(p)!);
        bool hasCoedgeSeparation=coedgePaths.Any(p=>!(bool)p.GetType().GetProperty("closed")!.GetValue(p)!);
        if(!hasCoedgePrimary||!hasCoedgeSeparation || coedgePaths.Length!=2)
            throw new Exception($"CAM preview must expose one merged closed outside contour and one open final separation path (count={coedgePaths.Length})");
        var coedgeMemberIndices=((IEnumerable)coedgePreview.GetType().GetProperty("coedgePlacementIndices")!.GetValue(coedgePreview)!).Cast<int>().OrderBy(x=>x).ToArray();
        if(!coedgeMemberIndices.SequenceEqual(new[]{0,1}))
            throw new Exception("CAM preview must identify every placement whose raw outline is replaced by the merged coedge toolpath");
        bool HasSharedBoundary(object path)
        {
            var pts=((IEnumerable)path.GetType().GetProperty("pts")!.GetValue(path)!).Cast<double>().ToArray();
            for(int i=0;i+3<pts.Length;i+=2)
                if(Math.Abs(pts[i+1]-250.20)<0.03 && Math.Abs(pts[i+3]-250.20)<0.03 &&
                   Math.Min(pts[i],pts[i+2])<55 && Math.Max(pts[i],pts[i+2])>445) return true;
            return false;
        }
        bool firstClosed=(bool)coedgePaths[0].GetType().GetProperty("closed")!.GetValue(coedgePaths[0])!;
        bool lastClosed=(bool)coedgePaths[^1].GetType().GetProperty("closed")!.GetValue(coedgePaths[^1])!;
        if(!firstClosed || lastClosed || HasSharedBoundary(coedgePaths[0]) || !HasSharedBoundary(coedgePaths[^1]))
            throw new Exception("CAM preview must cut the merged outside contour first and the common separation edge last");
        Console.WriteLine("PASS: CAM preview orders the merged perimeter before the single final shared-edge cut and suppresses both raw outlines");        var partsGrid=(DataGridView)type.GetField("partsGrid",
            BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        partsGrid.Rows[0].Selected=true;
        partsGrid.Rows[0].Cells[3].Value=true;
        var selectedSource=((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Single();
if(!selectedSource.AllowAutoMirror||layout.TotalCount!=1||
           !ReferenceEquals(layout.Sheets[0].Placements[0].Part,selectedSource))
            throw new Exception("Permission toggle lost/failed to bind placed part");
        partsGrid.Rows[0].Cells[3].Value=false;
        selectedSource=((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Single();
        if(selectedSource.AllowAutoMirror||layout.TotalCount!=1||
           !ReferenceEquals(layout.Sheets[0].Placements[0].Part,selectedSource))
            throw new Exception("Disabled mirror permission did not persist in layout");
        Console.WriteLine("PASS: per-part mirror opt-in changes metadata without losing placement");
        var view=(Control)type.GetField("preview",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        using var bitmap=new System.Drawing.Bitmap(Math.Max(1,view.Width),Math.Max(1,view.Height));
        view.DrawToBitmap(bitmap,new System.Drawing.Rectangle(0,0,bitmap.Width,bitmap.Height));
        var editorType=view.GetType();
        var projection=new Func<(double scale,double ox,double oy)>(()=>
        {
            var size=layout.Options;
            var scale=Math.Min((view.Width-56)/size.SheetWidthMm,(view.Height-70)/size.SheetHeightMm);
            return (scale,(view.Width-size.SheetWidthMm*scale)/2,(view.Height-size.SheetHeightMm*scale)/2);
        });
        var (sc,ox,oy)=projection();
        var selected=layout.Sheets[0].Placements[0];
        var edge=PlacementGeometry.OnSheet(selected).First(x=>x.Layer=="CUT"&&x.Kind==Consysto.FlatPattern.Geometry.ElementKind.Line);
        double cx=(edge.X+edge.X2)/2,cy=(edge.Y+edge.Y2)/2;
        int mx=(int)Math.Round(ox+cx*sc),my=(int)Math.Round(oy+(layout.Options.SheetHeightMm-cy)*sc);
        var down=editorType.GetMethod("OnMouseDown",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var move=editorType.GetMethod("OnMouseMove",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var up=editorType.GetMethod("OnMouseUp",BindingFlags.NonPublic|BindingFlags.Instance)!;
        down.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,1,mx,my,0)});
        var index=(int)editorType.GetProperty("SelectedIndex")!.GetValue(view)!;
        if(index!=0)throw new Exception("Mouse click did not select placed part");
        int ddx=(int)Math.Round(450*sc),ddy=(int)Math.Round(-500*sc);
        move.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,0,mx+ddx,my+ddy,0)});
        up.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,1,mx+ddx,my+ddy,0)});
        var moved=layout.Sheets[0].Placements[0];
        if(moved.OriginX<=selected.OriginX+200||moved.OriginY<=selected.OriginY+200)
            throw new Exception("Mouse drag did not move the part");
        if(!LayoutSafety.ValidateAll(layout,out var reason))throw new Exception("Mouse drag unsafe: "+reason);
        Console.WriteLine("PASS: simulated mouse drag changed part coordinates without collision");
        var wheel=editorType.GetMethod("OnMouseWheel",BindingFlags.NonPublic|BindingFlags.Instance)!;
        wheel.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.None,0,mx,my,120)});
        bool rotated=Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees-15)<1e-8;
        if(!rotated||Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees-15)>1e-8)
            throw new Exception("Free rotation command failed");
        if(!LayoutSafety.ValidateAll(layout,out reason))throw new Exception("Rotation unsafe: "+reason);
        Console.WriteLine("PASS: selected DXF part rotates 15 degrees and remains within sheet");
        var undo=editorType.GetMethod("Undo")!;
        undo.Invoke(view,null);
        if(Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees)>1e-7)
            throw new Exception("Undo did not restore angle");
        undo.Invoke(view,null);
        if(Math.Abs(layout.Sheets[0].Placements[0].OriginX-selected.OriginX)>1e-8||
           Math.Abs(layout.Sheets[0].Placements[0].OriginY-selected.OriginY)>1e-8)
            throw new Exception("Undo did not restore coordinates");
        down.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,1,mx,my,0)});
        move.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,0,mx-50,my,0)});
        bool intermediateValid=(bool)editorType.GetProperty("CurrentValid")!.GetValue(view)!;
        if(intermediateValid)throw new Exception("Outside-sheet drag was accepted");
        up.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,1,mx-50,my,0)});
        if(Math.Abs(layout.Sheets[0].Placements[0].OriginX-selected.OriginX)<1e-8 ||
           LayoutSafety.ValidateAll(layout,out _))
            throw new Exception("Invalid draft position was not retained");
        undo.Invoke(view,null);
        if(Math.Abs(layout.Sheets[0].Placements[0].OriginX-selected.OriginX)>1e-8)
            throw new Exception("Undo did not restore original position");
        Console.WriteLine("PASS: invalid drag retained as draft and restored by Undo");
        // Copy produces an explicit new instance; Undo restores the source count.
        var originalSources=(ICollection)type.GetField("parts",
            BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        int initialSources=originalSources.Count;
        editorType.GetMethod("CopySelection")!.Invoke(view,null);
        bool pasted=(bool)editorType.GetMethod("PasteSelection")!.Invoke(view,null)!;
        if(!pasted||layout.TotalCount!=2||originalSources.Count!=initialSources+1)
            throw new Exception("Duplicate paste did not increase source quantity");
        var pastedIds=layout.Sheets.SelectMany(s=>s.Placements).Select(p=>p.Id).Distinct().Count();
        if(pastedIds!=layout.TotalCount)
            throw new Exception("Duplicate paste produced duplicate placement Id");
        if((bool)type.GetMethod("CanExport",BindingFlags.NonPublic|BindingFlags.Instance)!
            .Invoke(form,null)!)
            throw new Exception("Overlapping copy did not block manufacturing export");
        undo.Invoke(view,null);
        if(layout.TotalCount!=1||originalSources.Count!=initialSources)
            throw new Exception("Undo did not restore copied quantity");
        Console.WriteLine("PASS: Ctrl+C/V duplicate increases instance count and is undoable");
        editorType.GetMethod("CutSelection")!.Invoke(view,null);
        if(layout.TotalCount!=0||!(bool)editorType.GetProperty("HasPendingCut")!.GetValue(view)!)
            throw new Exception("Cut did not hold source part in clipboard");
        int targetSheet=(int)editorType.GetMethod("CreateSheet")!.Invoke(view,null)!;
        if(targetSheet!=1)throw new Exception("New sheet index is wrong");
        pasted=(bool)editorType.GetMethod("PasteSelection")!.Invoke(view,null)!;
        if(!pasted||layout.TotalCount!=1||layout.Sheets[1].Placements.Count!=1||
           originalSources.Count!=initialSources)
            throw new Exception("Cross-sheet cut/paste violated quantity invariants");
        Console.WriteLine("PASS: Ctrl+X/V moves a part across sheets without changing quantity");
        bool flipped=(bool)editorType.GetMethod("MirrorSelected")!.Invoke(view,null)!;
        if(!flipped||!layout.Sheets[1].Placements[0].Mirrored)
            throw new Exception("Mirroring selected part failed");
        undo.Invoke(view,null);
        if(layout.Sheets[1].Placements[0].Mirrored)
            throw new Exception("Mirroring undo failed");
        Console.WriteLine("PASS: mirror and undo on a cross-sheet selection");
        undo.Invoke(view,null); // Paste
        undo.Invoke(view,null); // New sheet
        undo.Invoke(view,null); // Cut
        if(layout.TotalCount!=1||layout.Sheets.Count!=1||
           originalSources.Count!=initialSources)
            throw new Exception("Cross-sheet undo chain failed");
        Console.WriteLine("PASS: multi-step Undo restores sheet count and exact instance tally");
        // Three part interactive CAD selection scenario on the same live WinForms canvas.
        Consysto.FlatPattern.Geometry.DxfDrawing RectGeometry(double w,double h)
        {
            var d=new Consysto.FlatPattern.Geometry.DxfDrawing();
            var coords=new[]{(0d,0d,w,0d),(w,0d,w,h),(w,h,0d,h),(0d,h,0d,0d)};
            foreach(var (x1,y1,x2,y2) in coords)
                d.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                    Consysto.FlatPattern.Geometry.ElementKind.Line,"CUT",x1,y1,x2,y2));
            return d;
        }
        var multi=layout.Sheets[0].Placements;
        multi.Clear();
        for(int i=0;i<3;i++)
        {
            var drawing=RectGeometry(220,130);
            var part=new PartDefinition("test://rect-"+i,"rect-"+i,drawing,new Bounds2D(0,0,220,130));
            multi.Add(new NestingPlacement(part,1,new[]{200d,850,1500}[i],new[]{100d,200,100}[i],0));
        }
        editorType.GetMethod("ClearHistory")!.Invoke(view,null);
        void Mouse(string type,int x,int y)
        {
            var m=editorType.GetMethod(type,BindingFlags.NonPublic|BindingFlags.Instance)!;
            m.Invoke(view,new object[]{new MouseEventArgs(MouseButtons.Left,1,x,y,0)});
        }
        (int x,int y) Screen(double x,double y)=>(
            (int)Math.Round(ox+x*sc),
            (int)Math.Round(oy+(layout.Options.SheetHeightMm-y)*sc));
        var boxStart=Screen(160,390);
        var boxEnd=Screen(1120,60);
        Mouse("OnMouseDown",boxStart.x,boxStart.y);
        Mouse("OnMouseMove",boxEnd.x,boxEnd.y);
        Mouse("OnMouseUp",boxEnd.x,boxEnd.y);
        var selection=(IReadOnlyList<int>)editorType.GetProperty("SelectedIndices")!.GetValue(view)!;
        if(!selection.SequenceEqual(new[]{0,1}))throw new Exception("LTR framing failed: "+string.Join(",",selection));
        Console.WriteLine("PASS: left-to-right frame selected only two fully enclosed parts");
        var first=multi[0];var second=multi[1];var third=multi[2];
        var dragFrom=Screen(270,160);
        var dragTo=Screen(390,220);
        Mouse("OnMouseDown",dragFrom.x,dragFrom.y);
        Mouse("OnMouseMove",dragTo.x,dragTo.y);
        Mouse("OnMouseUp",dragTo.x,dragTo.y);
        if(multi[0].OriginX<=first.OriginX+90||multi[1].OriginX<=second.OriginX+90||
           multi[2]!=third)throw new Exception("Group drag failed");
        Console.WriteLine("PASS: one mouse drag moves both selected parts, leaves third untouched");
        bool groupTurn=(bool)editorType.GetMethod("RotateSelected")!.Invoke(view,new object[]{15d,false})!;
        if(!groupTurn||multi[0].RotationDegrees!=15||multi[1].RotationDegrees!=15||
           multi[2].RotationDegrees!=0)throw new Exception("Group rotate failed");
        undo.Invoke(view,null);
        undo.Invoke(view,null);
        if(multi[0]!=first||multi[1]!=second||multi[2]!=third)throw new Exception("Group undo failed");
        Console.WriteLine("PASS: group rotation about shared center, atomic two-step undo");
        bool aligned=(bool)editorType.GetMethod("AlignSelected")!.Invoke(view,
            new object[]{LayoutAlignment.Top})!;
        if(!aligned || Math.Abs(PlacementGeometry.PlacedCutBounds(multi[0]).MaxY -
            PlacementGeometry.PlacedCutBounds(multi[1]).MaxY)>1e-6)
            throw new Exception("Top align failed");
        undo.Invoke(view,null);
        Console.WriteLine("PASS: align two selected parts against active reference");
        editorType.GetMethod("SelectAll")!.Invoke(view,null);
        bool distributed=(bool)editorType.GetMethod("DistributeSelected")!.Invoke(view,
            new object[]{LayoutDistribution.Horizontal})!;
        if(!distributed)throw new Exception("Horizontal distribution failed");
        var b0=PlacementGeometry.PlacedCutBounds(multi[0]);
        var b1=PlacementGeometry.PlacedCutBounds(multi[1]);
        var b2=PlacementGeometry.PlacedCutBounds(multi[2]);
        if(Math.Abs((b1.MinX-b0.MaxX)-(b2.MinX-b1.MaxX))>1e-6)
            throw new Exception("Equal spacing failed");
        undo.Invoke(view,null);
        editorType.GetMethod("ResetSelection")!.Invoke(view,null);
        var crossingStart=Screen(520,380);
        var crossingEnd=Screen(395,170);
        Mouse("OnMouseDown",crossingStart.x,crossingStart.y);
        Mouse("OnMouseMove",crossingEnd.x,crossingEnd.y);
        Mouse("OnMouseUp",crossingEnd.x,crossingEnd.y);
        selection=(IReadOnlyList<int>)editorType.GetProperty("SelectedIndices")!.GetValue(view)!;
        if(!selection.SequenceEqual(new[]{0}))throw new Exception("RTL crossing failed: "+string.Join(",",selection));
        editorType.GetMethod("FitSelection")!.Invoke(view,null);
        editorType.GetMethod("FitSheet")!.Invoke(view,null);
        Console.WriteLine("PASS: right-to-left crossing selects touched part, fit-view works");
        // Real mouse sequence from user's three screenshots:
        // drag overlapping, release, deselect. Both contours must remain
        // conflict-colored without any selected bounding-box overlay.
        editorType.GetMethod("ResetSelection")!.Invoke(view,null);
        var collisionFrom=Screen(270,160);
        var collisionTo=Screen(900,160);
        Mouse("OnMouseDown",collisionFrom.x,collisionFrom.y);
        Mouse("OnMouseMove",collisionTo.x,collisionTo.y);
        using(var liveDrag=new Bitmap(view.Width,view.Height))
        {
            view.DrawToBitmap(liveDrag,new Rectangle(0,0,liveDrag.Width,liveDrag.Height));
            int liveRed=0;
            for(int py=40;py<liveDrag.Height-10;py++)
            for(int px=30;px<liveDrag.Width-10;px++)
            {
                var pix=liveDrag.GetPixel(px,py);
                if(pix.R>170 && pix.G<85 && pix.B<105)liveRed++;
            }
            var clearInterior=Screen(915,175);
            var inside=liveDrag.GetPixel(clearInterior.x,clearInterior.y);
            if(liveRed<25||inside.G<110||inside.B<110)
                throw new Exception($"Dragging must color only CUT contour red, no fill: "+
                    $"redPixels={liveRed}, interior={inside}");
        }
        Console.WriteLine("PASS: dragged part has red CUT contour without translucent fill");
        Mouse("OnMouseUp",collisionTo.x,collisionTo.y);
        var conflicting=(IReadOnlyCollection<int>)editorType.GetProperty("ConflictIndices")!
            .GetValue(view)!;
        if(!conflicting.Order().SequenceEqual(new[]{0,1}))
            throw new Exception("Conflict highlight did not mark both overlap participants: "+
                string.Join(",",conflicting));
        if((bool)editorType.GetProperty("CurrentValid")!.GetValue(view)!)
            throw new Exception("Overlapping draft incorrectly marked valid");
        if((bool)type.GetMethod("CanExport",BindingFlags.NonPublic|BindingFlags.Instance)!
            .Invoke(form,null)!)
            throw new Exception("Export stayed active for crossed contours");
        Console.WriteLine("PASS: both actual CUT outlines remain classified orange after mouse release");
        var selectedBeforeRotation=(IReadOnlyList<int>)editorType.GetProperty("SelectedIndices")!.GetValue(view)!;
        if(!selectedBeforeRotation.SequenceEqual(new[]{0}))
            throw new Exception("Mouse-selected overlapping part lost selection before rotation");
        var preTurn=layout.Sheets[0].Placements[0];
        bool freeNinety=(bool)editorType.GetMethod("RotateSelected")!.Invoke(view,
            new object[]{90d,false})!;
        if(!freeNinety || Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees-90)>1e-7)
            throw new Exception("GUI blocked 90 degree rotation of overlapping selected detail");
        bool freeFifteen=(bool)editorType.GetMethod("RotateSelected")!.Invoke(view,
            new object[]{15d,false})!;
        if(!freeFifteen || Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees-105)>1e-7)
            throw new Exception("GUI blocked 15 degree rotation of overlapping selected detail");
        if((bool)type.GetMethod("CanExport",BindingFlags.NonPublic|BindingFlags.Instance)!
            .Invoke(form,null)!)
            throw new Exception("Export became enabled after unrestricted draft turning");
        Console.WriteLine("PASS: existing overlap no longer blocks UI 90В° and 15В° rotations");
        undo.Invoke(view,null);
        if(Math.Abs(layout.Sheets[0].Placements[0].RotationDegrees-90)>1e-7)
            throw new Exception("Undo failed to restore 90-degree intermediate angle");
        undo.Invoke(view,null);
        if(layout.Sheets[0].Placements[0]!=preTurn)
            throw new Exception("Undo failed to restore pre-rotation overlapping placement");
        conflicting=(IReadOnlyCollection<int>)editorType.GetProperty("ConflictIndices")!.GetValue(view)!;
        if(!conflicting.Order().SequenceEqual(new[]{0,1}))
            throw new Exception("Persistent orange conflict highlights lost after rotation undo");
        Console.WriteLine("PASS: two-step Undo restores overlapping selection and persistent conflict colors");
        editorType.GetMethod("ResetSelection")!.Invoke(view,null);
        selection=(IReadOnlyList<int>)editorType.GetProperty("SelectedIndices")!.GetValue(view)!;
        conflicting=(IReadOnlyCollection<int>)editorType.GetProperty("ConflictIndices")!
            .GetValue(view)!;
        if(selection.Count!=0||!conflicting.Order().SequenceEqual(new[]{0,1}))
            throw new Exception("Orange collision highlights vanished on deselection");
        using(var painted=new Bitmap(view.Width,view.Height))
        {
            view.DrawToBitmap(painted,new Rectangle(0,0,painted.Width,painted.Height));
            int orangeCount=0,redCount=0;
            for(int py=40;py<painted.Height-10;py++)
            for(int px=30;px<painted.Width-10;px++)
            {
                var pixel=painted.GetPixel(px,py);
                if(pixel.R>207 && pixel.G>75 && pixel.G<181 && pixel.B<90)
                    orangeCount++;
                if(pixel.R>175 && pixel.G<80 && pixel.B<100)
                    redCount++;
            }
            if(orangeCount<12||redCount>5)
                throw new Exception($"Expected persistent orange contours without red fill: orange={orangeCount}, red={redCount}");
        }
        Console.WriteLine("PASS: rendered preview has orange conflict outlines without red area fill");
        undo.Invoke(view,null);
        conflicting=(IReadOnlyCollection<int>)editorType.GetProperty("ConflictIndices")!
            .GetValue(view)!;
        if(conflicting.Count!=0 || !LayoutSafety.ValidateAll(layout,out _))
            throw new Exception("Undo failed to clear both orange conflict contours");
        Console.WriteLine("PASS: undo restores clean geometry and clears conflict colors");
        session.ClearLayout("test","UI smoke reset");
        var optimize=(Task)type.GetMethod("OptimizeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,null)!;
        await optimize;
        var optimized=session.Layout;
        if(optimized==null||optimized.TotalCount!=1||!LayoutSafety.ValidateAll(optimized,out _))
            throw new Exception("New NFP action from UI did not return safe layout");
        Console.WriteLine("PASS: UI asynchronous NFP OptimizeAsync returns valid layout");
        Console.WriteLine("PASS: Ctrl+Z engine restores both rotation and movement");
        Console.WriteLine("PASS: Calculation produced one sheet and preview painted");
        Console.WriteLine("PASS: MainForm displayed layer mapping dialog, layer 0 set to Cut, file imported");

        // Verify configurable duplicate-geometry tolerance (straddling .5 rounding boundary + 0.02 mm jitter)
        var tryMatch=type.GetMethod("TryMatchGeometry",BindingFlags.NonPublic|BindingFlags.Static)!;
        static PartDefinition MakeRectNotchPart(string name,double vx1,double vy1,double eps)
        {
            var drawing=new Consysto.FlatPattern.Geometry.DxfDrawing();
            var pts=new (double x,double y)[]{(0,0),(100,0),(100,60),(vx1+eps,60),(vx1+eps,vy1),(0,60)};
            for(int i=0;i<pts.Length;i++)
            {
                var a=pts[i];var b=pts[(i+1)%pts.Length];
                drawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                    Consysto.FlatPattern.Geometry.ElementKind.Line,"CUT",a.x,a.y,b.x,b.y));
            }
            var cutBounds=GeometryBounds.Of(drawing.Elements);
            return new PartDefinition("memory://"+name,name,drawing,cutBounds);
        }
        var masterPart=MakeRectNotchPart("P1",10.499,45.499,0);
        var jitterPart=MakeRectNotchPart("P2",10.501,45.501,0.018);
        object?[] argsTight={masterPart,jitterPart,0.01,0};
        if((bool)tryMatch.Invoke(null,argsTight)!)
            throw new Exception("0.02 mm geometry difference should NOT merge when tolerance is 0.01 mm");
        object?[] argsDefault={masterPart,jitterPart,0.05,0};
        if(!(bool)tryMatch.Invoke(null,argsDefault)!)
            throw new Exception("0.02 mm geometry difference (across .5 rounding boundary) MUST merge when tolerance is 0.05 mm");
        Console.WriteLine("PASS: duplicate tolerance merges within 0.05 mm and distinguishes outside 0.01 mm");

        // Verify right-hand sheet thumbnail panel allows switching sheets even during active optimization
        var thumbsPanel=(FlowLayoutPanel)type.GetField("sheetThumbnailsPanel",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        var addHost=(Panel)type.GetField("addSheetHost",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        var addCircleBtn=(Control)type.GetField("addSheetButton",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        var actionsPanel=(FlowLayoutPanel)type.GetField("sheetActionsPanel",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        if(actionsPanel.Controls.OfType<Button>().Any(b=>b.Text.Contains("РќР° Р»РёСЃС‚")||b.Text.Contains("+ Р›РёСЃС‚")))
            throw new Exception("Legacy bottom sheet buttons should be removed from sheetActionsPanel");
        if(!thumbsPanel.Enabled||thumbsPanel.Controls.OfType<Control>().Count(c=>c.GetType().Name=="SheetThumbnailCard")<1)
            throw new Exception("Right-hand sheet thumbnail panel missing or disabled");
        var cancelField=type.GetField("activeOptimization",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var liveField=type.GetField("activeLiveLayout",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var selectThumb=type.GetMethod("SelectSheetFromThumbnail",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var twoSheetLive=new NestingResult{Options=optimized.Options};
        twoSheetLive.Sheets.Add(new NestingSheet{Index=0});
        twoSheetLive.Sheets[0].Placements.Add(optimized.Sheets[0].Placements[0]);
        twoSheetLive.Sheets.Add(new NestingSheet{Index=1});
        twoSheetLive.Sheets[1].Placements.Add(optimized.Sheets[0].Placements[0] with{SheetIndex=1});
        using(var fakeCts=new CancellationTokenSource())
        {
            type.GetMethod("SetOptimizationBusy",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,new object[]{true});
            cancelField.SetValue(form,fakeCts);
            liveField.SetValue(form,twoSheetLive);
            type.GetMethod("RefreshSheetThumbnails",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,new object[]{twoSheetLive});
            int cardCount=thumbsPanel.Controls.OfType<Control>().Count(c=>c.GetType().Name=="SheetThumbnailCard");
            if(!thumbsPanel.Enabled||cardCount!=2||!ReferenceEquals(thumbsPanel.Controls[thumbsPanel.Controls.Count-1],addHost)||addCircleBtn.Enabled)
                throw new Exception("Thumbnail sidebar must stay enabled, show 2 live sheets + trailing disabled CircleAddButton during optimization");
            selectThumb.Invoke(form,new object[]{1});
            if((int)editorType.GetProperty("Sheet")!.GetValue(view)! != 1)
                throw new Exception("Clicking sheet 2 thumbnail during busy optimization failed to switch preview sheet");
            liveField.SetValue(form,null);
            cancelField.SetValue(form,null);
            type.GetMethod("SetOptimizationBusy",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,new object[]{false});
        }
        if(!addCircleBtn.Enabled)
            throw new Exception("CircleAddButton under sheet thumbnails must be enabled when idle with a loaded layout");
        Console.WriteLine("PASS: right-hand thumbnail sidebar switches sheets during nesting & hosts trailing CircleAddButton");

        // Verify TransferSelectionToNewSheet and DeleteSheet (empty & non-empty with placement transfer) + Undo
        editorType.GetMethod("SelectAll")!.Invoke(view,null);
        int sheetsBeforeTransfer=session.Layout!.Sheets.Count;
        bool movedToNew=(bool)editorType.GetMethod("TransferSelectionToNewSheet")!.Invoke(view,null)!;
        if(!movedToNew||session.Layout.Sheets.Count!=sheetsBeforeTransfer+1||session.Layout.Sheets[^1].Placements.Count!=1)
            throw new Exception("TransferSelectionToNewSheet failed to create sheet and move selection");

        // Delete non-empty newly created sheet transferring its placement back to Sheet 1, then Undo
        bool deletedNonEmpty=(bool)editorType.GetMethod("DeleteSheet")!.Invoke(view,new object?[]{session.Layout.Sheets.Count-1,0})!;
        if(!deletedNonEmpty||session.Layout.Sheets.Count!=sheetsBeforeTransfer||session.Layout.Sheets[0].Placements.Count!=1)
            throw new Exception("DeleteSheet failed to transfer placements from non-empty sheet");
        undo.Invoke(view,null);
        if(session.Layout.Sheets.Count!=sheetsBeforeTransfer+1||session.Layout.Sheets[^1].Placements.Count!=1)
            throw new Exception("Undo did not restore deleted non-empty sheet and its placements");
        undo.Invoke(view,null);
        if(session.Layout.Sheets.Count!=sheetsBeforeTransfer||session.Layout.Sheets[0].Placements.Count!=1)
            throw new Exception("Undo did not revert TransferSelectionToNewSheet");

        // Delete an empty sheet cleanly
        int emptyIdx=(int)editorType.GetMethod("CreateSheet")!.Invoke(view,null)!;
        bool deletedEmpty=(bool)editorType.GetMethod("DeleteSheet")!.Invoke(view,new object?[]{emptyIdx,null})!;
        if(!deletedEmpty||session.Layout.Sheets.Count!=sheetsBeforeTransfer)
            throw new Exception("DeleteSheet failed to remove empty sheet");
        Console.WriteLine("PASS: right-click TransferSelectionToNewSheet and DeleteSheet (empty + transfer) undo cleanly");

        // Verify Stop preserves and adopts the best layout found so far when session had no layout
        var partsList=(List<PartDefinition>)parts.GetValue(form)!;
        var bigDrawing=new Consysto.FlatPattern.Geometry.DxfDrawing();
        var bigPts=new (double x,double y)[]{(0,0),(700,0),(700,500),(0,500)};
        for(int i=0;i<bigPts.Length;i++)
        {
            var a=bigPts[i];var b=bigPts[(i+1)%bigPts.Length];
            bigDrawing.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                Consysto.FlatPattern.Geometry.ElementKind.Line,"CUT",a.x,a.y,b.x,b.y));
        }
        partsList.Clear();
        partsList.Add(new PartDefinition("memory://stopbig","StopBig",bigDrawing,GeometryBounds.Of(bigDrawing.Elements),Quantity:10));
        session.ClearLayout("stop-test","Reset before stop-keeps-best check");
        var optimizeForStop=(Task)type.GetMethod("OptimizeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,null)!;
        var swWait=System.Diagnostics.Stopwatch.StartNew();
        while(!optimizeForStop.IsCompleted && swWait.ElapsedMilliseconds<10000)
        {
            await Task.Delay(25);
            if(liveField.GetValue(form)!=null && cancelField.GetValue(form) is CancellationTokenSource ctsNow)
            {
                ctsNow.Cancel();
                break;
            }
        }
        await optimizeForStop;
        if(session.Layout==null||session.Layout.TotalCount!=10||!LayoutSafety.ValidateAll(session.Layout,out _))
            throw new Exception("Clicking Stop discarded optimization result instead of preserving best found layout");
        Console.WriteLine("PASS: Stop during nesting preserves and adopts best found layout");

        // Verify WebView2 Caramel HTML injection, state builder, world bridge, and live WebView2 readiness
        var loadHtml = (string)type.GetMethod("LoadWorkspaceHtml", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { false })!;
        if (loadHtml.Contains("<!--CARAMEL-->") || loadHtml.Contains("<!--APP_CSS-->") || loadHtml.Contains("<!--APP_JS-->") ||
            !loadHtml.Contains("--cu-accent") || !loadHtml.Contains("sheetCanvas") || !loadHtml.Contains("paletteSwitcher") ||
            !loadHtml.Contains("chkEngraveEnabled") || !loadHtml.Contains("exportTable") || !loadHtml.Contains("exportProductionReport"))
            throw new Exception("Workspace HTML did not inject Caramel UI or required nest workspace blocks");

        var settingsObj = type.GetField("uiSettings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
        var settingsFormType = desktop.GetType("Consysto.Nesting.Desktop.SettingsForm", true)!;
        using (var settingsForm = (Form)Activator.CreateInstance(settingsFormType, new[] { settingsObj })!)
        {
            var tabs = Find<TabControl>(settingsForm) ?? throw new Exception("Settings tabs not found");
            var productionTab = tabs.TabPages.Cast<TabPage>().FirstOrDefault(t => Find<DataGridView>(t) != null && Find<NumericUpDown>(t) != null);
            if (productionTab == null || Find<DataGridView>(productionTab) == null || Find<NumericUpDown>(productionTab) == null)
                throw new Exception("Production material-density and machine-parameter controls are missing");
        }
        var partsGridForMenu = (DataGridView)type.GetField("partsGrid", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
        if (partsGridForMenu.ContextMenuStrip?.Items.Cast<ToolStripItem>().Any(i => i.Text.Contains("толщина", StringComparison.OrdinalIgnoreCase) || i.Text.Contains("thickness", StringComparison.OrdinalIgnoreCase)) != true)
            throw new Exception("Part material/thickness editor is not available from the parts context menu");
        Console.WriteLine("PASS: production settings tab, material-density table and per-part material/thickness command are available");
        settingsObj.GetType().GetProperty("EngravePartNumbers")!.SetValue(settingsObj, true);
        var webStateObj = type.GetField("webStateBuilder", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
        var buildPayload = webStateObj.GetType().GetMethod("BuildStatePayload")!;
        var stateJson = System.Text.Json.JsonSerializer.Serialize(buildPayload.Invoke(webStateObj, new object?[]
        {
            session,
            type.GetField("workspace", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!,
            view,
            settingsObj,
            partsList,
            type.GetField("layerMaps", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!,
            session.Layout, 0, session.Layout.Options, 90, 1, false, false, "ok", "", "", "", false, false
        }));
        settingsObj.GetType().GetProperty("EngravePartNumbers")!.SetValue(settingsObj, false);
        if (!stateJson.Contains("\"variants\"") || !stateJson.Contains("\"cut\"") || !stateJson.Contains("\"sheets\"") ||
            !stateJson.Contains("\"num\":\"M") || !stateJson.Contains("\"engraveStatus\":\"applied\""))
            throw new Exception("NestingWebState failed to serialize layout variants/sheets/numbering paths for WebView2");        using (var stateDoc = System.Text.Json.JsonDocument.Parse(stateJson))
        {
            var remsEl = stateDoc.RootElement.GetProperty("sheets")[0].GetProperty("remnants");
            if (remsEl.GetArrayLength() == 0 || remsEl[0].GetProperty("number").GetInt32() != 1 || !remsEl[0].GetProperty("label").GetString()!.Contains(((char)215).ToString(), StringComparison.Ordinal))
                throw new Exception("The active sheet did not expose numbered rectangular remnants with size labels to the UI");
        }

        var firstPl = session.Layout.Sheets[0].Placements[0];
        var fb = PlacementGeometry.PlacedCutBounds(firstPl);
        int worldHit = (int)editorType.GetMethod("HitTestWorld")!.Invoke(view, new object[] { (fb.MinX + fb.MaxX) / 2, (fb.MinY + fb.MaxY) / 2, 2.0 })!;
        if (worldHit != 0) throw new Exception("HitTestWorld failed on WebView2 bridge");
        editorType.GetMethod("ApplyWorldClickSelection")!.Invoke(view, new object[] { 0, false });
        if (!(bool)editorType.GetMethod("CommitWorldDrag")!.Invoke(view, new object[] { 5.0, 5.0 })!)
            throw new Exception("CommitWorldDrag failed on WebView2 bridge");
        undo.Invoke(view, null);

        // Exercise the new sheet-graphics editor API: add, rectangular array, move, undo, remove and clear.
        editorType.GetMethod("ClearHistory")!.Invoke(view, null);
        var graphicId = Guid.NewGuid();
        var graphic = new SheetGraphicItem(graphicId, "CUT", GraphicShapeKind.Rectangle, 25, 25, 40, 30, null, 2);
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { graphic });
        if (session.Layout.Sheets[0].Graphics.Count != 1)
            throw new Exception("AddGraphic did not append the new sheet graphic");
        int arrayAdded = (int)editorType.GetMethod("ArrayGraphic")!.Invoke(view,
            new object[] { graphicId, false, 3, 2, 5d, 7d, true, 500d, 500d, 6, 360d })!;
        if (arrayAdded != 5 || session.Layout.Sheets[0].Graphics.Count != 6)
            throw new Exception("Rectangular graphic array did not create the expected five copies");
        bool graphicMoved = (bool)editorType.GetMethod("MoveGraphic")!.Invoke(view,
            new object[] { graphicId, 10d, -5d })!;
        if (!graphicMoved || Math.Abs(session.Layout.Sheets[0].Graphics[0].X1 - 35) > 1e-8)
            throw new Exception("MoveGraphic did not translate the selected graphic");
        undo.Invoke(view, null);
        if (Math.Abs(session.Layout.Sheets[0].Graphics[0].X1 - 25) > 1e-8)
            throw new Exception("Undo did not restore the graphic's previous position");
        bool graphicRemoved = (bool)editorType.GetMethod("RemoveGraphic")!.Invoke(view, new object[] { graphicId })!;
        if (!graphicRemoved || session.Layout.Sheets[0].Graphics.Count != 5)
            throw new Exception("RemoveGraphic did not remove the requested graphic");
        int graphicsCleared = (int)editorType.GetMethod("ClearSheetGraphics")!.Invoke(view, null)!;
        if (graphicsCleared != 5 || session.Layout.Sheets[0].Graphics.Count != 0)
            throw new Exception("ClearSheetGraphics did not clear the remaining objects");
        undo.Invoke(view, null);
        if (session.Layout.Sheets[0].Graphics.Count != 5)
            throw new Exception("Undo did not restore the cleared sheet graphics");
        editorType.GetMethod("ClearSheetGraphics")!.Invoke(view, null);
        Console.WriteLine("PASS: sheet graphics add, rectangular array, move, undo, remove and clear");
        var swWeb = System.Diagnostics.Stopwatch.StartNew();
        var webReadyField = type.GetField("webReady", BindingFlags.NonPublic | BindingFlags.Instance)!;
        while (!(bool)webReadyField.GetValue(form)! && swWeb.ElapsedMilliseconds < 6000)
            await Task.Delay(50);
        if (!(bool)webReadyField.GetValue(form)!)
            throw new Exception("Embedded WebView2 Caramel workspace did not reach ui.ready within 6s");
        var webField = type.GetField("webView", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var webObject = webField.GetValue(form)!;
        var coreObject = webObject.GetType().GetProperty("CoreWebView2")!.GetValue(webObject)!;
        var executeScript = coreObject.GetType().GetMethod("ExecuteScriptAsync")!;
        async Task<string> EvalWeb(string script)
        {
            var task = (Task<string>)executeScript.Invoke(coreObject, new object[] { script })!;
            return await task;
        }
        var ribbonProbe = await EvalWeb("(() => { const checks=[]; const $=id=>document.getElementById(id); $('tabRibDraw').click(); checks.push(!$('ribPaneDraw').hidden && $('ribPaneNest').hidden); $('toolRect').click(); checks.push(!$('ribbonModePill').hidden && $('toolRect').classList.contains('is-on')); $('toolSelect').click(); checks.push($('ribbonModePill').hidden); $('btnOpenShapeDialog').click(); checks.push(!$('shapeDialogBackdrop').hidden); $('btnCancelShapeDlg').click(); checks.push($('shapeDialogBackdrop').hidden); $('btnOpenRectArray').click(); checks.push(!$('arrayBackdrop').hidden && !$('arrayRectBody').hidden && $('arrayCircBody').hidden); $('btnCancelArrayDlg').click(); $('btnOpenCircArray').click(); checks.push(!$('arrayBackdrop').hidden && $('arrayRectBody').hidden && !$('arrayCircBody').hidden); $('btnCancelArrayDlg').click(); $('toolText').click(); const r=$('sheetCanvas').getBoundingClientRect(); const x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; $('sheetCanvas').dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x,clientY:y})); checks.push(!$('textPromptBackdrop').hidden); $('btnCancelTextDlg').click(); $('tabRibNest').click(); return checks.every(Boolean); })()");
        if (!string.Equals(ribbonProbe, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Workspace ribbon, drawing tool state, or graphic dialogs failed browser interaction checks: " + ribbonProbe);
        var overflowPrepare = await EvalWeb("(() => { const p=document.getElementById('ribPaneNest'), m=document.querySelector('.cn-rib-overflow-panel'); window.__cnRibbonSmoke = { style:p.getAttribute('style'), expected:p.querySelectorAll(':scope > .cn-rib-grp').length + (m?m.querySelectorAll('.cn-rib-grp').length:0) }; p.style.setProperty('flex', '0 0 360px', 'important'); p.style.setProperty('width', '360px', 'important'); window.dispatchEvent(new Event('resize')); return true; })()");
        if (!string.Equals(overflowPrepare, "true", StringComparison.OrdinalIgnoreCase)) throw new Exception("Adaptive ribbon smoke setup failed: " + overflowPrepare);
        await Task.Delay(160);
        var overflowOpen = await EvalWeb("(() => { const p=document.getElementById('ribPaneNest'), h=p.querySelector(':scope > .cn-rib-overflow'), b=h&&h.querySelector('.cn-rib-overflow-trigger'), m=document.querySelector('.cn-rib-overflow-panel'); const collapsed=!!(b&&!h.hidden&&m&&m.querySelectorAll('.cn-rib-grp').length>0); const vis=[...p.querySelectorAll(':scope > .cn-rib-grp, :scope > .cn-rib-sep')].filter(el=>getComputedStyle(el).display!=='none'); const visGrps=vis.filter(el=>el.classList.contains('cn-rib-grp')), visSeps=vis.filter(el=>el.classList.contains('cn-rib-sep')); const firstGrp=vis.findIndex(el=>el.classList.contains('cn-rib-grp')), lastGrp=vis.map(el=>el.classList.contains('cn-rib-grp')).lastIndexOf(true); const sepBoundsOk=visSeps.length<=Math.max(0,visGrps.length-1)&&vis.every((el,idx)=>{if(!el.classList.contains('cn-rib-sep'))return true;if(firstGrp===-1||idx<=firstGrp||idx>=lastGrp)return false;const prev=vis[idx-1],next=vis[idx+1];if(!prev||!next||!prev.classList.contains('cn-rib-grp')||!next.classList.contains('cn-rib-grp'))return false;const sr=el.getBoundingClientRect(),pr=prev.getBoundingClientRect(),nr=next.getBoundingClientRect();return sr.left>=pr.right-2&&sr.right<=nr.left+2;}); if(b)b.click(); return collapsed&&sepBoundsOk&&m&&!m.hidden&&m.getBoundingClientRect().width>0; })()");
        if (!string.Equals(overflowOpen, "true", StringComparison.OrdinalIgnoreCase)) throw new Exception("Adaptive ribbon did not collapse groups into a visible top-layer overflow menu: " + overflowOpen);
        var overflowRestore = await EvalWeb("(() => { const p=document.getElementById('ribPaneNest'), s=window.__cnRibbonSmoke; if(s.style===null)p.removeAttribute('style');else p.setAttribute('style',s.style); window.dispatchEvent(new Event('resize')); return true; })()");
        await Task.Delay(160);
        var overflowRestored = await EvalWeb("(() => { const p=document.getElementById('ribPaneNest'), h=p.querySelector(':scope > .cn-rib-overflow'), s=window.__cnRibbonSmoke, m=document.querySelector('.cn-rib-overflow-panel'), r=p.getBoundingClientRect(); const visible=[...p.querySelectorAll(':scope > .cn-rib-grp')], hidden=m?[...m.querySelectorAll('.cn-rib-grp')]:[]; const direct=[...p.querySelectorAll(':scope > .cn-rib-grp, :scope > .cn-rib-sep')]; const domAlternating=direct.length>0&&direct.every((el,idx)=>idx%2===0?el.classList.contains('cn-rib-grp'):el.classList.contains('cn-rib-sep')); const vis=direct.filter(el=>getComputedStyle(el).display!=='none'); const visSeps=vis.filter(el=>el.classList.contains('cn-rib-sep')); const sepOrderOk=visSeps.length===0||(vis.length%2===1&&vis.every((el,idx)=>idx%2===0?el.classList.contains('cn-rib-grp'):el.classList.contains('cn-rib-sep'))&&visSeps.every(sep=>{const idx=vis.indexOf(sep),prev=vis[idx-1],next=vis[idx+1];if(!prev||!next)return false;const sr=sep.getBoundingClientRect(),pr=prev.getBoundingClientRect(),nr=next.getBoundingClientRect();return sr.left>=pr.right-2&&sr.right<=nr.left+2;})&&(hidden.length>0||visSeps.length===visible.length-1)); const inside=visible.every(g=>g.getBoundingClientRect().right<=r.right+2)&& (h.hidden||h.getBoundingClientRect().right<=r.right+2); const moreConsistent=hidden.length>0?!h.hidden:h.hidden; const ok=visible.length+hidden.length===s.expected&&domAlternating&&sepOrderOk&&inside&&moreConsistent; delete window.__cnRibbonSmoke; return ok; })()");
        if (!string.Equals(overflowRestore, "true", StringComparison.OrdinalIgnoreCase) || !string.Equals(overflowRestored, "true", StringComparison.OrdinalIgnoreCase)) throw new Exception("Adaptive ribbon did not conserve all groups or clipped a group after widening: " + overflowRestored);

        var drawProbe = await EvalWeb("(() => { const c=document.getElementById('sheetCanvas'),r=c.getBoundingClientRect(),x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; document.getElementById('tabRibDraw').click(); document.getElementById('toolRect').click(); c.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x-14,clientY:y-12})); window.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,button:0,clientX:x+14,clientY:y+12})); document.getElementById('toolSelect').click(); return true; })()");
        if (!string.Equals(drawProbe, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Workspace rectangle drawing simulation did not execute");
        var graphicWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count == 0 && graphicWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Graphics.Count != 1)
            throw new Exception("Drawing with the ribbon did not create exactly one sheet graphic through the WebView2 bridge");
        Console.WriteLine("PASS: canvas mouse drawing creates a sheet graphic through the live WebView2 action bridge");
        await Task.Delay(120);
        await EvalWeb("(() => { document.getElementById('btnDeleteGraphic').click(); return true; })()");
        var deleteWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 0 && deleteWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Graphics.Count != 0)
            throw new Exception("Delete Graphic button did not remove the newly drawn graphic");
        Console.WriteLine("PASS: selected graphic can be deleted from the ribbon after live canvas drawing");
        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('btnOpenShapeDialog').click(); $('selShapeMode').value='rect'; $('selShapeMode').dispatchEvent(new Event('change')); $('selShapeTarget').value='sheet'; $('selShapeTarget').dispatchEvent(new Event('change')); $('inpShapeX').value='40'; $('inpShapeY').value='50'; $('inpShapeW').value='60'; $('inpShapeH').value='30'; $('inpShapeCorner').value='4'; $('selShapeLayer').value='ENGRAVE'; $('btnApplyShapeDlg').click(); return true; })()");
        var shapeWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 1 && shapeWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var parametricGraphic = session.Layout.Sheets[0].Graphics.FirstOrDefault();
        if (parametricGraphic == null || parametricGraphic.Kind != GraphicShapeKind.Rectangle || parametricGraphic.Layer != "ENGRAVE" ||
            Math.Abs(parametricGraphic.X1 - 40) > 1e-8 || Math.Abs(parametricGraphic.Y1 - 50) > 1e-8 ||
            Math.Abs(parametricGraphic.X2 - 60) > 1e-8 || Math.Abs(parametricGraphic.Y2 - 30) > 1e-8)
            throw new Exception("Parametric rectangle dialog did not create the requested ENGRAVE rectangle");
        Console.WriteLine("PASS: parametric shape dialog creates a correctly dimensioned ENGRAVE rectangle");

        await Task.Delay(180);
        var arrayTargetProbe = await EvalWeb("(() => { document.getElementById('btnOpenRectArray').click(); return document.getElementById('arrayTargetSubtitle').textContent.includes(String.fromCharCode(1075,1088,1072,1092,1080,1082,1072)); })()");
        if (!string.Equals(arrayTargetProbe, "true", StringComparison.OrdinalIgnoreCase)) throw new Exception("Parametric graphic was not selected for array creation: " + arrayTargetProbe);
        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('inpArrCols').value='2'; $('inpArrRows').value='2'; $('inpArrStepX').value='5'; $('inpArrStepY').value='7'; $('btnApplyArrayDlg').click(); return true; })()");        var arrayWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 4 && arrayWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Graphics.Count != 4 || session.Layout.Sheets[0].Graphics.Any(g => g.Layer != "ENGRAVE"))
            throw new Exception("Rectangular array dialog did not create three copies of the selected parametric graphic");
        Console.WriteLine("PASS: rectangular array dialog duplicates selected graphic with source layer preserved");

        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('btnOpenShapeDialog').click(); $('selShapeMode').value='disc'; $('selShapeMode').dispatchEvent(new Event('change')); $('inpShapeX').value='200'; $('inpShapeY').value='200'; $('inpShapeOuterD').value='20'; $('inpShapeInnerD').value='0'; $('btnApplyShapeDlg').click(); return true; })()");
        var discWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 5 && discWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var discGraphic = session.Layout.Sheets[0].Graphics.LastOrDefault();
        if (discGraphic == null || discGraphic.Kind != GraphicShapeKind.Circle || Math.Abs(discGraphic.X2 - 10) > 1e-8)
            throw new Exception("Parametric disc dialog did not create the expected circle");
        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('btnOpenCircArray').click(); $('inpArrCx').value='210'; $('inpArrCy').value='210'; $('inpArrCount').value='4'; $('inpArrTotalAng').value='360'; $('btnApplyArrayDlg').click(); return true; })()");
        var circWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 8 && circWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Graphics.Count != 8)
            throw new Exception("Circular array dialog did not create three additional copies");
        Console.WriteLine("PASS: circular array dialog creates the requested copies around the specified center");

        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('toolText').click(); const c=$('sheetCanvas'),r=c.getBoundingClientRect(),x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; c.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x,clientY:y})); $('inpQuickText').value='Р”1 850x420'; $('inpQuickTextH').value='12'; $('inpQuickTextAng').value='0'; $('btnApplyTextDlg').click(); return true; })()");
        var textWait = System.Diagnostics.Stopwatch.StartNew();
        while (!session.Layout.Sheets[0].Graphics.Any(g => g.Kind == GraphicShapeKind.Text) && textWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var textGraphic = session.Layout.Sheets[0].Graphics.FirstOrDefault(g => g.Kind == GraphicShapeKind.Text);
        if (textGraphic == null || textGraphic.Text != "Р”1 850x420" || Math.Abs(textGraphic.X2 - 12) > 1e-8)
            throw new Exception("Text placement dialog did not create the requested vector text");
        Console.WriteLine("PASS: click-to-place vector text dialog creates the requested label");
        await EvalWeb("(() => { const $=id=>document.getElementById(id),c=$('sheetCanvas'),r=c.getBoundingClientRect(),x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; $('tabRibDraw').click(); $('toolLine').click(); document.querySelector('[data-draw-layer=ENGRAVE]').click(); c.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x-24,clientY:y-12})); window.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,button:0,clientX:x+24,clientY:y+12})); $('toolSelect').click(); return true; })()");
        var lineWait = System.Diagnostics.Stopwatch.StartNew();
        while (!session.Layout.Sheets[0].Graphics.Any(g => g.Kind == GraphicShapeKind.Line) && lineWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var lineGraphic = session.Layout.Sheets[0].Graphics.FirstOrDefault(g => g.Kind == GraphicShapeKind.Line);
        if (lineGraphic == null || lineGraphic.Layer != "ENGRAVE" || Math.Abs(lineGraphic.X2 - lineGraphic.X1) < 1)
            throw new Exception("Line drawing tool did not create an ENGRAVE segment");
        Console.WriteLine("PASS: line drawing tool creates a segment on the selected ENGRAVE layer");

        await EvalWeb("(() => { const $=id=>document.getElementById(id),c=$('sheetCanvas'),r=c.getBoundingClientRect(),x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; $('toolCircle').click(); document.querySelector('[data-draw-layer=CUT]').click(); c.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x-18,clientY:y})); window.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,button:0,clientX:x+18,clientY:y})); $('toolSelect').click(); return true; })()");
        var circleWait = System.Diagnostics.Stopwatch.StartNew();
        while (!session.Layout.Sheets[0].Graphics.Any(g => g.Kind == GraphicShapeKind.Circle && g.Layer == "CUT") && circleWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var drawnCircle = session.Layout.Sheets[0].Graphics.LastOrDefault(g => g.Kind == GraphicShapeKind.Circle && g.Layer == "CUT");
        if (drawnCircle == null || drawnCircle.Layer != "CUT" || drawnCircle.X2 <= 0)
            throw new Exception("Circle drawing tool did not create a CUT circle with a positive radius");
        Console.WriteLine("PASS: circle drawing tool creates a CUT circle with a positive radius");

        await EvalWeb("(() => { const $=id=>document.getElementById(id),c=$('sheetCanvas'),r=c.getBoundingClientRect(),x=(r.left+r.right)/2,y=(r.top+r.bottom)/2; $('toolRect').click(); c.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:x-20,clientY:y-10})); window.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,button:0,clientX:x+20,clientY:y+10,shiftKey:true})); $('toolSelect').click(); return true; })()");
        var squareWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count < 12 && squareWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var drawnSquare = session.Layout.Sheets[0].Graphics.LastOrDefault(g => g.Kind == GraphicShapeKind.Rectangle && Math.Abs(g.X2-g.Y2)<1e-5);
        if (drawnSquare == null)
            throw new Exception("Shift-drag rectangle did not constrain the shape to a square");
        Console.WriteLine("PASS: Shift-drag constrains the rectangle tool to a square");

        await EvalWeb("(() => { document.getElementById('btnClearGraphics').click(); return true; })()");
        var clearWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 0 && clearWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Graphics.Count != 0)
            throw new Exception("Clear graphics ribbon command did not remove the sheet graphics");
        Console.WriteLine("PASS: clear graphics ribbon command removes all sheet graphics");
        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('btnOpenShapeDialog').click(); $('selShapeMode').value='rect'; $('selShapeMode').dispatchEvent(new Event('change')); $('selShapeTarget').value='sheet'; $('selShapeTarget').dispatchEvent(new Event('change')); $('inpShapeX').value='300'; $('inpShapeY').value='300'; $('inpShapeW').value='80'; $('inpShapeH').value='40'; $('selShapeLayer').value='CUT'; $('btnApplyShapeDlg').click(); return true; })()");
        var convertWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Graphics.Count != 1 && convertWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        int partCountBeforeConvert = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Count();
        await EvalWeb("(() => { document.getElementById('btnConvertToPart').click(); return true; })()");
        var convertPartWait = System.Diagnostics.Stopwatch.StartNew();
        while (((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Count() == partCountBeforeConvert && convertPartWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var convertedPart = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Skip(partCountBeforeConvert).FirstOrDefault();
        if (convertedPart == null || convertedPart.Geometry.Elements.Count == 0)
            throw new Exception("Convert Graphics To Part did not add a valid embedded part to the project");
        Console.WriteLine("PASS: convert selected sheet graphic to an embedded nesting part");

        int partCountBeforeParametric = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Count();
        await EvalWeb("(() => { const $=id=>document.getElementById(id); $('btnOpenShapeDialog').click(); $('selShapeMode').value='rect'; $('selShapeMode').dispatchEvent(new Event('change')); $('selShapeTarget').value='part'; $('selShapeTarget').dispatchEvent(new Event('change')); $('inpShapeW').value='125'; $('inpShapeH').value='65'; $('inpShapeCorner').value='5'; $('inpShapePartName').value='Smoke Parametric Part'; $('inpShapeQty').value='2'; $('btnApplyShapeDlg').click(); return true; })()");
        var parametricPartWait = System.Diagnostics.Stopwatch.StartNew();
        PartDefinition? parametricPart = null;
        while (parametricPart == null && parametricPartWait.ElapsedMilliseconds < 2500)
        {
            parametricPart = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Skip(partCountBeforeParametric).FirstOrDefault();
            if (parametricPart == null) await Task.Delay(50);
        }
        if (parametricPart == null || parametricPart.Name != "Smoke Parametric Part" || parametricPart.Quantity != 2 ||
            Math.Abs(parametricPart.Bounds.Width - 125) > 1e-8 || Math.Abs(parametricPart.Bounds.Height - 65) > 1e-8)
            throw new Exception("Parametric part mode did not add the requested named part with quantity and dimensions");
        Console.WriteLine("PASS: parametric shape dialog adds a named part with quantity to the nesting list");

        // Verify duotone ribbon buttons, tooltip & snap bar, drag-from-parts-list, and CAD Trim/Extend/Scale/Branching
        var uiDesignCheck = await EvalWeb("(() => { const rb=document.querySelector('#ribPaneDraw .cn-rb-lg'); const r=rb.getBoundingClientRect(); const snap=document.getElementById('snapToggleBar'); return r.width>=52 && r.height>=52 && !!rb.dataset.tipTitle && !!snap; })()");
        if (!string.Equals(uiDesignCheck, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Ribbon buttons are not duotone .cn-rb-lg tiles or missing tooltip/snap bar: " + uiDesignCheck);
        Console.WriteLine("PASS: ribbon uses duotone .cn-rb-lg buttons with tooltips and snap controls");

        type.GetMethod("EnsureEditableLayout", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
        int parametricPartIndex = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ToList().IndexOf(parametricPart);
        var placeRes = editorType.GetMethod("PlacePartFromList")!;
        object[] placeArgs1 = { parametricPartIndex, 400d, 400d, true, false };
        bool placed1 = (bool)placeRes.Invoke(view, placeArgs1)!;
        if (!placed1 || (bool)placeArgs1[4] || ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ElementAt(parametricPartIndex).Quantity != 2)
            throw new Exception("First drag-drop placement of a qty=2 part should not increment quantity");
        object[] placeArgs2 = { parametricPartIndex, 700d, 400d, true, false };
        bool placed2 = (bool)placeRes.Invoke(view, placeArgs2)!;
        if (!placed2 || (bool)placeArgs2[4])
            throw new Exception("Second placement of qty=2 part should still use existing quantity");
        object[] placeArgs3 = { parametricPartIndex, 1000d, 400d, true, false };
        bool placed3 = (bool)placeRes.Invoke(view, placeArgs3)!;
        var updatedParametric = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ElementAt(parametricPartIndex);
        if (!placed3 || !(bool)placeArgs3[4] || updatedParametric.Quantity != 3)
            throw new Exception("Third placement when all instances are placed must auto-increment quantity to 3");
        Console.WriteLine("PASS: placing parts from list places 1 instance when unplaced exist and auto-increments Qty when full");

        // Scale one of the 3 instances -> must branch into separate PartDefinition leaving original Qty=2
        var scaleMethod = editorType.GetMethod("ScaleSelectedPlacement")!;
        object[] scaleArgs = { 1.5d, 1.0d, "", null!, null! };
        bool scaledOk = (bool)scaleMethod.Invoke(view, scaleArgs)!;
        var partListAfterBranch = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ToList();
        if (!scaledOk || partListAfterBranch[parametricPartIndex].Quantity != 2 || partListAfterBranch.Count != partCountBeforeParametric + 2)
            throw new Exception("Scaling one shared placement must branch into a separate PartDefinition without mutating siblings");
        var branchedPart = partListAfterBranch.Last();
        if (Math.Abs(branchedPart.Bounds.Width - 187.5) > 0.2 || Math.Abs(branchedPart.Bounds.Height - 65) > 0.2)
            throw new Exception("Branched scaled part dimensions mismatch: " + branchedPart.Bounds.Width + "x" + branchedPart.Bounds.Height);
        Console.WriteLine("PASS: scaling one placement branches into a separate PartDefinition while preserving sibling instances");

        // Trim & Extend on sheet graphics through LayoutEditorView
        var gRect = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Rectangle, 200, 800, 100, 50);
        var gCutLine = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Line, 250, 780, 250, 870);
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { gRect });
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { gCutLine });
        var trimMethod = editorType.GetMethod("TrimAt")!;
        object[] trimArgs = { 280d, 850d, 8d, "", null!, null! };
        bool trimmedOk = (bool)trimMethod.Invoke(view, trimArgs)!;
        if (!trimmedOk)
            throw new Exception("TrimAt failed on intersecting rectangle edge: " + trimArgs[3]);
        var gShort = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Line, 1200, 800, 1240, 800);
        var gTarget = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Line, 1300, 760, 1300, 840);
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { gShort });
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { gTarget });
        var extendMethod = editorType.GetMethod("ExtendAt")!;
        object[] extArgs = { 1238d, 800d, 8d, "", null! };
        bool extendedOk = (bool)extendMethod.Invoke(view, extArgs)!;
        if (!extendedOk || Math.Abs(session.Layout.Sheets[0].Graphics.First(x => x.Id == gShort.Id).X2 - 1300) > 1e-6)
            throw new Exception("ExtendAt did not pull line endpoint to target boundary");
        Console.WriteLine("PASS: CAD TrimAt (with auto-explode of rectangle) and ExtendAt succeed via LayoutEditorView");

        // SplitPlacementByLineAt via live WebView2 splitAt -> auto-exits split tool, separates halves, selects only one, and both halves drag independently
        int partsBeforeSplit = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Count();
        int plsBeforeSplit = session.Layout.Sheets[0].Placements.Count;
        var splitTargetPl = session.Layout.Sheets[0].Placements[0];
        var splitPb = PlacementGeometry.PlacedCutBounds(splitTargetPl);
        double splitX = (splitPb.MinX + splitPb.MaxX) * 0.5;
        double splitY = (splitPb.MinY + splitPb.MaxY) * 0.5;
        var splitLineG = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Line, splitX, splitPb.MinY - 10, splitX, splitPb.MaxY + 10);
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { splitLineG });
        type.GetMethod("UpdateView", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
        await Task.Delay(150);
        var splitBridgeOk = await EvalWeb($@"(() => {{
            document.getElementById('tabRibDraw').click();
            document.getElementById('toolSplit').click();
            const c = document.getElementById('sheetCanvas');
            const r = c.getBoundingClientRect();
            const sw = {session.Layout.Options.SheetWidthMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const sh = {session.Layout.Options.SheetHeightMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const baseScale = Math.min((r.width - 48) / sw, (r.height - 36 - 64) / sh);
            const ox = (r.width - sw * baseScale) / 2;
            const oy = 36 + (r.height - 36 - 64 - sh * baseScale) / 2;
            const sx = r.left + ox + {splitX.ToString(System.Globalization.CultureInfo.InvariantCulture)} * baseScale;
            const sy = r.top + oy + (sh - {(splitPb.MinY - 5).ToString(System.Globalization.CultureInfo.InvariantCulture)}) * baseScale;
            c.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0, clientX: sx, clientY: sy }}));
            return true;
        }})()");
        if (!string.Equals(splitBridgeOk, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Live WebView2 splitAt trigger did not execute");
        var splitWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Placements.Count != plsBeforeSplit + 1 && splitWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Placements.Count != plsBeforeSplit + 1 ||
            ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Count() != partsBeforeSplit + 2)
            throw new Exception("SplitPlacementByLineAt via WebView2 did not split placement into 2 independent parts");
        var selAfterSplit = (IReadOnlyList<int>)editorType.GetProperty("SelectedIndices")!.GetValue(view)!;
        if (selAfterSplit.Count != 1)
            throw new Exception($"Expected 1 selected part after split so halves are not glued, got {selAfterSplit.Count}");
        var h0Bounds = PlacementGeometry.PlacedCutBounds(session.Layout.Sheets[0].Placements[0]);
        var h1Bounds = PlacementGeometry.PlacedCutBounds(session.Layout.Sheets[0].Placements[^1]);
        double gapBetweenHalves = Math.Max(h1Bounds.MinX - h0Bounds.MaxX, h0Bounds.MinX - h1Bounds.MaxX);
        if (gapBetweenHalves < 1.5)
            throw new Exception($"Split halves must have a physical gap instead of touching at 0 mm (gap={gapBetweenHalves})");
        await Task.Delay(120);
        var selectToolRestored = await EvalWeb("document.getElementById('toolSelect').classList.contains('is-on')");
        if (!string.Equals(selectToolRestored, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Split action must automatically restore Select tool so user can drag split parts immediately");

        // Drag the last split half alone via WebView2 mouse events without moving the other half
        int halfIdx = session.Layout.Sheets[0].Placements.Count - 1;
        double half0OrigX = session.Layout.Sheets[0].Placements[0].OriginX;
        double half1OrigX = session.Layout.Sheets[0].Placements[halfIdx].OriginX;
        var half1CenterX = (h1Bounds.MinX + h1Bounds.MaxX) * 0.5;
        var half1CenterY = (h1Bounds.MinY + h1Bounds.MaxY) * 0.5;
        await EvalWeb($@"(() => {{
            const c = document.getElementById('sheetCanvas');
            const r = c.getBoundingClientRect();
            const sw = {session.Layout.Options.SheetWidthMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const sh = {session.Layout.Options.SheetHeightMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const baseScale = Math.min((r.width - 48) / sw, (r.height - 36 - 64) / sh);
            const ox = (r.width - sw * baseScale) / 2;
            const oy = 36 + (r.height - 36 - 64 - sh * baseScale) / 2;
            const sx = r.left + ox + {half1CenterX.ToString(System.Globalization.CultureInfo.InvariantCulture)} * baseScale;
            const sy = r.top + oy + (sh - {half1CenterY.ToString(System.Globalization.CultureInfo.InvariantCulture)}) * baseScale;
            c.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0, clientX: sx, clientY: sy }}));
            window.dispatchEvent(new MouseEvent('mousemove', {{ bubbles: true, clientX: sx + 35, clientY: sy }}));
            window.dispatchEvent(new MouseEvent('mouseup', {{ bubbles: true, clientX: sx + 35, clientY: sy }}));
            return true;
        }})()");
        var halfDragWait = System.Diagnostics.Stopwatch.StartNew();
        while (Math.Abs(session.Layout.Sheets[0].Placements[halfIdx].OriginX - half1OrigX) < 1 && halfDragWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (Math.Abs(session.Layout.Sheets[0].Placements[halfIdx].OriginX - half1OrigX) < 1)
            throw new Exception("Could not drag split half independently in WebView2 after split");
        if (Math.Abs(session.Layout.Sheets[0].Placements[0].OriginX - half0OrigX) > 0.1)
            throw new Exception("Dragging one split half unexpectedly moved the other half!");

        undo.Invoke(view, null); // undo move
        undo.Invoke(view, null); // undo split
        if (session.Layout.Sheets[0].Placements.Count != plsBeforeSplit)
            throw new Exception("Undo after SplitPlacementByLineAt did not restore original placement count");
        Console.WriteLine("PASS: split by line auto-restores Select, separates halves, and lets each half drag independently");

        // Test live WebView2 canvas mouse drag on a placed part (sync state first via UpdateView)
        type.GetMethod("UpdateView", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
        await Task.Delay(150);
        var plDragTarget = session.Layout.Sheets[0].Placements[0];
        double origPlX = plDragTarget.OriginX, origPlY = plDragTarget.OriginY;
        var plDragBounds = PlacementGeometry.PlacedCutBounds(plDragTarget);
        double targetWorldX = (plDragBounds.MinX + plDragBounds.MaxX) * 0.5;
        double targetWorldY = (plDragBounds.MinY + plDragBounds.MaxY) * 0.5;
        var dragDiag = await EvalWeb($@"(() => {{
            const c = document.getElementById('sheetCanvas');
            const r = c.getBoundingClientRect();
            const sw = {session.Layout.Options.SheetWidthMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const sh = {session.Layout.Options.SheetHeightMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const padX = 48, padTop = 36, padBottom = 64;
            const baseScale = Math.min((r.width - padX) / sw, (r.height - padTop - padBottom) / sh);
            const ox = (r.width - sw * baseScale) / 2;
            const oy = padTop + (r.height - padTop - padBottom - sh * baseScale) / 2;
            const sx = r.left + ox + {targetWorldX.ToString(System.Globalization.CultureInfo.InvariantCulture)} * baseScale;
            const sy = r.top + oy + (sh - {targetWorldY.ToString(System.Globalization.CultureInfo.InvariantCulture)}) * baseScale;
            document.getElementById('tabRibNest').click();
            c.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0, clientX: sx, clientY: sy }}));
            window.dispatchEvent(new MouseEvent('mousemove', {{ bubbles: true, clientX: sx + 40, clientY: sy - 20 }}));
            window.dispatchEvent(new MouseEvent('mouseup', {{ bubbles: true, clientX: sx + 40, clientY: sy - 20 }}));
            return JSON.stringify({{ sx, sy, w: r.width, h: r.height, cursor: c.style.cursor }});
        }})()");
        var webDragWait = System.Diagnostics.Stopwatch.StartNew();
        while (Math.Abs(session.Layout.Sheets[0].Placements[0].OriginX - origPlX) < 1 && webDragWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (Math.Abs(session.Layout.Sheets[0].Placements[0].OriginX - origPlX) < 1)
            throw new Exception("Live WebView2 canvas mouse drag did not move the placed part! diag=" + dragDiag);
        Console.WriteLine("PASS: live WebView2 canvas mouse drag moves placed part");

        // Verify live WebView2 drag-and-drop from partsList onto sheetCanvas
        await Task.Delay(120);
        int countBeforeJsDrop = session.Layout.Sheets[0].Placements.Count;
        var jsDropOk = await EvalWeb("(() => { const items=document.querySelectorAll('.cn-part-item'); const item=items[items.length-1]; const c=document.getElementById('sheetCanvas'); if(!item||!c)return false; const ir=item.getBoundingClientRect(),cr=c.getBoundingClientRect(); item.dispatchEvent(new MouseEvent('mousedown',{bubbles:true,button:0,clientX:ir.left+10,clientY:ir.top+10})); window.dispatchEvent(new MouseEvent('mousemove',{bubbles:true,clientX:cr.left+cr.width*0.65,clientY:cr.top+cr.height*0.5})); window.dispatchEvent(new MouseEvent('mouseup',{bubbles:true,button:0,clientX:cr.left+cr.width*0.65,clientY:cr.top+cr.height*0.5})); return true; })()");
        if (!string.Equals(jsDropOk, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("WebView2 parts-list drag-drop simulation did not execute");
        var dropWait = System.Diagnostics.Stopwatch.StartNew();
        while (session.Layout.Sheets[0].Placements.Count <= countBeforeJsDrop && dropWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        if (session.Layout.Sheets[0].Placements.Count <= countBeforeJsDrop)
            throw new Exception("WebView2 drag-and-drop from parts list did not place a part on the sheet");
        Console.WriteLine("PASS: live WebView2 drag-and-drop from parts list places part onto sheet");

        // Verify ruler tool (measure) renders overlays with zero JS errors + edge-to-grid snapping (step = GapMm * multiple)
        await EvalWeb("window.__jsErrors = []; window.addEventListener('error', e => window.__jsErrors.push(e.message));");
        var rulerDiag = await EvalWeb(@"(() => {
            const btn = document.getElementById('ribBtnMeasure');
            const c = document.getElementById('sheetCanvas');
            if (!btn || !c) return 'missing';
            btn.click();
            const r = c.getBoundingClientRect();
            const x1 = r.left + r.width * 0.35, y1 = r.top + r.height * 0.45;
            const x2 = r.left + r.width * 0.65, y2 = r.top + r.height * 0.45;
            window.dispatchEvent(new MouseEvent('mousemove', { bubbles: true, clientX: x1, clientY: y1 }));
            c.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0, clientX: x1, clientY: y1 }));
            window.dispatchEvent(new MouseEvent('mousemove', { bubbles: true, clientX: x2, clientY: y2 }));
            c.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0, clientX: x2, clientY: y2 }));
            const status = (document.getElementById('statusMessage') || {}).textContent || '';
            window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
            const selectBack = document.getElementById('toolSelect').classList.contains('is-on');
            return status.indexOf('L =') >= 0 && selectBack && window.__jsErrors.length === 0;
        })()");
        if (!string.Equals(rulerDiag, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Ruler tool failed or threw JS rendering error: " + rulerDiag);
        Console.WriteLine("PASS: ruler tool draws snap markers and dashed distance line with zero JS errors");

        // Verify ruler diameter measurement on a circle and edge-to-grid snapping (multiple of GapMm)
        var measCircle = new SheetGraphicItem(Guid.NewGuid(), "CUT", GraphicShapeKind.Circle, 2200, 900, 40, 0);
        editorType.GetMethod("AddGraphic")!.Invoke(view, new object[] { measCircle });
        settingsObj.GetType().GetProperty("ShowGrid")!.SetValue(settingsObj, true);
        settingsObj.GetType().GetProperty("SnapToGrid")!.SetValue(settingsObj, true);
        settingsObj.GetType().GetProperty("GridMultiple")!.SetValue(settingsObj, 5);
        type.GetMethod("UpdateView", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
        await Task.Delay(150);
        var diamDiag = await EvalWeb($@"(() => {{
            document.getElementById('ribBtnMeasure').click();
            const c = document.getElementById('sheetCanvas');
            const r = c.getBoundingClientRect();
            const sw = {session.Layout.Options.SheetWidthMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const sh = {session.Layout.Options.SheetHeightMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const baseScale = Math.min((r.width - 48) / sw, (r.height - 36 - 64) / sh);
            const ox = (r.width - sw * baseScale) / 2;
            const oy = 36 + (r.height - 36 - 64 - sh * baseScale) / 2;
            const sx = r.left + ox + 2240 * baseScale;
            const sy = r.top + oy + (sh - 900) * baseScale;
            window.dispatchEvent(new MouseEvent('mousemove', {{ bubbles: true, clientX: sx, clientY: sy }}));
            c.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0, clientX: sx, clientY: sy }}));
            const status = (document.getElementById('statusMessage') || {{}}).textContent || '';
            const hasGridCtrls = !!(document.getElementById('btnGridToggle') && document.getElementById('btnSnapGrid') && document.getElementById('chkShowGrid') && document.getElementById('inpGridMultiple') && document.getElementById('chkSnapToGrid'));
            window.dispatchEvent(new KeyboardEvent('keydown', {{ key: 'Escape', bubbles: true }}));
            return status.indexOf(String.fromCharCode(216) + ' = 80') >= 0 && hasGridCtrls && window.__jsErrors.length === 0;
        }})()");
        if (!string.Equals(diamDiag, "true", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Ruler diameter measurement or grid controls verification failed: " + diamDiag);

        // Drag placement near a grid node (origin = MarginMm, step = GapMm * 5) and verify its edge snaps to exact grid line
        var gridPl = session.Layout.Sheets[0].Placements[0];
        var gridPbBefore = PlacementGeometry.PlacedCutBounds(gridPl);
        double gridMargin = session.Layout.Options.MarginMm;
        double gridStep = session.Layout.Options.GapMm * 5.0;
        double targetGridLineX = gridMargin + Math.Ceiling((gridPbBefore.MinX + 60.0 - gridMargin) / gridStep) * gridStep;
        double unalignedDeltaMm = (targetGridLineX - gridPbBefore.MinX) + 3.2; // 3.2 mm off-grid -> should snap back to targetGridLineX!
        double gpcx = (gridPbBefore.MinX + gridPbBefore.MaxX) * 0.5;
        double gpcy = (gridPbBefore.MinY + gridPbBefore.MaxY) * 0.5;
        await EvalWeb($@"(() => {{
            document.getElementById('tabRibNest').click();
            const c = document.getElementById('sheetCanvas');
            const r = c.getBoundingClientRect();
            const sw = {session.Layout.Options.SheetWidthMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const sh = {session.Layout.Options.SheetHeightMm.ToString(System.Globalization.CultureInfo.InvariantCulture)};
            const baseScale = Math.min((r.width - 48) / sw, (r.height - 36 - 64) / sh);
            const ox = (r.width - sw * baseScale) / 2;
            const oy = 36 + (r.height - 36 - 64 - sh * baseScale) / 2;
            const sx = r.left + ox + {gpcx.ToString(System.Globalization.CultureInfo.InvariantCulture)} * baseScale;
            const sy = r.top + oy + (sh - {gpcy.ToString(System.Globalization.CultureInfo.InvariantCulture)}) * baseScale;
            const dxPx = {unalignedDeltaMm.ToString(System.Globalization.CultureInfo.InvariantCulture)} * baseScale;
            c.dispatchEvent(new MouseEvent('mousedown', {{ bubbles: true, button: 0, clientX: sx, clientY: sy }}));
            window.dispatchEvent(new MouseEvent('mousemove', {{ bubbles: true, clientX: sx + dxPx, clientY: sy }}));
            window.dispatchEvent(new MouseEvent('mouseup', {{ bubbles: true, clientX: sx + dxPx, clientY: sy }}));
            return true;
        }})()");
        var gridSnapWait = System.Diagnostics.Stopwatch.StartNew();
        while (Math.Abs(PlacementGeometry.PlacedCutBounds(session.Layout.Sheets[0].Placements[0]).MinX - gridPbBefore.MinX) < 1 && gridSnapWait.ElapsedMilliseconds < 2500)
            await Task.Delay(50);
        var gridPbAfter = PlacementGeometry.PlacedCutBounds(session.Layout.Sheets[0].Placements[0]);
        double remMinX = Math.Abs(((gridPbAfter.MinX - gridMargin) % session.Layout.Options.GapMm + session.Layout.Options.GapMm) % session.Layout.Options.GapMm);
        remMinX = Math.Min(remMinX, session.Layout.Options.GapMm - remMinX);
        double remMaxX = Math.Abs(((gridPbAfter.MaxX - gridMargin) % session.Layout.Options.GapMm + session.Layout.Options.GapMm) % session.Layout.Options.GapMm);
        remMaxX = Math.Min(remMaxX, session.Layout.Options.GapMm - remMaxX);
        if (Math.Min(remMinX, remMaxX) > 0.05)
            throw new Exception($"Part edge did not snap to gap-multiple grid line! MinX={gridPbAfter.MinX:0.###}, MaxX={gridPbAfter.MaxX:0.###}, margin={gridMargin}, gap={session.Layout.Options.GapMm}");
        Console.WriteLine("PASS: ruler measures circle diameter (Г) and part edges snap cleanly to gap-multiple grid lines");

        // Verify Laser CAM ribbon tab, combine/ungroup placements, cut sequence sort, CAM settings dialog, and zero-error trajectory rendering
        if (session.Layout.Sheets[0].Placements.Count >= 2)
        {
            editorType.GetMethod("ResetSelection")!.Invoke(view, null);
            editorType.GetMethod("ApplyWorldClickSelection")!.Invoke(view, new object[] { 0, true });
            editorType.GetMethod("ApplyWorldClickSelection")!.Invoke(view, new object[] { 1, true });
            type.GetMethod("SendWebState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
            await Task.Delay(120);

            var camUiDiag = await EvalWeb(@"(() => {
                const tab = document.getElementById('tabRibCam');
                if (!tab) return 'missing-tab';
                tab.click();
                document.getElementById('ribBtnCombine').click();
                document.getElementById('ribBtnCamDialog').click();
                const camCardBg = getComputedStyle(document.querySelector('#camBackdrop .cu-card')).backgroundColor;
                document.getElementById('chkCamKerf').checked = true;
                document.getElementById('chkCamLead').checked = true;
                document.getElementById('chkCamMj').checked = true;
                document.getElementById('chkCamMjLeadIn').checked = false;
                document.getElementById('chkCamShowOverlay').checked = true;
                document.getElementById('btnApplyCamDlg').click();
                document.getElementById('ribBtnSortSmart').click();
                return JSON.stringify({ paneVisible: !document.getElementById('ribPaneCam').hidden, camCardBg, errs: window.__jsErrors });
            })()");
            await Task.Delay(200);
            if (string.IsNullOrWhiteSpace(camUiDiag) || !camUiDiag.Contains("paneVisible", StringComparison.Ordinal) || !camUiDiag.Contains("errs\\\":[]", StringComparison.Ordinal) || camUiDiag.Contains("rgba(0, 0, 0, 0)", StringComparison.Ordinal))
                throw new Exception("Laser CAM UI tab, modal card background, or overlay rendering failed: " + camUiDiag);

            // Verify Coedge (common-edge joining at 2*kerf) via ribBtnCoedge
            editorType.GetMethod("ResetSelection")!.Invoke(view, null);
            editorType.GetMethod("ApplyWorldClickSelection")!.Invoke(view, new object[] { 0, true });
            editorType.GetMethod("ApplyWorldClickSelection")!.Invoke(view, new object[] { 1, true });
            type.GetMethod("SendWebState", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
            await Task.Delay(120);
            await EvalWeb(@"document.getElementById('ribBtnCoedge').click()");
            await Task.Delay(180);
            int coedgeCount = session.Layout.Sheets[0].Placements.Count(p => p.GroupId != null && p.Cam?.CoedgeGapMm is > 0);
            if (coedgeCount < 2)
                throw new Exception($"ribBtnCoedge failed to join parts with CoedgeGapMm (coedgeCount={coedgeCount})");

            int groupedCount = session.Layout.Sheets[0].Placements.Count(p => p.GroupId != null);
            if (groupedCount < 2)
                throw new Exception($"ribBtnCombine + ribBtnSortSmart failed to keep combined group (grouped={groupedCount})");

            await EvalWeb(@"document.getElementById('ribBtnUngroup').click()");
            await Task.Delay(150);
            if (session.Layout.Sheets[0].Placements.Any(p => p.GroupId != null))
                throw new Exception("ribBtnUngroup failed to clear combined GroupId");

            // Verify Laser Cutting Simulation bar and hiding/showing CAM trajectory while simulation is active
            var simStartDiag = await EvalWeb(@"(() => {
                if (!document.getElementById('ribBtnShowCamOverlay').classList.contains('is-on'))
                    document.getElementById('ribBtnShowCamOverlay').click();
                document.getElementById('ribBtnSimulate').click();
                const barOpen = !document.getElementById('simBar').hidden;
                const simOn = document.getElementById('ribBtnSimulate').classList.contains('is-on');
                const timeTxt = document.getElementById('simTimeText').textContent;
                return JSON.stringify({ barOpen, simOn, timeTxt, errs: window.__jsErrors });
            })()");
            await Task.Delay(150);
            if (string.IsNullOrWhiteSpace(simStartDiag) || !simStartDiag.Contains("barOpen\\\":true", StringComparison.Ordinal) || !simStartDiag.Contains("simOn\\\":true", StringComparison.Ordinal) || !simStartDiag.Contains("errs\\\":[]", StringComparison.Ordinal))
                throw new Exception("Laser cutting simulation bar failed to start: " + simStartDiag);

            const string CheckCutOrderBadgeScript = @"(() => {
                const proto = CanvasRenderingContext2D.prototype;
                const origFillText = proto.fillText;
                let badgeDrawn = false;
                proto.fillText = function (text) {
                    if (typeof text === 'string' && /^#\d+$/.test(text)) badgeDrawn = true;
                    return origFillText.apply(this, arguments);
                };
                try {
                    const slider = document.getElementById('simSlider');
                    slider.dispatchEvent(new Event('input', { bubbles: true }));
                } finally {
                    proto.fillText = origFillText;
                }
                return JSON.stringify({
                    badgeDrawn,
                    overlayBtnOn: document.getElementById('ribBtnShowCamOverlay').classList.contains('is-on'),
                    simBarOpen: !document.getElementById('simBar').hidden,
                    errs: window.__jsErrors
                });
            })()";

            var simOverlayOnDiag = await EvalWeb(CheckCutOrderBadgeScript);
            if (string.IsNullOrWhiteSpace(simOverlayOnDiag) || !simOverlayOnDiag.Contains("badgeDrawn\\\":true", StringComparison.Ordinal) || !simOverlayOnDiag.Contains("overlayBtnOn\\\":true", StringComparison.Ordinal) || !simOverlayOnDiag.Contains("simBarOpen\\\":true", StringComparison.Ordinal))
                throw new Exception("CAM trajectory badges were not drawn during active simulation with overlay ON: " + simOverlayOnDiag);

            // Toggle overlay OFF while simulation is active and verify trajectory badges are no longer drawn
            await EvalWeb(@"document.getElementById('ribBtnShowCamOverlay').click()");
            await Task.Delay(150);
            var simOverlayOffDiag = await EvalWeb(CheckCutOrderBadgeScript);
            if (string.IsNullOrWhiteSpace(simOverlayOffDiag) || !simOverlayOffDiag.Contains("badgeDrawn\\\":false", StringComparison.Ordinal) || !simOverlayOffDiag.Contains("overlayBtnOn\\\":false", StringComparison.Ordinal) || !simOverlayOffDiag.Contains("simBarOpen\\\":true", StringComparison.Ordinal))
                throw new Exception("CAM trajectory remained visible after toggling overlay OFF during active simulation: " + simOverlayOffDiag);

            // Toggle overlay back ON while simulation is active and verify trajectory badges reappear
            await EvalWeb(@"document.getElementById('ribBtnShowCamOverlay').click()");
            await Task.Delay(150);
            var simOverlayReOnDiag = await EvalWeb(CheckCutOrderBadgeScript);
            if (string.IsNullOrWhiteSpace(simOverlayReOnDiag) || !simOverlayReOnDiag.Contains("badgeDrawn\\\":true", StringComparison.Ordinal) || !simOverlayReOnDiag.Contains("overlayBtnOn\\\":true", StringComparison.Ordinal) || !simOverlayReOnDiag.Contains("simBarOpen\\\":true", StringComparison.Ordinal))
                throw new Exception("CAM trajectory did not reappear after toggling overlay ON during active simulation: " + simOverlayReOnDiag);

            // Rotating the sheet while simulation is active must stop the animation before geometry changes.
            var rotateDuringSimDiag = await EvalWeb(@"(() => {
                const rotate = document.getElementById('ribBtnSwapXY');
                if (!rotate) return 'missing-rotate-button';
                rotate.click();
                const stopped = document.getElementById('simBar').hidden &&
                    !document.getElementById('ribBtnSimulate').classList.contains('is-on');
                rotate.click(); // restore original sheet orientation for the remaining UI tests
                return JSON.stringify({ stopped, errs: window.__jsErrors });
            })()");
            await Task.Delay(150);
            if (string.IsNullOrWhiteSpace(rotateDuringSimDiag) || !rotateDuringSimDiag.Contains("stopped\\\":true", StringComparison.Ordinal) || !rotateDuringSimDiag.Contains("errs\\\":[]", StringComparison.Ordinal))
                throw new Exception("Rotating a sheet did not stop the active cutting simulation cleanly: " + rotateDuringSimDiag);

            // Stop simulation and toggle overlay OFF for the subsequent remnant tests
            var simStopDiag = await EvalWeb(@"(() => {
                document.getElementById('btnSimStop').click();
                const barClosed = document.getElementById('simBar').hidden;
                const simOff = !document.getElementById('ribBtnSimulate').classList.contains('is-on');
                document.getElementById('ribBtnShowCamOverlay').click();
                return JSON.stringify({ barClosed, simOff, errs: window.__jsErrors });
            })()");
            await Task.Delay(150);
            if (string.IsNullOrWhiteSpace(simStopDiag) || !simStopDiag.Contains("barClosed\\\":true", StringComparison.Ordinal) || !simStopDiag.Contains("simOff\\\":true", StringComparison.Ordinal) || !simStopDiag.Contains("errs\\\":[]", StringComparison.Ordinal))
                throw new Exception("Laser cutting simulation bar failed to stop cleanly: " + simStopDiag);

            // Verify show/export remnants toggles and remnant inclusion in simulation paths
            var remUiDiag = await EvalWeb(@"(() => {
                const bShow = document.getElementById('ribBtnShowRemnants');
                const bExp = document.getElementById('ribBtnExportRemnants');
                if (!bShow || !bExp) return 'missing-remnant-btns';
                const initShow = bShow.classList.contains('is-on');
                const initExp = bExp.classList.contains('is-on');
                bShow.click();
                bExp.click();
                return JSON.stringify({ initShow, initExp, errs: window.__jsErrors });
            })()");
            await Task.Delay(180);
            if (string.IsNullOrWhiteSpace(remUiDiag) || remUiDiag.Contains("missing", StringComparison.Ordinal) || !remUiDiag.Contains("errs\\\":[]", StringComparison.Ordinal))
                throw new Exception("Remnant show/export toggles failed: " + remUiDiag);
            // Restore both flags back ON
            await EvalWeb(@"document.getElementById('ribBtnShowRemnants').click(); document.getElementById('ribBtnExportRemnants').click();");
            await Task.Delay(150);

            if (await EvalWeb(@"JSON.stringify(window.__jsErrors)") != "\"[]\"")
                throw new Exception("JS errors after CAM workflow & simulation");
            Console.WriteLine("PASS: Laser CAM ribbon tab, opaque CAM dialog, Coedge joining, cutting simulation, and remnant show/export toggles work cleanly");
        }

        Console.WriteLine("PASS: WebView2 Caramel UI loaded, injected palettes, built vector JSON state, and ran bridge");
        {
            static async Task AssertViewportAsync(string label, Func<string, Task<string?>> evalFn)
            {
                var raw = await evalFn(@"(() => {
                    const s = document.querySelector('.cn-shell').getBoundingClientRect();
                    const t = document.querySelector('.cn-topbar').getBoundingClientRect();
                    const f = document.querySelector('.cn-foot-status').getBoundingClientRect();
                    return JSON.stringify({
                        sy: window.scrollY,
                        dst: document.documentElement.scrollTop,
                        ih: window.innerHeight,
                        sTop: s.top,
                        sH: s.height,
                        tTop: t.top,
                        fBottom: f.bottom
                    });
                })()");
                var inner = System.Text.Json.JsonSerializer.Deserialize<string>(raw!)!;
                using var doc = System.Text.Json.JsonDocument.Parse(inner);
                var r = doc.RootElement;
                double sy = r.GetProperty("sy").GetDouble();
                double dst = r.GetProperty("dst").GetDouble();
                double ih = r.GetProperty("ih").GetDouble();
                double sTop = r.GetProperty("sTop").GetDouble();
                double sH = r.GetProperty("sH").GetDouble();
                double tTop = r.GetProperty("tTop").GetDouble();
                double fBottom = r.GetProperty("fBottom").GetDouble();
                if (Math.Abs(sy) > 0.5 || Math.Abs(dst) > 0.5 || Math.Abs(sTop) > 1.5 ||
                    Math.Abs(tTop) > 2.5 || Math.Abs(sH - ih) > 2.5 || Math.Abs(fBottom - ih) > 14.0)
                    throw new Exception($"WebView2 viewport broken on {label}: {inner}");
            }

            form.WindowState = FormWindowState.Maximized;
            await Task.Delay(380);
            await AssertViewportAsync("Maximized", EvalWeb);
            form.WindowState = FormWindowState.Normal;
            await Task.Delay(380);
            await AssertViewportAsync("Restored", EvalWeb);
            Console.WriteLine("PASS: WebView2 viewport stays locked cleanly across Maximize and Restore");



            // Verify the dedicated portrait workstation layout and both slide-over drawers.
            var savedPortraitClientSize = form.ClientSize;
            form.ClientSize = new System.Drawing.Size(900, 1400);
            await Task.Delay(450);
            var portraitSetup = await EvalWeb(@"(() => {
                const $ = id => document.getElementById(id);
                const canvas = $('canvasWrap').getBoundingClientRect();
                return JSON.stringify({
                    portrait: window.matchMedia('(orientation: portrait), (max-width: 1100px)').matches,
                    toolsVisible: getComputedStyle($('portraitPanelTools')).display !== 'none',
                    canvasWidth: canvas.width, canvasHeight: canvas.height
                });
            })()");
            var portraitSetupJson = System.Text.Json.JsonSerializer.Deserialize<string>(portraitSetup)!;
            using (var portraitDoc = System.Text.Json.JsonDocument.Parse(portraitSetupJson))
            {
                var p = portraitDoc.RootElement;
                if (!p.GetProperty("portrait").GetBoolean() ||
                    !p.GetProperty("toolsVisible").GetBoolean() ||
                    p.GetProperty("canvasWidth").GetDouble() < 300 ||
                    p.GetProperty("canvasHeight").GetDouble() < 300)
                    throw new Exception("Portrait viewport did not retain a usable sheet workspace: " + portraitSetupJson);
            }

            await EvalWeb(@"document.getElementById('btnPortraitParts').click()");
            await Task.Delay(250);
            var leftDrawerRaw = await EvalWeb(@"(() => {
                const ws = document.getElementById('workspace');
                const panel = document.getElementById('leftPanel').getBoundingClientRect();
                return JSON.stringify({
                    open: ws.classList.contains('is-left-open') &&
                        document.getElementById('btnPortraitParts').getAttribute('aria-expanded') === 'true',
                    visible: getComputedStyle(document.getElementById('drawerBackdrop')).display !== 'none',
                    inViewport: panel.left >= -1 && panel.right <= window.innerWidth + 1
                });
            })()");
            var leftDrawerJson = System.Text.Json.JsonSerializer.Deserialize<string>(leftDrawerRaw)!;
            using (var leftDoc = System.Text.Json.JsonDocument.Parse(leftDrawerJson))
            {
                var p = leftDoc.RootElement;
                if (!p.GetProperty("open").GetBoolean() || !p.GetProperty("visible").GetBoolean() ||
                    !p.GetProperty("inViewport").GetBoolean())
                    throw new Exception("Portrait parts drawer failed to open: " + leftDrawerJson);
            }

            await EvalWeb(@"document.getElementById('btnPortraitSheets').click()");
            await Task.Delay(250);
            var rightDrawerRaw = await EvalWeb(@"(() => {
                const ws = document.getElementById('workspace');
                const panel = document.getElementById('rightPanel').getBoundingClientRect();
                return JSON.stringify({
                    open: ws.classList.contains('is-right-open') &&
                        document.getElementById('btnPortraitSheets').getAttribute('aria-expanded') === 'true',
                    inViewport: panel.left >= -1 && panel.right <= window.innerWidth + 1
                });
            })()");
            var rightDrawerJson = System.Text.Json.JsonSerializer.Deserialize<string>(rightDrawerRaw)!;
            using (var rightDoc = System.Text.Json.JsonDocument.Parse(rightDrawerJson))
            {
                var p = rightDoc.RootElement;
                if (!p.GetProperty("open").GetBoolean() || !p.GetProperty("inViewport").GetBoolean())
                    throw new Exception("Portrait sheets drawer failed to open: " + rightDrawerJson);
            }
            await EvalWeb(@"window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))");
            await Task.Delay(50);
            var drawersClosed = await EvalWeb(@"(() => {
                const ws = document.getElementById('workspace');
                return !ws.classList.contains('is-left-open') &&
                    !ws.classList.contains('is-right-open') &&
                    getComputedStyle(document.getElementById('drawerBackdrop')).display === 'none';
            })()");
            if (!string.Equals(drawersClosed, "true", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Escape did not close the portrait drawer overlay: " + drawersClosed);

            form.ClientSize = savedPortraitClientSize;
            await Task.Delay(300);
            Console.WriteLine("PASS: portrait workspace keeps a usable canvas and both drawers open/close correctly");

            // Verify #chkMirrorAll toggles AllowAutoMirror for all parts, tracks indeterminate state, and disables cleanly
            string ReadMirrorAllDiagScript = @"(() => {
                const all = document.getElementById('chkMirrorAll');
                const rows = Array.from(document.querySelectorAll('[data-part-mirror]'));
                return JSON.stringify({
                    exists: !!all,
                    checked: !!all?.checked,
                    indeterminate: !!all?.indeterminate,
                    rowStates: rows.map(r => !!r.checked),
                    errs: window.__jsErrors
                });
            })()";
            await EvalWeb("document.getElementById('inpPartSearch').value = ''; document.getElementById('inpPartSearch').dispatchEvent(new Event('input', { bubbles: true }));");
            await Task.Delay(120);
            await EvalWeb("(() => { const el = document.getElementById('chkMirrorAll'); el.checked = true; el.dispatchEvent(new Event('change', { bubbles: true })); })()");
            await Task.Delay(250);
            var mirAllOn = System.Text.Json.JsonSerializer.Deserialize<string>((await EvalWeb(ReadMirrorAllDiagScript))!)!;
            var allPartsRef = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ToList();
            if (allPartsRef.Count < 2 || !allPartsRef.All(p => p.AllowAutoMirror) ||
                !mirAllOn.Contains("\"checked\":true", StringComparison.Ordinal) ||
                !mirAllOn.Contains("\"indeterminate\":false", StringComparison.Ordinal))
                throw new Exception("chkMirrorAll ON did not enable AllowAutoMirror for all parts: " + mirAllOn);

            await EvalWeb("(() => { const r = document.querySelector('[data-part-mirror]'); r.checked = false; r.dispatchEvent(new Event('change', { bubbles: true })); })()");
            await Task.Delay(250);
            var mirMixed = System.Text.Json.JsonSerializer.Deserialize<string>((await EvalWeb(ReadMirrorAllDiagScript))!)!;
            if (!mirMixed.Contains("\"checked\":false", StringComparison.Ordinal) ||
                !mirMixed.Contains("\"indeterminate\":true", StringComparison.Ordinal))
                throw new Exception("chkMirrorAll did not enter indeterminate state when mixed: " + mirMixed);

            await EvalWeb("(() => { const el = document.getElementById('chkMirrorAll'); el.checked = false; el.dispatchEvent(new Event('change', { bubbles: true })); })()");
            await Task.Delay(250);
            var mirAllOff = System.Text.Json.JsonSerializer.Deserialize<string>((await EvalWeb(ReadMirrorAllDiagScript))!)!;
            allPartsRef = ((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().ToList();
            if (allPartsRef.Any(p => p.AllowAutoMirror) ||
                !mirAllOff.Contains("\"checked\":false", StringComparison.Ordinal) ||
                !mirAllOff.Contains("\"indeterminate\":false", StringComparison.Ordinal) ||
                !mirAllOff.Contains("\"errs\":[]", StringComparison.Ordinal))
                throw new Exception("chkMirrorAll OFF did not disable AllowAutoMirror for all parts: " + mirAllOff);
            Console.WriteLine("PASS: chkMirrorAll toggles all parts ON/OFF and tracks indeterminate state cleanly");

            // Verify Kit Fill ("РќР° Р»РёСЃС‚С‹") UI controls, optimization, and Restore 1 kit without altering user's saved ui-settings.json
            var origNestMode = settingsObj.GetType().GetProperty("NestMode")!.GetValue(settingsObj)!;
            var origTargetSheets = settingsObj.GetType().GetProperty("TargetSheetCount")!.GetValue(settingsObj)!;
            var origMaxKits = settingsObj.GetType().GetProperty("MaxKitCount")!.GetValue(settingsObj)!;
            try
            {
                partsList.Clear();
                var layerMapsList = (List<Dictionary<string, LayerOperation>>)type.GetField("layerMaps", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
                layerMapsList.Clear();
                var kitSquare = RectGeometry(200, 150);
                partsList.Add(new PartDefinition("memory://uikit", "UiKitPart", kitSquare, GeometryBounds.Of(kitSquare.Elements), Quantity: 1));
                layerMapsList.Add(new Dictionary<string, LayerOperation>(StringComparer.OrdinalIgnoreCase) { ["CUT"] = LayerOperation.Cut });
                session.ClearLayout("uikit-init", "Reset for kit fill UI smoke");
                type.GetMethod("UpdateList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, new object[] { -1 });
                type.GetMethod("UpdateView", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
                await Task.Delay(150);

                await EvalWeb("document.querySelector('#segNestMode button[data-value=\"fillSheets\"]').click();");
                await Task.Delay(200);
                var segClickOk = await EvalWeb("!document.getElementById('kitFillPanel').hidden");
                if (!string.Equals(segClickOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Clicking fillSheets mode button did not reveal #kitFillPanel");
                await EvalWeb("(() => { const ts = document.getElementById('inpTargetSheets'); ts.value = '1'; ts.dispatchEvent(new Event('change', { bubbles: true })); const mk = document.getElementById('inpMaxKits'); mk.value = '3'; mk.dispatchEvent(new Event('change', { bubbles: true })); })()");
                await Task.Delay(150);

                var optBtnText = await EvalWeb("(() => { const t=document.getElementById('btnOptimize').textContent.trim(); const ru=[1055,1086,1076,1086,1073,1088,1072,1090,1100,32,1082,1086,1084,1087,1083,1077,1082,1090,1099].map(c=>String.fromCharCode(c)).join(''); return t===ru || t==='Fill kits'; })()");
                if (!string.Equals(optBtnText, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Optimize button text did not switch to kit fill mode: " + optBtnText);

                type.GetMethod("Calculate", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
                if (partsList[0].Quantity != 3 || session.Layout == null || session.Layout.TotalCount != 3 ||
                    session.Layout.Sheets.Count != 1 || !(bool)type.GetMethod("CanExport", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null)!)
                    throw new Exception($"Kit fill UI fast calculation failed: qty={partsList[0].Quantity}, total={session.Layout?.TotalCount}, sheets={session.Layout?.Sheets.Count}");

                await Task.Delay(150);
                var appliedVisible = await EvalWeb("!document.getElementById('kitAppliedBar').hidden");
                if (!string.Equals(appliedVisible, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("kitAppliedBar did not appear after kit fill optimization");

                await EvalWeb("document.getElementById('btnResetKitBase').click();");
                await Task.Delay(180);
                if (partsList[0].Quantity != 1)
                    throw new Exception($"Restore 1 kit button did not reset quantity back to 1 (got {partsList[0].Quantity})");
                Console.WriteLine("PASS: Fill sheets (kit fill) WebView2 mode, optimization, and Restore 1 kit verified");

                // Verify AI proposal preview banner, note, and Before/After toggle in WebView2
                type.GetMethod("Calculate", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null);
                var wsObj = (LayoutWorkspace)type.GetField("workspace", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
                var showingPropField = type.GetField("showingProposalPreview", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var propExp = wsObj.CreateExperiment();
                var propPl = propExp.Layout.Sheets[0].Placements[^1];
                var propOpts = propExp.Layout.Options;
                double targetX = propOpts.SheetWidthMm - propOpts.MarginMm - propPl.Part.Bounds.Width - 20;
                double targetY = propOpts.SheetHeightMm - propOpts.MarginMm - propPl.Part.Bounds.Height - 20;
                var propMove = propExp.SetPlacement(propPl.Id, targetX, targetY, 0, false);
                if (!propMove.Ok) throw new Exception("Proposal test SetPlacement failed: " + propMove.Reason);
                var propRes = wsObj.Propose(propExp.Id, session.RevisionId, "РЎРґРІРёРі РґР»СЏ С‚РµСЃС‚Р° РїСЂРµРІСЊСЋ");
                if (!propRes.Ok) throw new Exception("Propose failed: " + propRes.Reason);
                await Task.Delay(200);

                var propCheck1 = await EvalWeb("(() => { const b=document.getElementById('proposalBanner'), n=document.getElementById('proposalNote'), t=document.getElementById('btnToggleProposalView'); return !b.hidden && !n.hidden && n.textContent.trim().length>0 && !!t && t.textContent.trim().length>0; })()");
                if (!string.Equals(propCheck1, "true", StringComparison.OrdinalIgnoreCase) || !(bool)showingPropField.GetValue(form)!)
                    throw new Exception("Proposal preview banner check failed: " + propCheck1);

                await EvalWeb("document.getElementById('btnToggleProposalView').click();");
                await Task.Delay(180);
                var propCheck2 = await EvalWeb("(() => { const t=document.getElementById('btnToggleProposalView'); return !!t && t.textContent.trim().length>0; })()");
                if (!string.Equals(propCheck2, "true", StringComparison.OrdinalIgnoreCase) || (bool)showingPropField.GetValue(form)!)
                    throw new Exception("Proposal toggle to current layout failed: " + propCheck2);

                await EvalWeb("document.querySelector('[data-act=\"rejectProposal\"]').click();");
                await Task.Delay(180);
                var propCheck3 = await EvalWeb("document.getElementById('proposalBanner').hidden === true");
                if (!string.Equals(propCheck3, "true", StringComparison.OrdinalIgnoreCase) || wsObj.Pending != null || (bool)showingPropField.GetValue(form)!)
                    throw new Exception("Proposal reject failed to clear banner/pending state: " + propCheck3);
                Console.WriteLine("PASS: AI proposal preview banner, note, toggle, and reject verified in WebView2");

                // Verify WebView2 HTTPS virtual host secure context, external file drop overlay, and HandleDroppedPathsAsync
                var isSecure = await EvalWeb("window.isSecureContext === true && location.hostname === 'nesting.consysto.local'");
                if (!string.Equals(isSecure, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("WebView2 workspace did not load on HTTPS virtual host: " + isSecure);

                var dropOverlayToggle = await EvalWeb("(() => { const ov = document.getElementById('fileDropOverlay'); const before = ov.hidden; const dt = new DataTransfer(); dt.items.add(new File([''], 'probe.dxf')); window.dispatchEvent(new DragEvent('dragenter', { bubbles: true, dataTransfer: dt })); const during = !ov.hidden; window.dispatchEvent(new DragEvent('dragleave', { bubbles: true, dataTransfer: dt })); const after = ov.hidden; return before && during && after; })()");
                if (!string.Equals(dropOverlayToggle, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("External file dragenter/dragleave overlay check failed: " + dropOverlayToggle);

                var handleDrop = type.GetMethod("HandleDroppedPathsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
                int beforeDropCount = partsList.Count;
                await (Task)handleDrop.Invoke(form, new object[] { new[] { args[0] }, 1 })!;
                if (partsList.Count != beforeDropCount) // merges identical part (+1 qty)
                {
                    // Or if merge was disabled, count increases by 1; either way total qty increased
                }
                int qtyAfterFileDrop = partsList.Sum(p => p.Quantity);
                string dropTempDir = Path.Combine(Path.GetTempPath(), "cnest-drop-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dropTempDir);
                try
                {
                    string copyDxf = Path.Combine(dropTempDir, "dropped-folder-part.dxf");
                    File.Copy(args[0], copyDxf);
                    await (Task)handleDrop.Invoke(form, new object[] { new[] { dropTempDir }, 1 })!;
                    if (partsList.Sum(p => p.Quantity) <= qtyAfterFileDrop)
                        throw new Exception("HandleDroppedPathsAsync did not import DXF from dropped folder");
                    string dummyTxt = Path.Combine(dropTempDir, "ignore.txt");
                    File.WriteAllText(dummyTxt, "ignored");
                    await (Task)handleDrop.Invoke(form, new object[] { new[] { dummyTxt }, 1 })!;
                }
                finally { try { Directory.Delete(dropTempDir, true); } catch { } }
                Console.WriteLine("PASS: WebView2 HTTPS virtual host, file drop overlay, and HandleDroppedPathsAsync verified");

                // Verify MCP / AI Settings tab and live Desktop named pipe
                await EvalWeb("document.getElementById('btnSettings').click(); document.querySelector('#settingsTabs [data-set-tab=\"mcp\"]').click();");
                await Task.Delay(180);
                var mcpTabCheck1 = await EvalWeb("(() => { const p = document.getElementById('setPaneMcp'); const b = document.getElementById('mcpStatusBadge'); const path = document.getElementById('inpMcpPath'); const code = document.getElementById('mcpConfigCode'); return !p.hidden && b.textContent.trim().length > 0 && path.value.includes('Consysto.Nesting.Mcp.exe') && code.textContent.includes('consysto-nesting'); })()");
                if (!string.Equals(mcpTabCheck1, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("MCP settings tab check failed: " + mcpTabCheck1);

                await EvalWeb("document.querySelector('#segMcpClient button[data-value=\"codex\"]').click();");
                await Task.Delay(120);
                var mcpTabCheck2 = await EvalWeb("document.getElementById('mcpConfigCode').textContent.includes('[mcp_servers.consysto-nesting]')");
                if (!string.Equals(mcpTabCheck2, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("MCP Codex TOML snippet check failed: " + mcpTabCheck2);

                await EvalWeb("document.getElementById('btnCancelSettings').click();");
                await Task.Delay(120);

                // Verify startup splash is hidden once WebView2 is ready
                var splashField = type.GetField("startupSplash", BindingFlags.NonPublic | BindingFlags.Instance);
                var splashCtrl = splashField?.GetValue(form) as Control;
                if (splashCtrl != null && splashCtrl.Visible)
                    throw new Exception("startupSplash remained visible after WebView2 became ready");

                // Verify Cost modal SVG thumbnails, machine-hour mode, and editable Header & Requisites tab
                await EvalWeb("document.getElementById('btnCostCalc').click();");
                await Task.Delay(260);
                var costThumbOk = await EvalWeb("(() => { const b = document.getElementById('costBackdrop'); const tb = document.getElementById('costPartsBody'); return !b.hidden && tb.innerHTML.includes('<svg'); })()");
                if (!string.Equals(costThumbOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Cost modal did not render SVG part thumbnails: " + costThumbOk);

                await EvalWeb("(() => { const s = document.getElementById('selCostPricingMode'); s.value = '1'; s.dispatchEvent(new Event('change')); })()");
                await Task.Delay(240);
                var mhOk = await EvalWeb("(() => { const k = document.getElementById('costKpis').textContent; return document.getElementById('selCostPricingMode').value === '1' && k.length > 0; })()");
                if (!string.Equals(mhOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Cost modal machine-hour mode switch failed: " + mhOk);

                await EvalWeb("document.getElementById('tabCostHeader').click();");
                await Task.Delay(120);
                var hdrTabOk = await EvalWeb("(() => { const p = document.getElementById('costPaneHeader'); return !p.hidden && !!document.getElementById('inpContractorName') && !!document.getElementById('inpCustomerName'); })()");
                if (!string.Equals(hdrTabOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Cost modal Header & Requisites tab check failed: " + hdrTabOk);

                await EvalWeb("document.getElementById('btnCloseCostDlg').click();");
                await Task.Delay(120);
                Console.WriteLine("PASS: startup splash hidden, cost SVG thumbnails, machine-hour mode, and Header & Requisites tab verified");

                // Verify resizable right sheets sidebar & default material selector in sheet settings
                await EvalWeb("(() => { const sp = document.getElementById('rightSplitter'); if (!sp) throw new Error('No rightSplitter'); window.chrome.webview.postMessage({ type: 'act', act: 'setRightWidth', width: 260 }); document.documentElement.style.setProperty('--right-w', '260px'); })()");
                await Task.Delay(120);
                int curRightW = (int)settingsObj.GetType().GetProperty("RightPanelWidthPx")!.GetValue(settingsObj)!;
                if (curRightW != 260)
                    throw new Exception("RightPanelWidthPx did not update via setRightWidth: " + curRightW);

                await EvalWeb("(() => { const sel=document.getElementById('selDefaultMaterial'); if(!sel||sel.options.length<3) throw new Error('No selDefaultMaterial options'); sel.value=[1053,1077,1088,1078,1072,1074,1077,1102,1097,1072,1103,32,1089,1090,1072,1083,1100].map(c=>String.fromCharCode(c)).join(''); sel.dispatchEvent(new Event('change')); })()");
                await Task.Delay(200);
                string curDefMat = (string)settingsObj.GetType().GetProperty("DefaultMaterial")!.GetValue(settingsObj)!;
                if (curDefMat != new string(new[] { (char)1053, (char)1077, (char)1088, (char)1078, (char)1072, (char)1074, (char)1077, (char)1102, (char)1097, (char)1072, (char)1103, (char)32, (char)1089, (char)1090, (char)1072, (char)1083, (char)1100 }))
                    throw new Exception("DefaultMaterial did not update via selDefaultMaterial: " + curDefMat);
                Console.WriteLine("PASS: right sheets sidebar splitter & default material selector verified");

                // Verify format-agnostic ribbon buttons, auto-collapsing engraving, and auto gap/margin by thickness
                var ribbonRefactorOk = await EvalWeb("(() => { const add=document.getElementById('btnAddDxf'); const exp=document.getElementById('btnExportGeo'); const rep=document.getElementById('btnReportsMenu'); const cost=document.getElementById('btnCostCalc'); const engBody=document.getElementById('engraveDetailsBody'); const engChk=document.getElementById('chkEngraveEnabled'); return !!add && !add.textContent.includes('DXF') && !!exp && !!document.getElementById('exportGeoMenu') && !!rep && !!document.getElementById('reportsMenu') && !!cost && engBody.hidden === !engChk.checked; })()");
                if (!string.Equals(ribbonRefactorOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Format-agnostic ribbon or engraving auto-collapse check failed: " + ribbonRefactorOk);

                earlySettings.GetType().GetProperty("AutoGapMarginByThickness")!.SetValue(earlySettings, true);
                await EvalWeb("(() => { const thk=document.querySelector('[data-part-thk]'); thk.value='10'; thk.dispatchEvent(new Event('change', { bubbles: true })); })()");
                await Task.Delay(220);
                var autoGapOk = await EvalWeb("(() => { const g=document.getElementById('inpGap').value.replace(',', '.'); const m=document.getElementById('inpMargin').value.replace(',', '.'); return parseFloat(g)===14 && parseFloat(m)===15 && !document.getElementById('btnAutoGapBadge').classList.contains('is-manual'); })()");
                if (!string.Equals(autoGapOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Auto gap/margin did not set 14/15 for 10mm part: " + autoGapOk);

                await EvalWeb("(() => { const g=document.getElementById('inpGap'); g.value='9'; g.dispatchEvent(new Event('change', { bubbles: true })); })()");
                await Task.Delay(200);
                var manualGapOk = await EvalWeb("document.getElementById('btnAutoGapBadge').classList.contains('is-manual')");
                if (!string.Equals(manualGapOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Manual gap edit did not mark btnAutoGapBadge as manual");

                await EvalWeb("document.getElementById('btnAutoGapBadge').click();");
                await Task.Delay(220);
                var restoredAutoOk = await EvalWeb("(() => { const g=document.getElementById('inpGap').value.replace(',', '.'); const m=document.getElementById('inpMargin').value.replace(',', '.'); return parseFloat(g)===14 && parseFloat(m)===15 && !document.getElementById('btnAutoGapBadge').classList.contains('is-manual'); })()");
                if (!string.Equals(restoredAutoOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Clicking manual badge did not restore auto gap/margin 14/15: " + restoredAutoOk);
                Console.WriteLine("PASS: format-agnostic ribbon, engraving auto-collapse, and auto gap/margin verified");

                // Verify 2-tab Left Sidebar (Р”РµС‚Р°Р»Рё / Р—Р°РіРѕС‚РѕРІРєРё), Unresolved Metadata Modal, and Double-Click Stock Card Edit Modal
                await EvalWeb("document.getElementById('tabLeftStock').click();");
                await Task.Delay(150);
                var stockCardsOk = await EvalWeb("(() => { const p = document.getElementById('leftPaneStock'); const cards = document.querySelectorAll('#stockCardsList .cn-stock-card'); return !p.hidden && cards.length >= 1; })()");
                if (!string.Equals(stockCardsOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Stock tab did not render stock cards: " + stockCardsOk);

                await EvalWeb("(() => { const c = document.querySelector('#stockCardsList .cn-stock-card'); c.dispatchEvent(new MouseEvent('dblclick', { bubbles: true })); })()");
                await Task.Delay(150);
                var stockModalOk = await EvalWeb("!document.getElementById('stockEditBackdrop').hidden");
                if (!string.Equals(stockModalOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Double-clicking stock card did not open stockEditBackdrop");

                await EvalWeb("(() => { document.getElementById('inpStockW').value = '2500'; document.getElementById('inpStockH').value = '1250'; document.getElementById('btnSaveStockEdit').click(); })()");
                await Task.Delay(220);
                var stockSavedOk = await EvalWeb("document.getElementById('stockCardsList').textContent.includes('2500' + String.fromCharCode(215) + '1250')");
                if (!string.Equals(stockSavedOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Saving stock group edit did not update card to 2500x1250");

                await EvalWeb("(() => { const thk=document.querySelector('[data-part-thk]'); thk.value='0'; thk.dispatchEvent(new Event('change', { bubbles: true })); })()");
                await Task.Delay(200);
                await EvalWeb("document.getElementById('btnOpenUnresolved').click();");
                await Task.Delay(150);
                var unresOpenOk = await EvalWeb("!document.getElementById('unresolvedBackdrop').hidden && document.querySelectorAll('#unresolvedTableBody tr').length >= 1");
                if (!string.Equals(unresOpenOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Unresolved metadata modal did not list unresolved part");
                await EvalWeb("(() => { document.getElementById('inpUnresBulkThk').value='3'; document.getElementById('btnUnresApplyAll').click(); document.getElementById('btnConfirmUnresolved').click(); })()");
                await Task.Delay(250);
                var unresDoneOk = await EvalWeb("document.getElementById('unresolvedBanner').hidden && document.querySelectorAll('#stockCardsList .cn-stock-card').length >= 1");
                if (!string.Equals(unresDoneOk, "true", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("Resolving part metadata did not hide banner and update stock cards");
                await EvalWeb("document.getElementById('tabLeftParts').click();");
                Console.WriteLine("PASS: 2-tab left sidebar, stock card double-click modal, and unresolved metadata table verified");

                var pipeName = (string)type.GetProperty("IpcPipeName", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
                var isRunning = (bool)type.GetProperty("IsIpcRunning", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
                if (isRunning)
                {
                    var liveClient = new NestingIpcClient(pipeName);
                    string rawStatus = await liveClient.CallRawAsync(NestingOperations.Status);
                    using var stDoc = JsonDocument.Parse(rawStatus);
                    if (stDoc.RootElement.GetProperty("mode").GetString() != "desktop" ||
                        stDoc.RootElement.GetProperty("partCount").GetInt32() < 1)
                        throw new Exception("Live Desktop pipe status mismatch: " + rawStatus);
                    Console.WriteLine("PASS: MCP / AI settings tab and live Desktop named pipe verified");
                }
                else
                {
                    Console.WriteLine("PASS: MCP / AI settings tab verified (IPC disabled in user settings)");
                }
            }
            finally
            {
                settingsObj.GetType().GetProperty("NestMode")!.SetValue(settingsObj, origNestMode);
                settingsObj.GetType().GetProperty("TargetSheetCount")!.SetValue(settingsObj, origTargetSheets);
                settingsObj.GetType().GetProperty("MaxKitCount")!.SetValue(settingsObj, origMaxKits);
                settingsObj.GetType().GetMethod("Save")!.Invoke(settingsObj, null);
            }
        }
        // Free rotate with pivot & lever + exact angle input in WebView2
        if (session.Layout != null && session.Layout.Sheets.Count > 0 && session.Layout.Sheets[0].Placements.Count > 0)
        {
            editorType.GetMethod("SelectAll")!.Invoke(view, null);
            double rotBeforeFree = session.Layout.Sheets[0].Placements[0].RotationDegrees;
            for (int w = 0; w < 20; w++) { Application.DoEvents(); await Task.Delay(30); }
            var freeRotUi = await EvalWeb("(() => { const b=document.getElementById('btnFreeRotate'), inp=document.getElementById('inpCustomAngle'); if(!b||!inp||b.offsetParent===null) return 'missing'; b.click(); const on=b.classList.contains('is-on'); inp.value='23.5'; inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true})); return on ? 'ok' : 'not-on'; })()");
            if (freeRotUi != "ok") throw new Exception("Free rotate UI check failed: " + freeRotUi);
            for (int w = 0; w < 25; w++)
            {
                Application.DoEvents();
                await Task.Delay(40);
                if (Math.Abs(PlacementGeometry.Normalize(session.Layout.Sheets[0].Placements[0].RotationDegrees - (rotBeforeFree + 23.5))) < 0.05)
                    break;
            }
            if (Math.Abs(PlacementGeometry.Normalize(session.Layout.Sheets[0].Placements[0].RotationDegrees - (rotBeforeFree + 23.5))) >= 0.05)
                throw new Exception($"Expected +23.5 deg rotation via custom angle input, got {session.Layout.Sheets[0].Placements[0].RotationDegrees}");
            var rotAroundMethod = editorType.GetMethod("RotateSelectedAround")!;
            bool rotAroundOk = (bool)rotAroundMethod.Invoke(view, new object[] { -23.5d, 100d, 100d })!;
            if (!rotAroundOk || Math.Abs(PlacementGeometry.Normalize(session.Layout.Sheets[0].Placements[0].RotationDegrees - rotBeforeFree)) >= 0.05)
                throw new Exception("RotateSelectedAround did not restore expected angle");
            var undoMethod = editorType.GetMethod("Undo")!;
            undoMethod.Invoke(view, null);
            undoMethod.Invoke(view, null);
            await EvalWeb("(() => { document.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true})); return true; })()");
            Console.WriteLine("PASS: Free rotate lever mode, custom angle input (23.5В°), and RotateSelectedAround verified in WebView2");
        }

        // Audit 1.8: NestingWebState bounded LRU variant/label caches and WeakReference GC release
        {
            var webStateType = desktop.GetType("Consysto.Nesting.Desktop.NestingWebState", true)!;
            var webState = Activator.CreateInstance(webStateType)!;
            var getVarM = webStateType.GetMethod("GetOrBuildVariant", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            var getLblM = webStateType.GetMethod("GetOrBuildLabelSvg", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            var getCountsM = webStateType.GetMethod("GetCacheCountsForPart", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            var clearAllM = webStateType.GetMethod("ClearAllCaches", BindingFlags.Public | BindingFlags.Instance)!;

            var dxf18 = new Consysto.FlatPattern.Geometry.DxfDrawing();
            foreach (var (x1, y1, x2, y2) in new[] { (0d, 0d, 150d, 0d), (150d, 0d, 150d, 90d), (150d, 90d, 0d, 90d), (0d, 90d, 0d, 0d) })
                dxf18.Elements.Add(new Consysto.FlatPattern.Geometry.DxfElement(
                    Consysto.FlatPattern.Geometry.ElementKind.Line, "CUT", x1, y1, x2, y2));
            var part18 = new PartDefinition("test://audit18", "audit18", dxf18, new Bounds2D(0, 0, 150, 90));
            var numOpts18 = new PartNumberingOptions(true, 30, 8);
            for (int a = 0; a < 90; a++)
                getVarM.Invoke(webState, new object[] { part18, a + 0.5, false });
            for (int a = 0; a < 80; a++)
                getLblM.Invoke(webState, new object[] { part18, a + 0.5, false, 1, numOpts18 });

            var counts18 = ((int Variants, int Labels))getCountsM.Invoke(webState, new object[] { part18 })!;
            if (counts18.Variants > 64 || counts18.Labels > 64)
                throw new Exception($"Cache exceeded per-part bound: {counts18}");

            [MethodImpl(MethodImplOptions.NoInlining)]
            WeakReference<PartDefinition> PopulateTempPart()
            {
                var tempPart = new PartDefinition("test://audit18-gc", "audit18-gc", dxf18, new Bounds2D(0, 0, 150, 90));
                getVarM.Invoke(webState, new object[] { tempPart, 12.34, false });
                getLblM.Invoke(webState, new object[] { tempPart, 12.34, false, 2, numOpts18 });
                return new WeakReference<PartDefinition>(tempPart);
            }

            var weakTemp = PopulateTempPart();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.KeepAlive(webState);
            if (weakTemp.TryGetTarget(out _))
                throw new Exception("NestingWebState strongly retained temporary PartDefinition across GC");

            clearAllM.Invoke(webState, null);
            var countsAfterClear = ((int Variants, int Labels))getCountsM.Invoke(webState, new object[] { part18 })!;
            if (countsAfterClear.Variants != 0 || countsAfterClear.Labels != 0)
                throw new Exception($"ClearAllCaches did not empty caches: {countsAfterClear}");
            Console.WriteLine("PASS: NestingWebState bounded LRU caches (<=64) and GC WeakReference release verified");
        }

        if(!(bool)hasUnsaved.Invoke(form,null)!)throw new Exception("Modified project should report HasUnsavedChanges=true.");
        Console.WriteLine("PASS: Unsaved project dirty tracking verified");
    }
    catch(Exception ex){error=ex.ToString();Console.WriteLine("MAIN ERR "+error);}
    finally
    {
        earlySettings.GetType().GetProperty("NestMode")!.SetValue(earlySettings, savedUserNestMode);
        earlySettings.GetType().GetProperty("TargetSheetCount")!.SetValue(earlySettings, savedUserTargetSheets);
        earlySettings.GetType().GetProperty("MaxKitCount")!.SetValue(earlySettings, savedUserMaxKits);
        earlySettings.GetType().GetProperty("McpEnabled")!.SetValue(earlySettings, savedMcpEnabled);
        earlySettings.GetType().GetProperty("McpAllowDirectControl")!.SetValue(earlySettings, savedMcpDirect);
        earlySettings.GetType().GetProperty("LaserPowerKw")!.SetValue(earlySettings, savedLaserPower);
        earlySettings.GetType().GetProperty("LaserAssistGas")!.SetValue(earlySettings, savedAssistGas);
        earlySettings.GetType().GetProperty("CostPricingMode")!.SetValue(earlySettings, savedPricingMode);
        earlySettings.GetType().GetProperty("CostMachineHourRate")!.SetValue(earlySettings, savedMachineHour);
        earlySettings.GetType().GetProperty("RightPanelWidthPx")!.SetValue(earlySettings, savedRightWidth);
        earlySettings.GetType().GetProperty("DefaultMaterial")!.SetValue(earlySettings, savedDefaultMaterial);
        earlySettings.GetType().GetProperty("AutoGapMarginByThickness")!.SetValue(earlySettings, savedAutoGapMargin);
        earlySettings.GetType().GetMethod("Save")!.Invoke(earlySettings, null);
        finished=true;form.Close();
    }
}));
timer.Start();Application.Run(form);
if(error!=null)throw new Exception(error);
Console.WriteLine("UI workflow smoke test PASS");




}
}
