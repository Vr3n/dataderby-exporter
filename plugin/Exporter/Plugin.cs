using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using DataDerby.Exporter.Core;
using UnityEngine;

namespace DataDerby.Exporter
{
    [BepInPlugin(PluginGuid, "dataderby-exporter", PluginVersion)]
    public class ExporterPlugin : BasePlugin
    {
        public const string PluginGuid = "com.virenpatel.dataderby-exporter";
        public const string PluginVersion = "0.1.0";

        internal static ManualLogSource Logger;
        internal static string PresetPath = "";

        private ConfigEntry<bool> _enableExporter;
        private ConfigEntry<bool> _enableMatchHooks;
        private ConfigEntry<bool> _autoSquad;
        private ConfigEntry<int> _maxRows;
        private ConfigEntry<int> _rowSliceMs;
        private ConfigEntry<int> _maxRowsPerSlice;
        private ConfigEntry<string> _exportDirectory;
        private ConfigEntry<int> _pollMs;
        private ConfigEntry<bool> _showContextButtons;

        public override void Load()
        {
            Logger = Log;
            try
            {
                string defaultExportDir = StoragePaths.DefaultRoot();
                string defaultLocalRuntimeDir = StoragePaths.DefaultLocalRuntimeRoot();

                _enableExporter = Config.Bind("Capture", "EnableExporter", true,
                    "Enable capture and command spool. When false the plugin logs its identity and stays inert.");
                _enableMatchHooks = Config.Bind("Capture", "EnableMatchHooks", false,
                    "Deprecated/disabled: match hooks are not installed in this CSV-only build (match export is rejected).");
                _autoSquad = Config.Bind("Capture", "AutoCaptureSquadAfterMatch", true,
                    "After full time set a pending squad flag and capture when the squad panel is open and populated.");
                _maxRows = Config.Bind("Capture", "MaxRows", 5000,
                    "Maximum rows captured per table (clamped to 20000). Hitting the cap marks the export partial.");
                _rowSliceMs = Config.Bind("Capture", "RowSliceMs", 2,
                    "Target main-thread time budget per Update slice for row capture.");
                _maxRowsPerSlice = Config.Bind("Capture", "MaxRowsPerSlice", 25,
                    "Maximum rows processed per Update slice.");
                _exportDirectory = Config.Bind("Storage", "ExportDirectory", defaultExportDir,
                    "CSV export root. Files are written to <ExportDirectory>\\<save_name>\\<timestamp>_<squad|competition|scouting>.csv. Never the game install.");
                _pollMs = Config.Bind("Commands", "PollMs", 250,
                    "Command spool polling interval in milliseconds.");
                _showContextButtons = Config.Bind("Ui", "ShowContextButtons", true,
                    "Show native-styled Export buttons on the Squad, Player Database and Competition screens. Set false for headless CLI-only use.");

                ExporterSettings.EnableExporter = _enableExporter.Value;
                // CSV-only build: match hooks are never installed (match export is rejected).
                ExporterSettings.EnableMatchHooks = false;
                ExporterSettings.AutoCaptureSquadAfterMatch = _autoSquad.Value;
                ExporterSettings.MaxRows = ExporterSettings.ClampMaxRows(_maxRows.Value);
                ExporterSettings.RowSliceMs = ExporterSettings.ClampSliceMs(_rowSliceMs.Value);
                ExporterSettings.MaxRowsPerSlice = ExporterSettings.ClampRowsPerSlice(_maxRowsPerSlice.Value);
                ExporterSettings.PollMs = ExporterSettings.ClampPollMs(_pollMs.Value);
                ExporterSettings.ShowContextButtons = _showContextButtons.Value;

                string exportDir = string.IsNullOrWhiteSpace(_exportDirectory.Value) ? defaultExportDir : _exportDirectory.Value.Trim();
                string runtimeDir = StoragePaths.DefaultRuntimeRoot();
                try
                {
                    // Safety: exports/runtime must never land inside the game install (including
                    // BepInEx or the DRM layer). Runtime must also stay out of the export root
                    // and the FM user/save folder (games/, saves/, dataderby/, etc.).
                    string gameRoot = CanonicalizePath(Path.Combine(Paths.BepInExRootPath, "..")) ?? Path.Combine(Paths.BepInExRootPath, "..");
                    string canonicalDefaultExport = CanonicalizePath(defaultExportDir) ?? defaultExportDir;
                    string fmUserRoot = Path.GetDirectoryName(canonicalDefaultExport.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";

                    string canonicalExport = CanonicalizePath(exportDir);
                    if (canonicalExport == null)
                    {
                        Log.LogWarning("[dataderby-exporter] configured Storage.ExportDirectory is invalid; using default dataderby folder instead.");
                        canonicalExport = canonicalDefaultExport;
                    }
                    else if (IsSameOrInside(canonicalExport, gameRoot))
                    {
                        Log.LogWarning("[dataderby-exporter] configured Storage.ExportDirectory is inside the game install; using default dataderby folder instead.");
                        canonicalExport = canonicalDefaultExport;
                    }
                    exportDir = canonicalExport;

                    string canonicalRuntime = CanonicalizePath(runtimeDir);
                    bool runtimeUnsafe = canonicalRuntime == null ||
                        IsSameOrInside(canonicalRuntime, gameRoot) ||
                        IsSameOrInside(canonicalRuntime, exportDir) ||
                        (!string.IsNullOrEmpty(fmUserRoot) && IsSameOrInside(canonicalRuntime, fmUserRoot));
                    if (runtimeUnsafe)
                    {
                        Log.LogWarning("[dataderby-exporter] configured runtime directory is invalid or inside the game install/export/save folder; using default local runtime folder instead.");
                        canonicalRuntime = CanonicalizePath(StoragePaths.DefaultLocalRuntimeRoot()) ?? defaultLocalRuntimeDir;
                        if (canonicalRuntime == null ||
                            IsSameOrInside(canonicalRuntime, gameRoot) ||
                            IsSameOrInside(canonicalRuntime, exportDir) ||
                            (!string.IsNullOrEmpty(fmUserRoot) && IsSameOrInside(canonicalRuntime, fmUserRoot)))
                        {
                            canonicalRuntime = CanonicalizePath(Path.Combine(Path.GetTempPath(), "dataderby-exporter")) ??
                                               Path.Combine(Path.GetTempPath(), "dataderby-exporter");
                        }
                    }
                    runtimeDir = canonicalRuntime;
                }
                catch (Exception pathEx)
                {
                    try { Log.LogWarning("[dataderby-exporter] storage path validation failed; using safe default roots: " + pathEx.Message); } catch { }
                    exportDir = CanonicalizePath(defaultExportDir) ?? defaultExportDir;
                    runtimeDir = CanonicalizePath(defaultLocalRuntimeDir) ?? defaultLocalRuntimeDir;
                }
                // Persist canonical roots for every later read/write.
                ExporterSettings.ExportRoot = exportDir;
                ExporterSettings.DataDirectory = runtimeDir;
                PlainLog.Init(runtimeDir, "export.log");

                try { ExporterSettings.UnityVersion = Application.unityVersion ?? "unknown"; } catch { }
                try { ExporterSettings.Build = Application.version ?? "unknown"; } catch { }
                try
                {
                    var hashFile = Path.Combine(Paths.BepInExRootPath, "interop", "assembly-hash.txt");
                    if (File.Exists(hashFile)) ExporterSettings.InteropHash = File.ReadAllText(hashFile).Trim();
                }
                catch { }

                PresetPath = Path.Combine(Path.GetDirectoryName(typeof(ExporterPlugin).Assembly.Location) ?? "", "Presets", "export_presets.json");

                Log.LogInfo("[dataderby-exporter] dataderby-exporter " + PluginVersion +
                            " build=" + ExporterSettings.Build +
                            " exportDir=" + ExporterSettings.ExportRoot +
                            " runtimeDir=" + ExporterSettings.DataDirectory);
                try
                {
                    Log.LogInfo("[dataderby-exporter] unity=" + ExporterSettings.UnityVersion +
                                " interop=" + ExporterSettings.InteropHash);
                    Log.LogInfo("[dataderby-exporter] config: enable=" + ExporterSettings.EnableExporter +
                                " hooks=" + ExporterSettings.EnableMatchHooks +
                                " autoSquad=" + ExporterSettings.AutoCaptureSquadAfterMatch +
                                " maxRows=" + ExporterSettings.MaxRows +
                                " sliceMs=" + ExporterSettings.RowSliceMs +
                                " rowsPerSlice=" + ExporterSettings.MaxRowsPerSlice +
                                " pollMs=" + ExporterSettings.PollMs +
                                " exportDir=" + ExporterSettings.ExportRoot +
                                " runtimeDir=" + ExporterSettings.DataDirectory);
                }
                catch { }
                PlainLog.Info("plugin", "dataderby-exporter " + PluginVersion + " build=" + ExporterSettings.Build +
                    " unity=" + ExporterSettings.UnityVersion + " interop=" + ExporterSettings.InteropHash +
                    " exportDir=" + ExporterSettings.ExportRoot + " runtimeDir=" + ExporterSettings.DataDirectory +
                    " enable=" + ExporterSettings.EnableExporter + " hooks=" + ExporterSettings.EnableMatchHooks);

                if (!ExporterSettings.EnableExporter)
                {
                    Log.LogInfo("[dataderby-exporter] Capture.EnableExporter=false; staying inert.");
                    PlainLog.Info("plugin", "EnableExporter=false; inert");
                    return;
                }

                try
                {
                    Directory.CreateDirectory(exportDir);
                    Directory.CreateDirectory(runtimeDir);
                    Directory.CreateDirectory(Path.Combine(runtimeDir, "commands"));
                    Directory.CreateDirectory(Path.Combine(runtimeDir, "results"));
                }
                catch (Exception ex) { PlainLog.Warn("plugin", "data dir init failed: " + ex.Message); }

                AddComponent<ExporterBehaviour>();
                Log.LogInfo("[dataderby-exporter] behaviour attached");
                PlainLog.Info("plugin", "behaviour attached");
            }
            catch (Exception ex)
            {
                PlainLog.Error("plugin", "load failed (fail-open)", ex);
                try { Log.LogError("[dataderby-exporter] load failed (fail-open): " + ex); } catch { }
            }
        }

        private static string CanonicalizePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            try { return Path.GetFullPath(raw.Trim()); }
            catch { return null; }
        }

        private static bool IsSameOrInside(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
            try
            {
                string p = Path.GetFullPath(path);
                string r = Path.GetFullPath(root);
                string rTrim = r.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string pTrim = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (pTrim.Equals(rTrim, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.IsNullOrEmpty(rTrim)) return true;
                string prefix = rTrim + Path.DirectorySeparatorChar;
                return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                       pTrim.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
