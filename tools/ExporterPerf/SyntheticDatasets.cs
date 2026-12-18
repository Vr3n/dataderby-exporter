using System;
using System.Collections.Generic;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter.Perf
{
    internal sealed class SyntheticCase
    {
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public ExportDocument Document { get; init; } = null!;
        public int LogicalRowCount { get; init; }
        public int ColumnCount { get; init; }
        public bool SupportsDirectCsvPhase { get; init; }
    }

    internal static class SyntheticDatasets
    {
        // Exact 77-column header observed in FM27 27.2.0 squad CSV export.
        internal static readonly string[] SquadKeys =
        {
            "player_id", "position", "player_name", "age", "country", "based_in", "club", "competition",
            "appearances", "minutes_played", "average_rating", "transfer_value", "wage", "contract_expiry",
            "height_cm", "preferred_foot", "left_foot", "right_foot", "possession_lost_per_90",
            "possession_won_per_90", "passes_completed_per_90", "progressive_passes_per_90",
            "passes_attempted_per_90", "open_play_key_passes_per_90", "key_passes_per_90",
            "chances_created_per_90", "assists_per_90", "clear_cut_chances_created",
            "headers_attempted_per_90", "distance_covered_per_90", "dribbles_made_per_90",
            "sprints_per_90", "headers_lost_per_90", "headers_won_per_90", "key_headers_per_90",
            "crosses_attempted_per_90", "crosses_completed_per_90", "open_play_crosses_attempted_per_90",
            "open_play_crosses_completed_per_90", "tackles_completed_per_90", "pressures_completed_per_90",
            "pressures_attempted_per_90", "blocks_per_90", "clearances_per_90", "interceptions_per_90",
            "key_tackles_per_90", "shots_blocked_per_90", "shots_on_target_per_90",
            "shots_outside_box_per_90", "free_kick_shots", "shots_per_90",
            "expected_goals_prevented_per_90", "save_pct", "mistakes_leading_to_goal",
            "clean_sheets_per_90", "goals_conceded_per_90", "expected_assists_per_90",
            "expected_goals_per_90", "expected_goals_overperformance", "goals_per_90",
            "team_goals_conceded_per_90", "team_goals_per_90", "saves_per_90",
            "non_penalty_expected_goals_per_90", "yellow_cards", "fouls_made", "fouls_against",
            "last_match_rating", "tackle_completion_pct", "red_cards", "dribbles_made",
            "player_of_the_match", "headers_attempted", "distance_covered",
            "games_drawn", "games_lost", "games_won"
        };

        // Exact 73-column header observed in FM27 27.2.0 scouting (players) CSV export.
        internal static readonly string[] ScoutingKeys =
        {
            "player_id", "player_name", "position", "age", "country_of_birth", "based_in", "club",
            "competition", "appearances", "minutes_played", "average_rating", "transfer_value", "wage",
            "contract_expiry", "height_cm", "preferred_foot", "left_foot", "right_foot",
            "distance_covered", "tackle_completion_pct", "dribbles_made", "headers_attempted",
            "possession_lost_per_90", "possession_won_per_90", "passes_completed_per_90",
            "passes_attempted_per_90", "progressive_passes_per_90", "open_play_key_passes_per_90",
            "team_goals_conceded_per_90", "chances_created_per_90", "pressures_attempted_per_90",
            "pressures_completed_per_90", "blocks_per_90", "clearances_per_90", "interceptions_per_90",
            "tackles_completed_per_90", "distance_covered_per_90", "dribbles_made_per_90",
            "sprints_per_90", "open_play_crosses_attempted_per_90", "expected_save_pct", "save_pct",
            "clear_cut_chances_created", "open_play_crosses_completed_per_90", "headers_lost_per_90",
            "headers_won_per_90", "clean_sheets_per_90", "expected_assists_per_90",
            "expected_goals_per_90", "expected_goals_overperformance",
            "non_penalty_expected_goals_per_90", "fouls_made", "fouls_against", "yellow_cards",
            "red_cards", "headers_attempted_per_90", "key_headers_per_90", "crosses_attempted_per_90",
            "crosses_completed_per_90", "goals_conceded_per_90", "goals_per_90", "saves_per_90",
            "team_goals_per_90", "mistakes_leading_to_goal", "offsides", "assists_per_90",
            "key_passes_per_90", "expected_goals_prevented_per_90", "shots_outside_box_per_90",
            "shots_on_target_per_90", "shots_per_90", "key_tackles_per_90", "shots_blocked_per_90"
        };

        private static readonly string[] Positions =
        {
            "GK", "D (C)", "D/WB (R)", "D/WB (L)", "DM, M (C)", "M/AM (RL)", "AM (C)", "ST (C)"
        };

        private static readonly string[] Nations =
        {
            "England", "France", "Spain", "Germany", "Brazil", "Argentina", "Portugal", "Japan"
        };

        private static readonly string[] Clubs =
        {
            "Farnborough", "Torquay", "Maidstone Utd", "Dartford", "Boston", "Woking, FC", "Bath &amp; City", "Eastbourne"
        };

        private static readonly string[] Footedness =
        {
            "Right-Footed Only", "Right-Footed", "Left-Footed", "Either", "Unknown Footedness"
        };

        private static readonly string[] FootRatings =
        {
            "Very Weak", "Weak", "Reasonable", "Strong", "Very Strong"
        };

        public static List<SyntheticCase> BuildDefaultCases(int competitionPlayerStatsRows = 500)
        {
            return new List<SyntheticCase>
            {
                BuildSquadCase("squad_22x77", 22),
                BuildSquadCase("squad_5000x77", 5000),
                BuildScoutingCase("scouting_5000x73", 5000),
                BuildCompetitionCase("competition_4sections", 24, 24, 24, competitionPlayerStatsRows)
            };
        }

        public static SyntheticCase BuildSquadCase(string name, int rowCount)
        {
            var doc = BaseDoc("squad", "snap-squad-" + rowCount);
            var fields = BuildDescriptors(SquadKeys, "TacticTeamSelectionTableFactory", "squad");
            foreach (var f in fields) doc.Fields[f.Key] = f;

            var rng = new Random(1001 + rowCount);
            var rows = new List<Dictionary<string, object?>>(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                rows.Add(BuildPlayerStatRow(rng, SquadKeys, r, isScouting: false));
            }

            doc.Tables.Add(new ExportTable
            {
                Name = "squad",
                CsvFile = "squad.csv",
                SheetName = "Squad",
                Fields = fields,
                Rows = rows
            });

            return new SyntheticCase
            {
                Name = name,
                Description = $"Squad export ({rowCount} rows x {SquadKeys.Length} cols)",
                Document = doc,
                LogicalRowCount = rowCount,
                ColumnCount = SquadKeys.Length,
                SupportsDirectCsvPhase = true
            };
        }

        public static SyntheticCase BuildScoutingCase(string name, int rowCount)
        {
            var doc = BaseDoc("players", "snap-scouting-" + rowCount);
            doc.Partial = true;
            doc.PartialReasons.Add("visible rows only");
            var fields = BuildDescriptors(ScoutingKeys, "PlayerSearchTableFactory", "players");
            foreach (var f in fields) doc.Fields[f.Key] = f;

            var rng = new Random(2002 + rowCount);
            var rows = new List<Dictionary<string, object?>>(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                rows.Add(BuildPlayerStatRow(rng, ScoutingKeys, r, isScouting: true));
            }

            doc.Tables.Add(new ExportTable
            {
                Name = "players",
                CsvFile = "scouting.csv",
                SheetName = "Players",
                Fields = fields,
                Rows = rows
            });

            return new SyntheticCase
            {
                Name = name,
                Description = $"Scouting export ({rowCount} rows x {ScoutingKeys.Length} cols)",
                Document = doc,
                LogicalRowCount = rowCount,
                ColumnCount = ScoutingKeys.Length,
                SupportsDirectCsvPhase = true
            };
        }

        public static SyntheticCase BuildCompetitionCase(
            string name,
            int leagueRows,
            int xgRows,
            int teamStatsRows,
            int playerStatsRows)
        {
            var doc = BaseDoc("competition", "snap-comp-4sec");
            doc.Extra["competition"] = "Enterprise South";
            doc.Extra["country"] = "England";
            doc.Extra["continent"] = "Europe";
            doc.Extra["competitionKey"] = "Enterprise South/2028";
            doc.Extra["contextLabels"] = new Dictionary<string, object?>
            {
                ["context_1"] = "Pass C",
                ["context_2"] = "Pas %"
            };

            var rng = new Random(3003);

            // 1. League table
            string[] tableKeys =
            {
                "team", "position", "games_played", "games_won", "games_drawn", "games_lost",
                "goals_for", "goals_against", "goal_difference", "points", "form"
            };
            var tableRows = new List<Dictionary<string, object?>>(leagueRows);
            for (int i = 0; i < leagueRows; i++)
            {
                int w = Math.Max(0, 24 - i / 2);
                int d = 6 + (i % 5);
                int l = Math.Max(0, 36 - w - d);
                int gf = 65 - i * 2 + rng.Next(0, 5);
                int ga = 25 + i * 2 + rng.Next(0, 4);
                tableRows.Add(new Dictionary<string, object?>
                {
                    ["team"] = i % 6 == 0 ? $"<b>Team {i + 1}</b>" : $"Club {i + 1} Utd",
                    ["position"] = i + 1,
                    ["games_played"] = w + d + l,
                    ["games_won"] = w,
                    ["games_drawn"] = d,
                    ["games_lost"] = l,
                    ["goals_for"] = gf,
                    ["goals_against"] = ga,
                    ["goal_difference"] = gf - ga,
                    ["points"] = w * 3 + d,
                    ["form"] = "WWDLW"
                });
            }
            doc.Tables.Add(new ExportTable
            {
                Name = "table",
                CsvFile = "table.csv",
                Fields = BuildDescriptors(tableKeys, "CompetitionTableFactory", "competition"),
                Rows = tableRows
            });

            // 2. xG table
            string[] xgKeys = { "team", "position", "xg_position", "xg", "xga", "xgp" };
            var xgTableRows = new List<Dictionary<string, object?>>(xgRows);
            for (int i = 0; i < xgRows; i++)
            {
                xgTableRows.Add(new Dictionary<string, object?>
                {
                    ["team"] = $"Club {i + 1} Utd",
                    ["position"] = (i * 3 % xgRows) + 1,
                    ["xg_position"] = i + 1,
                    ["xg"] = 62.5 - i * 1.4 + rng.NextDouble(),
                    ["xga"] = 28.1 + i * 1.2 + rng.NextDouble(),
                    ["xgp"] = 70.0 - i * 1.6
                });
            }
            doc.Tables.Add(new ExportTable
            {
                Name = "xg",
                CsvFile = "xg.csv",
                Fields = BuildDescriptors(xgKeys, "CompetitionXgTableFactory", "competition"),
                Rows = xgTableRows
            });

            // 3. Team stats
            string[] teamStatsKeys = { "metric_label", "team", "position", "value", "context_value", "context_value_2", "league_position" };
            var tsRows = new List<Dictionary<string, object?>>(teamStatsRows);
            for (int i = 0; i < teamStatsRows; i++)
            {
                tsRows.Add(new Dictionary<string, object?>
                {
                    ["metric_label"] = "Average Possession",
                    ["team"] = i % 5 == 0 ? $"<color=#fff>Club {i + 1}</color>" : $"Club {i + 1} Utd",
                    ["position"] = i + 1,
                    ["value"] = 58.4 - i * 0.6,
                    ["context_value"] = 410 + rng.Next(0, 200),
                    ["context_value_2"] = 78.2 + rng.NextDouble() * 10.0,
                    ["league_position"] = (i * 5 % teamStatsRows) + 1
                });
            }
            doc.Tables.Add(new ExportTable
            {
                Name = "team_stats",
                CsvFile = "team_stats.csv",
                Fields = BuildDescriptors(teamStatsKeys, "CompetitionTeamStatsFactory", "competition"),
                Rows = tsRows
            });

            // 4. Player stats
            string[] playerStatsKeys = { "metric_label", "player", "uid", "team", "nation", "position", "statvalue", "context_value_1", "context_value_2" };
            var psRows = new List<Dictionary<string, object?>>(playerStatsRows);
            for (int i = 0; i < playerStatsRows; i++)
            {
                string playerName = i % 8 == 0
                    ? $"<color=#ffd700>Player {i + 1}, Jr.</color>"
                    : $"Player {i + 1} Surname";
                psRows.Add(new Dictionary<string, object?>
                {
                    ["metric_label"] = "Goals",
                    ["player"] = playerName,
                    ["uid"] = 2000000000L + i,
                    ["team"] = Clubs[i % Clubs.Length],
                    ["nation"] = Nations[i % Nations.Length],
                    ["position"] = i + 1,
                    ["statvalue"] = Math.Max(1, 25 - (i / 20)),
                    ["context_value_1"] = 0.25 + rng.NextDouble() * 0.75,
                    ["context_value_2"] = 75.0 + rng.NextDouble() * 20.0
                });
            }
            doc.Tables.Add(new ExportTable
            {
                Name = "player_stats",
                CsvFile = "player_stats.csv",
                Fields = BuildDescriptors(playerStatsKeys, "CompetitionPlayerStatsFactory", "competition"),
                Rows = psRows
            });

            int totalRows = leagueRows + xgRows + teamStatsRows + playerStatsRows;
            return new SyntheticCase
            {
                Name = name,
                Description = $"Competition 4-section ({leagueRows}+{xgRows}+{teamStatsRows}+{playerStatsRows} = {totalRows} rows x 30 cols)",
                Document = doc,
                LogicalRowCount = totalRows,
                ColumnCount = 30,
                SupportsDirectCsvPhase = false
            };
        }

        private static ExportDocument BaseDoc(string kind, string snapshotId)
        {
            return new ExportDocument
            {
                Schema = 1,
                Kind = kind,
                CapturedUtc = "2026-12-15T20:45:00Z",
                GameDate = "2028-03-18",
                Build = "27.2.0+2531741",
                InteropHash = "a79ed0d96528b0f89ca60976575f2dfb",
                Save = new SaveInfo
                {
                    Key = "Viren_Patel_-_Journey_Man",
                    Name = "Viren Patel - Journey Man"
                },
                Source = "synthetic-perf",
                Tier = "ui_binding",
                SnapshotId = snapshotId
            };
        }

        private static List<FieldDescriptor> BuildDescriptors(string[] keys, string factory, string group)
        {
            var list = new List<FieldDescriptor>(keys.Length);
            foreach (var k in keys)
            {
                list.Add(new FieldDescriptor
                {
                    Key = k,
                    Label = k,
                    Column = k,
                    Factory = factory,
                    Tier = "ui_binding",
                    Group = group
                });
            }
            return list;
        }

        private static Dictionary<string, object?> BuildPlayerStatRow(Random rng, string[] keys, int rowIdx, bool isScouting)
        {
            var row = new Dictionary<string, object?>(keys.Length, StringComparer.Ordinal);
            for (int c = 0; c < keys.Length; c++)
            {
                string key = keys[c];
                object? val;
                switch (key)
                {
                    case "player_id":
                        val = 2000100000.0 + rowIdx;
                        break;
                    case "player_name":
                        // Include periodic rich-text tags, entities and commas to mirror FM cell cleanup/quoting.
                        if (rowIdx % 10 == 0)
                            val = $"<color=#ffffff><b>Player {rowIdx:D4}</b></color>";
                        else if (rowIdx % 10 == 3)
                            val = $"O'Connor, Liam {rowIdx}";
                        else if (rowIdx % 10 == 7)
                            val = $"Jean &amp; Luc {rowIdx}";
                        else
                            val = $"Sample Player {rowIdx}";
                        break;
                    case "position":
                        val = Positions[rowIdx % Positions.Length];
                        break;
                    case "age":
                        val = 18.0 + (rowIdx % 19);
                        break;
                    case "country":
                    case "country_of_birth":
                    case "based_in":
                        val = Nations[(rowIdx + c) % Nations.Length];
                        break;
                    case "club":
                        val = Clubs[rowIdx % Clubs.Length];
                        break;
                    case "competition":
                        val = rowIdx % 3 == 0 ? "Enterprise National" : "Enterprise South";
                        break;
                    case "appearances":
                        val = isScouting && rowIdx % 4 == 0 ? 0.0 : (double)(1 + rng.Next(0, 38));
                        break;
                    case "minutes_played":
                        val = (double)(20 + rng.Next(0, 3400));
                        break;
                    case "average_rating":
                    case "last_match_rating":
                        val = (isScouting && rowIdx % 5 == 0) ? null : 6.10 + rng.NextDouble() * 1.85;
                        break;
                    case "transfer_value":
                        val = (long)(rng.Next(0, 250) * 1000);
                        break;
                    case "wage":
                        val = isScouting && rowIdx % 3 == 0 ? null : (long)(250 + rng.Next(0, 5000));
                        break;
                    case "contract_expiry":
                        val = $"202{8 + (rowIdx % 3)}-06-30";
                        break;
                    case "height_cm":
                        val = 168.0 + (rowIdx % 28);
                        break;
                    case "preferred_foot":
                        val = Footedness[rowIdx % Footedness.Length];
                        break;
                    case "left_foot":
                    case "right_foot":
                        val = FootRatings[(rowIdx + c) % FootRatings.Length];
                        break;
                    default:
                        if (isScouting && rowIdx % 6 == 0 && c > 25)
                            val = 0.0;
                        else if (key.Contains("pct", StringComparison.Ordinal))
                            val = Math.Round(rng.NextDouble() * 100.0, 2);
                        else
                            val = Math.Round(rng.NextDouble() * 25.0, 3);
                        break;
                }
                row[key] = val;
            }
            return row;
        }
    }
}
