using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Nebula.Jellyfin.Plugin.Sync;

/// <summary>
/// Mapea las tablas rb_* de Nebula hacia el esquema compatible pelis/series/enlaces_*.
/// </summary>
public static partial class NebulaMapping
{
    private static readonly Dictionary<string, string> LangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["spa"] = "ESP", ["esp"] = "ESP", ["es"] = "ESP", ["cas"] = "ESP", ["castellano"] = "ESP",
        ["lat"] = "LAT", ["latino"] = "LAT", ["es-la"] = "LAT", ["es-419"] = "LAT",
        ["eng"] = "ENG", ["en"] = "ENG", ["ing"] = "ENG",
        ["jpn"] = "JPN", ["ja"] = "JPN",
        ["fra"] = "FRA", ["fre"] = "FRA", ["fr"] = "FRA",
        ["deu"] = "DEU", ["ger"] = "DEU", ["de"] = "DEU",
        ["ita"] = "ITA", ["it"] = "ITA",
        ["por"] = "POR", ["pt"] = "POR",
        ["cat"] = "CAT", ["valenci"] = "CAT", ["valenciano"] = "CAT",
        ["glg"] = "GLG", ["gal"] = "GLG",
        ["eus"] = "EUS", ["baq"] = "EUS",
        ["rus"] = "RUS", ["ru"] = "RUS",
        ["kor"] = "KOR", ["ko"] = "KOR",
        ["chi"] = "CHI", ["zho"] = "CHI", ["zh"] = "CHI",
        ["ara"] = "ARA", ["ar"] = "ARA",
        ["tur"] = "TUR", ["tr"] = "TUR",
        ["pol"] = "POL", ["pl"] = "POL",
        ["nld"] = "NLD", ["dut"] = "NLD", ["nl"] = "NLD",
        ["swe"] = "SWE", ["sv"] = "SWE",
        ["nor"] = "NOR", ["no"] = "NOR",
        ["dan"] = "DAN", ["da"] = "DAN",
        ["fin"] = "FIN", ["fi"] = "FIN",
        ["ces"] = "CES", ["cze"] = "CES", ["cs"] = "CES",
        ["hun"] = "HUN", ["hu"] = "HUN",
        ["ell"] = "ELL", ["gre"] = "ELL", ["el"] = "ELL",
        ["heb"] = "HEB", ["he"] = "HEB",
        ["hin"] = "HIN", ["hi"] = "HIN",
        ["tha"] = "THA", ["th"] = "THA",
        ["ind"] = "IND", ["id"] = "IND",
        ["vie"] = "VIE", ["vi"] = "VIE",
        ["ukr"] = "UKR", ["uk"] = "UKR",
        ["ron"] = "RON", ["rum"] = "RON", ["ro"] = "RON",
        ["bul"] = "BUL", ["bg"] = "BUL",
        ["hrv"] = "HRV", ["sr"] = "SRP",
        ["slk"] = "SLK", ["sl"] = "SLK",
    };

    private static readonly HashSet<string> Codecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "eac3", "ac3", "dts", "mp3", "mp2", "flac", "truehd",
        "atmos", "opus", "vorbis", "pcm", "lpcm", "ddp", "dd", "dts-hd",
        "dtshd", "2ch", "6ch", "8ch", "1ch", "3ch", "4ch", "5ch", "7ch",
    };

    private static readonly HashSet<string> IgnoredLangs = new(StringComparer.OrdinalIgnoreCase)
    {
        "und", "zxx", "mul", string.Empty,
    };

    [GeneratedRegex(@"^[A-Za-z0-9_]+$")]
    private static partial Regex SafeIdentRegex();

    [GeneratedRegex(@"[,;/|]+")]
    private static partial Regex AudioSepRegex();

    public sealed record CatalogCounts(
        [property: JsonPropertyName("movies")] int Movies,
        [property: JsonPropertyName("series")] int Series,
        [property: JsonPropertyName("movieLinks")] int MovieLinks,
        [property: JsonPropertyName("episodeLinks")] int EpisodeLinks,
        [property: JsonPropertyName("skippedLinks")] int SkippedLinks);

    [GeneratedRegex(@"^nebula://[A-Za-z0-9._-]+$", RegexOptions.IgnoreCase)]
    private static partial Regex NebulaRefRegex();

    public static bool IsSupportedLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        return trimmed.StartsWith("https://1fichier.com/?", StringComparison.Ordinal)
            || NebulaRefRegex().IsMatch(trimmed);
    }

    public static string QuoteIdent(string name)
    {
        if (string.IsNullOrEmpty(name) || !SafeIdentRegex().IsMatch(name))
        {
            throw new InvalidDataException($"Nombre de tabla/columna inválido: '{name}'.");
        }

        return "\"" + name + "\"";
    }

    public static CatalogCounts BuildCompat(SqliteConnection conn, IReadOnlyList<string> tableNames)
    {
        var titlesTable = QuoteIdent(tableNames[0]);
        var moviesTable = QuoteIdent(tableNames[1]);
        var episodesTable = QuoteIdent(tableNames[2]);

        using var tx = conn.BeginTransaction();
        CreateCompatTables(conn, tx);
        ExecuteNonQuery(conn, "DELETE FROM pelis; DELETE FROM series; DELETE FROM enlaces_pelis; DELETE FROM enlaces_series; DELETE FROM version;", tx);

        var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        int movieCount = 0;
        int seriesCount = 0;

        using (var selectTitles = conn.CreateCommand())
        {
            selectTitles.Transaction = tx;
            selectTitles.CommandText = $"SELECT * FROM {titlesTable}";
            using var insertMovie = conn.CreateCommand();
            insertMovie.Transaction = tx;
            insertMovie.CommandText =
                "INSERT OR REPLACE INTO pelis (tmdb,titulo,plot,poster,fondo,categoria,genero,coleccion,duration,updated,mpaa,fecha,trailer,clearlogo,rating) " +
                "VALUES ($tmdb,$titulo,$plot,$poster,$fondo,$categoria,$genero,$coleccion,$duration,$updated,'',$fecha,'','',$rating)";

            using var insertSeries = conn.CreateCommand();
            insertSeries.Transaction = tx;
            insertSeries.CommandText =
                "INSERT OR REPLACE INTO series (tmdb,titulo,plot,poster,fondo,categoria,genero,updated,mpaa,fecha,trailer,clearlogo,rating) " +
                "VALUES ($tmdb,$titulo,$plot,$poster,$fondo,$categoria,$genero,$updated,'',$fecha,'','',$rating)";

            using var reader = selectTitles.ExecuteReader();
            var idx = GetColumnMap(reader);

            while (reader.Read())
            {
                var tmdb = GetInt(reader, idx, "tmdb_id");
                if (tmdb <= 0)
                {
                    continue;
                }

                var kind = GetStr(reader, idx, "media_type").Trim().ToLowerInvariant();
                if (kind != "movie" && kind != "series")
                {
                    continue;
                }

                var title = GetStr(reader, idx, "title").Trim();
                if (string.IsNullOrEmpty(title))
                {
                    title = "Sin título";
                }

                var overview = GetStr(reader, idx, "overview");
                var poster = FormatImage(GetStr(reader, idx, "poster"), "w500");
                var backdrop = FormatImage(GetStr(reader, idx, "backdrop"), "w1280");
                var defaultCat = kind == "movie" ? "Película" : "General";
                var category = GetStr(reader, idx, "category").Trim();
                if (string.IsNullOrEmpty(category))
                {
                    category = defaultCat;
                }

                var genres = ParseGenres(GetStr(reader, idx, "genres"));
                var fecha = FormatDate(GetStr(reader, idx, "release_date"), GetInt(reader, idx, "year"));
                var rating = GetStr(reader, idx, "rating");

                if (kind == "movie")
                {
                    insertMovie.Parameters.Clear();
                    insertMovie.Parameters.AddWithValue("$tmdb", tmdb);
                    insertMovie.Parameters.AddWithValue("$titulo", title);
                    insertMovie.Parameters.AddWithValue("$plot", overview);
                    insertMovie.Parameters.AddWithValue("$poster", poster);
                    insertMovie.Parameters.AddWithValue("$fondo", backdrop);
                    insertMovie.Parameters.AddWithValue("$categoria", category);
                    insertMovie.Parameters.AddWithValue("$genero", genres);
                    insertMovie.Parameters.AddWithValue("$coleccion", ParseCollection(GetStr(reader, idx, "collection")));
                    insertMovie.Parameters.AddWithValue("$duration", GetInt(reader, idx, "duration_sec"));
                    insertMovie.Parameters.AddWithValue("$updated", now);
                    insertMovie.Parameters.AddWithValue("$fecha", fecha);
                    insertMovie.Parameters.AddWithValue("$rating", rating);
                    insertMovie.ExecuteNonQuery();
                    movieCount++;
                }
                else
                {
                    insertSeries.Parameters.Clear();
                    insertSeries.Parameters.AddWithValue("$tmdb", tmdb);
                    insertSeries.Parameters.AddWithValue("$titulo", title);
                    insertSeries.Parameters.AddWithValue("$plot", overview);
                    insertSeries.Parameters.AddWithValue("$poster", poster);
                    insertSeries.Parameters.AddWithValue("$fondo", backdrop);
                    insertSeries.Parameters.AddWithValue("$categoria", category);
                    insertSeries.Parameters.AddWithValue("$genero", genres);
                    insertSeries.Parameters.AddWithValue("$updated", now);
                    insertSeries.Parameters.AddWithValue("$fecha", fecha);
                    insertSeries.Parameters.AddWithValue("$rating", rating);
                    insertSeries.ExecuteNonQuery();
                    seriesCount++;
                }
            }
        }

        int movieLinks = 0;
        int episodeLinks = 0;
        int skipped = 0;

        using (var selectMovies = conn.CreateCommand())
        {
            selectMovies.Transaction = tx;
            selectMovies.CommandText = $"SELECT * FROM {moviesTable}";
            using var insertLink = conn.CreateCommand();
            insertLink.Transaction = tx;
            insertLink.CommandText =
                "INSERT OR REPLACE INTO enlaces_pelis (link,tmdb,calidad,audio,info,updated) " +
                "VALUES ($link,$tmdb,$calidad,$audio,$info,$updated)";

            using var reader = selectMovies.ExecuteReader();
            var idx = GetColumnMap(reader);

            while (reader.Read())
            {
                var url = GetStr(reader, idx, "url").Trim();
                var tmdb = GetInt(reader, idx, "tmdb_id");
                if (!IsSupportedLink(url) || tmdb <= 0)
                {
                    skipped++;
                    continue;
                }

                var quality = FormatQuality(
                    GetStr(reader, idx, "quality"),
                    GetInt(reader, idx, "hdr"),
                    GetInt(reader, idx, "remux"));
                var mediainfo = GetStr(reader, idx, "mediainfo");
                var audio = FormatAudio(mediainfo, GetStr(reader, idx, "audio"));
                var info = FormatInfo(mediainfo, GetStr(reader, idx, "info"));
                var createdAt = GetStr(reader, idx, "created_at");
                if (string.IsNullOrEmpty(createdAt))
                {
                    createdAt = now;
                }

                insertLink.Parameters.Clear();
                insertLink.Parameters.AddWithValue("$link", url);
                insertLink.Parameters.AddWithValue("$tmdb", tmdb);
                insertLink.Parameters.AddWithValue("$calidad", quality);
                insertLink.Parameters.AddWithValue("$audio", audio);
                insertLink.Parameters.AddWithValue("$info", info);
                insertLink.Parameters.AddWithValue("$updated", createdAt);
                insertLink.ExecuteNonQuery();
                movieLinks++;
            }
        }

        using (var selectEps = conn.CreateCommand())
        {
            selectEps.Transaction = tx;
            selectEps.CommandText = $"SELECT * FROM {episodesTable}";
            using var insertLink = conn.CreateCommand();
            insertLink.Transaction = tx;
            insertLink.CommandText =
                "INSERT OR REPLACE INTO enlaces_series (link,tmdb,temporada,episodio,calidad,audio,info,updated) " +
                "VALUES ($link,$tmdb,$temporada,$episodio,$calidad,$audio,$info,$updated)";

            using var reader = selectEps.ExecuteReader();
            var idx = GetColumnMap(reader);

            while (reader.Read())
            {
                var url = GetStr(reader, idx, "url").Trim();
                var tmdb = GetInt(reader, idx, "tmdb_id");
                var season = GetInt(reader, idx, "season", -1);
                var episode = GetInt(reader, idx, "episode", -1);

                if (!IsSupportedLink(url) || tmdb <= 0 || season < 0 || episode < 0)
                {
                    skipped++;
                    continue;
                }

                var quality = FormatQuality(
                    GetStr(reader, idx, "quality"),
                    GetInt(reader, idx, "hdr"),
                    GetInt(reader, idx, "remux"));
                var mediainfo = GetStr(reader, idx, "mediainfo");
                var audio = FormatAudio(mediainfo, GetStr(reader, idx, "audio"));
                var info = FormatInfo(mediainfo, GetStr(reader, idx, "info"));
                var createdAt = GetStr(reader, idx, "created_at");
                if (string.IsNullOrEmpty(createdAt))
                {
                    createdAt = now;
                }

                insertLink.Parameters.Clear();
                insertLink.Parameters.AddWithValue("$link", url);
                insertLink.Parameters.AddWithValue("$tmdb", tmdb);
                insertLink.Parameters.AddWithValue("$temporada", season);
                insertLink.Parameters.AddWithValue("$episodio", episode);
                insertLink.Parameters.AddWithValue("$calidad", quality);
                insertLink.Parameters.AddWithValue("$audio", audio);
                insertLink.Parameters.AddWithValue("$info", info);
                insertLink.Parameters.AddWithValue("$updated", createdAt);
                insertLink.ExecuteNonQuery();
                episodeLinks++;
            }
        }

        ExecuteNonQuery(
            conn,
            "INSERT INTO version (version,version_addon,mensaje_inicial,mensaje_update,notificacion_update,video_intro,extra) " +
            "VALUES (1, 1, 'Nebula', '', '', '', '')",
            tx);

        tx.Commit();

        return new CatalogCounts(movieCount, seriesCount, movieLinks, episodeLinks, skipped);
    }

    private static void CreateCompatTables(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        ExecuteNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS pelis (
                tmdb INTEGER NOT NULL UNIQUE,
                titulo TEXT NOT NULL,
                plot TEXT,
                poster TEXT,
                fondo TEXT,
                categoria TEXT NOT NULL DEFAULT 'Película',
                genero TEXT DEFAULT NULL,
                coleccion TEXT DEFAULT NULL,
                duration INTEGER,
                updated TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                mpaa TEXT,
                fecha TEXT,
                trailer TEXT,
                clearlogo TEXT,
                rating TEXT,
                PRIMARY KEY(tmdb)
            );
            CREATE TABLE IF NOT EXISTS series (
                tmdb INTEGER NOT NULL UNIQUE,
                titulo TEXT NOT NULL,
                plot TEXT,
                poster TEXT,
                fondo TEXT,
                categoria TEXT NOT NULL DEFAULT 'General',
                genero TEXT,
                updated TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                mpaa TEXT,
                fecha TEXT,
                trailer TEXT,
                clearlogo TEXT,
                rating TEXT,
                PRIMARY KEY(tmdb)
            );
            CREATE TABLE IF NOT EXISTS enlaces_pelis (
                link TEXT NOT NULL UNIQUE,
                tmdb INTEGER NOT NULL,
                calidad TEXT DEFAULT '1080p',
                audio TEXT DEFAULT NULL,
                info TEXT DEFAULT NULL,
                updated TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY(link)
            );
            CREATE TABLE IF NOT EXISTS enlaces_series (
                link TEXT NOT NULL UNIQUE,
                tmdb INTEGER NOT NULL,
                temporada INTEGER NOT NULL DEFAULT 1,
                episodio INTEGER NOT NULL DEFAULT 1,
                calidad TEXT DEFAULT '1080p',
                audio TEXT DEFAULT NULL,
                info TEXT DEFAULT NULL,
                updated TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY(link)
            );
            CREATE TABLE IF NOT EXISTS version (
                version INTEGER,
                version_addon INTEGER,
                mensaje_inicial TEXT,
                mensaje_update TEXT,
                notificacion_update TEXT,
                video_intro TEXT,
                extra TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_enlaces_pelis_tmdb ON enlaces_pelis(tmdb);
            CREATE INDEX IF NOT EXISTS idx_enlaces_series_temporadas ON enlaces_series(tmdb, temporada, episodio);
            CREATE INDEX IF NOT EXISTS idx_pelis ON pelis(titulo);
            CREATE INDEX IF NOT EXISTS idx_series ON series(titulo);
            """, tx);
    }

    public static string FormatQuality(string? rawQuality, int hdr, int remux)
    {
        var q = (rawQuality ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
        {
            q = "SD";
        }

        if (hdr != 0 && !q.Contains("HDR", StringComparison.OrdinalIgnoreCase))
        {
            q += " HDR";
        }

        if (remux != 0 && !q.Contains("REMUX", StringComparison.OrdinalIgnoreCase))
        {
            q += " REMUX";
        }

        return q;
    }

    public static string FormatAudio(string? mediainfoJson, string? rawAudio)
    {
        var langs = new List<string>();

        void AddLang(string? token)
        {
            var key = (token ?? string.Empty).Trim();
            if (!LangMap.TryGetValue(key, out var normalized) || IgnoredLangs.Contains(normalized))
            {
                return;
            }

            if (!langs.Contains(normalized, StringComparer.Ordinal))
            {
                langs.Add(normalized);
            }
        }

        if (!string.IsNullOrWhiteSpace(mediainfoJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(mediainfoJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("audio", out var audioArr) &&
                    audioArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in audioArr.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (item.TryGetProperty("lang", out var langEl) && langEl.ValueKind == JsonValueKind.String)
                        {
                            AddLang(langEl.GetString());
                        }
                        else if (item.TryGetProperty("language", out var l2El) && l2El.ValueKind == JsonValueKind.String)
                        {
                            AddLang(l2El.GetString());
                        }
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (langs.Count == 0 && !string.IsNullOrWhiteSpace(rawAudio))
        {
            foreach (var token in AudioSepRegex().Split(rawAudio))
            {
                foreach (var part in token.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Codecs.Contains(part))
                    {
                        continue;
                    }

                    AddLang(part);
                }
            }
        }

        return langs.Count == 0 ? "UNK" : string.Join(",", langs);
    }

    private static string FormatInfo(string? mediainfoJson, string? fallbackInfo)
    {
        if (!string.IsNullOrWhiteSpace(mediainfoJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(mediainfoJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("video", out var video) &&
                    video.ValueKind == JsonValueKind.Object &&
                    video.TryGetProperty("codec", out var codecEl) &&
                    codecEl.ValueKind == JsonValueKind.String)
                {
                    var codec = codecEl.GetString()?.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(codec))
                    {
                        return codec;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return (fallbackInfo ?? string.Empty).Trim();
    }

    private static string ParseGenres(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var arr = doc.RootElement;
            if (arr.ValueKind == JsonValueKind.Object && arr.TryGetProperty("genres", out var inner))
            {
                arr = inner;
            }

            if (arr.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var list = new List<string>();
            foreach (var item in arr.EnumerateArray())
            {
                string? text = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("name", out var n) => n.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("title", out var t) => t.GetString(),
                    _ => null,
                };
                text = text?.Trim();
                if (!string.IsNullOrEmpty(text) && !list.Contains(text, StringComparer.Ordinal))
                {
                    list.Add(text);
                }
            }

            return string.Join(", ", list);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string ParseCollection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("name", out var n))
                {
                    return (n.GetString() ?? string.Empty).Trim();
                }

                if (doc.RootElement.TryGetProperty("title", out var t))
                {
                    return (t.GetString() ?? string.Empty).Trim();
                }

                return string.Empty;
            }

            if (doc.RootElement.ValueKind == JsonValueKind.String)
            {
                return (doc.RootElement.GetString() ?? string.Empty).Trim();
            }
        }
        catch (JsonException)
        {
        }

        return raw.Trim();
    }

    private static string FormatImage(string? path, string size)
    {
        var p = (path ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(p))
        {
            return string.Empty;
        }

        if (p.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            p.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return p;
        }

        if (!p.StartsWith('/'))
        {
            p = "/" + p;
        }

        return $"https://image.tmdb.org/t/p/{size}{p}";
    }

    private static string FormatDate(string? releaseDate, int year)
    {
        var d = (releaseDate ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(d))
        {
            return d;
        }

        return year > 0 ? year.ToString(CultureInfo.InvariantCulture) : string.Empty;
    }

    private static Dictionary<string, int> GetColumnMap(SqliteDataReader reader)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            map[reader.GetName(i)] = i;
        }

        return map;
    }

    private static string GetStr(SqliteDataReader reader, Dictionary<string, int> map, string col)
    {
        if (!map.TryGetValue(col, out var ordinal) || reader.IsDBNull(ordinal))
        {
            return string.Empty;
        }

        return Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static int GetInt(SqliteDataReader reader, Dictionary<string, int> map, string col, int fallback = 0)
    {
        if (!map.TryGetValue(col, out var ordinal) || reader.IsDBNull(ordinal))
        {
            return fallback;
        }

        var val = reader.GetValue(ordinal);
        if (val is long l)
        {
            return (int)l;
        }

        if (val is int i)
        {
            return i;
        }

        return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
