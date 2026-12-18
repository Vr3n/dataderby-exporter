using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// Canonical <see cref="ExportDocument"/> entry point. Production exports
    /// route exclusively through <see cref="DerbyCsvWriter"/> (one CSV per
    /// export under the save root); no legacy JSON/XLSX/gzip writers remain.
    /// </summary>
    public static class ExportWriter
    {
        public const int SupportedSchema = 1;

        /// <summary>Validates schema == 1 and routes by doc.Kind to the single CSV writer.</summary>
        public static ExportResult WriteToSaveRoot(ExportDocument doc, string saveRoot)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (string.IsNullOrWhiteSpace(saveRoot))
                throw new ArgumentException("Save root directory is required.", nameof(saveRoot));

            ValidateSchema(doc);
            return DerbyCsvWriter.Write(doc, saveRoot);
        }

        /// <summary>
        /// Same contract as <see cref="WriteToSaveRoot(ExportDocument, string)"/>
        /// plus a lightweight stage timing breakdown for external benchmark
        /// harnesses. No files or logs are written by Core.
        /// </summary>
        public static ExportResult WriteToSaveRoot(ExportDocument doc, string saveRoot, out ExportWriteTimings timings)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (string.IsNullOrWhiteSpace(saveRoot))
                throw new ArgumentException("Save root directory is required.", nameof(saveRoot));

            ValidateSchema(doc);
            return DerbyCsvWriter.Write(doc, saveRoot, out timings);
        }

        /// <summary>Reads a canonical JSON document, normalizes it and validates its schema.</summary>
        public static ExportDocument ReadJson(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("JSON path is required.", nameof(path));
            string text = File.ReadAllText(path, Encoding.UTF8);
            ExportDocument doc = JsonUtil.Deserialize<ExportDocument>(text);
            ValidateSchema(doc);
            return NormalizeDocument(doc);
        }

        internal static void ValidateSchema(ExportDocument doc)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (doc.Schema != SupportedSchema)
                throw new NotSupportedException(
                    $"Unsupported export schema {doc.Schema}; this build supports schema {SupportedSchema}.");
        }

        /// <summary>Deep-copies a document with all values normalized to plain JSON-safe types.</summary>
        public static ExportDocument NormalizeDocument(ExportDocument doc)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            var copy = new ExportDocument
            {
                Schema = doc.Schema,
                Kind = doc.Kind ?? "",
                CapturedUtc = doc.CapturedUtc ?? "",
                GameDate = doc.GameDate ?? "",
                Build = doc.Build ?? "",
                InteropHash = doc.InteropHash ?? "",
                Save = new SaveInfo
                {
                    Key = doc.Save?.Key ?? "",
                    Name = doc.Save?.Name ?? ""
                },
                Source = doc.Source ?? "",
                Tier = doc.Tier ?? "",
                Partial = doc.Partial,
                PartialReasons = doc.PartialReasons != null
                    ? new List<string>(doc.PartialReasons.Count)
                    : new List<string>(),
                Extra = NormalizeDictionary(doc.Extra),
                Fields = doc.Fields != null
                    ? new Dictionary<string, FieldDescriptor>(doc.Fields.Count)
                    : new Dictionary<string, FieldDescriptor>(),
                Data = NormalizeDictionary(doc.Data),
                Tables = doc.Tables != null
                    ? new List<ExportTable>(doc.Tables.Count)
                    : new List<ExportTable>(),
                SnapshotId = doc.SnapshotId,
                AfterMatchId = doc.AfterMatchId,
                MatchId = doc.MatchId
            };

            if (doc.PartialReasons != null)
            {
                foreach (var reason in doc.PartialReasons)
                    copy.PartialReasons.Add(reason ?? "");
            }

            if (doc.Fields != null)
            {
                foreach (var kv in doc.Fields)
                {
                    if (kv.Value == null)
                    {
                        copy.Fields[kv.Key ?? ""] = new FieldDescriptor { Key = kv.Key ?? "" };
                        continue;
                    }
                    var field = CloneField(kv.Value);
                    if (string.IsNullOrEmpty(field.Key)) field.Key = kv.Key ?? "";
                    copy.Fields[string.IsNullOrEmpty(kv.Key) ? field.Key : kv.Key] = field;
                }
            }

            if (doc.Tables != null)
            {
                foreach (var table in doc.Tables)
                {
                    if (table == null) continue;
                    var tableCopy = new ExportTable
                    {
                        Name = table.Name ?? "",
                        CsvFile = table.CsvFile ?? "",
                        SheetName = table.SheetName ?? "",
                        WriteSheet = table.WriteSheet,
                        Fields = table.Fields != null
                            ? new List<FieldDescriptor>(table.Fields.Count)
                            : new List<FieldDescriptor>(),
                        Rows = table.Rows != null
                            ? new List<Dictionary<string, object?>>(table.Rows.Count)
                            : new List<Dictionary<string, object?>>()
                    };
                    if (table.Fields != null)
                    {
                        foreach (var field in table.Fields)
                            if (field != null) tableCopy.Fields.Add(CloneField(field));
                    }
                    if (table.Rows != null)
                    {
                        foreach (var row in table.Rows)
                            tableCopy.Rows.Add(NormalizeDictionary(row));
                    }
                    copy.Tables.Add(tableCopy);
                }
            }

            return copy;
        }

        internal static FieldDescriptor CloneField(FieldDescriptor source)
        {
            return new FieldDescriptor
            {
                Key = source.Key ?? "",
                Label = source.Label ?? "",
                Column = source.Column,
                Factory = source.Factory,
                Path = source.Path,
                Tier = source.Tier ?? "ui_binding",
                Unit = source.Unit,
                Group = source.Group,
                NumberFormat = source.NumberFormat
            };
        }

        internal static Dictionary<string, object?> NormalizeDictionary(IDictionary<string, object?>? source)
        {
            if (source == null) return new Dictionary<string, object?>();
            var result = new Dictionary<string, object?>(source.Count);
            foreach (var kv in source)
            {
                string key = kv.Key ?? "";
                result[key] = NormalizeValue(kv.Value);
            }
            return result;
        }

        /// <summary>
        /// Allocation-light equivalent of <see cref="JsonUtil.NormalizeObject(object?)"/>
        /// for the scalar shapes that dominate captured rows. Handles every
        /// documented JsonUtil case and delegates uncommon interfaces to it.
        /// </summary>
        internal static object? NormalizeValue(object? value)
        {
            if (value == null || value is DBNull) return null;
            if (value is string || value is bool || value is long) return value;
            if (value is double d) return double.IsFinite(d) ? value : null;
            if (value is int i) return (long)i;
            if (value is JsonElement element) return JsonUtil.NormalizeJsonElement(element);
            if (value is JsonDocument document) return JsonUtil.NormalizeJsonElement(document.RootElement);
            if (value is JsonNode) return JsonUtil.NormalizeObject(value);
            if (value is IDictionary dictionary)
            {
                var result = new Dictionary<string, object?>(dictionary.Count);
                foreach (DictionaryEntry entry in dictionary)
                {
                    string key = entry.Key == null
                        ? ""
                        : Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                    result[key] = NormalizeValue(entry.Value);
                }
                return result;
            }
            if (value is List<object?> list)
            {
                var result = new List<object?>(list.Count);
                for (int index = 0; index < list.Count; index++)
                    result.Add(NormalizeValue(list[index]));
                return result;
            }
            if (value is object?[] array)
            {
                var result = new List<object?>(array.Length);
                for (int index = 0; index < array.Length; index++)
                    result.Add(NormalizeValue(array[index]));
                return result;
            }

            // Scalars with no dictionary/sequence behavior: skip the reflection
            // probe that JsonUtil.NormalizeObject does for unknown objects.
            if (value is float || value is decimal || value is Half || value is char ||
                value is DateTime || value is DateTimeOffset || value is Enum ||
                value is Guid || value is Uri || value is TimeSpan || value is byte[] ||
                value is sbyte || value is byte || value is short || value is ushort ||
                value is uint || value is ulong)
            {
                return ValueNormalizer.Normalize(value);
            }

            return JsonUtil.NormalizeObject(value);
        }

        internal static ExportTable? FindTable(ExportDocument doc, string name)
        {
            if (doc.Tables == null) return null;
            foreach (var table in doc.Tables)
            {
                if (table == null) continue;
                if (string.Equals((table.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return table;
            }
            return null;
        }

        internal static XlsxSheet BuildKeyValueSheet(string name, IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            if (pairs != null)
            {
                foreach (var kv in pairs)
                {
                    rows.Add(new Dictionary<string, object?>
                    {
                        ["key"] = kv.Key ?? "",
                        ["value"] = kv.Value
                    });
                }
            }
            return new XlsxSheet
            {
                Name = name,
                Columns = new List<XlsxColumn>
                {
                    new XlsxColumn { Header = "Key", Key = "key", Width = 32 },
                    new XlsxColumn { Header = "Value", Key = "value", Width = 90 }
                },
                Rows = rows,
                FreezeHeader = true,
                AutoFilter = true
            };
        }
    }
}
