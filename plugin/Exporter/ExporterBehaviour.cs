using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DataDerby.Exporter.Binding;
using DataDerby.Exporter.Capture;
using DataDerby.Exporter.Core;
using UnityEngine;

namespace DataDerby.Exporter
{
    /// <summary>
    /// The single frame hook/pump. All Unity/IL2CPP/binding access stays here
    /// and in helpers it calls on the main thread. Heavy writes run in ExportWorker.
    /// </summary>
    public class ExporterBehaviour : MonoBehaviour
    {
        private enum PumpState { Idle, Capturing, WaitingWorker }

        private bool _initialized;
        private ExporterPreset _preset;
        private string _presetSource = "";
        private string _presetError;
        private ExportWorker _worker;

        private PumpState _state = PumpState.Idle;
        private TableCaptureSession _captureSession;
        private CompetitionCaptureSession _competitionSession;
        private string _activeResultId;
        private string _activeKind;
        private string _waitingKey;

        private CommandSpoolPoller _commandPoller;
        private bool _pendingSquad;
        private DateTime _pendingSquadDeadlineUtc;
        private DateTime _pendingSquadNextPollUtc;
        private string _pendingSquadResultId;
        private string _pendingSquadLastError;
        private string _lastMatchId;
        private string _lastError = "";
        private bool _loggedInit;
        private bool _isQuitting;
        private ContextualButtons _contextButtons;
        private string _uiLastMessage = "Ready";
        private DateTime _uiLastMessageUtc = DateTime.UtcNow;
        private string _uiLastResultKind = "";
        private bool _uiLastResultOk;
        private DateTime _uiLastResultAt = DateTime.MinValue;
        private string _uiLastResultFile = "";
        private List<string> _uiLastResultFiles = new List<string>();
        private string _uiLastResultSaveName = "";
        private bool _uiLastResultPartial;
        private string _uiLastResultRows = "";
        private int _uiProgress;
        private string _uiStage = "";
        private DateTime _progressStartedUtc = DateTime.MinValue;
        private int _loggedBucket;
        private string _loggedStage = "";

        internal bool UiBusy => _state != PumpState.Idle;
        internal string UiLastMessage => _uiLastMessage;
        internal string UiLastResultKind => _uiLastResultKind;
        internal bool UiLastResultOk => _uiLastResultOk;
        internal DateTime UiLastResultAt => _uiLastResultAt;
        internal string UiLastResultFile => _uiLastResultFile;
        internal List<string> UiLastResultFiles => _uiLastResultFiles ?? new List<string>();
        internal string UiLastResultSaveName => _uiLastResultSaveName;
        internal bool UiLastResultPartial => _uiLastResultPartial;
        internal string UiLastResultRows => _uiLastResultRows;
        internal int UiProgress => _uiProgress;
        internal string UiStage => _uiStage ?? "";
        internal long UiElapsedMs => _progressStartedUtc == DateTime.MinValue
            ? 0
            : Math.Max(0, (long)(DateTime.UtcNow - _progressStartedUtc).TotalMilliseconds);
        internal string UiDataDirectory => ExporterSettings.DataDirectory ?? "";
        internal string UiExportRoot => ExporterSettings.ExportRoot ?? "";

        private static readonly string[] SquadPanelTokens =
            { "TeamSquadReport", "SquadScreen", "TeamSquadTableCard", "TeamSquadViewCard" };

        public ExporterBehaviour(IntPtr ptr) : base(ptr) { }

        private void Start()
        {
            Initialize();
        }

        private void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                _preset = PresetLoader.Load(out _presetSource, out _presetError);
                _worker = new ExportWorker();
                _worker.Start();
                _commandPoller = new CommandSpoolPoller();
                _commandPoller.Start();
                // Match hooks are intentionally not installed: this is a CSV-only build
                // and match capture/export is rejected. Startup remains fail-open.
                if (ExporterSettings.ShowContextButtons) _contextButtons = new ContextualButtons();
                PlainLog.Info("behaviour", "initialized presetSource=" + (_presetSource ?? "") +
                    " presetOk=" + (_preset != null) +
                    " hooks=disabled" +
                    " noop=" + BindingQuery.NoopKind);
                try
                {
                    ExporterPlugin.Logger?.LogInfo("[dataderby-exporter] ready (preset=" + (_preset != null ? "ok" : "missing") +
                        " hooks=disabled)");
                }
                catch { }
                _loggedInit = true;
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;
                PlainLog.Error("behaviour", "initialize failed (fail-open): " + _lastError, ex);
                try { ExporterPlugin.Logger?.LogError("[dataderby-exporter] initialize failed (fail-open): " + ex); } catch { }
            }
        }

        private void Update()
        {
            if (!_initialized) return;
            try
            {
                DrainWorkerOutcomes();

                if (_state == PumpState.Capturing && _competitionSession != null)
                {
                    if (!_competitionSession.Done) _competitionSession.Tick();
                    if (_competitionSession.Done) FinishCompetitionCapture();
                }
                else if (_state == PumpState.Capturing && _captureSession != null)
                {
                    if (!_captureSession.Done) _captureSession.Tick();
                    if (_captureSession.Done) FinishTableCapture();
                }

                if (_state == PumpState.Idle)
                {
                    CheckPendingSquad();
                }

                // Command spool is scanned off-thread at PollMs; one file per poll.
                // If busy we still consume the file and return BUSY so commands do not pile up.
                ProcessPolledCommands();
                RefreshProgress();
                _contextButtons?.Tick(this);
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;
                PlainLog.Error("pump", "update failed (fail-open): " + ex.Message, ex);
            }
        }

        /// <summary>Called from a contextual in-game button (or tests) on the main thread.</summary>
        internal void TriggerUiCommand(string kind)
        {
            if (UiBusy)
            {
                _uiLastMessage = "Busy: " + (_activeKind ?? "export") + " in progress";
                _uiLastMessageUtc = DateTime.UtcNow;
                return;
            }
            string k = (kind ?? "").Trim().ToLowerInvariant();
            if (k != "squad" && k != "players" && k != "competition" && k != "match" && k != "status")
            {
                _uiLastMessage = "Unknown: " + k;
                return;
            }
            string id = ResultWriter.NewId("ui-" + k);
            _uiLastMessage = (k == "status" ? "Checking status..." : "Requested " + k + "...");
            _uiLastMessageUtc = DateTime.UtcNow;
            ExecuteCommand(new SpoolCommand { Id = id, Kind = k, Options = new Dictionary<string, object>() });
        }

        private void OnDestroy()
        {
            _isQuitting = true;
            try { _contextButtons?.Detach(); } catch { }
            try { _competitionSession?.Cancel(); } catch { }
            try { _captureSession?.Cancel(); } catch { }
            try { _commandPoller?.Stop(); } catch { }
            try { _worker?.Stop(); } catch { }
            try { ResultWriter.Flush(1500); } catch { }
            PlainLog.Info("behaviour", "destroyed");
            try { PlainLog.Flush(1500); } catch { }
        }

        // ------------------------------------------------------------ command spool

        private void ProcessPolledCommands()
        {
            if (_commandPoller == null) return;
            PolledCommandFile polled;
            while (_commandPoller.TryTake(out polled))
            {
                if (polled != null) HandlePolledCommand(polled);
            }
        }

        private void HandlePolledCommand(PolledCommandFile polled)
        {
            if (polled == null) return;
            string file = polled.FilePath;
            string text = polled.Text;
            try
            {
                SpoolCommand cmd;
                try
                {
                    cmd = JsonUtil.Deserialize<SpoolCommand>(text);
                    if (cmd == null) throw new InvalidDataException("command JSON was null");
                }
                catch (Exception ex)
                {
                    string badId = Path.GetFileNameWithoutExtension(file);
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = string.IsNullOrWhiteSpace(badId) ? ResultWriter.NewId("cmd") : badId,
                        Kind = "unknown",
                        Code = "INVALID_COMMAND",
                        Message = "Invalid command JSON: " + ex.GetType().Name + ": " + ex.Message,
                        Diagnostics = new Dictionary<string, object> { ["sourceFile"] = Path.GetFileName(file) }
                    });
                    return;
                }

                if (string.IsNullOrWhiteSpace(cmd.Id)) cmd.Id = ResultWriter.NewId("cmd");
                string kind = (cmd.Kind ?? "").Trim().ToLowerInvariant();
                cmd.Kind = kind;

                if (_state != PumpState.Idle)
                {
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = cmd.Id,
                        Kind = kind,
                        Code = "BUSY",
                        Message = "Exporter is busy (" + _state + "); retry when idle.",
                        Diagnostics = new Dictionary<string, object> { ["state"] = _state.ToString() }
                    });
                    return;
                }

                ExecuteCommand(cmd);
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;
                PlainLog.Error("commands", "command handling failed: " + ex.Message, ex);
            }
        }

        private void ExecuteCommand(SpoolCommand cmd)
        {
            string kind = cmd.Kind ?? "";
            if (kind == "status")
            {
                WriteResult(new CommandResult
                {
                    Ok = true,
                    Id = cmd.Id,
                    Kind = kind,
                    Diagnostics = BuildStatusDiagnostics()
                });
                return;
            }
            if (kind == "probe")
            {
                RunProbe(cmd);
                return;
            }
            if (kind == "squad" || kind == "competition" || kind == "players")
            {
                ResetProgress("Starting");
                if (_preset == null)
                {
                    FailProgress();
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = cmd.Id,
                        Kind = kind,
                        Code = "PRESET_MISSING",
                        Message = _presetError ?? "Exporter preset not loaded.",
                        Diagnostics = new Dictionary<string, object> { ["presetSource"] = _presetSource }
                    });
                    return;
                }
                if (kind == "competition")
                {
                    var cs = new CompetitionCaptureSession();
                    bool cok = false;
                    ExportProgress.Report(2, "Capturing");
                    try { cok = cs.Start(cmd.Id, _preset); }
                    catch (Exception ex)
                    {
                        cs.ErrorCode = "CAPTURE_START_FAILED";
                        cs.ErrorMessage = ex.GetType().Name + ": " + ex.Message;
                    }
                    if (!cok)
                    {
                        FailProgress();
                        WriteResult(new CommandResult
                        {
                            Ok = false,
                            Id = cmd.Id,
                            Kind = kind,
                            Code = cs.ErrorCode ?? "CAPTURE_FAILED",
                            Message = cs.ErrorMessage ?? "Competition capture could not start.",
                            Diagnostics = cs.BuildDiagnosticsForResult()
                        });
                        return;
                    }
                    _competitionSession = cs;
                    _activeResultId = cmd.Id;
                    _activeKind = kind;
                    _state = PumpState.Capturing;
                    PlainLog.Info("capture", "panel detected kind=" + kind + " panels=[" + (cs.PanelId ?? "") + "] resultId=" + cmd.Id);
                    PlainLog.Info("capture", "capture started kind=" + kind + " table=" + (cs.TableName ?? "") +
                        " panel=" + (cs.PanelId ?? "") + " resultId=" + cmd.Id);
                    return;
                }
                var session = new TableCaptureSession();
                bool ok = false;
                ExportProgress.Report(2, "Capturing");
                try { ok = session.Start(kind, _preset, cmd.Id, kind == TableCaptureSession.KindSquad ? _lastMatchId : null); }
                catch (Exception ex)
                {
                    session.ErrorCode = "CAPTURE_START_FAILED";
                    session.ErrorMessage = ex.GetType().Name + ": " + ex.Message;
                }
                if (!ok)
                {
                    FailProgress();
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = cmd.Id,
                        Kind = kind,
                        Code = session.ErrorCode ?? "CAPTURE_FAILED",
                        Message = session.ErrorMessage ?? "Capture could not start.",
                        Diagnostics = session.BuildDiagnosticsForResult()
                    });
                    return;
                }
                _captureSession = session;
                _activeResultId = cmd.Id;
                _activeKind = kind;
                _state = PumpState.Capturing;
                string panels = session.PanelIds != null && session.PanelIds.Count > 0
                    ? string.Join(",", session.PanelIds)
                    : "";
                PlainLog.Info("capture", "panel detected kind=" + kind + " panels=[" + panels + "] resultId=" + cmd.Id);
                PlainLog.Info("capture", "capture started kind=" + kind + " tables=" + DescribeCaptureTables(session, kind) +
                    " lists=" + (session.Lists != null ? session.Lists.Count : 0) +
                    " fields=" + CountCaptureFields(session, kind) +
                    " resultId=" + cmd.Id);
                return;
            }
            if (kind == "match")
            {
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = cmd.Id,
                    Kind = kind,
                    Code = "UNSUPPORTED_KIND",
                    Message = "Match capture is disabled. CSV exports are squad, competition and scouting (players)."
                });
                return;
            }
            WriteResult(new CommandResult
            {
                Ok = false,
                Id = cmd.Id,
                Kind = kind,
                Code = "UNKNOWN_COMMAND",
                Message = "Unknown command kind '" + kind + "'. Expected squad, competition, players, status or probe."
            });
        }

        // ------------------------------------------------------------ pending squad

        private void CheckPendingSquad()
        {
            if (MatchSession.TryConsumePendingSquad(out var requestedUtc))
            {
                if (ExporterSettings.AutoCaptureSquadAfterMatch)
                {
                    _pendingSquad = true;
                    _pendingSquadDeadlineUtc = DateTime.UtcNow.AddMinutes(30);
                    _pendingSquadNextPollUtc = DateTime.UtcNow;
                    _pendingSquadResultId = "auto-squad-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
                    _pendingSquadLastError = null;
                    PlainLog.Info("squad", "pending auto squad latch requestedUtc=" + requestedUtc.ToString("O", CultureInfo.InvariantCulture) +
                        " resultId=" + _pendingSquadResultId);
                }
            }

            if (!_pendingSquad) return;
            if (!ExporterSettings.AutoCaptureSquadAfterMatch)
            {
                _pendingSquad = false;
                return;
            }
            var now = DateTime.UtcNow;
            if (now > _pendingSquadDeadlineUtc)
            {
                _pendingSquad = false;
                PlainLog.Warn("squad", "pending auto squad timed out after 30 minutes; request cleared");
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = _pendingSquadResultId ?? ("auto-squad-" + now.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)),
                    Kind = "squad",
                    Code = "AUTO_SQUAD_TIMEOUT",
                    Message = "Squad panel did not become ready within 30 minutes after full time.",
                    Diagnostics = new Dictionary<string, object> { ["lastError"] = _pendingSquadLastError }
                });
                return;
            }
            if (_state != PumpState.Idle) return;
            if (now < _pendingSquadNextPollUtc) return;
            _pendingSquadNextPollUtc = now.AddMilliseconds(500); // twice per second only while pending

            if (_preset == null)
            {
                _pendingSquad = false;
                PlainLog.Warn("squad", "pending auto squad cancelled: preset missing");
                return;
            }

            string readinessError;
            bool ready = IsSquadPanelReady(out readinessError);
            if (!ready)
            {
                if (!string.Equals(_pendingSquadLastError, readinessError, StringComparison.Ordinal))
                {
                    _pendingSquadLastError = readinessError;
                    PlainLog.Info("squad", "waiting for squad panel: " + (readinessError ?? "not ready"));
                }
                return;
            }

            string resultId = _pendingSquadResultId ?? ("auto-squad-" + now.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture));
            var session = new TableCaptureSession();
            bool ok = false;
            ResetProgress("Starting");
            ExportProgress.Report(2, "Capturing");
            try { ok = session.Start(TableCaptureSession.KindSquad, _preset, resultId, _lastMatchId); }
            catch (Exception ex)
            {
                session.ErrorCode = "CAPTURE_START_FAILED";
                session.ErrorMessage = ex.GetType().Name + ": " + ex.Message;
            }
            if (!ok)
            {
                FailProgress();
                string err = (session.ErrorCode ?? "") + ": " + (session.ErrorMessage ?? "");
                if (!string.Equals(_pendingSquadLastError, err, StringComparison.Ordinal))
                {
                    _pendingSquadLastError = err;
                    PlainLog.Warn("squad", "auto squad start deferred: " + err);
                }
                return; // retry at 2 Hz until deadline
            }
            _pendingSquad = false;
            _pendingSquadResultId = null;
            _captureSession = session;
            _activeResultId = resultId;
            _activeKind = TableCaptureSession.KindSquad;
            _state = PumpState.Capturing;
            PlainLog.Info("squad", "auto squad capture started resultId=" + resultId + " afterMatchId=" + (_lastMatchId ?? ""));
        }

        private bool IsSquadPanelReady(out string error)
        {
            error = null;
            try
            {
                var bindings = BindingQuery.FindSubsystem();
                var root = BindingQuery.RootNode(bindings);
                if (bindings == null || root == null)
                {
                    error = "binding subsystem/root unavailable";
                    return false;
                }
                var panels = PanelDiscovery.FindPanels(SquadPanelTokens);
                if (panels.Count == 0)
                {
                    error = "squad panel not open";
                    return false;
                }
                var probePaths = new List<string>();
                if (_preset?.Squad != null)
                {
                    foreach (var table in _preset.Squad)
                    {
                        if (table?.Fields == null) continue;
                        foreach (var f in table.Fields)
                        {
                            if (probePaths.Count >= 6) break;
                            if (!string.IsNullOrEmpty(f?.Path)) probePaths.Add(f.Path);
                        }
                        if (probePaths.Count >= 6) break;
                    }
                }
                var lists = PanelDiscovery.DiscoverLists(bindings, root, panels, probePaths, null, 40000);
                foreach (var l in lists)
                {
                    if (l.Rows.Count == 0) continue;
                    foreach (var r in l.Rows)
                    {
                        if (!string.IsNullOrEmpty(r.ScopePath)) return true;
                    }
                }
                error = lists.Count == 0 ? "squad panel open but no streamed list found" : "squad panel open but rows not bound yet";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // ------------------------------------------------------------ capture completion

        private void FinishTableCapture()
        {
            var session = _captureSession;
            _captureSession = null;
            string resultId = _activeResultId ?? ResultWriter.NewId("capture");
            string kind = _activeKind ?? (session?.Kind ?? "capture");
            if (session == null)
            {
                _state = PumpState.Idle;
                _activeResultId = null;
                _activeKind = null;
                return;
            }
            if (session.HadFatalError)
            {
                FailProgress();
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = resultId,
                    Kind = kind,
                    Code = session.ErrorCode ?? "CAPTURE_FAILED",
                    Message = session.ErrorMessage ?? "Capture failed.",
                    Diagnostics = session.BuildDiagnosticsForResult()
                });
                ResetActive();
                return;
            }

            ExportDocument doc;
            try
            {
                doc = session.BuildDocument();
            }
            catch (Exception ex)
            {
                FailProgress();
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = resultId,
                    Kind = kind,
                    Code = "BUILD_FAILED",
                    Message = ex.GetType().Name + ": " + ex.Message,
                    Diagnostics = session.BuildDiagnosticsForResult()
                });
                ResetActive();
                return;
            }

            string saveName = !string.IsNullOrWhiteSpace(doc.Save?.Name) ? doc.Save.Name :
                              (!string.IsNullOrWhiteSpace(doc.Save?.Key) ? doc.Save.Key : (session.SaveKey ?? "default"));
            string saveKey = doc.Save?.Key ?? session.SaveKey ?? "default";
            string saveRoot;
            try { saveRoot = StoragePaths.SaveRoot(ExporterSettings.ExportRoot ?? StoragePaths.DefaultRoot(), saveName); }
            catch (Exception ex)
            {
                FailProgress();
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = resultId,
                    Kind = kind,
                    Code = "SAVE_ROOT_FAILED",
                    Message = ex.GetType().Name + ": " + ex.Message,
                    Diagnostics = session.BuildDiagnosticsForResult()
                });
                ResetActive();
                return;
            }

            var diagnostics = session.BuildDiagnosticsForResult();
            string key = kind + ":" + saveKey + ":" + (doc.SnapshotId ?? doc.CapturedUtc ?? "");
            var job = new WriteJob
            {
                Key = key,
                CommandId = resultId,
                Kind = kind,
                SaveRoot = saveRoot,
                Document = doc,
                Partial = doc.Partial,
                RowCounts = session.RowCounts,
                Diagnostics = diagnostics,
                StartedUtc = _progressStartedUtc == DateTime.MinValue ? DateTime.UtcNow : _progressStartedUtc
            };
            _waitingKey = job.Key;
            ExportProgress.Report(92, "Writing");
            if (!_worker.TryEnqueue(job))
            {
                FailProgress();
                WriteResult(new CommandResult
                {
                    Ok = false,
                    Id = resultId,
                    Kind = kind,
                    Code = "WORKER_BUSY",
                    Message = "Writer queue is full or an identical export is already queued.",
                    Partial = doc.Partial,
                    RowCounts = session.RowCounts,
                    Diagnostics = diagnostics
                });
                ResetActive();
                return;
            }
            PlainLog.Info("capture", "finished kind=" + kind + " resultId=" + resultId + " enqueued key=" + key +
                " tables=" + DescribeCaptureTables(session, kind) + " " + RowCountSummary(session.RowCounts) +
                " partial=" + (doc.Partial ? "true" : "false"));
            _state = PumpState.WaitingWorker;
        }

        private void FinishCompetitionCapture()
        {
            var session = _competitionSession;
            _competitionSession = null;
            string resultId = _activeResultId ?? ResultWriter.NewId("competition");
            string kind = "competition";
            if (session == null)
            {
                ResetActive();
                return;
            }
            try
            {
                if (session.HadFatalError)
                {
                    FailProgress();
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = resultId,
                        Kind = kind,
                        Code = session.ErrorCode ?? "CAPTURE_FAILED",
                        Message = session.ErrorMessage ?? "Competition capture failed.",
                        Diagnostics = SafeCompetitionDiagnostics(session)
                    });
                    ResetActive();
                    return;
                }

                ExportDocument doc = session.BuildDocument();
                if (doc == null) throw new InvalidOperationException("Competition capture produced no export document.");
                string saveName = !string.IsNullOrWhiteSpace(doc.Save?.Name) ? doc.Save.Name :
                                  (!string.IsNullOrWhiteSpace(doc.Save?.Key) ? doc.Save.Key : (session.SaveKey ?? "default"));
                string saveKey = doc.Save?.Key ?? session.SaveKey ?? "default";
                string saveRoot;
                try { saveRoot = StoragePaths.SaveRoot(ExporterSettings.ExportRoot ?? StoragePaths.DefaultRoot(), saveName); }
                catch (Exception ex)
                {
                    FailProgress();
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = resultId,
                        Kind = kind,
                        Code = "SAVE_ROOT_FAILED",
                        Message = ex.GetType().Name + ": " + ex.Message,
                        Diagnostics = SafeCompetitionDiagnostics(session)
                    });
                    ResetActive();
                    return;
                }
                var diagnostics = SafeCompetitionDiagnostics(session);
                string key = kind + ":" + saveKey + ":" + (doc.SnapshotId ?? doc.CapturedUtc ?? "");
                var job = new WriteJob
                {
                    Key = key,
                    CommandId = resultId,
                    Kind = kind,
                    SaveRoot = saveRoot,
                    Document = doc,
                    Partial = doc.Partial,
                    RowCounts = session.RowCounts,
                    Diagnostics = diagnostics,
                    StartedUtc = _progressStartedUtc == DateTime.MinValue ? DateTime.UtcNow : _progressStartedUtc
                };
                _waitingKey = job.Key;
                ExportProgress.Report(92, "Writing");
                if (!_worker.TryEnqueue(job))
                {
                    FailProgress();
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = resultId,
                        Kind = kind,
                        Code = "WORKER_BUSY",
                        Message = "Writer queue is full or an identical export is already queued.",
                        Partial = doc.Partial,
                        RowCounts = session.RowCounts,
                        Diagnostics = diagnostics
                    });
                    ResetActive();
                    return;
                }
                PlainLog.Info("capture", "finished kind=" + kind + " resultId=" + resultId + " enqueued key=" + key +
                    " table=" + (session.TableName ?? "") + " panel=" + (session.PanelId ?? "") + " " +
                    RowCountSummary(session.RowCounts) + " partial=" + (doc.Partial ? "true" : "false"));
                _state = PumpState.WaitingWorker;
            }
            catch (Exception ex)
            {
                // Never leave the pump stuck in Capturing with a null session.
                PlainLog.Error("capture", "competition finalize failed (fail-open): " + ex.GetType().Name + ": " + ex.Message, ex);
                FailProgress();
                try
                {
                    WriteResult(new CommandResult
                    {
                        Ok = false,
                        Id = resultId,
                        Kind = kind,
                        Code = "BUILD_FAILED",
                        Message = ex.GetType().Name + ": " + ex.Message,
                        Diagnostics = SafeCompetitionDiagnostics(session)
                    });
                }
                catch { }
                ResetActive();
            }
        }

        private static Dictionary<string, object> SafeCompetitionDiagnostics(CompetitionCaptureSession session)
        {
            try { return session != null ? session.BuildDiagnosticsForResult() : new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); }
        }

        private void DrainWorkerOutcomes()
        {
            if (_worker == null) return;
            WriteOutcome outcome;
            while (_worker.TryDequeueOutcome(out outcome))
            {
                if (outcome == null) continue;
                var result = new CommandResult
                {
                    Ok = outcome.Ok,
                    Id = outcome.CommandId,
                    Kind = outcome.Kind,
                    Code = outcome.Ok ? null : (outcome.Code ?? "WORKER_FAILED"),
                    Message = outcome.Ok ? null : outcome.Message,
                    Files = outcome.Result?.Files,
                    Directory = outcome.Result?.Directory,
                    Partial = outcome.Partial,
                    RowCounts = outcome.RowCounts,
                    Diagnostics = outcome.Diagnostics,
                    TimestampUtc = outcome.CompletedUtc
                };
                if (string.IsNullOrWhiteSpace(result.Id))
                    result.Id = ResultWriter.NewId("export");
                WriteResult(result);
                if (outcome.Ok) ExportProgress.Set(100, "Done");
                else ExportProgress.Set(ExportProgress.Percent, "Failed");
                if (outcome.Ok)
                {
                    string file = outcome.Result?.Files != null && outcome.Result.Files.Count > 0 ? outcome.Result.Files[0] : "";
                    string files = outcome.Result?.Files != null && outcome.Result.Files.Count > 1
                        ? " files=" + string.Join(";", outcome.Result.Files) : "";
                    PlainLog.Info("worker", "outcome ok kind=" + outcome.Kind + " resultId=" + result.Id +
                        " file=" + file + files + " dir=" + (outcome.Result?.Directory ?? "") +
                        " totalMs=" + UiElapsedMs.ToString(CultureInfo.InvariantCulture));
                }
                if (_state == PumpState.WaitingWorker &&
                    (string.IsNullOrEmpty(_waitingKey) || string.Equals(outcome.Key, _waitingKey, StringComparison.OrdinalIgnoreCase)))
                {
                    ResetActive();
                }
            }
        }

        private void ResetActive()
        {
            _state = PumpState.Idle;
            _activeResultId = null;
            _activeKind = null;
            _waitingKey = null;
            _captureSession = null;
            _competitionSession = null;
        }

        private void ResetProgress(string stage)
        {
            string s = string.IsNullOrEmpty(stage) ? "Starting" : stage;
            ExportProgress.Reset(s);
            _uiProgress = 0;
            _uiStage = s;
            _progressStartedUtc = DateTime.UtcNow;
            _loggedBucket = 0;
            _loggedStage = "";
        }

        private void RefreshProgress()
        {
            int percent = ExportProgress.Percent;
            string stage = ExportProgress.Stage ?? "";
            if (percent < 0) percent = 0;
            else if (percent > 100) percent = 100;
            _uiProgress = percent;
            _uiStage = stage;
            if (percent <= 0 && _loggedBucket > 0) _loggedBucket = 0;
            if (string.IsNullOrEmpty(stage)) return;
            int bucket = percent / 25;
            bool stageChanged = !string.Equals(stage, _loggedStage, StringComparison.Ordinal);
            bool bucketAdvanced = bucket > _loggedBucket;
            if (!stageChanged && !bucketAdvanced) return;
            _loggedStage = stage;
            if (bucket > _loggedBucket) _loggedBucket = bucket;
            PlainLog.Info("progress", "percent=" + percent.ToString(CultureInfo.InvariantCulture) +
                " stage=" + stage +
                " elapsedMs=" + UiElapsedMs.ToString(CultureInfo.InvariantCulture) +
                (_activeKind != null ? " kind=" + _activeKind : "") +
                (_activeResultId != null ? " resultId=" + _activeResultId : ""));
        }

        private void FailProgress()
        {
            ExportProgress.Set(ExportProgress.Percent, "Failed");
        }

        private static string DescribeCaptureTables(TableCaptureSession session, string kind)
        {
            var names = new List<string>();
            if (session?.Lists != null)
            {
                foreach (var list in session.Lists)
                {
                    if (list == null) continue;
                    string name = (list.AssignedTableName ?? "").Trim();
                    if (name.Length > 0 && !names.Contains(name)) names.Add(name);
                }
            }
            if (names.Count == 0 && session?.Preset != null)
            {
                var tables = string.Equals(kind, TableCaptureSession.KindSquad, StringComparison.OrdinalIgnoreCase)
                    ? session.Preset.Squad
                    : string.Equals(kind, TableCaptureSession.KindPlayers, StringComparison.OrdinalIgnoreCase)
                        ? session.Preset.Players
                        : null;
                if (tables != null)
                {
                    foreach (var table in tables)
                    {
                        string name = (table?.Name ?? "").Trim();
                        if (name.Length > 0 && !names.Contains(name)) names.Add(name);
                    }
                }
            }
            return names.Count == 0 ? "none" : string.Join(",", names);
        }

        private static int CountCaptureFields(TableCaptureSession session, string kind)
        {
            var tables = session?.Preset == null
                ? null
                : string.Equals(kind, TableCaptureSession.KindSquad, StringComparison.OrdinalIgnoreCase)
                    ? session.Preset.Squad
                    : string.Equals(kind, TableCaptureSession.KindPlayers, StringComparison.OrdinalIgnoreCase)
                        ? session.Preset.Players
                        : null;
            if (tables == null) return 0;
            int count = 0;
            foreach (var table in tables)
            {
                if (table?.Fields == null) continue;
                count += table.Fields.Count;
            }
            return count;
        }

        private static string RowCountSummary(Dictionary<string, int> rowCounts)
        {
            if (rowCounts == null || rowCounts.Count == 0) return "rows=0";
            int total = 0;
            var parts = new List<string>();
            foreach (var kv in rowCounts)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                parts.Add(kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture));
                total += kv.Value;
            }
            string detail = parts.Count > 0 ? " (" + string.Join(",", parts) + ")" : "";
            return "rows=" + total.ToString(CultureInfo.InvariantCulture) + detail;
        }

        private void WriteResult(CommandResult result)
        {
            try
            {
                if (result == null) return;
                if (string.IsNullOrEmpty(result.TimestampUtc))
                    result.TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                if (!result.Ok)
                {
                    PlainLog.Warn("export", "failed kind=" + (result.Kind ?? "") + " id=" + (result.Id ?? "") +
                        " code=" + (result.Code ?? "FAILED") + " message=" + (result.Message ?? ""));
                }
                try
                {
                    var parts = new List<string>();
                    if (result.RowCounts != null)
                    {
                        foreach (var kv in result.RowCounts) parts.Add(kv.Key + "=" + kv.Value);
                    }
                    string summary = result.Ok
                        ? (result.Kind ?? "export") + ": OK" + (parts.Count > 0 ? " (" + string.Join(", ", parts) + ")" : "") +
                          (result.Partial == true ? " [partial]" : "")
                        : (result.Kind ?? "export") + ": " + (result.Code ?? "FAILED");
                    _uiLastMessage = summary;
                    _uiLastMessageUtc = DateTime.UtcNow;
                    _uiLastResultKind = result.Kind ?? "";
                    _uiLastResultOk = result.Ok;
                    _uiLastResultAt = _uiLastMessageUtc;
                    _uiLastResultFile = "";
                    _uiLastResultFiles = result.Files != null ? new List<string>(result.Files) : new List<string>();
                    if (_uiLastResultFiles.Count > 0) _uiLastResultFile = _uiLastResultFiles[0] ?? "";
                    _uiLastResultSaveName = "";
                    try
                    {
                        if (!string.IsNullOrEmpty(_uiLastResultFile))
                            _uiLastResultSaveName = Path.GetFileName(Path.GetDirectoryName(_uiLastResultFile) ?? "") ?? "";
                    }
                    catch { }
                    _uiLastResultPartial = result.Partial == true;
                    var rowParts = new List<string>();
                    if (result.RowCounts != null)
                        foreach (var kv in result.RowCounts) { if (kv.Value > 0) rowParts.Add(kv.Key + "=" + kv.Value); else if (rowParts.Count == 0) rowParts.Add(kv.Key + "=" + kv.Value); }
                    _uiLastResultRows = string.Join(", ", rowParts);
                }
                catch { }
                ResultWriter.EnqueueWrite(ExporterSettings.DataDirectory, result);
            }
            catch (Exception ex)
            {
                PlainLog.Error("result", "write wrapper failed: " + ex.Message, ex);
            }
        }

        // ------------------------------------------------------------ status + probe

        private Dictionary<string, object> BaseDiagnostics()
        {
            var openPanels = PanelDiscovery.GetOpenPanels();
            var panelList = new List<object>();
            foreach (var p in openPanels)
                panelList.Add(new Dictionary<string, object> { ["panelId"] = p.PanelId, ["instanceName"] = p.InstanceName });

            var d = new Dictionary<string, object>
            {
                ["build"] = ExporterSettings.Build,
                ["unity"] = ExporterSettings.UnityVersion,
                ["interopHash"] = ExporterSettings.InteropHash,
                ["pluginVersion"] = ExporterPlugin.PluginVersion,
                ["dataDirectory"] = ExporterSettings.DataDirectory,
                ["openPanels"] = panelList,
                ["hooks"] = MatchHooks.GetStatus(),
                ["matchSession"] = MatchSession.GetStatus(),
                ["liveMatch"] = MatchFinalizeSession.GetLiveStatus(),
                ["queue"] = new Dictionary<string, object>
                {
                    ["state"] = _state.ToString(),
                    ["activeKind"] = _activeKind,
                    ["activeResultId"] = _activeResultId,
                    ["workerInFlight"] = _worker?.InFlightCount ?? 0,
                    ["workerQueued"] = _worker?.QueuedCount ?? 0,
                    ["resultIoPending"] = ResultWriter.PendingCount,
                    ["pendingSquad"] = _pendingSquad,
                    ["pendingSquadDeadlineUtc"] = _pendingSquad ? _pendingSquadDeadlineUtc.ToString("O", CultureInfo.InvariantCulture) : null,
                    ["lastMatchId"] = _lastMatchId
                },
                ["config"] = new Dictionary<string, object>
                {
                    ["enableExporter"] = ExporterSettings.EnableExporter,
                    ["enableMatchHooks"] = ExporterSettings.EnableMatchHooks,
                    ["autoCaptureSquadAfterMatch"] = ExporterSettings.AutoCaptureSquadAfterMatch,
                    ["maxRows"] = ExporterSettings.MaxRows,
                    ["rowSliceMs"] = ExporterSettings.RowSliceMs,
                    ["maxRowsPerSlice"] = ExporterSettings.MaxRowsPerSlice,
                    ["pollMs"] = ExporterSettings.PollMs,
                    ["exportRoot"] = ExporterSettings.ExportRoot ?? ""
                },
                ["preset"] = new Dictionary<string, object>
                {
                    ["loaded"] = _preset != null,
                    ["source"] = _presetSource,
                    ["error"] = _presetError,
                    ["schema"] = _preset?.Schema,
                    ["squadTables"] = _preset?.Squad?.Count ?? 0,
                    ["competitionTables"] = _preset?.Competition?.Count ?? 0,
                    ["playersTables"] = _preset?.Players?.Count ?? 0,
                    ["matchPlayerFields"] = _preset?.Match?.PlayerFields?.Count ?? 0
                },
                ["bindingNoop"] = BindingQuery.NoopKind,
                ["lastError"] = _lastError
            };
            return d;
        }

        private Dictionary<string, object> BuildStatusDiagnostics()
        {
            var d = BaseDiagnostics();
            d["bindingSubsystemFound"] = BindingQuery.FindSubsystem() != null;
            var root = BindingQuery.RootNode(BindingQuery.FindSubsystem());
            d["bindingRootFound"] = root != null;
            return d;
        }

        private void RunProbe(SpoolCommand cmd)
        {
            int maxDepth = 3;
            int maxNodes = 4000;
            string pathContains = null;
            try
            {
                if (cmd.Options != null && cmd.Options.TryGetValue("maxDepth", out var raw))
                {
                    if (raw is long l) maxDepth = (int)l;
                    else if (raw is double dbl) maxDepth = (int)dbl;
                    else if (raw is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) maxDepth = parsed;
                }
                if (cmd.Options != null && cmd.Options.TryGetValue("maxNodes", out var rawNodes))
                {
                    if (rawNodes is long ln) maxNodes = (int)ln;
                    else if (rawNodes is double dn) maxNodes = (int)dn;
                    else if (rawNodes is string sn && int.TryParse(sn, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedN)) maxNodes = parsedN;
                }
                if (cmd.Options != null && cmd.Options.TryGetValue("pathContains", out var rawFilter))
                    pathContains = Convert.ToString(rawFilter, CultureInfo.InvariantCulture);
            }
            catch { }
            maxDepth = Math.Max(1, Math.Min(maxDepth, 20));
            maxNodes = Math.Max(1, Math.Min(maxNodes, 30000));

            var diagnostics = BaseDiagnostics();
            try
            {
                diagnostics["bindingTree"] = BindingQuery.ProbeBindingTree(maxDepth, maxNodes, pathContains);
                var bindings = BindingQuery.FindSubsystem();
                var root = BindingQuery.RootNode(bindings);
                if (bindings != null && root != null)
                {
                    diagnostics["gameDate"] = GameContextReader.ReadGameDate(root, out var dateSrc);
                    diagnostics["gameDateSource"] = dateSrc;
                    var save = GameContextReader.ReadSave(root, out var saveSrc);
                    diagnostics["save"] = new Dictionary<string, object> { ["key"] = save.Key, ["name"] = save.Name, ["source"] = saveSrc };
                    var matchNode = BindingQuery.ReadExistingNode(root, "Match");
                    diagnostics["matchRootFound"] = matchNode != null;
                    diagnostics["matchRootChildren"] = BindingQuery.ChildNames(matchNode, 100);

                    var probePaths = new List<string>();
                    foreach (var f in new[]
                    {
                        "binding.Player.Condition", "binding.team.name", "binding.leaguepoints", "binding.uniqueid", "binding.statvalue"
                    }) probePaths.Add(f);
                    var allPanels = PanelDiscovery.GetOpenPanels();
                    var listErrors = new List<string>();
                    var lists = PanelDiscovery.DiscoverLists(bindings, root, allPanels, probePaths, listErrors, 30000);
                    var listDiags = new List<object>();
                    foreach (var l in lists) listDiags.Add(PanelDiscovery.ListToDiagnostic(l));
                    diagnostics["lists"] = listDiags;
                    if (listErrors.Count > 0) diagnostics["listErrors"] = listErrors;

                    // Targeted row-scope probe: reveals which binding nodes a materialized row actually exposes.
                    var rowProbes = new List<object>();
                    int listsProbed = 0;
                    foreach (var l in lists)
                    {
                        if (listsProbed >= 4 || l.Rows == null || l.Rows.Count == 0) continue;
                        if (l.PanelId != "TeamSquadReport" && l.PanelId != "PlayerSearchReport" && l.PanelId != "CompetitionSite" &&
                            l.PanelId.IndexOf("Squad", StringComparison.OrdinalIgnoreCase) < 0 &&
                            l.PanelId.IndexOf("Player", StringComparison.OrdinalIgnoreCase) < 0 &&
                            l.PanelId.IndexOf("Competition", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                        listsProbed++;
                        var rows = new List<object>();
                        int rowLimit = Math.Min(2, l.Rows.Count);
                        for (int r = 0; r < rowLimit; r++)
                        {
                            var row = l.Rows[r];
                            if (row == null || row.Element == null) continue;
                            var entry = new Dictionary<string, object>
                            {
                                ["rowIndex"] = row.Index,
                                ["scopePath"] = row.ScopePath,
                                ["scopeMatched"] = row.ScopeProbeMatched,
                                ["scopeHasBindingAncestor"] = row.ScopeHasBindingAncestor
                            };
                            try { entry["scope"] = BindingQuery.ProbeElementScopes(bindings, root, row.Element, 120, 6); }
                            catch (Exception ex) { entry["scopeError"] = ex.GetType().Name + ": " + ex.Message; }
                            rows.Add(entry);
                        }
                        rowProbes.Add(new Dictionary<string, object>
                        {
                            ["panelId"] = l.PanelId,
                            ["listPath"] = l.ListPath,
                            ["rows"] = rows
                        });
                    }
                    diagnostics["listRowProbe"] = rowProbes;
                    diagnostics["rootGameChildren"] = BindingQuery.ChildNames(BindingQuery.ReadExistingNode(root, "game"), 120);
                    diagnostics["rootHumanChildren"] = BindingQuery.ChildNames(BindingQuery.ReadExistingNode(root, "Human"), 120);
                    diagnostics["gameCurrentDate"] = BindingQuery.ReadExistingValue(root, "game.CurrentGameDate");
                    diagnostics["gameCurrentDay"] = BindingQuery.ReadExistingValue(root, "game.CurrentGameDay");
                }
            }
            catch (Exception ex)
            {
                diagnostics["probeError"] = ex.GetType().Name + ": " + ex.Message;
            }

            WriteResult(new CommandResult
            {
                Ok = true,
                Id = cmd.Id,
                Kind = "probe",
                Diagnostics = diagnostics
            });
        }
    }
}
