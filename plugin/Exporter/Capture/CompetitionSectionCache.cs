using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter.Capture
{
    internal sealed class CompetitionCachedField
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string Column { get; set; } = "";
        public string Factory { get; set; } = "";
        public string Path { get; set; } = "";
        public string Tier { get; set; } = "ui_binding";
        public string Group { get; set; } = "competition";
    }

    internal sealed class CompetitionCachedSection
    {
        public string SectionKey { get; set; } = "";
        public string TableName { get; set; } = "";
        public string CsvFile { get; set; } = "";
        public string SheetName { get; set; } = "";
        public string SectionLabel { get; set; } = "";
        public string MetricLabel { get; set; } = "";
        public string MetricId { get; set; } = "";
        public string MetricSource { get; set; } = "unavailable";
        public List<string> HeaderLabels { get; set; } = new List<string>();
        public string HeaderSource { get; set; } = "unavailable";
        public List<Dictionary<string, object?>> HeaderLayout { get; set; } = new List<Dictionary<string, object?>>();
        public string BindingStatHeader { get; set; } = "";
        public string BindingContextHeader1 { get; set; } = "";
        public string BindingContextHeader2 { get; set; } = "";
        public string ValueHeader { get; set; } = "";
        public string ContextHeader1 { get; set; } = "";
        public string ContextHeader2 { get; set; } = "";
        public string ContextMetric1 { get; set; } = "";
        public string ContextMetric2 { get; set; } = "";
        public string SectionHeaders { get; set; } = "";
        public Dictionary<string, string> ContextLabels { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, string> FieldLabels { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public string PanelId { get; set; } = "";
        public string ListPath { get; set; } = "";
        public string CapturedUtc { get; set; } = "";
        public List<CompetitionCachedField> Fields { get; set; } = new List<CompetitionCachedField>();
        public List<Dictionary<string, object?>> Rows { get; set; } = new List<Dictionary<string, object?>>();
    }

    internal sealed class CompetitionCacheFile
    {
        public int Schema { get; set; } = 1;
        public string SaveKey { get; set; } = "";
        public string GameDate { get; set; } = "";
        public string Competition { get; set; } = "";
        public string Country { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
        public List<CompetitionCachedSection> Sections { get; set; } = new List<CompetitionCachedSection>();
    }

    internal sealed class CompetitionCacheMergeResult
    {
        public List<CompetitionCachedSection> Sections { get; set; } = new List<CompetitionCachedSection>();
        public List<string> CurrentKeys { get; set; } = new List<string>();
        public List<string> CachedKeysIncluded { get; set; } = new List<string>();
        public List<string> MissingCoreKeys { get; set; } = new List<string>();
        public List<string> MergedKeys { get; set; } = new List<string>();
        public int CachedSectionsLoaded { get; set; }
        public bool Persisted { get; set; }
        public string CachePath { get; set; } = "";
        public string Error { get; set; } = "";
        public string KeyHash { get; set; } = "";
    }

    /// <summary>
    /// Fail-open persistent cache of captured competition sections, keyed by exact
    /// saveKey + gameDate + competition + country. Runtime root only (never export tree).
    /// Corrupt, oversized, inaccessible or mismatched cache files are ignored and
    /// never fail an export.
    /// </summary>
    internal static class CompetitionSectionCache
    {
        public const int SchemaVersion = 1;
        private const int MaxSections = 512;
        private const int MaxRowsPerSection = 5000;
        private const int MaxTotalRows = 60000;
        private const long MaxFileBytes = 48L * 1024L * 1024L;

        private static readonly string[] CoreTables = { "table", "xg", "team_stats", "player_stats" };
        private static readonly string[] TransientRowMetadata = { "competition", "country", "continent", "game_date" };

        public static CompetitionCacheMergeResult MergeAndSave(
            string saveKey, string gameDate, string competition, string country,
            IReadOnlyList<CompetitionCachedSection> currentSections, bool replaceCache = false)
        {
            var result = new CompetitionCacheMergeResult();
            saveKey = (saveKey ?? "").Trim();
            gameDate = (gameDate ?? "").Trim();
            competition = (competition ?? "").Trim();
            country = (country ?? "").Trim();

            var currentList = new List<CompetitionCachedSection>();
            if (currentSections != null)
            {
                foreach (var s in currentSections)
                {
                    if (s == null) continue;
                    var clone = CloneSection(s);
                    clone.TableName = NormalizeTableName(clone.TableName);
                    string computedKey = BuildSectionKey(clone.TableName, clone.MetricLabel, clone.MetricId);
                    if (string.IsNullOrWhiteSpace(computedKey))
                    {
                        // Unlabeled stat sections still emit as current rows, but are never
                        // merged/persisted under a colliding `:default` cache key.
                        clone.SectionKey = "";
                    }
                    else
                    {
                        clone.SectionKey = computedKey;
                    }
                    currentList.Add(clone);
                    if (!string.IsNullOrWhiteSpace(clone.SectionKey) && !result.CurrentKeys.Contains(clone.SectionKey))
                        result.CurrentKeys.Add(clone.SectionKey);
                }
            }

            // Refuse to use a broad/incomplete key; still return current sections fail-open.
            string keyError;
            if (IsInvalidCacheKey(saveKey, gameDate, competition, country, out keyError))
            {
                result.Error = keyError;
                result.Sections = SortSections(currentList);
                result.MissingCoreKeys = ComputeMissingCore(result.Sections);
                result.MergedKeys = KeysOf(result.Sections);
                return result;
            }

            string keyHash = KeyHash(saveKey, gameDate, competition, country);
            result.KeyHash = keyHash;
            string cacheDir = CacheDirectory();
            string path = "";
            try
            {
                path = Path.Combine(cacheDir, keyHash + ".json");
                result.CachePath = path;
            }
            catch (Exception ex)
            {
                result.Error = "cache path: " + ex.GetType().Name + ": " + ex.Message;
                result.Sections = SortSections(currentList);
                result.MissingCoreKeys = ComputeMissingCore(result.Sections);
                result.MergedKeys = KeysOf(result.Sections);
                return result;
            }

            var cached = new List<CompetitionCachedSection>();
            string loadError = "";
            if (!replaceCache)
            {
                try
                {
                    cached = LoadCached(path, saveKey, gameDate, competition, country, out loadError);
                }
                catch (Exception ex)
                {
                    loadError = ex.GetType().Name + ": " + ex.Message;
                    cached = new List<CompetitionCachedSection>();
                }
            }
            if (!string.IsNullOrEmpty(loadError))
            {
                result.Error = loadError;
                PlainLog.Warn("cache", "competition section cache load ignored (fail-open): " + loadError);
            }
            result.CachedSectionsLoaded = cached.Count;

            var currentByKey = new Dictionary<string, CompetitionCachedSection>(StringComparer.OrdinalIgnoreCase);
            var uncacheableCurrent = new List<CompetitionCachedSection>();
            foreach (var s in currentList)
            {
                string key = BuildSectionKey(s.TableName, s.MetricLabel, s.MetricId);
                s.SectionKey = key;
                if (string.IsNullOrWhiteSpace(key))
                {
                    uncacheableCurrent.Add(s);
                    continue;
                }
                if (!currentByKey.ContainsKey(key)) currentByKey[key] = s;
            }

            var mergedByKey = new Dictionary<string, CompetitionCachedSection>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in currentByKey) mergedByKey[kv.Key] = kv.Value;

            int cachedAddedRows = 0;
            foreach (var cachedSection in cached)
            {
                if (cachedSection == null) continue;
                cachedSection.TableName = NormalizeTableName(cachedSection.TableName);
                string key = BuildSectionKey(cachedSection.TableName, cachedSection.MetricLabel, cachedSection.MetricId);
                if (string.IsNullOrWhiteSpace(key)) continue; // never merge unlabeled/corrupt cache entries
                cachedSection.SectionKey = key;
                if (mergedByKey.TryGetValue(key, out var existing))
                {
                    int added = MergeRows(existing, cachedSection);
                    if (added > 0 && !result.CachedKeysIncluded.Contains(key))
                        result.CachedKeysIncluded.Add(key);
                    cachedAddedRows += added;
                }
                else
                {
                    var clone = CloneSection(cachedSection);
                    mergedByKey[key] = clone;
                    if (!result.CachedKeysIncluded.Contains(key))
                        result.CachedKeysIncluded.Add(key);
                    cachedAddedRows += clone.Rows.Count;
                }
            }

            var merged = new List<CompetitionCachedSection>(mergedByKey.Values);
            merged.AddRange(uncacheableCurrent);
            merged = SortSections(merged);
            result.Sections = merged;
            result.MergedKeys = KeysOf(merged);
            result.MissingCoreKeys = ComputeMissingCore(merged);

            bool persisted;
            string saveError;
            try
            {
                var persistable = new List<CompetitionCachedSection>();
                foreach (var s in merged)
                    if (s != null && IsCacheableSection(s)) persistable.Add(s);
                persisted = SaveCached(path, saveKey, gameDate, competition, country, persistable, out saveError);
            }
            catch (Exception ex)
            {
                persisted = false;
                saveError = ex.GetType().Name + ": " + ex.Message;
            }
            result.Persisted = persisted;
            if (!string.IsNullOrEmpty(saveError))
            {
                result.Error = string.IsNullOrEmpty(result.Error) ? saveError : result.Error + "; " + saveError;
                PlainLog.Warn("cache", "competition section cache save ignored (fail-open): " + saveError);
            }
            PlainLog.Info("cache", "competition sections merged current=" + currentList.Count.ToString(CultureInfo.InvariantCulture) +
                " cachedLoaded=" + result.CachedSectionsLoaded.ToString(CultureInfo.InvariantCulture) +
                " cachedIncluded=" + result.CachedKeysIncluded.Count.ToString(CultureInfo.InvariantCulture) +
                " merged=" + merged.Count.ToString(CultureInfo.InvariantCulture) +
                " persisted=" + (persisted ? "true" : "false") +
                " missingCore=[" + string.Join(",", result.MissingCoreKeys) + "]");
            return result;
        }

        public static string CacheDirectory()
        {
            string root = ExporterSettings.DataDirectory;
            if (string.IsNullOrWhiteSpace(root)) root = StoragePaths.DefaultRuntimeRoot();
            return Path.Combine(Path.GetFullPath(root), "competition-cache");
        }

        public static string BuildSectionKey(string tableName, string metricLabel, string metricId)
        {
            string table = NormalizeTableName(tableName);
            if (table == "table") return "table";
            if (table == "xg") return "xg";
            if (table != "team_stats" && table != "player_stats") return "";
            string source = !string.IsNullOrWhiteSpace(metricLabel) ? metricLabel : metricId;
            string normalized = MetricKey(source);
            if (string.IsNullOrWhiteSpace(normalized)) return "";
            return table + ":" + normalized;
        }

        private static bool IsCacheableSection(CompetitionCachedSection section)
        {
            if (section == null) return false;
            return !string.IsNullOrWhiteSpace(BuildSectionKey(section.TableName, section.MetricLabel, section.MetricId));
        }

        private static bool IsInvalidCacheKey(string saveKey, string gameDate, string competition, string country, out string error)
        {
            error = "";
            if (string.IsNullOrWhiteSpace(saveKey) || string.Equals(saveKey, "default", StringComparison.OrdinalIgnoreCase))
                error = "cache key incomplete: stable save identity unavailable";
            else if (string.IsNullOrWhiteSpace(gameDate) || string.Equals(gameDate, "utc-fallback", StringComparison.OrdinalIgnoreCase))
                error = "cache key incomplete: in-game date unavailable";
            else if (string.IsNullOrWhiteSpace(competition))
                error = "cache key incomplete: competition name unavailable";
            else if (string.IsNullOrWhiteSpace(country))
                error = "cache key incomplete: competition country unavailable";
            return error.Length > 0;
        }

        private static string MetricKey(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim().ToLowerInvariant();
            var sb = new StringBuilder(s.Length + 4);
            bool lastUnderscore = false;
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch)) { sb.Append(ch); lastUnderscore = false; }
                else if (ch == '%')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
                    sb.Append("pct");
                    lastUnderscore = false;
                }
                else if (!lastUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastUnderscore = true;
                }
            }
            return sb.ToString().Trim('_');
        }

        public static string NormalizeTableName(string raw)
        {
            string n = (raw ?? "").Trim().ToLowerInvariant();
            switch (n)
            {
                case "table": case "league_table": case "league table": case "leaguetable":
                case "league": case "standings": return "table";
                case "xg": case "xg_table": case "xg table": case "xgtable": return "xg";
                case "team_stats": case "team stats": case "teamstats": return "team_stats";
                case "player_stats": case "player stats": case "playerstats": return "player_stats";
                default: return n;
            }
        }

        private static int TableOrder(string tableName)
        {
            switch (NormalizeTableName(tableName))
            {
                case "table": return 0;
                case "xg": return 1;
                case "team_stats": return 2;
                case "player_stats": return 3;
                default: return 4;
            }
        }

        private static List<CompetitionCachedSection> SortSections(List<CompetitionCachedSection> sections)
        {
            var copy = new List<CompetitionCachedSection>();
            if (sections != null)
                foreach (var s in sections) if (s != null) copy.Add(s);
            copy.Sort((a, b) =>
            {
                int c = TableOrder(a.TableName).CompareTo(TableOrder(b.TableName));
                if (c != 0) return c;
                c = string.Compare(a.MetricLabel ?? "", b.MetricLabel ?? "", StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.SectionKey ?? "", b.SectionKey ?? "", StringComparison.OrdinalIgnoreCase);
            });
            return copy;
        }

        private static List<string> KeysOf(List<CompetitionCachedSection> sections)
        {
            var keys = new List<string>();
            if (sections == null) return keys;
            foreach (var s in sections)
            {
                if (s == null || string.IsNullOrEmpty(s.SectionKey)) continue;
                if (!keys.Contains(s.SectionKey)) keys.Add(s.SectionKey);
            }
            return keys;
        }

        private static List<string> ComputeMissingCore(List<CompetitionCachedSection> sections)
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (sections != null)
                foreach (var s in sections)
                    if (s != null && !string.IsNullOrWhiteSpace(s.TableName))
                        present.Add(NormalizeTableName(s.TableName));
            var missing = new List<string>();
            foreach (var t in CoreTables)
                if (!present.Contains(t)) missing.Add(t);
            return missing;
        }

        private static string KeyHash(string saveKey, string gameDate, string competition, string country)
        {
            string material = saveKey.Trim().ToLowerInvariant() + "\u001f" +
                              gameDate.Trim().ToLowerInvariant() + "\u001f" +
                              competition.Trim().ToLowerInvariant() + "\u001f" +
                              country.Trim().ToLowerInvariant();
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(material));
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static CompetitionCachedSection CloneSection(CompetitionCachedSection s)
        {
            var c = new CompetitionCachedSection
            {
                SectionKey = s.SectionKey ?? "",
                TableName = s.TableName ?? "",
                CsvFile = s.CsvFile ?? "",
                SheetName = s.SheetName ?? "",
                SectionLabel = s.SectionLabel ?? "",
                MetricLabel = s.MetricLabel ?? "",
                MetricId = s.MetricId ?? "",
                MetricSource = s.MetricSource ?? "unavailable",
                HeaderLabels = new List<string>(s.HeaderLabels ?? new List<string>()),
                HeaderSource = s.HeaderSource ?? "unavailable",
                HeaderLayout = new List<Dictionary<string, object?>>(),
                BindingStatHeader = s.BindingStatHeader ?? "",
                BindingContextHeader1 = s.BindingContextHeader1 ?? "",
                BindingContextHeader2 = s.BindingContextHeader2 ?? "",
                ValueHeader = s.ValueHeader ?? "",
                ContextHeader1 = s.ContextHeader1 ?? "",
                ContextHeader2 = s.ContextHeader2 ?? "",
                ContextMetric1 = s.ContextMetric1 ?? "",
                ContextMetric2 = s.ContextMetric2 ?? "",
                SectionHeaders = s.SectionHeaders ?? "",
                ContextLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                PanelId = s.PanelId ?? "",
                ListPath = s.ListPath ?? "",
                CapturedUtc = s.CapturedUtc ?? "",
                Fields = new List<CompetitionCachedField>(),
                Rows = new List<Dictionary<string, object?>>()
            };
            if (s.HeaderLayout != null)
                foreach (var d in s.HeaderLayout)
                    if (d != null) c.HeaderLayout.Add(new Dictionary<string, object?>(d, StringComparer.Ordinal));
            if (s.ContextLabels != null)
                foreach (var kv in s.ContextLabels) c.ContextLabels[kv.Key] = kv.Value ?? "";
            if (s.FieldLabels != null)
                foreach (var kv in s.FieldLabels) c.FieldLabels[kv.Key] = kv.Value ?? "";
            if (s.Fields != null)
            {
                foreach (var f in s.Fields)
                {
                    if (f == null) continue;
                    c.Fields.Add(new CompetitionCachedField
                    {
                        Key = f.Key ?? "",
                        Label = f.Label ?? "",
                        Column = f.Column ?? "",
                        Factory = f.Factory ?? "",
                        Path = f.Path ?? "",
                        Tier = f.Tier ?? "ui_binding",
                        Group = f.Group ?? "competition"
                    });
                }
            }
            if (s.Rows != null)
            {
                foreach (var row in s.Rows)
                {
                    if (row == null) continue;
                    c.Rows.Add(CloneRow(row));
                }
            }
            return c;
        }

        private static Dictionary<string, object?> CloneRow(Dictionary<string, object?> row)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in row)
            {
                if (kv.Key == null) continue;
                bool transient = false;
                foreach (var t in TransientRowMetadata)
                    if (string.Equals(kv.Key, t, StringComparison.OrdinalIgnoreCase)) { transient = true; break; }
                if (transient) continue;
                copy[kv.Key] = kv.Value;
            }
            return copy;
        }

        private static int MergeRows(CompetitionCachedSection target, CompetitionCachedSection source)
        {
            if (target == null || source == null) return 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in target.Rows ?? new List<Dictionary<string, object?>>())
            {
                if (row == null) continue;
                seen.Add(RowIdentityKey(target, row));
            }
            int added = 0;
            foreach (var row in source.Rows ?? new List<Dictionary<string, object?>>())
            {
                if (row == null) continue;
                string key = RowIdentityKey(source, row);
                if (!seen.Add(key)) continue;
                target.Rows.Add(CloneRow(row));
                added++;
            }
            return added;
        }

        private static string RowIdentityKey(CompetitionCachedSection section, Dictionary<string, object?> row)
        {
            string sectionKey = section?.SectionKey ?? "";
            string uid = GetRowString(row, "uid");
            if (string.IsNullOrEmpty(uid)) uid = GetRowString(row, "player_uid");
            string team = GetRowString(row, "team");
            string player = GetRowString(row, "player");
            if (string.IsNullOrEmpty(player)) player = GetRowString(row, "player_name");
            string rank = GetRowString(row, "position");
            if (string.IsNullOrEmpty(rank)) rank = GetRowString(row, "rank");
            bool playerTable = NormalizeTableName(section?.TableName) == "player_stats";
            string identity;
            if (!string.IsNullOrEmpty(uid)) identity = "uid:" + uid;
            else if (playerTable)
            {
                if (!string.IsNullOrEmpty(player)) identity = "player:" + player + "|team:" + team + "|rank:" + rank;
                else if (!string.IsNullOrEmpty(team)) identity = "team:" + team + "|rank:" + rank;
                else if (!string.IsNullOrEmpty(rank)) identity = "rank:" + rank;
                else identity = "";
            }
            else if (!string.IsNullOrEmpty(team)) identity = "team:" + team;
            else if (!string.IsNullOrEmpty(player)) identity = "player:" + player;
            else if (!string.IsNullOrEmpty(rank)) identity = "rank:" + rank;
            else identity = "";
            if (identity.Length == 0)
            {
                var sb = new StringBuilder();
                var keys = new List<string>(row.Keys);
                keys.Sort(StringComparer.Ordinal);
                foreach (var k in keys)
                    sb.Append(k).Append('=').Append(Convert.ToString(row[k] ?? "", CultureInfo.InvariantCulture)).Append('\u001f');
                identity = "row:" + sb.ToString();
            }
            return sectionKey + "\u001f" + identity;
        }

        private static string GetRowString(Dictionary<string, object?> row, string key)
        {
            if (row == null || string.IsNullOrEmpty(key)) return "";
            object? value = null;
            bool found = row.TryGetValue(key, out value);
            if (!found)
            {
                foreach (var kv in row)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        value = kv.Value;
                        found = true;
                        break;
                    }
                }
            }
            if (!found || value == null) return "";
            string s = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
            if (s.Equals("null", StringComparison.OrdinalIgnoreCase)) return "";
            return s;
        }

        private static List<CompetitionCachedSection> LoadCached(
            string path, string saveKey, string gameDate, string competition, string country, out string error)
        {
            error = "";
            var result = new List<CompetitionCachedSection>();
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return result;
                var fi = new FileInfo(path);
                if (fi.Length <= 0) return result;
                if (fi.Length > MaxFileBytes)
                {
                    error = "cache file exceeds size bound (" + fi.Length.ToString(CultureInfo.InvariantCulture) + " bytes)";
                    return result;
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return result;
                CompetitionCacheFile file = JsonUtil.Deserialize<CompetitionCacheFile>(json);
                if (file == null) return result;
                if (file.Schema != SchemaVersion)
                {
                    error = "unsupported cache schema " + file.Schema.ToString(CultureInfo.InvariantCulture);
                    return result;
                }
                if (!SameKey(file.SaveKey, saveKey) || !SameKey(file.GameDate, gameDate) ||
                    !SameKey(file.Competition, competition) || !SameKey(file.Country, country))
                {
                    error = "cache key mismatch";
                    return result;
                }
                int totalRows = 0;
                foreach (var s in file.Sections ?? new List<CompetitionCachedSection>())
                {
                    if (s == null) continue;
                    if (result.Count >= MaxSections) break;
                    var clone = CloneSection(s);
                    clone.TableName = NormalizeTableName(clone.TableName);
                    string computedKey = BuildSectionKey(clone.TableName, clone.MetricLabel, clone.MetricId);
                    if (string.IsNullOrWhiteSpace(computedKey)) continue;
                    if (string.IsNullOrWhiteSpace(clone.SectionKey)) clone.SectionKey = computedKey;
                    else if (!string.Equals(clone.SectionKey, computedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        error = "cache section key mismatch";
                        continue;
                    }
                    if (clone.Rows.Count > MaxRowsPerSection)
                        clone.Rows.RemoveRange(MaxRowsPerSection, clone.Rows.Count - MaxRowsPerSection);
                    int remaining = MaxTotalRows - totalRows;
                    if (remaining <= 0) break;
                    if (clone.Rows.Count > remaining)
                        clone.Rows.RemoveRange(remaining, clone.Rows.Count - remaining);
                    totalRows += clone.Rows.Count;
                    result.Add(clone);
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                result.Clear();
            }
            return result;
        }

        private static bool SameKey(string a, string b)
        {
            return string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool SaveCached(
            string path, string saveKey, string gameDate, string competition, string country,
            List<CompetitionCachedSection> sections, out string error)
        {
            error = "";
            try
            {
                var file = new CompetitionCacheFile
                {
                    Schema = SchemaVersion,
                    SaveKey = saveKey,
                    GameDate = gameDate,
                    Competition = competition,
                    Country = country,
                    UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Sections = new List<CompetitionCachedSection>()
                };
                int totalRows = 0;
                foreach (var s in SortSections(sections))
                {
                    if (file.Sections.Count >= MaxSections) break;
                    if (!IsCacheableSection(s)) continue;
                    var clone = CloneSection(s);
                    clone.TableName = NormalizeTableName(clone.TableName);
                    string computedKey = BuildSectionKey(clone.TableName, clone.MetricLabel, clone.MetricId);
                    if (string.IsNullOrWhiteSpace(computedKey)) continue;
                    clone.SectionKey = computedKey;
                    if (clone.Rows.Count > MaxRowsPerSection)
                        clone.Rows.RemoveRange(MaxRowsPerSection, clone.Rows.Count - MaxRowsPerSection);
                    int remaining = MaxTotalRows - totalRows;
                    if (remaining <= 0) break;
                    if (clone.Rows.Count > remaining)
                        clone.Rows.RemoveRange(remaining, clone.Rows.Count - remaining);
                    totalRows += clone.Rows.Count;
                    file.Sections.Add(clone);
                }
                string json = JsonUtil.Serialize(file);
                long bytes = Encoding.UTF8.GetByteCount(json);
                if (bytes > MaxFileBytes)
                {
                    error = "cache payload exceeds size bound (" + bytes.ToString(CultureInfo.InvariantCulture) + " bytes)";
                    return false;
                }
                var atomic = new AtomicFile(allowFallback: false);
                atomic.Write(path, stream =>
                {
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024, leaveOpen: true);
                    writer.Write(json);
                    writer.Flush();
                });
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }
    }
}
