using Consysto.FlatPattern.Geometry;
using System.Globalization;
using System.Text;

namespace Consysto.Nesting.Core;

/// <summary>Writes CUT and ENGRAVE using exact original line and arc geometry.
/// Strict CreateNew writes; verifies the new document and never alters source DXFs.
/// </summary>
public static class DxfSheetWriter
{
    public static void Export(NestingResult result, int sheetIndex, string target)
    {
        var sheet = result.Sheets.Single(s => s.Index == sheetIndex);
        if(sheet.Placements.Count==0) throw new InvalidOperationException("Пустой лист.");
        var drawing = new DxfDrawing();
        foreach(var placement in sheet.Placements)
        {
            var p=placement.Part;
            if(p.Geometry.Elements.Any(e=>e.Layer is not ("CUT" or "ENGRAVE" or "BEND")))
                throw new InvalidDataException("Обнаружен слой без технологического назначения: экспорт остановлен.");
            var dx=placement.OriginX-p.Bounds.MinX;
            var dy=placement.OriginY-p.Bounds.MinY;
            foreach(var e in p.Geometry.Elements.Where(e=>e.Layer is "CUT" or "ENGRAVE"))
            {
                drawing.Elements.Add(e with { Layer=e.Layer, X=e.X+dx, Y=e.Y+dy,
                    X2=e.Kind==ElementKind.Line?e.X2+dx:e.X2,
                    Y2=e.Kind==ElementKind.Line?e.Y2+dy:e.Y2 });
            }
        }
        if(drawing.Elements.Count > 100000)
            throw new InvalidDataException("Слишком много элементов на одном листе.");
        var cutDrawing=OnlyCut(drawing);
        var report=DxfContourValidator.Validate(cutDrawing);
        if(!report.CanExport)
            throw new InvalidDataException("Объединённый лист не прошёл проверку геометрии: " +
                string.Join("; ",report.Issues.Where(i=>i.Severity==ContourSeverity.Error).Take(3).Select(i=>i.Message)));
        var sb=new StringBuilder();
        void Pair(int code,string val)=>sb.Append(code).Append("\r\n").Append(val).Append("\r\n");
        void Num(int code,double val)=>Pair(code,val.ToString("R",CultureInfo.InvariantCulture));
        void Point(double x,double y,bool end=false){Num(end?11:10,x);Num(end?21:20,y);Num(end?31:30,0);}
        Pair(0,"SECTION");Pair(2,"HEADER");Pair(9,"$ACADVER");Pair(1,"AC1018");
        Pair(9,"$INSUNITS");Pair(70,"4");Pair(9,"$MEASUREMENT");Pair(70,"1");
        Pair(0,"ENDSEC");Pair(0,"SECTION");Pair(2,"TABLES");Pair(0,"TABLE");Pair(2,"LAYER");Pair(70,"2");
        Pair(0,"LAYER");Pair(2,"CUT");Pair(70,"0");Pair(62,"7");Pair(6,"CONTINUOUS");
        Pair(0,"LAYER");Pair(2,"ENGRAVE");Pair(70,"0");Pair(62,"5");Pair(6,"CONTINUOUS");
        Pair(0,"ENDTAB");Pair(0,"ENDSEC");
        Pair(0,"SECTION");Pair(2,"ENTITIES");
        foreach(var e in drawing.Elements)
        {
            switch(e.Kind)
            {
                case ElementKind.Line:
                    Pair(0,"LINE");Pair(8,e.Layer);Point(e.X,e.Y);Point(e.X2,e.Y2,true);break;
                case ElementKind.Circle:
                    Pair(0,"CIRCLE");Pair(8,e.Layer);Point(e.X,e.Y);Num(40,e.Radius);break;
                case ElementKind.Arc:
                    Pair(0,"ARC");Pair(8,e.Layer);Point(e.X,e.Y);Num(40,e.Radius);
                    var a=e.SweepDegrees>=0?e.StartDegrees:e.StartDegrees+e.SweepDegrees;
                    var b=e.SweepDegrees>=0?e.StartDegrees+e.SweepDegrees:e.StartDegrees;
                    Num(50,Norm(a));Num(51,Norm(b));break;
                default: throw new InvalidDataException("Неподдерживаемый примитив.");
            }
        }
        Pair(0,"ENDSEC");Pair(0,"EOF");
        bool created=false;
        try
        {
            using(var fs = new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created=true;
                using var w = new StreamWriter(fs,new UTF8Encoding(false));
                w.Write(sb.ToString());
            }
            var verify=DxfParser.Read(target);
            var check=DxfContourValidator.Validate(OnlyCut(verify));
            var expectedEngrave=drawing.Elements.Where(e=>e.Layer=="ENGRAVE").ToArray();
            var actualEngrave=verify.Elements.Where(e=>e.Layer=="ENGRAVE").ToArray();
            if(verify.Warnings.Count>0 || actualEngrave.Length != expectedEngrave.Length ||
               Math.Abs(actualEngrave.Sum(Length)-expectedEngrave.Sum(Length))>Math.Max(0.0001,expectedEngrave.Sum(Length)*1e-9))
                throw new InvalidDataException("Проверка контура гравировки после экспорта не пройдена.");
            if(!check.CanExport || check.CuttingPrimitives != report.CuttingPrimitives ||
                check.ClosedContours != report.ClosedContours ||
                Math.Abs(check.CuttingLength-report.CuttingLength)>Math.Max(0.0001,report.CuttingLength*1e-9))
                throw new InvalidDataException("Контроль DXF после записи не пройден.");
        }
        catch {if(created)try{File.Delete(target);}catch{} throw;}
    }
    private static DxfDrawing OnlyCut(DxfDrawing drawing)
    {
        var result=new DxfDrawing();result.Warnings.AddRange(drawing.Warnings);
        result.Elements.AddRange(drawing.Elements.Where(e=>e.Layer=="CUT"));return result;
    }
    private static double Length(DxfElement e)=>e.Kind switch
    {
        ElementKind.Line => Math.Sqrt((e.X2-e.X)*(e.X2-e.X)+(e.Y2-e.Y)*(e.Y2-e.Y)),
        ElementKind.Circle=>2*Math.PI*e.Radius,
        ElementKind.Arc=>e.Radius*Math.Abs(e.SweepDegrees)*Math.PI/180,
        _=>0
    };
    private static double Norm(double d)=>(d%360+360)%360;
}




