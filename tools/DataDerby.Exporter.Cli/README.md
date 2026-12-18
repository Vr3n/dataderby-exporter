# dataderby-exporter CLI

Small .NET 6 console tool for the **dataderby-exporter** BepInEx plugin. It is the
command-line companion to `plugin/Exporter`; it does not touch the game process,
memory or install files.

## Build

```powershell
dotnet build tools/DataDerby.Exporter.Cli/DataDerby.Exporter.Cli.csproj -c Release
```

Output: `tools/DataDerby.Exporter.Cli/bin/Release/net6.0/dataderby-exporter.exe`.

## CSV exports

The plugin writes exports only as CSV under:

```text
Documents\Sports Interactive\Football Manager 27\dataderby\
  <save_name>\
    <YYYYMMDD_HHmmss>_squad.csv
    <YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>.csv
    <YYYYMMDD_HHmmss>_scouting.csv
```

Competition exports include sanitized competition and country names, for
example `20261215_163706_competition_Enterprise_South_England.csv`; squad and
scouting filenames are unchanged. Floating-point CSV values are rounded and
formatted to exactly 2 decimal places (e.g. `0.30`, `18.40`, `1.50`, `7.20`,
`7.07`, `6.40`) while long integers stay unchanged (`22`, `86`, `36`).

Runtime spool, results and logs are kept separately under
`%LOCALAPPDATA%\dataderby-exporter` (logs at `%LOCALAPPDATA%\dataderby-exporter\logs\export.log`),
not in the export folder. The CLI's `--data-dir` defaults to that runtime
directory and can be overridden with `--data-dir <dir>` or `DATADERBY_EXPORTER_DIR`.

## Live commands (game running with the plugin loaded)

The CLI writes a command JSON file atomically into
`<data-dir>\commands\<id>.json` and polls `<data-dir>\results\<id>.json`.

```powershell
$cli = 'tools\DataDerby.Exporter.Cli\bin\Release\net6.0\dataderby-exporter.exe'

& $cli status --pretty
& $cli capture squad --timeout-ms 90000 --pretty
& $cli capture competition --timeout-ms 90000 --pretty
& $cli capture players --timeout-ms 90000 --pretty
# 'scouting' is an alias for 'players' (both write <timestamp>_scouting.csv):
& $cli capture scouting --timeout-ms 90000 --pretty
& $cli probe --max-depth 4 --max-nodes 200 --include-values --timeout-ms 30000 --pretty
& $cli --help
```

`capture` supports `squad`, `competition`, `players` and `scouting` (alias of
`players`). `capture match` and other kinds are rejected locally with exit code
`2`; the plugin also rejects `kind:"match"` with `UNSUPPORTED_KIND`. There is no
match export.

`capture` options can be passed as a JSON object:

```powershell
& $cli capture squad --options '{"maxRows":50}' --timeout-ms 60000 --pretty
```

The plugin must be running; a timeout exits with code `3` and prints the
command/result paths to inspect.

## Removed offline commands

`compare`, `inspect` and `validate` are **not supported** in the CSV-only
contract: they relied on the removed JSON snapshots, XLSX workbooks, gzip JSONL
and `players_compare.xlsx/json` reports. Invoking any of them prints a clear
error and exits with code `2`. Read and analyze the exported CSV files directly.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Success |
| 2 | Command error, unsupported command/capture kind, plugin error envelope |
| 3 | Timeout waiting for plugin result |

## Design

- Core logic lives in `plugin/ExporterCore` (`ExportWriter` / `DerbyCsvWriter`,
  `StoragePaths`, `CsvWriter`); the CLI is only command parsing, spool I/O and
  output JSON.
- Writes to the spool are atomic temp-file + rename; live commands write only
  command/result JSON under the runtime directory. Export CSVs are written by
  the plugin to the per-save `dataderby` folder.
- `--pretty` pretty-prints result JSON for humans; default output is compact
  JSON for scripts/agents.
- See `plugin/Exporter/README.md` for plugin config, capture behavior, partial
  flags and storage layout.
