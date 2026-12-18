using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using FM.Match;
using HarmonyLib;
using Il2CppInterop.Runtime;
using SI.Match;

namespace DataDerby.Exporter
{
    internal sealed class BufferedMatchEvent
    {
        public string EventId = "";
        public int? TimeSlice;
        public string Period;
        public string CommentaryEventId;
        public string Kind = "";
        public string Text;
        public bool Finished;
        public string Source = "";
        public DateTime Utc;
    }

    internal sealed class MatchSessionSnapshot
    {
        public bool Truncated;
        public int Dropped;
        public DateTime SessionStartUtc;
        public List<BufferedMatchEvent> Events = new List<BufferedMatchEvent>();
    }

    /// <summary>
    /// Process-wide match event buffer shared between Harmony postfixes and the
    /// main-thread Behaviour. Hook bodies copy only simple values under a lock and
    /// never throw into game code.
    /// </summary>
    internal static class MatchSession
    {
        private static readonly object Gate = new object();
        private static readonly List<BufferedMatchEvent> Events = new List<BufferedMatchEvent>(256);
        private static readonly HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal);
        private static bool _frozen;
        private static bool _sessionLive;
        private static IntPtr _controllerPtr;
        private static DateTime _sessionStartUtc = DateTime.UtcNow;
        private static bool _finalizeRequested;
        private static bool _pendingSquad;
        private static DateTime _pendingSquadRequestedUtc;
        private static long _seq;
        private const int EventCap = 50000;

        public static bool IsFrozen { get { lock (Gate) return _frozen; } }
        public static bool FinalizeRequested { get { lock (Gate) return _finalizeRequested; } }
        public static bool PendingSquad { get { lock (Gate) return _pendingSquad; } }

        public static void OnMatchEvent(string kind, string period, bool finished, int timeSlice, IntPtr controllerPtr)
        {
            try
            {
                lock (Gate)
                {
                    bool newController = controllerPtr != IntPtr.Zero && controllerPtr != _controllerPtr;
                    if (kind == "StateStarted" && (newController || !_sessionLive || _frozen))
                    {
                        ResetLocked(controllerPtr);
                    }
                    else if (newController || (_frozen && !_sessionLive))
                    {
                        // A finished session that was explicitly marked ended must not stay frozen
                        // forever if FM reuses the same controller pointer for the next match.
                        ResetLocked(controllerPtr);
                    }
                    if (_frozen)
                    {
                        return;
                    }
                    if (_controllerPtr == IntPtr.Zero && controllerPtr != IntPtr.Zero)
                    {
                        _controllerPtr = controllerPtr;
                        _sessionLive = true;
                    }
                    string normKind = string.IsNullOrEmpty(kind) ? "StateEvent" : kind;
                    string text = finished ? "finished" : null;
                    string dedupe = "state|" + (timeSlice >= 0 ? timeSlice.ToString(CultureInfo.InvariantCulture) : "") +
                                    "|" + normKind + "|" + (text ?? "");
                    if (Seen.Add(dedupe))
                    {
                        if (Events.Count >= EventCap)
                        {
                            _truncated = true;
                            _dropped++;
                        }
                        else
                        {
                            _seq++;
                            Events.Add(new BufferedMatchEvent
                            {
                                EventId = "state-" + normKind + "-" + (timeSlice >= 0 ? timeSlice.ToString(CultureInfo.InvariantCulture) : "na") + "-" + ShortHash(dedupe),
                                TimeSlice = timeSlice >= 0 ? timeSlice : (int?)null,
                                Period = period,
                                CommentaryEventId = null,
                                Kind = normKind,
                                Text = text,
                                Finished = finished,
                                Source = "match_event_hook",
                                Utc = DateTime.UtcNow
                            });
                        }
                    }
                    if (normKind == "PeriodEnded" && finished)
                    {
                        _finalizeRequested = true;
                        if (ExporterSettings.AutoCaptureSquadAfterMatch)
                        {
                            _pendingSquad = true;
                            _pendingSquadRequestedUtc = DateTime.UtcNow;
                        }
                    }
                }
            }
            catch
            {
                // Never throw into the game from a hook.
            }
        }

        private static bool _truncated;
        private static int _dropped;

        public static void OnCommentary(string id, string text, int timeSlice, bool isFlashing)
        {
            try
            {
                string clean = Clean(text);
                if (clean == null && string.IsNullOrEmpty(id)) return;
                lock (Gate)
                {
                    if (_frozen) return;
                    string dedupe = "commentary|" + timeSlice.ToString(CultureInfo.InvariantCulture) + "|" + (id ?? "") + "|" + (clean ?? "");
                    if (!Seen.Add(dedupe)) return;
                    if (Events.Count >= EventCap)
                    {
                        _truncated = true;
                        _dropped++;
                        return;
                    }
                    _seq++;
                    Events.Add(new BufferedMatchEvent
                    {
                        EventId = "commentary-" + timeSlice.ToString(CultureInfo.InvariantCulture) + "-" + (id ?? "x") + "-" + ShortHash(dedupe),
                        TimeSlice = timeSlice,
                        Period = null,
                        CommentaryEventId = id,
                        Kind = "commentary",
                        Text = clean,
                        Finished = false,
                        Source = "commentary_hook",
                        Utc = DateTime.UtcNow
                    });
                }
            }
            catch
            {
                // Never throw into the game from a hook.
            }
        }

        private static void ResetLocked(IntPtr controllerPtr)
        {
            Events.Clear();
            Seen.Clear();
            _truncated = false;
            _dropped = 0;
            _frozen = false;
            _finalizeRequested = false;
            _sessionLive = true;
            _sessionStartUtc = DateTime.UtcNow;
            _controllerPtr = controllerPtr;
        }

        public static bool ConsumeFinalizeRequest()
        {
            lock (Gate)
            {
                if (!_finalizeRequested) return false;
                _finalizeRequested = false;
                return true;
            }
        }

        public static bool TryConsumePendingSquad(out DateTime requestedUtc)
        {
            lock (Gate)
            {
                if (!_pendingSquad)
                {
                    requestedUtc = default;
                    return false;
                }
                _pendingSquad = false;
                requestedUtc = _pendingSquadRequestedUtc;
                return true;
            }
        }

        public static void ClearPendingSquad()
        {
            lock (Gate) _pendingSquad = false;
        }

        /// <summary>Freeze = true on full time (seals the session); false for a live manual snapshot.</summary>
        public static MatchSessionSnapshot BeginFinalize(bool freeze)
        {
            lock (Gate)
            {
                if (freeze) _frozen = true;
                var snap = new MatchSessionSnapshot
                {
                    Truncated = _truncated,
                    Dropped = _dropped,
                    SessionStartUtc = _sessionStartUtc,
                    Events = new List<BufferedMatchEvent>(Events.Count)
                };
                snap.Events.AddRange(Events);
                return snap;
            }
        }

        public static void MarkEnded()
        {
            lock (Gate)
            {
                _sessionLive = false;
            }
        }

        public static Dictionary<string, object> GetStatus()
        {
            lock (Gate)
            {
                return new Dictionary<string, object>
                {
                    ["bufferedEvents"] = Events.Count,
                    ["frozen"] = _frozen,
                    ["finalizeRequested"] = _finalizeRequested,
                    ["pendingSquad"] = _pendingSquad,
                    ["sessionLive"] = _sessionLive,
                    ["truncated"] = _truncated,
                    ["dropped"] = _dropped,
                    ["eventCap"] = EventCap,
                    ["sessionStartUtc"] = _sessionStartUtc.ToString("O", CultureInfo.InvariantCulture)
                };
            }
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var sb = new System.Text.StringBuilder(s.Length);
            bool inLink = false;
            foreach (char ch in s)
            {
                if (ch == '\u0001') { inLink = true; continue; }
                if (ch == '\u0002' || ch == '\u0003') { inLink = false; continue; }
                if (inLink) continue;
                if (ch < 0x20 && ch != '\r' && ch != '\n' && ch != '\t') continue;
                sb.Append(ch);
            }
            string trimmed = sb.ToString().Trim();
            return trimmed.Length == 0 ? null : trimmed;
        }

        private static string ShortHash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s ?? "")
                {
                    h ^= c;
                    h *= 16777619;
                }
                return h.ToString("x8", CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>Guarded managed Harmony postfixes for match events and commentary.</summary>
    internal static class MatchHooks
    {
        public const string HarmonyId = "com.virenpatel.dataderby-exporter.match";
        private static Harmony _harmony;
        private static bool _attempted;
        private static bool _sendInstalled;
        private static bool _commentaryInstalled;
        private static int _errors;

        public static bool SendMatchEventInstalled => _sendInstalled;
        public static bool SendLineHandledInstalled => _commentaryInstalled;
        public static bool BothInstalled => _sendInstalled && _commentaryInstalled;
        public static int InstalledCount => (_sendInstalled ? 1 : 0) + (_commentaryInstalled ? 1 : 0);
        public static int MissingCount => (_sendInstalled ? 0 : 1) + (_commentaryInstalled ? 0 : 1);
        public static int Errors => _errors;

        public static void Install()
        {
            if (_attempted) return;
            _attempted = true;
            if (!ExporterSettings.EnableMatchHooks)
            {
                PlainLog.Info("hooks", "match hooks disabled by config");
                return;
            }
            try
            {
                _harmony = new Harmony(HarmonyId);
                PatchOne(typeof(MatchPlaybackController), "SendMatchEvent", new[] { typeof(MatchEventKind) },
                    nameof(OnSendMatchEvent), "send-match-event");
                PatchOne(typeof(MatchCommentaryComponent), "SendLineHandled",
                    new[] { typeof(MatchCommentaryComponent.CommentaryInfo) },
                    nameof(OnLineHandled), "commentary-line");
                PlainLog.Info("hooks", "installed sendMatchEvent=" + _sendInstalled + " sendLineHandled=" + _commentaryInstalled);
            }
            catch (Exception ex)
            {
                _errors++;
                PlainLog.Error("hooks", "install failed (fail-open): " + ex.GetType().Name + ": " + ex.Message, ex);
                try { _harmony?.UnpatchSelf(); } catch { }
                _sendInstalled = false;
                _commentaryInstalled = false;
            }
        }

        private static void PatchOne(Type type, string method, Type[] parameters, string postfixName, string label)
        {
            try
            {
                // Never fall back to a parameterless/other overload: postfix arguments are bound
                // positionally and a wrong overload could receive foreign types.
                var original = AccessTools.Method(type, method, parameters);
                if (original == null)
                {
                    PlainLog.Warn("hooks", "anchor missing (fail-open): " + type.FullName + "." + method + "(" +
                        string.Join(",", Array.ConvertAll(parameters, p => p?.Name ?? "?")) + ")");
                    return;
                }
                var postfix = typeof(MatchHooks).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic);
                if (postfix == null)
                {
                    PlainLog.Warn("hooks", "postfix missing: " + postfixName);
                    return;
                }
                _harmony.Patch(original, postfix: new HarmonyMethod(postfix));
                if (label == "send-match-event") _sendInstalled = true;
                else if (label == "commentary-line") _commentaryInstalled = true;
                PlainLog.Info("hooks", "patched " + type.FullName + "." + method);
            }
            catch (Exception ex)
            {
                _errors++;
                PlainLog.Warn("hooks", "patch failed (fail-open) " + type.FullName + "." + method + ": " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void OnSendMatchEvent(MatchPlaybackController __instance, MatchEventKind __0)
        {
            try
            {
                IntPtr ptr = IntPtr.Zero;
                try { if (__instance != null) ptr = __instance.Pointer; } catch { }
                bool finished = false;
                try { finished = __instance != null && __instance.IsFinished; } catch { }
                string period = null;
                int timeSlice = -1;
                try
                {
                    var match = __instance != null ? __instance.Match : null;
                    if (match != null)
                    {
                        try { timeSlice = match.CurrentTimeSlice; } catch { }
                        try { period = match.MatchPeriod.ToString(); } catch { }
                    }
                }
                catch { }
                string kind = __0.ToString();
                MatchSession.OnMatchEvent(kind, period, finished, timeSlice, ptr);
            }
            catch
            {
                // Never throw into game code.
            }
        }

        private static void OnLineHandled(MatchCommentaryComponent __instance, MatchCommentaryComponent.CommentaryInfo __0)
        {
            try
            {
                string id = null;
                string text = null;
                int timeSlice = -1;
                bool flashing = false;
                try { id = __0.ID.ToString(); } catch { }
                try { text = __0.Text; } catch { }
                try { timeSlice = __0.TimeSlice; } catch { }
                try { flashing = __0.IsFlashing; } catch { }
                MatchSession.OnCommentary(id, text, timeSlice, flashing);
            }
            catch
            {
                // Never throw into game code.
            }
        }

        public static Dictionary<string, object> GetStatus()
        {
            return new Dictionary<string, object>
            {
                ["harmonyId"] = HarmonyId,
                ["attempted"] = _attempted,
                ["enabled"] = ExporterSettings.EnableMatchHooks,
                ["sendMatchEvent"] = _sendInstalled,
                ["sendLineHandled"] = _commentaryInstalled,
                ["installed"] = InstalledCount,
                ["missing"] = MissingCount,
                ["errors"] = _errors
            };
        }
    }
}
