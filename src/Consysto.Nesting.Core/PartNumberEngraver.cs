using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record PartNumberingOptions(
    bool Enabled = false,
    double MinSideMm = 15.0,
    double TextHeightMm = 7.0,
    double EdgeClearanceMm = 2.0);

public enum PartEngravingState
{
    Disabled = 0,
    Applied = 1,
    SkippedTooSmall = 2,
    SkippedNoSpace = 3
}

public sealed record PlacementEngravingInfo(
    int Number,
    PartEngravingState State,
    double AppliedHeightMm,
    IReadOnlyList<DxfElement> LocalElements);

/// <summary>
/// Generates readable single-stroke vector part numbers on the ENGRAVE layer,
/// placed strictly inside solid metal (avoiding cutouts, cut edges, and existing engravings).
/// Mirrored placements still receive un-mirrored, upright readable numbers.
/// </summary>
public static class PartNumberEngraver
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double MinReadableHeightMm = 3.0;

    public static Dictionary<PartDefinition, int> BuildNumberMap(
        IReadOnlyList<PartDefinition>? sourceParts,
        NestingResult? layout = null)
    {
        var map = new Dictionary<PartDefinition, int>(ReferenceEqualityComparer.Instance);
        int next = 1;
        if (sourceParts != null)
        {
            foreach (var p in sourceParts)
            {
                if (!map.ContainsKey(p))
                    map[p] = next++;
            }
        }
        if (layout != null)
        {
            foreach (var sh in layout.Sheets)
            foreach (var pl in sh.Placements)
            {
                if (!map.ContainsKey(pl.Part))
                    map[pl.Part] = next++;
            }
        }
        return map;
    }

    public static PlacementEngravingInfo BuildLocalLabel(
        PartDefinition part,
        double rotationDegrees,
        bool mirrored,
        int partNumber,
        PartNumberingOptions options)
    {
        if (!options.Enabled)
            return new PlacementEngravingInfo(partNumber, PartEngravingState.Disabled, 0, Array.Empty<DxfElement>());

        double minSide = Math.Min(part.Bounds.Width, part.Bounds.Height);
        if (minSide + 1e-6 < Math.Max(0, options.MinSideMm))
            return new PlacementEngravingInfo(partNumber, PartEngravingState.SkippedTooSmall, 0, Array.Empty<DxfElement>());

        string text = Math.Max(1, partNumber).ToString();
        double normRot = PlacementGeometry.Normalize(rotationDegrees);

        try
        {
            var shape = NestingPolygonGeometry.Build(part, normRot, mirrored);
            var rotCutBounds = PlacementGeometry.RotatedCutBounds(part, normRot, mirrored);

            // Blockers for any pre-existing ENGRAVE elements (e.g., logos like STOVER)
            var blockers = BuildExistingEngraveBlockers(part, normRot, mirrored, rotCutBounds, options.EdgeClearanceMm);

            double[] clearances = options.EdgeClearanceMm > 1.2
                ? new[] { options.EdgeClearanceMm, Math.Max(0.8, options.EdgeClearanceMm * 0.5) }
                : new[] { Math.Max(0.6, options.EdgeClearanceMm) };

            double reqH = Math.Clamp(options.TextHeightMm, MinReadableHeightMm, 40.0);
            var candidateHeights = new List<double> { reqH };
            foreach (double factor in new[] { 0.85, 0.70, 0.55, 0.42 })
            {
                double h = Math.Round(reqH * factor, 1);
                if (h >= MinReadableHeightMm && h < candidateHeights[^1] - 0.15)
                    candidateHeights.Add(h);
            }
            if (candidateHeights[^1] > MinReadableHeightMm + 0.2)
                candidateHeights.Add(MinReadableHeightMm);

            foreach (double clr in clearances)
            {
                var safeMetal = Clipper.InflatePaths(shape.Paths, -clr * Scale, JoinType.Miter, EndType.Polygon);
                if (safeMetal.Count == 0) continue;
                safeMetal = Clipper.SimplifyPaths(safeMetal, 10);
                if (blockers.Count > 0)
                {
                    safeMetal = Clipper.Difference(safeMetal, blockers, FillRule.NonZero);
                    if (safeMetal.Count == 0) continue;
                }

                var candidates = SampleInteriorCandidates(safeMetal);
                if (candidates.Count == 0) continue;

                foreach (double h in candidateHeights)
                {
                    double textW = MeasureStringWidth(text, h);
                    double textH = h;

                    // Try horizontal (0°) and vertical (90°) depending on natural strip alignment
                    var orientations = shape.Bounds.Height > shape.Bounds.Width * 1.45
                        ? new[] { 90.0, 0.0 }
                        : new[] { 0.0, 90.0 };

                    foreach (double orientDeg in orientations)
                    {
                        double bw = orientDeg == 0.0 ? textW : textH;
                        double bh = orientDeg == 0.0 ? textH : textW;
                        double pad = 0.25;

                        (double Cx, double Cy, double SpanScore)? bestSpot = null;
                        foreach (var cand in candidates)
                        {
                            // Quick span prefilter
                            if (orientDeg == 0.0 && cand.SpanX > 0 && cand.SpanX + 0.1 < bw) continue;
                            if (orientDeg != 0.0 && cand.SpanY > 0 && cand.SpanY + 0.1 < bh) continue;

                            if (!FitsInside(safeMetal, cand.X, cand.Y, bw + 2 * pad, bh + 2 * pad))
                                continue;

                            double extra = FitsInside(safeMetal, cand.X, cand.Y, bw + 4.0, bh + 3.0) ? 10.0 : 0.0;
                            double score = extra + (orientDeg == 0.0 ? cand.SpanX - bw : cand.SpanY - bh);
                            if (bestSpot == null || score > bestSpot.Value.SpanScore)
                                bestSpot = (cand.X, cand.Y, score);
                        }

                        if (bestSpot != null)
                        {
                            var glyphs = RenderVectorString(text, bestSpot.Value.Cx, bestSpot.Value.Cy, h, orientDeg);
                            return new PlacementEngravingInfo(partNumber, PartEngravingState.Applied, h, glyphs);
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through cleanly as SkippedNoSpace on degenerate polygons
        }

        return new PlacementEngravingInfo(partNumber, PartEngravingState.SkippedNoSpace, 0, Array.Empty<DxfElement>());
    }

    public static Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), PlacementEngravingInfo> BuildLayoutLabelCache(
        NestingResult layout,
        PartNumberingOptions options,
        IReadOnlyList<PartDefinition>? sourceParts = null)
    {
        var numbers = BuildNumberMap(sourceParts, layout);
        var cache = new Dictionary<(PartDefinition Part, long Angle100, bool Mirrored), PlacementEngravingInfo>(PartTupleComparers.PartLongBool);
        foreach (var sheet in layout.Sheets)
        {
            foreach (var pl in sheet.Placements)
            {
                long a100 = (long)Math.Round(PlacementGeometry.Normalize(pl.RotationDegrees) * 100);
                var key = (pl.Part, a100, pl.Mirrored);
                if (!cache.ContainsKey(key))
                    cache[key] = BuildLocalLabel(pl.Part, pl.RotationDegrees, pl.Mirrored, numbers[pl.Part], options);
            }
        }
        return cache;
    }

    public static IEnumerable<DxfElement> OnSheetElements(
        NestingPlacement placement,
        PlacementEngravingInfo localInfo)
    {
        if (localInfo.State != PartEngravingState.Applied || localInfo.LocalElements.Count == 0)
            yield break;

        double ox = placement.OriginX, oy = placement.OriginY;
        foreach (var e in localInfo.LocalElements)
        {
            yield return e with
            {
                X = e.X + ox,
                Y = e.Y + oy,
                X2 = e.X2 + ox,
                Y2 = e.Y2 + oy
            };
        }
    }

    public static double MeasureStringWidth(string text, double heightMm) =>
        VectorTextRenderer.MeasureStringWidth(text, heightMm);

    private static List<(double X, double Y, double SpanX, double SpanY)> SampleInteriorCandidates(Paths64 safeMetal)
    {
        var rect = Clipper.GetBounds(safeMetal);
        double minX = rect.left / Scale, maxX = rect.right / Scale;
        double minY = rect.top / Scale, maxY = rect.bottom / Scale;
        double w = maxX - minX, h = maxY - minY;
        if (w <= 0.5 || h <= 0.5) return new();

        var raw = new List<(double X, double Y, double SpanX, double SpanY)>();

        const int slices = 11;
        // Horizontal scanlines -> wide pockets for horizontal numbers
        for (int i = 1; i < slices; i++)
        {
            double y = minY + h * i / slices;
            var line = new Paths64
            {
                new Path64 { new((long)((minX - 1) * Scale), (long)(y * Scale)), new((long)((maxX + 1) * Scale), (long)(y * Scale)) }
            };
            var c = new Clipper64();
            c.AddOpenSubject(line);
            c.AddClip(safeMetal);
            var openRes = new Paths64();
            c.Execute(ClipType.Intersection, FillRule.NonZero, new Paths64(), openRes);
            foreach (var seg in openRes)
            {
                if (seg.Count < 2) continue;
                double sx = Math.Min(seg[0].X, seg[^1].X) / Scale;
                double ex = Math.Max(seg[0].X, seg[^1].X) / Scale;
                double spanX = ex - sx;
                if (spanX >= MinReadableHeightMm * 0.4)
                    raw.Add(((sx + ex) * 0.5, y, spanX, 0));
            }
        }

        // Vertical scanlines -> tall pockets for vertical strips
        for (int i = 1; i < slices; i++)
        {
            double x = minX + w * i / slices;
            var line = new Paths64
            {
                new Path64 { new((long)(x * Scale), (long)((minY - 1) * Scale)), new((long)(x * Scale), (long)((maxY + 1) * Scale)) }
            };
            var c = new Clipper64();
            c.AddOpenSubject(line);
            c.AddClip(safeMetal);
            var openRes = new Paths64();
            c.Execute(ClipType.Intersection, FillRule.NonZero, new Paths64(), openRes);
            foreach (var seg in openRes)
            {
                if (seg.Count < 2) continue;
                double sy = Math.Min(seg[0].Y, seg[^1].Y) / Scale;
                double ey = Math.Max(seg[0].Y, seg[^1].Y) / Scale;
                double spanY = ey - sy;
                if (spanY >= MinReadableHeightMm * 0.4)
                    raw.Add((x, (sy + ey) * 0.5, 0, spanY));
            }
        }

        // Compute true exact vertical & horizontal spans at each sampled candidate center so filtering is accurate
        double cxPoly = (minX + maxX) * 0.5, cyPoly = (minY + maxY) * 0.5;
        return raw
            .GroupBy(p => ((int)Math.Round(p.X / 3.0), (int)Math.Round(p.Y / 3.0)))
            .Select(g => g.First())
            .OrderByDescending(p => Math.Max(p.SpanX, p.SpanY))
            .ThenBy(p => (p.X - cxPoly) * (p.X - cxPoly) + (p.Y - cyPoly) * (p.Y - cyPoly))
            .Take(28)
            .ToList();
    }

    private static bool FitsInside(Paths64 safeMetal, double cx, double cy, double boxW, double boxH)
    {
        long x1 = (long)Math.Round((cx - boxW * 0.5) * Scale);
        long y1 = (long)Math.Round((cy - boxH * 0.5) * Scale);
        long x2 = (long)Math.Round((cx + boxW * 0.5) * Scale);
        long y2 = (long)Math.Round((cy + boxH * 0.5) * Scale);

        var rect = new Paths64
        {
            new Path64 { new(x1, y1), new(x2, y1), new(x2, y2), new(x1, y2) }
        };
        var outside = Clipper.Difference(rect, safeMetal, FillRule.NonZero);
        return outside.Count == 0 || Clipper.Area(outside) <= Scale * Scale * 0.01;
    }

    private static Paths64 BuildExistingEngraveBlockers(
        PartDefinition part,
        double normRot,
        bool mirrored,
        Bounds2D rotCutBounds,
        double clearanceMm)
    {
        var blockers = new Paths64();
        double ox = -rotCutBounds.MinX, oy = -rotCutBounds.MinY;
        double pad = Math.Max(0.8, clearanceMm);

        foreach (var rawEl in part.Geometry.Elements.Where(e => e.Layer == "ENGRAVE"))
        {
            var e = PlacementGeometry.Transform(rawEl, normRot, mirrored);
            double minX, minY, maxX, maxY;
            if (e.Kind == ElementKind.Line)
            {
                minX = Math.Min(e.X, e.X2) + ox - pad;
                maxX = Math.Max(e.X, e.X2) + ox + pad;
                minY = Math.Min(e.Y, e.Y2) + oy - pad;
                maxY = Math.Max(e.Y, e.Y2) + oy + pad;
            }
            else if (e.Kind == ElementKind.Circle || e.Kind == ElementKind.Arc)
            {
                minX = e.X - e.Radius + ox - pad;
                maxX = e.X + e.Radius + ox + pad;
                minY = e.Y - e.Radius + oy - pad;
                maxY = e.Y + e.Radius + oy + pad;
            }
            else continue;

            blockers.Add(new Path64
            {
                new((long)Math.Round(minX * Scale), (long)Math.Round(minY * Scale)),
                new((long)Math.Round(maxX * Scale), (long)Math.Round(minY * Scale)),
                new((long)Math.Round(maxX * Scale), (long)Math.Round(maxY * Scale)),
                new((long)Math.Round(minX * Scale), (long)Math.Round(maxY * Scale))
            });
        }
        return blockers.Count > 0 ? Clipper.Union(blockers, FillRule.NonZero) : blockers;
    }

    private static IReadOnlyList<DxfElement> RenderVectorString(
        string text,
        double centerX,
        double centerY,
        double heightMm,
        double angleDeg) =>
        VectorTextRenderer.RenderString(text, centerX, centerY, heightMm, angleDeg, "ENGRAVE");
}
