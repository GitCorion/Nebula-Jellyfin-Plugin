using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Nebula.Jellyfin.Plugin.Sync;

namespace Nebula.Jellyfin.Plugin.Tasks;

/// <summary>
/// Tarea programada de Jellyfin para sincronizar el catálogo Nebula y exportar los .strm.
/// </summary>
public sealed class NebulaSyncScheduledTask : IScheduledTask
{
    private readonly NebulaCatalogSyncService _syncService;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly ILogger<NebulaSyncScheduledTask> _logger;

    public NebulaSyncScheduledTask(
        NebulaCatalogSyncService syncService,
        ILibraryManager libraryManager,
        IServerApplicationHost applicationHost,
        ILogger<NebulaSyncScheduledTask> logger)
    {
        _syncService = syncService;
        _libraryManager = libraryManager;
        _applicationHost = applicationHost;
        _logger = logger;
    }

    public string Name => "Sincronizar catálogo Nebula";

    public string Key => "NebulaCatalogSync";

    public string Description => "Descarga el índice cifrado de Nebula, actualiza SQLite, genera los .strm y refresca bibliotecas.";

    public string Category => "Nebula";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin Nebula no inicializado.");
        var cfg = plugin.Configuration;
        var baseUrl = ResolveBaseUrl(cfg.ServerBaseUrl, _applicationHost);

        var result = await _syncService.SyncAsync(
            cfg,
            plugin.ResolveDatabasePath(),
            plugin.ResolveCachePath(),
            plugin.ResolveStrmOutputPath(),
            baseUrl,
            force: false,
            progress: progress,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (result.Changed && cfg.RefreshLibraryAfterSync)
        {
            _logger.LogInformation("Lanzando escaneo de biblioteca en Jellyfin tras actualización Nebula.");
            _libraryManager.QueueLibraryScan();
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        var hours = Math.Max(1, Plugin.Instance?.Configuration.SyncIntervalHours ?? 2);
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(hours).Ticks,
            },
        };
    }

    public static string ResolveBaseUrl(string? configuredBaseUrl, IServerApplicationHost applicationHost)
    {
        var trimmed = configuredBaseUrl?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            return trimmed.TrimEnd('/');
        }

        var port = applicationHost.HttpPort > 0 ? applicationHost.HttpPort : 8096;
        return $"http://127.0.0.1:{port}";
    }
}
