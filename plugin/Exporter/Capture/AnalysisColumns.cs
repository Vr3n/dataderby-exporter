using System;
using System.Collections.Generic;
using System.Text;

namespace DataDerby.Exporter.Capture
{
    /// <summary>
    /// Curated output-column contract for analysis exports. Converts FM's internal
    /// table-view column IDs into stable snake_case analytics headers, drops UI-only
    /// widgets/hidden plumbing, and deduplicates identical concepts in the selected
    /// view. Only columns that are actually in the selected visible view are emitted.
    /// </summary>
    internal static class AnalysisColumns
    {
        private static readonly Dictionary<string, string> Keys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // identity / context
                ["unique-id"] = "player_id",
                ["player-unique-id"] = "player_id",
                ["portrait-name"] = "player_name",
                ["portrait-name-no-border"] = "player_name",
                ["portrait-name-position"] = "player_name",
                ["name"] = "player_name",
                ["name-no-border"] = "player_name",
                ["name-short"] = "player_name",
                ["name-nationality"] = "player_name",
                ["player-portrait-name-nationality"] = "player_name",
                ["position"] = "position",
                ["position-dropdown"] = "position",
                ["age"] = "age",
                ["nation"] = "country",
                ["nation-small"] = "country",
                ["nation-small-no-border"] = "country",
                ["nation-small-no-border-no-link"] = "country",
                ["nation-small-player-search"] = "country",
                ["nation-flag"] = "country",
                ["nation-flag-small"] = "country",
                ["second-nationality"] = "second_nationality",
                ["nation-of-birth"] = "country_of_birth",
                ["based"] = "based_in",
                ["club"] = "club",
                ["club-player-search"] = "club",
                ["team"] = "team",
                ["inf-team"] = "team",
                ["inf-team-viewonly"] = "team",
                ["club-division"] = "competition",
                ["division"] = "competition",
                ["continent"] = "continent",
                ["height"] = "height_cm",
                ["preferred-foot"] = "preferred_foot",
                ["left-foot"] = "left_foot",
                ["right-foot"] = "right_foot",
                ["shirtnumber"] = "shirt_number",
                ["shirtnumberdropdown"] = "shirt_number",
                ["preferred-shirt-number"] = "shirt_number",
                ["contract-expiry-date"] = "contract_expiry",
                ["expires"] = "contract_expiry",
                ["expires-small"] = "contract_expiry",
                ["contract-status"] = "contract_status",
                ["contract-type"] = "contract_type",
                ["contract-set-for-release"] = "contract_set_for_release",
                ["contract-offered-wage"] = "contract_offered_wage",
                ["contract-offered-expiry-date"] = "contract_offered_expiry",
                ["contract-offered-status"] = "contract_offered_status",
                ["min-fee-release-clause"] = "min_fee_release_clause",
                ["yearly-wage-rise-clause"] = "yearly_wage_rise_clause",
                ["playing-time"] = "agreed_playing_time",
                ["playing-time-happiness"] = "playing_time_happiness",
                ["future-playing-time"] = "future_playing_time",
                ["actual-playing-time"] = "actual_playing_time",
                ["home-grown-status"] = "home_grown_status",
                ["wage"] = "wage",
                ["context-team-wage"] = "wage",
                ["wage-after-tax"] = "wage_after_tax",
                ["wage-percentage-of-total-wage-bill"] = "wage_pct_of_total_wage_bill",
                ["context-team-wage-percentage-of-total-wage-bill"] = "wage_pct_of_total_wage_bill",
                ["transfer-value"] = "transfer_value",
                ["transfervalue"] = "transfer_value",
                ["asking-price"] = "asking_price",
                ["transfer-status"] = "transfer_status",
                ["loan-status"] = "loan_status",
                ["contract-expiry"] = "contract_expiry",

                // performance
                ["stats-overall-appearances"] = "appearances",
                ["overall-apps"] = "appearances",
                ["appearances"] = "appearances",
                ["apps"] = "appearances",
                ["goals"] = "goals",
                ["overall-goals"] = "goals",
                ["stats-overall-goals"] = "goals",
                ["assists"] = "assists",
                ["overall-assists"] = "assists",
                ["stats-overall-assists"] = "assists",
                ["club-apps"] = "club_apps",
                ["club-goals"] = "club_goals",
                ["club-assists"] = "club_assists",
                ["comp-apps"] = "competition_apps",
                ["comp-goals"] = "competition_goals",
                ["comp-assists"] = "competition_assists",
                ["comp-average-rating"] = "competition_average_rating",
                ["average-club-rating"] = "average_club_rating",
                ["stats-minutes"] = "minutes_played",
                ["minutes"] = "minutes_played",
                ["average-rating"] = "average_rating",
                ["stats-last-match-rating"] = "last_match_rating",
                ["player-of-the-match"] = "player_of_the_match",
                ["stats-player-of-the-match"] = "player_of_the_match",
                ["training-rating"] = "training_rating",
                ["international-caps"] = "international_caps",
                ["international-goals"] = "international_goals",
                ["international-assists"] = "international_assists",
                ["international-average-rating"] = "international_average_rating",
                ["international-caps-season"] = "international_caps_season",
                ["international-goals-season"] = "international_goals_season",
                ["international-youth-caps"] = "international_youth_caps",
                ["international-youth-goals"] = "international_youth_goals",
                ["stats-starting-appearances"] = "starting_appearances",
                ["starting-apps"] = "starting_appearances",
                ["stats-games-won"] = "games_won",
                ["stats-games-drawn"] = "games_drawn",
                ["stats-games-lost"] = "games_lost",
                ["stats-game-win-ratio"] = "win_ratio",
                ["game-win-ratio"] = "win_ratio",
                ["stats-penalties"] = "penalties_taken",
                ["stats-penalties-scored"] = "penalties_scored",
                ["stats-penalties-scored-ratio"] = "penalty_conversion",
                ["stats-minutes-per-game"] = "minutes_per_game",
                ["stats-minutes-per-goal"] = "minutes_per_goal",
                ["stats-points-won-per-game"] = "points_won_per_game",
                ["stats-minutes-since-last-goal"] = "minutes_since_last_goal",
                ["stats-games-missed-in-a-row"] = "games_missed_in_a_row",
                ["stats-games-misssed-in-a-row"] = "games_missed_in_a_row",
                ["yellow-cards"] = "yellow_cards",
                ["stats-red-cards"] = "red_cards",
                ["stats-clean-sheets"] = "clean_sheets",
                ["stats-conceded"] = "goals_conceded",
                ["stats-clean-sheets-per90"] = "clean_sheets_per_90",
                ["stats-conceded-per90"] = "goals_conceded_per_90",
                ["stats-goals-per90"] = "goals_per_90",
                ["stats-team-goals-per90"] = "team_goals_per_90",
                ["stats-team-goals-conceded-per90"] = "team_goals_conceded_per_90",
                ["stats-total-saves-per90"] = "saves_per_90",
                ["expected-goals"] = "expected_goals",
                ["expected-assists"] = "expected_assists",
                ["non-penalty-expected-goals"] = "non_penalty_expected_goals",
                ["expected-goals-per90"] = "expected_goals_per_90",
                ["expected-assists-per90"] = "expected_assists_per_90",
                ["non-penalty-expected-goals-per90"] = "non_penalty_expected_goals_per_90",
                ["expected-goals-overperformance"] = "expected_goals_overperformance",
                ["stats-fouls-made"] = "fouls_made",
                ["stats-fouls-against"] = "fouls_against",
                ["chalkboard-stats-possession-lost-per90"] = "possession_lost_per_90",
                ["chalkboard-stats-possession-won-per90"] = "possession_won_per_90",
                ["chalkboard-stats-passes-completed-per90"] = "passes_completed_per_90",
                ["chalkboard-stats-progressive-passes-per90"] = "progressive_passes_per_90",
                ["chalkboard-stats-passes-attempted-per90"] = "passes_attempted_per_90",
                ["chalkboard-stats-open-play-key-passes-per90"] = "open_play_key_passes_per_90",
                ["chalkboard-stats-key-passes-per90"] = "key_passes_per_90",
                ["chalkboard-stats-chances-created-per90"] = "chances_created_per_90",
                ["chalkboard-stats-assists-per90"] = "assists_per_90",
                ["chalkboard-stats-clear-cut-chances-created"] = "clear_cut_chances_created",
                ["chalkboard-stats-headers-attempted-per90"] = "headers_attempted_per_90",
                ["chalkboard-stats-distance-covered-per90"] = "distance_covered_per_90",
                ["chalkboard-stats-dribbles-made-per90"] = "dribbles_made_per_90",
                ["chalkboard-stats-sprints-per90"] = "sprints_per_90",
                ["chalkboard-stats-headers-lost-per90"] = "headers_lost_per_90",
                ["chalkboard-stats-headers-won-per90"] = "headers_won_per_90",
                ["chalkboard-stats-key-headers-per90"] = "key_headers_per_90",
                ["chalkboard-stats-crosses-attempted-per90"] = "crosses_attempted_per_90",
                ["chalkboard-stats-crosses-completed-per90"] = "crosses_completed_per_90",
                ["chalkboard-stats-open-play-crosses-attempted-per90"] = "open_play_crosses_attempted_per_90",
                ["chalkboard-stats-open-play-crosses-completed-per90"] = "open_play_crosses_completed_per_90",
                ["chalkboard-stats-tackles-completed-per90"] = "tackles_completed_per_90",
                ["chalkboard-stats-pressures-completed-per90"] = "pressures_completed_per_90",
                ["chalkboard-stats-pressures-attempted-per90"] = "pressures_attempted_per_90",
                ["chalkboard-stats-blocks-per90"] = "blocks_per_90",
                ["chalkboard-stats-clearances-per90"] = "clearances_per_90",
                ["chalkboard-stats-interceptions-per90"] = "interceptions_per_90",
                ["chalkboard-stats-key-tackles-per90"] = "key_tackles_per_90",
                ["chalkboard-stats-shots-blocked-defending-per90"] = "shots_blocked_per_90",
                ["chalkboard-stats-shots-on-target-per90"] = "shots_on_target_per_90",
                ["chalkboard-stats-shots-outside-box-per90"] = "shots_outside_box_per_90",
                ["chalkboard-stats-free-kick-shots"] = "free_kick_shots",
                ["chalkboard-stats-shots-per90"] = "shots_per_90",
                ["chalkboard-stats-expected-goals-prevented-per90"] = "expected_goals_prevented_per_90",
                ["chalkboard-stats-save-ratio"] = "save_pct",
                ["chalkboard-stats-expected-save-percentage"] = "expected_save_pct",
                ["chalkboard-stats-mistakes-leading-to-goal"] = "mistakes_leading_to_goal",
                ["chalkboard-stats-dribbles-made"] = "dribbles_made",
                ["chalkboard-stats-headers-attempted"] = "headers_attempted",
                ["chalkboard-stats-distance-covered"] = "distance_covered",
                ["chalkboard-stats-tackle-completion-ratio"] = "tackle_completion_pct",
                ["chalkboard-stats-pass-completion-ratio"] = "pass_completion_pct",
                ["chalkboard-stats-converstion-rate"] = "conversion_rate",
                ["chalkboard-stats-shots"] = "shots",
                ["chalkboard-stats-shots-on-target"] = "shots_on_target",
                ["chalkboard-stats-shots-on-target-ratio"] = "shots_on_target_pct",
                ["chalkboard-stats-tackles-attempted"] = "tackles_attempted",
            };

        private static readonly HashSet<string> Excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "portrait-shortname",
            "portrait-shortname-no-border",
            "picked-position",
            "picked-role",
            "selection-column",
            "is-recommended",
            "recommendation",
            "recommendation-grade-only",
            "recommendation-or-scout",
            "recommendation-or-scout-text",
            "recommendation-short-text",
            "assistant-opinion-best-position",
            "assistant-opinion-best-role",
            "assistant-opinion-player-style",
            "assistant-opinion-current-ability",
            "assistant-opinion-potential-ability",
            "scout-opinion-current-ability",
            "scout-opinion-potential-ability",
            "scouted-best-position",
            "scouted-best-position-and-role",
            "scouted-best-position-and-role-and-widget",
            "scouted-best-role-ip",
            "scouted-best-role-oop",
            "view-scout-report",
            "inf",
            "inf-recruitment",
            "inf-team",
            "inf-team-viewonly",
            "club-icon-only",
            "club-icon-only-centre",
            "club-icon-only-small",
            "club-icon-name-small",
            "tactic-ability",
            "role-ability",
            "tactical-effectiveness-gauge",
            "promises-count",
            "ability-progress",
            "ability-progress-small",
            "current-ability",
            "potential-ability",
            "current-ability-stars",
            "potential-ability-stars",
            "condition-icon",
            "match-sharpness",
            "morale",
            "morale-icon-only",
            "fatigue-icon",
            "match-load",
            "match-load-large",
            "match-load-small",
            "training-load-large",
            "training-load-small",
            "form",
            "form-with-value",
            "injury",
            "injury-date",
            "injury-date-small",
            "injury-duration",
            "injury-duration-small",
            "injury-risklevel",
            "injury-susceptibility-small",
            "overall-injury-risk",
            "knowledge",
            "playing-time",
        };

        private static readonly Dictionary<string, string> SquadPathOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["club-division"] = "binding.Player.Club.Division.Name",
            ["preferred-foot"] = "binding.Player.footedness.preferredfootstring",
            ["left-foot"] = "binding.Player.footedness.leftfootednessstring",
            ["right-foot"] = "binding.Player.footedness.rightfootednessstring",
            // FM's stats-overall-appearances column binds overallappearances.SortValue,
            // which is a fixed-point encoded sort key (36 -> 2359296). The PersonReference
            // exposes OverallAppearances as a DynamicReference with a numeric PropertyValue.
            // binding.Player.Appearances does not exist on this row binding.
            ["stats-overall-appearances"] = "binding.Player.OverallAppearances.PropertyValue",
            ["overall-apps"] = "binding.Player.OverallAppearances.PropertyValue",
            ["appearances"] = "binding.Player.OverallAppearances.PropertyValue",
            ["apps"] = "binding.Player.OverallAppearances.PropertyValue",
            // Prefer the dynamic reference's numeric PropertyValue over SortValue sort keys;
            // RowCapture also has a row-scope fallback for EstimatedValue/ActualValue/DisplayValue.
            ["transfer-value"] = "binding.Player.TransferValueRange.PropertyValue",
            ["transfervalue"] = "binding.Player.TransferValueRange.PropertyValue",
            // Keep the original preset payroll path: binding.contextteamcontract.wage.SortValue.
        };

        private static readonly Dictionary<string, string> PlayerPathOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["preferred-foot"] = "binding.footedness.preferredfootstring",
            ["left-foot"] = "binding.footedness.leftfootednessstring",
            ["right-foot"] = "binding.footedness.rightfootednessstring",
            ["stats-overall-appearances"] = "binding.overallappearances.PropertyValue",
            ["overall-apps"] = "binding.overallappearances.PropertyValue",
            ["appearances"] = "binding.overallappearances.PropertyValue",
            ["apps"] = "binding.overallappearances.PropertyValue",
            ["transfer-value"] = "binding.transfervaluerange.PropertyValue",
            ["transfervalue"] = "binding.transfervaluerange.PropertyValue",
            // PlayerTableFactory's raw `binding.averagerating` resolves to a lazy reference
            // wrapper on Player Search rows and yields no scalar. The PersonReference exposes
            // the same numeric rating property used successfully by the squad view.
            ["average-rating"] = "binding.Player.OverallAverageRating.PropertyValue",
            ["average_rating"] = "binding.Player.OverallAverageRating.PropertyValue",
        };

        public static bool IsExcluded(string columnId)
        {
            return !string.IsNullOrEmpty(columnId) && Excluded.Contains(columnId.Trim());
        }

        /// <summary>Columns kept out of CSV output even when their bindings resolve.</summary>
        public static bool IsHardExcluded(string columnId)
        {
            if (string.IsNullOrEmpty(columnId)) return false;
            return columnId.Trim().Equals("playing-time", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryGetKey(string columnId, out string key)
        {
            key = null;
            if (string.IsNullOrEmpty(columnId)) return false;
            string col = columnId.Trim();
            if (Excluded.Contains(col)) return false;
            if (Keys.TryGetValue(col, out key)) return !string.IsNullOrEmpty(key);
            if (col.StartsWith("attribute-", StringComparison.OrdinalIgnoreCase))
            {
                key = "attribute_" + Snake(col.Substring("attribute-".Length));
                return true;
            }
            if (col.StartsWith("chalkboard-stats-", StringComparison.OrdinalIgnoreCase) ||
                col.StartsWith("stats-", StringComparison.OrdinalIgnoreCase) ||
                col.StartsWith("expected-", StringComparison.OrdinalIgnoreCase))
            {
                key = Snake(col
                    .Replace("chalkboard-stats-", "")
                    .Replace("stats-", "")
                    .Replace("-per90", "-per-90"));
                return key.Length > 0;
            }
            // Unknown UI/widget columns are dropped instead of exporting opaque IDs.
            return false;
        }

        public static string PathOverride(string kind, string columnId)
        {
            if (string.IsNullOrEmpty(columnId)) return null;
            var map = string.Equals(kind, TableCaptureSession.KindSquad, StringComparison.OrdinalIgnoreCase)
                ? SquadPathOverrides
                : string.Equals(kind, TableCaptureSession.KindPlayers, StringComparison.OrdinalIgnoreCase)
                    ? PlayerPathOverrides
                    : null;
            if (map != null && map.TryGetValue(columnId.Trim(), out var path)) return path;
            return null;
        }

        public static string HumanLabel(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            var parts = key.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(key.Length + 8);
            foreach (var part in parts)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (part.Length == 0) continue;
                if (part.Equals("xg", StringComparison.OrdinalIgnoreCase)) { sb.Append("xG"); continue; }
                if (part.Equals("xa", StringComparison.OrdinalIgnoreCase)) { sb.Append("xA"); continue; }
                if (part.Equals("pct", StringComparison.OrdinalIgnoreCase)) { sb.Append("%"); continue; }
                sb.Append(char.ToUpperInvariant(part[0]));
                if (part.Length > 1) sb.Append(part.Substring(1));
            }
            return sb.ToString();
        }

        private static string Snake(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 4);
            bool lastUnderscore = false;
            foreach (char raw in value)
            {
                char ch = char.ToLowerInvariant(raw);
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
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
    }
}
