using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nebula.Jellyfin.Plugin.Playback;

/// <summary>
/// Reescribe /Videos/{id}/stream hacia /Videos/{id}/stream.mkv para ítems .strm,
/// evitando que ffmpeg falle intentando escribir con extensión .strm (código 234).
/// </summary>
public sealed class NebulaStartupFilter : IStartupFilter
{
    private readonly ILogger<NebulaStartupFilter> _logger;

    public NebulaStartupFilter(ILogger<NebulaStartupFilter> logger)
    {
        _logger = logger;
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                var path = context.Request.Path.Value;
                if (!string.IsNullOrEmpty(path)
                    && path.StartsWith("/Videos/", StringComparison.OrdinalIgnoreCase)
                    && path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase))
                {
                    var idSpan = path.AsSpan("/Videos/".Length, path.Length - "/Videos/".Length - "/stream".Length);
                    if (Guid.TryParse(idSpan, out var itemId))
                    {
                        var library = context.RequestServices?.GetService<ILibraryManager>();
                        var item = library?.GetItemById(itemId);
                        var isStrm = item is not null && (
                            item.Path?.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) == true
                            || string.Equals(item.Container, "strm", StringComparison.OrdinalIgnoreCase));
                        if (isStrm)
                        {
                            context.Request.Path = new PathString(path + ".mkv");
                            _logger.LogDebug("NebulaStartupFilter: ruta reescrita de '{Original}' a '{Rewritten}'", path, context.Request.Path.Value);
                        }
                    }
                }

                await nextMiddleware().ConfigureAwait(false);
            });

            next(app);
        };
    }
}
