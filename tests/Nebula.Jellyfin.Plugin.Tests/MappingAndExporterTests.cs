using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nebula.Jellyfin.Plugin.Export;
using Nebula.Jellyfin.Plugin.Sync;
using Xunit;

namespace Nebula.Jellyfin.Plugin.Tests;

public class MappingAndExporterTests : IDisposable
{
    private readonly string _tempDir;

    public MappingAndExporterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nebula-plugin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildCompatAndExportStrm_CreatesExpectedHierarchyAndCleansOrphans()
    {
        var dbPath = Path.Combine(_tempDir, "nebula.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE rb_titles (
                    id INTEGER PRIMARY KEY, tmdb_id INTEGER, media_type TEXT, title TEXT,
                    overview TEXT, poster TEXT, backdrop TEXT, category TEXT,
                    genres TEXT, collection TEXT, duration_sec INTEGER,
                    release_date TEXT, year INTEGER, rating TEXT
                );
                CREATE TABLE rb_movie_links (
                    id INTEGER PRIMARY KEY, title_id INTEGER, tmdb_id INTEGER,
                    url TEXT, quality TEXT, hdr INTEGER, remux INTEGER,
                    mediainfo TEXT, audio TEXT, info TEXT, created_at TEXT
                );
                CREATE TABLE rb_episode_links (
                    id INTEGER PRIMARY KEY, title_id INTEGER, tmdb_id INTEGER,
                    season INTEGER, episode INTEGER, url TEXT,
                    quality TEXT, hdr INTEGER, remux INTEGER,
                    mediainfo TEXT, audio TEXT, info TEXT, created_at TEXT
                );

                INSERT INTO rb_titles VALUES
                    (1, 550, 'movie', 'Fight Club', 'Plot', '/p.jpg', '/b.jpg', 'Película', '[{"name":"Drama"}]', '', 8340, '1999-10-15', 1999, '8.4'),
                    (2, 1396, 'series', 'Breaking Bad', 'Plot S', '/ps.jpg', '/bs.jpg', 'Drama', '["Drama"]', '', 0, '2008-01-20', 2008, '9.5');

                INSERT INTO rb_movie_links VALUES
                    (10, 1, 550, 'https://1fichier.com/?movie1080', '1080p', 0, 0, '{"audio":[{"lang":"spa"}]}', '', '', '2026-01-01'),
                    (11, 1, 550, 'https://1fichier.com/?movie4k', '4K', 1, 0, '', 'eng,ac3', '', '2026-01-02');

                INSERT INTO rb_episode_links VALUES
                    (20, 2, 1396, 1, 1, 'https://1fichier.com/?ep1080', '1080p', 0, 0, '', 'castellano', '', '2026-01-03');
                """;
            cmd.ExecuteNonQuery();

            var counts = NebulaMapping.BuildCompat(conn, new[] { "rb_titles", "rb_movie_links", "rb_episode_links" });
            Assert.Equal(1, counts.Movies);
            Assert.Equal(1, counts.Series);
            Assert.Equal(2, counts.MovieLinks);
            Assert.Equal(1, counts.EpisodeLinks);
        }

        var outDir = Path.Combine(_tempDir, "strm");
        var orphan = Path.Combine(outDir, "movies", "Old Movie (2000)", "Old Movie (2000).strm");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        File.WriteAllText(orphan, "http://127.0.0.1:8096/Nebula/Play?ids=stale\n");

        var exporter = new NebulaStrmExporter(NullLogger<NebulaStrmExporter>.Instance);
        var summary = exporter.Export(dbPath, outDir, "http://127.0.0.1:8096", prefer: "1080p ESP", maxMirrors: 8);

        Assert.Equal(1, summary.Movies);
        Assert.Equal(2, summary.MovieVersions);
        Assert.Equal(1, summary.Series);
        Assert.Equal(1, summary.Episodes);
        Assert.Equal(3, summary.NewFiles);
        Assert.Equal(1, summary.DeletedOrphans);
        Assert.False(File.Exists(orphan));

        var mainMovieStrm = Path.Combine(outDir, "movies", "Fight Club (1999)", "Fight Club (1999).strm");
        var altMovieStrm = Path.Combine(outDir, "movies", "Fight Club (1999)", "Fight Club (1999) - 4K HDR ENG.strm");
        var epStrm = Path.Combine(outDir, "tvshows", "Breaking Bad (2008)", "Season 01", "Breaking Bad - S01E01.strm");

        Assert.True(File.Exists(mainMovieStrm));
        Assert.True(File.Exists(altMovieStrm));
        Assert.True(File.Exists(epStrm));

        var mainUrl = File.ReadAllText(mainMovieStrm).Trim();
        Assert.StartsWith("http://127.0.0.1:8096/Nebula/Play?ids=", mainUrl);
        Assert.Contains(Uri.EscapeDataString("https://1fichier.com/?movie1080"), mainUrl);
        Assert.Contains(Uri.EscapeDataString("https://1fichier.com/?movie4k"), mainUrl);

        // Segunda pasada sin cambios -> UnchangedFiles == 3
        var second = exporter.Export(dbPath, outDir, "http://127.0.0.1:8096", prefer: "1080p ESP", maxMirrors: 8);
        Assert.Equal(0, second.NewFiles);
        Assert.Equal(0, second.UpdatedFiles);
        Assert.Equal(3, second.UnchangedFiles);
    }
}
