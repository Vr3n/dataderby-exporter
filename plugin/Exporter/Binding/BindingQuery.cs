using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DataDerby.Exporter.Core;
using Il2CppInterop.Runtime;
using SI.Bindable;
using TypedValue = SI.Core.TypedValue;
using GameSubsystems = SI.Core.GameSubsystems;

namespace DataDerby.Exporter.Binding
{
    /// <summary>
    /// Read-only binding access + bounded scratch-context queries.
    ///
    /// Attribution: the scratch-context query idea (alias `t` to a source path,
    /// set context constants, Bind fields, wait bounded, read TypedValue, clean up)
    /// and the native no-op callback pattern are adapted from the MIT-licensed
    /// fm27-bridge project (yw0nam/fm27-bridge, game/Query/BindingQuery.cs and
    /// game/Runtime/BindingNodes.cs). No GPL code is used here.
    /// </summary>
    internal static class BindingQuery
    {
        private static readonly object NoopGate = new object();
        private static readonly Action<Bindings.Key, TypedValue> ManagedNoop = (k, v) => { };
        private static readonly Dictionary<IntPtr, Bindings.ValueChangedCallback> NativeNoops =
            new Dictionary<IntPtr, Bindings.ValueChangedCallback>();
        private static Bindings.ValueChangedCallback _managedFallback;
        private static IntPtr _nativeMethodInfo;
        private static bool _nativeProbed;
        private static string _noopKind = "uninitialized";

        public static string NoopKind => _noopKind;

        public static BindingSubsystem FindSubsystem()
        {
            try
            {
                var subs = GameSubsystems.s_subsystems;
                if (subs == null) return null;
                for (var i = 0; i < subs.Count; i++)
                {
                    try
                    {
                        var b = subs[i]?.TryCast<BindingSubsystem>();
                        if (b != null) return b;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Native no-op callback over the game's shared empty StreamedTable method.
        /// Per the MIT fm27-bridge pattern, the IntPtr returned by
        /// il2cpp_class_get_method_from_name is passed directly as the delegate's
        /// method argument with the bindings instance as target. Falls back to a
        /// managed no-op delegate if the native method or ctor call fails.
        /// </summary>
        public static Bindings.ValueChangedCallback NoopFor(Bindings bindings)
        {
            IntPtr target = IntPtr.Zero;
            try { target = bindings != null ? bindings.Pointer : IntPtr.Zero; } catch { }
            lock (NoopGate)
            {
                if (target != IntPtr.Zero && NativeNoops.TryGetValue(target, out var cached) && cached != null)
                    return cached;
                try
                {
                    if (!_nativeProbed)
                    {
                        _nativeProbed = true;
                        _nativeMethodInfo = IL2CPP.il2cpp_class_get_method_from_name(
                            Il2CppClassPointerStore<StreamedTable>.NativeClassPtr,
                            "OnFocusedItemBindingValueChanged", 2);
                    }
                    if (_nativeMethodInfo != IntPtr.Zero && bindings != null)
                    {
                        var cb = new Bindings.ValueChangedCallback(bindings, _nativeMethodInfo);
                        if (target != IntPtr.Zero) NativeNoops[target] = cb;
                        _noopKind = "native:StreamedTable.OnFocusedItemBindingValueChanged";
                        return cb;
                    }
                }
                catch (Exception ex)
                {
                    _nativeProbed = true;
                    _nativeMethodInfo = IntPtr.Zero;
                    PlainLog.Warn("binding", "native noop unavailable, using managed delegate: " + ex.Message);
                }
                try
                {
                    if (_managedFallback == null)
                    {
                        _managedFallback = ManagedNoop; // implicit Action<Key,TypedValue> -> ValueChangedCallback
                        if (_managedFallback == null) _managedFallback = (Bindings.ValueChangedCallback)ManagedNoop;
                    }
                    _noopKind = "managed:Action";
                }
                catch (Exception ex)
                {
                    _noopKind = "failed:" + ex.GetType().Name;
                    PlainLog.Error("binding", "managed noop conversion failed", ex);
                }
                return _managedFallback;
            }
        }

        public static Bindings.ValueChangedCallback NoopCallback => NoopFor(FindSubsystem());

        public static IReadOnlyNode RootNode(BindingSubsystem bindings)
        {
            try { return bindings?.RootNode ?? bindings?.m_root?.TryCast<IReadOnlyNode>(); }
            catch { return null; }
        }

        // ------------------------------------------------------------ raw node reads

        public static IReadOnlyNode ReadExistingNode(IReadOnlyNode root, string path)
        {
            if (root == null || string.IsNullOrEmpty(path)) return null;
            var node = root;
            foreach (var segment in SplitPath(path))
            {
                node = FindChild(node, segment);
                if (node == null) return null;
            }
            return node;
        }

        public static IReadOnlyNode ReadRelativeNode(IReadOnlyNode scope, string relativePath)
        {
            if (scope == null || string.IsNullOrEmpty(relativePath)) return null;
            var node = scope;
            foreach (var segment in SplitPath(relativePath))
            {
                node = FindChild(node, segment);
                if (node == null) return null;
            }
            return node;
        }

        /// <summary>
        /// Parses a dot path into segments once. Semantics match SplitPath() exactly
        /// (empty segments ignored, long bracketed segments truncated) but avoids
        /// iterator/substring allocation when a path is replayed for every row.
        /// </summary>
        internal static string[] ParsePathSegments(string path)
        {
            if (string.IsNullOrEmpty(path)) return Array.Empty<string>();
            var segments = new List<string>(4);
            int start = 0;
            for (int i = 0; i <= path.Length; i++)
            {
                if (i == path.Length || path[i] == '.')
                {
                    if (i > start)
                    {
                        string seg = path.Substring(start, i - start);
                        if (seg.Length > 8 && seg.IndexOf('[') >= 0) seg = seg.Substring(0, seg.IndexOf('['));
                        if (seg.Length > 0) segments.Add(seg);
                    }
                    start = i + 1;
                }
            }
            return segments.Count == 0 ? Array.Empty<string>() : segments.ToArray();
        }

        internal static IReadOnlyNode ReadRelativeNode(IReadOnlyNode scope, string[] segments)
        {
            if (scope == null || segments == null || segments.Length == 0) return null;
            var node = scope;
            for (int i = 0; i < segments.Length; i++)
            {
                node = FindChild(node, segments[i]);
                if (node == null) return null;
            }
            return node;
        }

        public static IReadOnlyNode FindChild(IReadOnlyNode node, string name)
        {
            if (node == null || string.IsNullOrEmpty(name)) return null;
            IReadOnlyNode caseInsensitive = null;
            try
            {
                var child = node.FirstChild;
                var guard = 0;
                while (child != null && guard++ < 4096)
                {
                    string childName;
                    try { childName = child.Name; } catch { childName = null; }
                    if (string.Equals(childName, name, StringComparison.Ordinal)) return child;
                    if (caseInsensitive == null && childName != null &&
                        string.Equals(childName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        caseInsensitive = child;
                    }
                    try { child = child.NextSibling; } catch { break; }
                }
            }
            catch { }
            return caseInsensitive;
        }

        public static object ReadExistingValue(IReadOnlyNode root, string path)
        {
            try
            {
                var node = ReadExistingNode(root, path);
                return ReadNodeValue(node);
            }
            catch { return null; }
        }

        public static object ReadRelativeValue(IReadOnlyNode scope, string relativePath)
        {
            try { return ReadNodeValue(ReadRelativeNode(scope, relativePath)); }
            catch { return null; }
        }

        public static object ReadNodeValue(IReadOnlyNode node)
        {
            if (node == null) return null;
            try
            {
                TypedValue value = null;
                try { value = node.Value; } catch { }
                object converted = TypedValueToObject(value);
                if (converted != null) return converted;
                // Some aliases expose no direct Value; try the alias target when present.
                try
                {
                    var binding = node.TryCast<Bindings.Node>();
                }
                catch { }
                return null;
            }
            catch { return null; }
        }

        // ------------------------------------------------------------ typed conversion

        public static string CleanString(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var sb = new StringBuilder(s.Length);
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

        public static object TypedValueToObject(TypedValue value)
        {
            if (value == null) return null;
            try { if (value.IsNull) return null; } catch { }
            string typeName = null;
            try { typeName = value.DataType?.Name; } catch { }

            if (string.Equals(typeName, "GameDate", StringComparison.Ordinal))
            {
                try
                {
                    if (value.TryGet<FM.GamePlugin.GameDate>(out var gameDate))
                    {
                        var dt = FM.GamePlugin.GameDate.ToDateTime(gameDate);
                        if (dt.Year > 1)
                            return dt.Year.ToString("D4", CultureInfo.InvariantCulture) + "-" +
                                   dt.Month.ToString("D2", CultureInfo.InvariantCulture) + "-" +
                                   dt.Day.ToString("D2", CultureInfo.InvariantCulture);
                    }
                }
                catch { }
            }

            switch (typeName)
            {
                case "Boolean":
                    if (TryGetBool(value, out var b)) return b;
                    break;
                case "Single":
                    if (TryGetFloat(value, out var f)) return float.IsFinite(f) ? (object)(double)f : null;
                    break;
                case "Double":
                    if (TryGetDouble(value, out var d)) return double.IsFinite(d) ? (object)d : null;
                    break;
                case "Int32":
                    if (TryGetInt(value, out var i)) return (long)i;
                    break;
                case "Int64":
                    if (TryGetLong(value, out var l)) return (long)l;
                    break;
                case "Int16":
                    if (TryGetShort(value, out var sh)) return (long)sh;
                    break;
                case "SByte":
                    if (TryGetSByte(value, out var sbv)) return (long)sbv;
                    break;
                case "Byte":
                    if (TryGetByte(value, out var by)) return (long)by;
                    break;
                case "UInt16":
                    if (TryGetUShort(value, out var ush)) return (long)ush;
                    break;
                case "UInt32":
                    if (TryGetUInt(value, out var ui)) return (long)ui;
                    break;
                case "UInt64":
                    if (TryGetULong(value, out var ul)) return ul <= long.MaxValue ? (object)(long)ul : (double)ul;
                    break;
            }

            // Type name unavailable or unknown: guarded probes, then display string.
            if (TryGetDouble(value, out var d2)) return double.IsFinite(d2) ? (object)d2 : null;
            if (TryGetFloat(value, out var f2)) return float.IsFinite(f2) ? (object)(double)f2 : null;
            if (TryGetLong(value, out var l2)) return (long)l2;
            if (TryGetInt(value, out var i2)) return (long)i2;
            if (TryGetBool(value, out var b2)) return b2;
            try
            {
                string s = value.AsString();
                s = CleanString(s);
                if (string.IsNullOrEmpty(s)) return null;
                if (string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return null;
                return s;
            }
            catch { return null; }
        }

        private static bool TryGetBool(TypedValue v, out bool r) { r = false; try { return v.TryGet<bool>(out r); } catch { return false; } }
        private static bool TryGetFloat(TypedValue v, out float r) { r = 0; try { return v.TryGet<float>(out r); } catch { return false; } }
        private static bool TryGetDouble(TypedValue v, out double r) { r = 0; try { return v.TryGet<double>(out r); } catch { return false; } }
        private static bool TryGetInt(TypedValue v, out int r) { r = 0; try { return v.TryGet<int>(out r); } catch { return false; } }
        private static bool TryGetLong(TypedValue v, out long r) { r = 0; try { return v.TryGet<long>(out r); } catch { return false; } }
        private static bool TryGetShort(TypedValue v, out short r) { r = 0; try { return v.TryGet<short>(out r); } catch { return false; } }
        private static bool TryGetSByte(TypedValue v, out sbyte r) { r = 0; try { return v.TryGet<sbyte>(out r); } catch { return false; } }
        private static bool TryGetByte(TypedValue v, out byte r) { r = 0; try { return v.TryGet<byte>(out r); } catch { return false; } }
        private static bool TryGetUShort(TypedValue v, out ushort r) { r = 0; try { return v.TryGet<ushort>(out r); } catch { return false; } }
        private static bool TryGetUInt(TypedValue v, out uint r) { r = 0; try { return v.TryGet<uint>(out r); } catch { return false; } }
        private static bool TryGetULong(TypedValue v, out ulong r) { r = 0; try { return v.TryGet<ulong>(out r); } catch { return false; } }

        /// <summary>
        /// Diagnostic deep reader: scalar values are returned as before, while
        /// List&lt;T&gt; TypedValues are enumerated and summarized (bounded) so
        /// reference collections such as playerStatTypes and comp.*.Players can
        /// be inspected read-only. Never throws.
        /// </summary>
        public static object TypedValueToObjectDeep(TypedValue value, int maxListItems = 8, int depth = 0)
        {
            if (value == null) return null;
            string asString = null;
            try { asString = value.AsString(); } catch { }
            if (depth <= 2 && !string.IsNullOrEmpty(asString) &&
                asString.StartsWith("System.Collections.Generic.List`1[", StringComparison.Ordinal))
            {
                Il2CppSystem.Object raw = null;
                string rawType = null;
                string error = null;
                try
                {
                    raw = value.Get() as Il2CppSystem.Object;
                    rawType = raw != null ? raw.GetType()?.FullName : null;
                }
                catch (Exception ex) { error = "Get: " + ex.GetType().Name + ": " + ex.Message; }
                try
                {
                    if (raw != null)
                    {
                        var ints = raw.TryCast<Il2CppSystem.Collections.Generic.List<int>>();
                        if (ints != null)
                        {
                            var items = new List<object>();
                            int n = ints.Count;
                            int take = Math.Min(n, Math.Max(0, maxListItems));
                            for (int i = 0; i < take; i++) items.Add(ints[i]);
                            return new Dictionary<string, object> { ["__type"] = asString, ["__rawType"] = rawType, ["__count"] = n, ["__items"] = items };
                        }
                        var tvList = raw.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                        if (tvList != null)
                        {
                            var items = new List<object>();
                            int n = tvList.Count;
                            int take = Math.Min(n, Math.Max(0, maxListItems));
                            for (int i = 0; i < take; i++)
                            {
                                TypedValue item = null;
                                try { item = tvList[i]; } catch { }
                                items.Add(DescribeTypedValue(item, maxListItems, depth + 1));
                            }
                            return new Dictionary<string, object> { ["__type"] = asString, ["__rawType"] = rawType, ["__count"] = n, ["__items"] = items };
                        }
                    }
                }
                catch (Exception ex) { error = (error == null ? "" : error + "; ") + "cast: " + ex.GetType().Name + ": " + ex.Message; }
                // Secondary path: generic TryGet on TypedValue.
                try
                {
                    if (value.TryGet<Il2CppSystem.Collections.Generic.List<TypedValue>>(out var tl) && tl != null)
                    {
                        var items = new List<object>();
                        int n = tl.Count;
                        int take = Math.Min(n, Math.Max(0, maxListItems));
                        for (int i = 0; i < take; i++)
                        {
                            TypedValue item = null;
                            try { item = tl[i]; } catch { }
                            items.Add(DescribeTypedValue(item, maxListItems, depth + 1));
                        }
                        return new Dictionary<string, object> { ["__type"] = asString, ["__via"] = "TryGet", ["__count"] = n, ["__items"] = items };
                    }
                    if (value.TryGet<Il2CppSystem.Collections.Generic.List<int>>(out var il) && il != null)
                    {
                        var items = new List<object>();
                        int n = il.Count;
                        int take = Math.Min(n, Math.Max(0, maxListItems));
                        for (int i = 0; i < take; i++) items.Add(il[i]);
                        return new Dictionary<string, object> { ["__type"] = asString, ["__via"] = "TryGet", ["__count"] = n, ["__items"] = items };
                    }
                }
                catch (Exception ex) { error = (error == null ? "" : error + "; ") + "TryGet: " + ex.GetType().Name + ": " + ex.Message; }
                return new Dictionary<string, object> { ["__type"] = asString, ["__rawType"] = rawType, ["__itemsUnavailable"] = error ?? "raw object null or not a List<T>" };
            }
            return TypedValueToObject(value);
        }

        public static bool TryGetTypedValueList(TypedValue value, out Il2CppSystem.Collections.Generic.List<TypedValue> items, out string error)
        {
            items = null;
            error = null;
            if (value == null) { error = "value null"; return false; }
            try
            {
                var raw = value.Get() as Il2CppSystem.Object;
                if (raw != null)
                {
                    items = raw.TryCast<Il2CppSystem.Collections.Generic.List<TypedValue>>();
                    if (items != null) return true;
                }
            }
            catch (Exception ex) { error = "Get/cast: " + ex.GetType().Name + ": " + ex.Message; }
            try
            {
                if (value.TryGet<Il2CppSystem.Collections.Generic.List<TypedValue>>(out items) && items != null) return true;
            }
            catch (Exception ex) { error = (error == null ? "" : error + "; ") + "TryGet: " + ex.GetType().Name + ": " + ex.Message; }
            error = error ?? "not List<TypedValue>";
            return false;
        }

        public static bool TryGetIntList(TypedValue value, out Il2CppSystem.Collections.Generic.List<int> items, out string error)
        {
            items = null;
            error = null;
            if (value == null) { error = "value null"; return false; }
            try
            {
                var raw = value.Get() as Il2CppSystem.Object;
                if (raw != null)
                {
                    items = raw.TryCast<Il2CppSystem.Collections.Generic.List<int>>();
                    if (items != null) return true;
                }
            }
            catch (Exception ex) { error = "Get/cast: " + ex.GetType().Name + ": " + ex.Message; }
            try
            {
                if (value.TryGet<Il2CppSystem.Collections.Generic.List<int>>(out items) && items != null) return true;
            }
            catch (Exception ex) { error = (error == null ? "" : error + "; ") + "TryGet: " + ex.GetType().Name + ": " + ex.Message; }
            error = error ?? "not List<int>";
            return false;
        }

        private static object DescribeTypedValue(TypedValue item, int maxListItems, int depth)
        {
            if (item == null) return null;
            string tn = null;
            try { tn = item.DataType?.Name; } catch { }
            try { if (item.IsNull) return new Dictionary<string, object> { ["type"] = tn, ["isNull"] = true }; } catch { }
            if (!string.IsNullOrEmpty(tn) && tn.StartsWith("System.Collections.Generic.List`1[", StringComparison.Ordinal) && depth <= 2)
                return TypedValueToObjectDeep(item, maxListItems, depth);
            object scalar = TypedValueToObject(item);
            if (scalar != null && !(scalar is string s && (s.StartsWith("SI.", StringComparison.Ordinal) || s.StartsWith("FM.", StringComparison.Ordinal) || s.StartsWith("System.", StringComparison.Ordinal))))
                return new Dictionary<string, object> { ["type"] = tn, ["value"] = scalar };
            string asStr = null;
            try { asStr = item.AsString(); } catch { }
            string rawType = null;
            try { rawType = item.Get()?.GetType()?.FullName; } catch { }
            return new Dictionary<string, object> { ["type"] = tn, ["asString"] = asStr, ["rawType"] = rawType };
        }

        /// <summary>Reads a binding node's TypedValue including bounded list summaries.</summary>
        public static object ReadNodeValueDeep(IReadOnlyNode node, int maxListItems = 8)
        {
            if (node == null) return null;
            try { return TypedValueToObjectDeep(node.Value, maxListItems); } catch { return null; }
        }

        public static object AsPlainValue(string s)
        {
            s = CleanString(s);
            if (s == null) return null;
            if (bool.TryParse(s, out var b)) return b;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return double.IsFinite(d) ? (object)d : null;
            return s;
        }

        // ------------------------------------------------------------ path helpers

        public static IEnumerable<string> SplitPath(string path)
        {
            if (string.IsNullOrEmpty(path)) yield break;
            int start = 0;
            for (int i = 0; i <= path.Length; i++)
            {
                if (i == path.Length || path[i] == '.')
                {
                    if (i > start)
                    {
                        string seg = path.Substring(start, i - start);
                        if (seg.Length > 8 && seg.IndexOf('[') >= 0) seg = seg.Substring(0, seg.IndexOf('['));
                        if (seg.Length > 0) yield return seg;
                    }
                    start = i + 1;
                }
            }
        }

        /// <summary>Builds a dot path from root to node by walking IReadOnlyNode.Parent names.</summary>
        public static string BuildPath(IReadOnlyNode node, IReadOnlyNode root)
        {
            if (node == null) return null;
            try
            {
                var parts = new List<string>(10);
                var current = node;
                var guard = 0;
                while (current != null && guard++ < 64)
                {
                    if (root != null && SameNode(current, root)) break;
                    string name = null;
                    try { name = current.Name; } catch { }
                    if (!string.IsNullOrEmpty(name)) parts.Add(name);
                    current = current.Parent;
                }
                if (parts.Count == 0) return null;
                parts.Reverse();
                return string.Join(".", parts);
            }
            catch { return null; }
        }

        public static bool SameNode(IReadOnlyNode a, IReadOnlyNode b)
        {
            if (a == null || b == null) return false;
            try
            {
                if (ReferenceEquals(a, b)) return true;
                return a.Pointer == b.Pointer;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------ probe dump

        public static Dictionary<string, object> ProbeBindingTree(int maxDepth, int maxNodes = 4000, string pathContains = null)
        {
            var result = new Dictionary<string, object>();
            var bindings = FindSubsystem();
            if (bindings == null)
            {
                result["bindingsFound"] = false;
                result["error"] = "BindingSubsystem not found";
                return result;
            }
            result["bindingsFound"] = true;
            var root = RootNode(bindings);
            if (root == null)
            {
                result["rootFound"] = false;
                return result;
            }
            maxDepth = Math.Max(1, Math.Min(maxDepth, 20));
            maxNodes = Math.Max(1, Math.Min(maxNodes, 30000));
            var nodes = new List<object>();
            bool truncated = false;
            int visited = 0;
            string filter = string.IsNullOrWhiteSpace(pathContains) ? null : pathContains.Trim();
            try
            {
                var stack = new Stack<(IReadOnlyNode node, int depth, string parentPath)>();
                var first = root.FirstChild;
                var siblings = new List<IReadOnlyNode>();
                var guard = 0;
                while (first != null && guard++ < 20000)
                {
                    siblings.Add(first);
                    try { first = first.NextSibling; } catch { break; }
                }
                for (int i = siblings.Count - 1; i >= 0; i--)
                    stack.Push((siblings[i], 1, ""));
                while (stack.Count > 0)
                {
                    if (visited++ > 500000) { truncated = true; break; }
                    var (node, depth, parentPath) = stack.Pop();
                    if (node == null) continue;
                    string name = "";
                    string path = parentPath;
                    int childCount = 0;
                    try { name = node.Name ?? ""; } catch { }
                    if (!string.IsNullOrEmpty(name)) path = string.IsNullOrEmpty(parentPath) ? name : parentPath + "." + name;
                    try { childCount = node.ChildCount; } catch { }
                    bool include = filter == null || path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (include)
                    {
                        if (nodes.Count >= maxNodes) { truncated = true; break; }
                        object value = null;
                        try { value = ReadNodeValue(node); } catch { }
                        var entry = new Dictionary<string, object>
                        {
                            ["path"] = path,
                            ["name"] = name,
                            ["depth"] = depth,
                            ["childCount"] = childCount
                        };
                        if (value != null)
                        {
                            if (value is string sv)
                                entry["value"] = sv.Length > 160 ? sv.Substring(0, 160) : sv;
                            else
                                entry["value"] = value;
                        }
                        nodes.Add(entry);
                    }
                    if (depth >= maxDepth) continue;
                    var children = new List<IReadOnlyNode>();
                    try
                    {
                        var child = node.FirstChild;
                        var cg = 0;
                        while (child != null && cg++ < 512)
                        {
                            children.Add(child);
                            try { child = child.NextSibling; } catch { break; }
                        }
                    }
                    catch { }
                    for (int i = children.Count - 1; i >= 0; i--)
                        stack.Push((children[i], depth + 1, path));
                }
            }
            catch (Exception ex)
            {
                result["error"] = ex.GetType().Name + ": " + ex.Message;
            }
            result["rootName"] = SafeName(root);
            result["maxDepth"] = maxDepth;
            result["maxNodes"] = maxNodes;
            result["pathContains"] = filter;
            result["visited"] = visited;
            result["nodeCount"] = nodes.Count;
            result["truncated"] = truncated;
            result["nodes"] = nodes;
            return result;
        }

        private static string SafeName(IReadOnlyNode node)
        {
            try { return node?.Name ?? ""; } catch { return ""; }
        }

        /// <summary>
        /// Resolves a streamed-list row's binding context directly from the binding tree:
        /// list.Items.&lt;index&gt; -> ... -> parent with a materialized `binding` PersonReference child.
        /// Returns the parent context scope path and the PersonReference path.
        /// </summary>
        public static bool TryResolveListRowScope(BindingSubsystem bindings, IReadOnlyNode root, string listPath, int rowIndex,
            out string scopePath, out string personPath)
        {
            scopePath = null;
            personPath = null;
            if (bindings == null || root == null || string.IsNullOrEmpty(listPath) || rowIndex < 0) return false;
            try
            {
                var listNode = ReadExistingNode(root, listPath);
                if (listNode == null) return false;
                var items = FindChild(listNode, "Items") ?? listNode;
                bool hexNames = false;
                try
                {
                    var scan = items.FirstChild;
                    int g = 0;
                    while (scan != null && g++ < 64)
                    {
                        string sn = SafeName(scan);
                        for (int ci = 0; ci < sn.Length; ci++)
                        {
                            char ch = sn[ci];
                            if ((ch >= 'A' && ch <= 'F') || (ch >= 'a' && ch <= 'f')) { hexNames = true; break; }
                        }
                        if (hexNames) break;
                        try { scan = scan.NextSibling; } catch { break; }
                    }
                }
                catch { }
                string dec = rowIndex.ToString(CultureInfo.InvariantCulture);
                string hex = rowIndex.ToString("X", CultureInfo.InvariantCulture);
                var itemNode = hexNames
                    ? (FindChild(items, hex) ?? FindChild(items, dec))
                    : (FindChild(items, dec) ?? FindChild(items, hex));
                if (itemNode == null) return false;

                string bestScope = null;
                string bestPerson = null;
                int bestChildren = -1;
                var queue = new Queue<(IReadOnlyNode node, string path, int depth)>();
                string rootPath = BuildPath(itemNode, root) ?? "";
                queue.Enqueue((itemNode, rootPath, 0));
                int visited = 0;
                while (queue.Count > 0 && visited++ < 800)
                {
                    var (node, path, depth) = queue.Dequeue();
                    if (node == null) continue;
                    // Row contexts appear as `binding` (Tactic/Competition tables) or
                    // `Person` (PlayerTable/PlayerSearch tables). Both are PersonReference nodes.
                    for (int ci = 0; ci < 2; ci++)
                    {
                        string childName = ci == 0 ? "binding" : "Person";
                        var personChild = FindChild(node, childName);
                        if (personChild == null) continue;
                        string pv = null;
                        try { pv = ReadNodeValue(personChild) as string; } catch { }
                        if (pv == null || pv.IndexOf("PersonReference", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        int cc = SafeChildCount(personChild);
                        int score;
                        if (childName == "binding" && cc >= 3) score = 1000 + cc;
                        else if (childName == "Person") score = 800 + cc;
                        else if (childName == "binding") score = 500 + cc;
                        else score = 100;
                        if (score > bestChildren)
                        {
                            bestChildren = score;
                            bestScope = path;
                            bestPerson = BuildPath(personChild, root);
                            if (string.IsNullOrEmpty(bestPerson) && !string.IsNullOrEmpty(path))
                                bestPerson = path + "." + SafeName(personChild);
                        }
                    }
                    if (depth >= 6) continue;
                    try
                    {
                        var child = node.FirstChild;
                        int guard = 0;
                        while (child != null && guard++ < 128)
                        {
                            string cn = SafeName(child);
                            string cp = string.IsNullOrEmpty(cn) ? path : (string.IsNullOrEmpty(path) ? cn : path + "." + cn);
                            queue.Enqueue((child, cp, depth + 1));
                            try { child = child.NextSibling; } catch { break; }
                        }
                    }
                    catch { }
                }
                if (bestScope == null || bestPerson == null) return false;
                scopePath = bestScope;
                personPath = bestPerson;
                return true;
            }
            catch { return false; }
        }

        /// <summary>Targeted main-thread probe of the binding nodes exposed by a single materialized row element.</summary>
        public static Dictionary<string, object> ProbeElementScopes(BindingSubsystem bindings, IReadOnlyNode root, UnityEngine.UIElements.VisualElement rowElement, int maxElements = 80, int maxDepth = 5)
        {
            var result = new Dictionary<string, object>();
            if (bindings == null || root == null || rowElement == null)
            {
                result["error"] = "missing bindings/root/row";
                return result;
            }
            var seenPaths = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            int visited = 0;
            try
            {
                var queue = new Queue<(UnityEngine.UIElements.VisualElement el, int depth)>();
                queue.Enqueue((rowElement, 0));
                while (queue.Count > 0 && visited++ < maxElements)
                {
                    var (el, depth) = queue.Dequeue();
                    if (el == null) continue;
                    try
                    {
                        var key = BindingUtils.GetViewKey(el);
                        var node = bindings.GetNode(ref key);
                        if (node != null)
                        {
                            string path = BuildPath(node, root) ?? "";
                            string nodeName = SafeName(node);
                            if (!seenPaths.TryGetValue(path + "|" + nodeName, out var entry))
                            {
                                entry = new Dictionary<string, object>
                                {
                                    ["path"] = path,
                                    ["nodeName"] = nodeName,
                                    ["value"] = ReadNodeValue(node),
                                    ["childNames"] = ChildNames(node, 40),
                                    ["childCount"] = SafeChildCount(node),
                                    ["examples"] = new List<string>()
                                };
                                seenPaths[path + "|" + nodeName] = entry;
                            }
                            string ex = SafeElementName(el);
                            var list = entry["examples"] as List<string>;
                            if (list != null && list.Count < 4 && !list.Contains(ex)) list.Add(ex);
                        }
                    }
                    catch { }
                    if (depth >= maxDepth) continue;
                    try
                    {
                        int count = el.childCount;
                        for (int i = 0; i < count; i++)
                        {
                            UnityEngine.UIElements.VisualElement child = null;
                            try { child = el.ElementAt(i); } catch { }
                            if (child != null) queue.Enqueue((child, depth + 1));
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                result["error"] = ex.GetType().Name + ": " + ex.Message;
            }
            result["visitedElements"] = visited;
            result["distinctNodes"] = new List<object>(seenPaths.Values);
            return result;
        }

        private static int SafeChildCount(IReadOnlyNode node)
        {
            try { return node.ChildCount; } catch { return 0; }
        }

        private static string SafeElementName(UnityEngine.UIElements.VisualElement el)
        {
            try
            {
                string type = el.GetType()?.Name ?? "";
                string name = el.name ?? "";
                return string.IsNullOrEmpty(name) ? type : type + "#" + name;
            }
            catch { return ""; }
        }

        public static string ChildNames(IReadOnlyNode node, int limit = 128)
        {
            if (node == null) return "";
            var names = new List<string>();
            try
            {
                var child = node.FirstChild;
                var guard = 0;
                while (child != null && names.Count < limit && guard++ < 1024)
                {
                    try { names.Add(child.Name ?? ""); } catch { }
                    try { child = child.NextSibling; } catch { break; }
                }
            }
            catch { }
            return string.Join(",", names);
        }
    }

    internal sealed class BindingFieldSpec
    {
        public string Key;
        public string Path;
    }

    /// <summary>
    /// One scratch-context query. Start() creates nodes/binds, Poll() reads on
    /// successive Update frames until all fields fill or the deadline passes,
    /// after which cleanup removes every node it created (children first).
    /// Must only be used on the Unity main thread.
    /// </summary>
    internal sealed class BindingScopeQuery
    {
        private static int _seq;

        private sealed class BoundField
        {
            public string Key;
            public string Path;
            public Bindings.Key BindingKey;
            public object Value;
            public bool Bound;
        }

        private BindingSubsystem _bindings;
        private Bindings.ValueChangedCallback _noop;
        private Bindings.Key _rootKey;
        private Bindings.Key _aliasKey;
        private bool _hasRoot;
        private bool _hasAlias;
        private readonly List<Bindings.Key> _constKeys = new List<Bindings.Key>();
        private readonly List<BoundField> _fields = new List<BoundField>();
        private readonly List<string> _createdPaths = new List<string>();
        private bool _cleaned;

        public string Name = "";
        public bool Started;
        public bool Done;
        public bool Success;
        public string Error;
        public DateTime DeadlineUtc;
        /// <summary>Finish early once at least one value is filled and no new value arrives for this many ms. 0 disables.</summary>
        public int StallMs = 250;
        /// <summary>Diagnostic: enumerate List&lt;T&gt; TypedValues instead of returning their type name.</summary>
        public bool DeepValues;
        public int MaxListItems = 8;
        /// <summary>When true, holding all fields filled does not finish/cleanup the query; caller cancels.</summary>
        public bool KeepAlive;
        public string RootPath => Name;
        public BindingSubsystem Subsystem => _bindings;

        public IReadOnlyNode GetFieldNode(string key)
        {
            if (!Started || _cleaned || string.IsNullOrEmpty(key)) return null;
            try
            {
                foreach (var bf in _fields)
                {
                    if (!bf.Bound || !string.Equals(bf.Key, key, StringComparison.Ordinal)) continue;
                    var k = bf.BindingKey;
                    return _bindings.GetNode(ref k);
                }
            }
            catch { }
            return null;
        }
        private int _lastFilled;
        private DateTime _lastChangeUtc;
        public readonly Dictionary<string, object> Values = new Dictionary<string, object>();
        public readonly List<string> Unfilled = new List<string>();

        public bool Start(BindingSubsystem bindings, string aliasSource, string aliasName,
            Dictionary<string, object> contexts, IList<BindingFieldSpec> fields, int timeoutMs)
        {
            _bindings = bindings;
            if (_bindings == null)
            {
                Error = "BindingSubsystem not found";
                Done = true;
                return false;
            }
            try
            {
                _noop = BindingQuery.NoopFor(_bindings);
                int seq = Interlocked.Increment(ref _seq);
                Name = "fm27exp" + seq + "_" + (seq & 0xFF);
                DeadlineUtc = DateTime.UtcNow.AddMilliseconds(Math.Max(50, timeoutMs));
                var rootSpan = Il2CppSystem.MemoryExtensions.AsSpan(Name);
                _rootKey = _bindings.Create(ref rootSpan, Bindings.NodeFlags.None);
                _hasRoot = true;

                if (contexts != null)
                {
                    foreach (var kv in contexts)
                    {
                        string p = Name + "." + kv.Key;
                        var span = Il2CppSystem.MemoryExtensions.AsSpan(p);
                        TypedValue tv;
                        if (kv.Value is bool bv) tv = TypedValue.Create(bv);
                        else if (kv.Value is int iv) tv = TypedValue.Create(iv);
                        else if (kv.Value is string sv) tv = TypedValue.Create(sv);
                        else if (kv.Value is float fv) tv = TypedValue.Create(fv);
                        else if (kv.Value is long lv) tv = TypedValue.Create(lv);
                        else if (kv.Value is TypedValue incomingTv) tv = TypedValue.CreateCopyFrom(incomingTv);
                        else tv = TypedValue.Create(Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "");
                        var k = _bindings.Set(ref span, tv, Bindings.NodeFlags.None, Bindings.SetFlags.UpdateHandler);
                        _constKeys.Add(k);
                        _createdPaths.Add(p);
                    }
                }

                if (!string.IsNullOrEmpty(aliasSource) && !string.IsNullOrEmpty(aliasName))
                {
                    var sourceSpan = Il2CppSystem.MemoryExtensions.AsSpan(aliasSource);
                    var sourceKey = Bindings.MakeKey(ref sourceSpan);
                    string ap = Name + "." + aliasName;
                    var aliasSpan = Il2CppSystem.MemoryExtensions.AsSpan(ap);
                    _aliasKey = _bindings.SetAlias(ref aliasSpan, sourceKey, Bindings.NodeFlags.None);
                    _hasAlias = true;
                    _createdPaths.Add(ap);
                }

                if (fields != null)
                {
                    foreach (var f in fields)
                    {
                        if (f == null || string.IsNullOrEmpty(f.Key)) continue;
                        var bf = new BoundField { Key = f.Key, Path = f.Path ?? "" };
                        _fields.Add(bf);
                        try
                        {
                            string full = Name + "." + bf.Path;
                            var span = Il2CppSystem.MemoryExtensions.AsSpan(full);
                            if (_noop != null)
                                bf.BindingKey = _bindings.Bind(ref span, _bindings, _noop);
                            else
                                bf.BindingKey = _bindings.Create(ref span, Bindings.NodeFlags.None);
                            bf.Bound = true;
                            _createdPaths.Add(full);
                        }
                        catch (Exception ex)
                        {
                            bf.Bound = false;
                            if (Error == null) Error = "bind " + bf.Path + ": " + ex.GetType().Name + ": " + ex.Message;
                        }
                    }
                }
                Started = true;
                _lastFilled = 0;
                _lastChangeUtc = DateTime.UtcNow;
                Poll();
                return true;
            }
            catch (Exception ex)
            {
                Error = ex.GetType().Name + ": " + ex.Message;
                Started = true;
                Done = true;
                Success = false;
                PlainLog.Warn("binding", "query start failed name=" + Name + " err=" + Error);
                Cleanup();
                return false;
            }
        }

        public void Poll()
        {
            if (!Started || Done || _cleaned) return;
            try
            {
                int filled = 0;
                foreach (var bf in _fields)
                {
                    if (bf.Value == null && bf.Bound)
                    {
                        try
                        {
                            var node = _bindings.GetNode(ref bf.BindingKey);
                            object v = DeepValues ? BindingQuery.ReadNodeValueDeep(node, MaxListItems) : BindingQuery.ReadNodeValue(node);
                            if (v != null)
                            {
                                bf.Value = v;
                                // Publish once on first fill instead of rewriting the same entry every poll.
                                Values[bf.Key] = v;
                            }
                        }
                        catch { }
                    }
                    if (bf.Value != null) filled++;
                }
                if (filled != _lastFilled)
                {
                    _lastFilled = filled;
                    _lastChangeUtc = DateTime.UtcNow;
                }
                if (filled >= _fields.Count && !KeepAlive)
                {
                    Finish(filled > 0);
                    return;
                }
                var now = DateTime.UtcNow;
                if (now >= DeadlineUtc ||
                    (StallMs > 0 && _lastFilled > 0 && (now - _lastChangeUtc).TotalMilliseconds >= StallMs))
                {
                    // Most rows have intentionally blank optional fields; settle after values stop arriving
                    // instead of holding the main thread/pump for the full deadline.
                    Finish(filled > 0);
                }
            }
            catch (Exception ex)
            {
                Error = Error ?? ex.GetType().Name + ": " + ex.Message;
                Finish(Values.Count > 0);
            }
        }

        private void Finish(bool success)
        {
            if (Done) { Cleanup(); return; }
            Unfilled.Clear();
            foreach (var bf in _fields)
            {
                if (bf.Value == null) Unfilled.Add(bf.Key);
                else Values[bf.Key] = bf.Value;
            }
            Success = success && Error == null;
            Done = true;
            Cleanup();
        }

        public void Cancel()
        {
            if (!Done)
            {
                Done = true;
                Success = false;
            }
            Cleanup();
        }

        public void Cleanup()
        {
            if (_cleaned) return;
            _cleaned = true;
            var bindings = _bindings;
            if (bindings == null) return;
            try
            {
                var cb = _noop;
                if (cb != null)
                {
                    foreach (var bf in _fields)
                    {
                        if (!bf.Bound) continue;
                        try
                        {
                            var key = bf.BindingKey;
                            bindings.Unbind(ref key, cb);
                        }
                        catch { }
                    }
                }
                // Remove leaf keys then wrapper nodes (children -> parent), then root.
                for (int i = _fields.Count - 1; i >= 0; i--)
                {
                    var bf = _fields[i];
                    if (!bf.Bound) continue;
                    try { var key = bf.BindingKey; bindings.Remove(ref key); } catch { }
                }
                for (int i = _constKeys.Count - 1; i >= 0; i--)
                {
                    try { var key = _constKeys[i]; bindings.Remove(ref key); } catch { }
                }
                if (_hasAlias)
                {
                    try { var key = _aliasKey; bindings.Remove(ref key); } catch { }
                }
                if (_hasRoot)
                {
                    try { var key = _rootKey; bindings.Remove(ref key); } catch { }
                }
            }
            catch (Exception ex)
            {
                PlainLog.Warn("binding", "cleanup failed name=" + Name + ": " + ex.Message);
            }
        }
    }

    internal static class GameContextReader
    {
        private static readonly string[] DatePaths =
        {
            "game.CurrentGameDate", "game.CurrentGameDay",
            "Game.Date", "Game.CurrentDate", "Game.GameDate", "Game.Date.Current",
            "World.Date", "Global.GameDate", "Human.GameDate", "Human.Team.GameDate", "Date"
        };

        private static readonly string[] SaveNamePaths =
        {
            "Game.SaveName", "Game.SaveDisplayName", "Game.SaveGameName", "Save.Name", "Global.SaveName"
        };

        public static string ReadGameDate(IReadOnlyNode root, out string source)
        {
            foreach (var path in DatePaths)
            {
                object v = BindingQuery.ReadExistingValue(root, path);
                if (v == null) continue;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture);
                string normalized = NormalizeDate(s);
                if (!string.IsNullOrEmpty(normalized))
                {
                    source = "binding:" + path;
                    return normalized;
                }
            }
            source = "utc-fallback";
            return DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static string NormalizeDate(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            raw = raw.Trim();
            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dt))
                return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return raw.Length <= 32 ? raw : raw.Substring(0, 32);
        }

        public static SaveInfo ReadSave(IReadOnlyNode root, out string source)
        {
            foreach (var path in SaveNamePaths)
            {
                object v = BindingQuery.ReadExistingValue(root, path);
                if (v == null) continue;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim();
                if (!string.IsNullOrEmpty(s))
                {
                    source = "binding:" + path;
                    return new SaveInfo { Key = s, Name = s };
                }
            }
            // Fallback: use the most recently written .fm save file in the configured saves folder.
            try
            {
                string folder = null;
                foreach (var p in new[] { "app.DefaultSaveParams.SelectedFolderName", "Game.SaveFolder", "app.SaveFolder" })
                {
                    object v = BindingQuery.ReadExistingValue(root, p);
                    if (v is string s && !string.IsNullOrWhiteSpace(s)) { folder = s.Trim(); break; }
                }
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                {
                    FileInfo newest = null;
                    foreach (var file in Directory.EnumerateFiles(folder, "*.fm"))
                    {
                        var fi = new FileInfo(file);
                        if (fi.Name.IndexOf("overwrite backup", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (newest == null || fi.LastWriteTimeUtc > newest.LastWriteTimeUtc) newest = fi;
                    }
                    if (newest != null)
                    {
                        string name = Path.GetFileNameWithoutExtension(newest.Name)?.Trim();
                        if (!string.IsNullOrEmpty(name))
                        {
                            source = "latest-save-file:" + newest.FullName;
                            return new SaveInfo { Key = StoragePaths.Sanitize(name), Name = name };
                        }
                    }
                }
            }
            catch { }
            source = "default";
            return new SaveInfo { Key = "default", Name = "unknown" };
        }
    }
}
