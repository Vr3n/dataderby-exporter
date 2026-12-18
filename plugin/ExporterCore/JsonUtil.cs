using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// Centralized System.Text.Json configuration. camelCase properties, numbers
    /// kept as long/double, NaN/Infinity written as null, and object-valued data
    /// normalized to plain JSON types (never JsonElement).
    /// </summary>
    public static class JsonUtil
    {
        public static JsonSerializerOptions Options { get; } = CreateOptions(indented: false);

        /// <summary>Same contract as <see cref="Options"/> but pretty-printed.</summary>
        public static JsonSerializerOptions IndentedOptions { get; } = CreateOptions(indented: true);

        private static JsonSerializerOptions CreateOptions(bool indented)
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DictionaryKeyPolicy = null,
                PropertyNameCaseInsensitive = true,
                WriteIndented = indented,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                MaxDepth = 128
            };
            options.Converters.Add(new FiniteDoubleConverter());
            options.Converters.Add(new FiniteFloatConverter());
            options.Converters.Add(new PlainObjectConverter());
            return options;
        }

        public static string Serialize<T>(T value)
        {
            return JsonSerializer.Serialize(value, Options);
        }

        public static string SerializeIndented<T>(T value)
        {
            return JsonSerializer.Serialize(value, IndentedOptions);
        }

        public static T Deserialize<T>(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("JSON payload is empty.", nameof(json));

            T? result = JsonSerializer.Deserialize<T>(json, Options);
            if (result is null)
                throw new JsonException("JSON payload deserialized to null.");
            return result;
        }

        /// <summary>
        /// Recursively converts dictionaries, sequences, JsonElements and arbitrary
        /// values into plain JSON-safe types: Dictionary&lt;string, object?&gt;,
        /// List&lt;object?&gt;, string, bool, long, double or null.
        /// </summary>
        public static object? NormalizeObject(object? value)
        {
            if (value == null || value is DBNull) return null;

            if (value is JsonElement element)
                return NormalizeJsonElement(element);

            if (value is JsonDocument document)
                return NormalizeJsonElement(document.RootElement);

            if (value is System.Text.Json.Nodes.JsonNode node)
            {
                using var parsed = JsonDocument.Parse(node.ToJsonString());
                return NormalizeJsonElement(parsed.RootElement);
            }

            if (value is string || value is bool) return value;

            if (value is IDictionary dictionary)
            {
                var result = new Dictionary<string, object?>();
                foreach (DictionaryEntry entry in dictionary)
                {
                    string key = entry.Key == null
                        ? ""
                        : Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "";
                    result[key] = NormalizeObject(entry.Value);
                }
                return result;
            }

            if (TryNormalizeReadOnlyDictionary(value, out var readOnlyResult))
                return readOnlyResult;

            if (value is IEnumerable sequence)
            {
                // byte[] is scalar-ish (base64) in ValueNormalizer.
                if (value is byte[] bytes) return ValueNormalizer.Normalize(bytes);

                var list = new List<object?>();
                foreach (var item in sequence)
                    list.Add(NormalizeObject(item));
                return list;
            }

            return ValueNormalizer.Normalize(value);
        }

        internal static object? NormalizeJsonElement(JsonElement element)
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
                    var dict = new Dictionary<string, object?>();
                    foreach (var property in element.EnumerateObject())
                        dict[property.Name] = NormalizeJsonElement(property.Value);
                    return dict;
                case JsonValueKind.Array:
                    var list = new List<object?>();
                    foreach (var item in element.EnumerateArray())
                        list.Add(NormalizeJsonElement(item));
                    return list;
                default:
                    return null;
            }
        }

        private static bool TryNormalizeReadOnlyDictionary(object value, out Dictionary<string, object?> result)
        {
            result = null!;
            if (value is string) return false;

            Type type = value.GetType();
            bool isDictionary = false;
            foreach (var iface in type.GetInterfaces())
            {
                if (!iface.IsGenericType) continue;
                var def = iface.GetGenericTypeDefinition();
                if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                {
                    isDictionary = true;
                    break;
                }
            }

            if (!isDictionary || !(value is IEnumerable enumerable)) return false;

            var dict = new Dictionary<string, object?>();
            foreach (var item in enumerable)
            {
                if (item == null) continue;
                Type itemType = item.GetType();
                if (!itemType.IsGenericType ||
                    itemType.GetGenericTypeDefinition() != typeof(KeyValuePair<,>))
                {
                    continue;
                }

                PropertyInfo? keyProp = itemType.GetProperty("Key");
                PropertyInfo? valueProp = itemType.GetProperty("Value");
                object? keyObj = keyProp?.GetValue(item);
                object? valObj = valueProp?.GetValue(item);
                string key = keyObj == null
                    ? ""
                    : Convert.ToString(keyObj, CultureInfo.InvariantCulture) ?? "";
                dict[key] = NormalizeObject(valObj);
            }

            result = dict;
            return true;
        }

        private sealed class FiniteDoubleConverter : JsonConverter<double>
        {
            public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.Number) return reader.GetDouble();
                if (reader.TokenType == JsonTokenType.String)
                {
                    string? s = reader.GetString();
                    if (s == "NaN") return double.NaN;
                    if (s == "Infinity") return double.PositiveInfinity;
                    if (s == "-Infinity") return double.NegativeInfinity;
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
                }
                throw new JsonException("Expected a number.");
            }

            public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
            {
                if (double.IsFinite(value)) writer.WriteNumberValue(value);
                else writer.WriteNullValue();
            }
        }

        private sealed class FiniteFloatConverter : JsonConverter<float>
        {
            public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.Number) return reader.GetSingle();
                if (reader.TokenType == JsonTokenType.String)
                {
                    string? s = reader.GetString();
                    if (s == "NaN") return float.NaN;
                    if (s == "Infinity") return float.PositiveInfinity;
                    if (s == "-Infinity") return float.NegativeInfinity;
                    if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return f;
                }
                throw new JsonException("Expected a number.");
            }

            public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
            {
                if (float.IsFinite(value)) writer.WriteNumberValue(value);
                else writer.WriteNullValue();
            }
        }

        /// <summary>
        /// Handles properties and dictionary values declared as object. Reads into
        /// plain CLR values (never JsonElement); writes normalized JSON values.
        /// </summary>
        private sealed class PlainObjectConverter : JsonConverter<object>
        {
            public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                return ReadValue(ref reader);
            }

            private static object? ReadValue(ref Utf8JsonReader reader)
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.Null:
                        return null;
                    case JsonTokenType.True:
                        return true;
                    case JsonTokenType.False:
                        return false;
                    case JsonTokenType.String:
                        return reader.GetString();
                    case JsonTokenType.Number:
                        if (reader.TryGetInt64(out var l)) return l;
                        if (reader.TryGetDouble(out var d))
                            return double.IsFinite(d) ? d : null;
                        if (reader.TryGetDecimal(out var dec))
                        {
                            double dd = (double)dec;
                            return double.IsFinite(dd) ? dd : null;
                        }
                        try
                        {
                            double fallback = reader.GetDouble();
                            return double.IsFinite(fallback) ? fallback : null;
                        }
                        catch (FormatException)
                        {
                            return null;
                        }
                    case JsonTokenType.StartObject:
                        var dict = new Dictionary<string, object?>();
                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndObject) break;
                            if (reader.TokenType != JsonTokenType.PropertyName)
                                throw new JsonException("Expected a property name.");
                            string name = reader.GetString() ?? "";
                            if (!reader.Read()) throw new JsonException("Unexpected end of JSON object.");
                            dict[name] = ReadValue(ref reader);
                        }
                        return dict;
                    case JsonTokenType.StartArray:
                        var list = new List<object?>();
                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndArray) break;
                            list.Add(ReadValue(ref reader));
                        }
                        return list;
                    default:
                        throw new JsonException($"Unsupported JSON token {reader.TokenType}.");
                }
            }

            public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
            {
                object? normalized = JsonUtil.NormalizeObject(value);
                WriteNormalized(writer, normalized);
            }

            private static void WriteNormalized(Utf8JsonWriter writer, object? value)
            {
                switch (value)
                {
                    case null:
                        writer.WriteNullValue();
                        break;
                    case string s:
                        writer.WriteStringValue(s);
                        break;
                    case bool b:
                        writer.WriteBooleanValue(b);
                        break;
                    case long l:
                        writer.WriteNumberValue(l);
                        break;
                    case double d:
                        if (double.IsFinite(d)) writer.WriteNumberValue(d);
                        else writer.WriteNullValue();
                        break;
                    case Dictionary<string, object?> dict:
                        writer.WriteStartObject();
                        foreach (var kv in dict)
                        {
                            writer.WritePropertyName(kv.Key);
                            WriteNormalized(writer, kv.Value);
                        }
                        writer.WriteEndObject();
                        break;
                    case List<object?> list:
                        writer.WriteStartArray();
                        foreach (var item in list) WriteNormalized(writer, item);
                        writer.WriteEndArray();
                        break;
                    default:
                        // NormalizeObject only emits the cases above, but stay fail-safe.
                        object? fallback = ValueNormalizer.Normalize(value);
                        if (fallback is string fs) writer.WriteStringValue(fs);
                        else if (fallback is bool fb) writer.WriteBooleanValue(fb);
                        else if (fallback is long fl) writer.WriteNumberValue(fl);
                        else if (fallback is double fd && double.IsFinite(fd)) writer.WriteNumberValue(fd);
                        else writer.WriteNullValue();
                        break;
                }
            }
        }
    }
}
