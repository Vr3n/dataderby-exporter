using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using DataDerby.Exporter.Binding;
using DataDerby.Exporter.Core;
using SI.Bindable;
using UnityEngine;
using UnityEngine.UIElements;

namespace DataDerby.Exporter.Capture
{
    internal static class RowCapture
    {
        public static string StripBindingPrefix(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Trim();
            if (p.Equals("binding", StringComparison.OrdinalIgnoreCase)) return "";
            if (p.Length > 8 && p.StartsWith("binding.", StringComparison.OrdinalIgnoreCase)) return p.Substring(8);
            return p;
        }

        public static string LastSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int i = path.LastIndexOf('.');
            return i >= 0 ? path.Substring(i + 1) : path;
        }

        private static string FirstSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int i = path.IndexOf('.');
            return i >= 0 ? path.Substring(0, i) : path;
        }

        private static string RestAfterFirstSegment(string path)
        {
            int i = path.IndexOf('.');
            return i >= 0 && i + 1 < path.Length ? path.Substring(i + 1) : "";
        }

        private static List<string> RelativeCandidates(string scopePath, string strippedRelative)
        {
            var list = new List<string>(3);
            if (string.IsNullOrEmpty(strippedRelative)) return list;
            string last = LastSegment(scopePath);
            if (last.Equals("binding", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(strippedRelative);
            }
            else if (FirstSegment(strippedRelative).Equals(last, StringComparison.OrdinalIgnoreCase))
            {
                string rest = RestAfterFirstSegment(strippedRelative);
                if (!string.IsNullOrEmpty(rest)) list.Add(rest);
                list.Add(strippedRelative);
            }
            else
            {
                list.Add(strippedRelative);
                list.Add("binding." + strippedRelative);
            }
            return list;
        }

        // ------------------------------------------------------------ per-job resolution plan + per-row read cache

        private static readonly HashSet<string> FastStaticKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "uid", "player_id", "unique_id", "player_uid", "name", "age", "nation", "country",
            "club", "team", "division", "competition", "position", "preferred_foot",
            "left_foot", "right_foot", "height", "height_cm", "shirt_number", "home_grown_status"
        };

        internal readonly struct PathSpec
        {
            public readonly string Path;
            public readonly string[] Segments;

            public PathSpec(string path)
            {
                Path = path ?? "";
                Segments = BindingQuery.ParsePathSegments(Path);
            }
        }

        /// <summary>
        /// Precomputed per-field resolution plan: paths, candidate order, special fallbacks
        /// and scratch spec are worked out once per job instead of being rebuilt per row.
        /// </summary>
        internal sealed class RowFieldPlan
        {
            public FieldDescriptor Field;
            public string Key;
            public string RawPath;
            public string Rel;
            public string Property;
            public PathSpec[] PersonCandidates;
            public PathSpec[] ScopeCandidatesBinding;
            public PathSpec[] ScopeCandidatesMatchingLast;
            public PathSpec[] ScopeCandidatesDefault;
            public BindingFieldSpec ScratchSpec;
            public bool CanScratch;
            public bool IsSpecialRating;
            public bool IsSpecialAverageRating;
            public bool IsSpecialAppearances;
            public bool IsSpecialWage;
            public bool IsSpecialTransfer;
            public bool IsSpecial => IsSpecialRating || IsSpecialAverageRating || IsSpecialAppearances || IsSpecialWage || IsSpecialTransfer;
            public bool DynamicSensitive;
        }

        private static void AddUnique(List<string> list, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (!list.Contains(value)) list.Add(value);
        }

        private static PathSpec[] ToSpecs(List<string> paths)
        {
            if (paths == null || paths.Count == 0) return Array.Empty<PathSpec>();
            var result = new PathSpec[paths.Count];
            for (int i = 0; i < paths.Count; i++) result[i] = new PathSpec(paths[i]);
            return result;
        }

        private static PathSpec[] BuildScopeCandidates(string rel, string property, string raw, int shape)
        {
            // shape 0: scope path ends in "binding"; 1: scope last segment matches first rel segment; 2: default.
            var candidates = new List<string>(6);
            if (!string.IsNullOrEmpty(rel))
            {
                if (shape == 0)
                {
                    AddUnique(candidates, rel);
                }
                else if (shape == 1)
                {
                    string rest = RestAfterFirstSegment(rel);
                    if (!string.IsNullOrEmpty(rest)) AddUnique(candidates, rest);
                    AddUnique(candidates, rel);
                }
                else
                {
                    AddUnique(candidates, rel);
                    AddUnique(candidates, "binding." + rel);
                }
            }
            if (!string.IsNullOrEmpty(property))
            {
                AddUnique(candidates, property);
                AddUnique(candidates, "Player." + property);
                AddUnique(candidates, "binding.Player." + property);
            }
            if (!string.IsNullOrEmpty(raw) && !raw.Equals(rel, StringComparison.OrdinalIgnoreCase) &&
                !candidates.Contains(raw) && shape != 0)
            {
                AddUnique(candidates, raw);
            }
            return ToSpecs(candidates);
        }

        public static RowFieldPlan BuildPlan(FieldDescriptor field)
        {
            if (field == null) return null;
            string raw = field.Path ?? "";
            string rel = StripBindingPrefix(raw);
            string property = PropertyPath(field);
            var personPaths = new List<string>(4);
            if (!string.IsNullOrEmpty(property))
            {
                // PositionCombinedSortOrder is a numeric sort code; the display value is a string like "GK" or "D/WB (R)".
                if (property.Equals("PositionCombinedSortOrder", StringComparison.OrdinalIgnoreCase))
                    AddUnique(personPaths, "PositionCombinedString");
                AddUnique(personPaths, property);
                if (property.EndsWith("SortOrder", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = property.Substring(0, property.Length - "SortOrder".Length);
                    if (stem.Length > 0) AddUnique(personPaths, stem);
                }
            }
            var plan = new RowFieldPlan
            {
                Field = field,
                Key = field.Key ?? "",
                RawPath = raw,
                Rel = rel,
                Property = property,
                PersonCandidates = ToSpecs(personPaths),
                ScopeCandidatesBinding = BuildScopeCandidates(rel, property, raw, 0),
                ScopeCandidatesMatchingLast = BuildScopeCandidates(rel, property, raw, 1),
                ScopeCandidatesDefault = BuildScopeCandidates(rel, property, raw, 2),
                CanScratch = !string.IsNullOrEmpty(property),
                IsSpecialRating = string.Equals(field.Key, "last_match_rating", StringComparison.OrdinalIgnoreCase),
                IsSpecialAverageRating = string.Equals(field.Key, "average_rating", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(field.Key, "avg_rating", StringComparison.OrdinalIgnoreCase),
                IsSpecialAppearances = string.Equals(field.Key, "appearances", StringComparison.OrdinalIgnoreCase),
                IsSpecialWage = string.Equals(field.Key, "wage", StringComparison.OrdinalIgnoreCase),
                IsSpecialTransfer = string.Equals(field.Key, "transfer_value", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(field.Key, "transfervalue", StringComparison.OrdinalIgnoreCase)
            };
            if (plan.CanScratch)
                plan.ScratchSpec = new BindingFieldSpec { Key = plan.Key, Path = "t." + property };
            // Identity fields settle immediately; every numeric/stat/contract field stays on the
            // conservative slow settle path because DynamicReference values can arrive late.
            plan.DynamicSensitive = !FastStaticKeys.Contains(plan.Key);
            return plan;
        }

        /// <summary>
        /// Per-row cache: indexes a node's children once (preserving first exact /
        /// first case-insensitive semantics of BindingQuery.FindChild) and lazily
        /// snapshots the row scope subtree for special-field fallbacks so multiple
        /// special fields share one traversal. Main thread only.
        /// </summary>
        internal sealed class RowReadCache
        {
            private sealed class ChildIndex
            {
                public bool Built;
                public Dictionary<string, IReadOnlyNode> Exact;
                public Dictionary<string, IReadOnlyNode> CaseInsensitive;
            }

            private readonly Dictionary<IntPtr, ChildIndex> _childIndexes = new Dictionary<IntPtr, ChildIndex>();
            private readonly int _snapshotMaxNodes;
            private readonly int _snapshotMaxDepth;
            private IntPtr _snapshotNodeKey;
            private ScopeSnapshot _scopeSnapshot;
            private IntPtr _rowRootNodeKey;
            private ScopeSnapshot _rowRootSnapshot;

            public RowReadCache(int snapshotMaxNodes = 1800, int snapshotMaxDepth = 10)
            {
                _snapshotMaxNodes = snapshotMaxNodes > 0 ? snapshotMaxNodes : 1800;
                _snapshotMaxDepth = snapshotMaxDepth > 0 ? snapshotMaxDepth : 10;
            }

            public IReadOnlyNode FindChild(IReadOnlyNode parent, string name)
            {
                if (parent == null || string.IsNullOrEmpty(name)) return null;
                IntPtr key;
                try { key = parent.Pointer; } catch { return BindingQuery.FindChild(parent, name); }
                if (key == IntPtr.Zero) return BindingQuery.FindChild(parent, name);
                if (!_childIndexes.TryGetValue(key, out var index))
                {
                    index = new ChildIndex();
                    _childIndexes[key] = index;
                }
                if (!index.Built) BuildChildIndex(parent, index);
                if (index.Exact.TryGetValue(name, out var exact)) return exact;
                index.CaseInsensitive.TryGetValue(name, out var ci);
                return ci;
            }

            private static void BuildChildIndex(IReadOnlyNode parent, ChildIndex index)
            {
                var exact = new Dictionary<string, IReadOnlyNode>(StringComparer.Ordinal);
                var ci = new Dictionary<string, IReadOnlyNode>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var child = parent.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 4096)
                    {
                        string name = null;
                        try { name = child.Name; } catch { name = null; }
                        if (name != null)
                        {
                            if (!exact.ContainsKey(name)) exact[name] = child;
                            if (!ci.ContainsKey(name)) ci[name] = child;
                        }
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
                index.Exact = exact;
                index.CaseInsensitive = ci;
                index.Built = true;
            }

            public ScopeSnapshot GetScopeSnapshot(IReadOnlyNode scopeNode)
            {
                if (scopeNode == null) return null;
                IntPtr key = IntPtr.Zero;
                try { key = scopeNode.Pointer; } catch { }
                if (key != IntPtr.Zero && _scopeSnapshot != null && key == _snapshotNodeKey) return _scopeSnapshot;
                var snapshot = BuildScopeSnapshot(scopeNode, _snapshotMaxNodes, _snapshotMaxDepth);
                if (key != IntPtr.Zero)
                {
                    _snapshotNodeKey = key;
                    _scopeSnapshot = snapshot;
                }
                return snapshot;
            }

            internal ScopeSnapshot GetRowRootSnapshot(IReadOnlyNode rowRoot, int maxNodes, int maxDepth)
            {
                if (rowRoot == null) return null;
                IntPtr key = IntPtr.Zero;
                try { key = rowRoot.Pointer; } catch { }
                if (key != IntPtr.Zero && _rowRootSnapshot != null && key == _rowRootNodeKey) return _rowRootSnapshot;
                var snapshot = BuildScopeSnapshot(rowRoot, maxNodes, maxDepth);
                if (key != IntPtr.Zero)
                {
                    _rowRootNodeKey = key;
                    _rowRootSnapshot = snapshot;
                }
                return snapshot;
            }
        }

        internal sealed class ScopeSnapshot
        {
            internal sealed class Entry
            {
                public IReadOnlyNode Node;
                public string Name;
                public int Depth;
                public Entry[] Children;
            }

            public Entry Root;
        }

        private static ScopeSnapshot BuildScopeSnapshot(IReadOnlyNode scopeNode, int maxNodes, int maxDepth)
        {
            if (scopeNode == null) return null;
            if (maxNodes < 1) maxNodes = 1;
            if (maxDepth < 0) maxDepth = 0;
            var root = new ScopeSnapshot.Entry { Node = scopeNode, Name = SafeNodeName(scopeNode), Depth = 0 };
            var queue = new Queue<ScopeSnapshot.Entry>();
            queue.Enqueue(root);
            int visited = 0;
            while (queue.Count > 0 && visited < maxNodes)
            {
                var entry = queue.Dequeue();
                visited++;
                if (entry.Depth >= maxDepth || visited >= maxNodes) continue;
                List<ScopeSnapshot.Entry> children = null;
                try
                {
                    var child = entry.Node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 256)
                    {
                        var ce = new ScopeSnapshot.Entry
                        {
                            Node = child,
                            Name = SafeNodeName(child),
                            Depth = entry.Depth + 1
                        };
                        if (children == null) children = new List<ScopeSnapshot.Entry>(8);
                        children.Add(ce);
                        queue.Enqueue(ce);
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
                if (children != null) entry.Children = children.ToArray();
            }
            return new ScopeSnapshot { Root = root };
        }

        private static IReadOnlyNode ResolveSegments(IReadOnlyNode start, string[] segments, RowReadCache cache)
        {
            if (start == null || segments == null || segments.Length == 0) return null;
            var node = start;
            for (int i = 0; i < segments.Length; i++)
            {
                node = cache != null ? cache.FindChild(node, segments[i]) : BindingQuery.FindChild(node, segments[i]);
                if (node == null) return null;
            }
            return node;
        }

        private static PathSpec[] SelectScopeCandidates(RowFieldPlan plan, string scopePath)
        {
            string last = LastSegment(scopePath ?? "");
            if (last.Equals("binding", StringComparison.OrdinalIgnoreCase)) return plan.ScopeCandidatesBinding;
            if (!string.IsNullOrEmpty(plan.Rel) &&
                FirstSegment(plan.Rel).Equals(last, StringComparison.OrdinalIgnoreCase))
                return plan.ScopeCandidatesMatchingLast;
            return plan.ScopeCandidatesDefault;
        }

        private static IReadOnlyNode ResolveRelativeNode(IReadOnlyNode root, IReadOnlyNode scopeNode, string scopePath, string strippedRelative)
        {
            if (scopeNode == null) return null;
            foreach (var candidate in RelativeCandidates(scopePath, strippedRelative))
            {
                var node = BindingQuery.ReadRelativeNode(scopeNode, candidate);
                if (node != null) return node;
            }
            return null;
        }

        /// <summary>
        /// BFS the row's materialized element subtree for a bound node, climb to
        /// its nearest ancestor named "binding" (or use the bound node itself),
        /// and pick the first scope whose relative field paths exist.
        /// </summary>
        public static void FindRowScope(BindingSubsystem bindings, IReadOnlyNode root, VisualElement rowElement,
            IList<string> probeRel, out string scopePath, out bool bindingAncestor, out bool matched)
        {
            scopePath = null;
            bindingAncestor = false;
            matched = false;
            if (bindings == null || root == null || rowElement == null) return;

            string fallbackPath = null;
            bool fallbackIsBinding = false;
            var queue = new Queue<(VisualElement el, int depth)>();
            queue.Enqueue((rowElement, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 60)
            {
                var (el, depth) = queue.Dequeue();
                if (el == null) continue;
                try
                {
                    var key = BindingUtils.GetViewKey(el);
                    IReadOnlyNode node = null;
                    try { node = bindings.GetNode(ref key); } catch { }
                    if (node != null)
                    {
                        // Walk up to a binding ancestor, keeping the first bound node as fallback.
                        IReadOnlyNode current = node;
                        IReadOnlyNode bindingNode = null;
                        int guard = 0;
                        while (current != null && guard++ < 14)
                        {
                            string name = null;
                            try { name = current.Name; } catch { }
                            if (string.Equals(name, "binding", StringComparison.OrdinalIgnoreCase))
                            {
                                bindingNode = current;
                                break;
                            }
                            IReadOnlyNode parent = null;
                            try { parent = current.Parent; } catch { }
                            if (parent == null) break;
                            current = parent;
                        }

                        if (bindingNode != null)
                        {
                            string bp = BindingQuery.BuildPath(bindingNode, root);
                            if (!string.IsNullOrEmpty(bp))
                            {
                                bool resolves = ResolvesAny(root, bindingNode, bp, probeRel);
                                if (resolves)
                                {
                                    scopePath = bp;
                                    bindingAncestor = true;
                                    matched = true;
                                    return;
                                }
                                if (fallbackPath == null)
                                {
                                    fallbackPath = bp;
                                    fallbackIsBinding = true;
                                }
                            }
                        }
                        else
                        {
                            string np = BindingQuery.BuildPath(node, root);
                            if (!string.IsNullOrEmpty(np))
                            {
                                bool resolves = ResolvesAny(root, node, np, probeRel);
                                if (resolves)
                                {
                                    scopePath = np;
                                    bindingAncestor = false;
                                    matched = true;
                                    return;
                                }
                                if (fallbackPath == null)
                                {
                                    fallbackPath = np;
                                    fallbackIsBinding = false;
                                }
                            }
                        }
                    }
                }
                catch { }

                if (depth >= 5) continue;
                try
                {
                    int count = el.childCount;
                    for (int i = 0; i < count; i++)
                    {
                        VisualElement child = null;
                        try { child = el.ElementAt(i); } catch { }
                        if (child != null) queue.Enqueue((child, depth + 1));
                    }
                }
                catch { }
            }

            if (fallbackPath != null)
            {
                scopePath = fallbackPath;
                bindingAncestor = fallbackIsBinding;
            }
        }

        private static bool ResolvesAny(IReadOnlyNode root, IReadOnlyNode scopeNode, string scopePath, IList<string> probeRel)
        {
            if (probeRel == null || probeRel.Count == 0)
            {
                return !string.IsNullOrEmpty(scopePath);
            }
            foreach (var rel in probeRel)
            {
                if (string.IsNullOrEmpty(rel)) continue;
                if (ResolveRelativeNode(root, scopeNode, scopePath, rel) != null) return true;
            }
            return false;
        }

        /// <summary>Property path on a row's PersonReference: strip `binding.` and the optional `Player.` prefix.</summary>
        public static string PropertyPath(FieldDescriptor field)
        {
            string rel = StripBindingPrefix(field?.Path ?? "");
            if (rel.StartsWith("Player.", StringComparison.OrdinalIgnoreCase)) rel = rel.Substring(7);
            if (rel.Equals("PositionCombinedSortOrder", StringComparison.OrdinalIgnoreCase))
                return "PositionCombinedString";
            return rel;
        }

        private static readonly string[] RatingLeafNames = { "LastMatchRating", "lastmatchrating" };

        /// <summary>
        /// Resolves the materialized rating cell leaf from the row item root
        /// (Items.&lt;index&gt;..._remap0.AverageRating). This is the actual value FM
        /// renders in the Average Rating column; the lazy PersonReference property can
        /// differ by a rounding step. Falls back cleanly when the row has no such leaf.
        /// </summary>
        public static object ResolveAverageRatingFromRowRoot(IReadOnlyNode rowRoot, RowReadCache cache)
        {
            if (rowRoot == null) return null;
            ScopeSnapshot snapshot = cache != null
                ? cache.GetRowRootSnapshot(rowRoot, 2400, 12)
                : BuildScopeSnapshot(rowRoot, 2400, 12);
            return FindAverageRatingValue(snapshot, 12, 2400);
        }

        private static object FindAverageRatingValue(ScopeSnapshot snapshot, int maxDepth, int maxNodes)
        {
            if (snapshot?.Root == null) return null;
            var queue = new Queue<(ScopeSnapshot.Entry entry, int depth)>();
            queue.Enqueue((snapshot.Root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (entry, depth) = queue.Dequeue();
                if (entry?.Node == null) continue;
                string name = entry.Name ?? "";
                bool match = name.Equals("AverageRating", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("OverallAverageRating", StringComparison.OrdinalIgnoreCase);
                if (match)
                {
                    object raw = null;
                    try { raw = BindingQuery.ReadNodeValue(entry.Node); } catch { }
                    if (raw != null && !IsLeafJunkValue(raw) && TryParseDisplayNumber(raw, out object numeric))
                    {
                        double rating = Convert.ToDouble(numeric, CultureInfo.InvariantCulture);
                        if (rating > 0.0 && rating <= 10.0)
                            return NormalizeRatingDisplay(rating);
                    }
                }
                if (depth >= maxDepth) continue;
                var children = entry.Children;
                if (children == null) continue;
                int guard = 0;
                for (int i = 0; i < children.Length && guard++ < 256; i++)
                    queue.Enqueue((children[i], depth + 1));
            }
            return null;
        }

        /// <summary>
        /// FM stores match ratings as single-precision floats and displays the truncated
        /// 2-decimal value (e.g. 6.6f = 6.5999999 -> 6.59). Match that display rule so
        /// exported ratings agree with the on-screen rating column.
        /// </summary>
        internal static double NormalizeRatingDisplay(double rating)
        {
            double f32 = (double)(float)rating;
            double truncated = Math.Floor(f32 * 100.0) / 100.0;
            return Math.Round(truncated, 2, MidpointRounding.AwayFromZero);
        }
        private static readonly string[] AppearanceNames = { "OverallAppearances", "Appearances" };
        private static readonly string[] WageNames = { "Wage", "WeeklyWage", "WageValue", "ContractWage" };
        private static readonly string[] TransferNames = { "TransferValueRange", "TransferValue", "TransferValueRangeString", "TransferValueString" };
        private static readonly string[] TransferNumericPriority = { "PropertyValue", "EstimatedValue", "ActualValue", "NumericValue", "Amount", "Value" };
        private static readonly string[] TransferDisplayPriority = { "DisplayValue", "TransferValueRangeString", "TransferValueString", "DisplayString", "EstimatedValueString", "ActualValueString", "ValueString", "primarytext", "Text" };

        /// <summary>Resolves one preset field relative to the row scope node (legacy overload).</summary>
        public static object ResolveField(IReadOnlyNode scopeNode, string scopePath, FieldDescriptor field)
            => ResolveField(scopeNode, scopePath, null, field);

        /// <summary>Resolves one preset field from the row's materialized PersonReference and/or scope node.</summary>
        public static object ResolveField(IReadOnlyNode scopeNode, string scopePath, IReadOnlyNode personNode, FieldDescriptor field)
        {
            if ((scopeNode == null && personNode == null) || field == null) return null;
            return ResolveFieldPlanned(scopeNode, scopePath, personNode, BuildPlan(field), new RowReadCache());
        }

        /// <summary>
        /// Resolves one field using its per-job plan and per-row cache. Candidate order,
        /// dynamic-reference scratch fallback and special wage/transfer/rating/appearance
        /// extraction semantics are identical to the original per-row resolver.
        /// </summary>
        public static object ResolveFieldPlanned(IReadOnlyNode scopeNode, string scopePath, IReadOnlyNode personNode,
            RowFieldPlan plan, RowReadCache cache)
        {
            if (plan == null || (scopeNode == null && personNode == null)) return null;
            if (personNode != null)
            {
                var personCandidates = plan.PersonCandidates;
                for (int i = 0; i < personCandidates.Length; i++)
                {
                    try
                    {
                        var node = ResolveSegments(personNode, personCandidates[i].Segments, cache);
                        object v = BindingQuery.ReadNodeValue(node);
                        if (v != null) return v;
                    }
                    catch { }
                }
            }

            if (scopeNode == null) return null;
            var candidates = SelectScopeCandidates(plan, scopePath);
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    var node = ResolveSegments(scopeNode, candidates[i].Segments, cache);
                    object v = BindingQuery.ReadNodeValue(node);
                    if (v != null) return v;
                }
                catch { }
            }

            if (!plan.IsSpecial) return null;
            ScopeSnapshot snapshot = cache != null ? cache.GetScopeSnapshot(scopeNode) : BuildScopeSnapshot(scopeNode, 1800, 10);

            // Computed match-rating cells expose the value under the cell binding,
            // not through the Person alias used by other fields. The row scope
            // materializes the rating as a single-precision leaf (6.4f), so round
            // it to the two-decimal rating shown by the game.
            if (plan.IsSpecialRating)
            {
                var leaf = FindLeafByName(snapshot, RatingLeafNames, 8, 900, cache);
                if (leaf != null)
                {
                    if (leaf is float f) return Math.Round((double)f, 2, MidpointRounding.AwayFromZero);
                    if (leaf is double d) return Math.Round(d, 2, MidpointRounding.AwayFromZero);
                    return leaf;
                }
            }
            // Average rating can be materialized as a cell leaf (e.g. _remap0.AverageRating
            // = 6.59f) even when the generic binding/averagerating path is a lazy wrapper.
            // Prefer the explicit OverallAverageRating leaf, then fall back to AverageRating.
            if (plan.IsSpecialAverageRating)
            {
                object avg = FindAverageRatingValue(snapshot, 8, 1200);
                if (avg != null) return avg;
            }
            // Selected-view appearances: PersonReference exposes OverallAppearances as a
            // DynamicReference (numeric PropertyValue). SortValue is a fixed-point sort key.
            if (plan.IsSpecialAppearances)
            {
                var appNode = FindNamedNode(snapshot, AppearanceNames, 8, 1200);
                var appValue = ReadPreferredNumeric(appNode);
                if (appValue != null) return appValue;
            }
            // Wages live on the cell's _remap0 ContextTeamContract reference, not on the
            // row PersonReference. Scan the materialized row scope for that contract/wage
            // and read a numeric PropertyValue (or parse the formatted DisplayValue).
            if (plan.IsSpecialWage)
            {
                var wageValue = FindWageNumeric(scopeNode, snapshot);
                if (wageValue != null) return wageValue;
            }
            // Transfer value can be exposed either via a PersonReference TransferValueRange
            // DynamicReference or only on the materialized cell binding. Prefer a numeric
            // PropertyValue/EstimatedValue/ActualValue; otherwise keep the cleaned display string.
            if (plan.IsSpecialTransfer)
            {
                var transferValue = FindTransferValue(scopeNode, snapshot);
                if (transferValue != null) return transferValue;
            }
            return null;
        }

        // ------------------------------------------------------------ competition / computed slot fallback

        private static readonly HashSet<string> BadSlotLeafNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "arrowstate", "index", "is-first-element", "is-last-element", "usesmallname", "isclub",
            "isdisabled", "enabled", "rowindex", "isrecommended", "is-recommended"
        };

        private static List<string> ChildNamesOf(IReadOnlyNode node, int max = 64)
        {
            var names = new List<string>();
            if (node == null) return names;
            try
            {
                var child = node.FirstChild;
                int guard = 0;
                while (child != null && guard++ < max)
                {
                    try { names.Add(child.Name ?? ""); } catch { }
                    try { child = child.NextSibling; } catch { break; }
                }
            }
            catch { }
            return names;
        }

        private static object ReadScalarNode(IReadOnlyNode node, int depth = 0, int maxDepth = 4)
        {
            if (node == null || depth > maxDepth) return null;
            object v = null;
            try { v = BindingQuery.ReadNodeValue(node); } catch { }
            if (v != null)
            {
                if (v is string sv && (sv.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                                       sv.StartsWith("FM.UI.", StringComparison.OrdinalIgnoreCase) ||
                                       sv.IndexOf("DynamicReference", StringComparison.Ordinal) >= 0 ||
                                       sv.IndexOf("Reference", StringComparison.Ordinal) >= 0))
                    return null;
                return v;
            }
            try
            {
                // DynamicReference cells expose their formatted text on DisplayValue.
                string[] preferred = { "DisplayValue", "PropertyValue", "EstimatedValue", "Value", "Text" };
                foreach (var name in preferred)
                {
                    var c = BindingQuery.FindChild(node, name);
                    if (c == null) continue;
                    v = ReadScalarNode(c, depth + 1, maxDepth);
                    if (v != null) return v;
                }
                // Some computed cells nest one level below row/binding.
                if (depth < 2)
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 24)
                    {
                        string cn = "";
                        try { cn = child.Name ?? ""; } catch { }
                        if (!string.IsNullOrEmpty(cn) && !BadSlotLeafNames.Contains(cn))
                        {
                            v = ReadScalarNode(child, depth + 1, maxDepth);
                            if (v != null) return v;
                        }
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool IsLeafJunkValue(object v)
        {
            return v is string sv && (sv.StartsWith("FM.UI.", StringComparison.OrdinalIgnoreCase) ||
                                      sv.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                                      sv.IndexOf("Reference", StringComparison.Ordinal) >= 0);
        }

        private static IReadOnlyNode ResolveRelativePathFromNode(IReadOnlyNode start, string[] segments)
        {
            if (start == null || segments == null || segments.Length == 0) return null;
            IReadOnlyNode cur = start;
            int first = 0;
            if (segments.Length > 1 &&
                SafeNodeName(cur).Equals(segments[0], StringComparison.OrdinalIgnoreCase))
            {
                first = 1;
            }
            for (int i = first; i < segments.Length; i++)
            {
                if (string.IsNullOrEmpty(segments[i])) return null;
                cur = BindingQuery.FindChild(cur, segments[i]);
                if (cur == null) return null;
            }
            return cur;
        }

        private static object FindLeafByName(IReadOnlyNode root, string[] preferredNames, int maxDepth = 6, int maxNodes = 600)
        {
            if (root == null) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dottedPaths = new List<string[]>();
            foreach (var rawName in preferredNames ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string candidate = rawName.Trim();
                if (candidate.IndexOf('.') >= 0)
                {
                    var segments = candidate.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length >= 2) dottedPaths.Add(segments);
                    else names.Add(candidate);
                }
                else
                {
                    names.Add(candidate);
                }
            }
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                string name = SafeNodeName(node);
                if (names.Contains(name) && !BadSlotLeafNames.Contains(name))
                {
                    object v = null;
                    try { v = BindingQuery.ReadNodeValue(node); } catch { }
                    if (v != null && !IsLeafJunkValue(v))
                    {
                        // Prefer the first occurrence in BFS order.
                        return v;
                    }
                }
                // Path-aware match for dotted preferred names such as "Team.Name" or
                // "Player.Name": traverse child segments from the current BFS node.
                foreach (var segments in dottedPaths)
                {
                    var lastSegment = segments[segments.Length - 1];
                    if (BadSlotLeafNames.Contains(lastSegment)) continue;
                    var target = ResolveRelativePathFromNode(node, segments);
                    if (target == null) continue;
                    object pv = null;
                    try { pv = BindingQuery.ReadNodeValue(target); } catch { }
                    if (pv != null && !IsLeafJunkValue(pv)) return pv;
                }
                if (depth >= maxDepth) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 256)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static string SafeNodeName(IReadOnlyNode node)
        {
            if (node == null) return "";
            try { return node.Name ?? ""; } catch { return ""; }
        }

        private static IReadOnlyNode FindNamedNode(IReadOnlyNode root, string[] names, int maxDepth, int maxNodes)
        {
            if (root == null || names == null || names.Length == 0) return null;
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                if (wanted.Contains(SafeNodeName(node))) return node;
                if (depth >= maxDepth) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 256)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static object FindLeafByName(ScopeSnapshot snapshot, string[] preferredNames, int maxDepth, int maxNodes, RowReadCache cache)
        {
            if (snapshot?.Root == null) return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dottedPaths = new List<string[]>();
            foreach (var rawName in preferredNames ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string candidate = rawName.Trim();
                if (candidate.IndexOf('.') >= 0)
                {
                    var segments = candidate.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Length >= 2) dottedPaths.Add(segments);
                    else names.Add(candidate);
                }
                else
                {
                    names.Add(candidate);
                }
            }
            var queue = new Queue<(ScopeSnapshot.Entry entry, int depth)>();
            queue.Enqueue((snapshot.Root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (entry, depth) = queue.Dequeue();
                if (entry?.Node == null) continue;
                string name = entry.Name;
                if (names.Contains(name) && !BadSlotLeafNames.Contains(name))
                {
                    object v = null;
                    try { v = BindingQuery.ReadNodeValue(entry.Node); } catch { }
                    if (v != null && !IsLeafJunkValue(v)) return v;
                }
                if (dottedPaths.Count > 0)
                {
                    foreach (var segments in dottedPaths)
                    {
                        var lastSegment = segments[segments.Length - 1];
                        if (BadSlotLeafNames.Contains(lastSegment)) continue;
                        var target = ResolveRelativePathFromNode(entry.Node, segments);
                        if (target == null) continue;
                        object pv = null;
                        try { pv = BindingQuery.ReadNodeValue(target); } catch { }
                        if (pv != null && !IsLeafJunkValue(pv)) return pv;
                    }
                }
                if (depth >= maxDepth) continue;
                var children = entry.Children;
                if (children == null) continue;
                int guard = 0;
                for (int i = 0; i < children.Length && guard++ < 256; i++)
                    queue.Enqueue((children[i], depth + 1));
            }
            return null;
        }

        private static IReadOnlyNode FindNamedNode(ScopeSnapshot snapshot, string[] names, int maxDepth, int maxNodes)
        {
            if (snapshot?.Root == null || names == null || names.Length == 0) return null;
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<(ScopeSnapshot.Entry entry, int depth)>();
            queue.Enqueue((snapshot.Root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (entry, depth) = queue.Dequeue();
                if (entry?.Node == null) continue;
                if (wanted.Contains(entry.Name)) return entry.Node;
                if (depth >= maxDepth) continue;
                var children = entry.Children;
                if (children == null) continue;
                int guard = 0;
                for (int i = 0; i < children.Length && guard++ < 256; i++)
                    queue.Enqueue((children[i], depth + 1));
            }
            return null;
        }

        private static bool IsDisplayCurrencyChar(char ch)
        {
            return ch == '\u00A3' || ch == '\u20AC' || ch == '$' || ch == '\u00A5' ||
                   ch == '\u20B9' || ch == '\u20A9' || ch == '\u20BD' || ch == '\u00A2' ||
                   ch == '\u00A4' || ch == '\uFFE1';
        }

        private static bool IsAsciiDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char ch in s)
                if (ch < '0' || ch > '9') return false;
            return true;
        }

        /// <summary>
        /// Parses numeric values and formatted display numbers: currency symbols/whitespace,
        /// thousands separators, decimals, K/M magnitude suffixes and optional p/w or
        /// per-week units. Ambiguous or malformed strings are rejected.
        /// </summary>
        private static bool TryParseDisplayNumber(object raw, out object numeric)
        {
            numeric = null;
            if (raw == null || raw is bool || raw is char) return false;
            if (raw is sbyte || raw is byte || raw is short || raw is ushort || raw is int || raw is uint || raw is long)
            {
                try { numeric = Convert.ToInt64(raw, CultureInfo.InvariantCulture); return true; } catch { return false; }
            }
            if (raw is ulong ul)
            {
                numeric = ul <= long.MaxValue ? (object)(long)ul : Convert.ToDouble(ul, CultureInfo.InvariantCulture);
                return true;
            }
            if (raw is float || raw is double || raw is decimal)
            {
                double d;
                try { d = Convert.ToDouble(raw, CultureInfo.InvariantCulture); } catch { return false; }
                if (!double.IsFinite(d)) return false;
                double rounded = Math.Round(d);
                numeric = Math.Abs(d - rounded) < 1e-6 && Math.Abs(rounded) < 9e15 ? (object)(long)rounded : d;
                return true;
            }
            if (!(raw is string s)) return false;
            string t = s.Trim();
            if (t.Length == 0) return false;
            if (t.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.StartsWith("FM.", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("false", StringComparison.OrdinalIgnoreCase))
                return false;

            int pos = 0;
            while (pos < t.Length && (char.IsWhiteSpace(t[pos]) || IsDisplayCurrencyChar(t[pos]))) pos++;
            if (pos >= t.Length) return false;
            bool negative = false;
            if (t[pos] == '-' || t[pos] == '+')
            {
                negative = t[pos] == '-';
                pos++;
            }
            while (pos < t.Length && char.IsWhiteSpace(t[pos])) pos++;
            if (pos >= t.Length || t[pos] < '0' || t[pos] > '9') return false;

            int numStart = pos;
            while (pos < t.Length)
            {
                char ch = t[pos];
                if ((ch >= '0' && ch <= '9') || ch == ',' || ch == '.') pos++;
                else break;
            }
            string token = t.Substring(numStart, pos - numStart);
            string rest = t.Substring(pos).Trim();

            int dot = token.IndexOf('.');
            if (dot >= 0 && token.IndexOf('.', dot + 1) >= 0) return false;
            string intPart = dot >= 0 ? token.Substring(0, dot) : token;
            string fracPart = dot >= 0 ? token.Substring(dot + 1) : "";
            if (intPart.Length == 0) return false;
            if (dot >= 0 && fracPart.Length == 0) return false;
            if (dot >= 0 && fracPart.IndexOf(',') >= 0) return false;
            if (fracPart.Length > 0 && !IsAsciiDigits(fracPart)) return false;

            if (intPart.IndexOf(',') >= 0)
            {
                var groups = intPart.Split(',');
                if (groups.Length < 2) return false;
                if (groups[0].Length < 1 || groups[0].Length > 3 || !IsAsciiDigits(groups[0])) return false;
                for (int gi = 1; gi < groups.Length; gi++)
                    if (groups[gi].Length != 3 || !IsAsciiDigits(groups[gi])) return false;
            }
            else if (!IsAsciiDigits(intPart))
            {
                return false;
            }

            string canonical = intPart.Replace(",", "") + (fracPart.Length > 0 ? "." + fracPart : "");
            if (!decimal.TryParse(canonical, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal baseValue))
                return false;

            decimal scale = 1m;
            if (rest.Length > 0)
            {
                string rem = rest.ToLowerInvariant().Replace(".", "").Trim();
                while (rem.Contains("  ")) rem = rem.Replace("  ", " ");
                string[] units = { "p/w", "pw", "/w", "per week", "weekly", "per week." };
                foreach (var unit in units)
                {
                    if (rem.EndsWith(unit, StringComparison.Ordinal))
                    {
                        rem = rem.Substring(0, rem.Length - unit.Length).Trim();
                        break;
                    }
                }
                if (rem.Length > 0)
                {
                    if (rem == "k" || rem == "thousand") scale = 1000m;
                    else if (rem == "m" || rem == "million") scale = 1000000m;
                    else return false;
                }
            }

            decimal value = baseValue * scale;
            if (negative) value = -value;
            if (value >= long.MinValue && value <= long.MaxValue)
            {
                decimal rounded = Math.Round(value);
                if (Math.Abs(value - rounded) < 0.0000001m)
                {
                    numeric = (long)rounded;
                    return true;
                }
            }
            double dbl = (double)value;
            if (!double.IsFinite(dbl)) return false;
            numeric = dbl;
            return true;
        }

        private static object CoerceNumeric(object raw)
        {
            return TryParseDisplayNumber(raw, out var numeric) ? numeric : null;
        }

        /// <summary>Reads a numeric PropertyValue/Value/DisplayValue from a binding node or its near descendants.</summary>
        private static object ReadPreferredNumeric(IReadOnlyNode node)
        {
            if (node == null) return null;
            object direct = CoerceNumeric(BindingQuery.ReadNodeValue(node));
            if (direct != null) return direct;

            string[] preferred = { "PropertyValue", "Value", "DisplayValue", "DisplayString", "primarytext" };
            foreach (var name in preferred)
            {
                var child = BindingQuery.FindChild(node, name);
                if (child == null) continue;
                object v = BindingQuery.ReadNodeValue(child);
                if (v == null) { try { v = ReadScalarNode(child, 0, 3); } catch { } }
                object num = CoerceNumeric(v);
                if (num != null) return num;
            }
            // DynamicReference nodes sometimes sit one level below the named property.
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((node, 0));
            int visited = 0;
            var wanted = new HashSet<string>(preferred, StringComparer.OrdinalIgnoreCase);
            while (queue.Count > 0 && visited++ < 120)
            {
                var (cur, depth) = queue.Dequeue();
                if (cur == null) continue;
                if (depth > 0 && wanted.Contains(SafeNodeName(cur)))
                {
                    object num = CoerceNumeric(BindingQuery.ReadNodeValue(cur));
                    if (num == null) { try { num = CoerceNumeric(ReadScalarNode(cur, 0, 2)); } catch { } }
                    if (num != null) return num;
                }
                if (depth >= 4) continue;
                try
                {
                    var child = cur.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 48)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return null;
        }

        private static object FindWageNumeric(IReadOnlyNode scopeNode, ScopeSnapshot snapshot)
        {
            if (scopeNode == null || snapshot?.Root == null) return null;

            // Collect ContextTeamContract references materialized under row cell slots.
            var contracts = new List<IReadOnlyNode>();
            var queue = new Queue<(ScopeSnapshot.Entry entry, int depth)>();
            queue.Enqueue((snapshot.Root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 1400)
            {
                var (entry, depth) = queue.Dequeue();
                if (entry?.Node == null) continue;
                string name = entry.Name;
                if (name.Equals("ContextTeamContract", StringComparison.OrdinalIgnoreCase))
                {
                    contracts.Add(entry.Node);
                    if (depth >= 8) continue;
                }
                if (depth >= 8) continue;
                var children = entry.Children;
                if (children == null) continue;
                int guard = 0;
                for (int i = 0; i < children.Length && guard++ < 256; i++)
                    queue.Enqueue((children[i], depth + 1));
            }

            foreach (var contract in contracts)
            {
                var wageNode = FindNamedNode(contract, WageNames, 5, 160);
                object num = ReadPreferredNumeric(wageNode);
                if (num != null) return num;
                num = ReadPreferredNumeric(contract);
                if (num != null) return num;
            }

            // Fallback: a materialized Wage leaf anywhere in the row scope.
            var anyWage = FindNamedNode(snapshot, WageNames, 10, 1800);
            return ReadPreferredNumeric(anyWage);
        }

        private static string CleanTransferDisplayString(object raw)
        {
            if (!(raw is string s)) return null;
            string trimmed = s.Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed.IndexOf("Reference", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.StartsWith("FM.", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("SI.", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
                return null;
            string cleaned = BindingQuery.CleanString(trimmed);
            if (string.IsNullOrWhiteSpace(cleaned)) return null;
            return cleaned.Trim();
        }

        private static List<IReadOnlyNode> CollectSubtreeNodes(IReadOnlyNode root, int maxDepth, int maxNodes)
        {
            var nodes = new List<IReadOnlyNode>();
            if (root == null) return nodes;
            var queue = new Queue<(IReadOnlyNode node, int depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < maxNodes)
            {
                var (node, depth) = queue.Dequeue();
                if (node == null) continue;
                nodes.Add(node);
                if (depth >= maxDepth) continue;
                try
                {
                    var child = node.FirstChild;
                    int guard = 0;
                    while (child != null && guard++ < 256)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = child.NextSibling; } catch { break; }
                    }
                }
                catch { }
            }
            return nodes;
        }

        private static object FindTransferValue(IReadOnlyNode scopeNode, ScopeSnapshot snapshot)
        {
            if (scopeNode == null || snapshot?.Root == null) return null;
            var candidates = new List<IReadOnlyNode>();
            var queue = new Queue<(ScopeSnapshot.Entry entry, int depth)>();
            queue.Enqueue((snapshot.Root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 1800)
            {
                var (entry, depth) = queue.Dequeue();
                if (entry?.Node == null) continue;
                string name = entry.Name;
                if (name.Equals("TransferValueRange", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TransferValue", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TransferValueRangeString", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("TransferValueString", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(entry.Node);
                }
                if (depth >= 10) continue;
                var children = entry.Children;
                if (children == null) continue;
                int guard = 0;
                for (int i = 0; i < children.Length && guard++ < 256; i++)
                    queue.Enqueue((children[i], depth + 1));
            }
            if (candidates.Count == 0) return null;

            // Include the transfer cell wrappers (parent/grandparent) so the cell's
            // DynamicReference children (PropertyValue/EstimatedValue/ActualValue/
            // DisplayValue) are reachable even when the named property is a leaf alias.
            var probeRoots = new List<IReadOnlyNode>();
            foreach (var candidate in candidates)
            {
                AddProbeRoot(probeRoots, candidate);
                IReadOnlyNode anc = null;
                try { anc = candidate.Parent; } catch { }
                for (int level = 0; level < 2 && anc != null; level++)
                {
                    if (!ReferenceEquals(anc, scopeNode)) AddProbeRoot(probeRoots, anc);
                    try { anc = anc.Parent; } catch { anc = null; }
                }
            }

            var subtreeCache = new List<List<IReadOnlyNode>>(probeRoots.Count);
            foreach (var root in probeRoots)
                subtreeCache.Add(CollectSubtreeNodes(root, 5, 240));

            foreach (var nodes in subtreeCache)
            {
                foreach (var wantedName in TransferNumericPriority)
                {
                    foreach (var node in nodes)
                    {
                        if (!SafeNodeName(node).Equals(wantedName, StringComparison.OrdinalIgnoreCase)) continue;
                        object raw = null;
                        try { raw = BindingQuery.ReadNodeValue(node); } catch { }
                        if (TryParseDisplayNumber(raw, out var num)) return num;
                    }
                }
                // Any directly numeric child of the transfer cell wrapper.
                foreach (var node in nodes)
                {
                    object raw = null;
                    try { raw = BindingQuery.ReadNodeValue(node); } catch { }
                    if (TryParseDisplayNumber(raw, out var num)) return num;
                }
            }

            foreach (var nodes in subtreeCache)
            {
                foreach (var wantedName in TransferDisplayPriority)
                {
                    foreach (var node in nodes)
                    {
                        if (!SafeNodeName(node).Equals(wantedName, StringComparison.OrdinalIgnoreCase)) continue;
                        object raw = null;
                        try { raw = BindingQuery.ReadNodeValue(node); } catch { }
                        if (raw == null) { try { raw = ReadScalarNode(node, 0, 2); } catch { } }
                        string display = CleanTransferDisplayString(raw);
                        if (display != null) return display;
                    }
                }
                // Formatted display exposed directly on a transfer cell/node (for example "£30K").
                foreach (var node in nodes)
                {
                    object raw = null;
                    try { raw = BindingQuery.ReadNodeValue(node); } catch { }
                    string display = CleanTransferDisplayString(raw);
                    if (display != null && !transferNamesContainValue(display)) return display;
                }
            }
            return null;
        }

        private static void AddProbeRoot(List<IReadOnlyNode> roots, IReadOnlyNode node)
        {
            if (node == null) return;
            for (int i = 0; i < roots.Count; i++)
                if (BindingQuery.SameNode(roots[i], node)) return;
            roots.Add(node);
        }

        private static bool transferNamesContainValue(string display)
        {
            // Guard against structural node names leaking as values.
            return display.Equals("TransferValueRange", StringComparison.OrdinalIgnoreCase) ||
                   display.Equals("TransferValue", StringComparison.OrdinalIgnoreCase);
        }

        private static object ReadSlotGeneric(IReadOnlyNode slot)
        {
            if (slot == null) return null;
            var b = BindingQuery.FindChild(slot, "binding");
            if (b != null)
            {
                object v = ReadScalarNode(b);
                if (v != null) return v;
                var row = BindingQuery.FindChild(slot, "row");
                if (row != null)
                {
                    v = ReadScalarNode(row);
                    if (v != null) return v;
                    v = FindLeafByName(row, new[] { "DisplayValue", "Name", "Value", "PropertyValue" }, 4, 120);
                    if (v != null) return v;
                }
            }
            var r = BindingQuery.FindChild(slot, "row");
            if (r != null)
            {
                object v = ReadScalarNode(r);
                if (v != null) return v;
            }
            return FindLeafByName(slot, new[] { "DisplayValue", "PropertyValue", "EstimatedValue", "primarytext", "Name", "Value" }, 6, 400);
        }

        private static object ReadSlotTeamName(IReadOnlyNode slot)
        {
            if (slot == null) return null;
            string[] names = { "LeagueTableName", "primarytext", "Team.Name", "Name" };
            // Try explicit nested Team.Name first, then other display leaves.
            object v = FindLeafByName(slot, new[] { "LeagueTableName", "primarytext", "Team.Name" }, 6, 500);
            if (v != null && v is string s && s.Trim().Length > 0) return s.Trim();
            // Name is very common in other cells; only accept a non-empty string when slot really looks like a team cell.
            v = FindLeafByName(slot, new[] { "Name" }, 4, 120);
            if (v is string sn && sn.Trim().Length > 0 && sn.Trim().Length <= 80)
            {
                var childNames = ChildNamesOf(slot, 12);
                bool looksTeam = false;
                foreach (var cn in childNames)
                {
                    if (cn.Equals("Team", StringComparison.OrdinalIgnoreCase) ||
                        cn.Equals("ClubRemapper1", StringComparison.OrdinalIgnoreCase) ||
                        cn.Equals("_remap0", StringComparison.OrdinalIgnoreCase) ||
                        cn.Equals("Club", StringComparison.OrdinalIgnoreCase)) { looksTeam = true; break; }
                }
                if (looksTeam) return sn.Trim();
            }
            return null;
        }

        /// <summary>
        /// Extracts a value from a materialized streamed-table cell slot. Row child
        /// slots start at hex 3 (first visible column) in FM27's streamed tables.
        /// Used only when the curated direct binding path does not resolve.
        /// </summary>
        /// <summary>
        /// Strict ordinal display string: positive integer digits followed by the
        /// matching English ordinal suffix (1st, 2nd, 3rd, 4th, 11th/12th/13th,
        /// 21st, 101st, ...). Avoids treating arbitrary text ending in st/nd/rd/th
        /// (for example "Possession Lost") as a table position.
        /// </summary>
        private static bool IsOrdinalDisplayString(object v)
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

        private static object ReadOrdinalSlotString(IReadOnlyNode scopeNode)
        {
            for (int si = 3; si <= 26; si++)
            {
                var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                if (sn == null) continue;
                var b = BindingQuery.FindChild(sn, "binding");
                if (b == null) continue;
                object v = ReadScalarNode(b, 0, 1);
                if (IsOrdinalDisplayString(v))
                    return ((string)v).Trim();
            }
            return null;
        }

        private static List<object> ReadDynamicDisplayValues(IReadOnlyNode scopeNode)
        {
            var values = new List<object>();
            for (int si = 3; si <= 26; si++)
            {
                var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                if (sn == null) continue;
                object v = ReadSlotGeneric(sn);
                if (v == null) continue;
                // Value cells only; skip ordinal position strings and plain booleans.
                if (v is bool) continue;
                if (v is string sv)
                {
                    string t = sv.Trim();
                    if (t.Length == 0) continue;
                    if (IsOrdinalDisplayString(t)) continue;
                    string low = t.ToLowerInvariant();
                    if (low == "true" || low == "false") continue;
                }
                values.Add(v);
            }
            return values;
        }

        public static object ResolveSlotValue(IReadOnlyNode scopeNode, int slotIndex, FieldDescriptor field)
        {
            if (scopeNode == null || field == null) return null;
            string key = (field.Key ?? "").ToLowerInvariant();
            string col = SelectedViewResolver.NormalizeColumn(field.Column ?? "");

            // Computed W/D/L columns are only exposed under row.LeagueGamesWon/Drawn/Lost.
            string[] leagueNames = null;
            if (col == "gameswon" || key == "games_won") leagueNames = new[] { "LeagueGamesWon" };
            else if (col == "gamesdrawn" || key == "games_drawn") leagueNames = new[] { "LeagueGamesDrawn" };
            else if (col == "gameslost" || key == "games_lost") leagueNames = new[] { "LeagueGamesLost" };
            if (leagueNames != null)
            {
                string want = leagueNames[0];
                for (int si = 3; si <= 26; si++)
                {
                    var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                    if (sn == null) continue;
                    var row = BindingQuery.FindChild(sn, "row");
                    if (row == null) continue;
                    var target = BindingQuery.FindChild(row, want);
                    if (target != null)
                    {
                        object lv = ReadScalarNode(target);
                        if (lv != null) return lv;
                    }
                }
            }

            if (col == "team" || key == "team" || key == "club")
            {
                // Team cell is normally visible slot 3+2=5, but scan slots if order differs.
                if (slotIndex >= 0)
                {
                    var s0 = BindingQuery.FindChild(scopeNode, (3 + slotIndex).ToString("X", CultureInfo.InvariantCulture));
                    var tv0 = ReadSlotTeamName(s0);
                    if (tv0 != null) return tv0;
                }
                for (int si = 3; si <= 26; si++)
                {
                    if (slotIndex >= 0 && si == 3 + slotIndex) continue;
                    var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                    if (sn == null) continue;
                    // Only accept a dedicated team-name leaf here to avoid grabbing player/person names.
                    var lv = FindLeafByName(sn, new[] { "LeagueTableName", "Team.Name" }, 5, 260);
                    if (lv != null) return lv;
                }
                return null;
            }

            if (col == "player" || key == "player")
            {
                for (int si = 3; si <= 26; si++)
                {
                    var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                    if (sn == null) continue;
                    var lv = FindLeafByName(sn, new[] { "Player.Name", "Name" }, 6, 260);
                    if (lv is string ps && ps.Trim().Length > 0 && ps.Trim().Length <= 80) return ps.Trim();
                }
                return null;
            }

            if (slotIndex < 0)
            {
                // Semantic fallbacks for competition tables when no selected view collection is loaded.
                if (key == "position")
                {
                    object ord = ReadOrdinalSlotString(scopeNode);
                    if (ord != null) return ord;
                }
                if (key == "value" || key == "statvalue" || key == "context_value" || key == "context_value_1" || key == "context_value_2")
                {
                    var dyn = ReadDynamicDisplayValues(scopeNode);
                    int req = (key == "value" || key == "statvalue") ? 0 :
                              (key == "context_value" || key == "context_value_1") ? 1 : 2;
                    if (dyn.Count > req) return dyn[req];
                }
                if (key == "fate" || col == "inf")
                {
                    for (int si = 3; si <= 26; si++)
                    {
                        var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                        if (sn == null) continue;
                        var b = BindingQuery.FindChild(sn, "binding");
                        if (b == null) continue;
                        var nm = BindingQuery.FindChild(b, "Name");
                        if (nm == null) continue;
                        object nv = ReadScalarNode(nm, 0, 1);
                        if (nv is string fs && fs.Trim().Length > 0 && fs.Trim().Length <= 24) return fs.Trim();
                    }
                }
                return null;
            }

            var slot = BindingQuery.FindChild(scopeNode, (3 + slotIndex).ToString("X", CultureInfo.InvariantCulture));
            if (slot == null) return null;
            object v = ReadSlotGeneric(slot);
            if (v != null) return v;

            // Fallback for fields whose view column was indexed before hidden conditional columns.
            if (key == "fate" || col == "inf")
            {
                for (int si = 3; si <= 26; si++)
                {
                    var sn = BindingQuery.FindChild(scopeNode, si.ToString("X", CultureInfo.InvariantCulture));
                    if (sn == null || sn == slot) continue;
                    var b = BindingQuery.FindChild(sn, "binding");
                    if (b == null) continue;
                    var nm = BindingQuery.FindChild(b, "Name");
                    if (nm == null) continue;
                    object nv = ReadScalarNode(nm, 0, 1);
                    if (nv is string fs && fs.Trim().Length > 0 && fs.Trim().Length <= 24) return fs.Trim();
                }
            }
            return null;
        }

        /// <summary>
        /// Reads the visible heading directly above a stats table (for example
        /// "Average Possession" on CompetitionSiteTeamStatsCard). Used as a transparent
        /// UI-title source for generic competition stat rows when binding context has no name.
        /// </summary>
        public static bool TryReadMetricTitleFromPanel(VisualElement panelRoot, VisualElement listElement, out string label, out string source)
        {
            label = null;
            source = null;
            if (panelRoot == null || listElement == null) return false;
            try
            {
                Rect lr = listElement.worldBound;
                if (float.IsNaN(lr.x) || float.IsNaN(lr.y) || lr.width < 30f) return false;
                string best = null;
                float bestY = float.MinValue;
                var stack = new Stack<VisualElement>();
                stack.Push(panelRoot);
                int guard = 0;
                while (stack.Count > 0 && guard++ < 12000)
                {
                    var el = stack.Pop();
                    if (el == null) continue;
                    try
                    {
                        TextElement te = null;
                        try { te = el.TryCast<TextElement>(); } catch { }
                        if (te != null)
                        {
                            string t = BindingQuery.CleanString(te.text);
                            if (!string.IsNullOrEmpty(t) && t.Length <= 80)
                            {
                                var r = el.worldBound;
                                if (!float.IsNaN(r.x) && r.width > 4f && r.height > 4f &&
                                    r.y > lr.y - 140f && r.y < lr.y - 2f &&
                                    r.x >= lr.x - 40f && r.x <= lr.x + Math.Max(300f, lr.width * 0.7f))
                                {
                                    // Ignore obvious filter/button/label chrome and numeric chips.
                                    bool numeric = true;
                                    foreach (char ch in t) { if (!char.IsDigit(ch) && ch != '%' && ch != '.' && ch != ',' && ch != ' ') { numeric = false; break; } }
                                    if (!numeric && !t.Equals("Expand", StringComparison.OrdinalIgnoreCase) &&
                                        !t.Equals("Collapse", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (r.y > bestY) { best = t; bestY = r.y; }
                                    }
                                }
                            }
                        }
                        int n = el.childCount;
                        for (int i = n - 1; i >= 0; i--)
                        {
                            VisualElement child = null;
                            try { child = el.ElementAt(i); } catch { }
                            if (child != null) stack.Push(child);
                        }
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(best)) return false;
                label = best.Trim();
                source = "panel-title";
                return true;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------ UI text fallback

        private static string NormalizeKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        internal sealed class UiTextMap
        {
            private readonly Dictionary<string, string> _map = new Dictionary<string, string>(StringComparer.Ordinal);
            public bool Built;

            public void Build(BindingSubsystem bindings, VisualElement row)
            {
                if (Built) return;
                Built = true;
                if (row == null) return;
                try
                {
                    var stack = new Stack<(VisualElement el, int depth)>();
                    stack.Push((row, 0));
                    int guard = 0;
                    while (stack.Count > 0 && guard++ < 260)
                    {
                        var (el, depth) = stack.Pop();
                        if (el == null) continue;
                        try
                        {
                            var te = el.TryCast<TextElement>();
                            if (te != null)
                            {
                                string text = CleanUiText(te.text);
                                if (text != null)
                                {
                                    Add(NormalizeKey(SafeElementName(el)), text);
                                    if (bindings != null)
                                    {
                                        try
                                        {
                                            var key = BindingUtils.GetViewKey(el);
                                            var node = bindings.GetNode(ref key);
                                            if (node != null) Add(NormalizeKey(node.Name), text);
                                        }
                                        catch { }
                                    }
                                }
                            }
                        }
                        catch { }
                        if (depth >= 7) continue;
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
            }

            private void Add(string key, string text)
            {
                if (string.IsNullOrEmpty(key)) return;
                if (_map.TryGetValue(key, out var existing))
                {
                    if (!string.Equals(existing, text, StringComparison.Ordinal)) _map[key] = null; // ambiguous
                }
                else
                {
                    _map[key] = text;
                }
            }

            public string Lookup(FieldDescriptor field)
            {
                if (field == null) return null;
                StringLookup(NormalizeKey(field.Key), out var v);
                if (v != null) return v;
                StringLookup(NormalizeKey(field.Label), out v);
                if (v != null) return v;
                StringLookup(NormalizeKey(field.Column), out v);
                if (v != null) return v;
                string col = field.Column ?? "";
                int colon = col.IndexOf(':');
                if (colon >= 0) { StringLookup(NormalizeKey(col.Substring(colon + 1)), out v); if (v != null) return v; }
                StringLookup(NormalizeKey(LastSegment(field.Path ?? "")), out v);
                return v;
            }

            private void StringLookup(string key, out string value)
            {
                value = null;
                if (string.IsNullOrEmpty(key)) return;
                if (_map.TryGetValue(key, out var found)) value = found;
            }
        }

        private static string CleanUiText(string s)
        {
            return BindingQuery.CleanString(s);
        }

        private static string SafeElementName(VisualElement el)
        {
            try { return el.name ?? ""; } catch { return ""; }
        }

        // ------------------------------------------------------------ metadata helpers

        public static string ReadFirstString(IReadOnlyNode root, string[] paths, out string matchedPath)
        {
            matchedPath = null;
            if (root == null || paths == null) return null;
            foreach (var path in paths)
            {
                object v = BindingQuery.ReadExistingValue(root, path);
                if (v == null) continue;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                if (string.IsNullOrEmpty(s)) continue;
                if (s.Length > 160) s = s.Substring(0, 160);
                matchedPath = path;
                return s;
            }
            return null;
        }

        private static readonly string[] TeamPaths =
        {
            "Human.Team.Name", "Human.Team.NameSortOrder", "Human.Team.NameSort",
            "HumanTeam.Name", "Team.Name", "Club.Name", "Human.Team.FullName"
        };

        private static readonly string[] CompetitionPaths =
        {
            "Competition.Name", "Comp.Name", "CompetitionSite.Competition.Name", "HostCompetition.Name",
            "Match.Competition.Name", "Match.Comp.Name", "Human.Team.Competition.Name",
            "Human.Team.League.Name", "Human.Team.Division.Name", "Competition.ShortName"
        };

        private static readonly string[] FilterPaths =
        {
            "PlayerSearch.SearchText", "PlayerSearch.Filter", "Search.Text", "Search.Filter",
            "Human.PlayerSearch.Filter", "Recruitment.Filter", "RecruitmentFocus.Filter", "Filter.Text",
            "PlayerSearch.SearchFilter"
        };

        public static string ReadTeamName(IReadOnlyNode root, out string path)
        {
            return ReadFirstString(root, TeamPaths, out path);
        }

        public static string ReadCompetitionName(IReadOnlyNode root, out string path)
        {
            return ReadFirstString(root, CompetitionPaths, out path);
        }

        public static string ReadFilterText(IReadOnlyNode root, out string path)
        {
            return ReadFirstString(root, FilterPaths, out path);
        }

        /// <summary>
        /// Conservative metric identity read from the table's own binding context
        /// (list node / parent ancestors and nearby sibling nodes). Never guesses
        /// from arbitrary visible labels.
        /// </summary>
        public static void TryReadMetricIdentity(IReadOnlyNode root, string listPath, out string metricId, out string metricLabel, out string source)
        {
            metricId = null;
            metricLabel = null;
            source = null;
            if (root == null) return;

            var listNode = string.IsNullOrEmpty(listPath) ? null : BindingQuery.ReadExistingNode(root, listPath);
            var bases = new List<IReadOnlyNode>(4);
            if (listNode != null)
            {
                bases.Add(listNode);
                try
                {
                    var p1 = listNode.Parent;
                    if (p1 != null) bases.Add(p1);
                    var p2 = p1 != null ? p1.Parent : null;
                    if (p2 != null) bases.Add(p2);
                }
                catch { }
            }

            string[] relativeNames =
            {
                "statname", "statlabel", "statisticname", "statisticlabel", "metricname", "metriclabel",
                "stat.name", "stat.title", "metric.name", "metric.title",
                "binding.statname", "binding.statlabel", "binding.metricname", "binding.metriclabel",
                "binding.stat.name", "binding.metric.name"
            };
            string[] idNames =
            {
                "statid", "metricid", "statisticid", "binding.statid", "binding.metricid"
            };

            foreach (var b in bases)
            {
                foreach (var rel in relativeNames)
                {
                    var n = BindingQuery.ReadRelativeNode(b, rel);
                    string s = AsTrimmedString(BindingQuery.ReadNodeValue(n));
                    if (!string.IsNullOrEmpty(s))
                    {
                        metricLabel = s.Length > 120 ? s.Substring(0, 120) : s;
                        source = "binding-context";
                        break;
                    }
                }
                // Nearby sibling node names that explicitly identify a stat/metric.
                if (string.IsNullOrEmpty(metricLabel))
                {
                    try
                    {
                        var child = b.FirstChild;
                        int guard = 0;
                        while (child != null && guard++ < 256)
                        {
                            string name = "";
                            try { name = child.Name ?? ""; } catch { }
                            string normalized = NormalizeKey(name);
                            if (normalized.Contains("statname") || normalized.Contains("statlabel") ||
                                normalized.Contains("statisticname") || normalized.Contains("metricname") ||
                                normalized.Contains("metriclabel"))
                            {
                                string s = AsTrimmedString(BindingQuery.ReadNodeValue(child));
                                if (!string.IsNullOrEmpty(s))
                                {
                                    metricLabel = s.Length > 120 ? s.Substring(0, 120) : s;
                                    source = "binding-sibling:" + name;
                                    break;
                                }
                            }
                            try { child = child.NextSibling; } catch { break; }
                        }
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(metricLabel)) break;
            }

            foreach (var b in bases)
            {
                foreach (var rel in idNames)
                {
                    var n = BindingQuery.ReadRelativeNode(b, rel);
                    string s = AsTrimmedString(BindingQuery.ReadNodeValue(n));
                    if (!string.IsNullOrEmpty(s))
                    {
                        metricId = s.Length > 80 ? s.Substring(0, 80) : s;
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(metricId)) break;
            }
        }

        private static string AsTrimmedString(object v)
        {
            if (v == null) return null;
            string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static int? TryFindNumericLabel(VisualElement panelRoot, string[] nameTokens, int maxElements = 4000)
        {
            if (panelRoot == null || nameTokens == null) return null;
            try
            {
                var stack = new Stack<VisualElement>();
                stack.Push(panelRoot);
                int guard = 0;
                while (stack.Count > 0 && guard++ < maxElements)
                {
                    var el = stack.Pop();
                    if (el == null) continue;
                    try
                    {
                        string name = (el.name ?? "").ToLowerInvariant();
                        bool matches = false;
                        foreach (var token in nameTokens)
                        {
                            if (!string.IsNullOrEmpty(token) && name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                            { matches = true; break; }
                        }
                        if (matches)
                        {
                            var te = el.TryCast<TextElement>();
                            if (te != null)
                            {
                                string text = (te.text ?? "").Trim();
                                int val = 0;
                                bool any = false;
                                foreach (char ch in text)
                                {
                                    if (ch >= '0' && ch <= '9') { val = val * 10 + (ch - '0'); any = true; if (val > 10000000) break; }
                                    else if (ch == ',' || ch == ' ' || ch == '\u00A0') { if (any) continue; }
                                    else if (any) break;
                                }
                                if (any) return val;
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
            catch { }
            return null;
        }
    }
}
