# ExporterPerf

Standalone `.NET 6` benchmark and live-log timing harness for `DataDerby.Exporter.Core` (`plugin/ExporterCore`).

## What it measures

1. **End-to-end export benchmark (`--mode bench` or `all`)**
   Calls `ExportWriter.WriteToSaveRoot` (which validates schema and routes through `DerbyCsvWriter.Write`) against deterministic synthetic datasets modeled on FM27 `27.2.0` schemas:
   - `squad_22x77`: 22 rows x 77 columns (typical first-team squad export)
   - `squad_5000x77`: 5,000 rows x 77 columns (large stress test)
   - `scouting_5000x73`: 5,000 rows x 73 columns (`kind="players"` -> `*_scouting.csv`)
   - `competition_4sections`: combined 4 sections (`table`: 24, `xg`: 24, `team_stats`: 24, `player_stats`: 500; 572 rows total x 30 long-format columns)

   For each case it reports:
   - Wall-clock `Mean`, `Min`, `Max` (ms) over `--iters` measured runs after `--warmup` warmup runs
   - Throughput (`Rows/s`)
   - Current-thread managed allocations (`Alloc MB`, `Alloc/Row` bytes)
   - GC collections during measured runs (`Gen0/Gen1/Gen2`)
   - Output CSV size (`File KB`)

   All writes go to a unique temporary directory under `%TEMP%` and each output file is deleted outside the timed window; the temp directory is removed in `finally`.

2. **Write-path phase breakdown (`--mode phases` or `all`)**
   Compares public `DataDerby.Exporter.Core` APIs on the same datasets:
   - `ExportWriter.WriteToSaveRoot` (canonical E2E)
   - `DerbyCsvWriter.Write` (direct writer)
   - `ExportWriter.NormalizeDocument` (deep-copy + `JsonUtil.NormalizeObject` per cell)
   - `CsvWriter.Write` (direct CSV serialization + `ValueNormalizer` + `AtomicFile`, bypassing `NormalizeDocument` and `DerbyCsvWriter.CleanText` for `squad`/`scouting`)
   - `AtomicFile.Write` with pre-rendered UTF-8 CSV bytes (pure `FileStream` write + `Flush(flushToDisk: true)` + `File.Move`)

3. **Live log timing summary (`--mode logs` or `all`)**
   Reads `%LOCALAPPDATA%\dataderby-exporter\logs\export.log` strictly read-only (`FileShare.ReadWrite`) without modifying logs. Pairs `[capture]` start/finish (`resultId`), `[worker]` write start/done (`key` / sequential fallback), logged `elapsedMs`, and `[worker]` outcome timestamps, then prints per-export and per-kind aggregates.

## Commands

Build (Release):

```powershell
dotnet build tools/ExporterPerf/ExporterPerf.csproj -c Release
```

Run full baseline suite (benchmarks + phase breakdown + live log summary):

```powershell
dotnet run --project tools/ExporterPerf/ExporterPerf.csproj -c Release -- --mode all --warmup 3 --iters 10
```

Run only synthetic E2E benchmarks:

```powershell
dotnet run --project tools/ExporterPerf/ExporterPerf.csproj -c Release -- --mode bench --warmup 3 --iters 10
```

Run only phase breakdown:

```powershell
dotnet run --project tools/ExporterPerf/ExporterPerf.csproj -c Release -- --mode phases --warmup 3 --iters 10
```

Run only live log summary:

```powershell
dotnet run --project tools/ExporterPerf/ExporterPerf.csproj -c Release -- --mode logs
```
