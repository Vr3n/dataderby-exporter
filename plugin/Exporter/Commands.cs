using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using DataDerby.Exporter.Core;

namespace DataDerby.Exporter
{
    internal sealed class SpoolCommand
    {
        public string Id { get; set; }
        public string Kind { get; set; }
        public Dictionary<string, object> Options { get; set; }
    }

    internal sealed class CommandResult
    {
        public bool Ok { get; set; }
        public string Id { get; set; }
        public string Kind { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public List<string> Files { get; set; }
        public string Directory { get; set; }
        public bool? Partial { get; set; }
        public Dictionary<string, int> RowCounts { get; set; }
        public Dictionary<string, object> Diagnostics { get; set; }
        public string TimestampUtc { get; set; }
    }

    internal static class ResultWriter
    {
        private sealed class WriteRequest
        {
            public string DataDirectory;
            public CommandResult Result;
        }

        private static readonly object QueueGate = new object();
        private static readonly Queue<WriteRequest> Queue = new Queue<WriteRequest>();
        private static Thread _writer;
        private static bool _writing;

        static ResultWriter()
        {
            try
            {
                AppDomain.CurrentDomain.ProcessExit += (s, e) =>
                {
                    try { Flush(1500); } catch { }
                    try { PlainLog.Flush(500); } catch { }
                };
            }
            catch { }
        }

        public static int PendingCount
        {
            get { lock (QueueGate) return Queue.Count + (_writing ? 1 : 0); }
        }

        public static string ResultPath(string dataDirectory, string id)
        {
            string safe = StoragePaths.Sanitize(string.IsNullOrWhiteSpace(id) ? "unknown" : id);
            return Path.Combine(dataDirectory ?? "", "results", safe + ".json");
        }

        /// <summary>
        /// Enqueue a result write on the dedicated background I/O thread. The caller
        /// thread never performs serialization/fsync; enqueue order is preserved.
        /// </summary>
        public static void EnqueueWrite(string dataDirectory, CommandResult result)
        {
            if (result == null) return;
            try
            {
                if (string.IsNullOrEmpty(result.Id)) result.Id = NewId("cmd");
                if (string.IsNullOrWhiteSpace(result.TimestampUtc))
                    result.TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
            catch { }
            bool queued = false;
            try
            {
                lock (QueueGate)
                {
                    if (_writer == null || !_writer.IsAlive)
                    {
                        var thread = new Thread(WriterLoop)
                        {
                            IsBackground = true,
                            Name = "dataderby-exporter-IO"
                        };
                        try { thread.Priority = ThreadPriority.BelowNormal; } catch { }
                        thread.Start();
                        _writer = thread;
                    }
                    // Results are tiny and commands are serialized one at a time. Keep the
                    // FIFO queue unbounded rather than ever doing serialization/fsync on the
                    // Unity main thread or reordering writes under saturation.
                    Queue.Enqueue(new WriteRequest { DataDirectory = dataDirectory, Result = result });
                    Monitor.Pulse(QueueGate);
                    queued = true;
                }
            }
            catch { queued = false; }
            if (!queued)
            {
                // Only reachable if the dedicated I/O thread itself could not start.
                // If even a fallback thread cannot be created, do the write inline rather than
                // drop a result id; this is not a saturation path.
                try
                {
                    var fallback = new Thread(() => WriteAndLog(dataDirectory, result))
                    {
                        IsBackground = true,
                        Name = "dataderby-exporter-IO-Fallback"
                    };
                    fallback.Start();
                }
                catch
                {
                    WriteAndLog(dataDirectory, result);
                }
            }
        }

        /// <summary>Wait for all queued result writes to complete (shutdown/exit).</summary>
        public static bool Flush(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            lock (QueueGate)
            {
                while (Queue.Count > 0 || _writing)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0) return false;
                    Monitor.Wait(QueueGate, (int)Math.Min(remaining, int.MaxValue));
                }
                return true;
            }
        }

        private static void WriterLoop()
        {
            while (true)
            {
                WriteRequest request;
                lock (QueueGate)
                {
                    while (Queue.Count == 0) Monitor.Wait(QueueGate);
                    request = Queue.Dequeue();
                    _writing = true;
                }
                try
                {
                    WriteAndLog(request.DataDirectory, request.Result);
                }
                catch
                {
                    // WriteAndLog already catches IO failures; never kill the worker.
                }
                finally
                {
                    lock (QueueGate)
                    {
                        _writing = false;
                        Monitor.PulseAll(QueueGate);
                    }
                }
            }
        }

        private static void WriteAndLog(string dataDirectory, CommandResult result)
        {
            string path = Write(dataDirectory, result);
            if (!string.IsNullOrEmpty(path))
                PlainLog.Info("result", "wrote id=" + (result?.Id ?? "") + " kind=" + (result?.Kind ?? "") +
                    " ok=" + (result != null && result.Ok) + " code=" + (result?.Code ?? "") + " path=" + path);
        }

        public static string Write(string dataDirectory, CommandResult result)
        {
            try
            {
                if (result == null) return null;
                if (string.IsNullOrEmpty(result.Id)) result.Id = NewId("cmd");
                if (string.IsNullOrWhiteSpace(result.TimestampUtc))
                    result.TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                string path = ResultPath(dataDirectory, result.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string json = JsonUtil.SerializeIndented(result);
                var atomic = new AtomicFile();
                string written = atomic.Write(path, stream =>
                {
                    var bytes = new UTF8Encoding(false).GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);
                });
                return written;
            }
            catch (Exception ex)
            {
                PlainLog.Error("result", "write failed id=" + (result?.Id ?? "") + ": " + ex.Message, ex);
                return null;
            }
        }

        public static string NewId(string prefix)
        {
            return (prefix ?? "cmd") + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) +
                   "-" + Guid.NewGuid().ToString("N").Substring(0, 4);
        }
    }

    internal sealed class PolledCommandFile
    {
        public string FilePath;
        public string Text;
    }

    /// <summary>
    /// Background command-spool scanner. Preserves the previous sync poll semantics
    /// (top-level *.json, ordinal-ignore-case sort, skip locked files, read then
    /// delete one file per poll interval) without touching the disk on the main thread.
    /// </summary>
    internal sealed class CommandSpoolPoller
    {
        private const int MaxCompleted = 32;
        private readonly object _gate = new object();
        private readonly Queue<PolledCommandFile> _completed = new Queue<PolledCommandFile>();
        private Thread _thread;
        private bool _started;
        private bool _stop;

        public void Start()
        {
            lock (_gate)
            {
                if (_started && _thread != null && _thread.IsAlive) return;
                _started = true;
                _stop = false;
                var thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "dataderby-exporter-CommandPoll"
                };
                try { thread.Priority = ThreadPriority.BelowNormal; } catch { }
                thread.Start();
                _thread = thread;
            }
        }

        public bool TryTake(out PolledCommandFile item)
        {
            lock (_gate)
            {
                if (_completed.Count > 0)
                {
                    item = _completed.Dequeue();
                    return true;
                }
            }
            item = null;
            return false;
        }

        public void Stop()
        {
            Thread thread;
            lock (_gate)
            {
                _stop = true;
                Monitor.PulseAll(_gate);
                thread = _thread;
                _thread = null;
                _started = false;
            }
            try { if (thread != null && thread.IsAlive) thread.Join(500); } catch { }
        }

        private void Loop()
        {
            while (true)
            {
                bool stop;
                bool hasCapacity;
                lock (_gate)
                {
                    stop = _stop;
                    hasCapacity = _completed.Count < MaxCompleted;
                }
                if (stop) return;

                if (hasCapacity)
                {
                    PolledCommandFile found = null;
                    try
                    {
                        string dataDir = ExporterSettings.DataDirectory ?? "";
                        string commandsDir = Path.Combine(dataDir, "commands");
                        found = ScanOne(commandsDir);
                    }
                    catch { found = null; }
                    if (found != null)
                    {
                        lock (_gate)
                        {
                            if (_stop) return;
                            _completed.Enqueue(found);
                        }
                    }
                }

                int pollMs = 250;
                try { pollMs = Math.Max(50, ExporterSettings.PollMs); } catch { }
                lock (_gate)
                {
                    if (_stop) return;
                    if (_completed.Count >= MaxCompleted)
                    {
                        Monitor.Wait(_gate, 50);
                        continue;
                    }
                    Monitor.Wait(_gate, pollMs);
                }
            }
        }

        private static PolledCommandFile ScanOne(string commandsDir)
        {
            if (!Directory.Exists(commandsDir)) return null;
            string[] files;
            try
            {
                files = Directory.GetFiles(commandsDir, "*.json", SearchOption.TopDirectoryOnly);
            }
            catch { return null; }
            if (files == null || files.Length == 0) return null;
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                string candidate = files[i];
                try
                {
                    if (!File.Exists(candidate)) continue;
                    string text = File.ReadAllText(candidate, Encoding.UTF8);
                    // Claim the command by removing it before execution. If deletion fails
                    // (locked/ACL), do not execute it yet; retry on a later poll so the same
                    // command id can never be dispatched twice.
                    try { File.Delete(candidate); }
                    catch { continue; }
                    if (File.Exists(candidate)) continue;
                    return new PolledCommandFile { FilePath = candidate, Text = text };
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                catch { continue; }
            }
            return null;
        }
    }

    internal static class PresetLoader
    {
        private static readonly object Gate = new object();
        private static ExporterPreset _preset;
        private static string _source;
        private static string _error;
        private static bool _loaded;

        public static ExporterPreset Load(out string source, out string error)
        {
            lock (Gate)
            {
                if (!_loaded) LoadCore();
                source = _source;
                error = _error;
                return _preset;
            }
        }

        private static void LoadCore()
        {
            _loaded = true;
            _source = null;
            _error = null;
            _preset = null;
            try
            {
                string text = null;
                try
                {
                    var asm = typeof(PresetLoader).Assembly;
                    using (var stream = asm.GetManifestResourceStream("DataDerby.Exporter.Presets.export_presets.json"))
                    {
                        if (stream != null)
                        {
                            using (var reader = new StreamReader(stream, Encoding.UTF8))
                                text = reader.ReadToEnd();
                            if (!string.IsNullOrWhiteSpace(text)) _source = "embedded:DataDerby.Exporter.Presets.export_presets.json";
                        }
                    }
                }
                catch (Exception ex)
                {
                    PlainLog.Warn("preset", "embedded resource read failed: " + ex.Message);
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    string baseDir = "";
                    try { baseDir = Path.GetDirectoryName(typeof(PresetLoader).Assembly.Location) ?? ""; } catch { }
                    string[] candidates =
                    {
                        ExporterPlugin.PresetPath,
                        Path.Combine(baseDir, "Presets", "export_presets.json"),
                        Path.Combine(baseDir, "export_presets.json")
                    };
                    foreach (var path in candidates)
                    {
                        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                        text = File.ReadAllText(path, Encoding.UTF8);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            _source = "file:" + path;
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    _error = "export_presets.json not found (embedded resource or file next to DLL)";
                    PlainLog.Error("preset", _error);
                    return;
                }
                _preset = ExporterPreset.Load(text);
                PlainLog.Info("preset", "loaded schema=" + _preset.Schema + " source=" + _source +
                    " squadTables=" + (_preset.Squad?.Count ?? 0) +
                    " competitionTables=" + (_preset.Competition?.Count ?? 0) +
                    " playersTables=" + (_preset.Players?.Count ?? 0) +
                    " matchPlayerFields=" + (_preset.Match?.PlayerFields?.Count ?? 0));
            }
            catch (Exception ex)
            {
                _error = ex.GetType().Name + ": " + ex.Message;
                _preset = null;
                PlainLog.Error("preset", "load failed: " + _error, ex);
            }
        }
    }
}
