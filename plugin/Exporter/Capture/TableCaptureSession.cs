using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using DataDerby.Exporter.Binding;
using DataDerby.Exporter.Core;
using SI.Bindable;
using UnityEngine.UIElements;

namespace DataDerby.Exporter.Capture
{
    internal sealed class TableCaptureJob
    {
        public int TableIndex;
        public TablePreset Preset;
        /// <summary>Fields actually captured for this job: selected-view filtered for squad/players, preset for competition.</summary>
        public List<FieldDescriptor> CaptureFields;
        public List<FieldDescriptor> Fields => CaptureFields ?? Preset?.Fields ?? new List<FieldDescriptor>();
        public readonly List<string> SelectedViewColumns = new List<string>();
        public readonly Dictionary<string, int> FieldSlotIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        public ListCandidate List;
        public readonly List<Dictionary<string, object?>> Rows = new List<Dictionary<string, object?>>();
        public int RowCursor;
        public int SkippedRows;
        public int FallbackFields;
        public int ScratchRows;
        public int ScratchFieldFills;
        public int MaterializedRows;
        public bool Done;
        public string AssignmentNote = "";
        public string MetricId;
        public string MetricLabel;
        public readonly Dictionary<string, int> FieldFills = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<RowCapture.RowFieldPlan> FieldPlans;
        public Dictionary<string, RowCapture.RowFieldPlan> PlanByKey;
        public Dictionary<string, FieldDescriptor> FieldByKey;
        public int SnapshotMaxNodes = 900;
        public int SnapshotMaxDepth = 8;
    }

    /// <summary>
    /// Main-thread sliced capture for squad / competition / players tables.
    /// Planning discovers the panel, streamed lists and row scopes once; Tick()
    /// processes at most MaxRowsPerSlice rows or RowSliceMs milliseconds per frame.
    /// </summary>
    internal sealed class TableCaptureSession
    {
        public const string KindSquad = "squad";
        public const string KindCompetition = "competition";
        public const string KindPlayers = "players";

        private static readonly string[] SquadPanelTokens =
            { "TeamSquadReport", "SquadScreen", "TeamSquadTableCard", "TeamSquadViewCard" };
        private static readonly string[] CompetitionPanelTokens =
            { "CompetitionSite", "CompetitionLeagueTableViewSettings", "CompetitionTeamStats", "CompetitionPlayerStats", "CompetitionLeague", "Competition" };
        private static readonly string[] PlayersPanelTokens =
            { "PlayerSearchReport", "RecruitmentFocusTool", "RecruitmentScreen", "SquadScreen", "PlayerSearch", "Recruitment" };

        private readonly List<TableCaptureJob> _jobs = new List<TableCaptureJob>();
        private readonly List<string> _partialReasons = new List<string>();
        private readonly List<string> _errors = new List<string>();
        private BindingSubsystem _bindings;
        private IReadOnlyNode _root;
        private int _jobIndex;
        private int _queryTimeoutMs = 1000;
        private int _queryRowsStarted;
        private int _queryErrors;

        private const int MaxInFlightQueries = 8;
        private const int MaxPendingRows = MaxInFlightQueries * 2;

        private sealed class PendingRow
        {
            public TableCaptureJob Job;
            public RowRef Row;
            public Dictionary<string, object?> Dict;
            public HashSet<string> SkipFallback;
            public BindingScopeQuery Query;
            public bool Finalized;
            public bool HasResult = true;
        }

        private readonly List<PendingRow> _pendingRows = new List<PendingRow>(MaxInFlightQueries);
        private readonly List<BindingFieldSpec> _scratchBuffer = new List<BindingFieldSpec>(32);
        private int _totalRowWork;
        private bool _perfLogged;
        private bool _planLogged;
        private double _planMs;
        private double _extractMs;
        private double _scratchStartMs;
        private double _scratchPollMs;
        private double _fallbackMs;
        private double _tickTotalMs;
        private double _maxSliceMs;
        private long _sliceCount;

        public string Kind = "";
        public string CommandId = "";
        public string AfterMatchId;
        public ExporterPreset Preset;
        public ExportDocument Document;
        public bool Done { get; private set; }
        public bool HadFatalError { get; private set; }
        public string ErrorCode;
        public string ErrorMessage;
        public Dictionary<string, object> Diagnostics = new Dictionary<string, object>();
        public Dictionary<string, int> RowCounts = new Dictionary<string, int>();
        public bool Partial { get; private set; }
        public string SaveKey = "default";
        public string SnapshotId = "";
        public List<string> PanelIds = new List<string>();
        public List<ListCandidate> Lists = new List<ListCandidate>();
        private List<OpenPanelInfo> _matchedPanels = new List<OpenPanelInfo>();
        private SelectedViewResult _selectedView;
        private Dictionary<string, SelectedViewResult> _competitionViews = new Dictionary<string, SelectedViewResult>(StringComparer.OrdinalIgnoreCase);

        private string GetTokenKind() => Kind;

        public bool Start(string kind, ExporterPreset preset, string commandId, string afterMatchId)
        {
            Kind = kind;
            Preset = preset;
            CommandId = commandId ?? "";
            AfterMatchId = afterMatchId;
            var swPlan = Stopwatch.StartNew();
            var swPhase = new Stopwatch();
            double listsMs = 0, metadataMs = 0, selectedViewMs = 0, assignMs = 0, jobsMs = 0;
            try
            {
                _bindings = BindingQuery.FindSubsystem();
                _root = BindingQuery.RootNode(_bindings);
                if (_bindings == null || _root == null)
                {
                    return Fatal("NO_BINDINGS", "BindingSubsystem or binding root not found.");
                }

                string[] tokens = kind == KindSquad ? SquadPanelTokens : kind == KindCompetition ? CompetitionPanelTokens : PlayersPanelTokens;
                string[] scoreboardPaths = preset?.Match?.ScoreboardPaths != null
                    ? new List<string>(preset.Match.ScoreboardPaths.Values).ToArray()
                    : null;
                var openPanels = PanelDiscovery.GetOpenPanels();
                Diagnostics["openPanels"] = PanelIdList(openPanels);
                var matchedPanels = new List<OpenPanelInfo>();
                foreach (var p in openPanels)
                    if (PanelDiscovery.MatchesPanel(p, tokens)) matchedPanels.Add(p);
                foreach (var p in matchedPanels) PanelIds.Add(p.PanelId);
                _matchedPanels = matchedPanels;
                if (matchedPanels.Count == 0)
                {
                    return Fatal("NO_PANEL", "No open panel matched " + kind + " panel tokens (" +
                        string.Join(", ", tokens) + "). Open panels: " + string.Join(", ", PanelIdList(openPanels)));
                }

                var tables = preset?.Squad;
                if (kind == KindCompetition) tables = preset?.Competition;
                else if (kind == KindPlayers) tables = preset?.Players;
                if (tables == null || tables.Count == 0)
                {
                    return Fatal("NO_PRESET", "Exporter preset has no " + kind + " tables/fields.");
                }

                var probePaths = new List<string>();
                foreach (var f in tables[0].Fields)
                {
                    if (probePaths.Count >= 6) break;
                    if (!string.IsNullOrEmpty(f?.Path)) probePaths.Add(f.Path);
                }
                var listErrors = new List<string>();
                swPhase.Restart();
                Lists = PanelDiscovery.DiscoverLists(_bindings, _root, matchedPanels, probePaths, listErrors);
                listsMs = swPhase.Elapsed.TotalMilliseconds;
                if (listErrors.Count > 0) Diagnostics["listErrors"] = listErrors;

                if (kind != KindCompetition && (Lists.Count == 0 || CountRowsWithScopes(Lists) == 0))
                {
                    return Fatal("NO_ROWS", Lists.Count == 0
                        ? "Matched panel(s) " + string.Join(",", PanelIds) + " but no StreamedListView/StreamedObjectList was found."
                        : "Matched panel(s) " + string.Join(",", PanelIds) + " but no materialized row exposed a resolvable binding scope.");
                }
                if (kind == KindCompetition && Lists.Count == 0)
                {
                    // Competition card may be open without a table view: still emit empty tables + partial reasons.
                    Diagnostics["note"] = "competition panel open but no streamed list found; emitting empty tables";
                }

                swPhase.Restart();
                ReadMetadataContext();
                metadataMs = swPhase.Elapsed.TotalMilliseconds;
                swPhase.Restart();
                ResolveSelectedViews(tables, kind);
                selectedViewMs = swPhase.Elapsed.TotalMilliseconds;
                if (kind == KindSquad || kind == KindPlayers)
                {
                    if (_selectedView == null || !_selectedView.Found)
                    {
                        string detail = _selectedView?.Warnings ?? "selected table view could not be resolved";
                        return Fatal("SELECTED_VIEW_UNAVAILABLE",
                            "Selected view unavailable for " + kind + " export; refusing to fall back to the full preset: " + detail);
                    }
                    if (_selectedView.Fields.Count == 0)
                    {
                        return Fatal("SELECTED_VIEW_UNAVAILABLE",
                            "Selected view '" + _selectedView.ViewName + "' for " + kind + " produced no analysis fields; refusing to fall back to the full preset.");
                    }
                }
                swPhase.Restart();
                AssignTables(tables, kind);
                assignMs = swPhase.Elapsed.TotalMilliseconds;
                swPhase.Restart();
                BuildJobs(tables);
                ComputeStaticPartialReasons(kind);
                jobsMs = swPhase.Elapsed.TotalMilliseconds;
                ComputeTotalRowWork();
                _planMs = swPlan.Elapsed.TotalMilliseconds;
                ExportProgress.Report(5, CaptureStage);
                LogPlan(listsMs, metadataMs, selectedViewMs, assignMs, jobsMs);

                // If all jobs are empty/without lists, avoid an infinite capture: finish now.
                if (_jobs.Count == 0 || AllJobsDone())
                {
                    Done = true;
                    PublishDoneProgress();
                    LogPerfOnce();
                }
                else
                {
                    AdvanceToNextActiveJob();
                }
                return true;
            }
            catch (Exception ex)
            {
                _errors.Add(ex.GetType().Name + ": " + ex.Message);
                return Fatal("CAPTURE_START_FAILED", ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (HadFatalError) Done = true;
            }
        }

        private bool Fatal(string code, string message)
        {
            HadFatalError = true;
            ErrorCode = code;
            ErrorMessage = message;
            _errors.Add(code + ": " + message);
            Done = true;
            PublishDoneProgress();
            FillDiagnostics();
            return false;
        }

        private string CaptureStage => "capture " + (string.IsNullOrEmpty(Kind) ? "table" : Kind);

        private void PublishDoneProgress()
        {
            try { ExportProgress.Report(90, CaptureStage); } catch { }
        }

        private void ComputeTotalRowWork()
        {
            int maxRows = ExporterSettings.MaxRows;
            int total = 0;
            foreach (var j in _jobs)
            {
                if (j?.List == null) continue;
                total += Math.Min(j.List.Rows.Count, maxRows);
            }
            _totalRowWork = Math.Max(0, total);
        }

        private void ReportRowProgress()
        {
            if (_totalRowWork <= 0) return;
            int maxRows = ExporterSettings.MaxRows;
            int done = 0;
            foreach (var j in _jobs)
            {
                if (j?.List == null) continue;
                int limit = Math.Min(j.List.Rows.Count, maxRows);
                done += Math.Min(Math.Max(0, j.RowCursor), limit);
            }
            int percent = 10 + (int)(78.0 * done / _totalRowWork);
            if (percent < 10) percent = 10;
            if (percent > 88) percent = 88;
            ExportProgress.Report(percent, CaptureStage);
        }

        private static long NowTicks() => Stopwatch.GetTimestamp();
        private static double TicksToMs(long ticks) => ticks <= 0 ? 0 : ticks * 1000.0 / Stopwatch.Frequency;

        private void LogPlan(double listsMs, double metadataMs, double selectedViewMs, double assignMs, double jobsMs)
        {
            if (_planLogged) return;
            _planLogged = true;
            try
            {
                int fields = 0, materialized = 0;
                foreach (var j in _jobs)
                {
                    fields += j.Fields?.Count ?? 0;
                    materialized += j.MaterializedRows;
                }
                PlainLog.Info("perf", "plan kind=" + Kind +
                    " totalMs=" + _planMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " listsMs=" + listsMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " metadataMs=" + metadataMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " selectedViewMs=" + selectedViewMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " assignMs=" + assignMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " jobsMs=" + jobsMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " lists=" + Lists.Count.ToString(CultureInfo.InvariantCulture) +
                    " tables=" + _jobs.Count.ToString(CultureInfo.InvariantCulture) +
                    " fields=" + fields.ToString(CultureInfo.InvariantCulture) +
                    " rows=" + _totalRowWork.ToString(CultureInfo.InvariantCulture) +
                    " materialized=" + materialized.ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private void LogPerfOnce()
        {
            if (_perfLogged) return;
            _perfLogged = true;
            try
            {
                int rows = 0, skipped = 0, fallback = 0, scratchRows = 0, scratchFills = 0, fields = 0, materialized = 0;
                foreach (var j in _jobs)
                {
                    rows += j.Rows.Count;
                    skipped += j.SkippedRows;
                    fallback += j.FallbackFields;
                    scratchRows += j.ScratchRows;
                    scratchFills += j.ScratchFieldFills;
                    fields += j.Fields?.Count ?? 0;
                    materialized += j.MaterializedRows;
                }
                PlainLog.Info("perf", "capture kind=" + Kind +
                    " rows=" + rows.ToString(CultureInfo.InvariantCulture) +
                    " skipped=" + skipped.ToString(CultureInfo.InvariantCulture) +
                    " tables=" + _jobs.Count.ToString(CultureInfo.InvariantCulture) +
                    " fields=" + fields.ToString(CultureInfo.InvariantCulture) +
                    " materialized=" + materialized.ToString(CultureInfo.InvariantCulture) +
                    " planMs=" + _planMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " tickMs=" + _tickTotalMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " extractMs=" + _extractMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " scratchStartMs=" + _scratchStartMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " scratchPollMs=" + _scratchPollMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " fallbackMs=" + _fallbackMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " scratchRows=" + scratchRows.ToString(CultureInfo.InvariantCulture) +
                    " scratchFills=" + scratchFills.ToString(CultureInfo.InvariantCulture) +
                    " scratchErrors=" + _queryErrors.ToString(CultureInfo.InvariantCulture) +
                    " uiFallbacks=" + fallback.ToString(CultureInfo.InvariantCulture) +
                    " slices=" + _sliceCount.ToString(CultureInfo.InvariantCulture) +
                    " maxSliceMs=" + _maxSliceMs.ToString("0.0", CultureInfo.InvariantCulture) +
                    " inFlightMax=" + MaxInFlightQueries.ToString(CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private static List<string> PanelIdList(List<OpenPanelInfo> panels)
        {
            var ids = new List<string>();
            foreach (var p in panels) if (!string.IsNullOrEmpty(p.PanelId)) ids.Add(p.PanelId);
            return ids;
        }

        private static int CountRowsWithScopes(List<ListCandidate> lists)
        {
            int n = 0;
            foreach (var l in lists)
                foreach (var r in l.Rows)
                    if (!string.IsNullOrEmpty(r.ScopePath)) n++;
            return n;
        }

        private void ReadMetadataContext()
        {
            var nowUtc = DateTime.UtcNow;
            string dateSource;
            string gameDate = GameContextReader.ReadGameDate(_root, out dateSource);
            string saveSource;
            var save = GameContextReader.ReadSave(_root, out saveSource);
            SaveKey = string.IsNullOrWhiteSpace(save.Key) ? "default" : save.Key;
            _metaSaveName = string.IsNullOrWhiteSpace(save.Name) ? SaveKey : save.Name;
            SnapshotId = MakeSnapshotId(gameDate, nowUtc);

            string teamPath;
            string team = RowCapture.ReadTeamName(_root, out teamPath);
            string compPath;
            string competition = RowCapture.ReadCompetitionName(_root, out compPath);
            string filterPath = null;
            string filter = Kind == KindPlayers ? RowCapture.ReadFilterText(_root, out filterPath) : null;

            _metaGameDate = gameDate;
            _metaDateSource = dateSource;
            _metaSaveSource = saveSource;
            _metaTeam = team;
            _metaTeamPath = teamPath;
            _metaCompetition = competition;
            _metaCompetitionPath = compPath;
            _metaFilter = filter;
            _metaFilterPath = filterPath;

            int? expected = null;
            if (Kind == KindPlayers && PanelIds.Count > 0)
            {
                try
                {
                    var panels = PanelDiscovery.GetOpenPanels();
                    string[] tokens = { "resultcount", "playercount", "itemcount", "totalcount", "numresults", "rowscount" };
                    foreach (var p in panels)
                    {
                        if (!PanelDiscovery.MatchesPanel(p, PlayersPanelTokens)) continue;
                        expected = RowCapture.TryFindNumericLabel(p.Root, tokens);
                        if (expected.HasValue) break;
                    }
                }
                catch { }
            }
            _metaExpectedCount = expected;
        }

        private string _metaGameDate = "";
        private string _metaDateSource = "";
        private string _metaSaveSource = "";
        private string _metaSaveName = "";
        private string _metaTeam;
        private string _metaTeamPath;
        private string _metaCompetition;
        private string _metaCompetitionPath;
        private string _metaFilter;
        private string _metaFilterPath;
        private int? _metaExpectedCount;

        private static string MakeSnapshotId(string gameDate, DateTime utc)
        {
            string date = string.IsNullOrWhiteSpace(gameDate) ? "unknown-date" : gameDate.Trim();
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) date = date.Replace(c, '-');
            date = date.Replace(':', '-').Replace(' ', '_');
            if (date.Length > 24) date = date.Substring(0, 24);
            return date + "_" + utc.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        }

        private void ResolveSelectedViews(List<TablePreset> tables, string kind)
        {
            try
            {
                if (kind == KindSquad || kind == KindPlayers)
                {
                    _selectedView = SelectedViewResolver.ResolveForEditKind(kind, tables[0].Fields, _matchedPanels);
                    Diagnostics["selectedView"] = _selectedView.Diagnostics;
                }
                else if (kind == KindCompetition)
                {
                    _competitionViews = SelectedViewResolver.ResolveCompetition(tables, _matchedPanels);
                    var diag = new Dictionary<string, object>();
                    foreach (var kv in _competitionViews) diag[kv.Key] = kv.Value.Diagnostics;
                    Diagnostics["competitionSelectedViews"] = diag;
                }
            }
            catch (Exception ex)
            {
                Diagnostics["selectedViewError"] = ex.GetType().Name + ": " + ex.Message;
                if (kind == KindSquad || kind == KindPlayers)
                {
                    _selectedView = new SelectedViewResult { Kind = kind, Found = false, Warnings = "selected view resolution failed: " + ex.Message };
                }
            }
        }

        private static void BuildSlotMap(TableCaptureJob job, List<string> viewColumns)
        {
            if (job == null || viewColumns == null || viewColumns.Count == 0) return;
            job.SelectedViewColumns.AddRange(viewColumns);
            var normalToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < viewColumns.Count; i++)
            {
                string n = SelectedViewResolver.NormalizeColumn(viewColumns[i]);
                if (!string.IsNullOrEmpty(n) && !normalToIndex.ContainsKey(n)) normalToIndex[n] = i;
            }
            foreach (var f in job.Fields)
            {
                if (f == null || string.IsNullOrEmpty(f.Key)) continue;
                string n = SelectedViewResolver.NormalizeColumn(f.Column ?? "");
                if (!string.IsNullOrEmpty(n) && normalToIndex.TryGetValue(n, out int idx))
                    job.FieldSlotIndex[f.Key] = idx;
            }
        }

        private static void DefaultCompetitionSlots(TableCaptureJob job)
        {
            if (job == null) return;
            string factory = job.Preset?.Factory ?? "";
            if (factory.IndexOf("CompetitionXGStages", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string[] order = { "position", "xg_position", "team", "xg", "xga", "xgp" };
                for (int i = 0; i < order.Length; i++)
                    if (!job.FieldSlotIndex.ContainsKey(order[i])) job.FieldSlotIndex[order[i]] = i;
            }
            else if (factory.IndexOf("CompetitionLeagueTable", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Visible league table: Pos, Inf, Team, Pld, Won, Drawn, Lost, GF, GA, GD, Pts, Form.
                // W/D/L and team are also resolved semantically in RowCapture because conditional
                // penalty columns can shift raw slot indexes.
                string[] order = { "position", "fate", "team", "games_played", "games_won", "games_drawn", "games_lost", "goals_for", "goals_against", "goal_difference", "points", "form" };
                for (int i = 0; i < order.Length; i++)
                    if (!job.FieldSlotIndex.ContainsKey(order[i])) job.FieldSlotIndex[order[i]] = i;
            }
            else if (factory.IndexOf("CompetitionSiteTeamStats", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string[] order = { "position", "team", "value", "context_value", "context_value_2", "league_position" };
                for (int i = 0; i < order.Length; i++)
                    if (!job.FieldSlotIndex.ContainsKey(order[i])) job.FieldSlotIndex[order[i]] = i;
            }
            else if (factory.IndexOf("CompetitionSitePlayerStats", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Default competition player stats view: Pos, Player, Team, Nation, Av R, PoM, Apps.
                // Age is not in that view; leave it unmapped so it stays empty rather than shifting slots.
                string[] order = { "position", "player", "team", "nation", "statvalue", "context_value_1", "context_value_2" };
                for (int i = 0; i < order.Length; i++)
                    if (!job.FieldSlotIndex.ContainsKey(order[i])) job.FieldSlotIndex[order[i]] = i;
            }
        }

        private bool ListMatchesTableSignature(TablePreset table, HashSet<string> resolvedKeys)
        {
            if (table == null || resolvedKeys == null) return false;
            string factory = table.Factory ?? "";
            if (factory.IndexOf("CompetitionLeagueTable", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                int core = 0;
                foreach (var k in new[] { "games_played", "goals_for", "goals_against", "goal_difference", "points" })
                    if (resolvedKeys.Contains(k)) core++;
                return core >= 2;
            }
            if (factory.IndexOf("CompetitionXGStages", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return resolvedKeys.Contains("xg") || resolvedKeys.Contains("xga") || resolvedKeys.Contains("xgp") || resolvedKeys.Contains("xg_position");
            }
            if (factory.IndexOf("CompetitionSiteTeamStats", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return resolvedKeys.Contains("team") && (resolvedKeys.Contains("value") || resolvedKeys.Contains("position") || resolvedKeys.Contains("league_position"));
            }
            if (factory.IndexOf("CompetitionSitePlayerStats", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return (resolvedKeys.Contains("player") || resolvedKeys.Contains("statvalue")) &&
                       (resolvedKeys.Contains("statvalue") || resolvedKeys.Contains("position"));
            }
            return resolvedKeys.Count > 0;
        }

        private int ScoreListForTable(ListCandidate list, TablePreset table)
        {
            if (list == null || table == null) return 0;
            if (list.Rows.Count == 0) return 0;
            int samples = Math.Min(3, list.Rows.Count);
            int fieldStride = Math.Max(1, table.Fields.Count / 10);
            int score = 0;
            var resolvedKeys = new HashSet<string>(StringComparer.Ordinal);
            var slotMap = new Dictionary<string, int>(StringComparer.Ordinal);
            if (Kind == KindCompetition && _competitionViews.TryGetValue(table.Name ?? "", out var sv) && sv != null && sv.Found && sv.Columns.Count > 0)
            {
                var norm = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < sv.Columns.Count; i++)
                {
                    string cn = SelectedViewResolver.NormalizeColumn(sv.Columns[i]);
                    if (!string.IsNullOrEmpty(cn) && !norm.ContainsKey(cn)) norm[cn] = i;
                }
                foreach (var f in table.Fields)
                {
                    if (f == null || string.IsNullOrEmpty(f.Key)) continue;
                    string cn = SelectedViewResolver.NormalizeColumn(f.Column ?? "");
                    if (!string.IsNullOrEmpty(cn) && norm.TryGetValue(cn, out int idx)) slotMap[f.Key] = idx;
                }
            }
            if (Kind == KindCompetition && slotMap.Count == 0)
            {
                var tmp = new TableCaptureJob { Preset = table, CaptureFields = table.Fields };
                DefaultCompetitionSlots(tmp);
                foreach (var kv in tmp.FieldSlotIndex) slotMap[kv.Key] = kv.Value;
            }
            for (int r = 0; r < samples; r++)
            {
                var row = list.Rows[r];
                if (string.IsNullOrEmpty(row.ScopePath)) continue;
                var scopeNode = BindingQuery.ReadExistingNode(_root, row.ScopePath);
                if (scopeNode == null) continue;
                IReadOnlyNode personNode = string.IsNullOrEmpty(row.PersonPath) ? null : BindingQuery.ReadExistingNode(_root, row.PersonPath);
                for (int fi = 0; fi < table.Fields.Count; fi += fieldStride)
                {
                    var field = table.Fields[fi];
                    if (field == null) continue;
                    bool resolved = false;
                    try
                    {
                        object v = RowCapture.ResolveField(scopeNode, row.ScopePath, personNode, field);
                        if (v == null && slotMap.TryGetValue(field.Key, out int slotIdx))
                            v = RowCapture.ResolveSlotValue(scopeNode, slotIdx, field);
                        if (v != null)
                        {
                            resolved = true;
                            resolvedKeys.Add(field.Key);
                        }
                    }
                    catch { }
                    if (resolved) score += 3;
                    else
                    {
                        // Structural node existence is a weaker signal and never enough for a signature match alone.
                        string raw = field.Path ?? "";
                        string rel = RowCapture.StripBindingPrefix(raw);
                        var probeNode = ResolveProbeNode(scopeNode, row.ScopePath, rel);
                        if (probeNode != null) score += 1;
                    }
                }
            }
            if (Kind == KindCompetition && !ListMatchesTableSignature(table, resolvedKeys)) return 0;
            return score;
        }

        private static IReadOnlyNode ResolveProbeNode(IReadOnlyNode scopeNode, string scopePath, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            string last = RowCapture.LastSegment(scopePath ?? "");
            var candidates = new List<string>(3);
            if (last.Equals("binding", StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(rel);
            }
            else
            {
                int dot = rel.IndexOf('.');
                string first = dot >= 0 ? rel.Substring(0, dot) : rel;
                if (first.Equals(last, StringComparison.OrdinalIgnoreCase) && dot >= 0)
                    candidates.Add(rel.Substring(dot + 1));
                candidates.Add(rel);
                candidates.Add("binding." + rel);
            }
            foreach (var c in candidates)
            {
                var n = BindingQuery.ReadRelativeNode(scopeNode, c);
                if (n != null) return n;
            }
            return null;
        }

        private void AssignTables(List<TablePreset> tables, string kind)
        {
            var assignedLists = new HashSet<int>();
            _tableAssignments = new Dictionary<int, ListCandidate>();
            var assignmentDiagnostics = new List<object>();
            for (int ti = 0; ti < tables.Count; ti++)
            {
                var table = tables[ti];
                int bestList = -1;
                int bestScore = 0;
                for (int li = 0; li < Lists.Count; li++)
                {
                    int score = ScoreListForTable(Lists[li], table);
                    if (score > bestScore && !assignedLists.Contains(li))
                    {
                        bestScore = score;
                        bestList = li;
                    }
                }
                if (bestList < 0 && kindsSingleList(tables) && Lists.Count > 0)
                {
                    // Panel-specific capture with exactly one preset table and one discovered list:
                    // structure is unambiguous even if every probed property is not yet materialized.
                    for (int li = 0; li < Lists.Count; li++)
                    {
                        if (!assignedLists.Contains(li) && Lists[li].Rows.Count > 0)
                        {
                            bestList = li;
                            bestScore = 1;
                            break;
                        }
                    }
                }
                if (bestList >= 0)
                {
                    assignedLists.Add(bestList);
                    var list = Lists[bestList];
                    list.AssignedTableIndex = ti;
                    list.AssignedTableName = table.Name ?? "";
                    _tableAssignments[ti] = list;
                }
                assignmentDiagnostics.Add(new Dictionary<string, object>
                {
                    ["table"] = table.Name ?? "",
                    ["factory"] = table.Factory ?? "",
                    ["listIndex"] = bestList,
                    ["listPath"] = bestList >= 0 ? Lists[bestList].ListPath ?? "" : null,
                    ["score"] = bestScore
                });
            }
            Diagnostics["tableAssignments"] = assignmentDiagnostics;
            Diagnostics["lists"] = ListDiagnostics();
        }

        private bool kindsSingleList(List<TablePreset> tables) => tables != null && tables.Count == 1;

        private Dictionary<int, ListCandidate> _tableAssignments = new Dictionary<int, ListCandidate>();

        private List<object> ListDiagnostics()
        {
            var list = new List<object>();
            foreach (var l in Lists) list.Add(PanelDiscovery.ListToDiagnostic(l));
            return list;
        }

        private void BuildJobs(List<TablePreset> tables)
        {
            int maxRows = ExporterSettings.MaxRows;
            for (int ti = 0; ti < tables.Count; ti++)
            {
                var preset = tables[ti];
                var job = new TableCaptureJob
                {
                    TableIndex = ti,
                    Preset = preset,
                    MaterializedRows = 0
                };
                if ((Kind == KindSquad || Kind == KindPlayers) && _selectedView != null && _selectedView.Found && _selectedView.Fields.Count > 0)
                {
                    job.CaptureFields = new List<FieldDescriptor>(_selectedView.Fields);
                    job.SelectedViewColumns.AddRange(_selectedView.Columns);
                    // Selected squad/player rows are read through their PersonReference bindings.
                    // Do not build an ordinal DOM-slot map from view-column indexes here: hidden or
                    // UI-only view columns shift the materialized slot indexes and can read the
                    // neighbouring cell (for example minutes instead of appearances).
                }
                else
                {
                    job.CaptureFields = new List<FieldDescriptor>(preset.Fields ?? new List<FieldDescriptor>());
                    if (Kind == KindCompetition)
                    {
                        if (_competitionViews.TryGetValue(preset.Name ?? "", out var compView) && compView != null && compView.Found)
                            BuildSlotMap(job, compView.Columns);
                        DefaultCompetitionSlots(job);
                    }
                }
                foreach (var f in job.Fields)
                {
                    if (f != null && !string.IsNullOrEmpty(f.Key) && !job.FieldFills.ContainsKey(f.Key)) job.FieldFills[f.Key] = 0;
                }
                BuildJobPlans(job);
                ListCandidate list = null;
                _tableAssignments.TryGetValue(ti, out list);
                job.List = list;
                if (list == null)
                {
                    job.AssignmentNote = "no list matched table";
                    job.Done = true;
                    _partialReasons.Add(Kind == KindCompetition
                        ? "competition table '" + preset.Name + "' unavailable (no matching open table/list)"
                        : "table '" + preset.Name + "' has no matching open table/list");
                }
                else
                {
                    job.MaterializedRows = list.Rows.Count;
                    if (list.Rows.Count == 0)
                    {
                        job.Done = true;
                        job.AssignmentNote = "matched list has no materialized rows";
                        _partialReasons.Add("table '" + preset.Name + "' list has no materialized rows");
                    }
                    else if (list.Rows.Count > maxRows)
                    {
                        _partialReasons.Add("row cap reached: table '" + preset.Name + "' truncated at " +
                            maxRows.ToString(CultureInfo.InvariantCulture) + " of " +
                            list.Rows.Count.ToString(CultureInfo.InvariantCulture) + " materialized rows");
                    }
                }
                _jobs.Add(job);
            }
        }

        /// <summary>Compiles per-field path candidates and scratch specs once per job.</summary>
        private static void BuildJobPlans(TableCaptureJob job)
        {
            var fields = job.Fields;
            job.FieldPlans = new List<RowCapture.RowFieldPlan>(fields.Count);
            job.PlanByKey = new Dictionary<string, RowCapture.RowFieldPlan>(StringComparer.Ordinal);
            job.FieldByKey = new Dictionary<string, FieldDescriptor>(StringComparer.Ordinal);
            int snapshotNodes = 900;
            int snapshotDepth = 8;
            for (int i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (f == null)
                {
                    job.FieldPlans.Add(null);
                    continue;
                }
                if (!string.IsNullOrEmpty(f.Key) && !job.FieldByKey.ContainsKey(f.Key)) job.FieldByKey[f.Key] = f;
                var plan = RowCapture.BuildPlan(f);
                job.FieldPlans.Add(plan);
                if (plan == null) continue;
                if (!string.IsNullOrEmpty(plan.Key) && !job.PlanByKey.ContainsKey(plan.Key)) job.PlanByKey[plan.Key] = plan;
                if (plan.IsSpecialRating) snapshotNodes = Math.Max(snapshotNodes, 900);
                if (plan.IsSpecialAppearances) snapshotNodes = Math.Max(snapshotNodes, 1200);
                if (plan.IsSpecialWage) { snapshotNodes = Math.Max(snapshotNodes, 1800); snapshotDepth = Math.Max(snapshotDepth, 10); }
                if (plan.IsSpecialTransfer) { snapshotNodes = Math.Max(snapshotNodes, 1800); snapshotDepth = Math.Max(snapshotDepth, 10); }
            }
            job.SnapshotMaxNodes = snapshotNodes;
            job.SnapshotMaxDepth = snapshotDepth;
        }

        private void ComputeStaticPartialReasons(string kind)
        {
            int maxRows = ExporterSettings.MaxRows;
            if (kind == KindPlayers)
            {
                _partialReasons.Add("only materialized rows captured; row-model enumeration not yet proven");
            }
            if (kind == KindCompetition)
            {
                foreach (var job in _jobs)
                {
                    if (job.List == null) continue;
                    string factory = job.Preset?.Factory ?? "";
                    bool generic = factory.IndexOf("CompetitionSiteTeamStats", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   factory.IndexOf("CompetitionSitePlayerStats", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!generic) continue;
                    string metricId, metricLabel, metricSource;
                    RowCapture.TryReadMetricIdentity(_root, job.List.ListPath, out metricId, out metricLabel, out metricSource);
                    if (string.IsNullOrEmpty(metricLabel))
                    {
                        try
                        {
                            VisualElement panelRoot = null;
                            try { panelRoot = job.List.ListElement?.panel?.visualTree; } catch { }
                            string uiLabel, uiSource;
                            if (RowCapture.TryReadMetricTitleFromPanel(panelRoot, job.List.ListElement, out uiLabel, out uiSource))
                            {
                                metricLabel = uiLabel;
                                metricSource = uiSource;
                            }
                        }
                        catch { }
                    }
                    job.MetricId = metricId;
                    job.MetricLabel = metricLabel;
                    if (string.IsNullOrEmpty(metricLabel))
                    {
                        _partialReasons.Add("competition metric identity unavailable");
                    }
                    else
                    {
                        if (_firstMetricLabel == null)
                        {
                            _firstMetricLabel = metricLabel;
                            _firstMetricId = metricId;
                            _firstMetricSource = metricSource;
                        }
                    }
                }
            }
            foreach (var job in _jobs)
            {
                if (job.List == null) continue;
                int itemCount = job.List.ItemCount;
                int capturedPotential = Math.Min(job.List.Rows.Count, maxRows);
                if (kind == KindSquad || kind == KindCompetition)
                {
                    if (itemCount > 0 && capturedPotential < itemCount)
                    {
                        _partialReasons.Add("materialized rows subset: captured at most " +
                            capturedPotential.ToString(CultureInfo.InvariantCulture) + " of " +
                            itemCount.ToString(CultureInfo.InvariantCulture) + " list items for table '" + job.Preset.Name + "'");
                    }
                    else if (itemCount <= 0 && kind == KindSquad)
                    {
                        _partialReasons.Add("list item count unavailable; materialized rows only (row-model enumeration not yet proven)");
                    }
                }
            }
        }

        private string _firstMetricLabel;
        private string _firstMetricId;
        private string _firstMetricSource;

        private bool AllJobsDone()
        {
            foreach (var j in _jobs) if (!j.Done) return false;
            return true;
        }

        private void AdvanceToNextActiveJob()
        {
            _jobIndex = 0;
            while (_jobIndex < _jobs.Count && _jobs[_jobIndex].Done) _jobIndex++;
            if (_jobIndex >= _jobs.Count) Done = true;
        }

        /// <summary>
        /// Processes rows within MaxRowsPerSlice / RowSliceMs per frame. Rows whose
        /// optional fields need a scratch BindingScopeQuery are pipelined (up to
        /// MaxInFlightQueries scopes, each with its own unique node name, alias and
        /// cleanup) so per-row stall waits overlap instead of serialising; all
        /// binding reads/polls still happen on this main thread.
        /// </summary>
        public void Tick()
        {
            if (Done || HadFatalError) return;
            try
            {
                var sw = Stopwatch.StartNew();
                _sliceCount++;
                int rowsThisSlice = 0;
                int maxRows = ExporterSettings.MaxRows;
                int maxRowsPerSlice = ExporterSettings.MaxRowsPerSlice;
                int sliceMs = ExporterSettings.RowSliceMs;

                while (!Done)
                {
                    if (_jobIndex >= _jobs.Count)
                    {
                        Done = _pendingRows.Count == 0;
                        break;
                    }
                    var job = _jobs[_jobIndex];
                    if (job.Done) { _jobIndex++; continue; }
                    if (job.List == null || job.List.Rows.Count == 0)
                    {
                        job.Done = true;
                        _jobIndex++;
                        continue;
                    }

                    int flushed = PollAndFlushPending();
                    if (flushed > 0)
                    {
                        rowsThisSlice += flushed;
                        ReportRowProgress();
                    }

                    bool rowLimitReached = job.RowCursor >= job.List.Rows.Count || job.RowCursor >= maxRows;
                    if (rowLimitReached && _pendingRows.Count == 0)
                    {
                        job.Done = true;
                        _jobIndex++;
                        if (flushed > 0 && (rowsThisSlice >= maxRowsPerSlice || sw.ElapsedMilliseconds >= sliceMs)) break;
                        continue;
                    }
                    if (flushed > 0 && (rowsThisSlice >= maxRowsPerSlice || sw.ElapsedMilliseconds >= sliceMs)) break;
                    if (rowLimitReached) break;
                    if (rowsThisSlice >= maxRowsPerSlice) break;
                    if (_pendingRows.Count >= MaxPendingRows) break;
                    if (CountActiveQueries() >= MaxInFlightQueries) break;
                    if (sw.ElapsedMilliseconds >= sliceMs && _pendingRows.Count > 0) break;

                    var row = job.List.Rows[job.RowCursor++];
                    StartRowProcessing(job, row, maxRows);
                    ReportRowProgress();
                    if (sw.ElapsedMilliseconds >= sliceMs) break;
                }

                if (AllJobsDone() && _pendingRows.Count == 0) Done = true;
                double sliceElapsed = sw.Elapsed.TotalMilliseconds;
                _tickTotalMs += sliceElapsed;
                if (sliceElapsed > _maxSliceMs) _maxSliceMs = sliceElapsed;
                if (Done)
                {
                    PublishDoneProgress();
                    LogPerfOnce();
                }
            }
            catch (Exception ex)
            {
                _errors.Add("slice: " + ex.GetType().Name + ": " + ex.Message);
                PlainLog.Error("capture", "slice failed: " + ex.Message, ex);
                CancelPendingRows();
                Done = true;
                if (ErrorCode == null)
                {
                    ErrorCode = "CAPTURE_FAILED";
                    ErrorMessage = ex.GetType().Name + ": " + ex.Message;
                    HadFatalError = RowCountsTotal() == 0;
                }
                if (!HadFatalError)
                {
                    string abortReason = "capture aborted after " + RowCountsTotal().ToString(CultureInfo.InvariantCulture) +
                        " row(s): " + ex.GetType().Name + ": " + ex.Message;
                    if (!_partialReasons.Contains(abortReason)) _partialReasons.Add(abortReason);
                }
                PublishDoneProgress();
                LogPerfOnce();
            }
        }

        private int CountActiveQueries()
        {
            int active = 0;
            for (int i = 0; i < _pendingRows.Count; i++)
            {
                var q = _pendingRows[i].Query;
                if (q != null && !q.Done) active++;
            }
            return active;
        }

        private int PollAndFlushPending()
        {
            if (_pendingRows.Count == 0) return 0;
            for (int i = 0; i < _pendingRows.Count; i++)
            {
                var p = _pendingRows[i];
                var q = p.Query;
                if (q != null && !q.Done)
                {
                    long t0 = NowTicks();
                    try { q.Poll(); } catch { }
                    _scratchPollMs += TicksToMs(NowTicks() - t0);
                }
                if (!p.Finalized && (q == null || q.Done))
                {
                    p.HasResult = FinalizeRow(p);
                    p.Finalized = true;
                }
            }
            int flushed = 0;
            while (_pendingRows.Count > 0)
            {
                var head = _pendingRows[0];
                if (!head.Finalized) break;
                _pendingRows.RemoveAt(0);
                if (head.HasResult && head.Dict != null) head.Job?.Rows.Add(head.Dict);
                flushed++;
            }
            return flushed;
        }

        private void CancelPendingRows()
        {
            for (int i = 0; i < _pendingRows.Count; i++)
            {
                try { _pendingRows[i].Query?.Cancel(); } catch { }
            }
            _pendingRows.Clear();
        }

        private void StartRowProcessing(TableCaptureJob job, RowRef row, int maxRows)
        {
            if (job == null || job.Rows.Count + _pendingRows.Count >= maxRows) return;
            if (row == null || string.IsNullOrEmpty(row.ScopePath))
            {
                job.SkippedRows++;
                return;
            }
            var scopeNode = BindingQuery.ReadExistingNode(_root, row.ScopePath);
            if (scopeNode == null)
            {
                job.SkippedRows++;
                return;
            }
            IReadOnlyNode personNode = string.IsNullOrEmpty(row.PersonPath) ? null : BindingQuery.ReadExistingNode(_root, row.PersonPath);
            IReadOnlyNode rowRootNode = null;
            try
            {
                string rowRootPath = RowRootPathFromScope(row.ScopePath);
                if (!string.IsNullOrEmpty(rowRootPath) &&
                    !string.Equals(rowRootPath, row.ScopePath, StringComparison.OrdinalIgnoreCase))
                    rowRootNode = BindingQuery.ReadExistingNode(_root, rowRootPath);
                else
                    rowRootNode = scopeNode;
            }
            catch { }

            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            var jobFields = job.Fields;
            var plans = job.FieldPlans;
            for (int i = 0; i < jobFields.Count; i++)
            {
                var f = jobFields[i];
                if (f != null && !string.IsNullOrEmpty(f.Key)) dict[f.Key] = null;
            }

            _scratchBuffer.Clear();
            var cache = new RowCapture.RowReadCache(job.SnapshotMaxNodes, job.SnapshotMaxDepth);
            HashSet<string> skipFallback = null;
            bool scratchDynamicSensitive = false;
            long extractStart = NowTicks();
            for (int i = 0; i < jobFields.Count; i++)
            {
                var field = jobFields[i];
                if (field == null || string.IsNullOrEmpty(field.Key)) continue;
                var plan = plans != null && i < plans.Count ? plans[i] : null;
                object value = null;
                if (string.Equals(field.Key, "average_rating", StringComparison.OrdinalIgnoreCase) && rowRootNode != null)
                {
                    // The visible Rating cell is the authoritative displayed value; read its
                    // materialized leaf first so squad and scouting agree with the UI.
                    try { value = RowCapture.ResolveAverageRatingFromRowRoot(rowRootNode, cache); } catch { }
                }
                if (value == null)
                {
                    try
                    {
                        value = plan != null
                            ? RowCapture.ResolveFieldPlanned(scopeNode, row.ScopePath, personNode, plan, cache)
                            : RowCapture.ResolveField(scopeNode, row.ScopePath, personNode, field);
                    }
                    catch { }
                }
                if (value == null && job.FieldSlotIndex.TryGetValue(field.Key, out int slotIdx))
                {
                    try
                    {
                        value = RowCapture.ResolveSlotValue(scopeNode, slotIdx, field);
                    }
                    catch { }
                }
                if (value != null)
                {
                    object normalized = NormalizeFieldValue(field, value);
                    if (normalized != null)
                    {
                        dict[field.Key] = normalized;
                        IncrementFill(job, field.Key);
                        continue;
                    }
                    // A real raw value normalized to null (unscouted attribute/sentinel date) is a known blank,
                    // not a missing lookup: do not re-query it or overwrite it with visible UI text.
                    if (skipFallback == null) skipFallback = new HashSet<string>(StringComparer.Ordinal);
                    skipFallback.Add(field.Key);
                    continue;
                }
                if (personNode != null)
                {
                    if (plan != null && plan.CanScratch && plan.ScratchSpec != null)
                    {
                        _scratchBuffer.Add(plan.ScratchSpec);
                        if (plan.DynamicSensitive) scratchDynamicSensitive = true;
                    }
                    else if (plan == null)
                    {
                        string property = RowCapture.PropertyPath(field);
                        if (!string.IsNullOrEmpty(property))
                        {
                            _scratchBuffer.Add(new BindingFieldSpec { Key = field.Key, Path = "t." + property });
                            scratchDynamicSensitive = true;
                        }
                    }
                }
            }
            _extractMs += TicksToMs(NowTicks() - extractStart);

            BindingScopeQuery activeQuery = null;
            if (_scratchBuffer.Count > 0 && personNode != null)
            {
                var query = new BindingScopeQuery();
                bool started = false;
                long qStart = NowTicks();
                try
                {
                    bool firstRow = _queryRowsStarted == 0;
                    _queryRowsStarted++;
                    int stallMs, timeoutMs;
                    if (scratchDynamicSensitive)
                    {
                        // Dynamic references (rating/wage/playing-time) can arrive after fast stat fields;
                        // keep the query alive long enough for the slower mapped person fields.
                        stallMs = firstRow ? 800 : 480;
                        timeoutMs = firstRow ? 4500 : 2800;
                    }
                    else
                    {
                        // Only fast/static identity fields are missing: settle quickly instead of waiting 480 ms.
                        stallMs = firstRow ? 240 : 120;
                        timeoutMs = firstRow ? 1500 : 900;
                    }
                    query.StallMs = stallMs;
                    started = query.Start(_bindings, row.PersonPath, "t", null, _scratchBuffer, timeoutMs);
                }
                catch (Exception ex)
                {
                    _queryErrors++;
                    _errors.Add("scratch: " + ex.GetType().Name + ": " + ex.Message);
                    PlainLog.Warn("capture", "scratch row query failed: " + ex.Message);
                }
                _scratchStartMs += TicksToMs(NowTicks() - qStart);
                if (started) activeQuery = query;
                else query.Cancel();
            }

            _pendingRows.Add(new PendingRow
            {
                Job = job,
                Row = row,
                Dict = dict,
                SkipFallback = skipFallback,
                Query = activeQuery
            });
        }

        private static string RowRootPathFromScope(string scopePath)
        {
            if (string.IsNullOrEmpty(scopePath)) return "";
            int idx = scopePath.IndexOf(".Items.", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return scopePath;
            int start = idx + ".Items.".Length;
            int dot = scopePath.IndexOf('.', start);
            return dot < 0 ? scopePath : scopePath.Substring(0, dot);
        }

        private static object NormalizeFieldValue(FieldDescriptor field, object value)
        {
            object normalized = ValueNormalizer.Normalize(value);
            if (normalized == null) return null;
            if (IsSentinelDate(field, normalized)) return null;
            // FM attributes use -1 (or 0 on some masked views) for "not visible/unscouted"; keep blanks empty, not numeric ratings.
            if (field != null && !string.IsNullOrEmpty(field.Key) && field.Key.StartsWith("attr_", StringComparison.Ordinal) && IsNumeric(normalized))
            {
                double d = Convert.ToDouble(normalized, CultureInfo.InvariantCulture);
                if (d <= 0) return null;
            }
            // FM uses 0 / sentinel values for "no matches rated"; a real match rating is > 0 and <= 10.
            if (field != null && string.Equals(field.Key, "average_rating", StringComparison.OrdinalIgnoreCase) && IsNumeric(normalized))
            {
                double d = Convert.ToDouble(normalized, CultureInfo.InvariantCulture);
                if (d <= 0 || d > 10.0) return null;
                return RowCapture.NormalizeRatingDisplay(d);
            }
            return normalized;
        }

        private static bool IsNumeric(object value)
        {
            return value is long || value is int || value is double || value is float || value is decimal;
        }

        private static bool IsSentinelDate(FieldDescriptor field, object value)
        {
            if (field == null || !(value is string s)) return false;
            string k = field.Key ?? "";
            if (!(k.IndexOf("expiry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  k.IndexOf("date", StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            return s.StartsWith("1900-01-0", StringComparison.Ordinal) || s.StartsWith("0001-01-0", StringComparison.Ordinal);
        }

        private static void IncrementFill(TableCaptureJob job, string key)
        {
            if (job.FieldFills.ContainsKey(key)) job.FieldFills[key]++;
            else job.FieldFills[key] = 1;
        }

        private bool FinalizeRow(PendingRow pending)
        {
            if (pending == null) return false;
            var job = pending.Job;
            var row = pending.Row;
            var dict = pending.Dict;
            var query = pending.Query;
            var skipFallback = pending.SkipFallback;
            if (job == null || dict == null) return false;

            try
            {
                if (query != null && query.Values != null && query.Values.Count > 0)
                {
                    foreach (var kv in query.Values)
                    {
                        if (kv.Value == null || !dict.ContainsKey(kv.Key)) continue;
                        if (dict[kv.Key] != null) continue;
                        FieldDescriptor descriptor = null;
                        if (job.FieldByKey != null) job.FieldByKey.TryGetValue(kv.Key, out descriptor);
                        else
                        {
                            foreach (var f in job.Fields)
                                if (f != null && f.Key == kv.Key) { descriptor = f; break; }
                        }
                        object normalized = NormalizeFieldValue(descriptor, kv.Value);
                        if (normalized == null)
                        {
                            if (skipFallback == null) skipFallback = new HashSet<string>(StringComparer.Ordinal);
                            skipFallback.Add(kv.Key);
                            continue;
                        }
                        dict[kv.Key] = normalized;
                        job.ScratchFieldFills++;
                        IncrementFill(job, kv.Key);
                    }
                    job.ScratchRows++;
                }

                // Last resort: visible text on the row, explicitly counted and reported as a partial reason.
                long fallbackStart = NowTicks();
                RowCapture.UiTextMap uiMap = null;
                foreach (var field in job.Fields)
                {
                    if (field == null || string.IsNullOrEmpty(field.Key)) continue;
                    object v = null;
                    if (dict.TryGetValue(field.Key, out v) && v != null) continue;
                    if (skipFallback != null && skipFallback.Contains(field.Key)) continue;
                    if (field.Key.StartsWith("attr_", StringComparison.Ordinal)) continue;
                    if (uiMap == null)
                    {
                        uiMap = new RowCapture.UiTextMap();
                        try { uiMap.Build(_bindings, row?.Element); } catch { }
                    }
                    string text = null;
                    try { text = uiMap.Lookup(field); } catch { }
                    if (!string.IsNullOrEmpty(text))
                    {
                        dict[field.Key] = text;
                        job.FallbackFields++;
                        IncrementFill(job, field.Key);
                    }
                }
                _fallbackMs += TicksToMs(NowTicks() - fallbackStart);
                return true;
            }
            catch (Exception ex)
            {
                _errors.Add("row: " + ex.GetType().Name + ": " + ex.Message);
                try { query?.Cancel(); } catch { }
                return false;
            }
        }

        private int RowCountsTotal()
        {
            int n = 0;
            foreach (var j in _jobs) n += j.Rows.Count;
            return n;
        }

        private void FillDiagnostics()
        {
            var tableDiags = new List<object>();
            foreach (var j in _jobs)
            {
                var d = new Dictionary<string, object>
                {
                    ["name"] = j.Preset?.Name ?? "",
                    ["factory"] = j.Preset?.Factory ?? "",
                    ["capturedRows"] = j.Rows.Count,
                    ["materializedRows"] = j.MaterializedRows,
                    ["listItemCount"] = j.List != null ? j.List.ItemCount : -1,
                    ["listPath"] = j.List?.ListPath ?? "",
                    ["skippedRows"] = j.SkippedRows,
                    ["uiFallbackFields"] = j.FallbackFields,
                    ["scratchRows"] = j.ScratchRows,
                    ["scratchFieldFills"] = j.ScratchFieldFills,
                    ["done"] = j.Done
                };
                if (!string.IsNullOrEmpty(j.AssignmentNote)) d["note"] = j.AssignmentNote;
                if (j.MetricLabel != null) d["metricLabel"] = j.MetricLabel;
                if (j.MetricId != null) d["metricId"] = j.MetricId;
                d["fieldFills"] = new Dictionary<string, int>(j.FieldFills, StringComparer.Ordinal);
                tableDiags.Add(d);
                RowCounts[j.Preset?.Name ?? ("table" + j.TableIndex)] = j.Rows.Count;
            }
            Diagnostics["tables"] = tableDiags;
            Diagnostics["scratchQuery"] = new Dictionary<string, object>
            {
                ["rowsStarted"] = _queryRowsStarted,
                ["errors"] = _queryErrors,
                ["timeoutMs"] = _queryTimeoutMs
            };
            if (_errors.Count > 0) Diagnostics["errors"] = _errors;
            Diagnostics["partialReasons"] = new List<string>(_partialReasons);
        }

        /// <summary>Cancels all in-flight row queries and releases every scratch binding node. Main thread only.</summary>
        public void Cancel()
        {
            CancelPendingRows();
            Done = true;
        }

        /// <summary>Builds the plain ExportDocument after Done. Call FillDiagnostics first (automatic).</summary>
        public ExportDocument BuildDocument()
        {
            FillDiagnostics();
            foreach (var job in _jobs)
            {
                if (job.FallbackFields > 0)
                {
                    string reason = "ui_tree_fallback used for " + job.FallbackFields +
                        " field value(s) in table '" + (job.Preset?.Name ?? "") + "'";
                    if (!_partialReasons.Contains(reason)) _partialReasons.Add(reason);
                }
                if (job.Rows.Count > 0)
                {
                    foreach (var field in job.Fields)
                    {
                        if (field == null || string.IsNullOrEmpty(field.Key)) continue;
                        if (job.FieldFills.TryGetValue(field.Key, out int fills) && fills == 0)
                        {
                            string reason = "unfilled field '" + field.Key + "' (0/" +
                                job.Rows.Count.ToString(CultureInfo.InvariantCulture) + " rows) in table '" +
                                (job.Preset?.Name ?? "") + "'";
                            if (!_partialReasons.Contains(reason)) _partialReasons.Add(reason);
                        }
                    }
                }
            }
            var previewRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tables = new List<ExportTable>();
            var docFields = new Dictionary<string, FieldDescriptor>(StringComparer.Ordinal);
            foreach (var job in _jobs)
            {
                var preset = job.Preset;
                var fields = new List<FieldDescriptor>();
                foreach (var f in job.Fields) if (f != null) fields.Add(f);
                string name = string.IsNullOrWhiteSpace(preset.Name) ? (Kind == KindSquad ? "squad" : Kind == KindPlayers ? "players" : "table") : preset.Name;
                var rows = job.Rows;
                if (Kind == KindCompetition &&
                    ((preset.Factory ?? "").IndexOf("CompetitionSiteTeamStats", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     (preset.Factory ?? "").IndexOf("CompetitionSitePlayerStats", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    // Long generic stat tables must carry the selected metric/scope per row so CSVs remain
                    // self-describing even without the JSON envelope.
                    AddSyntheticField(fields, docFields, "competition", "Competition", name);
                    AddSyntheticField(fields, docFields, "scope", "Scope", name);
                    AddSyntheticField(fields, docFields, "metric_id", "Metric ID", name);
                    AddSyntheticField(fields, docFields, "metric_label", "Metric Label", name);
                    var enriched = new List<Dictionary<string, object?>>(rows.Count);
                    foreach (var sourceRow in rows)
                    {
                        var row = new Dictionary<string, object?>(sourceRow, StringComparer.Ordinal)
                        {
                            ["competition"] = _metaCompetition,
                            ["scope"] = name,
                            ["metric_id"] = job.MetricId,
                            ["metric_label"] = job.MetricLabel
                        };
                        enriched.Add(row);
                    }
                    rows = enriched;
                }
                AddDuplicateUidReason(name, fields, rows);
                var table = new ExportTable
                {
                    Name = name,
                    CsvFile = preset.Csv ?? "",
                    SheetName = preset.Sheet ?? "",
                    WriteSheet = preset.WriteSheet,
                    Fields = fields,
                    Rows = rows
                };
                tables.Add(table);
                foreach (var f in fields)
                {
                    if (!string.IsNullOrEmpty(f.Key) && !docFields.ContainsKey(f.Key)) docFields[f.Key] = f;
                }
            }

            string source = Kind == KindSquad ? "squad_ui_binding" : Kind == KindCompetition ? "competition_ui_binding" : "player_search_ui";
            var doc = new ExportDocument
            {
                Schema = 1,
                Kind = Kind == KindPlayers ? "players_snapshot" : Kind,
                CapturedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                GameDate = _metaGameDate ?? "",
                Build = ExporterSettings.Build,
                InteropHash = ExporterSettings.InteropHash,
                Save = new SaveInfo { Key = SaveKey, Name = string.IsNullOrWhiteSpace(_metaSaveName) ? SaveKey : _metaSaveName },
                Source = source,
                Tier = "ui_binding",
                Partial = _partialReasons.Count > 0 || Kind == KindPlayers,
                PartialReasons = new List<string>(_partialReasons),
                Extra = new Dictionary<string, object>(),
                Fields = docFields,
                Data = new Dictionary<string, object>(),
                Tables = tables,
                SnapshotId = SnapshotId,
                AfterMatchId = string.IsNullOrEmpty(AfterMatchId) ? null : AfterMatchId
            };

            if (Kind == KindPlayers)
            {
                doc.Partial = true;
                if (!doc.PartialReasons.Contains("only materialized rows captured; row-model enumeration not yet proven"))
                    doc.PartialReasons.Add("only materialized rows captured; row-model enumeration not yet proven");
            }

            if (string.IsNullOrWhiteSpace(_metaTeam) && tables.Count > 0 && tables[0].Rows.Count > 0)
            {
                foreach (var key in new[] { "team", "team_name", "club", "club_name" })
                {
                    string majority = MajorityString(tables[0].Rows, key);
                    if (!string.IsNullOrEmpty(majority))
                    {
                        _metaTeam = majority;
                        _metaTeamPath = "row-majority:" + key;
                        break;
                    }
                }
            }

            var extra = doc.Extra;
            extra["gameDateSource"] = _metaDateSource ?? "";
            extra["saveSource"] = _metaSaveSource ?? "";
            extra["team"] = _metaTeam;
            extra["teamSource"] = _metaTeamPath ?? "unavailable";
            extra["competition"] = _metaCompetition;
            extra["competitionSource"] = _metaCompetitionPath ?? "unavailable";
            if (Kind == KindSquad || Kind == KindPlayers)
            {
                var sv = new Dictionary<string, object>
                {
                    ["source"] = "StreamedTableViewSettingsCollection.GetLastSelectedTableView",
                    ["available"] = _selectedView != null && _selectedView.Found,
                    ["collection"] = _selectedView?.SourceCollection ?? "",
                    ["view"] = _selectedView?.ViewName ?? "",
                    ["viewKey"] = _selectedView?.ViewKey ?? "",
                    ["columnCount"] = _selectedView?.Columns.Count ?? 0,
                    ["columns"] = _selectedView != null ? new List<string>(_selectedView.Columns) : new List<string>(),
                    ["fallbackColumns"] = _selectedView != null ? new List<string>(_selectedView.FallbackFields) : new List<string>(),
                    ["title"] = _selectedView == null || !_selectedView.Found ? "full preset (selected view unavailable)" : _selectedView.ViewName
                };
                extra["selectedView"] = sv;
                if (_selectedView != null && _selectedView.Found)
                {
                    extra["selectedViewName"] = _selectedView.ViewName;
                    extra["selectedViewColumns"] = new List<string>(_selectedView.Columns);
                }
            }
            if (Kind == KindCompetition)
            {
                extra["competitionKey"] = _metaCompetition ?? "competition";
                extra["metric_id"] = _firstMetricId;
                extra["metric_label"] = _firstMetricLabel;
                extra["metric_source"] = _firstMetricSource ?? "unavailable";
                extra["missingTables"] = MissingTableNames();
                var statTables = new List<object>();
                foreach (var j in _jobs)
                {
                    if (j.MetricLabel == null && j.MetricId == null) continue;
                    statTables.Add(new Dictionary<string, object>
                    {
                        ["table"] = j.Preset?.Name ?? "",
                        ["metric_id"] = j.MetricId,
                        ["metric_label"] = j.MetricLabel,
                        ["selectedColumns"] = new List<string>(j.SelectedViewColumns)
                    });
                }
                if (statTables.Count > 0) extra["statTables"] = statTables;
                var compViews = new Dictionary<string, object>();
                foreach (var j in _jobs)
                {
                    compViews[j.Preset?.Name ?? ("table" + j.TableIndex)] = new Dictionary<string, object>
                    {
                        ["selectedColumns"] = new List<string>(j.SelectedViewColumns),
                        ["slots"] = new Dictionary<string, int>(j.FieldSlotIndex, StringComparer.Ordinal)
                    };
                }
                extra["competitionViews"] = compViews;
            }
            if (Kind == KindPlayers)
            {
                extra["filter"] = _metaFilter;
                extra["filterSource"] = _metaFilterPath ?? "unavailable";
                extra["expectedCount"] = _metaExpectedCount;
            }
            extra["panelIds"] = new List<string>(PanelIds);
            int captured = 0;
            foreach (var job in _jobs) captured += job.Rows.Count;
            extra["rowCount"] = captured;
            extra["materializedRows"] = _jobs.Count > 0 ? _jobs[0].MaterializedRows : 0;
            extra["snapshotId"] = SnapshotId;
            return doc;
        }

        private static void AddSyntheticField(List<FieldDescriptor> fields, Dictionary<string, FieldDescriptor> docFields, string key, string label, string group)
        {
            if (fields.Exists(f => f != null && string.Equals(f.Key, key, StringComparison.Ordinal))) return;
            var field = new FieldDescriptor
            {
                Key = key,
                Label = label,
                Column = "derived:" + key,
                Factory = "context",
                Path = "context",
                Tier = "derived",
                Group = group
            };
            fields.Add(field);
            if (!docFields.ContainsKey(key)) docFields[key] = field;
        }

        private void AddDuplicateUidReason(string tableName, List<FieldDescriptor> fields, List<Dictionary<string, object?>> rows)
        {
            if (fields == null || rows == null || rows.Count < 2) return;
            string uidKey = null;
            foreach (var f in fields)
            {
                if (f != null && (f.Key == "uid" || f.Key == "player_uid" || f.Key == "unique_id")) { uidKey = f.Key; break; }
            }
            if (uidKey == null) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int duplicates = 0;
            foreach (var row in rows)
            {
                if (row == null || !row.TryGetValue(uidKey, out var v) || v == null) continue;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
                if (s.Length > 0 && !seen.Add(s)) duplicates++;
            }
            if (duplicates > 0)
            {
                string reason = "table '" + tableName + "' contains " + duplicates.ToString(CultureInfo.InvariantCulture) +
                                " duplicate " + uidKey + " row(s); verify row recycling/viewport";
                if (!_partialReasons.Contains(reason)) _partialReasons.Add(reason);
            }
        }

        private static string MajorityString(List<Dictionary<string, object?>> rows, string key)
        {
            if (rows == null || rows.Count == 0) return null;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row == null || !row.TryGetValue(key, out var v) || v == null) continue;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                if (string.IsNullOrEmpty(s)) continue;
                counts.TryGetValue(s, out var c);
                counts[s] = c + 1;
            }
            string best = null;
            int bestCount = 0;
            foreach (var kv in counts)
            {
                if (kv.Value > bestCount) { best = kv.Key; bestCount = kv.Value; }
            }
            return best;
        }

        private List<string> MissingTableNames()
        {
            var missing = new List<string>();
            foreach (var job in _jobs)
                if (job.List == null) missing.Add(job.Preset?.Name ?? ("table" + job.TableIndex));
            return missing;
        }

        public Dictionary<string, object> BuildDiagnosticsForResult()
        {
            FillDiagnostics();
            var d = new Dictionary<string, object>(Diagnostics);
            d["kind"] = Kind;
            d["snapshotId"] = SnapshotId;
            d["saveKey"] = SaveKey;
            d["panelIds"] = new List<string>(PanelIds);
            d["rowCounts"] = new Dictionary<string, int>(RowCounts);
            d["partialReasons"] = new List<string>(_partialReasons);
            if (!string.IsNullOrEmpty(ErrorCode)) d["errorCode"] = ErrorCode;
            if (!string.IsNullOrEmpty(ErrorMessage)) d["errorMessage"] = ErrorMessage;
            return d;
        }
    }
}
