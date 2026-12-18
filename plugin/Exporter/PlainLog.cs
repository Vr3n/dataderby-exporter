using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DataDerby.Exporter
{
    /// <summary>
    /// Plain .NET logger. Safe from any thread; never touches Unity or IL2CPP.
    /// Writes timestamped lines to &lt;DataDirectory&gt;/logs/export.log and
    /// mirrors INFO/WARN/ERROR to the BepInEx console log with an area prefix
    /// such as <c>[capture] ...</c> or <c>[export] ...</c>.
    /// File I/O runs on a bounded-wake background writer so callers never block;
    /// lines are written in enqueue order and flushed on shutdown.
    /// </summary>
    internal static class PlainLog
    {
        private sealed class Entry
        {
            public string Path;
            public string Line;
        }

        private static readonly object Gate = new object();
        private static readonly Queue<Entry> Pending = new Queue<Entry>();
        private static string _path;
        private static string _directory;
        private static Thread _writer;
        private static bool _writing;

        static PlainLog()
        {
            try
            {
                AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { Flush(1500); } catch { } };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Flush(500); } catch { } };
            }
            catch { }
        }

        public static string LogPath => _path ?? "";

        public static void Init(string dataDirectory, string fileName = "export.log")
        {
            try
            {
                string dir = Path.Combine(dataDirectory ?? "", "logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, fileName ?? "export.log");
                lock (Gate)
                {
                    _directory = dir;
                    _path = path;
                    EnsureWriterLocked();
                }
            }
            catch
            {
                lock (Gate) _path = null;
            }
        }

        public static void Info(string area, string message) => Write("INFO", area, message, null);
        public static void Warn(string area, string message) => Write("WARN", area, message, null);
        public static void Error(string area, string message, Exception ex = null) => Write("ERROR", area, message, ex);

        public static void Write(string level, string area, string message, Exception ex)
        {
            string cleanArea = string.IsNullOrWhiteSpace(area) ? "export" : area.Trim();
            string cleanMessage = (message ?? "").Replace("\r", " ").Replace("\n", " ");
            string normLevel = (level ?? "INFO").Trim().ToUpperInvariant();
            string exSuffix = "";
            if (ex != null)
                exSuffix = " :: " + ex.GetType().Name + ": " + (ex.Message ?? "").Replace("\r", " ").Replace("\n", " ");

            // Console mirror first and always guarded: file init failure must not
            // silence console logging, and logging must never throw on any thread.
            MirrorToConsole(normLevel, cleanArea, cleanMessage, exSuffix);

            bool hasPath;
            lock (Gate) hasPath = !string.IsNullOrEmpty(_path);
            if (!hasPath) return;
            try
            {
                var sb = new StringBuilder(192);
                sb.Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
                  .Append(" [").Append(normLevel).Append("] [").Append(cleanArea).Append("] ")
                  .Append(cleanMessage)
                  .Append(exSuffix)
                  .AppendLine();
                string line = sb.ToString();
                lock (Gate)
                {
                    if (string.IsNullOrEmpty(_path)) return;
                    EnsureWriterLocked();
                    Pending.Enqueue(new Entry { Path = _path, Line = line });
                    Monitor.Pulse(Gate);
                }
            }
            catch
            {
                // Logging must never throw.
            }
        }

        /// <summary>Wait for queued log lines to reach disk (used on shutdown/exit).</summary>
        public static bool Flush(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            lock (Gate)
            {
                while (Pending.Count > 0 || _writing)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0) return false;
                    Monitor.Wait(Gate, (int)Math.Min(remaining, int.MaxValue));
                }
                return true;
            }
        }

        private static void EnsureWriterLocked()
        {
            if (_writer != null && _writer.IsAlive) return;
            var thread = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "dataderby-exporter-Log"
            };
            try { thread.Priority = ThreadPriority.BelowNormal; } catch { }
            thread.Start();
            _writer = thread;
        }

        private static void WriterLoop()
        {
            while (true)
            {
                List<Entry> batch;
                lock (Gate)
                {
                    while (Pending.Count == 0) Monitor.Wait(Gate);
                    batch = new List<Entry>(Pending);
                    Pending.Clear();
                    _writing = true;
                }
                try
                {
                    WriteBatch(batch);
                }
                catch
                {
                    // Logging must never throw or kill the writer.
                }
                finally
                {
                    lock (Gate)
                    {
                        _writing = false;
                        Monitor.PulseAll(Gate);
                    }
                }
            }
        }

        private static void WriteBatch(List<Entry> batch)
        {
            int i = 0;
            while (i < batch.Count)
            {
                string path = batch[i].Path;
                var sb = new StringBuilder(512);
                int j = i;
                while (j < batch.Count && string.Equals(batch[j].Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(batch[j].Line);
                    j++;
                }
                try
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                        FileShare.ReadWrite, 4096, FileOptions.None))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(flushToDisk: true);
                    }
                }
                catch
                {
                    // Mirror behaviour of the original AppendAllText path: a failed write
                    // is swallowed and never surfaces on the caller thread.
                }
                i = j;
            }
        }

        private static void MirrorToConsole(string level, string area, string message, string exSuffix)
        {
            try
            {
                var logger = ExporterPlugin.Logger;
                if (logger == null) return;
                string line = "[" + area + "] " + message + exSuffix;
                if (level == "ERROR") logger.LogError(line);
                else if (level == "WARN" || level == "WARNING") logger.LogWarning(line);
                else logger.LogInfo(line);
            }
            catch
            {
                // BepInEx logger can be torn down during shutdown; never throw.
            }
        }
    }
}
