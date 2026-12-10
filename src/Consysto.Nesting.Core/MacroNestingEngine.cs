using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public enum PartMorphology
{
    OFrame,
    CChannel,
    LShape,
    Strip,
    Compact
}

public sealed record MorphologyInfo(
    PartMorphology Kind,
    Bounds2D Bounds,
    double FillRatio,
    IReadOnlyList<Bounds2D> Cavities);

/// <summary>
/// Morphological classifier and general macro-column nesting engine.
/// 1. Identifies O-frames (closed windows), C-channels (open mouths), L-shapes (corner notches) and narrow strips.
/// 2. Packs compatible smaller parts inside O-frame windows and C-channel mouths using exact contour checks.
/// 3. Arranges filled clusters and large parts in vertical macro-columns across the sheet(s).
/// 4. Packs narrow strips into vertical stacks and places remaining parts into available gaps.
/// </summary>
public static class MacroNestingEngine
{
    private sealed record ClusterItem(
        PartDefinition Part,
        double RelX,
        double RelY,
        double Angle,
        bool Mirrored);

    private sealed class MacroCluster
    {
        public List<ClusterItem> Items { get; } = new();
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public static MorphologyInfo Classify(PartDefinition part)
    {
        NestingShape shape;
        try { shape = NestingPolygonGeometry.Build(part, 0, false); }
        catch { return new MorphologyInfo(PartMorphology.Compact, part.Bounds, 1.0, Array.Empty<Bounds2D>()); }

        double w = shape.Bounds.Width;
        double h = shape.Bounds.Height;
        double bboxArea = w * h;
        double fillRatio = bboxArea > 0 ? shape.MaterialAreaMm2 / bboxArea : 1.0;
        double scale = NestingPolygonGeometry.Scale;

        var box = new Path64
        {
            new(0, 0),
            new((long)Math.Round(w * scale), 0),
            new((long)Math.Round(w * scale), (long)Math.Round(h * scale)),
            new(0, (long)Math.Round(h * scale))
        };
        var empty = Clipper.Difference(new Paths64 { box }, shape.Paths, FillRule.EvenOdd);
        var cavities = new List<Bounds2D>();
        foreach (var p in empty)
        {
            if (p.Count < 3) continue;
            double area = Math.Abs(Clipper.Area(p)) / (scale * scale);
            if (area < 40 * 40) continue;
            double minX = p.Min(v => v.X) / scale;
            double minY = p.Min(v => v.Y) / scale;
            double maxX = p.Max(v => v.X) / scale;
            double maxY = p.Max(v => v.Y) / scale;
            cavities.Add(new Bounds2D(minX, minY, maxX, maxY));
        }

        if (cavities.Count > 0)
        {
            var main = cavities.OrderByDescending(c => c.Width * c.Height).First();
            bool touchL = main.MinX <= 2.5;
            bool touchR = main.MaxX >= w - 2.5;
            bool touchB = main.MinY <= 2.5;
            bool touchT = main.MaxY >= h - 2.5;
            int touchCount = (touchL ? 1 : 0) + (touchR ? 1 : 0) + (touchB ? 1 : 0) + (touchT ? 1 : 0);

            if (touchCount == 0 && shape.Paths.Count > 1 && fillRatio < 0.72 && main.Width >= 80 && main.Height >= 80)
                return new MorphologyInfo(PartMorphology.OFrame, shape.Bounds, fillRatio, cavities);

            if (touchCount == 1 && fillRatio < 0.78 && main.Width >= 50 && main.Height >= 50)
                return new MorphologyInfo(PartMorphology.CChannel, shape.Bounds, fillRatio, cavities);

            if (touchCount >= 2 && fillRatio < 0.78 && main.Width >= 30 && main.Height >= 30)
                return new MorphologyInfo(PartMorphology.LShape, shape.Bounds, fillRatio, cavities);
        }

        double aspect = Math.Max(w / Math.Max(h, 0.1), h / Math.Max(w, 0.1));
        if (aspect >= 3.8 && fillRatio >= 0.70)
            return new MorphologyInfo(PartMorphology.Strip, shape.Bounds, fillRatio, cavities);

        return new MorphologyInfo(PartMorphology.Compact, shape.Bounds, fillRatio, cavities);
    }

    public static NestingResult? BuildMacroLayout(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        TimeSpan? budget = null,
        CancellationToken cancellationToken = default)
    {
        if (parts.Count == 0) return null;
        var macroSw = System.Diagnostics.Stopwatch.StartNew();
        var effectiveBudget = budget ?? TimeSpan.FromSeconds(1.2);

        var expanded = new List<(PartDefinition Part, int Instance)>();
        foreach (var p in parts)
        {
            for (int i = 1; i <= p.Quantity; i++)
                expanded.Add((p, i));
        }

        var classified = new Dictionary<PartDefinition, MorphologyInfo>(ReferenceEqualityComparer.Instance);
        foreach (var p in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!classified.ContainsKey(p))
                classified[p] = Classify(p);
        }
        var pool = new List<(PartDefinition Part, int Instance, MorphologyInfo Morph)>(
            expanded.Select(e => (e.Part, e.Instance, classified[e.Part])));

        var hosts = pool
            .Where(x => x.Morph.Kind is PartMorphology.OFrame or PartMorphology.CChannel or PartMorphology.LShape)
            .OrderByDescending(x => x.Morph.Cavities.Sum(c => c.Width * c.Height))
            .ToList();

        if (hosts.Count == 0)
            return null;

        foreach (var h in hosts)
            pool.Remove(h);

        // 1. Build macro-clusters by packing smaller parts into host cavities (largest occupants first)
        pool = pool.OrderByDescending(x => x.Morph.Bounds.Width * x.Morph.Bounds.Height).ToList();
        var clusters = new List<MacroCluster>();
        foreach (var host in hosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cluster = macroSw.Elapsed < effectiveBudget
                ? BuildHostCluster(host.Part, host.Morph, pool, options, macroSw, effectiveBudget, cancellationToken)
                : MakeSingletonCluster(host.Part, host.Morph);
            clusters.Add(cluster);
        }

        // 2. Separate remaining parts into strips and others
        var strips = pool
            .Where(x => x.Morph.Kind == PartMorphology.Strip)
            .OrderByDescending(x => Math.Max(x.Morph.Bounds.Width, x.Morph.Bounds.Height))
            .ToList();
        var others = pool
            .Where(x => x.Morph.Kind != PartMorphology.Strip)
            .OrderByDescending(x => x.Morph.Bounds.Width * x.Morph.Bounds.Height)
            .ToList();

        // 3. Place clusters, others, and strips onto sheets using vertical macro-columns
        var result = new NestingResult { Options = options };
        var sheet = new NestingSheet { Index = 0 };
        result.Sheets.Add(sheet);

        double margin = options.MarginMm;
        double gap = options.GapMm;
        double usableW = options.SheetWidthMm - 2 * margin;
        double usableH = options.SheetHeightMm - 2 * margin;

        double colX = margin;
        double colY = margin;
        double colW = 0;

        void NewSheet()
        {
            sheet = new NestingSheet { Index = result.Sheets.Count };
            result.Sheets.Add(sheet);
            colX = margin;
            colY = margin;
            colW = 0;
        }

        void NextColumn(double neededW, double neededH)
        {
            if (colY + neededH <= margin + usableH + 1e-6 && colX + Math.Max(colW, neededW) <= margin + usableW + 1e-6)
                return;

            colX += colW + gap;
            colY = margin;
            colW = 0;

            if (colX + neededW > margin + usableW + 1e-6)
                NewSheet();
        }

        var instanceCounters = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
        int NextInstance(PartDefinition p)
        {
            instanceCounters.TryGetValue(p, out int c);
            c++;
            instanceCounters[p] = c;
            return c;
        }

        // Place macro-clusters
        foreach (var cluster in clusters.OrderByDescending(c => c.Width * c.Height))
        {
            bool rotate90 = cluster.Height > usableH && cluster.Width <= usableH;
            double cw = rotate90 ? cluster.Height : cluster.Width;
            double ch = rotate90 ? cluster.Width : cluster.Height;

            if (cw > usableW || ch > usableH)
                return null;

            NextColumn(cw, ch);

            foreach (var item in cluster.Items)
            {
                double rx = rotate90 ? (cluster.Height - item.RelY) : item.RelX;
                double ry = rotate90 ? item.RelX : item.RelY;
                double angle = (item.Angle + (rotate90 ? 90 : 0)) % 360;

                var candidate = new NestingPlacement(
                    item.Part, NextInstance(item.Part),
                    colX + rx, colY + ry, sheet.Index, angle, item.Mirrored)
                {
                    Id = Guid.NewGuid()
                };

                // Adjust if rotated90 shifted origin outside cluster box
                var b = PlacementGeometry.PlacedCutBounds(candidate);
                if (b.MinX < colX - 1e-6 || b.MinY < colY - 1e-6)
                {
                    candidate = candidate with
                    {
                        OriginX = candidate.OriginX + Math.Max(0, colX - b.MinX),
                        OriginY = candidate.OriginY + Math.Max(0, colY - b.MinY)
                    };
                }

                sheet.Placements.Add(candidate);
            }

            colY += ch + gap;
            colW = Math.Max(colW, cw);
        }

        // Place remaining non-strip parts
        foreach (var item in others)
        {
            double w0 = item.Morph.Bounds.Width;
            double h0 = item.Morph.Bounds.Height;
            bool rot90 = h0 > usableH && w0 <= usableH;
            double pw = rot90 ? h0 : w0;
            double ph = rot90 ? w0 : h0;
            if (pw > usableW || ph > usableH)
                return null;

            NextColumn(pw, ph);
            var candidate = new NestingPlacement(
                item.Part, NextInstance(item.Part),
                colX, colY, sheet.Index, rot90 ? 90 : 0, false)
            {
                Id = Guid.NewGuid()
            };
            sheet.Placements.Add(candidate);
            colY += ph + gap;
            colW = Math.Max(colW, pw);
        }

        // Place strips vertically (standing up) in columns
        foreach (var s in strips)
        {
            double w0 = s.Morph.Bounds.Width;
            double h0 = s.Morph.Bounds.Height;
            // Orient vertically: shorter side is width, longer side is height
            bool rot90 = w0 > h0;
            double sw = rot90 ? h0 : w0;
            double sh = rot90 ? w0 : h0;
            if (sw > usableW || sh > usableH)
            {
                rot90 = !rot90;
                sw = rot90 ? h0 : w0;
                sh = rot90 ? w0 : h0;
                if (sw > usableW || sh > usableH)
                    return null;
            }

            NextColumn(sw, sh);
            var candidate = new NestingPlacement(
                s.Part, NextInstance(s.Part),
                colX, colY, sheet.Index, rot90 ? 90 : 0, false)
            {
                Id = Guid.NewGuid()
            };
            sheet.Placements.Add(candidate);
            colY += sh + gap;
            colW = Math.Max(colW, sw);
        }

        if (!LayoutSafety.ValidateAll(result, out _))
            return null;

        return result;
    }

    private static MacroCluster MakeSingletonCluster(PartDefinition host, MorphologyInfo hostMorph)
    {
        var cluster = new MacroCluster
        {
            Width = hostMorph.Bounds.Width,
            Height = hostMorph.Bounds.Height
        };
        cluster.Items.Add(new ClusterItem(host, 0, 0, 0, false));
        return cluster;
    }

    private static MacroCluster BuildHostCluster(
        PartDefinition host,
        MorphologyInfo hostMorph,
        List<(PartDefinition Part, int Instance, MorphologyInfo Morph)> pool,
        NestingOptions options,
        System.Diagnostics.Stopwatch sw,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var cluster = new MacroCluster
        {
            Width = hostMorph.Bounds.Width,
            Height = hostMorph.Bounds.Height
        };

        var virtualOptions = new NestingOptions(
            Math.Max(options.SheetWidthMm, hostMorph.Bounds.Width + 200),
            Math.Max(options.SheetHeightMm, hostMorph.Bounds.Height + 200),
            options.GapMm,
            0);

        var hostPlacement = new NestingPlacement(host, 1, 0, 0, 0, 0, false);
        var placedInCluster = new List<NestingPlacement> { hostPlacement };
        cluster.Items.Add(new ClusterItem(host, 0, 0, 0, false));

        double gapSep = options.GapMm + 0.25;
        double hostW = hostMorph.Bounds.Width;
        double hostH = hostMorph.Bounds.Height;
        var hostProxy = NestingPolygonGeometry.BuildNfpProxy(host, 0, false, maxVerts: 96, outwardGuardMm: 0.22, minHoleAreaMm2: 150.0);
        var hostInflated = Clipper.InflatePaths(hostProxy, gapSep * NestingPolygonGeometry.Scale, JoinType.Miter, EndType.Polygon);

        foreach (var cavity in hostMorph.Cavities.OrderByDescending(c => c.Width * c.Height))
        {
            if (sw.Elapsed >= budget) break;
            double cW = cavity.Width;
            double cH = cavity.Height;
            if (cW < 30 || cH < 30) continue;

            bool openL = cavity.MinX <= 2.5;
            bool openR = cavity.MaxX >= hostW - 2.5;
            bool openB = cavity.MinY <= 2.5;
            bool openT = cavity.MaxY >= hostH - 2.5;

            // Try fitting remaining parts from pool into this cavity (largest that fit first)
            for (int i = 0; i < pool.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budget) break;
                var candidatePart = pool[i];
                if (candidatePart.Morph.Kind == PartMorphology.OFrame)
                    continue;

                double pw0 = candidatePart.Morph.Bounds.Width;
                double ph0 = candidatePart.Morph.Bounds.Height;
                double minDim = Math.Min(pw0, ph0);
                double maxDim = Math.Max(pw0, ph0);
                double cavMax = Math.Max(cW + (openL || openR ? pw0 * 0.35 : 0), cH + (openB || openT ? ph0 * 0.35 : 0));
                if (minDim + options.GapMm > Math.Max(cW, cH) && !openL && !openR && !openB && !openT)
                    continue;

                bool placed = false;
                foreach (double angle in new[] { 0.0, 90.0, 180.0, 270.0 })
                {
                    if (placed) break;
                    double pw = (angle == 90 || angle == 270) ? ph0 : pw0;
                    double ph = (angle == 90 || angle == 270) ? pw0 : ph0;

                    double minX = openL ? cavity.MinX - pw * 0.35 : cavity.MinX + gapSep;
                    double maxX = openR ? cavity.MaxX - pw * 0.65 : cavity.MaxX - pw - gapSep;
                    double minY = openB ? cavity.MinY - ph * 0.35 : cavity.MinY + gapSep;
                    double maxY = openT ? cavity.MaxY - ph * 0.65 : cavity.MaxY - ph - gapSep;

                    if (minX > maxX + 1e-6 || minY > maxY + 1e-6)
                        continue;

                    var xs = new SortedSet<double> { minX, maxX, (minX + maxX) * 0.5 };
                    var ys = new SortedSet<double> { minY, maxY, (minY + maxY) * 0.5 };
                    // Contact coordinates against already-placed occupants in this cluster
                    for (int k = 1; k < placedInCluster.Count; k++)
                    {
                        var b = PlacementGeometry.PlacedCutBounds(placedInCluster[k]);
                        if (b.MaxX + gapSep >= minX && b.MaxX + gapSep <= maxX) xs.Add(b.MaxX + gapSep);
                        if (b.MinX - pw - gapSep >= minX && b.MinX - pw - gapSep <= maxX) xs.Add(b.MinX - pw - gapSep);
                        if (b.MinX >= minX && b.MinX <= maxX) xs.Add(b.MinX);
                        if (b.MaxY + gapSep >= minY && b.MaxY + gapSep <= maxY) ys.Add(b.MaxY + gapSep);
                        if (b.MinY - ph - gapSep >= minY && b.MinY - ph - gapSep <= maxY) ys.Add(b.MinY - ph - gapSep);
                        if (b.MinY >= minY && b.MinY <= maxY) ys.Add(b.MinY);
                    }
                    // Coarse grid fallback inside cavity (at most 5 steps per axis)
                    for (int s = 1; s <= 4; s++)
                    {
                        xs.Add(minX + (maxX - minX) * s / 5.0);
                        ys.Add(minY + (maxY - minY) * s / 5.0);
                    }

                    Paths64 candProxy;
                    try { candProxy = NestingPolygonGeometry.BuildNfpProxy(candidatePart.Part, angle, false, maxVerts: 96, outwardGuardMm: 0.22, minHoleAreaMm2: 150.0); }
                    catch { continue; }

                    foreach (double x in xs)
                    {
                        if (placed || sw.Elapsed >= budget) break;
                        foreach (double y in ys)
                        {
                            if (sw.Elapsed >= budget) break;
                            // Quick AABB check against compact/strip occupants
                            bool bbOverlap = false;
                            if (candidatePart.Morph.Kind is PartMorphology.Compact or PartMorphology.Strip)
                            {
                                for (int k = 1; k < placedInCluster.Count; k++)
                                {
                                    var ob = PlacementGeometry.PlacedCutBounds(placedInCluster[k]);
                                    if (x < ob.MaxX + options.GapMm - 0.1 && x + pw + options.GapMm - 0.1 > ob.MinX &&
                                        y < ob.MaxY + options.GapMm - 0.1 && y + ph + options.GapMm - 0.1 > ob.MinY)
                                    {
                                        bbOverlap = true;
                                        break;
                                    }
                                }
                            }
                            if (bbOverlap) continue;

                            var translated = Translate(candProxy, x, y);
                            if (Clipper.Intersect(translated, hostInflated, FillRule.NonZero).Count > 0)
                                continue;

                            var cand = new NestingPlacement(candidatePart.Part, 1, x, y, 0, angle, false);
                            if (ContourPocketRefiner.CanPlace(cand, placedInCluster, -1, virtualOptions, 0))
                            {
                                placedInCluster.Add(cand);
                                cluster.Items.Add(new ClusterItem(candidatePart.Part, x, y, angle, false));
                                pool.RemoveAt(i);
                                i--;
                                placed = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        // Normalize cluster bounds if any occupant protruded past (0,0) or (hostW, hostH)
        double minCx = placedInCluster.Min(p => PlacementGeometry.PlacedCutBounds(p).MinX);
        double minCy = placedInCluster.Min(p => PlacementGeometry.PlacedCutBounds(p).MinY);
        double maxCx = placedInCluster.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
        double maxCy = placedInCluster.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);
        if (minCx < 0 || minCy < 0)
        {
            for (int i = 0; i < cluster.Items.Count; i++)
            {
                var it = cluster.Items[i];
                cluster.Items[i] = it with { RelX = it.RelX - minCx, RelY = it.RelY - minCy };
            }
        }
        cluster.Width = maxCx - minCx;
        cluster.Height = maxCy - minCy;

        return cluster;
    }

    private static Paths64 Translate(Paths64 paths, double dx, double dy)
    {
        double scale = NestingPolygonGeometry.Scale;
        long x = checked((long)Math.Round(dx * scale));
        long y = checked((long)Math.Round(dy * scale));
        var result = new Paths64(paths.Count);
        foreach (var path in paths)
        {
            var target = new Path64(path.Count);
            foreach (var p in path)
                target.Add(new Point64(p.X + x, p.Y + y));
            result.Add(target);
        }
        return result;
    }
}
