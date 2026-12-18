using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace DataDerby.Exporter.Core
{
    /// <summary>Column definition for <see cref="XlsxWriter"/>.</summary>
    public sealed class XlsxColumn
    {
        public string Header { get; set; } = "";
        public string Key { get; set; } = "";
        public string? NumberFormat { get; set; }
        public double Width { get; set; } = 14;
    }

    /// <summary>Worksheet definition for <see cref="XlsxWriter"/>.</summary>
    public sealed class XlsxSheet
    {
        public string Name { get; set; } = "";
        public List<XlsxColumn> Columns { get; set; } = new List<XlsxColumn>();
        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; set; } =
            Array.Empty<IReadOnlyDictionary<string, object?>>();
        public bool FreezeHeader { get; set; } = true;
        public bool AutoFilter { get; set; } = true;
    }

    /// <summary>
    /// Dependency-free streaming SpreadsheetML (.xlsx) writer using only
    /// System.IO.Compression and System.Xml from the BCL. Strings are written as
    /// inlineStr (never formulas, even when they begin with '='), numbers and
    /// booleans are typed cells, and null cells are omitted.
    /// </summary>
    public static class XlsxWriter
    {
        private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
        private const string CorePropsNs = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        private const string DcNs = "http://purl.org/dc/elements/1.1/";
        private const string DcTermsNs = "http://purl.org/dc/terms/";
        private const string XsiNs = "http://www.w3.org/2001/XMLSchema-instance";
        private const string ExtendedPropsNs = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        private const string VtNs = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";

        private static readonly string[] SupportedNumberFormats =
        {
            "0", "0.0", "0.00", "0.000", "0.0%", "0.00%", "#,##0", "#,##0.00", "yyyy-mm-dd"
        };

        private static readonly string[] InvalidSheetChars = { "[", "]", ":", "*", "?", "/", "\\" };

        public static void Write(
            string path,
            IReadOnlyList<XlsxSheet> sheets,
            IEnumerable<KeyValuePair<string, string>>? properties = null)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Workbook path is required.", nameof(path));

            var atomic = new AtomicFile();
            atomic.Write(path, stream => Write(stream, sheets, properties));
        }

        public static void Write(
            Stream stream,
            IReadOnlyList<XlsxSheet> sheets,
            IEnumerable<KeyValuePair<string, string>>? properties = null)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (!stream.CanWrite) throw new ArgumentException("Stream is not writable.", nameof(stream));
            if (sheets == null) throw new ArgumentNullException(nameof(sheets));
            if (sheets.Count == 0) throw new ArgumentException("At least one sheet is required.", nameof(sheets));

            // Validate and prepare everything before touching the archive.
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var prepared = new List<PreparedSheet>(sheets.Count);
            var formats = new List<string>();
            var formatIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int s = 0; s < sheets.Count; s++)
            {
                var sheet = sheets[s];
                if (sheet == null) throw new ArgumentException($"Sheet {s} is null.", nameof(sheets));
                if (sheet.Columns == null || sheet.Columns.Count == 0)
                    throw new ArgumentException($"Sheet '{sheet.Name}' has no columns.", nameof(sheets));

                var ps = new PreparedSheet
                {
                    Sheet = sheet,
                    Name = SanitizeSheetName(sheet.Name, usedNames),
                    Columns = new List<PreparedColumn>(sheet.Columns.Count)
                };

                foreach (var column in sheet.Columns)
                {
                    if (column == null)
                        throw new ArgumentException($"Sheet '{sheet.Name}' contains a null column.", nameof(sheets));

                    string header = column.Header;
                    if (string.IsNullOrEmpty(header)) header = column.Key ?? "";
                    string key = column.Key ?? "";

                    string? canonicalFormat = NormalizeNumberFormat(column.NumberFormat);
                    if (canonicalFormat != null && !formatIds.ContainsKey(canonicalFormat))
                    {
                        formatIds[canonicalFormat] = formats.Count;
                        formats.Add(canonicalFormat);
                    }

                    double width = column.Width;
                    if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) width = 14;
                    if (width > 255) width = 255;

                    ps.Columns.Add(new PreparedColumn
                    {
                        Header = header,
                        Key = key,
                        Width = width,
                        NumberFormat = canonicalFormat
                    });
                }

                prepared.Add(ps);
            }

            var props = ReadProperties(properties);

            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

            WriteContentTypes(archive, prepared.Count);
            WriteRootRels(archive);
            WriteCoreProps(archive, props);
            WriteAppProps(archive);
            WriteWorkbook(archive, prepared);
            WriteWorkbookRels(archive, prepared.Count);
            WriteStyles(archive, formats, formatIds);

            for (int i = 0; i < prepared.Count; i++)
                WriteWorksheet(archive, prepared[i], i, formatIds);
        }

        /// <summary>Builds a two-column Key/Value sheet for metadata rows.</summary>
        public static XlsxSheet MetadataSheet(IEnumerable<KeyValuePair<string, string>> rows)
        {
            var list = new List<IReadOnlyDictionary<string, object?>>();
            if (rows != null)
            {
                foreach (var kv in rows)
                {
                    list.Add(new Dictionary<string, object?>
                    {
                        ["key"] = kv.Key ?? "",
                        ["value"] = kv.Value ?? ""
                    });
                }
            }

            return new XlsxSheet
            {
                Name = "Metadata",
                Columns = new List<XlsxColumn>
                {
                    new XlsxColumn { Header = "Key", Key = "key", Width = 30 },
                    new XlsxColumn { Header = "Value", Key = "value", Width = 90 }
                },
                Rows = list,
                FreezeHeader = true,
                AutoFilter = true
            };
        }

        // ------------------------------------------------------------------
        // Package parts
        // ------------------------------------------------------------------

        private static void WriteContentTypes(ZipArchive archive, int sheetCount)
        {
            WriteXmlPart(archive, "[Content_Types].xml", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("Types", ContentTypesNs);
                WriteDefault(writer, "rels", "application/vnd.openxmlformats-package.relationships+xml");
                WriteDefault(writer, "xml", "application/xml");

                WriteOverride(writer, "/xl/workbook.xml",
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
                WriteOverride(writer, "/xl/styles.xml",
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
                for (int i = 1; i <= sheetCount; i++)
                {
                    WriteOverride(writer, $"/xl/worksheets/sheet{i}.xml",
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                }
                WriteOverride(writer, "/docProps/core.xml",
                    "application/vnd.openxmlformats-package.core-properties+xml");
                WriteOverride(writer, "/docProps/app.xml",
                    "application/vnd.openxmlformats-officedocument.extended-properties+xml");
                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteDefault(XmlWriter writer, string extension, string contentType)
        {
            writer.WriteStartElement("Default", ContentTypesNs);
            writer.WriteAttributeString("Extension", extension);
            writer.WriteAttributeString("ContentType", contentType);
            writer.WriteEndElement();
        }

        private static void WriteOverride(XmlWriter writer, string partName, string contentType)
        {
            writer.WriteStartElement("Override", ContentTypesNs);
            writer.WriteAttributeString("PartName", partName);
            writer.WriteAttributeString("ContentType", contentType);
            writer.WriteEndElement();
        }

        private static void WriteRootRels(ZipArchive archive)
        {
            WriteXmlPart(archive, "_rels/.rels", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("Relationships", PackageRelNs);

                WriteRelationship(writer, "rId1",
                    "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument",
                    "xl/workbook.xml");
                WriteRelationship(writer, "rId2",
                    "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties",
                    "docProps/core.xml");
                WriteRelationship(writer, "rId3",
                    "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties",
                    "docProps/app.xml");

                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteRelationship(XmlWriter writer, string id, string type, string target)
        {
            writer.WriteStartElement("Relationship", PackageRelNs);
            writer.WriteAttributeString("Id", id);
            writer.WriteAttributeString("Type", type);
            writer.WriteAttributeString("Target", target);
            writer.WriteEndElement();
        }

        private static void WriteCoreProps(ZipArchive archive, WorkbookProps props)
        {
            string now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            WriteXmlPart(archive, "docProps/core.xml", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("cp", "coreProperties", CorePropsNs);
                writer.WriteAttributeString("xmlns", "dc", null, DcNs);
                writer.WriteAttributeString("xmlns", "dcterms", null, DcTermsNs);
                writer.WriteAttributeString("xmlns", "dcmitype", null, "http://purl.org/dc/dcmitype/");
                writer.WriteAttributeString("xmlns", "xsi", null, XsiNs);

                WriteElementIfPresent(writer, "dc", "title", DcNs, props.Title);
                WriteElementIfPresent(writer, "dc", "subject", DcNs, props.Subject);
                WriteElementIfPresent(writer, "dc", "creator", DcNs, props.Creator);
                WriteElementIfPresent(writer, "cp", "keywords", CorePropsNs, props.Keywords);
                WriteElementIfPresent(writer, "dc", "description", DcNs, props.Description);

                writer.WriteStartElement("dcterms", "created", DcTermsNs);
                writer.WriteAttributeString("xsi", "type", XsiNs, "dcterms:W3CDTF");
                writer.WriteString(now);
                writer.WriteEndElement();

                writer.WriteStartElement("dcterms", "modified", DcTermsNs);
                writer.WriteAttributeString("xsi", "type", XsiNs, "dcterms:W3CDTF");
                writer.WriteString(now);
                writer.WriteEndElement();

                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteElementIfPresent(XmlWriter writer, string prefix, string localName, string ns, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            writer.WriteStartElement(prefix, localName, ns);
            writer.WriteString(SanitizeXmlText(value!, 32767));
            writer.WriteEndElement();
        }

        private static void WriteAppProps(ZipArchive archive)
        {
            WriteXmlPart(archive, "docProps/app.xml", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("Properties", ExtendedPropsNs);
                writer.WriteAttributeString("xmlns", "vt", null, VtNs);
                writer.WriteElementString("Application", ExtendedPropsNs, "DataDerby.Exporter.Core");
                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteWorkbook(ZipArchive archive, List<PreparedSheet> sheets)
        {
            WriteXmlPart(archive, "xl/workbook.xml", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("workbook", MainNs);
                writer.WriteAttributeString("xmlns", "r", null, RelNs);

                writer.WriteStartElement("bookViews", MainNs);
                writer.WriteStartElement("workbookView", MainNs);
                writer.WriteAttributeString("xWindow", "0");
                writer.WriteAttributeString("yWindow", "0");
                writer.WriteAttributeString("windowWidth", "24000");
                writer.WriteAttributeString("windowHeight", "12000");
                writer.WriteAttributeString("activeTab", "0");
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("sheets", MainNs);
                for (int i = 0; i < sheets.Count; i++)
                {
                    writer.WriteStartElement("sheet", MainNs);
                    writer.WriteAttributeString("name", sheets[i].Name);
                    writer.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("r", "id", RelNs, "rId" + (i + 1).ToString(CultureInfo.InvariantCulture));
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();

                writer.WriteStartElement("calcPr", MainNs);
                writer.WriteAttributeString("calcId", "191029");
                writer.WriteAttributeString("fullCalcOnLoad", "1");
                writer.WriteEndElement();

                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteWorkbookRels(ZipArchive archive, int sheetCount)
        {
            WriteXmlPart(archive, "xl/_rels/workbook.xml.rels", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("Relationships", PackageRelNs);

                for (int i = 1; i <= sheetCount; i++)
                {
                    WriteRelationship(writer, "rId" + i.ToString(CultureInfo.InvariantCulture),
                        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet",
                        $"worksheets/sheet{i}.xml");
                }
                WriteRelationship(writer, "rId" + (sheetCount + 1).ToString(CultureInfo.InvariantCulture),
                    "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles",
                    "styles.xml");

                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteStyles(ZipArchive archive, List<string> formats, Dictionary<string, int> formatIds)
        {
            WriteXmlPart(archive, "xl/styles.xml", writer =>
            {
                writer.WriteStartDocument();
                writer.WriteStartElement("styleSheet", MainNs);

                if (formats.Count > 0)
                {
                    writer.WriteStartElement("numFmts", MainNs);
                    writer.WriteAttributeString("count", formats.Count.ToString(CultureInfo.InvariantCulture));
                    for (int i = 0; i < formats.Count; i++)
                    {
                        writer.WriteStartElement("numFmt", MainNs);
                        writer.WriteAttributeString("numFmtId", (164 + i).ToString(CultureInfo.InvariantCulture));
                        writer.WriteAttributeString("formatCode", formats[i]);
                        writer.WriteEndElement();
                    }
                    writer.WriteEndElement();
                }

                // fonts: 0 = body, 1 = header (bold white)
                writer.WriteStartElement("fonts", MainNs);
                writer.WriteAttributeString("count", "2");
                WriteFont(writer, bold: false, white: false);
                WriteFont(writer, bold: true, white: true);
                writer.WriteEndElement();

                // fills: 0 = none, 1 = gray125 (required built-ins), 2 = dark header
                writer.WriteStartElement("fills", MainNs);
                writer.WriteAttributeString("count", "3");
                writer.WriteStartElement("fill", MainNs);
                writer.WriteStartElement("patternFill", MainNs);
                writer.WriteAttributeString("patternType", "none");
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteStartElement("fill", MainNs);
                writer.WriteStartElement("patternFill", MainNs);
                writer.WriteAttributeString("patternType", "gray125");
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteStartElement("fill", MainNs);
                writer.WriteStartElement("patternFill", MainNs);
                writer.WriteAttributeString("patternType", "solid");
                writer.WriteStartElement("fgColor", MainNs);
                writer.WriteAttributeString("rgb", "FF1F3864");
                writer.WriteEndElement();
                writer.WriteStartElement("bgColor", MainNs);
                writer.WriteAttributeString("indexed", "64");
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("borders", MainNs);
                writer.WriteAttributeString("count", "1");
                writer.WriteStartElement("border", MainNs);
                writer.WriteElementString("left", MainNs, "");
                writer.WriteElementString("right", MainNs, "");
                writer.WriteElementString("top", MainNs, "");
                writer.WriteElementString("bottom", MainNs, "");
                writer.WriteElementString("diagonal", MainNs, "");
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("cellStyleXfs", MainNs);
                writer.WriteAttributeString("count", "1");
                writer.WriteStartElement("xf", MainNs);
                writer.WriteAttributeString("numFmtId", "0");
                writer.WriteAttributeString("fontId", "0");
                writer.WriteAttributeString("fillId", "0");
                writer.WriteAttributeString("borderId", "0");
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("cellXfs", MainNs);
                writer.WriteAttributeString("count", (2 + formats.Count).ToString(CultureInfo.InvariantCulture));

                // style 0: default
                writer.WriteStartElement("xf", MainNs);
                writer.WriteAttributeString("numFmtId", "0");
                writer.WriteAttributeString("fontId", "0");
                writer.WriteAttributeString("fillId", "0");
                writer.WriteAttributeString("borderId", "0");
                writer.WriteAttributeString("xfId", "0");
                writer.WriteEndElement();

                // style 1: header
                writer.WriteStartElement("xf", MainNs);
                writer.WriteAttributeString("numFmtId", "0");
                writer.WriteAttributeString("fontId", "1");
                writer.WriteAttributeString("fillId", "2");
                writer.WriteAttributeString("borderId", "0");
                writer.WriteAttributeString("xfId", "0");
                writer.WriteAttributeString("applyFont", "1");
                writer.WriteAttributeString("applyFill", "1");
                writer.WriteAttributeString("applyAlignment", "1");
                writer.WriteStartElement("alignment", MainNs);
                writer.WriteAttributeString("vertical", "center");
                writer.WriteEndElement();
                writer.WriteEndElement();

                // styles 2..: number formats
                for (int i = 0; i < formats.Count; i++)
                {
                    writer.WriteStartElement("xf", MainNs);
                    writer.WriteAttributeString("numFmtId", (164 + i).ToString(CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("fontId", "0");
                    writer.WriteAttributeString("fillId", "0");
                    writer.WriteAttributeString("borderId", "0");
                    writer.WriteAttributeString("xfId", "0");
                    writer.WriteAttributeString("applyNumberFormat", "1");
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();

                writer.WriteStartElement("cellStyles", MainNs);
                writer.WriteAttributeString("count", "1");
                writer.WriteStartElement("cellStyle", MainNs);
                writer.WriteAttributeString("name", "Normal");
                writer.WriteAttributeString("xfId", "0");
                writer.WriteAttributeString("builtinId", "0");
                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteStartElement("dxfs", MainNs);
                writer.WriteAttributeString("count", "0");
                writer.WriteEndElement();

                writer.WriteStartElement("tableStyles", MainNs);
                writer.WriteAttributeString("count", "0");
                writer.WriteAttributeString("defaultTableStyle", "TableStyleMedium9");
                writer.WriteAttributeString("defaultPivotStyle", "PivotStyleLight16");
                writer.WriteEndElement();

                writer.WriteEndElement();
                writer.WriteEndDocument();
            });
        }

        private static void WriteFont(XmlWriter writer, bool bold, bool white)
        {
            writer.WriteStartElement("font", MainNs);
            if (bold)
            {
                writer.WriteStartElement("b", MainNs);
                writer.WriteEndElement();
            }
            writer.WriteStartElement("sz", MainNs);
            writer.WriteAttributeString("val", "11");
            writer.WriteEndElement();
            writer.WriteStartElement("color", MainNs);
            writer.WriteAttributeString("rgb", white ? "FFFFFFFF" : "FF000000");
            writer.WriteEndElement();
            writer.WriteStartElement("name", MainNs);
            writer.WriteAttributeString("val", "Calibri");
            writer.WriteEndElement();
            writer.WriteStartElement("family", MainNs);
            writer.WriteAttributeString("val", "2");
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        // ------------------------------------------------------------------
        // Worksheet streaming
        // ------------------------------------------------------------------

        private static void WriteWorksheet(
            ZipArchive archive,
            PreparedSheet sheet,
            int sheetIndex,
            Dictionary<string, int> formatIds)
        {
            string path = $"xl/worksheets/sheet{sheetIndex + 1}.xml";
            string lastCol = ColumnLetter(sheet.Columns.Count - 1);
            long dataRowCount = sheet.Sheet.Rows?.Count ?? 0;
            long lastRow = Math.Max(1, 1 + dataRowCount);
            string dimension = $"A1:{lastCol}{lastRow.ToString(CultureInfo.InvariantCulture)}";

            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var stream = entry.Open();
            using var writer = CreateXmlWriter(stream);

            writer.WriteStartDocument();
            writer.WriteStartElement("worksheet", MainNs);

            writer.WriteStartElement("dimension", MainNs);
            writer.WriteAttributeString("ref", dimension);
            writer.WriteEndElement();

            writer.WriteStartElement("sheetViews", MainNs);
            writer.WriteStartElement("sheetView", MainNs);
            writer.WriteAttributeString("workbookViewId", "0");
            if (sheetIndex == 0) writer.WriteAttributeString("tabSelected", "1");
            if (sheet.Sheet.FreezeHeader)
            {
                writer.WriteStartElement("pane", MainNs);
                writer.WriteAttributeString("ySplit", "1");
                writer.WriteAttributeString("topLeftCell", "A2");
                writer.WriteAttributeString("activePane", "bottomLeft");
                writer.WriteAttributeString("state", "frozen");
                writer.WriteEndElement();
                writer.WriteStartElement("selection", MainNs);
                writer.WriteAttributeString("pane", "bottomLeft");
                writer.WriteAttributeString("activeCell", "A2");
                writer.WriteAttributeString("sqref", "A2");
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();

            writer.WriteStartElement("sheetFormatPr", MainNs);
            writer.WriteAttributeString("defaultRowHeight", "15");
            writer.WriteEndElement();

            writer.WriteStartElement("cols", MainNs);
            for (int c = 0; c < sheet.Columns.Count; c++)
            {
                writer.WriteStartElement("col", MainNs);
                writer.WriteAttributeString("min", (c + 1).ToString(CultureInfo.InvariantCulture));
                writer.WriteAttributeString("max", (c + 1).ToString(CultureInfo.InvariantCulture));
                writer.WriteAttributeString("width",
                    sheet.Columns[c].Width.ToString("0.####", CultureInfo.InvariantCulture));
                writer.WriteAttributeString("customWidth", "1");
                writer.WriteEndElement();
            }
            writer.WriteEndElement();

            writer.WriteStartElement("sheetData", MainNs);

            // Header row.
            writer.WriteStartElement("row", MainNs);
            writer.WriteAttributeString("r", "1");
            writer.WriteAttributeString("ht", "20");
            writer.WriteAttributeString("customHeight", "1");
            for (int c = 0; c < sheet.Columns.Count; c++)
            {
                string cellRef = ColumnLetter(c) + "1";
                writer.WriteStartElement("c", MainNs);
                writer.WriteAttributeString("r", cellRef);
                writer.WriteAttributeString("s", "1");
                writer.WriteAttributeString("t", "inlineStr");
                writer.WriteStartElement("is", MainNs);
                writer.WriteStartElement("t", MainNs);
                writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                writer.WriteString(SanitizeXmlText(sheet.Columns[c].Header, 32767));
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            writer.WriteEndElement();

            // Data rows.
            if (sheet.Sheet.Rows != null)
            {
                var rows = sheet.Sheet.Rows;
                for (int r = 0; r < rows.Count; r++)
                {
                    int rowNumber = r + 2;
                    writer.WriteStartElement("row", MainNs);
                    writer.WriteAttributeString("r", rowNumber.ToString(CultureInfo.InvariantCulture));

                    var row = rows[r];
                    if (row != null)
                    {
                        for (int c = 0; c < sheet.Columns.Count; c++)
                        {
                            var column = sheet.Columns[c];
                            object? raw = GetRowValue(row, column.Key);
                            if (raw == null || raw is DBNull) continue;

                            object? normalized = ValueNormalizer.Normalize(raw);
                            if (normalized == null) continue;

                            string cellRef = ColumnLetter(c) + rowNumber.ToString(CultureInfo.InvariantCulture);

                            if (normalized is bool b)
                            {
                                int style = GetColumnStyle(column, formatIds);
                                writer.WriteStartElement("c", MainNs);
                                writer.WriteAttributeString("r", cellRef);
                                if (style != 0) writer.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
                                writer.WriteAttributeString("t", "b");
                                writer.WriteStartElement("v", MainNs);
                                writer.WriteString(b ? "1" : "0");
                                writer.WriteEndElement();
                                writer.WriteEndElement();
                            }
                            else if (normalized is long l)
                            {
                                int style = GetColumnStyle(column, formatIds);
                                WriteNumericCell(writer, cellRef, style, l.ToString(CultureInfo.InvariantCulture));
                            }
                            else if (normalized is double d)
                            {
                                if (!double.IsFinite(d)) continue;
                                int style = GetColumnStyle(column, formatIds);
                                WriteNumericCell(writer, cellRef, style, d.ToString("R", CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                int style = GetColumnStyle(column, formatIds);
                                string text = normalized as string ?? ValueNormalizer.ToInvariantString(normalized);
                                WriteInlineStringCell(writer, cellRef, style, text);
                            }
                        }
                    }

                    writer.WriteEndElement();
                }
            }

            writer.WriteEndElement(); // sheetData

            if (sheet.Sheet.AutoFilter)
            {
                writer.WriteStartElement("autoFilter", MainNs);
                writer.WriteAttributeString("ref", dimension);
                writer.WriteEndElement();
            }

            writer.WriteStartElement("pageMargins", MainNs);
            writer.WriteAttributeString("left", "0.7");
            writer.WriteAttributeString("right", "0.7");
            writer.WriteAttributeString("top", "0.75");
            writer.WriteAttributeString("bottom", "0.75");
            writer.WriteAttributeString("header", "0.3");
            writer.WriteAttributeString("footer", "0.3");
            writer.WriteEndElement();

            writer.WriteEndElement(); // worksheet
            writer.WriteEndDocument();
            writer.Flush();
        }

        private static int GetColumnStyle(PreparedColumn column, Dictionary<string, int> formatIds)
        {
            if (column.NumberFormat == null) return 0;
            return formatIds.TryGetValue(column.NumberFormat, out int idx) ? idx + 2 : 0;
        }

        private static void WriteNumericCell(XmlWriter writer, string cellRef, int style, string valueText)
        {
            writer.WriteStartElement("c", MainNs);
            writer.WriteAttributeString("r", cellRef);
            if (style != 0) writer.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
            writer.WriteStartElement("v", MainNs);
            writer.WriteString(valueText);
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        private static void WriteInlineStringCell(XmlWriter writer, string cellRef, int style, string text)
        {
            writer.WriteStartElement("c", MainNs);
            writer.WriteAttributeString("r", cellRef);
            if (style != 0) writer.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("t", "inlineStr");
            writer.WriteStartElement("is", MainNs);
            writer.WriteStartElement("t", MainNs);
            writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            writer.WriteString(SanitizeXmlText(text, 32767));
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static object? GetRowValue(IReadOnlyDictionary<string, object?> row, string key)
        {
            if (key.Length == 0) return null;
            if (row.TryGetValue(key, out var value)) return value;
            foreach (var kv in row)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        private static XmlWriter CreateXmlWriter(Stream stream)
        {
            var settings = new XmlWriterSettings
            {
                Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                Indent = false,
                OmitXmlDeclaration = false,
                CloseOutput = false,
                CheckCharacters = true
            };
            return XmlWriter.Create(stream, settings);
        }

        private static void WriteXmlPart(ZipArchive archive, string path, Action<XmlWriter> write)
        {
            var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using var stream = entry.Open();
            using var writer = CreateXmlWriter(stream);
            write(writer);
            writer.Flush();
        }

        internal static string? NormalizeNumberFormat(string? format)
        {
            if (string.IsNullOrWhiteSpace(format)) return null;
            string trimmed = format!.Trim();
            foreach (var supported in SupportedNumberFormats)
            {
                if (string.Equals(supported, trimmed, StringComparison.OrdinalIgnoreCase))
                    return supported;
            }
            return null;
        }

        /// <summary>
        /// Produces a valid, unique Excel sheet name: invalid characters replaced,
        /// trimmed, max 31 characters, case-insensitive uniqueness with numeric suffix.
        /// </summary>
        internal static string SanitizeSheetName(string? raw, HashSet<string> usedNames)
        {
            string name = raw ?? "";
            foreach (var invalid in InvalidSheetChars)
                name = name.Replace(invalid, " ");

            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                if (ch < 0x20 || ch == 0x7F) sb.Append(' ');
                else sb.Append(ch);
            }
            name = sb.ToString().Trim();
            name = name.Trim('\'').Trim();
            if (name.Length > 31) name = name.Substring(0, 31).Trim('\'').TrimEnd();
            if (name.Length == 0) name = "Sheet";

            string candidate = name;
            int suffix = 2;
            while (!usedNames.Add(candidate))
            {
                string suffixText = " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")";
                int maxBase = 31 - suffixText.Length;
                string baseName = name.Length > maxBase ? name.Substring(0, maxBase).TrimEnd() : name;
                candidate = baseName + suffixText;
                suffix++;
            }
            return candidate;
        }

        internal static string ColumnLetter(int zeroBasedIndex)
        {
            if (zeroBasedIndex < 0) throw new ArgumentOutOfRangeException(nameof(zeroBasedIndex));
            int n = zeroBasedIndex + 1;
            var sb = new StringBuilder(4);
            while (n > 0)
            {
                int rem = (n - 1) % 26;
                sb.Insert(0, (char)('A' + rem));
                n = (n - 1) / 26;
            }
            return sb.ToString();
        }

        /// <summary>Removes characters illegal in XML 1.0 and truncates to Excel's cell limit.</summary>
        internal static string SanitizeXmlText(string? text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int limit = Math.Min(maxLength, text!.Length);
            var sb = new StringBuilder(limit);
            bool changed = false;
            int i = 0;
            while (i < text.Length && sb.Length < maxLength)
            {
                char ch = text[i];
                if (ch == '\t' || ch == '\n' || ch == '\r')
                {
                    sb.Append(ch);
                    i++;
                }
                else if (ch >= 0x20 && ch <= 0xD7FF)
                {
                    if (ch == 0xFFFE || ch == 0xFFFF)
                    {
                        changed = true;
                        i++;
                    }
                    else
                    {
                        sb.Append(ch);
                        i++;
                    }
                }
                else if (ch >= 0xE000 && ch <= 0xFFFD)
                {
                    sb.Append(ch);
                    i++;
                }
                else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    if (sb.Length + 2 > maxLength) { changed = true; break; }
                    sb.Append(ch);
                    sb.Append(text[i + 1]);
                    i += 2;
                }
                else
                {
                    // Drop illegal control characters and lone surrogates.
                    changed = true;
                    i++;
                }
            }

            if (i < text.Length) changed = true;
            if (!changed && sb.Length == text.Length) return text;
            return sb.ToString();
        }

        private sealed class WorkbookProps
        {
            public string? Title;
            public string? Subject;
            public string? Creator;
            public string? Keywords;
            public string? Description;
        }

        private static WorkbookProps ReadProperties(IEnumerable<KeyValuePair<string, string>>? properties)
        {
            var props = new WorkbookProps
            {
                Title = "FM27 Export",
                Creator = "DataDerby.Exporter.Core"
            };
            if (properties == null) return props;

            foreach (var kv in properties)
            {
                if (kv.Key == null) continue;
                string key = kv.Key.Trim();
                if (key.Equals("title", StringComparison.OrdinalIgnoreCase)) props.Title = kv.Value;
                else if (key.Equals("subject", StringComparison.OrdinalIgnoreCase)) props.Subject = kv.Value;
                else if (key.Equals("creator", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("author", StringComparison.OrdinalIgnoreCase)) props.Creator = kv.Value;
                else if (key.Equals("keywords", StringComparison.OrdinalIgnoreCase)) props.Keywords = kv.Value;
                else if (key.Equals("description", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("comments", StringComparison.OrdinalIgnoreCase)) props.Description = kv.Value;
            }
            return props;
        }

        private sealed class PreparedColumn
        {
            public string Header = "";
            public string Key = "";
            public double Width = 14;
            public string? NumberFormat;
        }

        private sealed class PreparedSheet
        {
            public XlsxSheet Sheet = null!;
            public string Name = "";
            public List<PreparedColumn> Columns = new List<PreparedColumn>();
        }
    }
}
