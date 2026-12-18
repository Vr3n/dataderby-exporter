using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using DataDerby.Exporter.Core;
using Il2CppInterop.Runtime;
using SI.Bindable;
using UnityEngine;
using UnityEngine.UIElements;
using Panel = SI.Bindable.Panel;

namespace DataDerby.Exporter.Capture
{
    internal sealed class SelectedViewResult
    {
        public bool Found;
        public string Kind = "";
        public string SourceCollection = "";
        public string ViewName = "";
        public string ViewKey = "";
        public int HeaderCount;
        public readonly List<string> Columns = new List<string>();
        public readonly List<FieldDescriptor> Fields = new List<FieldDescriptor>();
        public readonly List<string> UnmappedColumns = new List<string>();
        public readonly List<string> FallbackFields = new List<string>();
        public string Warnings = "";
        public Dictionary<string, object> Diagnostics;

        public List<string> ColumnIds => Columns;
    }

    internal sealed class ViewCandidate
    {
        public StreamedTableViewSettingsCollection Collection;
        public string CollectionName = "";
        public string ViewName = "";
        public string ViewKey = "";
        public readonly List<string> Columns = new List<string>();
        public int Score;
    }

    /// <summary>
    /// Read-only access to FM27's first-party selected table views
    /// (StreamedTableViewSettingsCollection.GetLastSelectedTableView().TableConfig).
    /// Used to restrict squad/player exports to the columns the user selected and
    /// to map competition row slots to the selected competition view.
    /// </summary>
    internal static class SelectedViewResolver
    {
        private static readonly Dictionary<string, string> SquadAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unique-id"] = "uid",
            ["player-unique-id"] = "uid",
            ["portrait-name"] = "name",
            ["portrait-name-no-border"] = "name",
            ["portrait-shortname"] = "name",
            ["portrait-shortname-no-border"] = "name",
            ["name-no-border"] = "name",
            ["name-short"] = "name",
            ["inf-team"] = "team",
            ["inf-team-viewonly"] = "team",
            ["shirtnumber"] = "shirt_number",
            ["shirtnumberdropdown"] = "shirt_number",
            ["preferred-shirt-number"] = "shirt_number",
            ["nation-small"] = "nation",
            ["nation-small-no-border"] = "nation",
            ["nation-small-no-border-no-link"] = "nation",
            ["nation-flag"] = "nation",
            ["position-dropdown"] = "position",
            ["position-no-arrow"] = "position",
            ["picked-position"] = "position",
            ["overview-position"] = "position",
            ["contract-expiry-date"] = "contract_expiry",
            ["expires"] = "contract_expiry",
            ["expires-small"] = "contract_expiry",
            ["wage"] = "wage",
            ["context-team-wage"] = "wage",
            ["transfer-value"] = "transfer_value",
            ["playing-time"] = "playing_time",
            ["average-rating"] = "average_rating",
            ["stats-overall-appearances"] = "apps",
            ["overall-apps"] = "apps",
            ["appearances"] = "apps",
            ["apps"] = "apps",
            ["overall-goals"] = "goals",
            ["stats-overall-goals"] = "goals",
            ["goals"] = "goals",
            ["overall-assists"] = "assists",
            ["assists"] = "assists",
            ["stats-overall-assists"] = "assists",
            ["match-sharpness"] = "sharpness",
            ["condition-icon"] = "condition",
            ["match-load-large"] = "match_load",
            ["injury-date"] = "injury",
            ["injury-risklevel"] = "injury",
            ["morale-icon-only"] = "morale",
            ["contract-status"] = "contract_status",
            ["contract-type"] = "contract_type",
            ["contract-set-for-release"] = "contract_set_for_release",
            ["asking-price"] = "asking_price",
            ["transfer-status"] = "transfer_status",
            ["loan-status"] = "loan_status",
            ["context-team-contract-expiry-date"] = "context_contract_expiry",
            ["wage-after-tax"] = "wage_after_tax",
            ["context-team-wage-percentage-of-total-wage-bill"] = "wage_pct_total",
            ["expected-goals"] = "expected_goals",
            ["expected-assists"] = "expected_assists",
            ["non-penalty-expected-goals"] = "non_penalty_xg",
            ["expected-goals-per90"] = "xg_per90",
            ["expected-assists-per90"] = "xa_per90",
            ["non-penalty-expected-goals-per90"] = "npxg_per90",
            ["expected-goals-overperformance"] = "xg_overperformance",
            ["yellow-cards"] = "yellow_cards",
            ["stats-red-cards"] = "red_cards",
            ["stats-player-of-the-match"] = "player_of_match",
            ["stats-starting-appearances"] = "starting_apps",
            ["stats-minutes"] = "minutes",
            ["stats-games-won"] = "games_won",
            ["stats-games-drawn"] = "games_drawn",
            ["stats-games-lost"] = "games_lost",
            ["stats-penalties"] = "penalties_taken",
            ["stats-penalties-scored"] = "penalties_scored",
            ["stats-penalties-scored-ratio"] = "penalty_conversion",
            ["stats-minutes-per-game"] = "minutes_per_game",
            ["stats-minutes-per-goal"] = "minutes_per_goal",
            ["stats-points-won-per-game"] = "points_won_per_game",
            ["stats-last-match-rating"] = "last_match_rating",
            ["future-playing-time"] = "future_playing_time",
            ["actual-playing-time"] = "actual_playing_time",
            ["playing-time-happiness"] = "playing_time_happiness",
            ["game-win-ratio"] = "win_ratio",
            ["form"] = "form",
            ["form-with-value"] = "form",
            ["home-grown-status"] = "home_grown_status",
            ["right-foot"] = "right_foot",
            ["left-foot"] = "left_foot",
            ["preferred-foot"] = "preferred_foot",
            ["height"] = "height",
            ["age"] = "age",
            ["name"] = "name",
            ["position"] = "position",
            ["nation"] = "nation",
            ["club"] = "club",
            ["team"] = "team",
            ["wage-percentage-of-total-wage-bill"] = "wage_pct_total",
            ["chalkboard-stats-assists-per90"] = "assists_per90",
        };

        private static readonly Dictionary<string, string> PlayerAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unique-id"] = "uid",
            ["player-unique-id"] = "uid",
            ["portrait-name"] = "name",
            ["portrait-name-no-border"] = "name",
            ["portrait-shortname"] = "name",
            ["portrait-shortname-no-border"] = "name",
            ["name-nationality"] = "name",
            ["inf"] = "name",
            ["inf-team"] = "team",
            ["inf-team-viewonly"] = "team",
            ["club-icon-only"] = "club",
            ["club-player-search"] = "club",
            ["club-and-division"] = "club",
            ["club-and-division-three-letter-name"] = "club",
            ["shirtnumber"] = "shirt_number",
            ["nation-small"] = "nation",
            ["nation-small-no-border"] = "nation",
            ["nation-small-no-border-no-link"] = "nation",
            ["nation-flag"] = "nation",
            ["position-dropdown"] = "position",
            ["position-no-arrow"] = "position",
            ["portrait-name-position"] = "name",
            ["player-portrait-name-nationality"] = "name",
            ["club-division"] = "division",
            ["contract-status"] = "contract_status",
            ["contract-status-text"] = "contract_status",
            ["fpt"] = "playing_time",
            ["expires"] = "contract_expiry",
            ["expires-small"] = "contract_expiry",
            ["contract-expiry-date"] = "contract_expiry",
            ["context-team-contract-expiry-date"] = "context_contract_expiry",
            ["wage"] = "wage",
            ["context-team-wage"] = "wage",
            ["transfer-value"] = "transfer_value",
            ["asking-price"] = "asking_price",
            ["playing-time"] = "playing_time",
            ["average-rating"] = "average_rating",
            ["stats-overall-appearances"] = "apps",
            ["overall-apps"] = "apps",
            ["appearances"] = "apps",
            ["apps"] = "apps",
            ["overall-goals"] = "goals",
            ["goals"] = "goals",
            ["stats-overall-goals"] = "goals",
            ["overall-assists"] = "assists",
            ["assists"] = "assists",
            ["stats-overall-assists"] = "assists",
            ["nation-small-player-search"] = "nation",
            ["match-sharpness"] = "sharpness",
            ["condition-icon"] = "condition",
            ["morale"] = "morale",
            ["match-load-large"] = "match_load",
            ["injury"] = "injury",
            ["expected-goals"] = "expected_goals",
            ["expected-assists"] = "expected_assists",
            ["non-penalty-expected-goals"] = "non_penalty_xg",
            ["expected-goals-per90"] = "xg_per90",
            ["expected-assists-per90"] = "xa_per90",
            ["non-penalty-expected-goals-per90"] = "npxg_per90",
            ["expected-goals-overperformance"] = "xg_overperformance",
            ["yellow-cards"] = "yellow_cards",
            ["stats-red-cards"] = "red_cards",
            ["stats-player-of-the-match"] = "player_of_match",
            ["stats-starting-appearances"] = "starting_apps",
            ["stats-minutes"] = "minutes",
            ["stats-games-won"] = "games_won",
            ["stats-games-drawn"] = "games_drawn",
            ["stats-games-lost"] = "games_lost",
            ["stats-penalties"] = "penalties_taken",
            ["stats-penalties-scored"] = "penalties_scored",
            ["stats-penalties-scored-ratio"] = "penalty_conversion",
            ["stats-minutes-per-game"] = "minutes_per_game",
            ["stats-minutes-per-goal"] = "minutes_per_goal",
            ["stats-points-won-per-game"] = "points_won_per_game",
            ["stats-last-match-rating"] = "last_match_rating",
            ["future-playing-time"] = "future_playing_time",
            ["actual-playing-time"] = "actual_playing_time",
            ["playing-time-happiness"] = "playing_time_happiness",
            ["game-win-ratio"] = "win_ratio",
            ["form"] = "form",
            ["home-grown-status"] = "home_grown_status",
            ["right-foot"] = "right_foot",
            ["left-foot"] = "left_foot",
            ["preferred-foot"] = "preferred_foot",
            ["height"] = "height",
            ["age"] = "age",
            ["name"] = "name",
            ["position"] = "position",
            ["nation"] = "nation",
            ["club"] = "club",
            ["team"] = "team",
            ["wage-percentage-of-total-wage-bill"] = "wage_pct_total",
            ["chalkboard-stats-assists-per90"] = "assists_per90",
            ["form-with-value"] = "form",
            ["stats-conceded"] = "conceded",
            ["stats-clean-sheets"] = "clean_sheets",
        };

        /// <summary>Resolve and filter squad/player database export fields to selected view columns.</summary>
        public static SelectedViewResult ResolveForEditKind(string kind, IList<FieldDescriptor> presetFields, IList<OpenPanelInfo> matchedPanels)
        {
            var result = new SelectedViewResult { Kind = kind };
            if (presetFields == null || presetFields.Count == 0)
            {
                result.Diagnostics = new Dictionary<string, object> { ["found"] = false, ["error"] = "no preset fields" };
                return result;
            }
            int headerCount = 0;
            try { headerCount = CountPanelTableColumns(matchedPanels); } catch { }
            result.HeaderCount = headerCount;

            var candidates = EnumerateCollections();
            string[] nameTokens = kind == TableCaptureSession.KindSquad
                ? new[] { "team squad", "teamsquad", "squad", "tacticteamselection", "firstteam", "teamtable" }
                : new[] { "player search", "playersearch", "player database", "playerdatabase", "player", "recruitment", "search" };
            bool players = kind == TableCaptureSession.KindPlayers;

            ViewCandidate best = null;
            int bestScore = int.MinValue;
            var candidateDiags = new List<object>();
            foreach (var c in candidates)
            {
                if (c.Columns.Count == 0) continue;
                int score = 0;
                if (headerCount > 0)
                {
                    if (c.Columns.Count == headerCount) score += 120;
                    else if (Math.Abs(c.Columns.Count - headerCount) <= 2) score += 20;
                    else score -= Math.Min(60, Math.Abs(c.Columns.Count - headerCount));
                }
                string nameLower = ((c.CollectionName ?? "") + " " + (c.ViewName ?? "")).ToLowerInvariant();
                foreach (var tok in nameTokens)
                    if (nameLower.Contains(tok)) { score += 25; break; }
                // Names that clearly belong to another screen are penalised.
                if (!players && (nameLower.Contains("player search") || nameLower.Contains("playersearch") || nameLower.Contains("player database")))
                    score -= 60;
                if (players && (nameLower.Contains("tactics") || nameLower.Contains("squad report") || nameLower.Contains("teamsquad")))
                    score -= 30;
                int mapped = CountMappedColumns(c.Columns, presetFields, kind);
                score += Math.Min(80, mapped);
                if (mapped == 0) score -= 80;
                if (players && (nameLower.Contains("competition") || nameLower.Contains("draft"))) score -= 50;
                c.Score = score;
                if (candidateDiags.Count < 20)
                {
                    candidateDiags.Add(new Dictionary<string, object>
                    {
                        ["collection"] = c.CollectionName,
                        ["view"] = c.ViewName,
                        ["columns"] = c.Columns.Count,
                        ["score"] = score,
                        ["mappedPresetColumns"] = mapped
                    });
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    best = c;
                }
            }

            result.Diagnostics = new Dictionary<string, object>
            {
                ["kind"] = kind,
                ["found"] = best != null,
                ["headerColumnCount"] = headerCount,
                ["candidateCount"] = candidates.Count,
                ["selectedCollection"] = best?.CollectionName,
                ["selectedView"] = best?.ViewName,
                ["selectedColumnCount"] = best?.Columns.Count ?? 0,
                ["selectedScore"] = best?.Score ?? 0,
                ["candidates"] = candidateDiags,
                ["allCollectionNames"] = CollectionNames(candidates)
            };
            if (best == null)
            {
                result.Warnings = "no StreamedTableViewSettingsCollection with a selected view found";
                PlainLog.Warn("view", "selected view resolver kind=" + kind + " found no usable collection; headerCount=" + headerCount);
                return result;
            }

            result.Found = true;
            result.SourceCollection = best.CollectionName;
            result.ViewName = best.ViewName;
            result.ViewKey = best.ViewKey;
            result.Columns.AddRange(best.Columns);
            MapFields(result, best.Columns, presetFields, kind);

            result.Diagnostics["columns"] = new List<string>(result.Columns);
            result.Diagnostics["fields"] = FieldDiag(result.Fields, result.FallbackFields);
            result.Diagnostics["unmappedColumns"] = new List<string>(result.UnmappedColumns);
            result.Diagnostics["fallbackFieldCount"] = result.FallbackFields.Count;
            PlainLog.Info("view", "selected view kind=" + kind + " collection='" + best.CollectionName + "' view='" + best.ViewName +
                "' columns=" + best.Columns.Count + " mappedFields=" + result.Fields.Count + " fallback=" + result.FallbackFields.Count +
                " headers=" + headerCount + " score=" + best.Score);
            return result;
        }

        /// <summary>Resolve the selected view collection for each competition metric table.</summary>
        public static Dictionary<string, SelectedViewResult> ResolveCompetition(IList<TablePreset> tables, IList<OpenPanelInfo> panels)
        {
            var map = new Dictionary<string, SelectedViewResult>(StringComparer.OrdinalIgnoreCase);
            var candidates = EnumerateCollections();
            var allDiag = new List<object>();
            foreach (var c in candidates)
            {
                allDiag.Add(new Dictionary<string, object>
                {
                    ["collection"] = c.CollectionName,
                    ["view"] = c.ViewName,
                    ["columns"] = c.Columns.Count,
                    ["sample"] = c.Columns.Count > 0 ? string.Join(",", c.Columns.GetRange(0, Math.Min(8, c.Columns.Count))) : ""
                });
            }
            foreach (var table in tables ?? new List<TablePreset>())
            {
                if (table == null) continue;
                string key = table.Name ?? "table";
                string factory = table.Factory ?? "";
                int headerCount = 0;
                try { headerCount = CountPanelTableColumns(panels); } catch { }
                ViewCandidate best = null;
                int bestScore = int.MinValue;
                foreach (var c in candidates)
                {
                    int score = CompetitionCandidateScore(factory, table, c, headerCount);
                    if (score <= 0) continue;
                    if (score > bestScore) { bestScore = score; best = c; }
                }
                var r = new SelectedViewResult { Kind = "competition:" + key };
                r.HeaderCount = headerCount;
                r.Diagnostics = new Dictionary<string, object>
                {
                    ["found"] = best != null,
                    ["table"] = key,
                    ["factory"] = factory,
                    ["selectedCollection"] = best?.CollectionName,
                    ["selectedView"] = best?.ViewName,
                    ["selectedColumnCount"] = best?.Columns.Count ?? 0,
                    ["selectedScore"] = bestScore == int.MinValue ? 0 : bestScore,
                    ["headerColumnCount"] = headerCount,
                    ["allCollections"] = allDiag
                };
                if (best != null)
                {
                    r.Found = true;
                    r.SourceCollection = best.CollectionName;
                    r.ViewName = best.ViewName;
                    r.ViewKey = best.ViewKey;
                    r.Columns.AddRange(best.Columns);
                    r.Diagnostics["columns"] = new List<string>(r.Columns);
                    PlainLog.Info("view", "competition selected view table=" + key + " collection='" + best.CollectionName + "' view='" + best.ViewName +
                        "' columns=" + best.Columns.Count + " (" + string.Join(",", best.Columns) + ") score=" + bestScore);
                }
                map[key] = r;
            }
            return map;
        }

        private static int CompetitionCandidateScore(string factory, TablePreset table, ViewCandidate c, int headerCount)
        {
            if (c == null || c.Columns.Count == 0) return 0;
            string f = factory.ToLowerInvariant();
            string name = ((c.CollectionName ?? "") + " " + (c.ViewName ?? "")).ToLowerInvariant();
            var norm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in c.Columns) norm.Add(NormalizeColumn(col));
            bool hasPlayer = norm.Contains("player");
            bool hasTeam = norm.Contains("team");
            bool hasStat = norm.Contains("statvalue");
            bool hasValue = norm.Contains("value");
            bool hasContext = norm.Contains("contextvalue");
            bool hasXg = norm.Contains("xg") || norm.Contains("xgp") || norm.Contains("xgposition");
            bool hasLeague = norm.Contains("gamesplayed") && norm.Contains("points");

            int score = 0;
            if (f.Contains("xgestages") || f.Contains("xgstage"))
            {
                if (!hasXg) return 0;
                score += 80;
                if (name.Contains("xg")) score += 40;
                if (name.Contains("teamstats") || name.Contains("playerstats")) score -= 60;
            }
            else if (f.Contains("teamstats"))
            {
                if (!(hasValue && hasContext && !hasPlayer && !hasXg)) return 0;
                score += 80;
                if (name.Contains("teamstats") || name.Contains("team stats")) score += 50;
                if (name.Contains("player")) score -= 60;
            }
            else if (f.Contains("playerstats"))
            {
                if (!(hasPlayer && hasStat && !hasXg)) return 0;
                score += 80;
                if (name.Contains("playerstats") || name.Contains("player stats")) score += 50;
                if (name.Contains("teamstats")) score -= 60;
            }
            else if (f.Contains("leaguetable"))
            {
                if (!hasLeague || hasXg) return 0;
                score += 80;
                if (name.Contains("leaguetable") || name.Contains("league table")) score += 45;
                if (name.Contains("xg")) score -= 80;
                if (name.Contains("teamstats") || name.Contains("playerstats")) score -= 60;
            }
            else
            {
                return 0;
            }

            // How much of the curated preset column set is present in this view.
            int expected = 0, matched = 0;
            foreach (var field in table.Fields ?? new List<FieldDescriptor>())
            {
                string fc = field?.Column ?? "";
                if (string.IsNullOrEmpty(fc) || fc.StartsWith("derived:", StringComparison.OrdinalIgnoreCase)) continue;
                expected++;
                if (norm.Contains(NormalizeColumn(fc))) matched++;
            }
            if (expected > 0) score += (int)(50.0 * matched / expected);
            if (headerCount > 0)
            {
                if (c.Columns.Count == headerCount) score += 25;
                else if (Math.Abs(c.Columns.Count - headerCount) <= 2) score += 10;
            }
            return score;
        }

        private static List<ViewCandidate> EnumerateCollections()
        {
            var result = new List<ViewCandidate>();
            try
            {
                var found = Resources.FindObjectsOfTypeAll(Il2CppType.Of<StreamedTableViewSettingsCollection>());
                if (found == null) return result;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var obj in found)
                {
                    StreamedTableViewSettingsCollection col = null;
                    try { col = obj?.TryCast<StreamedTableViewSettingsCollection>(); } catch { }
                    if (col == null) continue;
                    string name = "";
                    try { name = col.name ?? ""; } catch { }
                    if (string.IsNullOrEmpty(name)) continue;
                    StreamedTableView view = null;
                    try { view = col.GetLastSelectedTableView(); } catch { }
                    if (view == null) continue;
                    var cand = new ViewCandidate
                    {
                        Collection = col,
                        CollectionName = name,
                        ViewName = SafeViewName(view),
                        ViewKey = SafeViewKey(view)
                    };
                    try
                    {
                        var cfg = view.TableConfig;
                        if (cfg != null)
                        {
                            for (int i = 0; i < cfg.Count; i++)
                            {
                                var cc = cfg[i];
                                if (cc == null) continue;
                                string id = "";
                                try { id = cc.ColumnID ?? ""; } catch { }
                                if (!string.IsNullOrEmpty(id)) cand.Columns.Add(id);
                            }
                        }
                    }
                    catch { }
                    string sig = name + "|" + cand.ViewName + "|" + string.Join(",", cand.Columns);
                    if (!seen.Add(sig)) continue;
                    result.Add(cand);
                }
            }
            catch (Exception ex)
            {
                PlainLog.Warn("view", "EnumerateCollections failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            return result;
        }

        private static List<string> CollectionNames(List<ViewCandidate> candidates)
        {
            var names = new List<string>();
            foreach (var c in candidates)
            {
                if (names.Count >= 80) break;
                names.Add(c.CollectionName + " :: " + c.ViewName + " [" + c.Columns.Count + "]");
            }
            return names;
        }

        private static string SafeViewName(StreamedTableView view)
        {
            if (view == null) return "";
            try
            {
                if (!string.IsNullOrWhiteSpace(view.SerialisedName)) return view.SerialisedName.Trim();
            }
            catch { }
            try
            {
                var tid = view.ViewName;
                if (tid.IsValid)
                {
                    if (!string.IsNullOrWhiteSpace(tid.Text)) return tid.Text.Trim();
                }
            }
            catch { }
            return "";
        }

        private static string SafeViewKey(StreamedTableView view)
        {
            try { return view?.SerialisedName ?? ""; } catch { return ""; }
        }

        private static int CountPanelTableColumns(IList<OpenPanelInfo> panels)
        {
            if (panels == null || panels.Count == 0) return 0;
            int best = 0;
            foreach (var p in panels)
            {
                if (p?.Root == null) continue;
                int count = CountInElement(p.Root);
                if (count > best) best = count;
            }
            return best;
        }

        private static int CountInElement(VisualElement root)
        {
            if (root == null) return 0;
            int count = 0;
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 30000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    bool isHeader = false, isColumn = false;
                    try { isHeader = el.ClassListContains("streamed-table__header"); } catch { }
                    if (isHeader)
                    {
                        try { isColumn = el.ClassListContains("streamed-table__column"); } catch { }
                        if (isColumn) count++;
                    }
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null;
                        try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            return count;
        }

        public static string NormalizeColumn(string col)
        {
            if (string.IsNullOrEmpty(col)) return "";
            string s = col.Trim().ToLowerInvariant();
            int colon = s.IndexOf(':');
            if (colon >= 0) s = s.Substring(colon + 1);
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            }
            return sb.ToString();
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Trim().ToLowerInvariant();
            if (p.StartsWith("binding.")) p = p.Substring(8);
            bool changed = true;
            while (changed)
            {
                changed = false;
                if (p.StartsWith("player.")) { p = p.Substring(7); changed = true; }
                else if (p.StartsWith("person.")) { p = p.Substring(7); changed = true; }
            }
            if (p.EndsWith(".sortvalue")) p = p.Substring(0, p.Length - 10);
            return p;
        }

        private static Dictionary<string, FieldDescriptor> BuildPresetLookup(IList<FieldDescriptor> fields, out Dictionary<string, FieldDescriptor> byKey)
        {
            var byColumn = new Dictionary<string, FieldDescriptor>(StringComparer.OrdinalIgnoreCase);
            byKey = new Dictionary<string, FieldDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fields ?? new List<FieldDescriptor>())
            {
                if (f == null || string.IsNullOrEmpty(f.Key)) continue;
                if (!byKey.ContainsKey(f.Key)) byKey[f.Key] = f;
                string col = f.Column ?? "";
                if (string.IsNullOrEmpty(col)) continue;
                string norm = NormalizeColumn(col);
                if (!string.IsNullOrEmpty(norm) && !byColumn.ContainsKey(norm)) byColumn[norm] = f;
            }
            return byColumn;
        }

        private static int CountMappedColumns(List<string> columns, IList<FieldDescriptor> fields, string kind)
        {
            var byColumn = BuildPresetLookup(fields, out var byKey);
            var alias = kind == TableCaptureSession.KindSquad ? SquadAliases : PlayerAliases;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int mapped = 0;
            foreach (var col in columns)
            {
                string n = NormalizeColumn(col);
                if (byColumn.TryGetValue(n, out var f)) { mapped++; used.Add(f.Key); continue; }
                if (alias.TryGetValue(col ?? "", out var key) && byKey.ContainsKey(key)) { mapped++; used.Add(key); continue; }
                if (TryMapByPath(col, fields, out var pf)) { mapped++; used.Add(pf.Key); }
            }
            return mapped;
        }

        private static bool TryMapByPath(string columnId, IList<FieldDescriptor> fields, out FieldDescriptor field)
        {
            field = null;
            if (string.IsNullOrEmpty(columnId) || fields == null) return false;
            if (!ColumnCatalog.BestPath.TryGetValue(columnId, out var sortPath) || string.IsNullOrEmpty(sortPath)) return false;
            string target = NormalizePath(sortPath);
            if (string.IsNullOrEmpty(target)) return false;
            FieldDescriptor match = null;
            int count = 0;
            foreach (var f in fields)
            {
                if (f == null || string.IsNullOrEmpty(f.Key) || string.IsNullOrEmpty(f.Path)) continue;
                string p = NormalizePath(f.Path);
                if (string.IsNullOrEmpty(p)) continue;
                bool same = p.Equals(target, StringComparison.OrdinalIgnoreCase);
                if (!same && (p.EndsWith("." + target, StringComparison.OrdinalIgnoreCase) || target.EndsWith("." + p, StringComparison.OrdinalIgnoreCase)))
                {
                    // Only accept suffix equivalence for reasonably specific paths.
                    int dots = Math.Min(p.Split('.').Length, target.Split('.').Length);
                    same = dots >= 2;
                }
                if (same)
                {
                    match = f;
                    count++;
                    if (count > 1) break;
                }
            }
            if (count == 1) { field = match; return true; }
            return false;
        }

        private static void MapFields(SelectedViewResult result, List<string> columns, IList<FieldDescriptor> presetFields, string kind)
        {
            var byColumn = BuildPresetLookup(presetFields, out var byKey);
            var alias = kind == TableCaptureSession.KindSquad ? SquadAliases : PlayerAliases;
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skippedDiag = new List<string>();
            foreach (var col in columns)
            {
                if (string.IsNullOrEmpty(col)) continue;
                if (AnalysisColumns.IsHardExcluded(col))
                {
                    skippedDiag.Add(col + ":excluded");
                    continue;
                }

                string norm = NormalizeColumn(col);
                string aliasKey = null;
                alias.TryGetValue(col, out aliasKey);
                FieldDescriptor source = null;
                if (byColumn.TryGetValue(norm, out var exact)) { source = exact; }
                else if (!string.IsNullOrEmpty(aliasKey) && byKey.TryGetValue(aliasKey, out var aliased)) { source = aliased; }
                else if (TryMapByPath(col, presetFields, out var pathMapped)) { source = pathMapped; }

                // Resolve the canonical analysis key through the column mapping, the
                // preset source column/key, or the alias target. UI/widget columns are
                // only dropped when they do not map to a canonical concept, or when
                // that canonical concept was already emitted from an earlier column.
                string outputKey = null;
                if (!AnalysisColumns.TryGetKey(col, out outputKey) || string.IsNullOrEmpty(outputKey))
                {
                    outputKey = null;
                    if (source != null)
                    {
                        if (AnalysisColumns.TryGetKey(source.Column ?? "", out var sourceColumnKey) && !string.IsNullOrEmpty(sourceColumnKey))
                            outputKey = sourceColumnKey;
                        else if (AnalysisColumns.TryGetKey(source.Key ?? "", out var sourceKey) && !string.IsNullOrEmpty(sourceKey))
                            outputKey = sourceKey;
                    }
                    if (string.IsNullOrEmpty(outputKey) && !string.IsNullOrEmpty(aliasKey))
                    {
                        if (AnalysisColumns.TryGetKey(aliasKey, out var aliasMappedKey) && !string.IsNullOrEmpty(aliasMappedKey))
                            outputKey = aliasMappedKey;
                    }
                }
                if (string.IsNullOrEmpty(outputKey))
                {
                    skippedDiag.Add(col + (AnalysisColumns.IsExcluded(col) ? ":ui-only" : ":not-analysis"));
                    continue;
                }
                if (!usedKeys.Add(outputKey))
                {
                    skippedDiag.Add(col + ":duplicate-concept");
                    continue;
                }

                string pathOverride = AnalysisColumns.PathOverride(kind, col);
                FieldDescriptor emitted;
                if (source != null)
                {
                    emitted = Clone(source);
                    emitted.Column = col;
                    emitted.Key = outputKey;
                    emitted.Label = AnalysisColumns.HumanLabel(outputKey);
                    if (!string.IsNullOrEmpty(pathOverride)) emitted.Path = pathOverride;
                }
                else
                {
                    string path = null;
                    try { ColumnCatalog.BestPath.TryGetValue(col, out path); } catch { }
                    if (!string.IsNullOrEmpty(pathOverride)) path = pathOverride;
                    if (string.IsNullOrEmpty(path))
                    {
                        usedKeys.Remove(outputKey);
                        skippedDiag.Add(col + ":unresolved-path");
                        continue;
                    }
                    emitted = new FieldDescriptor
                    {
                        Key = outputKey,
                        Label = AnalysisColumns.HumanLabel(outputKey),
                        Column = col,
                        Factory = "selected_view",
                        Path = path,
                        Tier = "derived",
                        Group = "analysis"
                    };
                    result.UnmappedColumns.Add(col);
                    result.FallbackFields.Add(col);
                }
                result.Fields.Add(emitted);
            }
            result.Diagnostics = result.Diagnostics ?? new Dictionary<string, object>();
            result.Diagnostics["skippedColumns"] = skippedDiag;
        }

        private static List<object> FieldDiag(List<FieldDescriptor> fields, List<string> fallback)
        {
            var list = new List<object>();
            foreach (var f in fields)
            {
                list.Add(new Dictionary<string, object>
                {
                    ["column"] = f.Column ?? "",
                    ["key"] = f.Key ?? "",
                    ["label"] = f.Label ?? "",
                    ["path"] = f.Path ?? "",
                    ["tier"] = f.Tier ?? ""
                });
            }
            return list;
        }

        private static FieldDescriptor Clone(FieldDescriptor f)
        {
            return new FieldDescriptor
            {
                Key = f.Key,
                Label = f.Label,
                Column = f.Column,
                Factory = f.Factory,
                Path = f.Path,
                Tier = f.Tier,
                Unit = f.Unit,
                Group = f.Group,
                NumberFormat = f.NumberFormat
            };
        }

        private static string SafeKeyPart(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in (s ?? "").ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(ch);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }

        private static string PrettifyColumn(string col)
        {
            if (string.IsNullOrEmpty(col)) return "";
            string s = col;
            int colon = s.IndexOf(':');
            if (colon >= 0) s = s.Substring(colon + 1);
            var sb = new StringBuilder(s.Length + 4);
            bool upperNext = true;
            foreach (char ch in s)
            {
                if (ch == '-' || ch == '_' || ch == ' ')
                {
                    if (sb.Length > 0 && sb[sb.Length - 1] != ' ') sb.Append(' ');
                    upperNext = true;
                }
                else
                {
                    sb.Append(upperNext ? char.ToUpperInvariant(ch) : ch);
                    upperNext = false;
                }
            }
            return sb.ToString();
        }
    }
}
