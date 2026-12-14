namespace Consysto.Nesting.Core;

/// <summary>First safe baseline: bounding-rectangle shelf placement, no rotations.
/// Not an optimized polygon nesting algorithm; arbitrary-shape optimization is upcoming.
/// Rectangle separation guarantees no inter-part intersections for valid enclosed contours.
/// </summary>
public static class ShelfNesting
{
    public static NestingResult Place(IEnumerable<PartDefinition> definitions, NestingOptions options)
    {
        if (!(options.SheetWidthMm > 0 && options.SheetHeightMm > 0 && options.MarginMm >= 0 &&
              options.GapMm >= 0 && double.IsFinite(options.SheetWidthMm) &&
              double.IsFinite(options.SheetHeightMm) && double.IsFinite(options.GapMm) && double.IsFinite(options.MarginMm)))
            throw new ArgumentException("Неверные размеры листа или отступы.");
        if (2*options.MarginMm >= options.SheetWidthMm || 2*options.MarginMm >= options.SheetHeightMm)
            throw new ArgumentException("Отступы больше полезной площади листа.");
        var source = definitions.ToArray();
        long total = source.Sum(p => (long)p.Quantity);
        if (total < 1 || total > 10000 || source.Any(p => p.Quantity <= 0))
            throw new ArgumentException("Количество деталей должно быть от 1 до 10000.");
        var expanded = source.SelectMany(p => Enumerable.Range(0,p.Quantity).Select(i => (p,i)))
            .OrderByDescending(x => x.p.Bounds.Height).ThenByDescending(x => x.p.Bounds.Width).ToArray();
        if(expanded.Length == 0 || expanded.Length > 10000)
            throw new ArgumentException("Количество деталей должно быть от 1 до 10000.");
        var output = new NestingResult { Options = options };
        NestingSheet? sheet = null;
        double x=options.MarginMm,y=options.MarginMm,rowHeight=0;
        foreach(var (p,i) in expanded)
        {
            var w=p.Bounds.Width; var h=p.Bounds.Height;
            if(w > options.SheetWidthMm-2*options.MarginMm+1e-8 || h > options.SheetHeightMm-2*options.MarginMm+1e-8)
                throw new InvalidOperationException($"Деталь {p.Name} ({w:0.###}×{h:0.###} мм) не помещается на лист.");
            if(sheet is null) { sheet = new NestingSheet{Index=output.Sheets.Count};output.Sheets.Add(sheet); }
            if(x+w > options.SheetWidthMm-options.MarginMm+1e-8)
            {x=options.MarginMm;y+=rowHeight+options.GapMm;rowHeight=0;}
            if(y+h > options.SheetHeightMm-options.MarginMm+1e-8)
            {
                sheet = new NestingSheet{Index=output.Sheets.Count};output.Sheets.Add(sheet);
                x=options.MarginMm;y=options.MarginMm;rowHeight=0;
            }
            sheet.Placements.Add(new NestingPlacement(p,i+1,x,y,sheet.Index));
            rowHeight=Math.Max(rowHeight,h);
            x+=w+options.GapMm;
        }
        return output;
    }

    public static NestingResult PlaceByMaterialAndThickness(IEnumerable<PartDefinition> definitions, NestingOptions options)
    {
        var all = definitions.ToArray();
        var groups = all.GroupBy(p => (Mat: p.Material.Trim().ToUpperInvariant(), Thk: Math.Round(p.ThicknessMm, 3))).ToArray();
        if (groups.Length <= 1)
        {
            var single = Place(all, options);
            if (all.Length > 0)
            {
                var rep = all[0];
                foreach (var sh in single.Sheets)
                {
                    sh.ThicknessMm = Math.Round(rep.ThicknessMm, 3);
                    sh.Material = rep.Material;
                }
            }
            return single;
        }

        var combined = new NestingResult { Options = options };
        foreach (var grp in groups.OrderBy(g => g.Key.Thk).ThenBy(g => g.Key.Mat))
        {
            var grpParts = grp.ToArray();
            var grpLayout = Place(grpParts, options);
            var rep = grpParts[0];
            foreach (var sh in grpLayout.Sheets)
            {
                int idx = combined.Sheets.Count;
                var copy = new NestingSheet
                {
                    Index = idx,
                    ThicknessMm = Math.Round(rep.ThicknessMm, 3),
                    Material = rep.Material
                };
                foreach (var pl in sh.Placements)
                    copy.Placements.Add(pl with { SheetIndex = idx });
                combined.Sheets.Add(copy);
            }
        }
        return combined;
    }
}

