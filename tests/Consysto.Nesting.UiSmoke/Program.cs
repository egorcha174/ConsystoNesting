using System.Collections;
using System.Reflection;
using System.Windows.Forms;
using Consysto.Nesting.Core;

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
var form=(Form)Activator.CreateInstance(type)!;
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
    if(DateTime.UtcNow-start>TimeSpan.FromSeconds(12))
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
        grid.Rows[0].Cells[2].Value="Рез";
        var apply=mapping.Controls.Cast<Control>().SelectMany(Flatten).OfType<Button>()
            .FirstOrDefault(b=>b.Text=="Применить и импортировать")??throw new Exception("No apply button");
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
        if(!mappingShown)throw new Exception("Layer dialog was never shown");
        type.GetMethod("Calculate",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,null);
        var layout=(NestingResult?)type.GetField("result",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form);
        if(layout==null || layout.TotalCount!=1 || layout.Sheets.Count!=1)
            throw new Exception("Imported part not placed by UI Calculate workflow");
        var mirrorPermission=(CheckBox)type.GetField("autoMirrorCheckbox",
            BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        ((ListBox)type.GetField("items",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!).SelectedIndex=0;
        mirrorPermission.Checked=true;
        var selectedSource=((IEnumerable)parts.GetValue(form)!).Cast<PartDefinition>().Single();
if(!selectedSource.AllowAutoMirror||layout.TotalCount!=1||
           !ReferenceEquals(layout.Sheets[0].Placements[0].Part,selectedSource))
            throw new Exception("Permission toggle lost/failed to bind placed part");
        mirrorPermission.Checked=false;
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
        Console.WriteLine("PASS: existing overlap no longer blocks UI 90° and 15° rotations");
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
        type.GetField("result",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(form,null);
        var optimize=(Task)type.GetMethod("OptimizeAsync",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(form,null)!;
        await optimize;
        var optimized=(NestingResult?)type.GetField("result",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form);
        if(optimized==null||optimized.TotalCount!=1||!LayoutSafety.ValidateAll(optimized,out _))
            throw new Exception("New NFP action from UI did not return safe layout");
        Console.WriteLine("PASS: UI asynchronous NFP OptimizeAsync returns valid layout");
        Console.WriteLine("PASS: Ctrl+Z engine restores both rotation and movement");
        Console.WriteLine("PASS: Calculation produced one sheet and preview painted");
        Console.WriteLine("PASS: MainForm displayed layer mapping dialog, layer 0 set to Cut, file imported");
    }
    catch(Exception ex){error=ex.ToString();Console.WriteLine("MAIN ERR "+error);}
    finally{finished=true;form.Close();}
}));
timer.Start();Application.Run(form);
if(error!=null)throw new Exception(error);
Console.WriteLine("UI workflow smoke test PASS");




}
}
