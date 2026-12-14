using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Nebula.Jellyfin.Plugin.Export;
using Nebula.Jellyfin.Plugin.Playback;
using Nebula.Jellyfin.Plugin.Proxy;
using Nebula.Jellyfin.Plugin.Sync;

namespace Nebula.Jellyfin.Plugin;

/// <summary>
/// Registra los servicios de Nebula en el contenedor DI de Jellyfin.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient("NebulaSync", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(180);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Nebula-Jellyfin-Plugin/1.0 (+https://github.com/GitCorion/Nebula-Jellyfin-Plugin)");
        });

        serviceCollection.AddHttpClient("NebulaResolver", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Nebula-Jellyfin-Plugin/1.0 (+https://github.com/GitCorion/Nebula-Jellyfin-Plugin)");
        });

        serviceCollection.AddHttpClient("NebulaStream", client =>
        {
            client.Timeout = TimeSpan.FromHours(6);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Nebula-Jellyfin-Plugin/1.0");
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
        });

        serviceCollection.AddSingleton<NebulaStrmExporter>();
        serviceCollection.AddSingleton<NebulaCatalogSyncService>();
        serviceCollection.AddSingleton<NebulaResolverService>();
        serviceCollection.AddTransient<IStartupFilter, NebulaStartupFilter>();
    }
}
