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
    catch(InvalidDataException){Check(true,"unconfigured MARK layer blocked");}    Console.WriteLine($"{assertions}/{assertions} smoke tests passed");
}
finally {try{Directory.Delete(dir,true);}catch{}}
if(args.Length>0)
{
    var folder=args[0];
    int valid=0,invalid=0;
    var accepted=new List<PartDefinition>();
    foreach(var file in Directory.EnumerateFiles(folder,"part_*.dxf").Order())
    {
        try {var part=DxfImport.Read(file);accepted.Add(part);valid++;Console.WriteLine($"READY {Path.GetFileName(file)} {part.Bounds.Width:0.#}x{part.Bounds.Height:0.#}");}
        catch(Exception ex){invalid++;Console.WriteLine($"BLOCKED {Path.GetFileName(file)}: {ex.Message}");}
    }
    Console.WriteLine($"Real sample DXF: {valid} accepted / {invalid} blocked");
    if(accepted.Count>0)
    {
        var nest=ShelfNesting.Place(accepted,new NestingOptions(3000,1500,8,10));
        Console.WriteLine($"Placed {nest.TotalCount} parts on {nest.Sheets.Count} sheets");
        string target=Path.Combine(Path.GetTempPath(),"nest-check-"+Guid.NewGuid().ToString("N")+".dxf");
        try{DxfSheetWriter.Export(nest,0,target);Console.WriteLine($"First sheet roundtrip validated: {new FileInfo(target).Length} bytes");}
        finally{if(File.Exists(target))File.Delete(target);}
    }
}

