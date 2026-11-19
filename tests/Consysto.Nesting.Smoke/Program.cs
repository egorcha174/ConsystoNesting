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
    Console.WriteLine($"{assertions}/{assertions} smoke tests passed");
}
finally {try{Directory.Delete(dir,true);}catch{}}
if(args.Length>0)
{
    var folder=args[0];
    int valid=0,invalid=0;
    var accepted=new List<PartDefinition>();
    if(File.Exists(folder))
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



