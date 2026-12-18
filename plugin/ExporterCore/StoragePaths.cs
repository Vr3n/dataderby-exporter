using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DataDerby.Exporter.Core
{
    /// <summary>Default storage locations and Windows-safe path component sanitization.</summary>
    public static class StoragePaths
    {
        private const int MaxComponentLength = 64;

        private static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>
        /// Documents\Sports Interactive\Football Manager 27\dataderby — the clean
        /// CSV-only export root. Never points into the game install.
        /// </summary>
        public static string DefaultRoot()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(documents))
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                documents = string.IsNullOrWhiteSpace(profile)
                    ? Environment.CurrentDirectory
                    : Path.Combine(profile, "Documents");
            }
            string root = Path.Combine(documents, "Sports Interactive", "Football Manager 27", "dataderby");
            try { return Path.GetFullPath(root); }
            catch { return root; }
        }

        /// <summary>
        /// Per-user internal runtime folder for command spool, results and logs (not exports).
        /// Uses DATADERBY_EXPORTER_DIR when set (canonicalized, quotes/controls stripped), else
        /// the per-user LocalApplicationData fallback.
        /// </summary>
        public static string DefaultRuntimeRoot()
        {
            string env = Environment.GetEnvironmentVariable("DATADERBY_EXPORTER_DIR") ?? "";
            string cleaned = CleanEnvironmentPath(env);
            if (cleaned.Length > 0)
            {
                try { return Path.GetFullPath(cleaned); }
                catch { /* invalid override: fail safe to the local default */ }
            }
            return DefaultLocalRuntimeRoot();
        }

        /// <summary>Built-in per-user runtime root ignoring DATADERBY_EXPORTER_DIR.</summary>
        public static string DefaultLocalRuntimeRoot()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string path = string.IsNullOrWhiteSpace(local)
                ? Path.Combine(Path.GetTempPath(), "dataderby-exporter")
                : Path.Combine(local, "dataderby-exporter");
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private static string CleanEnvironmentPath(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            foreach (char ch in raw.Trim())
            {
                if (char.IsControl(ch)) continue;
                sb.Append(ch);
            }
            string value = sb.ToString().Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[value.Length - 1] == '"') ||
                 (value[0] == '\'' && value[value.Length - 1] == '\'')))
            {
                value = value.Substring(1, value.Length - 2).Trim();
            }
            return value;
        }

        /// <summary>&lt;root&gt;/&lt;Sanitize(saveKey)&gt; — root is the dataderby export folder.</summary>
        public static string SaveRoot(string root, string saveKey)
        {
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("Storage root is required.", nameof(root));
            return Path.Combine(root, Sanitize(saveKey));
        }

        /// <summary>
        /// Produces a safe Windows path component: invalid characters and
        /// whitespace runs collapse to '_', trailing dots/spaces are trimmed,
        /// reserved device names are prefixed, output is at most 64 characters,
        /// and empty/all-invalid input falls back to a deterministic hash.
        /// </summary>
        public static string Sanitize(string value)
        {
            string input = value ?? "";
            var sb = new StringBuilder(input.Length);
            bool lastInvalid = false;

            foreach (char ch in input.Trim())
            {
                bool invalid = char.IsControl(ch) || ch < 0x20 ||
                               "<>:\"/\\|?*".IndexOf(ch) >= 0 || char.IsWhiteSpace(ch);
                if (invalid)
                {
                    if (!lastInvalid && sb.Length > 0) sb.Append('_');
                    lastInvalid = true;
                }
                else
                {
                    sb.Append(ch);
                    lastInvalid = false;
                }
            }

            // Collapse repeated underscores and trim characters Windows dislikes
            // at the end of a file or directory name.
            var collapsed = new StringBuilder(sb.Length);
            bool prevUnderscore = false;
            foreach (char ch in sb.ToString())
            {
                if (ch == '_')
                {
                    if (prevUnderscore) continue;
                    prevUnderscore = true;
                }
                else
                {
                    prevUnderscore = false;
                }
                collapsed.Append(ch);
            }

            string result = collapsed.ToString().Trim(' ', '.', '_');
            if (result.Length == 0 || result == "." || result == "..")
                return "x_" + ShortHash(input, 12);

            string deviceStem = result;
            int dot = deviceStem.IndexOf('.');
            if (dot >= 0) deviceStem = deviceStem.Substring(0, dot);
            if (ReservedDeviceNames.Contains(deviceStem.Trim()))
                result = "_" + result;

            if (result.Length > MaxComponentLength)
            {
                string hash = ShortHash(input, 8);
                int keep = MaxComponentLength - 1 - hash.Length; // 55 + '_' + 8 = 64
                string head = result.Substring(0, keep).TrimEnd(' ', '.', '_');
                if (head.Length == 0) head = "x";
                result = head + "_" + hash;
            }

            return result;
        }

        internal static string ShortHash(string value, int hexLength)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""));
            var hex = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            if (hexLength <= 0) return "";
            if (hexLength > hex.Length) hexLength = hex.Length;
            return hex.ToString(0, hexLength);
        }
    }
}
