using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using DataDerby.Exporter.Binding;
using DataDerby.Exporter.Core;
using SI.Bindable;
using UnityEngine;
using UnityEngine.UIElements;

namespace DataDerby.Exporter.Capture
{
    /// <summary>
    /// Panel-aware, read-only competition extractor for FM27 27.2.0. Reads the
    /// live binding-tree list rows directly and emits one table for the active
    /// competition view (league table, xG table, team stats or player stats).
    /// </summary>
    internal sealed class CompetitionCaptureSession
    {
        public string Kind = "competition";
        public string CommandId = "";
        public string SaveKey = "default";
        public string SnapshotId = "";
        public bool Done { get; private set; }
        public bool HadFatalError { get; private set; }
        public string ErrorCode;
        public string ErrorMessage;
        public Dictionary<string, int> RowCounts = new Dictionary<string, int>();
        public Dictionary<string, object> Diagnostics = new Dictionary<string, object>();
        public ExportDocument Document;
        public string PanelId = "";
        public string TableName = "";

        private readonly List<string> _partialReasons = new List<string>();
        private readonly List<string> _errors = new List<string>();
        private BindingSubsystem _bindings;
        private IReadOnlyNode _root;
        private string _gameDate = "";
        private string _saveSource = "";
        private string _gameDateSource = "";
        private string _saveName = "";
        private string _competition = "";
        private string _country = "";
        private string _continent = "";
        private string _metricLabel = "";
        private string _metricId = "";
        private string _metricSource = "";
        private List<string> _headerLabels = new List<string>();
        private string _bindingStatHeader = "";
        private string _bindingContextHeader1 = "";
        private string _bindingContextHeader2 = "";
        private string _selectedListPath = "";
        private string _candidateListPath = "";
        private string _countrySource = "unavailable";
        private string _continentSource = "unavailable";
        private string _activeCompPath = "";
        private bool _activeCompPathSearched;
        private BindingScopeQuery _contextQuery;
        private bool _pendingFinalize;
        private DateTime _contextQueryDeadlineUtc;
        private Task<CompetitionCacheMergeResult> _cacheMergeTask;
        private List<CompetitionCachedSection> _cacheCurrentDtos;
        private DateTime _cacheMergeDeadlineUtc;
        private bool _cacheMergeStarted;
        private DirectCompetitionStatsJob _directJob;
        private bool _directApplied;
        private bool _directStatsApplied;
        private int _directTeamCaptured;
        private int _directTeamExpected;
        private int _directPlayerCaptured;
        private int _directPlayerExpected;

        // ---- multi-section aggregation state ----
        private sealed class CapturedSection
        {
            public string TableName = "";
            public string PanelId = "";
            public string ListPath = "";
            public string SectionLabel = "";
            public string MetricLabel = "";
            public string MetricId = "";
            public string MetricSource = "unavailable";
            public List<string> HeaderLabels = new List<string>();
            public string HeaderSource = "unavailable";
            public List<Dictionary<string, object>> HeaderLayout = new List<Dictionary<string, object>>();
            public string BindingStatHeader = "";
            public string BindingContextHeader1 = "";
            public string BindingContextHeader2 = "";
            public Dictionary<string, object> ContextLabels = new Dictionary<string, object>();
            public Dictionary<string, string> FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            public string SectionKey = "";
            public string ValueHeader = "";
            public string ContextHeader1 = "";
            public string ContextHeader2 = "";
            public string ContextMetric1 = "";
            public string ContextMetric2 = "";
            public string SectionHeaders = "";
            public string CapturedUtc = "";
            public ExportTable Table;
            public long LabelScanMs;
            public bool BindingOnly;
        }

        private sealed class HeaderCellCandidate
        {
            public string Text = "";
            public float X;
            public float Y;
            public float Width;
            public float Height;
            public float CenterX;
        }

        private sealed class UiTextItem
        {
            public VisualElement Element;
            public string Name = "";
            public string Ancestor1 = "";
            public string Ancestor2 = "";
            public string RawText = "";
            public string Text = "";
            public Rect Rect;
        }

        private sealed class UiGeoContainer
        {
            public VisualElement Element;
            public string ElementName = "";
        }

        private sealed class PanelUiSnapshot
        {
            public string PanelId = "";
            public VisualElement Root;
            public readonly List<UiTextItem> Texts = new List<UiTextItem>();
            public readonly List<UiGeoContainer> GeoContainers = new List<UiGeoContainer>();
        }

        private readonly List<CapturedSection> _sections = new List<CapturedSection>();
        private readonly HashSet<string> _tableSignatures = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, IReadOnlyNode> _nodeCache = new Dictionary<string, IReadOnlyNode>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _listMaterializedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _bindingOnlyListPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _sectionHints = new List<string>();
        private readonly Dictionary<string, PanelUiSnapshot> _panelUiCache = new Dictionary<string, PanelUiSnapshot>(StringComparer.OrdinalIgnoreCase);
        private List<OpenPanelInfo> _openPanels = new List<OpenPanelInfo>();
        private ExportTable _pendingExtractedTable;
        private List<Dictionary<string, object>> _lastHeaderLayout = new List<Dictionary<string, object>>();
        private string _lastHeaderSource = "unavailable";
        private long _lastLabelScanMs;
        private Stopwatch _totalSw;
        private Stopwatch _listScanSw;
        private Stopwatch _extractSw;
        private Stopwatch _contextQuerySw;
        private Stopwatch _contextMetadataSw;
        private long _perfListScanMs;
        private long _perfExtractionMs;
        private long _perfLabelScanMs;
        private long _perfLabelScanCount;
        private long _perfContextQueryMs;
        private long _perfContextMetadataMs;
        private long _perfTotalMs;
        private Dictionary<string, object> _cacheCoverage = new Dictionary<string, object>();
        private string _contextQueryMode = "none";
        private int _extractionSlot;
        private int _extractionSlots = 1;
        private bool _perfSummaryLogged;

        private static readonly string[] PriorityPanels =
        {
            "CompetitionSitePlayerStatsCard", "CompetitionSiteTeamStatsCard", "XGTableCard",
            "CompetitionStagesCard", "CompetitionLeague", "CompetitionSite"
        };

        public bool Start(string commandId, ExporterPreset preset)
        {
            CommandId = commandId ?? "";
            _totalSw = Stopwatch.StartNew();
            try
            {
                ExportProgress.Report(5, "Planning competition capture");
                _bindings = BindingQuery.FindSubsystem();
                _root = BindingQuery.RootNode(_bindings);
                if (_bindings == null || _root == null)
                    return Fatal("NO_BINDINGS", "BindingSubsystem or binding root not found.");

                ReadContext();
                _listScanSw = Stopwatch.StartNew();
                var openPanels = PanelDiscovery.GetOpenPanels();
                _openPanels = openPanels ?? new List<OpenPanelInfo>();
                Diagnostics["openPanels"] = PanelNames(_openPanels);
                string[] competitionTokens = { "Competition", "XGTableCard", "CompetitionSite", "CompetitionStagesCard", "CompetitionLeague" };
                var matchedPanels = new List<OpenPanelInfo>();
                foreach (var p in _openPanels)
                    if (PanelDiscovery.MatchesPanel(p, competitionTokens)) matchedPanels.Add(p);
                if (matchedPanels.Count == 0)
                    return Fatal("NO_PANEL", "No competition screen is open. Open Competition -> Stages (league table / xG) or Competition -> Stats (team/player stats), then export again.");

                Diagnostics["matchedPanels"] = PanelNames(matchedPanels);
                ExportProgress.Report(10, "Scanning competition sections");
                var listErrors = new List<string>();
                var lists = DiscoverCompetitionLists(matchedPanels, listErrors);
                AppendBindingTreeSectionCandidates(lists);
                CollectSectionHintsFromLists(lists);
                _listScanSw.Stop();
                _perfListScanMs = _listScanSw.ElapsedMilliseconds;
                if (listErrors.Count > 0) Diagnostics["listErrors"] = listErrors;
                if (_sectionHints.Count > 0) Diagnostics["availableSections"] = new List<string>(_sectionHints);
                PlainLog.Info("perf", "competition listScan ms=" + _perfListScanMs.ToString(CultureInfo.InvariantCulture) +
                    " panels=" + _openPanels.Count.ToString(CultureInfo.InvariantCulture) +
                    " matched=" + matchedPanels.Count.ToString(CultureInfo.InvariantCulture) +
                    " lists=" + lists.Count.ToString(CultureInfo.InvariantCulture) +
                    " hints=" + _sectionHints.Count.ToString(CultureInfo.InvariantCulture));

                var candidates = BuildOrderedExtractableCandidates(lists);
                _extractionSlots = Math.Max(1, candidates.Count);
                ExportProgress.Report(18, "Preparing competition extraction");
                _extractSw = Stopwatch.StartNew();
                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    _extractionSlot = ci;
                    var list = candidates[ci];
                    if (list == null || string.IsNullOrEmpty(list.ListPath)) continue;
                    var listNode = GetListNodeCached(list.ListPath);
                    if (listNode == null) continue;
                    TryExtract(PriorityTokenForPanel(list.PanelId), list, listNode);
                }
                _extractSw.Stop();
                _perfExtractionMs = _extractSw.ElapsedMilliseconds;
                Diagnostics["lists"] = BuildListDiagnostics(lists);
                PlainLog.Info("perf", "competition extraction ms=" + _perfExtractionMs.ToString(CultureInfo.InvariantCulture) +
                    " sections=" + _sections.Count.ToString(CultureInfo.InvariantCulture) +
                    " rows=" + TotalCapturedRows().ToString(CultureInfo.InvariantCulture) +
                    " labelScanMs=" + _perfLabelScanMs.ToString(CultureInfo.InvariantCulture) +
                    " labelScans=" + _perfLabelScanCount.ToString(CultureInfo.InvariantCulture));

                ExportProgress.Report(20, "Capturing competition stats");
                bool directStarted = false;
                try
                {
                    _directJob = new DirectCompetitionStatsJob();
                    directStarted = _directJob.Start(_bindings, _root, null);
                    if (!directStarted) _directJob = null;
                }
                catch (Exception ex)
                {
                    PlainLog.Warn("competition", "direct stats job start failed (fail-open): " + ex.GetType().Name + ": " + ex.Message);
                    _directJob = null;
                }
                Diagnostics["directStatsStarted"] = directStarted;

                if ((_sections.Count == 0 || _tables.Count == 0) && !directStarted)
                {
                    TableName = "";
                    return Fatal("NO_TABLE", "Competition screen is open (" + string.Join(", ", PanelNames(matchedPanels)) +
                        ") but no recognised league table, xG table, team stats or player stats list is materialised. Open Competition -> Stages -> League Table/xG Table or Competition -> Stats.");
                }
                if (_sections.Count == 0 && matchedPanels.Count > 0)
                    _selectedPanel = matchedPanels[0].PanelId ?? "";

                PanelId = _selectedPanel ?? "";
                ExportProgress.Report(88, "Competition sections extracted");
                _contextMetadataSw = Stopwatch.StartNew();
                ExportProgress.Report(90, "Reading competition context");
                CaptureContextMetadata(matchedPanels, lists, wantedPanelId());
                _contextMetadataSw.Stop();
                _perfContextMetadataMs = _contextMetadataSw.ElapsedMilliseconds;
                if (_contextQuery != null && _contextQuery.Done)
                {
                    ApplyContextQueryResults();
                    _contextQuery = null;
                }
                _pendingFinalize = true;
                _cacheMergeStarted = false;
                Done = false;
                if (_contextQuery == null)
                    StartCachePhaseAfterContext();
                return true;
            }
            catch (Exception ex)
            {
                _errors.Add(ex.GetType().Name + ": " + ex.Message);
                PlainLog.Error("competition", "capture failed: " + ex.GetType().Name + ": " + ex.Message, ex);
                return Fatal("CAPTURE_FAILED", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private string _selectedPanel = "";
        private string wantedPanelId() => _selectedPanel ?? "";

        public void Tick()
        {
            if (!_pendingFinalize)
            {
                Done = true;
                return;
            }
            try
            {
                if (_directJob != null && !_directApplied)
                {
                    if (!_directJob.Done) _directJob.Tick();
                    if (_contextQuery != null && !_contextQuery.Done)
                    {
                        try { _contextQuery.Poll(); } catch { }
                    }
                    if (!_directJob.Done)
                    {
                        int total = _directJob.ProgressTotal;
                        int done = _directJob.ProgressDone;
                        int pct = total > 0 ? 20 + (int)(66.0 * Math.Min(1.0, (double)done / total)) : 24;
                        string stage = total > 0
                            ? "Capturing competition stats " + done.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture)
                            : "Resolving competition stat references";
                        ExportProgress.Report(pct, stage);
                        return;
                    }
                    var directOutcome = _directJob.Outcome;
                    ApplyDirectOutcome(directOutcome);
                    _directApplied = true;
                    if (_sections.Count == 0 || _tables.Count == 0)
                    {
                        _directJob = null;
                        _pendingFinalize = false;
                        Fatal("NO_TABLE", "Competition screen is open but neither UI lists nor internal reference stats could be read.");
                        return;
                    }
                    ExportProgress.Report(90, "Competition stats captured");
                }
                if (!_cacheMergeStarted)
                {
                    if (_contextQuery != null && !_contextQuery.Done)
                    {
                        try { _contextQuery.Poll(); } catch { }
                    }
                    bool contextDone = _contextQuery == null || _contextQuery.Done || DateTime.UtcNow >= _contextQueryDeadlineUtc;
                    if (!contextDone)
                    {
                        ExportProgress.Report(90, "Resolving competition context");
                        return;
                    }
                    ExportProgress.Report(94, "Finalizing competition export");
                    StartCachePhaseAfterContext();
                }

                if (_cacheMergeTask != null && !_cacheMergeTask.IsCompleted && DateTime.UtcNow < _cacheMergeDeadlineUtc)
                {
                    ExportProgress.Report(95, "Merging competition cache");
                    return;
                }
                CompleteCacheAndFinalizeDocument();
            }
            catch (Exception ex)
            {
                _pendingFinalize = false;
                _cacheMergeStarted = false;
                _cacheMergeTask = null;
                try { _contextQuery?.Cancel(); } catch { }
                _contextQuery = null;
                try { PassProgressFailure(); } catch { }
                PlainLog.Error("competition", "competition finalize failed (fail-open): " + ex.GetType().Name + ": " + ex.Message, ex);
                Fatal("CAPTURE_FAILED", ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void PassProgressFailure()
        {
            ExportProgress.Set(ExportProgress.Percent, "Failed");
        }

        public void Cancel()
        {
            try { _directJob?.Cancel(); } catch { }
            try { _contextQuery?.Cancel(); } catch { }
            _contextQuery = null;
            _pendingFinalize = false;
            _cacheMergeStarted = false;
            _cacheMergeTask = null;
            Done = true;
        }

        public ExportDocument BuildDocument() => Document;

        public Dictionary<string, object> BuildDiagnosticsForResult()
        {
            var d = new Dictionary<string, object>(Diagnostics);
            d["kind"] = "competition";
            d["snapshotId"] = SnapshotId;
            d["saveKey"] = SaveKey;
            d["partialReasons"] = new List<string>(_partialReasons);
            d["rowCounts"] = new Dictionary<string, int>(RowCounts);
            if (_errors.Count > 0) d["errors"] = new List<string>(_errors);
            if (!string.IsNullOrEmpty(ErrorCode)) d["errorCode"] = ErrorCode;
            if (!string.IsNullOrEmpty(ErrorMessage)) d["errorMessage"] = ErrorMessage;
            return d;
        }

        private bool Fatal(string code, string message)
        {
            HadFatalError = true;
            ErrorCode = code;
            ErrorMessage = message;
            _errors.Add(code + ": " + message);
            PlainLog.Error("competition", code + ": " + message);
            _pendingFinalize = false;
            _cacheMergeStarted = false;
            _cacheMergeTask = null;
            Done = true;
            Diagnostics["partialReasons"] = new List<string>(_partialReasons);
            if (_totalSw != null) { try { _totalSw.Stop(); } catch { } _perfTotalMs = _totalSw.ElapsedMilliseconds; }
            if (!_perfSummaryLogged)
            {
                _perfSummaryLogged = true;
                PlainLog.Info("perf", "competition aborted code=" + code + " totalMs=" + _perfTotalMs.ToString(CultureInfo.InvariantCulture));
            }
            return false;
        }

        private static bool PanelMatchesPriority(string panelId, string wanted)
        {
            if (string.IsNullOrEmpty(panelId)) return false;
            if (panelId.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
            if (wanted.EndsWith("Card", StringComparison.OrdinalIgnoreCase))
                return panelId.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0;
            if (wanted == "CompetitionLeague")
                return panelId.IndexOf("CompetitionLeague", StringComparison.OrdinalIgnoreCase) >= 0;
            if (wanted == "CompetitionSite")
                return panelId.Equals("CompetitionSite", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static List<string> PanelNames(IEnumerable<OpenPanelInfo> panels)
        {
            var list = new List<string>();
            foreach (var p in panels) if (p != null && !string.IsNullOrEmpty(p.PanelId)) list.Add(p.PanelId);
            return list;
        }

        private static string SafeNodeName(IReadOnlyNode node)
        {
            if (node == null) return "";
            try { return node.Name ?? ""; } catch { return ""; }
        }

        private IReadOnlyNode GetListNodeCached(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (_nodeCache.TryGetValue(path, out var cached)) return cached;
            var node = BindingQuery.ReadExistingNode(_root, path);
            _nodeCache[path] = node;
            return node;
        }

        private static bool IsNestedRowListPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.IndexOf(".Items.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf(".items1.", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsCategoryListPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.IndexOf("CategoriesList", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string PriorityTokenForPanel(string panelId)
        {
            foreach (var wanted in PriorityPanels)
                if (PanelMatchesPriority(panelId, wanted)) return wanted;
            return "";
        }

        private static int PriorityIndexForPanel(string panelId)
        {
            for (int i = 0; i < PriorityPanels.Length; i++)
                if (PanelMatchesPriority(panelId, PriorityPanels[i])) return i;
            return PriorityPanels.Length;
        }

        private List<ListCandidate> DiscoverCompetitionLists(List<OpenPanelInfo> panels, List<string> errors)
        {
            var result = new List<ListCandidate>();
            if (_bindings == null || _root == null || panels == null) return result;
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var panel in panels)
            {
                if (panel?.Root == null) continue;
                try
                {
                    var stack = new Stack<VisualElement>();
                    stack.Push(panel.Root);
                    int visited = 0;
                    const int maxElements = 80000;
                    while (stack.Count > 0 && visited++ < maxElements)
                    {
                        var el = stack.Pop();
                        if (el == null) continue;
                        try
                        {
                            var list = el.TryCast<StreamedListView>();
                            if (list != null)
                            {
                                string path = "";
                                try
                                {
                                    var key = list.Key;
                                    var node = _bindings.GetNode(ref key);
                                    if (node != null) path = BindingQuery.BuildPath(node, _root) ?? "";
                                }
                                catch { }
                                if (!string.IsNullOrEmpty(path) && seenPaths.Add(path))
                                {
                                    var c = new ListCandidate
                                    {
                                        ListElement = list,
                                        ListPath = path,
                                        PanelId = panel.PanelId ?? "",
                                        PanelInstance = panel.InstanceName ?? ""
                                    };
                                    try { c.ListType = list.GetType()?.Name ?? "StreamedListView"; }
                                    catch { c.ListType = "StreamedListView"; }
                                    try { c.ItemCount = list.ItemCount; } catch { c.ItemCount = -1; }
                                    result.Add(c);
                                }
                            }
                        }
                        catch { }
                        try
                        {
                            int count = el.childCount;
                            for (int i = count - 1; i >= 0; i--)
                            {
                                VisualElement child = null;
                                try { child = el.ElementAt(i); } catch { }
                                if (child != null) stack.Push(child);
                            }
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    errors?.Add("panel " + panel.PanelId + " walk failed: " + ex.GetType().Name + ": " + ex.Message);
                    PlainLog.Warn("panels", "panel walk failed: " + panel.PanelId + " " + ex.Message);
                }
            }
            return result;
        }

        private void AppendBindingTreeSectionCandidates(List<ListCandidate> lists)
        {
            if (lists == null || _root == null) return;
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lists)
                if (l != null && !string.IsNullOrEmpty(l.ListPath)) known.Add(l.ListPath);
            var bases = new List<ListCandidate>(lists);
            foreach (var baseList in bases)
            {
                if (baseList == null || string.IsNullOrEmpty(baseList.ListPath)) continue;
                if (IsNestedRowListPath(baseList.ListPath)) continue;
                var listNode = GetListNodeCached(baseList.ListPath);
                if (listNode == null) continue;
                IReadOnlyNode parent = null;
                try { parent = listNode.Parent; } catch { }
                for (int level = 0; level < 2 && parent != null; level++)
                {
                    try
                    {
                        var child = parent.FirstChild;
                        int guard = 0;
                        while (child != null && guard++ < 64)
                        {
                            string name = SafeNodeName(child);
                            if (!name.Equals("Items", StringComparison.OrdinalIgnoreCase) &&
                                !name.Equals("items1", StringComparison.OrdinalIgnoreCase))
                            {
                                string p = "";
                                try { p = BindingQuery.BuildPath(child, _root) ?? ""; } catch { }
                                if (!string.IsNullOrEmpty(p) && !known.Contains(p) && !IsNestedRowListPath(p))
                                {
                                    if (LooksLikeBindingListSection(child))
                                    {
                                        known.Add(p);
                                        _bindingOnlyListPaths.Add(p);
                                        var c = new ListCandidate
                                        {
                                            ListElement = null,
                                            ListType = "BindingTreeList",
                                            ListPath = p,
                                            PanelId = baseList.PanelId ?? "",
                                            PanelInstance = baseList.PanelInstance ?? "",
                                            ItemCount = -1
                                        };
                                        lists.Add(c);
                                    }
                                }
                            }
                            try { child = child.NextSibling; } catch { break; }
                        }
                    }
                    catch { }
                    try { parent = parent.Parent; } catch { parent = null; }
                }
            }
        }

        private static bool LooksLikeBindingListSection(IReadOnlyNode node)
        {
            if (node == null) return false;
            var items = BindingQuery.FindChild(node, "Items");
            if (items == null) return false;
            var child = items.FirstChild;
            int guard = 0;
            while (child != null && guard++ < 32)
            {
                string nm = SafeNodeName(child);
                int hex;
                if (!string.IsNullOrEmpty(nm) && TryParseHex(nm, out hex))
                {
                    if (BindingQuery.FindChild(child, "binding") != null) return true;
                }
                try { child = child.NextSibling; } catch { break; }
            }
            return false;
        }

        private List<ListCandidate> BuildOrderedExtractableCandidates(List<ListCandidate> lists)
        {
            var ordered = new List<(int priority, int order, ListCandidate list)>();
            int order = 0;
            if (lists != null)
            {
                foreach (var l in lists)
                {
                    int idx = order++;
                    if (l == null || string.IsNullOrEmpty(l.ListPath)) continue;
                    if (IsNestedRowListPath(l.ListPath)) continue;
                    if (IsCategoryListPath(l.ListPath)) continue;
                    if (GetListNodeCached(l.ListPath) == null) continue;
                    ordered.Add((PriorityIndexForPanel(l.PanelId), idx, l));
                }
            }
            ordered.Sort((a, b) =>
            {
                int c = a.priority.CompareTo(b.priority);
                return c != 0 ? c : a.order.CompareTo(b.order);
            });
            var result = new List<ListCandidate>();
            foreach (var item in ordered) result.Add(item.list);
            return result;
        }

        private void CollectSectionHintsFromLists(List<ListCandidate> lists)
        {
            if (lists == null) return;
            foreach (var list in lists)
            {
                if (list == null || string.IsNullOrEmpty(list.ListPath)) continue;
                if (!IsCategoryListPath(list.ListPath)) continue;
                var listNode = GetListNodeCached(list.ListPath);
                if (listNode == null) continue;
                CollectSectionHintsFromList(listNode);
            }
        }

        private void CollectSectionHintsFromList(IReadOnlyNode listNode)
        {
            if (listNode == null) return;
            var rows = BindingQuery.FindChild(listNode, "Items");
            if (rows == null) rows = BindingQuery.FindChild(listNode, "items1");
            if (rows == null) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<(IReadOnlyNode node, int depth)>();
            var row = rows.FirstChild;
            int rowGuard = 0;
            while (row != null && rowGuard++ < 16)
            {
                stack.Push((row, 0));
                try { row = row.NextSibling; } catch { break; }
            }
            int visited = 0;
            while (stack.Count > 0 && visited++ < 900)
            {
                var (node, depth) = stack.Pop();
                if (node == null) continue;
                string nm = SafeNodeName(node);
                bool isLabelNode = nm.Equals("ShortString", StringComparison.OrdinalIgnoreCase) ||
                                   (nm.Equals("DisplayValue", StringComparison.OrdinalIgnoreCase) &&
                                    SafeNodeName(node.Parent).Equals("valuepair", StringComparison.OrdinalIgnoreCase));
                if (isLabelNode)
                {
                    object v = ReadNodeOwnScalar(node);
                    if (!IsUsable(v)) v = ReadDisplayValueFromNode(node, 0);
                    string label = CleanText(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
                    if (IsPlausibleHintLabel(label) && _sectionHints.Count < 48 && seen.Add(label))
                        _sectionHints.Add(label);
                }
                if (depth >= 7) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 48)
                    {
                        string cn = SafeNodeName(child);
                        if (!cn.Equals("Items", StringComparison.OrdinalIgnoreCase) &&
                            !cn.Equals("items1", StringComparison.OrdinalIgnoreCase))
                            stack.Push((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
        }

        private static bool IsPlausibleHintLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return false;
            string t = CleanText(label);
            if (t.Length < 2 || t.Length > 60) return false;
            if (t.IndexOf(',') >= 0 || t.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (t.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) || t.StartsWith("FM.", StringComparison.OrdinalIgnoreCase)) return false;
            if (t.Equals("Expand", StringComparison.OrdinalIgnoreCase) || t.Equals("Collapse", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private int TotalCapturedRows()
        {
            int total = 0;
            foreach (var t in _tables) if (t?.Rows != null) total += t.Rows.Count;
            return total;
        }

        private List<object> BuildListDiagnostics(List<ListCandidate> lists)
        {
            var result = new List<object>();
            if (lists == null) return result;
            foreach (var l in lists)
            {
                if (l == null) continue;
                int materialized;
                _listMaterializedCounts.TryGetValue(l.ListPath ?? "", out materialized);
                var d = new Dictionary<string, object>
                {
                    ["panelId"] = l.PanelId ?? "",
                    ["panelInstance"] = l.PanelInstance ?? "",
                    ["listType"] = l.ListType ?? "",
                    ["listPath"] = l.ListPath ?? "",
                    ["itemCount"] = l.ItemCount,
                    ["materializedRows"] = materialized,
                    ["scopeResolvedRows"] = materialized,
                    ["assignedTable"] = l.AssignedTableName ?? "",
                    ["assignedTableIndex"] = l.AssignedTableIndex
                };
                if (!string.IsNullOrEmpty(l.Error)) d["error"] = l.Error;
                if (!string.IsNullOrEmpty(l.ListPath) && _bindingOnlyListPaths.Contains(l.ListPath)) d["source"] = "binding-tree";
                result.Add(d);
            }
            return result;
        }

        private void ReadContext()
        {
            var save = GameContextReader.ReadSave(_root, out _saveSource);
            SaveKey = string.IsNullOrWhiteSpace(save.Key) ? "default" : save.Key;
            _saveName = string.IsNullOrWhiteSpace(save.Name) ? SaveKey : save.Name;
            _gameDate = GameContextReader.ReadGameDate(_root, out _gameDateSource);
            Diagnostics["saveSource"] = _saveSource ?? "";
            Diagnostics["gameDateSource"] = _gameDateSource ?? "";
            SnapshotId = MakeSnapshotId(_gameDate, DateTime.UtcNow);
        }

        private static string MakeSnapshotId(string gameDate, DateTime utc)
        {
            string date = string.IsNullOrWhiteSpace(gameDate) ? "unknown-date" : gameDate.Trim();
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) date = date.Replace(c, '-');
            date = date.Replace(':', '-').Replace(' ', '_');
            if (date.Length > 24) date = date.Substring(0, 24);
            return date + "_" + utc.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        }

        private void CaptureContextMetadata(List<OpenPanelInfo> matchedPanels, List<ListCandidate> lists, string unused)
        {
            // Competition name/country/continent: only active competition panel/title
            // or active competition binding context. Never fall back to Human.Team.*
            // (the user's club/league).
            string source = "unavailable";
            _competition = "";
            _country = "";
            _continent = "";
            _countrySource = "unavailable";
            _continentSource = "unavailable";

            var panelsToSearch = new List<OpenPanelInfo>();
            if (matchedPanels != null) panelsToSearch.AddRange(matchedPanels);
            foreach (var p in _openPanels)
            {
                if (p?.Root == null) continue;
                if (!p.PanelId.Equals("OverviewTitleBar", StringComparison.OrdinalIgnoreCase) &&
                    p.PanelId.IndexOf("Competition", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!panelsToSearch.Contains(p)) panelsToSearch.Add(p);
            }
            foreach (var p in panelsToSearch)
            {
                if (p?.Root == null) continue;
                if (TryFindTextByNameCached(p.Root, p.PanelId, new[] { "CompName", "CompetitionName", "CompetitionTitle" }, out var compText) && !string.IsNullOrWhiteSpace(compText))
                {
                    string cleaned = CleanText(compText);
                    if (cleaned.Length > 0)
                    {
                        _competition = cleaned;
                        source = "ui:" + p.PanelId + ":CompName";
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(_competition))
            {
                string[] activeCompetitionPaths =
                {
                    "Competition.Name", "Competition.ShortName",
                    "CompetitionSite.Competition.Name", "CompetitionSite.Competition.ShortName",
                    "CompetitionStagesCard.Competition.Name", "CompetitionLeague.Competition.Name",
                    "XGTableCard.Competition.Name"
                };
                string path;
                string bound = ReadFirstString(activeCompetitionPaths, out path);
                bound = CleanText(bound);
                if (bound.Length > 0)
                {
                    _competition = bound;
                    source = path;
                }
            }

            // Active competition panel UI: country/continent shown near the competition title.
            string uiCountry, uiCountrySource, uiContinent, uiContinentSource;
            if (TryReadCompetitionGeoFromPanelUI(panelsToSearch, _competition,
                out uiCountry, out uiCountrySource, out uiContinent, out uiContinentSource))
            {
                if (!string.IsNullOrWhiteSpace(uiCountry)) { _country = uiCountry; _countrySource = uiCountrySource; }
                if (!string.IsNullOrWhiteSpace(uiContinent)) { _continent = uiContinent; _continentSource = uiContinentSource; }
            }

            // Active competition comp reference (from selected list's binding ancestors/
            // sibling context, or safe competition root paths). Directly materialized
            // children first; lazy Nation/Country properties are resolved by the scratch query below.
            string compPath;
            var compNode = FindActiveCompetitionCompNode(out compPath);
            _activeCompPath = compPath ?? "";
            _activeCompPathSearched = true;
            if (compNode != null)
            {
                string compDirectName, compCountry, compCountrySrc, compContinent, compContinentSrc;
                ReadActiveCompetitionCompDirect(compNode, compPath,
                    out compDirectName, out compCountry, out compCountrySrc, out compContinent, out compContinentSrc);
                if (string.IsNullOrWhiteSpace(_competition) && !string.IsNullOrWhiteSpace(compDirectName))
                {
                    _competition = compDirectName;
                    source = "binding:" + compPath + ".Name";
                }
                if (string.IsNullOrWhiteSpace(_country) && !string.IsNullOrWhiteSpace(compCountry))
                {
                    _country = compCountry;
                    _countrySource = compCountrySrc;
                }
                if (string.IsNullOrWhiteSpace(_continent) && !string.IsNullOrWhiteSpace(compContinent))
                {
                    _continent = compContinent;
                    _continentSource = compContinentSrc;
                }
            }
            if (string.IsNullOrWhiteSpace(_country))
            {
                string countryPath;
                string boundCountry = CleanText(ReadFirstString(new[]
                {
                    "Competition.Nation.Name", "Competition.Country.Name",
                    "CompetitionSite.Competition.Nation.Name", "CompetitionSite.Competition.Country.Name",
                    "CompetitionStagesCard.Competition.Nation.Name", "CompetitionLeague.Competition.Nation.Name",
                    "XGTableCard.Competition.Nation.Name"
                }, out countryPath));
                if (boundCountry.Length > 0) { _country = boundCountry; _countrySource = "binding:" + countryPath; }
            }
            if (string.IsNullOrWhiteSpace(_continent))
            {
                string continentPath;
                string boundContinent = CleanText(ReadFirstString(new[]
                {
                    "Competition.Nation.Continent.Name", "Competition.Continent.Name",
                    "CompetitionSite.Competition.Nation.Continent.Name", "CompetitionSite.Competition.Continent.Name",
                    "CompetitionStagesCard.Competition.Nation.Continent.Name", "CompetitionLeague.Competition.Nation.Continent.Name",
                    "XGTableCard.Competition.Nation.Continent.Name"
                }, out continentPath));
                if (boundContinent.Length > 0) { _continent = boundContinent; _continentSource = "binding:" + continentPath; }
            }

            Diagnostics["competition"] = _competition ?? "";
            Diagnostics["competitionSource"] = source ?? "unavailable";
            Diagnostics["activeCompPath"] = _activeCompPath ?? "";
            Diagnostics["country"] = _country ?? "";
            Diagnostics["countrySource"] = _countrySource ?? "unavailable";
            Diagnostics["continent"] = _continent ?? "";
            Diagnostics["continentSource"] = _continentSource ?? "unavailable";

            // Lazy binding resolution for comp.Nation / comp.Nation.Continent /
            // comp.Country when those properties are not materialized as child nodes.
            if ((string.IsNullOrWhiteSpace(_country) || string.IsNullOrWhiteSpace(_continent)) &&
                compNode != null && !string.IsNullOrEmpty(compPath))
            {
                StartActiveCompetitionContextQuery(compPath);
            }
        }

        private void AddPartialReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return;
            if (!_partialReasons.Contains(reason)) _partialReasons.Add(reason);
        }

        private void AddContextPartialReasons()
        {
            if (string.IsNullOrWhiteSpace(_competition))
                AddPartialReason("competition name unavailable from active competition panel/title or active competition binding context");
            if (string.IsNullOrWhiteSpace(_country))
                AddPartialReason("competition country unavailable from active competition context (left blank)");
            if (string.IsNullOrWhiteSpace(_continent))
                AddPartialReason("competition continent unavailable from active competition binding context (left blank)");
        }

        private void ApplyContextQueryResults()
        {
            var q = _contextQuery;
            if (q == null || q.Values == null || q.Values.Count == 0) return;
            string qComp = QueryString(q, "comp_name");
            if (string.IsNullOrWhiteSpace(_competition) && qComp.Length > 0)
                _competition = CleanText(qComp);
            if (string.IsNullOrWhiteSpace(_country))
            {
                string name = CleanText(QueryString(q, "country_name"));
                if (name.Length > 0)
                {
                    _country = name;
                    _countrySource = "binding:query:" + _activeCompPath + "#Nation.Name";
                }
                else
                {
                    name = CleanText(QueryString(q, "country_name2"));
                    if (name.Length > 0)
                    {
                        _country = name;
                        _countrySource = "binding:query:" + _activeCompPath + "#Country.Name";
                    }
                }
                if (string.IsNullOrWhiteSpace(_country))
                {
                    string three = CleanText(QueryString(q, "country_three"));
                    if (three.Length > 0)
                    {
                        string mapped;
                        _country = MapNationCodeToName(three, out mapped) ? mapped : three;
                        _countrySource = "binding:query:" + _activeCompPath + "#Nation.ThreeLetterName=" + three;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(_continent))
            {
                string cont = CleanText(QueryString(q, "continent_name"));
                if (cont.Length > 0) { _continent = cont; _continentSource = "binding:query:" + _activeCompPath + "#Nation.Continent.Name"; }
                else
                {
                    cont = CleanText(QueryString(q, "continent_name2"));
                    if (cont.Length > 0) { _continent = cont; _continentSource = "binding:query:" + _activeCompPath + "#Continent.Name"; }
                    else
                    {
                        cont = CleanText(QueryString(q, "continent_name3"));
                        if (cont.Length > 0) { _continent = cont; _continentSource = "binding:query:" + _activeCompPath + "#ContinentOrWorld.Name"; }
                    }
                }
            }
        }

        private static string QueryString(BindingScopeQuery q, string key)
        {
            if (q?.Values == null || !q.Values.TryGetValue(key, out var v) || v == null) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "";
        }

        private void StartActiveCompetitionContextQuery(string compPath)
        {
            _contextQuerySw = Stopwatch.StartNew();
            _contextQueryMode = "binding-scope-query";
            ExportProgress.Report(90, "Resolving competition context");
            try
            {
                var q = new BindingScopeQuery { StallMs = 180 };
                var fields = new List<BindingFieldSpec>
                {
                    new BindingFieldSpec { Key = "comp_name", Path = "t.Name" },
                    new BindingFieldSpec { Key = "country_name", Path = "t.Nation.Name" },
                    new BindingFieldSpec { Key = "country_three", Path = "t.Nation.ThreeLetterName" },
                    new BindingFieldSpec { Key = "country_name2", Path = "t.Country.Name" },
                    new BindingFieldSpec { Key = "continent_name", Path = "t.Nation.Continent.Name" },
                    new BindingFieldSpec { Key = "continent_name2", Path = "t.Continent.Name" },
                    new BindingFieldSpec { Key = "continent_name3", Path = "t.ContinentOrWorld.Name" }
                };
                bool started = q.Start(_bindings, compPath, "t", null, fields, 650);
                if (!started)
                {
                    q.Cancel();
                    _contextQueryMode = "binding-scope-query:not-started";
                    PlainLog.Warn("competition", "active competition context query could not start for comp path: " + compPath);
                    return;
                }
                _contextQuery = q;
                _contextQueryDeadlineUtc = DateTime.UtcNow.AddMilliseconds(1000);
                Diagnostics["contextQuery"] = "started:alias=t source=" + compPath + " fields=Nation.Name,Nation.ThreeLetterName,Nation.Continent.Name";
                if (q.Values != null && q.Values.Count > 0)
                {
                    // Values may already be populated synchronously on the first poll.
                    ApplyContextQueryResults();
                }
            }
            catch (Exception ex)
            {
                Diagnostics["contextQueryError"] = ex.GetType().Name + ": " + ex.Message;
                PlainLog.Warn("competition", "active competition context query failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private CompetitionCacheMergeResult _precomputedCacheResult;

        private void StartCachePhaseAfterContext()
        {
            if (_contextQuery != null)
            {
                try { if (!_contextQuery.Done) _contextQuery.Cancel(); } catch { }
                if (!_contextQuery.Done)
                {
                    try { _contextQuery.Poll(); } catch { }
                }
                ApplyContextQueryResults();
                Diagnostics["contextQueryValues"] = new Dictionary<string, object>(_contextQuery.Values ?? new Dictionary<string, object>());
                _contextQuery = null;
            }
            if (_contextQuerySw != null)
            {
                try { _contextQuerySw.Stop(); } catch { }
                _perfContextQueryMs = _contextQuerySw.ElapsedMilliseconds;
            }
            AddContextPartialReasons();
            Diagnostics["country"] = _country ?? "";
            Diagnostics["countrySource"] = _countrySource ?? "unavailable";
            Diagnostics["continent"] = _continent ?? "";
            Diagnostics["continentSource"] = _continentSource ?? "unavailable";
            PlainLog.Info("perf", "competition contextQuery ms=" + _perfContextQueryMs.ToString(CultureInfo.InvariantCulture) +
                " mode=" + (_contextQueryMode ?? "none") +
                " metadataMs=" + _perfContextMetadataMs.ToString(CultureInfo.InvariantCulture));

            var currentDtos = new List<CompetitionCachedSection>();
            foreach (var sec in _sections) if (sec != null) currentDtos.Add(ToCachedSection(sec));
            _cacheCurrentDtos = currentDtos;
            _precomputedCacheResult = null;
            _cacheMergeTask = null;

            // ReadSave() normally resolves the save name from a binding, but on FM27
            // 27.2.0 it can fall back to the stable newest .fm filename
            // ("latest-save-file:<path>"). Both are concrete save identities; reject
            // only the generic "default"/fallback paths.
            bool stableSave = !string.IsNullOrWhiteSpace(_saveSource) &&
                (_saveSource.StartsWith("binding:", StringComparison.OrdinalIgnoreCase) ||
                 _saveSource.StartsWith("latest-save-file:", StringComparison.OrdinalIgnoreCase));
            bool stableDate = !string.IsNullOrWhiteSpace(_gameDateSource) &&
                _gameDateSource.StartsWith("binding:", StringComparison.OrdinalIgnoreCase);
            bool keySafe = stableSave && stableDate &&
                !string.IsNullOrWhiteSpace(SaveKey) &&
                !string.Equals(SaveKey, "default", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_gameDate) &&
                !string.Equals(_gameDate, "utc-fallback", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_competition) &&
                !string.IsNullOrWhiteSpace(_country);

            if (!keySafe)
            {
                _precomputedCacheResult = BuildCacheFallbackResult(
                    "persistent cache disabled: stable save/game/competition/country identity unavailable");
                _cacheMergeStarted = true;
                ExportProgress.Report(95, "Finishing competition export");
                return;
            }

            string cacheSaveKey = SaveKey;
            string cacheGameDate = _gameDate;
            string cacheCompetition = _competition;
            string cacheCountry = _country;
            bool persistDirect = _directStatsApplied;
            _cacheMergeDeadlineUtc = DateTime.UtcNow.AddSeconds(5);
            _cacheMergeTask = Task.Run(() =>
            {
                try
                {
                    return CompetitionSectionCache.MergeAndSave(
                        cacheSaveKey, cacheGameDate, cacheCompetition, cacheCountry, currentDtos, persistDirect);
                }
                catch (Exception ex)
                {
                    return new CompetitionCacheMergeResult
                    {
                        Sections = currentDtos,
                        Error = "cache merge failed: " + ex.GetType().Name + ": " + ex.Message,
                        CurrentKeys = new List<string>(),
                        MissingCoreKeys = new List<string>(),
                        MergedKeys = new List<string>()
                    };
                }
            });
            _cacheMergeStarted = true;
            ExportProgress.Report(95, "Merging competition cache");
        }

        private CompetitionCacheMergeResult BuildCacheFallbackResult(string error)
        {
            var current = _cacheCurrentDtos ?? new List<CompetitionCachedSection>();
            var result = new CompetitionCacheMergeResult
            {
                Sections = new List<CompetitionCachedSection>(current),
                Error = error ?? "",
                CurrentKeys = new List<string>(),
                MissingCoreKeys = new List<string>(),
                MergedKeys = new List<string>()
            };
            foreach (var dto in current)
            {
                if (dto == null) continue;
                string key = CompetitionSectionCache.BuildSectionKey(dto.TableName, dto.MetricLabel, dto.MetricId);
                if (!string.IsNullOrEmpty(key) && !result.CurrentKeys.Contains(key)) result.CurrentKeys.Add(key);
            }
            result.MergedKeys = new List<string>(result.CurrentKeys);
            return result;
        }

        private void CompleteCacheAndFinalizeDocument()
        {
            CompetitionCacheMergeResult result = _precomputedCacheResult;
            _precomputedCacheResult = null;
            if (_cacheMergeTask != null)
            {
                if (_cacheMergeTask.IsCompleted)
                {
                    if (_cacheMergeTask.Status == TaskStatus.RanToCompletion)
                    {
                        result = _cacheMergeTask.Result;
                    }
                    else
                    {
                        try { var ignored = _cacheMergeTask.Exception; } catch { }
                        result = BuildCacheFallbackResult("cache merge task " + _cacheMergeTask.Status);
                    }
                }
                else
                {
                    // Background cache I/O must never stall the Unity main thread. If it is
                    // unexpectedly slow, emit the current sections fail-open; the background
                    // task still completes/saves on its own.
                    result = BuildCacheFallbackResult("cache merge exceeded 5000 ms; current sections only");
                }
                _cacheMergeTask = null;
            }
            if (result == null) result = BuildCacheFallbackResult("cache result unavailable");
            _pendingFinalize = false;
            _cacheMergeStarted = false;

            ApplyCompetitionSectionCache(result);
            BuildOutputDocument();
            LogCompetitionSummary();
            if (_totalSw != null)
            {
                try { _totalSw.Stop(); } catch { }
                _perfTotalMs = _totalSw.ElapsedMilliseconds;
            }
            if (!_perfSummaryLogged)
            {
                _perfSummaryLogged = true;
                PlainLog.Info("perf", "competition total ms=" + _perfTotalMs.ToString(CultureInfo.InvariantCulture) +
                    " sections=" + _sections.Count.ToString(CultureInfo.InvariantCulture) +
                    " rows=" + TotalCapturedRows().ToString(CultureInfo.InvariantCulture));
            }
            ExportProgress.Report(96, "Competition export ready");
            Done = true;
        }

        private void LogCompetitionSummary()
        {
            try
            {
                string comp = string.IsNullOrWhiteSpace(_competition) ? "<unavailable>" : _competition;
                string panel = string.IsNullOrWhiteSpace(_selectedPanel) ? "<unknown>" : _selectedPanel;
                CapturedSection activeSec = null;
                foreach (var s in _sections)
                {
                    if (s == null) continue;
                    if (string.Equals(s.TableName, TableName, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(_metricLabel) || string.Equals(s.MetricLabel, _metricLabel, StringComparison.OrdinalIgnoreCase)))
                    {
                        activeSec = s;
                        if (string.IsNullOrEmpty(_selectedListPath) || string.Equals(s.ListPath, _selectedListPath, StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
                if (activeSec == null && _sections.Count > 0) activeSec = _sections[0];
                int rows = activeSec?.Table?.Rows != null ? activeSec.Table.Rows.Count : (RowCounts.ContainsKey(TableName) ? RowCounts[TableName] : 0);
                if (TableName == "table")
                {
                    PlainLog.Info("competition", "league on screen: " + comp + " · panel " + panel + " · rows " + rows.ToString(CultureInfo.InvariantCulture));
                }
                else if (TableName == "xg")
                {
                    PlainLog.Info("competition", "xG table on screen: " + comp + " · panel " + panel + " · rows " + rows.ToString(CultureInfo.InvariantCulture));
                }
                else if (TableName == "team_stats")
                {
                    string metric = string.IsNullOrWhiteSpace(_metricLabel) ? "<unavailable>" : _metricLabel;
                    PlainLog.Info("competition", "team stats on screen: " + comp + " · " + metric + " · rows " + rows.ToString(CultureInfo.InvariantCulture));
                }
                else if (TableName == "player_stats")
                {
                    string metric = string.IsNullOrWhiteSpace(_metricLabel) ? "<unavailable>" : _metricLabel;
                    PlainLog.Info("competition", "player stats on screen: " + comp + " · " + metric + " · rows " + rows.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    PlainLog.Info("competition", "competition table on screen: " + comp + " · panel " + panel + " · table " + (TableName ?? "") + " · rows " + rows.ToString(CultureInfo.InvariantCulture));
                }
                if (TableName == "team_stats" || TableName == "player_stats")
                {
                    string headers = _headerLabels != null && _headerLabels.Count > 0 ? string.Join(", ", _headerLabels) : "<none>";
                    string bindingHeaders = "StatValueHeader=" + (string.IsNullOrEmpty(_bindingStatHeader) ? "<none>" : _bindingStatHeader) +
                        ";ContextStatValueHeader1=" + (string.IsNullOrEmpty(_bindingContextHeader1) ? "<none>" : _bindingContextHeader1) +
                        ";ContextStatValueHeader2=" + (string.IsNullOrEmpty(_bindingContextHeader2) ? "<none>" : _bindingContextHeader2);
                    PlainLog.Info("competition", "metric source=" + (_metricSource ?? "unavailable") +
                        " · headers=[" + headers + "] · bindingHeaders=[" + bindingHeaders + "]");
                }
                PlainLog.Info("competition", "country=" + (string.IsNullOrWhiteSpace(_country) ? "<blank>" : _country) + " source=" + (_countrySource ?? "unavailable") +
                    " · continent=" + (string.IsNullOrWhiteSpace(_continent) ? "<blank>" : _continent) + " source=" + (_continentSource ?? "unavailable"));
                foreach (var reason in _partialReasons)
                    PlainLog.Info("competition", "partial: " + reason);
            }
            catch { }
        }

        private static IReadOnlyNode FindCountryRefChild(IReadOnlyNode scope, string name)
        {
            if (scope == null) return null;
            var direct = BindingQuery.FindChild(scope, name);
            if (direct != null) return direct;
            return null;
        }

        private static string ReadChildString(IReadOnlyNode parent, string childName)
        {
            if (parent == null || string.IsNullOrEmpty(childName)) return "";
            var child = BindingQuery.FindChild(parent, childName);
            if (child == null) return "";
            object v = ReadDisplayValueFromNode(child, 0);
            if (!IsUsable(v)) v = ReadNodeOwnScalar(child);
            if (!IsUsable(v)) return "";
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "";
            s = CleanText(s);
            if (s.Length == 0 || s.Length > 60) return "";
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return "";
            if (s.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) || s.StartsWith("FM.", StringComparison.OrdinalIgnoreCase)) return "";
            return s;
        }

        private static string ReadNationDisplayName(IReadOnlyNode nationNode, out string matchedField)
        {
            matchedField = "";
            if (nationNode == null) return "";
            string[] fields = { "Name", "LongName", "DisplayName", "FullName", "primarytext" };
            foreach (var f in fields)
            {
                string s = ReadChildString(nationNode, f);
                if (s.Length > 0 && !s.Contains("Reference"))
                {
                    matchedField = f;
                    if (s.Length == 3 && s.ToUpperInvariant() == s)
                    {
                        string mapped;
                        if (MapNationCodeToName(s, out mapped)) return mapped;
                    }
                    return s;
                }
            }
            string three = ReadChildString(nationNode, "ThreeLetterName");
            if (three.Length > 0)
            {
                matchedField = "ThreeLetterName";
                string mapped;
                return MapNationCodeToName(three, out mapped) ? mapped : three;
            }
            return "";
        }

        private static string ReadContinentDisplayName(IReadOnlyNode compNode, IReadOnlyNode nationNode, out string matchedField)
        {
            matchedField = "";
            if (nationNode != null)
            {
                var cont = BindingQuery.FindChild(nationNode, "Continent");
                if (cont != null)
                {
                    string s = ReadChildString(cont, "Name");
                    if (s.Length == 0) s = ReadChildString(cont, "DisplayName");
                    if (s.Length == 0) s = ReadChildString(cont, "primarytext");
                    if (s.Length > 0 && !s.Contains("Reference")) { matchedField = "Nation.Continent.Name"; return s; }
                }
            }
            if (compNode != null)
            {
                var cont = BindingQuery.FindChild(compNode, "Continent") ?? BindingQuery.FindChild(compNode, "ContinentOrWorld");
                if (cont != null)
                {
                    string s = ReadChildString(cont, "Name");
                    if (s.Length == 0) s = ReadChildString(cont, "DisplayName");
                    if (s.Length > 0 && !s.Contains("Reference")) { matchedField = "Continent.Name"; return s; }
                }
            }
            return "";
        }

        private static void ReadActiveCompetitionCompDirect(IReadOnlyNode compNode, string compPath,
            out string compName, out string country, out string countrySource, out string continent, out string continentSource)
        {
            compName = "";
            country = "";
            countrySource = "unavailable";
            continent = "";
            continentSource = "unavailable";
            if (compNode == null) return;
            compName = ReadChildString(compNode, "Name");

            var nationNode = FindCountryRefChild(compNode, "Nation");
            if (nationNode == null) nationNode = FindCountryRefChild(compNode, "Country");
            if (nationNode == null)
            {
                // Some contexts nest the nation under ObjectLookupData / a wrapper.
                var nestedNation = FindDescendant(compNode, "Nation", 4, 300);
                if (nestedNation != null) nationNode = nestedNation;
            }
            if (nationNode != null)
            {
                string field;
                string name = ReadNationDisplayName(nationNode, out field);
                if (name.Length > 0)
                {
                    country = CleanText(name);
                    string nodePath = "";
                    try { nodePath = BindingQuery.BuildPath(nationNode, null); } catch { }
                    string suffix = string.IsNullOrEmpty(field) ? "Name" : field;
                    countrySource = "binding:" + (!string.IsNullOrEmpty(nodePath) ? nodePath : compPath + ".Nation") + (suffix == "Name" ? ".Name" : "." + suffix);
                    if (suffix == "ThreeLetterName") countrySource = "binding:" + (string.IsNullOrEmpty(nodePath) ? compPath + ".Nation" : nodePath) + ".ThreeLetterName=" + name;
                }
                string contField;
                string cont = ReadContinentDisplayName(compNode, nationNode, out contField);
                if (cont.Length > 0)
                {
                    continent = CleanText(cont);
                    continentSource = "binding:" + compPath + "." + (string.IsNullOrEmpty(contField) ? "Nation.Continent.Name" : contField);
                }
            }
            if (string.IsNullOrWhiteSpace(continent))
            {
                string contField;
                string cont = ReadContinentDisplayName(compNode, null, out contField);
                if (cont.Length > 0)
                {
                    continent = CleanText(cont);
                    continentSource = "binding:" + compPath + "." + (string.IsNullOrEmpty(contField) ? "Continent.Name" : contField);
                }
            }
            // Direct scalar country/continent fields on comp (if a view exposes them directly).
            if (string.IsNullOrWhiteSpace(country))
            {
                string[] directCountryFields = { "NationName", "CountryName", "Country", "Nation" };
                foreach (var f in directCountryFields)
                {
                    string s = ReadChildString(compNode, f);
                    if (s.Length > 0 && !LooksLikeReferenceToken(s)) { country = CleanText(s); countrySource = "binding:" + compPath + "." + f; break; }
                }
            }
            if (string.IsNullOrWhiteSpace(continent))
            {
                string[] directContFields = { "ContinentName", "Continent" };
                foreach (var f in directContFields)
                {
                    string s = ReadChildString(compNode, f);
                    if (s.Length > 0 && !LooksLikeReferenceToken(s)) { continent = CleanText(s); continentSource = "binding:" + compPath + "." + f; break; }
                }
            }
        }

        private static bool LooksLikeReferenceToken(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return true;
            return s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   s.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                   s.StartsWith("FM.", StringComparison.OrdinalIgnoreCase);
        }

        private IReadOnlyNode FindActiveCompetitionCompNode(out string compPath)
        {
            compPath = "";
            if (_root == null) return null;
            if (!string.IsNullOrEmpty(_selectedListPath))
            {
                var listNode = GetListNodeCached(_selectedListPath);
                IReadOnlyNode cur = listNode;
                int guard = 0;
                while (cur != null && guard++ < 8)
                {
                    var comp = BindingQuery.FindChild(cur, "comp") ?? BindingQuery.FindChild(cur, "competition") ?? BindingQuery.FindChild(cur, "Competition");
                    if (comp != null)
                    {
                        string p = "";
                        try { p = BindingQuery.BuildPath(comp, _root) ?? ""; } catch { }
                        if (!string.IsNullOrEmpty(p))
                        {
                            compPath = p;
                            return comp;
                        }
                    }
                    try { cur = cur.Parent; } catch { break; }
                }
            }
            return null;
        }

        private static readonly string[] KnownCountryNames =
        {
            "England", "Scotland", "Wales", "Northern Ireland", "Ireland", "Republic of Ireland",
            "France", "Germany", "Spain", "Italy", "Portugal", "Netherlands", "Belgium", "Switzerland",
            "Austria", "Denmark", "Norway", "Sweden", "Finland", "Iceland", "Poland", "Czech Republic",
            "Czechia", "Slovakia", "Hungary", "Romania", "Bulgaria", "Greece", "Turkey", "Croatia",
            "Serbia", "Slovenia", "Bosnia and Herzegovina", "Montenegro", "North Macedonia", "Albania",
            "Ukraine", "Russia", "Belarus", "Lithuania", "Latvia", "Estonia", "Luxembourg", "Malta",
            "Cyprus", "United States", "USA", "Canada", "Mexico", "Brazil", "Argentina", "Chile",
            "Colombia", "Peru", "Uruguay", "Paraguay", "Ecuador", "Bolivia", "Venezuela", "Japan",
            "South Korea", "Korea Republic", "China", "Australia", "New Zealand", "South Africa",
            "Nigeria", "Ghana", "Egypt", "Morocco", "Algeria", "Tunisia", "Senegal", "Ivory Coast",
            "Cameroon", "Kenya", "India", "Saudi Arabia", "Qatar", "United Arab Emirates", "Israel"
        };

        private static bool IsKnownCountryName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            foreach (var c in KnownCountryNames)
                if (string.Equals(c, s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsPlausibleGeoLabel(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            string t = CleanText(s);
            if (t.Length < 2 || t.Length > 40) return false;
            if (IsOrdinalString(t)) return false;
            bool hasLetter = false;
            foreach (char ch in t)
            {
                if (char.IsDigit(ch)) return false;
                if (char.IsLetter(ch)) hasLetter = true;
            }
            if (!hasLetter) return false;
            string low = t.ToLowerInvariant();
            switch (low)
            {
                case "overview": case "stages": case "fixtures": case "news": case "stats":
                case "ins and outs": case "about": case "teams": case "general": case "form":
                case "attacking": case "defending": case "average possession": case "average rating":
                case "pass c": case "pas %": case "pos": case "team": case "player": case "nation":
                    return false;
            }
            if (low.Contains("possession") || low.Contains("rating") || low.Contains("average")) return false;
            if (low.EndsWith(" stats") || low.EndsWith(" table")) return false;
            return true;
        }

        private bool TryReadCompetitionGeoFromPanelUI(List<OpenPanelInfo> panels, string compName,
            out string country, out string countrySource, out string continent, out string continentSource)
        {
            country = "";
            countrySource = "";
            continent = "";
            continentSource = "";
            if (panels == null || panels.Count == 0) return false;
            try
            {
                // Strong element-name matches first (NationName/CountryName/CompNation/...).
                foreach (var p in panels)
                {
                    if (p?.Root == null) continue;
                    var snapshot = GetPanelSnapshot(p.PanelId, p.Root);
                    var roots = snapshot != null ? snapshot.GeoContainers : new List<UiGeoContainer>();
                    foreach (var item in roots)
                    {
                        string n = (item.ElementName ?? "").ToLowerInvariant();
                        string text = CleanText(ReadTextFromElement(item.Element));
                        if (!IsPlausibleGeoLabel(text)) continue;
                        bool isContinentName = n.Contains("continentname") || n.Contains("continenttitle") ||
                                               n.Contains("compcontinent") || n.Contains("competitioncontinent");
                        bool isCountryName = n.Contains("nationname") || n.Contains("countryname") ||
                                             n.Contains("compnation") || n.Contains("competitionnation") ||
                                             n.Contains("compcountry") || n.Contains("competitioncountry") ||
                                             n.Contains("countrytitle") || n.Contains("nationtitle");
                        if (isContinentName && string.IsNullOrWhiteSpace(continent))
                        {
                            continent = text;
                            continentSource = "ui:" + p.PanelId + ":" + item.ElementName;
                        }
                        else if (isCountryName && string.IsNullOrWhiteSpace(country))
                        {
                            country = text;
                            countrySource = "ui:" + p.PanelId + ":" + item.ElementName;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(country) && !string.IsNullOrWhiteSpace(continent)) break;
                }

                // Near competition title/subtitle in an active competition panel (e.g.
                // CompetitionSite overview shows the country directly under the title).
                if (string.IsNullOrWhiteSpace(country) && !string.IsNullOrWhiteSpace(compName))
                {
                    foreach (var p in panels)
                    {
                        if (p?.Root == null) continue;
                        if (p.PanelId.Equals("OverviewTitleBar", StringComparison.OrdinalIgnoreCase)) continue;
                        if (TryReadGeoNearCompetitionTitle(p, compName, ref country, ref countrySource, ref continent, ref continentSource))
                            break;
                    }
                }
            }
            catch { }
            return !string.IsNullOrWhiteSpace(country) || !string.IsNullOrWhiteSpace(continent);
        }

        private bool TryReadGeoNearCompetitionTitle(OpenPanelInfo panel, string compName,
            ref string country, ref string countrySource, ref string continent, ref string continentSource)
        {
            try
            {
                var snapshot = GetPanelSnapshot(panel.PanelId, panel.Root);
                if (snapshot == null || snapshot.Texts.Count == 0) return false;
                var texts = new List<UiTextItem>();
                foreach (var item in snapshot.Texts)
                {
                    if (item.Text.Length > 0 && item.Text.Length <= 60) texts.Add(item);
                }
                if (texts.Count == 0) return false;
                UiTextItem titleItem = null;
                Rect titleRect = default(Rect);
                bool haveTitle = false;
                foreach (var item in texts)
                {
                    if (string.Equals(item.Text, compName, StringComparison.OrdinalIgnoreCase))
                    {
                        titleItem = item;
                        titleRect = item.Rect;
                        haveTitle = true;
                        break;
                    }
                }
                if (!haveTitle) return false;

                // Prefer text directly below the competition name in the same panel.
                var candidates = new List<(float dist, float y, string text, string name)>();
                foreach (var item in texts)
                {
                    if (item.Element == titleItem.Element) continue;
                    if (string.Equals(item.Text, compName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (item.Rect.y < titleRect.y - 12f || item.Rect.y > titleRect.y + 96f) continue;
                    if (item.Rect.x < titleRect.x - 220f || item.Rect.x > titleRect.x + 420f) continue;
                    if (!IsPlausibleGeoLabel(item.Text)) continue;
                    string nm = item.Name ?? "";
                    bool geoNameHint = nm.IndexOf("nation", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       nm.IndexOf("country", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       nm.IndexOf("subtitle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       nm.IndexOf("subheading", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!geoNameHint && !IsKnownCountryName(item.Text)) continue;
                    float dist = Math.Abs(item.Rect.y - titleRect.y) + Math.Abs(item.Rect.x - titleRect.x) * 0.05f;
                    candidates.Add((dist, item.Rect.y, item.Text, nm));
                }
                if (candidates.Count == 0) return false;
                candidates.Sort((a, b) => a.dist.CompareTo(b.dist));
                var best = candidates[0];
                if (best.name.IndexOf("continent", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (string.IsNullOrWhiteSpace(continent))
                    {
                        continent = best.text;
                        continentSource = "ui:" + panel.PanelId + ":" + (string.IsNullOrEmpty(best.name) ? "near-title" : best.name);
                    }
                }
                else
                {
                    country = best.text;
                    countrySource = "ui:" + panel.PanelId + ":" + (string.IsNullOrEmpty(best.name) ? "near-title" : best.name);
                }
                return true;
            }
            catch { return false; }
        }

        private static bool MapNationCodeToName(string code, out string name)
        {
            name = null;
            if (string.IsNullOrWhiteSpace(code)) return false;
            switch (code.Trim().ToUpperInvariant())
            {
                case "ENG": name = "England"; return true;
                case "SCO": name = "Scotland"; return true;
                case "WAL": name = "Wales"; return true;
                case "NIR": name = "Northern Ireland"; return true;
                case "IRL": name = "Republic of Ireland"; return true;
                case "FRA": name = "France"; return true;
                case "GER": case "DEU": name = "Germany"; return true;
                case "ESP": name = "Spain"; return true;
                case "ITA": name = "Italy"; return true;
                case "POR": name = "Portugal"; return true;
                case "NED": name = "Netherlands"; return true;
                case "BEL": name = "Belgium"; return true;
                case "SUI": case "CHE": name = "Switzerland"; return true;
                case "AUT": name = "Austria"; return true;
                case "DEN": name = "Denmark"; return true;
                case "NOR": name = "Norway"; return true;
                case "SWE": name = "Sweden"; return true;
                case "FIN": name = "Finland"; return true;
                case "POL": name = "Poland"; return true;
                case "CZE": name = "Czech Republic"; return true;
                case "TUR": name = "Turkey"; return true;
                case "GRE": name = "Greece"; return true;
                case "CRO": name = "Croatia"; return true;
                case "SRB": name = "Serbia"; return true;
                case "USA": name = "United States"; return true;
                case "CAN": name = "Canada"; return true;
                case "MEX": name = "Mexico"; return true;
                case "BRA": name = "Brazil"; return true;
                case "ARG": name = "Argentina"; return true;
                case "AUS": name = "Australia"; return true;
                case "NZL": name = "New Zealand"; return true;
                case "JPN": name = "Japan"; return true;
                case "KOR": name = "South Korea"; return true;
                case "CHN": name = "China"; return true;
                case "RSA": name = "South Africa"; return true;
                case "IND": name = "India"; return true;
                default: return false;
            }
        }

        private static bool IsRecognizedRichTagName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            switch (name)
            {
                case "color": case "link": case "style":
                case "b": case "i": case "u": case "s":
                case "sub": case "sup": case "br":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsRecognizedRichTag(string inner)
        {
            if (string.IsNullOrEmpty(inner)) return false;
            string t = inner.Trim();
            if (t.Length == 0) return false;
            if (t[0] == '/')
            {
                // Closing tags use the exact same whitelist as opening tags, so
                // "<b>Goals</b>" is fully stripped and literal comparisons stay intact.
                string closeName = t.Substring(1).Trim().ToLowerInvariant();
                return IsRecognizedRichTagName(closeName);
            }
            int i = 0;
            while (i < t.Length && ((t[i] >= 'a' && t[i] <= 'z') || (t[i] >= 'A' && t[i] <= 'Z'))) i++;
            string name = t.Substring(0, i).ToLowerInvariant();
            if (!IsRecognizedRichTagName(name)) return false;
            if (i == t.Length) return true;
            char next = t[i];
            return next == '=' || next == ' ' || next == '\t' || next == '/' || next == '>';
        }

        private static string StripMarkup(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('<') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                char ch = s[i];
                if (ch != '<')
                {
                    sb.Append(ch);
                    i++;
                    continue;
                }
                int close = s.IndexOf('>', i + 1);
                if (close < 0)
                {
                    sb.Append(ch);
                    i++;
                    continue;
                }
                string inner = s.Substring(i + 1, close - i - 1);
                if (IsRecognizedRichTag(inner))
                {
                    i = close + 1;
                    continue;
                }
                sb.Append(ch);
                i++;
            }
            return sb.ToString();
        }

        private static string DecodeEntitiesOnce(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('&') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                char ch = s[i];
                if (ch == '&')
                {
                    int semi = s.IndexOf(';', i + 1);
                    if (semi > i + 1 && semi - i <= 12)
                    {
                        string ent = s.Substring(i + 1, semi - i - 1);
                        string decoded = null;
                        string low = ent.ToLowerInvariant();
                        if (low == "amp") decoded = "&";
                        else if (low == "lt") decoded = "<";
                        else if (low == "gt") decoded = ">";
                        else if (low == "quot") decoded = "\"";
                        else if (low == "apos" || ent == "#39") decoded = "'";
                        else if (low == "nbsp") decoded = " ";
                        else if (ent.Length >= 2 && ent[0] == '#')
                        {
                            int cp;
                            bool ok;
                            if (ent.Length >= 3 && (ent[1] == 'x' || ent[1] == 'X'))
                                ok = int.TryParse(ent.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cp);
                            else
                                ok = int.TryParse(ent.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out cp);
                            if (ok && cp > 0 && cp <= 0x10FFFF && !(cp >= 0xD800 && cp <= 0xDFFF))
                            {
                                try { decoded = char.ConvertFromUtf32(cp); } catch { decoded = null; }
                            }
                        }
                        if (decoded != null)
                        {
                            sb.Append(decoded);
                            i = semi + 1;
                            continue;
                        }
                    }
                }
                sb.Append(ch);
                i++;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Cleans a UI/context label: one-pass recognized rich-text tag stripping,
        /// then a single entity decode (decoded '&lt;' is never fed into tag stripping),
        /// control-character removal and whitespace collapse. Literal text like
        /// "Wages < 10k" is preserved.
        /// </summary>
        private static string CleanText(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string t = StripMarkup(s);
            t = DecodeEntitiesOnce(t);
            var sb = new StringBuilder(t.Length);
            bool pendingSpace = false;
            foreach (char ch in t)
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }
                if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
                sb.Append(ch);
            }
            return sb.ToString().Trim();
        }

        private static object CleanValue(object v)
        {
            if (v is string s)
            {
                string c = CleanText(s);
                return c.Length == 0 ? null : c;
            }
            return v;
        }

        private string ReadFirstString(string[] paths)
        {
            foreach (var p in paths)
            {
                object v = BindingQuery.ReadExistingValue(_root, p);
                if (IsUsable(v)) return Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            }
            return "";
        }

        private string ReadFirstString(string[] paths, out string matchedPath)
        {
            matchedPath = "unavailable";
            foreach (var p in paths)
            {
                object v = BindingQuery.ReadExistingValue(_root, p);
                if (IsUsable(v))
                {
                    string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        matchedPath = "binding:" + p;
                        return s;
                    }
                }
            }
            return "";
        }

        private static string ReadTextFromElement(VisualElement el)
        {
            if (el == null) return null;
            try
            {
                var te = el.TryCast<TextElement>();
                if (te != null)
                {
                    string t = BindingQuery.CleanString(te.text);
                    if (!string.IsNullOrWhiteSpace(t)) return t;
                }
            }
            catch { }
            // Some wrapped controls keep the visible text one or two children down.
            try
            {
                var stack = new Stack<VisualElement>();
                int n = el.childCount;
                for (int i = n - 1; i >= 0; i--)
                {
                    VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                    if (c != null) stack.Push(c);
                }
                int guard = 0;
                while (stack.Count > 0 && guard++ < 80)
                {
                    var child = stack.Pop();
                    if (child == null) continue;
                    try
                    {
                        var te = child.TryCast<TextElement>();
                        if (te != null)
                        {
                            string t = BindingQuery.CleanString(te.text);
                            if (!string.IsNullOrWhiteSpace(t)) return t;
                        }
                        int cn = child.childCount;
                        for (int i = cn - 1; i >= 0; i--)
                        {
                            VisualElement cc = null; try { cc = child.ElementAt(i); } catch { }
                            if (cc != null) stack.Push(cc);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static bool TryFindTextByName(VisualElement root, string[] names, out string text)
        {
            text = null;
            if (root == null) return false;
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 8000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    string nm = el.name ?? "";
                    foreach (var want in names)
                    {
                        if (!string.IsNullOrEmpty(nm) && nm.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string t = ReadTextFromElement(el);
                            if (!string.IsNullOrWhiteSpace(t)) { text = t; return true; }
                        }
                    }
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            return false;
        }

        // ------------------------------------------------------------ dispatch

        private bool TryExtract(string wanted, ListCandidate list, IReadOnlyNode listNode)
        {
            string panelId = list.PanelId ?? "";
            string panelLow = panelId.ToLowerInvariant();
            _candidateListPath = list.ListPath ?? "";
            IReadOnlyNode items = BindingQuery.FindChild(listNode, "Items");
            if (items == null) return false;
            var rows = ReadRowNodes(items);
            _listMaterializedCounts[list.ListPath ?? ""] = rows.Count;
            if (rows.Count == 0) return false;

            bool xgShape = false, playerShape = false, teamShape = false, leagueShape = false;
            int playerHits = 0, teamHits = 0;
            int threshold = Math.Min(2, rows.Count);
            foreach (var row in rows)
            {
                var f = ScanRowShape(row);
                if (f.HasXg) xgShape = true;
                if (f.HasLeague) leagueShape = true;
                if (f.HasStat && f.HasPlayer) playerHits++;
                if (f.HasBinding && f.HasStat && f.HasTeam && !f.HasPlayer) teamHits++;
            }
            playerShape = playerHits >= threshold;
            teamShape = teamHits >= threshold;

            bool panelPlayer = panelLow.IndexOf("playerstats", StringComparison.Ordinal) >= 0;
            bool panelTeam = panelLow.IndexOf("teamstats", StringComparison.Ordinal) >= 0;
            bool panelXg = panelLow.IndexOf("xg", StringComparison.Ordinal) >= 0;

            Diagnostics["lastListShape"] = panelId + ":" + (xgShape ? "xg," : "") + (playerShape ? "player," : "") +
                (teamShape ? "team," : "") + (leagueShape ? "league" : "");

            // Shape wins over panel id: CompetitionStagesCard hosts both league and xG views.
            var attempts = new List<string>(4);
            if (xgShape) attempts.Add("xg");
            if (playerShape) attempts.Add("player_stats");
            if (teamShape) attempts.Add("team_stats");
            if (leagueShape) attempts.Add("table");
            if (panelXg && !attempts.Contains("xg")) attempts.Add("xg");
            if (panelPlayer && !attempts.Contains("player_stats")) attempts.Add("player_stats");
            if (panelTeam && !attempts.Contains("team_stats")) attempts.Add("team_stats");
            if ((panelLow.IndexOf("league", StringComparison.Ordinal) >= 0 || wanted == "CompetitionLeague") &&
                !attempts.Contains("table")) attempts.Add("table");

            foreach (var kind in attempts)
            {
                if (TryRunExtractor(kind, list, listNode, rows)) return true;
            }
            return false;
        }

        private bool TryRunExtractor(string kind, ListCandidate list, IReadOnlyNode listNode, List<IReadOnlyNode> rows)
        {
            int partialStart = _partialReasons.Count;
            ResetPerSectionState();
            _candidateListPath = list.ListPath ?? "";
            bool ok;
            if (kind == "xg") ok = ExtractXg(list, listNode, rows);
            else if (kind == "player_stats") ok = ExtractPlayerStats(list, listNode, rows);
            else if (kind == "team_stats") ok = ExtractTeamStats(list, listNode, rows);
            else ok = ExtractLeague(list, listNode, rows);
            if (!ok || _pendingExtractedTable == null)
            {
                RollbackPartialReasons(partialStart);
                return false;
            }
            var table = _pendingExtractedTable;
            PrepareSectionMetadata(list, listNode, table.Name ?? kind);
            if (!CommitExtractedSection(list, listNode, table, kind))
            {
                RollbackPartialReasons(partialStart);
            }
            return true;
        }

        private void ResetPerSectionState()
        {
            _pendingExtractedTable = null;
            TableName = "";
            _metricLabel = "";
            _metricId = "";
            _metricSource = "";
            _headerLabels = new List<string>();
            _bindingStatHeader = "";
            _bindingContextHeader1 = "";
            _bindingContextHeader2 = "";
            _lastHeaderLayout = new List<Dictionary<string, object>>();
            _lastHeaderSource = "unavailable";
            _lastLabelScanMs = 0;
        }

        private void RollbackPartialReasons(int startCount)
        {
            if (startCount < 0 || startCount >= _partialReasons.Count) return;
            _partialReasons.RemoveRange(startCount, _partialReasons.Count - startCount);
        }

        private static List<IReadOnlyNode> ReadRowNodes(IReadOnlyNode items)
        {
            var rows = new List<(int order, IReadOnlyNode node)>();
            var child = items.FirstChild;
            int guard = 0;
            while (child != null && guard++ < 512)
            {
                string name = "";
                try { name = child.Name ?? ""; } catch { }
                int hex;
                if (!string.IsNullOrEmpty(name) && TryParseHex(name, out hex))
                {
                    if (BindingQuery.FindChild(child, "binding") != null)
                        rows.Add((hex, child));
                }
                try { child = child.NextSibling; } catch { break; }
            }
            rows.Sort((a, b) => a.order.CompareTo(b.order));
            var result = new List<IReadOnlyNode>();
            foreach (var r in rows) result.Add(r.node);
            return result;
        }

        private static bool TryParseHex(string s, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(s) || s.Length > 4) return false;
            foreach (char ch in s)
            {
                if (!((ch >= '0' && ch <= '9') || (ch >= 'A' && ch <= 'F') || (ch >= 'a' && ch <= 'f'))) return false;
            }
            return int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        // ------------------------------------------------------------ shape probes

        private sealed class RowShapeFlags
        {
            public bool HasBinding;
            public bool HasStat;
            public bool HasTeam;
            public bool HasPlayer;
            public bool HasXg;
            public bool HasLeague;
        }

        private static readonly string[] XgValueNames =
        {
            "XGGoals", "Xggoals", "ExpectedGoals", "XGGoalsAgainst", "XggoalsAgainst",
            "ExpectedGoalsAgainst", "XGPoints", "XgPoints", "XGPosition", "XgPosition"
        };

        private static readonly HashSet<string> ShapeXgNames = new HashSet<string>(XgValueNames, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ShapeLeagueNames = new HashSet<string>(
            new[] { "LeaguePoints", "LeagueGamesPlayed", "LeagueGoalsFor", "LeagueGoalsAgainst", "LeagueGoalDifference" },
            StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ShapeStatNames = new HashSet<string>(
            new[] { "StatValue", "ContextStatValue1", "ContextStatValue2" }, StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> ShapeTeamNames = new HashSet<string>(
            new[] { "Team", "LeagueTableName", "TeamName" }, StringComparer.OrdinalIgnoreCase);

        private static RowShapeFlags ScanRowShape(IReadOnlyNode row)
        {
            var flags = new RowShapeFlags();
            if (row == null) return flags;
            var binding = BindingQuery.FindChild(row, "binding");
            flags.HasBinding = binding != null;
            if (binding != null &&
                (BindingQuery.FindChild(binding, "Player") != null || BindingQuery.FindChild(binding, "Person") != null))
                flags.HasPlayer = true;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((row, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 2400)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                string nm = SafeNodeName(node);
                if (nm.Length > 0)
                {
                    if (ShapeXgNames.Contains(nm)) flags.HasXg = true;
                    if (ShapeLeagueNames.Contains(nm)) flags.HasLeague = true;
                    if (ShapeStatNames.Contains(nm)) flags.HasStat = true;
                    if (ShapeTeamNames.Contains(nm)) flags.HasTeam = true;
                    if (nm.Equals("PlayerReportBinding", StringComparison.OrdinalIgnoreCase))
                        flags.HasPlayer = true;
                    if (!flags.HasPlayer && (nm.Equals("Person", StringComparison.OrdinalIgnoreCase) ||
                                             nm.Equals("Player", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (BindingQuery.FindChild(node, "UniqueId") != null ||
                            BindingQuery.FindChild(node, "Name") != null)
                            flags.HasPlayer = true;
                    }
                }
                if (depth >= 10) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 96)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return flags;
        }

        private static bool HasAnyNode(IReadOnlyNode row, string[] names, int maxDepth = 10, int maxNodes = 1600)
        {
            foreach (var name in names)
                if (FindDescendant(row, name, maxDepth, maxNodes) != null) return true;
            return false;
        }

        // ------------------------------------------------------------ league table

        private bool ExtractLeague(ListCandidate list, IReadOnlyNode listNode, List<IReadOnlyNode> rows)
        {
            var fields = BuildFields(
                ("team", "Team"), ("position", "Position"), ("games_played", "Played"), ("games_won", "Won"),
                ("games_drawn", "Drawn"), ("games_lost", "Lost"), ("goals_for", "Goals For"),
                ("goals_against", "Goals Against"), ("goal_difference", "Goal Difference"), ("points", "Points"),
                ("form", "Form"));

            var outRows = new List<Dictionary<string, object?>>();
            int skipped = 0;
            int rowOrdinal = 0;
            foreach (var row in rows)
            {
                rowOrdinal++;
                ReportSectionRowProgress("table", rowOrdinal, rows.Count);
                var binding = BindingQuery.FindChild(row, "binding");
                var d = NewRow(fields);
                d["team"] = FindLeagueTeam(row);
                d["position"] = AsInt(ReadBindingScalar(binding, "TablePosition"));
                d["games_played"] = AsInt(ReadBindingScalar(binding, "LeagueGamesPlayed"));
                d["games_won"] = AsInt(FindDescendantScalar(row, "LeagueGamesWon", 10, 1200));
                d["games_drawn"] = AsInt(FindDescendantScalar(row, "LeagueGamesDrawn", 10, 1200));
                d["games_lost"] = AsInt(FindDescendantScalar(row, "LeagueGamesLost", 10, 1200));
                d["goals_for"] = AsInt(ReadBindingScalar(binding, "LeagueGoalsFor"));
                d["goals_against"] = AsInt(ReadBindingScalar(binding, "LeagueGoalsAgainst"));
                d["goal_difference"] = AsInt(ReadBindingScalar(binding, "LeagueGoalDifference"));
                d["points"] = AsInt(ReadBindingScalar(binding, "LeaguePoints"));
                // FM's form cell is a computed icon sequence, not a scalar binding.
                // Leave form null rather than inventing or scraping mismatched cells.
                d["form"] = null;
                // Fate is intentionally not captured/exported (removed from the tidy schema).
                if (d["team"] == null || d["position"] == null) { skipped++; continue; }
                outRows.Add(d);
            }

            if (outRows.Count == 0) return false;
            TableName = "table";
            // League form is intentionally not required (user doesn't use it); leave blank without partial flag.
            if (skipped > 0)
                AddPartialReason("league table: skipped " + skipped.ToString(CultureInfo.InvariantCulture) + " materialised row(s) missing team or position");
            if (list.ItemCount > outRows.Count)
                AddPartialReason("league table list reports " + list.ItemCount.ToString(CultureInfo.InvariantCulture) +
                    " item(s); captured " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " materialised row(s)");
            _pendingExtractedTable = new ExportTable
            {
                Name = TableName, CsvFile = "table.csv", SheetName = "Table", Fields = fields, Rows = outRows
            };
            return true;
        }

        private static object FindLeagueTeam(IReadOnlyNode row)
        {
            object v = FindTeamNameInRow(row);
            if (IsUsable(v)) return CleanValue(v);
            return null;
        }

        // ------------------------------------------------------------ xG table

        private bool ExtractXg(ListCandidate list, IReadOnlyNode listNode, List<IReadOnlyNode> rows)
        {
            var fields = BuildFields(
                ("position", "Position"), ("xg_position", "xG Position"), ("team", "Team"),
                ("xg", "xG"), ("xga", "xGA"), ("xgp", "xGP"), ("league_position", "League Position"));

            var outRows = new List<Dictionary<string, object?>>();
            int skipped = 0, missingXg = 0, missingXga = 0, missingXgp = 0, missingPos = 0, missingXgPos = 0;
            string[] xgNames = { "XGGoals", "Xggoals", "ExpectedGoals", "xG" };
            string[] xgaNames = { "XGGoalsAgainst", "XggoalsAgainst", "ExpectedGoalsAgainst", "xGA" };
            string[] xgpNames = { "XGPoints", "XgPoints", "ExpectedGoalsPoints", "xGP" };
            int rowOrdinal = 0;
            foreach (var row in rows)
            {
                rowOrdinal++;
                ReportSectionRowProgress("xg", rowOrdinal, rows.Count);
                var d = NewRow(fields);
                d["team"] = CleanValue(FindTeamNameInRow(row));
                d["position"] = FindFlexibleInt(row, new[] { "Position", "Rank", "TablePosition" });
                d["xg_position"] = FindFlexibleInt(row, new[] { "XGPosition", "XgPosition", "xgposition", "ExpectedGoalsPosition" });
                d["league_position"] = d["position"];

                var cells = HexCells(row);
                var consumed = new bool[cells.Count];
                object xg = null, xga = null, xgp = null;
                // First bind named xG values per cell and remember those cells so
                // the generic positional fallback never reuses/misaligns them.
                for (int i = 0; i < cells.Count; i++)
                {
                    var cell = cells[i];
                    bool took = false;
                    object v = FindFlexibleNumber(cell, xgNames);
                    if (v != null) { if (xg == null) xg = v; took = true; }
                    v = FindFlexibleNumber(cell, xgaNames);
                    if (v != null) { if (xga == null) xga = v; took = true; }
                    v = FindFlexibleNumber(cell, xgpNames);
                    if (v != null) { if (xgp == null) xgp = v; took = true; }
                    if (took) consumed[i] = true;
                }
                // Row-level named bindings (outside the hex cells) fill any still-missing slots.
                if (xg == null) xg = FindFlexibleNumber(row, xgNames);
                if (xga == null) xga = FindFlexibleNumber(row, xgaNames);
                if (xgp == null) xgp = FindFlexibleNumber(row, xgpNames);

                // Live xG table cells .6/.7/.8 carry only generic .row.EstimatedValue
                // scalars (their semantic identity comes from fixed view column order:
                // position, xgPosition, team, xG, xGA, xGP). Keep the fixed 3-slot
                // mapping and fill only null slots from unconsumed positional cells
                // in slot order, without compacting already-filled slots.
                if (xg == null || xga == null || xgp == null)
                {
                    var statCells = new List<(int idx, IReadOnlyNode node)>(3);
                    for (int i = 0; i < cells.Count; i++)
                    {
                        var cell = cells[i];
                        if (FindTeamNameInCell(cell) != null) continue;
                        if (FindDescendant(cell, "Position", 8, 800) != null) continue;
                        if (FindDescendant(cell, "XGPosition", 8, 800) != null) continue;
                        if (FindOrdinalInCell(cell) != null) continue;
                        statCells.Add((i, cell));
                    }
                    var positional = new object[3];
                    for (int si = 0; si < 3 && si < statCells.Count; si++)
                    {
                        int origIdx = statCells[si].idx;
                        if (consumed[origIdx]) continue; // named cell value already owns this cell
                        positional[si] = ReadCellFlexibleNumber(statCells[si].node);
                    }
                    if (xg == null && positional[0] != null) xg = positional[0];
                    if (xga == null && positional[1] != null) xga = positional[1];
                    if (xgp == null && positional[2] != null) xgp = positional[2];
                }
                d["xg"] = xg;
                d["xga"] = xga;
                d["xgp"] = xgp;
                if (d["team"] == null && d["xg"] == null && d["xga"] == null && d["xgp"] == null)
                {
                    skipped++;
                    continue;
                }
                if (d["team"] == null && d["xg"] == null) { skipped++; continue; }
                if (d["position"] == null) missingPos++;
                if (d["xg_position"] == null) missingXgPos++;
                if (d["xg"] == null) missingXg++;
                if (d["xga"] == null) missingXga++;
                if (d["xgp"] == null) missingXgp++;
                outRows.Add(d);
            }

            if (outRows.Count == 0) return false;
            TableName = "xg";
            if (skipped > 0)
                AddPartialReason("xG table: skipped " + skipped.ToString(CultureInfo.InvariantCulture) + " materialised row(s) with no team or xG value");
            if (missingXg > 0)
                AddPartialReason("xG table: " + missingXg.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no xG value");
            if (missingXga > 0)
                AddPartialReason("xG table: " + missingXga.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no xGA value");
            if (missingXgp > 0)
                AddPartialReason("xG table: " + missingXgp.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no xGP value");
            if (missingXgPos > 0)
                AddPartialReason("xG table: " + missingXgPos.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no xG position");
            if (missingPos > 0)
                AddPartialReason("xG table: " + missingPos.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no position");
            if (list.ItemCount > outRows.Count)
                AddPartialReason("xG table list reports " + list.ItemCount.ToString(CultureInfo.InvariantCulture) +
                    " item(s); captured " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " materialised row(s)");
            _pendingExtractedTable = new ExportTable { Name = TableName, CsvFile = "xg.csv", SheetName = "xG", Fields = fields, Rows = outRows };
            return true;
        }

        // ------------------------------------------------------------ team stats

        private sealed class CellInfo
        {
            public IReadOnlyNode Node;
            public IReadOnlyNode Binding;
            public object Ordinal;
            public object TeamName;
            public object Nation;
            public bool HasNationSignal;
            public object StatValue;
            public object ContextStatValue1;
            public object ContextStatValue2;
            public bool HasNamedStat;
            public object PlayerName;
            public string PlayerUid;
            public bool HasPlayerSignal;
            public int PlayerScore;
        }

        private static CellInfo AnalyzeCell(IReadOnlyNode cell)
        {
            var info = new CellInfo { Node = cell, Binding = cell != null ? BindingQuery.FindChild(cell, "binding") : null };
            if (cell == null) return info;

            info.Ordinal = FindOrdinalInCell(cell);
            info.TeamName = CleanValue(FindTeamNameInCell(cell));

            bool nationSignal;
            info.Nation = ReadNationInCell(cell, out nationSignal);
            info.HasNationSignal = nationSignal;

            // Named generic stat bindings: prefer DisplayValue strings.
            info.StatValue = ReadNamedBindingDisplay(info.Binding, "StatValue") ?? ReadNamedDisplayInCell(cell, "StatValue");
            info.ContextStatValue1 = ReadNamedBindingDisplay(info.Binding, "ContextStatValue1") ?? ReadNamedDisplayInCell(cell, "ContextStatValue1");
            info.ContextStatValue2 = ReadNamedBindingDisplay(info.Binding, "ContextStatValue2") ?? ReadNamedDisplayInCell(cell, "ContextStatValue2");
            info.HasNamedStat = info.StatValue != null || info.ContextStatValue1 != null || info.ContextStatValue2 != null;

            bool hasReport = HasAnyNode(cell, new[] { "PlayerReportBinding" }, 9, 1800);
            bool hasPerson = FindDescendant(cell, "Person", 9, 1800) != null;
            bool hasPlayer = FindDescendant(cell, "Player", 9, 1800) != null;

            info.PlayerUid = ReadPlayerUidFromCell(cell, hasReport || hasPerson || hasPlayer);
            object rawName = ReadPlayerNameFromCell(cell, info.TeamName == null, hasReport || hasPerson || hasPlayer);
            if (IsLikelyPersonName(rawName)) info.PlayerName = CleanValue(rawName);

            int score = 0;
            if (hasReport) score += 120;
            if (hasPerson) score += 60;
            if (hasPlayer) score += 50;
            if (!string.IsNullOrEmpty(info.PlayerUid)) score += 40;
            if (info.PlayerName != null) score += (hasReport || hasPerson || hasPlayer) ? 35 : 15;
            if (info.TeamName != null) score -= 150;
            if (info.HasNamedStat) score -= 90;
            if (info.Ordinal != null) score -= 100;
            if (info.HasNationSignal) score -= 40;
            info.HasPlayerSignal = hasReport || hasPerson || hasPlayer || !string.IsNullOrEmpty(info.PlayerUid);
            info.PlayerScore = score;
            return info;
        }

        private bool ExtractTeamStats(ListCandidate list, IReadOnlyNode listNode, List<IReadOnlyNode> rows)
        {
            var fields = BuildFields(
                ("team", "Team"), ("position", "Rank"), ("value", "Value"),
                ("context_value", "Context 1"), ("context_value_2", "Context 2"), ("league_position", "League Position"));

            var outRows = new List<Dictionary<string, object?>>();
            int skipped = 0, missingValue = 0, missingLeaguePos = 0, missingRank = 0;
            int rowOrdinal = 0;
            foreach (var row in rows)
            {
                rowOrdinal++;
                ReportSectionRowProgress("team_stats", rowOrdinal, rows.Count);
                var cells = HexCells(row);
                if (cells.Count == 0) { skipped++; continue; }
                var binding = BindingQuery.FindChild(row, "binding");
                var infos = new List<CellInfo>(cells.Count);
                foreach (var cell in cells) infos.Add(AnalyzeCell(cell));
                var d = NewRow(fields);

                // Cells are classified semantically (hex ordinals shift: row 0 may be 3..8,
                // later rows 2..7). Never depend on a fixed 3+slot index.
                int rankIdx = infos.FindIndex(c => c.Ordinal != null);
                if (rankIdx < 0)
                    rankIdx = infos.FindIndex(c => ReadBindingOrdinal(c.Binding, "Position") != null || ReadBindingOrdinal(c.Binding, "TablePosition") != null);
                if (rankIdx < 0) rankIdx = 0;

                int teamIdx = infos.FindIndex(c => c.TeamName != null);
                int leaguePosIdx = -1;
                object leaguePosRaw = null;

                // Explicit league-position binding in a cell (TablePosition / LeaguePosition).
                for (int i = 0; i < infos.Count; i++)
                {
                    if (i == rankIdx || i == teamIdx) continue;
                    object tp = ReadNamedBindingScalar(infos[i].Binding, "TablePosition")
                             ?? ReadNamedBindingScalar(infos[i].Binding, "LeaguePosition");
                    if (AsInt(tp).HasValue)
                    {
                        leaguePosIdx = i;
                        leaguePosRaw = tp;
                        break;
                    }
                }
                // Row binding TablePosition / league-position leaf.
                if (leaguePosRaw == null && binding != null)
                {
                    object tp = ReadBindingScalar(binding, "TablePosition") ?? ReadBindingScalar(binding, "LeaguePosition");
                    if (AsInt(tp).HasValue) leaguePosRaw = tp;
                }
                if (leaguePosRaw == null)
                {
                    object tp = FindSingleLeafScalar(row, "TablePosition", 9, 1600) ?? FindSingleLeafScalar(row, "LeaguePosition", 9, 1600);
                    if (AsInt(tp).HasValue) leaguePosRaw = tp;
                }

                object rankRaw = infos[rankIdx].Ordinal ?? ReadCellPrimaryScalar(infos[rankIdx].Node)
                              ?? ReadBindingOrdinal(binding, "Position");
                d["position"] = AsInt(rankRaw);
                d["team"] = (teamIdx >= 0 ? infos[teamIdx].TeamName : null) ?? FindTeamNameInRow(row);

                object val = null, ctx1 = null, ctx2 = null;
                var consumed = new bool[infos.Count];
                if (rankIdx >= 0 && rankIdx < consumed.Length) consumed[rankIdx] = true;
                if (teamIdx >= 0 && teamIdx < consumed.Length) consumed[teamIdx] = true;
                for (int i = 0; i < infos.Count; i++)
                {
                    if (i == rankIdx || i == teamIdx) continue;
                    bool took = false;
                    if (IsUsable(infos[i].StatValue))
                    {
                        if (val == null) { val = NormalizeDisplayNumber(infos[i].StatValue); took = true; }
                    }
                    if (IsUsable(infos[i].ContextStatValue1))
                    {
                        if (ctx1 == null) { ctx1 = NormalizeDisplayNumber(infos[i].ContextStatValue1); took = true; }
                    }
                    if (IsUsable(infos[i].ContextStatValue2))
                    {
                        if (ctx2 == null) { ctx2 = NormalizeDisplayNumber(infos[i].ContextStatValue2); took = true; }
                    }
                    if (took) consumed[i] = true;
                }

                // Remaining cells: first find the league-position cell if not explicitly bound,
                // then fill any still-missing stat slots in visual order.
                var remaining = new List<int>();
                for (int i = 0; i < infos.Count; i++)
                {
                    if (consumed[i]) continue;
                    if (i == leaguePosIdx) continue;
                    remaining.Add(i);
                }
                if (leaguePosIdx < 0 && leaguePosRaw == null && remaining.Count > 0)
                {
                    // Default team-stats view ends with league position; only take the final
                    // remaining cell when it actually parses as an integer/ordinal.
                    int last = remaining[remaining.Count - 1];
                    object lpCell = ReadCellStatValue(infos[last].Node) ?? ReadCellPrimaryScalar(infos[last].Node);
                    if (AsInt(lpCell).HasValue)
                    {
                        leaguePosIdx = last;
                        leaguePosRaw = lpCell;
                        remaining.RemoveAt(remaining.Count - 1);
                    }
                }
                if (leaguePosRaw != null && leaguePosIdx >= 0 && remaining.Contains(leaguePosIdx))
                    remaining.Remove(leaguePosIdx);

                foreach (int i in remaining)
                {
                    object dv = ReadCellStatValue(infos[i].Node);
                    if (!IsUsable(dv)) continue;
                    if (val == null) val = NormalizeDisplayNumber(dv);
                    else if (ctx1 == null) ctx1 = NormalizeDisplayNumber(dv);
                    else if (ctx2 == null) ctx2 = NormalizeDisplayNumber(dv);
                }

                d["value"] = val;
                d["context_value"] = ctx1;
                d["context_value_2"] = ctx2;
                d["league_position"] = AsInt(leaguePosRaw);
                if (d["team"] == null) { skipped++; continue; }
                if (d["position"] == null) missingRank++;
                if (d["value"] == null) missingValue++;
                if (d["league_position"] == null) missingLeaguePos++;
                outRows.Add(d);
            }

            if (outRows.Count == 0) return false;
            TableName = "team_stats";
            if (skipped > 0)
                AddPartialReason("team stats: skipped " + skipped.ToString(CultureInfo.InvariantCulture) + " materialised row(s) with no team name");
            if (missingRank > 0)
                AddPartialReason("team stats: " + missingRank.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no numeric rank");
            if (missingValue > 0)
                AddPartialReason("team stats: " + missingValue.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no selected metric value");
            if (missingLeaguePos > 0)
                AddPartialReason("team stats: " + missingLeaguePos.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no numeric league position");
            if (list.ItemCount > outRows.Count)
                AddPartialReason("team stats list reports " + list.ItemCount.ToString(CultureInfo.InvariantCulture) +
                    " item(s); captured " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " materialised row(s)");
            _pendingExtractedTable = new ExportTable { Name = TableName, CsvFile = "team_stats.csv", SheetName = "Team Stats", Fields = fields, Rows = outRows };
            return true;
        }

        // ------------------------------------------------------------ player stats

        private bool ExtractPlayerStats(ListCandidate list, IReadOnlyNode listNode, List<IReadOnlyNode> rows)
        {
            var fields = BuildFields(
                ("position", "Rank"), ("player", "Player"), ("uid", "Player UID"), ("team", "Team"), ("nation", "Nation"),
                ("statvalue", "Value"), ("context_value_1", "Context 1"), ("context_value_2", "Context 2"));

            var outRows = new List<Dictionary<string, object?>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int materialized = rows.Count;
            int skipped = 0, missingUid = 0, missingRank = 0, missingValue = 0;
            int rowOrdinal = 0;
            foreach (var row in rows)
            {
                rowOrdinal++;
                ReportSectionRowProgress("player_stats", rowOrdinal, rows.Count);
                var binding = BindingQuery.FindChild(row, "binding");
                var cells = HexCells(row);
                if (cells.Count == 0) { skipped++; continue; }
                var infos = new List<CellInfo>(cells.Count);
                foreach (var cell in cells) infos.Add(AnalyzeCell(cell));
                var d = NewRow(fields);

                // Rank: row binding Position ordinal first, then semantic ordinal cell.
                object posRaw = ReadBindingOrdinal(binding, "Position");
                if (posRaw == null)
                {
                    int ordIdx = infos.FindIndex(c => c.Ordinal != null);
                    if (ordIdx >= 0) posRaw = infos[ordIdx].Ordinal ?? ReadCellPrimaryScalar(infos[ordIdx].Node);
                }
                if (posRaw == null) posRaw = FindSingleLeafScalar(row, "Position", 9, 1600);
                d["position"] = AsInt(posRaw);

                // Player cell: highest identity score (Person/Player/PlayerReportBinding, not Team/stat).
                int playerIdx = -1, bestScore = 0;
                for (int i = 0; i < infos.Count; i++)
                {
                    if (infos[i].PlayerScore > bestScore)
                    {
                        bestScore = infos[i].PlayerScore;
                        playerIdx = i;
                    }
                }
                int teamIdx = -1;
                for (int i = 0; i < infos.Count; i++)
                {
                    if (i == playerIdx) continue;
                    if (infos[i].TeamName != null) { teamIdx = i; break; }
                }
                if (teamIdx < 0)
                    teamIdx = infos.FindIndex(c => c.TeamName != null);
                int nationIdx = -1;
                for (int i = 0; i < infos.Count; i++)
                {
                    if (i == playerIdx || i == teamIdx) continue;
                    if (infos[i].HasNationSignal) { nationIdx = i; break; }
                }
                if (nationIdx < 0)
                    nationIdx = infos.FindIndex(c => c.HasNationSignal);

                // Fallback player cell: a non-rank, non-team, non-nation, non-stat cell
                // whose display text looks like a person name.
                if (playerIdx < 0)
                {
                    for (int i = 0; i < infos.Count; i++)
                    {
                        if (i == teamIdx || i == nationIdx) continue;
                        if (infos[i].TeamName != null || infos[i].HasNationSignal || infos[i].HasNamedStat) continue;
                        if (infos[i].Ordinal != null || infos[i].PlayerUid != null) continue;
                        object dv = ReadCellStatValue(infos[i].Node);
                        if (IsLikelyPersonName(dv)) { playerIdx = i; break; }
                    }
                }

                object playerName = playerIdx >= 0 ? infos[playerIdx].PlayerName : null;
                string uid = playerIdx >= 0 ? infos[playerIdx].PlayerUid : null;
                if (!string.IsNullOrEmpty(uid) && playerIdx >= 0 && infos[playerIdx].PlayerName == null)
                    playerName = ReadPlayerNameFromCell(infos[playerIdx].Node, infos[playerIdx].TeamName == null, true);

                if (playerName == null)
                    playerName = ReadRowPathDisplayScalar(row, new[]
                    {
                        new[] { "Person", "Name" }, new[] { "Player", "Name" }, new[] { "binding", "Name" }
                    });
                if (string.IsNullOrEmpty(uid))
                    uid = ReadRowPlayerUid(row, teamIdx >= 0 ? infos[teamIdx].Node : null);

                d["player"] = IsLikelyPersonName(playerName) ? CleanValue(playerName) : null;
                d["uid"] = string.IsNullOrEmpty(uid) ? null : uid;
                d["team"] = (teamIdx >= 0 ? infos[teamIdx].TeamName : null) ?? FindTeamNameInRow(row);
                d["nation"] = nationIdx >= 0 ? infos[nationIdx].Nation : FindNation(row);

                // Primary stats come from typed row binding fields.
                object stat = ReadBindingScalar(binding, "StatValue");
                object ctx1 = ReadBindingScalar(binding, "ContextStatValue1");
                object ctx2 = ReadBindingScalar(binding, "ContextStatValue2");

                // Fallback: named stat bindings inside cells (DisplayValue strings).
                var consumed = new bool[infos.Count];
                if (playerIdx >= 0) consumed[playerIdx] = true;
                if (teamIdx >= 0) consumed[teamIdx] = true;
                if (nationIdx >= 0) consumed[nationIdx] = true;
                int rankIdx = infos.FindIndex(c => c.Ordinal != null);
                if (rankIdx >= 0) consumed[rankIdx] = true;
                for (int i = 0; i < infos.Count; i++)
                {
                    if (consumed[i]) continue;
                    bool took = false;
                    if (stat == null && IsUsable(infos[i].StatValue)) { stat = NormalizeDisplayNumber(infos[i].StatValue); took = true; }
                    if (ctx1 == null && IsUsable(infos[i].ContextStatValue1)) { ctx1 = NormalizeDisplayNumber(infos[i].ContextStatValue1); took = true; }
                    if (ctx2 == null && IsUsable(infos[i].ContextStatValue2)) { ctx2 = NormalizeDisplayNumber(infos[i].ContextStatValue2); took = true; }
                    if (took) consumed[i] = true;
                }
                // Last resort: remaining cells in visual order fill missing stat slots.
                for (int i = 0; i < infos.Count; i++)
                {
                    if (consumed[i]) continue;
                    object dv = ReadCellStatValue(infos[i].Node);
                    if (!IsUsable(dv)) continue;
                    if (stat == null) stat = NormalizeDisplayNumber(dv);
                    else if (ctx1 == null) ctx1 = NormalizeDisplayNumber(dv);
                    else if (ctx2 == null) ctx2 = NormalizeDisplayNumber(dv);
                    else continue;
                    consumed[i] = true;
                }
                d["statvalue"] = stat;
                d["context_value_1"] = ctx1;
                d["context_value_2"] = ctx2;

                if (d["player"] == null && d["statvalue"] == null) { skipped++; continue; }
                if (d["position"] == null) missingRank++;
                if (d["uid"] == null) missingUid++;
                if (d["statvalue"] == null) missingValue++;
                string key = !string.IsNullOrEmpty(uid) ? "u:" + uid : (d["player"] + "|" + d["team"] + "|" + outRows.Count);
                if (!seen.Add(key)) continue;
                outRows.Add(d);
            }

            if (outRows.Count == 0) return false;
            TableName = "player_stats";
            if (skipped > 0)
                AddPartialReason("player stats: skipped " + skipped.ToString(CultureInfo.InvariantCulture) + " materialised row(s) with no player name or value");
            if (missingRank > 0)
                AddPartialReason("player stats: " + missingRank.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no numeric rank");
            if (missingUid > 0)
                AddPartialReason("player stats: " + missingUid.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no Player UID (Person.UniqueId unavailable)");
            if (missingValue > 0)
                AddPartialReason("player stats: " + missingValue.ToString(CultureInfo.InvariantCulture) + " of " + outRows.Count.ToString(CultureInfo.InvariantCulture) + " row(s) had no selected stat value");
            if (list.ItemCount > outRows.Count)
            {
                AddPartialReason("player stats list is virtualised: captured " + outRows.Count.ToString(CultureInfo.InvariantCulture) +
                    " of " + list.ItemCount.ToString(CultureInfo.InvariantCulture) + " listed rows (materialized rows=" + materialized.ToString(CultureInfo.InvariantCulture) + ")");
            }
            _pendingExtractedTable = new ExportTable { Name = TableName, CsvFile = "player_stats.csv", SheetName = "Player Stats", Fields = fields, Rows = outRows };
            return true;
        }

        private static object FindPlayerName(IReadOnlyNode row)
        {
            var cell = FindPlayerCell(row);
            if (cell != null)
            {
                object v = ReadPlayerNameFromCell(cell, true, true);
                if (IsUsable(v)) return CleanValue(v);
            }
            return ReadRowPathDisplayScalar(row, new[] { new[] { "Person", "Name" }, new[] { "Player", "Name" }, new[] { "binding", "Name" } });
        }

        private static object FindNation(IReadOnlyNode row)
        {
            foreach (var cell in HexCells(row))
            {
                bool signal;
                object v = ReadNationInCell(cell, out signal);
                if (signal && IsUsable(v)) return CleanValue(v);
            }
            object rv = FindPathScalar(row, new[] { "Player", "Nation", "ThreeLetterName" }, 10, 2000)
                     ?? FindPathScalar(row, new[] { "Person", "Nation", "ThreeLetterName" }, 10, 2000)
                     ?? FindSingleLeafScalar(row, "ThreeLetterName", 9, 2000);
            if (IsUsable(rv)) return CleanValue(rv);
            return null;
        }

        private static IReadOnlyNode FindPlayerCell(IReadOnlyNode row)
        {
            IReadOnlyNode best = null;
            int bestScore = 0;
            foreach (var cell in HexCells(row))
            {
                var info = AnalyzeCell(cell);
                if (info.PlayerScore > bestScore)
                {
                    bestScore = info.PlayerScore;
                    best = cell;
                }
            }
            return bestScore > 0 ? best : null;
        }

        // ------------------------------------------------------------ shared row helpers

        private static List<IReadOnlyNode> HexCells(IReadOnlyNode row)
        {
            var cells = new List<(int order, IReadOnlyNode node)>();
            if (row == null) return new List<IReadOnlyNode>();
            var child = row.FirstChild;
            int guard = 0;
            while (child != null && guard++ < 256)
            {
                string name = "";
                try { name = child.Name ?? ""; } catch { }
                int h;
                if (!string.IsNullOrEmpty(name) && name.Length <= 4 && TryParseHex(name, out h))
                    cells.Add((h, child));
                try { child = child.NextSibling; } catch { break; }
            }
            cells.Sort((a, b) => a.order.CompareTo(b.order));
            var list = new List<IReadOnlyNode>();
            foreach (var c in cells) list.Add(c.node);
            return list;
        }

        private static IReadOnlyNode FindTeamCell(IReadOnlyNode row)
        {
            foreach (var cell in HexCells(row))
            {
                if (FindTeamNameInCell(cell) != null) return cell;
            }
            return null;
        }

        private static object FindTeamCellValue(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            object v = FindTeamNameInCell(cell);
            if (IsUsable(v)) return v;
            v = ReadCellStatValue(cell);
            return IsUsable(v) ? CleanValue(v) : null;
        }

        private static object FindTeamNameInCell(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            object v = FindPathScalar(cell, new[] { "Team", "LeagueTableName" }, 9, 1600)
                    ?? FindPathScalar(cell, new[] { "Team", "Name" }, 9, 1600)
                    ?? FindSingleLeafScalar(cell, "LeagueTableName", 8, 1600)
                    ?? FindSingleLeafScalar(cell, "TeamName", 8, 1600);
            if (IsUsable(v)) return CleanValue(v);

            var teamNode = FindDescendant(cell, "Team", 9, 1600);
            if (teamNode != null)
            {
                object tv = ReadDisplayValueFromNode(teamNode, 0);
                if (IsUsable(tv))
                {
                    string ts = Convert.ToString(tv, CultureInfo.InvariantCulture)?.Trim() ?? "";
                    if (ts.Length > 0 && ts.Length <= 80 && !ts.Contains("Reference")) return CleanValue(tv);
                }
                object dv = FindSingleLeafScalar(cell, "primarytext", 5, 500)
                         ?? FindSingleLeafScalar(cell, "DisplayValue", 6, 600);
                if (IsUsable(dv)) return CleanValue(dv);
            }
            return null;
        }

        private static object FindTeamNameInRow(IReadOnlyNode row)
        {
            if (row == null) return null;
            foreach (var cell in HexCells(row))
            {
                object cv = FindTeamNameInCell(cell);
                if (IsUsable(cv)) return cv;
            }
            object v = FindPathScalar(row, new[] { "Team", "LeagueTableName" }, 10, 2400)
                    ?? FindPathScalar(row, new[] { "Team", "Name" }, 10, 2400)
                    ?? FindSingleLeafScalar(row, "LeagueTableName", 9, 2400);
            if (IsUsable(v)) return CleanValue(v);
            var binding = BindingQuery.FindChild(row, "binding");
            if (binding != null)
            {
                var tn = BindingQuery.FindChild(binding, "Team");
                if (tn != null)
                {
                    object tv = ReadDisplayValueFromNode(tn, 0);
                    if (IsUsable(tv))
                    {
                        string ts = Convert.ToString(tv, CultureInfo.InvariantCulture)?.Trim() ?? "";
                        if (ts.Length > 0 && ts.Length <= 80 && !ts.Contains("Reference")) return CleanValue(tv);
                    }
                }
            }
            return null;
        }

        private static object FindOrdinalCell(IReadOnlyNode row)
        {
            foreach (var cell in HexCells(row))
            {
                var o = FindOrdinalInCell(cell);
                if (o != null) return o;
            }
            return null;
        }

        private static object FindOrdinalInCell(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            var b = BindingQuery.FindChild(cell, "binding");
            if (b != null)
            {
                var posNode = BindingQuery.FindChild(b, "Position");
                if (posNode != null)
                {
                    object pv = ReadDisplayValueFromNode(posNode, 0);
                    if (IsOrdinalString(pv)) return pv;
                }
                object v = ReadDisplayValueFromNode(b, 0);
                if (IsOrdinalString(v)) return v;
            }
            object d = FindDescendantScalar(cell, "DisplayValue", 6, 500);
            if (IsOrdinalString(d)) return d;
            return null;
        }

        private static bool IsOrdinalString(object v)
        {
            if (!(v is string raw)) return false;
            string s = raw.Trim().ToLowerInvariant();
            if (s.Length < 3 || s.Length > 9) return false;
            int cut = s.Length - 2;
            string suffix = s.Substring(cut);
            if (suffix != "st" && suffix != "nd" && suffix != "rd" && suffix != "th") return false;
            for (int i = 0; i < cut; i++)
                if (s[i] < '0' || s[i] > '9') return false;
            int n;
            if (!int.TryParse(s.Substring(0, cut), NumberStyles.None, CultureInfo.InvariantCulture, out n)) return false;
            if (n <= 0) return false;
            int mod100 = n % 100;
            int mod10 = n % 10;
            string expected;
            if (mod100 >= 11 && mod100 <= 13) expected = "th";
            else if (mod10 == 1) expected = "st";
            else if (mod10 == 2) expected = "nd";
            else if (mod10 == 3) expected = "rd";
            else expected = "th";
            return suffix == expected;
        }

        private static int? ParseOrdinal(object v)
        {
            if (v == null) return null;
            if (v is long l) return (int)l;
            if (v is int i0) return i0;
            if (v is double d0 && double.IsFinite(d0)) return (int)d0;
            if (v is float f0 && float.IsFinite(f0)) return (int)f0;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant() ?? "";
            if (s.Length == 0) return null;
            if (IsOrdinalString(s)) s = s.Substring(0, s.Length - 2).Trim();
            int n;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
            double dv;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out dv) && double.IsFinite(dv)) return (int)dv;
            return null;
        }

        private static object ReadCellPrimaryScalar(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            var b = BindingQuery.FindChild(cell, "binding");
            if (b != null)
            {
                object v = ReadDisplayValueFromNode(b, 0);
                if (IsUsable(v)) return v;
            }
            return FindDescendantScalar(cell, "DisplayValue", 6, 500);
        }

        private static object ReadCellStatValue(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            var b = BindingQuery.FindChild(cell, "binding");
            if (b != null)
            {
                object named = ReadNamedBindingDisplay(b, "StatValue")
                            ?? ReadNamedBindingDisplay(b, "ContextStatValue1")
                            ?? ReadNamedBindingDisplay(b, "ContextStatValue2");
                if (IsUsable(named)) return named;
                object v = ReadDisplayValueFromNode(b, 0);
                if (IsUsable(v)) return v;
            }
            return FindDescendantScalar(cell, "DisplayValue", 6, 500) ?? FindDescendantScalar(cell, "primarytext", 5, 400);
        }

        private static object ReadNamedBindingDisplay(IReadOnlyNode binding, string name)
        {
            if (binding == null || string.IsNullOrEmpty(name)) return null;
            var n = BindingQuery.FindChild(binding, name);
            if (n == null) return null;
            object v = ReadDisplayValueFromNode(n, 0);
            return IsUsable(v) ? v : null;
        }

        private static object ReadNamedBindingScalar(IReadOnlyNode binding, string name)
        {
            if (binding == null || string.IsNullOrEmpty(name)) return null;
            var n = BindingQuery.FindChild(binding, name);
            if (n == null) return null;
            object v = ReadDisplayValueFromNode(n, 0);
            return IsUsable(v) ? v : null;
        }

        private static object ReadNamedDisplayInCell(IReadOnlyNode cell, string name)
        {
            if (cell == null || string.IsNullOrEmpty(name)) return null;
            var n = FindDescendant(cell, name, 7, 600);
            if (n == null) return null;
            object v = ReadDisplayValueFromNode(n, 0);
            return IsUsable(v) ? v : null;
        }

        private static object ReadBindingOrdinal(IReadOnlyNode binding, string name)
        {
            if (binding == null || string.IsNullOrEmpty(name)) return null;
            var n = BindingQuery.FindChild(binding, name);
            if (n == null) return null;
            object v = ReadDisplayValueFromNode(n, 0);
            if (IsUsable(v)) return v;
            v = ReadScalarWithDisplay(n, 0);
            return IsUsable(v) ? v : null;
        }

        private static object ReadNodeOwnScalar(IReadOnlyNode node)
        {
            if (node == null) return null;
            object v = null;
            try { v = BindingQuery.ReadNodeValue(node); } catch { }
            return IsUsable(v) ? v : null;
        }

        /// <summary>
        /// Reads a plausible display scalar for a node, preferring DisplayValue /
        /// EstimatedValue / PropertyValue / Value children (strings preserved), then
        /// the node's own typed scalar, then a shallow non-junk child fallback.
        /// </summary>
        private static object ReadDisplayValueFromNode(IReadOnlyNode node, int depth = 0)
        {
            if (node == null || depth > 4) return null;
            string[] preferred = { "DisplayValue", "EstimatedValue", "PropertyValue", "Value", "Name", "primarytext", "LeagueTableName" };
            foreach (var p in preferred)
            {
                var c = BindingQuery.FindChild(node, p);
                if (c == null) continue;
                object cv = ReadNodeOwnScalar(c);
                if (IsUsable(cv)) return cv;
                cv = ReadDisplayValueFromNode(c, depth + 1);
                if (IsUsable(cv)) return cv;
            }
            object own = ReadNodeOwnScalar(node);
            if (IsUsable(own)) return own;
            if (depth < 2)
            {
                try
                {
                    var c = node.FirstChild;
                    int guard = 0;
                    while (c != null && guard++ < 24)
                    {
                        string cn = "";
                        try { cn = c.Name ?? ""; } catch { }
                        if (!IsJunkName(cn))
                        {
                            object cv = ReadDisplayValueFromNode(c, depth + 1);
                            if (IsUsable(cv)) return cv;
                        }
                        try { c = c.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static IReadOnlyNode FindPathNode(IReadOnlyNode root, string[] segments, int maxDepth = 10, int maxNodes = 2000)
        {
            if (root == null || segments == null || segments.Length == 0) return null;
            var queue = new Queue<(IReadOnlyNode n, int d)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (n, d) = queue.Dequeue();
                if (n == null) continue;
                string nm = "";
                try { nm = n.Name ?? ""; } catch { }
                if (string.Equals(nm, segments[0], StringComparison.OrdinalIgnoreCase))
                {
                    IReadOnlyNode cur = n;
                    bool ok = true;
                    for (int i = 1; i < segments.Length; i++)
                    {
                        cur = BindingQuery.FindChild(cur, segments[i]);
                        if (cur == null) { ok = false; break; }
                    }
                    if (ok) return cur;
                }
                if (d >= maxDepth) continue;
                try
                {
                    var c = n.FirstChild;
                    int guard = 0;
                    while (c != null && guard++ < 96)
                    {
                        queue.Enqueue((c, d + 1));
                        try { c = c.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static object FindPathScalar(IReadOnlyNode root, string[] segments, int maxDepth = 10, int maxNodes = 2000)
        {
            var node = FindPathNode(root, segments, maxDepth, maxNodes);
            if (node == null) return null;
            object v = ReadDisplayValueFromNode(node, 0);
            return IsUsable(v) ? v : null;
        }

        private static object FindSingleLeafScalar(IReadOnlyNode root, string name, int maxDepth = 9, int maxNodes = 2000)
        {
            var node = FindDescendant(root, name, maxDepth, maxNodes);
            if (node == null) return null;
            object v = ReadDisplayValueFromNode(node, 0);
            return IsUsable(v) ? v : null;
        }

        private static void CollectFlexibleCandidates(IReadOnlyNode node, List<object> values, int depth)
        {
            if (node == null || depth > 3) return;
            string[] preferred = { "DisplayValue", "EstimatedValue", "PropertyValue", "Value" };
            foreach (var p in preferred)
            {
                var c = BindingQuery.FindChild(node, p);
                if (c == null) continue;
                object cv = ReadNodeOwnScalar(c);
                if (IsUsable(cv)) values.Add(cv);
                else CollectFlexibleCandidates(c, values, depth + 1);
            }
            object own = ReadNodeOwnScalar(node);
            if (IsUsable(own)) values.Add(own);
            if (values.Count == 0 && depth < 2)
            {
                try
                {
                    var c = node.FirstChild;
                    int guard = 0;
                    while (c != null && guard++ < 24)
                    {
                        string cn = "";
                        try { cn = c.Name ?? ""; } catch { }
                        if (!IsJunkName(cn))
                        {
                            CollectFlexibleCandidates(c, values, depth + 1);
                            if (values.Count > 0) break;
                        }
                        try { c = c.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
        }

        private static object FindFlexibleNumber(IReadOnlyNode root, string[] names)
        {
            if (root == null || names == null) return null;
            foreach (var name in names)
            {
                var node = FindDescendant(root, name, 10, 2400);
                if (node == null) continue;
                var vals = new List<object>(8);
                CollectFlexibleCandidates(node, vals, 0);
                foreach (var v in vals)
                {
                    object n = AsNumber(v);
                    if (n != null) return n;
                }
            }
            return null;
        }

        private static object ReadCellFlexibleNumber(IReadOnlyNode cell)
        {
            if (cell == null) return null;
            string[] named = { "XGGoals", "Xggoals", "ExpectedGoals", "XGGoalsAgainst", "XggoalsAgainst", "ExpectedGoalsAgainst", "XGPoints", "XgPoints", "xG", "xGA", "xGP" };
            object namedValue = FindFlexibleNumber(cell, named);
            if (namedValue != null) return namedValue;

            string[] leaves = { "EstimatedValue", "DisplayValue", "PropertyValue", "Value" };
            foreach (var leaf in leaves)
            {
                var node = FindDescendant(cell, leaf, 8, 800);
                if (node == null) continue;
                var vals = new List<object>(4);
                CollectFlexibleCandidates(node, vals, 0);
                foreach (var v in vals)
                {
                    object n = AsNumber(v);
                    if (n != null) return n;
                }
            }
            var binding = BindingQuery.FindChild(cell, "binding");
            if (binding != null)
            {
                object own = ReadNodeOwnScalar(binding);
                object n = AsNumber(own);
                if (n != null) return n;
            }
            return null;
        }

        private static int? FindFlexibleInt(IReadOnlyNode root, string[] names)
        {
            if (root == null || names == null) return null;
            foreach (var name in names)
            {
                var node = FindDescendant(root, name, 10, 2400);
                if (node == null) continue;
                var vals = new List<object>(8);
                CollectFlexibleCandidates(node, vals, 0);
                foreach (var v in vals)
                {
                    int? n = AsInt(v);
                    if (n.HasValue) return n;
                }
            }
            return null;
        }

        private static bool IsLikelyPersonName(object v)
        {
            if (!IsUsable(v)) return false;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "";
            if (s.Length == 0 || s.Length > 80) return false;
            if (IsOrdinalString(s)) return false;
            if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (s.IndexOf("PlayerReportBinding", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            string plain = s.Replace(",", "").Replace("%", "").Trim();
            long l; if (long.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) return false;
            double d; if (double.TryParse(plain, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return false;
            return true;
        }

        private static string NormalizeUid(object v)
        {
            if (!IsUsable(v)) return null;
            if (v is long l) return l.ToString(CultureInfo.InvariantCulture);
            if (v is int i) return i.ToString(CultureInfo.InvariantCulture);
            if (v is double d && double.IsFinite(d) && Math.Abs(d - Math.Round(d)) < 1e-6)
                return ((long)Math.Round(d)).ToString(CultureInfo.InvariantCulture);
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "";
            if (s.Length == 0 || s.Length > 64) return null;
            if (s.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            return s;
        }

        private static string ReadPlayerUidFromCell(IReadOnlyNode cell, bool hasSignal)
        {
            if (cell == null) return null;
            object v = FindPathScalar(cell, new[] { "Person", "UniqueId" }, 9, 1800)
                    ?? FindPathScalar(cell, new[] { "Player", "UniqueId" }, 9, 1800)
                    ?? FindPathScalar(cell, new[] { "binding", "Person", "UniqueId" }, 9, 1800)
                    ?? FindPathScalar(cell, new[] { "binding", "Player", "UniqueId" }, 9, 1800);
            if (!IsUsable(v) && hasSignal)
                v = FindSingleLeafScalar(cell, "UniqueId", 8, 1500);
            return NormalizeUid(v);
        }

        private static object ReadPlayerNameFromCell(IReadOnlyNode cell, bool allowGenericName, bool hasSignal)
        {
            if (cell == null) return null;
            string[][] paths =
            {
                new[] { "Person", "Name" }, new[] { "Person", "FullName" }, new[] { "Person", "DisplayName" },
                new[] { "Player", "Name" }, new[] { "Player", "FullName" }, new[] { "Player", "DisplayName" },
                new[] { "PlayerReportBinding", "Name" },
                new[] { "binding", "Name" }, new[] { "binding", "primarytext" }
            };
            foreach (var path in paths)
            {
                object v = FindPathScalar(cell, path, 8, 1600);
                if (IsLikelyPersonName(v)) return v;
            }
            if (allowGenericName)
            {
                object g = FindSingleLeafScalar(cell, "primarytext", 5, 500);
                if (IsLikelyPersonName(g)) return g;
                g = FindSingleLeafScalar(cell, "Name", 5, 500);
                if (IsLikelyPersonName(g)) return g;
                g = FindSingleLeafScalar(cell, "DisplayValue", 5, 500);
                if (IsLikelyPersonName(g)) return g;
            }
            return null;
        }

        private static object ReadRowPathDisplayScalar(IReadOnlyNode row, string[][] paths)
        {
            if (row == null || paths == null) return null;
            foreach (var path in paths)
            {
                object v = FindPathScalar(row, path, 9, 2000);
                if (IsUsable(v)) return CleanValue(v);
            }
            return null;
        }

        private static string ReadRowPlayerUid(IReadOnlyNode row, IReadOnlyNode teamCell)
        {
            if (row == null) return null;
            object v = null;
            var binding = BindingQuery.FindChild(row, "binding");
            if (binding != null)
            {
                v = FindPathScalar(binding, new[] { "Person", "UniqueId" }, 8, 1600)
                 ?? FindPathScalar(binding, new[] { "Player", "UniqueId" }, 8, 1600)
                 ?? FindSingleLeafScalar(binding, "UniqueId", 6, 1200);
            }
            if (!IsUsable(v))
            {
                foreach (var cell in HexCells(row))
                {
                    if (teamCell != null && BindingQuery.SameNode(cell, teamCell)) continue;
                    string uid = ReadPlayerUidFromCell(cell, false);
                    if (!string.IsNullOrEmpty(uid)) return uid;
                }
            }
            if (!IsUsable(v))
                v = FindPathScalar(row, new[] { "Person", "UniqueId" }, 10, 2200)
                 ?? FindPathScalar(row, new[] { "Player", "UniqueId" }, 10, 2200);
            return NormalizeUid(v);
        }

        private static object ReadNationInCell(IReadOnlyNode cell, out bool hasSignal)
        {
            hasSignal = false;
            if (cell == null) return null;
            bool hasNationNode = FindDescendant(cell, "Nation", 8, 1400) != null;
            bool hasThree = FindDescendant(cell, "ThreeLetterName", 8, 1400) != null;
            if (!hasNationNode && !hasThree) return null;
            hasSignal = true;
            object v = FindPathScalar(cell, new[] { "Nation", "ThreeLetterName" }, 8, 1400)
                    ?? FindPathScalar(cell, new[] { "Player", "Nation", "ThreeLetterName" }, 8, 1400)
                    ?? FindPathScalar(cell, new[] { "Person", "Nation", "ThreeLetterName" }, 8, 1400)
                    ?? FindPathScalar(cell, new[] { "Nation", "Name" }, 8, 1400)
                    ?? FindSingleLeafScalar(cell, "ThreeLetterName", 8, 1400);
            if (!IsUsable(v))
            {
                var nationNode = FindDescendant(cell, "Nation", 8, 1400);
                if (nationNode != null) v = ReadDisplayValueFromNode(nationNode, 0);
            }
            if (!IsUsable(v))
            {
                var b = BindingQuery.FindChild(cell, "binding");
                bool otherColumn = FindTeamNameInCell(cell) != null || ReadNamedBindingDisplay(b, "StatValue") != null;
                if (!otherColumn)
                    v = FindSingleLeafScalar(cell, "primarytext", 5, 400) ?? FindSingleLeafScalar(cell, "DisplayValue", 6, 500);
            }
            return NormalizeNation(v);
        }

        private static object NormalizeNation(object v)
        {
            if (!IsUsable(v)) return null;
            string s = CleanText(Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? "");
            if (s.Length == 0 || s.Length > 40) return null;
            if (IsOrdinalString(s)) return null;
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return null;
            string plain = s.Replace(",", "").Replace("%", "").Trim();
            long l; if (long.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) return null;
            double d; if (double.TryParse(plain, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return null;
            return s;
        }

        private static object NormalizeDisplayNumber(object v)
        {
            if (v == null) return null;
            if (v is long || v is int || v is double || v is float || v is decimal || v is bool) return v;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            bool isPercent = s.EndsWith("%", StringComparison.Ordinal);
            string plain = s.Replace(",", "").Replace("%", "").Trim();
            long l;
            if (long.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                return isPercent ? (object)s : l;
            double d;
            if (double.TryParse(plain, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d))
                return isPercent ? (object)s : (object)d;
            return s;
        }

        private static int? AsInt(object v)
        {
            if (v == null) return null;
            if (v is long l) return (int)l;
            if (v is int i) return i;
            if (v is double d && double.IsFinite(d)) return (int)d;
            if (v is float f && float.IsFinite(f)) return (int)f;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            int? ord = ParseOrdinal(s);
            if (ord.HasValue) return ord;
            int n;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
            double dv;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out dv) && double.IsFinite(dv)) return (int)dv;
            return null;
        }

        private static object AsNumber(object v)
        {
            if (v == null) return null;
            if (v is long || v is int || v is double || v is float || v is decimal) return v;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            string plain = s.Replace(",", "").Replace("%", "").Trim();
            long l;
            if (long.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) return l;
            double d;
            if (double.TryParse(plain, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && double.IsFinite(d)) return d;
            return null;
        }

        // ------------------------------------------------------------ binding tree readers

        private static IReadOnlyNode FindDescendant(IReadOnlyNode root, string name, int maxDepth = 6, int maxNodes = 300)
        {
            if (root == null || string.IsNullOrEmpty(name)) return null;
            if (name.IndexOf('.') >= 0)
            {
                var segments = name.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) return null;
                return FindPathNode(root, segments, maxDepth, maxNodes);
            }
            var queue = new Queue<(IReadOnlyNode n, int d)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (n, d) = queue.Dequeue();
                if (n == null) continue;
                string nm = "";
                try { nm = n.Name ?? ""; } catch { }
                if (string.Equals(nm, name, StringComparison.OrdinalIgnoreCase)) return n;
                if (d >= maxDepth) continue;
                try
                {
                    var c = n.FirstChild;
                    int guard = 0;
                    while (c != null && guard++ < 96)
                    {
                        queue.Enqueue((c, d + 1));
                        try { c = c.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static object FindDescendantScalar(IReadOnlyNode root, string name, int maxDepth = 6, int maxNodes = 300)
        {
            var node = FindDescendant(root, name, maxDepth, maxNodes);
            if (node == null) return null;
            object v = ReadScalarWithDisplay(node, 0);
            return IsUsable(v) ? v : null;
        }

        private static object FindFirstScalar(IReadOnlyNode root, string[] names)
        {
            foreach (var name in names)
            {
                object v = FindDescendantScalar(root, name, 8, 500);
                if (IsUsable(v)) return v;
            }
            return null;
        }

        private static object ReadBindingScalar(IReadOnlyNode binding, string name)
        {
            if (binding == null || string.IsNullOrEmpty(name)) return null;
            var node = BindingQuery.FindChild(binding, name);
            if (node == null) return null;
            object v = ReadScalarWithDisplay(node, 0);
            return IsUsable(v) ? v : null;
        }

        private static object ReadScalarWithDisplay(IReadOnlyNode node, int depth)
        {
            if (node == null || depth > 4) return null;
            object v = null;
            try { v = BindingQuery.ReadNodeValue(node); } catch { }
            if (IsUsable(v)) return v;
            string[] preferred = { "DisplayValue", "EstimatedValue", "PropertyValue", "Value", "Name", "primarytext", "LeagueTableName" };
            foreach (var p in preferred)
            {
                var c = BindingQuery.FindChild(node, p);
                if (c == null) continue;
                object cv = ReadScalarWithDisplay(c, depth + 1);
                if (IsUsable(cv)) return cv;
            }
            if (depth < 2)
            {
                try
                {
                    var c = node.FirstChild;
                    int guard = 0;
                    while (c != null && guard++ < 24)
                    {
                        string cn = "";
                        try { cn = c.Name ?? ""; } catch { }
                        if (!IsJunkName(cn))
                        {
                            object cv = ReadScalarWithDisplay(c, depth + 1);
                            if (IsUsable(cv)) return cv;
                        }
                        try { c = c.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static bool IsJunkName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string n = name.ToLowerInvariant();
            if (n.EndsWith("sortorder", StringComparison.Ordinal) || n.EndsWith("color", StringComparison.Ordinal)) return true;
            return n == "arrowstate" || n == "index" || n == "is-first-element" || n == "is-last-element" ||
                   n == "isclub" || n == "usesmallname" || n == "isrecommended" || n == "hasrequireddata" ||
                   n == "hasntcontainer" || n == "tertiarycolor" || n == "secondarycolor" || n == "primarycolor" ||
                   n == "objectlookupdata" || n == "isclickable" || n == "isextinct" || n == "isextinctandhasnewclub" ||
                   n == "isdisabled" || n == "enabled" || n == "rowindex" || n == "is-recommended";
        }

        private static bool IsUsable(object v)
        {
            if (v == null) return false;
            if (v is string s)
            {
                string t = s.Trim();
                if (t.Length == 0) return false;
                if (t.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;
                if (t.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("FM.UI.", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("System.Collections", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("RGBA(", StringComparison.OrdinalIgnoreCase) ||
                    t.IndexOf("DynamicReference", StringComparison.Ordinal) >= 0 ||
                    t.IndexOf("NullReference", StringComparison.Ordinal) >= 0 ||
                    t.IndexOf("Reference", StringComparison.Ordinal) >= 0 && t.StartsWith("FM.", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (t.Length > 2 && t[0] == '[' && t[t.Length - 1] == ']' && t.IndexOf(' ') < 0) return false;
            }
            return true;
        }

        // ------------------------------------------------------------ metric + headers

        private void PrepareSectionMetadata(ListCandidate list, IReadOnlyNode listNode, string tableName)
        {
            var sw = Stopwatch.StartNew();
            string statH, ctx1, ctx2;
            ReadBindingHeaderNodes(listNode, out statH, out ctx1, out ctx2);
            _bindingStatHeader = statH;
            _bindingContextHeader1 = ctx1;
            _bindingContextHeader2 = ctx2;

            List<Dictionary<string, object>> layout;
            string headerSource;
            var visible = TryReadHeaderLabels(list, out layout, out headerSource);
            if (visible.Count == 0 && (tableName == "team_stats" || tableName == "player_stats"))
            {
                var bindingOnly = new List<string>();
                if (statH.Length > 0) bindingOnly.Add(statH);
                if (ctx1.Length > 0) bindingOnly.Add(ctx1);
                if (ctx2.Length > 0) bindingOnly.Add(ctx2);
                if (bindingOnly.Count > 0)
                {
                    visible = bindingOnly;
                    headerSource = "binding-headers";
                    layout = new List<Dictionary<string, object>>();
                }
            }
            _headerLabels = visible ?? new List<string>();
            _lastHeaderLayout = layout ?? new List<Dictionary<string, object>>();
            _lastHeaderSource = headerSource ?? "unavailable";

            _metricLabel = "";
            _metricId = "";
            _metricSource = "unavailable";
            if (tableName == "team_stats" || tableName == "player_stats")
                ReadMetric(list, listNode, list.PanelId);

            sw.Stop();
            _lastLabelScanMs = sw.ElapsedMilliseconds;
            _perfLabelScanMs += _lastLabelScanMs;
            _perfLabelScanCount++;
        }

        private void ReadMetric(ListCandidate list, IReadOnlyNode listNode, string panelId)
        {
            string metricId, metricLabel, metricSource;
            TryReadMetricIdentityExtended(list, listNode, out metricId, out metricLabel, out metricSource);
            metricLabel = CleanText(metricLabel);
            if (!IsUsableMetricLabel(metricLabel)) metricLabel = "";
            VisualElement panelRoot = null;
            try { panelRoot = list.ListElement?.panel?.visualTree; } catch { }

            string uiLabel = null, uiSource = null;
            if (string.IsNullOrWhiteSpace(metricLabel))
            {
                if (TryReadMetricTitleFromSnapshot(list.PanelId, panelRoot, list.ListElement, out uiLabel, out uiSource))
                {
                    uiLabel = CleanText(uiLabel);
                    if (!IsUsableMetricLabel(uiLabel)) uiLabel = null;
                }
            }
            // The nearest text above a list can be a column header on some cards;
            // reject header-like labels and rescan for the actual selected-metric title.
            if (uiLabel != null && LooksLikeColumnHeader(uiLabel))
                uiLabel = null;
            if (uiLabel == null && string.IsNullOrWhiteSpace(metricLabel))
            {
                if (TryReadPanelTitleExcludingHeaders(list.PanelId, panelRoot, list.ListElement, out uiLabel, out uiSource))
                {
                    uiLabel = CleanText(uiLabel);
                    if (!IsUsableMetricLabel(uiLabel)) uiLabel = null;
                }
            }
            if (string.IsNullOrWhiteSpace(metricLabel) && !string.IsNullOrWhiteSpace(uiLabel))
            {
                metricLabel = uiLabel;
                metricSource = uiSource;
            }
            _metricLabel = metricLabel ?? "";
            _metricId = metricId ?? "";
            _metricSource = string.IsNullOrEmpty(metricSource) ? "unavailable" : metricSource;
            if (string.IsNullOrEmpty(_metricId) && !string.IsNullOrEmpty(_metricLabel))
                _metricId = HeaderToMetricNameExtended(_metricLabel);
            if (string.IsNullOrEmpty(_metricLabel))
                AddPartialReason("competition metric label unavailable from panel title or binding context");
        }

        private static bool IsUsableMetricLabel(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            if (s.Length > 80) return false;
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (s.StartsWith("binding", StringComparison.OrdinalIgnoreCase)) return false;
            if (s.Equals("StatValue", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ContextStatValue1", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("ContextStatValue2", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Expand", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("Collapse", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool LooksLikeColumnHeader(string s)
        {
            string k = (s ?? "").Trim().ToLowerInvariant();
            if (k.Length == 0) return false;
            switch (k)
            {
                case "pos": case "pos.": case "position": case "rank": case "#":
                case "team": case "player": case "nation": case "value":
                case "av r": case "av r.": case "pom": case "pom.": case "apps":
                case "pass c": case "pas %": case "pass %": case "league pos":
                case "goals": case "assists": case "minutes": case "mins":
                    return true;
            }
            return false;
        }

        private bool TryReadPanelTitleExcludingHeaders(string panelId, VisualElement panelRoot, VisualElement listElement, out string label, out string source)
        {
            label = null;
            source = null;
            if (panelRoot == null || listElement == null) return false;
            try
            {
                var snapshot = GetPanelSnapshot(panelId, panelRoot);
                if (snapshot == null || snapshot.Texts.Count == 0) return false;
                Rect lr = listElement.worldBound;
                if (!Finite(lr.x) || !Finite(lr.y) || !Finite(lr.width) || lr.width < 30f) return false;
                var candidates = new List<(float y, float x, string text)>();
                foreach (var item in snapshot.Texts)
                {
                    string t = item.Text;
                    if (t.Length == 0) continue;
                    if (t.Length > 80 || LooksLikeColumnHeader(t) || !IsUsableMetricLabel(t)) continue;
                    bool headerText = false;
                    foreach (var h in _headerLabels ?? new List<string>())
                    {
                        if (string.Equals(CleanText(h), t, StringComparison.OrdinalIgnoreCase)) { headerText = true; break; }
                    }
                    if (headerText) continue;
                    var r = item.Rect;
                    if (!Finite(r.x) || !Finite(r.y) || !Finite(r.width) || !Finite(r.height)) continue;
                    if (r.y > lr.y - 180f && r.y < lr.y - 2f &&
                        r.x >= lr.x - 40f && r.x <= lr.x + Math.Max(360f, lr.width * 0.85f) &&
                        r.width > 4f && r.height > 4f)
                    {
                        bool numeric = true;
                        foreach (char ch in t) { if (!char.IsDigit(ch) && ch != '%' && ch != '.' && ch != ',' && ch != ' ') { numeric = false; break; } }
                        if (!numeric) candidates.Add((r.y, r.x, t));
                    }
                }
                if (candidates.Count == 0) return false;
                candidates.Sort((a, b) =>
                {
                    int yc = b.y.CompareTo(a.y);
                    return yc != 0 ? yc : a.x.CompareTo(b.x);
                });
                label = candidates[0].text;
                source = "panel-title";
                return true;
            }
            catch { return false; }
        }

        private void ReadBindingHeaderNodes(IReadOnlyNode listNode, out string statHeader, out string context1, out string context2)
        {
            statHeader = "";
            context1 = "";
            context2 = "";
            if (listNode == null) return;
            IReadOnlyNode current = listNode;
            for (int level = 0; level < 3 && current != null; level++)
            {
                CollectHeaderNodesFromBase(current, ref statHeader, ref context1, ref context2);
                if (!string.IsNullOrEmpty(statHeader) && !string.IsNullOrEmpty(context1) && !string.IsNullOrEmpty(context2))
                    break;
                try { current = current.Parent; } catch { current = null; }
            }
        }

        private static void CollectHeaderNodesFromBase(IReadOnlyNode baseNode, ref string statHeader, ref string context1, ref string context2)
        {
            if (baseNode == null) return;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((baseNode, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 1200)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                string nm = SafeNodeName(node);
                if (string.IsNullOrEmpty(statHeader) && nm.Equals("StatValueHeader", StringComparison.OrdinalIgnoreCase))
                    statHeader = ReadHeaderNodeValueFromNode(node);
                else if (string.IsNullOrEmpty(context1) && nm.Equals("ContextStatValueHeader1", StringComparison.OrdinalIgnoreCase))
                    context1 = ReadHeaderNodeValueFromNode(node);
                else if (string.IsNullOrEmpty(context2) && nm.Equals("ContextStatValueHeader2", StringComparison.OrdinalIgnoreCase))
                    context2 = ReadHeaderNodeValueFromNode(node);
                if (!string.IsNullOrEmpty(statHeader) && !string.IsNullOrEmpty(context1) && !string.IsNullOrEmpty(context2))
                    return;
                if (depth >= 4) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 96)
                    {
                        string cn = SafeNodeName(child);
                        if (!cn.Equals("Items", StringComparison.OrdinalIgnoreCase) &&
                            !cn.Equals("items1", StringComparison.OrdinalIgnoreCase))
                            queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
        }

        private static string ReadHeaderNodeValueFromNode(IReadOnlyNode node)
        {
            if (node == null) return "";
            object v = ReadDisplayValueFromNode(node, 0);
            if (!IsUsable(v)) v = ReadNodeOwnScalar(node);
            if (!IsUsable(v)) return "";
            string s = CleanText(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
            if (s.Length == 0 || s.Length > 40) return "";
            if (s.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return "";
            return s;
        }

        private List<string> BuildHeaderLabelsFromBindingFields()
        {
            var labels = new List<string>();
            if (!string.IsNullOrEmpty(_bindingStatHeader)) labels.Add(_bindingStatHeader);
            if (!string.IsNullOrEmpty(_bindingContextHeader1)) labels.Add(_bindingContextHeader1);
            if (!string.IsNullOrEmpty(_bindingContextHeader2)) labels.Add(_bindingContextHeader2);
            return labels;
        }

        private List<string> TryReadHeaderLabels(ListCandidate list, out List<Dictionary<string, object>> layout, out string source)
        {
            layout = new List<Dictionary<string, object>>();
            source = "unavailable";
            if (list == null) return new List<string>();
            try
            {
                var direct = ReadHeaderCellsDirect(list.ListElement);
                var chosen = CleanHeaderCandidates(direct);
                if (chosen.Count > 0)
                {
                    source = "ui-list-headers";
                    return BuildLabelsFromHeaderCandidates(chosen, out layout);
                }
                var spatial = ReadHeaderLabelsFromSnapshotSpatial(list, out layout);
                if (spatial.Count > 0)
                {
                    source = "ui-visible";
                    return spatial;
                }
            }
            catch { }
            return new List<string>();
        }

        private List<HeaderCellCandidate> ReadHeaderCellsDirect(VisualElement listEl)
        {
            var cells = new List<HeaderCellCandidate>();
            if (listEl == null) return cells;
            var stack = new Stack<VisualElement>();
            stack.Push(listEl);
            int visited = 0;
            while (stack.Count > 0 && visited++ < 16000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    if (IsTooltipElement(el)) continue;
                    if (IsHeaderCellElement(el))
                    {
                        string text = ReadVisibleHeaderCellText(el);
                        if (!string.IsNullOrEmpty(text) && IsPlausibleHeaderLabel(text))
                        {
                            var r = el.worldBound;
                            float x = Finite(r.x) ? r.x : 0f;
                            float y = Finite(r.y) ? r.y : 0f;
                            float w = Finite(r.width) && r.width > 0f ? r.width : 1f;
                            float h = Finite(r.height) && r.height > 0f ? r.height : 1f;
                            cells.Add(new HeaderCellCandidate
                            {
                                Text = text, X = x, Y = y, Width = w, Height = h, CenterX = x + w * 0.5f
                            });
                        }
                    }
                    int count = el.childCount;
                    for (int i = count - 1; i >= 0; i--)
                    {
                        VisualElement child = null;
                        try { child = el.ElementAt(i); } catch { }
                        if (child != null) stack.Push(child);
                    }
                }
                catch { }
            }
            cells.Sort((a, b) => a.X.CompareTo(b.X));
            return cells;
        }

        private static bool IsHeaderCellElement(VisualElement el)
        {
            if (el == null) return false;
            string name = SafeElementName(el);
            if (name.IndexOf("streamed-table__header", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (SafeClassListContains(el, "streamed-table__header")) return true;
            return false;
        }

        private static bool IsTooltipElement(VisualElement el)
        {
            if (el == null) return false;
            string name = SafeElementName(el);
            if (name.IndexOf("sitooltip", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (SafeClassListContains(el, "sitooltip")) return true;
            return false;
        }

        private static string SafeElementName(VisualElement el)
        {
            if (el == null) return "";
            try { return el.name ?? ""; } catch { return ""; }
        }

        private static bool SafeClassListContains(VisualElement el, string cls)
        {
            if (el == null || string.IsNullOrEmpty(cls)) return false;
            try { return el.ClassListContains(cls); } catch { return false; }
        }

        private static string ReadVisibleHeaderCellText(VisualElement cell)
        {
            if (cell == null) return "";
            string best = "";
            int bestPriority = -1;
            var stack = new Stack<(VisualElement el, int depth, bool inButton)>();
            stack.Push((cell, 0, false));
            int guard = 0;
            while (stack.Count > 0 && guard++ < 180)
            {
                var (el, depth, inButton) = stack.Pop();
                if (el == null) continue;
                try
                {
                    if (IsTooltipElement(el)) continue;
                    if (!IsAncestorChainVisible(el)) continue;
                    bool nowInButton = inButton || SafeClassListContains(el, "header-button") ||
                        SafeElementName(el).IndexOf("header-button", StringComparison.OrdinalIgnoreCase) >= 0;
                    var te = el.TryCast<TextElement>();
                    if (te != null)
                    {
                        string raw = "";
                        try { raw = te.text ?? ""; } catch { raw = ""; }
                        string cleaned = CleanText(BindingQuery.CleanString(raw));
                        if (cleaned.Length > 0 && cleaned.Length <= 28)
                        {
                            var r = el.worldBound;
                            if (Finite(r.x) && Finite(r.y) && r.width > 0.5f && r.height > 0.5f)
                            {
                                int priority = nowInButton ? 2 : 1;
                                if (priority > bestPriority)
                                {
                                    best = cleaned;
                                    bestPriority = priority;
                                }
                            }
                        }
                    }
                    if (depth >= 5) continue;
                    int count = el.childCount;
                    for (int i = count - 1; i >= 0; i--)
                    {
                        VisualElement child = null;
                        try { child = el.ElementAt(i); } catch { }
                        if (child != null) stack.Push((child, depth + 1, nowInButton));
                    }
                }
                catch { }
            }
            return best;
        }

        private static List<HeaderCellCandidate> CleanHeaderCandidates(List<HeaderCellCandidate> raw)
        {
            var result = new List<HeaderCellCandidate>();
            if (raw == null) return result;
            raw.Sort((a, b) => a.X.CompareTo(b.X));
            foreach (var c in raw)
            {
                if (c == null) continue;
                string text = CleanText(c.Text);
                if (!IsPlausibleHeaderLabel(text)) continue;
                c.Text = text;
                bool duplicate = false;
                string norm = NormalizeHeaderKey(text);
                foreach (var p in result)
                {
                    string pnorm = NormalizeHeaderKey(p.Text);
                    if (norm == pnorm)
                    {
                        duplicate = true;
                        break;
                    }
                    if (string.Equals(norm, pnorm, StringComparison.OrdinalIgnoreCase))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate) result.Add(c);
            }
            return result;
        }

        private static List<string> BuildLabelsFromHeaderCandidates(List<HeaderCellCandidate> chosen, out List<Dictionary<string, object>> layout)
        {
            layout = new List<Dictionary<string, object>>();
            var labels = new List<string>();
            if (chosen == null) return labels;
            chosen.Sort((a, b) => a.X.CompareTo(b.X));
            var kept = new List<HeaderCellCandidate>();
            foreach (var c in chosen)
            {
                if (c == null) continue;
                string text = CleanText(c.Text);
                if (text.Length == 0) continue;
                string norm = NormalizeHeaderKey(text);
                bool duplicate = false;
                foreach (var p in kept)
                {
                    if (NormalizeHeaderKey(p.Text) == norm)
                    {
                        duplicate = true;
                        break;
                    }
                    float overlap = Math.Min(p.X + p.Width, c.X + c.Width) - Math.Max(p.X, c.X);
                    if (overlap > 0.5f * Math.Min(p.Width, c.Width) && Math.Abs(p.CenterX - c.CenterX) < 12f)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate) continue;
                kept.Add(c);
                labels.Add(text);
                layout.Add(new Dictionary<string, object>
                {
                    ["label"] = text,
                    ["x"] = Math.Round((double)c.X, 1),
                    ["y"] = Math.Round((double)c.Y, 1),
                    ["width"] = Math.Round((double)c.Width, 1)
                });
            }
            return labels;
        }

        private List<string> ReadHeaderLabelsFromSnapshotSpatial(ListCandidate list, out List<Dictionary<string, object>> layout)
        {
            layout = new List<Dictionary<string, object>>();
            var labels = new List<string>();
            if (list?.ListElement == null) return labels;
            VisualElement listEl = list.ListElement;
            Rect lr;
            try { lr = listEl.worldBound; } catch { return labels; }
            if (!Finite(lr.x) || !Finite(lr.y) || !Finite(lr.width) || lr.width < 30f) return labels;
            VisualElement panelRoot = null;
            try { panelRoot = listEl.panel?.visualTree; } catch { }
            var snapshot = GetPanelSnapshot(list.PanelId, panelRoot);
            if (snapshot == null || snapshot.Texts.Count == 0) return labels;
            var found = new List<HeaderCellCandidate>();
            foreach (var item in snapshot.Texts)
            {
                string t = item.Text;
                if (string.IsNullOrEmpty(t) || t.Length > 28) continue;
                if (!IsPlausibleHeaderLabel(t)) continue;
                var r = item.Rect;
                if (!Finite(r.x) || !Finite(r.y) || r.width <= 0f || r.height <= 0f) continue;
                if (r.y < lr.y - 96f || r.y > lr.y + 4f) continue;
                if (r.x < lr.x - 28f || r.x > lr.x + lr.width + 28f) continue;
                found.Add(new HeaderCellCandidate
                {
                    Text = t, X = r.x, Y = r.y, Width = r.width, Height = r.height, CenterX = r.x + r.width * 0.5f
                });
            }
            if (found.Count == 0) return labels;
            found.Sort((a, b) =>
            {
                int yc = a.Y.CompareTo(b.Y);
                return yc != 0 ? yc : a.X.CompareTo(b.X);
            });
            var groups = new List<List<HeaderCellCandidate>>();
            foreach (var f in found)
            {
                List<HeaderCellCandidate> group = null;
                foreach (var g in groups)
                {
                    if (Math.Abs(f.Y - g[0].Y) <= 5f) { group = g; break; }
                }
                if (group == null)
                {
                    group = new List<HeaderCellCandidate>();
                    groups.Add(group);
                }
                group.Add(f);
            }
            List<HeaderCellCandidate> best = null;
            double bestScore = double.MinValue;
            foreach (var g in groups)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var c in g) seen.Add(NormalizeHeaderKey(c.Text));
                int distinct = seen.Count;
                if (distinct < 1) continue;
                float avgY = 0f;
                foreach (var c in g) avgY += c.Y;
                avgY /= g.Count;
                float distance = Math.Abs(lr.y - avgY);
                if (distance > 110f) continue;
                double score = distinct * 100.0 - distance;
                if (score > bestScore) { bestScore = score; best = g; }
            }
            if (best == null) return labels;
            return BuildLabelsFromHeaderCandidates(CleanHeaderCandidates(best), out layout);
        }

        private static bool IsPlausibleHeaderLabel(string raw)
        {
            string t = CleanText(raw);
            if (t.Length == 0 || t.Length > 28) return false;
            if (t.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (t.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) || t.StartsWith("FM.", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("binding", StringComparison.OrdinalIgnoreCase)) return false;
            string low = t.ToLowerInvariant();
            switch (low)
            {
                case "expand": case "collapse": case "export competition": case "search": case "continue":
                case "overview": case "stages": case "fixtures": case "news": case "stats": case "ins and outs":
                case "about": case "teams": case "general": case "all": case "more": case "close": case "back":
                case "statvalue": case "contextstatvalue1": case "contextstatvalue2":
                    return false;
            }
            bool hasLetter = false;
            foreach (char ch in t) if (char.IsLetter(ch)) { hasLetter = true; break; }
            if (!hasLetter && t != "#") return false;
            if (IsOrdinalString(t)) return false;
            string stripped = t.Replace("%", "").Replace("+", "").Replace("-", "").Replace(",", "").Replace(".", "").Trim();
            bool allDigits = stripped.Length > 0;
            foreach (char ch in stripped)
                if (ch < '0' || ch > '9') { allDigits = false; break; }
            if (allDigits) return false;
            return true;
        }

        private static bool IsCaptureVisible(VisualElement el)
        {
            return IsAncestorChainVisible(el, 6);
        }

        private static bool IsElementVisibleSelf(VisualElement el)
        {
            if (el == null) return false;
            try { if (!el.visible) return false; } catch { }
            try
            {
                var rs = el.resolvedStyle;
                if (rs.display == DisplayStyle.None) return false;
                if (rs.visibility == Visibility.Hidden) return false;
                if (rs.opacity <= 0.001f) return false;
            }
            catch { }
            return true;
        }

        private static bool IsAncestorChainVisible(VisualElement el, int maxUp = 6)
        {
            if (el == null) return false;
            VisualElement cur = el;
            for (int i = 0; i < maxUp && cur != null; i++)
            {
                if (!IsElementVisibleSelf(cur)) return false;
                try { cur = cur.parent; } catch { cur = null; }
            }
            return true;
        }

        private PanelUiSnapshot GetPanelSnapshot(string panelId, VisualElement rootHint)
        {
            VisualElement root = null;
            foreach (var p in _openPanels)
            {
                if (p == null) continue;
                if (!string.IsNullOrEmpty(panelId) && string.Equals(p.PanelId, panelId, StringComparison.OrdinalIgnoreCase))
                {
                    root = p.Root;
                    break;
                }
            }
            if (root == null) root = rootHint;
            if (root == null) return null;
            string key = !string.IsNullOrEmpty(panelId) ? panelId : ("root:" + SafeElementName(root) + ":" + root.GetHashCode().ToString(CultureInfo.InvariantCulture));
            if (_panelUiCache.TryGetValue(key, out var snap) && snap != null) return snap;
            snap = BuildPanelSnapshot(key, root);
            _panelUiCache[key] = snap;
            return snap;
        }

        private PanelUiSnapshot BuildPanelSnapshot(string panelId, VisualElement root)
        {
            var snap = new PanelUiSnapshot { PanelId = panelId ?? "", Root = root };
            if (root == null) return snap;
            var stack = new Stack<(VisualElement el, int depth, string p1, string p2)>();
            stack.Push((root, 0, "", ""));
            int guard = 0;
            while (stack.Count > 0 && guard++ < 16000)
            {
                var (el, depth, p1, p2) = stack.Pop();
                if (el == null) continue;
                try
                {
                    string name = SafeElementName(el);
                    string lowName = name.ToLowerInvariant();
                    if (lowName.Contains("nation") || lowName.Contains("country") || lowName.Contains("continent") ||
                        lowName.Contains("subtitle") || lowName.Contains("subheading"))
                    {
                        if (IsCaptureVisible(el))
                            snap.GeoContainers.Add(new UiGeoContainer { Element = el, ElementName = name });
                    }
                    var te = el.TryCast<TextElement>();
                    if (te != null)
                    {
                        string raw = "";
                        try { raw = te.text ?? ""; } catch { raw = ""; }
                        if (!string.IsNullOrWhiteSpace(raw) && IsCaptureVisible(el))
                        {
                            var r = el.worldBound;
                            if (Finite(r.x) && Finite(r.y) && r.width > 0f && r.height > 0f)
                            {
                                string cleanRaw = BindingQuery.CleanString(raw);
                                if (!string.IsNullOrEmpty(cleanRaw))
                                {
                                    string cleaned = CleanText(cleanRaw);
                                    if (cleaned.Length > 0)
                                    {
                                        snap.Texts.Add(new UiTextItem
                                        {
                                            Element = el,
                                            Name = name,
                                            Ancestor1 = p1,
                                            Ancestor2 = p2,
                                            RawText = cleanRaw,
                                            Text = cleaned,
                                            Rect = r
                                        });
                                    }
                                }
                            }
                        }
                    }
                    if (depth >= 32) continue;
                    string curName = name;
                    string nextP1 = curName.Length > 0 ? curName : p1;
                    string nextP2 = curName.Length > 0 ? p1 : p2;
                    int count = el.childCount;
                    for (int i = count - 1; i >= 0; i--)
                    {
                        VisualElement child = null;
                        try { child = el.ElementAt(i); } catch { }
                        if (child != null) stack.Push((child, depth + 1, nextP1, nextP2));
                    }
                }
                catch { }
            }
            return snap;
        }

        private bool TryFindTextByNameCached(VisualElement root, string panelId, string[] names, out string text)
        {
            text = null;
            if (names == null || names.Length == 0) return false;
            var snap = GetPanelSnapshot(panelId, root);
            if (snap == null) return false;
            foreach (var item in snap.Texts)
            {
                if (item.Text.Length == 0) continue;
                foreach (var want in names)
                {
                    if (string.IsNullOrEmpty(want)) continue;
                    if (NameContains(item.Name, want) || NameContains(item.Ancestor1, want) || NameContains(item.Ancestor2, want))
                    {
                        text = item.RawText;
                        return !string.IsNullOrWhiteSpace(text);
                    }
                }
            }
            return false;
        }

        private static bool NameContains(string name, string token)
        {
            return !string.IsNullOrEmpty(name) && name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool TryReadMetricTitleFromSnapshot(string panelId, VisualElement panelRoot, VisualElement listElement, out string label, out string source)
        {
            label = null;
            source = null;
            if (listElement == null) return false;
            var snap = GetPanelSnapshot(panelId, panelRoot);
            if (snap == null || snap.Texts.Count == 0) return false;
            try
            {
                Rect lr = listElement.worldBound;
                if (!Finite(lr.x) || !Finite(lr.y) || lr.width < 30f) return false;
                string best = null;
                float bestY = float.MinValue;
                foreach (var item in snap.Texts)
                {
                    string t = item.Text;
                    if (t.Length == 0 || t.Length > 80) continue;
                    var r = item.Rect;
                    if (!Finite(r.x) || !Finite(r.y) || r.width <= 4f || r.height <= 4f) continue;
                    if (r.y > lr.y - 140f && r.y < lr.y - 2f &&
                        r.x >= lr.x - 40f && r.x <= lr.x + Math.Max(300f, lr.width * 0.7f))
                    {
                        bool numeric = true;
                        foreach (char ch in t) { if (!char.IsDigit(ch) && ch != '%' && ch != '.' && ch != ',' && ch != ' ') { numeric = false; break; } }
                        if (!numeric && !t.Equals("Expand", StringComparison.OrdinalIgnoreCase) &&
                            !t.Equals("Collapse", StringComparison.OrdinalIgnoreCase))
                        {
                            if (r.y > bestY) { best = t; bestY = r.y; }
                        }
                    }
                }
                if (string.IsNullOrEmpty(best)) return false;
                label = best.Trim();
                source = "panel-title";
                return true;
            }
            catch { return false; }
        }

        private bool TryReadMetricIdentityExtended(ListCandidate list, IReadOnlyNode listNode,
            out string metricId, out string metricLabel, out string metricSource)
        {
            metricId = "";
            metricLabel = "";
            metricSource = "";
            var bases = new List<IReadOnlyNode>();
            if (listNode != null)
            {
                bases.Add(listNode);
                IReadOnlyNode cur = listNode;
                for (int i = 0; i < 4 && cur != null; i++)
                {
                    try { cur = cur.Parent; } catch { cur = null; }
                    if (cur != null) bases.Add(cur);
                }
            }
            string[] relPaths =
            {
                "comp.TopTeamStat.ShortString", "comp.PlayerTopStats.ShortString",
                "TopTeamStat.ShortString", "PlayerTopStats.ShortString",
                "comp.TopTeamStat.Name", "comp.PlayerTopStats.Name",
                "TopTeamStat.Name", "PlayerTopStats.Name",
                "comp.TopTeamStat.DisplayValue", "comp.PlayerTopStats.DisplayValue"
            };
            foreach (var b in bases)
            {
                foreach (var rel in relPaths)
                {
                    var n = BindingQuery.ReadRelativeNode(b, rel);
                    if (n == null) continue;
                    string s = CleanText(ReadNodeStringValue(n));
                    if (IsUsableMetricLabel(s) && s.Length <= 80)
                    {
                        metricLabel = s;
                        metricSource = "binding:" + rel;
                        break;
                    }
                }
                if (metricLabel.Length > 0) break;
            }
            if (metricLabel.Length == 0)
            {
                foreach (var b in bases)
                {
                    if (TryFindMetricTitleNode(b, out metricLabel, out metricId))
                    {
                        metricSource = "binding:TopTeamStat/PlayerTopStats.ShortString";
                        break;
                    }
                }
            }
            if (metricLabel.Length == 0)
            {
                try
                {
                    RowCapture.TryReadMetricIdentity(_root, list?.ListPath, out metricId, out metricLabel, out metricSource);
                    metricLabel = CleanText(metricLabel);
                    if (!IsUsableMetricLabel(metricLabel)) metricLabel = "";
                }
                catch { }
            }
            if (metricLabel.Length > 0 && string.IsNullOrWhiteSpace(metricId))
                metricId = HeaderToMetricNameExtended(metricLabel);
            return metricLabel.Length > 0;
        }

        private static bool TryFindMetricTitleNode(IReadOnlyNode baseNode, out string label, out string id)
        {
            label = "";
            id = "";
            if (baseNode == null) return false;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((baseNode, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 1600)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                string nm = SafeNodeName(node);
                if (nm.Equals("TopTeamStat", StringComparison.OrdinalIgnoreCase) ||
                    nm.Equals("PlayerTopStats", StringComparison.OrdinalIgnoreCase))
                {
                    string[] leafNames = { "ShortString", "DisplayValue", "Name", "primarytext" };
                    foreach (var leafName in leafNames)
                    {
                        var leaf = BindingQuery.FindChild(node, leafName);
                        if (leaf == null) continue;
                        string s = CleanText(ReadNodeStringValue(leaf));
                        if (IsUsableMetricLabel(s) && s.Length <= 80)
                        {
                            label = s;
                            var typeNode = BindingQuery.FindChild(node, "Type");
                            if (typeNode != null)
                            {
                                string t = CleanText(ReadNodeStringValue(typeNode));
                                if (t.Length > 0 && t.Length <= 32) id = t;
                            }
                            return true;
                        }
                    }
                }
                if (depth >= 6) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 64)
                    {
                        string cn = SafeNodeName(child);
                        if (!cn.Equals("Items", StringComparison.OrdinalIgnoreCase) &&
                            !cn.Equals("items1", StringComparison.OrdinalIgnoreCase))
                            queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return false;
        }

        private static string ReadNodeStringValue(IReadOnlyNode node)
        {
            if (node == null) return "";
            object v = ReadDisplayValueFromNode(node, 0);
            if (!IsUsable(v)) v = ReadNodeOwnScalar(node);
            if (!IsUsable(v)) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        private static List<string> CleanHeaderList(List<string> headers)
        {
            var result = new List<string>();
            if (headers == null) return result;
            foreach (var raw in headers)
            {
                string h = CleanText(raw);
                if (h.Length == 0) continue;
                if (!result.Contains(h)) result.Add(h);
            }
            return result;
        }

        private static List<Dictionary<string, object>> CloneHeaderLayout(List<Dictionary<string, object>> layout)
        {
            var result = new List<Dictionary<string, object>>();
            if (layout == null) return result;
            foreach (var d in layout)
                if (d != null) result.Add(new Dictionary<string, object>(d, StringComparer.Ordinal));
            return result;
        }

        private static void ResolveSectionSlotHeaders(CapturedSection sec)
        {
            if (sec == null) return;
            bool uiHeaders = sec.HeaderSource == "ui-list-headers" || sec.HeaderSource == "ui-visible";
            if (sec.TableName == "team_stats")
            {
                if (uiHeaders && sec.HeaderLabels.Count > 2) sec.ValueHeader = sec.HeaderLabels[2];
                if (uiHeaders && sec.HeaderLabels.Count > 3) sec.ContextHeader1 = sec.HeaderLabels[3];
                if (uiHeaders && sec.HeaderLabels.Count > 4) sec.ContextHeader2 = sec.HeaderLabels[4];
                if (string.IsNullOrEmpty(sec.ValueHeader)) sec.ValueHeader = sec.BindingStatHeader;
                if (string.IsNullOrEmpty(sec.ContextHeader1)) sec.ContextHeader1 = sec.BindingContextHeader1;
                if (string.IsNullOrEmpty(sec.ContextHeader2)) sec.ContextHeader2 = sec.BindingContextHeader2;
            }
            else if (sec.TableName == "player_stats")
            {
                if (uiHeaders && sec.HeaderLabels.Count > 4) sec.ValueHeader = sec.HeaderLabels[4];
                if (uiHeaders && sec.HeaderLabels.Count > 5) sec.ContextHeader1 = sec.HeaderLabels[5];
                if (uiHeaders && sec.HeaderLabels.Count > 6) sec.ContextHeader2 = sec.HeaderLabels[6];
                if (string.IsNullOrEmpty(sec.ValueHeader)) sec.ValueHeader = sec.BindingStatHeader;
                if (string.IsNullOrEmpty(sec.ContextHeader1)) sec.ContextHeader1 = sec.BindingContextHeader1;
                if (string.IsNullOrEmpty(sec.ContextHeader2)) sec.ContextHeader2 = sec.BindingContextHeader2;
            }
            sec.ValueHeader = CleanText(sec.ValueHeader ?? "");
            sec.ContextHeader1 = CleanText(sec.ContextHeader1 ?? "");
            sec.ContextHeader2 = CleanText(sec.ContextHeader2 ?? "");
            sec.ContextMetric1 = HeaderToMetricNameExtended(sec.ContextHeader1);
            sec.ContextMetric2 = HeaderToMetricNameExtended(sec.ContextHeader2);
        }

        private static Dictionary<string, string> BuildFieldLabelMap(CapturedSection sec)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (sec == null) return map;
            var headers = sec.HeaderLabels ?? new List<string>();
            string Find(string canonical)
            {
                foreach (var h in headers)
                {
                    if (HeaderToMetricNameExtended(h) == canonical) return CleanText(h);
                }
                return "";
            }
            if (sec.TableName == "table")
            {
                map["team"] = Find("team");
                map["position"] = Find("rank");
                map["games_played"] = Find("played");
                map["games_won"] = Find("won");
                map["games_drawn"] = Find("drawn");
                map["games_lost"] = Find("lost");
                map["goals_for"] = Find("goals_for");
                map["goals_against"] = Find("goals_against");
                map["goal_difference"] = Find("goal_difference");
                map["points"] = Find("points");
                map["form"] = Find("form");
            }
            else if (sec.TableName == "xg")
            {
                map["position"] = Find("rank");
                map["league_position"] = Find("rank");
                map["xg_position"] = Find("xg_rank");
                map["team"] = Find("team");
                map["xg"] = Find("xg");
                map["xga"] = Find("xga");
                map["xgp"] = Find("xg_points");
            }
            else if (sec.TableName == "team_stats")
            {
                map["team"] = Find("team");
                map["position"] = Find("rank");
                map["value"] = sec.ValueHeader ?? "";
                map["context_value"] = sec.ContextHeader1 ?? "";
                map["context_value_2"] = sec.ContextHeader2 ?? "";
                map["league_position"] = Find("league_position");
            }
            else if (sec.TableName == "player_stats")
            {
                map["position"] = Find("rank");
                map["player"] = Find("player_name");
                map["team"] = Find("team");
                map["nation"] = Find("nation");
                map["statvalue"] = sec.ValueHeader ?? "";
                map["context_value_1"] = sec.ContextHeader1 ?? "";
                map["context_value_2"] = sec.ContextHeader2 ?? "";
            }
            return map;
        }

        private void ApplyDirectOutcome(DirectStatsOutcome outcome)
        {
            if (outcome == null) return;
            Diagnostics["directStats"] = outcome.Diagnostics ?? new Dictionary<string, object>();
            _directTeamCaptured = outcome.TeamMetricsCaptured;
            _directTeamExpected = outcome.TeamMetricsExpected;
            _directPlayerCaptured = outcome.PlayerMetricsCaptured;
            _directPlayerExpected = outcome.PlayerMetricsExpected;
            if (outcome.PartialReasons != null)
                foreach (var reason in outcome.PartialReasons) AddPartialReason(reason);
            if (outcome.Tables == null || outcome.Tables.Count == 0) return;
            bool appliedAny = false;
            string directPanel = string.IsNullOrEmpty(_selectedPanel) ? "CompetitionSite" : _selectedPanel;
            foreach (var dto in outcome.Tables)
            {
                if (dto == null || string.IsNullOrEmpty(dto.TableName) || dto.Rows == null || dto.Rows.Count == 0) continue;
                string tableName = CompetitionSectionCache.NormalizeTableName(dto.TableName);
                if (tableName != "xg" && tableName != "team_stats" && tableName != "player_stats") continue;
                List<FieldDescriptor> fields;
                List<Dictionary<string, object?>> rows = new List<Dictionary<string, object?>>(dto.Rows.Count);
                foreach (var r in dto.Rows)
                {
                    var rr = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var kv in r) rr[kv.Key] = kv.Value;
                    rows.Add(rr);
                }
                string csvFile, sheetName, sectionLabel;
                if (tableName == "xg")
                {
                    fields = BuildFields(
                        ("team", "Team"), ("position", "Pos"), ("xg_position", "xGPTs Pos"),
                        ("xg", "xG"), ("xga", "xGA"), ("xgp", "xPTS"));
                    csvFile = "xg.csv"; sheetName = "xG"; sectionLabel = "xG Table";
                }
                else if (tableName == "team_stats")
                {
                    fields = BuildFields(
                        ("team", "Team"), ("position", "Rank"), ("value", "Value"),
                        ("context_value", "Context 1"), ("context_value_2", "Context 2"), ("league_position", "League Position"));
                    csvFile = "team_stats.csv"; sheetName = "Team Stats"; sectionLabel = dto.SectionLabel ?? "";
                }
                else
                {
                    fields = BuildFields(
                        ("player", "Player"), ("uid", "Player UID"), ("team", "Team"), ("nation", "Nation"),
                        ("position", "Rank"), ("statvalue", "Value"), ("context_value_1", "Context 1"), ("context_value_2", "Context 2"));
                    csvFile = "player_stats.csv"; sheetName = "Player Stats"; sectionLabel = dto.SectionLabel ?? "";
                }
                var table = new ExportTable
                {
                    Name = tableName,
                    CsvFile = csvFile,
                    SheetName = sheetName,
                    Fields = fields,
                    Rows = rows
                };
                var headerLabels = new List<string>(dto.HeaderLabels ?? new List<string>());
                var sec = new CapturedSection
                {
                    TableName = tableName,
                    PanelId = directPanel,
                    ListPath = dto.ListPath ?? "",
                    SectionLabel = string.IsNullOrEmpty(sectionLabel) ? (tableName == "xg" ? "xG Table" : (tableName == "team_stats" ? "Team Stats" : "Player Stats")) : sectionLabel,
                    MetricLabel = CleanText(dto.MetricLabel ?? ""),
                    MetricSource = string.IsNullOrEmpty(dto.MetricSource) ? "binding:comp" : dto.MetricSource,
                    HeaderLabels = headerLabels,
                    HeaderSource = "binding:reference-list",
                    HeaderLayout = new List<Dictionary<string, object>>(),
                    BindingStatHeader = CleanText(dto.ValueHeader ?? ""),
                    BindingContextHeader1 = CleanText(dto.ContextHeader1 ?? ""),
                    BindingContextHeader2 = CleanText(dto.ContextHeader2 ?? ""),
                    ValueHeader = CleanText(dto.ValueHeader ?? ""),
                    ContextHeader1 = CleanText(dto.ContextHeader1 ?? ""),
                    ContextHeader2 = CleanText(dto.ContextHeader2 ?? ""),
                    SectionHeaders = string.IsNullOrEmpty(dto.SectionHeaders) ? string.Join("|", headerLabels) : dto.SectionHeaders,
                    ContextLabels = new Dictionary<string, object>(StringComparer.Ordinal),
                    FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                    Table = table,
                    LabelScanMs = 0,
                    BindingOnly = false,
                    CapturedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };
                if (tableName == "team_stats" || tableName == "player_stats")
                {
                    if (string.IsNullOrEmpty(sec.MetricLabel)) sec.MetricLabel = "Metric " + dto.SourceTypeId.ToString(CultureInfo.InvariantCulture);
                    sec.MetricId = HeaderToMetricNameExtended(sec.MetricLabel);
                    sec.ContextMetric1 = HeaderToMetricNameExtended(sec.ContextHeader1);
                    sec.ContextMetric2 = HeaderToMetricNameExtended(sec.ContextHeader2);
                }
                else
                {
                    sec.MetricLabel = "";
                    sec.MetricId = "";
                }
                if (!string.IsNullOrEmpty(sec.MetricLabel))
                    sec.SectionLabel = sec.MetricLabel;
                sec.SectionKey = CompetitionSectionCache.BuildSectionKey(tableName, sec.MetricLabel, sec.MetricId);
                if (!string.IsNullOrEmpty(sec.ContextHeader1)) sec.ContextLabels["context_1"] = sec.ContextHeader1;
                if (!string.IsNullOrEmpty(sec.ContextHeader2)) sec.ContextLabels["context_2"] = sec.ContextHeader2;
                sec.FieldLabels = BuildFieldLabelMap(sec);
                AttachSectionMetadataToRows(table, sec, _sections.Count);
                _sections.Add(sec);
                appliedAny = true;
            }
            if (appliedAny) _directStatsApplied = true;
        }

        private bool CommitExtractedSection(ListCandidate list, IReadOnlyNode listNode, ExportTable table, string kind)
        {
            if (table == null || table.Rows == null || table.Rows.Count == 0) return false;
            string tableName = table.Name ?? "";
            if (string.IsNullOrEmpty(tableName)) tableName = TableName ?? "";
            tableName = CompetitionSectionCache.NormalizeTableName(tableName);
            table.Name = tableName;
            var uniqueRows = DedupeRows(table.Rows);
            if (uniqueRows.Count == 0) return false;
            table.Rows = uniqueRows;

            var sec = new CapturedSection
            {
                TableName = tableName,
                PanelId = list?.PanelId ?? "",
                ListPath = list?.ListPath ?? "",
                MetricLabel = CleanText(_metricLabel ?? ""),
                MetricId = CleanText(_metricId ?? ""),
                MetricSource = string.IsNullOrEmpty(_metricSource) ? "unavailable" : _metricSource,
                HeaderLabels = CleanHeaderList(_headerLabels),
                HeaderSource = _lastHeaderSource ?? "unavailable",
                HeaderLayout = CloneHeaderLayout(_lastHeaderLayout),
                BindingStatHeader = CleanText(_bindingStatHeader ?? ""),
                BindingContextHeader1 = CleanText(_bindingContextHeader1 ?? ""),
                BindingContextHeader2 = CleanText(_bindingContextHeader2 ?? ""),
                Table = table,
                LabelScanMs = _lastLabelScanMs,
                BindingOnly = list == null || list.ListElement == null,
                CapturedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            if (string.IsNullOrEmpty(sec.MetricId) && !string.IsNullOrEmpty(sec.MetricLabel))
                sec.MetricId = HeaderToMetricNameExtended(sec.MetricLabel);
            sec.SectionHeaders = string.Join("|", sec.HeaderLabels);
            ResolveSectionSlotHeaders(sec);
            if (tableName == "table") sec.SectionLabel = "League Table";
            else if (tableName == "xg") sec.SectionLabel = "xG Table";
            else if (!string.IsNullOrEmpty(sec.MetricLabel)) sec.SectionLabel = sec.MetricLabel;
            else if (tableName == "team_stats") sec.SectionLabel = "Team Stats";
            else if (tableName == "player_stats") sec.SectionLabel = "Player Stats";
            else sec.SectionLabel = tableName;
            sec.SectionKey = CompetitionSectionCache.BuildSectionKey(tableName, sec.MetricLabel, sec.MetricId);
            if (!string.IsNullOrEmpty(sec.ContextHeader1)) sec.ContextLabels["context_1"] = sec.ContextHeader1;
            if (!string.IsNullOrEmpty(sec.ContextHeader2)) sec.ContextLabels["context_2"] = sec.ContextHeader2;
            sec.FieldLabels = BuildFieldLabelMap(sec);

            if (tableName == "team_stats" || tableName == "player_stats")
            {
                bool hasCtx1 = !string.IsNullOrWhiteSpace(sec.ContextHeader1);
                bool hasCtx2 = !string.IsNullOrWhiteSpace(sec.ContextHeader2);
                if (!hasCtx1 || !hasCtx2)
                {
                    var missingSlots = new List<string>();
                    if (!hasCtx1) missingSlots.Add("context_1");
                    if (!hasCtx2) missingSlots.Add("context_2");
                    AddPartialReason(tableName + ": context metric label(s) unavailable from actual UI column headers or binding header nodes (" +
                        string.Join(", ", missingSlots) + " left null)");
                }
                if (sec.HeaderLabels.Count == 0)
                    AddPartialReason(tableName + ": column header labels unavailable from visible header row or binding header nodes");
            }

            string signature = BuildTableSignature(tableName, sec.MetricLabel, uniqueRows);
            if (!_tableSignatures.Add(signature)) return false;

            AttachSectionMetadataToRows(table, sec, _sections.Count);
            bool isPrimary = _sections.Count == 0;
            if (list != null)
            {
                list.AssignedTableName = tableName;
                list.AssignedTableIndex = _sections.Count;
            }
            _sections.Add(sec);
            _tables.Add(table);
            RowCounts[tableName] = (RowCounts.TryGetValue(tableName, out int existing) ? existing : 0) + uniqueRows.Count;
            if (isPrimary)
            {
                _selectedPanel = sec.PanelId;
                _selectedListPath = sec.ListPath;
                PanelId = sec.PanelId ?? "";
                TableName = tableName;
                _metricLabel = sec.MetricLabel;
                _metricId = sec.MetricId;
                _metricSource = sec.MetricSource;
                _headerLabels = new List<string>(sec.HeaderLabels);
                _bindingStatHeader = sec.BindingStatHeader;
                _bindingContextHeader1 = sec.BindingContextHeader1;
                _bindingContextHeader2 = sec.BindingContextHeader2;
            }
            return true;
        }

        private static List<Dictionary<string, object?>> DedupeRows(List<Dictionary<string, object?>> rows)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<Dictionary<string, object?>>();
            if (rows == null) return result;
            foreach (var row in rows)
            {
                if (row == null) continue;
                string sig = BuildRowSignature(row);
                if (seen.Add(sig)) result.Add(row);
            }
            return result;
        }

        private static string BuildRowSignature(Dictionary<string, object?> row)
        {
            if (row == null) return "";
            var keys = new List<string>(row.Keys);
            keys.Sort(StringComparer.Ordinal);
            var sb = new StringBuilder();
            foreach (var k in keys)
            {
                sb.Append(k).Append('=').Append(Convert.ToString(row[k] ?? "", CultureInfo.InvariantCulture)).Append('\u001f');
            }
            return sb.ToString();
        }

        private static string BuildTableSignature(string tableName, string metricLabel, List<Dictionary<string, object?>> rows)
        {
            var sb = new StringBuilder();
            sb.Append(tableName ?? "").Append('\u001e').Append(metricLabel ?? "").Append('\u001e');
            if (rows != null)
            {
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    sb.Append(BuildRowSignature(row)).Append('\u001d');
                }
            }
            return sb.ToString();
        }

        private static void AttachSectionMetadataToRows(ExportTable table, CapturedSection sec, int sectionIndex)
        {
            if (table == null || sec == null || table.Rows == null) return;
            foreach (var row in table.Rows)
            {
                if (row == null) continue;
                row.Remove("competition");
                row.Remove("country");
                row.Remove("continent");
                row.Remove("game_date");
                row["metric_label"] = sec.MetricLabel ?? "";
                row["metric_id"] = sec.MetricId ?? "";
                row["metric_source"] = sec.MetricSource ?? "unavailable";
                row["value_header"] = sec.ValueHeader ?? "";
                row["context_header_1"] = sec.ContextHeader1 ?? "";
                row["context_header_2"] = sec.ContextHeader2 ?? "";
                row["context_metric_1"] = sec.ContextMetric1 ?? "";
                row["context_metric_2"] = sec.ContextMetric2 ?? "";
                row["section_headers"] = sec.SectionHeaders ?? "";
                row["section"] = sec.SectionLabel ?? "";
                row["section_key"] = sec.SectionKey ?? "";
                row["section_index"] = sectionIndex;
                row["panel_id"] = sec.PanelId ?? "";
                row["list_path"] = sec.ListPath ?? "";
                row["header_labels"] = new List<string>(sec.HeaderLabels ?? new List<string>());
                row["context_label_1"] = sec.ContextHeader1 ?? "";
                row["context_label_2"] = sec.ContextHeader2 ?? "";
                row["binding_stat_header"] = sec.BindingStatHeader ?? "";
            }
        }

        private void ReportSectionRowProgress(string tableName, int rowOrdinal, int rowTotal)
        {
            int slots = Math.Max(1, _extractionSlots);
            int slot = Math.Max(0, Math.Min(_extractionSlot, slots - 1));
            double start = 20.0 + 66.0 * slot / slots;
            double end = 20.0 + 66.0 * (slot + 1) / slots;
            double frac = rowTotal > 0 ? Math.Min(1.0, (double)rowOrdinal / rowTotal) : 1.0;
            int pct = (int)Math.Round(start + (end - start) * frac);
            pct = Math.Max(20, Math.Min(88, pct));
            ExportProgress.Report(pct, "Extracting " + tableName + " " +
                rowOrdinal.ToString(CultureInfo.InvariantCulture) + "/" + rowTotal.ToString(CultureInfo.InvariantCulture));
        }

        private CompetitionCachedSection ToCachedSection(CapturedSection sec)
        {
            var dto = new CompetitionCachedSection
            {
                SectionKey = sec.SectionKey ?? "",
                TableName = sec.TableName ?? "",
                CsvFile = sec.Table?.CsvFile ?? "",
                SheetName = sec.Table?.SheetName ?? "",
                SectionLabel = sec.SectionLabel ?? "",
                MetricLabel = sec.MetricLabel ?? "",
                MetricId = sec.MetricId ?? "",
                MetricSource = sec.MetricSource ?? "unavailable",
                HeaderLabels = new List<string>(sec.HeaderLabels ?? new List<string>()),
                HeaderSource = sec.HeaderSource ?? "unavailable",
                HeaderLayout = new List<Dictionary<string, object?>>(),
                BindingStatHeader = sec.BindingStatHeader ?? "",
                BindingContextHeader1 = sec.BindingContextHeader1 ?? "",
                BindingContextHeader2 = sec.BindingContextHeader2 ?? "",
                ValueHeader = sec.ValueHeader ?? "",
                ContextHeader1 = sec.ContextHeader1 ?? "",
                ContextHeader2 = sec.ContextHeader2 ?? "",
                ContextMetric1 = sec.ContextMetric1 ?? "",
                ContextMetric2 = sec.ContextMetric2 ?? "",
                SectionHeaders = sec.SectionHeaders ?? "",
                ContextLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                PanelId = sec.PanelId ?? "",
                ListPath = sec.ListPath ?? "",
                CapturedUtc = sec.CapturedUtc ?? "",
                Fields = new List<CompetitionCachedField>(),
                Rows = new List<Dictionary<string, object?>>()
            };
            if (sec.HeaderLayout != null)
                foreach (var d in sec.HeaderLayout)
                    if (d != null) dto.HeaderLayout.Add(new Dictionary<string, object?>(d, StringComparer.Ordinal));
            if (sec.ContextLabels != null)
                foreach (var kv in sec.ContextLabels)
                    dto.ContextLabels[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "";
            if (sec.FieldLabels != null)
                foreach (var kv in sec.FieldLabels) dto.FieldLabels[kv.Key] = kv.Value ?? "";
            if (sec.Table?.Fields != null)
            {
                foreach (var f in sec.Table.Fields)
                {
                    if (f == null) continue;
                    dto.Fields.Add(new CompetitionCachedField
                    {
                        Key = f.Key ?? "", Label = f.Label ?? "", Column = f.Column ?? "",
                        Factory = f.Factory ?? "", Path = f.Path ?? "",
                        Tier = f.Tier ?? "ui_binding", Group = f.Group ?? "competition"
                    });
                }
            }
            if (sec.Table?.Rows != null)
            {
                foreach (var row in sec.Table.Rows)
                {
                    if (row == null) continue;
                    dto.Rows.Add(new Dictionary<string, object?>(row, StringComparer.Ordinal));
                }
            }
            return dto;
        }

        private CapturedSection FromCachedSection(CompetitionCachedSection dto)
        {
            var sec = new CapturedSection
            {
                SectionKey = dto.SectionKey ?? "",
                TableName = CompetitionSectionCache.NormalizeTableName(dto.TableName),
                SectionLabel = dto.SectionLabel ?? "",
                MetricLabel = dto.MetricLabel ?? "",
                MetricId = dto.MetricId ?? "",
                MetricSource = string.IsNullOrEmpty(dto.MetricSource) ? "unavailable" : dto.MetricSource,
                HeaderLabels = new List<string>(dto.HeaderLabels ?? new List<string>()),
                HeaderSource = dto.HeaderSource ?? "unavailable",
                HeaderLayout = new List<Dictionary<string, object>>(),
                BindingStatHeader = dto.BindingStatHeader ?? "",
                BindingContextHeader1 = dto.BindingContextHeader1 ?? "",
                BindingContextHeader2 = dto.BindingContextHeader2 ?? "",
                ValueHeader = dto.ValueHeader ?? "",
                ContextHeader1 = dto.ContextHeader1 ?? "",
                ContextHeader2 = dto.ContextHeader2 ?? "",
                ContextMetric1 = dto.ContextMetric1 ?? "",
                ContextMetric2 = dto.ContextMetric2 ?? "",
                SectionHeaders = dto.SectionHeaders ?? "",
                ContextLabels = new Dictionary<string, object>(StringComparer.Ordinal),
                FieldLabels = new Dictionary<string, string>(StringComparer.Ordinal),
                PanelId = dto.PanelId ?? "",
                ListPath = dto.ListPath ?? "",
                CapturedUtc = dto.CapturedUtc ?? ""
            };
            if (dto.HeaderLayout != null)
                foreach (var d in dto.HeaderLayout)
                    if (d != null) sec.HeaderLayout.Add(new Dictionary<string, object>(d, StringComparer.Ordinal));
            if (dto.ContextLabels != null)
                foreach (var kv in dto.ContextLabels) sec.ContextLabels[kv.Key] = kv.Value ?? "";
            if (dto.FieldLabels != null)
                foreach (var kv in dto.FieldLabels) sec.FieldLabels[kv.Key] = kv.Value ?? "";
            var fields = new List<FieldDescriptor>();
            if (dto.Fields != null)
            {
                foreach (var f in dto.Fields)
                {
                    if (f == null || string.IsNullOrWhiteSpace(f.Key)) continue;
                    fields.Add(new FieldDescriptor
                    {
                        Key = f.Key, Label = f.Label ?? "", Column = f.Column, Factory = f.Factory,
                        Path = f.Path, Tier = f.Tier ?? "ui_binding", Group = f.Group ?? "competition"
                    });
                }
            }
            var rows = new List<Dictionary<string, object?>>();
            if (dto.Rows != null)
            {
                foreach (var row in dto.Rows)
                {
                    if (row == null) continue;
                    var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var kv in row) if (kv.Key != null) copy[kv.Key] = kv.Value;
                    rows.Add(copy);
                }
            }
            string csvFile = !string.IsNullOrEmpty(dto.CsvFile) ? dto.CsvFile :
                sec.TableName == "table" ? "table.csv" :
                sec.TableName == "xg" ? "xg.csv" :
                sec.TableName == "team_stats" ? "team_stats.csv" :
                sec.TableName == "player_stats" ? "player_stats.csv" : sec.TableName + ".csv";
            string sheetName = !string.IsNullOrEmpty(dto.SheetName) ? dto.SheetName :
                sec.TableName == "table" ? "Table" :
                sec.TableName == "xg" ? "xG" :
                sec.TableName == "team_stats" ? "Team Stats" :
                sec.TableName == "player_stats" ? "Player Stats" : sec.TableName;
            sec.Table = new ExportTable { Name = sec.TableName, CsvFile = csvFile, SheetName = sheetName, Fields = fields, Rows = rows };
            return sec;
        }

        private void ApplyCompetitionSectionCache(CompetitionCacheMergeResult result)
        {
            if (_sections.Count == 0) return;
            string activeKey = _sections[0].SectionKey ?? "";
            if (result == null) result = BuildCacheFallbackResult("cache result unavailable");
            if (result.Sections == null || result.Sections.Count == 0)
            {
                result.Sections = _cacheCurrentDtos != null
                    ? new List<CompetitionCachedSection>(_cacheCurrentDtos)
                    : new List<CompetitionCachedSection>();
            }
            var merged = new List<CapturedSection>();
            foreach (var dto in result.Sections)
            {
                if (dto == null) continue;
                var sec = FromCachedSection(dto);
                if (string.IsNullOrWhiteSpace(sec.SectionKey))
                    sec.SectionKey = CompetitionSectionCache.BuildSectionKey(sec.TableName, sec.MetricLabel, sec.MetricId);
                merged.Add(sec);
            }
            if (merged.Count == 0) return;

            _sections.Clear();
            _sections.AddRange(merged);
            _tables.Clear();
            RowCounts.Clear();
            for (int i = 0; i < _sections.Count; i++)
            {
                var sec = _sections[i];
                if (sec == null || sec.Table == null) continue;
                sec.Table.Name = sec.TableName;
                AttachSectionMetadataToRows(sec.Table, sec, i);
                _tables.Add(sec.Table);
                RowCounts[sec.TableName] = (RowCounts.TryGetValue(sec.TableName, out int n) ? n : 0) + (sec.Table.Rows?.Count ?? 0);
            }

            CapturedSection primary = null;
            if (!string.IsNullOrEmpty(activeKey))
                foreach (var sec in _sections)
                    if (sec != null && string.Equals(sec.SectionKey, activeKey, StringComparison.OrdinalIgnoreCase)) { primary = sec; break; }
            if (primary == null && _sections.Count > 0) primary = _sections[0];
            if (primary != null)
            {
                TableName = primary.TableName;
                _selectedPanel = primary.PanelId;
                _selectedListPath = primary.ListPath;
                PanelId = primary.PanelId ?? "";
                _metricLabel = primary.MetricLabel;
                _metricId = primary.MetricId;
                _metricSource = primary.MetricSource;
                _headerLabels = new List<string>(primary.HeaderLabels);
                _bindingStatHeader = primary.BindingStatHeader;
                _bindingContextHeader1 = primary.BindingContextHeader1;
                _bindingContextHeader2 = primary.BindingContextHeader2;
                _lastHeaderLayout = CloneHeaderLayout(primary.HeaderLayout);
                _lastHeaderSource = primary.HeaderSource;
            }

            var presentTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sec in _sections)
                if (sec != null && !string.IsNullOrEmpty(sec.TableName)) presentTables.Add(sec.TableName);
            var missing = new List<string>();
            if (!presentTables.Contains("table")) missing.Add("table");
            if (!presentTables.Contains("xg")) missing.Add("xg");
            if (!presentTables.Contains("team_stats")) missing.Add("team_stats");
            if (!presentTables.Contains("player_stats")) missing.Add("player_stats");
            foreach (var key in missing)
            {
                switch (key)
                {
                    case "table": AddPartialReason("league table not captured: open Competition -> Stages -> League Stage and export again"); break;
                    case "xg": AddPartialReason("xG table not captured: open Competition -> Stages -> view dropdown -> xG Table and export again"); break;
                    case "team_stats": AddPartialReason("team stats not captured: open Competition -> Stats -> Team Stats and export again"); break;
                    case "player_stats": AddPartialReason("player stats not captured: open Competition -> Stats -> Player Stats and export again"); break;
                }
            }
            int teamSections = 0, playerSections = 0;
            bool hasLeagueTable = false;
            foreach (var sec in _sections)
            {
                if (sec == null) continue;
                if (sec.TableName == "table") hasLeagueTable = true;
                if (sec.TableName == "team_stats") teamSections++;
                else if (sec.TableName == "player_stats") playerSections++;
                if (sec.TableName == "team_stats" || sec.TableName == "player_stats")
                {
                    if (string.IsNullOrWhiteSpace(sec.MetricLabel))
                        AddPartialReason("competition metric label unavailable from panel title or binding context");
                    bool hasCtx1 = !string.IsNullOrWhiteSpace(sec.ContextHeader1);
                    bool hasCtx2 = !string.IsNullOrWhiteSpace(sec.ContextHeader2);
                    if (!hasCtx1 || !hasCtx2)
                    {
                        var missingSlots = new List<string>();
                        if (!hasCtx1) missingSlots.Add("context_1");
                        if (!hasCtx2) missingSlots.Add("context_2");
                        AddPartialReason(sec.TableName + ": context metric label(s) unavailable from actual UI column headers or binding header nodes (" +
                            string.Join(", ", missingSlots) + " left null)");
                    }
                    if (sec.HeaderLabels == null || sec.HeaderLabels.Count == 0)
                        AddPartialReason(sec.TableName + ": column header labels unavailable from visible header row or binding header nodes");
                }
            }
            // League form is intentionally optional and never marks the export partial.
            if (!_directStatsApplied)
            {
                if (teamSections > 0)
                {
                    if (teamSections <= 1)
                        AddPartialReason("team stats: only the active/cached selected metric section is materialized; other metric sections are not materialized and are not fabricated");
                    else
                        AddPartialReason("team stats: " + teamSections.ToString(CultureInfo.InvariantCulture) +
                            " metric section(s) combined; remaining metric sections are not materialized/cached");
                }
                if (playerSections > 0)
                {
                    if (playerSections <= 1)
                        AddPartialReason("player stats: only the active/cached selected metric section is materialized; other metric sections are not materialized and are not fabricated");
                    else
                        AddPartialReason("player stats: " + playerSections.ToString(CultureInfo.InvariantCulture) +
                            " metric section(s) combined; remaining metric sections are not materialized/cached");
                }
            }

            _cacheCoverage = new Dictionary<string, object>
            {
                ["keyHash"] = result.KeyHash ?? "",
                ["cachePath"] = result.CachePath ?? "",
                ["loadedSections"] = result.CachedSectionsLoaded,
                ["currentSections"] = new List<string>(result.CurrentKeys ?? new List<string>()),
                ["cachedSectionsIncluded"] = new List<string>(result.CachedKeysIncluded ?? new List<string>()),
                ["mergedSections"] = new List<string>(result.MergedKeys ?? new List<string>()),
                ["missingCoreSections"] = new List<string>(missing),
                ["persisted"] = result.Persisted,
                ["error"] = result.Error ?? ""
            };
            Diagnostics["cache"] = _cacheCoverage;
            Diagnostics["cacheCoverage"] = _cacheCoverage;
        }

        private static string HeaderToMetricNameExtended(string header)
        {
            if (string.IsNullOrWhiteSpace(header)) return "";
            string h = NormalizeHeaderKey(header);
            if (h.Length == 0) return "";
            switch (h)
            {
                case "pos": case "pos.": case "position": case "rank": case "#": return "rank";
                case "player": case "player name": case "name": return "player_name";
                case "team": case "club": return "team";
                case "nation": case "nat": return "nation";
                case "value": return "value";
                case "av r": case "av r.": case "avg r": case "avg rating": case "average rating": case "rating": return "average_rating";
                case "pom": case "pom.": case "player of the match": case "player of match": return "player_of_the_match";
                case "apps": case "app": case "appearances": return "appearances";
                case "avg poss": case "avg. poss": case "avg possession": case "average possession": return "average_possession";
                case "pass c": case "passes c": case "passes completed": case "completed passes": return "passes_completed";
                case "pas %": case "pass %": case "pass pct": case "pass completion": case "pass completion %": case "pass completion pct": return "pass_completion_pct";
                case "league pos": case "league position": case "lg pos": case "lg position": return "league_position";
                case "pld": case "played": case "pl": return "played";
                case "won": case "w": return "won";
                case "drn": case "drawn": case "d": return "drawn";
                case "lst": case "lost": case "l": return "lost";
                case "for": case "gf": case "goals for": return "goals_for";
                case "ag": case "ga": case "goals against": return "goals_against";
                case "gd": case "goal difference": return "goal_difference";
                case "pts": case "points": return "points";
                case "form": return "form";
                case "inf": case "fate": return "fate";
                case "xpts pos": case "xpts pos.": case "xg pos": case "xg pos.": case "xg position": return "xg_rank";
                case "xpts": case "xg points": case "xgp": return "xg_points";
                case "xg": return "xg";
                case "xga": return "xga";
                case "goals": case "goal": return "goals";
                case "assists": case "assist": return "assists";
                case "minutes": case "mins": case "minutes played": return "minutes_played";
                case "salary": return "salary";
                case "spend": return "spend";
                case "finances": return "finances";
            }
            var sb = new StringBuilder(h.Length + 4);
            bool lastUnderscore = false;
            foreach (char ch in h)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                    lastUnderscore = false;
                }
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

        private List<Dictionary<string, object>> BuildSectionMetadataList()
        {
            var list = new List<Dictionary<string, object>>();
            for (int i = 0; i < _sections.Count; i++)
            {
                var s = _sections[i];
                if (s == null) continue;
                var bindingHeaders = new Dictionary<string, object>
                {
                    ["statValueHeader"] = s.BindingStatHeader ?? "",
                    ["contextStatValueHeader1"] = s.BindingContextHeader1 ?? "",
                    ["contextStatValueHeader2"] = s.BindingContextHeader2 ?? ""
                };
                var layout = new List<Dictionary<string, object>>();
                if (s.HeaderLayout != null)
                    foreach (var d in s.HeaderLayout)
                        if (d != null) layout.Add(new Dictionary<string, object>(d, StringComparer.Ordinal));
                var contextLabels = new Dictionary<string, object>();
                if (s.ContextLabels != null)
                    foreach (var kv in s.ContextLabels) contextLabels[kv.Key] = kv.Value;
                var fieldLabels = new Dictionary<string, object>();
                if (s.FieldLabels != null)
                    foreach (var kv in s.FieldLabels) fieldLabels[kv.Key] = kv.Value ?? "";
                list.Add(new Dictionary<string, object>
                {
                    ["name"] = s.TableName ?? "",
                    ["table"] = s.TableName ?? "",
                    ["sectionKey"] = s.SectionKey ?? "",
                    ["section"] = s.SectionLabel ?? "",
                    ["sectionIndex"] = i,
                    ["panelId"] = s.PanelId ?? "",
                    ["listPath"] = s.ListPath ?? "",
                    ["metric_label"] = s.MetricLabel ?? "",
                    ["metric_id"] = s.MetricId ?? "",
                    ["metric_source"] = s.MetricSource ?? "unavailable",
                    ["selectedMetric"] = s.MetricLabel ?? "",
                    ["value_header"] = s.ValueHeader ?? "",
                    ["context_header_1"] = s.ContextHeader1 ?? "",
                    ["context_header_2"] = s.ContextHeader2 ?? "",
                    ["context_metric_1"] = s.ContextMetric1 ?? "",
                    ["context_metric_2"] = s.ContextMetric2 ?? "",
                    ["section_headers"] = s.SectionHeaders ?? "",
                    ["headerLabels"] = new List<string>(s.HeaderLabels ?? new List<string>()),
                    ["headerSource"] = s.HeaderSource ?? "unavailable",
                    ["headerLayout"] = layout,
                    ["bindingHeaders"] = bindingHeaders,
                    ["contextLabels"] = contextLabels,
                    ["fieldLabels"] = fieldLabels,
                    ["rowCount"] = s.Table?.Rows?.Count ?? 0,
                    ["capturedUtc"] = s.CapturedUtc ?? ""
                });
            }
            return list;
        }

        private Dictionary<string, object> BuildPerfDiagnostics()
        {
            return new Dictionary<string, object>
            {
                ["listScanMs"] = _perfListScanMs,
                ["extractionMs"] = _perfExtractionMs,
                ["labelScanMs"] = _perfLabelScanMs,
                ["labelScans"] = _perfLabelScanCount,
                ["contextQueryMs"] = _perfContextQueryMs,
                ["contextMetadataMs"] = _perfContextMetadataMs,
                ["totalMs"] = _perfTotalMs
            };
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        // ------------------------------------------------------------ document assembly

        private readonly List<ExportTable> _tables = new List<ExportTable>();

        private static List<FieldDescriptor> BuildFields(params (string key, string label)[] defs)
        {
            var list = new List<FieldDescriptor>();
            foreach (var d in defs)
            {
                list.Add(new FieldDescriptor
                {
                    Key = d.key,
                    Label = d.label,
                    Column = "competition:" + d.key,
                    Factory = "competition_key",
                    Path = "",
                    Tier = "ui_binding",
                    Group = "competition"
                });
            }
            return list;
        }

        private static Dictionary<string, object?> NewRow(List<FieldDescriptor> fields)
        {
            var d = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in fields) d[f.Key] = null;
            return d;
        }

        private void BuildOutputDocument()
        {
            string dateUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var docFields = new Dictionary<string, FieldDescriptor>(StringComparer.Ordinal);
            foreach (var t in _tables)
                foreach (var f in t.Fields ?? new List<FieldDescriptor>())
                    if (!string.IsNullOrEmpty(f.Key) && !docFields.ContainsKey(f.Key)) docFields[f.Key] = f;

            var sectionMeta = BuildSectionMetadataList();
            var capturedTables = new List<string>();
            var panelIds = new List<string>();
            var selectedMetrics = new Dictionary<string, object>();
            CapturedSection contextSection = null;
            foreach (var s in _sections)
            {
                if (s == null) continue;
                if (!string.IsNullOrEmpty(s.TableName) && !capturedTables.Contains(s.TableName))
                    capturedTables.Add(s.TableName);
                if (!string.IsNullOrEmpty(s.PanelId) && !panelIds.Contains(s.PanelId))
                    panelIds.Add(s.PanelId);
                if (!string.IsNullOrEmpty(s.MetricLabel))
                {
                    List<string> list = null;
                    if (selectedMetrics.TryGetValue(s.TableName, out var existing) && existing is List<string> l) list = l;
                    if (list == null)
                    {
                        list = new List<string>();
                        selectedMetrics[s.TableName] = list;
                    }
                    if (!list.Contains(s.MetricLabel)) list.Add(s.MetricLabel);
                }
                if (contextSection == null && (s.TableName == "team_stats" || s.TableName == "player_stats"))
                    contextSection = s;
            }
            if (panelIds.Count == 0 && !string.IsNullOrEmpty(_selectedPanel)) panelIds.Add(_selectedPanel);

            CapturedSection activeSection = null;
            foreach (var s in _sections)
            {
                if (s == null) continue;
                if (string.Equals(s.TableName, TableName, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(_metricLabel) || string.Equals(s.MetricLabel, _metricLabel, StringComparison.OrdinalIgnoreCase)))
                {
                    activeSection = s;
                    if (string.IsNullOrEmpty(_selectedListPath) || string.Equals(s.ListPath, _selectedListPath, StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }
            if (activeSection == null && _sections.Count > 0) activeSection = _sections[0];
            int totalRows = TotalCapturedRows();
            int activeRows = activeSection?.Table?.Rows != null ? activeSection.Table.Rows.Count : (RowCounts.ContainsKey(TableName) ? RowCounts[TableName] : 0);
            if (activeSection != null && (activeSection.TableName == "team_stats" || activeSection.TableName == "player_stats"))
                contextSection = activeSection;

            var extra = new Dictionary<string, object?>
            {
                ["gameDateSource"] = _gameDateSource ?? "",
                ["saveSource"] = _saveSource ?? "",
                ["competition"] = string.IsNullOrWhiteSpace(_competition) ? null : _competition,
                ["competitionSource"] = string.IsNullOrWhiteSpace(_competition) ? "unavailable" : "context-or-ui",
                ["country"] = string.IsNullOrWhiteSpace(_country) ? null : _country,
                ["countrySource"] = _countrySource ?? "unavailable",
                ["continent"] = string.IsNullOrWhiteSpace(_continent) ? null : _continent,
                ["continentSource"] = _continentSource ?? "unavailable",
                ["metric_label"] = string.IsNullOrWhiteSpace(_metricLabel) ? null : _metricLabel,
                ["metric_id"] = string.IsNullOrWhiteSpace(_metricId) ? null : _metricId,
                ["metric_source"] = _metricSource ?? "unavailable",
                ["capturedTable"] = TableName,
                ["capturedTables"] = capturedTables,
                ["missingTables"] = MissingTables(),
                ["panelIds"] = panelIds,
                ["snapshotId"] = SnapshotId,
                ["rowCount"] = activeRows,
                ["totalRows"] = totalRows,
                ["headerLabels"] = new List<string>(_headerLabels ?? new List<string>()),
                ["sectionHeaders"] = activeSection?.SectionHeaders ?? string.Join("|", _headerLabels ?? new List<string>()),
                ["sections"] = sectionMeta,
                ["tables"] = sectionMeta,
                ["selectedMetrics"] = selectedMetrics,
                ["availableSections"] = new List<string>(_sectionHints),
                ["cacheCoverage"] = _cacheCoverage
            };
            if (contextSection != null)
            {
                var contextLabels = new Dictionary<string, object>();
                if (contextSection.ContextLabels != null)
                    foreach (var kv in contextSection.ContextLabels) contextLabels[kv.Key] = kv.Value;
                extra["contextLabels"] = contextLabels;
            }
            bool partial = _partialReasons.Count > 0;
            Document = new ExportDocument
            {
                Schema = 1,
                Kind = "competition",
                CapturedUtc = dateUtc,
                GameDate = _gameDate ?? "",
                Build = ExporterSettings.Build,
                InteropHash = ExporterSettings.InteropHash,
                Save = new SaveInfo { Key = SaveKey, Name = string.IsNullOrWhiteSpace(_saveName) ? SaveKey : _saveName },
                Source = "competition_ui_binding",
                Tier = "ui_binding",
                Partial = partial,
                PartialReasons = new List<string>(_partialReasons),
                Extra = extra,
                Fields = docFields,
                Data = new Dictionary<string, object?>(),
                Tables = new List<ExportTable>(_tables),
                SnapshotId = SnapshotId
            };
            Diagnostics["selectedTable"] = TableName;
            Diagnostics["selectedPanel"] = _selectedPanel;
            Diagnostics["selectedListPath"] = _selectedListPath;
            Diagnostics["capturedRows"] = activeRows;
            Diagnostics["totalRows"] = totalRows;
            Diagnostics["capturedTables"] = capturedTables;
            Diagnostics["selectedMetrics"] = selectedMetrics;
            Diagnostics["sections"] = sectionMeta;
            Diagnostics["headerLabels"] = new List<string>(_headerLabels ?? new List<string>());
            Diagnostics["headerLayout"] = CloneHeaderLayout(_lastHeaderLayout);
            Diagnostics["headerSource"] = _lastHeaderSource ?? "unavailable";
            Diagnostics["bindingHeaders"] = new Dictionary<string, object>
            {
                ["statValueHeader"] = _bindingStatHeader ?? "",
                ["contextStatValueHeader1"] = _bindingContextHeader1 ?? "",
                ["contextStatValueHeader2"] = _bindingContextHeader2 ?? ""
            };
            Diagnostics["metric_label"] = _metricLabel ?? "";
            Diagnostics["metric_id"] = _metricId ?? "";
            Diagnostics["metric_source"] = _metricSource ?? "unavailable";
            if (contextSection != null) Diagnostics["contextLabels"] = new Dictionary<string, object>(contextSection.ContextLabels ?? new Dictionary<string, object>());
            Diagnostics["perfMs"] = BuildPerfDiagnostics();
            Diagnostics["partialReasons"] = new List<string>(_partialReasons);
        }

        private static string NormalizeHeaderKey(string header)
        {
            string s = CleanText(header).ToLowerInvariant();
            var sb = new StringBuilder(s.Length);
            bool lastSpace = false;
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch) || ch == '%' || ch == '#')
                {
                    sb.Append(ch);
                    lastSpace = false;
                }
                else if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        private List<string> MissingTables()
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in _sections)
                if (s != null && !string.IsNullOrEmpty(s.TableName)) present.Add(CompetitionSectionCache.NormalizeTableName(s.TableName));
            var missing = new List<string>();
            if (!present.Contains("table")) missing.Add("table");
            if (!present.Contains("xg")) missing.Add("xg");
            if (!present.Contains("team_stats")) missing.Add("team_stats");
            if (!present.Contains("player_stats")) missing.Add("player_stats");
            return missing;
        }
    }
}
