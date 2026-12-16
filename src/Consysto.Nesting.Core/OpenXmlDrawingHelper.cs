using System.IO.Compression;
using System.Security;
using System.Text;

namespace Consysto.Nesting.Core;

internal static class OpenXmlDrawingHelper
{
    public sealed record RowImageAnchor(int RowIndex0, byte[] PngBytes, string Name);

    public static void WriteDrawingForSheet2(ZipArchive zip, IReadOnlyList<RowImageAnchor> anchors)
    {
        if (anchors.Count == 0) return;

        var drawingXml = new StringBuilder();
        drawingXml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        drawingXml.Append("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" ");
        drawingXml.Append("xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" ");
        drawingXml.Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");

        var relsXml = new StringBuilder();
        relsXml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        relsXml.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");

        for (int i = 0; i < anchors.Count; i++)
        {
            var a = anchors[i];
            int imgNum = i + 1;
            string rId = $"rId{imgNum}";
            string mediaEntry = $"xl/media/part_{imgNum}.png";
            var entry = zip.CreateEntry(mediaEntry, CompressionLevel.NoCompression);
            using (var s = entry.Open())
                s.Write(a.PngBytes, 0, a.PngBytes.Length);

            relsXml.Append($"<Relationship Id=\"{rId}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"../media/part_{imgNum}.png\"/>");

            string safeName = SecurityElement.Escape(a.Name) ?? $"Part_{imgNum}";
            // Column 0 width ~13 chars (~90px), Row height ~44pt (~58px). Small EMU padding inside cell.
            drawingXml.Append("<xdr:twoCellAnchor editAs=\"oneCell\">");
            drawingXml.Append($"<xdr:from><xdr:col>0</xdr:col><xdr:colOff>38100</xdr:colOff><xdr:row>{a.RowIndex0}</xdr:row><xdr:rowOff>25400</xdr:rowOff></xdr:from>");
            drawingXml.Append($"<xdr:to><xdr:col>1</xdr:col><xdr:colOff>-38100</xdr:colOff><xdr:row>{a.RowIndex0 + 1}</xdr:row><xdr:rowOff>-25400</xdr:rowOff></xdr:to>");
            drawingXml.Append("<xdr:pic>");
            drawingXml.Append("<xdr:nvPicPr>");
            drawingXml.Append($"<xdr:cNvPr id=\"{imgNum}\" name=\"{safeName}\"/>");
            drawingXml.Append("<xdr:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></xdr:cNvPicPr>");
            drawingXml.Append("</xdr:nvPicPr>");
            drawingXml.Append("<xdr:blipFill>");
            drawingXml.Append($"<a:blip r:embed=\"{rId}\"/>");
            drawingXml.Append("<a:stretch><a:fillRect/></a:stretch>");
            drawingXml.Append("</xdr:blipFill>");
            drawingXml.Append("<xdr:spPr>");
            drawingXml.Append("<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>");
            drawingXml.Append("</xdr:spPr>");
            drawingXml.Append("</xdr:pic>");
            drawingXml.Append("<xdr:clientData/>");
            drawingXml.Append("</xdr:twoCellAnchor>");
        }

        drawingXml.Append("</xdr:wsDr>");
        relsXml.Append("</Relationships>");

        PutText(zip, "xl/drawings/drawing1.xml", drawingXml.ToString());
        PutText(zip, "xl/drawings/_rels/drawing1.xml.rels", relsXml.ToString());
        PutText(zip, "xl/worksheets/_rels/sheet2.xml.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing1.xml\"/>" +
            "</Relationships>");
    }

    public static void WritePartsSheetWithOptionalDrawings(
        ZipArchive zip,
        string sheetPath,
        IReadOnlyList<object[]> rows,
        bool hasDrawingColumn,
        IReadOnlySet<int>? imageRowIndices0)
    {
        var b = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        b.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" ");
        b.Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        if (hasDrawingColumn)
            b.Append("<cols><col min=\"1\" max=\"1\" width=\"13\" customWidth=\"1\"/></cols>");
        b.Append("<sheetData>");
        for (int r = 0; r < rows.Count; r++)
        {
            bool isImgRow = hasDrawingColumn && imageRowIndices0 != null && imageRowIndices0.Contains(r);
            if (isImgRow)
                b.Append("<row r=\"").Append(r + 1).Append("\" ht=\"44\" customHeight=\"1\">");
            else
                b.Append("<row r=\"").Append(r + 1).Append("\">");

            for (int c = 0; c < rows[r].Length; c++)
            {
                var v = rows[r][c];
                string cell = Column(c) + (r + 1);
                if (v is string s)
                    b.Append("<c r=\"").Append(cell).Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(SecurityElement.Escape(s)).Append("</t></is></c>");
                else
                    b.Append("<c r=\"").Append(cell).Append("\"><v>").Append(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)).Append("</v></c>");
            }
            b.Append("</row>");
        }
        b.Append("</sheetData>");
        if (hasDrawingColumn)
            b.Append("<drawing r:id=\"rId1\"/>");
        b.Append("</worksheet>");
        PutText(zip, sheetPath, b.ToString());
    }

    private static void PutText(ZipArchive z, string name, string xml)
    {
        var e = z.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(xml);
    }

    private static string Column(int i)
    {
        string s = "";
        for (i++; i > 0; i = (i - 1) / 26)
            s = (char)('A' + (i - 1) % 26) + s;
        return s;
    }
}
