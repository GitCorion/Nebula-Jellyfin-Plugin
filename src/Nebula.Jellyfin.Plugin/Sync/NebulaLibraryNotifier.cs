using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Export;

namespace Nebula.Jellyfin.Plugin.Sync;

/// <summary>
/// Notifica a Jellyfin únicamente las rutas afectadas por la exportación .strm,
/// evitando escaneos globales de todas las bibliotecas.
/// </summary>
public static class NebulaLibraryNotifier
{
    public const int DefaultMaxGranularPerRoot = 100;

    /// <summary>
    /// Notifica a Jellyfin los directorios afectados por archivos .strm nuevos o eliminados.
    /// </summary>
    public static int NotifyChangedPaths(
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        string strmOutPath,
        NebulaStrmExporter.ExportSummary? exportSummary,
        ILogger logger)
    {
        if (exportSummary is null)
        {
            return 0;
        }

        var targets = CollectRefreshTargets(
            strmOutPath,
            exportSummary.ChangedPaths,
            path => libraryManager.FindByPath(path, isFolder: true) is not null);

        if (targets.Count == 0)
        {
            logger.LogInformation(
                "Sin archivos .strm nuevos ni eliminados (Actualizados={Updated}); no se requiere escaneo en Jellyfin.",
                exportSummary.UpdatedFiles);
            return 0;
        }

        foreach (var target in targets)
        {
            libraryMonitor.ReportFileSystemChanged(target);
        }

        logger.LogInformation(
            "Notificadas {Count} rutas modificadas a Jellyfin (sin escaneo global).",
            targets.Count);

        return targets.Count;
    }

    /// <summary>
    /// Resuelve y deduplica los directorios existentes más específicos que Jellyfin debe validar.
    /// </summary>
    public static IReadOnlyList<string> CollectRefreshTargets(
        string strmOutPath,
        IReadOnlyList<string>? changedPaths,
        Func<string, bool> folderExistsInLibrary,
        Func<string, bool>? directoryExistsOnDisk = null,
        int maxGranularPerRoot = DefaultMaxGranularPerRoot)
    {
        if (changedPaths is null || changedPaths.Count == 0 || string.IsNullOrWhiteSpace(strmOutPath))
        {
            return Array.Empty<string>();
        }

        var diskExists = directoryExistsOnDisk ?? Directory.Exists;
        var outRoot = NormalizeDirPath(strmOutPath);
        var moviesRoot = Path.Combine(outRoot, "movies");
        var tvRoot = Path.Combine(outRoot, "tvshows");

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawPath in changedPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(rawPath);
            var rootBoundary = ResolveRootBoundary(fullPath, moviesRoot, tvRoot, outRoot);
            var candidate = Path.GetDirectoryName(fullPath);

            while (!string.IsNullOrEmpty(candidate))
            {
                var normCandidate = NormalizeDirPath(candidate);
                if (!IsSameOrChildPath(normCandidate, rootBoundary))
                {
                    break;
                }

                if (diskExists(normCandidate) && folderExistsInLibrary(normCandidate))
                {
                    targets.Add(normCandidate);
                    break;
                }

                if (string.Equals(normCandidate, rootBoundary, StringComparison.Ordinal))
                {
                    break;
                }

                candidate = Path.GetDirectoryName(normCandidate);
            }
        }

        CollapseRoot(targets, moviesRoot, diskExists, folderExistsInLibrary, maxGranularPerRoot);
        CollapseRoot(targets, tvRoot, diskExists, folderExistsInLibrary, maxGranularPerRoot);

        return targets.OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    private static void CollapseRoot(
        HashSet<string> targets,
        string root,
        Func<string, bool> diskExists,
        Func<string, bool> folderExistsInLibrary,
        int maxGranularPerRoot)
    {
        var hasRoot = targets.Contains(root);
        var prefix = root + Path.DirectorySeparatorChar;
        var children = targets.Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();

        if (!hasRoot && children.Count > maxGranularPerRoot && diskExists(root) && folderExistsInLibrary(root))
        {
            targets.Add(root);
            hasRoot = true;
        }

        if (hasRoot)
        {
            foreach (var child in children)
            {
                targets.Remove(child);
            }
        }
    }

    private static string ResolveRootBoundary(string fullPath, string moviesRoot, string tvRoot, string outRoot)
    {
        if (IsSameOrChildPath(fullPath, moviesRoot))
        {
            return moviesRoot;
        }

        if (IsSameOrChildPath(fullPath, tvRoot))
        {
            return tvRoot;
        }

        return outRoot;
    }

    private static bool IsSameOrChildPath(string path, string root)
        => string.Equals(path, root, StringComparison.Ordinal)
            || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string NormalizeDirPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.Ordinal)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
