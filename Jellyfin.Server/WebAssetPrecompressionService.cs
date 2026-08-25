using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Server.Middleware;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server;

/// <summary>
/// Background service that precompresses the hosted web client's static assets
/// into the cache directory so they can be served without per-request compression
/// and at the strongest compression level.
/// </summary>
public sealed class WebAssetPrecompressionService : BackgroundService
{
    private readonly IServerConfigurationManager _configurationManager;
    private readonly ILogger<WebAssetPrecompressionService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebAssetPrecompressionService"/> class.
    /// </summary>
    /// <param name="configurationManager">The server configuration manager.</param>
    /// <param name="logger">The logger.</param>
    public WebAssetPrecompressionService(
        IServerConfigurationManager configurationManager,
        ILogger<WebAssetPrecompressionService> logger)
    {
        _configurationManager = configurationManager;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var webPath = _configurationManager.ApplicationPaths.WebPath;
        if (string.IsNullOrEmpty(webPath) || !Directory.Exists(webPath))
        {
            return;
        }

        var cacheDirectory = Path.Join(_configurationManager.ApplicationPaths.CachePath, WebAssetCompressionCache.CacheDirectoryName);
        Directory.CreateDirectory(cacheDirectory);

        var candidates = Directory
            .EnumerateFiles(webPath, "*", SearchOption.AllDirectories)
            .Where(static path => WebAssetCompressionCache.IsCompressiblePath(path))
            .ToList();

        var compressed = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            CancellationToken = stoppingToken
        };

        try
        {
            await Parallel.ForEachAsync(candidates, options, async (sourcePath, cancellationToken) =>
            {
                var didWork = await CompressFileAsync(webPath, cacheDirectory, sourcePath, cancellationToken).ConfigureAwait(false);
                if (didWork)
                {
                    Interlocked.Increment(ref compressed);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (compressed > 0)
        {
            _logger.LogInformation("Precompressed {Count} web client assets into {CacheDirectory}", compressed, cacheDirectory);
        }
    }

    private async Task<bool> CompressFileAsync(string webPath, string cacheDirectory, string sourcePath, CancellationToken cancellationToken)
    {
        try
        {
            var sourceInfo = new FileInfo(sourcePath);
            if (!sourceInfo.Exists || sourceInfo.Length < WebAssetCompressionCache.MinimumSizeBytes)
            {
                return false;
            }

            var relativePath = Path.GetRelativePath(webPath, sourcePath);
            var brotliPath = WebAssetCompressionCache.GetCacheFilePath(cacheDirectory, relativePath, ".br");
            var gzipPath = WebAssetCompressionCache.GetCacheFilePath(cacheDirectory, relativePath, ".gz");
            var brotliFresh = WebAssetCompressionCache.IsFresh(sourceInfo.LastWriteTimeUtc, new FileInfo(brotliPath));
            var gzipFresh = WebAssetCompressionCache.IsFresh(sourceInfo.LastWriteTimeUtc, new FileInfo(gzipPath));
            if (brotliFresh && gzipFresh)
            {
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(brotliPath)!);

            if (!brotliFresh)
            {
                await WriteCompressedAsync(
                    sourceInfo,
                    brotliPath,
                    static (output) => new BrotliStream(output, CompressionLevel.SmallestSize),
                    cancellationToken).ConfigureAwait(false);
            }

            if (!gzipFresh)
            {
                await WriteCompressedAsync(
                    sourceInfo,
                    gzipPath,
                    static (output) => new GZipStream(output, CompressionLevel.SmallestSize),
                    cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to precompress web asset {Path}", sourcePath);
            return false;
        }
    }

    private static async Task WriteCompressedAsync(
        FileInfo sourceInfo,
        string destinationPath,
        Func<Stream, Stream> compressorFactory,
        CancellationToken cancellationToken)
    {
        var temporaryPath = destinationPath + ".tmp";
        try
        {
            var source = new FileStream(sourceInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (source.ConfigureAwait(false))
            {
                var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await using (output.ConfigureAwait(false))
                {
                    var compressor = compressorFactory(output);
                    await using (compressor.ConfigureAwait(false))
                    {
                        await source.CopyToAsync(compressor, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            // Stamp the cache file with the source's write time so freshness is a single comparison.
            File.SetLastWriteTimeUtc(temporaryPath, sourceInfo.LastWriteTimeUtc);
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }

            throw;
        }
    }
}
