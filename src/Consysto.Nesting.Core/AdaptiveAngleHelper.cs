using System.Collections.Concurrent;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

internal sealed record PartAngleProfile(
    double FillRatio,
    bool IsNearRectangular,
    int RotationalSymmetryOrder,
    double[] DominantAlignmentAngles,
    double[] RawEdgeAngles);

/// <summary>
/// Geometry-driven rotation analyzer for Coarse-to-Fine and Any-Angle (1°) nesting:
/// - Strictly respects 90° orthogonality when rotationStep >= 90.
/// - For rotationStep &lt; 90 (45°, 30°, 15°, 1°), detects rotational symmetry (C2/C4),
///   dominant long bevel edges, pairwise edge alignment angles, and progressive fine offsets (±step/2 → ±2° → ±1°).
/// </summary>
internal static class AdaptiveAngleHelper
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private static readonly ConcurrentDictionary<PartDefinition, PartAngleProfile> ProfileCache =
        new(ReferenceEqualityComparer.Instance);

    public static PartAngleProfile AnalyzePart(PartDefinition part) =>
        ProfileCache.GetOrAdd(part, static p => ComputeProfile(p));

    public static double[] GetCoarseAngles(PartDefinition part, int rotationStep)
    {
        var profile = AnalyzePart(part);
        if (rotationStep >= 90)
        {
            return (profile.IsNearRectangular || profile.RotationalSymmetryOrder >= 2)
                ? new[] { 0.0, 90.0 }
                : new[] { 0.0, 90.0, 180.0, 270.0 };
        }

        if (profile.IsNearRectangular)
            return new[] { 0.0, 90.0 };

        double symPeriod = 360.0 / Math.Max(1, profile.RotationalSymmetryOrder);
        int coarseStep = rotationStep < 15 ? 15 : rotationStep;

        var result = new List<double>(16);
        void AddUnique(double a)
        {
            double norm = PlacementGeometry.Normalize(a);
            if (symPeriod < 359.0) norm %= symPeriod;
            norm = Math.Round(norm, 2);
            if (Math.Abs(norm - 360.0) < 0.05) norm = 0;
            if (!result.Any(x => AngleDistance(x, norm) < 0.45))
                result.Add(norm);
        }

        // Priority 1: orthogonal axes
        AddUnique(0.0);
        AddUnique(90.0);
        AddUnique(180.0);
        AddUnique(270.0);

        // Priority 2: dominant oblique bevel edges aligned to X/Y
        foreach (double d in profile.DominantAlignmentAngles)
            AddUnique(d);

        // Priority 3: symmetric 4-quadrant coarse grid steps so 120°..345° are never starved
        int maxAngles = coarseStep <= 15 ? 18 : 16;
        void TryAddGrid(int angleDeg)
        {
            if (result.Count >= maxAngles) return;
            if (angleDeg % coarseStep == 0)
                AddUnique(angleDeg);
        }

        foreach (int deg in new[] { 45, 135, 225, 315 })
            TryAddGrid(deg);
        if (coarseStep <= 15)
        {
            foreach (int deg in new[] { 15, 165, 195, 345, 30, 150, 210, 330, 60, 120, 240, 300, 75, 105, 255, 285 })
                TryAddGrid(deg);
        }
        else if (coarseStep <= 30)
        {
            foreach (int deg in new[] { 30, 150, 210, 330, 60, 120, 240, 300 })
                TryAddGrid(deg);
        }
        for (int a = 0; a < 360; a += coarseStep)
        {
            if (result.Count >= maxAngles && a % 90 != 0) continue;
            AddUnique(a);
        }

        return result.ToArray();
    }

    public static double[] GetCompactCoarseAngles(PartDefinition part, int rotationStep)
    {
        if (rotationStep >= 90)
            return GetCoarseAngles(part, rotationStep);
        var profile = AnalyzePart(part);
        if (profile.IsNearRectangular)
            return new[] { 0.0, 90.0 };
        double symPeriod = 360.0 / Math.Max(1, profile.RotationalSymmetryOrder);
        var result = new List<double>(8);
        void AddUnique(double a)
        {
            double norm = PlacementGeometry.Normalize(a);
            if (symPeriod < 359.0) norm %= symPeriod;
            norm = Math.Round(norm, 2);
            if (Math.Abs(norm - 360.0) < 0.05) norm = 0;
            if (!result.Any(x => AngleDistance(x, norm) < 0.45))
                result.Add(norm);
        }
        AddUnique(0.0);
        AddUnique(90.0);
        AddUnique(180.0);
        AddUnique(270.0);
        foreach (double d in profile.DominantAlignmentAngles.Take(2))
            AddUnique(d);
        if (rotationStep <= 45)
        {
            foreach (int d in new[] { 45, 135, 225, 315 })
                if (result.Count < 8) AddUnique(d);
        }
        return result.ToArray();
    }

    /// <summary>
    /// Full discrete step angles for raster bitmask packing when rotationStep &lt; 90 (e.g. 10°, 15°, 30°, 45°),
    /// deduplicated by rotational symmetry and falling back to 10° raster steps for 1° any-angle mode.
    /// </summary>
    public static double[] GetFullStepAngles(PartDefinition part, int rotationStep)
    {
        if (rotationStep >= 90)
            return GetCoarseAngles(part, rotationStep);
        var profile = AnalyzePart(part);
        if (profile.IsNearRectangular)
            return new[] { 0.0, 90.0 };

        double symPeriod = 360.0 / Math.Max(1, profile.RotationalSymmetryOrder);
        int effectiveStep = Math.Clamp(rotationStep < 10 ? 10 : rotationStep, 10, 45);
        var result = new List<double>(360 / effectiveStep + 6);

        void AddUnique(double a)
        {
            double norm = PlacementGeometry.Normalize(a);
            if (symPeriod < 359.0) norm %= symPeriod;
            norm = Math.Round(norm, 2);
            if (Math.Abs(norm - 360.0) < 0.05) norm = 0;
            if (!result.Any(x => AngleDistance(x, norm) < 0.45))
                result.Add(norm);
        }

        // Priority 1: orthogonal axes + dominant bevel edge alignment angles
        AddUnique(0.0);
        AddUnique(90.0);
        AddUnique(180.0);
        AddUnique(270.0);
        foreach (double d in profile.DominantAlignmentAngles.Take(2))
            AddUnique(d);

        // Priority 2: all discrete steps (e.g. 10, 20, 30... up to 350)
        for (int a = 0; a < 360; a += effectiveStep)
            AddUnique(a);

        return result.ToArray();
    }

    public static double[] GetFineRefinementAngles(PartDefinition part, double centerAngle, int rotationStep)
    {
        if (rotationStep >= 90) return Array.Empty<double>();
        var profile = AnalyzePart(part);
        if (profile.IsNearRectangular) return Array.Empty<double>();

        double symPeriod = 360.0 / Math.Max(1, profile.RotationalSymmetryOrder);
        double[] offsets = rotationStep >= 45
            ? new[] { -15.0, 15.0, -7.0, 7.0, -3.0, 3.0, -1.0, 1.0 }
            : rotationStep >= 30
                ? new[] { -10.0, 10.0, -4.0, 4.0, -2.0, 2.0, -1.0, 1.0 }
                : new[] { -7.0, 7.0, -4.0, 4.0, -2.0, 2.0, -1.0, 1.0 };

        var list = new List<double>(offsets.Length);
        double cNorm = PlacementGeometry.Normalize(centerAngle);
        foreach (double off in offsets)
        {
            double a = PlacementGeometry.Normalize(cNorm + off);
            if (symPeriod < 359.0) a %= symPeriod;
            a = Math.Round(a, 2);
            if (AngleDistance(a, cNorm) < 0.35) continue;
            if (!list.Any(x => AngleDistance(x, a) < 0.35))
                list.Add(a);
        }
        return list.ToArray();
    }

    public static double[] GetRelativeEdgeAlignmentAngles(
        PartDefinition moving,
        NestingPlacement host,
        int rotationStep)
    {
        if (rotationStep >= 90) return Array.Empty<double>();
        var movProf = AnalyzePart(moving);
        if (movProf.IsNearRectangular || movProf.RawEdgeAngles.Length == 0)
            return Array.Empty<double>();

        var hostProf = AnalyzePart(host.Part);
        if (hostProf.RawEdgeAngles.Length == 0)
            return Array.Empty<double>();

        double symPeriod = 360.0 / Math.Max(1, movProf.RotationalSymmetryOrder);
        var res = new List<double>(6);
        foreach (double hEdgeBase in hostProf.RawEdgeAngles.Take(2))
        {
            double worldHostEdge = host.Mirrored
                ? PlacementGeometry.Normalize(-hEdgeBase + host.RotationDegrees)
                : PlacementGeometry.Normalize(hEdgeBase + host.RotationDegrees);

            foreach (double mEdge in movProf.RawEdgeAngles.Take(2))
            {
                foreach (double cand in new[]
                {
                    worldHostEdge - mEdge,
                    worldHostEdge - mEdge + 180.0
                })
                {
                    double a = PlacementGeometry.Normalize(cand);
                    if (symPeriod < 359.0) a %= symPeriod;
                    a = Math.Round(a, 2);
                    if (res.All(x => AngleDistance(x, a) >= 0.8))
                        res.Add(a);
                    if (res.Count >= 4) return res.ToArray();
                }
            }
        }
        return res.ToArray();
    }

    public static bool IsPromisingForFineAngleSearch(PartDefinition part)
    {
        var p = AnalyzePart(part);
        return !p.IsNearRectangular && (p.FillRatio < 0.88 || p.DominantAlignmentAngles.Length > 0);
    }

    private static double AngleDistance(double a, double b)
    {
        double d = Math.Abs(PlacementGeometry.Normalize(a) - PlacementGeometry.Normalize(b));
        return Math.Min(d, 360.0 - d);
    }

    private static PartAngleProfile ComputeProfile(PartDefinition part)
    {
        try
        {
            var sh0 = NestingPolygonGeometry.Build(part, 0, false);
            double bArea = Math.Max(1.0, sh0.Bounds.Width * sh0.Bounds.Height);
            double fillRatio = Math.Clamp(sh0.MaterialAreaMm2 / bArea, 0.0, 1.0);
            bool nearRect = fillRatio >= 0.96;

            int symmetry = 1;
            if (nearRect && Math.Abs(sh0.Bounds.Width - sh0.Bounds.Height) < 0.6)
                symmetry = 4;
            else if (nearRect)
                symmetry = 2;
            else if (sh0.Paths.Count > 0 && sh0.MaterialAreaMm2 > 1.0)
            {
                if (CheckSymmetry(part, sh0, 90.0)) symmetry = 4;
                else if (CheckSymmetry(part, sh0, 180.0)) symmetry = 2;
            }

            // Extract edge orientation histogram from primary outer contour
            var bins = new double[360]; // 0.5° resolution over [0, 180)
            if (sh0.Paths.Count > 0)
            {
                var outer = sh0.Paths.OrderByDescending(p => Math.Abs(Clipper.Area(p))).First();
                for (int i = 0; i < outer.Count; i++)
                {
                    var p1 = outer[i];
                    var p2 = outer[(i + 1) % outer.Count];
                    double dx = (p2.X - p1.X) / Scale;
                    double dy = (p2.Y - p1.Y) / Scale;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 6.0) continue;

                    double deg = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                    deg %= 180.0;
                    if (deg < 0) deg += 180.0;
                    int bin = Math.Clamp((int)Math.Round(deg * 2.0) % 360, 0, 359);
                    bins[bin] += len;
                }
            }

            var topBins = Enumerable.Range(0, 360)
                .Where(b => bins[b] >= 12.0)
                .OrderByDescending(b => bins[b])
                .ToList();

            var rawEdges = new List<double>(4);
            foreach (int b in topBins)
            {
                double deg = b * 0.5;
                if (rawEdges.All(e => Math.Min(Math.Abs(e - deg), 180.0 - Math.Abs(e - deg)) >= 5.0))
                {
                    rawEdges.Add(deg);
                    if (rawEdges.Count >= 4) break;
                }
            }

            double symPeriod = 360.0 / symmetry;
            var domAlign = new List<double>(6);
            foreach (double edgeDeg in rawEdges)
            {
                // Rotate by -edgeDeg or (90 - edgeDeg) to align edge horizontally/vertically
                foreach (double cand in new[] { -edgeDeg, 90.0 - edgeDeg, 180.0 - edgeDeg, 270.0 - edgeDeg })
                {
                    double a = PlacementGeometry.Normalize(cand);
                    if (symPeriod < 359.0) a %= symPeriod;
                    a = Math.Round(a, 2);
                    // Skip near-orthogonal angles (already included in coarse 0/90/180/270)
                    if (a % 90.0 < 3.5 || 90.0 - (a % 90.0) < 3.5) continue;
                    if (domAlign.All(x => AngleDistance(x, a) >= 5.0))
                    {
                        domAlign.Add(a);
                        if (domAlign.Count >= 4) break;
                    }
                }
                if (domAlign.Count >= 4) break;
            }

            return new PartAngleProfile(fillRatio, nearRect, symmetry, domAlign.ToArray(), rawEdges.ToArray());
        }
        catch
        {
            return new PartAngleProfile(1.0, true, 2, Array.Empty<double>(), Array.Empty<double>());
        }
    }

    private static bool CheckSymmetry(PartDefinition part, NestingShape sh0, double angle)
    {
        try
        {
            var shA = NestingPolygonGeometry.Build(part, angle, false);
            if (Math.Abs(shA.Bounds.Width - sh0.Bounds.Width) > 0.8 ||
                Math.Abs(shA.Bounds.Height - sh0.Bounds.Height) > 0.8)
                return false;
            var xor = Clipper.Xor(sh0.Paths, shA.Paths, FillRule.EvenOdd);
            double diffArea = xor.Sum(p => Math.Abs(Clipper.Area(p))) / (Scale * Scale);
            return diffArea <= sh0.MaterialAreaMm2 * 0.008;
        }
        catch
        {
            return false;
        }
    }
}
