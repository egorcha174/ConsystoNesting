namespace Consysto.Nesting.Core;

/// <summary>
/// Common-edge ("Coedge", совмещённый рез) geometry, reproducing CypCut's behaviour from reference projects:
/// parts are placed with a gap of exactly 2 × kerf compensation; each outer contour is offset outward by the kerf
/// (convex corners become arcs R = kerf), so neighbouring offset loops coincide on the shared edge.
/// The combined outside boundary is cut first; internal shared edges are cut last to keep the parts connected.
/// Resulting loops/chains are emitted counter-clockwise like CypCut does, and carry baked kerf (kerf flag disabled).
/// </summary>
public static class CoedgeCam
{
    public const double SharedTolMm = 0.02;

    private readonly record struct Seg(double Ax, double Ay, double Bx, double By, double Bulge,
        double TsX, double TsY, double TeX, double TeY);

    /// <summary>Offsets a clockwise closed bulge polyline: positive <paramref name="k"/> expands outward, negative contracts inward (returns CW ring) or null if degenerate.</summary>
    public static List<(double X, double Y, double Bulge)>? OffsetClosedCw(IReadOnlyList<(double X, double Y, double Bulge)> cw, double k)
    {
        var segs = BuildSegs(cw);
        int n = segs.Count;
        if (n < 2 || Math.Abs(k) <= 1e-6) return n >= 2 ? cw.ToList() : null;

        var starts = new (double X, double Y)[n];
        var ends = new (double X, double Y)[n];
        for (int i = 0; i < n; i++)
        {
            var s = segs[i];
            starts[i] = (s.Ax - s.TsY * k, s.Ay + s.TsX * k);
            ends[i] = (s.Bx - s.TeY * k, s.By + s.TeX * k);
        }

        var cornerBulge = new double?[n];
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            var a = segs[i]; var b = segs[j];
            double cross = a.TeX * b.TsY - a.TeY * b.TsX;
            double dot = a.TeX * b.TsX + a.TeY * b.TsY;
            double phi = Math.Atan2(cross, dot);
            if (Math.Abs(phi) < 1e-6) continue;
            if (phi * k < 0)
            {
                // Offset expands this corner: connect adjacent offset entities with an arc around the original vertex.
                cornerBulge[i] = Math.Tan(phi / 4.0);
            }
            else
            {
                // Concave corner: trim both offset entities to the intersection of their tangent lines.
                if (TryIntersect(ends[i], (a.TeX, a.TeY), starts[j], (b.TsX, b.TsY), out var x))
                {
                    ends[i] = x;
                    starts[j] = x;
                }
            }
        }

        var res = new List<(double X, double Y, double Bulge)>(n * 2);
        for (int i = 0; i < n; i++)
        {
            res.Add((starts[i].X, starts[i].Y, segs[i].Bulge));
            if (cornerBulge[i] is { } cb)
                res.Add((ends[i].X, ends[i].Y, cb));
        }
        return Dedup(res);
    }

    /// <summary>
    /// Symmetrically snaps near-coincident straight edges of compensated neighbouring rings onto their midpoint line.
    /// This removes small numeric/layout discrepancies before one member's shared edge is removed from the CAM path.
    /// </summary>
    public static List<List<(double X, double Y, double Bulge)>> SnapSharedEdges(
        IReadOnlyList<IReadOnlyList<(double X, double Y, double Bulge)>> rings)
    {
        var result = rings.Select(r => r.ToList()).ToList();
        var shiftX = rings.Select(r => new double[r.Count]).ToArray();
        var shiftY = rings.Select(r => new double[r.Count]).ToArray();
        var shiftCount = rings.Select(r => new int[r.Count]).ToArray();

        for (int aRing = 0; aRing < rings.Count; aRing++)
        for (int bRing = aRing + 1; bRing < rings.Count; bRing++)
        {
            var a = rings[aRing];
            var b = rings[bRing];
            if (a.Count < 2 || b.Count < 2) continue;
            for (int ai = 0; ai < a.Count; ai++)
            {
                var a0 = a[ai];
                var a1 = a[(ai + 1) % a.Count];
                if (Math.Abs(a0.Bulge) > 1e-9) continue;
                double adx = a1.X - a0.X, ady = a1.Y - a0.Y;
                double aLen = Math.Sqrt(adx * adx + ady * ady);
                if (aLen < 1e-6) continue;
                double ux = adx / aLen, uy = ady / aLen;
                double nx = -uy, ny = ux;

                for (int bi = 0; bi < b.Count; bi++)
                {
                    var b0 = b[bi];
                    var b1 = b[(bi + 1) % b.Count];
                    if (Math.Abs(b0.Bulge) > 1e-9) continue;
                    double bdx = b1.X - b0.X, bdy = b1.Y - b0.Y;
                    double bLen = Math.Sqrt(bdx * bdx + bdy * bdy);
                    if (bLen < 1e-6) continue;
                    double vx = bdx / bLen, vy = bdy / bLen;
                    if (Math.Abs(ux * vy - uy * vx) > 1e-4 || Math.Abs(ux * vx + uy * vy) < 0.9999) continue;

                    double d0 = (b0.X - a0.X) * nx + (b0.Y - a0.Y) * ny;
                    double d1 = (b1.X - a0.X) * nx + (b1.Y - a0.Y) * ny;
                    if (Math.Abs(d0 - d1) > SharedTolMm || Math.Max(Math.Abs(d0), Math.Abs(d1)) > SharedTolMm) continue;

                    double t0 = (b0.X - a0.X) * ux + (b0.Y - a0.Y) * uy;
                    double t1 = (b1.X - a0.X) * ux + (b1.Y - a0.Y) * uy;
                    double overlap = Math.Min(aLen, Math.Max(t0, t1)) - Math.Max(0, Math.Min(t0, t1));
                    if (overlap <= 0.05) continue;

                    // Move both sides by half the discrepancy so neither part is privileged as the master.
                    double half = (d0 + d1) * 0.25;
                    double ax = nx * half, ay = ny * half;
                    double bx = -ax, by = -ay;
                    shiftX[aRing][ai] += ax; shiftY[aRing][ai] += ay; shiftCount[aRing][ai]++;
                    int aNext = (ai + 1) % a.Count;
                    shiftX[aRing][aNext] += ax; shiftY[aRing][aNext] += ay; shiftCount[aRing][aNext]++;
                    shiftX[bRing][bi] += bx; shiftY[bRing][bi] += by; shiftCount[bRing][bi]++;
                    int bNext = (bi + 1) % b.Count;
                    shiftX[bRing][bNext] += bx; shiftY[bRing][bNext] += by; shiftCount[bRing][bNext]++;
                }
            }
        }

        for (int r = 0; r < result.Count; r++)
        for (int i = 0; i < result[r].Count; i++)
        {
            int count = shiftCount[r][i];
            if (count == 0) continue;
            var p = result[r][i];
            result[r][i] = (p.X + shiftX[r][i] / count, p.Y + shiftY[r][i] / count, p.Bulge);
        }
        return result;
    }

    /// <summary>
    /// Finds coincident straight intervals between compensated rings. Each shared interval
    /// is returned once as an open two-point path for the final separation cut.
    /// </summary>
    public static List<List<(double X, double Y, double Bulge)>> CollectSharedEdges(
        IReadOnlyList<IReadOnlyList<(double X, double Y, double Bulge)>> rings)
    {
        var merged = new List<(double X1, double Y1, double X2, double Y2)>();
        for (int aRing = 0; aRing < rings.Count; aRing++)
        for (int bRing = aRing + 1; bRing < rings.Count; bRing++)
        {
            var aSegs = BuildSegs(rings[aRing]);
            var bSegs = BuildSegs(rings[bRing]);
            foreach (var a in aSegs)
            {
                if (Math.Abs(a.Bulge) > 1e-9) continue;
                double adx = a.Bx - a.Ax, ady = a.By - a.Ay;
                double aLen = Math.Sqrt(adx * adx + ady * ady);
                if (aLen < 1e-6) continue;
                double ux = adx / aLen, uy = ady / aLen;
                double nx = -uy, ny = ux;

                foreach (var b in bSegs)
                {
                    if (Math.Abs(b.Bulge) > 1e-9) continue;
                    double bdx = b.Bx - b.Ax, bdy = b.By - b.Ay;
                    double bLen = Math.Sqrt(bdx * bdx + bdy * bdy);
                    if (bLen < 1e-6) continue;
                    double vx = bdx / bLen, vy = bdy / bLen;
                    if (Math.Abs(ux * vy - uy * vx) > 1e-4 || Math.Abs(ux * vx + uy * vy) < 0.9999) continue;

                    double d0 = (b.Ax - a.Ax) * nx + (b.Ay - a.Ay) * ny;
                    double d1 = (b.Bx - a.Ax) * nx + (b.By - a.Ay) * ny;
                    if (Math.Abs(d0 - d1) > SharedTolMm || Math.Max(Math.Abs(d0), Math.Abs(d1)) > SharedTolMm) continue;

                    double t0 = (b.Ax - a.Ax) * ux + (b.Ay - a.Ay) * uy;
                    double t1 = (b.Bx - a.Ax) * ux + (b.By - a.Ay) * uy;
                    double lo = Math.Max(0, Math.Min(t0, t1));
                    double hi = Math.Min(aLen, Math.Max(t0, t1));
                    if (hi - lo <= 0.05) continue;

                    double x1 = a.Ax + ux * lo, y1 = a.Ay + uy * lo;
                    double x2 = a.Ax + ux * hi, y2 = a.Ay + uy * hi;
                    bool absorbed = false;
                    for (int m = 0; m < merged.Count; m++)
                    {
                        var old = merged[m];
                        double odx = old.X2 - old.X1, ody = old.Y2 - old.Y1;
                        double oldLen = Math.Sqrt(odx * odx + ody * ody);
                        if (oldLen < 1e-6) continue;
                        double ox = odx / oldLen, oy = ody / oldLen;
                        if (Math.Abs(ux * oy - uy * ox) > 1e-4 || Math.Abs(ux * ox + uy * oy) < 0.9999) continue;
                        double dist0 = Math.Abs((x1 - old.X1) * oy - (y1 - old.Y1) * ox);
                        double dist1 = Math.Abs((x2 - old.X1) * oy - (y2 - old.Y1) * ox);
                        if (Math.Max(dist0, dist1) > SharedTolMm) continue;
                        double q0 = (x1 - old.X1) * ox + (y1 - old.Y1) * oy;
                        double q1 = (x2 - old.X1) * ox + (y2 - old.Y1) * oy;
                        double newLo = Math.Min(q0, q1), newHi = Math.Max(q0, q1);
                        if (newLo > oldLen + 0.05 || newHi < -0.05) continue;
                        double mergedLo = Math.Min(0, newLo), mergedHi = Math.Max(oldLen, newHi);
                        merged[m] = (old.X1 + ox * mergedLo, old.Y1 + oy * mergedLo,
                            old.X1 + ox * mergedHi, old.Y1 + oy * mergedHi);
                        absorbed = true;
                        break;
                    }
                    if (!absorbed) merged.Add((x1, y1, x2, y2));
                }
            }
        }

        return merged
            .Where(s => Math.Sqrt((s.X2 - s.X1) * (s.X2 - s.X1) + (s.Y2 - s.Y1) * (s.Y2 - s.Y1)) > 0.05)
            .Select(s => new List<(double X, double Y, double Bulge)> { (s.X1, s.Y1, 0), (s.X2, s.Y2, 0) })
            .ToList();
    }

    /// <summary>
    /// Joins oriented exterior fragments into one or more closed loops. Returns null when
    /// the endpoints cannot be connected safely; callers can then emit the fragments open.
    /// </summary>
    public static List<List<(double X, double Y, double Bulge)>>? AssembleClosedBoundaryLoops(
        IReadOnlyList<List<(double X, double Y, double Bulge)>> chains,
        double endpointToleranceMm = 0.05)
    {
        var remaining = chains.Where(c => c.Count >= 2).Select(c => c.ToList()).ToList();
        var loops = new List<List<(double X, double Y, double Bulge)>>();
        while (remaining.Count > 0)
        {
            var current = remaining[0];
            remaining.RemoveAt(0);
            int guard = 0;
            while (current.Count >= 2 &&
                   Math.Sqrt((current[^1].X - current[0].X) * (current[^1].X - current[0].X) +
                             (current[^1].Y - current[0].Y) * (current[^1].Y - current[0].Y)) > endpointToleranceMm)
            {
                if (++guard > chains.Count + 2) return null;
                int bestIndex = -1;
                bool reverse = false;
                double bestDistance = endpointToleranceMm + 1e-9;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var candidate = remaining[i];
                    double dStart = Math.Sqrt((current[^1].X - candidate[0].X) * (current[^1].X - candidate[0].X) +
                                              (current[^1].Y - candidate[0].Y) * (current[^1].Y - candidate[0].Y));
                    double dEnd = Math.Sqrt((current[^1].X - candidate[^1].X) * (current[^1].X - candidate[^1].X) +
                                            (current[^1].Y - candidate[^1].Y) * (current[^1].Y - candidate[^1].Y));
                    if (dStart < bestDistance)
                    {
                        bestDistance = dStart;
                        bestIndex = i;
                        reverse = false;
                    }
                    if (dEnd < bestDistance)
                    {
                        bestDistance = dEnd;
                        bestIndex = i;
                        reverse = true;
                    }
                }
                if (bestIndex < 0) return null;
                var next = remaining[bestIndex];
                remaining.RemoveAt(bestIndex);
                if (reverse) next = ReverseOpen(next);
                current[^1] = (current[^1].X, current[^1].Y, next[0].Bulge);
                for (int i = 1; i < next.Count; i++) current.Add(next[i]);
            }

            if (current.Count < 3) return null;
            current.RemoveAt(current.Count - 1); // remove the duplicated closing point
            loops.Add(Dedup(current));
        }
        return loops.Count > 0 ? loops : null;
    }
    /// <summary>
    /// Removes from CW ring <paramref name="ring"/> every straight piece collinear with and overlapping a straight segment of
    /// <paramref name="alreadyCut"/>. Returns null when nothing is shared (ring must be cut entirely);
    /// otherwise returns the remaining open chains (in CW order, last point bulge = 0).
    /// </summary>
    public static List<List<(double X, double Y, double Bulge)>>? SubtractSharedEdges(
        IReadOnlyList<(double X, double Y, double Bulge)> ring,
        IReadOnlyList<IReadOnlyList<(double X, double Y, double Bulge)>> alreadyCut)
    {
        var segs = BuildSegs(ring);
        int n = segs.Count;
        if (n == 0) return null;
        var cutLines = new List<Seg>();
        foreach (var r in alreadyCut)
            cutLines.AddRange(BuildSegs(r).Where(s => Math.Abs(s.Bulge) < 1e-9));

        var kept = new List<(int Seg, double T0, double T1)>();
        bool anyRemoved = false;
        for (int i = 0; i < n; i++)
        {
            var s = segs[i];
            if (Math.Abs(s.Bulge) >= 1e-9) { kept.Add((i, 0, 1)); continue; }
            double dx = s.Bx - s.Ax, dy = s.By - s.Ay;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) continue;
            double ux = dx / len, uy = dy / len;
            var removed = new List<(double A, double B)>();
            foreach (var c in cutLines)
            {
                double d1 = Math.Abs((c.Ax - s.Ax) * uy - (c.Ay - s.Ay) * ux);
                double d2 = Math.Abs((c.Bx - s.Ax) * uy - (c.By - s.Ay) * ux);
                if (d1 > SharedTolMm || d2 > SharedTolMm) continue;
                double t1 = ((c.Ax - s.Ax) * ux + (c.Ay - s.Ay) * uy) / len;
                double t2 = ((c.Bx - s.Ax) * ux + (c.By - s.Ay) * uy) / len;
                double lo = Math.Max(0, Math.Min(t1, t2)), hi = Math.Min(1, Math.Max(t1, t2));
                if ((hi - lo) * len > 0.05) removed.Add((lo, hi));
            }
            if (removed.Count == 0) { kept.Add((i, 0, 1)); continue; }
            anyRemoved = true;
            removed.Sort((p, q) => p.A.CompareTo(q.A));
            double cur = 0;
            foreach (var (a, b) in removed)
            {
                if (a * len > cur * len + 0.05) kept.Add((i, cur, a));
                cur = Math.Max(cur, b);
            }
            if ((1 - cur) * len > 0.05) kept.Add((i, cur, 1));
        }
        if (!anyRemoved) return null;
        if (kept.Count == 0) return new List<List<(double X, double Y, double Bulge)>>();

        const double eps = 1e-6;
        bool Contig((int Seg, double T0, double T1) p, (int Seg, double T0, double T1) q) =>
            q.Seg == (p.Seg + 1) % n && p.T1 >= 1 - eps && q.T0 <= eps
            || q.Seg == p.Seg && Math.Abs(q.T0 - p.T1) < eps;

        int startIdx = 0;
        for (int i = 0; i < kept.Count; i++)
        {
            var prev = kept[(i - 1 + kept.Count) % kept.Count];
            if (!Contig(prev, kept[i])) { startIdx = i; break; }
        }

        var chains = new List<List<(double X, double Y, double Bulge)>>();
        List<(int Seg, double T0, double T1)>? run = null;
        for (int c = 0; c < kept.Count; c++)
        {
            var piece = kept[(startIdx + c) % kept.Count];
            if (run == null || !Contig(run[^1], piece))
            {
                if (run != null) chains.Add(RunToPoints(run, segs));
                run = new List<(int Seg, double T0, double T1)>();
            }
            run.Add(piece);
        }
        if (run != null) chains.Add(RunToPoints(run, segs));
        return chains.Where(ch => ch.Count >= 2).ToList();
    }

    /// <summary>Reverses a closed ring, keeping vertex 0 first: R_j = P_(n-j)%n.</summary>
    public static List<(double X, double Y, double Bulge)> ReverseClosed(IReadOnlyList<(double X, double Y, double Bulge)> p)
    {
        int n = p.Count;
        var r = new List<(double X, double Y, double Bulge)>(n);
        for (int j = 0; j < n; j++)
        {
            var v = p[(n - j) % n];
            r.Add((v.X, v.Y, -p[n - 1 - j].Bulge));
        }
        return r;
    }

    /// <summary>Reverses an open chain (last vertex bulge is 0).</summary>
    public static List<(double X, double Y, double Bulge)> ReverseOpen(IReadOnlyList<(double X, double Y, double Bulge)> p)
    {
        int last = p.Count - 1;
        var r = new List<(double X, double Y, double Bulge)>(p.Count);
        for (int m = 0; m <= last; m++)
        {
            var v = p[last - m];
            double b = m < last ? -p[last - m - 1].Bulge : 0.0;
            r.Add((v.X, v.Y, b));
        }
        return r;
    }

    private static List<(double X, double Y, double Bulge)> RunToPoints(List<(int Seg, double T0, double T1)> run, List<Seg> segs)
    {
        var pts = new List<(double X, double Y, double Bulge)>();
        foreach (var (si, t0, t1) in run)
        {
            var s = segs[si];
            var a = Lerp(s, t0);
            if (pts.Count > 0)
            {
                var lp = pts[^1];
                if (Math.Abs(lp.X - a.X) < 1e-9 && Math.Abs(lp.Y - a.Y) < 1e-9) pts.RemoveAt(pts.Count - 1);
            }
            pts.Add((a.X, a.Y, s.Bulge));
            var b = Lerp(s, t1);
            pts.Add((b.X, b.Y, 0));
        }
        return pts;
    }

    private static (double X, double Y) Lerp(Seg s, double t) =>
        t <= 0 ? (s.Ax, s.Ay) : t >= 1 ? (s.Bx, s.By) : (s.Ax + (s.Bx - s.Ax) * t, s.Ay + (s.By - s.Ay) * t);

    private static List<Seg> BuildSegs(IReadOnlyList<(double X, double Y, double Bulge)> p)
    {
        var list = new List<Seg>(p.Count);
        int n = p.Count;
        for (int i = 0; i < n; i++)
        {
            var a = p[i]; var b = p[(i + 1) % n];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) continue;
            double cx = dx / len, cy = dy / len;
            double theta = 4.0 * Math.Atan(a.Bulge);
            var ts = Rot(cx, cy, -theta / 2);
            var te = Rot(cx, cy, theta / 2);
            list.Add(new Seg(a.X, a.Y, b.X, b.Y, a.Bulge, ts.X, ts.Y, te.X, te.Y));
        }
        return list;
    }

    private static (double X, double Y) Rot(double x, double y, double a)
    {
        double c = Math.Cos(a), s = Math.Sin(a);
        return (x * c - y * s, x * s + y * c);
    }

    private static bool TryIntersect((double X, double Y) p, (double X, double Y) d, (double X, double Y) q, (double X, double Y) e, out (double X, double Y) x)
    {
        double den = d.X * e.Y - d.Y * e.X;
        x = default;
        if (Math.Abs(den) < 1e-12) return false;
        double t = ((q.X - p.X) * e.Y - (q.Y - p.Y) * e.X) / den;
        x = (p.X + d.X * t, p.Y + d.Y * t);
        return true;
    }

    private static List<(double X, double Y, double Bulge)> Dedup(List<(double X, double Y, double Bulge)> pts)
    {
        var r = new List<(double X, double Y, double Bulge)>(pts.Count);
        foreach (var p in pts)
        {
            if (r.Count > 0 && Math.Abs(r[^1].X - p.X) < 1e-7 && Math.Abs(r[^1].Y - p.Y) < 1e-7)
            {
                r[^1] = (r[^1].X, r[^1].Y, p.Bulge);
                continue;
            }
            r.Add(p);
        }
        if (r.Count > 1 && Math.Abs(r[^1].X - r[0].X) < 1e-7 && Math.Abs(r[^1].Y - r[0].Y) < 1e-7)
            r.RemoveAt(r.Count - 1);
        return r;
    }
}
