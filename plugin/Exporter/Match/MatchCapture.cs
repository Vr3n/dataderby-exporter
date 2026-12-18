using System;
using System.Collections.Generic;
using System.Globalization;
using DataDerby.Exporter.Binding;
using DataDerby.Exporter.Capture;
using DataDerby.Exporter.Core;
using FM.Match;
using Il2CppInterop.Runtime;
using SI.Bindable;
using SI.Match;
using UnityEngine;

namespace DataDerby.Exporter
{
    /// <summary>
    /// Main-thread match capture. Starts on the frame after full time (or from a
    /// manual command), reads managed header + binding contexts over bounded
    /// frames, then freezes plain rows/document data for the background worker.
    /// </summary>
    internal sealed class MatchFinalizeSession
    {
        public bool Manual;
        public string CommandId = "";
        public string ResultId = "";
        public bool Started;
        public bool Done;
        public void Cancel()
        {
            try { _homeQuery?.Cancel(); } catch { }
            try { _awayQuery?.Cancel(); } catch { }
        }
        public bool HadError;
        public string ErrorCode;
        public string ErrorMessage;
        public ExportDocument Document;
        public Dictionary<string, object> Diagnostics = new Dictionary<string, object>();
        public Dictionary<string, int> RowCounts = new Dictionary<string, int>();
        public bool Partial;
        public string SaveKey = "default";

        private ExporterPreset _preset;
        private BindingSubsystem _bindings;
        private IReadOnlyNode _root;
        private MatchSessionSnapshot _events;
        private BindingScopeQuery _homeQuery;
        private BindingScopeQuery _awayQuery;
        private DateTime _startedUtc;
        private bool _controllerFound;
        private bool _managedStateRead;
        private bool _isFinished;
        private string _matchPeriod;
        private int? _timeSlice;
        private int? _clockMinutes;
        private int? _clockSeconds;
        private int? _addedMinutes;
        private int? _homeGoals;
        private int? _awayGoals;
        private readonly Dictionary<string, object> _scoreboard = new Dictionary<string, object>();
        private readonly Dictionary<string, object> _teamInfo = new Dictionary<string, object>();
        private List<Dictionary<string, object?>> _playerRows;
        private int _playerScopeRows;
        private string _gameDate;
        private string _dateSource;
        private SaveInfo _save = new SaveInfo { Key = "default", Name = "unknown" };
        private string _saveSource;
        private string _teamSource = "unavailable";

        private static readonly string[] DefaultTeamInfoPaths =
        {
            "HomeTeam.Name", "HomeTeam.IsHuman", "AwayTeam.Name", "AwayTeam.IsHuman"
        };

        private static readonly string[] DefaultScoreboard =
        {
            "MatchTime", "MatchStatePeriod", "MatchHomeScore", "MatchAwayScore",
            "MatchInjuryTime", "MatchCurrentTimeSlice", "MatchIsLive", "IsInExtraTime"
        };

        public static MatchPlaybackController FindLiveController()
        {
            try
            {
                var type = Il2CppType.Of<FMMatchUIComponent>();
                var found = Resources.FindObjectsOfTypeAll(type);
                if (found != null)
                {
                    for (int i = 0; i < found.Length; i++)
                    {
                        try
                        {
                            var ui = found[i]?.TryCast<FMMatchUIComponent>();
                            if (ui == null) continue;
                            bool active = false;
                            try { active = ui.gameObject != null && ui.gameObject.activeInHierarchy; } catch { }
                            if (!active) continue;
                            var controller = ui.m_controller;
                            if (controller != null) return controller;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            try
            {
                var found = Resources.FindObjectsOfTypeAll(Il2CppType.Of<MatchPlaybackController>());
                if (found != null)
                {
                    for (int i = 0; i < found.Length; i++)
                    {
                        try
                        {
                            var c = found[i]?.TryCast<MatchPlaybackController>();
                            if (c == null) continue;
                            bool active = false;
                            try { active = c.gameObject != null && c.gameObject.activeInHierarchy; } catch { }
                            if (!active) continue;
                            try { if (c.Match != null) return c; } catch { return c; }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return null;
        }

        public static Dictionary<string, object> GetLiveStatus()
        {
            var d = new Dictionary<string, object>();
            try
            {
                var controller = FindLiveController();
                d["controllerFound"] = controller != null;
                if (controller != null)
                {
                    try { d["isFinished"] = controller.IsFinished; } catch { }
                    try { d["isPausedLocally"] = controller.IsPausedLocally; } catch { }
                    try { d["matchKickedOff"] = controller.MatchKickedOff; } catch { }
                    try
                    {
                        var match = controller.Match;
                        if (match != null)
                        {
                            try { d["matchPeriod"] = match.MatchPeriod.ToString(); } catch { }
                            try { d["timeSlice"] = match.CurrentTimeSlice; } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                d["error"] = ex.GetType().Name + ": " + ex.Message;
            }
            return d;
        }

        public bool Start(string commandId, string resultId, ExporterPreset preset, bool manual, bool freezeBuffers, MatchSessionSnapshot existingEvents = null)
        {
            CommandId = commandId ?? "";
            ResultId = resultId ?? "";
            Manual = manual;
            _preset = preset ?? new ExporterPreset();
            _startedUtc = DateTime.UtcNow;
            try
            {
                _bindings = BindingQuery.FindSubsystem();
                _root = BindingQuery.RootNode(_bindings);
                _events = existingEvents ?? MatchSession.BeginFinalize(freezeBuffers);

                ReadManagedState();
                ReadBindingMetadata();

                if (Manual && !_controllerFound && !HasAnyScoreboardData())
                {
                    return Fatal("NO_MATCH", "No live match controller or Match scoreboard binding is available.");
                }
                if (!Manual && !_controllerFound && !HasAnyScoreboardData() && (_events == null || _events.Events.Count == 0))
                {
                    return Fatal("NO_MATCH", "Match finalize requested but no live match state, scoreboard or buffered events are available.");
                }

                if (_bindings != null && _root != null && _preset.Match != null)
                {
                    _homeQuery = StartStatsQuery(true);
                    _awayQuery = StartStatsQuery(false);
                }
                ReadExistingPlayerRows();
                Started = true;
                PollQueries();
                return true;
            }
            catch (Exception ex)
            {
                return Fatal("MATCH_START_FAILED", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private bool Fatal(string code, string message)
        {
            HadError = true;
            ErrorCode = code;
            ErrorMessage = message;
            Done = true;
            Diagnostics["errorCode"] = code;
            Diagnostics["errorMessage"] = message;
            return false;
        }

        private BindingScopeQuery StartStatsQuery(bool home)
        {
            try
            {
                var fields = new List<BindingFieldSpec>();
                if (_preset.Match?.TeamStatFields != null)
                {
                    foreach (var f in _preset.Match.TeamStatFields)
                    {
                        if (string.IsNullOrEmpty(f)) continue;
                        fields.Add(new BindingFieldSpec { Key = f, Path = "t.Stats." + f });
                    }
                }
                if (fields.Count == 0) fields.Add(new BindingFieldSpec { Key = "TotalShots", Path = "t.Stats.TotalShots" });
                var contexts = new Dictionary<string, object> { ["isHomeTeam"] = home };
                var query = new BindingScopeQuery();
                query.StallMs = 500;
                if (!query.Start(_bindings, "Match", "t", contexts, fields, 4000))
                {
                    Diagnostics["statsQueryStartError"] = query.Error ?? "stats query did not start";
                    query.Cancel();
                    return null;
                }
                return query;
            }
            catch (Exception ex)
            {
                Diagnostics["statsQueryStartError"] = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        private void ReadManagedState()
        {
            try
            {
                var controller = FindLiveController();
                _controllerFound = controller != null;
                if (controller == null) return;
                try { _isFinished = controller.IsFinished; } catch { }
                try
                {
                    var match = controller.Match;
                    if (match == null) return;
                    try { _matchPeriod = match.MatchPeriod.ToString(); } catch { }
                    try { _timeSlice = match.CurrentTimeSlice; } catch { }
                    try
                    {
                        var state = match.m_matchState;
                        _homeGoals = (int)state.HomeGoals;
                        _awayGoals = (int)state.AwayGoals;
                        _clockMinutes = (int)state.ClockMinutes;
                        _clockSeconds = (int)state.ClockSeconds;
                        _addedMinutes = state.InjuryTime;
                        try { _timeSlice = state.TimeSlice; } catch { }
                        _managedStateRead = true;
                    }
                    catch { _managedStateRead = false; }
                }
                catch { _managedStateRead = false; }
            }
            catch { _managedStateRead = false; }
        }

        private void ReadBindingMetadata()
        {
            if (_root != null)
            {
                _gameDate = GameContextReader.ReadGameDate(_root, out _dateSource);
                _save = GameContextReader.ReadSave(_root, out _saveSource);
                SaveKey = string.IsNullOrWhiteSpace(_save.Key) ? "default" : _save.Key;
                ReadScoreboardFromBindings();
                ReadTeamInfoFromBindings();
            }
            else
            {
                _gameDate = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _dateSource = "utc-fallback";
                _save = new SaveInfo { Key = "default", Name = "unknown" };
                _saveSource = "default";
            }
        }

        private void ReadScoreboardFromBindings()
        {
            _scoreboard.Clear();
            var configured = _preset.Match?.ScoreboardPaths;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (configured != null)
            {
                foreach (var kv in configured)
                    if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value)) map[kv.Key] = kv.Value;
            }
            if (map.Count == 0)
            {
                map["clock"] = "MatchTime";
                map["period"] = "MatchStatePeriod";
                map["homeScore"] = "MatchHomeScore";
                map["awayScore"] = "MatchAwayScore";
                map["addedMinutes"] = "MatchInjuryTime";
                map["timeSlice"] = "MatchCurrentTimeSlice";
                map["live"] = "MatchIsLive";
                map["extraTime"] = "IsInExtraTime";
            }

            string scoreboardParentPath = null;
            try
            {
                string clockName = map.TryGetValue("clock", out var cn) ? cn : "MatchTime";
                var clockNode = FindFirstNodeNamed(_root, clockName, 6, 6000);
                if (clockNode != null)
                {
                    var parent = clockNode.Parent;
                    if (parent != null) scoreboardParentPath = BindingQuery.BuildPath(parent, _root);
                }
            }
            catch { }

            foreach (var kv in map)
            {
                string nodeName = kv.Value;
                object value = null;
                if (!string.IsNullOrEmpty(scoreboardParentPath))
                    value = BindingQuery.ReadExistingValue(_root, scoreboardParentPath + "." + nodeName);
                if (value == null) value = BindingQuery.ReadExistingValue(_root, "Match." + nodeName);
                if (value == null) value = BindingQuery.ReadExistingValue(_root, nodeName);
                if (value != null) _scoreboard[kv.Key] = value;
            }
            Diagnostics["scoreboardParent"] = scoreboardParentPath ?? "";
        }

        private static IReadOnlyNode FindFirstNodeNamed(IReadOnlyNode root, string name, int maxDepth, int maxNodes)
        {
            if (root == null || string.IsNullOrEmpty(name)) return null;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            void EnqueueChildren(IReadOnlyNode parent, int depth)
            {
                try
                {
                    var child = parent.FirstChild;
                    var guard = 0;
                    while (child != null && guard++ < 256)
                    {
                        queue.Enqueue((child, depth));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            EnqueueChildren(root, 1);
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                try { if (string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase)) return node; } catch { }
                if (depth < maxDepth) EnqueueChildren(node, depth + 1);
            }
            return null;
        }

        private void ReadTeamInfoFromBindings()
        {
            _teamInfo.Clear();
            var configured = _preset.Match?.TeamInfoPaths;
            var paths = new List<string>();
            if (configured != null)
                foreach (var p in configured) if (!string.IsNullOrEmpty(p)) paths.Add(p);
            foreach (var p in DefaultTeamInfoPaths)
                if (!paths.Contains(p)) paths.Add(p);

            foreach (var p in paths)
            {
                object value = null;
                try
                {
                    value = BindingQuery.ReadExistingValue(_root, "Match." + p);
                    if (value == null) value = BindingQuery.ReadExistingValue(_root, p);
                }
                catch { }
                if (value != null) _teamInfo[p] = value;
            }
            if (_teamInfo.Count > 0) _teamSource = "binding";
        }

        private object FindTeamInfo(string suffix)
        {
            foreach (var kv in _teamInfo)
            {
                if (string.Equals(kv.Key, suffix, StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        private bool HasAnyScoreboardData()
        {
            return _scoreboard.Count > 0 || _teamInfo.Count > 0 || _managedStateRead;
        }

        private void ReadExistingPlayerRows()
        {
            _playerRows = new List<Dictionary<string, object?>>();
            _playerScopeRows = 0;
            if (_root == null) return;
            var fields = _preset.Match?.PlayerFields;
            if (fields == null || fields.Count == 0) return;
            var listNode = BindingQuery.ReadExistingNode(_root, "Match.PlayerMatchStats");
            if (listNode == null) listNode = BindingQuery.ReadExistingNode(_root, "PlayerMatchStats");
            if (listNode == null)
            {
                Diagnostics["playerRowsNote"] = "Match.PlayerMatchStats node not present in binding tree";
                return;
            }

            // Levels 1..3 below the list node; pick the first level whose nodes yield fields.
            int candidateVisited = 0;
            for (int targetDepth = 1; targetDepth <= 3; targetDepth++)
            {
                var levelNodes = NodesAtDepth(listNode, targetDepth, 48, ref candidateVisited);
                if (levelNodes.Count == 0) continue;
                var rows = new List<Dictionary<string, object?>>();
                int rowsWithStructure = 0;
                foreach (var candidate in levelNodes)
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var f in fields) if (f != null && !string.IsNullOrEmpty(f.Key)) dict[f.Key] = null;
                    int structural = 0;
                    int nonNull = 0;
                    foreach (var f in fields)
                    {
                        if (f == null || string.IsNullOrEmpty(f.Key)) continue;
                        try
                        {
                            var node = ResolvePlayerFieldNode(candidate, f.Path);
                            if (node != null)
                            {
                                structural++;
                                object v = BindingQuery.ReadNodeValue(node);
                                if (v != null) { dict[f.Key] = v; nonNull++; }
                            }
                        }
                        catch { }
                    }
                    if (structural > 0)
                    {
                        rowsWithStructure++;
                        if (nonNull > 0) rows.Add(dict);
                    }
                }
                if (rows.Count > 64) rows = rows.GetRange(0, 64);
                if (rows.Count > 0)
                {
                    _playerRows = rows;
                    _playerScopeRows = rowsWithStructure;
                    Diagnostics["playerRowsDepth"] = targetDepth;
                    return;
                }
            }
        }

        private static List<IReadOnlyNode> NodesAtDepth(IReadOnlyNode root, int targetDepth, int maxNodes, ref int visited)
        {
            var result = new List<IReadOnlyNode>();
            if (root == null) return result;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0 && result.Count < maxNodes && visited < 512)
            {
                var (node, depth) = queue.Dequeue();
                visited++;
                if (depth >= targetDepth) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 128)
                    {
                        if (depth + 1 == targetDepth) result.Add(child);
                        else queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return result;
        }

        private static IReadOnlyNode ResolvePlayerFieldNode(IReadOnlyNode scopeNode, string fieldPath)
        {
            if (scopeNode == null) return null;
            string rel = RowCapture.StripBindingPrefix(fieldPath ?? "");
            if (string.IsNullOrEmpty(rel)) return null;
            string nodeName = null;
            try { nodeName = scopeNode.Name; } catch { }
            var candidates = new List<string>(3);
            int dot = rel.IndexOf('.');
            string first = dot >= 0 ? rel.Substring(0, dot) : rel;
            if (!string.IsNullOrEmpty(nodeName) && nodeName.Equals(first, StringComparison.OrdinalIgnoreCase) && dot >= 0)
                candidates.Add(rel.Substring(dot + 1));
            candidates.Add(rel);
            foreach (var c in candidates)
            {
                var n = BindingQuery.ReadRelativeNode(scopeNode, c);
                if (n != null) return n;
            }
            return null;
        }

        /// <summary>Poll stats scopes on the current frame; builds the doc once both are done.</summary>
        public void Tick()
        {
            if (!Started || Done || HadError) return;
            try
            {
                if (_homeQuery != null && !_homeQuery.Done) _homeQuery.Poll();
                if (_awayQuery != null && !_awayQuery.Done) _awayQuery.Poll();
                bool homeDone = _homeQuery == null || _homeQuery.Done;
                bool awayDone = _awayQuery == null || _awayQuery.Done;
                if (homeDone && awayDone) PollQueries();
            }
            catch (Exception ex)
            {
                PlainLog.Error("match", "finalize tick failed: " + ex.Message, ex);
                try { Complete(); } catch { }
            }
        }

        private void PollQueries()
        {
            if (Done) return;
            bool homeDone = _homeQuery == null || _homeQuery.Done;
            bool awayDone = _awayQuery == null || _awayQuery.Done;
            if (homeDone && awayDone) Complete();
        }

        private void Complete()
        {
            if (Done) return;
            try
            {
                Document = BuildDocument();
                Done = true;
            }
            catch (Exception ex)
            {
                HadError = true;
                ErrorCode = "MATCH_BUILD_FAILED";
                ErrorMessage = ex.GetType().Name + ": " + ex.Message;
                Done = true;
                Diagnostics["errorCode"] = ErrorCode;
                Diagnostics["errorMessage"] = ErrorMessage;
                PlainLog.Error("match", "build failed", ex);
            }
        }

        private static int? ToNullableInt(object v)
        {
            if (v == null) return null;
            try
            {
                if (v is long l) return (int)l;
                if (v is int i) return i;
                if (v is double d && double.IsFinite(d)) return (int)Math.Round(d);
                if (v is bool) return null;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)) return r;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dr)) return (int)Math.Round(dr);
            }
            catch { }
            return null;
        }

        private static bool? ToNullableBool(object v)
        {
            if (v == null) return null;
            if (v is bool b) return b;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (bool.TryParse(s, out var br)) return br;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l != 0;
            return null;
        }

        private static string ToText(object v)
        {
            if (v == null) return null;
            if (v is string s) return s;
            if (v is bool b) return b ? "true" : "false";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private ExportDocument BuildDocument()
        {
            var reasons = new List<string>();
            var presetMatch = _preset.Match ?? new MatchPreset();

            // Header values: managed Match.m_matchState wins when available; scorebar binding is fallback.
            object sbClock, sbPeriod, sbHome, sbAway, sbAdded, sbSlice, sbLive, sbExtra;
            _scoreboard.TryGetValue("clock", out sbClock);
            _scoreboard.TryGetValue("period", out sbPeriod);
            _scoreboard.TryGetValue("homeScore", out sbHome);
            _scoreboard.TryGetValue("awayScore", out sbAway);
            _scoreboard.TryGetValue("addedMinutes", out sbAdded);
            _scoreboard.TryGetValue("timeSlice", out sbSlice);
            _scoreboard.TryGetValue("live", out sbLive);
            _scoreboard.TryGetValue("extraTime", out sbExtra);

            int? finalHomeScore = _managedStateRead ? _homeGoals : ToNullableInt(sbHome);
            int? finalAwayScore = _managedStateRead ? _awayGoals : ToNullableInt(sbAway);
            int? finalAdded = _managedStateRead ? _addedMinutes : ToNullableInt(sbAdded);
            int? finalTimeSlice = _managedStateRead ? _timeSlice : ToNullableInt(sbSlice);
            string finalPeriod = _managedStateRead && !string.IsNullOrEmpty(_matchPeriod) ? _matchPeriod : ToText(sbPeriod);
            string finalClock = null;
            if (_managedStateRead && _clockMinutes.HasValue && _clockSeconds.HasValue)
                finalClock = _clockMinutes.Value.ToString("00", CultureInfo.InvariantCulture) + ":" +
                             _clockSeconds.Value.ToString("00", CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(finalClock)) finalClock = ToText(sbClock);
            bool finalExtraTime = _managedStateRead
                ? (!string.IsNullOrEmpty(_matchPeriod) && _matchPeriod.IndexOf("ExtraTime", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   string.Equals(_matchPeriod, "Penalties", StringComparison.OrdinalIgnoreCase))
                : (ToNullableBool(sbExtra) ?? false);
            bool finalLive = !_isFinished && (ToNullableBool(sbLive) ?? false);

            string homeTeam = ToText(FindTeamInfo("HomeTeam.Name"));
            string awayTeam = ToText(FindTeamInfo("AwayTeam.Name"));
            bool? homeHuman = ToNullableBool(FindTeamInfo("HomeTeam.IsHuman"));
            bool? awayHuman = ToNullableBool(FindTeamInfo("AwayTeam.IsHuman"));
            string competition = RowCapture.ReadCompetitionName(_root, out _);

            bool scoreboardUsed = !_managedStateRead && (_scoreboard.Count > 0);
            bool headerBindingUsed = scoreboardUsed || _teamInfo.Count > 0;
            bool anyBindingData = headerBindingUsed;

            if (!_managedStateRead)
                reasons.Add("managed Match.m_matchState unavailable; header uses binding/fallback values");
            if (homeTeam == null && awayTeam == null)
                reasons.Add("team identity unavailable from Match.HomeTeam/AwayTeam binding");
            if (!_controllerFound && Manual)
                reasons.Add("no live match controller resolved; capture uses binding tree only");

            bool finished = _isFinished;
            if (Manual && !finished)
                reasons.Add("manual capture before full time (live snapshot)");

            // Team stats from scratch-context queries.
            var teamRows = BuildTeamRows(homeTeam, awayTeam, reasons, ref anyBindingData);
            var events = _events?.Events ?? new List<BufferedMatchEvent>();
            if (_events != null && _events.Truncated)
                reasons.Add("match event buffer truncated at " + 50000.ToString(CultureInfo.InvariantCulture) +
                            " (dropped " + _events.Dropped.ToString(CultureInfo.InvariantCulture) + " events)");
            if (events.Count == 0)
                reasons.Add("no live match events captured (hooks may not be installed or match started before plugin)");
            if (!MatchHooks.BothInstalled && ExporterSettings.EnableMatchHooks)
                reasons.Add("one or more match hooks were not installed; event capture may be incomplete");

            var playerRows = _playerRows ?? new List<Dictionary<string, object?>>();
            if (playerRows.Count == 0)
                reasons.Add("match player stats rows unavailable from Match.PlayerMatchStats (table headers only)");
            else
                anyBindingData = true;

            // Build match id (derived; no stable match id binding is exposed here).
            string sessionStamp = (_events?.SessionStartUtc ?? _startedUtc).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            string matchId = BuildMatchId(_gameDate, homeTeam, awayTeam, sessionStamp);
            string Source = _managedStateRead ? "live_match_bridge" : "live_match_ui_binding";
            string Tier = anyBindingData ? "ui_binding" : "application";

            // Events table.
            var eventFields = new List<FieldDescriptor>
            {
                F("event_id"), F("time_slice"), F("clock"), F("period"), F("team"), F("player_uid"),
                F("secondary_player_uid"), F("commentary_event_id"), F("kind"), F("incident_kind"),
                F("x"), F("y"), F("end_x"), F("end_y"), F("success"), F("data1"), F("source")
            };
            foreach (var f in eventFields) f.Tier = "application";
            var eventRows = new List<Dictionary<string, object?>>(events.Count);
            foreach (var ev in events)
            {
                eventRows.Add(new Dictionary<string, object?>
                {
                    ["event_id"] = ev.EventId,
                    ["time_slice"] = ev.TimeSlice.HasValue ? (object)(long)ev.TimeSlice.Value : null,
                    ["clock"] = null,
                    ["period"] = ev.Period,
                    ["team"] = null,
                    ["player_uid"] = null,
                    ["secondary_player_uid"] = null,
                    ["commentary_event_id"] = ev.CommentaryEventId,
                    ["kind"] = ev.Kind,
                    ["incident_kind"] = null,
                    ["x"] = null, ["y"] = null, ["end_x"] = null, ["end_y"] = null, ["success"] = null,
                    ["data1"] = ev.Text,
                    ["source"] = ev.Source
                });
            }

            // Teams long table.
            var teamFields = new List<FieldDescriptor>
            {
                F("team_id"), F("team"), F("side"), F("metric"), F("value"), F("source")
            };
            foreach (var f in teamFields) f.Tier = "ui_binding";

            // Players table uses the preset fields.
            var playerFields = new List<FieldDescriptor>();
            if (presetMatch.PlayerFields != null)
            {
                foreach (var f in presetMatch.PlayerFields)
                {
                    if (f != null) playerFields.Add(f);
                }
            }

            var fieldsMap = new Dictionary<string, FieldDescriptor>(StringComparer.Ordinal);
            foreach (var list in new[] { eventFields, teamFields, playerFields })
                foreach (var f in list)
                    if (f != null && !string.IsNullOrEmpty(f.Key) && !fieldsMap.ContainsKey(f.Key)) fieldsMap[f.Key] = f;

            var header = new Dictionary<string, object>
            {
                ["homeTeam"] = homeTeam,
                ["awayTeam"] = awayTeam,
                ["homeScore"] = finalHomeScore,
                ["awayScore"] = finalAwayScore,
                ["homeIsHuman"] = homeHuman,
                ["awayIsHuman"] = awayHuman,
                ["clock"] = finalClock,
                ["period"] = finalPeriod,
                ["addedMinutes"] = finalAdded,
                ["timeSlice"] = finalTimeSlice,
                ["extraTime"] = finalExtraTime,
                ["isLive"] = finalLive,
                ["isFinished"] = finished,
                ["competition"] = competition,
                ["matchId"] = matchId,
                ["headerSource"] = _managedStateRead ? "managed_match" : (scoreboardUsed ? "match_ui_binding" : "unavailable"),
                ["statsSource"] = teamRows.Count > 0 ? "match_ui_binding" : "unavailable",
                ["eventsSource"] = "hooks:SendMatchEvent+SendLineHandled"
            };

            var extra = new Dictionary<string, object>
            {
                ["homeTeam"] = homeTeam,
                ["awayTeam"] = awayTeam,
                ["homeScore"] = finalHomeScore,
                ["awayScore"] = finalAwayScore,
                ["homeIsHuman"] = homeHuman,
                ["awayIsHuman"] = awayHuman,
                ["clock"] = finalClock,
                ["period"] = finalPeriod,
                ["addedMinutes"] = finalAdded,
                ["timeSlice"] = finalTimeSlice,
                ["extraTime"] = finalExtraTime,
                ["isLive"] = finalLive,
                ["isFinished"] = finished,
                ["competition"] = competition,
                ["headerSource"] = header["headerSource"],
                ["statsSource"] = header["statsSource"],
                ["eventsSource"] = header["eventsSource"],
                ["eventCount"] = (long)eventRows.Count,
                ["playerRowCount"] = (long)playerRows.Count,
                ["teamStatRows"] = (long)teamRows.Count,
                ["matchIdSource"] = "derived:gameDate+home+away+sessionStartUtc",
                ["limitations"] = new List<string>
                {
                    "events come from managed SendMatchEvent/SendLineHandled postfix hooks (no positions/geometry)",
                    "team stats and player rows come from UI binding surfaces, not native engine memory",
                    "MatchComponent.OnMatchEvent is never patched"
                }
            };
            if (Manual) extra["manual"] = true;

            var tables = new List<ExportTable>
            {
                new ExportTable { Name = "events", CsvFile = "events.csv", SheetName = "Events", WriteSheet = true, Fields = eventFields, Rows = eventRows },
                new ExportTable { Name = "teams", CsvFile = "teams.csv", SheetName = "Team Stats", WriteSheet = true, Fields = teamFields, Rows = teamRows },
                new ExportTable { Name = "players", CsvFile = "players.csv", SheetName = "Player Stats", WriteSheet = true, Fields = playerFields, Rows = playerRows }
            };

            Partial = reasons.Count > 0;
            var doc = new ExportDocument
            {
                Schema = 1,
                Kind = "match",
                CapturedUtc = _startedUtc.ToString("O", CultureInfo.InvariantCulture),
                GameDate = _gameDate ?? "",
                Build = ExporterSettings.Build,
                InteropHash = ExporterSettings.InteropHash,
                Save = new SaveInfo { Key = SaveKey, Name = _save?.Name ?? SaveKey },
                Source = Source,
                Tier = Tier,
                Partial = Partial,
                PartialReasons = Dedupe(reasons),
                Extra = extra,
                Fields = fieldsMap,
                Data = new Dictionary<string, object> { ["header"] = header },
                Tables = tables,
                MatchId = matchId
            };

            RowCounts["events"] = eventRows.Count;
            RowCounts["teams"] = teamRows.Count;
            RowCounts["players"] = playerRows.Count;

            Diagnostics["header"] = header;
            Diagnostics["events"] = new Dictionary<string, object>
            {
                ["count"] = eventRows.Count,
                ["truncated"] = _events != null && _events.Truncated,
                ["dropped"] = _events?.Dropped ?? 0,
                ["stateEvents"] = CountStateEvents(events),
                ["commentaryEvents"] = eventRows.Count - CountStateEvents(events)
            };
            Diagnostics["teamStats"] = new Dictionary<string, object>
            {
                ["rows"] = teamRows.Count,
                ["homeFilled"] = _homeQuery?.Values.Count ?? 0,
                ["homeUnfilled"] = _homeQuery?.Unfilled.Count ?? 0,
                ["homeSuccess"] = _homeQuery?.Success ?? false,
                ["homeError"] = _homeQuery?.Error,
                ["awayFilled"] = _awayQuery?.Values.Count ?? 0,
                ["awayUnfilled"] = _awayQuery?.Unfilled.Count ?? 0,
                ["awaySuccess"] = _awayQuery?.Success ?? false,
                ["awayError"] = _awayQuery?.Error,
                ["noop"] = BindingQuery.NoopKind
            };
            Diagnostics["playerRows"] = new Dictionary<string, object>
            {
                ["rows"] = playerRows.Count,
                ["scopeRowsWithStructure"] = _playerScopeRows,
                ["fields"] = playerFields.Count
            };
            Diagnostics["match"] = new Dictionary<string, object>
            {
                ["manual"] = Manual,
                ["controllerFound"] = _controllerFound,
                ["managedStateRead"] = _managedStateRead,
                ["isFinished"] = _isFinished,
                ["partial"] = Partial,
                ["source"] = Source,
                ["tier"] = Tier,
                ["gameDateSource"] = _dateSource ?? "",
                ["saveSource"] = _saveSource ?? "",
                ["teamSource"] = _teamSource ?? ""
            };
            return doc;
        }

        private static int CountStateEvents(List<BufferedMatchEvent> events)
        {
            int n = 0;
            foreach (var e in events) if (e.Source == "match_event_hook") n++;
            return n;
        }

        private static FieldDescriptor F(string key)
        {
            return new FieldDescriptor { Key = key, Label = key, Column = key, Tier = "ui_binding" };
        }

        private List<Dictionary<string, object?>> BuildTeamRows(string homeTeam, string awayTeam, List<string> reasons, ref bool anyBindingData)
        {
            var rows = new List<Dictionary<string, object?>>();
            if (_bindings == null || _root == null)
            {
                reasons.Add("match team stats unavailable (no binding subsystem/root)");
                return rows;
            }
            AddTeamRows(rows, _homeQuery, true, homeTeam, reasons, ref anyBindingData);
            AddTeamRows(rows, _awayQuery, false, awayTeam, reasons, ref anyBindingData);
            return rows;
        }

        private void AddTeamRows(List<Dictionary<string, object?>> rows, BindingScopeQuery query, bool home, string teamName, List<string> reasons, ref bool anyBindingData)
        {
            string side = home ? "home" : "away";
            int before = rows.Count;
            if (query != null)
            {
                foreach (var kv in query.Values)
                {
                    if (kv.Value == null) continue;
                    rows.Add(new Dictionary<string, object?>
                    {
                        ["team_id"] = null,
                        ["team"] = teamName,
                        ["side"] = side,
                        ["metric"] = kv.Key,
                        ["value"] = kv.Value,
                        ["source"] = "match_ui_binding"
                    });
                }
            }
            if (rows.Count > before) anyBindingData = true;
            else reasons.Add("match team stats unavailable for " + side + " side from Match.Stats scratch context");
            if (query != null && !query.Done)
                reasons.Add("match team stats query for " + side + " did not finish before capture");
        }

        private static string BuildMatchId(string gameDate, string home, string away, string sessionStamp)
        {
            string date = string.IsNullOrWhiteSpace(gameDate) ? "unknown-date" : gameDate.Trim();
            string h = string.IsNullOrWhiteSpace(home) ? "home" : home.Trim();
            string a = string.IsNullOrWhiteSpace(away) ? "away" : away.Trim();
            string seed = date + "|" + h + "|" + a + "|" + sessionStamp;
            // Stable SHA-256 prefix (not string.GetHashCode, which is randomized per process).
            string hash = StoragePaths.ShortHash(seed, 8);
            return StoragePaths.Sanitize(date) + "_" + StoragePaths.Sanitize(h) + "_vs_" +
                   StoragePaths.Sanitize(a) + "_" + hash;
        }

        private static List<string> Dedupe(List<string> reasons)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var r in reasons)
            {
                if (string.IsNullOrWhiteSpace(r)) continue;
                if (seen.Add(r)) result.Add(r);
            }
            return result;
        }
    }
}
