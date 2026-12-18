using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter
{
    /// <summary>Immutable plain export request. The worker never touches Unity/IL2CPP objects.</summary>
    internal sealed class WriteJob
    {
        public string Key = "";
        public string CommandId = "";
        public string Kind = "";
        public string SaveRoot = "";
        public ExportDocument Document;
        public bool Partial;
        public Dictionary<string, int> RowCounts;
        public Dictionary<string, object> Diagnostics;
        public DateTime StartedUtc;
    }

    /// <summary>Plain worker result posted back to the main thread; never contains Unity objects.</summary>
    internal sealed class WriteOutcome
    {
        public string Key = "";
        public string CommandId = "";
        public string Kind = "";
        public bool Ok;
        public string Code;
        public string Message;
        public ExportResult Result;
        public bool Partial;
        public Dictionary<string, int> RowCounts;
        public Dictionary<string, object> Diagnostics;
        public string CompletedUtc;
    }

    /// <summary>
    /// Single bounded background writer. Only Core plain records and filesystem IO
    /// happen here. The main thread never blocks waiting for it.
    /// </summary>
    internal sealed class ExportWorker
    {
        private readonly BlockingCollection<WriteJob> _queue = new BlockingCollection<WriteJob>(4);
        private readonly ConcurrentQueue<WriteOutcome> _completed = new ConcurrentQueue<WriteOutcome>();
        private readonly object _keyGate = new object();
        private readonly HashSet<string> _inFlightKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Thread _thread;
        private volatile bool _started;

        public int InFlightCount
        {
            get { lock (_keyGate) return _inFlightKeys.Count; }
        }

        public int QueuedCount
        {
            get { try { return _queue.Count; } catch { return 0; } }
        }

        public void Start()
        {
            if (_started) return;
            _started = true;
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "dataderby-exporter-Writer"
            };
            _thread.Start();
        }

        public bool IsKeyInFlight(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            lock (_keyGate) return _inFlightKeys.Contains(key);
        }

        /// <summary>Non-blocking enqueue. Returns false when full or when the key is already queued/running.</summary>
        public bool TryEnqueue(WriteJob job)
        {
            if (job == null || job.Document == null) return false;
            Start();
            if (string.IsNullOrEmpty(job.Key)) job.Key = Guid.NewGuid().ToString("N");
            lock (_keyGate)
            {
                if (!_inFlightKeys.Add(job.Key)) return false;
            }
            try
            {
                if (_queue.TryAdd(job)) return true;
            }
            catch (Exception ex)
            {
                PlainLog.Error("worker", "enqueue failed: " + ex.Message, ex);
            }
            lock (_keyGate) _inFlightKeys.Remove(job.Key);
            return false;
        }

        public bool TryDequeueOutcome(out WriteOutcome outcome) => _completed.TryDequeue(out outcome);

        public void Stop()
        {
            try { if (_started) _queue.CompleteAdding(); } catch { }
            // Give the current write a bounded chance to finish and publish atomically instead of
            // killing a background thread mid-file on shutdown.
            try { if (_started && _thread != null && _thread.IsAlive) _thread.Join(1500); } catch { }
        }

        private void RunLoop()
        {
            try
            {
                foreach (var job in _queue.GetConsumingEnumerable())
                {
                    WriteOutcome outcome;
                    try
                    {
                        outcome = Execute(job);
                    }
                    catch (Exception ex)
                    {
                        PlainLog.Error("worker", "unexpected worker failure code=WORKER_FAILED key=" + job.Key, ex);
                        outcome = new WriteOutcome
                        {
                            Key = job.Key,
                            CommandId = job.CommandId,
                            Kind = job.Kind,
                            Partial = job.Partial,
                            RowCounts = job.RowCounts,
                            Diagnostics = job.Diagnostics ?? new Dictionary<string, object>(),
                            Message = ex.GetType().Name + ": " + ex.Message
                        };
                        outcome.Ok = false;
                        outcome.Code = "WORKER_FAILED";
                    }
                    outcome.CompletedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    try { lock (_keyGate) _inFlightKeys.Remove(job.Key); } catch { }
                    _completed.Enqueue(outcome);
                }
            }
            catch (Exception ex)
            {
                PlainLog.Error("worker", "worker loop ended: " + ex.Message, ex);
            }
        }

        private static WriteOutcome Execute(WriteJob job)
        {
            var outcome = new WriteOutcome
            {
                Key = job.Key,
                CommandId = job.CommandId,
                Kind = job.Kind,
                Partial = job.Partial,
                RowCounts = job.RowCounts,
                Diagnostics = job.Diagnostics ?? new Dictionary<string, object>()
            };

            var stopwatch = Stopwatch.StartNew();
            try
            {
                PlainLog.Info("worker", "write start kind=" + job.Kind + " key=" + job.Key +
                    " saveRoot=" + job.SaveRoot + " " + RowSummary(job));
                ExportProgress.Report(93, "Writing");
                ExportResult result = ExportWriter.WriteToSaveRoot(job.Document, job.SaveRoot);
                ExportProgress.Report(97, "Finalizing");
                stopwatch.Stop();
                outcome.Ok = true;
                outcome.Result = result;
                if (result?.RowCounts != null && result.RowCounts.Count > 0)
                    outcome.RowCounts = new Dictionary<string, int>(result.RowCounts, StringComparer.OrdinalIgnoreCase);
                ExportProgress.Report(100, "Done");
                string file = result?.Files != null && result.Files.Count > 0 ? result.Files[0] : "";
                string allFiles = result?.Files != null && result.Files.Count > 1 ? string.Join(";", result.Files) : "";
                string filesSuffix = allFiles.Length > 0 ? " files=" + allFiles : "";
                bool partial = job.Partial || (job.Document != null && job.Document.Partial);
                string rows = RowSummary(outcome.RowCounts, job.Document);
                long elapsedMs = stopwatch.ElapsedMilliseconds;
                long totalMs = job.StartedUtc == default(DateTime)
                    ? elapsedMs
                    : Math.Max(elapsedMs, (long)(DateTime.UtcNow - job.StartedUtc).TotalMilliseconds);
                PlainLog.Info("worker", "write done kind=" + job.Kind + " key=" + job.Key +
                    " file=" + file + filesSuffix + " " + rows + " elapsedMs=" + elapsedMs.ToString(CultureInfo.InvariantCulture) +
                    " totalMs=" + totalMs.ToString(CultureInfo.InvariantCulture));
                PlainLog.Info("export", "saved kind=" + job.Kind + " file=" + file + filesSuffix + " " + rows +
                    " partial=" + (partial ? "true" : "false") +
                    " elapsedMs=" + elapsedMs.ToString(CultureInfo.InvariantCulture) +
                    " totalMs=" + totalMs.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                outcome.Ok = false;
                outcome.Code = "WRITE_FAILED";
                outcome.Message = ex.GetType().Name + ": " + ex.Message;
                ExportProgress.Report(ExportProgress.Percent, "Failed");
                PlainLog.Error("worker", "write failed code=WRITE_FAILED kind=" + job.Kind +
                    " key=" + job.Key + " elapsedMs=" + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture), ex);
            }
            return outcome;
        }

        private static string RowSummary(WriteJob job)
        {
            return RowSummary(job?.RowCounts, job?.Document);
        }

        private static string RowSummary(Dictionary<string, int> rowCounts, ExportDocument document)
        {
            var parts = new List<string>();
            int total = 0;
            if (rowCounts != null && rowCounts.Count > 0)
            {
                foreach (var kv in rowCounts)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    parts.Add(kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture));
                    total += kv.Value;
                }
            }
            else if (document?.Tables != null)
            {
                for (int i = 0; i < document.Tables.Count; i++)
                {
                    var table = document.Tables[i];
                    if (table == null) continue;
                    int count = table.Rows?.Count ?? 0;
                    string name = string.IsNullOrWhiteSpace(table.Name) ? ("table" + (i + 1).ToString(CultureInfo.InvariantCulture)) : table.Name.Trim();
                    parts.Add(name + "=" + count.ToString(CultureInfo.InvariantCulture));
                    total += count;
                }
            }
            string detail = parts.Count > 0 ? " (" + string.Join(",", parts) + ")" : "";
            return "rows=" + total.ToString(CultureInfo.InvariantCulture) + detail;
        }
    }
}
