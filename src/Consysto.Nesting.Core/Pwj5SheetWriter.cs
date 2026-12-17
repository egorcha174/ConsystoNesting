using System.Buffers.Binary;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public enum Pwj5OriginCorner
{
    /// <summary>Origin at bottom-right of sheet: X in [-W..0], Y in [-H..0] (matches LaserCAD default).</summary>
    BottomRight = 0,
    /// <summary>Origin at top-left of sheet: X in [0..W], Y in [0..H].</summary>
    TopLeft = 1,
    /// <summary>Origin at bottom-left of sheet: X in [0..W], Y in [-H..0].</summary>
    BottomLeft = 2,
    /// <summary>Origin at top-right of sheet: X in [-W..0], Y in [0..H].</summary>
    TopRight = 3
}

public sealed record Pwj5ExportOptions(
    Pwj5OriginCorner OriginCorner = Pwj5OriginCorner.BottomRight,
    double CutSpeedMmS = 50.0,
    double CutPowerPct = 90.0,
    double EngraveSpeedMmS = 100.0,
    double EngravePowerPct = 20.0);

/// <summary>
/// Exports a validated nesting sheet to Trocen / LaserCAD .pwj5 binary format
/// (GDI+ PathData vector objects with cubic Bezier arcs/circles, 332-byte object metadata,
/// 255-entry layer table with CUT/ENGRAVE parameters, and v5 footer).
/// </summary>
public static class Pwj5SheetWriter
{
    private const int ObjectMetaSize = 332;
    private const int LayerCount = 255;
    private const int LayerEntrySize = 456;
    private const int FooterRecordCount = 200;
    private const int FooterRecordSize = 68;
    private const int FooterHeaderSize = 84;

    private sealed record Pwj5ObjectRecord(
        byte ObjectType,
        uint LayerIndex,
        List<(float X, float Y)> Points,
        List<byte> PointTypes);

    public static void Export(
        NestingResult result,
        int sheetIndex,
        string targetPath,
        PartNumberingOptions? numbering = null,
        IReadOnlyList<PartDefinition>? sourceParts = null,
        Pwj5ExportOptions? pwj5Options = null,
        RemnantCutOptions? remnantCut = null)
    {
        var sheet = result.Sheets.Single(s => s.Index == sheetIndex);
        if (sheet.Placements.Count == 0 && sheet.Graphics.Count == 0)
            throw new InvalidOperationException("Пустой лист.");
        if (!LayoutSafety.Validate(result, sheetIndex, out string reason))
            throw new InvalidDataException("Небезопасная раскладка: " + reason);

        var opts = pwj5Options ?? new Pwj5ExportOptions();
        var cleanCamOpts = new LaserCamOptions
        {
            EnableKerf = false,
            EnableLead = false,
            EnableMicrojoints = false,
            ExportBlocks = false
        };

        var labelCache = numbering?.Enabled == true
            ? PartNumberEngraver.BuildLayoutLabelCache(result, numbering, sourceParts)
            : null;

        var contours = new List<PreparedCamContour>();
        var blocks = LaserCamEngine.PrepareSheetBlocks(sheet, cleanCamOpts, labelCache);
        foreach (var block in blocks)
            contours.AddRange(block.Contours);

        double prevX = blocks.Count > 0 ? blocks[^1].ExitX : 0;
        double prevY = blocks.Count > 0 ? blocks[^1].ExitY : 0;
        var sheetOpts = result.OptionsFor(sheet);
        double sheetMaxDim = Math.Max(sheetOpts.SheetWidthMm, sheetOpts.SheetHeightMm);

        if (sheet.Graphics.Count > 0)
        {
            var gEls = new List<DxfElement>();
            foreach (var g in sheet.Graphics)
                gEls.AddRange(SheetGraphicGeometry.ToDxfElements(g));
            if (gEls.Count > 0)
                contours.AddRange(LaserCamEngine.PrepareElementSetContours(
                    gEls, cleanCamOpts, null, sheetMaxDim, ref prevX, ref prevY));
        }

        if (remnantCut?.Enabled == true)
        {
            var remnants = ProductionAnalysis.FindRectangularRemnants(
                sheet, sheetOpts, remnantCut.KerfAllowanceMm, remnantCut.MinimumRemnantDimensionMm);
            var remEls = ProductionAnalysis.BuildRemnantCutElements(remnants, remnantCut.TextHeightMm);
            if (remEls.Count > 0)
                contours.AddRange(LaserCamEngine.PrepareElementSetContours(
                    remEls, cleanCamOpts, null, sheetMaxDim, ref prevX, ref prevY));
        }

        if (contours.Count == 0)
            throw new InvalidOperationException("На листе нет контуров для экспорта в .pwj5.");

        var objects = new List<Pwj5ObjectRecord>(contours.Count);
        bool hasCut = false;
        bool hasEngrave = false;

        foreach (var c in contours)
        {
            var rec = ConvertContour(c, opts.OriginCorner, sheetOpts.SheetWidthMm, sheetOpts.SheetHeightMm);
            if (rec == null) continue;
            objects.Add(rec);
            if (rec.LayerIndex == 1) hasEngrave = true;
            else hasCut = true;
        }

        if (objects.Count == 0)
            throw new InvalidOperationException("На листе нет геометрии для экспорта в .pwj5.");

        bool created = false;
        try
        {
            using (var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var bw = new BinaryWriter(fs);
                WriteDocument(bw, objects, hasCut, hasEngrave, opts);
                bw.Flush();
            }

            // Self-verify binary structure and contour count by reading back
            var check = Pwj5ProjectReader.Load(targetPath);
            if (check.ContourCount == 0 || check.Project.Parts.Count == 0)
                throw new InvalidDataException("Контроль .pwj5 после записи не пройден.");
        }
        catch
        {
            if (created) try { File.Delete(targetPath); } catch { }
            throw;
        }
    }

    private static Pwj5ObjectRecord? ConvertContour(
        PreparedCamContour c,
        Pwj5OriginCorner origin,
        double sheetW,
        double sheetH)
    {
        uint layerIdx = string.Equals(c.Layer, "ENGRAVE", StringComparison.OrdinalIgnoreCase) ? 1u : 0u;
        var pts = new List<(float X, float Y)>();
        var types = new List<byte>();

        (float X, float Y) MapPoint(double x, double y) => origin switch
        {
            Pwj5OriginCorner.BottomRight => ((float)(x - sheetW), (float)(-y)),
            Pwj5OriginCorner.TopLeft => ((float)x, (float)(sheetH - y)),
            Pwj5OriginCorner.BottomLeft => ((float)x, (float)(-y)),
            Pwj5OriginCorner.TopRight => ((float)(x - sheetW), (float)(sheetH - y)),
            _ => ((float)(x - sheetW), (float)(-y))
        };

        if (c.IsCircle && c.CircleRadius > 1e-4)
        {
            const double kappa = 0.5522847498307934;
            double r = c.CircleRadius;
            double k = kappa * r;
            double cx = c.CircleX, cy = c.CircleY;

            // 4-quadrant cubic Bezier approximation of circle (13 points: MCCCCZ)
            var cartPts = new (double X, double Y)[13]
            {
                (cx + r, cy),
                (cx + r, cy + k),
                (cx + k, cy + r),
                (cx, cy + r),
                (cx - k, cy + r),
                (cx - r, cy + k),
                (cx - r, cy),
                (cx - r, cy - k),
                (cx - k, cy - r),
                (cx, cy - r),
                (cx + k, cy - r),
                (cx + r, cy - k),
                (cx + r, cy)
            };

            for (int i = 0; i < 13; i++)
            {
                pts.Add(MapPoint(cartPts[i].X, cartPts[i].Y));
                byte t = i == 0 ? (byte)0x00 : (i == 12 ? (byte)0x83 : (byte)0x03);
                types.Add(t);
            }

            return new Pwj5ObjectRecord(3, layerIdx, pts, types);
        }

        if (c.PolyPoints.Count < 2)
            return null;

        pts.Add(MapPoint(c.PolyPoints[0].X, c.PolyPoints[0].Y));
        types.Add(0x00);

        int segCount = c.IsClosed ? c.PolyPoints.Count : c.PolyPoints.Count - 1;
        for (int i = 0; i < segCount; i++)
        {
            var p1 = c.PolyPoints[i];
            var p2 = c.PolyPoints[(i + 1) % c.PolyPoints.Count];
            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double chord = double.Hypot(dx, dy);
            if (chord < 1e-6) continue;

            if (Math.Abs(p1.Bulge) < 1e-6)
            {
                pts.Add(MapPoint(p2.X, p2.Y));
                types.Add(0x01);
            }
            else
            {
                double sweepRad = 4.0 * Math.Atan(p1.Bulge);
                double sinHalf = Math.Sin(sweepRad * 0.5);
                if (Math.Abs(sinHalf) < 1e-7)
                {
                    pts.Add(MapPoint(p2.X, p2.Y));
                    types.Add(0x01);
                    continue;
                }

                double radius = chord / (2.0 * Math.Abs(sinHalf));
                double h = (chord * 0.5) / Math.Tan(sweepRad * 0.5);
                double nx = -dy / chord, ny = dx / chord;
                double mx = (p1.X + p2.X) * 0.5, my = (p1.Y + p2.Y) * 0.5;
                double cx = mx + nx * h, cy = my + ny * h;
                double aStart = Math.Atan2(p1.Y - cy, p1.X - cx);

                int kSegs = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweepRad) / (Math.PI * 0.5)));
                double step = sweepRad / kSegs;
                for (int s = 0; s < kSegs; s++)
                {
                    double a0 = aStart + s * step;
                    double a1 = a0 + step;
                    double kappa = (4.0 / 3.0) * Math.Tan(step * 0.25);

                    double x0 = cx + radius * Math.Cos(a0), y0 = cy + radius * Math.Sin(a0);
                    double x3 = cx + radius * Math.Cos(a1), y3 = cy + radius * Math.Sin(a1);

                    double c1x = x0 - kappa * radius * Math.Sin(a0);
                    double c1y = y0 + kappa * radius * Math.Cos(a0);
                    double c2x = x3 + kappa * radius * Math.Sin(a1);
                    double c2y = y3 - kappa * radius * Math.Cos(a1);

                    pts.Add(MapPoint(c1x, c1y));
                    types.Add(0x03);
                    pts.Add(MapPoint(c2x, c2y));
                    types.Add(0x03);
                    pts.Add(MapPoint(x3, y3));
                    types.Add(0x03);
                }
            }
        }

        if (pts.Count < 2)
            return null;

        if (c.IsClosed)
            types[^1] = (byte)(types[^1] | 0x80);

        return new Pwj5ObjectRecord(1, layerIdx, pts, types);
    }

    private static void WriteDocument(
        BinaryWriter bw,
        IReadOnlyList<Pwj5ObjectRecord> objects,
        bool hasCut,
        bool hasEngrave,
        Pwj5ExportOptions opts)
    {
        bw.Write((uint)objects.Count);

        var metaBuf = new byte[ObjectMetaSize];
        foreach (var obj in objects)
        {
            bw.Write(obj.ObjectType);
            bw.Write((uint)obj.Points.Count);

            foreach (var p in obj.Points)
            {
                bw.Write(p.X);
                bw.Write(p.Y);
            }

            foreach (var t in obj.PointTypes)
                bw.Write(t);

            FillObjectMeta(metaBuf, obj.LayerIndex);
            bw.Write(metaBuf);
        }

        // Layer table: uint32 count (255) + 255 * 456 bytes
        bw.Write((uint)LayerCount);
        var layerBuf = new byte[LayerEntrySize];
        for (int l = 0; l < LayerCount; l++)
        {
            bool used = (l == 0 && hasCut) || (l == 1 && hasEngrave);
            uint colorRef = l == 1 ? 0x00FF0000u : 0x00000000u; // Black for CUT, Blue (BBGGRR) for ENGRAVE
            double speed = l == 0 ? opts.CutSpeedMmS : (l == 1 && hasEngrave ? opts.EngraveSpeedMmS : 0.0);
            double power = l == 0 ? opts.CutPowerPct : (l == 1 && hasEngrave ? opts.EngravePowerPct : 0.0);
            FillLayerEntry(layerBuf, l, used, colorRef, speed, power);
            bw.Write(layerBuf);
        }

        // v5 Footer: 84-byte doc header + 200 * 68-byte records + uint32 footerSize (13684)
        var docHdr = new byte[FooterHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(docHdr.AsSpan(0x00, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(docHdr.AsSpan(0x04, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(docHdr.AsSpan(0x18, 4), 1u);
        bw.Write(docHdr);

        var recBuf = new byte[FooterRecordSize];
        BinaryPrimitives.WriteUInt32LittleEndian(recBuf.AsSpan(0x04, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(recBuf.AsSpan(0x08, 4), 1u);
        recBuf.AsSpan(0x34, 16).Fill(0xFF);
        for (int i = 0; i < FooterRecordCount; i++)
            bw.Write(recBuf);

        uint footerSize = FooterHeaderSize + FooterRecordCount * FooterRecordSize; // 13684 (0x3574)
        bw.Write(footerSize);
    }

    private static void FillObjectMeta(Span<byte> buf, uint layerIndex)
    {
        buf.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x00, 4), 0x00000128u); // structSize = 296
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x04, 4), 1u);          // enabled
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x08, 4), layerIndex);  // layerIndex
        buf[0x28] = 1;
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x2C, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x30, 4), 30.0f);
        buf[0x80] = 1;
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x84, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x88, 4), 30.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0xDC, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0xF0, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0xF8, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x100, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x114, 4), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(0x11C, 4), 2.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x12C, 4), 1u);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0x148, 4), -1);         // groupId = -1
    }

    private static void FillLayerEntry(Span<byte> buf, int index, bool used, uint colorRef, double speedMmS, double powerPct)
    {
        buf.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x00, 4), used ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x08, 4), colorRef);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x0C, 4), 1u);          // outputEnabled
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x1C, 4), (uint)Math.Round(Math.Max(0.0, speedMmS)));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x20, 4), 100000u);     // freq = 100 kHz
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x24, 4), 1u);          // mode = 1 (cut/vector)
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(0x28, 4), (uint)index);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.Slice(0x30, 8), powerPct);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.Slice(0x38, 8), powerPct);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.Slice(0x70, 8), speedMmS);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.Slice(0x110, 8), 0.01);
    }
}
