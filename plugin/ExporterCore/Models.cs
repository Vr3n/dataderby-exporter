using System;
using System.Collections.Generic;
using System.IO;

namespace DataDerby.Exporter.Core
{
    /// <summary>Identity of the FM save an export belongs to.</summary>
    public sealed class SaveInfo
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// <summary>Describes one exported field and its provenance.</summary>
    public sealed class FieldDescriptor
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string? Column { get; set; }
        public string? Factory { get; set; }
        public string? Path { get; set; }
        public string Tier { get; set; } = "ui_binding";
        public string? Unit { get; set; }
        public string? Group { get; set; }
        public string? NumberFormat { get; set; }
    }

    /// <summary>One flat table inside an export document (also one CSV file).</summary>
    public sealed class ExportTable
    {
        public string Name { get; set; } = "";
        public string CsvFile { get; set; } = "";
        public string SheetName { get; set; } = "";
        public bool WriteSheet { get; set; } = true;
        public List<FieldDescriptor> Fields { get; set; } = new List<FieldDescriptor>();
        public List<Dictionary<string, object?>> Rows { get; set; } = new List<Dictionary<string, object?>>();
    }

    /// <summary>
    /// Canonical export document. Property order is the JSON property order, so
    /// <see cref="Schema"/> is always serialized first.
    /// </summary>
    public sealed class ExportDocument
    {
        public int Schema { get; set; } = 1;
        public string Kind { get; set; } = "";
        public string CapturedUtc { get; set; } = "";
        public string GameDate { get; set; } = "";
        public string Build { get; set; } = "";
        public string InteropHash { get; set; } = "";
        public SaveInfo Save { get; set; } = new SaveInfo();
        public string Source { get; set; } = "";
        public string Tier { get; set; } = "";
        public bool Partial { get; set; }
        public List<string> PartialReasons { get; set; } = new List<string>();
        public Dictionary<string, object?> Extra { get; set; } = new Dictionary<string, object?>();
        public Dictionary<string, FieldDescriptor> Fields { get; set; } = new Dictionary<string, FieldDescriptor>();
        public Dictionary<string, object?> Data { get; set; } = new Dictionary<string, object?>();
        public List<ExportTable> Tables { get; set; } = new List<ExportTable>();
        public string? SnapshotId { get; set; }
        public string? AfterMatchId { get; set; }
        public string? MatchId { get; set; }
    }

    /// <summary>
    /// Optional stage timing breakdown for a production CSV export. Supplied
    /// only by the timing overloads so the default write path pays no clock cost.
    /// </summary>
    public readonly struct ExportWriteTimings
    {
        public ExportWriteTimings(TimeSpan build, TimeSpan pathResolve, TimeSpan write, TimeSpan total,
            int rowCount, int fieldCount)
        {
            Build = build;
            PathResolve = pathResolve;
            Write = write;
            Total = total;
            RowCount = rowCount;
            FieldCount = fieldCount;
        }

        /// <summary>Kind routing, row/field shaping and lazy cell preparation setup.</summary>
        public TimeSpan Build { get; }

        /// <summary>Directory creation and collision-free filename resolution.</summary>
        public TimeSpan PathResolve { get; }

        /// <summary>CSV rendering, UTF-8 encoding and atomic temp-file publish.</summary>
        public TimeSpan Write { get; }

        /// <summary>Whole timed window measured inside the writer (routing, path, write).</summary>
        public TimeSpan Total { get; }

        /// <summary>Rows emitted to the CSV.</summary>
        public int RowCount { get; }

        /// <summary>Columns emitted to the CSV.</summary>
        public int FieldCount { get; }
    }

    /// <summary>Files produced by an export call.</summary>
    public sealed class ExportResult
    {
        public string Directory { get; set; } = "";
        public List<string> Files { get; set; } = new List<string>();
        public Dictionary<string, string> TableFiles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string? CsvPath { get; set; }
        public string? WorkbookPath { get; set; }
        public string? JsonPath { get; set; }
        public string? GzipJsonlPath { get; set; }
        public Dictionary<string, int> RowCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Preset for one table capture (squad, competition, players).</summary>
    public sealed class TablePreset
    {
        public string Name { get; set; } = "";
        public string Factory { get; set; } = "";
        public string Csv { get; set; } = "";
        public string Sheet { get; set; } = "";
        public bool WriteSheet { get; set; } = true;
        public List<FieldDescriptor> Fields { get; set; } = new List<FieldDescriptor>();
    }

    /// <summary>Preset for match capture.</summary>
    public sealed class MatchPreset
    {
        public Dictionary<string, string> ScoreboardPaths { get; set; } = new Dictionary<string, string>();
        public List<string> TeamInfoPaths { get; set; } = new List<string>();
        public List<string> TeamStatFields { get; set; } = new List<string>();
        public List<FieldDescriptor> PlayerFields { get; set; } = new List<FieldDescriptor>();
    }

    /// <summary>Top-level exporter preset loaded from JSON.</summary>
    public sealed class ExporterPreset
    {
        public int Schema { get; set; } = 1;
        public List<TablePreset> Squad { get; set; } = new List<TablePreset>();
        public List<TablePreset> Competition { get; set; } = new List<TablePreset>();
        public List<TablePreset> Players { get; set; } = new List<TablePreset>();
        public MatchPreset Match { get; set; } = new MatchPreset();

        /// <summary>
        /// Loads a preset from camelCase/PascalCase JSON. Missing arrays, fields
        /// and optional columns are tolerated and replaced with empty defaults.
        /// </summary>
        public static ExporterPreset Load(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("Preset JSON is empty.", nameof(json));

            ExporterPreset preset = JsonUtil.Deserialize<ExporterPreset>(json);
            return Normalize(preset);
        }

        /// <summary>Loads a preset JSON file from disk.</summary>
        public static ExporterPreset LoadFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Preset path is required.", nameof(path));
            return Load(File.ReadAllText(path));
        }

        private static ExporterPreset Normalize(ExporterPreset? preset)
        {
            if (preset == null)
                throw new InvalidDataException("Exporter preset JSON was null.");

            preset.Squad = NormalizeTables(preset.Squad);
            preset.Competition = NormalizeTables(preset.Competition);
            preset.Players = NormalizeTables(preset.Players);
            preset.Match ??= new MatchPreset();
            preset.Match.ScoreboardPaths ??= new Dictionary<string, string>();
            preset.Match.TeamInfoPaths ??= new List<string>();
            preset.Match.TeamStatFields ??= new List<string>();
            preset.Match.PlayerFields = NormalizeFields(preset.Match.PlayerFields);
            return preset;
        }

        private static List<TablePreset> NormalizeTables(List<TablePreset>? tables)
        {
            var result = new List<TablePreset>();
            if (tables == null) return result;

            foreach (var table in tables)
            {
                if (table == null) continue;
                table.Name ??= "";
                table.Factory ??= "";
                table.Csv ??= "";
                table.Sheet ??= "";
                table.Fields = NormalizeFields(table.Fields);
                result.Add(table);
            }
            return result;
        }

        private static List<FieldDescriptor> NormalizeFields(List<FieldDescriptor>? fields)
        {
            var result = new List<FieldDescriptor>();
            if (fields == null) return result;

            foreach (var field in fields)
            {
                if (field == null) continue;
                field.Key ??= "";
                field.Label ??= "";
                if (field.Tier == null) field.Tier = "ui_binding";
                result.Add(field);
            }
            return result;
        }
    }
}
