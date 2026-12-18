using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// RFC 4180 CSV writer: UTF-8 with BOM, CRLF line endings, invariant culture,
    /// dot decimals, True/False booleans, missing values as empty fields, and
    /// atomic replacement through <see cref="AtomicFile"/>.
    /// </summary>
    public static class CsvWriter
    {
        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>
        /// Writes a CSV atomically and returns the actual path written. Never
        /// publishes a timestamped sibling fallback: if the destination is locked
        /// this throws <see cref="IOException"/> so the worker reports WRITE_FAILED.
        /// </summary>
        public static string Write(
            string path,
            IReadOnlyList<FieldDescriptor> fields,
            IReadOnlyList<Dictionary<string, object?>> rows)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("CSV path is required.", nameof(path));
            if (fields == null) throw new ArgumentNullException(nameof(fields));
            if (rows == null) throw new ArgumentNullException(nameof(rows));

            return WriteStreaming(path, fields, rows, normalizeAndCleanStrings: false, skipNullRows: false, caseInsensitiveFallback: true, out _);
        }

        /// <summary>
        /// Internal streaming entry point used by DerbyCsvWriter. Rows are
        /// formatted as they are enumerated, avoiding a second materialized
        /// dictionary per row while keeping identical CSV output.
        /// </summary>
        internal static string WriteStreaming(
            string path,
            IReadOnlyList<FieldDescriptor> fields,
            IEnumerable<Dictionary<string, object?>> rows,
            bool normalizeAndCleanStrings,
            bool skipNullRows,
            bool caseInsensitiveFallback,
            out int rowsWritten)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("CSV path is required.", nameof(path));
            if (fields == null) throw new ArgumentNullException(nameof(fields));
            if (rows == null) throw new ArgumentNullException(nameof(rows));

            int count = 0;
            var atomic = new AtomicFile(allowFallback: false);
            string written = atomic.Write(path, stream =>
            {
                count = WriteRowsToStream(stream, fields, rows, normalizeAndCleanStrings, skipNullRows, caseInsensitiveFallback);
            });
            rowsWritten = count;
            return written;
        }

        internal static void WriteToStream(
            Stream stream,
            IReadOnlyList<FieldDescriptor> fields,
            IReadOnlyList<Dictionary<string, object?>> rows)
        {
            WriteRowsToStream(stream, fields, rows, normalizeAndCleanStrings: false, skipNullRows: false, caseInsensitiveFallback: true);
        }

        private static int WriteRowsToStream(
            Stream stream,
            IReadOnlyList<FieldDescriptor> fields,
            IEnumerable<Dictionary<string, object?>> rows,
            bool normalizeAndCleanStrings,
            bool skipNullRows,
            bool caseInsensitiveFallback)
        {
            stream.Write(Utf8Bom, 0, Utf8Bom.Length);

            using var writer = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true);
            var buffer = new CharBuffer(writer, 64 * 1024);

            int fieldCount = fields.Count;
            // Header row: field keys, never display labels.
            for (int i = 0; i < fieldCount; i++)
            {
                if (i > 0) buffer.Append(',');
                AppendEscaped(buffer, fields[i]?.Key ?? "");
            }
            buffer.Append('\r');
            buffer.Append('\n');

            int rowsWritten = 0;
            foreach (var row in rows)
            {
                if (row == null && skipNullRows) continue;
                for (int c = 0; c < fieldCount; c++)
                {
                    if (c > 0) buffer.Append(',');
                    string key = fields[c]?.Key ?? "";
                    object? value = RowAccess.Get(row, key, caseInsensitiveFallback);
                    if (normalizeAndCleanStrings)
                        value = DerbyCsvWriter.PrepareSingleTableValue(value);
                    AppendFormattedValue(buffer, value);
                }
                buffer.Append('\r');
                buffer.Append('\n');
                rowsWritten++;
            }

            buffer.Flush();
            return rowsWritten;
        }

        internal static string FormatValue(object? value)
        {
            object? normalized = ValueNormalizer.Normalize(value);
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
                    if (!double.IsFinite(d)) return "";
                    double rounded = Math.Round(d, 2, MidpointRounding.AwayFromZero);
                    if (rounded == 0) rounded = 0; // avoid "-0.00"
                    return rounded.ToString("0.00", CultureInfo.InvariantCulture);
                default:
                    return Convert.ToString(normalized, CultureInfo.InvariantCulture) ?? "";
            }
        }

        internal static string Escape(string? field)
        {
            if (string.IsNullOrEmpty(field)) return "";
            bool needsQuotes = false;
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == ',' || ch == '"' || ch == '\r' || ch == '\n')
                {
                    needsQuotes = true;
                    break;
                }
            }

            // RFC 4180 does not require quoting for spaces, but quoting leading or
            // trailing whitespace protects it through tools that trim unquoted fields.
            if (!needsQuotes && field.Length > 0 &&
                (char.IsWhiteSpace(field[0]) || char.IsWhiteSpace(field[field.Length - 1])))
            {
                needsQuotes = true;
            }

            if (!needsQuotes) return field;

            var sb = new StringBuilder(field.Length + 8);
            AppendEscaped(sb, field);
            return sb.ToString();
        }

        private static void AppendFormattedValue(CharBuffer buffer, object? value)
        {
            if (value == null) return;
            if (value is string s)
            {
                AppendEscaped(buffer, s);
                return;
            }
            if (value is bool b)
            {
                buffer.Append(b ? "True" : "False");
                return;
            }
            if (value is long l)
            {
                AppendInt64(buffer, l);
                return;
            }
            if (value is double d)
            {
                AppendDouble(buffer, d);
                return;
            }
            if (value is int i)
            {
                AppendInt64(buffer, i);
                return;
            }

            object? normalized = ValueNormalizer.Normalize(value);
            switch (normalized)
            {
                case null:
                    return;
                case string ns:
                    AppendEscaped(buffer, ns);
                    return;
                case bool nb:
                    buffer.Append(nb ? "True" : "False");
                    return;
                case long nl:
                    AppendInt64(buffer, nl);
                    return;
                case double nd:
                    AppendDouble(buffer, nd);
                    return;
                default:
                    AppendEscaped(buffer, Convert.ToString(normalized, CultureInfo.InvariantCulture) ?? "");
                    return;
            }
        }

        private static void AppendInt64(CharBuffer buffer, long value)
        {
            Span<char> span = stackalloc char[20];
            if (value.TryFormat(span, out int written, default, CultureInfo.InvariantCulture))
                buffer.Append(span.Slice(0, written));
            else
                buffer.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        private static void AppendDouble(CharBuffer buffer, double d)
        {
            if (!double.IsFinite(d)) return;
            double rounded = Math.Round(d, 2, MidpointRounding.AwayFromZero);
            if (rounded == 0) rounded = 0; // avoid "-0.00"
            Span<char> span = stackalloc char[64];
            if (rounded.TryFormat(span, out int written, "0.00", CultureInfo.InvariantCulture))
                buffer.Append(span.Slice(0, written));
            else
                buffer.Append(rounded.ToString("0.00", CultureInfo.InvariantCulture));
        }

        private static void AppendEscaped(CharBuffer buffer, string? field)
        {
            if (string.IsNullOrEmpty(field)) return;

            bool needsQuotes = char.IsWhiteSpace(field[0]) || char.IsWhiteSpace(field[field.Length - 1]);
            if (!needsQuotes)
            {
                for (int i = 0; i < field.Length; i++)
                {
                    char ch = field[i];
                    if (ch == ',' || ch == '"' || ch == '\r' || ch == '\n')
                    {
                        needsQuotes = true;
                        break;
                    }
                }
            }

            if (!needsQuotes)
            {
                buffer.Append(field);
                return;
            }

            buffer.Append('"');
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == '"') buffer.Append('"');
                buffer.Append(ch);
            }
            buffer.Append('"');
        }

        private static void AppendEscaped(StringBuilder sb, string? field)
        {
            if (string.IsNullOrEmpty(field)) return;

            bool needsQuotes = false;
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == ',' || ch == '"' || ch == '\r' || ch == '\n')
                {
                    needsQuotes = true;
                    break;
                }
            }
            if (!needsQuotes && (char.IsWhiteSpace(field[0]) || char.IsWhiteSpace(field[field.Length - 1])))
                needsQuotes = true;

            if (!needsQuotes)
            {
                sb.Append(field);
                return;
            }

            sb.Append('"');
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == '"') sb.Append('"');
                sb.Append(ch);
            }
            sb.Append('"');
        }

        /// <summary>Reusable row buffer that writes chars to TextWriter without per-row strings.</summary>
        private sealed class CharBuffer
        {
            private readonly TextWriter _writer;
            private char[] _buffer;
            private int _pos;

            public CharBuffer(TextWriter writer, int capacity)
            {
                _writer = writer;
                _buffer = new char[capacity];
            }

            public void Append(char ch)
            {
                if (_pos == _buffer.Length) Flush();
                _buffer[_pos++] = ch;
            }

            public void Append(string value)
            {
                int length = value.Length;
                if (length == 0) return;
                if (length <= _buffer.Length - _pos)
                {
                    value.CopyTo(0, _buffer, _pos, length);
                    _pos += length;
                    return;
                }
                Flush();
                if (length >= _buffer.Length)
                {
                    _writer.Write(value);
                    return;
                }
                value.CopyTo(0, _buffer, 0, length);
                _pos = length;
            }

            public void Append(ReadOnlySpan<char> value)
            {
                int length = value.Length;
                if (length == 0) return;
                if (length <= _buffer.Length - _pos)
                {
                    value.CopyTo(_buffer.AsSpan(_pos, length));
                    _pos += length;
                    return;
                }
                Flush();
                if (length >= _buffer.Length)
                {
                    _writer.Write(value);
                    return;
                }
                value.CopyTo(_buffer.AsSpan(0, length));
                _pos = length;
            }

            public void Flush()
            {
                if (_pos == 0) return;
                _writer.Write(_buffer.AsSpan(0, _pos));
                _pos = 0;
            }
        }
    }

    /// <summary>Case-tolerant row lookup helper shared by writers.</summary>
    internal static class RowAccess
    {
        public static object? Get(Dictionary<string, object?>? row, string key)
        {
            return Get(row, key, caseInsensitiveFallback: true);
        }

        public static object? Get(Dictionary<string, object?>? row, string key, bool caseInsensitiveFallback)
        {
            if (row == null) return null;
            if (row.TryGetValue(key, out var value)) return value;
            if (!caseInsensitiveFallback) return null;

            // Fallback for callers that built rows with different casing. Only
            // reached on a miss, so the common path stays one dictionary lookup.
            foreach (var kv in row)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }
    }
}
