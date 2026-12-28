using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Crypto;

namespace Nebula.Jellyfin.Plugin.Export;

/// <summary>
/// Exporta películas y series de nebula.db a ficheros .strm incrementales para Jellyfin.
/// </summary>
public sealed partial class NebulaStrmExporter
{
    private static readonly string[] QualityFallbackOrder =
    {
        "1080p", "1080p (R)", "4K HDR10", "4K HDR10+", "4K", "4K (R) HDR10",
        "DV HDR10", "DV HDR10+", "DV HDR", "DV", "HD HDR10", "HD", "SD",
    };

    private readonly ILogger<NebulaStrmExporter> _logger;

    [GeneratedRegex(@"[\\/:*?""<>|]+")]
    private static partial Regex UnsafePathCharsRegex();

    [GeneratedRegex(@"^https://1fichier\.com/\?[a-zA-Z0-9]+$")]
    private static partial Regex FichierUrlRegex();

    [GeneratedRegex(@"^nebula://[A-Za-z0-9._-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex NebulaRefRegex();

    public NebulaStrmExporter(ILogger<NebulaStrmExporter> logger)
    {
        _logger = logger;
    }

    public sealed record ExportSummary(
        [property: JsonPropertyName("movies")] int Movies,
        [property: JsonPropertyName("movieVersions")] int MovieVersions,
        [property: JsonPropertyName("series")] int Series,
        [property: JsonPropertyName("episodes")] int Episodes,
        [property: JsonPropertyName("episodeVersions")] int EpisodeVersions,
        [property: JsonPropertyName("newFiles")] int NewFiles,
        [property: JsonPropertyName("updatedFiles")] int UpdatedFiles,
        [property: JsonPropertyName("unchangedFiles")] int UnchangedFiles,
        [property: JsonPropertyName("deletedOrphans")] int DeletedOrphans,
        [property: JsonIgnore] IReadOnlyList<string>? ChangedPaths = null);

    public ExportSummary Export(
        string dbPath,
        string outDir,
        string proxyBaseUrl,
        string? prefer = "1080p ESP",
        string? qualityFilter = null,
        string? audioFilter = null,
        int maxMirrors = 8,
        CancellationToken ct = default)
    {
        if (!File.Exists(dbPath))
        {
            throw new FileNotFoundException("No existe la base de datos Nebula.", dbPath);
        }

        var moviesDir = Path.Combine(outDir, "movies");
        var tvDir = Path.Combine(outDir, "tvshows");
        Directory.CreateDirectory(moviesDir);
        Directory.CreateDirectory(tvDir);

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();

        var validPaths = new HashSet<string>(StringComparer.Ordinal);
        var changedPaths = new List<string>();
        int newFiles = 0, updatedFiles = 0, unchangedFiles = 0;

        var (mCount, mVer, mNew, mUpd, mUnch) = ExportMovies(
            conn, moviesDir, proxyBaseUrl, prefer, qualityFilter, audioFilter, maxMirrors, validPaths, changedPaths, ct);
        newFiles += mNew;
        updatedFiles += mUpd;
        unchangedFiles += mUnch;

        var (sCount, eCount, eVer, sNew, sUpd, sUnch) = ExportSeries(
            conn, tvDir, proxyBaseUrl, prefer, qualityFilter, audioFilter, maxMirrors, validPaths, changedPaths, ct);
        newFiles += sNew;
        updatedFiles += sUpd;
        unchangedFiles += sUnch;

        var deleted = DeleteOrphans(moviesDir, validPaths, changedPaths) + DeleteOrphans(tvDir, validPaths, changedPaths);

        _logger.LogInformation(
            "Exportación .strm completa: {Movies} películas ({MVer} versiones), {Series} series/{Eps} episodios ({EVer} versiones). Nuevos={New}, Actualizados={Upd}, Sin cambios={Unch}, Huérfanos eliminados={Del}",
            mCount, mVer, sCount, eCount, eVer, newFiles, updatedFiles, unchangedFiles, deleted);

        return new ExportSummary(mCount, mVer, sCount, eCount, eVer, newFiles, updatedFiles, unchangedFiles, deleted, changedPaths);
    }

    public static string SafeName(string? value, int maxLen = 180)
    {
        var s = UnsafePathCharsRegex().Replace(string.IsNullOrEmpty(value) ? "Unknown" : value, "_").Trim(' ', '.');
        if (s.Length > maxLen)
        {
            s = s[..maxLen];
        }

        return string.IsNullOrEmpty(s) ? "Unknown" : s;
    }

    public static string NormalizeAudioTag(string? audio)
    {
        if (string.IsNullOrWhiteSpace(audio))
        {
            return string.Empty;
        }

        var parts = audio.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToUpperInvariant())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        return parts.Count switch
        {
            0 => string.Empty,
            1 => parts[0],
            2 => string.Join("+", parts),
            _ => "MULTI",
        };
    }

    public static string VersionTag(string? quality, string? audio)
    {
        var q = (quality ?? string.Empty).Trim();
        var a = NormalizeAudioTag(audio);
        if (!string.IsNullOrEmpty(q) && !string.IsNullOrEmpty(a))
        {
            return $"{q} {a}";
        }

        return !string.IsNullOrEmpty(q) ? q : (!string.IsNullOrEmpty(a) ? a : "Default");
    }

    public static string PickPreferred(IEnumerable<string> versions, string? prefer)
    {
        var list = versions.ToList();
        if (list.Count == 0)
        {
            return "Default";
        }

        if (!string.IsNullOrWhiteSpace(prefer))
        {
            var exact = list.FirstOrDefault(v => string.Equals(v, prefer, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var firstWord = prefer.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrEmpty(firstWord))
            {
                var prefixMatch = list.FirstOrDefault(v => v.StartsWith(firstWord, StringComparison.OrdinalIgnoreCase));
                if (prefixMatch is not null)
                {
                    return prefixMatch;
                }
            }
        }

        foreach (var q in QualityFallbackOrder)
        {
            var match = list.FirstOrDefault(v => v.StartsWith(q, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return list[0];
    }

    public static string BuildStrmUrl(IReadOnlyList<string> links, string proxyBaseUrl, int maxMirrors)
    {
        IEnumerable<string> selected = links;
        if (maxMirrors > 0 && links.Count > maxMirrors)
        {
            selected = links.Take(maxMirrors);
        }

        var ids = string.Join(",", selected.Select(Uri.EscapeDataString));
        return $"{proxyBaseUrl.TrimEnd('/')}/Nebula/Play?ids={ids}";
    }

    private sealed class VersionGroup
    {
        public Dictionary<string, List<string>> Versions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime?> MaxUpdated { get; } = new(StringComparer.Ordinal);
    }

    private static (int Movies, int Versions, int New, int Updated, int Unchanged) ExportMovies(
        SqliteConnection conn,
        string outRoot,
        string proxyBaseUrl,
        string? prefer,
        string? qualityFilter,
        string? audioFilter,
        int maxMirrors,
        HashSet<string> validPaths,
        List<string> changedPaths,
        CancellationToken ct)
    {
        var movies = new Dictionary<(long Tmdb, string Title, string Fecha), VersionGroup>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT p.tmdb, p.titulo, p.fecha, e.link, e.calidad, e.audio, e.updated " +
                "FROM enlaces_pelis e JOIN pelis p ON e.tmdb = p.tmdb " +
                "ORDER BY p.titulo, e.calidad DESC, e.updated DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var tmdb = reader.GetInt64(0);
                var title = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1);
                var fecha = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var link = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                var cal = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                var audio = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                var updated = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);

                if (!PassesFilter(cal, audio, qualityFilter, audioFilter) || !IsValidLink(link))
                {
                    continue;
                }

                var key = (tmdb, title, fecha);
                if (!movies.TryGetValue(key, out var group))
                {
                    group = new VersionGroup();
                    movies[key] = group;
                }

                var vtag = VersionTag(cal, audio);
                if (!group.Versions.TryGetValue(vtag, out var list))
                {
                    list = new List<string>();
                    group.Versions[vtag] = list;
                    group.MaxUpdated[vtag] = null;
                }

                list.Add(link);
                var ts = ParseUpdatedDate(updated);
                if (ts.HasValue && (!group.MaxUpdated[vtag].HasValue || ts > group.MaxUpdated[vtag]))
                {
                    group.MaxUpdated[vtag] = ts;
                }
            }
        }

        int mCount = 0, vCount = 0, nCount = 0, uCount = 0, uncCount = 0;
        foreach (var ((_, title, fecha), group) in movies)
        {
            ct.ThrowIfCancellationRequested();
            var year = fecha.Length >= 4 ? fecha[..4] : string.Empty;
            var folderName = !string.IsNullOrEmpty(year) ? $"{SafeName(title)} ({year})" : SafeName(title);
            var folder = Path.Combine(outRoot, folderName);

            var allLinks = group.Versions.Values.SelectMany(v => v).ToList();
            var preferred = PickPreferred(group.Versions.Keys, prefer);

            foreach (var (vkey, links) in group.Versions)
            {
                var fileName = vkey == preferred
                    ? $"{folderName}.strm"
                    : $"{folderName} - {SafeName(vkey, 60)}.strm";
                var fullPath = Path.GetFullPath(Path.Combine(folder, fileName));
                validPaths.Add(fullPath);

                var linkSet = new HashSet<string>(links, StringComparer.Ordinal);
                var combined = links.Concat(allLinks.Where(l => !linkSet.Contains(l))).ToList();
                var url = BuildStrmUrl(combined, proxyBaseUrl, maxMirrors);

                var status = WriteStrm(fullPath, url, group.MaxUpdated[vkey]);
                if (status == WriteState.New)
                {
                    nCount++;
                    changedPaths.Add(fullPath);
                }
                else if (status == WriteState.Updated) uCount++;
                else uncCount++;
                vCount++;
            }

            mCount++;
        }

        return (mCount, vCount, nCount, uCount, uncCount);
    }

    private static (int Series, int Episodes, int Versions, int New, int Updated, int Unchanged) ExportSeries(
        SqliteConnection conn,
        string outRoot,
        string proxyBaseUrl,
        string? prefer,
        string? qualityFilter,
        string? audioFilter,
        int maxMirrors,
        HashSet<string> validPaths,
        List<string> changedPaths,
        CancellationToken ct)
    {
        var shows = new Dictionary<(long Tmdb, string Title, string Fecha), Dictionary<(int Season, int Episode), VersionGroup>>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT s.tmdb, s.titulo, s.fecha, e.temporada, e.episodio, e.link, e.calidad, e.audio, e.updated " +
                "FROM enlaces_series e JOIN series s ON e.tmdb = s.tmdb " +
                "ORDER BY s.titulo, e.temporada, e.episodio, e.calidad DESC, e.updated DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.IsDBNull(3) || reader.IsDBNull(4))
                {
                    continue;
                }

                var tmdb = reader.GetInt64(0);
                var title = reader.IsDBNull(1) ? "Unknown" : reader.GetString(1);
                var fecha = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var season = reader.GetInt32(3);
                var episode = reader.GetInt32(4);
                var link = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                var cal = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
                var audio = reader.IsDBNull(7) ? string.Empty : reader.GetString(7);
                var updated = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);

                if (!PassesFilter(cal, audio, qualityFilter, audioFilter) || !IsValidLink(link))
                {
                    continue;
                }

                var showKey = (tmdb, title, fecha);
                if (!shows.TryGetValue(showKey, out var eps))
                {
                    eps = new Dictionary<(int, int), VersionGroup>();
                    shows[showKey] = eps;
                }

                var epKey = (season, episode);
                if (!eps.TryGetValue(epKey, out var group))
                {
                    group = new VersionGroup();
                    eps[epKey] = group;
                }

                var vtag = VersionTag(cal, audio);
                if (!group.Versions.TryGetValue(vtag, out var list))
                {
                    list = new List<string>();
                    group.Versions[vtag] = list;
                    group.MaxUpdated[vtag] = null;
                }

                list.Add(link);
                var ts = ParseUpdatedDate(updated);
                if (ts.HasValue && (!group.MaxUpdated[vtag].HasValue || ts > group.MaxUpdated[vtag]))
                {
                    group.MaxUpdated[vtag] = ts;
                }
            }
        }

        int sCount = 0, eCount = 0, vCount = 0, nCount = 0, uCount = 0, uncCount = 0;
        foreach (var ((_, title, fecha), eps) in shows)
        {
            ct.ThrowIfCancellationRequested();
            var year = fecha.Length >= 4 ? fecha[..4] : string.Empty;
            var showDir = !string.IsNullOrEmpty(year) ? $"{SafeName(title)} ({year})" : SafeName(title);

            foreach (var ((season, episode), group) in eps)
            {
                var seasonDir = $"Season {season:D2}";
                var baseName = $"{SafeName(title)} - S{season:D2}E{episode:D2}";
                var allLinks = group.Versions.Values.SelectMany(v => v).ToList();
                var preferred = PickPreferred(group.Versions.Keys, prefer);

                foreach (var (vkey, links) in group.Versions)
                {
                    var fileName = vkey == preferred
                        ? $"{baseName}.strm"
                        : $"{baseName} - {SafeName(vkey, 60)}.strm";
                    var fullPath = Path.GetFullPath(Path.Combine(outRoot, showDir, seasonDir, fileName));
                    validPaths.Add(fullPath);

                    var linkSet = new HashSet<string>(links, StringComparer.Ordinal);
                    var combined = links.Concat(allLinks.Where(l => !linkSet.Contains(l))).ToList();
                    var url = BuildStrmUrl(combined, proxyBaseUrl, maxMirrors);

                    var status = WriteStrm(fullPath, url, group.MaxUpdated[vkey]);
                    if (status == WriteState.New)
                    {
                        nCount++;
                        changedPaths.Add(fullPath);
                    }
                    else if (status == WriteState.Updated) uCount++;
                    else uncCount++;
                    vCount++;
                }

                eCount++;
            }

            sCount++;
        }

        return (sCount, eCount, vCount, nCount, uCount, uncCount);
    }

    private enum WriteState { New, Updated, Unchanged }

    private static WriteState WriteStrm(string path, string url, DateTime? mtimeUtc)
    {
        var content = url + "\n";

        if (File.Exists(path))
        {
            try
            {
                var current = File.ReadAllText(path, Encoding.UTF8).Trim();
                if (string.Equals(current, url.Trim(), StringComparison.Ordinal))
                {
                    return WriteState.Unchanged;
                }
            }
            catch (IOException)
            {
            }

            var oldMtime = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, content, Encoding.UTF8);
            File.SetLastWriteTimeUtc(path, oldMtime);
            return WriteState.Updated;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, Encoding.UTF8);
        if (mtimeUtc.HasValue)
        {
            File.SetLastWriteTimeUtc(path, mtimeUtc.Value);
        }

        return WriteState.New;
    }

    private static int DeleteOrphans(string rootDir, HashSet<string> validPaths, List<string> changedPaths)
    {
        if (!Directory.Exists(rootDir))
        {
            return 0;
        }

        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var deleted = 0;
        foreach (var file in Directory.EnumerateFiles(rootDir, "*.strm", SearchOption.AllDirectories))
        {
            var fullFile = Path.GetFullPath(file);
            if (!validPaths.Contains(fullFile))
            {
                try
                {
                    File.Delete(fullFile);
                    deleted++;
                    changedPaths.Add(fullFile);
                    CleanupEmptyParentDirs(Path.GetDirectoryName(fullFile), fullRoot);
                }
                catch (IOException)
                {
                }
            }
        }

        return deleted;
    }

    private static void CleanupEmptyParentDirs(string? dir, string stopAtRoot)
    {
        while (!string.IsNullOrEmpty(dir))
        {
            var fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullDir, stopAtRoot, StringComparison.Ordinal)
                || !fullDir.StartsWith(stopAtRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                break;
            }

            try
            {
                if (Directory.EnumerateFileSystemEntries(fullDir).Any())
                {
                    break;
                }

                Directory.Delete(fullDir);
                dir = Path.GetDirectoryName(fullDir);
            }
            catch (IOException)
            {
                break;
            }
        }
    }

    private static bool PassesFilter(string quality, string audio, string? qualityFilter, string? audioFilter)
    {
        if (!string.IsNullOrWhiteSpace(qualityFilter) &&
            !string.Equals(quality, qualityFilter.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            var tokens = audioFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!tokens.Any(t => audio.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidLink(string link)
    {
        try
        {
            var decrypted = NebulaCrypto.DecryptLink(link).Trim();
            return FichierUrlRegex().IsMatch(decrypted) || NebulaRefRegex().IsMatch(decrypted);
        }
        catch
        {
            return false;
        }
    }

    private static DateTime? ParseUpdatedDate(string? updated)
    {
        if (string.IsNullOrWhiteSpace(updated) || updated.Length < 10)
        {
            return null;
        }

        return DateTime.TryParseExact(
            updated[..10],
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dt)
            ? dt
            : null;
    }
}
