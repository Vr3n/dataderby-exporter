# dataderby-exporter (`dataderby-exporter.dll`)

Read-only BepInEx 6 IL2CPP plugin for FM 27.2.0+2531741 that captures squad,
competition and player/scouting tables into **CSV only**. Match capture and
export are rejected. No game memory access, native detours, game-file edits or
runtime dependencies beyond BepInEx/Harmony and the game's interop assemblies.

## Build & deploy

```powershell
dotnet build plugin/Exporter/dataderby-exporter.csproj -c Release
# with the game closed, copy ONLY this DLL (Presets are embedded):
New-Item -ItemType Directory -Force 'C:\games\Football Manager 27\BepInEx\plugins\dataderby-exporter' | Out-Null
Copy-Item 'plugin/Exporter/bin/Release/dataderby-exporter.dll' 'C:\games\Football Manager 27\BepInEx\plugins\dataderby-exporter\' -Force
```

The project links `..\ExporterCore\*.cs`, so Core is compiled into the single
plugin DLL. `Presets\export_presets.json` is embedded as
`DataDerby.Exporter.Presets.export_presets.json`; a `Presets\export_presets.json` next
to the DLL is used only if the embedded resource is missing.
Config is auto-created at `BepInEx\config\com.virenpatel.dataderby-exporter.cfg`.

## Config

| Section / key | Default | Meaning |
|---|---|---|
| `Capture.EnableExporter` | `true` | `false` logs identity only and stays inert. |
| `Capture.EnableMatchHooks` | `false` | Deprecated/disabled: match hooks are not installed in this CSV-only build; match capture/export is rejected. |
| `Capture.AutoCaptureSquadAfterMatch` | `true` | Full-time latch still polls for a pending squad CSV capture for up to 30 min. |
| `Capture.MaxRows` | `5000` | Per-table row cap (clamped to 20000); cap hit marks the result partial. |
| `Capture.RowSliceMs` | `2` | Main-thread row-capture slice budget (ms). |
| `Capture.MaxRowsPerSlice` | `25` | Max rows per `Update` slice. |
| `Storage.ExportDirectory` | `Documents\Sports Interactive\Football Manager 27\dataderby` | CSV export root. Files go to `<ExportDirectory>\<save_name>\<YYYYMMDD_HHmmss>_squad.csv`, `<YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>_team.csv` and `_player.csv`, or `<YYYYMMDD_HHmmss>_scouting.csv`. Never the game install. |
| `Commands.PollMs` | `250` | Command spool poll interval. |
| `Ui.ShowContextButtons` | `true` | Show native contextual Export buttons on the Squad, Player Database and Competition screens. Set `false` for headless/CLI-only use. |

Runtime command spool, results and logs live separately under
`%LOCALAPPDATA%\dataderby-exporter` (or `DATADERBY_EXPORTER_DIR` if set before the plugin
loads), never in the export folder. Runtime logs are written to
`%LOCALAPPDATA%\dataderby-exporter\logs\export.log`.

## Commands

Drop JSON files into `<RuntimeDirectory>\commands\*.json` (ignore/temp `.tmp`).
Files are processed one at a time, sorted by name, and deleted after read.
While busy, newly polled commands get a `BUSY` result. Result JSON is written
atomically to `<RuntimeDirectory>\results\<sanitized-id>.json`.

```json
{"id":"squad-1","kind":"squad","options":{}}
{"id":"comp-1","kind":"competition","options":{}}
{"id":"players-1","kind":"players","options":{}}
{"id":"status-1","kind":"status","options":{}}
{"id":"probe-1","kind":"probe","options":{"maxDepth":3}}
```

`kind:"match"` is rejected with `ok:false`, `code:"UNSUPPORTED_KIND"`;
`players` writes the `_scouting.csv` export. Unknown kinds return
`UNKNOWN_COMMAND`.

```powershell
$dir = Join-Path $env:LOCALAPPDATA 'dataderby-exporter'
$json = '{"id":"status-1","kind":"status","options":{}}'
Set-Content -Path (Join-Path $dir 'commands\status-1.tmp') -Value $json -Encoding utf8
Move-Item (Join-Path $dir 'commands\status-1.tmp') (Join-Path $dir 'commands\status-1.json') -Force
Get-Content (Join-Path $dir 'results\status-1.json')
```

Result shape:

```json
{"ok":true,"id":"squad-1","kind":"squad","code":null,"message":null,"files":["...\\<save_name>\\20261215_204500_squad.csv"],"directory":"...\\<save_name>","partial":false,"rowCounts":{"squad":25},"diagnostics":{...},"timestampUtc":"..."}
```

Failure shape sets `ok:false`, `code` (e.g. `NO_PANEL`, `NO_ROWS`, `BUSY`,
`INVALID_COMMAND`, `UNSUPPORTED_KIND`, `WRITE_FAILED`) and `message`.
`status` and `probe` return enriched `diagnostics` (build, open panels, hook
state, queue, config, preset info; `probe` also includes a bounded
binding-tree dump and list diagnostics).

## Behaviour

- `ExporterPlugin` (`com.virenpatel.dataderby-exporter`) logs `dataderby-exporter 0.1.0`,
  Unity/build/interop hash, paths and config, then attaches the single
  `ExporterBehaviour` component via `AddComponent<T>()`.
- `ExporterBehaviour.Update()` is the only pump: drains worker outcomes, ticks an
  active capture slice, checks pending auto-squad capture, and polls the command
  spool. No per-frame visual-tree walk.
- Background writes happen on one bounded worker queue (capacity 4, deduped by
  key) using only plain Core records + filesystem IO. `ExportWriter` routes
  CSV-only through `DerbyCsvWriter`: `<UTC timestamp>_squad.csv` or
  `<UTC timestamp>_scouting.csv` write one file; competition writes two wide
  CSVs named `<UTC timestamp>_competition_<competition_slug>_<country_slug>_team.csv`
  and `_player.csv`. No JSON, XLSX, gzip/JSONL, snapshots or
  compare reports are produced by an export. Floating-point CSV cells are
  formatted to exactly two decimal places (e.g. `0.30`, `18.40`, `7.20`),
  while integer cells stay unchanged (e.g. `22`, `86`, `36`).
- Binding reads use `BindingSubsystem` from `GameSubsystems.s_subsystems` and the
  existing node tree. Scratch-context queries create `fm27exp*` nodes, set
  `isHomeTeam`, alias `t` to `Match`, bind fields, poll across frames for a bounded
  deadline, read typed `TypedValue` values, and remove all created nodes children-
  first. The native no-op callback uses `StreamedTable.OnFocusedItemBindingValueChanged`
  with the bindings instance as target; a managed no-op is the fallback. Pattern
  attribution: adapted from MIT-licensed `yw0nam/fm27-bridge` (`BindingQuery.cs`,
  `BindingNodes.cs`). No GPL code is used.
- Table captures locate open panels via `PanelManager.GetAllOpenPanels`, discover
  `StreamedListView`/`StreamedObjectList` elements, enumerate materialized rows via
  `m_boundElements`, and resolve each row deterministically from the binding tree:
  `listPath.Items.<hex index>` → row context → `PersonReference` (`binding` for
  Tactic/Competition tables, `Person` for PlayerTable/PlayerSearch), with the
  `GetViewKey`/`GetNode` BFS as fallback. Existing materialized PersonReference
  fields are read directly; remaining preset fields are read via a bounded
  per-row scratch query (`fm27exp*`, alias `t` → PersonReference, polled across
  frames, with settle detection and early cleanup). Player/competition display
  fields (`PositionCombinedString`) and unknown attributes/sentinel dates are
  normalized. Missing fields fall back to per-row UI text only when unambiguous
  (`ui_tree_fallback`, never for `attr_*`/known-blank fields), marked partial
  when used. Slices run within `MaxRowsPerSlice`/`RowSliceMs`. Duplicate UIDs
  are detected and flagged in `partialReasons`.
- Match capture is not part of the CSV contract: `kind:"match"` returns
  `UNSUPPORTED_KIND` ("Match capture is disabled. CSV exports are squad,
  competition and scouting (players).") and no match files are written.

## Storage layout

```text
Documents\Sports Interactive\Football Manager 27\dataderby\
  <save_name>\
    <YYYYMMDD_HHmmss>_squad.csv
    <YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>_team.csv
    <YYYYMMDD_HHmmss>_competition_<competition_slug>_<country_slug>_player.csv
    <YYYYMMDD_HHmmss>_scouting.csv

%LOCALAPPDATA%\dataderby-exporter\        (runtime only; override with DATADERBY_EXPORTER_DIR)
  logs\export.log
  commands\*.json
  results\<id>.json
```

Competition filenames include the sanitized competition and country names plus
`_team` or `_player`, for example
`20261215_163706_competition_Enterprise_South_England_team.csv` and
`..._player.csv`; missing or blank values become `unknown`. Exports are only
those CSV files: no `saves/`,
`squads/`, `competitions/`, `players/`, `snapshots/` or `matches/` directories
and no JSON/XLSX/gzip/compare outputs. All timestamps are UTC. CSV is UTF-8
BOM/RFC 4180 with header = field keys. Doubles are rounded/formatted to exactly
two decimal places (`AwayFromZero`), while long integers remain unchanged.
Competition exports are two wide CSVs instead of the old long format:
- Team CSV: 85 columns, one row per team. Identity/time (`competition`, `country`,
  `continent`, `game_date`, `team`), league table (`played`, `won`, `drawn`,
  `lost`, `goal_difference`, `points`), xG (`xg`, `xga`, `xg_points`), and 71
  normalized team-stat columns.
- Player CSV: 102 columns, one row per `(player_uid, team)`. Identity/time
  (`competition`, `country`, `continent`, `game_date`, `player_uid`,
  `player_name`, `position`, `team`, `nation`) plus 93 normalized player-stat
  columns. Missing or blank competition cells are emitted as literal `null`.
Ranks, `table`/`metric`, repeated context metric/value pairs and value/context
header metadata are not emitted. Context metrics fold into canonical columns
and `/90 Minutes` names normalize to `_per_90`. `players` and
`players_snapshot` both map to `_scouting.csv`.

## Source tiers, partial flags and safety

- `Source`/`Tier` reflect actual capture: table exports are
  `*_ui_binding` / `ui_binding`; missing values stay empty, never coerced to `0`.
- Virtualized/materialized row subsets, missing competition tables, unavailable
  competition metric identity, empty/unavailable stats/player rows and truncated
  buffers set `partial: true` with reasons in `partialReasons` in the command
  result diagnostics; players captures are always partial until full pool
  enumeration is proven.
- Only user data under `Storage.ExportDirectory` (CSV) and the runtime folder
  (spool/results/logs) is written. The plugin never writes to game install
  files, never launches/modifies the game, never reads/writes game memory, and
  only uses managed Harmony postfixes with try/catch fail-open bodies.

## In-game export buttons

With `Ui.ShowContextButtons=true` (default), native-styled **Export** buttons
are inserted beside FM's own toolbar controls on the Squad, Player Database and
Competition screens. Clicking one runs the same main-thread capture path as the
CLI command spool, writes the same single CSV under `dataderby\<save_name>\`, and
still writes a normal `results\ui-*.json` result file. A small mod-owned
completion card/toast shows the last result summary. There is no match export
button; set `Ui.ShowContextButtons=false` for headless/CLI-only use.

## Integration checklist

1. Build; confirm `ErrorLog.log` empty and plugin lines after
   `Loading [dataderby-exporter ...]`.
2. `status` command: inspect preset loaded, paths, hooks status and noop kind.
3. `probe` command on main menu/squad/competition/player search: inspect
   `bindingTree`, `lists` (`itemCount`, `materializedRows`, `scopeResolvedRows`).
4. Open squad panel → `squad` command → verify one
   `dataderby\<save_name>\<timestamp>_squad.csv` with header/rows and no other
   files; check diagnostics fieldFills/table assignments and partial reasons.
5. Open competition screen with tables/xG/stats and click `competition`; verify
   `<timestamp>_competition_<competition_slug>_<country_slug>_team.csv` (85
   wide columns) and `..._player.csv` (102 wide columns), or explicit partial
   reasons in the result.
6. Open player search/pool → `players`; verify one `_scouting.csv` and no
   snapshots/meta/JSON/XLSX/gzip/compare files.
7. Send `kind:"match"` → verify `UNSUPPORTED_KIND` error envelope and no match
   files; verify auto-squad capture still writes a squad CSV when the squad panel
   opens after full time.

## CLI companion

`tools/DataDerby.Exporter.Cli` (`dataderby-exporter.exe`) provides `capture <squad|competition|players|scouting>`,
`status` and `probe`; `compare`, `inspect` and `validate` report that they are
removed in the CSV-only contract. See its README.
