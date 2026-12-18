using System;
using System.Collections.Generic;
using System.Globalization;
using DataDerby.Exporter.Core;
using DataDerby.Exporter.Binding;
using SI.Bindable;
using TypedValue = SI.Core.TypedValue;

namespace DataDerby.Exporter.Capture
{
    internal sealed class DirectStatsTable
    {
        public string TableName = "";
        public string MetricLabel = "";
        public string MetricSource = "binding:comp";
        public string ValueHeader = "";
        public string ContextHeader1 = "";
        public string ContextHeader2 = "";
        public string SectionHeaders = "";
        public string SectionLabel = "";
        public List<string> HeaderLabels = new List<string>();
        public List<Dictionary<string, object>> Rows = new List<Dictionary<string, object>>();
        public string ListPath = "";
        public int SourceTypeId;
        public int SourceRowCount;
    }

    internal sealed class DirectStatsOutcome
    {
        public List<DirectStatsTable> Tables = new List<DirectStatsTable>();
        public List<string> PartialReasons = new List<string>();
        public Dictionary<string, object> Diagnostics = new Dictionary<string, object>();
        public int TeamMetricsExpected;
        public int TeamMetricsCaptured;
        public int PlayerMetricsExpected;
        public int PlayerMetricsCaptured;
        public bool XgCaptured;
        public bool Completed;
    }

    /// <summary>
    /// Read-only direct capture of competition xG/team/player stats through the
    /// game's own BindingSubsystem reference properties. Uses only temporary
    /// scratch aliases/nodes and removes all of them before completing. Runs on
    /// the Unity main thread (Tick each frame); never writes game state.
    /// </summary>
    internal sealed class DirectCompetitionStatsJob
    {
        private enum Phase { Init, WaitRoot, WaitCategoryTypes, WaitXg, Pipeline, Finished }

        private sealed class RootQuery
        {
            public string Name = "";
            public BindingScopeQuery Query;
            public string Error;
        }

        private sealed class ScratchRowGroup
        {
            public BindingSubsystem Subsystem;
            public string RootName = "";
            public Bindings.Key RootKey;
            public bool HasRoot;
            public Bindings.ValueChangedCallback Noop;
            public readonly List<Bindings.Key> ValueKeys = new List<Bindings.Key>();
            public readonly List<FieldEntry> Fields = new List<FieldEntry>();
            public readonly List<RowEntry> Rows = new List<RowEntry>();
            public string Error;
            public string[] Paths;
            public DateTime StartedUtc;
            public bool Cleaned;
            private static int _seq;

            public sealed class FieldEntry
            {
                public int RowIndex;
                public int PathIndex;
                public string Path = "";
                public Bindings.Key Key;
                public bool Bound;
            }

            public sealed class RowEntry
            {
                public string Label = "";
                public Dictionary<string, object> Values = new Dictionary<string, object>(StringComparer.Ordinal);
            }

            public int ExpectedFieldCount => Rows.Count * (Paths != null ? Paths.Length : 0);

            public bool Start(BindingSubsystem bindings, Il2CppSystem.Collections.Generic.List<TypedValue> source, int count, string[] paths)
            {
                Subsystem = bindings;
                Paths = paths ?? Array.Empty<string>();
                StartedUtc = DateTime.UtcNow;
                if (bindings == null || source == null || paths == null || paths.Length == 0) { Error = "invalid input"; return false; }
                try
                {
                    int seq = System.Threading.Interlocked.Increment(ref _seq);
                    RootName = "fm27dr" + seq + "_" + (seq & 0xFF);
                    Noop = BindingQuery.NoopFor(bindings);
                    var rootSpan = Il2CppSystem.MemoryExtensions.AsSpan(RootName);
                    RootKey = bindings.Create(ref rootSpan, Bindings.NodeFlags.None);
                    HasRoot = true;
                    int take = Math.Max(0, Math.Min(count, source.Count));
                    for (int i = 0; i < take; i++)
                    {
                        TypedValue tv = null;
                        try { tv = source[i]; } catch { }
                        if (tv == null) continue;
                        var row = new RowEntry { Label = "r" + i.ToString(CultureInfo.InvariantCulture) };
                        int rowIndex = Rows.Count;
                        Rows.Add(row);
                        string basePath = RootName + "." + row.Label;
                        try
                        {
                            var span = Il2CppSystem.MemoryExtensions.AsSpan(basePath);
                            var key = bindings.Set(ref span, tv, Bindings.NodeFlags.None, Bindings.SetFlags.UpdateHandler);
                            ValueKeys.Add(key);
                        }
                        catch (Exception ex)
                        {
                            Error = Append(Error, "set " + row.Label + ": " + ex.GetType().Name + ": " + ex.Message);
                            continue;
                        }
                        for (int p = 0; p < paths.Length; p++)
                        {
                            string full = basePath + "." + paths[p];
                            var fe = new FieldEntry { RowIndex = rowIndex, PathIndex = p, Path = paths[p] };
                            try
                            {
                                var span = Il2CppSystem.MemoryExtensions.AsSpan(full);
                                if (Noop != null) fe.Key = bindings.Bind(ref span, bindings, Noop);
                                else fe.Key = bindings.Create(ref span, Bindings.NodeFlags.None);
                                fe.Bound = true;
                            }
                            catch (Exception ex)
                            {
                                fe.Bound = false;
                                if (Error == null || Error.Length < 800) Error = Append(Error, "bind " + full + ": " + ex.GetType().Name + ": " + ex.Message);
                            }
                            Fields.Add(fe);
                        }
                    }
                    return Rows.Count > 0;
                }
                catch (Exception ex)
                {
                    Error = Append(Error, ex.GetType().Name + ": " + ex.Message);
                    return false;
                }
            }

            public int CountFilled()
            {
                int filled = 0;
                foreach (var f in Fields)
                {
                    if (!f.Bound) continue;
                    try
                    {
                        var node = Subsystem.GetNode(ref f.Key);
                        if (node == null) continue;
                        object v = BindingQuery.ReadNodeValue(node);
                        if (v != null) filled++;
                    }
                    catch { }
                }
                return filled;
            }

            public List<Dictionary<string, object>> SnapshotRows()
            {
                foreach (var row in Rows) row.Values.Clear();
                foreach (var f in Fields)
                {
                    if (!f.Bound || f.RowIndex < 0 || f.RowIndex >= Rows.Count) continue;
                    try
                    {
                        var node = Subsystem.GetNode(ref f.Key);
                        if (node == null) continue;
                        object v = BindingQuery.ReadNodeValue(node);
                        if (v != null) Rows[f.RowIndex].Values[f.Path] = v;
                    }
                    catch { }
                }
                var result = new List<Dictionary<string, object>>(Rows.Count);
                foreach (var row in Rows) result.Add(new Dictionary<string, object>(row.Values, StringComparer.Ordinal));
                return result;
            }

            public void Cleanup()
            {
                if (Cleaned) return;
                Cleaned = true;
                try
                {
                    if (Noop != null)
                    {
                        foreach (var f in Fields)
                        {
                            if (!f.Bound) continue;
                            try { var k = f.Key; Subsystem.Unbind(ref k, Noop); } catch { }
                        }
                    }
                }
                catch { }
                for (int i = Fields.Count - 1; i >= 0; i--)
                {
                    var f = Fields[i];
                    if (!f.Bound) continue;
                    try { var k = f.Key; Subsystem.Remove(ref k); } catch { }
                }
                for (int i = ValueKeys.Count - 1; i >= 0; i--)
                {
                    try { var k = ValueKeys[i]; Subsystem.Remove(ref k); } catch { }
                }
                if (HasRoot)
                {
                    try { var k = RootKey; Subsystem.Remove(ref k); } catch { }
                }
            }
        }

        private sealed class MetricItem
        {
            public bool IsTeam;
            public int TypeId;
            public int Order;
            public BindingScopeQuery Query;
            public string ListKey = "";
            public string Error = "";
            public DateTime StartedUtc;
            public bool Assigned;
            public int RowCount;
            public int UpdateCalls;
        }

        /// <summary>
        /// A fixed pool of scratch row nodes whose child field bindings are
        /// created once. Per metric, row TypedValues are assigned to slots with
        /// Bindings.Set and the binding subsystem is flushed, reusing the same
        /// nodes for every metric/row instead of creating a node per field/row.
        /// </summary>
        private sealed class RowSlotPool
        {
            public BindingSubsystem Subsystem;
            public string RootName = "";
            public Bindings.Key RootKey;
            public bool HasRoot;
            public Bindings.ValueChangedCallback Noop;
            public string[] Paths;
            public int Capacity;
            public readonly List<Bindings.Key> ValueKeys = new List<Bindings.Key>();
            public readonly List<Bindings.Key> FieldKeys = new List<Bindings.Key>();
            public bool Cleaned;
            private static int _seq;

            public bool Initialize(BindingSubsystem bindings, string prefix, string[] paths, int capacity,
                Il2CppSystem.Collections.Generic.List<TypedValue> initialRows, int initialCount, out string error)
            {
                Subsystem = bindings;
                Paths = paths ?? Array.Empty<string>();
                Capacity = Math.Max(1, capacity);
                error = null;
                if (bindings == null || Paths.Length == 0) { error = "invalid pool input"; return false; }
                try
                {
                    int seq = System.Threading.Interlocked.Increment(ref _seq);
                    RootName = "fm27" + prefix + seq + "_" + (seq & 0xFF);
                    Noop = BindingQuery.NoopFor(bindings);
                    var rootSpan = Il2CppSystem.MemoryExtensions.AsSpan(RootName);
                    RootKey = bindings.Create(ref rootSpan, Bindings.NodeFlags.None);
                    HasRoot = true;
                    TypedValue fallback = null;
                    if (initialRows != null && initialRows.Count > 0) fallback = initialRows[0];
                    for (int i = 0; i < Capacity; i++)
                    {
                        string basePath = RootName + ".s" + i.ToString(CultureInfo.InvariantCulture);
                        TypedValue tv = null;
                        try
                        {
                            if (initialRows != null && initialCount > 0)
                                tv = initialRows[Math.Min(i, initialCount - 1)];
                        }
                        catch { }
                        if (tv == null) tv = fallback;
                        if (tv == null) { error = "no initial row value"; return false; }
                        var valueSpan = Il2CppSystem.MemoryExtensions.AsSpan(basePath);
                        var vk = bindings.Set(ref valueSpan, tv, Bindings.NodeFlags.None, Bindings.SetFlags.UpdateHandler);
                        ValueKeys.Add(vk);
                        for (int p = 0; p < Paths.Length; p++)
                        {
                            string full = basePath + "." + Paths[p];
                            try
                            {
                                var fspan = Il2CppSystem.MemoryExtensions.AsSpan(full);
                                Bindings.Key fk;
                                if (Noop != null) fk = bindings.Bind(ref fspan, bindings, Noop);
                                else fk = bindings.Create(ref fspan, Bindings.NodeFlags.None);
                                FieldKeys.Add(fk);
                            }
                            catch
                            {
                                FieldKeys.Add(default);
                            }
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                    return false;
                }
            }

            public void SetRows(Il2CppSystem.Collections.Generic.List<TypedValue> rows, int count)
            {
                int take = Math.Min(Math.Max(0, count), Math.Min(Capacity, ValueKeys.Count));
                for (int i = 0; i < take; i++)
                {
                    try
                    {
                        TypedValue tv = rows[i];
                        if (tv == null) continue;
                        var k = ValueKeys[i];
                        Subsystem.Set(ref k, tv, Bindings.SetFlags.UpdateHandler);
                    }
                    catch { }
                }
            }

            public int CountFilled(int rowCount)
            {
                int filled = 0;
                int rowMax = Math.Min(Math.Max(0, rowCount), Capacity);
                for (int i = 0; i < rowMax; i++)
                {
                    int baseIdx = i * Paths.Length;
                    for (int p = 0; p < Paths.Length; p++)
                    {
                        int idx = baseIdx + p;
                        if (idx < 0 || idx >= FieldKeys.Count) continue;
                        try
                        {
                            var k = FieldKeys[idx];
                            var node = Subsystem.GetNode(ref k);
                            if (node != null && BindingQuery.ReadNodeValue(node) != null) filled++;
                        }
                        catch { }
                    }
                }
                return filled;
            }

            public List<Dictionary<string, object>> SnapshotRows(int rowCount)
            {
                int rowMax = Math.Min(Math.Max(0, rowCount), Capacity);
                var result = new List<Dictionary<string, object>>(rowMax);
                for (int i = 0; i < rowMax; i++)
                {
                    var d = new Dictionary<string, object>(StringComparer.Ordinal);
                    int baseIdx = i * Paths.Length;
                    for (int p = 0; p < Paths.Length; p++)
                    {
                        int idx = baseIdx + p;
                        if (idx < 0 || idx >= FieldKeys.Count) continue;
                        try
                        {
                            var k = FieldKeys[idx];
                            var node = Subsystem.GetNode(ref k);
                            if (node == null) continue;
                            object v = BindingQuery.ReadNodeValue(node);
                            if (v != null) d[Paths[p]] = v;
                        }
                        catch { }
                    }
                    result.Add(d);
                }
                return result;
            }

            public void Cleanup()
            {
                if (Cleaned) return;
                Cleaned = true;
                try
                {
                    if (Noop != null)
                    {
                        foreach (var fk in FieldKeys)
                        {
                            try { var k = fk; Subsystem.Unbind(ref k, Noop); } catch { }
                        }
                    }
                }
                catch { }
                for (int i = FieldKeys.Count - 1; i >= 0; i--)
                {
                    try { var k = FieldKeys[i]; Subsystem.Remove(ref k); } catch { }
                }
                for (int i = ValueKeys.Count - 1; i >= 0; i--)
                {
                    try { var k = ValueKeys[i]; Subsystem.Remove(ref k); } catch { }
                }
                if (HasRoot)
                {
                    try { var k = RootKey; Subsystem.Remove(ref k); } catch { }
                }
            }
        }

        private const int RowMaxSettleMs = 320;
        private const int PerMetricSettleTimeoutMs = 9000;
        private const int PlaceholderGracePasses = 40;
        private const int MaxUpdatePassesPerAttempt = 4096;
        private const int PipelineTickBudgetMs = 250;
        private const int TotalBudgetMs = 90000;

        private readonly List<DirectStatsTable> _tables = new List<DirectStatsTable>();
        private readonly List<string> _partialReasons = new List<string>();
        private readonly Dictionary<string, object> _diag = new Dictionary<string, object>();
        private readonly List<RootQuery> _roots = new List<RootQuery>();
        private readonly List<RootQuery> _categoryQueries = new List<RootQuery>();
        private readonly List<MetricItem> _queue = new List<MetricItem>();
        private readonly List<MetricItem> _active = new List<MetricItem>();
        private RowSlotPool _playerPool;
        private RowSlotPool _teamPool;
        private int _tickCount;
        private string _updateMode = "uninitialized";
        private MetricItem _teamActive;
        private MetricItem _playerActive;
        private DateTime _teamActiveSinceUtc;
        private DateTime _playerActiveSinceUtc;
        private int _teamActiveRows;
        private int _playerActiveRows;
        private int _manualUpdateCalls;
        private int _updateAttempts;
        private int _metricUpdateCallsMax;
        private long _updateTicksSw;
        private long _snapshotTicksSw;
        private long _readyCheckTicksSw;
        private long _tickSwStart;
        private long _tickBudgetTicks;
        private bool _allMetricQueriesStarted;
        private BindingSubsystem _bindings;
        private IReadOnlyNode _root;
        private string _compPath = "";
        private Phase _phase = Phase.Init;
        private DateTime _startedUtc;
        private DateTime _phaseStartedUtc;
        private int _teamExpected;
        private int _playerExpected;
        private int _teamDone;
        private int _playerDone;
        private int _teamFailed;
        private int _playerFailed;
        private int _missingTeamValueRows;
        private int _missingTeamNameRows;
        private int _missingPlayerValueRows;
        private int _missingPlayerNameRows;
        private int _skippedPlaceholderPlayerRows;
        private readonly List<object> _fieldGaps = new List<object>();
        private readonly List<object> _formGaps = new List<object>();
        private int _formGapCount;
        private bool _xgDone;
        private ScratchRowGroup _xgRows;
        private int _xgRowCount;
        private DateTime _xgStartedUtc;
        private bool _catInitStarted;
        private bool _finishComputed;
        private DirectStatsOutcome _outcome;

        public bool Done { get; private set; }
        public DirectStatsOutcome Outcome => _outcome ?? BuildOutcome();
        public int ProgressDone => _teamDone + _playerDone + _teamFailed + _playerFailed;
        public int ProgressTotal => _teamExpected + _playerExpected;

        public bool Start(BindingSubsystem bindings, IReadOnlyNode root, string preferredCompPath = null)
        {
            _bindings = bindings;
            _root = root;
            _startedUtc = DateTime.UtcNow;
            _phaseStartedUtc = _startedUtc;
            if (bindings == null || root == null) return false;
            try
            {
                _compPath = !string.IsNullOrEmpty(preferredCompPath) ? preferredCompPath : FindCompPath(root);
                if (string.IsNullOrEmpty(_compPath))
                {
                    _partialReasons.Add("direct competition stats unavailable: CompReference node not found");
                    _phase = Phase.Finished;
                    return false;
                }
                _diag["compPath"] = _compPath;
                var baseQ = new BindingScopeQuery { StallMs = 0, DeepValues = false, KeepAlive = true };
                bool okBase = baseQ.Start(bindings, _compPath, "t", null, new List<BindingFieldSpec>
                {
                    new BindingFieldSpec { Key = "TeamStatsDropdownCategories", Path = "t.TeamStatsDropdownCategories" },
                    new BindingFieldSpec { Key = "XGStats", Path = "t.XGStats" },
                    new BindingFieldSpec { Key = "CreatedStagesWithStats", Path = "t.CreatedStagesWithStats" }
                }, 120000);
                _roots.Add(new RootQuery { Name = "base", Query = baseQ, Error = okBase ? null : (baseQ.Error ?? "start failed") });

                var cat0 = StartCategoryListQuery(bindings, 0);
                _roots.Add(new RootQuery { Name = "categories_gender0", Query = cat0, Error = cat0 == null ? "start failed" : null });
                var cat1 = StartCategoryListQuery(bindings, 1);
                if (cat1 != null) _roots.Add(new RootQuery { Name = "categories_gender1", Query = cat1 });
                _phase = Phase.WaitRoot;
                return true;
            }
            catch (Exception ex)
            {
                _partialReasons.Add("direct competition stats failed to start: " + ex.GetType().Name + ": " + ex.Message);
                _phase = Phase.Finished;
                return false;
            }
        }

        private BindingScopeQuery StartCategoryListQuery(BindingSubsystem bindings, int gender)
        {
            try
            {
                var q = new BindingScopeQuery { StallMs = 0, DeepValues = false, KeepAlive = true };
                bool ok = q.Start(bindings, _compPath, "t", new Dictionary<string, object> { ["Gender"] = gender }, new List<BindingFieldSpec>
                {
                    new BindingFieldSpec { Key = "PlayerStatsDropdownCategories", Path = "t.PlayerStatsDropdownCategories" }
                }, 120000);
                return ok ? q : null;
            }
            catch { return null; }
        }

        public void Tick()
        {
            if (Done) return;
            try
            {
                var now = DateTime.UtcNow;
                var elapsedTotal = (now - _startedUtc).TotalMilliseconds;
                _tickCount++;
                PollRootQueries();
                switch (_phase)
                {
                    case Phase.WaitRoot:
                        TickWaitRoot(now, elapsedTotal);
                        break;
                    case Phase.WaitCategoryTypes:
                        TickWaitCategoryTypes(now, elapsedTotal);
                        break;
                    case Phase.WaitXg:
                        TickWaitXg(now, elapsedTotal);
                        break;
                    case Phase.Pipeline:
                        TickPipeline(now, elapsedTotal);
                        break;
                    case Phase.Finished:
                        FinalizeAndCleanup(now);
                        break;
                }
            }
            catch (Exception ex)
            {
                _partialReasons.Add("direct competition stats failed (fail-open): " + ex.GetType().Name + ": " + ex.Message);
                try { PlainLog.Error("competition", "direct stats job failed: " + ex.GetType().Name + ": " + ex.Message, ex); } catch { }
                FinalizeAndCleanup(DateTime.UtcNow);
            }
        }

        private void PollRootQueries()
        {
            foreach (var rq in _roots)
            {
                try { if (rq.Query != null && !rq.Query.Done) rq.Query.Poll(); } catch { }
            }
            foreach (var cq in _categoryQueries)
            {
                try { if (cq.Query != null && !cq.Query.Done) cq.Query.Poll(); } catch { }
            }
        }

        private bool NodeReady(BindingScopeQuery q, string key)
        {
            if (q == null) return false;
            try
            {
                var node = q.GetFieldNode(key);
                return node != null && node.Value != null;
            }
            catch { return false; }
        }

        private void TickWaitRoot(DateTime now, double elapsedTotal)
        {
            var baseQ = FindRoot("base")?.Query;
            bool catsReady = NodeReady(baseQ, "TeamStatsDropdownCategories");
            bool xgReady = NodeReady(baseQ, "XGStats");
            bool stagesReady = NodeReady(baseQ, "CreatedStagesWithStats");
            double rootAge = (now - _phaseStartedUtc).TotalMilliseconds;
            if ((!catsReady || !xgReady) && rootAge < 5000) return;
            if ((!catsReady || !xgReady) && rootAge >= 5000)
            {
                // Give the lazy reference list one more moment if only one is populated.
                if ((catsReady || xgReady) && rootAge < 5500) return;
            }

            try
            {
                var teamCats = ExtractTypedList(baseQ, "TeamStatsDropdownCategories", out string errCats);
                var xgRaw = ExtractTypedList(baseQ, "XGStats", out string errXg);
                var stagesRaw = ExtractTypedList(baseQ, "CreatedStagesWithStats", out string errStages);
                _diag["teamCategoryCount"] = teamCats != null ? teamCats.Count : -1;
                _diag["xgCount"] = xgRaw != null ? xgRaw.Count : -1;
                _diag["stageCount"] = stagesRaw != null ? stagesRaw.Count : -1;
                if (teamCats == null || teamCats.Count == 0)
                    _partialReasons.Add("direct team stats categories unavailable: " + (errCats ?? "empty list"));
                if (xgRaw == null || xgRaw.Count == 0)
                    _partialReasons.Add("direct xG stats unavailable: " + (errXg ?? "empty list"));
                else
                {
                    _xgRowCount = xgRaw.Count;
                    _xgRows = new ScratchRowGroup();
                    string[] xgPaths =
                    {
                        "Team.LeagueTableName", "Team.Name", "Position",
                        "XGPosition.EstimatedValue", "XGGoals.EstimatedValue", "XGGoalsAgainst.EstimatedValue", "XGPoints.EstimatedValue"
                    };
                    if (!_xgRows.Start(_bindings, xgRaw, xgRaw.Count, xgPaths))
                        _partialReasons.Add("direct xG rows could not be aliased: " + (_xgRows.Error ?? "unknown"));
                    _xgStartedUtc = now;
                }

                var playerCats = GetPlayerCategories();
                _diag["playerCategoryCount"] = playerCats != null ? playerCats.Count : -1;

                StartCategoryTypeQueries(teamCats, playerCats);
                _phase = Phase.WaitCategoryTypes;
                _phaseStartedUtc = now;
                _catInitStarted = true;
            }
            catch (Exception ex)
            {
                _partialReasons.Add("direct stats setup failed: " + ex.GetType().Name + ": " + ex.Message);
                _phase = Phase.Finished;
            }
        }

        private Il2CppSystem.Collections.Generic.List<TypedValue> GetPlayerCategories()
        {
            Il2CppSystem.Collections.Generic.List<TypedValue> best = null;
            foreach (var rq in _roots)
            {
                if (rq.Name != "base" && rq.Name.IndexOf("PlayerStatsDropdownCategories", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (rq.Name == "base") continue;
                var list = ExtractTypedList(rq.Query, "PlayerStatsDropdownCategories", out _);
                if (list != null && list.Count > 0)
                {
                    _diag[rq.Name + "Count"] = list.Count;
                    if (best == null || list.Count > best.Count) best = list;
                }
            }
            return best;
        }

        private void StartCategoryTypeQueries(Il2CppSystem.Collections.Generic.List<TypedValue> teamCats, Il2CppSystem.Collections.Generic.List<TypedValue> playerCats)
        {
            if (teamCats != null)
            {
                for (int i = 0; i < Math.Min(teamCats.Count, 16); i++)
                {
                    TypedValue tv = SafeItem(teamCats, i);
                    if (tv == null) continue;
                    var q = StartCatTypeQuery(tv, true);
                    if (q != null) _categoryQueries.Add(new RootQuery { Name = "teamcat_" + i, Query = q });
                }
            }
            if (playerCats != null)
            {
                for (int i = 0; i < Math.Min(playerCats.Count, 16); i++)
                {
                    TypedValue tv = SafeItem(playerCats, i);
                    if (tv == null) continue;
                    var q = StartCatTypeQuery(tv, false);
                    if (q != null) _categoryQueries.Add(new RootQuery { Name = "playercat_" + i, Query = q });
                }
            }
        }

        private BindingScopeQuery StartCatTypeQuery(TypedValue categoryValue, bool includeTeam)
        {
            try
            {
                var fields = new List<BindingFieldSpec>();
                if (includeTeam) fields.Add(new BindingFieldSpec { Key = "TeamStatsType", Path = "t.TeamStatsType" });
                fields.Add(new BindingFieldSpec { Key = "PlayerStatsType", Path = "t.PlayerStatsType" });
                var q = new BindingScopeQuery { StallMs = 0, DeepValues = false, KeepAlive = true };
                bool ok = q.Start(_bindings, _compPath, "t",
                    new Dictionary<string, object> { ["StatCategory"] = categoryValue, ["Stage"] = -1 },
                    fields, 120000);
                return ok ? q : null;
            }
            catch { return null; }
        }

        private void TickWaitCategoryTypes(DateTime now, double elapsedTotal)
        {
            PollXgRows();
            double catAge = (now - _phaseStartedUtc).TotalMilliseconds;
            if (catAge < 650) return;
            bool pendingCategoryFields = false;
            foreach (var cq in _categoryQueries)
            {
                if (cq == null || cq.Query == null) continue;
                if (!NodeReady(cq.Query, "PlayerStatsType")) pendingCategoryFields = true;
                if (cq.Name.StartsWith("teamcat_", StringComparison.Ordinal) &&
                    !NodeReady(cq.Query, "TeamStatsType")) pendingCategoryFields = true;
            }
            // TeamStatsType references can materialise after the player category
            // lists on a newly opened competition; wait briefly for them instead
            // of finalising an empty team-metric list too early.
            if (pendingCategoryFields && catAge < 8000) return;
            var teamTypes = new List<int>();
            var playerTypesFromPlayerCats = new List<int>();
            var playerTypesFromTeamCats = new List<int>();
            var seenTeam = new HashSet<int>();
            var seenPlayerP = new HashSet<int>();
            var seenPlayerT = new HashSet<int>();
            var catDiagnostics = new List<object>();
            foreach (var cq in _categoryQueries)
            {
                var q = cq.Query;
                if (q == null) continue;
                var d = new Dictionary<string, object> { ["name"] = cq.Name };
                if (cq.Name.StartsWith("teamcat_", StringComparison.Ordinal))
                {
                    var tt = ExtractIntList(q, "TeamStatsType");
                    var pt = ExtractIntList(q, "PlayerStatsType");
                    d["teamTypes"] = tt != null ? tt.Count : -1;
                    d["playerTypes"] = pt != null ? pt.Count : -1;
                    if (tt != null) foreach (int v in tt) if (v != 0 && seenTeam.Add(v)) teamTypes.Add(v);
                    if (pt != null) foreach (int v in pt) if (v != 0 && seenPlayerT.Add(v)) playerTypesFromTeamCats.Add(v);
                }
                else
                {
                    var pt = ExtractIntList(q, "PlayerStatsType");
                    d["playerTypes"] = pt != null ? pt.Count : -1;
                    if (pt != null) foreach (int v in pt) if (v != 0 && seenPlayerP.Add(v)) playerTypesFromPlayerCats.Add(v);
                }
                catDiagnostics.Add(d);
            }
            _diag["categoryTypeQueries"] = catDiagnostics;

            List<int> playerTypes;
            if (playerTypesFromPlayerCats.Count >= 20)
            {
                playerTypes = playerTypesFromPlayerCats;
                _diag["playerTypeSource"] = "player-category-references";
            }
            else
            {
                var merged = new List<int>(seenPlayerP);
                foreach (int v in playerTypesFromTeamCats) if (seenPlayerP.Add(v)) merged.Add(v);
                playerTypes = merged;
                _diag["playerTypeSource"] = "fallback-union(player-categories=" + playerTypesFromPlayerCats.Count + ",team-categories=" + playerTypesFromTeamCats.Count + ")";
            }
            _diag["teamTypeCount"] = teamTypes.Count;
            _diag["playerTypeCount"] = playerTypes.Count;
            _diag["playerTypesFromPlayerCategories"] = playerTypesFromPlayerCats.Count;
            _diag["playerTypesFromTeamCategories"] = playerTypesFromTeamCats.Count;
            _diag["teamTypes"] = teamTypes;
            _diag["playerTypes"] = playerTypes;

            _teamExpected = teamTypes.Count;
            _playerExpected = playerTypes.Count;
            for (int i = 0; i < teamTypes.Count; i++)
                _queue.Add(new MetricItem { IsTeam = true, TypeId = teamTypes[i], Order = i });
            for (int i = 0; i < playerTypes.Count; i++)
                _queue.Add(new MetricItem { IsTeam = false, TypeId = playerTypes[i], Order = i });

            // XG was already set up; if it's not ready let WaitXg finish it.
            _phase = _xgRows != null ? Phase.WaitXg : Phase.Pipeline;
            _phaseStartedUtc = now;
        }

        private void PollXgRows()
        {
            if (_xgRows == null || _xgDone) return;
            try
            {
                int filled = _xgRows.CountFilled();
                double age = (DateTime.UtcNow - _xgStartedUtc).TotalMilliseconds;
                if (filled >= _xgRows.ExpectedFieldCount || age >= RowMaxSettleMs)
                {
                    var rows = _xgRows.SnapshotRows();
                    BuildXgTable(rows);
                    _xgRows.Cleanup();
                    _xgRows = null;
                    _xgDone = true;
                }
            }
            catch (Exception ex)
            {
                _partialReasons.Add("direct xG rows failed: " + ex.GetType().Name + ": " + ex.Message);
                try { _xgRows?.Cleanup(); } catch { }
                _xgRows = null;
                _xgDone = true;
            }
        }

        private void TickWaitXg(DateTime now, double elapsedTotal)
        {
            PollXgRows();
            if (!_xgDone && (now - _xgStartedUtc).TotalMilliseconds < RowMaxSettleMs + 300) return;
            if (!_xgDone)
            {
                _partialReasons.Add("direct xG rows timed out before fields settled");
                try { _xgRows?.Cleanup(); } catch { }
                _xgRows = null;
                _xgDone = true;
            }
            _phase = Phase.Pipeline;
            _phaseStartedUtc = now;
        }

        private void BuildXgTable(List<Dictionary<string, object>> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                _partialReasons.Add("direct xG stats returned no rows");
                return;
            }
            var table = new DirectStatsTable
            {
                TableName = "xg",
                SectionLabel = "xG Table",
                MetricSource = "binding:comp.XGStats",
                HeaderLabels = new List<string> { "Pos.", "Xpts Pos.", "Team", "xG", "xGA", "XPTS" },
                SectionHeaders = "Pos.|Xpts Pos.|Team|xG|xGA|XPTS",
                ListPath = "direct:comp.XGStats",
                SourceRowCount = rows.Count
            };
            int missingTeam = 0, missingValue = 0;
            foreach (var r in rows)
            {
                string team = GetStr(r, "Team.LeagueTableName") ?? GetStr(r, "Team.Name");
                object pos = GetIntObject(GetNum(r, "Position"));
                object xgPos = GetIntObject(GetNum(r, "XGPosition.EstimatedValue"));
                object xg = GetNum(r, "XGGoals.EstimatedValue");
                object xga = GetNum(r, "XGGoalsAgainst.EstimatedValue");
                object xgp = GetNum(r, "XGPoints.EstimatedValue");
                if (string.IsNullOrWhiteSpace(team)) missingTeam++;
                if (xg == null && xga == null && xgp == null) missingValue++;
                table.Rows.Add(new Dictionary<string, object>
                {
                    ["team"] = team,
                    ["position"] = pos,
                    ["xg_position"] = xgPos,
                    ["xg"] = xg,
                    ["xga"] = xga,
                    ["xgp"] = xgp
                });
            }
            if (missingTeam > 0) _partialReasons.Add("xg_table: " + missingTeam.ToString(CultureInfo.InvariantCulture) + " row(s) had no team name");
            if (missingValue > 0) _partialReasons.Add("xg_table: " + missingValue.ToString(CultureInfo.InvariantCulture) + " row(s) had no xG/xGA/xPts values");
            if (table.Rows.Count > 0)
            {
                _tables.Add(table);
                _diag["xgRowsCaptured"] = table.Rows.Count;
                _diag["xgCaptured"] = true;
            }
        }

        private void TickPipeline(DateTime now, double elapsedTotal)
        {
            if (elapsedTotal > TotalBudgetMs)
            {
                _partialReasons.Add("direct competition stats exceeded " + TotalBudgetMs.ToString(CultureInfo.InvariantCulture) + " ms budget; remaining metrics skipped");
                foreach (var it in _active)
                {
                    if (it.IsTeam) _teamFailed++; else _playerFailed++;
                    _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " interrupted");
                    try { it.Query?.Cancel(); } catch { }
                }
                _active.Clear();
                _teamActive = null;
                _playerActive = null;
                _phase = Phase.Finished;
                return;
            }
            if (!_allMetricQueriesStarted)
            {
                _allMetricQueriesStarted = true;
                var startList = new List<MetricItem>(_queue);
                _queue.Clear();
                int started = 0;
                foreach (var it in startList)
                {
                    if (StartMetric(it)) { _active.Add(it); started++; }
                    else
                    {
                        if (it.IsTeam) _teamFailed++; else _playerFailed++;
                        _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " could not start (" + (it.Error ?? "unknown") + ")");
                    }
                }
                _diag["metricQueriesStarted"] = started;
                _diag["metricQueriesFailedToStart"] = startList.Count - started;
            }
            foreach (var it in _active)
            {
                try
                {
                    if (it.Query != null && !it.Query.Done) it.Query.Poll();
                }
                catch { }
            }

            // Pooled capture: one fixed node pool per row kind. Rows are assigned
            // to slots with Bindings.Set and flushed with BindingSubsystem.Update().
            // A metric is only read once all required fields have materialised, so
            // partially propagated dynamic references are never emitted. A small
            // per-frame time budget keeps the game responsive while still avoiding
            // low-FPS frame waits between individual bindings.
            _tickSwStart = System.Diagnostics.Stopwatch.GetTimestamp();
            _tickBudgetTicks = System.Diagnostics.Stopwatch.Frequency * PipelineTickBudgetMs / 1000;
            int guard = 0;
            while (guard++ < 1000 && !TickBudgetExhausted())
            {
                bool progressed = false;
                if (AdvanceKind(true, now)) progressed = true;
                if (!TickBudgetExhausted() && AdvanceKind(false, now)) progressed = true;
                if (!progressed) break;
            }
            if (_active.Count == 0)
            {
                _diag["manualUpdateCalls"] = _manualUpdateCalls;
                _diag["manualUpdateWorks"] = true;
                _updateMode = "manual-bindings-update";
                _phase = Phase.Finished;
            }
        }

        private bool TickBudgetExhausted()
        {
            return _tickBudgetTicks > 0 && (_tickSwStart <= 0 || System.Diagnostics.Stopwatch.GetTimestamp() - _tickSwStart >= _tickBudgetTicks);
        }

        private bool AdvanceKind(bool isTeam, DateTime now)
        {
            var active = isTeam ? _teamActive : _playerActive;
            if (active != null)
                return TryFinishActive(isTeam, now);

            MetricItem next = null;
            TypedValue listValue = null;
            foreach (var it in _active)
            {
                if (it.IsTeam != isTeam || it.Assigned) continue;
                var node = it.Query?.GetFieldNode(it.ListKey);
                bool ready = false;
                try { ready = node != null && node.Value != null; } catch { }
                if (ready)
                {
                    next = it;
                    try { listValue = node.Value; } catch { }
                    break;
                }
                bool timedOut = (now - it.StartedUtc).TotalMilliseconds > 12000;
                bool ended = it.Query == null || it.Query.Done || timedOut;
                if (!ended) continue;
                FailItem(it, "list did not materialize" + (it.Query?.Error != null ? ": " + it.Query.Error : ""));
                _active.Remove(it);
                return true;
            }
            if (next == null) return false;
            if (!BindingQuery.TryGetTypedValueList(listValue, out var rowList, out string listErr) || rowList == null || rowList.Count == 0)
            {
                FailItem(next, "row list unavailable: " + (listErr ?? "empty"));
                _active.Remove(next);
                return true;
            }

            RowSlotPool pool = isTeam ? _teamPool : _playerPool;
            if (pool != null && pool.Capacity < rowList.Count)
            {
                pool.Cleanup();
                pool = null;
                if (isTeam) _teamPool = null; else _playerPool = null;
            }
            if (pool == null)
            {
                pool = new RowSlotPool();
                string[] paths = isTeam ? TeamRowPaths : PlayerRowPaths;
                int capacity = Math.Max(isTeam ? 32 : 128, rowList.Count);
                if (!pool.Initialize(_bindings, isTeam ? "tm" : "pm", paths, capacity, rowList, rowList.Count, out string poolErr))
                {
                    FailItem(next, "row slot pool init failed: " + (poolErr ?? "unknown"));
                    _active.Remove(next);
                    return true;
                }
                if (isTeam) _teamPool = pool; else _playerPool = pool;
                _diag[isTeam ? "teamPoolCapacity" : "playerPoolCapacity"] = pool.Capacity;
            }
            pool.SetRows(rowList, rowList.Count);
            next.Assigned = true;
            next.RowCount = rowList.Count;
            if (isTeam)
            {
                _teamActive = next;
                _teamActiveRows = rowList.Count;
                _teamActiveSinceUtc = DateTime.UtcNow;
            }
            else
            {
                _playerActive = next;
                _playerActiveRows = rowList.Count;
                _playerActiveSinceUtc = DateTime.UtcNow;
            }
            return TryFinishActive(isTeam, DateTime.UtcNow);
        }

        private bool TryFinishActive(bool isTeam, DateTime now)
        {
            var it = isTeam ? _teamActive : _playerActive;
            var pool = isTeam ? _teamPool : _playerPool;
            int rowCount = isTeam ? _teamActiveRows : _playerActiveRows;
            DateTime since = isTeam ? _teamActiveSinceUtc : _playerActiveSinceUtc;
            if (it == null || pool == null) return false;
            for (int pass = 0; pass < MaxUpdatePassesPerAttempt; pass++)
            {
                try
                {
                    long us0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    _bindings.Update();
                    _updateTicksSw += System.Diagnostics.Stopwatch.GetTimestamp() - us0;
                    _manualUpdateCalls++;
                    _updateAttempts++;
                    it.UpdateCalls++;
                    _diag["manualUpdateCalls"] = _manualUpdateCalls;
                    _diag["updateAttempts"] = _updateAttempts;
                }
                catch (Exception ex)
                {
                    _diag["manualUpdateError"] = ex.GetType().Name + ": " + ex.Message;
                    break;
                }
                long st0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var rows = pool.SnapshotRows(rowCount);
                _snapshotTicksSw += System.Diagnostics.Stopwatch.GetTimestamp() - st0;
                long rc0 = System.Diagnostics.Stopwatch.GetTimestamp();
                double settleAge = (DateTime.UtcNow - since).TotalMilliseconds;
                bool ready = RowsReady(isTeam, rows, it);
                _readyCheckTicksSw += System.Diagnostics.Stopwatch.GetTimestamp() - rc0;
                if (ready)
                {
                    _diag["updateMode"] = "manual-bindings-update";
                    _diag["manualUpdateWorks"] = true;
                    _updateMode = "manual-bindings-update";
                    if (it.UpdateCalls > _metricUpdateCallsMax) _metricUpdateCallsMax = it.UpdateCalls;
                    _diag["metricUpdateCallsMax"] = _metricUpdateCallsMax;
                    try
                    {
                        long freq = System.Diagnostics.Stopwatch.Frequency;
                        _diag["updateSwMs"] = (long)(_updateTicksSw * 1000 / freq);
                        _diag["snapshotSwMs"] = (long)(_snapshotTicksSw * 1000 / freq);
                        _diag["readyCheckSwMs"] = (long)(_readyCheckTicksSw * 1000 / freq);
                    }
                    catch { }
                    if (isTeam) _teamActive = null; else _playerActive = null;
                    CompleteMetric(it, rows);
                    return true;
                }
                if (settleAge >= PerMetricSettleTimeoutMs)
                {
                    if (it.UpdateCalls > _metricUpdateCallsMax) _metricUpdateCallsMax = it.UpdateCalls;
                    _diag["metricUpdateCallsMax"] = _metricUpdateCallsMax;
                    _partialReasons.Add((isTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " row fields did not settle before timeout");
                    if (isTeam) _teamActive = null; else _playerActive = null;
                    CompleteMetric(it, rows);
                    return true;
                }
                if (TickBudgetExhausted()) return false;
            }
            return false;
        }

        private static string PlayerStatText(Dictionary<string, object> row)
        {
            string stat = FirstScalar(GetStr(row, "StatValue"));
            if (!string.IsNullOrWhiteSpace(stat)) return stat;
            var fv = GetNum(row, "StatValueFloat");
            if (fv is double dv) return dv.ToString("0.00", CultureInfo.InvariantCulture);
            if (fv is float ff) return ff.ToString("0.00", CultureInfo.InvariantCulture);
            if (fv is long ll) return ll.ToString(CultureInfo.InvariantCulture);
            if (fv is int ii) return ii.ToString(CultureInfo.InvariantCulture);
            return "";
        }

        private bool RowsReady(bool isTeam, List<Dictionary<string, object>> rows, MetricItem it)
        {
            if (rows == null || rows.Count == 0) return false;
            if (isTeam)
            {
                bool formMetric = it.TypeId == 5 || it.TypeId == 6 || it.TypeId == 7;
                bool valueRequired = !formMetric;
                bool ctx1Required = !(formMetric || it.TypeId == 49);
                bool ctx2Required = !formMetric;
                foreach (var r in rows)
                {
                    string team = FirstScalar(GetStr(r, "Team.LeagueTableName"), GetStr(r, "Team.Name"));
                    if (string.IsNullOrWhiteSpace(team)) return false;
                    if (valueRequired)
                    {
                        string value = FirstScalar(GetStr(r, "StatValue.DisplayValue"), GetStr(r, "StatValue"));
                        if (string.IsNullOrWhiteSpace(value)) return false;
                    }
                    if (ctx1Required)
                    {
                        string ctx1 = FirstScalar(GetStr(r, "ContextStatValue1.DisplayValue"), GetStr(r, "ContextStatValue1"));
                        if (string.IsNullOrWhiteSpace(ctx1)) return false;
                    }
                    if (ctx2Required)
                    {
                        string ctx2 = FirstScalar(GetStr(r, "ContextStatValue2.DisplayValue"), GetStr(r, "ContextStatValue2"));
                        if (string.IsNullOrWhiteSpace(ctx2)) return false;
                    }
                }
                return true;
            }
            foreach (var r in rows)
            {
                string player = FirstScalar(GetStr(r, "Player.Name"));
                string uid = FirstScalar(GetStr(r, "Player.UniqueId"));
                string nation = FirstScalar(GetStr(r, "Player.Nation.Name"));
                string playingPosition = FirstScalar(GetStr(r, "Player.PositionCombinedString"));
                string team = FirstScalar(GetStr(r, "Team.LeagueTableName"));
                string stat = PlayerStatText(r);
                string ctx1 = FirstScalar(GetStr(r, "ContextStatValue1"));
                string ctx2 = FirstScalar(GetStr(r, "ContextStatValue2"));
                if (string.IsNullOrWhiteSpace(team) || string.IsNullOrWhiteSpace(stat) ||
                    string.IsNullOrWhiteSpace(ctx1) || string.IsNullOrWhiteSpace(ctx2)) return false;
                if (string.IsNullOrWhiteSpace(player) && string.IsNullOrWhiteSpace(uid) && string.IsNullOrWhiteSpace(nation))
                {
                    // Native entries with no player identity; allow a pass-count grace
                    // period so valid rows still propagating dynamic references are not
                    // mistaken for placeholders. These entries have no playing position.
                    if (it.UpdateCalls < PlaceholderGracePasses) return false;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(player) || string.IsNullOrWhiteSpace(uid) ||
                    string.IsNullOrWhiteSpace(nation) || string.IsNullOrWhiteSpace(playingPosition)) return false;
            }
            return true;
        }

        private void CompleteMetric(MetricItem it, List<Dictionary<string, object>> rows)
        {
            if (it == null) return;
            try
            {
                var table = BuildMetricTable(it, rows);
                if (table != null)
                {
                    _tables.Add(table);
                    if (it.IsTeam) _teamDone++; else _playerDone++;
                }
                else
                {
                    if (it.IsTeam) _teamFailed++; else _playerFailed++;
                }
            }
            finally
            {
                try { it.Query?.Cancel(); } catch { }
                _active.Remove(it);
            }
        }

        private bool StartMetric(MetricItem it)
        {
            try
            {
                it.StartedUtc = DateTime.UtcNow;
                it.ListKey = it.IsTeam ? "TeamStats.Teams" : "PlayerStats.Players";
                var fields = new List<BindingFieldSpec>
                {
                    new BindingFieldSpec { Key = it.ListKey, Path = "t." + it.ListKey },
                    new BindingFieldSpec { Key = "Long", Path = it.IsTeam ? "t.TeamStats.StatValueHeaderLong" : "t.PlayerStats.StatValueHeaderLong" },
                    new BindingFieldSpec { Key = "Short", Path = it.IsTeam ? "t.TeamStats.StatValueHeader" : "t.PlayerStats.StatValueHeader" },
                    new BindingFieldSpec { Key = "Ctx1", Path = it.IsTeam ? "t.TeamStats.ContextStatValueHeader1" : "t.PlayerStats.ContextStatValueHeader1" },
                    new BindingFieldSpec { Key = "Ctx2", Path = it.IsTeam ? "t.TeamStats.ContextStatValueHeader2" : "t.PlayerStats.ContextStatValueHeader2" }
                };
                var q = new BindingScopeQuery { StallMs = 0, DeepValues = false, KeepAlive = true };
                bool ok = q.Start(_bindings, _compPath, "t",
                    new Dictionary<string, object> { ["Type"] = it.TypeId, ["Stage"] = -1 }, fields, 120000);
                if (!ok) { it.Error = q.Error ?? "start failed"; return false; }
                it.Query = q;
                return true;
            }
            catch (Exception ex)
            {
                it.Error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private void FailItem(MetricItem it, string reason)
        {
            if (it == null) return;
            it.Error = reason ?? "failed";
            if (it.IsTeam) _teamFailed++; else _playerFailed++;
            _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " failed: " + it.Error);
            try { it.Query?.Cancel(); } catch { }
        }

        private DirectStatsTable BuildMetricTable(MetricItem it, List<Dictionary<string, object>> rows)
        {
            if (rows == null || rows.Count == 0)
            {
                _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " returned no rows");
                return null;
            }
            string longHeader = Clean(qValue(it, "Long"));
            string shortHeader = Clean(qValue(it, "Short"));
            string ctxHeader1 = Clean(qValue(it, "Ctx1"));
            string ctxHeader2 = Clean(qValue(it, "Ctx2"));
            string metricLabel = FirstNonEmpty(longHeader, shortHeader);
            if (string.IsNullOrEmpty(metricLabel)) metricLabel = "Metric " + it.TypeId.ToString(CultureInfo.InvariantCulture);
            string valueHeader = FirstNonEmpty(shortHeader, longHeader);
            if (string.IsNullOrEmpty(ctxHeader1) || string.IsNullOrEmpty(ctxHeader2))
                _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric '" + metricLabel + "' missing context header(s) from reference list");
            if (it.IsTeam)
            {
                var table = new DirectStatsTable
                {
                    TableName = "team_stats",
                    SectionLabel = metricLabel,
                    MetricLabel = metricLabel,
                    MetricSource = "binding:comp.TeamStats[Type=" + it.TypeId.ToString(CultureInfo.InvariantCulture) + ";Stage=-1]",
                    ValueHeader = valueHeader,
                    ContextHeader1 = ctxHeader1,
                    ContextHeader2 = ctxHeader2,
                    HeaderLabels = new List<string> { "Pos.", "Team", valueHeader, ctxHeader1, ctxHeader2, "League Pos" },
                    SectionHeaders = "Pos.|Team|" + valueHeader + "|" + ctxHeader1 + "|" + ctxHeader2 + "|League Pos",
                    ListPath = "direct:comp.TeamStats[Type=" + it.TypeId.ToString(CultureInfo.InvariantCulture) + "]",
                    SourceTypeId = it.TypeId,
                    SourceRowCount = it.RowCount
                };
                int lastRank = 0;
                int missingName = 0, missingValue = 0, missingLeaguePos = 0;
                foreach (var r in rows)
                {
                    string team = FirstScalar(GetStr(r, "Team.LeagueTableName"), GetStr(r, "Team.Name"));
                    string posDisplay = FirstScalar(GetStr(r, "Position.DisplayValue"), GetStr(r, "Position.ShortString"), GetStr(r, "Position.Text"), GetStr(r, "Position.Value"), GetStr(r, "Position"));
                    int rank = ResolveRank(posDisplay, lastRank, out bool rankWasFilled);
                    if (rank > 0) lastRank = rank;
                    string value = FirstScalar(GetStr(r, "StatValue.DisplayValue"), GetStr(r, "StatValue.ShortString"), GetStr(r, "StatValue.Text"), GetStr(r, "StatValue.Value"), GetStr(r, "StatValue"));
                    string ctx1 = FirstScalar(GetStr(r, "ContextStatValue1.DisplayValue"), GetStr(r, "ContextStatValue1.ShortString"), GetStr(r, "ContextStatValue1.Text"), GetStr(r, "ContextStatValue1.Value"), GetStr(r, "ContextStatValue1"));
                    string ctx2 = FirstScalar(GetStr(r, "ContextStatValue2.DisplayValue"), GetStr(r, "ContextStatValue2.ShortString"), GetStr(r, "ContextStatValue2.Text"), GetStr(r, "ContextStatValue2.Value"), GetStr(r, "ContextStatValue2"));
                    bool formHeader = ctxHeader1.IndexOf("form", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      ctxHeader2.IndexOf("form", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                      valueHeader.IndexOf("form", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (formHeader && (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(ctx1) || string.IsNullOrWhiteSpace(ctx2)))
                    {
                        _formGapCount++;
                        if (_formGaps.Count < 12 && _formGaps.Count < _formGapCount)
                        {
                            _formGaps.Add(new Dictionary<string, object>
                            {
                                ["type"] = it.TypeId, ["metric"] = metricLabel, ["valueHeader"] = valueHeader,
                                ["ctx1Header"] = ctxHeader1, ["ctx2Header"] = ctxHeader2,
                                ["sample"] = new Dictionary<string, object>(r, StringComparer.Ordinal)
                            });
                        }
                    }
                    string tablePositionStr = GetStr(r, "TablePosition");
                    int? leaguePos = AsInt(tablePositionStr);
                    if (string.IsNullOrWhiteSpace(team)) missingName++;
                    bool formMetric = metricLabel.IndexOf("form", StringComparison.OrdinalIgnoreCase) >= 0 && string.IsNullOrWhiteSpace(value);
                    if (string.IsNullOrWhiteSpace(value) && !formMetric)
                    {
                        missingValue++;
                        if (_fieldGaps.Count < 16)
                        {
                            Dictionary<string, object> sample = null;
                            if (table.Rows.Count > 0) sample = new Dictionary<string, object>(r, StringComparer.Ordinal);
                            _fieldGaps.Add(new Dictionary<string, object>
                            {
                                ["kind"] = "team", ["type"] = it.TypeId, ["metric"] = metricLabel,
                                ["missingValue"] = true, ["sample"] = sample
                            });
                        }
                    }
                    if (!leaguePos.HasValue) missingLeaguePos++;
                    table.Rows.Add(new Dictionary<string, object>
                    {
                        ["team"] = team,
                        ["position"] = rank > 0 ? (object)rank : null,
                        ["value"] = value,
                        ["context_value"] = ctx1,
                        ["context_value_2"] = ctx2,
                        ["league_position"] = leaguePos.HasValue ? (object)leaguePos.Value : null
                    });
                }
                _missingTeamNameRows += missingName;
                _missingTeamValueRows += missingValue;
                return table;
            }
            else
            {
                var table = new DirectStatsTable
                {
                    TableName = "player_stats",
                    SectionLabel = metricLabel,
                    MetricLabel = metricLabel,
                    MetricSource = "binding:comp.PlayerStats[Type=" + it.TypeId.ToString(CultureInfo.InvariantCulture) + ";Stage=-1]",
                    ValueHeader = valueHeader,
                    ContextHeader1 = ctxHeader1,
                    ContextHeader2 = ctxHeader2,
                    HeaderLabels = new List<string> { "Pos", "Player", "Team", "Nation", valueHeader, ctxHeader1, ctxHeader2 },
                    SectionHeaders = "Pos|Player|Team|Nation|" + valueHeader + "|" + ctxHeader1 + "|" + ctxHeader2,
                    ListPath = "direct:comp.PlayerStats[Type=" + it.TypeId.ToString(CultureInfo.InvariantCulture) + "]",
                    SourceTypeId = it.TypeId,
                    SourceRowCount = it.RowCount
                };
                int lastRank = 0;
                int missingName = 0, missingValue = 0;
                foreach (var r in rows)
                {
                    string player = FirstScalar(GetStr(r, "Player.Name"));
                    string uid = FirstScalar(GetStr(r, "Player.UniqueId"));
                    string nation = FirstScalar(GetStr(r, "Player.Nation.Name"), GetStr(r, "Player.Nation.ThreeLetterName"));
                    if (string.IsNullOrWhiteSpace(player) && string.IsNullOrWhiteSpace(uid))
                    {
                        _skippedPlaceholderPlayerRows++;
                        continue;
                    }
                    string team = FirstScalar(GetStr(r, "Team.LeagueTableName"), GetStr(r, "Team.Name"));
                    string posDisplay = FirstScalar(GetStr(r, "Position"));
                    int rank = ResolveRank(posDisplay, lastRank, out bool rankWasFilled);
                    if (rank > 0) lastRank = rank;
                    string stat = PlayerStatText(r);
                    string ctx1 = FirstScalar(GetStr(r, "ContextStatValue1"));
                    string ctx2 = FirstScalar(GetStr(r, "ContextStatValue2"));
                    string playerPosition = FirstScalar(GetStr(r, "Player.PositionCombinedString"));
                    if (string.IsNullOrWhiteSpace(player)) missingName++;
                    if (string.IsNullOrWhiteSpace(stat)) missingValue++;
                    table.Rows.Add(new Dictionary<string, object>
                    {
                        ["player"] = player,
                        ["uid"] = uid,
                        ["player_position"] = playerPosition,
                        ["team"] = team,
                        ["nation"] = nation,
                        ["position"] = rank > 0 ? (object)rank : null,
                        ["statvalue"] = stat,
                        ["context_value_1"] = ctx1,
                        ["context_value_2"] = ctx2
                    });
                }
                _missingPlayerNameRows += missingName;
                _missingPlayerValueRows += missingValue;
                return table;
            }
        }

        private static readonly string[] TeamRowPaths =
        {
            "Team.LeagueTableName", "Team.Name", "TablePosition",
            "Position.DisplayValue", "Position",
            "StatValue.DisplayValue", "StatValue",
            "ContextStatValue1.DisplayValue", "ContextStatValue1",
            "ContextStatValue2.DisplayValue", "ContextStatValue2"
        };

        private static readonly string[] PlayerRowPaths =
        {
            "Player.Name", "Player.UniqueId", "Player.Nation.Name", "Player.PositionCombinedString",
            "Team.LeagueTableName", "Position", "StatValue", "ContextStatValue1", "ContextStatValue2"
        };

        private static int ResolveRank(string display, int previousRank, out bool filled)
        {
            filled = false;
            if (string.IsNullOrWhiteSpace(display)) return 0;
            string s = display.Trim();
            if (s == "=" || s == "-" || s == "—") { filled = previousRank > 0; return previousRank; }
            if (s.StartsWith("=", StringComparison.Ordinal)) s = s.Substring(1).Trim();
            if (IsOrdinalString(s)) return ParseOrdinal(s, out filled);
            var n = AsInt(s);
            if (n.HasValue && n.Value > 0) { filled = true; return n.Value; }
            filled = false;
            return 0;
        }

        private static bool IsOrdinalString(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            string t = s.Trim().ToLowerInvariant();
            if (t.Length < 3 || t.Length > 9) return false;
            int cut = t.Length - 2;
            string suffix = t.Substring(cut);
            if (suffix != "st" && suffix != "nd" && suffix != "rd" && suffix != "th") return false;
            for (int i = 0; i < cut; i++) if (t[i] < '0' || t[i] > '9') return false;
            return int.TryParse(t.Substring(0, cut), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0;
        }

        private static int ParseOrdinal(string s, out bool filled)
        {
            filled = false;
            if (string.IsNullOrWhiteSpace(s)) return 0;
            string t = s.Trim().ToLowerInvariant();
            if (t == "=") { filled = false; return 0; }
            if (t.StartsWith("=", StringComparison.Ordinal)) t = t.Substring(1).Trim();
            if (t.Length >= 3)
            {
                int cut = t.Length - 2;
                if (int.TryParse(t.Substring(0, cut), NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0)
                {
                    filled = true;
                    return n;
                }
            }
            if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct) && direct > 0)
            {
                filled = true;
                return direct;
            }
            return 0;
        }

        private static int? AsInt(object v)
        {
            if (v == null) return null;
            try
            {
                if (v is int i) return i;
                if (v is long l) return l >= int.MinValue && l <= int.MaxValue ? (int?)l : null;
                if (v is double d && double.IsFinite(d)) return (int)Math.Round(d);
                if (v is float f && float.IsFinite(f)) return (int)Math.Round(f);
                string s = Convert.ToString(v, CultureInfo.InvariantCulture);
                if (string.IsNullOrWhiteSpace(s)) return null;
                s = s.Trim();
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)) return n;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) && double.IsFinite(dd)) return (int)Math.Round(dd);
            }
            catch { }
            return null;
        }

        private static string qValue(MetricItem it, string key)
        {
            try
            {
                if (it?.Query?.Values != null && it.Query.Values.TryGetValue(key, out var v) && v != null)
                    return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            catch { }
            return "";
        }

        private static string Clean(string s)
        {
            s = BindingQuery.CleanString(s) ?? "";
            return s.Trim();
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null) return "";
            foreach (var v in values)
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            return "";
        }

        private static string FirstScalar(params string[] values)
        {
            if (values == null) return "";
            foreach (var v in values)
            {
                if (string.IsNullOrWhiteSpace(v)) continue;
                string t = v.Trim();
                if (t.StartsWith("SI.", StringComparison.Ordinal) || t.StartsWith("FM.", StringComparison.Ordinal) ||
                    t.StartsWith("System.", StringComparison.Ordinal) || t.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                return t;
            }
            return "";
        }

        private static object GetIntObject(object v)
        {
            var n = AsInt(v);
            return n.HasValue ? (object)n.Value : null;
        }

        private static string GetStr(Dictionary<string, object> row, string path)
        {
            if (row == null || !row.TryGetValue(path, out var v) || v == null) return null;
            if (v is string s) return Clean(s);
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static object GetNum(Dictionary<string, object> row, string path)
        {
            if (row == null || !row.TryGetValue(path, out var v) || v == null) return null;
            if (v is int || v is long || v is double || v is float) return v;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)) return d;
            return null;
        }

        private static TypedValue SafeItem(Il2CppSystem.Collections.Generic.List<TypedValue> list, int index)
        {
            try { return list != null && index >= 0 && index < list.Count ? list[index] : null; } catch { return null; }
        }

        private Il2CppSystem.Collections.Generic.List<TypedValue> ExtractTypedList(BindingScopeQuery q, string key, out string error)
        {
            error = null;
            try
            {
                var node = q?.GetFieldNode(key);
                if (node == null) { error = "node missing"; return null; }
                if (BindingQuery.TryGetTypedValueList(node.Value, out var list, out error)) return list;
                return null;
            }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; return null; }
        }

        private List<int> ExtractIntList(BindingScopeQuery q, string key)
        {
            try
            {
                var list = ExtractTypedList(q, key, out _);
                if (list == null) return null;
                var result = new List<int>();
                for (int i = 0; i < list.Count; i++)
                {
                    TypedValue item = null;
                    try { item = list[i]; } catch { }
                    if (item == null) continue;
                    object v = BindingQuery.TypedValueToObject(item);
                    int? n = AsInt(v);
                    if (n.HasValue) result.Add(n.Value);
                }
                return result;
            }
            catch { return null; }
        }

        private RootQuery FindRoot(string name)
        {
            foreach (var r in _roots) if (string.Equals(r.Name, name, StringComparison.Ordinal)) return r;
            return null;
        }

        private void FinalizeAndCleanup(DateTime now)
        {
            if (Done) return;
            if (!_finishComputed)
            {
                _finishComputed = true;
                foreach (var it in _active)
                {
                    if (it.IsTeam) _teamFailed++; else _playerFailed++;
                    _partialReasons.Add((it.IsTeam ? "team_stats" : "player_stats") + ": metric type " + it.TypeId.ToString(CultureInfo.InvariantCulture) + " interrupted");
                    try { it.Query?.Cancel(); } catch { }
                }
                _active.Clear();
                _teamActive = null;
                _playerActive = null;
                try { _playerPool?.Cleanup(); } catch { }
                try { _teamPool?.Cleanup(); } catch { }
                if (_queue.Count > 0)
                {
                    _partialReasons.Add("team_stats/player_stats: " + _queue.Count.ToString(CultureInfo.InvariantCulture) + " remaining metric(s) were not started");
                }
                if (!_xgDone)
                {
                    try { _xgRows?.Cleanup(); } catch { }
                    _xgRows = null;
                    _partialReasons.Add("direct xG rows did not finish");
                }
                foreach (var r in _roots) { try { r.Query?.Cancel(); } catch { } }
                foreach (var c in _categoryQueries) { try { c.Query?.Cancel(); } catch { } }
                _diag["elapsedMs"] = (long)(now - _startedUtc).TotalMilliseconds;
                _diag["teamTypesExpected"] = _teamExpected;
                _diag["teamTypesCaptured"] = _teamDone;
                _diag["teamTypesFailed"] = _teamFailed;
                _diag["playerTypesExpected"] = _playerExpected;
                _diag["playerTypesCaptured"] = _playerDone;
                _diag["playerTypesFailed"] = _playerFailed;
                _diag["missingTeamNameRows"] = _missingTeamNameRows;
                _diag["missingTeamValueRows"] = _missingTeamValueRows;
                _diag["missingPlayerNameRows"] = _missingPlayerNameRows;
                _diag["missingPlayerValueRows"] = _missingPlayerValueRows;
                _diag["skippedPlaceholderPlayerRows"] = _skippedPlaceholderPlayerRows;
                _diag["fieldGaps"] = new List<object>(_fieldGaps);
                _diag["formGapCount"] = _formGapCount;
                _diag["formGaps"] = new List<object>(_formGaps);
                _diag["updateMode"] = _updateMode;
                if (_missingTeamNameRows > 0) _partialReasons.Add("team_stats: " + _missingTeamNameRows.ToString(CultureInfo.InvariantCulture) + " row(s) across metrics had no team name");
                if (_missingTeamValueRows > 0) _partialReasons.Add("team_stats: " + _missingTeamValueRows.ToString(CultureInfo.InvariantCulture) + " row(s) across metrics had no stat value");
                if (_missingPlayerNameRows > 0) _partialReasons.Add("player_stats: " + _missingPlayerNameRows.ToString(CultureInfo.InvariantCulture) + " row(s) across metrics had no player name");
                if (_missingPlayerValueRows > 0) _partialReasons.Add("player_stats: " + _missingPlayerValueRows.ToString(CultureInfo.InvariantCulture) + " row(s) across metrics had no stat value");
                if (_teamExpected > 0)
                {
                    if (_teamDone < _teamExpected) _partialReasons.Add("team_stats: captured " + _teamDone.ToString(CultureInfo.InvariantCulture) + " of " + _teamExpected.ToString(CultureInfo.InvariantCulture) + " metrics from internal reference");
                }
                if (_playerExpected > 0)
                {
                    if (_playerDone < _playerExpected) _partialReasons.Add("player_stats: captured " + _playerDone.ToString(CultureInfo.InvariantCulture) + " of " + _playerExpected.ToString(CultureInfo.InvariantCulture) + " metrics from internal reference");
                }
                _outcome = BuildOutcome();
            }
            Done = true;
        }

        private DirectStatsOutcome BuildOutcome()
        {
            var o = new DirectStatsOutcome
            {
                Tables = new List<DirectStatsTable>(_tables),
                PartialReasons = new List<string>(_partialReasons),
                Diagnostics = new Dictionary<string, object>(_diag),
                TeamMetricsExpected = _teamExpected,
                TeamMetricsCaptured = _teamDone,
                PlayerMetricsExpected = _playerExpected,
                PlayerMetricsCaptured = _playerDone,
                XgCaptured = _xgDone,
                Completed = _phase == Phase.Finished && _queue.Count == 0 && _active.Count == 0
            };
            return o;
        }

        public void Cancel()
        {
            if (Done) return;
            foreach (var it in _active)
            {
                try { it.Query?.Cancel(); } catch { }
            }
            _active.Clear();
            _teamActive = null;
            _playerActive = null;
            try { _playerPool?.Cleanup(); } catch { }
            try { _teamPool?.Cleanup(); } catch { }
            try { _xgRows?.Cleanup(); } catch { }
            _xgRows = null;
            foreach (var r in _roots) { try { r.Query?.Cancel(); } catch { } }
            foreach (var c in _categoryQueries) { try { c.Query?.Cancel(); } catch { } }
            _finishComputed = true;
            _outcome = BuildOutcome();
            Done = true;
        }

        private static string FindCompPath(IReadOnlyNode root)
        {
            var stack = new Stack<(IReadOnlyNode node, string path, int depth)>();
            var top = new List<IReadOnlyNode>();
            try
            {
                var first = root.FirstChild; int g = 0;
                while (first != null && g++ < 20000) { top.Add(first); try { first = first.NextSibling; } catch { break; } }
            }
            catch { }
            for (int i = top.Count - 1; i >= 0; i--) stack.Push((top[i], "", 1));
            string best = null;
            int bestScore = int.MinValue;
            int visited = 0;
            while (stack.Count > 0 && visited++ < 60000)
            {
                var (node, parentPath, depth) = stack.Pop();
                if (node == null) continue;
                string name = "";
                try { name = node.Name ?? ""; } catch { }
                string path = string.IsNullOrEmpty(name) ? parentPath : (string.IsNullOrEmpty(parentPath) ? name : parentPath + "." + name);
                if (name == "comp")
                {
                    object v = null; try { v = BindingQuery.ReadNodeValue(node); } catch { }
                    if (string.Equals(v as string, "FM.UI.CompReference", StringComparison.Ordinal))
                    {
                        int score = 0;
                        if (path.IndexOf("site-variables1", StringComparison.OrdinalIgnoreCase) >= 0) score += 10000;
                        try { score += node.ChildCount * 10; } catch { }
                        if (path.IndexOf("PlayerStatsContent2", StringComparison.OrdinalIgnoreCase) >= 0) score -= 5000;
                        if (score > bestScore) { bestScore = score; best = path; }
                    }
                }
                if (depth >= 20) continue;
                var children = new List<IReadOnlyNode>();
                try
                {
                    var c = node.FirstChild; int cg = 0;
                    while (c != null && cg++ < 1024) { children.Add(c); try { c = c.NextSibling; } catch { break; } }
                }
                catch { }
                for (int i = children.Count - 1; i >= 0; i--) stack.Push((children[i], path, depth + 1));
            }
            return best;
        }

        private static string Append(string current, string add)
        {
            if (string.IsNullOrEmpty(add)) return current ?? "";
            return string.IsNullOrEmpty(current) ? add : current + "; " + add;
        }
    }
}
