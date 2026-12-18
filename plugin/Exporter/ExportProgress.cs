using System;
using System.Threading;

namespace DataDerby.Exporter
{
    /// <summary>
    /// Thread-safe progress bus shared by main-thread capture, the background writer,
    /// and the native UI button label. One export runs at a time; ExporterBehaviour
    /// resets this at command start and publishes completion at worker outcome.
    /// Percent is always clamped to 0..100. Report is cheap and safe from any thread.
    /// </summary>
    internal static class ExportProgress
    {
        private sealed class State
        {
            public readonly int Percent;
            public readonly string Stage;

            public State(int percent, string stage)
            {
                Percent = percent;
                Stage = stage ?? "";
            }
        }

        private static State _state = new State(0, "");

        public static int Percent
        {
            get
            {
                int p = Volatile.Read(ref _state).Percent;
                return p > 100 ? 100 : Math.Max(0, p);
            }
        }

        public static string Stage => Volatile.Read(ref _state).Stage ?? "";

        public static void Reset(string stage = "Queued")
        {
            Interlocked.Exchange(ref _state, new State(0, stage));
        }

        /// <summary>
        /// Publish a deterministic progress percentage and short stage label.
        /// Progress is monotonic within an export unless Reset is called.
        /// Percent + stage are published as one immutable state via CAS.
        /// </summary>
        public static void Report(int percent, string stage)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            while (true)
            {
                State current = Volatile.Read(ref _state);
                int nextPercent = Math.Max(current.Percent, clamped);
                string nextStage = !string.IsNullOrEmpty(stage) ? stage : current.Stage;
                if (nextPercent == current.Percent && string.Equals(nextStage, current.Stage, StringComparison.Ordinal))
                    return;
                var next = new State(nextPercent, nextStage);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
                    return;
            }
        }

        /// <summary>Force a value/update (used for resets or explicit completion/failure).</summary>
        public static void Set(int percent, string stage)
        {
            int clamped = Math.Max(0, Math.Min(100, percent));
            while (true)
            {
                State current = Volatile.Read(ref _state);
                string nextStage = stage ?? current.Stage;
                if (current.Percent == clamped && string.Equals(current.Stage, nextStage, StringComparison.Ordinal))
                    return;
                var next = new State(clamped, nextStage);
                if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current))
                    return;
            }
        }
    }
}
