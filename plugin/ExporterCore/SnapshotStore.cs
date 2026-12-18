using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace DataDerby.Exporter.Core
{
    /// <summary>Reads canonical player snapshot files produced by ExportWriter.</summary>
    public static class SnapshotStore
    {
        /// <summary>
        /// Loads meta.json (validating schema) and players.jsonl.gz into an
        /// ExportDocument whose players table has its rows populated.
        /// </summary>
        public static ExportDocument LoadPlayersSnapshot(string snapshotDir)
        {
            if (string.IsNullOrWhiteSpace(snapshotDir))
                throw new ArgumentException("Snapshot directory is required.", nameof(snapshotDir));
            if (!Directory.Exists(snapshotDir))
                throw new DirectoryNotFoundException("Snapshot directory not found: " + snapshotDir);

            string metaPath = Path.Combine(snapshotDir, "meta.json");
            string gzipPath = Path.Combine(snapshotDir, "players.jsonl.gz");
            if (!File.Exists(metaPath))
                throw new FileNotFoundException("Snapshot meta.json not found.", metaPath);
            if (!File.Exists(gzipPath))
                throw new FileNotFoundException("Snapshot players.jsonl.gz not found.", gzipPath);

            ExportDocument doc = ExportWriter.ReadJson(metaPath);
            List<Dictionary<string, object?>> rows = ReadJsonlGz(gzipPath);

            ExportTable? table = ExportWriter.FindTable(doc, "players");
            if (table == null)
            {
                if (doc.Tables.Count > 0)
                {
                    table = doc.Tables[0];
                }
                else
                {
                    table = new ExportTable
                    {
                        Name = "players",
                        CsvFile = "players.csv",
                        SheetName = "Players"
                    };
                    doc.Tables.Add(table);
                }
            }

            if (string.IsNullOrWhiteSpace(table.Name)) table.Name = "players";
            table.Rows = rows;

            if (table.Fields.Count == 0 && rows.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    foreach (var key in row.Keys)
                    {
                        if (string.IsNullOrEmpty(key)) continue;
                        if (seen.Add(key))
                            table.Fields.Add(new FieldDescriptor { Key = key, Label = key });
                    }
                }
            }

            return doc;
        }

        /// <summary>Reads gzip-compressed JSONL into normalized row dictionaries.</summary>
        public static List<Dictionary<string, object?>> ReadJsonlGz(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("JSONL gzip path is required.", nameof(path));
            if (!File.Exists(path))
                throw new FileNotFoundException("Gzip JSONL file not found.", path);

            var rows = new List<Dictionary<string, object?>>();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);

            string? line;
            int lineNumber = 0;
            while ((line = reader.ReadLine()) != null)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var row = JsonUtil.Deserialize<Dictionary<string, object?>>(line);
                    rows.Add(row);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException || ex is ArgumentException)
                {
                    throw new InvalidDataException(
                        $"Invalid JSONL at line {lineNumber} of '{path}': {ex.Message}", ex);
                }
            }

            return rows;
        }
    }
}
