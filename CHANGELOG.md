# Changelog

## 0.1.0 — 2026-12-18

Initial standalone release of **dataderby-exporter**.

- Renamed plugin, namespaces, assembly, config, runtime folder, environment variable and CLI to `dataderby-exporter`.
- Competition export writes separate wide Team (85 columns) and Player (102 columns) CSVs.
- Direct competition capture reads League Table, xG Table, all 73 team metrics and all 92 player metrics from the CompetitionSite page.
- Added playing position immediately after `player_name` in player exports.
- Missing/blank competition cells are emitted as literal `null`.
- Completion notification shows status header, shortened saved-folder path and bulleted exported filenames.
- Export Competition button adapts to visible controls in the competition header row beside the title.
- Fixed Export Squad placement when moving between Squad Overview and First Team pages.
- Added regression tests, CLI, performance harness and release packaging.
- Added a bundled package containing the unmodified official BepInEx 6.0.0-be.793 IL2CPP Windows x64 build, plus the official BepInEx download link in the README.
