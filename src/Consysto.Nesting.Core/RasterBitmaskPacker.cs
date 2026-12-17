using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// High-speed 64-bit raster bitmask nesting engine with exact polygon neighbor verification
/// and sub-cell contact slide-in. Holes remain zeroed in the sheet bitmask so smaller parts
/// naturally nest inside cutouts during normal placement without a separate pocket pass.
/// </summary>
public static class RasterBitmaskPacker
{
    private const double Scale = NestingPolygonGeometry.Scale;
    private const double PolygonGuardMm = 0.16;

    internal enum ScanPolicy
    {
        LeftBottom = 0,
        BottomLeft = 1,
        CompactEnvelope = 2,
        CompactSum = 3
    }

    private sealed class PartMask
    {
        public required int WidthCells { get; init; }
        public required int HeightCells { get; init; }
        public required int OffsetGx { get; init; }
        public required int OffsetGy { get; init; }
        public required int Stride { get; init; }
        public required ulong[] Bits { get; init; }
        public required RowEntry[] NonEmptyRows { get; init; }
        public required int MaxRowPopCount { get; init; }
    }

    private readonly record struct RowEntry(int RowOffset, int PopCount, int FirstWord, int LastWord);

    private sealed class PartRasterEntry
    {
        public required PartMask MovingMask { get; init; }
        public required PartMask StampMask { get; init; }
        public required Paths64 MovingProxy { get; init; }
        public required Paths64 BufferedProxy { get; init; }
        public required Bounds2D Bounds { get; init; }
        /// <summary>Positive when material spine is toward bottom-left and open pocket faces +X/+Y into the sheet.</summary>
        public double OpenPocketScore { get; init; }
    }

    private sealed class PlacedVector
    {
        public required NestingPlacement Placement { get; init; }
        public required Bounds2D Bounds { get; init; }
        public required Paths64 BufferedWorld { get; init; }
    }

    private sealed class SheetGrid
    {
        public readonly int GridW;
        public readonly int GridH;
        public readonly int Stride;
        public readonly ulong[] Bits;
        public readonly int[] RowFreeCount;
        public int MaxUsedGx = -1;
        public int MaxUsedGy = -1;

        public SheetGrid(int gridW, int gridH)
        {
            GridW = gridW;
            GridH = gridH;
            Stride = (gridW + 63) >> 6;
            Bits = new ulong[gridH * Stride];
            RowFreeCount = new int[gridH];
            Array.Fill(RowFreeCount, gridW);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Collides(PartMask part, int gx, int gy)
        {
            int w0 = gx >> 6;
            int shift = gx & 63;
            var rows = part.NonEmptyRows;
            var pBits = part.Bits;
            int pStride = part.Stride;
            var sBits = Bits;
            int sStride = Stride;

            if (shift == 0)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    var re = rows[i];
                    int sy = gy + re.RowOffset;
                    if (RowFreeCount[sy] < re.PopCount) return true;
                    int sBase = sy * sStride + w0;
                    int pBase = re.RowOffset * pStride;
                    for (int w = re.FirstWord; w <= re.LastWord; w++)
                    {
                        if ((sBits[sBase + w] & pBits[pBase + w]) != 0UL)
                            return true;
                    }
                }
                return false;
            }

            int invShift = 64 - shift;
            for (int i = 0; i < rows.Length; i++)
            {
                var re = rows[i];
                int sy = gy + re.RowOffset;
                if (RowFreeCount[sy] < re.PopCount) return true;
                int sBase = sy * sStride + w0;
                int pBase = re.RowOffset * pStride;
                int lastW = re.LastWord;
                for (int w = re.FirstWord; w <= lastW; w++)
                {
                    ulong pw = pBits[pBase + w];
                    ulong lo = pw << shift;
                    if ((sBits[sBase + w] & lo) != 0UL)
                        return true;
                    ulong hi = pw >> invShift;
                    if (hi != 0UL && w0 + w + 1 < sStride && (sBits[sBase + w + 1] & hi) != 0UL)
                        return true;
                }
            }
            return false;
        }

        public void Stamp(PartMask stamp, int gx, int gy)
        {
            int shift = gx & 63;
            int invShift = 64 - shift;
            int wBase = gx >> 6;
            int sStride = Stride;
            int pStride = stamp.Stride;
            var sBits = Bits;
            var pBits = stamp.Bits;

            for (int r = 0; r < stamp.HeightCells; r++)
            {
                int sy = gy + r;
                if ((uint)sy >= (uint)GridH) continue;
                int sRowBase = sy * sStride;
                int pRowBase = r * pStride;
                int newlySet = 0;

                for (int w = 0; w < pStride; w++)
                {
                    ulong pw = pBits[pRowBase + w];
                    if (pw == 0UL) continue;

                    if (shift == 0)
                    {
                        int sw = wBase + w;
                        if ((uint)sw < (uint)sStride)
                        {
                            if (sw == sStride - 1)
                            {
                                int rem = GridW & 63;
                                if (rem != 0) pw &= (1UL << rem) - 1UL;
                            }
                            ulong prev = sBits[sRowBase + sw];
                            ulong add = pw & ~prev;
                            if (add != 0UL)
                            {
                                sBits[sRowBase + sw] = prev | add;
                                newlySet += BitOperations.PopCount(add);
                                int highBit = 63 - BitOperations.LeadingZeroCount(add);
                                int maxBitGx = (sw << 6) + highBit;
                                if (maxBitGx > MaxUsedGx) MaxUsedGx = maxBitGx;
                                if (sy > MaxUsedGy) MaxUsedGy = sy;
                            }
                        }
                    }
                    else
                    {
                        int sw0 = wBase + w;
                        if ((uint)sw0 < (uint)sStride)
                        {
                            ulong lo = pw << shift;
                            if (sw0 == sStride - 1)
                            {
                                int rem = GridW & 63;
                                if (rem != 0) lo &= (1UL << rem) - 1UL;
                            }
                            ulong prev0 = sBits[sRowBase + sw0];
                            ulong add0 = lo & ~prev0;
                            if (add0 != 0UL)
                            {
                                sBits[sRowBase + sw0] = prev0 | add0;
                                newlySet += BitOperations.PopCount(add0);
                                int highBit = 63 - BitOperations.LeadingZeroCount(add0);
                                int maxBitGx = (sw0 << 6) + highBit;
                                if (maxBitGx > MaxUsedGx) MaxUsedGx = maxBitGx;
                                if (sy > MaxUsedGy) MaxUsedGy = sy;
                            }
                        }
                        int sw1 = wBase + w + 1;
                        if ((uint)sw1 < (uint)sStride)
                        {
                            ulong hi = pw >> invShift;
                            if (hi != 0UL)
                            {
                                if (sw1 == sStride - 1)
                                {
                                    int rem = GridW & 63;
                                    if (rem != 0) hi &= (1UL << rem) - 1UL;
                                }
                                ulong prev1 = sBits[sRowBase + sw1];
                                ulong add1 = hi & ~prev1;
                                if (add1 != 0UL)
                                {
                                    sBits[sRowBase + sw1] = prev1 | add1;
                                    newlySet += BitOperations.PopCount(add1);
                                    int highBit = 63 - BitOperations.LeadingZeroCount(add1);
                                    int maxBitGx = (sw1 << 6) + highBit;
                                    if (maxBitGx > MaxUsedGx) MaxUsedGx = maxBitGx;
                                    if (sy > MaxUsedGy) MaxUsedGy = sy;
                                }
                            }
                        }
                    }
                }
                if (newlySet > 0)
                    RowFreeCount[sy] = Math.Max(0, RowFreeCount[sy] - newlySet);
            }
        }
    }

    private sealed class RasterCache
    {
        public readonly double CellMm;
        public readonly double GapMm;
        private readonly ConcurrentDictionary<(PartDefinition Part, long Angle10000, bool Mirrored), PartRasterEntry> _entries = new(PartTupleComparers.PartLongBool);
        private readonly ConcurrentDictionary<PartDefinition, double> _fillRatios = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<PartDefinition, double> _cavityAreas = new(ReferenceEqualityComparer.Instance);
        private readonly ConcurrentDictionary<PartDefinition, double> _materialAreas = new(ReferenceEqualityComparer.Instance);

        public RasterCache(double cellMm, double gapMm)
        {
            CellMm = cellMm;
            GapMm = gapMm;
        }

        public double GetMaterialArea(PartDefinition part) =>
            _materialAreas.GetOrAdd(part, static p => NestingPolygonGeometry.Build(p, 0.0, false).MaterialAreaMm2);

        public double GetFillRatio(PartDefinition part) =>
            _fillRatios.GetOrAdd(part, static p =>
            {
                var sh = NestingPolygonGeometry.Build(p, 0.0, false);
                double bb = sh.Bounds.Width * sh.Bounds.Height;
                return bb > 1e-6 ? sh.MaterialAreaMm2 / bb : 1.0;
            });

        public double GetCavityBonusArea(PartDefinition part) =>
            _cavityAreas.GetOrAdd(part, static p =>
            {
                var sh = NestingPolygonGeometry.Build(p, 0.0, false);
                return sh.MaterialAreaMm2 + Math.Max(0, sh.Bounds.Width * sh.Bounds.Height - sh.MaterialAreaMm2) * 0.9;
            });

        public PartRasterEntry Get(PartDefinition part, double angle, bool mirrored)
        {
            double norm = PlacementGeometry.Normalize(angle);
            long keyAngle = (long)Math.Round(norm * 10000);
            return _entries.GetOrAdd((part, keyAngle, mirrored), k => BuildEntry(k.Part, norm, k.Mirrored, CellMm, GapMm));
        }

        private static PartRasterEntry BuildEntry(PartDefinition part, double angle, bool mirrored, double cellMm, double gapMm)
        {
            var bounds = PlacementGeometry.RotatedCutBounds(part, angle, mirrored);
            var movingProxy = NestingPolygonGeometry.BuildNfpProxy(
                part, angle, mirrored, maxVerts: 96, outwardGuardMm: 0.22, minHoleAreaMm2: 150.0);
            var bufferedProxy = Clipper.InflatePaths(
                movingProxy, (gapMm + PolygonGuardMm) * Scale, JoinType.Miter, EndType.Polygon);

            // Raster mask uses tighter fidelity (0.05mm guard, preserves holes >= 64 mm2)
            var rasterPoly = NestingPolygonGeometry.BuildNfpProxy(
                part, angle, mirrored, maxVerts: 120, outwardGuardMm: 0.05, minHoleAreaMm2: 64.0);
            var movingMask = Rasterize(rasterPoly, cellMm, 0, 0, bounds.Width, bounds.Height, edgeSupercover: true);

            double stampInflate = gapMm;
            var stampPoly = stampInflate > 0.05
                ? Clipper.InflatePaths(rasterPoly, stampInflate * Scale, JoinType.Miter, EndType.Polygon)
                : rasterPoly;
            if (stampPoly.Count == 0) stampPoly = rasterPoly;

            double sMinX = double.PositiveInfinity, sMinY = double.PositiveInfinity;
            double sMaxX = double.NegativeInfinity, sMaxY = double.NegativeInfinity;
            foreach (var p in stampPoly)
            foreach (var pt in p)
            {
                double x = pt.X / Scale, y = pt.Y / Scale;
                if (x < sMinX) sMinX = x;
                if (y < sMinY) sMinY = y;
                if (x > sMaxX) sMaxX = x;
                if (y > sMaxY) sMaxY = y;
            }
            if (!double.IsFinite(sMinX)) { sMinX = 0; sMinY = 0; sMaxX = bounds.Width; sMaxY = bounds.Height; }
            var stampMask = Rasterize(stampPoly, cellMm, sMinX, sMinY, sMaxX, sMaxY, edgeSupercover: stampInflate < cellMm);

            double sumX = 0, sumY = 0;
            int mass = 0;
            for (int r = 0; r < movingMask.HeightCells; r++)
            {
                int rb = r * movingMask.Stride;
                for (int w = 0; w < movingMask.Stride; w++)
                {
                    ulong val = movingMask.Bits[rb + w];
                    while (val != 0UL)
                    {
                        int bit = BitOperations.TrailingZeroCount(val);
                        sumX += (w << 6) + bit + 0.5;
                        sumY += r + 0.5;
                        mass++;
                        val &= val - 1UL;
                    }
                }
            }
            double fill = mass / Math.Max(1.0, (double)movingMask.WidthCells * movingMask.HeightCells);
            double openPocketScore = 0.0;
            if (fill < 0.85 && mass > 0)
            {
                double relCx = (sumX / mass) / Math.Max(1.0, movingMask.WidthCells);
                double relCy = (sumY / mass) / Math.Max(1.0, movingMask.HeightCells);
                openPocketScore = (0.5 - relCx) + (0.5 - relCy);
            }

            return new PartRasterEntry
            {
                MovingMask = movingMask,
                StampMask = stampMask,
                MovingProxy = movingProxy,
                BufferedProxy = bufferedProxy,
                Bounds = bounds,
                OpenPocketScore = openPocketScore
            };
        }

        private static PartMask Rasterize(Paths64 paths, double cellMm, double minX, double minY, double maxX, double maxY, bool edgeSupercover)
        {
            int offGx = (int)Math.Floor(minX / cellMm);
            int offGy = (int)Math.Floor(minY / cellMm);
            int widthCells = Math.Max(1, (int)Math.Ceiling(maxX / cellMm) - offGx);
            int heightCells = Math.Max(1, (int)Math.Ceiling(maxY / cellMm) - offGy);
            int stride = (widthCells + 63) >> 6;
            var bits = new ulong[heightCells * stride];

            void SetCell(int cx, int cy)
            {
                if ((uint)cx >= (uint)widthCells || (uint)cy >= (uint)heightCells) return;
                bits[cy * stride + (cx >> 6)] |= 1UL << (cx & 63);
            }

            // Convert polygon edges once for fast scanline + edge supercover
            var polyList = new List<(double X, double Y)[]>(paths.Count);
            foreach (var p in paths)
            {
                if (p.Count < 3) continue;
                var arr = new (double, double)[p.Count];
                for (int i = 0; i < p.Count; i++)
                    arr[i] = (p[i].X / Scale, p[i].Y / Scale);
                polyList.Add(arr);
            }

            var xs = new List<double>(32);
            for (int r = 0; r < heightCells; r++)
            {
                double y = (offGy + r + 0.5) * cellMm;
                xs.Clear();
                for (int pi = 0; pi < polyList.Count; pi++)
                {
                    var pts = polyList[pi];
                    int n = pts.Length;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                    {
                        double y0 = pts[j].Y, y1 = pts[i].Y;
                        if ((y0 <= y && y1 > y) || (y1 <= y && y0 > y))
                        {
                            double x0 = pts[j].X, x1 = pts[i].X;
                            xs.Add(x0 + (y - y0) * (x1 - x0) / (y1 - y0));
                        }
                    }
                }
                if (xs.Count < 2) continue;
                xs.Sort();
                int rowBase = r * stride;
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    int c0 = Math.Clamp((int)Math.Floor(xs[k] / cellMm) - offGx, 0, widthCells - 1);
                    int c1 = Math.Clamp((int)Math.Floor(xs[k + 1] / cellMm) - offGx, 0, widthCells - 1);
                    for (int cx = c0; cx <= c1; cx++)
                        bits[rowBase + (cx >> 6)] |= 1UL << (cx & 63);
                }
            }

            // Edge supercover ensures thin ribs (< cellMm) are never dropped between scanlines
            if (edgeSupercover)
            {
                double stepMm = cellMm * 0.45;
                for (int pi = 0; pi < polyList.Count; pi++)
                {
                    var pts = polyList[pi];
                    int n = pts.Length;
                    for (int i = 0, j = n - 1; i < n; j = i++)
                    {
                        double x0 = pts[j].X, y0 = pts[j].Y;
                        double x1 = pts[i].X, y1 = pts[i].Y;
                        double dx = x1 - x0, dy = y1 - y0;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        int steps = Math.Max(1, (int)Math.Ceiling(dist / stepMm));
                        for (int s = 0; s <= steps; s++)
                        {
                            double t = (double)s / steps;
                            int cx = (int)Math.Floor((x0 + (x1 - x0) * t) / cellMm) - offGx;
                            int cy = (int)Math.Floor((y0 + (y1 - y0) * t) / cellMm) - offGy;
                            SetCell(cx, cy);
                        }
                    }
                }
            }

            var nonEmpty = new List<RowEntry>(heightCells);
            int maxPop = 0;
            for (int r = 0; r < heightCells; r++)
            {
                int rowBase = r * stride;
                int pop = 0, firstW = -1, lastW = -1;
                for (int w = 0; w < stride; w++)
                {
                    ulong val = bits[rowBase + w];
                    if (val != 0UL)
                    {
                        if (firstW < 0) firstW = w;
                        lastW = w;
                        pop += BitOperations.PopCount(val);
                    }
                }
                if (pop > 0)
                {
                    nonEmpty.Add(new RowEntry(r, pop, firstW, lastW));
                    if (pop > maxPop) maxPop = pop;
                }
            }
            // Test densest rows first so collisions fail on the very first 1-2 word checks
            nonEmpty.Sort((a, b) => b.PopCount.CompareTo(a.PopCount));

            return new PartMask
            {
                WidthCells = widthCells,
                HeightCells = heightCells,
                OffsetGx = offGx,
                OffsetGy = offGy,
                Stride = stride,
                Bits = bits,
                NonEmptyRows = nonEmpty.ToArray(),
                MaxRowPopCount = maxPop
            };
        }
    }

    private readonly record struct InstanceItem(PartDefinition Part, int InstanceIndex);

    /// <summary>
    /// Runs a parallel multi-start raster bitmask packing across diverse part orderings and
    /// monotonic placement policies, verifying every placed part against exact neighbor geometry
    /// and validating winning candidate(s) with LayoutSafety.ValidateAll.
    /// </summary>
    public static (NestingResult? Layout, int TrialsRun) PackMultiStart(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        int maxTrials = 24,
        double? cellMmOverride = null,
        int? maxDopOverride = null)
    {
        if (parts.Count == 0 || budget <= TimeSpan.Zero) return (null, 0);
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        if (usableW <= 0 || usableH <= 0) return (null, 0);

        var sw = Stopwatch.StartNew();
        double cellMm = cellMmOverride ?? Math.Clamp(Math.Max(usableW, usableH) / 750.0, 1.0, 3.5);
        int gridW = Math.Max(1, (int)Math.Floor(usableW / cellMm));
        int gridH = Math.Max(1, (int)Math.Floor(usableH / cellMm));
        var cache = new RasterCache(cellMm, options.GapMm);

        var instances = parts.SelectMany(p => Enumerable.Range(1, p.Quantity).Select(i => new InstanceItem(p, i))).ToArray();
        if (instances.Length == 0) return (null, 0);

        bool useFullStepAngles = rotationStepDegrees < 90 && instances.Length <= 24;
        // Precompute allowed orientations per distinct PartDefinition (strictly respecting AGENTS.md)
        var orientationsByPart = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);
        foreach (var part in parts)
        {
            if (orientationsByPart.ContainsKey(part)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var profile = AdaptiveAngleHelper.AnalyzePart(part);
            double[] angs = rotationStepDegrees >= 90
                ? AdaptiveAngleHelper.GetCoarseAngles(part, rotationStepDegrees)
                : (useFullStepAngles
                    ? AdaptiveAngleHelper.GetFullStepAngles(part, rotationStepDegrees)
                    : AdaptiveAngleHelper.GetCompactCoarseAngles(part, rotationStepDegrees));
            bool allowMirror = part.AllowAutoMirror && !profile.IsNearRectangular;
            var list = new List<(double, bool)>(angs.Length * (allowMirror ? 2 : 1));
            foreach (double a in angs)
            {
                list.Add((a, false));
                if (allowMirror) list.Add((a, true));
            }
            orientationsByPart[part] = list.ToArray();
        }

        // Pre-warm raster masks in parallel across unique (part, angle, mirrored) configs
        var uniqueOris = new List<(PartDefinition Part, double Angle, bool Mirrored)>();
        foreach (var kv in orientationsByPart)
            foreach (var (ang, mir) in kv.Value)
                uniqueOris.Add((kv.Key, ang, mir));
        if (uniqueOris.Count > 1)
        {
            Parallel.ForEach(uniqueOris, new ParallelOptions { CancellationToken = cancellationToken }, u =>
            {
                if (sw.Elapsed < budget) cache.Get(u.Part, u.Angle, u.Mirrored);
            });
        }

        // Build diverse trial plans: (ordering, policy)
        var trials = BuildTrialPlans(instances, cache, maxTrials);
        var results = new NestingResult?[trials.Count];
        var scores = new double[trials.Count];
        Array.Fill(scores, double.PositiveInfinity);
        int trialsRun = 0;

        int defaultDop = Math.Clamp(Math.Max(1, Environment.ProcessorCount - 2), 1, Math.Min(26, trials.Count));
        int dop = maxDopOverride.HasValue ? Math.Clamp(maxDopOverride.Value, 1, Math.Max(1, trials.Count)) : defaultDop;
        Parallel.For(0, trials.Count, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = dop }, idx =>
        {
            if (sw.Elapsed >= budget && Volatile.Read(ref trialsRun) > 0) return;
            var (seq, policy, angleOffset) = trials[idx];
            var res = PackSingle(seq, policy, angleOffset, options, cellMm, gridW, gridH, cache, orientationsByPart, rotationStepDegrees < 90, idx % 4 != 3, sw, budget, cancellationToken);
            Interlocked.Increment(ref trialsRun);
            if (res != null && LayoutSafety.ValidateAll(res, out _))
            {
                results[idx] = res;
                scores[idx] = NestingQuality.Measure(res).Objective;
            }
        });

        NestingResult? best = null;
        double bestScore = double.PositiveInfinity;
        for (int i = 0; i < trials.Count; i++)
        {
            if (results[i] != null && scores[i] < bestScore)
            {
                bestScore = scores[i];
                best = results[i];
            }
        }
        return (best, trialsRun);
    }

    /// <summary>
    /// Runs a dual-resolution parallel portfolio (coarse fast exploration + fine-grid precision for
    /// narrow slots) simultaneously across all CPU cores within a single budget.
    /// </summary>
    public static (NestingResult? Layout, int TrialsRun) PackPortfolio(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        int coarseTrials = 20,
        int fineTrials = 8)
    {
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        double coarseCell = Math.Clamp(Math.Max(usableW, usableH) / 750.0, 1.0, 3.5);
        double fineCell = Math.Clamp(Math.Max(usableW, usableH) / 1450.0, 0.75, 1.75);
        int totalInstances = 0;
        for (int i = 0; i < parts.Count; i++) totalInstances += parts[i].Quantity;

        if (fineTrials <= 0 || Math.Abs(coarseCell - fineCell) < 0.35 || Environment.ProcessorCount < 6)
        {
            var ms = PackMultiStart(parts, options, rotationStepDegrees, budget, cancellationToken, coarseTrials);
            if (totalInstances < 8) return ms;
            var sbs = PackSheetBySheet(parts, options, rotationStepDegrees, budget, cancellationToken);
            return SelectBetterPortfolio(ms.Layout, sbs.Layout, ms.TrialsRun + sbs.TrialsRun);
        }

        NestingResult? coarseRes = null, fineRes = null, sbsRes = null;
        int coarseRan = 0, fineRan = 0, sbsRan = 0;
        bool runSheetBySheet = totalInstances >= 8 && Environment.ProcessorCount >= 8;
        int sbsDop = runSheetBySheet ? Math.Clamp(Environment.ProcessorCount / 4, 2, 6) : 0;
        int fineDop = fineTrials > 0 ? Math.Clamp(Math.Min(4, fineTrials), 2, 4) : 0;
        int coarseDop = Math.Clamp(Environment.ProcessorCount - sbsDop - fineDop, 4, Math.Max(4, coarseTrials));

        Parallel.Invoke(
            new ParallelOptions { CancellationToken = cancellationToken },
            () =>
            {
                var (r, n) = PackMultiStart(parts, options, rotationStepDegrees, budget, cancellationToken, coarseTrials, coarseCell, coarseDop);
                coarseRes = r; coarseRan = n;
            },
            () =>
            {
                var (r, n) = PackMultiStart(parts, options, rotationStepDegrees, budget, cancellationToken, fineTrials, fineCell, fineDop);
                fineRes = r; fineRan = n;
            },
            () =>
            {
                if (!runSheetBySheet) return;
                var (r, n) = PackSheetBySheet(parts, options, rotationStepDegrees, budget, cancellationToken, maxDopOverride: sbsDop);
                sbsRes = r; sbsRan = n;
            });

        var (bestMs, _) = SelectBetterPortfolio(coarseRes, fineRes, 0);
        return SelectBetterPortfolio(bestMs, sbsRes, coarseRan + fineRan + sbsRan);
    }

    private static (NestingResult? Layout, int TrialsRun) SelectBetterPortfolio(
        NestingResult? a,
        NestingResult? b,
        int trialsRun)
    {
        if (a == null) return (b, trialsRun);
        if (b == null) return (a, trialsRun);
        if (b.Sheets.Count != a.Sheets.Count)
            return b.Sheets.Count < a.Sheets.Count ? (b, trialsRun) : (a, trialsRun);
        double scoreA = NestingQuality.EffectiveScore(a);
        double scoreB = NestingQuality.EffectiveScore(b);
        return scoreB + 1e-6 < scoreA ? (b, trialsRun) : (a, trialsRun);
    }

    /// <summary>
    /// Greedy sheet-by-sheet exhaustion packer: fills Sheet 1 to maximum density across parallel
    /// candidate orderings + fine residual pocket refill before locking Sheet 1 and starting Sheet 2,
    /// repeating sheet-by-sheet until all parts are placed.
    /// </summary>
    public static (NestingResult? Layout, int TrialsRun) PackSheetBySheet(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        double? cellMmOverride = null,
        int? maxDopOverride = null,
        Action<NestingResult, int, int, int>? onSheetCommitted = null)
    {
        if (parts.Count == 0 || budget <= TimeSpan.Zero) return (null, 0);
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        if (usableW <= 0 || usableH <= 0) return (null, 0);

        var sw = Stopwatch.StartNew();
        double cellMm = cellMmOverride ?? Math.Clamp(Math.Max(usableW, usableH) / 780.0, 1.0, 2.8);
        int gridW = Math.Max(1, (int)Math.Floor(usableW / cellMm));
        int gridH = Math.Max(1, (int)Math.Floor(usableH / cellMm));
        var cache = new RasterCache(cellMm, options.GapMm);

        var allInstances = parts.SelectMany(p => Enumerable.Range(1, p.Quantity).Select(i => new InstanceItem(p, i))).ToList();
        if (allInstances.Count == 0) return (null, 0);

        var orientationsByPart = BuildOrientationsLookup(parts, rotationStepDegrees, allInstances.Count, cancellationToken);
        WarmCacheParallel(orientationsByPart, cache, sw, budget, cancellationToken);

        var result = new NestingResult { Options = options };
        var remaining = new List<InstanceItem>(allInstances);
        double sheetArea = usableW * usableH;
        double totalRemMatArea = 0;
        for (int i = 0; i < remaining.Count; i++) totalRemMatArea += cache.GetMaterialArea(remaining[i].Part);
        int trialsExecuted = 0;

        for (int sheetIndex = 0; remaining.Count > 0; sheetIndex++)
        {
            if (cancellationToken.IsCancellationRequested)
                return (null, trialsExecuted);

            bool emergencyTail = sw.Elapsed >= budget;
            if (emergencyTail && result.Sheets.Count == 0)
                return (null, trialsExecuted);

            double remMs = Math.Max(0, (budget - sw.Elapsed).TotalMilliseconds);
            int estRemainingSheets = Math.Max(1, (int)Math.Ceiling(totalRemMatArea / Math.Max(1.0, sheetArea * 0.65)));
            var sheetBudget = emergencyTail
                ? TimeSpan.FromSeconds(Math.Clamp(budget.TotalSeconds * 0.22, 0.45, 1.4))
                : TimeSpan.FromMilliseconds(Math.Clamp(remMs / Math.Max(1.0, estRemainingSheets - 0.25) * 1.4, 220.0, Math.Max(260.0, remMs)));
            var sheetSw = Stopwatch.StartNew();

            int planCount = emergencyTail
                ? 1
                : ((sheetIndex == 0 && budget.TotalSeconds >= 5.5) ? 6 : 4);
            var plans = BuildSingleSheetPlans(remaining, cache, maxPlans: planCount);
            int dop = maxDopOverride.HasValue
                ? Math.Clamp(maxDopOverride.Value, 1, plans.Count)
                : Math.Clamp(Math.Max(1, Environment.ProcessorCount - 2), 1, Math.Min(10, plans.Count));

            var trialResults = new (List<NestingPlacement> Placed, List<InstanceItem> Unplaced, double MaterialArea, double MaxX, double MaxY, double SingleEffScore)?[plans.Count];

            Parallel.For(0, plans.Count, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = dop }, pi =>
            {
                if (!emergencyTail && sheetSw.Elapsed >= sheetBudget && Volatile.Read(ref trialsExecuted) > 0) return;
                var (seq, policy, angleOffset) = plans[pi];
                var grid = new SheetGrid(gridW, gridH);
                long freeCells = (long)gridW * gridH;
                int maxRowFree = gridW;
                var existingVec = new List<PlacedVector>(seq.Length);
                var existingPls = new List<NestingPlacement>(seq.Length);
                var unplaced = new List<InstanceItem>();
                double matArea = 0;
                double curMaxX = options.MarginMm;
                double curMaxY = options.MarginMm;
                bool allowOblique = rotationStepDegrees < 90;
                bool preferOpenPocket = pi % 4 != 3;

                for (int idx = 0; idx < seq.Length; idx++)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    var item = seq[idx];
                    bool timeOver = idx > 0 && (sheetSw.Elapsed >= sheetBudget || (!emergencyTail && sw.Elapsed >= budget));
                    double itemMatArea = cache.GetMaterialArea(item.Part);
                    // Even if sheetBudget elapsed, still allow fast gap-filling checks for smaller parts
                    // instead of prematurely dumping them onto the next sheet.
                    if (timeOver && (sheetSw.Elapsed >= sheetBudget + TimeSpan.FromMilliseconds(350) || itemMatArea > sheetArea * 0.04))
                    {
                        unplaced.Add(item);
                        continue;
                    }
                    if (!orientationsByPart.TryGetValue(item.Part, out var baseOris))
                    {
                        unplaced.Add(item);
                        continue;
                    }

                    if (TryPlaceOnSingleSheetGrid(
                        item, sheetIndex, policy, angleOffset, baseOris, options,
                        cellMm, gridW, gridH, cache, grid, freeCells, maxRowFree,
                        existingVec, existingPls, curMaxX, curMaxY,
                        allowOblique, preferOpenPocket, exhaustiveScan: !emergencyTail && !timeOver,
                        timeOver ? sheetBudget + TimeSpan.FromMilliseconds(350) : sheetBudget,
                        out var bestPl, out var bestEntry, sheetSw) &&
                        bestPl != null && bestEntry != null)
                    {
                        existingPls.Add(bestPl);
                        var pb = new Bounds2D(bestPl.OriginX, bestPl.OriginY,
                            bestPl.OriginX + bestEntry.Bounds.Width, bestPl.OriginY + bestEntry.Bounds.Height);
                        existingVec.Add(new PlacedVector
                        {
                            Placement = bestPl,
                            Bounds = pb,
                            BufferedWorld = Translate(bestEntry.BufferedProxy, bestPl.OriginX, bestPl.OriginY)
                        });
                        if (pb.MaxX > curMaxX) curMaxX = pb.MaxX;
                        if (pb.MaxY > curMaxY) curMaxY = pb.MaxY;
                        int sGx = (int)Math.Round((bestPl.OriginX - options.MarginMm) / cellMm) + bestEntry.StampMask.OffsetGx;
                        int sGy = (int)Math.Round((bestPl.OriginY - options.MarginMm) / cellMm) + bestEntry.StampMask.OffsetGy;
                        grid.Stamp(bestEntry.StampMask, sGx, sGy);
                        RefreshGridStats(grid, gridH, out freeCells, out maxRowFree);
                        matArea += cache.GetMaterialArea(item.Part);
                    }
                    else
                    {
                        if (existingVec.Count == 0) return; // cannot fit even on empty sheet
                        unplaced.Add(item);
                    }
                }

                Interlocked.Increment(ref trialsExecuted);
                if (existingPls.Count == 0) return;
                double singleEff = double.PositiveInfinity;
                if (unplaced.Count == 0)
                {
                    var tmp = new NestingResult { Options = options };
                    var tSh = new NestingSheet { Index = 0 };
                    foreach (var p in existingPls) tSh.Placements.Add(p with { SheetIndex = 0 });
                    tmp.Sheets.Add(tSh);
                    singleEff = NestingQuality.EffectiveScore(tmp);
                }
                trialResults[pi] = (existingPls, unplaced, matArea, curMaxX, curMaxY, singleEff);
            });

            int bestIdx = -1;
            bool anyFitAll = false;
            for (int pi = 0; pi < trialResults.Length; pi++)
                if (trialResults[pi].HasValue && trialResults[pi]!.Value.Unplaced.Count == 0) { anyFitAll = true; break; }

            if (anyFitAll)
            {
                double bestEff = double.PositiveInfinity;
                for (int pi = 0; pi < trialResults.Length; pi++)
                {
                    if (!trialResults[pi].HasValue || trialResults[pi]!.Value.Unplaced.Count != 0) continue;
                    if (trialResults[pi]!.Value.SingleEffScore < bestEff)
                    {
                        bestEff = trialResults[pi]!.Value.SingleEffScore;
                        bestIdx = pi;
                    }
                }
            }
            else
            {
                double bestObj = double.NegativeInfinity;
                for (int pi = 0; pi < trialResults.Length; pi++)
                {
                    if (!trialResults[pi].HasValue) continue;
                    var tr = trialResults[pi]!.Value;
                    double obj = tr.MaterialArea + tr.Placed.Count * 50.0 - tr.MaxX * tr.MaxY * 0.002;
                    if (obj > bestObj)
                    {
                        bestObj = obj;
                        bestIdx = pi;
                    }
                }
            }

            if (bestIdx < 0) return (null, trialsExecuted);
            var win = trialResults[bestIdx]!.Value;
            var committedPls = new List<NestingPlacement>(win.Placed);
            var nextRemaining = new List<InstanceItem>(win.Unplaced);

            // Single-sheet compaction + two-pass residual refill ("из ящика") BEFORE opening next sheet
            if (!emergencyTail && nextRemaining.Count > 0 && sw.Elapsed < budget)
            {
                if (committedPls.Count is >= 4 and <= 85 && (budget - sw.Elapsed).TotalMilliseconds >= 650)
                {
                    var singleWrap = new NestingResult { Options = options };
                    var s0 = new NestingSheet { Index = 0 };
                    foreach (var p in committedPls) s0.Placements.Add(p with { SheetIndex = 0 });
                    singleWrap.Sheets.Add(s0);
                    double beforeS = NestingQuality.EffectiveScore(singleWrap);
                    var refMs = Math.Clamp((budget - sw.Elapsed).TotalMilliseconds * 0.14, 100.0, 240.0);
                    var refined = ContourPocketRefiner.Refine(
                        singleWrap, TimeSpan.FromMilliseconds(refMs), rotationStepDegrees, null, cancellationToken);
                    if (refined.Layout.Sheets.Count == 1 &&
                        refined.Layout.TotalCount == committedPls.Count &&
                        NestingQuality.EffectiveScore(refined.Layout) + 1e-6 < beforeS &&
                        LayoutSafety.ValidateAll(refined.Layout, out _))
                    {
                        committedPls = refined.Layout.Sheets[0].Placements
                            .Select(p => p with { SheetIndex = sheetIndex })
                            .ToList();
                    }
                }

                var rGrid = new SheetGrid(gridW, gridH);
                var rVec = new List<PlacedVector>(committedPls.Count + 8);
                double rMaxX = options.MarginMm, rMaxY = options.MarginMm;
                foreach (var pl in committedPls)
                {
                    var ent = cache.Get(pl.Part, pl.RotationDegrees, pl.Mirrored);
                    var pb = PlacementGeometry.PlacedCutBounds(pl);
                    rVec.Add(new PlacedVector
                    {
                        Placement = pl,
                        Bounds = pb,
                        BufferedWorld = Translate(ent.BufferedProxy, pl.OriginX, pl.OriginY)
                    });
                    if (pb.MaxX > rMaxX) rMaxX = pb.MaxX;
                    if (pb.MaxY > rMaxY) rMaxY = pb.MaxY;
                    int sGx = (int)Math.Round((pl.OriginX - options.MarginMm) / cellMm) + ent.StampMask.OffsetGx;
                    int sGy = (int)Math.Round((pl.OriginY - options.MarginMm) / cellMm) + ent.StampMask.OffsetGy;
                    rGrid.Stamp(ent.StampMask, sGx, sGy);
                }
                RefreshGridStats(rGrid, gridH, out long rFreeCells, out int rMaxRowFree);

                void PullFromBox(IEnumerable<InstanceItem> orderedCandidates, TimeSpan passBudget)
                {
                    var resSw = Stopwatch.StartNew();
                    var absorbed = new HashSet<(PartDefinition, int)>(PartTupleComparers.PartInt);
                    double freeAreaMm2 = rFreeCells * cellMm * cellMm;
                    foreach (var item in orderedCandidates)
                    {
                        if (rFreeCells <= 0 || resSw.Elapsed >= passBudget || sw.Elapsed >= budget || cancellationToken.IsCancellationRequested) break;
                        if (cache.GetMaterialArea(item.Part) > freeAreaMm2 * 0.92) continue;
                        if (!orientationsByPart.TryGetValue(item.Part, out var baseOris)) continue;
                        if (TryPlaceOnSingleSheetGrid(
                            item, sheetIndex, ScanPolicy.LeftBottom, 0, baseOris, options,
                            cellMm, gridW, gridH, cache, rGrid, rFreeCells, rMaxRowFree,
                            rVec, committedPls, rMaxX, rMaxY,
                            rotationStepDegrees < 90, true, exhaustiveScan: false, passBudget,
                            out var addPl, out var addEnt, resSw) &&
                            addPl != null && addEnt != null)
                        {
                            committedPls.Add(addPl);
                            var pb = new Bounds2D(addPl.OriginX, addPl.OriginY,
                                addPl.OriginX + addEnt.Bounds.Width, addPl.OriginY + addEnt.Bounds.Height);
                            rVec.Add(new PlacedVector
                            {
                                Placement = addPl,
                                Bounds = pb,
                                BufferedWorld = Translate(addEnt.BufferedProxy, addPl.OriginX, addPl.OriginY)
                            });
                            if (pb.MaxX > rMaxX) rMaxX = pb.MaxX;
                            if (pb.MaxY > rMaxY) rMaxY = pb.MaxY;
                            int sGx = (int)Math.Round((addPl.OriginX - options.MarginMm) / cellMm) + addEnt.StampMask.OffsetGx;
                            int sGy = (int)Math.Round((addPl.OriginY - options.MarginMm) / cellMm) + addEnt.StampMask.OffsetGy;
                            rGrid.Stamp(addEnt.StampMask, sGx, sGy);
                            RefreshGridStats(rGrid, gridH, out rFreeCells, out rMaxRowFree);
                            freeAreaMm2 = rFreeCells * cellMm * cellMm;
                            absorbed.Add((item.Part, item.InstanceIndex));
                        }
                    }
                    if (absorbed.Count > 0)
                        nextRemaining.RemoveAll(it => absorbed.Contains((it.Part, it.InstanceIndex)));
                }

                // Pass A: medium/bigger pocket candidates descending; Pass B: smallest gap fillers ascending
                var totalResMs = Math.Clamp((budget - sw.Elapsed).TotalMilliseconds * 0.28, 70.0, 220.0);
                PullFromBox(nextRemaining.OrderByDescending(i => cache.GetMaterialArea(i.Part)).ToList(), TimeSpan.FromMilliseconds(totalResMs * 0.45));
                if (nextRemaining.Count > 0 && rFreeCells > 0)
                    PullFromBox(nextRemaining.OrderBy(i => cache.GetMaterialArea(i.Part)).ToList(), TimeSpan.FromMilliseconds(totalResMs * 0.55));
            }

            var sheet = new NestingSheet { Index = sheetIndex };
            sheet.Placements.AddRange(committedPls);
            result.Sheets.Add(sheet);
            remaining = nextRemaining;
            totalRemMatArea = 0;
            for (int i = 0; i < remaining.Count; i++) totalRemMatArea += cache.GetMaterialArea(remaining[i].Part);

            if (onSheetCommitted != null)
            {
                var snap = new NestingResult { Options = options };
                foreach (var sh in result.Sheets)
                {
                    var ns = new NestingSheet { Index = sh.Index };
                    ns.Placements.AddRange(sh.Placements);
                    snap.Sheets.Add(ns);
                }
                onSheetCommitted(snap, sheetIndex + 1, remaining.Count, result.TotalCount);
            }
        }

        if (result.TotalCount != allInstances.Count || !LayoutSafety.ValidateAll(result, out _))
            return (null, trialsExecuted);

        return (result, trialsExecuted);
    }

    private static List<(InstanceItem[] Sequence, ScanPolicy Policy, int AngleShift)> BuildSingleSheetPlans(
        List<InstanceItem> remaining,
        RasterCache cache,
        int maxPlans)
    {
        var arr = remaining.ToArray();
        var plans = BuildTrialPlans(arr, cache, Math.Max(4, maxPlans - 2));

        // Add material-area-first and alternating large+small sequences specifically tuned for
        // filling open pockets on a single sheet to exhaustion.
        var byMat = arr.OrderByDescending(i => cache.GetMaterialArea(i.Part)).ThenBy(i => i.InstanceIndex).ToArray();
        plans.Add((byMat, ScanPolicy.LeftBottom, 0));

        if (arr.Length >= 6)
        {
            var desc = byMat;
            var asc = arr.OrderBy(i => cache.GetMaterialArea(i.Part)).ToArray();
            var alt = new InstanceItem[arr.Length];
            var used = new HashSet<(PartDefinition, int)>(PartTupleComparers.PartInt);
            int hi = 0, lo = 0, w = 0;
            while (w < arr.Length)
            {
                while (hi < desc.Length && !used.Add((desc[hi].Part, desc[hi].InstanceIndex))) hi++;
                if (hi < desc.Length) alt[w++] = desc[hi++];
                for (int s = 0; s < 2 && w < arr.Length; s++)
                {
                    while (lo < asc.Length && !used.Add((asc[lo].Part, asc[lo].InstanceIndex))) lo++;
                    if (lo < asc.Length) alt[w++] = asc[lo++];
                }
            }
            plans.Add((alt, ScanPolicy.LeftBottom, 0));
        }

        if (plans.Count > maxPlans) plans.RemoveRange(maxPlans, plans.Count - maxPlans);
        return plans;
    }

    private static Dictionary<PartDefinition, (double Angle, bool Mirrored)[]> BuildOrientationsLookup(
        IReadOnlyList<PartDefinition> parts,
        int rotationStepDegrees,
        int totalInstanceCount,
        CancellationToken cancellationToken)
    {
        bool useFullStepAngles = rotationStepDegrees < 90 && totalInstanceCount <= 24;
        var orientationsByPart = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);
        foreach (var part in parts)
        {
            if (orientationsByPart.ContainsKey(part)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            var profile = AdaptiveAngleHelper.AnalyzePart(part);
            double[] angs = rotationStepDegrees >= 90
                ? AdaptiveAngleHelper.GetCoarseAngles(part, rotationStepDegrees)
                : (useFullStepAngles
                    ? AdaptiveAngleHelper.GetFullStepAngles(part, rotationStepDegrees)
                    : AdaptiveAngleHelper.GetCompactCoarseAngles(part, rotationStepDegrees));
            bool allowMirror = part.AllowAutoMirror && !profile.IsNearRectangular;
            var list = new List<(double, bool)>(angs.Length * (allowMirror ? 2 : 1));
            foreach (double a in angs)
            {
                list.Add((a, false));
                if (allowMirror) list.Add((a, true));
            }
            orientationsByPart[part] = list.ToArray();
        }
        return orientationsByPart;
    }

    private static void WarmCacheParallel(
        Dictionary<PartDefinition, (double Angle, bool Mirrored)[]> orientationsByPart,
        RasterCache cache,
        Stopwatch sw,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var uniqueOris = new List<(PartDefinition Part, double Angle, bool Mirrored)>();
        foreach (var kv in orientationsByPart)
            foreach (var (ang, mir) in kv.Value)
                uniqueOris.Add((kv.Key, ang, mir));
        if (uniqueOris.Count > 1)
        {
            Parallel.ForEach(uniqueOris, new ParallelOptions { CancellationToken = cancellationToken }, u =>
            {
                if (sw.Elapsed < budget) cache.Get(u.Part, u.Angle, u.Mirrored);
            });
        }
    }

    private static void RefreshGridStats(SheetGrid grid, int gridH, out long freeCells, out int maxRowFree)
    {
        freeCells = 0;
        maxRowFree = 0;
        for (int r = 0; r < gridH; r++)
        {
            int rf = grid.RowFreeCount[r];
            freeCells += rf;
            if (rf > maxRowFree) maxRowFree = rf;
        }
    }

    /// <summary>
    /// Reusable pre-warmed raster evaluator for GlobalNestingSearch (GA) to evaluate real contour
    /// sequences in parallel across CPU cores in tens of milliseconds instead of slow NFP.
    /// </summary>
    internal sealed class SequenceEvaluator
    {
        private readonly NestingOptions _options;
        private readonly double _cellMm;
        private readonly int _gridW;
        private readonly int _gridH;
        private readonly RasterCache _cache;
        private readonly Dictionary<PartDefinition, (double Angle, bool Mirrored)[]> _orientations;

        public SequenceEvaluator(IReadOnlyList<PartDefinition> parts, NestingOptions options, int rotationStepDegrees)
        {
            _options = options;
            double usableW = options.SheetWidthMm - 2 * options.MarginMm;
            double usableH = options.SheetHeightMm - 2 * options.MarginMm;
            _cellMm = Math.Clamp(Math.Max(usableW, usableH) / 750.0, 1.0, 3.5);
            _gridW = Math.Max(1, (int)Math.Floor(usableW / _cellMm));
            _gridH = Math.Max(1, (int)Math.Floor(usableH / _cellMm));
            _cache = new RasterCache(_cellMm, options.GapMm);
            _orientations = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);

            var unique = new List<(PartDefinition Part, double Angle, bool Mirrored)>();
            foreach (var part in parts)
            {
                if (_orientations.ContainsKey(part)) continue;
                var profile = AdaptiveAngleHelper.AnalyzePart(part);
                double[] angs = rotationStepDegrees >= 90
                    ? AdaptiveAngleHelper.GetCoarseAngles(part, rotationStepDegrees)
                    : AdaptiveAngleHelper.GetCompactCoarseAngles(part, rotationStepDegrees);
                bool allowMirror = part.AllowAutoMirror && !profile.IsNearRectangular;
                var list = new List<(double, bool)>(angs.Length * (allowMirror ? 2 : 1));
                foreach (double a in angs)
                {
                    list.Add((a, false));
                    unique.Add((part, a, false));
                    if (allowMirror) { list.Add((a, true)); unique.Add((part, a, true)); }
                }
                _orientations[part] = list.ToArray();
            }
            if (unique.Count > 1)
                Parallel.ForEach(unique, u => _cache.Get(u.Part, u.Angle, u.Mirrored));
        }

        public NestingResult? Evaluate(
            IReadOnlyList<(PartDefinition Part, int Instance, double Angle, bool Mirrored)> genes,
            TimeSpan budget,
            CancellationToken cancellationToken)
        {
            if (genes.Count == 0 || budget <= TimeSpan.Zero) return null;
            var sw = Stopwatch.StartNew();
            var seq = new InstanceItem[genes.Count];
            var prefOris = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < genes.Count; i++)
            {
                var g = genes[i];
                seq[i] = new InstanceItem(g.Part, g.Instance);
                if (!prefOris.ContainsKey(g.Part))
                {
                    (double Angle, bool Mirrored)[] baseList = _orientations.TryGetValue(g.Part, out var b)
                        ? b
                        : new (double Angle, bool Mirrored)[] { (PlacementGeometry.Normalize(g.Angle), g.Mirrored && g.Part.AllowAutoMirror) };
                    double normA = PlacementGeometry.Normalize(g.Angle);
                    bool mir = g.Mirrored && g.Part.AllowAutoMirror;
                    var ordered = new List<(double, bool)>(baseList.Length + 1) { (normA, mir) };
                    foreach (var pair in baseList)
                        if (Math.Abs(pair.Angle - normA) > 1e-4 || pair.Mirrored != mir)
                            ordered.Add(pair);
                    prefOris[g.Part] = ordered.ToArray();
                }
            }
            var res = PackSingle(seq, ScanPolicy.LeftBottom, 0, _options, _cellMm, _gridW, _gridH, _cache, prefOris, true, true, sw, budget, cancellationToken);
            if (res != null && LayoutSafety.ValidateAll(res, out _))
                return res;
            return null;
        }
    }

    /// <summary>
    /// Repacks a sparse trailing sheet alone using LeftBottom / CompactEnvelope across orthogonal
    /// and allowed orientations so leftover parts pack cleanly toward the bottom-left instead of
    /// retaining arbitrary mid-run fragmentation.
    /// </summary>
    public static NestingResult? RepackTrailingSheet(
        NestingResult layout,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (layout.Sheets.Count <= 1 || budget <= TimeSpan.Zero) return null;
        int lastIdx = layout.Sheets.Count - 1;
        var lastSheet = layout.Sheets[lastIdx];
        if (lastSheet.Placements.Count is < 2 or > 24) return null;

        var repacked = RepackSingleSheet(lastSheet, layout.Options, lastIdx, rotationStepDegrees, budget, null, 12, null, cancellationToken);
        if (repacked == null) return null;

        var copy = new NestingResult { Options = layout.Options };
        for (int s = 0; s < lastIdx; s++)
        {
            var sh = new NestingSheet { Index = s };
            sh.Placements.AddRange(layout.Sheets[s].Placements);
            copy.Sheets.Add(sh);
        }
        var repackedSheet = new NestingSheet { Index = lastIdx };
        repackedSheet.Placements.AddRange(repacked);
        copy.Sheets.Add(repackedSheet);
        return LayoutSafety.ValidateAll(copy, out _) ? copy : null;
    }

    /// <summary>
    /// Independently repacks secondary sheets (SheetIndex >= 1, both intermediate and trailing)
    /// in bounded-parallel waves prioritized by loosest/fragmented sheets first so large
    /// 10+ sheet projects compact evenly without thread oversubscription or blowing deadlines.
    /// </summary>
    public static NestingResult? RepackSecondarySheets(
        NestingResult layout,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        out int improvedCount)
    {
        improvedCount = 0;
        if (layout.Sheets.Count <= 1 || budget <= TimeSpan.Zero) return null;
        var options = layout.Options;
        double usableW = options.SheetWidthMm - 2 * options.MarginMm;
        double usableH = options.SheetHeightMm - 2 * options.MarginMm;
        if (usableW <= 20 || usableH <= 20) return null;
        double usableArea = usableW * usableH;

        int lastIdx = layout.Sheets.Count - 1;
        var candidates = new List<(int SheetIndex, double Priority)>();
        for (int si = 1; si < layout.Sheets.Count; si++)
        {
            var sh = layout.Sheets[si];
            if (sh.Placements.Count is < 2 or > 80) continue;
            if (si == lastIdx)
            {
                candidates.Add((si, -1.0)); // trailing sheet always top priority
            }
            else
            {
                double boxSum = 0;
                foreach (var p in sh.Placements) boxSum += p.Part.Bounds.Width * p.Part.Bounds.Height;
                double utilRatio = boxSum / Math.Max(1.0, usableArea);
                candidates.Add((si, utilRatio));
            }
        }
        if (candidates.Count == 0) return null;

        candidates.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        var sw = Stopwatch.StartNew();
        double fineCell = Math.Clamp(Math.Max(usableW, usableH) / 1100.0, 0.9, 2.2);
        int outerDop = Math.Clamp(Environment.ProcessorCount / 2, 1, Math.Clamp(candidates.Count, 1, 14));
        int innerDop = Math.Clamp(Environment.ProcessorCount / outerDop, 1, 8);
        int maxTrialsPerSheet = candidates.Count > 6 ? 8 : 10;

        var replacements = new List<NestingPlacement>?[layout.Sheets.Count];
        Parallel.For(0, candidates.Count, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = outerDop }, ci =>
        {
            var rem = budget - sw.Elapsed;
            if (rem <= TimeSpan.FromMilliseconds(80) || cancellationToken.IsCancellationRequested) return;
            int si = candidates[ci].SheetIndex;
            replacements[si] = RepackSingleSheet(
                layout.Sheets[si], options, si, rotationStepDegrees, rem,
                fineCell, maxTrialsPerSheet, innerDop, cancellationToken);
        });

        int count = 0;
        var copy = new NestingResult { Options = options };
        for (int s = 0; s < layout.Sheets.Count; s++)
        {
            var sh = new NestingSheet { Index = s };
            if (replacements[s] != null)
            {
                sh.Placements.AddRange(replacements[s]!);
                count++;
            }
            else
            {
                sh.Placements.AddRange(layout.Sheets[s].Placements);
            }
            copy.Sheets.Add(sh);
        }
        if (count == 0) return null;
        if (!LayoutSafety.ValidateAll(copy, out _)) return null;
        improvedCount = count;
        return copy;
    }

    /// <summary>
    /// Compacts only the trailing sheet (e.g. after earlier-sheet refills or tail eliminators
    /// pulled parts off it) using multi-start raster search plus contour pocket and remnant polish.
    /// </summary>
    public static NestingResult? RepackTrailingSheet(
        NestingResult layout,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        double minimumRemnantDimensionMm = 100.0)
    {
        if (layout.Sheets.Count < 2 || budget <= TimeSpan.FromMilliseconds(150) || cancellationToken.IsCancellationRequested)
            return null;

        int tailIdx = layout.Sheets.Count - 1;
        var tailSheet = layout.Sheets[tailIdx];
        if (tailSheet.Placements.Count < 2) return null;

        var sw = Stopwatch.StartNew();
        var sheetOpts = layout.OptionsFor(tailSheet);
        double usableW = sheetOpts.SheetWidthMm - 2 * sheetOpts.MarginMm;
        double usableH = sheetOpts.SheetHeightMm - 2 * sheetOpts.MarginMm;
        if (usableW <= 20 || usableH <= 20) return null;

        var groups = new Dictionary<PartDefinition, List<NestingPlacement>>(ReferenceEqualityComparer.Instance);
        foreach (var pl in tailSheet.Placements)
        {
            if (!groups.TryGetValue(pl.Part, out var list))
                groups[pl.Part] = list = new List<NestingPlacement>();
            list.Add(pl);
        }

        var subParts = new PartDefinition[groups.Count];
        var queues = new Dictionary<PartDefinition, Queue<NestingPlacement>>(ReferenceEqualityComparer.Instance);
        int gi = 0;
        foreach (var kv in groups)
        {
            var sp = kv.Key with { Quantity = kv.Value.Count };
            subParts[gi++] = sp;
            queues[sp] = new Queue<NestingPlacement>(kv.Value);
        }

        double fineCell = Math.Clamp(Math.Max(usableW, usableH) / 1400.0, 0.85, 1.8);
        int dop = Math.Clamp(Environment.ProcessorCount, 1, 8);

        var curSingle = new NestingResult { Options = sheetOpts };
        var curSheet = new NestingSheet { Index = 0, Material = tailSheet.Material, ThicknessMm = tailSheet.ThicknessMm, Options = tailSheet.Options };
        curSheet.Placements.AddRange(tailSheet.Placements.Select(p => p with { SheetIndex = 0 }));
        curSingle.Sheets.Add(curSheet);
        double bestSingleScore = NestingQuality.EffectiveScore(curSingle);
        NestingResult? bestSingle = null;

        var packBudget = TimeSpan.FromMilliseconds(budget.TotalMilliseconds * 0.60);
        foreach (int step in rotationStepDegrees < 90 ? new[] { 90, rotationStepDegrees } : new[] { rotationStepDegrees })
        {
            var rem = packBudget - sw.Elapsed;
            if (rem <= TimeSpan.FromMilliseconds(60) || cancellationToken.IsCancellationRequested) break;
            var (cand, _) = PackMultiStart(subParts, sheetOpts, step, rem, cancellationToken, 24, fineCell, dop);
            if (cand != null && cand.Sheets.Count == 1 && cand.TotalCount == tailSheet.Placements.Count)
            {
                double sc = NestingQuality.EffectiveScore(cand);
                if (sc + 1e-6 < bestSingleScore)
                {
                    bestSingleScore = sc;
                    bestSingle = cand;
                }
            }
        }

        if (bestSingle == null) return null;

        // Quick contour-pocket & remnant polish strictly on that single trailing sheet
        var remPocket = budget - sw.Elapsed;
        if (remPocket > TimeSpan.FromMilliseconds(220) && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var pock = ContourPocketRefiner.Refine(
                    bestSingle,
                    TimeSpan.FromMilliseconds(Math.Min(400.0, remPocket.TotalMilliseconds * 0.45)),
                    rotationStepDegrees,
                    null,
                    cancellationToken);
                if (pock.Layout.Sheets.Count == 1 && pock.Layout.TotalCount == tailSheet.Placements.Count &&
                    LayoutSafety.ValidateAll(pock.Layout, out _))
                {
                    double sc = NestingQuality.EffectiveScore(pock.Layout);
                    if (sc + 1e-6 < bestSingleScore)
                    {
                        bestSingleScore = sc;
                        bestSingle = pock.Layout;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        var remPolish = budget - sw.Elapsed;
        if (remPolish > TimeSpan.FromMilliseconds(160) && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var pol = RemnantOrientationRefiner.Refine(
                    bestSingle,
                    null,
                    cancellationToken,
                    TimeSpan.FromMilliseconds(Math.Min(650.0, remPolish.TotalMilliseconds)),
                    PackingCornerPreference.Auto,
                    minimumRemnantDimensionMm);
                if (pol.Sheets.Count == 1 && pol.TotalCount == tailSheet.Placements.Count &&
                    LayoutSafety.ValidateAll(pol, out _))
                {
                    double sc = NestingQuality.EffectiveScore(pol);
                    if (sc + 1e-6 < bestSingleScore)
                        bestSingle = pol;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { }
        }

        var spliced = new NestingResult { Options = layout.Options };
        for (int s = 0; s < tailIdx; s++)
        {
            var srcSh = layout.Sheets[s];
            var copySh = new NestingSheet { Index = s, Material = srcSh.Material, ThicknessMm = srcSh.ThicknessMm, Options = srcSh.Options };
            copySh.Placements.AddRange(srcSh.Placements);
            copySh.Graphics.AddRange(srcSh.Graphics);
            spliced.Sheets.Add(copySh);
        }

        var newTailSh = new NestingSheet { Index = tailIdx, Material = tailSheet.Material, ThicknessMm = tailSheet.ThicknessMm, Options = tailSheet.Options };
        foreach (var np in bestSingle.Sheets[0].Placements)
        {
            var orig = queues[np.Part].Dequeue();
            newTailSh.Placements.Add(orig with
            {
                OriginX = np.OriginX,
                OriginY = np.OriginY,
                RotationDegrees = np.RotationDegrees,
                Mirrored = np.Mirrored,
                SheetIndex = tailIdx
            });
        }
        newTailSh.Graphics.AddRange(tailSheet.Graphics);
        spliced.Sheets.Add(newTailSh);

        if (spliced.TotalCount != layout.TotalCount || !LayoutSafety.ValidateAll(spliced, out _))
            return null;

        return NestingQuality.EffectiveScore(spliced) + 1e-6 < NestingQuality.EffectiveScore(layout)
            ? spliced
            : null;
    }

    private static List<NestingPlacement>? RepackSingleSheet(
        NestingSheet sheet,
        NestingOptions options,
        int targetSheetIdx,
        int rotationStepDegrees,
        TimeSpan budget,
        double? cellMmOverride,
        int maxTrials,
        int? maxDopOverride,
        CancellationToken cancellationToken)
    {
        if (sheet.Placements.Count < 2 || budget <= TimeSpan.FromMilliseconds(40)) return null;

        var groups = new Dictionary<PartDefinition, List<NestingPlacement>>(ReferenceEqualityComparer.Instance);
        foreach (var pl in sheet.Placements)
        {
            if (!groups.TryGetValue(pl.Part, out var list))
                groups[pl.Part] = list = new List<NestingPlacement>();
            list.Add(pl);
        }
        var subParts = new PartDefinition[groups.Count];
        var queues = new Dictionary<PartDefinition, Queue<NestingPlacement>>(ReferenceEqualityComparer.Instance);
        int gi = 0;
        foreach (var kv in groups)
        {
            var sp = kv.Key with { Quantity = kv.Value.Count };
            subParts[gi++] = sp;
            queues[sp] = new Queue<NestingPlacement>(kv.Value);
        }

        var curSingle = new NestingResult { Options = options };
        var curSheet = new NestingSheet { Index = 0 };
        curSheet.Placements.AddRange(sheet.Placements.Select(p => p with { SheetIndex = 0 }));
        curSingle.Sheets.Add(curSheet);
        double oldScore = NestingQuality.EffectiveScore(curSingle);

        NestingResult? bestSingle = null;
        double bestSingleScore = oldScore;
        var sw = Stopwatch.StartNew();

        foreach (int step in rotationStepDegrees < 90 ? new[] { 90, rotationStepDegrees } : new[] { rotationStepDegrees })
        {
            var rem = budget - sw.Elapsed;
            if (rem <= TimeSpan.FromMilliseconds(40)) break;
            var (cand, _) = PackMultiStart(subParts, options, step, rem, cancellationToken, maxTrials, cellMmOverride, maxDopOverride);
            if (cand != null && cand.Sheets.Count == 1 && cand.TotalCount == sheet.Placements.Count)
            {
                double sc = NestingQuality.EffectiveScore(cand);
                if (sc + 1e-6 < bestSingleScore)
                {
                    bestSingleScore = sc;
                    bestSingle = cand;
                }
            }
        }

        if (bestSingle == null) return null;

        var result = new List<NestingPlacement>(bestSingle.Sheets[0].Placements.Count);
        foreach (var np in bestSingle.Sheets[0].Placements)
        {
            var orig = queues[np.Part].Dequeue();
            result.Add(orig with
            {
                OriginX = np.OriginX,
                OriginY = np.OriginY,
                RotationDegrees = np.RotationDegrees,
                Mirrored = np.Mirrored,
                SheetIndex = targetSheetIdx
            });
        }
        return result;
    }

    /// <summary>
    /// Rebuilds a fresh fine-resolution bitmask for each already-laid earlier sheet and tries to pull
    /// remaining smaller/medium parts from later sheets into any unspoiled pockets, cutouts, or
    /// gaps left after contour/ALNS/pair refinement.
    /// </summary>
    public static NestingResult? RefillEarlierSheets(
        NestingResult layout,
        int rotationStepDegrees,
        TimeSpan budget,
        CancellationToken cancellationToken,
        out int movedCount)
    {
        movedCount = 0;
        if (layout.Sheets.Count < 2 || budget <= TimeSpan.Zero) return null;
        var options = layout.Options;
        double margin = options.MarginMm;
        double usableW = options.SheetWidthMm - 2 * margin;
        double usableH = options.SheetHeightMm - 2 * margin;
        if (usableW <= 20 || usableH <= 20) return null;

        var sw = Stopwatch.StartNew();
        double cellMm = Math.Clamp(Math.Max(usableW, usableH) / 1450.0, 0.85, 1.75);
        int gridW = Math.Max(1, (int)Math.Floor(usableW / cellMm));
        int gridH = Math.Max(1, (int)Math.Floor(usableH / cellMm));
        double maxAllowedX = options.SheetWidthMm - margin;
        double maxAllowedY = options.SheetHeightMm - margin;
        double sep = options.GapMm + PolygonGuardMm;
        var cache = new RasterCache(cellMm, options.GapMm);

        // Clone sheets & placements preserving original Guid Id
        var working = new NestingResult { Options = options };
        foreach (var sh in layout.Sheets)
        {
            var ns = new NestingSheet { Index = sh.Index };
            ns.Placements.AddRange(sh.Placements);
            working.Sheets.Add(ns);
        }

        // Precompute allowed orientations for donor parts (all sheets >= 1) and pre-warm cache in parallel
        var donorOris = new Dictionary<PartDefinition, (double Angle, bool Mirrored)[]>(ReferenceEqualityComparer.Instance);
        var warmKeys = new HashSet<(PartDefinition Part, long AngKey, bool Mirrored)>(PartTupleComparers.PartLongBool);
        var toWarm = new List<(PartDefinition Part, double Angle, bool Mirrored)>();
        void AddWarm(PartDefinition p, double a, bool m)
        {
            double norm = PlacementGeometry.Normalize(a);
            long ak = (long)Math.Round(norm * 10000);
            if (warmKeys.Add((p, ak, m))) toWarm.Add((p, norm, m));
        }

        for (int si = 0; si < working.Sheets.Count; si++)
        {
            foreach (var pl in working.Sheets[si].Placements)
            {
                AddWarm(pl.Part, pl.RotationDegrees, pl.Mirrored);
                if (si >= 1 && !donorOris.ContainsKey(pl.Part))
                {
                    var profile = AdaptiveAngleHelper.AnalyzePart(pl.Part);
                    double[] angs = rotationStepDegrees >= 90
                        ? AdaptiveAngleHelper.GetCoarseAngles(pl.Part, rotationStepDegrees)
                        : AdaptiveAngleHelper.GetCompactCoarseAngles(pl.Part, rotationStepDegrees);
                    bool allowMirror = pl.Part.AllowAutoMirror && !profile.IsNearRectangular;
                    var list = new List<(double, bool)>(angs.Length * (allowMirror ? 2 : 1));
                    foreach (double a in angs)
                    {
                        list.Add((a, false));
                        AddWarm(pl.Part, a, false);
                        if (allowMirror) { list.Add((a, true)); AddWarm(pl.Part, a, true); }
                    }
                    donorOris[pl.Part] = list.ToArray();
                }
            }
        }
        if (toWarm.Count > 1)
        {
            Parallel.ForEach(toWarm, new ParallelOptions { CancellationToken = cancellationToken }, u =>
            {
                if (sw.Elapsed < budget) cache.Get(u.Part, u.Angle, u.Mirrored);
            });
        }

        double beforeScore = NestingQuality.EffectiveScore(layout);
        var beforeMetrics = NestingQuality.Measure(layout);
        int minDonorSideCells = int.MaxValue;
        for (int si = 1; si < working.Sheets.Count; si++)
        {
            foreach (var pl in working.Sheets[si].Placements)
            {
                double ms = Math.Min(pl.Part.Bounds.Width, pl.Part.Bounds.Height);
                int cells = Math.Max(2, (int)Math.Floor(ms / cellMm));
                if (cells < minDonorSideCells) minDonorSideCells = cells;
            }
        }
        if (minDonorSideCells == int.MaxValue) minDonorSideCells = 4;

        var cachedTargets = new Dictionary<int, (SheetGrid Grid, List<PlacedVector> ExistingVec, long FreeCells, int MaxRowFree, List<(int Gx0, int Gy0, int Gx1, int Gy1, int AreaCells)> FreePockets)>();

        (SheetGrid Grid, List<PlacedVector> ExistingVec, long FreeCells, int MaxRowFree, List<(int Gx0, int Gy0, int Gx1, int Gy1, int AreaCells)> FreePockets) GetOrBuildTarget(int targetIdx)
        {
            if (cachedTargets.TryGetValue(targetIdx, out var cached))
                return cached;

            var targetSheet = working.Sheets[targetIdx];
            var grid = new SheetGrid(gridW, gridH);
            var existingVec = new List<PlacedVector>(targetSheet.Placements.Count + 8);
            foreach (var pl in targetSheet.Placements)
            {
                var ent = cache.Get(pl.Part, pl.RotationDegrees, pl.Mirrored);
                var pb = PlacementGeometry.PlacedCutBounds(pl);
                existingVec.Add(new PlacedVector
                {
                    Placement = pl,
                    Bounds = pb,
                    BufferedWorld = Translate(ent.BufferedProxy, pl.OriginX, pl.OriginY)
                });
                int sGx = (int)Math.Round((pl.OriginX - margin) / cellMm) + ent.StampMask.OffsetGx;
                int sGy = (int)Math.Round((pl.OriginY - margin) / cellMm) + ent.StampMask.OffsetGy;
                grid.Stamp(ent.StampMask, sGx, sGy);
            }
            long freeCells = 0;
            int maxRowFree = 0;
            for (int r = 0; r < gridH; r++)
            {
                int rf = grid.RowFreeCount[r];
                freeCells += rf;
                if (rf > maxRowFree) maxRowFree = rf;
            }
            var freePockets = FindFreePocketBoxes(grid, minDonorSideCells);
            cached = (grid, existingVec, freeCells, maxRowFree, freePockets);
            cachedTargets[targetIdx] = cached;
            return cached;
        }

        int TryRefillPair(int targetIdx, int donorIdx, TimeSpan pairBudget)
        {
            if (sw.Elapsed >= budget || pairBudget <= TimeSpan.FromMilliseconds(15) || cancellationToken.IsCancellationRequested)
                return 0;

            var targetSheet = working.Sheets[targetIdx];
            var donorSheet = working.Sheets[donorIdx];
            if (targetSheet.Placements.Count == 0 || donorSheet.Placements.Count == 0)
                return 0;

            var (grid, existingVec, freeCells, maxRowFree, freePockets) = GetOrBuildTarget(targetIdx);
            if (freeCells <= 0 || maxRowFree <= 0) return 0;

            var pairSw = Stopwatch.StartNew();
            var existingPls = targetSheet.Placements;
            var donors = donorSheet.Placements
                .OrderBy(p => p.Part.Bounds.Width * p.Part.Bounds.Height)
                .ToList();

            var failedParts = new HashSet<PartDefinition>(ReferenceEqualityComparer.Instance);
            int pairMoved = 0;
            foreach (var orig in donors)
            {
                if (sw.Elapsed >= budget || pairSw.Elapsed >= pairBudget || cancellationToken.IsCancellationRequested)
                    break;
                if (failedParts.Contains(orig.Part)) continue;
                if (!donorOris.TryGetValue(orig.Part, out var oris)) continue;

                NestingPlacement? bestCand = null;
                PartRasterEntry? bestEntry = null;
                double bestScore = double.PositiveInfinity;
                var item = new InstanceItem(orig.Part, orig.Instance);

                foreach (var (angle, mirrored) in oris)
                {
                    if (sw.Elapsed >= budget || pairSw.Elapsed >= pairBudget) break;
                    var entry = cache.Get(orig.Part, angle, mirrored);
                    var mm = entry.MovingMask;
                    if (mm.WidthCells > gridW || mm.HeightCells > gridH) continue;
                    if (entry.Bounds.Width > usableW + 1e-7 || entry.Bounds.Height > usableH + 1e-7) continue;

                    int denseRowOff = mm.NonEmptyRows.Length > 0 ? mm.NonEmptyRows[0].RowOffset : 0;
                    int denseRowPop = mm.NonEmptyRows.Length > 0 ? mm.NonEmptyRows[0].PopCount : 0;
                    if (maxRowFree < denseRowPop) continue;

                    long mmCells = 0;
                    for (int ri = 0; ri < mm.NonEmptyRows.Length; ri++)
                        mmCells += mm.NonEmptyRows[ri].PopCount;
                    if (freeCells < mmCells) continue;

                    int maxGx = gridW - mm.WidthCells;
                    int maxGy = gridH - mm.HeightCells;
                    int step = (mm.WidthCells >= 8 && mm.HeightCells >= 8) ? 2 : 1;

                    bool TryRefillAt(int cx, int cy, out NestingPlacement candPl)
                    {
                        if (step > 1)
                        {
                            int bx = cx, by = cy;
                            if (bx > 0 && !grid.Collides(mm, bx - 1, by)) bx--;
                            if (by > 0 && !grid.Collides(mm, bx, by - 1)) by--;
                            if (TryFinalizeCandidate(item, targetIdx, angle, mirrored, bx, by,
                                cellMm, options, maxAllowedX, maxAllowedY, sep, entry,
                                existingVec, existingPls, out candPl))
                                return true;
                        }
                        return TryFinalizeCandidate(item, targetIdx, angle, mirrored, cx, cy,
                            cellMm, options, maxAllowedX, maxAllowedY, sep, entry,
                            existingVec, existingPls, out candPl);
                    }

                    // Phase A: try largest extracted free-rectangle pockets first (finds interior C/frame openings immediately)
                    bool placedInPocket = false;
                    for (int pi = 0; pi < freePockets.Count && !placedInPocket; pi++)
                    {
                        if (sw.Elapsed >= budget || pairSw.Elapsed >= pairBudget) break;
                        var pk = freePockets[pi];
                        int pkW = pk.Gx1 - pk.Gx0 + 1;
                        int pkH = pk.Gy1 - pk.Gy0 + 1;
                        if (pkW < mm.WidthCells || pkH < mm.HeightCells) continue;
                        int pkMaxGx = Math.Min(maxGx, pk.Gx1 - mm.WidthCells + 1);
                        int pkMaxGy = Math.Min(maxGy, pk.Gy1 - mm.HeightCells + 1);
                        int pkStep = Math.Max(1, step);
                        for (int gx = pk.Gx0; gx <= pkMaxGx; gx += pkStep)
                        {
                            if (sw.Elapsed >= budget || pairSw.Elapsed >= pairBudget) break;
                            for (int gy = pk.Gy0; gy <= pkMaxGy; gy += pkStep)
                            {
                                if (grid.RowFreeCount[gy + denseRowOff] < denseRowPop) continue;
                                if (grid.Collides(mm, gx, gy)) continue;
                                if (TryRefillAt(gx, gy, out var candPl))
                                {
                                    double sc = candPl.OriginX + candPl.OriginY * 0.01 - entry.OpenPocketScore * 5.0;
                                    if (sc < bestScore)
                                    {
                                        bestScore = sc;
                                        bestCand = candPl;
                                        bestEntry = entry;
                                    }
                                    placedInPocket = true;
                                    break;
                                }
                            }
                            if (placedInPocket) break;
                        }
                    }

                    if (placedInPocket) continue;

                    // Phase B: full-sheet scan for non-rectangular/diagonal gaps (purely time-bounded, no blind count cutoff)
                    int localRejects = 0;
                    for (int gx = 0; gx <= maxGx; gx = (gx < maxGx && gx + step > maxGx) ? maxGx : gx + step)
                    {
                        if (sw.Elapsed >= budget || pairSw.Elapsed >= pairBudget) break;
                        for (int gy = 0; gy <= maxGy; gy = (gy < maxGy && gy + step > maxGy) ? maxGy : gy + step)
                        {
                            if (grid.RowFreeCount[gy + denseRowOff] < denseRowPop) continue;
                            if (grid.Collides(mm, gx, gy)) continue;
                            if (TryRefillAt(gx, gy, out var candPl))
                            {
                                double sc = candPl.OriginX + candPl.OriginY * 0.01 - entry.OpenPocketScore * 5.0;
                                if (sc < bestScore)
                                {
                                    bestScore = sc;
                                    bestCand = candPl;
                                    bestEntry = entry;
                                }
                                goto NextOri;
                            }
                            localRejects++;
                            if ((localRejects & 3) == 0 && gy + step < maxGy) gy += step;
                        }
                    }
                NextOri:;
                }

                if (bestCand != null && bestEntry != null)
                {
                    var movedPl = orig with
                    {
                        OriginX = bestCand.OriginX,
                        OriginY = bestCand.OriginY,
                        RotationDegrees = bestCand.RotationDegrees,
                        Mirrored = bestCand.Mirrored,
                        SheetIndex = targetIdx
                    };
                    targetSheet.Placements.Add(movedPl);
                    existingVec.Add(new PlacedVector
                    {
                        Placement = movedPl,
                        Bounds = PlacementGeometry.PlacedCutBounds(movedPl),
                        BufferedWorld = Translate(bestEntry.BufferedProxy, movedPl.OriginX, movedPl.OriginY)
                    });
                    int sGx = (int)Math.Round((movedPl.OriginX - margin) / cellMm) + bestEntry.StampMask.OffsetGx;
                    int sGy = (int)Math.Round((movedPl.OriginY - margin) / cellMm) + bestEntry.StampMask.OffsetGy;
                    grid.Stamp(bestEntry.StampMask, sGx, sGy);
                    freeCells = 0;
                    maxRowFree = 0;
                    for (int r = 0; r < gridH; r++)
                    {
                        int rf = grid.RowFreeCount[r];
                        freeCells += rf;
                        if (rf > maxRowFree) maxRowFree = rf;
                    }
                    freePockets = FindFreePocketBoxes(grid, minDonorSideCells);
                    cachedTargets[targetIdx] = (grid, existingVec, freeCells, maxRowFree, freePockets);
                    donorSheet.Placements.Remove(orig);
                    cachedTargets.Remove(donorIdx);
                    pairMoved++;
                    if (freeCells <= 0) break;
                }
                else
                {
                    failedParts.Add(orig.Part);
                }
            }
            return pairMoved;
        }

        // Pass 1 (highest impact): pull parts off the trailing sheet (e.g. Sheet 6) first,
        // starting with the penultimate sheet (e.g. Sheet 5 <- Sheet 6) so crowded Sheets 0..n-3
        // cannot starve free pockets/spaces on Sheet n-2.
        int lastIdx = working.Sheets.Count - 1;
        int totalMoved = 0;
        double pass1EndMs = budget.TotalMilliseconds * (working.Sheets.Count > 2 ? 0.65 : 1.0);
        if (lastIdx >= 1)
        {
            var remPenult = TimeSpan.FromMilliseconds(Math.Max(0, pass1EndMs - sw.Elapsed.TotalMilliseconds));
            var penultSlice = TimeSpan.FromMilliseconds(remPenult.TotalMilliseconds * (working.Sheets.Count > 2 ? 0.55 : 1.0));
            totalMoved += TryRefillPair(lastIdx - 1, lastIdx, penultSlice);

            if (lastIdx >= 2 && working.Sheets[lastIdx].Placements.Count > 0)
            {
                for (int ti = 0; ti <= lastIdx - 2; ti++)
                {
                    if (working.Sheets[lastIdx].Placements.Count == 0) break;
                    double remMs = pass1EndMs - sw.Elapsed.TotalMilliseconds;
                    if (remMs <= 20 || cancellationToken.IsCancellationRequested) break;
                    int remTargets = (lastIdx - 1) - ti;
                    totalMoved += TryRefillPair(ti, lastIdx, TimeSpan.FromMilliseconds(remMs / Math.Max(1, remTargets)));
                }
            }
        }

        // Pass 2: cascade remaining intermediate sheets into earlier sheets and re-top penultimate <- trailing.
        if (working.Sheets.Count > 2)
        {
            var cascadePairs = new List<(int TargetIdx, int DonorIdx)>();
            for (int donorIdx = lastIdx - 1; donorIdx >= 1; donorIdx--)
                for (int targetIdx = donorIdx - 1; targetIdx >= 0; targetIdx--)
                    cascadePairs.Add((targetIdx, donorIdx));

            int cascadeMoved = 0;
            for (int pi = 0; pi < cascadePairs.Count; pi++)
            {
                double remMs = (budget - sw.Elapsed).TotalMilliseconds;
                if (remMs <= 25 || cancellationToken.IsCancellationRequested) break;
                var (tIdx, dIdx) = cascadePairs[pi];
                int movedHere = TryRefillPair(tIdx, dIdx, TimeSpan.FromMilliseconds(remMs / Math.Max(1, cascadePairs.Count - pi)));
                totalMoved += movedHere;
                if (dIdx == lastIdx - 1) cascadeMoved += movedHere;
            }

            if (cascadeMoved > 0 && working.Sheets[lastIdx].Placements.Count > 0 && sw.Elapsed < budget)
                totalMoved += TryRefillPair(lastIdx - 1, lastIdx, budget - sw.Elapsed);
        }

        movedCount = totalMoved;
        if (movedCount == 0) return null;

        var cleaned = new NestingResult { Options = options };
        int newIdx = 0;
        foreach (var sh in working.Sheets)
        {
            if (sh.Placements.Count == 0) continue;
            var ns = new NestingSheet { Index = newIdx };
            foreach (var pl in sh.Placements) ns.Placements.Add(pl with { SheetIndex = newIdx });
            cleaned.Sheets.Add(ns);
            newIdx++;
        }

        if (cleaned.TotalCount != layout.TotalCount || !LayoutSafety.ValidateAll(cleaned, out _))
            return null;
        if (cleaned.Sheets.Count > layout.Sheets.Count)
            return null;

        // When parts were pulled off the trailing sheet onto earlier sheets without removing it
        // completely, repack that trailing sheet so its smaller set compacts cleanly toward the origin.
        if (cleaned.Sheets.Count == layout.Sheets.Count &&
            cleaned.Sheets[^1].Placements.Count < layout.Sheets[^1].Placements.Count &&
            cleaned.Sheets[^1].Placements.Count >= 2 &&
            !cancellationToken.IsCancellationRequested)
        {
            int tailIdx = cleaned.Sheets.Count - 1;
            double repSec = Math.Clamp((budget - sw.Elapsed).TotalSeconds, 0.35, 0.90);
            var repackedTail = RepackSingleSheet(
                cleaned.Sheets[tailIdx], options, tailIdx, rotationStepDegrees,
                TimeSpan.FromSeconds(repSec), null, 8, null, cancellationToken);
            if (repackedTail != null)
            {
                var withTail = new NestingResult { Options = options };
                for (int s = 0; s < tailIdx; s++)
                {
                    var sh = new NestingSheet { Index = s };
                    sh.Placements.AddRange(cleaned.Sheets[s].Placements);
                    withTail.Sheets.Add(sh);
                }
                var tSh = new NestingSheet { Index = tailIdx };
                tSh.Placements.AddRange(repackedTail);
                withTail.Sheets.Add(tSh);
                if (withTail.TotalCount == layout.TotalCount && LayoutSafety.ValidateAll(withTail, out _))
                    cleaned = withTail;
            }
        }

        if (cleaned.Sheets.Count < layout.Sheets.Count)
            return cleaned;

        double afterScore = NestingQuality.EffectiveScore(cleaned);
        if (afterScore + 1e-6 < beforeScore)
            return cleaned;

        // Front-loading parts from the trailing/later sheets into genuinely free spaces on earlier
        // sheets (e.g. Sheet 5 <- Sheet 6) may expand Sheet 5's bbox if Sheet 5 previously had open
        // right-side space; accept it whenever trailing-sheet clean remnant did not shrink and
        // weighted later-sheet load strictly improved.
        var afterMetrics = NestingQuality.Measure(cleaned);
        bool drainedLaterCleanly =
            afterMetrics.FrontLoadPenalty + 1e-6 < beforeMetrics.FrontLoadPenalty &&
            afterMetrics.LargestCleanEdgeRemnantMm2 >= beforeMetrics.LargestCleanEdgeRemnantMm2 - 1e-3 &&
            cleaned.Sheets[^1].Placements.Count <= layout.Sheets[^1].Placements.Count;

        return drainedLaterCleanly ? cleaned : null;
    }

    private static List<(int Gx0, int Gy0, int Gx1, int Gy1, int AreaCells)> FindFreePocketBoxes(SheetGrid grid, int minSideCells)
    {
        int w = grid.GridW, h = grid.GridH, stride = grid.Stride;
        var sBits = grid.Bits;
        var heights = new int[w];
        var stack = new int[w + 1];
        var raw = new List<(int Gx0, int Gy0, int Gx1, int Gy1, int AreaCells)>(64);
        int minArea = Math.Max(4, minSideCells * minSideCells);

        for (int r = 0; r < h; r++)
        {
            if (grid.RowFreeCount[r] < minSideCells)
            {
                Array.Clear(heights, 0, w);
                continue;
            }
            int rowBase = r * stride;
            for (int c = 0; c < w; c++)
            {
                bool free = (sBits[rowBase + (c >> 6)] & (1UL << (c & 63))) == 0UL;
                heights[c] = free ? heights[c] + 1 : 0;
            }

            int sp = 0;
            for (int c = 0; c <= w; c++)
            {
                int curH = c < w ? heights[c] : 0;
                while (sp > 0 && heights[stack[sp - 1]] > curH)
                {
                    int rectH = heights[stack[--sp]];
                    int left = sp == 0 ? 0 : stack[sp - 1] + 1;
                    int rectW = c - left;
                    if (rectW >= minSideCells && rectH >= minSideCells)
                    {
                        int area = rectW * rectH;
                        if (area >= minArea)
                            raw.Add((left, r - rectH + 1, c - 1, r, area));
                    }
                }
                stack[sp++] = c;
            }
        }

        if (raw.Count == 0) return raw;
        raw.Sort((a, b) => b.AreaCells.CompareTo(a.AreaCells));

        // Keep distinct non-heavily-overlapping rectangles sorted by area descending
        var kept = new List<(int Gx0, int Gy0, int Gx1, int Gy1, int AreaCells)>(Math.Min(raw.Count, 24));
        for (int i = 0; i < raw.Count; i++)
        {
            var cand = raw[i];
            bool dominated = false;
            for (int j = 0; j < kept.Count; j++)
            {
                var k = kept[j];
                int ix0 = Math.Max(cand.Gx0, k.Gx0), iy0 = Math.Max(cand.Gy0, k.Gy0);
                int ix1 = Math.Min(cand.Gx1, k.Gx1), iy1 = Math.Min(cand.Gy1, k.Gy1);
                if (ix1 >= ix0 && iy1 >= iy0)
                {
                    long inter = (long)(ix1 - ix0 + 1) * (iy1 - iy0 + 1);
                    if (inter * 2L >= cand.AreaCells) { dominated = true; break; }
                }
            }
            if (!dominated)
                kept.Add(cand);
        }
        return kept;
    }

    private static List<(InstanceItem[] Sequence, ScanPolicy Policy, int AngleShift)> BuildTrialPlans(
        InstanceItem[] instances,
        RasterCache cache,
        int maxTrials)
    {
        var plans = new List<(InstanceItem[], ScanPolicy, int)>(maxTrials);
        var byCavityArea = instances.OrderByDescending(i => cache.GetCavityBonusArea(i.Part)).ThenBy(i => i.InstanceIndex).ToArray();
        var byMaxDim = instances.OrderByDescending(i => Math.Max(i.Part.Bounds.Width, i.Part.Bounds.Height)).ThenByDescending(i => cache.GetCavityBonusArea(i.Part)).ToArray();
        var byBboxArea = instances.OrderByDescending(i => i.Part.Bounds.Width * i.Part.Bounds.Height).ThenBy(i => i.InstanceIndex).ToArray();
        var byConcaveFirst = instances.OrderBy(i => cache.GetFillRatio(i.Part)).ThenByDescending(i => i.Part.Bounds.Width * i.Part.Bounds.Height).ToArray();
        var byPerimeter = instances.OrderByDescending(i => i.Part.Bounds.Width + i.Part.Bounds.Height).ThenByDescending(i => cache.GetCavityBonusArea(i.Part)).ToArray();

        // Core deterministic strategies covering LeftBottom (clean right), BottomLeft (clean top), Envelope
        plans.Add((byCavityArea, ScanPolicy.LeftBottom, 0));
        plans.Add((byCavityArea, ScanPolicy.BottomLeft, 0));
        plans.Add((byCavityArea, ScanPolicy.CompactEnvelope, 0));
        plans.Add((byMaxDim, ScanPolicy.LeftBottom, 1));
        plans.Add((byConcaveFirst, ScanPolicy.LeftBottom, 0));
        plans.Add((byBboxArea, ScanPolicy.CompactEnvelope, 1));
        plans.Add((byPerimeter, ScanPolicy.LeftBottom, 0));
        plans.Add((byConcaveFirst, ScanPolicy.CompactEnvelope, 1));
        plans.Add((byMaxDim, ScanPolicy.BottomLeft, 0));
        plans.Add((byBboxArea, ScanPolicy.LeftBottom, 2));
        plans.Add((byPerimeter, ScanPolicy.CompactSum, 1));
        plans.Add((byCavityArea, ScanPolicy.CompactSum, 1));

        for (int t = plans.Count; t < maxTrials; t++)
        {
            var rng = new Random(19307 + t * 313);
            var seq = (t % 3) switch
            {
                0 => instances.OrderByDescending(i => cache.GetCavityBonusArea(i.Part) * (0.72 + 0.56 * rng.NextDouble())).ToArray(),
                1 => instances.OrderByDescending(i => Math.Max(i.Part.Bounds.Width, i.Part.Bounds.Height) * (0.75 + 0.5 * rng.NextDouble())).ToArray(),
                _ => instances.OrderByDescending(i => (i.Part.Bounds.Width * i.Part.Bounds.Height) * (0.7 + 0.6 * rng.NextDouble())).ToArray()
            };
            var pol = (ScanPolicy)(t % 4);
            plans.Add((seq, pol, t % 4));
        }

        if (plans.Count > maxTrials) plans.RemoveRange(maxTrials, plans.Count - maxTrials);
        return plans;
    }

    private static bool TryPlaceOnSingleSheetGrid(
        InstanceItem item,
        int sheetIndex,
        ScanPolicy policy,
        int angleShift,
        (double Angle, bool Mirrored)[] baseOris,
        NestingOptions options,
        double cellMm,
        int gridW,
        int gridH,
        RasterCache cache,
        SheetGrid grid,
        long freeCells,
        int maxRowFree,
        List<PlacedVector> existingVec,
        List<NestingPlacement> existingPlacements,
        double curMaxX,
        double curMaxY,
        bool allowObliqueFreedom,
        bool preferOpenPocket,
        bool exhaustiveScan,
        TimeSpan budget,
        out NestingPlacement? bestPlacement,
        out PartRasterEntry? bestEntry,
        Stopwatch sw)
    {
        bestPlacement = null;
        bestEntry = null;
        if (freeCells <= 0 && existingVec.Count > 0) return false;

        double margin = options.MarginMm;
        double maxAllowedX = options.SheetWidthMm - margin;
        double maxAllowedY = options.SheetHeightMm - margin;
        double sep = options.GapMm + PolygonGuardMm;
        int oriCount = baseOris.Length;
        double bestScore = double.PositiveInfinity;
        int bestBoundMaxGx = gridW;
        int bestBoundMaxGy = gridH;
        double orthoPenalty = allowObliqueFreedom ? 5000.0 : 200000.0;
        int effectiveOriCount = (oriCount > 12 && sw.Elapsed.TotalSeconds > budget.TotalSeconds * 0.65)
            ? Math.Min(oriCount, 12)
            : oriCount;

        for (int oi = 0; oi < effectiveOriCount; oi++)
        {
            if (sw.Elapsed >= budget && existingVec.Count > 0) break;
            int oriIdx = effectiveOriCount < oriCount ? oi : (oi + angleShift) % oriCount;
            var (angle, mirrored) = baseOris[oriIdx];
            bool isOrtho = Math.Abs(angle % 90.0) < 0.01;
            var entry = cache.Get(item.Part, angle, mirrored);
            var mm = entry.MovingMask;
            if (mm.WidthCells > gridW || mm.HeightCells > gridH) continue;
            if (entry.Bounds.Width > options.SheetWidthMm - 2 * margin + 1e-7 ||
                entry.Bounds.Height > options.SheetHeightMm - 2 * margin + 1e-7)
                continue;

            int denseRowOff = mm.NonEmptyRows.Length > 0 ? mm.NonEmptyRows[0].RowOffset : 0;
            int denseRowPop = mm.NonEmptyRows.Length > 0 ? mm.NonEmptyRows[0].PopCount : 0;
            if (existingVec.Count > 0)
            {
                if (maxRowFree < denseRowPop) continue;
                long mmCells = 0;
                for (int ri = 0; ri < mm.NonEmptyRows.Length; ri++)
                    mmCells += mm.NonEmptyRows[ri].PopCount;
                if (freeCells < mmCells) continue;
            }

            int maxGx = gridW - mm.WidthCells;
            int maxGy = gridH - mm.HeightCells;
            int scanMaxGx = Math.Min(maxGx, Math.Max(0, grid.MaxUsedGx + 2));
            int scanMaxGy = Math.Min(maxGy, Math.Max(0, grid.MaxUsedGy + 2));
            int step = (mm.WidthCells >= 12 && mm.HeightCells >= 12) ? 2 : 1;
            int rejects = 0;
            int maxVectorRejects = exhaustiveScan
                ? (mm.WidthCells * mm.HeightCells <= 1600 ? 28 : 16)
                : (mm.WidthCells * mm.HeightCells <= 2500 ? 40 : 22);

            bool TryCellOrFineStep(int candGx, int candGy, out NestingPlacement candPl)
            {
                if (step > 1)
                {
                    int bGx = candGx, bGy = candGy;
                    if (bGx > 0 && !grid.Collides(mm, bGx - 1, bGy)) bGx--;
                    if (bGy > 0 && !grid.Collides(mm, bGx, bGy - 1)) bGy--;
                    if (bGx != candGx || bGy != candGy)
                        return TryFinalizeCandidate(item, sheetIndex, angle, mirrored, bGx, bGy,
                            cellMm, options, maxAllowedX, maxAllowedY, sep, entry,
                            existingVec, existingPlacements, out candPl);
                }
                return TryFinalizeCandidate(item, sheetIndex, angle, mirrored, candGx, candGy,
                    cellMm, options, maxAllowedX, maxAllowedY, sep, entry,
                    existingVec, existingPlacements, out candPl);
            }

            if (policy == ScanPolicy.LeftBottom)
            {
                int xEnd = Math.Min(scanMaxGx, Math.Max(0, bestBoundMaxGx - mm.WidthCells));
                for (int gx = 0; gx <= xEnd; gx = (gx < xEnd && gx + step > xEnd) ? xEnd : gx + step)
                {
                    for (int gy = 0; gy <= scanMaxGy; gy = (gy < scanMaxGy && gy + step > scanMaxGy) ? scanMaxGy : gy + step)
                    {
                        if (grid.RowFreeCount[gy + denseRowOff] < denseRowPop) continue;
                        if (grid.Collides(mm, gx, gy)) continue;
                        if (TryCellOrFineStep(gx, gy, out var candPl))
                        {
                            double newMaxX = Math.Max(curMaxX, candPl.OriginX + entry.Bounds.Width);
                            double openAdj = preferOpenPocket ? -entry.OpenPocketScore * 500.0 : 0.0;
                            double score = newMaxX * 100000.0 + candPl.OriginY * 10.0 + candPl.OriginX * 0.01 + (isOrtho ? 0.0 : orthoPenalty) + openAdj;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestPlacement = candPl;
                                bestEntry = entry;
                                int candMaxGx = (int)Math.Ceiling((newMaxX - margin) / cellMm) + 2;
                                if (candMaxGx < bestBoundMaxGx) bestBoundMaxGx = candMaxGx;
                            }
                            goto NextOrientation;
                        }
                        if (++rejects >= maxVectorRejects) goto NextOrientation;
                        if ((rejects & 1) == 0 && gy + step * 2 < scanMaxGy) gy += step * 2;
                    }
                }
            }
            else if (policy == ScanPolicy.BottomLeft)
            {
                int yEnd = Math.Min(scanMaxGy, Math.Max(0, bestBoundMaxGy - mm.HeightCells));
                for (int gy = 0; gy <= yEnd; gy = (gy < yEnd && gy + step > yEnd) ? yEnd : gy + step)
                {
                    if (grid.RowFreeCount[gy + denseRowOff] < denseRowPop) continue;
                    for (int gx = 0; gx <= scanMaxGx; gx = (gx < scanMaxGx && gx + step > scanMaxGx) ? scanMaxGx : gx + step)
                    {
                        if (grid.Collides(mm, gx, gy)) continue;
                        if (TryCellOrFineStep(gx, gy, out var candPl))
                        {
                            double newMaxY = Math.Max(curMaxY, candPl.OriginY + entry.Bounds.Height);
                            double openAdj = preferOpenPocket ? -entry.OpenPocketScore * 500.0 : 0.0;
                            double score = newMaxY * 100000.0 + candPl.OriginX * 10.0 + candPl.OriginY * 0.01 + (isOrtho ? 0.0 : orthoPenalty) + openAdj;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestPlacement = candPl;
                                bestEntry = entry;
                                int candMaxGy = (int)Math.Ceiling((newMaxY - margin) / cellMm) + 2;
                                if (candMaxGy < bestBoundMaxGy) bestBoundMaxGy = candMaxGy;
                            }
                            goto NextOrientation;
                        }
                        if (++rejects >= maxVectorRejects) goto NextOrientation;
                        if ((rejects & 3) == 0 && gx + step < scanMaxGx) gx += step;
                    }
                }
            }
            else
            {
                int rowHits = 0;
                for (int gy = 0; gy <= scanMaxGy; gy = (gy < scanMaxGy && gy + step > scanMaxGy) ? scanMaxGy : gy + step)
                {
                    if (grid.RowFreeCount[gy + denseRowOff] < denseRowPop) continue;
                    double estY = Math.Max(curMaxY, margin + gy * cellMm + entry.Bounds.Height);
                    for (int gx = 0; gx <= scanMaxGx; gx = (gx < scanMaxGx && gx + step > scanMaxGx) ? scanMaxGx : gx + step)
                    {
                        double estX = Math.Max(curMaxX, margin + gx * cellMm + entry.Bounds.Width);
                        double lowerBound = policy == ScanPolicy.CompactEnvelope
                            ? estX * estY
                            : (estX + estY) * 1000.0;
                        if (lowerBound > bestScore + cellMm * (curMaxX + curMaxY)) break;

                        if (grid.Collides(mm, gx, gy)) continue;
                        if (TryCellOrFineStep(gx, gy, out var candPl))
                        {
                            double nx = Math.Max(curMaxX, candPl.OriginX + entry.Bounds.Width);
                            double ny = Math.Max(curMaxY, candPl.OriginY + entry.Bounds.Height);
                            double orthoBias = isOrtho ? 0.0 : (allowObliqueFreedom
                                ? (policy == ScanPolicy.CompactEnvelope ? 0.05 * (nx + ny) : 50.0)
                                : (policy == ScanPolicy.CompactEnvelope ? 2.5 * (nx + ny) : 2500.0));
                            double openAdj = preferOpenPocket
                                ? -entry.OpenPocketScore * (policy == ScanPolicy.CompactEnvelope ? 120.0 : 50.0)
                                : 0.0;
                            double score = (policy == ScanPolicy.CompactEnvelope
                                ? nx * ny + candPl.OriginY * 0.001 + candPl.OriginX * 0.0001
                                : (nx + ny) * 1000.0 + candPl.OriginX * 0.01 + candPl.OriginY * 0.001) + orthoBias + openAdj;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestPlacement = candPl;
                                bestEntry = entry;
                            }
                            if (candPl.OriginX + entry.Bounds.Width <= curMaxX + 1e-3 &&
                                candPl.OriginY + entry.Bounds.Height <= curMaxY + 1e-3)
                                goto NextOrientation;
                            if (++rowHits >= 10) goto NextOrientation;
                            break;
                        }
                        if (++rejects >= maxVectorRejects) goto NextOrientation;
                    }
                }
            }
        NextOrientation:;
        }

        return bestPlacement != null && bestEntry != null;
    }

    private static NestingResult? PackSingle(
        InstanceItem[] sequence,
        ScanPolicy policy,
        int angleShift,
        NestingOptions options,
        double cellMm,
        int gridW,
        int gridH,
        RasterCache cache,
        Dictionary<PartDefinition, (double Angle, bool Mirrored)[]> orientationsByPart,
        bool allowObliqueFreedom,
        bool preferOpenPocket,
        Stopwatch sw,
        TimeSpan budget,
        CancellationToken token)
    {
        var result = new NestingResult { Options = options };
        var grids = new List<SheetGrid>();
        var freeStats = new List<(long FreeCells, int MaxRowFree)>();
        var curMaxPerSheet = new List<(double MaxX, double MaxY)>();
        var placedPerSheet = new List<List<PlacedVector>>();
        var placementsPerSheet = new List<List<NestingPlacement>>();

        double margin = options.MarginMm;

        for (int idx = 0; idx < sequence.Length; idx++)
        {
            token.ThrowIfCancellationRequested();
            if (idx > 0 && sw.Elapsed >= budget) return null;

            var item = sequence[idx];
            var baseOris = orientationsByPart[item.Part];

            bool placed = false;
            for (int sheetIndex = 0; sheetIndex <= result.Sheets.Count; sheetIndex++)
            {
                if (sheetIndex == result.Sheets.Count)
                {
                    result.Sheets.Add(new NestingSheet { Index = sheetIndex });
                    grids.Add(new SheetGrid(gridW, gridH));
                    freeStats.Add(((long)gridW * gridH, gridW));
                    curMaxPerSheet.Add((margin, margin));
                    placedPerSheet.Add(new List<PlacedVector>());
                    placementsPerSheet.Add(new List<NestingPlacement>());
                }

                var grid = grids[sheetIndex];
                var (freeCells, maxRowFree) = freeStats[sheetIndex];
                var (curMaxX, curMaxY) = curMaxPerSheet[sheetIndex];
                var existingVec = placedPerSheet[sheetIndex];
                var existingPlacements = placementsPerSheet[sheetIndex];

                if (TryPlaceOnSingleSheetGrid(
                    item, sheetIndex, policy, angleShift, baseOris, options,
                    cellMm, gridW, gridH, cache, grid, freeCells, maxRowFree,
                    existingVec, existingPlacements, curMaxX, curMaxY,
                    allowObliqueFreedom, preferOpenPocket, exhaustiveScan: false, budget,
                    out var bestPlacement, out var bestEntry, sw) &&
                    bestPlacement != null && bestEntry != null)
                {
                    result.Sheets[sheetIndex].Placements.Add(bestPlacement);
                    existingPlacements.Add(bestPlacement);
                    var pb = new Bounds2D(bestPlacement.OriginX, bestPlacement.OriginY,
                        bestPlacement.OriginX + bestEntry.Bounds.Width,
                        bestPlacement.OriginY + bestEntry.Bounds.Height);
                    existingVec.Add(new PlacedVector
                    {
                        Placement = bestPlacement,
                        Bounds = pb,
                        BufferedWorld = Translate(bestEntry.BufferedProxy, bestPlacement.OriginX, bestPlacement.OriginY)
                    });
                    curMaxPerSheet[sheetIndex] = (Math.Max(curMaxX, pb.MaxX), Math.Max(curMaxY, pb.MaxY));
                    int stampGx = (int)Math.Round((bestPlacement.OriginX - margin) / cellMm) + bestEntry.StampMask.OffsetGx;
                    int stampGy = (int)Math.Round((bestPlacement.OriginY - margin) / cellMm) + bestEntry.StampMask.OffsetGy;
                    grid.Stamp(bestEntry.StampMask, stampGx, stampGy);
                    RefreshGridStats(grid, gridH, out long nextFree, out int nextRowFree);
                    freeStats[sheetIndex] = (nextFree, nextRowFree);
                    placed = true;
                    break;
                }

                if (existingVec.Count == 0)
                {
                    result.Sheets.RemoveAt(sheetIndex);
                    grids.RemoveAt(sheetIndex);
                    freeStats.RemoveAt(sheetIndex);
                    curMaxPerSheet.RemoveAt(sheetIndex);
                    placedPerSheet.RemoveAt(sheetIndex);
                    placementsPerSheet.RemoveAt(sheetIndex);
                    return null;
                }
            }

            if (!placed) return null;
        }

        return result;
    }

    private static bool TryFinalizeCandidate(
        InstanceItem item,
        int sheetIndex,
        double angle,
        bool mirrored,
        int gx,
        int gy,
        double cellMm,
        NestingOptions options,
        double maxAllowedX,
        double maxAllowedY,
        double sep,
        PartRasterEntry entry,
        List<PlacedVector> existingVec,
        List<NestingPlacement> existingPlacements,
        out NestingPlacement finalized)
    {
        double margin = options.MarginMm;
        double x0 = Math.Min(margin + gx * cellMm, maxAllowedX - entry.Bounds.Width);
        double y0 = Math.Min(margin + gy * cellMm, maxAllowedY - entry.Bounds.Height);
        if (x0 < margin - 1e-6 || y0 < margin - 1e-6)
        {
            finalized = null!;
            return false;
        }

        if (existingVec.Count == 0)
        {
            var p0 = new NestingPlacement(item.Part, item.InstanceIndex, margin, margin, sheetIndex, angle, mirrored);
            if (LayoutSafety.CanPlaceFast(p0, existingPlacements, options))
            {
                finalized = p0;
                return true;
            }
            finalized = null!;
            return false;
        }

        // Gather only neighbors whose expanded bbox can touch [x0 - 1.5*cell, x0 + w + 1.5*cell]
        double pad = sep + cellMm * 1.5;
        double qMinX = x0 - pad, qMinY = y0 - pad;
        double qMaxX = x0 + entry.Bounds.Width + pad, qMaxY = y0 + entry.Bounds.Height + pad;
        var neighbors = new List<PlacedVector>(6);
        for (int i = 0; i < existingVec.Count; i++)
        {
            var nb = existingVec[i];
            if (nb.Bounds.MaxX >= qMinX && nb.Bounds.MinX <= qMaxX &&
                nb.Bounds.MaxY >= qMinY && nb.Bounds.MinY <= qMaxY)
                neighbors.Add(nb);
        }

        bool FitsAt(double px, double py)
        {
            if (px < margin - 1e-7 || py < margin - 1e-7 ||
                px + entry.Bounds.Width > maxAllowedX + 1e-7 ||
                py + entry.Bounds.Height > maxAllowedY + 1e-7)
                return false;
            if (neighbors.Count == 0) return true;
            var world = Translate(entry.MovingProxy, px, py);
            for (int i = 0; i < neighbors.Count; i++)
            {
                var nb = neighbors[i];
                if (px + entry.Bounds.Width + sep < nb.Bounds.MinX || nb.Bounds.MaxX + sep < px ||
                    py + entry.Bounds.Height + sep < nb.Bounds.MinY || nb.Bounds.MaxY + sep < py)
                    continue;
                if (Clipper.Intersect(world, nb.BufferedWorld, FillRule.NonZero).Count > 0)
                    return false;
            }
            return true;
        }

        double vx = x0, vy = y0;
        if (!FitsAt(vx, vy))
        {
            // Resolve minor sub-cell quantization grazes
            bool recovered = false;
            double h = cellMm * 0.5;
            foreach (var (dx, dy) in new[] { (h, 0.0), (0.0, h), (cellMm, 0.0), (0.0, cellMm), (h, h) })
            {
                if (FitsAt(x0 + dx, y0 + dy))
                {
                    vx = x0 + dx;
                    vy = y0 + dy;
                    recovered = true;
                    break;
                }
            }
            if (!recovered)
            {
                finalized = null!;
                return false;
            }
        }

        // Sub-cell slide-in toward -X and -Y so adjacent parts seat flush to exact GapMm
        if (vx > margin + 0.05)
        {
            double lo = Math.Max(margin, vx - cellMm * 1.15);
            double hi = vx;
            if (FitsAt(lo, vy))
            {
                vx = lo;
            }
            else
            {
                for (int s = 0; s < 4; s++)
                {
                    double mid = (lo + hi) * 0.5;
                    if (FitsAt(mid, vy)) hi = mid;
                    else lo = mid;
                }
                vx = hi;
            }
        }
        if (vy > margin + 0.05)
        {
            double lo = Math.Max(margin, vy - cellMm * 1.15);
            double hi = vy;
            if (FitsAt(vx, lo))
            {
                vy = lo;
            }
            else
            {
                for (int s = 0; s < 4; s++)
                {
                    double mid = (lo + hi) * 0.5;
                    if (FitsAt(vx, mid)) hi = mid;
                    else lo = mid;
                }
                vy = hi;
            }
        }

        var cand = new NestingPlacement(item.Part, item.InstanceIndex, vx, vy, sheetIndex, angle, mirrored);
        if (LayoutSafety.CanPlaceFast(cand, existingPlacements, options))
        {
            finalized = cand;
            return true;
        }

        // Tiny back-off if 96-vertex proxy was 0.05mm tighter than 0.01mm curve validation
        foreach (var (dx, dy) in new[] { (0.2, 0.0), (0.0, 0.2), (0.2, 0.2) })
        {
            var backed = cand with { OriginX = vx + dx, OriginY = vy + dy };
            if (LayoutSafety.CanPlaceFast(backed, existingPlacements, options))
            {
                finalized = backed;
                return true;
            }
        }

        finalized = null!;
        return false;
    }

    private static Paths64 Translate(Paths64 paths, double dx, double dy)
    {
        long ix = checked((long)Math.Round(dx * Scale));
        long iy = checked((long)Math.Round(dy * Scale));
        var res = new Paths64(paths.Count);
        foreach (var path in paths)
        {
            var dst = new Path64(path.Count);
            foreach (var pt in path)
                dst.Add(new Point64(pt.X + ix, pt.Y + iy));
            res.Add(dst);
        }
        return res;
    }
}
