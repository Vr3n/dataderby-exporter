# dataderby-exporter

Read-only BepInEx 6 plugin for Football Manager 27 that exports Squad, Scouting and Competition data directly to CSV from native in-game export buttons.

- **Plugin name:** `dataderby-exporter`
- **Plugin GUID:** `com.virenpatel.dataderby-exporter`
- **Current version:** `0.1.0`
- **Installed folder:** `BepInEx\plugins\dataderby-exporter\dataderby-exporter.dll`
- **Game build:** FM 27.2.0+2531741 (Unity 6000.3.18f1-custom2)
- **Tested BepInEx:** **6.0.0-be.793** (`dbc82f0`, Unity IL2CPP, Windows x64)
- **Access model:** read-only UI/binding reads only. The plugin does not write to game memory or modify protected game files.

## BepInEx requirement and official download

This plugin is built and tested against **BepInEx 6.0.0-be.793+dbc82f0 for Unity IL2CPP (Windows x64)**. BepInEx 5 (Mono) is not compatible with FM27.

- Official BepInEx website: <https://bepinex.dev/>
- Official BepInEx bleeding-edge builds page: <https://builds.bepinex.dev/projects/bepinex_be>
- Direct official download for the tested build (**BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip**):  
  <https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip>

Official BepInEx build SHA256: `5b63d7d0e92a2448ccd13b738ff95ff1cc1026c6d718555d4df8e6c824953ac4`.

For convenience, a second downloadable package bundles the unmodified official BepInEx 6.0.0-be.793 IL2CPP Windows x64 build with this plugin. Users who already have BepInEx installed should use the smaller plugin-only package.

## Install

Always make sure the game is closed before extracting files.

### Option A — plugin only (BepInEx already installed)

Download `dist/dataderby-exporter-0.1.0.zip` and extract it into the Football Manager 27 game folder (the folder containing `fm.exe`). The archive contains:

```text
BepInEx/
  plugins/
    dataderby-exporter/
      dataderby-exporter.dll
README.md
CHANGELOG.md
```

The only installed plugin file is `BepInEx\plugins\dataderby-exporter\dataderby-exporter.dll`. BepInEx creates its own config at `BepInEx\config\com.virenpatel.dataderby-exporter.cfg`.

### Option B — bundled with BepInEx (recommended for new users without BepInEx)

Download `dist/dataderby-exporter-0.1.0-bepinex-6.0.0-be.793-win-x64.zip` and extract it into the Football Manager 27 game folder.

This package contains the unmodified official **BepInEx 6.0.0-be.793+dbc82f0 Unity IL2CPP win-x64** files (including `winhttp.dll`, `doorstop_config.ini`, `.doorstop_version`, `dotnet\`, and `BepInEx\core\`) plus `BepInEx\plugins\dataderby-exporter\dataderby-exporter.dll`.

Do not use the bundled package to overwrite an existing BepInEx installation that you have already customised; use Option A instead.

## In-game export buttons

- **Export Squad** appears on the Squad Overview and First Team squad pages.
- **Export Scouting** appears on Player Search results.
- **Export Competition** appears on the competition header beside the competition name. It adapts to the controls currently in that row.

Clicking an export button runs everything on the plugin's main-thread capture path and shows a native-styled completion card with the saved folder and exported file names.

## Export format

Exports are CSV only, UTF-8 with BOM, RFC 4180, invariant culture formatting. Destination:

`Documents\Sports Interactive\Football Manager 27\dataderby\<save_name>\`

### Squad / Scouting

- Squad: `<timestamp>_squad.csv`
- Scouting: `<timestamp>_scouting.csv`

Columns represent the currently selected in-game view.

### Competition

One click on **Export Competition** writes two wide CSV files:

- `<timestamp>_competition_<competition>_<country>_team.csv` — 85 columns, one row per team
- `<timestamp>_competition_<competition>_<country>_player.csv` — 102 columns, one row per player/team

Team columns: identity/time, league table values, xG values, and 71 normalized team-stat columns.

Player columns: identity/time, `position` immediately after `player_name`, and 93 normalized player-stat columns.

Missing or blank competition values are written as the literal `null`. Context metrics fold into canonical columns and `/90 Minutes` stats use the `_per_90` suffix.

## Runtime files

Runtime data stays outside the game install and outside exported files:

- Windows: `%LOCALAPPDATA%\dataderby-exporter`
  - `logs\export.log`
  - `results\*.json`
  - `commands\*.json`
  - `competition-cache\*.json`

Override the runtime directory with the `DATADERBY_EXPORTER_DIR` environment variable. Override the export directory with `Storage.ExportDirectory` in the BepInEx config.

## Build and test

```powershell
dotnet build plugin/Exporter/dataderby-exporter.csproj -c Release
dotnet run --project tools/ExporterTests/ExporterTests.csproj -c Release
```

Build the plugin against an explicit BepInEx installation if needed:

```powershell
dotnet build plugin/Exporter/dataderby-exporter.csproj -c Release -p:BepInExDir="C:\games\Football Manager 27\BepInEx"
```

## Create the release packages

```powershell
pwsh scripts/package.ps1
```

This builds and writes:

- `dist/dataderby-exporter-0.1.0.zip` — plugin-only package
- `dist/dataderby-exporter-0.1.0-bepinex-6.0.0-be.793-win-x64.zip` — plugin plus unmodified official BepInEx 6.0.0-be.793 IL2CPP win-x64
- `.sha256` checksum files for both packages

The packager downloads the pinned official BepInEx build from the official BepInBuilds URL if it is not already cached, and verifies its SHA256.

## Repository layout

```text
plugin/Exporter/                    BepInEx plugin source
plugin/ExporterCore/                dependency-free CSV/export core
tools/DataDerby.Exporter.Cli/       optional command-spool CLI
tools/ExporterTests/                core tests
tools/ExporterPerf/                 benchmark/performance harness
scripts/package.ps1                 release packager
dist/                               downloadable release packages
```

## Safety

- Game memory is never written and game binaries are never patched.
- Only managed binding queries/read access and own scratch binding nodes are used for capture.
- Do not install a second exporter build alongside this plugin.
- No game DRM, activation, or protected install files are modified.
