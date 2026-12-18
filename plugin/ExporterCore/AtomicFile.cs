using System;
using System.IO;

namespace DataDerby.Exporter.Core
{
    /// <summary>
    /// Writes a file through a sibling temp file and atomically replaces the
    /// destination. When fallback is enabled (the default, kept for legacy
    /// non-production callers), a locked destination causes the completed temp
    /// file to be published as a timestamped sibling and
    /// <see cref="LastFallbackPath"/> plus the return value point at it.
    /// Production CSV writes use <c>allowFallback: false</c>: a locked
    /// destination fails with <see cref="IOException"/> and never publishes a
    /// non-contract filename.
    /// </summary>
    public sealed class AtomicFile
    {
        private readonly bool _allowFallback;

        public AtomicFile() : this(allowFallback: true) { }

        /// <summary>Creates a writer; pass <paramref name="allowFallback"/> = false to fail instead of publishing a sibling.</summary>
        public AtomicFile(bool allowFallback)
        {
            _allowFallback = allowFallback;
        }

        /// <summary>Whether a locked destination may fall back to a timestamped sibling.</summary>
        public bool AllowFallback => _allowFallback;

        /// <summary>When the last Write fell back to a sibling, its full path; otherwise null.</summary>
        public string? LastFallbackPath { get; private set; }

        /// <summary>
        /// Creates parent directories, invokes <paramref name="write"/> on a temp
        /// file in the destination directory, then moves it into place. Returns the
        /// actual final path (which may be a timestamped sibling on lock/IO error).
        /// </summary>
        public string Write(string path, Action<Stream> write)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Destination path is required.", nameof(path));
            if (write == null) throw new ArgumentNullException(nameof(write));

            LastFallbackPath = null;
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
                throw new IOException("Destination has no parent directory: " + fullPath);
            Directory.CreateDirectory(directory);

            string tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
            bool moved = false;
            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 64 * 1024,
                    FileOptions.SequentialScan))
                {
                    write(stream);
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    File.Move(tempPath, fullPath, overwrite: true);
                    moved = true;
                    return fullPath;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (!_allowFallback)
                    {
                        // Production contract: never invent a sibling filename.
                        throw new IOException("Destination is locked or cannot be replaced: " + fullPath, ex);
                    }

                    // Destination is locked/open or cannot be replaced. Publish a
                    // timestamped sibling rather than losing the export.
                    string fallbackPath = BuildFallbackPath(directory, fullPath);
                    try
                    {
                        File.Move(tempPath, fallbackPath, overwrite: false);
                        moved = true;
                        LastFallbackPath = fallbackPath;
                        return fallbackPath;
                    }
                    catch (Exception fallbackEx) when (fallbackEx is IOException || fallbackEx is UnauthorizedAccessException)
                    {
                        // Try one more time with a guaranteed-unique suffix, then
                        // surface the original failure if even that fails.
                        string uniqueFallback = BuildUniqueFallbackPath(directory, fullPath);
                        File.Move(tempPath, uniqueFallback, overwrite: false);
                        moved = true;
                        LastFallbackPath = uniqueFallback;
                        return uniqueFallback;
                    }
                }
            }
            finally
            {
                if (!moved)
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch
                    {
                        // Best-effort cleanup; never mask the real failure.
                    }
                }
            }
        }

        private static string BuildFallbackPath(string directory, string fullPath)
        {
            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string extension = Path.GetExtension(fullPath);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
            return Path.Combine(directory, baseName + "." + stamp + extension);
        }

        private static string BuildUniqueFallbackPath(string directory, string fullPath)
        {
            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string extension = Path.GetExtension(fullPath);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'",
                System.Globalization.CultureInfo.InvariantCulture);
            return Path.Combine(directory,
                baseName + "." + stamp + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + extension);
        }
    }
}
