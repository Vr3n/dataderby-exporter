using System;
using System.Collections.Generic;
using System.Text;
using DataDerby.Exporter.Binding;
using Il2CppInterop.Runtime;
using SI.Bindable;
using UnityEngine;
using UnityEngine.UIElements;
using Panel = SI.Bindable.Panel;

namespace DataDerby.Exporter.Capture
{
    internal sealed class OpenPanelInfo
    {
        public Panel Root;
        public string PanelId;
        public string InstanceName;
    }

    internal sealed class RowRef
    {
        public VisualElement Element;
        public int Index;
        public string ScopePath;
        public string PersonPath;
        public bool ScopeHasBindingAncestor;
        public bool ScopeProbeMatched;
    }

    internal sealed class ListCandidate
    {
        public VisualElement ListElement;
        public string ListType = "";
        public string ListPath = "";
        public string PanelId = "";
        public string PanelInstance = "";
        public int ItemCount = -1;
        public string Error;
        public readonly List<RowRef> Rows = new List<RowRef>();
        public int AssignedTableIndex = -1;
        public string AssignedTableName = "";
    }

    internal static class PanelDiscovery
    {
        public static List<OpenPanelInfo> GetOpenPanels()
        {
            var result = new List<OpenPanelInfo>();
            try
            {
                var mgr = PanelManager.Instance;
                if (mgr == null) return result;
                var panels = new Il2CppSystem.Collections.Generic.List<Panel>();
                mgr.GetAllOpenPanels(panels);
                for (var i = 0; i < panels.Count; i++)
                {
                    Panel p = null;
                    try { p = panels[i]; } catch { }
                    if (p == null) continue;
                    result.Add(new OpenPanelInfo
                    {
                        Root = p,
                        PanelId = PanelIdOf(p),
                        InstanceName = SafeInstanceName(p)
                    });
                }
            }
            catch (Exception ex)
            {
                PlainLog.Warn("panels", "GetAllOpenPanels failed: " + ex.Message);
            }
            return result;
        }

        public static string PanelIdOf(Panel panel)
        {
            try
            {
                var pid = panel.PanelID;
                if (pid != null && !string.IsNullOrEmpty(pid.name)) return pid.name;
            }
            catch { }
            return SafeInstanceName(panel);
        }

        private static string SafeInstanceName(Panel panel)
        {
            try { return panel.InstanceName ?? ""; } catch { return ""; }
        }

        public static bool MatchesPanel(OpenPanelInfo p, string[] tokens)
        {
            if (p == null || tokens == null) return false;
            string id = p.PanelId ?? "";
            string inst = p.InstanceName ?? "";
            foreach (var token in tokens)
            {
                if (string.IsNullOrEmpty(token)) continue;
                if (id.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (inst.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        public static List<OpenPanelInfo> FindPanels(string[] tokens)
        {
            var matched = new List<OpenPanelInfo>();
            foreach (var p in GetOpenPanels())
                if (MatchesPanel(p, tokens)) matched.Add(p);
            return matched;
        }

        public static List<ListCandidate> DiscoverLists(BindingSubsystem bindings, IReadOnlyNode root,
            IEnumerable<OpenPanelInfo> panels, IList<string> probeFieldPaths, List<string> errors = null, int maxElementsPerPanel = 80000)
        {
            var result = new List<ListCandidate>();
            if (bindings == null || root == null || panels == null) return result;
            var probeRel = new List<string>(8);
            if (probeFieldPaths != null)
            {
                foreach (var p in probeFieldPaths)
                {
                    if (probeRel.Count >= 6) break;
                    if (!string.IsNullOrEmpty(p)) probeRel.Add(RowCapture.StripBindingPrefix(p));
                }
            }

            foreach (var panel in panels)
            {
                if (panel?.Root == null) continue;
                try
                {
                    WalkForLists(bindings, root, panel, probeRel, result, errors, maxElementsPerPanel);
                }
                catch (Exception ex)
                {
                    errors?.Add("panel " + panel.PanelId + " walk failed: " + ex.GetType().Name + ": " + ex.Message);
                    PlainLog.Warn("panels", "panel walk failed: " + panel.PanelId + " " + ex.Message);
                }
            }
            return result;
        }

        private static void WalkForLists(BindingSubsystem bindings, IReadOnlyNode root, OpenPanelInfo panel,
            List<string> probeRel, List<ListCandidate> result, List<string> errors, int maxElements)
        {
            var stack = new Stack<VisualElement>();
            stack.Push(panel.Root);
            int visited = 0;
            while (stack.Count > 0 && visited++ < maxElements)
            {
                var el = stack.Pop();
                if (el == null) continue;
                try
                {
                    var list = el.TryCast<StreamedListView>();
                    if (list != null)
                    {
                        var candidate = BuildListCandidate(bindings, root, panel, list, probeRel, errors);
                        if (candidate != null) result.Add(candidate);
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

        private static ListCandidate BuildListCandidate(BindingSubsystem bindings, IReadOnlyNode root, OpenPanelInfo panel,
            StreamedListView list, List<string> probeRel, List<string> errors)
        {
            var c = new ListCandidate
            {
                ListElement = list,
                PanelId = panel.PanelId,
                PanelInstance = panel.InstanceName
            };
            try { c.ListType = list.GetType()?.Name ?? "StreamedListView"; } catch { c.ListType = "StreamedListView"; }
            try
            {
                var key = list.Key;
                var node = bindings.GetNode(ref key);
                if (node != null) c.ListPath = BindingQuery.BuildPath(node, root) ?? "";
                if (string.IsNullOrEmpty(c.ListPath) && node != null)
                {
                    try { c.ListPath = node.Name ?? ""; } catch { }
                }
            }
            catch { }
            try { c.ItemCount = list.ItemCount; } catch { c.ItemCount = -1; }

            var entries = new List<(int idx, VisualElement el)>();
            try
            {
                var dict = list.m_boundElements;
                if (dict != null)
                {
                    foreach (var kv in dict)
                    {
                        try
                        {
                            var el = kv.Key;
                            if (el != null) entries.Add((kv.Value, el));
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                c.Error = "m_boundElements: " + ex.GetType().Name + ": " + ex.Message;
                errors?.Add("list " + c.ListPath + " " + c.Error);
            }
            entries.Sort((a, b) => a.idx.CompareTo(b.idx));
            foreach (var entry in entries)
            {
                var row = new RowRef { Element = entry.el, Index = entry.idx };
                try
                {
                    // Preferred: deterministic binding-tree resolution list.Items.<index> -> row context -> PersonReference.
                    if (!string.IsNullOrEmpty(c.ListPath) &&
                        BindingQuery.TryResolveListRowScope(bindings, root, c.ListPath, entry.idx, out var treeScope, out var treePerson))
                    {
                        row.ScopePath = treeScope;
                        row.PersonPath = treePerson;
                        row.ScopeHasBindingAncestor = true;
                        row.ScopeProbeMatched = true;
                    }
                    else
                    {
                        RowCapture.FindRowScope(bindings, root, entry.el, probeRel, out var scopePath, out var isBindingAncestor, out var matched);
                        row.ScopePath = scopePath;
                        row.ScopeHasBindingAncestor = isBindingAncestor;
                        row.ScopeProbeMatched = matched;
                    }
                }
                catch (Exception ex)
                {
                    if (c.Error == null) c.Error = "row scope: " + ex.GetType().Name + ": " + ex.Message;
                }
                c.Rows.Add(row);
            }
            return c;
        }

        public static List<string> CollectPanelTexts(VisualElement root, int maxElements = 5000, int maxDepth = 32)
        {
            var texts = new List<string>();
            if (root == null) return texts;
            try
            {
                var stack = new Stack<(VisualElement el, int depth)>();
                stack.Push((root, 0));
                int guard = 0;
                while (stack.Count > 0 && guard++ < maxElements)
                {
                    var (el, depth) = stack.Pop();
                    if (el == null) continue;
                    try
                    {
                        var te = el.TryCast<TextElement>();
                        if (te != null)
                        {
                            string t = te.text;
                            if (!string.IsNullOrWhiteSpace(t)) texts.Add(t.Trim());
                        }
                    }
                    catch { }
                    if (depth >= maxDepth) continue;
                    try
                    {
                        int count = el.childCount;
                        for (int i = count - 1; i >= 0; i--)
                        {
                            VisualElement child = null;
                            try { child = el.ElementAt(i); } catch { }
                            if (child != null) stack.Push((child, depth + 1));
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return texts;
        }

        public static string DiagnosticSummary(List<ListCandidate> lists)
        {
            if (lists == null) return "[]";
            var sb = new StringBuilder();
            sb.Append('[');
            for (int i = 0; i < lists.Count && i < 20; i++)
            {
                if (i > 0) sb.Append(',');
                var l = lists[i];
                sb.Append("{panel=").Append(l.PanelId)
                  .Append(",type=").Append(l.ListType)
                  .Append(",path=").Append(l.ListPath)
                  .Append(",itemCount=").Append(l.ItemCount)
                  .Append(",rows=").Append(l.Rows.Count).Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        public static Dictionary<string, object> ListToDiagnostic(ListCandidate l)
        {
            var d = new Dictionary<string, object>
            {
                ["panelId"] = l.PanelId ?? "",
                ["panelInstance"] = l.PanelInstance ?? "",
                ["listType"] = l.ListType ?? "",
                ["listPath"] = l.ListPath ?? "",
                ["itemCount"] = l.ItemCount,
                ["materializedRows"] = l.Rows.Count,
                ["scopeResolvedRows"] = CountScopeResolved(l),
                ["assignedTable"] = l.AssignedTableName ?? "",
                ["assignedTableIndex"] = l.AssignedTableIndex
            };
            if (!string.IsNullOrEmpty(l.Error)) d["error"] = l.Error;
            return d;
        }

        private static int CountScopeResolved(ListCandidate l)
        {
            int n = 0;
            foreach (var r in l.Rows) if (!string.IsNullOrEmpty(r.ScopePath)) n++;
            return n;
        }
    }
}
