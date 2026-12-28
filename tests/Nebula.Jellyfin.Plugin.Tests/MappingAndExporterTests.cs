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
                    (10, 1, 550, 'nebula://movie1080id', '1080p', 0, 0, '{"audio":[{"lang":"spa"}]}', '', '', '2026-01-01'),
                    (11, 1, 550, 'https://1fichier.com/?movie4k', '4K', 1, 0, '', 'eng,ac3', '', '2026-01-02');

                INSERT INTO rb_episode_links VALUES
                    (20, 2, 1396, 1, 1, 'nebula://ep1080id', '1080p', 0, 0, '', 'castellano', '', '2026-01-03');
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
        Assert.False(Directory.Exists(Path.GetDirectoryName(orphan)!));
        Assert.NotNull(summary.ChangedPaths);
        Assert.Equal(4, summary.ChangedPaths!.Count);

        var mainMovieStrm = Path.Combine(outDir, "movies", "Fight Club (1999)", "Fight Club (1999).strm");
        var altMovieStrm = Path.Combine(outDir, "movies", "Fight Club (1999)", "Fight Club (1999) - 4K HDR ENG.strm");
        var epStrm = Path.Combine(outDir, "tvshows", "Breaking Bad (2008)", "Season 01", "Breaking Bad - S01E01.strm");

        Assert.True(File.Exists(mainMovieStrm));
        Assert.True(File.Exists(altMovieStrm));
        Assert.True(File.Exists(epStrm));

        var mainUrl = File.ReadAllText(mainMovieStrm).Trim();
        Assert.StartsWith("http://127.0.0.1:8096/Nebula/Play?ids=", mainUrl);
        Assert.Contains(Uri.EscapeDataString("nebula://movie1080id"), mainUrl);
        Assert.Contains(Uri.EscapeDataString("https://1fichier.com/?movie4k"), mainUrl);

        // Segunda pasada sin cambios -> UnchangedFiles == 3 y ChangedPaths vacío
        var second = exporter.Export(dbPath, outDir, "http://127.0.0.1:8096", prefer: "1080p ESP", maxMirrors: 8);
        Assert.Equal(0, second.NewFiles);
        Assert.Equal(0, second.UpdatedFiles);
        Assert.Equal(3, second.UnchangedFiles);
        Assert.Empty(second.ChangedPaths!);

        // Actualización de contenido in-place (cambio de baseUrl) -> UpdatedFiles == 3, ChangedPaths vacío
        var updated = exporter.Export(dbPath, outDir, "http://127.0.0.1:8086", prefer: "1080p ESP", maxMirrors: 8);
        Assert.Equal(0, updated.NewFiles);
        Assert.Equal(3, updated.UpdatedFiles);
        Assert.Equal(0, updated.DeletedOrphans);
        Assert.Empty(updated.ChangedPaths!);
    }

    [Fact]
    public void CollectRefreshTargets_NotifiesOnlySpecificFoldersAndCollapsesNewRoots()
    {
        var outRoot = Path.Combine(_tempDir, "nebula");
        var moviesRoot = Path.Combine(outRoot, "movies");
        var tvRoot = Path.Combine(outRoot, "tvshows");

        var existingShow = Path.Combine(tvRoot, "Breaking Bad (2008)");
        var existingSeason = Path.Combine(existingShow, "Season 01");
        var newSeason = Path.Combine(existingShow, "Season 02");
        var newShowSeason = Path.Combine(tvRoot, "New Show (2026)", "Season 01");
        var newMovieDir = Path.Combine(moviesRoot, "New Movie (2026)");
        var deletedMovieDir = Path.Combine(moviesRoot, "Deleted Movie (2020)");

        var existingInDiskAndDb = new HashSet<string>(StringComparer.Ordinal)
        {
            moviesRoot,
            tvRoot,
            existingShow,
            existingSeason,
        };
        var existingOnDiskOnly = new HashSet<string>(existingInDiskAndDb, StringComparer.Ordinal)
        {
            newSeason,
            newShowSeason,
            newMovieDir,
        };

        var changed = new[]
        {
            Path.Combine(existingSeason, "Breaking Bad - S01E02.strm"),
            Path.Combine(existingSeason, "Breaking Bad - S01E03.strm"),
            Path.Combine(newSeason, "Breaking Bad - S02E01.strm"),
            Path.Combine(newMovieDir, "New Movie (2026).strm"),
            Path.Combine(deletedMovieDir, "Deleted Movie (2020).strm"),
        };

        var targets = NebulaLibraryNotifier.CollectRefreshTargets(
            outRoot,
            changed,
            folderExistsInLibrary: existingInDiskAndDb.Contains,
            directoryExistsOnDisk: existingOnDiskOnly.Contains);

        // existingSeason ya existe -> se notifica solo Season 01;
        // newSeason no existe aún en Jellyfin -> sube a existingShow;
        // newMovieDir y deletedMovieDir -> suben a moviesRoot deduplicado a 1 entrada.
        Assert.Equal(
            new[] { moviesRoot, existingShow, existingSeason },
            targets);
    }

    [Fact]
    public void CollectRefreshTargets_CollapsesManyGranularFoldersToRoot()
    {
        var outRoot = Path.Combine(_tempDir, "nebula");
        var tvRoot = Path.Combine(outRoot, "tvshows");
        var show1 = Path.Combine(tvRoot, "Show 1 (2020)");
        var show2 = Path.Combine(tvRoot, "Show 2 (2021)");
        var show3 = Path.Combine(tvRoot, "Show 3 (2022)");

        var known = new HashSet<string>(StringComparer.Ordinal) { tvRoot, show1, show2, show3 };
        var changed = new[]
        {
            Path.Combine(show1, "Season 01", "Show 1 - S01E01.strm"),
            Path.Combine(show2, "Season 01", "Show 2 - S01E01.strm"),
            Path.Combine(show3, "Season 01", "Show 3 - S01E01.strm"),
        };

        var targets = NebulaLibraryNotifier.CollectRefreshTargets(
            outRoot,
            changed,
            folderExistsInLibrary: known.Contains,
            directoryExistsOnDisk: known.Contains,
            maxGranularPerRoot: 2);

        Assert.Equal(new[] { tvRoot }, targets);
    }
}
