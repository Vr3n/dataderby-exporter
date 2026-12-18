using System;
using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// Converts arbitrary captured values into JSON/CSV/XLSX-safe scalars:
    /// null, string, bool, long or double. Never returns a JsonElement.
    /// </summary>
    public static class ValueNormalizer
    {
        public static object? Normalize(object? value)
        {
            if (value == null || value is DBNull) return null;

            if (value is JsonElement element)
                return NormalizeJsonElement(element);

            if (value is JsonDocument document)
                return NormalizeJsonElement(document.RootElement);

            if (value is System.Text.Json.Nodes.JsonNode node)
            {
                using var doc = JsonDocument.Parse(node.ToJsonString());
                return NormalizeJsonElement(doc.RootElement);
            }

            if (value is string s) return s;
            if (value is bool b) return b;
            if (value is char c) return c.ToString();

            if (value is DateTime dt)
            {
                var utc = dt.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                    : dt.ToUniversalTime();
                return utc.ToString("O", CultureInfo.InvariantCulture);
            }

            if (value is DateTimeOffset dto)
                return dto.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

            if (value is Enum) return value.ToString();

            if (value is double d) return double.IsFinite(d) ? d : null;
            if (value is float f) return float.IsFinite(f) ? (double)f : null;
            if (value is decimal dec) return (double)dec;
            if (value is Half half)
            {
                double hd = (double)half;
                return double.IsFinite(hd) ? hd : null;
            }

            if (value is sbyte or byte or short or ushort or int or uint or long)
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (value is ulong ul)
                return ul <= long.MaxValue ? (object)(long)ul : (double)ul;

            if (value is Guid || value is Uri || value is TimeSpan)
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

            if (value is byte[] bytes) return Convert.ToBase64String(bytes);

            // Dictionaries and sequences are not scalar, but Normalize must never
            // leak an arbitrary object: serialize them as compact JSON text.
            if (value is IDictionary || IsNonStringEnumerable(value))
            {
                var normalized = JsonUtil.NormalizeObject(value);
                return JsonUtil.Serialize(normalized);
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        private static object? NormalizeJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Undefined:
                case JsonValueKind.Null:
                    return null;
                case JsonValueKind.String:
                    return element.GetString();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    if (element.TryGetInt64(out var l)) return l;
                    if (element.TryGetDouble(out var d))
                        return double.IsFinite(d) ? d : null;
                    if (element.TryGetDecimal(out var dec))
                    {
                        double dd = (double)dec;
                        return double.IsFinite(dd) ? dd : null;
                    }
                    return element.GetRawText();
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    return JsonUtil.Serialize(JsonUtil.NormalizeObject(element));
                default:
                    return null;
            }
        }

        private static bool IsNonStringEnumerable(object value)
        {
            return value is IEnumerable && !(value is string);
        }

        /// <summary>Invariant-canonical string for a normalized scalar.</summary>
        internal static string ToInvariantString(object? normalized)
        {
            switch (normalized)
            {
                case null:
                    return "";
                case string s:
                    return s;
                case bool b:
                    return b ? "True" : "False";
                case long l:
                    return l.ToString(CultureInfo.InvariantCulture);
                case double d:
                    return d.ToString("R", CultureInfo.InvariantCulture);
                default:
                    return Convert.ToString(normalized, CultureInfo.InvariantCulture) ?? "";
            }
        }
    }
}
