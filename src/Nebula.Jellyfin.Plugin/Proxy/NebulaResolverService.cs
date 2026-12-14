using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Configuration;
using Nebula.Jellyfin.Plugin.Crypto;

namespace Nebula.Jellyfin.Plugin.Proxy;

/// <summary>
/// Resuelve referencias nebula:// y enlaces 1fichier mediante Real-Debrid y 1fichier directo con caché en memoria y SQLite.
/// </summary>
public sealed class NebulaResolverService
{
    private const string DefaultPublicResolverBaseUrl = "https://nebula.dns.army";
    private const string SyncBootUrl = "https://gitlab.com/NoSoyManiac/nebula-kodi-addon/-/raw/main/plugin.video.nebula/resources/sync.json";
    private const string NebulaScheme = "nebula://";
    private const string RdUnrestrictUrl = "https://api.real-debrid.com/rest/1.0/unrestrict/link";
    private const string FichierTokenUrl = "https://api.1fichier.com/v1/download/get_token.cgi";
    private static readonly TimeSpan ResolveCacheTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan BootConfigTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FichierCooldownDuration = TimeSpan.FromHours(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<NebulaResolverService> _logger;
    private readonly ConcurrentDictionary<string, ResolvedLink> _memoryCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Url, DateTimeOffset ExpiresAt)> _upstreamCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _bootGate = new(1, 1);
    private readonly SemaphoreSlim _fichierGate = new(1, 1);
    private readonly object _dbLock = new();

    private (string BaseUrl, string AppSecret, DateTimeOffset ExpiresAt)? _bootConfig;
    private DateTimeOffset _fichierNextAllowedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _fichierCooldownUntil = DateTimeOffset.MinValue;
    private string? _initializedDbPath;

    public NebulaResolverService(
        IHttpClientFactory httpClientFactory,
        ILogger<NebulaResolverService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public sealed record ResolvedLink(
        string SourceUrl,
        string DownloadUrl,
        string Resolver,
        int MirrorUsed,
        int MirrorsTotal,
        string? Filename,
        string? Filesize,
        string? MimeType,
        DateTimeOffset ExpiresAt);

    public sealed class ResolverException : Exception
    {
        public bool IsFatal { get; }

        public ResolverException(string message, bool isFatal = false)
            : base(message)
        {
            IsFatal = isFatal;
        }
    }

    public async Task<ResolvedLink> ResolveCandidatesAsync(
        PluginConfiguration config,
        string proxyDbPath,
        IReadOnlyList<string> candidates,
        bool allowFichier = true,
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
        {
            throw new ArgumentException("Falta parámetro ids, id o u.");
        }

        EnsureDbInitialized(proxyDbPath);

        var order = ParseResolverOrder(config.ResolverOrder);
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempts = new List<string>();

        for (var idx = 0; idx < candidates.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            string candidateKey;
            try
            {
                candidateKey = NebulaCrypto.DecryptLink(candidates[idx]).Trim();
            }
            catch (Exception ex)
            {
                attempts.Add($"mirror[{idx}] decrypt: {ex.Message}");
                continue;
            }

            if (TryGetCached(proxyDbPath, candidateKey, out var cached) && cached is not null)
            {
                return cached with { MirrorUsed = idx, MirrorsTotal = candidates.Count };
            }

            string upstreamUrl;
            if (candidateKey.StartsWith(NebulaScheme, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    upstreamUrl = await ResolveNebulaRefAsync(candidateKey, ct).ConfigureAwait(false);
                }
                catch (ResolverException ex) when (ex.IsFatal)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    attempts.Add($"mirror[{idx}] nebula: {ex.Message}");
                    continue;
                }
            }
            else
            {
                upstreamUrl = candidateKey;
            }

            foreach (var rname in order)
            {
                if (disabled.Contains(rname))
                {
                    continue;
                }

                if (rname == "fichier" && !allowFichier)
                {
                    continue;
                }

                try
                {
                    var resolved = rname switch
                    {
                        "rd" => await ResolveRealDebridAsync(config, upstreamUrl, idx, candidates.Count, ct).ConfigureAwait(false),
                        "fichier" => await ResolveFichierAsync(config, upstreamUrl, idx, candidates.Count, ct).ConfigureAwait(false),
                        _ => throw new ResolverException($"Resolver desconocido: {rname}"),
                    };

                    var entry = resolved with { SourceUrl = candidateKey };
                    SaveCached(proxyDbPath, entry);
                    return entry;
                }
                catch (ResolverException ex) when (ex.IsFatal)
                {
                    disabled.Add(rname);
                    attempts.Add($"mirror[{idx}] {rname} fatal: {ex.Message}");
                }
                catch (Exception ex)
                {
                    attempts.Add($"mirror[{idx}] {rname}: {ex.Message}");
                }
            }
        }

        throw new ResolverException(
            $"Todos los resolvers/mirrors fallaron ({candidates.Count} mirrors x {order.Count} resolvers): {string.Join(" | ", attempts)}");
    }

    public async Task<ResolvedLink> ResolveSingleWithFichierAsync(
        PluginConfiguration config,
        string proxyDbPath,
        string sourceUrl,
        CancellationToken ct = default)
    {
        EnsureDbInitialized(proxyDbPath);
        var upstreamUrl = sourceUrl.StartsWith(NebulaScheme, StringComparison.OrdinalIgnoreCase)
            ? await ResolveNebulaRefAsync(sourceUrl, ct).ConfigureAwait(false)
            : sourceUrl;
        var resolved = await ResolveFichierAsync(config, upstreamUrl, 0, 1, ct).ConfigureAwait(false);
        var entry = resolved with { SourceUrl = sourceUrl };
        SaveCached(proxyDbPath, entry);
        return entry;
    }

    public void Invalidate(string proxyDbPath, string sourceUrl)
    {
        _memoryCache.TryRemove(sourceUrl, out _);
        _upstreamCache.TryRemove(sourceUrl, out _);
        try
        {
            EnsureDbInitialized(proxyDbPath);
            lock (_dbLock)
            {
                using var conn = new SqliteConnection($"Data Source={proxyDbPath}");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM resolved_cache WHERE fichier_url = $u";
                cmd.Parameters.AddWithValue("$u", sourceUrl);
                cmd.ExecuteNonQuery();
            }
        }
        catch (SqliteException)
        {
        }
    }

    public static IReadOnlyList<string> ParseResolverOrder(string? rawOrder)
    {
        var list = (rawOrder ?? "rd,fichier")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Where(s => s is "rd" or "fichier")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return list.Count > 0 ? list : new[] { "rd", "fichier" };
    }

    private async Task<string> ResolveNebulaRefAsync(string nebulaRef, CancellationToken ct)
    {
        if (_upstreamCache.TryGetValue(nebulaRef, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Url;
        }

        var publicId = nebulaRef[NebulaScheme.Length..].Trim().Trim('/');
        if (string.IsNullOrEmpty(publicId))
        {
            throw new ResolverException("nebula: identificador de enlace vacío");
        }

        var http = _httpClientFactory.CreateClient("NebulaResolver");
        var (baseUrl, appSecret) = await GetResolverEndpointAsync(http, ct).ConfigureAwait(false);
        var endpoint = $"{baseUrl.TrimEnd('/')}/api/v1/public/resolve/{Uri.EscapeDataString(publicId)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Nebula-Client", "jellyfin");

        if (!string.IsNullOrEmpty(appSecret))
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var sigBytes = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(appSecret),
                Encoding.UTF8.GetBytes($"{ts}:{publicId}"));
            req.Headers.TryAddWithoutValidation("X-Nebula-Ts", ts);
            req.Headers.TryAddWithoutValidation("X-Nebula-Sig", Convert.ToHexString(sigBytes).ToLowerInvariant());
        }

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                doc = JsonDocument.Parse(raw);
            }
        }
        catch (JsonException)
        {
        }

        using (doc)
        {
            var root = doc?.RootElement;
            if (resp.IsSuccessStatusCode && root.HasValue)
            {
                var url = TryGetString(root.Value, "url")?.Trim();
                if (!string.IsNullOrEmpty(url))
                {
                    _upstreamCache[nebulaRef] = (url, DateTimeOffset.UtcNow.Add(ResolveCacheTtl));
                    return url;
                }

                throw new ResolverException("nebula: el servidor no devolvió ningún enlace");
            }

            var errMsg = root.HasValue ? TryGetString(root.Value, "error") : null;
            var isFatal = resp.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.Forbidden
                or HttpStatusCode.ServiceUnavailable;
            throw new ResolverException(
                $"nebula HTTP {(int)resp.StatusCode}: {errMsg ?? resp.ReasonPhrase ?? "error"}",
                isFatal);
        }
    }

    private async Task<(string BaseUrl, string AppSecret)> GetResolverEndpointAsync(HttpClient http, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_bootConfig is { } cached && cached.ExpiresAt > now)
        {
            return (cached.BaseUrl, cached.AppSecret);
        }

        await _bootGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_bootConfig is { } doubleChecked && doubleChecked.ExpiresAt > now)
            {
                return (doubleChecked.BaseUrl, doubleChecked.AppSecret);
            }

            var baseUrl = DefaultPublicResolverBaseUrl;
            var appSecret = string.Empty;
            try
            {
                using var resp = await http.GetAsync(SyncBootUrl, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(raw);
                    var r = TryGetString(doc.RootElement, "r")?.Trim().TrimEnd('/');
                    if (!string.IsNullOrEmpty(r) && (r.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || r.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                    {
                        baseUrl = r;
                    }

                    appSecret = TryGetString(doc.RootElement, "rs")?.Trim() ?? string.Empty;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogDebug(ex, "No se pudo leer sync.json; usando endpoint por defecto.");
            }

            _bootConfig = (baseUrl, appSecret, now.Add(BootConfigTtl));
            return (baseUrl, appSecret);
        }
        finally
        {
            _bootGate.Release();
        }
    }

    private async Task<ResolvedLink> ResolveRealDebridAsync(
        PluginConfiguration config,
        string sourceUrl,
        int mirrorIdx,
        int totalMirrors,
        CancellationToken ct)
    {
        var token = config.RealDebridApiKey?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            throw new ResolverException("rd: RealDebridApiKey no configurado", isFatal: true);
        }

        var http = _httpClientFactory.CreateClient("NebulaResolver");
        using var req = new HttpRequestMessage(HttpMethod.Post, RdUnrestrictUrl)
        {
            Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("link", sourceUrl),
            }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            throw new ResolverException($"rd HTTP {(int)resp.StatusCode}: respuesta no JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (resp.IsSuccessStatusCode && root.TryGetProperty("download", out var dlEl))
            {
                var downloadUrl = dlEl.GetString();
                if (!string.IsNullOrEmpty(downloadUrl))
                {
                    return new ResolvedLink(
                        sourceUrl,
                        downloadUrl,
                        "rd",
                        mirrorIdx,
                        totalMirrors,
                        TryGetString(root, "filename"),
                        TryGetScalarString(root, "filesize"),
                        TryGetString(root, "mimeType"),
                        DateTimeOffset.UtcNow.Add(ResolveCacheTtl));
                }
            }

            var err = TryGetString(root, "error") ?? $"http_{(int)resp.StatusCode}";
            var isFatal = string.Equals(err, "bad_token", StringComparison.OrdinalIgnoreCase);
            throw new ResolverException($"rd: {err}", isFatal);
        }
    }

    private async Task<ResolvedLink> ResolveFichierAsync(
        PluginConfiguration config,
        string sourceUrl,
        int mirrorIdx,
        int totalMirrors,
        CancellationToken ct)
    {
        var apiKey = config.FichierApiKey?.Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new ResolverException("fichier: FichierApiKey no configurado", isFatal: true);
        }

        await WaitFichierRateLimitAsync(Math.Max(1, config.FichierMinIntervalSeconds), ct).ConfigureAwait(false);

        var http = _httpClientFactory.CreateClient("NebulaResolver");
        using var req = new HttpRequestMessage(HttpMethod.Post, FichierTokenUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { url = sourceUrl }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            throw new ResolverException($"fichier HTTP {(int)resp.StatusCode}: respuesta no JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var status = TryGetString(root, "status");
            var url = TryGetString(root, "url");
            if (resp.IsSuccessStatusCode && string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(url))
            {
                return new ResolvedLink(
                    sourceUrl,
                    url,
                    "fichier",
                    mirrorIdx,
                    totalMirrors,
                    TryGetString(root, "filename"),
                    TryGetScalarString(root, "size"),
                    null,
                    DateTimeOffset.UtcNow.Add(ResolveCacheTtl));
            }

            var msg = (TryGetString(root, "message") ?? $"HTTP {(int)resp.StatusCode}").ToLowerInvariant();
            var isFatal = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                          msg.Contains("bad token", StringComparison.Ordinal) ||
                          msg.Contains("premium account required", StringComparison.Ordinal) ||
                          msg.Contains("not allowed", StringComparison.Ordinal) ||
                          msg.Contains("ip locked", StringComparison.Ordinal) ||
                          msg.Contains("no such user", StringComparison.Ordinal);

            if (isFatal)
            {
                _fichierCooldownUntil = DateTimeOffset.UtcNow.Add(FichierCooldownDuration);
                _logger.LogWarning("1fichier en cooldown 1h por error fatal: {Message}", msg);
            }

            throw new ResolverException($"fichier: {msg}", isFatal);
        }
    }

    private async Task WaitFichierRateLimitAsync(int minIntervalSeconds, CancellationToken ct)
    {
        TimeSpan wait;
        await _fichierGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _fichierCooldownUntil)
            {
                var left = (int)(_fichierCooldownUntil - now).TotalSeconds;
                throw new ResolverException($"1fichier: cooldown activo ({left}s)", isFatal: true);
            }

            wait = _fichierNextAllowedAt > now ? _fichierNextAllowedAt - now : TimeSpan.Zero;
            _fichierNextAllowedAt = (wait > TimeSpan.Zero ? _fichierNextAllowedAt : now).AddSeconds(minIntervalSeconds);
        }
        finally
        {
            _fichierGate.Release();
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
    }

    private void EnsureDbInitialized(string proxyDbPath)
    {
        if (string.Equals(_initializedDbPath, proxyDbPath, StringComparison.Ordinal))
        {
            return;
        }

        lock (_dbLock)
        {
            if (string.Equals(_initializedDbPath, proxyDbPath, StringComparison.Ordinal))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(proxyDbPath))!);
            using var conn = new SqliteConnection($"Data Source={proxyDbPath}");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS resolved_cache (
                    fichier_url TEXT PRIMARY KEY,
                    download_url TEXT,
                    resolver TEXT,
                    filename TEXT,
                    filesize TEXT,
                    mimetype TEXT,
                    expires INTEGER
                );
                """;
            cmd.ExecuteNonQuery();

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var prune = conn.CreateCommand();
            prune.CommandText = "DELETE FROM resolved_cache WHERE expires <= $now";
            prune.Parameters.AddWithValue("$now", now);
            prune.ExecuteNonQuery();

            using var load = conn.CreateCommand();
            load.CommandText = "SELECT fichier_url, download_url, resolver, filename, filesize, mimetype, expires FROM resolved_cache WHERE expires > $now";
            load.Parameters.AddWithValue("$now", now);
            using var reader = load.ExecuteReader();
            while (reader.Read())
            {
                var src = reader.GetString(0);
                var entry = new ResolvedLink(
                    src,
                    reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    0,
                    1,
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)));
                if (!string.IsNullOrEmpty(entry.DownloadUrl))
                {
                    _memoryCache[src] = entry;
                }
            }

            _initializedDbPath = proxyDbPath;
        }
    }

    private bool TryGetCached(string proxyDbPath, string sourceUrl, out ResolvedLink? entry)
    {
        if (_memoryCache.TryGetValue(sourceUrl, out var found))
        {
            if (found.ExpiresAt > DateTimeOffset.UtcNow)
            {
                entry = found;
                return true;
            }

            Invalidate(proxyDbPath, sourceUrl);
        }

        entry = null;
        return false;
    }

    private void SaveCached(string proxyDbPath, ResolvedLink entry)
    {
        _memoryCache[entry.SourceUrl] = entry;
        try
        {
            lock (_dbLock)
            {
                using var conn = new SqliteConnection($"Data Source={proxyDbPath}");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "INSERT OR REPLACE INTO resolved_cache (fichier_url, download_url, resolver, filename, filesize, mimetype, expires) " +
                    "VALUES ($u, $dl, $r, $fn, $fs, $mt, $exp)";
                cmd.Parameters.AddWithValue("$u", entry.SourceUrl);
                cmd.Parameters.AddWithValue("$dl", entry.DownloadUrl);
                cmd.Parameters.AddWithValue("$r", entry.Resolver);
                cmd.Parameters.AddWithValue("$fn", (object?)entry.Filename ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$fs", (object?)entry.Filesize ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$mt", (object?)entry.MimeType ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$exp", entry.ExpiresAt.ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }
        }
        catch (SqliteException)
        {
        }
    }

    private static string? TryGetString(JsonElement el, string name)
        => el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? TryGetScalarString(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var prop) || prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : prop.GetRawText();
    }
}
