using System;
using System.IO;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Server.Middleware;

/// <summary>
/// Serves precompressed siblings of the hosted web client's static assets, produced by
/// <see cref="WebAssetPrecompressionService"/>, so compressible assets are delivered at the
/// strongest compression level with no per-request CPU cost. Falls through to the regular
/// static file pipeline (and its runtime compression) when no fresh precompressed copy exists.
/// </summary>
public class PrecompressedStaticFilesMiddleware
{
    private const string WebRequestPathPrefix = "/web/";

    private static readonly FileExtensionContentTypeProvider _contentTypeProvider = new();

    private readonly RequestDelegate _next;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrecompressedStaticFilesMiddleware"/> class.
    /// </summary>
    /// <param name="next">The next delegate in the pipeline.</param>
    public PrecompressedStaticFilesMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// Executes the middleware action.
    /// </summary>
    /// <param name="httpContext">The current HTTP context.</param>
    /// <param name="serverConfigurationManager">The server configuration manager.</param>
    /// <returns>The async task.</returns>
    public async Task Invoke(HttpContext httpContext, IServerConfigurationManager serverConfigurationManager)
    {
        if (!TryServePrecompressed(httpContext, serverConfigurationManager, out var task))
        {
            await _next(httpContext).ConfigureAwait(false);
            return;
        }

        await task.ConfigureAwait(false);
    }

    private static bool TryServePrecompressed(HttpContext httpContext, IServerConfigurationManager serverConfigurationManager, out Task task)
    {
        task = Task.CompletedTask;
        var request = httpContext.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            return false;
        }

        // Range requests must be handled by the regular static file middleware.
        if (!StringValues.IsNullOrEmpty(request.Headers.Range))
        {
            return false;
        }

        var path = request.Path.Value;
        if (path is null
            || !path.StartsWith(WebRequestPathPrefix, StringComparison.OrdinalIgnoreCase)
            || !WebAssetCompressionCache.IsCompressiblePath(path))
        {
            return false;
        }

        var encoding = SelectEncoding(request.Headers.AcceptEncoding);
        if (encoding is null)
        {
            return false;
        }

        var webPath = serverConfigurationManager.ApplicationPaths.WebPath;
        if (string.IsNullOrEmpty(webPath))
        {
            return false;
        }

        var relativePath = path[WebRequestPathPrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
        var sourcePath = Path.GetFullPath(Path.Join(webPath, relativePath));
        if (!sourcePath.StartsWith(Path.GetFullPath(webPath), StringComparison.Ordinal))
        {
            return false;
        }

        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists)
        {
            return false;
        }

        var cacheDirectory = Path.Join(serverConfigurationManager.ApplicationPaths.CachePath, WebAssetCompressionCache.CacheDirectoryName);
        var cacheInfo = new FileInfo(WebAssetCompressionCache.GetCacheFilePath(cacheDirectory, relativePath, encoding == "br" ? ".br" : ".gz"));
        if (!WebAssetCompressionCache.IsFresh(sourceInfo.LastWriteTimeUtc, cacheInfo))
        {
            return false;
        }

        task = ServeAsync(httpContext, sourceInfo, cacheInfo, encoding);
        return true;
    }

    private static async Task ServeAsync(HttpContext httpContext, FileInfo sourceInfo, FileInfo cacheInfo, string encoding)
    {
        var response = httpContext.Response;
        var headers = response.Headers;
        var etag = $"\"{sourceInfo.LastWriteTimeUtc.Ticks:x}-{cacheInfo.Length:x}-{encoding[0]}\"";

        if (_contentTypeProvider.TryGetContentType(sourceInfo.Name, out var contentType))
        {
            response.ContentType = contentType;
        }

        headers.ETag = etag;
        headers.LastModified = sourceInfo.LastWriteTimeUtc.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        headers.Vary = HeaderNames.AcceptEncoding;
        if (sourceInfo.Name.Equals("index.html", StringComparison.Ordinal))
        {
            headers.CacheControl = new StringValues("public, max-age=60");
        }

        var ifNoneMatch = httpContext.Request.Headers.IfNoneMatch;
        if (!StringValues.IsNullOrEmpty(ifNoneMatch) && ifNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        headers.ContentEncoding = encoding;
        response.ContentLength = cacheInfo.Length;

        if (HttpMethods.IsHead(httpContext.Request.Method))
        {
            return;
        }

        await response.SendFileAsync(cacheInfo.FullName, 0, cacheInfo.Length, httpContext.RequestAborted).ConfigureAwait(false);
    }

    private static string? SelectEncoding(StringValues acceptEncoding)
    {
        if (StringValues.IsNullOrEmpty(acceptEncoding))
        {
            return null;
        }

        var value = acceptEncoding.ToString();
        if (value.Contains("br", StringComparison.OrdinalIgnoreCase))
        {
            return "br";
        }

        if (value.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            return "gzip";
        }

        return null;
    }
}
