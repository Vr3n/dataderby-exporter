using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || Is(args[0], "help", "-h", "--help"))
            {
                PrintHelp();
                return 0;
            }

            var command = args[0].ToLowerInvariant();
            var options = ParseOptions(args.Skip(1).ToArray());
            if (options.ContainsKey("data-dir"))
                DataDirOverride = Path.GetFullPath(options["data-dir"]);

            return command switch
            {
                "capture" => Capture(args.Skip(1).ToArray(), options),
                "status" => SpoolCommand("status", "{}", options),
                "probe" => SpoolCommand("probe", BuildProbeOptions(options), options),
                "compare" or "inspect" or "validate" => Unsupported(command),
                _ => Fail("unknown command '" + args[0] + "'. Run with --help.")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("dataderby-exporter: " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    private static string? DataDirOverride;

    private static string DataDirectory
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DataDirOverride)) return DataDirOverride!;
            var env = Environment.GetEnvironmentVariable("DATADERBY_EXPORTER_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return env!;
            return StoragePaths.DefaultRuntimeRoot();
        }
    }

    private static int Capture(string[] rest, Dictionary<string, string> options)
    {
        if (rest.Length == 0 || rest[0].StartsWith("--", StringComparison.Ordinal))
            return Fail("capture requires a kind: squad | competition | players | scouting");
        var rawKind = rest[0].ToLowerInvariant();
        if (rawKind == "match")
            return Fail("match capture is not supported. CSV exports are squad, competition and scouting (players).");
        var kind = rawKind == "scouting" ? "players" : rawKind;
        if (kind is not ("squad" or "competition" or "players"))
            return Fail("unknown capture kind '" + rawKind + "'. Use squad | competition | players (scouting is an alias for players).");
        var payload = new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["options"] = ParseJsonObject(options, "options")
        };
        return SpoolCommand(kind, JsonSerializer.Serialize(payload, Compact), options);
    }

    private static string BuildProbeOptions(Dictionary<string, string> options)
    {
        var o = ParseJsonObject(options, "options");
        if (options.TryGetValue("max-depth", out var md) && int.TryParse(md, out var depth)) o["maxDepth"] = depth;
        if (options.TryGetValue("max-nodes", out var mn) && int.TryParse(mn, out var nodes)) o["maxNodes"] = nodes;
        if (options.TryGetValue("path-contains", out var pc) && !string.IsNullOrWhiteSpace(pc)) o["pathContains"] = pc;
        if (options.TryGetValue("include-values", out var iv)) o["includeValues"] = iv is "1" or "true" or "True";
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["kind"] = "probe", ["options"] = o }, Compact);
    }

    private static int SpoolCommand(string kind, string payloadWithKind, Dictionary<string, string> options)
    {
        var id = "cli-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + "-" +
                 Guid.NewGuid().ToString("N")[..6];
        var timeoutMs = GetInt(options, "timeout-ms", 120000);
        timeoutMs = Math.Clamp(timeoutMs, 1000, 1_800_000);

        // Ensure the command has the requested id and parse to plain JSON so malformed --options fail locally.
        JsonDocument doc;
        using (var parsed = JsonDocument.Parse(payloadWithKind)) doc = JsonDocument.Parse(parsed.RootElement.GetRawText());
        var command = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["kind"] = kind,
            ["timestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        using (doc)
        {
            if (doc.RootElement.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Object)
            {
                var optMap = new Dictionary<string, object?>();
                foreach (var p in opts.EnumerateObject())
                    optMap[p.Name] = JsonSerializer.Deserialize<JsonElement>(p.Value.GetRawText());
                command["options"] = optMap;
            }
        }

        var commandsDir = Path.Combine(DataDirectory, "commands");
        var resultsDir = Path.Combine(DataDirectory, "results");
        Directory.CreateDirectory(commandsDir);
        Directory.CreateDirectory(resultsDir);
        var commandPath = Path.Combine(commandsDir, id + ".json");
        var resultPath = Path.Combine(resultsDir, id + ".json");
        WriteAtomic(commandPath, JsonSerializer.Serialize(command, Compact));

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (File.Exists(resultPath))
            {
                string text;
                try { text = File.ReadAllText(resultPath, Encoding.UTF8); }
                catch (IOException) { Thread.Sleep(50); continue; }
                if (!string.IsNullOrWhiteSpace(text))
                {
                    WriteOutput(text, options);
                    using var result = JsonDocument.Parse(text);
                    var ok = result.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                    return ok ? 0 : 2;
                }
            }
            if (!File.Exists(commandPath) && sw.ElapsedMilliseconds > 1500 && !File.Exists(resultPath))
            {
                // The plugin consumed the command. Continue waiting briefly for a result; if it crashed,
                // the timeout remains the honest outcome.
            }
            Thread.Sleep(150);
        }

        var timeout = new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["id"] = id,
            ["code"] = "TIMEOUT",
            ["message"] = "no result file appeared within " + timeoutMs + " ms; check commands/results directories and logs/export.log",
            ["commandPath"] = commandPath,
            ["resultPath"] = resultPath
        };
        WriteOutput(JsonSerializer.Serialize(timeout, Pretty), options);
        return 3;
    }

    private static int Unsupported(string command)
    {
        return Fail("'" + command + "' is no longer supported: the exporter is CSV-only and no longer writes JSON snapshots, XLSX workbooks, gzip JSONL or compare reports.");
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            var key = a[2..];
            if (key.Length == 0) continue;
            var eq = key.IndexOf('=');
            if (eq > 0)
            {
                map[key[..eq]] = key[(eq + 1)..];
                continue;
            }
            if (!BooleanFlags.Contains(key) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                map[key] = args[++i];
            }
            else
            {
                map[key] = "true";
            }
        }
        return map;
    }

    private static readonly HashSet<string> BooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "pretty", "include-values", "help", "dry-run", "verbose"
    };

    private static Dictionary<string, object?> ParseJsonObject(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw)) return new Dictionary<string, object?>();
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("--" + key + " must be a JSON object");
        var map = new Dictionary<string, object?>();
        foreach (var p in doc.RootElement.EnumerateObject())
            map[p.Name] = JsonSerializer.Deserialize<JsonElement>(p.Value.GetRawText());
        return map;
    }

    private static int GetInt(Dictionary<string, string> options, string key, int fallback)
        => options.TryGetValue(key, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteOutput(string json, Dictionary<string, string> options)
    {
        if (options.ContainsKey("pretty"))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                Console.WriteLine(JsonSerializer.Serialize(doc.RootElement, Pretty));
                return;
            }
            catch
            {
            }
        }
        Console.WriteLine(json);
    }

    private static bool Is(string value, params string[] candidates) => candidates.Any(c => string.Equals(value, c, StringComparison.OrdinalIgnoreCase));

    private static int Fail(string message)
    {
        Console.Error.WriteLine("dataderby-exporter: " + message);
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(
@"dataderby-exporter — CLI for the dataderby-exporter BepInEx plugin

CSV exports (written by the plugin):
  Documents\Sports Interactive\Football Manager 27\dataderby\<save_name>\
    <timestamp>_squad.csv
    <timestamp>_competition_<competition_slug>_<country_slug>.csv
    <timestamp>_scouting.csv
  (e.g. 20261215_163706_competition_Enterprise_South_England.csv;
   doubles are rounded/formatted to 2 decimal places, long integers unchanged)
Runtime spool, results and logs:
  %LOCALAPPDATA%\dataderby-exporter (logs\export.log; override with --data-dir or DATADERBY_EXPORTER_DIR)

Commands:
  capture <squad|competition|players|scouting> [--timeout-ms N] [--options JSON] [--pretty]
      Spool a capture command to the running game and print the result JSON.
      'players' and 'scouting' are aliases; both write <timestamp>_scouting.csv.
      Match capture is not supported and is rejected.
  status [--timeout-ms N] [--pretty]
      Ask the plugin for build/open panels/hook/queue status.
  probe [--max-depth N] [--max-nodes N] [--include-values] [--timeout-ms N] [--pretty]
      Bounded read-only binding-tree diagnostic (for live data-source tuning).

Removed commands (no longer supported in the CSV-only contract):
  compare, inspect, validate — these relied on the removed JSON/XLSX/gzip
  outputs and compare reports.

Global options:
  --data-dir <dir>   Override the plugin runtime directory
                     (default: %LOCALAPPDATA%\dataderby-exporter;
                     may also be set with DATADERBY_EXPORTER_DIR).

Exit codes: 0 ok, 2 command/unsupported error, 3 timeout.");
    }
}
