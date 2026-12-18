# DataDerby.Exporter.Core

Dependency-free (`net6.0`, BCL only) core library for the dataderby-exporter. It owns
the **CSV-only production export contract** (`ExportWriter` / `DerbyCsvWriter`),
plus reusable file, JSON and offline-reporting helpers (`CsvWriter`,
`AtomicFile`, `XlsxWriter`, `SnapshotComparer`, `SnapshotStore`, `JsonUtil`).
It has **no** Unity, game-interop or NuGet references, so it can run on the
background export worker inside the BepInEx plugin or in standalone
tools/tests.

## CSV-only export contract

Every production export writes **exactly one CSV file** under the save folder:

```text
Documents\Sports Interactive\Football Manager 27\dataderby\
  <save_name>\
    <YYYYMMDD_HHmmss>_squad.csv
    <YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>.csv
    <YYYYMMDD_HHmmss>_scouting.csv
```

- The timestamp is the UTC `CapturedUtc` (`yyyyMMdd_HHmmss`).
- Competition filenames include sanitized competition and country names, for
  example `20261215_163706_competition_Enterprise_South_England.csv`; missing
  or blank names become `unknown`. Squad and scouting filenames stay
  `<timestamp>_squad.csv` and `<timestamp>_scouting.csv`.
- `/` is never created under the export root: no per-export directories, no
  `saves/`, `squads/`, `competitions/`, `players/`, `matches/` or `snapshots/`.
- No JSON, XLSX, gzip/JSONL or compare-report files are written by an export.
- Writers write CSV with UTF-8 BOM, CRLF, RFC 4180 quoting, header = field
  keys, missing values empty, `True`/`False` booleans, ISO UTC dates and
  invariant formatting, published atomically via `AtomicFile` with fallback
  disabled (a locked destination fails with `IOException` instead of creating
  a sibling file). Floating-point doubles are rounded with
  `MidpointRounding.AwayFromZero` and formatted to **exactly two decimal
  places** (`0.30`, `18.40`, `1.50`, `7.20`, `7.07`, `6.40`; negative zero
  renders as `0.00`), while integral `long` values stay unchanged (`22`, `86`,
  `36`).

Runtime command spool, results and logs are separate from the export root:
`%LOCALAPPDATA%\dataderby-exporter` (override with `DATADERBY_EXPORTER_DIR`), with runtime
logs at `%LOCALAPPDATA%\dataderby-exporter\logs\export.log`.

## Public API

Namespace: `DataDerby.Exporter.Core`.

### Models

- `SaveInfo { Key, Name }`
- `FieldDescriptor { Key, Label, Column, Factory, Path, Tier="ui_binding",
  Unit, Group, NumberFormat }`
- `ExportTable { Name, CsvFile="", SheetName="", WriteSheet=true, Fields,
  Rows }`
- `ExportDocument { Schema=1, Kind, CapturedUtc, GameDate, Build, InteropHash,
  Save, Source, Tier, Partial, PartialReasons, Extra, Fields, Data, Tables,
  SnapshotId, AfterMatchId, MatchId }`
- `ExportResult { Directory, Files, TableFiles, CsvPath, WorkbookPath,
  JsonPath, GzipJsonlPath }`. `ExportWriteTimings` is the optional stage
  breakdown returned by the timed write overloads. Production exports populate `Directory`,
  `CsvPath`, `Files` (one path) and `TableFiles[suffix]`; the legacy
  `WorkbookPath`, `JsonPath` and `GzipJsonlPath` properties remain for
  compatibility but are `null`.
- `ExporterPreset` (`Schema`, `Squad`, `Competition`, `Players`, `Match`) with
  `Load(string json)` and `LoadFile(string path)`; camelCase/PascalCase input,
  missing arrays/optional columns tolerated. Related types: `TablePreset`,
  `MatchPreset`.

### Values and JSON

- `ValueNormalizer.Normalize(object?)` returns only `null`, `string`, `bool`,
  `long` or `double` (never `JsonElement`): numeric types normalize to
  `long`/`double`, non-finite floats to `null`, `DateTime`/`DateTimeOffset` to
  ISO UTC strings, enums/other scalars to strings, and dictionaries/sequences to
  compact JSON text.
- `JsonUtil.Options` (camelCase, compact, tolerant case-insensitive reads),
  `JsonUtil.Serialize<T>`, `JsonUtil.SerializeIndented<T>`,
  `JsonUtil.Deserialize<T>`, `JsonUtil.NormalizeObject(object?)`. Object-valued
  data reads/writes as plain CLR values (`Dictionary<string, object?>`,
  `List<object?>`, `string`, `bool`, `long`, `double`, `null`), never
  `JsonElement`. Non-finite doubles serialize as `null`. Export document roots
  always serialize `schema` first. JSON remains a library/spool format (for
  example command/result envelopes); it is not an export artifact.

### Files

- `AtomicFile` — `Write(path, Action<Stream>)` writes
  `<path>.tmp-<guid>` in the destination directory, flushes, then atomically
  replaces the target (`File.Move(..., overwrite: true)`). `new AtomicFile()`
  (default `allowFallback: true`) keeps the legacy behavior of publishing a
  timestamped sibling (`name.yyyyMMddTHHmmssfffZ.ext`) when the target is
  locked, returning that path and setting `LastFallbackPath`. Production CSV
  uses `new AtomicFile(allowFallback: false)` via `CsvWriter`: a locked target
  throws `IOException` and never publishes a non-contract filename. Temp files
  are cleaned up on failure; parent directories are created.
- `CsvWriter.Write(path, fields, rows)` — UTF-8 BOM, CRLF, RFC 4180 quoting,
  header = field keys, missing = empty, `True`/`False` booleans, invariant
  formatting with doubles rounded/formatted to exactly 2 decimal places
  (`AwayFromZero`) and longs unchanged, atomic via strict `AtomicFile`. Returns
  the actual path written.
- `XlsxWriter` — pure-BCL SpreadsheetML writer (`XlsxColumn`, `XlsxSheet`,
  `Write(path, sheets, properties?)`, `Write(Stream, sheets, properties?)`,
  `MetadataSheet(rows)`). Retained as a library utility for offline tooling and
  tests; the exporter never invokes it.

### Export routing

`ExportWriter.WriteToSaveRoot(doc, saveRoot)` validates `Schema == 1` and
routes by `doc.Kind` (case-insensitive) through `DerbyCsvWriter.Write`:

| Kind | Output file (in `saveRoot`) |
|---|---|
| `squad` | `<YYYYMMDD_HHmmss>_squad.csv` (field keys from the squad table) |
| `competition` | `<YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>.csv` (fixed long-format header below) |
| `players` or `players_snapshot` | `<YYYYMMDD_HHmmss>_scouting.csv` (field keys from the players table) |
| `match`, unknown or empty | rejected with `NotSupportedException`; no file/directory is created |

Competition slugs come from `Extra["competition"]` and `Extra["country"]`
through `StoragePaths.Sanitize`; missing values become `unknown`, so the
example output is `20261215_163706_competition_Enterprise_South_England.csv`.
All export tables format floating-point values to exactly 2 decimal places and
leave long integers unchanged.

`saveRoot` is already the per-save folder (for example
`StoragePaths.SaveRoot(root, saveName)`); the writer does not append `saves/`,
`snapshots/` or any other directory. Only one file is produced per call, even
for `players_snapshot`; there is no `meta.json`, `players.jsonl.gz`,
`players.xlsx`, snapshot directory or compare report. If a same-second filename
already exists, the writer advances the timestamp by one second to preserve the
filename contract.

Competition CSV columns (30 canonical columns in fixed order followed by 4
additive visible-label columns; long format across league table, xG table, team
stats and player stats rows):

```text
table,competition,country,continent,game_date,metric,team,player_name,player_uid,player_nation,
rank,league_position,played,won,drawn,lost,goals_for,goals_against,goal_difference,points,form,
xg_rank,xg,xga,xg_points,value,context_metric_1,context_value_1,context_metric_2,context_value_2,
value_header,context_header_1,context_header_2,section_headers
```

- `metric`, `context_metric_1` and `context_metric_2` are resolved per row from
  raw row keys (`metric_label`, `context_metric_1`, `context_metric_2`,
  `context_header_1`, `context_header_2`, `section_headers`), falling back to
  per-table cached labels and legacy document-level `Extra["contextLabels"]` /
  `Extra["headerLabels"]` only when a row omits them. A single document-level
  label set never overwrites distinct per-row metrics/sections.
- `context_metric_*` is normalized snake_case derived from the actual visible
  slot header via expanded `HeaderToMetricName` (`Pos.`, `Pld`, `For`, `Ag`,
  `GD`, `Pts`, `Xpts Pos.`, `XPTS`, `Avg. Poss`, `Pass C`, `Pas %`, `Av R`,
  `PoM`, `Apps`, `Salary`, `Spend`, `Finances`, plus arbitrary snake_case
  fallback without rejecting unknown headers).
- `xg_table` rows populate `league_position` from raw `position` (the visible
  `Pos.` column is the team's league position) in addition to `rank` and
  `xg_rank` from `xg_position`.
- `value_header`, `context_header_1` and `context_header_2` carry the exact
  parsed visible FM27 column headers (blank when unavailable); `section_headers`
  is the `|`-joined visible header row (`Pos|Inf|Team|Pld|Won|Drn|Lst|For|Ag|GD|Pts|Form`
  for league table, `Pos.|Xpts Pos.|Team|xG|xGA|XPTS` for xG table, and the
  per-row/section parsed headers for team/player stats).
- `ExportWriter.WriteToSaveRoot(doc, saveRoot, out ExportWriteTimings)` and
  `DerbyCsvWriter.Write(doc, saveRoot, out ExportWriteTimings)` are additive
  benchmark overloads that return stage timings (`Build`, `PathResolve`, `Write`,
  `Total`, `RowCount`, `FieldCount`) without writing logs or changing output.
  The default overloads pay no timing cost.
- Production CSV rows are streamed through one reusable row buffer and a single
  normalization/cleaning pass; the public `ExportWriter.NormalizeDocument` deep
  copy remains available for library callers but is not used by the CSV write
  path.

`ExportWriter.ReadJson(path)` and `ExportWriter.NormalizeDocument(doc)` remain
available as library helpers for validated/normalized `ExportDocument`
instances; they are not invoked by the CLI's removed offline commands.

### Storage paths

- `StoragePaths.DefaultRoot()` →
  `Documents/Sports Interactive/Football Manager 27/dataderby`.
- `StoragePaths.DefaultRuntimeRoot()` →
  `%LOCALAPPDATA%/dataderby-exporter` (or `DATADERBY_EXPORTER_DIR` when set; falls back to
  a temp `dataderby-exporter` folder if LocalAppData is unavailable). Used for
  `commands/`, `results/` and `logs/export.log`, never for exports.
  `DefaultLocalRuntimeRoot()` returns the built-in LocalAppData path ignoring
  the environment override.
- `StoragePaths.SaveRoot(root, saveKey)` → `<root>/<Sanitize(saveKey)>` —
  directly under the root, no `saves/` segment.
- `StoragePaths.Sanitize(value)` produces a safe Windows component (invalid
  chars/whitespace collapsed, trailing dots/underscores trimmed, reserved device
  names prefixed, ≤64 chars with hash suffix on truncation, deterministic
  `x_<hash>` fallback).

### Offline/library helpers (not part of export)

`XlsxWriter`, `SnapshotStore` and `SnapshotComparer` remain in Core for offline
use and tests, but no production export path writes their artifacts.

- `SnapshotStore.LoadPlayersSnapshot(snapshotDir)` reads a legacy
  `meta.json` + `players.jsonl.gz` snapshot directory; `ReadJsonlGz(path)`
  returns normalized rows. Retained only for compatibility with existing
  snapshot data; new exports are CSV-only and do not produce snapshots.
- `SnapshotComparer.Compare(from, to, options?)` keys by `uid` (or
  `CompareOptions.KeyField`), compares values numerically with `1e-9` absolute
  tolerance when both sides parse as numbers, else as normalized
  strings/booleans. Default ignored fields are case-insensitive:
  `captured_utc`, `source_factory`, `schema`, `build`, `interop_hash`, `save`,
  `game_date`, `snapshot_id`, `after_match_id`. Produces counted
  `Added`/`Removed`/`Changes`, `TopMovers` (chosen metric from
  `CompareOptions.Metric` if present, else first changed numeric field; sorted by
  absolute delta, capped by `TopN`), and `ByClub`/`ByPosition` aggregates.
- `SnapshotComparer.WriteReport(from, to, outputDir, options?, fileNamePrefix?)`
  (and `CompareReportWriter.WriteReport`) writes `<prefix>.xlsx` and
  `<prefix>.json` report files for library/offline use. The plugin and CLI do
  not call these during CSV exports.
- `XlsxSheet` / `XlsxWriter` supported number formats: `"0"`, `"0.00"`,
  `"0.000"`, `"0.0%"`, `"0.00%"`, `"#,##0"`, `"#,##0.00"`,
  `"yyyy-mm-dd"`; any other value becomes General. Strings are inline text
  (never formulas), null cells omitted, sheet names sanitized to ≤31 unique
  characters.

## Tests

`tools/ExporterTests` is a plain `net6.0` console test runner (no NuGet
packages). It returns a non-zero exit code on failure:

```powershell
dotnet build plugin/ExporterCore/DataDerby.Exporter.Core.csproj -c Release
dotnet build tools/ExporterTests/ExporterTests.csproj -c Release
tools/ExporterTests/bin/Release/net6.0/ExporterTests.exe
```

Coverage includes value/JSON normalization and round-trip, preset loading, CSV
(BOM/CRLF/quoting/invariant locale/missing vs zero, 2-decimal-place rounding of
doubles and unchanged long integers), atomic replacement, locked-target
fallback and strict no-fallback failure, XlsxWriter OOXML/library behavior,
CSV-only export paths and headers for `squad`, `competition` (including
competition+country filename slugs), `players` and `players_snapshot`,
one-file/no-JSON/XLSX/gzip/snapshot assertions, `match`/unknown-kind rejection
and case-insensitive kinds, `StoragePaths` (dataderby root, runtime root, direct
save root, sanitization), and the retained `SnapshotComparer` library behavior.
