using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace DataDerby.Exporter.Perf
{
    internal static class Program
    {
        private sealed class Options
        {
            public string Mode { get; set; } = "all"; // all, bench, phases, logs
            public int Warmup { get; set; } = 3;
            public int Iterations { get; set; } = 10;
            public int CompPlayerRows { get; set; } = 500;
            public string LogPath { get; set; } = LiveLogSummary.DefaultLogPath;
            public bool Help { get; set; }
        }

        public static int Main(string[] args)
        {
            if (!TryParseArgs(args, out var opts, out var error))
            {
                Console.Error.WriteLine("Argument error: " + error);
                PrintUsage();
                return 2;
            }
            if (opts.Help)
            {
                PrintUsage();
                return 0;
            }

            PrintHeader(opts);

            bool runBench = opts.Mode is "all" or "bench";
            bool runPhases = opts.Mode is "all" or "phases";
            bool runLogs = opts.Mode is "all" or "logs";

            List<SyntheticCase>? cases = null;
            if (runBench || runPhases)
            {
                cases = SyntheticDatasets.BuildDefaultCases(opts.CompPlayerRows);
            }

            if (runBench && cases != null)
            {
                var e2e = PerfRunner.RunE2ESuite(cases, opts.Warmup, opts.Iterations);
                PerfRunner.PrintE2ETable(e2e);
            }

            if (runPhases && cases != null)
            {
                var phases = PerfRunner.RunPhaseBreakdown(cases, opts.Warmup, opts.Iterations);
                PerfRunner.PrintPhaseBreakdown(phases);
            }

            if (runLogs)
            {
                LiveLogSummary.Summarize(opts.LogPath);
            }

            return 0;
        }

        private static void PrintHeader(Options opts)
        {
            Console.WriteLine("DataDerby.Exporter.Core Performance Benchmark Harness");
            Console.WriteLine($"  Timestamp UTC : {DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)}");
            Console.WriteLine($"  Runtime       : {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.OSArchitecture})");
            Console.WriteLine($"  OS            : {RuntimeInformation.OSDescription}");
            Console.WriteLine($"  Logical CPUs  : {Environment.ProcessorCount}");
#if DEBUG
            Console.WriteLine("  Build Config  : DEBUG (warning: run with -c Release for representative timings)");
#else
            Console.WriteLine("  Build Config  : Release");
#endif
            Console.WriteLine($"  Mode          : {opts.Mode} | Warmup={opts.Warmup} | Iterations={opts.Iterations} | CompPlayerRows={opts.CompPlayerRows}");
        }

        private static bool TryParseArgs(string[] args, out Options opts, out string error)
        {
            opts = new Options();
            error = "";
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "-h":
                    case "--help":
                        opts.Help = true;
                        return true;
                    case "--mode":
                        if (!TryNext(args, ref i, out string mode)) { error = "Missing value for --mode."; return false; }
                        mode = mode.Trim().ToLowerInvariant();
                        if (mode is not ("all" or "bench" or "phases" or "logs"))
                        {
                            error = $"Invalid --mode '{mode}'. Expected: all, bench, phases, logs.";
                            return false;
                        }
                        opts.Mode = mode;
                        break;
                    case "--warmup":
                        if (!TryNextInt(args, ref i, 0, 1000, out int warmup)) { error = "Invalid --warmup value."; return false; }
                        opts.Warmup = warmup;
                        break;
                    case "--iters":
                        if (!TryNextInt(args, ref i, 1, 10000, out int iters)) { error = "Invalid --iters value."; return false; }
                        opts.Iterations = iters;
                        break;
                    case "--comp-player-rows":
                        if (!TryNextInt(args, ref i, 1, 100000, out int compRows)) { error = "Invalid --comp-player-rows value."; return false; }
                        opts.CompPlayerRows = compRows;
                        break;
                    case "--log-path":
                        if (!TryNext(args, ref i, out string logPath)) { error = "Missing value for --log-path."; return false; }
                        opts.LogPath = logPath;
                        break;
                    default:
                        error = $"Unknown argument '{a}'.";
                        return false;
                }
            }
            return true;
        }

        private static bool TryNext(string[] args, ref int idx, out string val)
        {
            if (idx + 1 >= args.Length) { val = ""; return false; }
            val = args[++idx];
            return true;
        }

        private static bool TryNextInt(string[] args, ref int idx, int min, int max, out int val)
        {
            val = 0;
            if (!TryNext(args, ref idx, out string raw)) return false;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out val) && val >= min && val <= max;
        }

        private static void PrintUsage()
        {
            Console.WriteLine(@"
Usage: dotnet run --project tools/ExporterPerf -c Release -- [options]

Options:
  --mode <all|bench|phases|logs>   What to run (default: all)
  --warmup <N>                     Warmup iterations per phase (default: 3)
  --iters <N>                      Measured iterations per phase (default: 10)
  --comp-player-rows <N>           Rows in competition player_stats section (default: 500)
  --log-path <path>                Path to dataderby-exporter export.log (default: %LOCALAPPDATA%\dataderby-exporter\logs\export.log)
  -h, --help                       Show this help
");
        }
    }
}
