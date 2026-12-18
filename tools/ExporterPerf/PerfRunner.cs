using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter.Perf
{
    internal sealed class PhaseStats
    {
        public string CaseName { get; init; } = "";
        public string PhaseName { get; init; } = "";
        public int Rows { get; init; }
        public int Columns { get; init; }
        public int WarmupIterations { get; init; }
        public int MeasuredIterations { get; init; }
        public double MeanMs { get; init; }
        public double MinMs { get; init; }
        public double MaxMs { get; init; }
        public double MedianMs { get; init; }
        public double RowsPerSec { get; init; }
        public double MbPerSec { get; init; }
        public long AllocMeanBytes { get; init; }
        public double AllocBytesPerRow { get; init; }
        public int Gen0Collections { get; init; }
        public int Gen1Collections { get; init; }
        public int Gen2Collections { get; init; }
        public long FileBytes { get; init; }
    }

    internal static class PerfRunner
    {
        public static List<PhaseStats> RunE2ESuite(
            IReadOnlyList<SyntheticCase> cases,
            int warmup,
            int iterations)
        {
            var results = new List<PhaseStats>(cases.Count);
            string tempRoot = CreateTempRoot();
            try
            {
                foreach (var sc in cases)
                {
                    string caseDir = Path.Combine(tempRoot, sc.Name);
                    Directory.CreateDirectory(caseDir);

                    long lastFileBytes = 0;
                    var stats = Measure(
                        caseName: sc.Name,
                        phaseName: "ExportWriter.WriteToSaveRoot",
                        rows: sc.LogicalRowCount,
                        columns: sc.ColumnCount,
                        warmup: warmup,
                        iterations: iterations,
                        action: () =>
                        {
                            ExportResult res = ExportWriter.WriteToSaveRoot(sc.Document, caseDir);
                            string written = res.CsvPath ?? res.Files[0];
                            lastFileBytes = new FileInfo(written).Length;
                            return written;
                        },
                        cleanupPerIter: path =>
                        {
                            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                                File.Delete(path);
                        },
                        getFileBytes: () => lastFileBytes);

                    results.Add(stats);
                }
            }
            finally
            {
                CleanupTempRoot(tempRoot);
            }
            return results;
        }

        public static List<PhaseStats> RunPhaseBreakdown(
            IReadOnlyList<SyntheticCase> cases,
            int warmup,
            int iterations)
        {
            var results = new List<PhaseStats>();
            string tempRoot = CreateTempRoot();
            try
            {
                foreach (var sc in cases)
                {
                    string caseDir = Path.Combine(tempRoot, sc.Name);
                    Directory.CreateDirectory(caseDir);

                    // Pre-capture exact CSV byte payload once for the AtomicFile I/O isolation phase.
                    byte[] preRenderedCsvBytes;
                    {
                        ExportResult seed = ExportWriter.WriteToSaveRoot(sc.Document, caseDir);
                        string seedPath = seed.CsvPath ?? seed.Files[0];
                        preRenderedCsvBytes = File.ReadAllBytes(seedPath);
                        File.Delete(seedPath);
                    }
                    long exactFileBytes = preRenderedCsvBytes.LongLength;

                    // 1. ExportWriter.WriteToSaveRoot (canonical E2E)
                    long e2eBytes = 0;
                    results.Add(Measure(
                        sc.Name,
                        "1. E2E (ExportWriter.WriteToSaveRoot)",
                        sc.LogicalRowCount,
                        sc.ColumnCount,
                        warmup,
                        iterations,
                        () =>
                        {
                            var res = ExportWriter.WriteToSaveRoot(sc.Document, caseDir);
                            string p = res.CsvPath ?? res.Files[0];
                            e2eBytes = new FileInfo(p).Length;
                            return p;
                        },
                        p => { if (!string.IsNullOrEmpty(p) && File.Exists(p)) File.Delete(p); },
                        () => e2eBytes));

                    // 2. DerbyCsvWriter.Write (direct writer)
                    long derbyBytes = 0;
                    results.Add(Measure(
                        sc.Name,
                        "2. DerbyCsvWriter.Write",
                        sc.LogicalRowCount,
                        sc.ColumnCount,
                        warmup,
                        iterations,
                        () =>
                        {
                            var res = DerbyCsvWriter.Write(sc.Document, caseDir);
                            string p = res.CsvPath ?? res.Files[0];
                            derbyBytes = new FileInfo(p).Length;
                            return p;
                        },
                        p => { if (!string.IsNullOrEmpty(p) && File.Exists(p)) File.Delete(p); },
                        () => derbyBytes));

                    // 3. ExportWriter.NormalizeDocument (deep copy + JsonUtil.NormalizeObject per cell)
                    results.Add(Measure(
                        sc.Name,
                        "3. ExportWriter.NormalizeDocument",
                        sc.LogicalRowCount,
                        sc.ColumnCount,
                        warmup,
                        iterations,
                        () =>
                        {
                            ExportDocument norm = ExportWriter.NormalizeDocument(sc.Document);
                            return norm.Tables.Count;
                        },
                        _ => { },
                        () => 0));

                    // 4. CsvWriter.Write (CSV format + ValueNormalizer + AtomicFile; direct for squad/scouting)
                    if (sc.SupportsDirectCsvPhase)
                    {
                        var table = sc.Document.Tables[0];
                        string csvTarget = Path.Combine(caseDir, "direct_csv_bench.csv");
                        long csvBytes = 0;
                        results.Add(Measure(
                            sc.Name,
                            "4. CsvWriter.Write (no Normalize/Clean)",
                            sc.LogicalRowCount,
                            sc.ColumnCount,
                            warmup,
                            iterations,
                            () =>
                            {
                                string p = CsvWriter.Write(csvTarget, table.Fields, table.Rows);
                                csvBytes = new FileInfo(p).Length;
                                return p;
                            },
                            p => { if (!string.IsNullOrEmpty(p) && File.Exists(p)) File.Delete(p); },
                            () => csvBytes));
                    }

                    // 5. AtomicFile.Write(preRenderedBytes) (pure FileStream + Flush(true) + File.Move)
                    string atomicTarget = Path.Combine(caseDir, "atomic_io_bench.csv");
                    var atomic = new AtomicFile(allowFallback: false);
                    results.Add(Measure(
                        sc.Name,
                        "5. AtomicFile.Write (pre-rendered bytes)",
                        sc.LogicalRowCount,
                        sc.ColumnCount,
                        warmup,
                        iterations,
                        () =>
                        {
                            return atomic.Write(atomicTarget, stream =>
                            {
                                stream.Write(preRenderedCsvBytes, 0, preRenderedCsvBytes.Length);
                            });
                        },
                        p => { if (!string.IsNullOrEmpty(p) && File.Exists(p)) File.Delete(p); },
                        () => exactFileBytes));
                }
            }
            finally
            {
                CleanupTempRoot(tempRoot);
            }
            return results;
        }

        private static PhaseStats Measure<T>(
            string caseName,
            string phaseName,
            int rows,
            int columns,
            int warmup,
            int iterations,
            Func<T> action,
            Action<T> cleanupPerIter,
            Func<long> getFileBytes)
        {
            for (int w = 0; w < warmup; w++)
            {
                T res = action();
                cleanupPerIter(res);
            }

            // Start measured window from a clean heap so Gen0/1/2 counts reflect measured work.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var timingsMs = new double[iterations];
            long totalAllocBytes = 0;
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);

            for (int i = 0; i < iterations; i++)
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                T res = action();
                long t1 = Stopwatch.GetTimestamp();
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();

                timingsMs[i] = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                totalAllocBytes += Math.Max(0, allocAfter - allocBefore);

                cleanupPerIter(res);
            }

            int g0Delta = GC.CollectionCount(0) - g0Before;
            int g1Delta = GC.CollectionCount(1) - g1Before;
            int g2Delta = GC.CollectionCount(2) - g2Before;

            Array.Sort(timingsMs);
            double sumMs = 0;
            for (int i = 0; i < timingsMs.Length; i++) sumMs += timingsMs[i];

            double meanMs = sumMs / iterations;
            double minMs = timingsMs[0];
            double maxMs = timingsMs[iterations - 1];
            double medianMs = (iterations % 2 == 1)
                ? timingsMs[iterations / 2]
                : (timingsMs[iterations / 2 - 1] + timingsMs[iterations / 2]) * 0.5;

            long fileBytes = getFileBytes();
            long allocMean = totalAllocBytes / iterations;
            double rowsPerSec = meanMs > 0 ? rows / (meanMs / 1000.0) : 0;
            double mbPerSec = (meanMs > 0 && fileBytes > 0)
                ? (fileBytes / (1024.0 * 1024.0)) / (meanMs / 1000.0)
                : 0;

            return new PhaseStats
            {
                CaseName = caseName,
                PhaseName = phaseName,
                Rows = rows,
                Columns = columns,
                WarmupIterations = warmup,
                MeasuredIterations = iterations,
                MeanMs = meanMs,
                MinMs = minMs,
                MaxMs = maxMs,
                MedianMs = medianMs,
                RowsPerSec = rowsPerSec,
                MbPerSec = mbPerSec,
                AllocMeanBytes = allocMean,
                AllocBytesPerRow = rows > 0 ? (double)allocMean / rows : 0,
                Gen0Collections = g0Delta,
                Gen1Collections = g1Delta,
                Gen2Collections = g2Delta,
                FileBytes = fileBytes
            };
        }

        private static string CreateTempRoot()
        {
            string path = Path.Combine(Path.GetTempPath(), "dataderby-exporter-perf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void CleanupTempRoot(string tempRoot)
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best effort cleanup; Program reports if leftover exists.
            }
        }

        public static void PrintE2ETable(IReadOnlyList<PhaseStats> stats)
        {
            Console.WriteLine();
            Console.WriteLine("=== E2E Benchmark: ExportWriter.WriteToSaveRoot -> DerbyCsvWriter.Write ===");
            Console.WriteLine(
                $"{"Case",-22} {"Rows",6} {"Cols",5} {"Mean ms",9} {"Med ms",9} {"Min ms",9} {"Max ms",9} {"Rows/s",10} {"Alloc MB",9} {"Alloc/Row",10} {"GC 0/1/2",9} {"File KB",9}");
            Console.WriteLine(new string('-', 126));

            foreach (var s in stats)
            {
                string gc = $"{s.Gen0Collections}/{s.Gen1Collections}/{s.Gen2Collections}";
                Console.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-22} {1,6} {2,5} {3,9:F2} {4,9:F2} {5,9:F2} {6,9:F2} {7,10:N0} {8,9:F2} {9,9:F0}B {10,9} {11,9:F1}",
                    s.CaseName,
                    s.Rows,
                    s.Columns,
                    s.MeanMs,
                    s.MedianMs,
                    s.MinMs,
                    s.MaxMs,
                    s.RowsPerSec,
                    s.AllocMeanBytes / (1024.0 * 1024.0),
                    s.AllocBytesPerRow,
                    gc,
                    s.FileBytes / 1024.0));
            }
        }

        public static void PrintPhaseBreakdown(IReadOnlyList<PhaseStats> stats)
        {
            Console.WriteLine();
            Console.WriteLine("=== Write Path Phase Breakdown (Public APIs) ===");
            foreach (var group in stats.GroupBy(s => s.CaseName))
            {
                var list = group.ToList();
                var e2e = list.FirstOrDefault(x => x.PhaseName.StartsWith("1.", StringComparison.Ordinal));
                double baseMs = e2e?.MeanMs ?? 0;
                long baseAlloc = e2e?.AllocMeanBytes ?? 0;

                Console.WriteLine();
                Console.WriteLine($"[{group.Key}] ({list[0].Rows} rows x {list[0].Columns} cols, file={list[0].FileBytes:N0} B)");
                Console.WriteLine(
                    $"  {"Phase",-42} {"Mean ms",9} {"Med ms",9} {"% E2E",7} {"Min ms",9} {"Max ms",9} {"Alloc MB",9} {"% Alloc",8} {"GC 0/1/2",9}");
                Console.WriteLine("  " + new string('-', 118));

                foreach (var s in list)
                {
                    double pctMs = baseMs > 0 ? (s.MeanMs / baseMs) * 100.0 : 0;
                    double pctAlloc = baseAlloc > 0 ? ((double)s.AllocMeanBytes / baseAlloc) * 100.0 : 0;
                    string gc = $"{s.Gen0Collections}/{s.Gen1Collections}/{s.Gen2Collections}";
                    Console.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "  {0,-42} {1,9:F2} {2,9:F2} {3,6:F1}% {4,9:F2} {5,9:F2} {6,9:F2} {7,7:F1}% {8,9}",
                        s.PhaseName,
                        s.MeanMs,
                        s.MedianMs,
                        pctMs,
                        s.MinMs,
                        s.MaxMs,
                        s.AllocMeanBytes / (1024.0 * 1024.0),
                        pctAlloc,
                        gc));
                }

                // Derived attribution when all phases ran.
                var norm = list.FirstOrDefault(x => x.PhaseName.StartsWith("3.", StringComparison.Ordinal));
                var csv = list.FirstOrDefault(x => x.PhaseName.StartsWith("4.", StringComparison.Ordinal));
                var io = list.FirstOrDefault(x => x.PhaseName.StartsWith("5.", StringComparison.Ordinal));
                if (e2e != null && norm != null && io != null)
                {
                    if (csv != null)
                    {
                        double csvFormatMs = Math.Max(0, csv.MeanMs - io.MeanMs);
                        double cleanAndBuildMs = Math.Max(0, e2e.MeanMs - norm.MeanMs - csv.MeanMs);
                        long csvFormatAlloc = Math.Max(0, csv.AllocMeanBytes - io.AllocMeanBytes);
                        long cleanAndBuildAlloc = Math.Max(0, e2e.AllocMeanBytes - norm.AllocMeanBytes - csv.AllocMeanBytes);

                        Console.WriteLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "  Derived attribution: NormalizeDocument={0:F2}ms ({1:F1}% / {2:F2}MB), DerbyClean+Copy={3:F2}ms ({4:F1}% / {5:F2}MB), CsvFormat={6:F2}ms ({7:F1}% / {8:F2}MB), AtomicDiskIO={9:F2}ms ({10:F1}%)",
                            norm.MeanMs, SafePct(norm.MeanMs, baseMs), norm.AllocMeanBytes / (1024.0 * 1024.0),
                            cleanAndBuildMs, SafePct(cleanAndBuildMs, baseMs), cleanAndBuildAlloc / (1024.0 * 1024.0),
                            csvFormatMs, SafePct(csvFormatMs, baseMs), csvFormatAlloc / (1024.0 * 1024.0),
                            io.MeanMs, SafePct(io.MeanMs, baseMs)));
                    }
                    else
                    {
                        double transformAndCsvMs = Math.Max(0, e2e.MeanMs - norm.MeanMs - io.MeanMs);
                        Console.WriteLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "  Derived attribution: NormalizeDocument={0:F2}ms ({1:F1}% / {2:F2}MB), CompetitionBuild+CsvFormat={3:F2}ms ({4:F1}%), AtomicDiskIO={5:F2}ms ({6:F1}%)",
                            norm.MeanMs, SafePct(norm.MeanMs, baseMs), norm.AllocMeanBytes / (1024.0 * 1024.0),
                            transformAndCsvMs, SafePct(transformAndCsvMs, baseMs),
                            io.MeanMs, SafePct(io.MeanMs, baseMs)));
                    }
                }
            }
        }

        private static double SafePct(double part, double total) => total > 0 ? (part / total) * 100.0 : 0;
    }
}
