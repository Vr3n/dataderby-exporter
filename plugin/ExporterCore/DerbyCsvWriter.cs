using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// CSV-only production writer. Squad/scouting export one file; competition
    /// exports separate wide team and player CSVs under the save root.
    /// </summary>
    public static partial class DerbyCsvWriter
    {
        private static readonly string[] CompetitionColumns =
        {
            "table", "competition", "country", "continent", "game_date", "metric",
            "team", "player_name", "player_uid", "player_nation", "rank", "league_position",
            "played", "won", "drawn", "lost", "goals_for", "goals_against",
            "goal_difference", "points", "form",
            "xg_rank", "xg", "xga", "xg_points",
            "value", "context_metric_1", "context_value_1",
            "context_metric_2", "context_value_2",
            "value_header", "context_header_1", "context_header_2", "section_headers"
        };

        public static ExportResult Write(ExportDocument doc, string saveRoot)
        {
            return WriteCore(doc, saveRoot, timed: false, out _);
        }

        /// <summary>
        /// Same contract as <see cref="Write(ExportDocument, string)"/> plus a
        /// lightweight stage timing breakdown for external benchmark harnesses.
        /// No files or logs are written by Core.
        /// </summary>
        public static ExportResult Write(ExportDocument doc, string saveRoot, out ExportWriteTimings timings)
        {
            return WriteCore(doc, saveRoot, timed: true, out timings);
        }

        private static ExportResult WriteCore(ExportDocument doc, string saveRoot, bool timed, out ExportWriteTimings timings)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));
            if (string.IsNullOrWhiteSpace(saveRoot))
                throw new ArgumentException("Save directory is required.", nameof(saveRoot));

            Stopwatch? sw = timed ? Stopwatch.StartNew() : null;

            // The CSV rows are shaped/normalized on demand in a single pass by
            // the streaming writer instead of deep-copying the whole document
            // into an intermediate normalized graph first.
            string kind = (doc.Kind ?? "").Trim().ToLowerInvariant();
            if (kind == "competition")
                return WriteCompetitionWide(doc, saveRoot, timed, out timings);
            string suffix;
            string fileBase;
            List<FieldDescriptor> fields;
            IEnumerable<Dictionary<string, object?>> rows;
            bool normalizeAndCleanStrings;
            bool caseInsensitiveFallback;

            switch (kind)
            {
                case "squad":
                    suffix = "squad";
                    fileBase = "squad";
                    ExportTable? squadTable = SelectSingleTable(doc, "squad");
                    fields = BuildSingleTableFields(squadTable);
                    rows = squadTable?.Rows != null
                        ? (IEnumerable<Dictionary<string, object?>>)squadTable.Rows
                        : Array.Empty<Dictionary<string, object?>>();
                    normalizeAndCleanStrings = true;
                    caseInsensitiveFallback = true;
                    break;
                case "players":
                case "players_snapshot":
                    suffix = "scouting";
                    fileBase = "scouting";
                    ExportTable? playersTable = SelectSingleTable(doc, "players");
                    fields = BuildSingleTableFields(playersTable);
                    rows = playersTable?.Rows != null
                        ? (IEnumerable<Dictionary<string, object?>>)playersTable.Rows
                        : Array.Empty<Dictionary<string, object?>>();
                    normalizeAndCleanStrings = true;
                    caseInsensitiveFallback = true;
                    break;
                default:
                    throw new NotSupportedException("Only squad, competition and scouting CSV exports are supported (got '" + (doc.Kind ?? "") + "').");
            }

            long buildEnd = timed ? sw!.ElapsedTicks : 0;

            string directory = Path.GetFullPath(saveRoot);
            Directory.CreateDirectory(directory);
            string path = ResolveCollisionFreePath(directory, doc.CapturedUtc ?? "", fileBase);
            long pathEnd = timed ? sw!.ElapsedTicks : 0;

            string written = CsvWriter.WriteStreaming(
                path, fields, rows, normalizeAndCleanStrings, skipNullRows: true,
                caseInsensitiveFallback, out int rowsWritten);

            if (timed)
            {
                sw!.Stop();
                long writeEnd = sw.ElapsedTicks;
                timings = new ExportWriteTimings(
                    TimeSpan.FromTicks(buildEnd),
                    TimeSpan.FromTicks(pathEnd - buildEnd),
                    TimeSpan.FromTicks(writeEnd - pathEnd),
                    TimeSpan.FromTicks(writeEnd),
                    rowsWritten,
                    fields.Count);
            }
            else
            {
                timings = default;
            }

            var result = new ExportResult
            {
                Directory = directory,
                CsvPath = written,
                Files = new List<string> { written },
                TableFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };
            result.TableFiles[suffix] = written;
            return result;
        }

        /// <summary>
        /// Competition files include sanitized competition and country names:
        /// <c>competition_&lt;competition_slug&gt;_&lt;country_slug&gt;</c>.
        /// Missing values become <c>unknown</c>; StoragePaths.Sanitize bounds each
        /// slug to 64 Windows-safe characters.
        /// </summary>
        private static string BuildCompetitionFileBase(ExportDocument doc)
        {
            string competition = GetExtraString(doc, "competition");
            string country = GetExtraString(doc, "country");
            string competitionSlug = StoragePaths.Sanitize(
                string.IsNullOrWhiteSpace(competition) ? "unknown" : competition.Trim());
            string countrySlug = StoragePaths.Sanitize(
                string.IsNullOrWhiteSpace(country) ? "unknown" : country.Trim());
            return "competition_" + competitionSlug + "_" + countrySlug;
        }

        private const int MaxCollisionProbes = 86400;

        private static string ResolveCollisionFreePath(string directory, string capturedUtc, string suffix)
        {
            DateTime candidate = ResolveTimestampUtc(capturedUtc);
            for (int probe = 0; probe < MaxCollisionProbes; probe++)
            {
                string stamp = candidate.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, stamp + "_" + suffix + ".csv");
                if (!File.Exists(path) && !Directory.Exists(path)) return path;
                // Same-second collision: preserve the naming contract and advance +1 second.
                candidate = candidate.AddSeconds(1);
            }
            throw new IOException("Could not find a free export filename in " + directory +
                                  " for suffix '" + suffix + "'.");
        }

        private static DateTime ResolveTimestampUtc(string capturedUtc)
        {
            if (!string.IsNullOrWhiteSpace(capturedUtc) &&
                DateTimeOffset.TryParse(capturedUtc, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                return dto.UtcDateTime;
            }
            return DateTime.UtcNow;
        }

        private static ExportTable? SelectSingleTable(ExportDocument doc, string preferredTable)
        {
            if (doc.Tables == null) return null;
            ExportTable? firstNonNull = null;
            foreach (var t in doc.Tables)
            {
                if (t == null) continue;
                if (firstNonNull == null) firstNonNull = t;
                if (string.Equals(t.Name ?? "", preferredTable, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            return firstNonNull;
        }

        private static List<FieldDescriptor> BuildSingleTableFields(ExportTable? table)
        {
            var fields = new List<FieldDescriptor>();
            if (table?.Fields == null) return fields;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in table.Fields)
            {
                if (f == null) continue;
                string key = f.Key ?? "";
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
                fields.Add(f);
            }
            return fields;
        }

        /// <summary>
        /// Per-cell preparation for squad/scouting rows: the normalization and
        /// single CleanText pass that the old NormalizeDocument + BuildSingleTable
        /// pipeline applied, minus the intermediate dictionaries/strings.
        /// </summary>
        internal static object? PrepareSingleTableValue(object? value)
        {
            if (value == null || value is DBNull) return null;
            if (value is string s) return CleanText(s);
            if (value is bool || value is long || value is int) return value;
            if (value is double d) return double.IsFinite(d) ? value : null;
            object? normalized = ExportWriter.NormalizeValue(value);
            if (normalized is string ns) return CleanText(ns);
            return normalized;
        }

        private static List<FieldDescriptor> BuildCompetitionFields()
        {
            var fields = new List<FieldDescriptor>();
            foreach (var key in CompetitionColumns)
            {
                fields.Add(new FieldDescriptor
                {
                    Key = key,
                    Label = AnalysisLabel(key),
                    Column = "derby:" + key,
                    Factory = "competition_csv",
                    Path = "",
                    Tier = "ui_binding",
                    Group = "competition"
                });
            }
            return fields;
        }

        private static string AnalysisLabel(string key)
        {
            return key.Replace("_", " ");
        }

        private const string LeagueDefaultSectionHeaders = "Pos|Inf|Team|Pld|Won|Drn|Lst|For|Ag|GD|Pts|Form";
        private const string XgDefaultSectionHeaders = "Pos.|Xpts Pos.|Team|xG|xGA|XPTS";
        private static readonly string[] LeagueDefaultHeaders =
            { "Pos", "Inf", "Team", "Pld", "Won", "Drn", "Lst", "For", "Ag", "GD", "Pts", "Form" };
        private static readonly string[] XgDefaultHeaders =
            { "Pos.", "Xpts Pos.", "Team", "xG", "xGA", "XPTS" };

        private struct SectionLabels
        {
            public string? MetricLabel;
            public string? ValueHeader;
            public string? ContextHeader1;
            public string? ContextHeader2;
            public string? ContextMetric1;
            public string? ContextMetric2;
            public string? SectionHeaders;
        }

        /// <summary>
        /// Competition rows are yielded through one reused dictionary so the
        /// combined multi-section export does not allocate a 34-entry
        /// dictionary for every row. Per-row label keys are resolved before
        /// falling back to per-table and document-level labels.
        /// </summary>
        private static IEnumerable<Dictionary<string, object?>> EnumerateCompetitionRows(ExportDocument doc)
        {
            string comp = GetExtraString(doc, "competition");
            string country = GetExtraString(doc, "country");
            string continent = GetExtraString(doc, "continent");
            string gameDate = CleanText(doc.GameDate ?? "");
            List<string> docHeaders = GetHeaderLabels(doc);
            SectionLabels docLabels = BuildDocumentLabels(doc, docHeaders);
            var row = new Dictionary<string, object?>(CompetitionColumns.Length, StringComparer.Ordinal);

            if (doc.Tables == null) yield break;
            foreach (var table in doc.Tables)
            {
                if (table == null) continue;
                string name = NormalizeTableName(table.Name);
                if (name != "table" && name != "xg" && name != "team_stats" && name != "player_stats") continue;
                if (table.Rows == null) continue;

                SectionLabels tableLabels = default;
                List<string> tableHeaders = new List<string>();
                foreach (var src in table.Rows)
                {
                    if (src == null) continue;
                    row.Clear();
                    SectionLabels rowLabels = ReadRowLabels(src);
                    List<string> effectiveHeaders;
                    SectionLabels labels = ResolveSectionLabels(
                        name, rowLabels, tableLabels, docLabels, docHeaders, tableHeaders,
                        out effectiveHeaders);
                    UpdateTableLabelCache(ref tableLabels, rowLabels, effectiveHeaders);

                    SetRow(row, "game_date", gameDate);
                    SetRow(row, "competition", FirstNonEmpty(GetCell(src, "competition"), comp));
                    SetRow(row, "country", FirstNonEmpty(GetCell(src, "country"), country));
                    SetRow(row, "continent", FirstNonEmpty(GetCell(src, "continent"), continent));

                    if (name == "table")
                    {
                        SetRow(row, "table", "league_table");
                        SetRow(row, "team", GetCell(src, "team"));
                        SetRow(row, "league_position", GetAny(src, "position", "league_position"));
                        SetRow(row, "played", GetAny(src, "games_played", "played"));
                        SetRow(row, "won", GetAny(src, "games_won", "won"));
                        SetRow(row, "drawn", GetAny(src, "games_drawn", "drawn"));
                        SetRow(row, "lost", GetAny(src, "games_lost", "lost"));
                        SetRow(row, "goals_for", GetCell(src, "goals_for"));
                        SetRow(row, "goals_against", GetCell(src, "goals_against"));
                        SetRow(row, "goal_difference", GetCell(src, "goal_difference"));
                        SetRow(row, "points", GetCell(src, "points"));
                        // Form stays null when FM only exposes a computed icon cell.
                        SetRow(row, "form", GetAny(src, "form"));
                    }
                    else if (name == "xg")
                    {
                        SetRow(row, "table", "xg_table");
                        SetRow(row, "team", GetCell(src, "team"));
                        SetRow(row, "rank", GetAny(src, "position", "rank"));
                        SetRow(row, "league_position", GetAny(src, "position", "league_position"));
                        SetRow(row, "xg_rank", GetAny(src, "xg_position", "xg_rank"));
                        SetRow(row, "xg", GetCell(src, "xg"));
                        SetRow(row, "xga", GetCell(src, "xga"));
                        SetRow(row, "xg_points", GetAny(src, "xgp", "xg_points"));
                    }
                    else if (name == "team_stats")
                    {
                        SetRow(row, "table", "team_stats");
                        SetRow(row, "metric", NullIfEmpty(labels.MetricLabel));
                        SetRow(row, "team", GetCell(src, "team"));
                        SetRow(row, "rank", GetAny(src, "position", "rank"));
                        SetRow(row, "value", GetCell(src, "value"));
                        object? cv1 = GetAny(src, "context_value", "context_value_1");
                        object? cv2 = GetAny(src, "context_value_2", "context_value2");
                        SetRow(row, "context_value_1", cv1);
                        SetRow(row, "context_value_2", cv2);
                        // Emit only context labels actually resolved; missing labels stay blank.
                        if (!string.IsNullOrEmpty(labels.ContextMetric1)) SetRow(row, "context_metric_1", labels.ContextMetric1);
                        if (!string.IsNullOrEmpty(labels.ContextMetric2)) SetRow(row, "context_metric_2", labels.ContextMetric2);
                        SetRow(row, "league_position", GetAny(src, "league_position"));
                    }
                    else
                    {
                        SetRow(row, "table", "player_stats");
                        SetRow(row, "metric", NullIfEmpty(labels.MetricLabel));
                        SetRow(row, "player_name", GetAny(src, "player", "player_name"));
                        SetRow(row, "player_uid", GetAny(src, "uid", "player_uid"));
                        SetRow(row, "team", GetCell(src, "team"));
                        SetRow(row, "player_nation", GetAny(src, "nation", "player_nation"));
                        SetRow(row, "rank", GetAny(src, "position", "rank"));
                        SetRow(row, "value", GetAny(src, "statvalue", "value"));
                        object? cv1 = GetAny(src, "context_value_1", "context_value");
                        object? cv2 = GetAny(src, "context_value_2", "context_value2");
                        SetRow(row, "context_value_1", cv1);
                        SetRow(row, "context_value_2", cv2);
                        // Emit only context labels actually resolved; missing labels stay blank.
                        if (!string.IsNullOrEmpty(labels.ContextMetric1)) SetRow(row, "context_metric_1", labels.ContextMetric1);
                        if (!string.IsNullOrEmpty(labels.ContextMetric2)) SetRow(row, "context_metric_2", labels.ContextMetric2);
                    }

                    SetRow(row, "value_header", labels.ValueHeader);
                    SetRow(row, "context_header_1", labels.ContextHeader1);
                    SetRow(row, "context_header_2", labels.ContextHeader2);
                    SetRow(row, "section_headers", labels.SectionHeaders);
                    yield return row;
                }
            }
        }

        /// <summary>
        /// Replaces the old second cleaning pass over the whole competition row
        /// dictionary: CleanRowStrings applied exactly one extra CleanText to
        /// every assigned string value. SetRow does the same while assigning.
        /// Null/absent cells remain blank in CSV either way.
        /// </summary>
        private static void SetRow(Dictionary<string, object?> row, string key, object? value)
        {
            if (value == null) return;
            if (value is string s) value = CleanText(s);
            row[key] = value;
        }

        private static SectionLabels BuildDocumentLabels(ExportDocument doc, List<string> docHeaders)
        {
            SectionLabels labels = default;
            if (doc?.Extra == null)
            {
                if (docHeaders.Count > 0) labels.SectionHeaders = JoinHeaders(docHeaders);
                return labels;
            }

            labels.MetricLabel = GetExtraString(doc, "metric_label");
            labels.ValueHeader = GetExtraLabel(doc, "value_header");
            labels.ContextHeader1 = GetExtraLabel(doc, "context_header_1");
            labels.ContextHeader2 = GetExtraLabel(doc, "context_header_2");
            labels.ContextMetric1 = NormalizeMetricKey(GetExtraLabel(doc, "context_metric_1"));
            labels.ContextMetric2 = NormalizeMetricKey(GetExtraLabel(doc, "context_metric_2"));
            labels.SectionHeaders = GetExtraLabel(doc, "section_headers");

            if (TryGetIgnoreCase(doc.Extra, "contextLabels", out var contextRaw) && contextRaw != null)
            {
                object? norm = JsonUtil.NormalizeObject(contextRaw);
                if (norm is IDictionary<string, object?> map)
                {
                    labels.MetricLabel = FirstNonEmptyString(labels.MetricLabel, GetMapLabel(map, "metric_label"));
                    labels.ValueHeader = FirstNonEmptyString(labels.ValueHeader, GetMapLabel(map, "value_header"));
                    labels.ContextHeader1 = FirstNonEmptyString(labels.ContextHeader1,
                        FirstNonEmptyString(GetMapLabel(map, "context_header_1"), GetMapLabel(map, "context_1")));
                    labels.ContextHeader2 = FirstNonEmptyString(labels.ContextHeader2,
                        FirstNonEmptyString(GetMapLabel(map, "context_header_2"), GetMapLabel(map, "context_2")));
                    labels.ContextMetric1 = FirstNonEmptyString(labels.ContextMetric1,
                        NormalizeMetricKey(GetMapLabel(map, "context_metric_1")));
                    labels.ContextMetric2 = FirstNonEmptyString(labels.ContextMetric2,
                        NormalizeMetricKey(GetMapLabel(map, "context_metric_2")));
                    labels.SectionHeaders = FirstNonEmptyString(labels.SectionHeaders, GetMapLabel(map, "section_headers"));
                }
            }

            string ctxRaw1, ctxRaw2;
            ReadContextLabels(doc, out ctxRaw1, out ctxRaw2);
            labels.ContextHeader1 = FirstNonEmptyString(labels.ContextHeader1, ctxRaw1);
            labels.ContextHeader2 = FirstNonEmptyString(labels.ContextHeader2, ctxRaw2);
            if (string.IsNullOrEmpty(labels.ContextMetric1) && !string.IsNullOrEmpty(ctxRaw1))
                labels.ContextMetric1 = HeaderToMetricName(ctxRaw1);
            if (string.IsNullOrEmpty(labels.ContextMetric2) && !string.IsNullOrEmpty(ctxRaw2))
                labels.ContextMetric2 = HeaderToMetricName(ctxRaw2);

            if (string.IsNullOrEmpty(labels.SectionHeaders) && docHeaders.Count > 0)
                labels.SectionHeaders = JoinHeaders(docHeaders);
            return labels;
        }

        private static string GetExtraLabel(ExportDocument doc, string key)
        {
            if (doc?.Extra == null) return "";
            if (!TryGetIgnoreCase(doc.Extra, key, out var raw) || raw == null) return "";
            return CleanLabelValue(raw);
        }

        private static string GetMapLabel(IDictionary<string, object?> map, string key)
        {
            if (map == null) return "";
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return CleanLabelValue(kv.Value);
            }
            return "";
        }

        private static string CleanLabelValue(object? raw)
        {
            if (raw == null) return "";
            object? norm = ExportWriter.NormalizeValue(raw);
            if (norm == null) return "";
            if (norm is string s) return CleanText(s);
            if (norm is List<object?> list) return JoinLabelList(list);
            if (norm is IDictionary || norm is IEnumerable && !(norm is string)) return "";
            return CleanText(ValueNormalizer.ToInvariantString(norm));
        }

        private static string JoinLabelList(List<object?> list)
        {
            StringBuilder? sb = null;
            for (int i = 0; i < list.Count; i++)
            {
                string s = CleanLabelValue(list[i]);
                if (s.Length == 0) continue;
                if (sb == null) sb = new StringBuilder();
                else sb.Append('|');
                sb.Append(s);
            }
            return sb?.ToString() ?? "";
        }

        private static string JoinHeaders(List<string>? headers)
        {
            if (headers == null || headers.Count == 0) return "";
            var sb = new StringBuilder(headers.Count * 6);
            for (int i = 0; i < headers.Count; i++)
            {
                if (i > 0) sb.Append('|');
                sb.Append(headers[i]);
            }
            return sb.ToString();
        }

        private static List<string> SplitHeaders(string? sectionHeaders)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(sectionHeaders)) return result;
            int start = 0;
            for (int i = 0; i <= sectionHeaders.Length; i++)
            {
                if (i == sectionHeaders.Length || sectionHeaders[i] == '|')
                {
                    string part = sectionHeaders.Substring(start, i - start).Trim();
                    if (part.Length > 0) result.Add(part);
                    start = i + 1;
                }
            }
            return result;
        }

        private static SectionLabels ReadRowLabels(Dictionary<string, object?> row)
        {
            if (row.Count == 0) return default;
            object? m, vh, ch1, ch2, cm1, cm2, sh;
            bool exact = row.TryGetValue("metric_label", out m);
            exact |= row.TryGetValue("value_header", out vh);
            exact |= row.TryGetValue("context_header_1", out ch1);
            exact |= row.TryGetValue("context_header_2", out ch2);
            exact |= row.TryGetValue("context_metric_1", out cm1);
            exact |= row.TryGetValue("context_metric_2", out cm2);
            exact |= row.TryGetValue("section_headers", out sh);
            if (!exact) return default;
            SectionLabels labels = default;
            labels.MetricLabel = CleanLabelValue(Get(row, "metric_label"));
            labels.ValueHeader = CleanLabelValue(Get(row, "value_header"));
            labels.ContextHeader1 = CleanLabelValue(Get(row, "context_header_1"));
            labels.ContextHeader2 = CleanLabelValue(Get(row, "context_header_2"));
            labels.ContextMetric1 = CleanLabelValue(Get(row, "context_metric_1"));
            labels.ContextMetric2 = CleanLabelValue(Get(row, "context_metric_2"));
            labels.SectionHeaders = CleanLabelValue(Get(row, "section_headers"));
            return labels;
        }

        private static void UpdateTableLabelCache(ref SectionLabels tableLabels, SectionLabels rowLabels, List<string> effectiveHeaders)
        {
            if (!string.IsNullOrEmpty(rowLabels.MetricLabel)) tableLabels.MetricLabel = rowLabels.MetricLabel;
            if (!string.IsNullOrEmpty(rowLabels.ValueHeader)) tableLabels.ValueHeader = rowLabels.ValueHeader;
            if (!string.IsNullOrEmpty(rowLabels.ContextHeader1)) tableLabels.ContextHeader1 = rowLabels.ContextHeader1;
            if (!string.IsNullOrEmpty(rowLabels.ContextHeader2)) tableLabels.ContextHeader2 = rowLabels.ContextHeader2;
            if (!string.IsNullOrEmpty(rowLabels.ContextMetric1)) tableLabels.ContextMetric1 = rowLabels.ContextMetric1;
            if (!string.IsNullOrEmpty(rowLabels.ContextMetric2)) tableLabels.ContextMetric2 = rowLabels.ContextMetric2;
            if (!string.IsNullOrEmpty(rowLabels.SectionHeaders)) tableLabels.SectionHeaders = rowLabels.SectionHeaders;
        }

        private static SectionLabels ResolveSectionLabels(
            string tableName,
            SectionLabels row,
            SectionLabels tableCache,
            SectionLabels docLabels,
            List<string> docHeaders,
            List<string> tableHeaders,
            out List<string> effectiveHeaders)
        {
            List<string> rowHeaders = SplitHeaders(row.SectionHeaders);
            List<string> cachedHeaders = tableHeaders != null && tableHeaders.Count > 0
                ? tableHeaders
                : SplitHeaders(tableCache.SectionHeaders);

            if (rowHeaders.Count > 0) effectiveHeaders = rowHeaders;
            else if (cachedHeaders.Count > 0) effectiveHeaders = cachedHeaders;
            else if (tableName == "table") effectiveHeaders = new List<string>(LeagueDefaultHeaders);
            else if (tableName == "xg") effectiveHeaders = new List<string>(XgDefaultHeaders);
            else if (docHeaders != null && docHeaders.Count > 0) effectiveHeaders = docHeaders;
            else effectiveHeaders = new List<string>();

            SectionLabels resolved = default;
            if (tableName == "team_stats" || tableName == "player_stats")
            {
                int valueSlot = tableName == "team_stats" ? 2 : 4;
                int c1Slot = tableName == "team_stats" ? 3 : 5;
                int c2Slot = tableName == "team_stats" ? 4 : 6;

                string metric = FirstNonEmptyString(row.MetricLabel,
                    FirstNonEmptyString(tableCache.MetricLabel, docLabels.MetricLabel));
                if (metric.Length == 0) metric = DeriveMetricFromHeaders(effectiveHeaders, tableName);
                resolved.MetricLabel = metric;

                resolved.ValueHeader = FirstNonEmptyString(row.ValueHeader,
                    FirstNonEmptyString(Slot(effectiveHeaders, valueSlot),
                        FirstNonEmptyString(tableCache.ValueHeader, docLabels.ValueHeader)));
                resolved.ContextHeader1 = FirstNonEmptyString(row.ContextHeader1,
                    FirstNonEmptyString(Slot(effectiveHeaders, c1Slot),
                        FirstNonEmptyString(tableCache.ContextHeader1, docLabels.ContextHeader1)));
                resolved.ContextHeader2 = FirstNonEmptyString(row.ContextHeader2,
                    FirstNonEmptyString(Slot(effectiveHeaders, c2Slot),
                        FirstNonEmptyString(tableCache.ContextHeader2, docLabels.ContextHeader2)));

                resolved.ContextMetric1 = NormalizeMetricKey(row.ContextMetric1);
                if (string.IsNullOrEmpty(resolved.ContextMetric1)) resolved.ContextMetric1 = HeaderToMetricName(resolved.ContextHeader1);
                if (string.IsNullOrEmpty(resolved.ContextMetric1)) resolved.ContextMetric1 = NormalizeMetricKey(tableCache.ContextMetric1);
                if (string.IsNullOrEmpty(resolved.ContextMetric1)) resolved.ContextMetric1 = NormalizeMetricKey(docLabels.ContextMetric1);

                resolved.ContextMetric2 = NormalizeMetricKey(row.ContextMetric2);
                if (string.IsNullOrEmpty(resolved.ContextMetric2)) resolved.ContextMetric2 = HeaderToMetricName(resolved.ContextHeader2);
                if (string.IsNullOrEmpty(resolved.ContextMetric2)) resolved.ContextMetric2 = NormalizeMetricKey(tableCache.ContextMetric2);
                if (string.IsNullOrEmpty(resolved.ContextMetric2)) resolved.ContextMetric2 = NormalizeMetricKey(docLabels.ContextMetric2);

                resolved.SectionHeaders = FirstNonEmptyString(row.SectionHeaders,
                    FirstNonEmptyString(tableCache.SectionHeaders, JoinHeaders(effectiveHeaders)));
            }
            else
            {
                // League/xG section headers fall back to their fixed visible
                // FM27 views; optional per-row label keys are still honored.
                resolved.ValueHeader = FirstNonEmptyString(row.ValueHeader, tableCache.ValueHeader);
                resolved.ContextHeader1 = FirstNonEmptyString(row.ContextHeader1, tableCache.ContextHeader1);
                resolved.ContextHeader2 = FirstNonEmptyString(row.ContextHeader2, tableCache.ContextHeader2);
                resolved.ContextMetric1 = FirstNonEmptyString(NormalizeMetricKey(row.ContextMetric1), NormalizeMetricKey(tableCache.ContextMetric1));
                resolved.ContextMetric2 = FirstNonEmptyString(NormalizeMetricKey(row.ContextMetric2), NormalizeMetricKey(tableCache.ContextMetric2));
                if (string.IsNullOrEmpty(resolved.ContextMetric1) && !string.IsNullOrEmpty(resolved.ContextHeader1))
                    resolved.ContextMetric1 = HeaderToMetricName(resolved.ContextHeader1);
                if (string.IsNullOrEmpty(resolved.ContextMetric2) && !string.IsNullOrEmpty(resolved.ContextHeader2))
                    resolved.ContextMetric2 = HeaderToMetricName(resolved.ContextHeader2);
                string section = FirstNonEmptyString(row.SectionHeaders, tableCache.SectionHeaders);
                if (section.Length == 0)
                    section = JoinHeaders(effectiveHeaders);
                resolved.SectionHeaders = section;
            }
            return resolved;
        }

        private static string Slot(List<string> headers, int index)
        {
            if (headers == null || index < 0 || index >= headers.Count) return "";
            return headers[index] ?? "";
        }

        private static string NormalizeMetricKey(string? value)
        {
            return HeaderToMetricName(value) ?? "";
        }

        private static string NormalizeTableName(string raw)
        {
            string n = CleanText(raw ?? "").ToLowerInvariant();
            switch (n)
            {
                case "table": case "league_table": case "league table": case "leaguetable":
                case "league": case "standings":
                    return "table";
                case "xg": case "xg_table": case "xg table": case "xgtable":
                case "expected_goals": case "expected goals":
                    return "xg";
                case "team_stats": case "team stats": case "teamstats":
                    return "team_stats";
                case "player_stats": case "player stats": case "playerstats":
                    return "player_stats";
                default:
                    return n;
            }
        }

        private static string HeaderToMetricName(string? header)
        {
            if (string.IsNullOrWhiteSpace(header)) return "";
            string h = NormalizeHeaderText(header!);
            if (h.Length == 0) return "";
            switch (h)
            {
                case "pos": case "pos.": case "position": case "rank": case "#": return "rank";
                case "pld": case "played": case "games played": return "played";
                case "won": case "games won": return "won";
                case "drawn": case "drn": case "games drawn": return "drawn";
                case "lost": case "lst": case "games lost": return "lost";
                case "for": case "goals for": return "goals_for";
                case "ag": case "against": case "goals against": return "goals_against";
                case "gd": case "goal difference": return "goal_difference";
                case "pts": case "points": return "points";
                case "xpts pos": case "xg position": case "xg pos": case "x g position": return "xg_rank";
                case "xpts": case "xg points": return "xg_points";
                case "xg": return "xg";
                case "xga": return "xga";
                case "player": case "player name": case "name": return "player_name";
                case "team": case "club": return "team";
                case "nation": case "nat": return "nation";
                case "av r": case "av r.": case "avg r": case "avg rating": case "average rating": case "rating": return "average_rating";
                case "pom": case "pom.": case "player of the match": case "player of match": return "player_of_the_match";
                case "apps": case "app": case "appearances": return "appearances";
                case "avg. poss": case "avg poss": case "avg possession": case "average possession": return "average_possession";
                case "pass c": case "passes c": case "passes completed": case "completed passes": return "passes_completed";
                case "pas %": case "pass %": case "pass pct": case "pass completion": case "pass completion %": case "pass completion pct": return "pass_completion_pct";
                case "league pos": case "league position": case "lg pos": case "lg position": return "league_position";
                case "goals": case "goal": return "goals";
                case "assists": case "assist": return "assists";
                case "minutes": case "mins": case "minutes played": return "minutes_played";
                case "value": return "value";
                case "salary": return "salary";
                case "spend": return "spend";
                case "finances": return "finances";
            }
            var sb = new StringBuilder(h.Length + 4);
            bool lastUnderscore = false;
            foreach (char ch in h)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                    lastUnderscore = false;
                }
                else if (ch == '%')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
                    sb.Append("pct");
                    lastUnderscore = false;
                }
                else if (!lastUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastUnderscore = true;
                }
            }
            return sb.ToString().Trim('_');
        }

        private static string NormalizeHeaderText(string? header)
        {
            string s = CleanText(header ?? "").ToLowerInvariant();
            var sb = new StringBuilder(s.Length);
            bool lastSpace = false;
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch) || ch == '%' || ch == '#')
                {
                    sb.Append(ch);
                    lastSpace = false;
                }
                else if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        private static readonly string[] Context1Keys =
            { "context_1", "context1", "context-value-1", "context_value_1", "contextLabel1", "context_label_1", "1" };
        private static readonly string[] Context2Keys =
            { "context_2", "context2", "context-value-2", "context_value_2", "contextLabel2", "context_label_2", "2" };

        private static void ReadContextLabels(ExportDocument doc, out string context1, out string context2)
        {
            context1 = "";
            context2 = "";
            if (doc?.Extra == null) return;
            try
            {
                if (TryGetIgnoreCase(doc.Extra, "contextLabels", out var found) && found != null)
                    ParseContextLabelsValue(found, out context1, out context2);
                if (string.IsNullOrWhiteSpace(context1))
                    context1 = FirstNonEmptyString(GetExtraRawString(doc, "context_1"), FirstNonEmptyString(GetExtraRawString(doc, "context1"), GetExtraRawString(doc, "context_label_1")));
                if (string.IsNullOrWhiteSpace(context2))
                    context2 = FirstNonEmptyString(GetExtraRawString(doc, "context_2"), FirstNonEmptyString(GetExtraRawString(doc, "context2"), GetExtraRawString(doc, "context_label_2")));
            }
            catch { }
            context1 = CleanText(context1);
            context2 = CleanText(context2);
        }

        /// <summary>
        /// Tolerantly reads normalized Extra.contextLabels: dictionary, legacy
        /// IDictionary, list, JsonElement/JsonNode or JSON object/array text.
        /// </summary>
        private static void ParseContextLabelsValue(object? raw, out string context1, out string context2)
        {
            context1 = "";
            context2 = "";
            if (raw == null) return;

            if (raw is string text)
            {
                string trimmed = text.Trim();
                if (trimmed.Length == 0) return;
                if (trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    try
                    {
                        object? parsed = JsonUtil.Deserialize<object>(trimmed);
                        ParseContextLabelsValue(JsonUtil.NormalizeObject(parsed), out context1, out context2);
                    }
                    catch { }
                }
                return;
            }

            object? norm = JsonUtil.NormalizeObject(raw);
            if (norm is IDictionary<string, object?> map)
            {
                context1 = GetMapString(map, Context1Keys);
                context2 = GetMapString(map, Context2Keys);
                return;
            }
            if (norm is IDictionary legacy)
            {
                var legacyMap = new Dictionary<string, object?>();
                foreach (DictionaryEntry e in legacy)
                    legacyMap[Convert.ToString(e.Key, CultureInfo.InvariantCulture) ?? ""] = e.Value;
                context1 = GetMapString(legacyMap, Context1Keys);
                context2 = GetMapString(legacyMap, Context2Keys);
                return;
            }
            if (norm is IEnumerable sequence && !(norm is string))
            {
                int index = 0;
                foreach (var item in sequence)
                {
                    string s = StringFromRaw(item);
                    if (s.Length == 0) continue;
                    if (index == 0) context1 = s;
                    else if (index == 1) { context2 = s; break; }
                    index++;
                }
            }
        }

        private static string GetMapString(IDictionary<string, object?> map, params string[] keys)
        {
            if (map == null) return "";
            foreach (var k in keys)
            {
                foreach (var kv in map)
                {
                    if (!string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase)) continue;
                    string s = StringFromRaw(kv.Value);
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
            return "";
        }

        private static string StringFromRaw(object? value)
        {
            if (value == null) return "";
            object? norm = ExportWriter.NormalizeValue(value);
            if (norm == null) return "";
            if (norm is string s) return CleanText(s);
            if (norm is IDictionary || norm is IEnumerable && !(norm is string)) return "";
            return CleanText(ValueNormalizer.ToInvariantString(norm) ?? "");
        }

        private static string GetExtraRawString(ExportDocument doc, string key)
        {
            if (doc?.Extra == null) return "";
            if (!TryGetIgnoreCase(doc.Extra, key, out var v) || v == null) return "";
            return StringFromRaw(v);
        }

        private static bool TryGetIgnoreCase<T>(IDictionary<string, T> map, string key, out T value)
        {
            value = default!;
            if (map == null || string.IsNullOrEmpty(key)) return false;
            if (map.TryGetValue(key, out var found))
            {
                value = found!;
                return true;
            }
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value!;
                    return true;
                }
            }
            return false;
        }

        private static List<string> GetHeaderLabels(ExportDocument doc)
        {
            var labels = new List<string>();
            if (doc?.Extra == null) return labels;
            if (!TryGetIgnoreCase(doc.Extra, "headerLabels", out var raw) || raw == null) return labels;
            object? norm = JsonUtil.NormalizeObject(raw);
            if (norm is List<object?> list)
            {
                foreach (var item in list)
                {
                    string s = StringFromRaw(item);
                    if (s.Length > 0) labels.Add(s);
                }
            }
            return labels;
        }

        private static string DeriveMetricFromHeaders(List<string> headers, string table)
        {
            if (headers == null || headers.Count == 0) return "";
            if (table == "player_stats")
            {
                // Default player-stats view: Pos, Player, Team, Nation, Av R, PoM, Apps.
                if (headers.Count > 4)
                {
                    string m = HeaderToMetricName(headers[4]);
                    if (!string.IsNullOrEmpty(m) && m != "value" && m != "rank" && m != "average_rating_placeholder") return m;
                }
                foreach (var h in headers)
                {
                    string m = HeaderToMetricName(h);
                    if (string.IsNullOrEmpty(m)) continue;
                    if (m == "rank" || m == "player_name" || m == "team" || m == "nation" || m == "value" || m == "league_position") continue;
                    return m;
                }
            }
            else if (table == "team_stats")
            {
                if (headers.Count > 2)
                {
                    string raw = headers[2];
                    string m = HeaderToMetricName(raw);
                    if (!string.IsNullOrEmpty(m) && m != "value" && m != "rank" && m != "team" && m != "league_position") return m;
                }
            }
            return "";
        }

        private static object? Get(Dictionary<string, object?> row, string key)
        {
            if (row == null) return null;
            if (row.TryGetValue(key, out var v)) return v;
            foreach (var kv in row)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            return null;
        }

        private static object? GetCell(Dictionary<string, object?> row, string key)
        {
            object? v = Get(row, key);
            if (v == null) return null;
            v = ExportWriter.NormalizeValue(v);
            if (v == null) return null;
            if (v is string s)
            {
                string clean = CleanText(s);
                return clean.Length == 0 ? null : clean;
            }
            return v;
        }

        private static string GetCellString(Dictionary<string, object?> row, string key)
        {
            object? v = GetCell(row, key);
            if (v == null) return "";
            if (v is string s) return s;
            return ValueNormalizer.ToInvariantString(ValueNormalizer.Normalize(v)) ?? "";
        }

        private static object? GetAny(Dictionary<string, object?> row, params string[] keys)
        {
            foreach (var k in keys)
            {
                object? v = GetCell(row, k);
                if (v == null) continue;
                if (v is string s && s.Length == 0) continue;
                return v;
            }
            return null;
        }

        private static string GetExtraString(ExportDocument doc, string key)
        {
            return CleanText(GetExtraRawString(doc, key));
        }

        private static string FirstNonEmptyString(string? a, string? b)
        {
            if (!string.IsNullOrWhiteSpace(a)) return a!;
            return b ?? "";
        }

        private static object? NullIfEmpty(string? s)
        {
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        private static object? FirstNonEmpty(object? a, string b)
        {
            if (a != null)
            {
                string s = a is string str ? str : (ValueNormalizer.ToInvariantString(ValueNormalizer.Normalize(a)) ?? "");
                s = CleanText(s);
                if (!string.IsNullOrWhiteSpace(s)) return a is string ? s : a;
            }
            string bb = CleanText(b ?? "");
            return string.IsNullOrWhiteSpace(bb) ? null : bb;
        }

        private static readonly HashSet<string> RecognizedRichTextTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "align", "allcaps", "alpha", "b", "br", "color", "cspace", "em", "font", "font-weight",
            "gradient", "i", "indent", "line-height", "line-indent", "link", "lowercase", "margin", "mark",
            "material", "mspace", "nobr", "noparse", "p", "page", "pos", "quad", "rotate", "s", "size",
            "smallcaps", "space", "span", "sprite", "strikethrough", "strong", "style", "sub", "sup", "u",
            "uppercase", "voffset", "width"
        };

        /// <summary>
        /// Strips only recognized rich-text tags (color/link/style/b/i/u/etc);
        /// literal comparisons such as "Wages &lt; 10k" are preserved verbatim.
        /// </summary>
        private static string StripRecognizedRichTextTags(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            int search = 0;
            StringBuilder? sb = null;
            int copyStart = 0;
            while (search < s.Length)
            {
                int lt = s.IndexOf('<', search);
                if (lt < 0) break;
                int consumed = TryRecognizedTagLength(s, lt, out bool isBreak);
                if (consumed > 0)
                {
                    if (sb == null) sb = new StringBuilder(s.Length);
                    if (lt > copyStart) sb.Append(s, copyStart, lt - copyStart);
                    if (isBreak) sb.Append(' ');
                    search = lt + consumed;
                    copyStart = search;
                    continue;
                }
                search = lt + 1;
            }
            if (sb == null) return s;
            if (copyStart < s.Length) sb.Append(s, copyStart, s.Length - copyStart);
            return sb.ToString();
        }

        private static int TryRecognizedTagLength(string s, int start, out bool isBreak)
        {
            isBreak = false;
            int i = start + 1;
            if (i >= s.Length) return 0;
            bool closing = false;
            if (s[i] == '/')
            {
                closing = true;
                i++;
            }
            int nameStart = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '-' || s[i] == '_')) i++;
            if (i == nameStart || !char.IsLetter(s[nameStart])) return 0;
            string name = s.Substring(nameStart, i - nameStart);
            if (!RecognizedRichTextTags.Contains(name)) return 0;
            if (i >= s.Length) return 0;

            if (closing)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (i >= s.Length || s[i] != '>') return 0;
                return i - start + 1;
            }

            char next = s[i];
            if (!(next == '>' || next == '/' || next == '=' || char.IsWhiteSpace(next))) return 0;
            int j = i;
            while (j < s.Length && s[j] != '>')
            {
                if (s[j] == '<') return 0;
                j++;
            }
            if (j >= s.Length) return 0;
            isBreak = string.Equals(name, "br", StringComparison.OrdinalIgnoreCase);
            return j - start + 1;
        }

        /// <summary>
        /// Shared cell cleaner: strips recognized rich-text tags on the original
        /// markup, then decodes named/numeric entities exactly once (never feeding
        /// decoded '&lt;' back into the tag stripper), then collapses controls and
        /// whitespace and trims. Strings that are already clean are returned as-is.
        /// </summary>
        internal static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (IsCleanTextAsIs(s)) return s;
            string t = StripRecognizedRichTextTags(s);
            if (t.IndexOf('&') >= 0) t = WebUtility.HtmlDecode(t) ?? "";
            return CollapseWhitespace(t);
        }

        private static bool IsCleanTextAsIs(string s)
        {
            int last = s.Length - 1;
            for (int i = 0; i <= last; i++)
            {
                char ch = s[i];
                if (ch == '<' || ch == '&') return false;
                if (ch == ' ')
                {
                    if (i == 0 || i == last || s[i - 1] == ' ') return false;
                }
                else if (ch < 0x20 || ch == 0x7f || (ch > 0x7f && (char.IsControl(ch) || char.IsWhiteSpace(ch))))
                {
                    return false;
                }
            }
            return true;
        }

        private static string CollapseWhitespace(string t)
        {
            if (string.IsNullOrEmpty(t)) return "";
            Span<char> initial = stackalloc char[256];
            Span<char> dest = initial;
            if (t.Length > initial.Length) dest = new char[t.Length];
            int pos = 0;
            bool pendingSpace = false;
            for (int i = 0; i < t.Length; i++)
            {
                char ch = t[i];
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    if (pos > 0) pendingSpace = true;
                    continue;
                }
                if (pendingSpace) { dest[pos++] = ' '; pendingSpace = false; }
                dest[pos++] = ch;
            }
            return pos == 0 ? "" : new string(dest.Slice(0, pos));
        }
    }
}
