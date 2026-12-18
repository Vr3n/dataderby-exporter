using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using DataDerby.Exporter.Core;
using CompareOptions = DataDerby.Exporter.Core.CompareOptions;

namespace DataDerby.Exporter.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var tests = new List<(string Name, Action Test)>
            {
                ("ValueNormalizer scalars and specials", Tests.ValueNormalizerTests),
                ("JsonUtil camelCase, normalization, round-trip", Tests.JsonUtilTests),
                ("ExporterPreset load camelCase tolerant", Tests.ExporterPresetTests),
                ("CsvWriter BOM, CRLF, RFC4180, invariant", Tests.CsvWriterTests),
                ("AtomicFile success, cleanup, locked fallback", Tests.AtomicFileTests),
                ("XlsxWriter OOXML, styles, formats, safety", Tests.XlsxWriterTests),
                ("ExportWriter squad CSV-only", Tests.SquadExportTests),
                ("ExportWriter competition CSV-only", Tests.CompetitionExportTests),
                ("ExportWriter players/players_snapshot scouting CSV-only", Tests.PlayersExportTests),
                ("ExportWriter match/unknown rejection and case-insensitive kinds", Tests.ExportRejectionTests),
                ("StoragePaths dataderby/runtime root and Sanitize", Tests.StoragePathsTests),
                ("SnapshotComparer added/removed/changed/movers/groups", Tests.CompareTests),
                ("SnapshotComparer edge cases and report", Tests.CompareEdgeAndReportTests),
                ("Competition per-row labels and multi-section contract", Tests.CompetitionLabelsTests),
            };

            string? filter = args.Length > 0 ? args[0] : null;
            int passed = 0, failed = 0;
            var failures = new List<string>();
            var total = Stopwatch.StartNew();

            foreach (var (name, test) in tests)
            {
                if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                var sw = Stopwatch.StartNew();
                try
                {
                    test();
                    sw.Stop();
                    passed++;
                    Console.WriteLine($"PASS  {name} ({sw.ElapsedMilliseconds} ms)");
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    failed++;
                    failures.Add(name + ": " + ex);
                    Console.WriteLine($"FAIL  {name} ({sw.ElapsedMilliseconds} ms)");
                    Console.WriteLine("      " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            total.Stop();
            Console.WriteLine();
            Console.WriteLine($"TOTAL {passed + failed}  PASS {passed}  FAIL {failed}  ({total.ElapsedMilliseconds} ms)");
            if (failures.Count > 0)
            {
                Console.WriteLine();
                foreach (var failure in failures)
                    Console.WriteLine("--- " + failure);
                TestEnv.Cleanup();
                return 1;
            }
            TestEnv.Cleanup();
            return 0;
        }
    }

    internal static class Assert
    {
        public static void True(bool condition, string message = "")
        {
            if (!condition) throw new Exception("Assertion failed: " + message);
        }

        public static void False(bool condition, string message = "") => True(!condition, message);

        public static void Equal<T>(T expected, T actual, string? message = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new Exception($"Assertion failed{(message == null ? "" : " (" + message + ")")}: expected <{expected}> but got <{actual}>");
        }

        public static void NotEqual<T>(T notExpected, T actual, string? message = null)
        {
            if (EqualityComparer<T>.Default.Equals(notExpected, actual))
                throw new Exception($"Assertion failed{(message == null ? "" : " (" + message + ")")}: did not expect <{actual}>");
        }

        public static void Null(object? value, string message = "")
        {
            if (value != null) throw new Exception($"Assertion failed ({message}): expected null but got <{value}>");
        }

        public static void NotNull(object? value, string message = "")
        {
            if (value == null) throw new Exception($"Assertion failed ({message}): expected non-null");
        }

        public static void Contains(string needle, string haystack, string? message = null)
        {
            if (haystack == null || !haystack.Contains(needle, StringComparison.Ordinal))
                throw new Exception($"Assertion failed{(message == null ? "" : " (" + message + ")")}: expected to find <{needle}> in <{Truncate(haystack)}>");
        }

        public static void Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new Exception($"Assertion failed ({message}): expected {typeof(TException).Name} but got {ex.GetType().Name}: {ex.Message}");
            }
            throw new Exception($"Assertion failed ({message}): expected {typeof(TException).Name} but no exception was thrown");
        }

        private static string Truncate(string? s)
        {
            if (s == null) return "";
            return s.Length <= 300 ? s : s.Substring(0, 300) + "...";
        }
    }

    internal static class TestEnv
    {
        public static string TempRoot { get; } = Path.Combine(Path.GetTempPath(), "opencode", "dataderby-exporter-tests-" + Guid.NewGuid().ToString("N"));

        static TestEnv()
        {
            Directory.CreateDirectory(TempRoot);
        }

        public static string NewDir(string name)
        {
            string dir = Path.Combine(TempRoot, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void Cleanup()
        {
            try { if (Directory.Exists(TempRoot)) Directory.Delete(TempRoot, recursive: true); }
            catch { }
        }
    }

    internal static class Fixture
    {
        public static FieldDescriptor Field(string key, string? group = null, string? label = null,
            string? fmt = null, string? column = null, string? factory = null, string? path = null, string? tier = null)
        {
            return new FieldDescriptor
            {
                Key = key,
                Label = label ?? key,
                Group = group,
                NumberFormat = fmt,
                Column = column,
                Factory = factory,
                Path = path,
                Tier = tier ?? "ui_binding"
            };
        }

        public static ExportDocument BaseDocument(string kind, string? snapshotId = null)
        {
            return new ExportDocument
            {
                Schema = 1,
                Kind = kind,
                CapturedUtc = "2026-12-15T20:45:00Z",
                GameDate = "2027-10-01",
                Build = "27.2.0+2531741",
                InteropHash = "a79ed0d96528b0f89ca60976575f2dfb",
                Save = new SaveInfo { Key = "save-1", Name = "My Save" },
                Source = "test_source",
                Tier = "ui_binding",
                Partial = false,
                PartialReasons = new List<string>(),
                SnapshotId = snapshotId
            };
        }

        public static ExportTable PlayersTable(IEnumerable<Dictionary<string, object?>> rows, string name = "players")
        {
            var table = new ExportTable
            {
                Name = name,
                CsvFile = name + ".csv",
                SheetName = "Players",
                Fields = new List<FieldDescriptor>
                {
                    Field("uid", "identity", "UID"),
                    Field("name", "identity", "Name"),
                    Field("club", "identity", "Club"),
                    Field("position", "identity", "Position"),
                    Field("xg", "performance", "xG", "0.00"),
                    Field("rating", "performance", "Rating", "0.00")
                }
            };
            foreach (var row in rows) table.Rows.Add(row);
            return table;
        }

        public static Dictionary<string, object?> Player(object uid, string name, string club, string position, object? xg, object? rating)
        {
            return new Dictionary<string, object?>
            {
                ["uid"] = uid,
                ["name"] = name,
                ["club"] = club,
                ["position"] = position,
                ["xg"] = xg,
                ["rating"] = rating,
                ["captured_utc"] = "2026-12-15T20:45:00Z",
                ["source_factory"] = "PlayerTableFactory"
            };
        }
    }

    internal static class Tests
    {
        // ------------------------------------------------------------------
        // ValueNormalizer / JsonUtil / Presets / CSV / AtomicFile
        // ------------------------------------------------------------------

        public static void ValueNormalizerTests()
        {
            Assert.Null(ValueNormalizer.Normalize(null), "null");
            Assert.Null(ValueNormalizer.Normalize(DBNull.Value), "dbnull");
            Assert.Equal("abc", ValueNormalizer.Normalize("abc"));
            Assert.Equal(true, ValueNormalizer.Normalize(true));
            Assert.Equal(42L, ValueNormalizer.Normalize(42));
            Assert.Equal(42L, ValueNormalizer.Normalize((short)42));
            Assert.Equal(42L, ValueNormalizer.Normalize((byte)42));
            Assert.Equal(42L, ValueNormalizer.Normalize((uint)42));
            Assert.Equal(1.5d, ValueNormalizer.Normalize(1.5m));
            Assert.Equal(1.25d, ValueNormalizer.Normalize(1.25f));
            Assert.Equal(3.5d, ValueNormalizer.Normalize(3.5d));
            Assert.Null(ValueNormalizer.Normalize(double.NaN), "NaN -> null");
            Assert.Null(ValueNormalizer.Normalize(double.PositiveInfinity), "+inf -> null");
            Assert.Null(ValueNormalizer.Normalize(float.NegativeInfinity), "-inf -> null");
            Assert.Equal("Monday", ValueNormalizer.Normalize(DayOfWeek.Monday));
            Assert.True(ValueNormalizer.Normalize(new Uri("https://example.test/x")) is string, "Uri -> string");
            string iso = (string)ValueNormalizer.Normalize(new DateTime(2026, 12, 15, 20, 45, 0, DateTimeKind.Utc))!;
            Assert.True(iso.StartsWith("2026-12-15T20:45:00", StringComparison.Ordinal) && iso.EndsWith("Z", StringComparison.Ordinal), "DateTime UTC ISO: " + iso);
            string iso2 = (string)ValueNormalizer.Normalize(new DateTimeOffset(2026, 12, 15, 22, 45, 0, TimeSpan.FromHours(2)))!;
            Assert.Equal("2026-12-15T20:45:00.0000000Z", iso2);

            using var doc = JsonDocument.Parse("{\"a\":1,\"b\":[true,null,2.5]}");
            object? normalizedElement = ValueNormalizer.Normalize(doc.RootElement);
            Assert.False(normalizedElement is JsonElement, "JsonElement never returned");
            Assert.True(normalizedElement is string, "object JsonElement becomes JSON string scalar");

            using var numDoc = JsonDocument.Parse("123");
            Assert.Equal(123L, ValueNormalizer.Normalize(numDoc.RootElement));
            using var decDoc = JsonDocument.Parse("1.5");
            Assert.Equal(1.5d, ValueNormalizer.Normalize(decDoc.RootElement));
            using var arrDoc = JsonDocument.Parse("[1,2]");
            object? arrNorm = ValueNormalizer.Normalize(arrDoc.RootElement);
            Assert.False(arrNorm is JsonElement, "array JsonElement never returned");
        }

        public static void JsonUtilTests()
        {
            Assert.False(JsonUtil.Options.WriteIndented, "Options compact");
            Assert.Equal(JsonNamingPolicy.CamelCase, JsonUtil.Options.PropertyNamingPolicy);
            Assert.True(JsonUtil.Options.PropertyNameCaseInsensitive, "case-insensitive options");

            var doc = Fixture.BaseDocument("squad", "s1");
            doc.Extra["nested"] = new Dictionary<string, object?>
            {
                ["when"] = new DateTime(2026, 12, 15, 20, 45, 0, DateTimeKind.Utc),
                ["amount"] = 12.5m,
                ["nan"] = double.NaN,
                ["inf"] = double.PositiveInfinity,
                ["list"] = new List<object?> { 1, 2.5, "x", null, true },
                ["json"] = JsonDocument.Parse("{\"k\":\"v\"}").RootElement
            };
            doc.Data["decimal"] = 1.25m;
            doc.Data["date"] = new DateTime(2026, 12, 15, 20, 45, 0, DateTimeKind.Utc);
            doc.Data["nan"] = double.NaN;
            doc.Data["big"] = 9007199254740993L;

            string json = JsonUtil.Serialize(doc);
            Assert.True(json.StartsWith("{\"schema\":1,\"kind\":\"squad\"", StringComparison.Ordinal), "camelCase and schema first: " + json.Substring(0, Math.Min(80, json.Length)));
            Assert.Contains("\"interopHash\":", json, "camelCase property");
            Assert.Contains("\"nan\":null", json, "NaN -> null");
            Assert.Contains("\"inf\":null", json, "Inf -> null");
            Assert.Contains("\"amount\":12.5", json, "decimal -> double");
            Assert.False(json.Contains("NaN", StringComparison.Ordinal), "no NaN literal");

            string indented = JsonUtil.SerializeIndented(doc);
            Assert.True(indented.Contains("\n", StringComparison.Ordinal), "indented newline");
            Assert.True(indented.Contains("  \"schema\": 1", StringComparison.Ordinal), "indented schema");

            Assert.Throws<ArgumentNullException>(() => JsonUtil.Deserialize<ExportDocument>(null!), "null json");
            Assert.Throws<ArgumentException>(() => JsonUtil.Deserialize<ExportDocument>("   "), "empty json");
            Assert.Throws<JsonException>(() => JsonUtil.Deserialize<ExportDocument>("null"), "null root rejected");
            Assert.Throws<JsonException>(() => JsonUtil.Deserialize<ExportDocument>("{broken"), "malformed json");

            string plain = JsonUtil.Serialize(new Dictionary<string, object?>
            {
                ["a"] = 1,
                ["b"] = new object?[] { "x", null, 2.5, false, new Dictionary<string, object?> { ["c"] = 3 } },
                ["when"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)
            });
            using (var parsed = JsonDocument.Parse(plain))
            {
                Assert.Equal(JsonValueKind.Number, parsed.RootElement.GetProperty("a").ValueKind, "number");
                Assert.Equal(JsonValueKind.False, parsed.RootElement.GetProperty("b")[3].ValueKind, "bool");
            }

            // Deserialize back into plain CLR values (no JsonElement in dictionary values).
            ExportDocument round = JsonUtil.Deserialize<ExportDocument>(json);
            Assert.Equal(1, round.Schema);
            Assert.Equal("squad", round.Kind);
            Assert.Equal("s1", round.SnapshotId);
            Assert.Equal(1.25d, round.Data["decimal"]);
            Assert.True(round.Data["decimal"] is double, "decimal deserialized as double");
            Assert.True(round.Data["date"] is string, "date deserialized as string");
            Assert.Null(round.Data["nan"], "NaN null round-trip");
            Assert.Equal(9007199254740993L, round.Data["big"]);
            Assert.Equal(1.25d, round.Data["decimal"]);
            var nested = (Dictionary<string, object?>)round.Extra["nested"]!;
            Assert.Equal(12.5d, nested["amount"]);
            Assert.Null(nested["nan"], "nested NaN null");
            var list = (List<object?>)nested["list"]!;
            Assert.Equal(1L, list[0]);
            Assert.Equal(2.5d, list[1]);
            Assert.Equal("x", list[2]);
            Assert.Null(list[3], "list null");
            Assert.Equal(true, list[4]);
            var j = (Dictionary<string, object?>)nested["json"]!;
            Assert.Equal("v", j["k"]);
            Assert.False(ContainsJsonElement(round.Data), "no JsonElement in deserialized data");
            Assert.False(ContainsJsonElement(round.Extra), "no JsonElement in deserialized extra");

            // NormalizeObject recursively normalizes dictionaries, lists, JsonElement.
            using var jd = JsonDocument.Parse("[{\"x\":1},true,null]");
            var normalized = (List<object?>)JsonUtil.NormalizeObject(jd.RootElement)!;
            Assert.True(((Dictionary<string, object?>)normalized[0]!)["x"] is long, "JsonElement object normalized");
            Assert.Equal(true, normalized[1]);
            Assert.Null(normalized[2], "null normalized");
            var fromReadOnly = (Dictionary<string, object?>)JsonUtil.NormalizeObject(
                new Dictionary<string, string> { ["a"] = "b" })!;
            Assert.Equal("b", fromReadOnly["a"]);
            var tupleList = (List<object?>)JsonUtil.NormalizeObject(new object?[] { 1, 2m, (byte)3 })!;
            Assert.True(tupleList[0] is long && tupleList[1] is double && tupleList[2] is long, "numeric list normalization");

            // Serialize<T>(null) is handled.
            Assert.Equal("null", JsonUtil.Serialize<ExportDocument?>(null));
        }

        private static bool ContainsJsonElement(object? value)
        {
            if (value is JsonElement) return true;
            if (value is IDictionary<string, object?> dict)
            {
                foreach (var v in dict.Values) if (ContainsJsonElement(v)) return true;
            }
            if (value is System.Collections.IEnumerable seq && !(value is string))
            {
                foreach (var v in seq) if (ContainsJsonElement(v)) return true;
            }
            return false;
        }

        public static void ExporterPresetTests()
        {
            string json = @"{
              ""schema"": 1,
              ""squad"": [
                { ""name"": ""squad"", ""factory"": ""TacticTeamSelectionTableFactory"", ""csv"": ""squad.csv"", ""sheet"": ""Squad"",
                  ""fields"": [
                    { ""key"": ""uid"", ""label"": ""UID"", ""column"": ""unique-id"", ""group"": ""squad"" },
                    { ""key"": ""name"", ""label"": ""Name"", ""group"": ""squad"" }
                  ] }
              ],
              ""match"": {
                ""scoreboardPaths"": { ""homeScore"": ""binding.Match.Score.Home"" },
                ""teamStatFields"": [""ExpectedGoals""],
                ""playerFields"": [ { ""key"": ""goals"", ""label"": ""Goals"", ""column"": ""goals"" } ]
              }
            }";
            ExporterPreset preset = ExporterPreset.Load(json);
            Assert.Equal(1, preset.Schema);
            Assert.Equal(1, preset.Squad.Count);
            Assert.Equal("squad", preset.Squad[0].Name);
            Assert.Equal("TacticTeamSelectionTableFactory", preset.Squad[0].Factory);
            Assert.Equal(2, preset.Squad[0].Fields.Count);
            Assert.Null(preset.Squad[0].Fields[1].Column, "missing column tolerated");
            Assert.Equal("ui_binding", preset.Squad[0].Fields[1].Tier);
            Assert.Equal(0, preset.Competition.Count);
            Assert.Equal(0, preset.Players.Count);
            Assert.NotNull(preset.Match, "match default");
            Assert.Equal(1, preset.Match.ScoreboardPaths.Count);
            Assert.Equal("binding.Match.Score.Home", preset.Match.ScoreboardPaths["homeScore"]);
            Assert.Equal(1, preset.Match.TeamStatFields.Count);
            Assert.Equal(0, preset.Match.TeamInfoPaths.Count);
            Assert.Equal(1, preset.Match.PlayerFields.Count);
            Assert.Equal("goals", preset.Match.PlayerFields[0].Key);
            Assert.Equal(true, preset.Squad[0].WriteSheet);

            // Fully missing sections tolerated.
            ExporterPreset minimal = ExporterPreset.Load("{}");
            Assert.Equal(1, minimal.Schema);
            Assert.Equal(0, minimal.Squad.Count);
            Assert.NotNull(minimal.Match);
            Assert.NotNull(minimal.Match.ScoreboardPaths);

            string path = Path.Combine(TestEnv.NewDir("preset"), "preset.json");
            File.WriteAllText(path, json);
            ExporterPreset fromFile = ExporterPreset.LoadFile(path);
            Assert.Equal(1, fromFile.Squad.Count);
            Assert.Equal(2, fromFile.Squad[0].Fields.Count);
            Assert.Throws<ArgumentException>(() => ExporterPreset.Load("  "), "empty preset");
        }

        public static void CsvWriterTests()
        {
            string dir = TestEnv.NewDir("csv");
            string path = Path.Combine(dir, "test.csv");
            var fields = new List<FieldDescriptor>
            {
                new FieldDescriptor { Key = "uid" },
                new FieldDescriptor { Key = "name" },
                new FieldDescriptor { Key = "note" },
                new FieldDescriptor { Key = "value" },
                new FieldDescriptor { Key = "flag" },
                new FieldDescriptor { Key = "when" }
            };
            var rows = new List<Dictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["uid"] = 1,
                    ["name"] = "Smith, \"John\"",
                    ["note"] = "line1\nline2",
                    ["value"] = 0.1 + 0.2,
                    ["flag"] = true,
                    ["when"] = new DateTime(2026, 12, 15, 20, 45, 0, DateTimeKind.Utc)
                },
                new Dictionary<string, object?>
                {
                    ["uid"] = 2,
                    ["name"] = "Zero",
                    ["note"] = "",
                    ["value"] = 0,
                    ["flag"] = false
                },
                new Dictionary<string, object?>
                {
                    ["uid"] = 3,
                    ["name"] = null,
                    ["value"] = Math.PI,
                    ["flag"] = null
                }
            };

            var originalCulture = CultureInfo.CurrentCulture;
            var originalUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("de-DE");
                CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
                string actual = CsvWriter.Write(path, fields, rows);
                Assert.Equal(Path.GetFullPath(path), actual, "CSV actual path");
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
                CultureInfo.CurrentUICulture = originalUiCulture;
            }

            byte[] bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "UTF-8 BOM present");
            string text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            Assert.False(text.Contains("\n", StringComparison.Ordinal) && !text.Contains("\r\n", StringComparison.Ordinal), "uses CRLF");
            string[] lines = text.Split("\r\n");
            Assert.Equal("uid,name,note,value,flag,when", lines[0], "header field keys");
            // Reconstruct row manually because embedded newline splits lines.
            int headerEnd = text.IndexOf("\r\n", StringComparison.Ordinal) + 2;
            int firstRowEnd = FindRowEnd(text, headerEnd);
            string firstRow = text.Substring(headerEnd, firstRowEnd - headerEnd);
            Assert.Equal("1,\"Smith, \"\"John\"\"\",\"line1\nline2\",0.30,True,2026-12-15T20:45:00.0000000Z", firstRow, "first row exact");
            int secondStart = firstRowEnd + 2;
            int secondEnd = text.IndexOf("\r\n", secondStart, StringComparison.Ordinal);
            string secondRow = text.Substring(secondStart, secondEnd - secondStart);
            Assert.Equal("2,Zero,,0,False,", secondRow, "missing is empty, zero is 0");
            int thirdStart = secondEnd + 2;
            int thirdEnd = text.IndexOf("\r\n", thirdStart, StringComparison.Ordinal);
            string thirdRow = text.Substring(thirdStart, thirdEnd - thirdStart);
            Assert.Equal("3,,,3.14,,", thirdRow, "nulls/whitespace empty");
            Assert.True(text.EndsWith("\r\n", StringComparison.Ordinal), "ends with CRLF");

            // Missing column key is empty.
            string path2 = Path.Combine(dir, "missing.csv");
            CsvWriter.Write(path2, fields, new List<Dictionary<string, object?>> { new Dictionary<string, object?> { ["uid"] = 9 } });
            string text2 = File.ReadAllText(path2, Encoding.UTF8);
            Assert.Equal("uid,name,note,value,flag,when\r\n9,,,,,\r\n", text2.TrimStart('\uFEFF'), "missing keys empty");

            // Doubles always render with exactly two decimal places (AwayFromZero),
            // while integral longs stay unchanged.
            string roundingPath = Path.Combine(dir, "rounding.csv");
            var roundingFields = new List<FieldDescriptor>
            {
                new FieldDescriptor { Key = "a" }, new FieldDescriptor { Key = "b" },
                new FieldDescriptor { Key = "c" }, new FieldDescriptor { Key = "d" },
                new FieldDescriptor { Key = "e" }, new FieldDescriptor { Key = "f" },
                new FieldDescriptor { Key = "rows" }, new FieldDescriptor { Key = "points" },
                new FieldDescriptor { Key = "appearances" }, new FieldDescriptor { Key = "tiny_negative" }
            };
            CsvWriter.Write(roundingPath, roundingFields, new List<Dictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["a"] = 0.1 + 0.2,
                    ["b"] = 18.4,
                    ["c"] = 1.5,
                    ["d"] = 7.2,
                    ["e"] = 7.065,
                    ["f"] = 6.4,
                    ["rows"] = 22L,
                    ["points"] = 86L,
                    ["appearances"] = 36L,
                    ["tiny_negative"] = -0.001
                }
            });
            string roundingLine = File.ReadAllLines(roundingPath)[1];
            Assert.Equal("0.30,18.40,1.50,7.20,7.07,6.40,22,86,36,0.00", roundingLine, "2dp rounding and unchanged long integers");

            // Temp files cleaned up.
            Assert.False(Directory.GetFiles(dir, "*.tmp-*").Any(), "no temp files left");
        }

        private static int FindRowEnd(string text, int start)
        {
            bool inQuotes = false;
            for (int i = start; i < text.Length - 1; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    if (inQuotes && i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes && c == '\r' && text[i + 1] == '\n')
                {
                    return i;
                }
            }
            return -1;
        }

        public static void AtomicFileTests()
        {
            string dir = TestEnv.NewDir("atomic");
            string nested = Path.Combine(dir, "a", "b", "file.txt");
            var atomic = new AtomicFile();
            string actual = atomic.Write(nested, s =>
            {
                byte[] data = Encoding.UTF8.GetBytes("hello");
                s.Write(data, 0, data.Length);
            });
            Assert.Equal(Path.GetFullPath(nested), actual);
            Assert.Equal("hello", File.ReadAllText(nested));
            Assert.Null(atomic.LastFallbackPath, "no fallback on first write");
            Assert.False(Directory.GetFiles(Path.GetDirectoryName(nested)!, "*.tmp-*").Any(), "temp cleaned");

            // Overwrite existing destination atomically.
            actual = atomic.Write(nested, s =>
            {
                byte[] data = Encoding.UTF8.GetBytes("replaced");
                s.Write(data, 0, data.Length);
            });
            Assert.Equal("replaced", File.ReadAllText(nested));
            Assert.Null(atomic.LastFallbackPath, "no fallback on overwrite");

            // Writer exception cleans up temp and leaves destination untouched.
            Assert.Throws<InvalidOperationException>(() => atomic.Write(nested, _ => throw new InvalidOperationException("boom")), "writer throws");
            Assert.Equal("replaced", File.ReadAllText(nested), "destination preserved");
            Assert.False(Directory.GetFiles(Path.GetDirectoryName(nested)!, "*.tmp-*").Any(), "temp cleaned after failure");

            // Locked destination falls back to timestamped sibling.
            string locked = Path.Combine(dir, "locked.csv");
            File.WriteAllText(locked, "original");
            using (var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var fallbackAtomic = new AtomicFile();
                string fallback = fallbackAtomic.Write(locked, s =>
                {
                    byte[] data = Encoding.UTF8.GetBytes("fallback-content");
                    s.Write(data, 0, data.Length);
                });
                Assert.True(fallback != Path.GetFullPath(locked), "fallback path differs");
                Assert.Equal(fallback, fallbackAtomic.LastFallbackPath, "LastFallbackPath set");
                Assert.Equal(Path.GetDirectoryName(locked), Path.GetDirectoryName(fallback), "fallback same dir");
                Assert.True(Path.GetFileName(fallback).StartsWith("locked.", StringComparison.Ordinal) && fallback.EndsWith(".csv", StringComparison.Ordinal), "timestamped sibling name: " + fallback);
                Assert.Equal("fallback-content", File.ReadAllText(fallback));
                Assert.False(Directory.GetFiles(dir, "*.tmp-*").Any(), "temp cleaned after fallback");

                // Production CSV path (allowFallback:false) must fail instead of publishing a sibling.
                int csvFilesBeforeStrict = Directory.GetFiles(dir, "*.csv").Length;
                var strictAtomic = new AtomicFile(allowFallback: false);
                Assert.Throws<IOException>(() => strictAtomic.Write(locked, s =>
                {
                    byte[] data = Encoding.UTF8.GetBytes("should-not-publish");
                    s.Write(data, 0, data.Length);
                }), "strict locked target throws without fallback");
                Assert.Null(strictAtomic.LastFallbackPath, "strict writer publishes no fallback");
                Assert.Equal(csvFilesBeforeStrict, Directory.GetFiles(dir, "*.csv").Length, "strict writer publishes no sibling");
                Assert.False(Directory.GetFiles(dir, "*.tmp-*").Any(), "temp cleaned after strict failure");
            }
            Assert.Equal("original", File.ReadAllText(locked), "strict and fallback left locked target unchanged");
        }

        // ------------------------------------------------------------------
        // XlsxWriter
        // ------------------------------------------------------------------

        public static void XlsxWriterTests()
        {
            string dir = TestEnv.NewDir("xlsx");
            string path = Path.Combine(dir, "test.xlsx");
            var sheets = new List<XlsxSheet>
            {
                new XlsxSheet
                {
                    Name = "Squad",
                    Columns = new List<XlsxColumn>
                    {
                        new XlsxColumn { Header = "UID", Key = "uid", Width = 10 },
                        new XlsxColumn { Header = "Name", Key = "name", Width = 24 },
                        new XlsxColumn { Header = "Rating", Key = "rating", NumberFormat = "0.00", Width = 12 },
                        new XlsxColumn { Header = "Pct", Key = "pct", NumberFormat = "0.0%", Width = 12 },
                        new XlsxColumn { Header = "Day", Key = "day", NumberFormat = "yyyy-mm-dd", Width = 12 },
                        new XlsxColumn { Header = "Odd", Key = "odd", NumberFormat = "weird-format", Width = 12 },
                        new XlsxColumn { Header = "Flag", Key = "flag", Width = 10 },
                        new XlsxColumn { Header = "Missing", Key = "missing", Width = 10 }
                    },
                    Rows = new List<IReadOnlyDictionary<string, object?>>
                    {
                        new Dictionary<string, object?>
                        {
                            ["uid"] = 1,
                            ["name"] = "=SUM(A1:A2)",
                            ["rating"] = 7.5,
                            ["pct"] = 0.25,
                            ["day"] = new DateTime(2027, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                            ["odd"] = 1.5,
                            ["flag"] = true
                        },
                        new Dictionary<string, object?>
                        {
                            ["uid"] = 2,
                            ["name"] = "  padded & <xml> \u0001 ",
                            ["rating"] = double.NaN,
                            ["pct"] = null,
                            ["day"] = "2027-10-02",
                            ["odd"] = null,
                            ["flag"] = false
                        }
                    }
                },
                new XlsxSheet
                {
                    Name = "Bad/Name:[*]?\\ and this name is way too long for excel",
                    Columns = new List<XlsxColumn>
                    {
                        new XlsxColumn { Header = "=notformula", Key = "x", Width = 0 }
                    },
                    Rows = new List<IReadOnlyDictionary<string, object?>>
                    {
                        new Dictionary<string, object?> { ["x"] = "=1+1" }
                    },
                    FreezeHeader = false,
                    AutoFilter = false
                },
                new XlsxSheet
                {
                    Name = "Squad",
                    Columns = new List<XlsxColumn> { new XlsxColumn { Header = "A", Key = "a" } },
                    Rows = Array.Empty<IReadOnlyDictionary<string, object?>>()
                },
                new XlsxSheet
                {
                    Name = "Metadata",
                    Columns = new List<XlsxColumn>
                    {
                        new XlsxColumn { Header = "Key", Key = "key", Width = 20 },
                        new XlsxColumn { Header = "Value", Key = "value", Width = 30 }
                    },
                    Rows = new List<IReadOnlyDictionary<string, object?>>
                    {
                        new Dictionary<string, object?> { ["key"] = "schema", ["value"] = 1 }
                    }
                }
            };

            var properties = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("title", "Test Workbook"),
                new KeyValuePair<string, string>("creator", "UnitTest")
            };
            XlsxWriter.Write(path, sheets, properties);
            Assert.True(File.Exists(path), "xlsx exists");
            Assert.Equal(Path.GetFullPath(path), path);

            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            var entryNames = archive.Entries.Select(e => e.FullName).ToList();
            foreach (var required in new[]
                     {
                         "[Content_Types].xml", "_rels/.rels", "docProps/core.xml", "docProps/app.xml",
                         "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/styles.xml",
                         "xl/worksheets/sheet1.xml", "xl/worksheets/sheet2.xml",
                         "xl/worksheets/sheet3.xml", "xl/worksheets/sheet4.xml"
                     })
            {
                Assert.True(entryNames.Contains(required), "zip entry " + required);
            }
            Assert.False(entryNames.Contains("xl/sharedStrings.xml"), "no sharedStrings (inline strings)");

            // All XML parts are well-formed.
            var parts = new Dictionary<string, XDocument>();
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith(".xml", StringComparison.Ordinal) &&
                    !entry.FullName.EndsWith(".rels", StringComparison.Ordinal)) continue;
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                var xdoc = XDocument.Load(reader);
                parts[entry.FullName] = xdoc;
            }
            Assert.Equal(entryNames.Count(e => e.EndsWith(".xml") || e.EndsWith(".rels")), parts.Count, "all xml parsed");

            XNamespace main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

            // Sheet names sanitized, unique, <= 31 chars.
            var sheetElements = parts["xl/workbook.xml"].Root!.Element(main + "sheets")!.Elements(main + "sheet").ToList();
            Assert.Equal(4, sheetElements.Count);
            List<string> names = sheetElements.Select(e => (string)e.Attribute("name")!).ToList();
            Assert.Equal("Squad", names[0]);
            Assert.Equal("Squad (2)", names[2]);
            Assert.Equal("Metadata", names[3]);
            Assert.True(names[1].Length <= 31, "sanitized sheet name length: " + names[1]);
            Assert.False(names[1].Any(c => "[]:*?/\\".IndexOf(c) >= 0), "no invalid sheet chars: " + names[1]);
            Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "unique sheet names");

            // Styles: header bold white on dark fill; number formats mapped; unknown -> General.
            string stylesXml = parts["xl/styles.xml"].Root!.ToString(SaveOptions.DisableFormatting);
            Assert.Contains("<b />", stylesXml, "bold header font");
            Assert.Contains("FFFFFFFF", stylesXml, "white header font color");
            Assert.Contains("FF1F3864", stylesXml, "dark header fill");
            Assert.Contains("formatCode=\"0.00\"", stylesXml);
            Assert.Contains("formatCode=\"0.0%\"", stylesXml);
            Assert.Contains("formatCode=\"yyyy-mm-dd\"", stylesXml);
            Assert.False(stylesXml.Contains("weird-format", StringComparison.Ordinal), "unknown format omitted -> General");

            // Sheet1 cells.
            var sheet1 = parts["xl/worksheets/sheet1.xml"];
            string s1Xml = sheet1.Root!.ToString(SaveOptions.DisableFormatting);
            Assert.Contains("inlineStr", s1Xml, "inline strings used");
            Assert.Contains("xml:space=\"preserve\"", s1Xml, "xml:space preserve");
            Assert.False(s1Xml.Contains("<f>", StringComparison.Ordinal) || s1Xml.Contains("<f ", StringComparison.Ordinal), "no formulas");
            Assert.Contains("=SUM(A1:A2)", s1Xml, "formula-like string stored as text");
            Assert.Contains("t=\"b\"", s1Xml, "boolean cell type");
            Assert.Contains("<v>7.5</v>", s1Xml, "numeric double");
            Assert.Contains("<v>1</v>", s1Xml, "numeric long / bool");
            Assert.Contains("padded &amp; &lt;xml&gt;", s1Xml, "XML escaping and illegal char stripped");
            Assert.False(s1Xml.Contains("\u0001", StringComparison.Ordinal), "control char stripped");

            var pane = sheet1.Descendants(main + "pane").FirstOrDefault();
            Assert.NotNull(pane, "freeze pane exists");
            Assert.Equal("1", (string?)pane!.Attribute("ySplit"));
            Assert.Equal("frozen", (string?)pane.Attribute("state"));
            Assert.Equal("A2", (string?)pane.Attribute("topLeftCell"));
            var autoFilter = sheet1.Descendants(main + "autoFilter").FirstOrDefault();
            Assert.NotNull(autoFilter, "autoFilter exists");
            Assert.Equal("A1:H3", (string?)autoFilter!.Attribute("ref"));
            var cols = sheet1.Descendants(main + "col").ToList();
            Assert.Equal(8, cols.Count);
            Assert.Equal("10", (string?)cols[0].Attribute("width"));
            Assert.Equal("24", (string?)cols[1].Attribute("width"));
            Assert.Equal("12", (string?)cols[3].Attribute("width"));

            // Row 1 header style = 1; data cells with format get style; unknown format gets no style.
            var rows = sheet1.Descendants(main + "row").ToList();
            Assert.Equal(3, rows.Count);
            var headerCell = rows[0].Elements(main + "c").First();
            Assert.Equal("1", (string?)headerCell.Attribute("s"));
            Assert.Equal("inlineStr", (string?)headerCell.Attribute("t"));
            var row2Cells = rows[1].Elements(main + "c").ToList();
            Assert.Equal("A2", (string?)row2Cells[0].Attribute("r"));
            Assert.Equal("B2", (string?)row2Cells[1].Attribute("r"));
            // C2 rating has style 2 (0.00); D2 pct style 3 (0.0%); E2 day style 4; F2 odd style 0 (omitted attr).
            Assert.NotNull(row2Cells.Single(c => (string?)c.Attribute("r") == "C2").Attribute("s"));
            Assert.NotNull(row2Cells.Single(c => (string?)c.Attribute("r") == "D2").Attribute("s"));
            Assert.NotNull(row2Cells.Single(c => (string?)c.Attribute("r") == "E2").Attribute("s"));
            Assert.Null(row2Cells.Single(c => (string?)c.Attribute("r") == "F2").Attribute("s"), "unknown format General style 0");
            Assert.Equal("b", (string?)row2Cells.Single(c => (string?)c.Attribute("r") == "G2").Attribute("t"));
            Assert.False(row2Cells.Any(c => (string?)c.Attribute("r") == "H2"), "null cell omitted");
            // Row 3: missing cells omitted; NaN omitted; string date has date style.
            var row3Cells = rows[2].Elements(main + "c").ToList();
            Assert.False(row3Cells.Any(c => (string?)c.Attribute("r") == "C3"), "NaN omitted");
            Assert.False(row3Cells.Any(c => (string?)c.Attribute("r") == "F3"), "null omitted");
            var g3 = row3Cells.Single(c => (string?)c.Attribute("r") == "G3");
            Assert.Equal("b", (string?)g3.Attribute("t"), "false boolean cell");
            Assert.Equal("0", g3.Element(main + "v")!.Value, "false boolean value");
            Assert.False(row3Cells.Any(c => (string?)c.Attribute("r") == "H3"), "missing key omitted");
            Assert.NotNull(row3Cells.Single(c => (string?)c.Attribute("r") == "E3").Attribute("s"), "date string carries date style");

            // Second sheet has no freeze/autofilter (flags false).
            var sheet2 = parts["xl/worksheets/sheet2.xml"];
            Assert.Null(sheet2.Descendants(main + "pane").FirstOrDefault(), "FreezeHeader=false honored");
            Assert.Null(sheet2.Descendants(main + "autoFilter").FirstOrDefault(), "AutoFilter=false honored");
            Assert.False(sheet2.Root!.ToString(SaveOptions.DisableFormatting).Contains("<f>", StringComparison.Ordinal), "no formula in second sheet");
            Assert.NotNull(parts["docProps/core.xml"].Descendants().FirstOrDefault(e => e.Name.LocalName == "title" && e.Value == "Test Workbook"), "core title property");
            Assert.NotNull(parts["docProps/core.xml"].Descendants().FirstOrDefault(e => e.Name.LocalName == "creator" && e.Value == "UnitTest"), "core creator property");

            // Stream overload leaves stream open and usable.
            using var memory = new MemoryStream();
            XlsxWriter.Write(memory, new List<XlsxSheet>
            {
                new XlsxSheet
                {
                    Name = "One",
                    Columns = new List<XlsxColumn> { new XlsxColumn { Header = "A", Key = "a" } },
                    Rows = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["a"] = "x" } }
                }
            });
            Assert.True(memory.CanSeek && memory.Length > 0, "stream left open");
            memory.Position = 0;
            using (var check = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: true))
                Assert.True(check.Entries.Count > 0, "stream zip valid");

            // MetadataSheet shape.
            var meta = XlsxWriter.MetadataSheet(new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("schema", "1"),
                new KeyValuePair<string, string>("kind", "squad")
            });
            Assert.Equal("Metadata", meta.Name);
            Assert.Equal(2, meta.Columns.Count);
            Assert.Equal("key", meta.Columns[0].Key);
            Assert.Equal("value", meta.Columns[1].Key);
            Assert.Equal(2, meta.Rows.Count);
            Assert.Equal("squad", ((Dictionary<string, object?>)meta.Rows[1]).GetValueOrDefault("value"));
        }

        // ------------------------------------------------------------------
        // ExportWriter (CSV-only production contract)
        // ------------------------------------------------------------------

        private static void AssertCsvOnlyExport(string root, string expectedFile, ExportResult result)
        {
            string fullRoot = Path.GetFullPath(root);
            string fullExpected = Path.GetFullPath(expectedFile);
            Assert.Equal(fullRoot, result.Directory, "result directory is the save root");
            Assert.Equal(fullExpected, result.CsvPath, "result CsvPath");
            Assert.Equal(1, result.Files.Count, "exactly one file");
            Assert.Equal(fullExpected, result.Files[0], "result file path");
            Assert.True(File.Exists(fullExpected), "CSV exists: " + fullExpected);
            Assert.Null(result.JsonPath, "no JSON output");
            Assert.Null(result.WorkbookPath, "no XLSX output");
            Assert.Null(result.GzipJsonlPath, "no gzip JSONL output");
            Assert.Equal(1, Directory.GetFiles(fullRoot).Length, "only one file in export directory");
            Assert.Equal(0, Directory.GetDirectories(fullRoot).Length, "no snapshot/subdirectories in export directory");
            Assert.False(Directory.GetFiles(fullRoot).Any(f =>
                f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)), "no legacy JSON/XLSX/gzip files");
            Assert.False(Directory.GetFiles(fullRoot).Any(f =>
                Path.GetFileName(f).Contains(".tmp-", StringComparison.Ordinal)), "no temp files left");
        }

        private static void AssertCsvOnlyCompetitionExport(
            string root, string expectedTeamFile, string expectedPlayerFile, ExportResult result,
            int expectedTeamRows, int expectedPlayerRows)
        {
            string fullRoot = Path.GetFullPath(root);
            string fullTeam = Path.GetFullPath(expectedTeamFile);
            string fullPlayer = Path.GetFullPath(expectedPlayerFile);
            Assert.Equal(fullRoot, result.Directory, "competition result directory is the save root");
            Assert.Equal(fullTeam, result.CsvPath, "competition result CsvPath is team CSV");
            Assert.Equal(2, result.Files.Count, "competition exports two files");
            Assert.Equal(fullTeam, result.Files[0], "team file first");
            Assert.Equal(fullPlayer, result.Files[1], "player file second");
            Assert.Equal(fullTeam, result.TableFiles["team"], "team table key");
            Assert.Equal(fullPlayer, result.TableFiles["player"], "player table key");
            Assert.Equal(expectedTeamRows, result.RowCounts["team"], "team output row count");
            Assert.Equal(expectedPlayerRows, result.RowCounts["player"], "player output row count");
            Assert.True(File.Exists(fullTeam), "team CSV exists: " + fullTeam);
            Assert.True(File.Exists(fullPlayer), "player CSV exists: " + fullPlayer);
            Assert.Null(result.JsonPath, "no JSON output");
            Assert.Null(result.WorkbookPath, "no XLSX output");
            Assert.Null(result.GzipJsonlPath, "no gzip JSONL output");
            Assert.Equal(2, Directory.GetFiles(fullRoot).Length, "only two CSVs in export directory");
            Assert.Equal(0, Directory.GetDirectories(fullRoot).Length, "no snapshot/subdirectories in export directory");
            Assert.False(Directory.GetFiles(fullRoot).Any(f =>
                f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)), "no legacy JSON/XLSX/gzip files");
            Assert.False(Directory.GetFiles(fullRoot).Any(f =>
                Path.GetFileName(f).Contains(".tmp-", StringComparison.Ordinal)), "no temp files left");
        }

        public static void SquadExportTests()
        {
            string root = TestEnv.NewDir("squad-root");
            var doc = Fixture.BaseDocument("squad", "snap-1");
            doc.CapturedUtc = "2026-12-15T20:45:00Z";
            doc.Partial = true;
            doc.PartialReasons.Add("visible rows only");
            doc.AfterMatchId = "match-7";

            var fields = new List<FieldDescriptor>
            {
                Fixture.Field("uid", "squad", "UID", column: "unique-id", factory: "TacticTeamSelectionTableFactory", path: "binding.Player.uid", tier: "ui_binding"),
                Fixture.Field("name", "squad", "Name", column: "name"),
                Fixture.Field("position", "squad", "Position", column: "position"),
                Fixture.Field("age", "squad", "Age", "0", column: "age"),
                Fixture.Field("pace", "attributes", "Pace", "0", column: "pace"),
                Fixture.Field("passing", "attributes", "Passing", "0", column: "passing"),
                Fixture.Field("wage", "contract", "Wage", "#,##0", column: "wage"),
                Fixture.Field("contract_expiry", "contract", "Expires", null, column: "contract-expiry"),
                Fixture.Field("xg", "performance", "xG", "0.00", column: "expected-goals"),
                Fixture.Field("rating", "performance", "Rating", "0.00", column: "average-rating")
            };
            doc.Fields = fields.ToDictionary(f => f.Key, f => f);
            var rows = new List<Dictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["uid"] = 10,
                    ["name"] = "Alice",
                    ["position"] = "FW",
                    ["age"] = 24,
                    ["pace"] = 15,
                    ["passing"] = 12,
                    ["wage"] = 50000,
                    ["contract_expiry"] = "2028-06-30",
                    ["xg"] = 0.45,
                    ["rating"] = 7.2,
                    ["captured_utc"] = "2026-12-15T20:45:00Z"
                },
                new Dictionary<string, object?>
                {
                    ["uid"] = 11,
                    ["name"] = "Bob",
                    ["position"] = "DF",
                    ["age"] = 29,
                    ["pace"] = null,
                    ["passing"] = 10,
                    ["wage"] = 30000,
                    ["xg"] = 0.02,
                    ["rating"] = 6.8
                }
            };
            doc.Tables.Add(new ExportTable
            {
                Name = "squad",
                CsvFile = "squad.csv",
                SheetName = "Squad",
                Fields = fields,
                Rows = rows
            });

            ExportResult result = ExportWriter.WriteToSaveRoot(doc, root);
            string expected = Path.Combine(root, "20261215_204500_squad.csv");
            AssertCsvOnlyExport(root, expected, result);
            Assert.Equal(Path.GetFullPath(expected), result.TableFiles["squad"], "table key squad");

            // CSV header uses field keys; missing values stay empty.
            string csvFirstLine = File.ReadLines(expected).First().TrimStart('\uFEFF');
            Assert.Equal("uid,name,position,age,pace,passing,wage,contract_expiry,xg,rating", csvFirstLine);
            string[] csvLines = File.ReadAllLines(expected);
            Assert.Equal(3, csvLines.Length, "header + two rows");
            Assert.Contains("10,Alice,FW,24,15,12,50000,2028-06-30,0.45,7.20", csvLines[1]);
            Assert.Contains("11,Bob,DF,29,,10,30000,,0.02,6.80", csvLines[2]);
        }

        public static void CompetitionExportTests()
        {
            string root = TestEnv.NewDir("comp-root");
            var doc = Fixture.BaseDocument("competition", "2027-10-01T2045Z");
            doc.CapturedUtc = "2026-12-15T20:45:00Z";
            doc.GameDate = "2027-10-01";
            doc.Extra["competition"] = "Premier League";
            doc.Extra["country"] = "England";
            doc.Extra["continent"] = "Europe";

            doc.Tables.Add(new ExportTable
            {
                Name = "table",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["team"] = "Alpha", ["position"] = 1, ["games_played"] = 10, ["games_won"] = 8,
                        ["games_drawn"] = 1, ["games_lost"] = 1, ["goals_for"] = 24, ["goals_against"] = 8,
                        ["goal_difference"] = 16, ["points"] = 25, ["form"] = "WWWDW"
                    },
                    new Dictionary<string, object?>
                    {
                        ["team"] = "Beta", ["position"] = 2, ["games_played"] = 10, ["games_won"] = 6,
                        ["games_drawn"] = 3, ["games_lost"] = 1, ["goals_for"] = 18, ["goals_against"] = 10,
                        ["goal_difference"] = 8, ["points"] = 21, ["form"] = "WDWWL"
                    }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "xg",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?> { ["team"] = "Alpha", ["position"] = 1, ["xg_position"] = 2, ["xg"] = 18.4, ["xga"] = 9.2, ["xgp"] = 1.5 },
                    new Dictionary<string, object?> { ["team"] = "Beta", ["position"] = 2, ["xg_position"] = 1, ["xg"] = 15.1, ["xga"] = 10.0, ["xgp"] = 0.8 }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "team_stats",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Average Possession", ["metric_id"] = "average_possession",
                        ["team"] = "Alpha", ["position"] = 1, ["value"] = 55.2,
                        ["context_metric_1"] = "passes_completed", ["context_value_1"] = 24742,
                        ["context_metric_2"] = "pass_completion_pct", ["context_value_2"] = "88%",
                        ["value_header"] = "Avg. Poss", ["context_header_1"] = "Pass C", ["context_header_2"] = "Pas %"
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Salary Per Annum", ["metric_id"] = "salary_per_annum",
                        ["team"] = "Alpha", ["position"] = 2, ["value"] = 50000,
                        ["context_metric_1"] = "spend", ["context_value_1"] = 1000,
                        ["context_metric_2"] = "finances", ["context_value_2"] = "Okay",
                        ["value_header"] = "Salary", ["context_header_1"] = "Spend", ["context_header_2"] = "Finances"
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Average Attendance", ["metric_id"] = "average_attendance",
                        ["team"] = "Beta", ["position"] = 1, ["value"] = "3349",
                        ["context_metric_1"] = "pct_of_cap", ["context_value_1"] = "54%",
                        ["context_metric_2"] = "stadium_sellouts", ["context_value_2"] = "0",
                        ["value_header"] = "Avg. Att.", ["context_header_1"] = "% of Cap", ["context_header_2"] = "Stadium Sellouts"
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Form", ["metric_id"] = "form", ["team"] = "Alpha",
                        ["value"] = null, ["context_metric_1"] = "home_form", ["context_value_1"] = null,
                        ["context_metric_2"] = "away_form", ["context_value_2"] = null
                    }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "player_stats",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Average Rating", ["metric_id"] = "average_rating",
                        ["player"] = "Alice", ["uid"] = 100, ["player_position"] = "ST (C)", ["team"] = "Alpha", ["nation"] = "England", ["position"] = 1,
                        ["statvalue"] = 7.5, ["context_metric_1"] = "player_of_the_match", ["context_value_1"] = 2,
                        ["context_metric_2"] = "appearances", ["context_value_2"] = 30
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Goals", ["metric_id"] = "goals",
                        ["player"] = "Alice", ["uid"] = 100, ["player_position"] = "ST (C)", ["team"] = "Alpha", ["nation"] = "England", ["position"] = 2,
                        ["statvalue"] = 12, ["context_metric_1"] = "appearances", ["context_value_1"] = 30,
                        ["context_metric_2"] = "mins_gl", ["context_value_2"] = 135.04
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Assists/90 Minutes", ["metric_id"] = "assists_90_minutes",
                        ["player"] = "Alice", ["uid"] = 100, ["player_position"] = "ST (C)", ["team"] = "Alpha", ["nation"] = "England", ["position"] = 3,
                        ["statvalue"] = "0.52", ["context_metric_1"] = "asts", ["context_value_1"] = "7",
                        ["context_metric_2"] = "pass_completion_pct", ["context_value_2"] = "84%"
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Penalties saved", ["metric_id"] = "penalties_saved",
                        ["player"] = "Bob", ["uid"] = 200, ["player_position"] = "GK", ["team"] = "Beta", ["nation"] = "Wales", ["position"] = 1,
                        ["statvalue"] = 3, ["context_metric_1"] = "penalties_faced", ["context_value_1"] = 4,
                        ["context_metric_2"] = "appearances", ["context_value_2"] = 39
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Penalties", ["metric_id"] = "penalties",
                        ["player"] = "", ["uid"] = "", ["team"] = "Alpha", ["nation"] = "", ["statvalue"] = "0"
                    }
                }
            });

            ExportResult result = ExportWriter.WriteToSaveRoot(doc, root, out ExportWriteTimings timings);
            string teamPath = Path.Combine(root, "20261215_204500_competition_Premier_League_England_team.csv");
            string playerPath = Path.Combine(root, "20261215_204500_competition_Premier_League_England_player.csv");
            AssertCsvOnlyCompetitionExport(root, teamPath, playerPath, result, 2, 2);
            Assert.Equal(4, timings.RowCount, "timings row count across team + player CSVs");
            Assert.Equal(187, timings.FieldCount, "85 team + 102 player columns");
            Assert.True(timings.Total >= TimeSpan.Zero && timings.Build >= TimeSpan.Zero &&
                        timings.PathResolve >= TimeSpan.Zero && timings.Write >= TimeSpan.Zero, "timings non-negative");

            string[] teamLines = File.ReadAllLines(teamPath);
            string[] teamHeader = teamLines[0].TrimStart('\uFEFF').Split(',');
            Assert.Equal(85, teamHeader.Length, "team wide header 85 columns");
            Assert.Equal("competition,country,continent,game_date,team,played,won,drawn,lost,goal_difference,points,xg,xga,xg_points,average_attendance",
                string.Join(",", teamHeader.Take(15)), "team core/header order");
            Assert.Equal("yellow_cards", teamHeader[teamHeader.Length - 1], "team last column");
            Assert.True(teamHeader.Contains("finances") && teamHeader.Contains("pass_completion_pct") && teamHeader.Contains("average_attendance_by_capacity_pct"), "team context aliases folded into canonical columns");
            Assert.False(teamHeader.Any(c => c == "table" || c == "rank" || c == "league_position" || c == "xg_rank" || c == "xg_position" ||
                c.StartsWith("context_") || c == "value_header" || c == "section_headers" || c == "form" || c == "home_form" || c == "away_form" || c == "metric"),
                "no legacy/rank/context/form columns in team header");
            Assert.Equal(3, teamLines.Length, "team header + two team rows");

            var teamRows = teamLines.Skip(1).Select(l => l.Split(',')).ToList();
            int TC(string name) => Array.IndexOf(teamHeader, name);
            var alpha = teamRows.Single(r => r[TC("team")] == "Alpha");
            Assert.Equal("Premier League", alpha[TC("competition")]);
            Assert.Equal("England", alpha[TC("country")]);
            Assert.Equal("Europe", alpha[TC("continent")]);
            Assert.Equal("2027-10-01", alpha[TC("game_date")]);
            Assert.Equal("10", alpha[TC("played")]);
            Assert.Equal("8", alpha[TC("won")]);
            Assert.Equal("1", alpha[TC("drawn")]);
            Assert.Equal("1", alpha[TC("lost")]);
            Assert.Equal("16", alpha[TC("goal_difference")]);
            Assert.Equal("25", alpha[TC("points")]);
            Assert.Equal("18.40", alpha[TC("xg")]);
            Assert.Equal("9.20", alpha[TC("xga")]);
            Assert.Equal("1.50", alpha[TC("xg_points")]);
            Assert.Equal("55.20", alpha[TC("average_possession")]);
            Assert.Equal("24742", alpha[TC("passes_completed")]);
            Assert.Equal("88%", alpha[TC("pass_completion_pct")]);
            Assert.Equal("50000", alpha[TC("salary_per_annum")]);
            Assert.Equal("1000", alpha[TC("net_transfer_spend")]);
            Assert.Equal("Okay", alpha[TC("finances")]);

            var beta = teamRows.Single(r => r[TC("team")] == "Beta");
            Assert.Equal("10", beta[TC("played")]);
            Assert.Equal("6", beta[TC("won")]);
            Assert.Equal("3", beta[TC("drawn")]);
            Assert.Equal("1", beta[TC("lost")]);
            Assert.Equal("8", beta[TC("goal_difference")]);
            Assert.Equal("21", beta[TC("points")]);
            Assert.Equal("15.10", beta[TC("xg")]);
            Assert.Equal("10.00", beta[TC("xga")]);
            Assert.Equal("0.80", beta[TC("xg_points")]);
            Assert.Equal("3349", beta[TC("average_attendance")]);
            Assert.Equal("54%", beta[TC("average_attendance_by_capacity_pct")]);
            Assert.Equal("0", beta[TC("stadium_sellouts")]);
            Assert.Equal("null", beta[TC("average_possession")], "missing team stat is literal null");
            Assert.Equal("null", alpha[TC("average_attendance")], "missing team stat is literal null");

            string[] playerLines = File.ReadAllLines(playerPath);
            string[] playerHeader = playerLines[0].TrimStart('\uFEFF').Split(',');
            Assert.Equal(102, playerHeader.Length, "player wide header 102 columns");
            Assert.Equal("competition,country,continent,game_date,player_uid,player_name,position,team,nation,appearances,assists",
                string.Join(",", playerHeader.Take(11)), "player core/header order with position after player_name");
            Assert.Equal("yellow_cards", playerHeader[playerHeader.Length - 1], "player last column");
            Assert.True(playerHeader.Contains("assists_per_90") && playerHeader.Contains("penalties_faced") && playerHeader.Contains("average_minutes_per_goal"), "player renamed/context-only columns present");
            Assert.False(playerHeader.Any(c => c == "table" || c == "metric" || c == "rank" || c == "player_nation" ||
                c.StartsWith("context_") || c == "value_header" || c == "section_headers" || c.EndsWith("_90_minutes", StringComparison.Ordinal)),
                "no legacy/rank/context columns in player header");
            Assert.Equal(3, playerLines.Length, "player header + two unique players (placeholder skipped)");

            var playerRows = playerLines.Skip(1).Select(l => l.Split(',')).ToList();
            int PC(string name) => Array.IndexOf(playerHeader, name);
            var alice = playerRows.Single(r => r[PC("player_uid")] == "100");
            Assert.Equal("Alice", alice[PC("player_name")]);
            Assert.Equal("ST (C)", alice[PC("position")], "playing position after player_name");
            Assert.Equal("Alpha", alice[PC("team")]);
            Assert.Equal("England", alice[PC("nation")]);
            Assert.Equal("7.50", alice[PC("average_rating")]);
            Assert.Equal("null", alice[PC("blocks")], "missing player stat is literal null");
            Assert.Equal("2", alice[PC("player_of_the_match")]);
            Assert.Equal("12", alice[PC("goals")]);
            Assert.Equal("30", alice[PC("appearances")]);
            Assert.Equal("135.04", alice[PC("average_minutes_per_goal")]);
            Assert.Equal("7", alice[PC("assists")]);
            Assert.Equal("0.52", alice[PC("assists_per_90")]);

            var bob = playerRows.Single(r => r[PC("player_uid")] == "200");
            Assert.Equal("Bob", bob[PC("player_name")]);
            Assert.Equal("GK", bob[PC("position")], "playing position after player_name");
            Assert.Equal("Beta", bob[PC("team")]);
            Assert.Equal("null", bob[PC("average_rating")], "missing player stat is literal null");
            Assert.Equal("Wales", bob[PC("nation")]);
            Assert.Equal("3", bob[PC("penalties_saved")]);
            Assert.Equal("4", bob[PC("penalties_faced")]);
            Assert.Equal("39", bob[PC("appearances")]);

            // Exact filename example: team + player CSVs share timestamp/base.
            string exampleRoot = TestEnv.NewDir("comp-example-root");
            var exampleDoc = Fixture.BaseDocument("competition", "ignored-snapshot-id");
            exampleDoc.CapturedUtc = "2026-12-15T16:37:06Z";
            exampleDoc.GameDate = "2027-10-01";
            exampleDoc.Extra["competition"] = "Enterprise South";
            exampleDoc.Extra["country"] = "England";
            exampleDoc.Tables.Add(new ExportTable
            {
                Name = "table",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?> { ["team"] = "Alpha", ["position"] = 1, ["games_played"] = 1, ["points"] = 3 }
                }
            });
            ExportResult exampleResult = ExportWriter.WriteToSaveRoot(exampleDoc, exampleRoot);
            string exampleTeam = Path.Combine(exampleRoot, "20261215_163706_competition_Enterprise_South_England_team.csv");
            string examplePlayer = Path.Combine(exampleRoot, "20261215_163706_competition_Enterprise_South_England_player.csv");
            AssertCsvOnlyCompetitionExport(exampleRoot, exampleTeam, examplePlayer, exampleResult, 1, 0);
            Assert.Equal(0, File.ReadAllLines(examplePlayer).Length - 1, "player CSV header-only when no player stats captured");
        }

        public static void PlayersExportTests()
        {
            // kind "players" -> <timestamp>_scouting.csv
            string playersRoot = TestEnv.NewDir("players-root");
            var playersDoc = Fixture.BaseDocument("players", "snap-players-1");
            playersDoc.CapturedUtc = "2026-12-15T20:45:00Z";
            playersDoc.Partial = true;
            playersDoc.PartialReasons.Add("visible rows only");
            playersDoc.Extra["filter"] = "division=Premier";
            playersDoc.Tables.Add(Fixture.PlayersTable(new[]
            {
                Fixture.Player(1, "Alice", "Alpha", "FW", 1.5, 7.2),
                Fixture.Player(2, "Bob", "Beta", "DF", 0.1, 6.8)
            }));

            ExportResult playersResult = ExportWriter.WriteToSaveRoot(playersDoc, playersRoot);
            string playersExpected = Path.Combine(playersRoot, "20261215_204500_scouting.csv");
            AssertCsvOnlyExport(playersRoot, playersExpected, playersResult);
            Assert.Equal(Path.GetFullPath(playersExpected), playersResult.TableFiles["scouting"], "table key scouting");
            string[] playersLines = File.ReadAllLines(playersExpected);
            Assert.Equal("uid,name,club,position,xg,rating", playersLines[0].TrimStart('\uFEFF'));
            Assert.Equal(3, playersLines.Length, "header + two rows");
            Assert.Contains("1,Alice,Alpha,FW,1.50,7.20", playersLines[1]);
            Assert.Contains("2,Bob,Beta,DF,0.10,6.80", playersLines[2]);

            // kind "players_snapshot" is accepted and writes the same scouting CSV contract.
            string snapshotRoot = TestEnv.NewDir("players-snapshot-root");
            var snapshotDoc = Fixture.BaseDocument("players_snapshot", "snap-players-2");
            snapshotDoc.CapturedUtc = "2026-12-15T21:00:05Z";
            snapshotDoc.Partial = true;
            snapshotDoc.PartialReasons.Add("visible rows only");
            snapshotDoc.Tables.Add(Fixture.PlayersTable(new[]
            {
                Fixture.Player(3, "Cara", "Gamma", "MF", 0.3, 7.5)
            }));

            ExportResult snapshotResult = ExportWriter.WriteToSaveRoot(snapshotDoc, snapshotRoot);
            string snapshotExpected = Path.Combine(snapshotRoot, "20261215_210005_scouting.csv");
            AssertCsvOnlyExport(snapshotRoot, snapshotExpected, snapshotResult);
            Assert.Equal(Path.GetFullPath(snapshotExpected), snapshotResult.TableFiles["scouting"], "table key scouting for players_snapshot");
            string[] snapshotLines = File.ReadAllLines(snapshotExpected);
            Assert.Equal("uid,name,club,position,xg,rating", snapshotLines[0].TrimStart('\uFEFF'), "players_snapshot header");
            Assert.Equal(2, snapshotLines.Length, "header + one row");
            Assert.Contains("3,Cara,Gamma,MF,0.30,7.50", snapshotLines[1]);
        }

        public static void ExportRejectionTests()
        {
            string root = TestEnv.NewDir("reject-root");

            var badSchema = Fixture.BaseDocument("squad", "s");
            badSchema.Schema = 2;
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(badSchema, root), "schema 2 write rejected");

            var badSchema0 = Fixture.BaseDocument("squad", "s");
            badSchema0.Schema = 0;
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(badSchema0, root), "schema 0 write rejected");

            // Match capture/export is explicitly unsupported.
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(Fixture.BaseDocument("match", "s"), root), "match export rejected");
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(Fixture.BaseDocument("MATCH", "s"), root), "MATCH export rejected case-insensitively");

            var unknownKind = Fixture.BaseDocument("mystery", "s");
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(unknownKind, root), "unknown kind rejected");
            var emptyKind = Fixture.BaseDocument("squad", "s");
            emptyKind.Kind = "";
            Assert.Throws<NotSupportedException>(() => ExportWriter.WriteToSaveRoot(emptyKind, root), "empty kind rejected");

            Assert.Equal(0, Directory.GetFiles(root).Length, "no files written for rejected exports");
            Assert.Equal(0, Directory.GetDirectories(root).Length, "no directories created for rejected exports");

            // Kind matching is case-insensitive for all supported kinds.
            var upperSquad = Fixture.BaseDocument("SQUAD", "snap-upper");
            upperSquad.CapturedUtc = "2026-12-15T22:00:01Z";
            upperSquad.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", 0.5, 7.0) }, "squad"));
            string squadRoot = TestEnv.NewDir("reject-squad");
            ExportResult squadResult = ExportWriter.WriteToSaveRoot(upperSquad, squadRoot);
            AssertCsvOnlyExport(squadRoot, Path.Combine(squadRoot, "20261215_220001_squad.csv"), squadResult);

            var mixedCompetition = Fixture.BaseDocument("Competition", "snap-upper");
            mixedCompetition.CapturedUtc = "2026-12-15T22:00:02Z";
            mixedCompetition.Tables.Add(new ExportTable
            {
                Name = "table",
                Fields = new List<FieldDescriptor> { Fixture.Field("team"), Fixture.Field("position") },
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?> { ["team"] = "Alpha", ["position"] = 1 }
                }
            });
            string compRoot = TestEnv.NewDir("reject-comp");
            ExportResult compResult = ExportWriter.WriteToSaveRoot(mixedCompetition, compRoot);
            AssertCsvOnlyCompetitionExport(compRoot,
                Path.Combine(compRoot, "20261215_220002_competition_unknown_unknown_team.csv"),
                Path.Combine(compRoot, "20261215_220002_competition_unknown_unknown_player.csv"), compResult, 1, 0);

            var upperPlayers = Fixture.BaseDocument("PLAYERS", "snap-upper");
            upperPlayers.CapturedUtc = "2026-12-15T22:00:03Z";
            upperPlayers.Tables.Add(Fixture.PlayersTable(Array.Empty<Dictionary<string, object?>>()));
            string playersRoot = TestEnv.NewDir("reject-players");
            ExportResult playersResult = ExportWriter.WriteToSaveRoot(upperPlayers, playersRoot);
            AssertCsvOnlyExport(playersRoot, Path.Combine(playersRoot, "20261215_220003_scouting.csv"), playersResult);

            var mixedSnapshot = Fixture.BaseDocument("Players_Snapshot", "snap-upper");
            mixedSnapshot.CapturedUtc = "2026-12-15T22:00:04Z";
            mixedSnapshot.Tables.Add(Fixture.PlayersTable(Array.Empty<Dictionary<string, object?>>()));
            string snapshotRoot = TestEnv.NewDir("reject-snapshot");
            ExportResult snapshotResult = ExportWriter.WriteToSaveRoot(mixedSnapshot, snapshotRoot);
            AssertCsvOnlyExport(snapshotRoot, Path.Combine(snapshotRoot, "20261215_220004_scouting.csv"), snapshotResult);
        }

        // ------------------------------------------------------------------
        // StoragePaths
        // ------------------------------------------------------------------

        public static void StoragePathsTests()
        {
            string? priorEnv = Environment.GetEnvironmentVariable("DATADERBY_EXPORTER_DIR");
            try
            {
                Environment.SetEnvironmentVariable("DATADERBY_EXPORTER_DIR", null);

                string defaultRoot = StoragePaths.DefaultRoot();
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                Assert.True(defaultRoot.EndsWith(Path.Combine("Sports Interactive", "Football Manager 27", "dataderby"), StringComparison.Ordinal), "default root suffix: " + defaultRoot);
                Assert.False(defaultRoot.EndsWith("fm-analyst", StringComparison.Ordinal), "default root is not legacy fm-analyst");
                if (!string.IsNullOrEmpty(docs))
                    Assert.Equal(Path.Combine(docs, "Sports Interactive", "Football Manager 27", "dataderby"), defaultRoot);

                string defaultRuntime = StoragePaths.DefaultRuntimeRoot();
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                Assert.True(defaultRuntime.EndsWith("dataderby-exporter", StringComparison.Ordinal), "runtime root suffix: " + defaultRuntime);
                if (!string.IsNullOrEmpty(local))
                    Assert.Equal(Path.Combine(local, "dataderby-exporter"), defaultRuntime);

                Environment.SetEnvironmentVariable("DATADERBY_EXPORTER_DIR", @"C:\runtime-override");
                Assert.Equal(@"C:\runtime-override", StoragePaths.DefaultRuntimeRoot(), "DATADERBY_EXPORTER_DIR override");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DATADERBY_EXPORTER_DIR", priorEnv);
            }

            Assert.Equal(Path.Combine("C:\\root", "my-save"),
                StoragePaths.SaveRoot("C:\\root", "my-save"));
            Assert.Equal(Path.Combine("C:\\root", StoragePaths.Sanitize("bad:name")),
                StoragePaths.SaveRoot("C:\\root", "bad:name"));
            Assert.False(StoragePaths.SaveRoot("C:\\root", "my-save").Contains(Path.Combine("saves", "my-save"), StringComparison.Ordinal),
                "SaveRoot does not insert a saves directory");

            Assert.Equal("Premier_League_2027", StoragePaths.Sanitize("Premier League/2027"));
            Assert.Equal("a_b", StoragePaths.Sanitize("a<>:\"/\\|?*b").Replace("_b", "_b"));
            Assert.Equal("a_b", StoragePaths.Sanitize("a///b"));
            Assert.Equal("a_b", StoragePaths.Sanitize("a   b"));
            Assert.Equal("abc", StoragePaths.Sanitize("  ..abc..  "));
            Assert.False(StoragePaths.Sanitize("CON").Equals("CON", StringComparison.OrdinalIgnoreCase), "reserved name prefixed");
            Assert.True(StoragePaths.Sanitize("CON").StartsWith("_", StringComparison.Ordinal), "reserved name starts underscore");
            Assert.True(StoragePaths.Sanitize("NUL.txt").StartsWith("_", StringComparison.Ordinal), "reserved name with extension");
            string longName = StoragePaths.Sanitize(new string('x', 200));
            Assert.True(longName.Length <= 64 && longName.Length > 0, "long name <= 64: " + longName.Length);
            string emptyHash = StoragePaths.Sanitize("///??");
            Assert.True(emptyHash.Length > 0 && emptyHash.StartsWith("x_", StringComparison.Ordinal), "fallback hash prefix: " + emptyHash);
            Assert.Equal(emptyHash, StoragePaths.Sanitize("///??"), "fallback deterministic");
            Assert.NotEqual(StoragePaths.Sanitize(""), StoragePaths.Sanitize("other"), "fallback differs for other input");
        }

        // ------------------------------------------------------------------
        // SnapshotComparer
        // ------------------------------------------------------------------

        public static void CompareTests()
        {
            var from = Fixture.BaseDocument("players_snapshot", "s1");
            from.Tables.Add(Fixture.PlayersTable(new[]
            {
                Fixture.Player(1, "Alice", "Alpha", "FW", 1.0, 7.0),
                Fixture.Player(2, "Bob", "Alpha", "MF", 2.0, 6.5),
                Fixture.Player(3, "Cara", "Beta", "DF", 0.5, 7.1),
                Fixture.Player(4, "Dan", "Beta", "GK", 0.0, 6.0)
            }));
            var to = Fixture.BaseDocument("players_snapshot", "s2");
            var p1 = Fixture.Player(1, "Alice", "Alpha", "FW", 2.5, 7.0);
            var p2 = Fixture.Player(2, "Bob", "Gamma", "MF", 1.0, 6.5);
            p2["captured_utc"] = "2027-01-01T00:00:00Z";
            p2["source_factory"] = "TacticTeamSelectionTableFactory";
            var p4 = Fixture.Player(4, "Dan", "Beta", "GK", 0.0, 6.0);
            p4["captured_utc"] = "changed";
            var p5 = Fixture.Player(5, "Eve", "Alpha", "DF", 1.0, 7.2);
            to.Tables.Add(Fixture.PlayersTable(new[] { p1, p2, p4, p5 }));

            var options = new CompareOptions { Metric = "xg", TopN = 10 };
            CompareResult result = SnapshotComparer.Compare(from, to, options);

            Assert.Equal("s1", result.FromSnapshotId);
            Assert.Equal("s2", result.ToSnapshotId);
            Assert.Equal(4, result.FromCount);
            Assert.Equal(4, result.ToCount);
            Assert.Equal(1, result.AddedCount);
            Assert.Equal(1, result.RemovedCount);
            Assert.Equal(2, result.ChangedCount);
            Assert.Equal(1, result.UnchangedCount);
            Assert.Equal("xg", result.Metric);
            Assert.True(result.Fields.Contains("xg") && result.Fields.Contains("club") && result.Fields.Contains("name"), "fields union");
            Assert.False(result.Fields.Contains("captured_utc"), "ignored fields excluded");
            Assert.False(result.Fields.Contains("source_factory"), "ignored source_factory excluded");
            Assert.False(result.Fields.Contains("uid"), "key field excluded");

            Assert.Equal(1, result.Added.Count);
            Assert.Equal(5L, result.Added[0]["uid"]);
            Assert.Equal("Eve", result.Added[0]["name"]);
            Assert.Equal("Alpha", result.Added[0]["club"]);
            Assert.Equal("DF", result.Added[0]["position"]);

            Assert.Equal(1, result.Removed.Count);
            Assert.Equal(3L, result.Removed[0]["uid"]);
            Assert.Equal("Cara", result.Removed[0]["name"]);
            Assert.Equal("Beta", result.Removed[0]["club"]);
            Assert.Equal("DF", result.Removed[0]["position"]);

            Assert.Equal(2, result.Changes.Count);
            var change1 = result.Changes.Single(c => Convert.ToInt64(c["uid"]) == 1);
            Assert.Equal("Alice", change1["name"]);
            Assert.Equal("Alpha", change1["club"]);
            Assert.Equal("FW", change1["position"]);
            Assert.Equal(1, change1["changed_count"]);
            Assert.Equal("xg", change1["changed_fields"]);
            Assert.Equal(1.5d, change1["max_abs_delta"]);
            var change2 = result.Changes.Single(c => Convert.ToInt64(c["uid"]) == 2);
            Assert.Equal("Bob", change2["name"]);
            Assert.Equal("Gamma", change2["club"], "identity prefers to snapshot");
            Assert.Equal("MF", change2["position"]);
            Assert.Equal(2, change2["changed_count"]);
            string cf2 = (string)change2["changed_fields"]!;
            Assert.True(cf2.Contains("club") && cf2.Contains("xg"), "changed fields club+xg: " + cf2);
            Assert.Equal(1.0d, change2["max_abs_delta"]);

            Assert.Equal(2, result.TopMovers.Count);
            Assert.Equal(1L, result.TopMovers[0]["uid"]);
            Assert.Equal("Alice", result.TopMovers[0]["name"]);
            Assert.Equal("Alpha", result.TopMovers[0]["club"]);
            Assert.Equal("FW", result.TopMovers[0]["position"]);
            Assert.Equal(1.0d, result.TopMovers[0]["value_from"]);
            Assert.Equal(2.5d, result.TopMovers[0]["value_to"]);
            Assert.Equal(1.5d, result.TopMovers[0]["delta"]);
            Assert.Equal(2L, result.TopMovers[1]["uid"]);
            Assert.Equal(-1.0d, result.TopMovers[1]["delta"]);
            Assert.Equal("Gamma", result.TopMovers[1]["club"]);

            // ByClub: Alpha has Alice(changed), Eve(added); Bob moved to Gamma.
            var alpha = result.ByClub.Single(r => (string)r["club"]! == "Alpha");
            Assert.Equal(2, alpha["total"]);
            Assert.Equal(1, alpha["added"]);
            Assert.Equal(0, alpha["removed"]);
            Assert.Equal(1, alpha["changed"]);
            Assert.Equal(0, alpha["unchanged"]);
            Assert.Equal(1.5d, alpha["metric_delta_sum"]);
            var beta = result.ByClub.Single(r => (string)r["club"]! == "Beta");
            Assert.Equal(2, beta["total"]); // Cara removed, Dan unchanged
            Assert.Equal(0, beta["added"]);
            Assert.Equal(1, beta["removed"]);
            Assert.Equal(0, beta["changed"]);
            Assert.Equal(1, beta["unchanged"]);
            Assert.Equal(0.0d, beta["metric_delta_sum"]);
            var gamma = result.ByClub.Single(r => (string)r["club"]! == "Gamma");
            Assert.Equal(1, gamma["total"]);
            Assert.Equal(1, gamma["changed"]);
            Assert.Equal(-1.0d, gamma["metric_delta_sum"]);

            var df = result.ByPosition.Single(r => (string)r["position"]! == "DF");
            Assert.Equal(2, df["total"]); // Cara removed + Eve added
            Assert.Equal(1, df["added"]);
            Assert.Equal(1, df["removed"]);
            Assert.Equal(0, df["changed"]);
            Assert.Equal(0.0d, df["metric_delta_sum"]);
            var fw = result.ByPosition.Single(r => (string)r["position"]! == "FW");
            Assert.Equal(1, fw["changed"]);
            Assert.Equal(1.5d, fw["metric_delta_sum"]);

            // Fallback metric: first changed numeric field (xg comes before rating).
            var noMetric = new CompareOptions { TopN = 1 };
            CompareResult r2 = SnapshotComparer.Compare(from, to, noMetric);
            Assert.Equal("xg", r2.Metric);
            Assert.Equal(1, r2.TopMovers.Count, "TopN=1 cap");
            Assert.Equal(1L, r2.TopMovers[0]["uid"]);

            // Missing requested metric falls back to first numeric changed field.
            CompareResult r3 = SnapshotComparer.Compare(from, to, new CompareOptions { Metric = "nonexistent" });
            Assert.Equal("xg", r3.Metric);

            // Non-numeric requested metric present: no numeric TopMovers and null delta sums.
            CompareResult r4 = SnapshotComparer.Compare(from, to, new CompareOptions { Metric = "name" });
            Assert.Equal("name", r4.Metric);
            Assert.Equal(0, r4.TopMovers.Count);
            Assert.True(r4.ByClub.All(r => r["metric_delta_sum"] == null), "no numeric metric -> null delta sums");
        }

        public static void CompareEdgeAndReportTests()
        {
            // Zero and one player snapshots; added/removed counts.
            var empty = Fixture.BaseDocument("players_snapshot", "empty");
            empty.Tables.Add(Fixture.PlayersTable(Array.Empty<Dictionary<string, object?>>()));
            var one = Fixture.BaseDocument("players_snapshot", "one");
            one.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(7, "Solo", "Club", "ST", 0.5, 7.0) }));

            CompareResult addOne = SnapshotComparer.Compare(empty, one);
            Assert.Equal(0, addOne.FromCount);
            Assert.Equal(1, addOne.ToCount);
            Assert.Equal(1, addOne.AddedCount);
            Assert.Equal(0, addOne.RemovedCount);
            Assert.Equal(0, addOne.ChangedCount);
            Assert.Equal("", addOne.Metric);
            Assert.Equal(0, addOne.TopMovers.Count);
            Assert.Equal(1, addOne.ByClub.Single()["added"]);
            Assert.Equal(1, addOne.ByClub.Single()["total"]);
            Assert.Null(addOne.ByClub.Single()["metric_delta_sum"], "no metric -> null sum");

            CompareResult removeOne = SnapshotComparer.Compare(one, empty);
            Assert.Equal(1, removeOne.RemovedCount);
            Assert.Equal(0, removeOne.AddedCount);
            Assert.Equal("Solo", removeOne.Removed[0]["name"]);

            CompareResult same = SnapshotComparer.Compare(empty, empty);
            Assert.Equal(0, same.FromCount + same.ToCount + same.AddedCount + same.RemovedCount + same.ChangedCount + same.UnchangedCount);

            // Tolerance: 5e-10 unchanged, 2e-9 changed.
            var tinyFrom = Fixture.BaseDocument("players_snapshot", "tf");
            tinyFrom.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", 1.0, 7.0) }));
            var tinyTo = Fixture.BaseDocument("players_snapshot", "tt");
            tinyTo.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", 1.0 + 5e-10, 7.0) }));
            CompareResult tolSame = SnapshotComparer.Compare(tinyFrom, tinyTo);
            Assert.Equal(1, tolSame.UnchangedCount);
            Assert.Equal(0, tolSame.ChangedCount);
            Assert.Equal("", tolSame.Metric);
            var tinyTo2 = Fixture.BaseDocument("players_snapshot", "tt2");
            tinyTo2.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", 1.0 + 2e-9, 7.0) }));
            CompareResult tolChanged = SnapshotComparer.Compare(tinyFrom, tinyTo2);
            Assert.Equal(1, tolChanged.ChangedCount);
            Assert.Equal("xg", tolChanged.Metric);
            double tinyDelta = (double)tolChanged.TopMovers[0]["delta"]!;
            Assert.True(Math.Abs(tinyDelta - 2e-9) < 1e-12, "tiny delta: " + tinyDelta);

            // Missing vs zero must differ (not coerced).
            var nullFrom = Fixture.BaseDocument("players_snapshot", "nf");
            nullFrom.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", null, 7.0) }));
            var zeroTo = Fixture.BaseDocument("players_snapshot", "zt");
            zeroTo.Tables.Add(Fixture.PlayersTable(new[] { Fixture.Player(1, "A", "C", "FW", 0.0, 7.0) }));
            CompareResult nullVsZero = SnapshotComparer.Compare(nullFrom, zeroTo);
            Assert.Equal(1, nullVsZero.ChangedCount);
            Assert.Equal("xg", nullVsZero.Changes[0]["changed_fields"]);
            Assert.Equal("", nullVsZero.Metric, "null->0 has no numeric delta; no numeric changed field");

            // IgnoreFields is case-insensitive even if caller supplies a case-sensitive set.
            var caseFrom = Fixture.BaseDocument("players_snapshot", "cf");
            var caseRowA = Fixture.Player(1, "A", "C", "FW", 1.0, 7.0);
            caseRowA["CAPTURED_UTC"] = "x";
            caseRowA["Build"] = "b1";
            caseFrom.Tables.Add(Fixture.PlayersTable(new[] { caseRowA }));
            var caseTo = Fixture.BaseDocument("players_snapshot", "ct");
            var caseRowB = Fixture.Player(1, "A", "C", "FW", 1.0, 7.0);
            caseRowB["CAPTURED_UTC"] = "y";
            caseRowB["Build"] = "b2";
            caseTo.Tables.Add(Fixture.PlayersTable(new[] { caseRowB }));
            var customIgnore = new CompareOptions { IgnoreFields = new HashSet<string> { "captured_utc", "BUILD" } };
            CompareResult ignored = SnapshotComparer.Compare(caseFrom, caseTo, customIgnore);
            Assert.Equal(0, ignored.ChangedCount);
            Assert.Equal(1, ignored.UnchangedCount);

            // Key field fallback: custom KeyField and uid fallback.
            var keyFrom = Fixture.BaseDocument("players_snapshot", "kf");
            var keyTableFrom = Fixture.PlayersTable(new[]
            {
                new Dictionary<string, object?> { ["player_uid"] = 42, ["name"] = "Keyed", ["club"] = "C", ["position"] = "FW", ["xg"] = 1.0, ["rating"] = 7.0 }
            });
            keyFrom.Tables.Add(keyTableFrom);
            var keyTo = Fixture.BaseDocument("players_snapshot", "kt");
            var keyTableTo = Fixture.PlayersTable(new[]
            {
                new Dictionary<string, object?> { ["player_uid"] = 42, ["name"] = "Keyed", ["club"] = "C", ["position"] = "FW", ["xg"] = 2.0, ["rating"] = 7.0 }
            });
            keyTo.Tables.Add(keyTableTo);
            CompareResult byKey = SnapshotComparer.Compare(keyFrom, keyTo, new CompareOptions { KeyField = "player_uid" });
            Assert.Equal(1, byKey.ChangedCount);
            Assert.Equal(42L, byKey.Changes[0]["uid"], "uid falls back to key field value");
            Assert.Equal(1, byKey.TopMovers.Count);

            // WriteReport writes valid workbook and JSON.
            string outDir = TestEnv.NewDir("compare-report");
            CompareResult report = SnapshotComparer.WriteReport(empty, one, outDir, new CompareOptions { Metric = "xg" }, "custom_compare");
            string xlsxPath = Path.Combine(outDir, "custom_compare.xlsx");
            string jsonPath = Path.Combine(outDir, "custom_compare.json");
            Assert.True(File.Exists(xlsxPath), "compare xlsx exists");
            Assert.True(File.Exists(jsonPath), "compare json exists");
            Assert.Equal(1, report.AddedCount);

            var wb = XlsxTests.ReadWorkbook(xlsxPath);
            Assert.Equal("Summary,Changes,Top Movers,By Club,By Position,Metadata", string.Join(",", wb.SheetNames), "report sheets");
            Assert.Equal("Key,Value", string.Join(",", wb.Headers(wb.GetSheet("Summary"))));
            Assert.Equal("uid,name,club,position,changed_count,changed_fields,max_abs_delta", string.Join(",", wb.Headers(wb.GetSheet("Changes"))));
            Assert.Equal("uid,name,club,position,value_from,value_to,delta", string.Join(",", wb.Headers(wb.GetSheet("Top Movers"))));
            Assert.Equal("club,total,added,removed,changed,unchanged,metric_delta_sum", string.Join(",", wb.Headers(wb.GetSheet("By Club"))));
            Assert.Equal("position,total,added,removed,changed,unchanged,metric_delta_sum", string.Join(",", wb.Headers(wb.GetSheet("By Position"))));
            Assert.Equal("Key,Value", string.Join(",", wb.Headers(wb.GetSheet("Metadata"))));
            var summaryRows = wb.Rows(wb.GetSheet("Summary")).ToDictionary(r => r[0], r => r.Length > 1 ? r[1] : "");
            Assert.Equal("1", summaryRows["addedCount"]);
            Assert.Equal("0", summaryRows["removedCount"]);
            Assert.Equal("one", summaryRows["toSnapshotId"]);
            using (var parsed = JsonDocument.Parse(File.ReadAllText(jsonPath)))
            {
                Assert.Equal(1, parsed.RootElement.GetProperty("addedCount").GetInt32());
                Assert.Equal("empty", parsed.RootElement.GetProperty("fromSnapshotId").GetString());
                Assert.Equal("one", parsed.RootElement.GetProperty("toSnapshotId").GetString());
                Assert.Equal("fromSnapshotId", parsed.RootElement.EnumerateObject().First().Name, "CompareResult camelCase property order");
            }

            // Default prefix players_compare.
            string outDir2 = TestEnv.NewDir("compare-report-default");
            SnapshotComparer.WriteReport(empty, one, outDir2);
            Assert.True(File.Exists(Path.Combine(outDir2, "players_compare.xlsx")));
            Assert.True(File.Exists(Path.Combine(outDir2, "players_compare.json")));

            // CompareReportWriter wrapper works.
            string outDir3 = TestEnv.NewDir("compare-report-wrapper");
            CompareResult wrapped = CompareReportWriter.WriteReport(one, empty, outDir3);
            Assert.Equal(1, wrapped.RemovedCount);
            Assert.True(File.Exists(Path.Combine(outDir3, "players_compare.xlsx")));

            // Compare of zero-row documents writes report without failure.
            string outDir4 = TestEnv.NewDir("compare-report-empty");
            CompareResult bothEmpty = SnapshotComparer.WriteReport(empty, empty, outDir4);
            Assert.Equal(0, bothEmpty.FromCount);
            Assert.True(File.Exists(Path.Combine(outDir4, "players_compare.xlsx")));
        }

        public static void CompetitionLabelsTests()
        {
            string root = TestEnv.NewDir("comp-labels");
            var doc = Fixture.BaseDocument("competition", "combined-labels");
            doc.CapturedUtc = "2026-12-15T23:10:00Z";
            doc.GameDate = "2027-10-01";
            doc.Extra["competition"] = "Premier League";
            doc.Extra["country"] = "England";
            doc.Extra["continent"] = "Europe";
            doc.Extra["metric_label"] = "Legacy Wrong Metric";
            doc.Extra["contextLabels"] = new Dictionary<string, object?>
            {
                ["context_1"] = "Wrong C1",
                ["context_2"] = "Wrong C2"
            };

            doc.Tables.Add(new ExportTable
            {
                Name = "table",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["team"] = "Alpha", ["position"] = 1, ["games_played"] = 10,
                        ["games_won"] = 8, ["games_drawn"] = 1, ["games_lost"] = 1,
                        ["goals_for"] = 24, ["goals_against"] = 8, ["goal_difference"] = 16,
                        ["points"] = 25, ["form"] = "WWWDW"
                    }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "xg",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["team"] = "Alpha", ["position"] = 3, ["xg_position"] = 1,
                        ["xg"] = 18.4, ["xga"] = 9.2, ["xgp"] = 1.5
                    }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "team_stats",
                Rows = new List<Dictionary<string, object?>>
                {
                    // metric_id/context_metric_* omitted: labels/headers derive canonical columns.
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Salary Per Annum", ["value_header"] = "Salary",
                        ["context_header_1"] = "Spend", ["context_header_2"] = "Finances",
                        ["context_metric_1"] = "spend", ["context_metric_2"] = "finances",
                        ["team"] = "Alpha", ["position"] = 1, ["value"] = 50000,
                        ["context_value_1"] = 1000, ["context_value_2"] = "Okay", ["league_position"] = 2
                    },
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Average Possession", ["value_header"] = "Avg. Poss",
                        ["context_header_1"] = "Pass C", ["context_header_2"] = "Pas %",
                        ["team"] = "Beta", ["position"] = 2, ["value"] = 55.2,
                        ["context_value_1"] = 75, ["context_value_2"] = 88, ["league_position"] = 1
                    }
                }
            });
            doc.Tables.Add(new ExportTable
            {
                Name = "player_stats",
                Rows = new List<Dictionary<string, object?>>
                {
                    new Dictionary<string, object?>
                    {
                        ["metric_label"] = "Average Rating", ["value_header"] = "Av R",
                        ["context_header_1"] = "PoM", ["context_header_2"] = "Apps",
                        ["player"] = "Alice", ["uid"] = 100, ["player_position"] = "AM (RLC)", ["team"] = "Alpha", ["nation"] = "England",
                        ["position"] = 1, ["statvalue"] = 7.5, ["context_value_1"] = 2, ["context_value_2"] = 30
                    }
                }
            });

            ExportResult result = ExportWriter.WriteToSaveRoot(doc, root, out ExportWriteTimings timings);
            string teamPath = Path.Combine(root, "20261215_231000_competition_Premier_League_England_team.csv");
            string playerPath = Path.Combine(root, "20261215_231000_competition_Premier_League_England_player.csv");
            AssertCsvOnlyCompetitionExport(root, teamPath, playerPath, result, 2, 1);
            Assert.Equal(3, timings.RowCount, "timing row count across both files");
            Assert.Equal(187, timings.FieldCount, "85 team + 102 player columns");

            string[] teamLines = File.ReadAllLines(teamPath);
            string[] teamHeader = teamLines[0].TrimStart('\uFEFF').Split(',');
            int TC(string name) => Array.IndexOf(teamHeader, name);
            var teamRows = teamLines.Skip(1).Select(l => l.Split(',')).ToList();
            var alpha = teamRows.Single(r => r[TC("team")] == "Alpha");
            Assert.Equal("10", alpha[TC("played")], "league games_played alias");
            Assert.Equal("8", alpha[TC("won")], "league games_won alias");
            Assert.Equal("16", alpha[TC("goal_difference")]);
            Assert.Equal("25", alpha[TC("points")]);
            Assert.Equal("18.40", alpha[TC("xg")], "xg rounded 2dp");
            Assert.Equal("9.20", alpha[TC("xga")]);
            Assert.Equal("1.50", alpha[TC("xg_points")], "xgp -> xg_points");
            Assert.Equal("50000", alpha[TC("salary_per_annum")], "metric label fallback -> salary_per_annum");
            Assert.Equal("1000", alpha[TC("net_transfer_spend")], "spend context -> net_transfer_spend");
            Assert.Equal("Okay", alpha[TC("finances")], "context-only finances column");
            Assert.Equal("null", alpha[TC("average_possession")], "missing team stat stays null and doc-level legacy metric_label is not applied");

            var beta = teamRows.Single(r => r[TC("team")] == "Beta");
            Assert.Equal("55.20", beta[TC("average_possession")], "metric label fallback -> average_possession");
            Assert.Equal("75", beta[TC("passes_completed")], "Pass C header -> passes_completed");
            Assert.Equal("88", beta[TC("pass_completion_pct")], "Pas % header -> pass_completion_pct");

            string[] playerLines = File.ReadAllLines(playerPath);
            string[] playerHeader = playerLines[0].TrimStart('\uFEFF').Split(',');
            int PC(string name) => Array.IndexOf(playerHeader, name);
            var player = playerLines[1].Split(',');
            Assert.Equal("Alice", player[PC("player_name")]);
            Assert.Equal("AM (RLC)", player[PC("position")], "player position follows player_name");
            Assert.Equal("100", player[PC("player_uid")]);
            Assert.Equal("Alpha", player[PC("team")]);
            Assert.Equal("England", player[PC("nation")]);
            Assert.Equal("7.50", player[PC("average_rating")], "player metric label fallback");
            Assert.Equal("2", player[PC("player_of_the_match")], "PoM header -> player_of_the_match");
            Assert.Equal("30", player[PC("appearances")], "Apps header -> appearances");

            // Direct DerbyCsvWriter timing overload writes the same two wide CSVs.
            string root2 = TestEnv.NewDir("comp-labels-direct");
            ExportResult direct = DerbyCsvWriter.Write(doc, root2, out ExportWriteTimings directTimings);
            Assert.Equal(3, directTimings.RowCount, "direct timing row count");
            Assert.Equal(2, direct.Files.Count, "direct competition produces two files");
            string directTeam = Path.Combine(root2, "20261215_231000_competition_Premier_League_England_team.csv");
            string directPlayer = Path.Combine(root2, "20261215_231000_competition_Premier_League_England_player.csv");
            Assert.Equal(Path.GetFullPath(directTeam), direct.Files[0], "direct team path");
            Assert.Equal(Path.GetFullPath(directPlayer), direct.Files[1], "direct player path");
            Assert.Equal(File.ReadAllText(teamPath, Encoding.UTF8), File.ReadAllText(directTeam, Encoding.UTF8), "direct and routed team bytes identical");
            Assert.Equal(File.ReadAllText(playerPath, Encoding.UTF8), File.ReadAllText(directPlayer, Encoding.UTF8), "direct and routed player bytes identical");
        }
    }

    // Lightweight XLSX reader used by tests (reads inlineStr/numeric/bool cells).
    internal sealed class TestWorkbook
    {
        public List<string> SheetNames { get; } = new List<string>();
        public Dictionary<string, XDocument> Sheets { get; } = new Dictionary<string, XDocument>(StringComparer.OrdinalIgnoreCase);
        private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        public XDocument GetSheet(string name)
        {
            if (!Sheets.TryGetValue(name, out var doc))
                throw new Exception($"Sheet '{name}' not found. Have: {string.Join(",", SheetNames)}");
            return doc;
        }

        public List<string> Headers(XDocument sheet)
        {
            var rows = sheet.Root!.Element(Main + "sheetData")!.Elements(Main + "row").ToList();
            if (rows.Count == 0) return new List<string>();
            return ReadRow(rows[0]).ToList();
        }

        public int DataRowCount(XDocument sheet)
        {
            return Math.Max(0, sheet.Root!.Element(Main + "sheetData")!.Elements(Main + "row").Count() - 1);
        }

        public List<string[]> Rows(XDocument sheet)
        {
            var result = new List<string[]>();
            var rows = sheet.Root!.Element(Main + "sheetData")!.Elements(Main + "row").ToList();
            for (int i = 1; i < rows.Count; i++) result.Add(ReadRow(rows[i]));
            return result;
        }

        private string[] ReadRow(XElement row)
        {
            var cells = row.Elements(Main + "c").ToList();
            int maxCol = 0;
            var values = new Dictionary<int, string>();
            foreach (var cell in cells)
            {
                string cellRef = (string?)cell.Attribute("r") ?? "A1";
                int col = ColumnIndex(cellRef);
                if (col > maxCol) maxCol = col;
                string? type = (string?)cell.Attribute("t");
                string value;
                if (type == "inlineStr")
                {
                    value = cell.Element(Main + "is")?.Element(Main + "t")?.Value ?? "";
                }
                else if (type == "b")
                {
                    value = cell.Element(Main + "v")?.Value == "1" ? "True" : "False";
                }
                else
                {
                    value = cell.Element(Main + "v")?.Value ?? "";
                }
                values[col] = value;
            }
            var list = new List<string>();
            for (int i = 0; i <= maxCol; i++)
                list.Add(values.TryGetValue(i, out var v) ? v : "");
            return list.ToArray();
        }

        private static int ColumnIndex(string cellRef)
        {
            int col = 0;
            foreach (char c in cellRef)
            {
                if (c >= 'A' && c <= 'Z') col = col * 26 + (c - 'A' + 1);
                else break;
            }
            return col - 1;
        }
    }

    internal static class XlsxTests
    {
        private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        public static TestWorkbook ReadWorkbook(string path)
        {
            var wb = new TestWorkbook();
            using var file = File.OpenRead(path);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var parts = new Dictionary<string, XDocument>();
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith(".xml", StringComparison.Ordinal) &&
                    !entry.FullName.EndsWith(".rels", StringComparison.Ordinal)) continue;
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                parts[entry.FullName] = XDocument.Load(reader);
            }
            var workbook = parts["xl/workbook.xml"];
            var sheets = workbook.Root!.Element(Main + "sheets")!.Elements(Main + "sheet").ToList();
            for (int i = 0; i < sheets.Count; i++)
            {
                string name = (string)sheets[i].Attribute("name")!;
                wb.SheetNames.Add(name);
                wb.Sheets[name] = parts[$"xl/worksheets/sheet{i + 1}.xml"];
            }
            return wb;
        }
    }
}
