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
form.Shown+=(_,_)=>form.BeginInvoke(new Action(()=>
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
        var view=(Control)type.GetField("preview",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(form)!;
        using var bitmap=new System.Drawing.Bitmap(Math.Max(1,view.Width),Math.Max(1,view.Height));
        view.DrawToBitmap(bitmap,new System.Drawing.Rectangle(0,0,bitmap.Width,bitmap.Height));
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



