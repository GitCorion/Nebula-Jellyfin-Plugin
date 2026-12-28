using System.Net;
using System.Net.Mime;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Proxy;
using Nebula.Jellyfin.Plugin.Sync;
using Nebula.Jellyfin.Plugin.Tasks;

namespace Nebula.Jellyfin.Plugin.Controllers;

/// <summary>
/// Endpoints HTTP integrados de Nebula dentro de Jellyfin (/Nebula/*).
/// </summary>
[ApiController]
[Route("Nebula")]
public sealed class NebulaController : ControllerBase
{
    private static readonly Dictionary<string, string> MimeByExt = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mkv"] = "video/x-matroska",
        [".mp4"] = "video/mp4",
        [".avi"] = "video/x-msvideo",
        [".m4v"] = "video/mp4",
        [".mov"] = "video/quicktime",
        [".wmv"] = "video/x-ms-wmv",
        [".flv"] = "video/x-flv",
        [".webm"] = "video/webm",
        [".ts"] = "video/mp2t",
        [".m2ts"] = "video/mp2t",
        [".mts"] = "video/mp2t",
        [".ogv"] = "video/ogg",
        [".divx"] = "video/divx",
    };

    private static readonly HashSet<string> GenericMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/octet-stream",
        "application/force-download",
        "application/binary",
        "binary/octet-stream",
        "application/download",
        "application/x-download",
    };

    private readonly NebulaResolverService _resolver;
    private readonly NebulaCatalogSyncService _syncService;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IServerApplicationHost _applicationHost;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<NebulaController> _logger;

    public NebulaController(
        NebulaResolverService resolver,
        NebulaCatalogSyncService syncService,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IServerApplicationHost applicationHost,
        IHttpClientFactory httpClientFactory,
        ILogger<NebulaController> logger)
    {
        _resolver = resolver;
        _syncService = syncService;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _applicationHost = applicationHost;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    [HttpGet("Healthz")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Healthz() => Ok(new { status = "ok" });

    [HttpGet("Config")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult GetConfig()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Plugin Nebula no inicializado" });
        }

        var cfg = plugin.Configuration;
        var dbPath = plugin.ResolveDatabasePath();
        var safeMeta = NebulaCatalogSyncService.ReadMeta(dbPath)
            .Where(kv => !string.Equals(kv.Key, "nbx_code", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        return Ok(new
        {
            plugin = Plugin.PluginName,
            version = plugin.Version.ToString(),
            resolvers = NebulaResolverService.ParseResolverOrder(cfg.ResolverOrder),
            deliveryMode = string.IsNullOrWhiteSpace(cfg.DeliveryMode) ? "stream" : cfg.DeliveryMode,
            hasRealDebridKey = !string.IsNullOrWhiteSpace(cfg.RealDebridApiKey),
            hasFichierKey = !string.IsNullOrWhiteSpace(cfg.FichierApiKey),
            databasePath = dbPath,
            cachePath = plugin.ResolveCachePath(),
            strmOutputPath = plugin.ResolveStrmOutputPath(),
            proxyBaseUrl = NebulaSyncScheduledTask.ResolveBaseUrl(cfg.ServerBaseUrl, _applicationHost),
            catalogCounts = NebulaCatalogSyncService.ReadCounts(dbPath),
            metadata = safeMeta,
        });
    }

    [HttpPost("Sync")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> TriggerSync([FromQuery] bool force = false, CancellationToken cancellationToken = default)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "plugin_not_ready", message = "Plugin Nebula no inicializado." });
        }

        try
        {
            var cfg = plugin.Configuration;
            var baseUrl = NebulaSyncScheduledTask.ResolveBaseUrl(cfg.ServerBaseUrl, _applicationHost);
            var result = await _syncService.SyncAsync(
                cfg,
                plugin.ResolveDatabasePath(),
                plugin.ResolveCachePath(),
                plugin.ResolveStrmOutputPath(),
                baseUrl,
                force: force,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result.Changed && cfg.RefreshLibraryAfterSync)
            {
                NebulaLibraryNotifier.NotifyChangedPaths(
                    _libraryManager,
                    _libraryMonitor,
                    plugin.ResolveStrmOutputPath(),
                    result.ExportSummary,
                    _logger);
            }

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error durante la sincronización manual de Nebula.");
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new { error = ex.GetType().Name, message = ex.Message });
        }
    }

    [HttpGet("Resolve")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Resolve(
        [FromQuery] string? ids,
        [FromQuery] string? id,
        [FromQuery] string? u,
        [FromQuery] string rescue = "1",
        CancellationToken cancellationToken = default)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Plugin Nebula no inicializado" });
        }

        var candidates = ParseCandidates(ids, id, u);
        if (candidates.Count == 0)
        {
            return BadRequest(new { error = "Falta parámetro ids, id o u" });
        }

        try
        {
            var resolved = await _resolver.ResolveCandidatesAsync(
                plugin.Configuration,
                plugin.ResolveProxyCacheDbPath(),
                candidates,
                allowFichier: rescue != "0",
                ct: cancellationToken).ConfigureAwait(false);

            return Ok(resolved);
        }
        catch (NebulaResolverService.ResolverException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
        }
    }

    [HttpGet("Play")]
    [HttpHead("Play")]
    [AllowAnonymous]
    public async Task Play(
        [FromQuery] string? ids,
        [FromQuery] string? id,
        [FromQuery] string? u,
        [FromQuery] string? mode,
        [FromQuery] string rescue = "1",
        CancellationToken cancellationToken = default)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = "Plugin Nebula no inicializado" }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var candidates = ParseCandidates(ids, id, u);
        if (candidates.Count == 0)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = "Falta parámetro ids, id o u" }, cancellationToken).ConfigureAwait(false);
            return;
        }

        var cfg = plugin.Configuration;
        var proxyDbPath = plugin.ResolveProxyCacheDbPath();
        var effectiveMode = (string.IsNullOrWhiteSpace(mode) ? cfg.DeliveryMode : mode)?.Trim().ToLowerInvariant();
        if (effectiveMode is not ("stream" or "redirect"))
        {
            effectiveMode = "stream";
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            NebulaResolverService.ResolvedLink data;
            try
            {
                data = await _resolver.ResolveCandidatesAsync(
                    cfg,
                    proxyDbPath,
                    candidates,
                    allowFichier: rescue != "0",
                    ct: cancellationToken).ConfigureAwait(false);
            }
            catch (NebulaResolverService.ResolverException ex)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
                await Response.WriteAsJsonAsync(new { error = ex.Message }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (effectiveMode == "redirect")
            {
                Response.Redirect(data.DownloadUrl, permanent: false);
                return;
            }

            var outcome = await TryProxyStreamAsync(data, cfg.StreamChunkSizeKb, cancellationToken).ConfigureAwait(false);
            if (outcome == ProxyOutcome.Success)
            {
                return;
            }

            _resolver.Invalidate(proxyDbPath, data.SourceUrl);

            if (attempt == 0 && data.Resolver == "rd" && rescue != "0" && !string.IsNullOrWhiteSpace(cfg.FichierApiKey))
            {
                try
                {
                    var fallback = await _resolver.ResolveSingleWithFichierAsync(cfg, proxyDbPath, data.SourceUrl, cancellationToken).ConfigureAwait(false);
                    if (await TryProxyStreamAsync(fallback, cfg.StreamChunkSizeKb, cancellationToken).ConfigureAwait(false) == ProxyOutcome.Success)
                    {
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Fallback directo a 1fichier tras fallo CDN también falló.");
                }
            }
        }

        if (!Response.HasStarted)
        {
            Response.StatusCode = StatusCodes.Status502BadGateway;
            await Response.WriteAsJsonAsync(new { error = "CDN inalcanzable tras reintentar" }, cancellationToken).ConfigureAwait(false);
        }
    }

    private enum ProxyOutcome { Success, Retry }

    private async Task<ProxyOutcome> TryProxyStreamAsync(
        NebulaResolverService.ResolvedLink data,
        int chunkSizeKb,
        CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient("NebulaStream");
        var isHead = HttpMethods.IsHead(Request.Method);
        using var upstreamReq = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, data.DownloadUrl);

        var hasRange = Request.Headers.TryGetValue("Range", out var rangeValues) && !string.IsNullOrWhiteSpace(rangeValues.ToString());
        if (hasRange)
        {
            upstreamReq.Headers.TryAddWithoutValidation("Range", rangeValues.ToString());
        }

        HttpResponseMessage upstreamResp;
        try
        {
            upstreamResp = await http.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Error conectando al CDN para {Source}", data.SourceUrl);
            return ProxyOutcome.Retry;
        }

        using (upstreamResp)
        {
            var code = (int)upstreamResp.StatusCode;
            if (code is 403 or 404 or 410 or >= 500)
            {
                _logger.LogWarning("CDN devolvió HTTP {Status} para {Resolver}", code, data.Resolver);
                return ProxyOutcome.Retry;
            }

            if (isHead)
            {
                Response.StatusCode = code;
                CopyUpstreamHeaders(upstreamResp, data, ReadOnlySpan<byte>.Empty);
                return ProxyOutcome.Success;
            }

            await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var chunkSize = Math.Clamp(chunkSizeKb, 16, 4096) * 1024;
            var firstBuffer = new byte[Math.Min(chunkSize, 65536)];
            var firstRead = 0;

            if (!hasRange)
            {
                firstRead = await upstreamStream.ReadAsync(firstBuffer.AsMemory(0, firstBuffer.Length), ct).ConfigureAwait(false);
            }

            Response.StatusCode = code;
            CopyUpstreamHeaders(upstreamResp, data, firstBuffer.AsSpan(0, firstRead));

            if (firstRead > 0)
            {
                await Response.Body.WriteAsync(firstBuffer.AsMemory(0, firstRead), ct).ConfigureAwait(false);
            }

            var buffer = new byte[chunkSize];
            int read;
            while ((read = await upstreamStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await Response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            return ProxyOutcome.Success;
        }
    }

    private void CopyUpstreamHeaders(
        HttpResponseMessage upstreamResp,
        NebulaResolverService.ResolvedLink data,
        ReadOnlySpan<byte> probeBytes)
    {
        Response.ContentType = GuessContentType(upstreamResp, data, probeBytes);

        if (upstreamResp.Content.Headers.ContentLength.HasValue)
        {
            Response.ContentLength = upstreamResp.Content.Headers.ContentLength.Value;
        }

        if (upstreamResp.Content.Headers.ContentRange is not null)
        {
            Response.Headers["Content-Range"] = upstreamResp.Content.Headers.ContentRange.ToString();
        }

        Response.Headers["Accept-Ranges"] = upstreamResp.Headers.AcceptRanges.Count > 0
            ? string.Join(", ", upstreamResp.Headers.AcceptRanges)
            : "bytes";

        if (upstreamResp.Content.Headers.LastModified.HasValue)
        {
            Response.Headers["Last-Modified"] = upstreamResp.Content.Headers.LastModified.Value.ToString("R");
        }

        if (upstreamResp.Headers.ETag is not null)
        {
            Response.Headers["ETag"] = upstreamResp.Headers.ETag.ToString();
        }
    }

    private static string GuessContentType(
        HttpResponseMessage upstreamResp,
        NebulaResolverService.ResolvedLink data,
        ReadOnlySpan<byte> probeBytes)
    {
        if (!string.IsNullOrWhiteSpace(data.MimeType) && !GenericMimeTypes.Contains(data.MimeType))
        {
            return data.MimeType;
        }

        var upstreamCt = upstreamResp.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(upstreamCt) && !GenericMimeTypes.Contains(upstreamCt))
        {
            return upstreamCt;
        }

        var fileName = upstreamResp.Content.Headers.ContentDisposition?.FileNameStar
            ?? upstreamResp.Content.Headers.ContentDisposition?.FileName
            ?? data.Filename;

        if (string.IsNullOrWhiteSpace(fileName) && Uri.TryCreate(data.DownloadUrl, UriKind.Absolute, out var cdnUri))
        {
            fileName = Path.GetFileName(cdnUri.AbsolutePath);
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var ext = Path.GetExtension(fileName.Trim('"'));
            if (!string.IsNullOrEmpty(ext) && MimeByExt.TryGetValue(ext, out var byExt))
            {
                return byExt;
            }
        }

        var sniffed = SniffMagic(probeBytes);
        return sniffed ?? "video/x-matroska";
    }

    private static string? SniffMagic(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
            return "video/x-matroska";
        if (data.Length >= 8 && data[4] == 'f' && data[5] == 't' && data[6] == 'y' && data[7] == 'p')
            return "video/mp4";
        if (data.Length >= 4 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')
            return "video/x-msvideo";
        if (data.Length >= 4 && data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && (data[3] == 0xBA || data[3] == 0xB3))
            return "video/mpeg";
        if (data.Length >= 4 && data[0] == 'F' && data[1] == 'L' && data[2] == 'V' && data[3] == 0x01)
            return "video/x-flv";
        if (data.Length >= 4 && data[0] == 'O' && data[1] == 'g' && data[2] == 'g' && data[3] == 'S')
            return "video/ogg";
        return null;
    }

    private static List<string> ParseCandidates(string? ids, string? id, string? u)
    {
        if (!string.IsNullOrWhiteSpace(ids))
        {
            return ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        if (!string.IsNullOrWhiteSpace(id))
        {
            return new List<string> { id.Trim() };
        }

        if (!string.IsNullOrWhiteSpace(u))
        {
            return new List<string> { u.Trim() };
        }

        return new List<string>();
    }
}
