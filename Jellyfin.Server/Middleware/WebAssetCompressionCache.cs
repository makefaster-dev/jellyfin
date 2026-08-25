using System;
using System.IO;

namespace Jellyfin.Server.Middleware;

/// <summary>
/// Shared helpers for the precompressed web asset cache.
/// </summary>
public static class WebAssetCompressionCache
{
    /// <summary>
    /// The name of the directory, below the cache path, holding precompressed web assets.
    /// </summary>
    public const string CacheDirectoryName = "web-precompressed";

    /// <summary>
    /// The minimum size, in bytes, for a file to be worth precompressing.
    /// </summary>
    public const long MinimumSizeBytes = 512;

    private static readonly string[] _compressibleExtensions =
    [
        ".js",
        ".mjs",
        ".css",
        ".html",
        ".json",
        ".svg",
        ".txt",
        ".xml",
        ".map",
        ".wasm",
        ".webmanifest"
    ];

    /// <summary>
    /// Gets whether the file at the given path is a candidate for precompression.
    /// </summary>
    /// <param name="path">The file path or request path.</param>
    /// <returns><c>true</c> if the file type compresses well.</returns>
    public static bool IsCompressiblePath(string path)
    {
        var extension = Path.GetExtension(path);
        foreach (var candidate in _compressibleExtensions)
        {
            if (string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets the cache file path for a web asset.
    /// </summary>
    /// <param name="cacheDirectory">The root of the precompressed asset cache.</param>
    /// <param name="relativePath">The asset path relative to the web root.</param>
    /// <param name="extension">The compression extension, including the leading dot.</param>
    /// <returns>The absolute path of the cache file.</returns>
    public static string GetCacheFilePath(string cacheDirectory, string relativePath, string extension)
        => Path.Join(cacheDirectory, relativePath + extension);

    /// <summary>
    /// Gets whether a cache file exists and is up to date with its source file.
    /// </summary>
    /// <param name="sourceLastWriteTimeUtc">The last write time of the source file.</param>
    /// <param name="cacheFile">The cache file.</param>
    /// <returns><c>true</c> when the cache file can be served in place of the source file.</returns>
    public static bool IsFresh(DateTime sourceLastWriteTimeUtc, FileInfo cacheFile)
        => cacheFile.Exists && cacheFile.LastWriteTimeUtc == sourceLastWriteTimeUtc;
}
