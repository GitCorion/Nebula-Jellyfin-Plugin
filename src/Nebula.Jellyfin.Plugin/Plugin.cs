using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Nebula.Jellyfin.Plugin.Configuration;

namespace Nebula.Jellyfin.Plugin;

/// <summary>
/// Entrada principal del plugin Nebula para Jellyfin.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginName = "Nebula";
    public static readonly Guid PluginGuid = Guid.Parse("7d5b2e44-2b4d-4d6e-9f1a-8c34c910a201");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => PluginName;

    public override Guid Id => PluginGuid;

    public override string Description =>
        "Catálogo Nebula integrado para Jellyfin: sincronización cifrada, exportación .strm y proxy Real-Debrid / 1fichier.";

    public string ResolveDatabasePath()
    {
        var configured = Configuration.DatabasePath?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        return Path.Combine(DataFolderPath, "catalog", "nebula.db");
    }

    public string ResolveProxyCacheDbPath()
    {
        return Path.Combine(DataFolderPath, "nebula_proxy.db");
    }

    public string ResolveCachePath()
    {
        var configured = Configuration.CachePath?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        return Path.Combine(DataFolderPath, "cache");
    }

    public string ResolveStrmOutputPath()
    {
        var configured = Configuration.StrmOutputPath?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        return Path.Combine(DataFolderPath, "strm");
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "nebula-config",
                DisplayName = "Nebula",
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
                EnableInMainMenu = true,
                MenuSection = "server",
                MenuIcon = "movie",
            },
        };
    }
}
