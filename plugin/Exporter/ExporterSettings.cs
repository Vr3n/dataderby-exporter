using System;

namespace DataDerby.Exporter
{
    /// <summary>Plain static settings copied from BepInEx Config on the main thread at Load().</summary>
    internal static class ExporterSettings
    {
        public static volatile bool EnableExporter = true;
        public static volatile bool EnableMatchHooks = false;
        public static volatile bool AutoCaptureSquadAfterMatch = true;
        public static volatile int MaxRows = 5000;
        public static volatile int RowSliceMs = 2;
        public static volatile int MaxRowsPerSlice = 25;
        public static volatile string DataDirectory = "";
        public static volatile string ExportRoot = "";
        public static volatile int PollMs = 250;
        public static volatile bool ShowContextButtons = true;

        public static string Build = "unknown";
        public static string UnityVersion = "unknown";
        public static string InteropHash = "unknown";

        public static int ClampMaxRows(int value) => Math.Max(1, Math.Min(value, 20000));
        public static int ClampSliceMs(int value) => Math.Max(1, Math.Min(value, 100));
        public static int ClampRowsPerSlice(int value) => Math.Max(1, Math.Min(value, 200));
        public static int ClampPollMs(int value) => Math.Max(50, Math.Min(value, 5000));
    }
}
