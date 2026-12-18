using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace DataDerby.Exporter.Core
{
    public static partial class DerbyCsvWriter
    {
        private static readonly string[] TeamCoreColumns =
        {
            "competition", "country", "continent", "game_date", "team",
            "played", "won", "drawn", "lost", "goal_difference", "points",
            "xg", "xga", "xg_points"
        };

        private static readonly string[] TeamStatColumns =
        {
            "average_attendance", "average_attendance_by_capacity_pct", "average_possession",
            "blocks", "chances_created", "clean_sheets", "clearances", "conceded",
            "conceded_from_corners", "conceded_from_direct_free_kicks", "conceded_from_indirect_free_kicks",
            "conversion_rate_pct", "cross_completion_pct", "crosses_completed", "dribbles_made", "dribbles_per_game",
            "expected_goals_against", "expected_goals_for", "expected_goals_overperformance",
            "expected_goals_underperformance", "final_third_passes_against_per_game",
            "final_third_passes_for_per_game", "finances", "fouls_against", "fouls_made",
            "games_lost_in_a_row", "games_scored_in_a_row", "games_without_conceding",
            "games_without_losing", "games_without_scoring", "games_without_winning",
            "games_won_in_a_row", "goals", "goals_from_corners", "goals_from_direct_free_kicks",
            "goals_from_indirect_free_kicks", "goals_per_game", "headers_lost", "headers_lost_per_game",
            "headers_won", "headers_won_ratio_pct", "high_intensity_sprints", "highest_attendance",
            "interceptions", "lowest_attendance", "minutes_since_last_goal", "net_transfer_spend",
            "non_penalty_expected_goals", "non_penalty_expected_goals_per_90",
            "opposition_passes_per_defensive_action", "pass_completion_pct",
            "passes_attempted_against", "passes_completed", "passes_completed_against",
            "penalties_conceded", "penalties_taken", "points_per_game", "possession_lost", "possession_won",
            "red_cards", "salary_per_annum", "shots_against", "shots_for", "shots_on_target",
            "shots_on_target_against", "shots_on_target_ratio_pct", "shots_per_game",
            "stadium_sellouts", "tackles_won", "tackles_won_ratio_pct", "yellow_cards"
        };

        private static readonly string[] TeamWideColumns = CombineColumns(TeamCoreColumns, TeamStatColumns);

        private static readonly string[] PlayerCoreColumns =
        {
            "competition", "country", "continent", "game_date",
            "player_uid", "player_name", "position", "team", "nation"
        };

        private static readonly string[] PlayerStatColumns =
        {
            "appearances", "assists", "assists_per_90", "average_minutes_per_goal", "average_rating",
            "blocks", "chances_created", "chances_created_per_90", "clean_sheets", "clean_sheets_per_90",
            "clearances", "conceded", "conceded_per_90", "conversion_rate_pct",
            "crosses_completed_per_90", "distance_covered", "distance_covered_per_90",
            "dribbles_made", "dribbles_per_90", "expected_assists", "expected_goals",
            "expected_goals_conceded_per_90", "expected_goals_overperformance",
            "expected_goals_prevented", "expected_goals_prevented_per_90",
            "expected_goals_underperformance", "expected_save_percentage_pct",
            "expected_saves_per_90", "fouled", "fouls", "free_kick_goals", "games_lost", "games_won",
            "goal_mistakes_per_90", "goals", "headers_lost_per_90", "headers_won",
            "headers_won_ratio_pct", "high_intensity_sprints", "high_intensity_sprints_per_90",
            "interceptions_made", "key_headers", "key_headers_per_90", "key_passes", "key_passes_per_90",
            "key_tackles", "key_tackles_per_90", "mistakes_leading_to_goal", "non_penalty_xg",
            "non_penalty_xg_per_90", "offside", "offsides_per_90",
            "open_play_crosses_attempted_per_90", "open_play_crosses_completed_per_90",
            "open_play_expected_assists", "open_play_expected_assists_per_90",
            "open_play_key_passes", "open_play_key_passes_per_90", "pass_completion_pct",
            "passes_attempted", "passes_completed_per_90", "penalties", "penalties_faced",
            "penalties_saved", "player_of_the_match", "possession_lost", "possession_won",
            "pressures_attempted", "pressures_completed", "progressive_passes",
            "progressive_passes_per_90", "red_cards", "save_percentage_pct", "saves_held",
            "saves_held_per_90", "saves_parried", "saves_parried_per_90", "saves_per_90",
            "saves_tipped", "saves_tipped_per_90", "shots", "shots_blocked",
            "shots_blocked_defending_per_90", "shots_on_target", "shots_on_target_pct",
            "shots_per_90", "starting_appearances", "tackles_per_90", "tackles_won",
            "tackles_won_ratio_pct", "team_conceded", "team_goals", "yellow_cards"
        };

        private static readonly string[] PlayerWideColumns = CombineColumns(PlayerCoreColumns, PlayerStatColumns);

        private static readonly HashSet<string> TeamColumnSet =
            new HashSet<string>(TeamWideColumns, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> PlayerColumnSet =
            new HashSet<string>(PlayerWideColumns, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Team-stats context IDs are FM's compact internal keys. They fold into
        /// the canonical approved column names so context values are ordinary
        /// columns rather than repeated context_metric/context_value pairs.
        /// </summary>
        private static readonly Dictionary<string, string> TeamMetricAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["pass_completion_ratio_pct"] = "pass_completion_pct",
                ["pct_of_cap"] = "average_attendance_by_capacity_pct",
                ["avg_att"] = "average_attendance",
                ["gms"] = "played",
                ["gls"] = "goals",
                ["conc"] = "conceded",
                ["corner_conc"] = "conceded_from_corners",
                ["dfk_conc"] = "conceded_from_direct_free_kicks",
                ["ifk_conc"] = "conceded_from_indirect_free_kicks",
                ["cr_c"] = "crosses_completed",
                ["cr_pct"] = "cross_completion_pct",
                ["sh"] = "shots_for",
                ["sot_a"] = "shots_on_target_against",
                ["sh_a"] = "shots_against",
                ["sh_gm"] = "shots_per_game",
                ["shot_pct"] = "shots_on_target_ratio_pct",
                ["hdr_pct"] = "headers_won_ratio_pct",
                ["hdr_w"] = "headers_won",
                ["tck_w"] = "tackles_won",
                ["fls"] = "fouls_made",
                ["gl_gm"] = "goals_per_game",
                ["spend"] = "net_transfer_spend",
                ["salary"] = "salary_per_annum",
                ["won_in_a_row"] = "games_won_in_a_row",
                ["lost_in_a_row"] = "games_lost_in_a_row",
                ["scored_in_a_row"] = "games_scored_in_a_row",
                ["without_losing"] = "games_without_losing",
                ["without_scoring"] = "games_without_scoring",
                ["without_winning"] = "games_without_winning",
                ["min_last_gl"] = "minutes_since_last_goal",
                ["form"] = "",
                ["home_form"] = "",
                ["away_form"] = ""
            };

        private static readonly Dictionary<string, string> PlayerMetricAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["asts"] = "assists",
                ["cln"] = "clean_sheets",
                ["conc"] = "conceded",
                ["conc_90"] = "conceded_per_90",
                ["dist_90"] = "distance_covered_per_90",
                ["distance"] = "distance_covered",
                ["gl_mst"] = "mistakes_leading_to_goal",
                ["gl_mst_90"] = "goal_mistakes_per_90",
                ["gls"] = "goals",
                ["hdr_w"] = "headers_won",
                ["k_hdr"] = "key_headers",
                ["k_ps"] = "key_passes",
                ["k_tck"] = "key_tackles",
                ["lost"] = "games_lost",
                ["mins_gl"] = "average_minutes_per_goal",
                ["penalties_faced"] = "penalties_faced",
                ["red"] = "red_cards",
                ["sav_pct"] = "save_percentage_pct",
                ["tck_90"] = "tackles_per_90",
                ["tck_w"] = "tackles_won",
                ["won"] = "games_won",
                ["xg"] = "expected_goals",
                ["xsav_pct"] = "expected_save_percentage_pct",
                ["yel"] = "yellow_cards"
            };

        private static string[] CombineColumns(string[] first, string[] second)
        {
            string[] all = new string[first.Length + second.Length];
            Array.Copy(first, 0, all, 0, first.Length);
            Array.Copy(second, 0, all, first.Length, second.Length);
            return all;
        }

        private static List<FieldDescriptor> BuildWideCompetitionFields(string[] keys)
        {
            var fields = new List<FieldDescriptor>(keys.Length);
            foreach (string key in keys)
            {
                fields.Add(new FieldDescriptor
                {
                    Key = key,
                    Label = AnalysisLabel(key),
                    Column = "competition:" + key,
                    Factory = "competition_wide",
                    Path = "",
                    Tier = "ui_binding",
                    Group = "competition"
                });
            }
            return fields;
        }

        private static ExportResult WriteCompetitionWide(
            ExportDocument doc, string saveRoot, bool timed, out ExportWriteTimings timings)
        {
            Stopwatch? sw = timed ? Stopwatch.StartNew() : null;

            string competition = GetExtraString(doc, "competition");
            string country = GetExtraString(doc, "country");
            string continent = GetExtraString(doc, "continent");
            string gameDate = CleanText(doc.GameDate ?? "");
            var teamOrder = new List<string>();
            var teamRows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
            var playerRows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);

            Dictionary<string, object?> GetTeamRow(string team)
            {
                if (!teamRows.TryGetValue(team, out var row))
                {
                    row = NewWideRow(TeamCoreColumns);
                    row["competition"] = NullIfEmpty(competition);
                    row["country"] = NullIfEmpty(country);
                    row["continent"] = NullIfEmpty(continent);
                    row["game_date"] = NullIfEmpty(gameDate);
                    row["team"] = team;
                    teamRows[team] = row;
                    teamOrder.Add(team);
                }
                return row;
            }

            Dictionary<string, object?> GetPlayerRow(string uid, string name, string position, string team, string nation)
            {
                string key = (uid.Length > 0 ? uid : name) + "\u001f" + team;
                if (!playerRows.TryGetValue(key, out var row))
                {
                    row = NewWideRow(PlayerCoreColumns);
                    row["competition"] = NullIfEmpty(competition);
                    row["country"] = NullIfEmpty(country);
                    row["continent"] = NullIfEmpty(continent);
                    row["game_date"] = NullIfEmpty(gameDate);
                    row["player_uid"] = NullIfEmpty(uid);
                    row["player_name"] = NullIfEmpty(name);
                    row["position"] = NullIfEmpty(position);
                    row["team"] = NullIfEmpty(team);
                    row["nation"] = NullIfEmpty(nation);
                    playerRows[key] = row;
                }
                else
                {
                    FillIfEmpty(row, "player_uid", uid);
                    FillIfEmpty(row, "player_name", name);
                    FillIfEmpty(row, "position", position);
                    FillIfEmpty(row, "team", team);
                    FillIfEmpty(row, "nation", nation);
                }
                return row;
            }

            if (doc.Tables != null)
            {
                // League table first so its order remains the natural team-row order.
                foreach (var table in doc.Tables)
                {
                    if (table?.Rows == null || NormalizeTableName(table.Name) != "table") continue;
                    foreach (var src in table.Rows)
                    {
                        if (src == null) continue;
                        string team = WideText(GetAny(src, "team"));
                        if (team.Length == 0) continue;
                        var row = GetTeamRow(team);
                        SetWideCell(row, "played", GetAny(src, "games_played", "played"));
                        SetWideCell(row, "won", GetAny(src, "games_won", "won"));
                        SetWideCell(row, "drawn", GetAny(src, "games_drawn", "drawn"));
                        SetWideCell(row, "lost", GetAny(src, "games_lost", "lost"));
                        SetWideCell(row, "goal_difference", GetAny(src, "goal_difference"));
                        SetWideCell(row, "points", GetAny(src, "points"));
                    }
                }

                foreach (var table in doc.Tables)
                {
                    if (table?.Rows == null || NormalizeTableName(table.Name) != "xg") continue;
                    foreach (var src in table.Rows)
                    {
                        if (src == null) continue;
                        string team = WideText(GetAny(src, "team"));
                        if (team.Length == 0) continue;
                        var row = GetTeamRow(team);
                        SetWideCell(row, "xg", GetAny(src, "xg"));
                        SetWideCell(row, "xga", GetAny(src, "xga"));
                        SetWideCell(row, "xg_points", GetAny(src, "xg_points", "xgp"));
                    }
                }

                foreach (var table in doc.Tables)
                {
                    if (table?.Rows == null || NormalizeTableName(table.Name) != "team_stats") continue;
                    foreach (var src in table.Rows)
                    {
                        if (src == null) continue;
                        string team = WideText(GetAny(src, "team"));
                        if (team.Length == 0) continue;
                        var row = GetTeamRow(team);

                        string metricId = WideMetricId(src, "metric_id", "metric_label", "value_header");
                        SetWideStat(row, CanonicalTeamMetric(metricId), GetAny(src, "value", "statvalue"), false);
                        string ctx1 = WideMetricId(src, "context_metric_1", "context_header_1", "context_label_1");
                        SetWideStat(row, CanonicalTeamMetric(ctx1), GetAny(src, "context_value", "context_value_1"), false);
                        string ctx2 = WideMetricId(src, "context_metric_2", "context_header_2", "context_label_2");
                        SetWideStat(row, CanonicalTeamMetric(ctx2), GetAny(src, "context_value_2", "context_value2"), false);
                    }
                }

                foreach (var table in doc.Tables)
                {
                    if (table?.Rows == null || NormalizeTableName(table.Name) != "player_stats") continue;
                    foreach (var src in table.Rows)
                    {
                        if (src == null) continue;
                        string name = WideText(GetAny(src, "player", "player_name"));
                        string uid = WideText(GetAny(src, "uid", "player_uid"));
                        if (name.Length == 0 && uid.Length == 0) continue; // native non-player placeholder
                        string team = WideText(GetAny(src, "team"));
                        string nation = WideText(GetAny(src, "nation", "player_nation"));
                        string position = WideText(GetAny(src, "player_position", "playing_position"));
                        var row = GetPlayerRow(uid, name, position, team, nation);

                        string metricId = WideMetricId(src, "metric_id", "metric_label", "value_header");
                        SetWideStat(row, CanonicalPlayerMetric(metricId), GetAny(src, "statvalue", "value"), true);
                        string ctx1 = WideMetricId(src, "context_metric_1", "context_header_1", "context_label_1");
                        SetWideStat(row, CanonicalPlayerMetric(ctx1), GetAny(src, "context_value_1", "context_value"), true);
                        string ctx2 = WideMetricId(src, "context_metric_2", "context_header_2", "context_label_2");
                        SetWideStat(row, CanonicalPlayerMetric(ctx2), GetAny(src, "context_value_2", "context_value2"), true);
                    }
                }
            }

            var teamOutputRows = new List<Dictionary<string, object?>>(teamOrder.Count);
            foreach (string team in teamOrder)
                if (teamRows.TryGetValue(team, out var row)) teamOutputRows.Add(row);

            var playerOutputRows = new List<Dictionary<string, object?>>(playerRows.Values);
            playerOutputRows.Sort((a, b) =>
            {
                int c = string.Compare(WideText(GetAny(a, "team")), WideText(GetAny(b, "team")), StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(WideText(GetAny(a, "player_name")), WideText(GetAny(b, "player_name")), StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(WideText(GetAny(a, "player_uid")), WideText(GetAny(b, "player_uid")), StringComparison.OrdinalIgnoreCase);
            });

            NormalizeWideNulls(teamOutputRows, TeamWideColumns);
            NormalizeWideNulls(playerOutputRows, PlayerWideColumns);

            var teamFields = BuildWideCompetitionFields(TeamWideColumns);
            var playerFields = BuildWideCompetitionFields(PlayerWideColumns);
            long buildEnd = timed ? sw!.ElapsedTicks : 0;

            string directory = Path.GetFullPath(saveRoot);
            Directory.CreateDirectory(directory);
            string fileBase = BuildCompetitionFileBase(doc);
            string teamPath, playerPath;
            ResolveCompetitionOutputPaths(directory, doc.CapturedUtc ?? "", fileBase, out teamPath, out playerPath);
            long pathEnd = timed ? sw!.ElapsedTicks : 0;

            int teamWritten = 0;
            int playerWritten = 0;
            try
            {
                CsvWriter.WriteStreaming(teamPath, teamFields, teamOutputRows,
                    normalizeAndCleanStrings: false, skipNullRows: true,
                    caseInsensitiveFallback: false, out teamWritten);
                CsvWriter.WriteStreaming(playerPath, playerFields, playerOutputRows,
                    normalizeAndCleanStrings: false, skipNullRows: true,
                    caseInsensitiveFallback: false, out playerWritten);
            }
            catch
            {
                try { if (File.Exists(teamPath)) File.Delete(teamPath); } catch { }
                throw;
            }

            if (timed)
            {
                sw!.Stop();
                long writeEnd = sw.ElapsedTicks;
                timings = new ExportWriteTimings(
                    TimeSpan.FromTicks(buildEnd),
                    TimeSpan.FromTicks(pathEnd - buildEnd),
                    TimeSpan.FromTicks(writeEnd - pathEnd),
                    TimeSpan.FromTicks(writeEnd),
                    teamWritten + playerWritten,
                    teamFields.Count + playerFields.Count);
            }
            else
            {
                timings = default;
            }

            var result = new ExportResult
            {
                Directory = directory,
                CsvPath = teamPath,
                Files = new List<string> { teamPath, playerPath },
                TableFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["team"] = teamPath,
                    ["player"] = playerPath
                },
                RowCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["team"] = teamWritten,
                    ["player"] = playerWritten
                }
            };
            return result;
        }

        private static void NormalizeWideNulls(List<Dictionary<string, object?>> rows, string[] columns)
        {
            if (rows == null || columns == null) return;
            foreach (var row in rows)
            {
                if (row == null) continue;
                foreach (string column in columns)
                {
                    if (!row.TryGetValue(column, out var value) || value == null ||
                        (value is string s && string.IsNullOrWhiteSpace(s)))
                    {
                        row[column] = "null";
                    }
                }
            }
        }

        private static Dictionary<string, object?> NewWideRow(string[] columns)
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string key in columns) row[key] = null;
            return row;
        }

        private static void ResolveCompetitionOutputPaths(
            string directory, string capturedUtc, string fileBase, out string teamPath, out string playerPath)
        {
            DateTime candidate = ResolveTimestampUtc(capturedUtc);
            for (int probe = 0; probe < MaxCollisionProbes; probe++)
            {
                string stamp = candidate.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                teamPath = Path.Combine(directory, stamp + "_" + fileBase + "_team.csv");
                playerPath = Path.Combine(directory, stamp + "_" + fileBase + "_player.csv");
                if (!File.Exists(teamPath) && !Directory.Exists(teamPath) &&
                    !File.Exists(playerPath) && !Directory.Exists(playerPath))
                    return;
                candidate = candidate.AddSeconds(1);
            }
            throw new IOException("Could not find a free export filename in " + directory +
                                  " for suffix '" + fileBase + "'.");
        }

        private static string WideText(object? value)
        {
            if (value == null) return "";
            if (value is string s) return CleanText(s);
            object? norm = ExportWriter.NormalizeValue(value);
            if (norm == null) return "";
            if (norm is string ns) return CleanText(ns);
            return Convert.ToString(norm, CultureInfo.InvariantCulture) ?? "";
        }

        private static string WideMetricId(Dictionary<string, object?> row, string idKey, string headerKey, string labelKey)
        {
            string raw = WideText(GetAny(row, idKey));
            if (raw.Length > 0) return raw;
            string header = WideText(GetAny(row, headerKey, labelKey));
            if (header.Length == 0) return "";
            string derived = HeaderToMetricName(header);
            return derived.Length > 0 ? derived : NormalizeWideKey(header);
        }

        private static string NormalizeWideKey(string raw)
        {
            string s = CleanText(raw ?? "").ToLowerInvariant();
            var sb = new StringBuilder(s.Length + 4);
            bool lastUnderscore = false;
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                    lastUnderscore = false;
                }
                else if (ch == '%')
                {
                    if (sb.Length > 0 && !lastUnderscore) sb.Append('_');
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

        private static string CanonicalTeamMetric(string raw)
        {
            string key = NormalizeWideKey(raw);
            if (key.Length == 0) return "";
            if (TeamMetricAliases.TryGetValue(key, out var mapped)) return mapped;
            return TeamColumnSet.Contains(key) ? key : "";
        }

        private static string CanonicalPlayerMetric(string raw)
        {
            string key = NormalizeWideKey(raw);
            if (key.Length == 0) return "";
            const string legacyPer90 = "_90_minutes";
            if (key.EndsWith(legacyPer90, StringComparison.OrdinalIgnoreCase))
                key = key.Substring(0, key.Length - legacyPer90.Length) + "_per_90";
            if (PlayerMetricAliases.TryGetValue(key, out var mapped)) return mapped;
            return PlayerColumnSet.Contains(key) ? key : "";
        }

        private static void FillIfEmpty(Dictionary<string, object?> row, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (!row.TryGetValue(key, out var existing) || existing == null ||
                (existing is string s && s.Length == 0))
                row[key] = value;
        }

        private static void SetWideCell(Dictionary<string, object?> row, string column, object? value)
        {
            if (row == null || string.IsNullOrEmpty(column) || value == null) return;
            if (value is string s)
            {
                string cleaned = CleanText(s);
                if (cleaned.Length == 0) return;
                value = cleaned;
            }
            row[column] = value;
        }

        private static void SetWideStat(Dictionary<string, object?> row, string column, object? value, bool preferLatest)
        {
            if (row == null || string.IsNullOrEmpty(column)) return;
            if (!TeamColumnSet.Contains(column) && !PlayerColumnSet.Contains(column)) return;
            if (value == null) return;
            if (value is string s)
            {
                string cleaned = CleanText(s);
                if (cleaned.Length == 0) return;
                value = cleaned;
            }
            if (preferLatest)
            {
                row[column] = value;
                return;
            }
            // Team stats primary values are authoritative; context copies fill
            // only columns that are still empty.
            if (!row.TryGetValue(column, out var existing) || existing == null ||
                (existing is string es && es.Length == 0))
                row[column] = value;
        }
    }
}
