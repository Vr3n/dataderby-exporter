using System;
using System.Collections.Generic;
using System.IO;
using DataDerby.Exporter.Capture;
using Il2CppInterop.Runtime;
using SI.Bindable;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using Panel = SI.Bindable.Panel;

namespace DataDerby.Exporter
{
    /// <summary>
    /// Contextual export buttons inserted beside FM's own toolbar controls, plus a
    /// single mod-owned overlay layer (parented to FM's PanelManager-container root)
    /// for the completion card. Colours/sizes come from design/fm27/tokens.json.
    /// </summary>
    internal sealed class ContextualButtons
    {
        private sealed class Entry
        {
            public string Kind = "";
            public string BaseText = "";
            public string PanelId = "";
            public Button Button;
            public bool Hovered;
            public float Width;
            public bool Overlay;
            public bool Shown;
            public string AnchorMode = "";
            public Rect LocalRect;
        }

        private sealed class DropdownCandidate
        {
            public VisualElement Element;
            public Rect Bounds;
            public string Text = "";
        }

        private sealed class TitleCandidate
        {
            public VisualElement Element;
            public Rect TitleRect;
            public Rect GroupRect;
            public bool StrongClass;
            public string Classes = "";
        }

        // Exact FM27 semantic tokens (design/fm27/design-language.md §1, §2, §6).
        private static readonly Color BgButton = new Color(30f / 255f, 33f / 255f, 41f / 255f, 1f);       // --colours-ui-soft #1E2129
        private static readonly Color BgButtonHover = new Color(46f / 255f, 49f / 255f, 56f / 255f, 1f);  // --colours-ui-strong #2E3138
        private static readonly Color BorderButton = new Color(230f / 255f, 230f / 255f, 250f / 255f, 0.12f); // alpha-light-12
        private static readonly Color BorderHover = new Color(230f / 255f, 230f / 255f, 250f / 255f, 0.20f);  // alpha-light-20
        private static readonly Color TextPrimary = new Color(235f / 255f, 235f / 255f, 235f / 255f, 1f); // #EBEBEB
        private static readonly Color TextSoft = new Color(183f / 255f, 183f / 255f, 185f / 255f, 1f);    // #B7B7B9
        private static readonly Color CardBg = new Color(22f / 255f, 24f / 255f, 29f / 255f, 1f);          // --colours-ui-base #16181D
        private static readonly Color CardBorder = new Color(230f / 255f, 230f / 255f, 250f / 255f, 0.12f);

        private readonly List<Entry> _entries = new List<Entry>();
        private float _scanTimer = 1f;
        private bool _disabled;
        private int _errors;
        private bool _lastBusy;
        private string _lastResultKey = "";
        private string _lastMessage = "";
        private VisualElement _hostRoot;
        private VisualElement _layer;
        private VisualElement _toast;
        private DateTime _toastUntilUtc = DateTime.MinValue;
        private DateTime _toastResultAt = DateTime.MinValue;
        private bool _hostWarned;
        private bool _maintainWarned;
        private bool _rootLogged;
        private bool _overlayLogInit;
        private bool _overlayLogShown;
        private string _overlayLogPanel = "";
        private string _overlayLogMode = "";
        private string _overlayLogHiddenReason = "";
        private float _overlayLogX;
        private float _overlayLogY;

        public void Tick(ExporterBehaviour owner)
        {
            if (_disabled || owner == null) return;
            try
            {
                Prune();
                _scanTimer += Time.unscaledDeltaTime;
                if (_scanTimer >= 0.5f)
                {
                    _scanTimer = 0f;
                    Maintain(owner);
                }
                if (_entries.Count > 0)
                {
                    PollPointer(owner);
                    UpdateState(owner);
                }
                UpdateToast(owner);
            }
            catch (Exception ex)
            {
                _errors++;
                PlainLog.Warn("buttons", "tick error #" + _errors + ": " + ex.GetType().Name + ": " + ex.Message);
                if (_errors >= 3)
                {
                    _disabled = true;
                    PlainLog.Warn("buttons", "contextual buttons disabled after 3 errors");
                    Detach();
                }
            }
        }

        public void Detach()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                try { e.Button?.RemoveFromHierarchy(); } catch { }
                if (!e.Overlay)
                    PlainLog.Info("buttons", "hidden kind=" + e.Kind + " panel=" + e.PanelId + " reason=detach");
            }
            _entries.Clear();
            try { _toast?.RemoveFromHierarchy(); } catch { }
            _toast = null;
            try
            {
                if (_layer != null)
                {
                    _layer.style.display = DisplayStyle.None;
                    _layer.RemoveFromHierarchy();
                }
            }
            catch { }
            _layer = null;
            _hostRoot = null;
            try
            {
                if (_overlayLogInit && _overlayLogShown)
                    LogOverlayVisibility(false, "", "", default(Rect), default(Rect), "overlay detached");
            }
            catch { }
        }

        private void Prune()
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                bool alive = false;
                if (e.Overlay)
                {
                    try
                    {
                        alive = e.Button != null && _layer != null && _layer.panel != null &&
                                _layer.parent != null && _layer.IndexOf(e.Button) >= 0;
                    }
                    catch { alive = false; }
                }
                else
                {
                    try { alive = e.Button != null && e.Button.panel != null && e.Button.parent != null; } catch { alive = false; }
                }
                if (alive) continue;
                try { e.Button?.RemoveFromHierarchy(); } catch { }
                if (e.Overlay)
                    LogOverlayVisibility(false, "", "", default(Rect), default(Rect), "overlay button pruned (layer detached or invalid)");
                else
                    PlainLog.Info("buttons", "hidden kind=" + e.Kind + " panel=" + e.PanelId + " reason=panel-or-button-detached");
                _entries.RemoveAt(i);
            }
        }

        private bool HasLive(string kind)
        {
            for (int i = 0; i < _entries.Count; i++)
                if (_entries[i].Kind == kind) return true;
            return false;
        }

        private void Maintain(ExporterBehaviour owner)
        {
            List<Panel> panels;
            try
            {
                var manager = PanelManager.Instance;
                if (manager == null)
                {
                    if (!_maintainWarned) { _maintainWarned = true; PlainLog.Warn("buttons", "maintain skipped: PanelManager.Instance is null"); }
                    return;
                }
                panels = new List<Panel>(8);
                var list = new Il2CppSystem.Collections.Generic.List<Panel>();
                manager.GetAllOpenPanels(list);
                for (int i = 0; i < list.Count; i++)
                {
                    Panel p = null;
                    try { p = list[i]; } catch { }
                    if (p != null) panels.Add(p);
                }
            }
            catch (Exception ex)
            {
                if (!_maintainWarned) { _maintainWarned = true; PlainLog.Warn("buttons", "maintain failed: " + ex.GetType().Name + ": " + ex.Message); }
                return;
            }

            MaintainCompetitionOverlay(owner, panels);
            EnsureKind(owner, panels, "players");
            EnsureKind(owner, panels, "squad");
        }

        private void EnsureKind(ExporterBehaviour owner, List<Panel> panels, string kind)
        {
            if (HasLive(kind)) return;
            Panel best = null;
            int bestPriority = -1;
            VisualElement bestAnchor = null;
            bool bestAppend = false;

            for (int pi = 0; pi < panels.Count; pi++)
            {
                var panel = panels[pi];
                if (panel == null) continue;
                string id = PanelId(panel);
                if (!MatchesTarget(kind, id)) continue;
                if (!IsPanelUsable(panel)) continue;
                var anchor = FindAnchor(panel, out bool append);
                if (anchor == null) continue;
                int priority = PanelPriority(kind, id);
                if (priority > bestPriority)
                {
                    bestPriority = priority;
                    best = panel;
                    bestAnchor = anchor;
                    bestAppend = append;
                }
            }
            if (best == null || bestAnchor == null) return;

            string baseText;
            float width;
            if (kind == "squad") { baseText = "Export Squad"; width = 124f; }
            else if (kind == "players") { baseText = "Export Scouting"; width = 134f; }
            else { baseText = "Export Competition"; width = 154f; }

            var button = CreateContextButton(kind, baseText, width, false);
            PlaceAfter(bestAnchor, button, bestAppend);
            _entries.Add(new Entry
            {
                Kind = kind,
                BaseText = baseText,
                PanelId = PanelId(best),
                Button = button,
                Width = width
            });
            Rect anchorRect = SafeRect(bestAnchor);
            PlainLog.Info("buttons", "shown kind=" + kind + " panel=" + PanelId(best) + " at x=" + Fmt(anchorRect.x) +
                " y=" + Fmt(anchorRect.y) + " mode=inserted anchor=" + Describe(bestAnchor));
        }

        // ------------------------------------------------------------ competition overlay button

        private const float OverlayButtonWidth = 154f;
        private const float OverlayButtonHeight = 32f;
        private const float OverlayEdgePadding = 16f;
        private const float StatsCardTopOffset = 44f;
        private const float StagesAnchorGap = 8f;
        private const float StagesTopBandBottom = 56f;

        private static Button CreateContextButton(string kind, string baseText, float width, bool overlay)
        {
            var button = new Button { text = baseText };
            button.name = "dataderby-export-" + kind + "-button";
            button.pickingMode = PickingMode.Position;
            button.AddToClassList("sibutton");
            if (overlay)
            {
                button.style.position = Position.Absolute;
                button.style.marginLeft = 0f;
                button.style.marginRight = 0f;
                button.style.marginTop = 0f;
                button.style.marginBottom = 0f;
            }
            else
            {
                button.style.marginLeft = 8f;
                button.style.marginRight = 0f;
            }
            button.style.flexShrink = 0f;
            button.style.width = width;
            button.style.minWidth = width;
            button.style.maxWidth = width;
            button.style.height = 32f;
            button.style.minHeight = 32f;
            button.style.maxHeight = 32f;
            button.style.fontSize = 12f;
            button.style.paddingLeft = 12f;
            button.style.paddingRight = 12f;
            button.style.paddingTop = 8f;
            button.style.paddingBottom = 8f;
            button.style.whiteSpace = WhiteSpace.NoWrap;
            button.style.color = TextPrimary;
            button.style.backgroundColor = BgButton;
            SetBorder(button, 1f, BorderButton);
            SetRadius(button, 4f);
            return button;
        }

        private void MaintainCompetitionOverlay(ExporterBehaviour owner, List<Panel> panels)
        {
            Entry entry = null;
            for (int i = 0; i < _entries.Count; i++)
            {
                var existing = _entries[i];
                if (existing.Kind == "competition" && existing.Overlay) { entry = existing; break; }
            }

            if (!EnsureOverlayLayer() || _layer == null || _layer.panel == null)
            {
                HideOverlayEntry(entry, "overlay layer unavailable (no valid UIDocument host root or layer panel)");
                return;
            }

            Panel best = null;
            string bestId = "";
            int bestPriority = -1;
            int matched = 0;
            int unusable = 0;
            int invisible = 0;

            for (int pi = 0; pi < panels.Count; pi++)
            {
                var panel = panels[pi];
                if (panel == null) continue;
                string id = PanelId(panel);
                if (!MatchesTarget("competition", id)) continue;
                matched++;
                if (!IsPanelUsable(panel)) { unusable++; continue; }
                if (!IsOverlayPanelVisible(panel)) { invisible++; continue; }

                int priority = PanelPriority("competition", id);
                if (priority > bestPriority)
                {
                    bestPriority = priority;
                    best = panel;
                    bestId = id;
                }
            }

            if (best == null)
            {
                string reason = matched == 0
                    ? "no open competition panel matched (open=" + panels.Count + ")"
                    : "no usable visible competition panel (matched=" + matched + " unusable=" + unusable +
                      " hidden=" + invisible + " open=" + panels.Count + ")";
                HideOverlayEntry(entry, reason);
                return;
            }

            Rect bestWorld = default(Rect);
            string bestMode = "";
            Rect local = default(Rect);
            bool geometryOk = false;
            if (TryComputeOverlayWorldRect(best, bestId, out bestWorld, out bestMode) &&
                Finite(bestWorld) &&
                TryWorldToOverlayLocal(_layer, bestWorld, out local))
            {
                geometryOk = true;
            }
            else
            {
                // Guaranteed visible fallback: 154x32 at layer top-right below the title bar
                // (right 24, top 96), shifted if needed so it never overlaps a native dropdown.
                Rect fallbackLocal;
                string fallbackMode;
                if (TryComputeLayerFallback(panels, out fallbackLocal, out fallbackMode))
                {
                    local = fallbackLocal;
                    bestMode = fallbackMode;
                    geometryOk = true;
                    try
                    {
                        Rect lr = SafeRect(_layer);
                        bestWorld = Finite(lr)
                            ? new Rect(lr.x + local.x, lr.y + local.y, local.width, local.height)
                            : new Rect(local.x, local.y, local.width, local.height);
                    }
                    catch { bestWorld = new Rect(local.x, local.y, local.width, local.height); }
                }
            }

            if (!geometryOk || !PlausibleRect(local))
            {
                HideOverlayEntry(entry, "no clear overlay position for panel " + bestId +
                    " (header collision and layer fallback unavailable)");
                return;
            }

            if (entry == null)
            {
                var created = CreateContextButton("competition", "Export Competition", OverlayButtonWidth, true);
                if (created == null)
                {
                    HideOverlayEntry(null, "could not create overlay button");
                    return;
                }
                created.style.display = DisplayStyle.None;
                _layer.Add(created);
                entry = new Entry
                {
                    Kind = "competition",
                    BaseText = "Export Competition",
                    PanelId = "",
                    Button = created,
                    Width = OverlayButtonWidth,
                    Overlay = true,
                    Shown = false
                };
                _entries.Add(entry);
                UpdateStateCore(owner, entry);
                try { entry.Button.SetEnabled(!owner.UiBusy); } catch { }
                ApplyHover(entry, false);
            }
            else if (entry.Button == null)
            {
                var created = CreateContextButton("competition", "Export Competition", OverlayButtonWidth, true);
                if (created == null)
                {
                    HideOverlayEntry(entry, "could not create overlay button");
                    return;
                }
                created.style.display = DisplayStyle.None;
                _layer.Add(created);
                entry.Button = created;
                entry.Shown = false;
                entry.Hovered = false;
                UpdateStateCore(owner, entry);
            }
            else if (_layer.IndexOf(entry.Button) < 0)
            {
                try { entry.Button.RemoveFromHierarchy(); } catch { }
                try { entry.Button.style.display = DisplayStyle.None; } catch { }
                entry.Shown = false;
                _layer.Add(entry.Button);
            }

            entry.PanelId = bestId;
            entry.AnchorMode = bestMode;
            entry.LocalRect = local;
            ApplyOverlayRect(entry.Button, local);
            if (!entry.Shown)
            {
                entry.Shown = true;
                entry.Hovered = false;
                try { entry.Button.style.display = DisplayStyle.Flex; } catch { }
                try { entry.Button.SetEnabled(!owner.UiBusy); } catch { }
                ApplyHover(entry, false);
            }
            else
            {
                try { entry.Button.style.display = DisplayStyle.Flex; } catch { }
            }
            LogOverlayVisibility(true, bestId, bestMode, local, bestWorld, "");
        }

        private void HideOverlayEntry(Entry e, string reason)
        {
            if (e != null)
            {
                e.Shown = false;
                if (e.Button != null)
                {
                    try { e.Button.style.display = DisplayStyle.None; } catch { }
                }
                if (e.Hovered)
                {
                    e.Hovered = false;
                    ApplyHover(e, false);
                }
                e.PanelId = "";
                e.AnchorMode = "";
                e.LocalRect = default(Rect);
            }
            LogOverlayVisibility(false, "", "", default(Rect), default(Rect), reason);
        }

        private void LogOverlayVisibility(bool shown, string panelId, string mode, Rect local, Rect world, string hiddenReason)
        {
            try
            {
                if (shown)
                {
                    bool same = _overlayLogInit && _overlayLogShown &&
                                string.Equals(_overlayLogPanel, panelId ?? "", StringComparison.OrdinalIgnoreCase) &&
                                _overlayLogMode == (mode ?? "") &&
                                Math.Abs(_overlayLogX - local.x) < 0.5f &&
                                Math.Abs(_overlayLogY - local.y) < 0.5f;
                    if (same) return;
                    _overlayLogInit = true;
                    _overlayLogShown = true;
                    _overlayLogPanel = panelId ?? "";
                    _overlayLogMode = mode ?? "";
                    _overlayLogX = local.x;
                    _overlayLogY = local.y;
                    _overlayLogHiddenReason = "";
                    PlainLog.Info("buttons", "shown kind=competition panel=" + (panelId ?? "?") +
                        " at x=" + Fmt(local.x) + " y=" + Fmt(local.y) +
                        " worldX=" + Fmt(world.x) + " worldY=" + Fmt(world.y) +
                        " mode=" + (mode ?? ""));
                }
                else
                {
                    string reason = string.IsNullOrEmpty(hiddenReason) ? "unspecified" : hiddenReason;
                    if (_overlayLogInit && !_overlayLogShown && _overlayLogHiddenReason == reason) return;
                    _overlayLogInit = true;
                    _overlayLogShown = false;
                    _overlayLogPanel = "";
                    _overlayLogMode = "";
                    _overlayLogHiddenReason = reason;
                    PlainLog.Info("buttons", "hidden kind=competition reason=" + reason);
                }
            }
            catch { }
        }

        private static string Fmt(float v)
        {
            return v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static bool IsOverlayPanelVisible(Panel panel)
        {
            if (panel == null) return false;
            try { if (!panel.visible) return false; } catch { }
            try { if (panel.resolvedStyle.display == DisplayStyle.None) return false; } catch { }
            try { if (panel.resolvedStyle.visibility == Visibility.Hidden) return false; } catch { }
            Rect r = SafeRect(panel);
            return Finite(r) && r.width > 20f && r.height > 20f;
        }

        private static bool IsVisibleOverlayChild(VisualElement el)
        {
            try
            {
                if (el == null) return false;
                VisualElement cur = el;
                for (int depth = 0; depth < 64 && cur != null; depth++)
                {
                    if (!cur.visible) return false;
                    try { if (cur.resolvedStyle.display == DisplayStyle.None) return false; } catch { }
                    try { if (cur.resolvedStyle.visibility == Visibility.Hidden) return false; } catch { }
                    cur = cur.parent;
                }
                var r = el.worldBound;
                return Finite(r) && r.width > 1f && r.height > 1f;
            }
            catch { return false; }
        }

        private bool TryComputeLayerFallback(List<Panel> openPanels, out Rect localRect, out string mode)
        {
            localRect = default(Rect);
            mode = "";
            if (_layer == null || _layer.panel == null) return false;
            float layerW = 0f;
            float layerH = 0f;
            try
            {
                Rect lr = _layer.worldBound;
                if (Finite(lr) && lr.width > 1f && lr.height > 1f)
                {
                    layerW = lr.width;
                    layerH = lr.height;
                }
            }
            catch { }
            if (layerW <= 1f || layerH <= 1f || !Finite(layerW) || !Finite(layerH))
            {
                try
                {
                    var vt = _layer.panel.visualTree;
                    if (vt != null)
                    {
                        Rect vr = vt.worldBound;
                        if (Finite(vr) && vr.width > 1f && vr.height > 1f)
                        {
                            layerW = vr.width;
                            layerH = vr.height;
                        }
                    }
                }
                catch { }
            }
            if (layerW <= 1f || layerH <= 1f || !Finite(layerW) || !Finite(layerH)) return false;
            Rect layerRect = SafeRect(_layer);
            if (!Finite(layerRect)) return false;

            var dropdowns = new List<Rect>(32);
            try
            {
                if (openPanels != null)
                {
                    for (int i = 0; i < openPanels.Count; i++)
                    {
                        var p = openPanels[i];
                        if (p != null && IsOverlayPanelVisible(p)) CollectVisibleDropdownRects(p, dropdowns);
                    }
                }
                CollectVisibleDropdownRects(_hostRoot, dropdowns);
            }
            catch { }

            const float rightPad = 24f;
            const float preferredTop = 96f;
            const float rowStep = 40f;
            for (int col = 0; col < 6; col++)
            {
                float x = layerW - rightPad - OverlayButtonWidth - col * (OverlayButtonWidth + 16f);
                if (x < 8f) break;
                int guard = 0;
                for (float y = preferredTop; y <= layerH - 8f - OverlayButtonHeight + 0.5f && guard++ < 128; y += rowStep)
                {
                    var cand = new Rect(x, y, OverlayButtonWidth, OverlayButtonHeight);
                    if (!PlausibleRect(cand)) continue;
                    if (cand.x < 0f || cand.xMax > layerW + 0.5f || cand.yMax > layerH + 0.5f) continue;
                    var worldCand = new Rect(layerRect.x + cand.x, layerRect.y + cand.y, cand.width, cand.height);
                    if (OverlapsAnyControl(worldCand, dropdowns, 4f)) continue;
                    localRect = cand;
                    mode = col == 0 && Math.Abs(y - preferredTop) < 0.5f
                        ? "layer-top-right-below-title (right 24, top 96)"
                        : "layer-top-right-below-title (lane col=" + col + " y=" + Fmt(y) + ")";
                    return true;
                }
            }

            float shortY = Math.Max(8f, layerH - 24f - OverlayButtonHeight);
            float shortX = Math.Max(8f, layerW - rightPad - OverlayButtonWidth);
            var shortCand = new Rect(shortX, shortY, OverlayButtonWidth, OverlayButtonHeight);
            if (PlausibleRect(shortCand) && shortCand.xMax <= layerW + 0.5f && shortCand.yMax <= layerH + 0.5f)
            {
                var worldCand = new Rect(layerRect.x + shortCand.x, layerRect.y + shortCand.y, shortCand.width, shortCand.height);
                if (!OverlapsAnyControl(worldCand, dropdowns, 4f))
                {
                    localRect = shortCand;
                    mode = "layer-top-right-below-title (short layer fallback)";
                    return true;
                }
            }
            return false;
        }

        private static void CollectVisibleDropdownRects(VisualElement root, List<Rect> rects)
        {
            if (root == null || rects == null) return;
            try
            {
                var stack = new Stack<VisualElement>();
                stack.Push(root);
                int guard = 0;
                while (stack.Count > 0 && guard++ < 20000)
                {
                    VisualElement el = null;
                    try { el = stack.Pop(); } catch { el = null; }
                    if (el == null) continue;
                    try
                    {
                        if (SafeName(el).StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                        bool isDropdown = false;
                        try { isDropdown = el.TryCast<SIDropdown>() != null; } catch { isDropdown = false; }
                        if (isDropdown)
                        {
                            if (IsVisibleOverlayChild(el))
                            {
                                Rect r = el.worldBound;
                                if (Finite(r) && r.width > 0f && r.height > 0f) rects.Add(r);
                            }
                            continue;
                        }
                    }
                    catch { }
                    try
                    {
                        int n = el.childCount;
                        for (int i = n - 1; i >= 0; i--)
                        {
                            VisualElement c = null;
                            try { c = el.ElementAt(i); } catch { }
                            if (c != null) stack.Push(c);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private bool TryComputeOverlayWorldRect(Panel panel, string id, out Rect worldRect, out string mode)
        {
            worldRect = default(Rect);
            mode = "";
            Rect pr = SafeRect(panel);
            if (!Finite(pr) || pr.width <= 20f || pr.height <= 20f) return false;

            if (id.Equals("CompetitionStagesCard", StringComparison.OrdinalIgnoreCase))
            {
                var controls = new List<Rect>(24);
                Rect scope;
                string why;
                bool hasAnchor = TryFindStagesScopeDropdown(panel, pr, controls, out scope, out why);
                if (hasAnchor && Finite(scope) && scope.width > 0f && scope.height > 0f)
                {
                    float x = scope.xMax + StagesAnchorGap;
                    float y = scope.center.y - OverlayButtonHeight * 0.5f;
                    if (Finite(x) && Finite(y))
                    {
                        var primary = new Rect(x, y, OverlayButtonWidth, OverlayButtonHeight);
                        // Keep the button inside the card and clear of every visible native header control
                        // (scope dropdown, view dropdown, buttons, etc.).
                        if (PlausibleRect(primary) &&
                            primary.x >= pr.x - 1f && primary.xMax <= pr.xMax + 1f &&
                            !OverlapsAnyControl(primary, controls, 4f))
                        {
                            worldRect = primary;
                            mode = "stages-dropdown:" + why;
                            return true;
                        }
                    }
                }

                // Alternative: dock inside the panel header's top-right corner, 16px token padding,
                // or another top-right lane below it that is clear of every visible native control.
                float altX = pr.xMax - OverlayEdgePadding - OverlayButtonWidth;
                float[] altOffsets = { OverlayEdgePadding, StatsCardTopOffset, 60f, 76f };
                for (int oi = 0; oi < altOffsets.Length; oi++)
                {
                    float altY = pr.y + altOffsets[oi];
                    if (!Finite(altX) || !Finite(altY)) continue;
                    var alt = new Rect(altX, altY, OverlayButtonWidth, OverlayButtonHeight);
                    if (PlausibleRect(alt) && !OverlapsAnyControl(alt, controls, 4f))
                    {
                        worldRect = alt;
                        mode = oi == 0 ? "stages-top-right-16" : "stages-top-right-clear-" + Fmt(altOffsets[oi]);
                        return true;
                    }
                }
                return false;
            }

            var panelControls = new List<Rect>(24);
            CollectNativeControls(panel, panelControls);
            float left = pr.xMax - OverlayEdgePadding - OverlayButtonWidth;
            if (!Finite(left)) return false;
            if (id.Equals("CompetitionSite", StringComparison.OrdinalIgnoreCase))
            {
                var allControls = new List<Rect>(panelControls);
                Rect titleWorld;
                string titleMode;
                if (TryComputeBesideCompetitionTitle(panel, pr, allControls, out titleWorld, out titleMode))
                {
                    worldRect = titleWorld;
                    mode = titleMode;
                    return true;
                }
                float[] siteOffsets = { OverlayEdgePadding, StatsCardTopOffset, 60f, 76f };
                for (int oi = 0; oi < siteOffsets.Length; oi++)
                {
                    float top = pr.y + siteOffsets[oi];
                    if (!Finite(top)) continue;
                    var cand = new Rect(left, top, OverlayButtonWidth, OverlayButtonHeight);
                    if (!PlausibleRect(cand)) continue;
                    if (OverlapsAnyControl(cand, allControls, 4f)) continue;
                    worldRect = cand;
                    mode = "site-top-right-fallback-" + Fmt(siteOffsets[oi]);
                    return true;
                }
                return false;
            }

            float[] cardOffsets = { StatsCardTopOffset, OverlayEdgePadding, 60f, 76f };
            for (int oi = 0; oi < cardOffsets.Length; oi++)
            {
                float top = pr.y + cardOffsets[oi];
                if (!Finite(top)) continue;
                var cand = new Rect(left, top, OverlayButtonWidth, OverlayButtonHeight);
                if (!PlausibleRect(cand)) continue;
                if (OverlapsAnyControl(cand, panelControls, 4f)) continue;
                worldRect = cand;
                mode = oi == 0 ? "card-top-right-16" : "card-top-right-clear-" + Fmt(cardOffsets[oi]);
                return true;
            }
            return false;
        }

        private bool TryComputeBesideCompetitionTitle(
            Panel panel, Rect pr, List<Rect> controls, out Rect worldRect, out string mode)
        {
            worldRect = default(Rect);
            mode = "";
            if (panel == null || !Finite(pr)) return false;
            var candidates = new List<TitleCandidate>(4);
            var stack = new Stack<VisualElement>();
            stack.Push(panel);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 20000)
            {
                VisualElement el = null;
                try { el = stack.Pop(); } catch { el = null; }
                if (el == null) continue;
                try
                {
                    string nm = SafeName(el);
                    if (nm.StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                    string cls = ClassesOf(el).ToLowerInvariant();
                    bool strong = cls.Contains("ios-fm-universe-title") || cls.Contains("fm-universe-xlarge");
                    bool weak = cls.Contains("fm-universe-title");
                    if (strong || weak)
                    {
                        var te = el.TryCast<TextElement>();
                        if (te != null && !string.IsNullOrWhiteSpace(te.text) && IsVisibleOverlayChild(el))
                        {
                            Rect r = el.worldBound;
                            if (Finite(r) && r.width >= 20f && r.height >= 10f &&
                                r.x >= pr.x - 2f && r.x <= pr.x + pr.width * 0.65f &&
                                r.y >= pr.y - 4f && r.y <= pr.y + 150f)
                            {
                                Rect group = r;
                                try
                                {
                                    var parent = el.parent;
                                    if (parent != null)
                                    {
                                        Rect pRect = SafeRect(parent);
                                        if (Finite(pRect) && pRect.width >= r.width - 1f && pRect.width <= r.width + 280f &&
                                            pRect.height >= r.height - 4f && pRect.height <= 84f &&
                                            pRect.x >= pr.x - 2f && pRect.x <= r.x + 4f && pRect.y >= pr.y - 2f)
                                            group = pRect;
                                    }
                                }
                                catch { }
                                candidates.Add(new TitleCandidate { Element = el, TitleRect = r, GroupRect = group, StrongClass = strong, Classes = cls });
                            }
                        }
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null;
                        try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            if (candidates.Count == 0) return false;
            candidates.Sort((a, b) =>
            {
                if (a.StrongClass != b.StrongClass) return a.StrongClass ? -1 : 1;
                int c = b.TitleRect.width.CompareTo(a.TitleRect.width);
                if (c != 0) return c;
                return a.TitleRect.y.CompareTo(b.TitleRect.y);
            });
            Rect title = candidates[0].TitleRect;
            Rect titleGroup = candidates[0].GroupRect;
            float gap = 12f;
            float y = titleGroup.center.y - OverlayButtonHeight * 0.5f;
            float minY = pr.y + 8f;
            float maxY = pr.y + pr.height - OverlayButtonHeight - 8f;
            if (y < minY) y = minY;
            if (y > maxY) y = maxY;
            var blockers = new List<Rect>(controls ?? new List<Rect>());
            try { CollectHeaderTextBlockers(panel, pr, blockers); } catch { }
            try
            {
                var titleEl = candidates[0].Element;
                var titlePanel = titleEl != null ? titleEl.panel : null;
                var rootTree = titlePanel != null ? titlePanel.visualTree : null;
                if (rootTree != null) CollectHeaderTextBlockers(rootTree, pr, blockers);
            }
            catch { }
            float x = titleGroup.xMax + gap;
            for (int attempt = 0; attempt < 16; attempt++)
            {
                if (x + OverlayButtonWidth > pr.xMax - 8f) break;
                var cand = new Rect(x, y, OverlayButtonWidth, OverlayButtonHeight);
                if (!PlausibleRect(cand)) break;
                Rect blocker;
                if (!TryFindControlBlocker(cand, blockers, 4f, out blocker))
                {
                    worldRect = cand;
                    mode = "site-beside-title x=" + Fmt(x) + " y=" + Fmt(y) +
                           " titleEnd=" + Fmt(titleGroup.xMax) + " titleW=" + Fmt(title.width);
                    return true;
                }
                float next = blocker.xMax + gap;
                if (next <= x + 1f) next = x + 16f;
                x = next;
            }
            return false;
        }

        private static void CollectHeaderTextBlockers(VisualElement root, Rect pr, List<Rect> controls)
        {
            if (root == null || controls == null || !Finite(pr)) return;
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 40000)
            {
                VisualElement el = null;
                try { el = stack.Pop(); } catch { el = null; }
                if (el == null) continue;
                try
                {
                    Rect er = SafeRect(el);
                    if (Finite(er) && er.width > 0f && er.height > 0f &&
                        (er.yMax < pr.y - 4f || er.y > pr.y + 180f || er.xMax < pr.x - 4f || er.x > pr.xMax))
                        continue;
                }
                catch { }
                try
                {
                    if (SafeName(el).StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                    var te = el.TryCast<TextElement>();
                    if (te != null && !string.IsNullOrWhiteSpace(te.text) && IsVisibleOverlayChild(el))
                    {
                        Rect r = el.worldBound;
                        if (Finite(r) && r.width >= 2f && r.height >= 2f &&
                            r.x >= pr.x - 4f && r.x <= pr.xMax && r.y >= pr.y - 4f && r.y <= pr.y + 180f &&
                            r.width <= 800f && r.height <= 84f)
                        {
                            controls.Add(r);
                            try
                            {
                                var parent = el.parent;
                                if (parent != null)
                                {
                                    Rect pRect = SafeRect(parent);
                                    if (Finite(pRect) && pRect.width >= r.width - 1f && pRect.width <= r.width + 200f &&
                                        pRect.height >= r.height - 2f && pRect.height <= 78f &&
                                        pRect.x >= pr.x - 4f && pRect.x <= pr.xMax && pRect.y >= pr.y - 4f && pRect.y <= pr.y + 180f)
                                        controls.Add(pRect);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null;
                        try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
        }

        private static bool TryFindControlBlocker(Rect candidate, List<Rect> controls, float margin, out Rect blocker)
        {
            blocker = default(Rect);
            if (controls == null || controls.Count == 0) return false;
            Rect best = default(Rect);
            bool found = false;
            for (int i = 0; i < controls.Count; i++)
            {
                Rect c = controls[i];
                if (!Finite(c) || c.width <= 0f || c.height <= 0f) continue;
                var expanded = new Rect(c.x - margin, c.y - margin, c.width + margin * 2f, c.height + margin * 2f);
                if (!candidate.Overlaps(expanded)) continue;
                if (!found || c.xMax > best.xMax)
                {
                    best = c;
                    found = true;
                }
            }
            if (found) blocker = best;
            return found;
        }

        private static void CollectNativeControls(VisualElement root, List<Rect> controls)
        {
            if (root == null || controls == null) return;
            try
            {
                var stack = new Stack<VisualElement>();
                stack.Push(root);
                int guard = 0;
                while (stack.Count > 0 && guard++ < 20000)
                {
                    VisualElement el = null;
                    try { el = stack.Pop(); } catch { el = null; }
                    if (el == null) continue;
                    try
                    {
                        if (SafeName(el).StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                        bool isDropdown = false;
                        try { isDropdown = el.TryCast<SIDropdown>() != null; } catch { isDropdown = false; }
                        if (isDropdown)
                        {
                            if (IsVisibleOverlayChild(el))
                            {
                                Rect r = el.worldBound;
                                if (Finite(r) && r.width > 0f && r.height > 0f) controls.Add(r);
                            }
                            continue;
                        }
                        if (IsVisibleOverlayChild(el))
                        {
                            Rect r = el.worldBound;
                            if (Finite(r) && LooksLikeNativeControl(el, r))
                            {
                                controls.Add(r);
                                continue;
                            }
                        }
                    }
                    catch { }
                    try
                    {
                        int n = el.childCount;
                        for (int i = n - 1; i >= 0; i--)
                        {
                            VisualElement c = null;
                            try { c = el.ElementAt(i); } catch { }
                            if (c != null) stack.Push(c);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool TryFindStagesScopeDropdown(Panel panel, Rect pr, List<Rect> controls, out Rect scope, out string reason)
        {
            scope = default(Rect);
            reason = "";
            var candidates = new List<DropdownCandidate>();
            var stack = new Stack<VisualElement>();
            stack.Push(panel);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 20000)
            {
                VisualElement el = null;
                try { el = stack.Pop(); } catch { el = null; }
                if (el == null) continue;
                try
                {
                    if (SafeName(el).StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                    bool isDropdown = false;
                    try { isDropdown = el.TryCast<SIDropdown>() != null; } catch { isDropdown = false; }
                    if (isDropdown)
                    {
                        if (IsVisibleOverlayChild(el))
                        {
                            Rect r = el.worldBound;
                            if (Finite(r))
                            {
                                controls.Add(r);
                                if (r.width > 20f && r.height > 6f && IsInStagesTopBand(pr, r))
                                {
                                    candidates.Add(new DropdownCandidate
                                    {
                                        Element = el,
                                        Bounds = r,
                                        Text = GatherText(el, 160)
                                    });
                                }
                            }
                        }
                        // SIDropdown children are its internal labels/icons; the dropdown itself is the anchor.
                        continue;
                    }
                    if (IsVisibleOverlayChild(el))
                    {
                        Rect r = el.worldBound;
                        if (Finite(r) && LooksLikeNativeControl(el, r))
                        {
                            controls.Add(r);
                            // One rect per control; skip its internal label/icon children.
                            continue;
                        }
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null;
                        try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }

            if (candidates.Count == 0) return false;
            candidates.Sort((a, b) =>
            {
                int cx = a.Bounds.x.CompareTo(b.Bounds.x);
                if (cx != 0) return cx;
                return a.Bounds.y.CompareTo(b.Bounds.y);
            });

            DropdownCandidate chosen = null;
            if (candidates.Count >= 3 && ContainsOverall(candidates[2].Text))
            {
                chosen = candidates[2];
                reason = "third-overall";
            }
            if (chosen == null)
            {
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    if (ContainsOverall(candidates[i].Text))
                    {
                        chosen = candidates[i];
                        reason = "overall";
                        break;
                    }
                }
            }
            if (chosen == null)
            {
                float limit = pr.x + 900f;
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    if (candidates[i].Bounds.x < limit)
                    {
                        chosen = candidates[i];
                        reason = "rightmost-top-band";
                        break;
                    }
                }
            }
            if (chosen == null) return false;
            scope = chosen.Bounds;
            return Finite(scope) && scope.width > 0f && scope.height > 0f;
        }

        private static bool IsInStagesTopBand(Rect pr, Rect r)
        {
            if (!Finite(pr) || !Finite(r)) return false;
            if (r.x < pr.x - 2f || r.x > pr.xMax) return false;
            float cy = r.center.y;
            return cy >= pr.y - 2f && cy <= pr.y + StagesTopBandBottom;
        }

        private static bool LooksLikeNativeControl(VisualElement el, Rect r)
        {
            if (el == null || !Finite(r)) return false;
            if (r.width < 4f || r.height < 4f || r.width > 420f || r.height > 64f) return false;
            try
            {
                string typeName = "";
                try { typeName = el.GetType()?.Name ?? ""; } catch { }
                if (typeName.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                try { if (el.TryCast<SIButton>() != null) return true; } catch { }
                string cls = ClassesOf(el).ToLowerInvariant();
                return cls.Contains("sibutton") || cls.Contains("hasiclickable") ||
                       cls.Contains("dropdown-base") || cls.Contains("sidropdown");
            }
            catch { return false; }
        }

        private static bool OverlapsAnyControl(Rect candidate, List<Rect> controls, float margin)
        {
            if (controls == null || controls.Count == 0) return false;
            for (int i = 0; i < controls.Count; i++)
            {
                Rect c = controls[i];
                if (!Finite(c) || c.width <= 0f || c.height <= 0f) continue;
                var expanded = new Rect(c.x - margin, c.y - margin, c.width + margin * 2f, c.height + margin * 2f);
                if (candidate.Overlaps(expanded)) return true;
            }
            return false;
        }

        private static string GatherText(VisualElement root, int maxChars)
        {
            var sb = new System.Text.StringBuilder(64);
            try
            {
                var stack = new Stack<VisualElement>();
                stack.Push(root);
                int guard = 0;
                while (stack.Count > 0 && guard++ < 512 && sb.Length < maxChars)
                {
                    VisualElement el = null;
                    try { el = stack.Pop(); } catch { el = null; }
                    if (el == null) continue;
                    try
                    {
                        var te = el.TryCast<TextElement>();
                        if (te != null && !string.IsNullOrEmpty(te.text))
                        {
                            if (sb.Length > 0) sb.Append(' ');
                            string t = te.text.Trim();
                            int room = maxChars - sb.Length;
                            if (t.Length > room) t = t.Substring(0, Math.Max(0, room));
                            sb.Append(t);
                        }
                    }
                    catch { }
                    try
                    {
                        int n = el.childCount;
                        for (int i = n - 1; i >= 0; i--)
                        {
                            VisualElement c = null;
                            try { c = el.ElementAt(i); } catch { }
                            if (c != null) stack.Push(c);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return sb.ToString();
        }

        private static bool ContainsOverall(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.IndexOf("Overall", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryWorldToOverlayLocal(VisualElement layer, Rect worldRect, out Rect local)
        {
            local = default(Rect);
            try
            {
                if (layer == null || layer.panel == null) return false;
                if (!Finite(worldRect) || worldRect.width <= 0f || worldRect.height <= 0f) return false;
                Vector2 origin = layer.WorldToLocal(new Vector2(worldRect.x, worldRect.y));
                if (!Finite(origin.x) || !Finite(origin.y)) return false;
                local = new Rect(origin.x, origin.y, worldRect.width, worldRect.height);
                return Finite(local) && Math.Abs(local.x) <= 100000f && Math.Abs(local.y) <= 100000f;
            }
            catch { local = default(Rect); return false; }
        }

        private static void ApplyOverlayRect(Button button, Rect local)
        {
            if (button == null || !Finite(local)) return;
            try
            {
                button.style.left = local.x;
                button.style.top = local.y;
                button.style.width = local.width;
                button.style.minWidth = local.width;
                button.style.maxWidth = local.width;
                button.style.height = local.height;
                button.style.minHeight = local.height;
                button.style.maxHeight = local.height;
            }
            catch { }
        }

        private static bool PlausibleRect(Rect r)
        {
            if (!Finite(r) || r.width <= 0f || r.height <= 0f) return false;
            return Math.Abs(r.x) <= 100000f && Math.Abs(r.y) <= 100000f;
        }

        private static string DescribeRect(Rect r)
        {
            if (!Finite(r)) return "invalid";
            return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "x={0:0.#} y={1:0.#} w={2:0.#} h={3:0.#}", r.x, r.y, r.width, r.height);
        }

        private static bool MatchesTarget(string kind, string panelId)
        {
            if (string.IsNullOrEmpty(panelId)) return false;
            if (kind == "squad")
            {
                return panelId.Equals("TeamSquadReport", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("SquadScreen", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("TeamSquadTableCard", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("TeamSquadViewCard", StringComparison.OrdinalIgnoreCase);
            }
            if (kind == "players")
            {
                return panelId.Equals("PlayerSearchReport", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("PlayerSearchResultsReport", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("UnemployedPlayerSearchReport", StringComparison.OrdinalIgnoreCase) ||
                       panelId.Equals("PlayerSearchAttributeCard", StringComparison.OrdinalIgnoreCase);
            }
            return panelId.Equals("CompetitionSite", StringComparison.OrdinalIgnoreCase) ||
                   panelId.Equals("CompetitionStagesCard", StringComparison.OrdinalIgnoreCase) ||
                   panelId.IndexOf("CompetitionSiteTeamStats", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   panelId.IndexOf("CompetitionSitePlayerStats", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   panelId.IndexOf("CompetitionLeague", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   panelId.IndexOf("XGTable", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int PanelPriority(string kind, string panelId)
        {
            if (kind == "squad") return panelId.Equals("TeamSquadReport", StringComparison.OrdinalIgnoreCase) ? 10 : 5;
            if (kind == "players") return panelId.Equals("PlayerSearchReport", StringComparison.OrdinalIgnoreCase) ? 10 : 5;
            if (panelId.Equals("CompetitionSite", StringComparison.OrdinalIgnoreCase) ||
                panelId.Equals("CompetitionStagesCard", StringComparison.OrdinalIgnoreCase)) return 10;
            if (panelId.IndexOf("TeamStats", StringComparison.OrdinalIgnoreCase) >= 0 ||
                panelId.IndexOf("PlayerStats", StringComparison.OrdinalIgnoreCase) >= 0) return 9;
            return 5;
        }

        private static bool IsPanelUsable(Panel panel)
        {
            try
            {
                if (panel.parent == null) return false;
                try { if (panel.IsLoading) return false; } catch { }
                var r = panel.worldBound;
                return Finite(r) && r.width > 20f && r.height > 20f;
            }
            catch { return false; }
        }

        private static string PanelId(Panel panel)
        {
            try
            {
                var pid = panel.PanelID;
                if (pid != null && !string.IsNullOrEmpty(pid.name)) return pid.name;
            }
            catch { }
            try { return panel.InstanceName ?? ""; } catch { return ""; }
        }

        private static VisualElement FindAnchor(Panel panel, out bool append)
        {
            append = false;
            // Keep the proven FM toolbar placement, preferring the existing custom-view button.
            var existing = FindByName(panel, "dd-custom-view-button");
            if (existing != null && IsVisibleElement(existing)) return existing;

            // First Team squad page: use the visible table toolbar row rather than a
            // hidden/clipped column-header dropdown that may exist in the same tree.
            if (PanelId(panel).Equals("SquadScreen", StringComparison.OrdinalIgnoreCase))
            {
                string[] preferredToolbarLabels = { "Add custom view", "Filter", "Tactics", "Hold Team Meeting", "Quick Pick", "Actions" };
                for (int li = 0; li < preferredToolbarLabels.Length; li++)
                {
                    var toolbarEl = FindVisibleTextElement(panel, preferredToolbarLabels[li], 120000);
                    if (toolbarEl != null) return toolbarEl;
                }
            }

            Rect pr = SafeRect(panel);
            float topLimit = Finite(pr.height) && pr.height > 0 ? pr.y + pr.height * 0.42f : float.MaxValue;
            VisualElement best = null;
            int bestScore = 0;
            float bestX = float.MaxValue;
            float bestY = float.MaxValue;
            var stack = new Stack<VisualElement>();
            stack.Push(panel);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 20000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    string name = SafeName(el);
                    if (name.StartsWith("dataderby-export-", StringComparison.Ordinal)) continue;
                    var r = el.worldBound;
                    if (Finite(r) && r.width > 2f && r.height > 2f && r.y <= topLimit && IsVisibleElement(el))
                    {
                        string cls = ClassesOf(el);
                        string typeName = "";
                        try { typeName = el.GetType()?.Name ?? ""; } catch { }
                        bool isButton = typeName.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool hasText = HasText(el, 2);
                        int score = 0;
                        if ((cls.IndexOf("dropdown", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("dropdown", StringComparison.OrdinalIgnoreCase) >= 0) &&
                            r.width >= 130f && r.height <= 56f && hasText)
                            score = 100;
                        else if (cls.IndexOf("toolbar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 name.IndexOf("toolbar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 cls.IndexOf("table-tool", StringComparison.OrdinalIgnoreCase) >= 0)
                            score = 80;
                        else if (isButton && hasText && r.width <= 260f && r.height <= 56f)
                            score = 60;
                        if (score > 0 && (score > bestScore || (score == bestScore && (r.x < bestX - 1f || (Math.Abs(r.x - bestX) <= 1f && r.y < bestY)))))
                        {
                            best = el; bestScore = score; bestX = r.x; bestY = r.y;
                        }
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            if (best != null) return best;

            VisualElement row = null;
            float rowY = float.MaxValue;
            stack.Push(panel);
            guard = 0;
            while (stack.Count > 0 && guard++ < 12000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    var r = el.worldBound;
                    if (Finite(r) && r.width > 200f && r.height > 16f && r.height < 64f && r.y <= topLimit && IsVisibleElement(el))
                    {
                        FlexDirection dir = FlexDirection.Column;
                        try { dir = el.resolvedStyle.flexDirection; } catch { }
                        if (dir == FlexDirection.Row && el.childCount > 0 && r.y < rowY)
                        {
                            row = el; rowY = r.y;
                        }
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            if (row != null) { append = true; return row; }
            return null;
        }

        private static VisualElement FindVisibleTextElement(VisualElement root, string text, int maxNodes)
        {
            if (root == null || string.IsNullOrWhiteSpace(text)) return null;
            Rect pr = SafeRect(root);
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            int guard = 0;
            while (stack.Count > 0 && guard++ < maxNodes)
            {
                VisualElement el = null;
                try { el = stack.Pop(); } catch { el = null; }
                if (el == null) continue;
                try
                {
                    Rect er = SafeRect(el);
                    if (Finite(pr) && Finite(er) && er.width > 0f && er.height > 0f && er.y > pr.y + 230f)
                        continue;
                    if (IsVisibleElement(el))
                    {
                        bool hit = false;
                        string ownText = "";
                        try
                        {
                            var te = el.TryCast<TextElement>();
                            if (te != null) ownText = te.text ?? "";
                        }
                        catch { }
                        if (ownText.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                            hit = true;
                        if (!hit)
                        {
                            string typeName = "";
                            try { typeName = el.GetType()?.Name ?? ""; } catch { }
                            string cls = ClassesOf(el).ToLowerInvariant();
                            bool buttonLike = typeName.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              cls.Contains("sibutton") || cls.Contains("buttons-button") ||
                                              cls.IndexOf("dropdown", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (buttonLike)
                            {
                                string gathered = GatherText(el, 220);
                                if (gathered.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) hit = true;
                            }
                        }
                        if (hit) return el;
                    }
                }
                catch { }
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            return null;
        }

        private static VisualElement FindByName(VisualElement root, string name)
        {
            var stack = new Stack<VisualElement>();
            stack.Push(root);
            int guard = 0;
            while (stack.Count > 0 && guard++ < 12000)
            {
                var el = stack.Pop();
                if (el == null) continue;
                if (SafeName(el) == name) return el;
                try
                {
                    int n = el.childCount;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                        if (c != null) stack.Push(c);
                    }
                }
                catch { }
            }
            return null;
        }

        private static void PlaceAfter(VisualElement anchor, VisualElement button, bool appendToAnchor)
        {
            if (appendToAnchor && anchor != null) { anchor.Add(button); return; }
            VisualElement row = null;
            VisualElement child = anchor;
            for (int depth = 0; depth < 6 && child != null; depth++)
            {
                VisualElement parent = null;
                try { parent = child.parent; } catch { }
                if (parent == null) break;
                FlexDirection direction = FlexDirection.Column;
                try { direction = parent.resolvedStyle.flexDirection; } catch { }
                if (direction == FlexDirection.Row) { row = parent; break; }
                child = parent;
            }
            if (row != null)
            {
                int index = row.IndexOf(child);
                if (index >= 0) row.Insert(index + 1, button);
                else row.Add(button);
                return;
            }
            VisualElement fallback = null;
            try { fallback = anchor != null ? anchor.parent : null; } catch { }
            if (fallback != null)
            {
                int index = fallback.IndexOf(anchor);
                if (index >= 0) fallback.Insert(index + 1, button);
                else fallback.Add(button);
            }
            else
            {
                anchor.Add(button);
            }
        }

        private void PollPointer(ExporterBehaviour owner)
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            Vector2 screen = default;
            try { screen = mouse.position.ReadValue(); } catch { return; }
            bool leftPressed = false;
            try { leftPressed = mouse.leftButton.wasPressedThisFrame; } catch { }

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                if (e.Button == null || e.Button.panel == null) continue;
                if (e.Overlay && !e.Shown)
                {
                    if (e.Hovered) { e.Hovered = false; ApplyHover(e, false); }
                    continue;
                }
                Vector2 pt;
                if (!TryPanelPoint(e.Button, screen, out pt)) continue;
                bool hovered = HitTest(e.Button, pt);
                if (hovered != e.Hovered)
                {
                    e.Hovered = hovered;
                    ApplyHover(e, hovered && !owner.UiBusy);
                }
                if (leftPressed && hovered)
                {
                    leftPressed = false;
                    if (!owner.UiBusy)
                    {
                        PlainLog.Info("buttons", "click triggered kind=" + e.Kind + " panel=" + e.PanelId +
                            " mode=" + (e.Overlay ? "overlay" : "inserted"));
                        owner.TriggerUiCommand(e.Kind);
                        UpdateStateCore(owner, e);
                    }
                    else
                    {
                        PlainLog.Info("buttons", "click ignored (busy) kind=" + e.Kind);
                    }
                }
            }
        }

        private static bool TryPanelPoint(VisualElement el, Vector2 screen, out Vector2 pt)
        {
            pt = default;
            try
            {
                var panel = el.panel;
                if (panel == null) return false;
                var root = panel.visualTree;
                float w = root != null ? root.worldBound.width : 0f;
                if (!Finite(w) || w <= 1f) return false;
                float scale = Screen.width / w;
                if (!Finite(scale) || scale <= 0f) return false;
                pt = new Vector2(screen.x / scale, (Screen.height - screen.y) / scale);
                return Finite(pt.x) && Finite(pt.y);
            }
            catch { return false; }
        }

        private static bool HitTest(VisualElement el, Vector2 pt)
        {
            try
            {
                var r = el.worldBound;
                return Finite(r) && r.width > 0f && r.height > 0f && r.Contains(pt);
            }
            catch { return false; }
        }

        // ------------------------------------------------------------ mod-owned overlay layer

        private bool EnsureOverlayLayer()
        {
            try
            {
                if (_layer != null && _layer.panel != null && _layer.parent != null &&
                    _hostRoot != null && _hostRoot.panel != null) return true;
                VisualElement root = FindPanelManagerContainer();
                if (root == null)
                {
                    if (!_hostWarned) { _hostWarned = true; PlainLog.Warn("overlay", "no valid UIDocument overlay host root found yet"); }
                    return false;
                }
                if (_layer != null)
                {
                    bool hadOverlay = false;
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        var e = _entries[i];
                        if (!e.Overlay) continue;
                        if (e.Shown || e.Button != null) hadOverlay = true;
                        e.Shown = false;
                        e.Hovered = false;
                        try { if (e.Button != null) e.Button.style.display = DisplayStyle.None; } catch { }
                    }
                    if (hadOverlay)
                        LogOverlayVisibility(false, "", "", default(Rect), default(Rect), "overlay layer recreated");
                    try { _toast?.RemoveFromHierarchy(); } catch { }
                    try { _layer.RemoveFromHierarchy(); } catch { }
                    _layer = null;
                    _toast = null;
                }
                _hostRoot = root;
                if (!_rootLogged)
                {
                    _rootLogged = true;
                    PlainLog.Info("overlay", "host root chosen='" + SafeName(root) + "'");
                }
                _layer = new VisualElement { name = "dataderby-export-layer" };
                _layer.pickingMode = PickingMode.Ignore;
                _layer.style.position = Position.Absolute;
                _layer.style.left = 0f;
                _layer.style.top = 0f;
                _layer.style.right = 0f;
                _layer.style.bottom = 0f;
                root.Add(_layer);
                _toast = null;
                return true;
            }
            catch (Exception ex)
            {
                if (!_hostWarned) { _hostWarned = true; PlainLog.Warn("overlay", "ensure layer failed: " + ex.GetType().Name + ": " + ex.Message); }
                return false;
            }
        }

        private static VisualElement FindPanelManagerContainer()
        {
            try
            {
                var docs = Resources.FindObjectsOfTypeAll(Il2CppType.Of<UIDocument>());
                if (docs == null) return null;
                VisualElement exactRoot = null;
                VisualElement focusRoot = null;
                VisualElement fallbackRoot = null;
                int fallbackChildren = -1;
                string fallbackName = "";
                foreach (var obj in docs)
                {
                    UIDocument doc = null;
                    try { doc = obj?.TryCast<UIDocument>(); } catch { }
                    if (doc == null) continue;
                    VisualElement root = null;
                    try { root = doc.rootVisualElement; } catch { }
                    if (root == null || root.panel == null) continue;
                    string name = SafeName(root);
                    if (name == "PanelManager-container")
                    {
                        if (exactRoot == null) exactRoot = root;
                        continue;
                    }

                    int children = 0;
                    try { children = root.childCount; } catch { children = 0; }
                    if (children <= 0) continue;
                    string lower = name.ToLowerInvariant();
                    if (lower.IndexOf("loadingscreen", StringComparison.Ordinal) >= 0 ||
                        lower.IndexOf("watermark", StringComparison.Ordinal) >= 0) continue;

                    if (name.Equals("FocusSubsystem-container", StringComparison.OrdinalIgnoreCase))
                    {
                        if (focusRoot == null) focusRoot = root;
                        continue;
                    }
                    // Deterministic fallback: most children first, then ordinal root name.
                    if (fallbackRoot == null || children > fallbackChildren ||
                        (children == fallbackChildren && string.CompareOrdinal(name ?? "", fallbackName) < 0))
                    {
                        fallbackRoot = root;
                        fallbackChildren = children;
                        fallbackName = name ?? "";
                    }
                }
                if (exactRoot != null) return exactRoot;
                if (focusRoot != null) return focusRoot;
                return fallbackRoot;
            }
            catch { }
            return null;
        }

        private void UpdateToast(ExporterBehaviour owner)
        {
            var now = DateTime.UtcNow;
            try
            {
                if (owner.UiLastResultAt != DateTime.MinValue)
                {
                    string key = owner.UiLastResultAt.Ticks.ToString() + "|" + owner.UiLastResultKind + "|" + owner.UiLastResultOk;
                    if (key != _lastResultKey)
                    {
                        _lastResultKey = key;
                        string kind = owner.UiLastResultKind ?? "";
                        if (kind == "squad" || kind == "players" || kind == "competition")
                        {
                            ShowToast(owner, kind);
                            _toastUntilUtc = now.AddSeconds(6.0);
                            _toastResultAt = owner.UiLastResultAt;
                        }
                    }
                }
                if (_toast == null) return;
                if (now >= _toastUntilUtc)
                {
                    var expired = _toast;
                    _toast = null;
                    try { expired.RemoveFromHierarchy(); } catch { }
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_errors < 2) PlainLog.Warn("toast", "update failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static string ShortenFolderForToast(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return "";
            string p = folderPath.Trim();
            const string docMarker = "\\Documents\\";
            int docIndex = p.IndexOf(docMarker, StringComparison.OrdinalIgnoreCase);
            if (docIndex >= 0) p = "Documents\\" + p.Substring(docIndex + docMarker.Length);
            else if (!p.StartsWith("Documents\\", StringComparison.OrdinalIgnoreCase)) return p;
            const string siPrefix = "Documents\\Sports Interactive\\";
            if (!p.StartsWith(siPrefix, StringComparison.OrdinalIgnoreCase)) return p;
            string rest = p.Substring(siPrefix.Length);
            const string fmPrefix = "Football Manager 27\\";
            if (rest.StartsWith(fmPrefix, StringComparison.OrdinalIgnoreCase))
                return siPrefix + "...\\" + rest.Substring(fmPrefix.Length);
            return p;
        }

        private void ShowToast(ExporterBehaviour owner, string kind)
        {
            if (!EnsureOverlayLayer() || _layer == null) return;
            if (_toast != null)
            {
                try { _toast.RemoveFromHierarchy(); } catch { }
                _toast = null;
            }
            bool ok = owner.UiLastResultOk;
            bool partial = owner.UiLastResultPartial;
            string title = ok
                ? (partial ? "Export complete (partial)" : "Export complete")
                : "Export failed";
            string folderPath = "";
            var exportedNames = new List<string>();
            if (ok)
            {
                var files = owner.UiLastResultFiles ?? new List<string>();
                if (files.Count == 0 && !string.IsNullOrWhiteSpace(owner.UiLastResultFile))
                    files = new List<string> { owner.UiLastResultFile };
                foreach (var f in files)
                {
                    if (string.IsNullOrWhiteSpace(f)) continue;
                    try { exportedNames.Add(Path.GetFileName(f) ?? ""); } catch { exportedNames.Add(f); }
                    if (folderPath.Length == 0)
                    {
                        try { folderPath = Path.GetDirectoryName(f) ?? ""; } catch { }
                    }
                }
            }
            string fileName = string.Join(" + ", exportedNames);
            string displayFolder = ok ? ShortenFolderForToast(folderPath) : "";
            string detail = !ok ? (owner.UiLastMessage ?? "Export failed") : displayFolder;

            // Native FM27 completion card: clear status header, saved folder, then
            // one bulleted row per exported CSV. No dot-separated metadata runs.
            var card = new VisualElement { name = "dataderby-export-toast" };
            card.pickingMode = PickingMode.Ignore;
            card.style.position = Position.Absolute;
            card.style.right = 24f;
            card.style.top = 96f;
            card.style.maxWidth = 560f;
            card.style.backgroundColor = CardBg;
            card.style.paddingLeft = 16f;
            card.style.paddingRight = 16f;
            card.style.paddingTop = 14f;
            card.style.paddingBottom = 14f;
            SetBorder(card, 1f, CardBorder);
            SetRadius(card, 8f);

            var titleLabel = new Label(title);
            titleLabel.pickingMode = PickingMode.Ignore;
            titleLabel.style.fontSize = 16f;
            titleLabel.style.color = TextPrimary;
            titleLabel.style.marginBottom = 10f;
            card.Add(titleLabel);

            if (ok)
            {
                if (!string.IsNullOrEmpty(folderPath))
                {
                    var folderCaption = new Label("Saved to folder");
                    folderCaption.pickingMode = PickingMode.Ignore;
                    folderCaption.style.fontSize = 11f;
                    folderCaption.style.color = TextSoft;
                    folderCaption.style.marginBottom = 2f;
                    card.Add(folderCaption);

                    var folderLabel = new Label(displayFolder);
                    folderLabel.pickingMode = PickingMode.Ignore;
                    folderLabel.style.fontSize = 12f;
                    folderLabel.style.color = TextPrimary;
                    folderLabel.style.whiteSpace = WhiteSpace.Normal;
                    folderLabel.style.marginBottom = 10f;
                    card.Add(folderLabel);
                }
                if (exportedNames.Count > 0)
                {
                    var filesCaption = new Label("Exported files");
                    filesCaption.pickingMode = PickingMode.Ignore;
                    filesCaption.style.fontSize = 11f;
                    filesCaption.style.color = TextSoft;
                    filesCaption.style.marginBottom = 3f;
                    card.Add(filesCaption);

                    foreach (var name in exportedNames)
                    {
                        var fileLabel = new Label("\u2022 " + name);
                        fileLabel.pickingMode = PickingMode.Ignore;
                        fileLabel.style.fontSize = 12f;
                        fileLabel.style.color = TextPrimary;
                        fileLabel.style.whiteSpace = WhiteSpace.Normal;
                        fileLabel.style.marginTop = 1f;
                        fileLabel.style.marginBottom = 1f;
                        card.Add(fileLabel);
                    }
                }
            }
            else
            {
                string msg = owner.UiLastMessage ?? "Export failed";
                int colon = msg.IndexOf(':');
                if (colon >= 0 && colon + 1 < msg.Length) msg = msg.Substring(colon + 1).Trim();
                var messageLabel = new Label(msg);
                messageLabel.pickingMode = PickingMode.Ignore;
                messageLabel.style.fontSize = 12f;
                messageLabel.style.color = TextSoft;
                messageLabel.style.whiteSpace = WhiteSpace.Normal;
                messageLabel.style.marginBottom = 6f;
                card.Add(messageLabel);

                var logLabel = new Label("See export.log for details");
                logLabel.pickingMode = PickingMode.Ignore;
                logLabel.style.fontSize = 11f;
                logLabel.style.color = TextSoft;
                logLabel.style.whiteSpace = WhiteSpace.Normal;
                card.Add(logLabel);
            }

            _layer.Add(card);
            _toast = card;
            PlainLog.Info("toast", "shown kind=" + kind + " title='" + title + "' folder='" + folderPath +
                "' folderDisplay='" + displayFolder + "' file='" + fileName + "' detail='" + detail + "'");
        }

        private void UpdateState(ExporterBehaviour owner)
        {
            bool busy = owner.UiBusy;
            int currentProgress = owner.UiProgress;
            if (busy)
            {
                _progressWasBusy = true;
                _lastBusyProgress = currentProgress;
                _hold100UntilUtc = DateTime.MinValue;
            }
            else
            {
                if (_progressWasBusy)
                {
                    _progressWasBusy = false;
                    int finalProgress = Math.Max(_lastBusyProgress, currentProgress);
                    if (finalProgress >= 100 && owner.UiLastResultOk)
                        _hold100UntilUtc = DateTime.UtcNow.AddMilliseconds(500);
                    else
                        _hold100UntilUtc = DateTime.MinValue;
                }
                if (_hold100UntilUtc != DateTime.MinValue && DateTime.UtcNow >= _hold100UntilUtc)
                    _hold100UntilUtc = DateTime.MinValue;
            }
            bool busyChanged = busy != _lastBusy;
            string currentMsg = owner.UiLastMessage ?? "";
            string currentResultKind = owner.UiLastResultKind ?? "";
            bool currentOk = owner.UiLastResultOk;
            DateTime currentAt = owner.UiLastResultAt;
            bool msgChanged = currentMsg != _lastMessage || currentResultKind != _lastResultKind ||
                              currentOk != _lastResultOk || currentAt != _lastResultAt;
            bool stateChanged = busyChanged || msgChanged;
            if (stateChanged)
            {
                _lastBusy = owner.UiBusy;
                _lastMessage = currentMsg;
                _lastResultKind = currentResultKind;
                _lastResultOk = currentOk;
                _lastResultAt = currentAt;
            }
            // Always refresh so Saved/Export failed returns to the base label after 6s.
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                try { if (stateChanged) e.Button.SetEnabled(!owner.UiBusy); } catch { }
                if (stateChanged) ApplyHover(e, e.Hovered && !owner.UiBusy);
                UpdateStateCore(owner, e);
            }
        }

        private string _lastResultKind = "";
        private bool _lastResultOk;
        private DateTime _lastResultAt = DateTime.MinValue;
        private bool _progressWasBusy;
        private int _lastBusyProgress;
        private DateTime _hold100UntilUtc = DateTime.MinValue;

        private void UpdateStateCore(ExporterBehaviour owner, Entry e)
        {
            if (e == null || e.Button == null) return;
            string text = e.BaseText;
            if (owner.UiBusy)
            {
                int p = owner.UiProgress;
                if (p < 0) p = 0;
                else if (p > 100) p = 100;
                text = "Exporting " + p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
            }
            else if (owner.UiLastResultKind == e.Kind && owner.UiLastResultAt != DateTime.MinValue)
            {
                if (owner.UiLastResultOk && _hold100UntilUtc != DateTime.MinValue && DateTime.UtcNow < _hold100UntilUtc)
                {
                    text = "Exporting 100%";
                }
                else
                {
                    double age = (DateTime.UtcNow - owner.UiLastResultAt).TotalSeconds;
                    if (age >= 0 && age <= 6.0)
                        text = owner.UiLastResultOk ? "Saved" : "Export failed";
                }
            }
            try { if (e.Button.text != text) e.Button.text = text; } catch { }
        }

        private static void ApplyHover(Entry e, bool hovered)
        {
            if (e == null || e.Button == null) return;
            try
            {
                e.Button.style.backgroundColor = hovered ? BgButtonHover : BgButton;
                SetBorder(e.Button, 1f, hovered ? BorderHover : BorderButton);
            }
            catch { }
        }

        // ------------------------------------------------------------ helpers

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool Finite(Rect r) => Finite(r.x) && Finite(r.y) && Finite(r.width) && Finite(r.height);

        private static bool HasText(VisualElement el, int minChars)
        {
            try
            {
                var te = el.TryCast<TextElement>();
                if (te != null && !string.IsNullOrEmpty(te.text))
                {
                    int count = 0;
                    foreach (char c in te.text) if (!char.IsWhiteSpace(c) && ++count >= minChars) return true;
                }
            }
            catch { }
            try
            {
                int n = el.childCount;
                for (int i = 0; i < n; i++)
                {
                    VisualElement c = null; try { c = el.ElementAt(i); } catch { }
                    if (c != null && HasText(c, minChars)) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsVisibleElement(VisualElement el)
        {
            try
            {
                if (el == null || !el.visible) return false;
                VisualElement cur = el;
                for (int depth = 0; depth < 64 && cur != null; depth++)
                {
                    if (!cur.visible) return false;
                    try { if (cur.resolvedStyle.display == DisplayStyle.None) return false; } catch { }
                    try { if (cur.resolvedStyle.visibility == Visibility.Hidden) return false; } catch { }
                    try { if (cur.resolvedStyle.opacity <= 0.001f) return false; } catch { }
                    cur = cur.parent;
                }
                var r = el.worldBound;
                return Finite(r) && r.width > 1f && r.height > 1f;
            }
            catch { return false; }
        }

        private static Rect SafeRect(VisualElement el)
        {
            try
            {
                var r = el.worldBound;
                return Finite(r) ? r : new Rect();
            }
            catch { return new Rect(); }
        }

        private static string SafeName(VisualElement el)
        {
            try { return el.name ?? ""; } catch { return ""; }
        }

        private static string ClassesOf(VisualElement el)
        {
            try
            {
                var list = el.classList;
                if (list == null) return "";
                var sb = new System.Text.StringBuilder(64);
                for (int i = 0; i < list.Count; i++)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(list[i]);
                }
                return sb.ToString();
            }
            catch { return ""; }
        }

        private static string Describe(VisualElement el)
        {
            if (el == null) return "null";
            string cls = ClassesOf(el);
            if (cls.Length > 70) cls = cls.Substring(0, 70);
            return "type=" + (el.GetType()?.Name ?? "") + " name=" + SafeName(el) + " classes='" + cls + "'";
        }

        private static void SetBorder(VisualElement el, float width, Color color)
        {
            el.style.borderTopWidth = width;
            el.style.borderBottomWidth = width;
            el.style.borderLeftWidth = width;
            el.style.borderRightWidth = width;
            el.style.borderTopColor = color;
            el.style.borderBottomColor = color;
            el.style.borderLeftColor = color;
            el.style.borderRightColor = color;
        }

        private static void SetRadius(VisualElement el, float r)
        {
            el.style.borderTopLeftRadius = r;
            el.style.borderTopRightRadius = r;
            el.style.borderBottomLeftRadius = r;
            el.style.borderBottomRightRadius = r;
        }
    }
}
