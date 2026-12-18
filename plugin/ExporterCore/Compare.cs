using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DataDerby.Exporter.Core
{
    /// <summary>Options controlling player snapshot comparison.</summary>
    public sealed class CompareOptions
    {
        public string KeyField { get; set; } = "uid";
        public string? Metric { get; set; }
        public int TopN { get; set; } = 50;
        public int MaxChangedFieldsPerRow { get; set; } = 50;
        public HashSet<string> IgnoreFields { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "captured_utc",
            "source_factory",
            "schema",
            "build",
            "interop_hash",
            "save",
            "game_date",
            "snapshot_id",
            "after_match_id"
        };
    }

    /// <summary>Result of comparing two player snapshots by stable key.</summary>
    public sealed class CompareResult
    {
        public string FromSnapshotId { get; set; } = "";
        public string ToSnapshotId { get; set; } = "";
        public int FromCount { get; set; }
        public int ToCount { get; set; }
        public int AddedCount { get; set; }
        public int RemovedCount { get; set; }
        public int ChangedCount { get; set; }
        public int UnchangedCount { get; set; }
        public string Metric { get; set; } = "";
        public List<Dictionary<string, object?>> Added { get; set; } = new List<Dictionary<string, object?>>();
        public List<Dictionary<string, object?>> Removed { get; set; } = new List<Dictionary<string, object?>>();
        public List<Dictionary<string, object?>> Changes { get; set; } = new List<Dictionary<string, object?>>();
        public List<Dictionary<string, object?>> TopMovers { get; set; } = new List<Dictionary<string, object?>>();
        public List<Dictionary<string, object?>> ByClub { get; set; } = new List<Dictionary<string, object?>>();
        public List<Dictionary<string, object?>> ByPosition { get; set; } = new List<Dictionary<string, object?>>();
        public List<string> Fields { get; set; } = new List<string>();
    }

    /// <summary>
    /// Diffs two player snapshots by uid (or a supplied key field), produces
    /// added/removed/changed/top-mover summaries and writes an Excel/JSON report.
    /// </summary>
    public static class SnapshotComparer
    {
        private const double NumericTolerance = 1e-9;

        public static CompareResult Compare(ExportDocument from, ExportDocument to, CompareOptions? options = null)
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            options ??= new CompareOptions();

            string keyField = string.IsNullOrWhiteSpace(options.KeyField) ? "uid" : options.KeyField.Trim();
            var ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (options.IgnoreFields != null)
            {
                foreach (var field in options.IgnoreFields)
                    if (field != null) ignore.Add(field);
            }
            ignore.Add(keyField);

            ExportTable? fromTable = ExportWriter.FindTable(from, "players");
            if (fromTable == null && from.Tables != null && from.Tables.Count > 0) fromTable = from.Tables[0];
            ExportTable? toTable = ExportWriter.FindTable(to, "players");
            if (toTable == null && to.Tables != null && to.Tables.Count > 0) toTable = to.Tables[0];

            List<IReadOnlyDictionary<string, object?>> fromRows = GetRows(fromTable, from);
            List<IReadOnlyDictionary<string, object?>> toRows = GetRows(toTable, to);

            // Ordered union of comparable field names.
            var orderedFields = new List<string>();
            var fieldSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddField(string? name)
            {
                if (string.IsNullOrEmpty(name)) return;
                if (string.Equals(name, keyField, StringComparison.OrdinalIgnoreCase)) return;
                if (ignore.Contains(name!)) return;
                if (fieldSet.Add(name!)) orderedFields.Add(name!);
            }

            if (fromTable?.Fields != null)
                foreach (var f in fromTable.Fields) if (f != null) AddField(f.Key);
            if (toTable?.Fields != null)
                foreach (var f in toTable.Fields) if (f != null) AddField(f.Key);
            foreach (var row in fromRows)
                foreach (var key in row.Keys) AddField(key);
            foreach (var row in toRows)
                foreach (var key in row.Keys) AddField(key);

            // Key rows by uid (falling back to options.KeyField if uid is absent).
            var fromKeyed = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            var fromOrder = new List<string>();
            foreach (var row in fromRows)
            {
                var reader = new RowReader(row);
                string? key = GetKey(reader, keyField);
                if (key == null) continue;
                if (!fromKeyed.ContainsKey(key)) fromOrder.Add(key);
                fromKeyed[key] = row;
            }

            var toKeyed = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
            var toOrder = new List<string>();
            foreach (var row in toRows)
            {
                var reader = new RowReader(row);
                string? key = GetKey(reader, keyField);
                if (key == null) continue;
                if (!toKeyed.ContainsKey(key)) toOrder.Add(key);
                toKeyed[key] = row;
            }

            var result = new CompareResult
            {
                FromSnapshotId = from.SnapshotId ?? "",
                ToSnapshotId = to.SnapshotId ?? "",
                FromCount = fromKeyed.Count,
                ToCount = toKeyed.Count,
                Fields = orderedFields
            };

            // Added / Removed.
            foreach (var key in toOrder)
            {
                if (fromKeyed.ContainsKey(key)) continue;
                var reader = new RowReader(toKeyed[key]);
                result.Added.Add(BuildIdentityRow(key, keyField, reader, null, null, null));
            }
            foreach (var key in fromOrder)
            {
                if (toKeyed.ContainsKey(key)) continue;
                var reader = new RowReader(fromKeyed[key]);
                result.Removed.Add(BuildIdentityRow(key, keyField, null, reader, null, null));
            }
            result.AddedCount = result.Added.Count;
            result.RemovedCount = result.Removed.Count;

            // Changed / Unchanged.
            var changedPairs = new List<ChangedPair>();
            var numericChangedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int maxChangedFields = Math.Max(0, options.MaxChangedFieldsPerRow);

            foreach (var key in fromOrder)
            {
                if (!toKeyed.TryGetValue(key, out var toRow)) continue;
                var fromRow = fromKeyed[key];
                var fromReader = new RowReader(fromRow);
                var toReader = new RowReader(toRow);

                var changedFields = new List<string>();
                double? maxAbsDelta = null;

                foreach (var field in orderedFields)
                {
                    bool hasFrom = fromReader.TryGet(field, out object? fromValue);
                    bool hasTo = toReader.TryGet(field, out object? toValue);
                    if (!hasFrom) fromValue = null;
                    if (!hasTo) toValue = null;

                    if (!ValuesEqual(fromValue, toValue, out double? delta))
                    {
                        changedFields.Add(field);
                        if (delta.HasValue)
                        {
                            double abs = Math.Abs(delta.Value);
                            if (!maxAbsDelta.HasValue || abs > maxAbsDelta.Value) maxAbsDelta = abs;
                            numericChangedFields.Add(field);
                        }
                    }
                }

                if (changedFields.Count == 0)
                {
                    result.UnchangedCount++;
                }
                else
                {
                    result.ChangedCount++;
                    changedPairs.Add(new ChangedPair
                    {
                        Key = key,
                        FromRow = fromRow,
                        ToRow = toRow,
                        ChangedFields = changedFields,
                        MaxAbsDelta = maxAbsDelta
                    });

                    var row = BuildIdentityRow(key, keyField, toReader, fromReader, null, null);
                    row["changed_count"] = changedFields.Count;
                    if (maxChangedFields == 0)
                    {
                        row["changed_fields"] = "";
                    }
                    else
                    {
                        int take = Math.Min(maxChangedFields, changedFields.Count);
                        var shown = new string[take];
                        for (int i = 0; i < take; i++) shown[i] = changedFields[i];
                        row["changed_fields"] = string.Join(",", shown);
                    }
                    row["max_abs_delta"] = maxAbsDelta;
                    result.Changes.Add(row);
                }
            }

            // Metric selection: explicit option if present, else first changed numeric field.
            string? metric = null;
            if (!string.IsNullOrWhiteSpace(options.Metric))
            {
                string requested = options.Metric!.Trim();
                foreach (var field in orderedFields)
                {
                    if (string.Equals(field, requested, StringComparison.OrdinalIgnoreCase))
                    {
                        metric = field;
                        break;
                    }
                }
            }
            if (metric == null)
            {
                foreach (var field in orderedFields)
                {
                    if (numericChangedFields.Contains(field))
                    {
                        metric = field;
                        break;
                    }
                }
            }
            result.Metric = metric ?? "";

            // Top movers for the chosen metric.
            int topN = Math.Max(0, options.TopN);
            var metricDeltas = new Dictionary<string, double>(StringComparer.Ordinal);
            bool metricHasNumericValues = false;
            if (metric != null)
            {
                var movers = new List<MoverCandidate>();
                foreach (var pair in changedPairs)
                {
                    var fromReader = new RowReader(pair.FromRow);
                    var toReader = new RowReader(pair.ToRow);
                    object? fv = ValueNormalizer.Normalize(fromReader.Get(metric));
                    object? tv = ValueNormalizer.Normalize(toReader.Get(metric));
                    if (!TryToDouble(fv, out double fromNum) || !TryToDouble(tv, out double toNum))
                        continue;
                    metricHasNumericValues = true;
                    double delta = toNum - fromNum;
                    if (!double.IsFinite(delta)) continue;
                    metricDeltas[pair.Key] = delta;
                    if (Math.Abs(delta) <= NumericTolerance) continue;

                    var mast = BuildIdentityRow(pair.Key, keyField, toReader, fromReader, null, null);
                    mast["value_from"] = fromNum;
                    mast["value_to"] = toNum;
                    mast["delta"] = delta;
                    movers.Add(new MoverCandidate { Key = pair.Key, Delta = delta, Row = mast });
                }

                movers.Sort((a, b) =>
                {
                    int cmp = Math.Abs(b.Delta).CompareTo(Math.Abs(a.Delta));
                    if (cmp != 0) return cmp;
                    return string.CompareOrdinal(a.Key, b.Key);
                });
                for (int i = 0; i < movers.Count && i < topN; i++)
                    result.TopMovers.Add(movers[i].Row);
            }

            // Group summaries by club and position.
            var changedKeys = new HashSet<string>(changedPairs.Select(p => p.Key), StringComparer.Ordinal);
            BuildGroupSummary(result.ByClub, "club", fromOrder, toOrder, fromKeyed, toKeyed,
                changedKeys, keyField, metric, metricHasNumericValues, metricDeltas);
            BuildGroupSummary(result.ByPosition, "position", fromOrder, toOrder, fromKeyed, toKeyed,
                changedKeys, keyField, metric, metricHasNumericValues, metricDeltas);

            return result;
        }

        /// <summary>
        /// Writes players_compare.xlsx and players_compare.json into outputDir and
        /// returns the comparison result.
        /// </summary>
        public static CompareResult WriteReport(
            ExportDocument from,
            ExportDocument to,
            string outputDir,
            CompareOptions? options = null,
            string fileNamePrefix = "players_compare")
        {
            if (from == null) throw new ArgumentNullException(nameof(from));
            if (to == null) throw new ArgumentNullException(nameof(to));
            if (string.IsNullOrWhiteSpace(outputDir))
                throw new ArgumentException("Output directory is required.", nameof(outputDir));

            ExportWriter.ValidateSchema(from);
            ExportWriter.ValidateSchema(to);
            options ??= new CompareOptions();

            CompareResult result = Compare(from, to, options);
            Directory.CreateDirectory(outputDir);

            string prefix = string.IsNullOrWhiteSpace(fileNamePrefix)
                ? "players_compare"
                : StoragePaths.Sanitize(fileNamePrefix);
            string xlsxPath = Path.Combine(outputDir, prefix + ".xlsx");
            string jsonPath = Path.Combine(outputDir, prefix + ".json");

            var summaryPairs = new List<KeyValuePair<string, object?>>
            {
                Pair("fromSnapshotId", result.FromSnapshotId),
                Pair("toSnapshotId", result.ToSnapshotId),
                Pair("fromGameDate", from.GameDate ?? ""),
                Pair("toGameDate", to.GameDate ?? ""),
                Pair("fromCount", result.FromCount),
                Pair("toCount", result.ToCount),
                Pair("addedCount", result.AddedCount),
                Pair("removedCount", result.RemovedCount),
                Pair("changedCount", result.ChangedCount),
                Pair("unchangedCount", result.UnchangedCount),
                Pair("metric", result.Metric),
                Pair("keyField", options.KeyField ?? "uid"),
                Pair("topN", options.TopN),
                Pair("maxChangedFieldsPerRow", options.MaxChangedFieldsPerRow),
                Pair("fieldsCompared", result.Fields.Count),
                Pair("fromPartial", from.Partial),
                Pair("toPartial", to.Partial),
                Pair("fromSource", from.Source ?? ""),
                Pair("toSource", to.Source ?? "")
            };

            var sheets = new List<XlsxSheet>
            {
                ExportWriter.BuildKeyValueSheet("Summary", summaryPairs),
                BuildReportSheet("Changes", result.Changes, new[]
                {
                    Col("uid", "uid", 14),
                    Col("name", "name", 24),
                    Col("club", "club", 24),
                    Col("position", "position", 10),
                    Col("changed_count", "changed_count", 12),
                    Col("changed_fields", "changed_fields", 44),
                    Col("max_abs_delta", "max_abs_delta", 14, "#,##0.00")
                }),
                BuildReportSheet("Top Movers", result.TopMovers, new[]
                {
                    Col("uid", "uid", 14),
                    Col("name", "name", 24),
                    Col("club", "club", 24),
                    Col("position", "position", 10),
                    Col("value_from", "value_from", 14, "#,##0.00"),
                    Col("value_to", "value_to", 14, "#,##0.00"),
                    Col("delta", "delta", 14, "#,##0.00")
                }),
                BuildReportSheet("By Club", result.ByClub, new[]
                {
                    Col("club", "club", 24),
                    Col("total", "total", 10),
                    Col("added", "added", 10),
                    Col("removed", "removed", 10),
                    Col("changed", "changed", 10),
                    Col("unchanged", "unchanged", 10),
                    Col("metric_delta_sum", "metric_delta_sum", 16, "#,##0.00")
                }),
                BuildReportSheet("By Position", result.ByPosition, new[]
                {
                    Col("position", "position", 12),
                    Col("total", "total", 10),
                    Col("added", "added", 10),
                    Col("removed", "removed", 10),
                    Col("changed", "changed", 10),
                    Col("unchanged", "unchanged", 10),
                    Col("metric_delta_sum", "metric_delta_sum", 16, "#,##0.00")
                }),
                XlsxWriter.MetadataSheet(BuildReportMetadata(from, to, options, result))
            };

            var xlsxAtomic = new AtomicFile();
            xlsxAtomic.Write(xlsxPath, stream => XlsxWriter.Write(stream, sheets, new[]
            {
                StringPair("creator", "DataDerby.Exporter.Core"),
                StringPair("title", "FM27 player snapshot comparison"),
                StringPair("subject", (result.FromSnapshotId ?? "") + " -> " + (result.ToSnapshotId ?? ""))
            }));

            string json = JsonUtil.Serialize(result);
            var jsonAtomic = new AtomicFile();
            jsonAtomic.Write(jsonPath, stream =>
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
                writer.Write(json);
                writer.Flush();
            });

            return result;
        }

        // ------------------------------------------------------------------
        // Comparison helpers
        // ------------------------------------------------------------------

        private static KeyValuePair<string, string> StringPair(string key, string value) =>
            new KeyValuePair<string, string>(key, value ?? "");

        private static KeyValuePair<string, object?> Pair(string key, object? value) =>
            new KeyValuePair<string, object?>(key, value);

        private static string? GetKey(RowReader row, string keyField)
        {
            object? value = row.Get(keyField);
            if (IsMissing(value) && !string.Equals(keyField, "uid", StringComparison.OrdinalIgnoreCase))
                value = row.Get("uid");
            if (IsMissing(value)) return null;

            object? normalized = ValueNormalizer.Normalize(value);
            if (normalized == null) return null;
            string key = ValueNormalizer.ToInvariantString(normalized);
            return key.Length == 0 ? null : key;
        }

        private static bool IsMissing(object? value)
        {
            return value == null || value is DBNull || (value is string s && s.Length == 0);
        }

        private static Dictionary<string, object?> BuildIdentityRow(
            string key,
            string keyField,
            RowReader? primary,
            RowReader? secondary,
            string? unused1,
            string? unused2)
        {
            object? uid = IdentityValue(primary, secondary, "uid");
            if (uid == null && !string.Equals(keyField, "uid", StringComparison.OrdinalIgnoreCase))
                uid = IdentityValue(primary, secondary, keyField);
            if (uid == null) uid = key;

            return new Dictionary<string, object?>
            {
                ["uid"] = uid,
                ["name"] = IdentityValue(primary, secondary, "name"),
                ["club"] = IdentityValue(primary, secondary, "club"),
                ["position"] = IdentityValue(primary, secondary, "position")
            };
        }

        private static object? IdentityValue(RowReader? primary, RowReader? secondary, string field)
        {
            if (primary != null)
            {
                object? value = primary.Get(field);
                if (!IsMissing(value)) return ValueNormalizer.Normalize(value);
            }
            if (secondary != null)
            {
                object? value = secondary.Get(field);
                if (!IsMissing(value)) return ValueNormalizer.Normalize(value);
            }
            return null;
        }

        private static bool ValuesEqual(object? a, object? b, out double? delta)
        {
            delta = null;
            object? na = ValueNormalizer.Normalize(a);
            object? nb = ValueNormalizer.Normalize(b);
            if (na == null && nb == null) return true;

            if (TryToDouble(na, out double da) && TryToDouble(nb, out double db))
            {
                double diff = db - da;
                if (Math.Abs(diff) <= NumericTolerance) return true;
                delta = diff;
                return false;
            }

            if (na is bool ba && nb is bool bb) return ba == bb;
            return string.Equals(ToComparableString(na), ToComparableString(nb), StringComparison.Ordinal);
        }

        private static string ToComparableString(object? normalized)
        {
            if (normalized == null) return "";
            if (normalized is string s) return s;
            if (normalized is bool b) return b ? "True" : "False";
            if (normalized is long l) return l.ToString(CultureInfo.InvariantCulture);
            if (normalized is double d) return d.ToString("R", CultureInfo.InvariantCulture);
            return Convert.ToString(normalized, CultureInfo.InvariantCulture) ?? "";
        }

        private static bool TryToDouble(object? normalized, out double number)
        {
            switch (normalized)
            {
                case long l:
                    number = l;
                    return true;
                case double d:
                    if (double.IsFinite(d)) { number = d; return true; }
                    number = 0;
                    return false;
                case string s:
                    if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
                        double.IsFinite(parsed))
                    {
                        number = parsed;
                        return true;
                    }
                    number = 0;
                    return false;
                default:
                    number = 0;
                    return false;
            }
        }

        private static void BuildGroupSummary(
            List<Dictionary<string, object?>> output,
            string groupField,
            List<string> fromOrder,
            List<string> toOrder,
            Dictionary<string, IReadOnlyDictionary<string, object?>> fromKeyed,
            Dictionary<string, IReadOnlyDictionary<string, object?>> toKeyed,
            HashSet<string> changedKeys,
            string keyField,
            string? metric,
            bool metricHasNumericValues,
            Dictionary<string, double> metricDeltas)
        {
            var groups = new Dictionary<string, GroupAggregate>(StringComparer.Ordinal);

            void AddPlayer(string key, string status, IReadOnlyDictionary<string, object?> row)
            {
                var reader = new RowReader(row);
                object? groupValue = ValueNormalizer.Normalize(reader.Get(groupField));
                string group = ValueNormalizer.ToInvariantString(groupValue);
                if (!groups.TryGetValue(group, out var agg))
                {
                    agg = new GroupAggregate();
                    groups[group] = agg;
                }
                agg.Total++;
                switch (status)
                {
                    case "added": agg.Added++; break;
                    case "removed": agg.Removed++; break;
                    case "changed": agg.Changed++; break;
                    default: agg.Unchanged++; break;
                }
                if (metricHasNumericValues && metric != null && metricDeltas.TryGetValue(key, out double delta))
                    agg.MetricDeltaSum += delta;
            }

            foreach (var key in fromOrder)
            {
                if (toKeyed.TryGetValue(key, out var toRow))
                {
                    string status = changedKeys.Contains(key) ? "changed" : "unchanged";
                    AddPlayer(key, status, toRow);
                }
                else
                {
                    AddPlayer(key, "removed", fromKeyed[key]);
                }
            }
            foreach (var key in toOrder)
            {
                if (!fromKeyed.ContainsKey(key))
                    AddPlayer(key, "added", toKeyed[key]);
            }

            var orderedGroups = groups.Keys.ToList();
            orderedGroups.Sort((a, b) =>
            {
                int cmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.CompareOrdinal(a, b);
            });

            foreach (var group in orderedGroups)
            {
                var agg = groups[group];
                output.Add(new Dictionary<string, object?>
                {
                    [groupField] = group,
                    ["total"] = agg.Total,
                    ["added"] = agg.Added,
                    ["removed"] = agg.Removed,
                    ["changed"] = agg.Changed,
                    ["unchanged"] = agg.Unchanged,
                    ["metric_delta_sum"] = metricHasNumericValues ? (object?)agg.MetricDeltaSum : null
                });
            }
        }

        private static List<IReadOnlyDictionary<string, object?>> GetRows(ExportTable? table, ExportDocument doc)
        {
            var list = new List<IReadOnlyDictionary<string, object?>>();
            if (table?.Rows != null)
            {
                foreach (var row in table.Rows)
                    if (row != null) list.Add(row);
                return list;
            }

            // Tolerant fallback for documents that only carry rows in Data.
            if (doc.Data != null)
            {
                object? candidate = null;
                if (!doc.Data.TryGetValue("players", out candidate) && !doc.Data.TryGetValue("rows", out candidate))
                    candidate = null;
                if (candidate is IEnumerable sequence && !(candidate is string))
                {
                    foreach (var item in sequence)
                    {
                        if (item is IReadOnlyDictionary<string, object?> roDict)
                        {
                            list.Add(roDict);
                        }
                        else if (item is IDictionary dict)
                        {
                            var converted = new Dictionary<string, object?>();
                            foreach (DictionaryEntry entry in dict)
                                converted[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = entry.Value;
                            list.Add(converted);
                        }
                    }
                }
            }
            return list;
        }

        private static List<KeyValuePair<string, string>> BuildReportMetadata(
            ExportDocument from,
            ExportDocument to,
            CompareOptions options,
            CompareResult result)
        {
            var list = new List<KeyValuePair<string, string>>();
            void Add(string key, string? value) =>
                list.Add(new KeyValuePair<string, string>(key, value ?? ""));

            Add("generatedUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            Add("fromSchema", from.Schema.ToString(CultureInfo.InvariantCulture));
            Add("toSchema", to.Schema.ToString(CultureInfo.InvariantCulture));
            Add("fromKind", from.Kind);
            Add("toKind", to.Kind);
            Add("fromSnapshotId", result.FromSnapshotId);
            Add("toSnapshotId", result.ToSnapshotId);
            Add("fromGameDate", from.GameDate);
            Add("toGameDate", to.GameDate);
            Add("fromCapturedUtc", from.CapturedUtc);
            Add("toCapturedUtc", to.CapturedUtc);
            Add("fromBuild", from.Build);
            Add("toBuild", to.Build);
            Add("fromInteropHash", from.InteropHash);
            Add("toInteropHash", to.InteropHash);
            Add("fromSaveKey", from.Save?.Key);
            Add("fromSaveName", from.Save?.Name);
            Add("toSaveKey", to.Save?.Key);
            Add("toSaveName", to.Save?.Name);
            Add("fromSource", from.Source);
            Add("toSource", to.Source);
            Add("fromTier", from.Tier);
            Add("toTier", to.Tier);
            Add("fromPartial", from.Partial ? "true" : "false");
            Add("toPartial", to.Partial ? "true" : "false");
            Add("keyField", options.KeyField);
            Add("metric", result.Metric);
            Add("topN", options.TopN.ToString(CultureInfo.InvariantCulture));
            Add("maxChangedFieldsPerRow", options.MaxChangedFieldsPerRow.ToString(CultureInfo.InvariantCulture));
            Add("fieldsCompared", string.Join(",", result.Fields));
            Add("ignoredFields", options.IgnoreFields == null
                ? ""
                : string.Join(",", options.IgnoreFields.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
            return list;
        }

        private static XlsxColumn Col(string key, string header, double width, string? format = null)
        {
            return new XlsxColumn { Key = key, Header = header, Width = width, NumberFormat = format };
        }

        private static XlsxSheet BuildReportSheet(
            string name,
            List<Dictionary<string, object?>> rows,
            IReadOnlyList<XlsxColumn> columns)
        {
            var converted = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
            foreach (var row in rows) converted.Add(row);
            return new XlsxSheet
            {
                Name = name,
                Columns = columns.ToList(),
                Rows = converted
            };
        }

        // ------------------------------------------------------------------
        // Row access / intermediate types
        // ------------------------------------------------------------------

        private sealed class RowReader
        {
            private readonly IReadOnlyDictionary<string, object?> _row;
            private Dictionary<string, object?>? _ci;

            public RowReader(IReadOnlyDictionary<string, object?> row)
            {
                _row = row;
            }

            public bool TryGet(string key, out object? value)
            {
                if (_row.TryGetValue(key, out value)) return true;
                if (_ci == null)
                {
                    _ci = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in _row) _ci[kv.Key] = kv.Value;
                }
                return _ci.TryGetValue(key, out value);
            }

            public object? Get(string key)
            {
                return TryGet(key, out object? value) ? value : null;
            }
        }

        private sealed class ChangedPair
        {
            public string Key = "";
            public IReadOnlyDictionary<string, object?> FromRow = null!;
            public IReadOnlyDictionary<string, object?> ToRow = null!;
            public List<string> ChangedFields = new List<string>();
            public double? MaxAbsDelta;
        }

        private sealed class MoverCandidate
        {
            public string Key = "";
            public double Delta;
            public Dictionary<string, object?> Row = null!;
        }

        private sealed class GroupAggregate
        {
            public int Total;
            public int Added;
            public int Removed;
            public int Changed;
            public int Unchanged;
            public double MetricDeltaSum;
        }
    }

    /// <summary>Optional named entry point for writing comparison reports.</summary>
    public static class CompareReportWriter
    {
        public static CompareResult WriteReport(
            ExportDocument from,
            ExportDocument to,
            string outputDir,
            CompareOptions? options = null,
            string fileNamePrefix = "players_compare")
        {
            return SnapshotComparer.WriteReport(from, to, outputDir, options, fileNamePrefix);
        }
    }
}
