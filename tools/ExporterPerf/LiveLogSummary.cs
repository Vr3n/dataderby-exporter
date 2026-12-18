using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DataDerby.Exporter.Perf
{
    internal sealed class LiveExportRecord
    {
        public DateTimeOffset TimestampUtc { get; set; }
        public string Kind { get; set; } = "";
        public string Table { get; set; } = "";
        public string ResultId { get; set; } = "";
        public string Key { get; set; } = "";
        public int? Rows { get; set; }
        public int? Fields { get; set; }
        public bool? Partial { get; set; }
        public double? CaptureMs { get; set; }
        public double? QueueWaitMs { get; set; }
        public double? WorkerWallMs { get; set; }
        public long? LoggedElapsedMs { get; set; }
        public double? TotalOutcomeMs { get; set; }
        public string File { get; set; } = "";
    }

    internal static class LiveLogSummary
    {
        public const string DefaultLogPath = @"C:\Users\Viren\AppData\Local\dataderby-exporter\logs\export.log";

        private static readonly Regex LinePrefixRegex = new Regex(
            @"^(?<ts>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z)\s+\[(?<lvl>[A-Z]+)\]\s+\[(?<cat>[a-zA-Z0-9_-]+)\]\s+(?<msg>.*)$",
            RegexOptions.Compiled);

        private static readonly Regex KindRegex = new Regex(@"\bkind=(\S+)", RegexOptions.Compiled);
        private static readonly Regex ResultIdRegex = new Regex(@"\bresultId=(\S+)", RegexOptions.Compiled);
        private static readonly Regex KeyRegex = new Regex(@"\bkey=(\S+)", RegexOptions.Compiled);
        private static readonly Regex TableRegex = new Regex(@"\btable=([^\s]+)", RegexOptions.Compiled);
        private static readonly Regex RowsRegex = new Regex(@"\brows=(\d+)", RegexOptions.Compiled);
        private static readonly Regex FieldsRegex = new Regex(@"\bfields=(\d+)", RegexOptions.Compiled);
        private static readonly Regex ElapsedRegex = new Regex(@"\belapsedMs=(\d+)", RegexOptions.Compiled);
        private static readonly Regex PartialRegex = new Regex(@"\bpartial=(true|false)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex FileRegex = new Regex(@"\bfile=(.+?)(?=\s+(?:rows=|elapsedMs=|partial=|dir=)|$)", RegexOptions.Compiled);

        public static void Summarize(string logPath)
        {
            Console.WriteLine();
            Console.WriteLine($"=== Live Export Log Timing Summary ({logPath}) ===");

            if (!File.Exists(logPath))
            {
                Console.WriteLine("Log file not found; skipping live timing summary.");
                return;
            }

            // Strictly read-only with FileShare.ReadWrite so an active game process is never blocked or modified.
            var lines = new List<string>();
            using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                    lines.Add(line);
            }

            var recordsByResultId = new Dictionary<string, LiveExportRecord>(StringComparer.Ordinal);
            var recordsByKey = new Dictionary<string, LiveExportRecord>(StringComparer.Ordinal);
            var captureStartByResultId = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var captureFinishByKey = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var workerStartByKey = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var workerPendingQueue = new Queue<(DateTimeOffset Ts, string Kind, string Key)>();
            var timeline = new List<LiveExportRecord>();

            foreach (string rawLine in lines)
            {
                var m = LinePrefixRegex.Match(rawLine);
                if (!m.Success) continue;
                if (!DateTimeOffset.TryParse(m.Groups["ts"].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ts))
                    continue;

                string cat = m.Groups["cat"].Value;
                string msg = m.Groups["msg"].Value;

                string kind = MatchGroup(KindRegex, msg);
                string resultId = MatchGroup(ResultIdRegex, msg);
                string key = MatchGroup(KeyRegex, msg);
                string table = MatchGroup(TableRegex, msg);
                int? rows = TryInt(RowsRegex, msg);
                int? fields = TryInt(FieldsRegex, msg);
                long? elapsedMs = TryLong(ElapsedRegex, msg);
                bool? partial = TryBool(PartialRegex, msg);
                string file = MatchGroup(FileRegex, msg);

                if (cat == "capture")
                {
                    if (msg.StartsWith("started ", StringComparison.Ordinal) ||
                        msg.StartsWith("capture started ", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(resultId))
                        {
                            // Keep earliest capture start (panel detected vs capture started).
                            if (!captureStartByResultId.ContainsKey(resultId))
                                captureStartByResultId[resultId] = ts;

                            var rec = GetOrCreateByResultId(recordsByResultId, timeline, resultId, ts, kind);
                            if (!string.IsNullOrEmpty(table)) rec.Table = table;
                            if (fields.HasValue) rec.Fields = fields;
                        }
                    }
                    else if (msg.StartsWith("panel detected ", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(resultId) && !captureStartByResultId.ContainsKey(resultId))
                        {
                            captureStartByResultId[resultId] = ts;
                            var rec = GetOrCreateByResultId(recordsByResultId, timeline, resultId, ts, kind);
                            if (!string.IsNullOrEmpty(table)) rec.Table = table;
                        }
                    }
                    else if (msg.StartsWith("finished ", StringComparison.Ordinal))
                    {
                        LiveExportRecord? rec = null;
                        if (!string.IsNullOrEmpty(resultId))
                        {
                            rec = GetOrCreateByResultId(recordsByResultId, timeline, resultId, ts, kind);
                            if (captureStartByResultId.TryGetValue(resultId, out var cStart))
                                rec.CaptureMs = (ts - cStart).TotalMilliseconds;
                        }
                        if (!string.IsNullOrEmpty(key))
                        {
                            captureFinishByKey[key] = ts;
                            if (rec != null)
                            {
                                rec.Key = key;
                                recordsByKey[key] = rec;
                            }
                        }
                        if (rec != null)
                        {
                            if (!string.IsNullOrEmpty(table)) rec.Table = table;
                            if (rows.HasValue) rec.Rows = rows;
                            if (partial.HasValue) rec.Partial = partial;
                        }
                    }
                }
                else if (cat == "worker")
                {
                    if (msg.StartsWith("write start ", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(key))
                        {
                            workerStartByKey[key] = ts;
                            workerPendingQueue.Enqueue((ts, kind, key));
                            if (recordsByKey.TryGetValue(key, out var rec))
                            {
                                if (captureFinishByKey.TryGetValue(key, out var finTs))
                                    rec.QueueWaitMs = (ts - finTs).TotalMilliseconds;
                                if (rows.HasValue && !rec.Rows.HasValue) rec.Rows = rows;
                            }
                        }
                    }
                    else if (msg.StartsWith("write done ", StringComparison.Ordinal))
                    {
                        LiveExportRecord? rec = null;
                        DateTimeOffset? startTs = null;

                        if (!string.IsNullOrEmpty(key))
                        {
                            recordsByKey.TryGetValue(key, out rec);
                            if (workerStartByKey.TryGetValue(key, out var sTs))
                                startTs = sTs;
                        }
                        else if (workerPendingQueue.Count > 0)
                        {
                            var q = workerPendingQueue.Dequeue();
                            startTs = q.Ts;
                            recordsByKey.TryGetValue(q.Key, out rec);
                        }

                        if (rec == null)
                        {
                            rec = new LiveExportRecord { TimestampUtc = ts, Kind = kind, Key = key };
                            timeline.Add(rec);
                        }

                        if (startTs.HasValue)
                            rec.WorkerWallMs = (ts - startTs.Value).TotalMilliseconds;
                        if (elapsedMs.HasValue)
                            rec.LoggedElapsedMs = elapsedMs.Value;
                        if (rows.HasValue)
                            rec.Rows = rows.Value;
                        if (!string.IsNullOrEmpty(file))
                            rec.File = file;
                    }
                    else if (msg.StartsWith("outcome ", StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(resultId) && recordsByResultId.TryGetValue(resultId, out var rec))
                        {
                            if (captureStartByResultId.TryGetValue(resultId, out var cStart))
                                rec.TotalOutcomeMs = (ts - cStart).TotalMilliseconds;
                            if (!string.IsNullOrEmpty(file) && string.IsNullOrEmpty(rec.File))
                                rec.File = file;
                        }
                    }
                }
                else if (cat == "export" && msg.StartsWith("saved ", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(file))
                    {
                        var match = timeline.LastOrDefault(r => string.Equals(r.File, file, StringComparison.OrdinalIgnoreCase));
                        if (match != null)
                        {
                            if (elapsedMs.HasValue && !match.LoggedElapsedMs.HasValue)
                                match.LoggedElapsedMs = elapsedMs.Value;
                            if (rows.HasValue && !match.Rows.HasValue)
                                match.Rows = rows.Value;
                            if (partial.HasValue && !match.Partial.HasValue)
                                match.Partial = partial.Value;
                        }
                    }
                }
            }

            if (timeline.Count == 0)
            {
                Console.WriteLine("No export timing entries found in log.");
                return;
            }

            Console.WriteLine($"Parsed {timeline.Count} export events from {lines.Count} log lines:");
            Console.WriteLine();
            Console.WriteLine(
                $"{"UTC Timestamp",-21} {"Kind",-12} {"Src",-4} {"Rows",5} {"Capture ms",11} {"WriteWall ms",13} {"Logged ms",10} {"Outcome ms",11} {"File"}");
            Console.WriteLine(new string('-', 120));

            foreach (var r in timeline)
            {
                string src = r.ResultId.StartsWith("ui-", StringComparison.OrdinalIgnoreCase) ? "ui"
                    : r.ResultId.StartsWith("cli-", StringComparison.OrdinalIgnoreCase) ? "cli" : "-";
                string rowsStr = r.Rows.HasValue ? r.Rows.Value.ToString(CultureInfo.InvariantCulture) : "-";
                string capStr = r.CaptureMs.HasValue ? r.CaptureMs.Value.ToString("F1", CultureInfo.InvariantCulture) : "-";
                string wallStr = r.WorkerWallMs.HasValue ? r.WorkerWallMs.Value.ToString("F1", CultureInfo.InvariantCulture) : "-";
                string logStr = r.LoggedElapsedMs.HasValue ? r.LoggedElapsedMs.Value.ToString(CultureInfo.InvariantCulture) : "-";
                string outStr = r.TotalOutcomeMs.HasValue ? r.TotalOutcomeMs.Value.ToString("F1", CultureInfo.InvariantCulture) : "-";
                string fileName = string.IsNullOrEmpty(r.File) ? "-" : Path.GetFileName(r.File);

                Console.WriteLine(
                    $"{r.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),-21} {r.Kind,-12} {src,-4} {rowsStr,5} {capStr,11} {wallStr,13} {logStr,10} {outStr,11} {fileName}");
            }

            Console.WriteLine();
            Console.WriteLine("Aggregate by Kind:");
            Console.WriteLine(
                $"  {"Kind",-12} {"Count",5} {"Cap Mean",10} {"Cap Max",10} {"WriteWall Mean",15} {"Logged Mean",12} {"Logged Max",11} {"Outcome Mean",13}");
            Console.WriteLine("  " + new string('-', 95));

            foreach (var grp in timeline.GroupBy(x => string.IsNullOrEmpty(x.Kind) ? "unknown" : x.Kind))
            {
                var caps = grp.Where(x => x.CaptureMs.HasValue).Select(x => x.CaptureMs!.Value).ToList();
                var walls = grp.Where(x => x.WorkerWallMs.HasValue).Select(x => x.WorkerWallMs!.Value).ToList();
                var logged = grp.Where(x => x.LoggedElapsedMs.HasValue).Select(x => (double)x.LoggedElapsedMs!.Value).ToList();
                var outcomes = grp.Where(x => x.TotalOutcomeMs.HasValue).Select(x => x.TotalOutcomeMs!.Value).ToList();

                Console.WriteLine(
                    $"  {grp.Key,-12} {grp.Count(),5} {FmtMean(caps),10} {FmtMax(caps),10} {FmtMean(walls),15} {FmtMean(logged),12} {FmtMax(logged),11} {FmtMean(outcomes),13}");
            }
        }

        private static LiveExportRecord GetOrCreateByResultId(
            Dictionary<string, LiveExportRecord> map,
            List<LiveExportRecord> timeline,
            string resultId,
            DateTimeOffset ts,
            string kind)
        {
            if (!map.TryGetValue(resultId, out var rec))
            {
                rec = new LiveExportRecord
                {
                    TimestampUtc = ts,
                    ResultId = resultId,
                    Kind = kind
                };
                map[resultId] = rec;
                timeline.Add(rec);
            }
            else if (string.IsNullOrEmpty(rec.Kind) && !string.IsNullOrEmpty(kind))
            {
                rec.Kind = kind;
            }
            return rec;
        }

        private static string MatchGroup(Regex rx, string input)
        {
            var m = rx.Match(input);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        private static int? TryInt(Regex rx, string input)
        {
            var m = rx.Match(input);
            return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
                ? v
                : null;
        }

        private static long? TryLong(Regex rx, string input)
        {
            var m = rx.Match(input);
            return m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v)
                ? v
                : null;
        }

        private static bool? TryBool(Regex rx, string input)
        {
            var m = rx.Match(input);
            return m.Success && bool.TryParse(m.Groups[1].Value, out bool v) ? v : null;
        }

        private static string FmtMean(List<double> vals) =>
            vals.Count == 0 ? "-" : vals.Average().ToString("F1", CultureInfo.InvariantCulture) + "ms";

        private static string FmtMax(List<double> vals) =>
            vals.Count == 0 ? "-" : vals.Max().ToString("F1", CultureInfo.InvariantCulture) + "ms";
    }
}
