using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Configuration;
using Nebula.Jellyfin.Plugin.Crypto;
using Nebula.Jellyfin.Plugin.Export;

namespace Nebula.Jellyfin.Plugin.Sync;

/// <summary>
/// Sincroniza el catálogo cifrado de Nebula (Ed25519 + nbx/* + SQLite) y dispara la exportación .strm.
/// </summary>
public sealed partial class NebulaCatalogSyncService
{
    private const string DefaultArchiveUrl = "https://gitlab.com/NoSoyManiac/mipal2027/-/archive/main/mipal2027-main.tar.gz";
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly NebulaStrmExporter _strmExporter;
    private readonly ILogger<NebulaCatalogSyncService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeObjectNameRegex();

    public NebulaCatalogSyncService(
        IHttpClientFactory httpClientFactory,
        NebulaStrmExporter strmExporter,
        ILogger<NebulaCatalogSyncService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _strmExporter = strmExporter;
        _logger = logger;
    }

    public sealed record SyncResult(
        [property: JsonPropertyName("changed")] bool Changed,
        [property: JsonPropertyName("timestamp")] long Timestamp,
        [property: JsonPropertyName("sequence")] long Sequence,
        [property: JsonPropertyName("counts")] NebulaMapping.CatalogCounts? Counts,
        [property: JsonPropertyName("exportSummary")] NebulaStrmExporter.ExportSummary? ExportSummary,
        [property: JsonPropertyName("message")] string Message);

    public async Task<SyncResult> SyncAsync(
        PluginConfiguration config,
        string dbPath,
        string cachePath,
        string strmOutPath,
        string proxyBaseUrl,
        bool force = false,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
            Directory.CreateDirectory(cachePath);

            var previous = ReadMeta(dbPath);
            var http = _httpClientFactory.CreateClient("NebulaSync");

            var keyUrls = SplitUrls(config.KeyUrls, "https://gitlab.com/NoSoyManiac/nebula-kodi-addon/-/raw/keys/key.json");
            var mirrorUrls = SplitUrls(config.MirrorUrls, "https://gitlab.com/NoSoyManiac/mipal2027/-/raw/main/");

            progress?.Report(5);

            var manualCode = NebulaCrypto.NormalizeCode(config.DailyCodeOverride);
            var code = string.Empty;
            if (!string.IsNullOrEmpty(manualCode))
            {
                code = manualCode;
            }
            else
            {
                try
                {
                    code = await FetchDailyCodeAsync(http, keyUrls, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (previous.TryGetValue("nbx_code", out var saved) && !string.IsNullOrWhiteSpace(saved))
                {
                    _logger.LogWarning(ex, "No se pudo obtener la clave diaria nueva; usando la última guardada.");
                    code = NebulaCrypto.NormalizeCode(saved);
                }
            }

            progress?.Report(15);

            var mirrors = mirrorUrls.Select(EnsureTrailingSlash).ToList();
            var objectsDir = Path.Combine(cachePath, "o");
            Directory.CreateDirectory(objectsDir);

            ManifestData manifest;
            try
            {
                manifest = await ReadManifestAsync(http, mirrors, code, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (string.IsNullOrEmpty(manualCode) && ex.Message.Contains("código no válido", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("La clave guardada expiró; obteniendo clave diaria actualizada...");
                code = await FetchDailyCodeAsync(http, keyUrls, cancellationToken).ConfigureAwait(false);
                manifest = await ReadManifestAsync(http, mirrors, code, cancellationToken).ConfigureAwait(false);
            }

            foreach (var m in manifest.ExtraMirrors)
            {
                var norm = EnsureTrailingSlash(m);
                if (!mirrors.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    mirrors.Add(norm);
                }
            }

            var currentT = manifest.HeadTimestamp;
            var currentQ = manifest.BodySequence;
            var normOutPath = Path.GetFullPath(strmOutPath);
            var normProxy = proxyBaseUrl.TrimEnd('/');
            var normPrefer = config.PreferredQuality ?? string.Empty;
            var normQuality = config.QualityFilter ?? string.Empty;
            var normAudio = config.AudioFilter ?? string.Empty;
            var normMaxMirrors = config.MaxMirrors.ToString(CultureInfo.InvariantCulture);

            var catalogUnchanged = !force
                && File.Exists(dbPath)
                && previous.TryGetValue("nbx_fpr", out var prevFpr)
                && string.Equals(prevFpr, NebulaCrypto.DefaultFingerprint, StringComparison.OrdinalIgnoreCase)
                && GetLongMeta(previous, "nbx_t") == currentT
                && GetLongMeta(previous, "nbx_q") == currentQ;

            var exportMatches = catalogUnchanged
                && GetLongMeta(previous, "exported_t") == currentT
                && GetLongMeta(previous, "exported_q") == currentQ
                && previous.TryGetValue("exported_out", out var prevOut)
                && string.Equals(prevOut, normOutPath, StringComparison.Ordinal)
                && previous.TryGetValue("exported_proxy", out var prevProxy)
                && string.Equals(prevProxy, normProxy, StringComparison.Ordinal)
                && previous.TryGetValue("exported_prefer", out var prevPrefer)
                && string.Equals(prevPrefer, normPrefer, StringComparison.Ordinal)
                && previous.TryGetValue("exported_quality", out var prevQ)
                && string.Equals(prevQ, normQuality, StringComparison.Ordinal)
                && previous.TryGetValue("exported_audio", out var prevA)
                && string.Equals(prevA, normAudio, StringComparison.Ordinal)
                && previous.TryGetValue("exported_max_mirrors", out var prevM)
                && string.Equals(prevM, normMaxMirrors, StringComparison.Ordinal);

            if (catalogUnchanged && exportMatches)
            {
                TryUpdateMeta(dbPath, new Dictionary<string, string>
                {
                    ["nbx_code"] = code,
                    ["key_checked_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                });
                progress?.Report(100);
                var existingCounts = ReadCounts(dbPath);
                var msg = $"Catálogo sin cambios (t={currentT}, q={currentQ}).";
                _logger.LogInformation("{Message}", msg);
                return new SyncResult(false, currentT, currentQ, existingCounts, null, msg);
            }

            NebulaMapping.CatalogCounts counts;
            if (catalogUnchanged)
            {
                counts = ReadCounts(dbPath) ?? throw new InvalidOperationException("No se pudieron leer recuentos de nebula.db.");
                TryUpdateMeta(dbPath, new Dictionary<string, string>
                {
                    ["nbx_code"] = code,
                    ["key_checked_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                });
                _logger.LogInformation("Configuración de exportación modificada; re-exportando .strm hacia {OutDir}", normOutPath);
            }
            else
            {
                progress?.Report(25);
                var allRefs = manifest.Segments.Concat(manifest.Deltas).ToList();
                await EnsureObjectsAsync(http, mirrors, objectsDir, allRefs, progress, cancellationToken).ConfigureAwait(false);

                progress?.Report(60);
                counts = BuildDatabase(dbPath, objectsDir, manifest, previous, force, cancellationToken);
                TryUpdateMeta(dbPath, new Dictionary<string, string>
                {
                    ["nbx_code"] = code,
                    ["nbx_t"] = currentT.ToString(CultureInfo.InvariantCulture),
                    ["nbx_q"] = currentQ.ToString(CultureInfo.InvariantCulture),
                    ["nbx_v"] = manifest.BodyVersion.ToString(CultureInfo.InvariantCulture),
                    ["nbx_g"] = manifest.BodyGeneration.ToString(CultureInfo.InvariantCulture),
                    ["nbx_c"] = manifest.BodyCount.ToString(CultureInfo.InvariantCulture),
                    ["nbx_at"] = manifest.BodyAt,
                    ["key_checked_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                });

                _logger.LogInformation(
                    "Base Nebula actualizada: {Movies} películas, {Series} series, {MovieLinks} enlaces película, {EpisodeLinks} enlaces episodio",
                    counts.Movies,
                    counts.Series,
                    counts.MovieLinks,
                    counts.EpisodeLinks);
            }

            progress?.Report(75);
            var exportSummary = _strmExporter.Export(
                dbPath,
                strmOutPath,
                proxyBaseUrl,
                config.PreferredQuality,
                config.QualityFilter,
                config.AudioFilter,
                config.MaxMirrors,
                cancellationToken);

            TryUpdateMeta(dbPath, new Dictionary<string, string>
            {
                ["exported_t"] = currentT.ToString(CultureInfo.InvariantCulture),
                ["exported_q"] = currentQ.ToString(CultureInfo.InvariantCulture),
                ["exported_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["exported_out"] = normOutPath,
                ["exported_proxy"] = normProxy,
                ["exported_prefer"] = normPrefer,
                ["exported_quality"] = normQuality,
                ["exported_audio"] = normAudio,
                ["exported_max_mirrors"] = normMaxMirrors,
            });

            progress?.Report(100);
            var doneMsg = $"Sincronizado (t={currentT}, q={currentQ}): {counts.Movies} pelis, {counts.Series} series. STRM nuevos={exportSummary.NewFiles}, actualizados={exportSummary.UpdatedFiles}, huérfanos={exportSummary.DeletedOrphans}.";
            return new SyncResult(true, currentT, currentQ, counts, exportSummary, doneMsg);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public static Dictionary<string, string> ReadMeta(string dbPath)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(dbPath))
        {
            return result;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM _nebula_meta";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
        }
        catch (SqliteException)
        {
        }

        return result;
    }

    public static NebulaMapping.CatalogCounts? ReadCounts(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            return null;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
            conn.Open();
            var movies = ScalarCount(conn, "SELECT COUNT(*) FROM pelis");
            var series = ScalarCount(conn, "SELECT COUNT(*) FROM series");
            var movieLinks = ScalarCount(conn, "SELECT COUNT(*) FROM enlaces_pelis");
            var episodeLinks = ScalarCount(conn, "SELECT COUNT(*) FROM enlaces_series");
            return new NebulaMapping.CatalogCounts(movies, series, movieLinks, episodeLinks, 0);
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static int ScalarCount(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void TryUpdateMeta(string dbPath, Dictionary<string, string> values)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var create = conn.CreateCommand())
            {
                create.Transaction = tx;
                create.CommandText = "CREATE TABLE IF NOT EXISTS _nebula_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)";
                create.ExecuteNonQuery();
            }

            using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = "INSERT OR REPLACE INTO _nebula_meta (key, value) VALUES ($k, $v)";
            foreach (var (k, v) in values)
            {
                upsert.Parameters.Clear();
                upsert.Parameters.AddWithValue("$k", k);
                upsert.Parameters.AddWithValue("$v", v);
                upsert.ExecuteNonQuery();
            }

            tx.Commit();
        }
        catch (SqliteException)
        {
        }
    }

    private async Task<string> FetchDailyCodeAsync(HttpClient http, IReadOnlyList<string> keyUrls, CancellationToken ct)
    {
        string? bestCode = null;
        long bestTs = -1;
        var errors = new List<string>();

        foreach (var url in keyUrls)
        {
            try
            {
                var raw = await FetchBytesWithRetryAsync(http, url, fresh: true, ct).ConfigureAwait(false);
                using var doc = NebulaCrypto.VerifyManifest(raw);
                var root = doc.RootElement;
                var code = NebulaCrypto.NormalizeCode(root.TryGetProperty("c", out var cEl) ? cEl.GetString() : string.Empty);
                if (!NebulaCrypto.IsValidBase32Code(code))
                {
                    throw new InvalidDataException("Formato de código diario inválido.");
                }

                var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var parsedTs) ? parsedTs : 0;
                if (bestCode is null || ts > bestTs)
                {
                    bestCode = code;
                    bestTs = ts;
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (bestCode is null)
        {
            throw new InvalidOperationException("No se pudo obtener la clave diaria: " + string.Join("; ", errors));
        }

        return bestCode;
    }

    private sealed record TableSchema(string Name, IReadOnlyList<string> Columns, int SegmentSize);
    private sealed record ObjectRef(string Name, string Hash, int TableIndex, long SegmentKey, long Sequence);
    private sealed record ManifestData(
        long HeadTimestamp,
        long BodySequence,
        long BodyVersion,
        long BodyGeneration,
        long BodyCount,
        string BodyAt,
        byte[] DataEncKey,
        byte[] DataMacKey,
        IReadOnlyList<TableSchema> Schema,
        IReadOnlyList<ObjectRef> Segments,
        IReadOnlyList<ObjectRef> Deltas,
        IReadOnlyList<string> ExtraMirrors);

    private async Task<ManifestData> ReadManifestAsync(
        HttpClient http,
        List<string> mirrors,
        string code,
        CancellationToken ct)
    {
        JsonDocument? bestDoc = null;
        string? bestBase = null;
        long bestT = -1;
        long bestQ = -1;
        var errors = new List<string>();

        foreach (var baseUrl in mirrors.ToList())
        {
            try
            {
                var raw = await FetchBytesWithRetryAsync(http, baseUrl + NebulaCrypto.DefaultFingerprint, fresh: true, ct).ConfigureAwait(false);
                var head = NebulaCrypto.VerifyManifest(raw);
                var t = GetLongProp(head.RootElement, "t");
                var q = GetLongProp(head.RootElement, "q");

                if (bestDoc is null || (t > bestT || (t == bestT && q > bestQ)))
                {
                    bestDoc?.Dispose();
                    bestDoc = head;
                    bestBase = baseUrl;
                    bestT = t;
                    bestQ = q;
                }
                else
                {
                    head.Dispose();
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (bestDoc is null || bestBase is null)
        {
            throw new InvalidOperationException("No se pudo descargar el manifiesto: " + string.Join("; ", errors));
        }

        using (bestDoc)
        {
            mirrors.Remove(bestBase);
            mirrors.Insert(0, bestBase);

            var root = bestDoc.RootElement;
            var (slotId, slotEnc, slotMac) = NebulaCrypto.SlotKeys(code);
            if (!root.TryGetProperty("w", out var wObj) ||
                !wObj.TryGetProperty(slotId, out var wrapEl) ||
                wrapEl.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Código no válido o revocado para este manifiesto.");
            }

            var dataKey = NebulaCrypto.OpenBox(slotEnc, slotMac, Convert.FromBase64String(wrapEl.GetString()!));
            var (dataEnc, dataMac) = NebulaCrypto.Derive(dataKey);

            var boxBytes = Convert.FromBase64String(root.GetProperty("b").GetString()!);
            using var bodyDoc = NebulaCrypto.Unpack(NebulaCrypto.OpenBox(dataEnc, dataMac, boxBytes));
            var body = bodyDoc.RootElement;

            var schema = new List<TableSchema>();
            foreach (var item in body.GetProperty("schema").EnumerateArray())
            {
                var tName = item.GetProperty("name").GetString() ?? string.Empty;
                var segSize = item.TryGetProperty("seg", out var sEl) && sEl.TryGetInt32(out var sVal) ? sVal : 0;
                var cols = item.GetProperty("cols").EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToList();
                schema.Add(new TableSchema(tName, cols, segSize));
            }

            if (schema.Count < 3 ||
                schema[0].Name != "rb_titles" ||
                schema[1].Name != "rb_movie_links" ||
                schema[2].Name != "rb_episode_links")
            {
                throw new InvalidDataException("Esquema de catálogo Nebula inesperado.");
            }

            var segments = ParseRefs(body, "seg");
            var deltas = ParseRefs(body, "dl");
            var extraMirrors = new List<string>();
            if (body.TryGetProperty("m", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mEl.EnumerateArray())
                {
                    var s = m.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        extraMirrors.Add(s);
                    }
                }
            }

            return new ManifestData(
                bestT,
                GetLongProp(body, "q"),
                GetLongProp(body, "v"),
                GetLongProp(body, "g"),
                GetLongProp(body, "c"),
                GetScalarProp(body, "at"),
                dataEnc,
                dataMac,
                schema,
                segments,
                deltas,
                extraMirrors);
        }
    }

    private async Task EnsureObjectsAsync(
        HttpClient http,
        List<string> mirrors,
        string objectsDir,
        IReadOnlyList<ObjectRef> refs,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var unique = new Dictionary<string, ObjectRef>(StringComparer.Ordinal);
        foreach (var r in refs)
        {
            unique[r.Name] = r;
        }

        var missing = unique.Values.Where(r => !IsObjectValid(objectsDir, r)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Faltan {Count} objetos en caché; descargando...", missing.Count);

        if (missing.Count >= 5)
        {
            try
            {
                var loaded = await PrefetchArchiveAsync(http, objectsDir, unique.Keys.ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
                _logger.LogInformation("Paquete tar.gz de catálogo: {Loaded} objetos extraídos.", loaded);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo usar el paquete tar.gz; descargando objetos uno a uno.");
            }

            missing = unique.Values.Where(r => !IsObjectValid(objectsDir, r)).ToList();
        }

        for (var i = 0; i < missing.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = missing[i];
            await DownloadAndVerifyObjectAsync(http, mirrors, objectsDir, item, ct).ConfigureAwait(false);
            progress?.Report(25 + (35.0 * (i + 1) / missing.Count));
        }
    }

    private async Task<int> PrefetchArchiveAsync(HttpClient http, string objectsDir, HashSet<string> wanted, CancellationToken ct)
    {
        using var resp = await http.GetAsync(DefaultArchiveUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);

        var loaded = 0;
        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false)) != null)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
            {
                continue;
            }

            var slashIdx = entry.Name.IndexOf('/');
            var relative = slashIdx >= 0 ? entry.Name[(slashIdx + 1)..] : entry.Name;
            if (!relative.StartsWith("o/", StringComparison.Ordinal))
            {
                continue;
            }

            var name = Path.GetFileName(relative);
            if (!wanted.Contains(name) || !SafeObjectNameRegex().IsMatch(name) || entry.DataStream is null)
            {
                continue;
            }

            using var ms = new MemoryStream();
            await entry.DataStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            AtomicWrite(Path.Combine(objectsDir, name), ms.ToArray());
            loaded++;
        }

        return loaded;
    }

    private async Task<byte[]> DownloadAndVerifyObjectAsync(
        HttpClient http,
        List<string> mirrors,
        string objectsDir,
        ObjectRef obj,
        CancellationToken ct)
    {
        if (!SafeObjectNameRegex().IsMatch(obj.Name))
        {
            throw new InvalidDataException($"Nombre de objeto inválido: {obj.Name}");
        }

        var path = Path.Combine(objectsDir, obj.Name);
        if (IsObjectValid(objectsDir, obj))
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }

        Exception? lastErr = null;
        foreach (var baseUrl in mirrors.ToList())
        {
            try
            {
                var data = await FetchBytesWithRetryAsync(http, baseUrl + "o/" + obj.Name, fresh: false, ct).ConfigureAwait(false);
                var digest = NebulaCrypto.Sha256HexPrefix(data, 16);
                if (!string.Equals(digest, obj.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new CryptographicException($"Hash inválido para o/{obj.Name}");
                }

                mirrors.Remove(baseUrl);
                mirrors.Insert(0, baseUrl);
                AtomicWrite(path, data);
                return data;
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }
        }

        throw new InvalidOperationException($"No se pudo descargar o/{obj.Name}: {lastErr?.Message}", lastErr);
    }

    private static bool IsObjectValid(string objectsDir, ObjectRef obj)
    {
        if (!SafeObjectNameRegex().IsMatch(obj.Name) || string.IsNullOrEmpty(obj.Hash))
        {
            return false;
        }

        var path = Path.Combine(objectsDir, obj.Name);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var data = File.ReadAllBytes(path);
            var digest = NebulaCrypto.Sha256HexPrefix(data, 16);
            return string.Equals(digest, obj.Hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private NebulaMapping.CatalogCounts BuildDatabase(
        string dbPath,
        string objectsDir,
        ManifestData manifest,
        Dictionary<string, string> previousMeta,
        bool force,
        CancellationToken ct)
    {
        var tempPath = $"{dbPath}.new.{Environment.ProcessId}";
        if (File.Exists(tempPath))
        {
            File.Delete(tempPath);
        }

        NebulaMapping.CatalogCounts counts;
        using (var conn = new SqliteConnection($"Data Source={tempPath}"))
        {
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-131072;";
                pragma.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction();
            try
            {
                CreateRawTables(conn, tx, manifest.Schema);

                foreach (var seg in manifest.Segments)
                {
                    ct.ThrowIfCancellationRequested();
                    var rawBytes = File.ReadAllBytes(Path.Combine(objectsDir, seg.Name));
                    using var doc = NebulaCrypto.Unpack(NebulaCrypto.OpenBox(manifest.DataEncKey, manifest.DataMacKey, rawBytes));
                    var table = manifest.Schema[seg.TableIndex];
                    var low = seg.SegmentKey * table.SegmentSize;
                    var high = low + table.SegmentSize;

                    using (var del = conn.CreateCommand())
                    {
                        del.Transaction = tx;
                        del.CommandText = $"DELETE FROM {NebulaMapping.QuoteIdent(table.Name)} WHERE id >= $low AND id < $high";
                        del.Parameters.AddWithValue("$low", low);
                        del.Parameters.AddWithValue("$high", high);
                        del.ExecuteNonQuery();
                    }

                    if (doc.RootElement.TryGetProperty("r", out var rowsEl))
                    {
                        InsertRows(conn, tx, table, rowsEl);
                    }
                }

                foreach (var delta in manifest.Deltas.OrderBy(d => d.Sequence))
                {
                    ct.ThrowIfCancellationRequested();
                    var rawBytes = File.ReadAllBytes(Path.Combine(objectsDir, delta.Name));
                    using var doc = NebulaCrypto.Unpack(NebulaCrypto.OpenBox(manifest.DataEncKey, manifest.DataMacKey, rawBytes));
                    ApplyDelta(conn, tx, manifest.Schema, doc.RootElement);
                }

                using (var idx = conn.CreateCommand())
                {
                    idx.Transaction = tx;
                    idx.CommandText = $"""
                        CREATE INDEX IF NOT EXISTS _nbx_titles_type ON {NebulaMapping.QuoteIdent(manifest.Schema[0].Name)} (media_type);
                        CREATE INDEX IF NOT EXISTS _nbx_movie_title ON {NebulaMapping.QuoteIdent(manifest.Schema[1].Name)} (title_id);
                        CREATE INDEX IF NOT EXISTS _nbx_ep_title ON {NebulaMapping.QuoteIdent(manifest.Schema[2].Name)} (title_id, season, episode);
                        """;
                    idx.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }

            counts = NebulaMapping.BuildCompat(conn, manifest.Schema.Select(s => s.Name).ToList());

            using (var metaTx = conn.BeginTransaction())
            {
                using (var createMeta = conn.CreateCommand())
                {
                    createMeta.Transaction = metaTx;
                    createMeta.CommandText = "CREATE TABLE IF NOT EXISTS _nebula_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL); DELETE FROM _nebula_meta;";
                    createMeta.ExecuteNonQuery();
                }

                var metaItems = new Dictionary<string, string>
                {
                    ["source_type"] = "nebula",
                    ["nbx_fpr"] = NebulaCrypto.DefaultFingerprint,
                    ["nbx_t"] = manifest.HeadTimestamp.ToString(CultureInfo.InvariantCulture),
                    ["nbx_q"] = manifest.BodySequence.ToString(CultureInfo.InvariantCulture),
                    ["nbx_v"] = manifest.BodyVersion.ToString(CultureInfo.InvariantCulture),
                    ["nbx_g"] = manifest.BodyGeneration.ToString(CultureInfo.InvariantCulture),
                    ["nbx_c"] = manifest.BodyCount.ToString(CultureInfo.InvariantCulture),
                    ["nbx_at"] = manifest.BodyAt,
                    ["imported_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                    ["movie_count"] = counts.Movies.ToString(CultureInfo.InvariantCulture),
                    ["series_count"] = counts.Series.ToString(CultureInfo.InvariantCulture),
                    ["movie_links"] = counts.MovieLinks.ToString(CultureInfo.InvariantCulture),
                    ["episode_links"] = counts.EpisodeLinks.ToString(CultureInfo.InvariantCulture),
                };

                using var insMeta = conn.CreateCommand();
                insMeta.Transaction = metaTx;
                insMeta.CommandText = "INSERT INTO _nebula_meta (key, value) VALUES ($k, $v)";
                foreach (var (k, v) in metaItems)
                {
                    insMeta.Parameters.Clear();
                    insMeta.Parameters.AddWithValue("$k", k);
                    insMeta.Parameters.AddWithValue("$v", v);
                    insMeta.ExecuteNonQuery();
                }

                metaTx.Commit();
            }

            using (var check = conn.CreateCommand())
            {
                check.CommandText = "PRAGMA integrity_check";
                var integrity = Convert.ToString(check.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Fallo de integridad SQLite: {integrity}");
                }
            }

            if (!force && previousMeta.Count > 0)
            {
                CheckDrop("movie_count", counts.Movies, previousMeta);
                CheckDrop("series_count", counts.Series, previousMeta);
                CheckDrop("movie_links", counts.MovieLinks, previousMeta);
                CheckDrop("episode_links", counts.EpisodeLinks, previousMeta);
            }
        }

        SqliteConnection.ClearAllPools();

        var prevPath = dbPath + ".prev";
        if (File.Exists(dbPath))
        {
            File.Move(dbPath, prevPath, overwrite: true);
        }

        File.Move(tempPath, dbPath, overwrite: true);
        return counts;
    }

    private static void CheckDrop(string key, int newCount, Dictionary<string, string> previousMeta)
    {
        var oldCount = GetLongMeta(previousMeta, key);
        if (oldCount > 0 && newCount < oldCount * 0.8)
        {
            throw new InvalidDataException($"Caída sospechosa de {key}: {oldCount} -> {newCount}");
        }
    }

    private static void CreateRawTables(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<TableSchema> schema)
    {
        foreach (var table in schema)
        {
            var cols = table.Columns.Select(c =>
                string.Equals(c, "id", StringComparison.Ordinal)
                    ? $"{NebulaMapping.QuoteIdent(c)} INTEGER PRIMARY KEY"
                    : NebulaMapping.QuoteIdent(c));
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"CREATE TABLE {NebulaMapping.QuoteIdent(table.Name)} ({string.Join(", ", cols)})";
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertRows(SqliteConnection conn, SqliteTransaction tx, TableSchema table, JsonElement rowsEl)
    {
        if (rowsEl.ValueKind != JsonValueKind.Array || rowsEl.GetArrayLength() == 0)
        {
            return;
        }

        var colCount = table.Columns.Count;
        var placeholders = string.Join(",", Enumerable.Range(0, colCount).Select(i => $"$p{i}"));
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT OR REPLACE INTO {NebulaMapping.QuoteIdent(table.Name)} VALUES ({placeholders})";

        var parameters = new SqliteParameter[colCount];
        for (var i = 0; i < colCount; i++)
        {
            parameters[i] = cmd.CreateParameter();
            parameters[i].ParameterName = $"$p{i}";
            cmd.Parameters.Add(parameters[i]);
        }

        foreach (var row in rowsEl.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != colCount)
            {
                throw new InvalidDataException($"Fila con columnas inesperadas en {table.Name}.");
            }

            var idx = 0;
            foreach (var cell in row.EnumerateArray())
            {
                parameters[idx++].Value = ToSqliteValue(cell);
            }

            cmd.ExecuteNonQuery();
        }
    }

    private static void ApplyDelta(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<TableSchema> schema, JsonElement delta)
    {
        if (delta.TryGetProperty("u", out var upserts) && upserts.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in upserts.EnumerateArray())
            {
                var tableIdx = item[0].GetInt32();
                InsertRows(conn, tx, schema[tableIdx], item[1]);
            }
        }

        if (delta.TryGetProperty("d", out var deletes) && deletes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in deletes.EnumerateArray())
            {
                var tableIdx = item[0].GetInt32();
                var tableName = NebulaMapping.QuoteIdent(schema[tableIdx].Name);
                var ids = item[1].EnumerateArray().Select(v => v.GetInt64()).ToList();
                for (var start = 0; start < ids.Count; start += 500)
                {
                    var chunk = ids.Skip(start).Take(500).ToList();
                    if (chunk.Count == 0)
                    {
                        continue;
                    }

                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    var marks = string.Join(",", chunk.Select((_, idx) => $"$id{idx}"));
                    cmd.CommandText = $"DELETE FROM {tableName} WHERE id IN ({marks})";
                    for (var i = 0; i < chunk.Count; i++)
                    {
                        cmd.Parameters.AddWithValue($"$id{i}", chunk[i]);
                    }

                    cmd.ExecuteNonQuery();
                }
            }
        }
    }

    private static object ToSqliteValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => DBNull.Value,
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.String => el.GetString() ?? string.Empty,
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        _ => el.GetRawText(),
    };

    private static List<ObjectRef> ParseRefs(JsonElement body, string propertyName)
    {
        var list = new List<ObjectRef>();
        if (!body.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var el in arr.EnumerateArray())
        {
            list.Add(new ObjectRef(
                el.GetProperty("n").GetString() ?? string.Empty,
                el.GetProperty("h").GetString() ?? string.Empty,
                el.TryGetProperty("t", out var tEl) && tEl.TryGetInt32(out var t) ? t : 0,
                GetLongProp(el, "k"),
                GetLongProp(el, "q")));
        }

        return list;
    }

    private static async Task<byte[]> FetchBytesWithRetryAsync(HttpClient http, string url, bool fresh, CancellationToken ct)
    {
        if (fresh)
        {
            var bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
            url += (url.Contains('?') ? "&" : "?") + "_=" + bucket;
        }

        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var delay = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    if (delay > TimeSpan.FromSeconds(30) || attempt == 2)
                    {
                        throw new HttpRequestException($"HTTP 429 en {url}");
                    }

                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                if ((int)resp.StatusCode >= 500 && attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1500 * (attempt + 1)), ct).ConfigureAwait(false);
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 2 && ex is HttpRequestException or TaskCanceledException)
            {
                last = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(1500 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }

        throw last ?? new HttpRequestException($"No se pudo descargar {url}");
    }

    private static void AtomicWrite(string path, byte[] data)
    {
        var temp = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        File.WriteAllBytes(temp, data);
        File.Move(temp, path, overwrite: true);
    }

    private static List<string> SplitUrls(string? raw, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        return source
            .Split(new[] { ',', '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith('/') ? url : url + "/";

    private static long GetLongProp(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var parsed) ? parsed : 0;

    private static string GetScalarProp(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return string.Empty;
        }

        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : v.GetRawText();
    }

    private static long GetLongMeta(Dictionary<string, string> meta, string key)
        => meta.TryGetValue(key, out var val) && long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : -1;
}
