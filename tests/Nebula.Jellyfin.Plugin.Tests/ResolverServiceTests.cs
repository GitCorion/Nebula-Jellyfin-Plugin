using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nebula.Jellyfin.Plugin.Configuration;
using Nebula.Jellyfin.Plugin.Proxy;
using Xunit;

namespace Nebula.Jellyfin.Plugin.Tests;

public class ResolverServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ResolverServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nebula-resolver-test-" + Guid.NewGuid().ToString("N"));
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

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public int Calls { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public StubHttpClientFactory(HttpMessageHandler handler) => _client = new HttpClient(handler);
        public HttpClient CreateClient(string name) => _client;
    }

    [Fact]
    public async Task ResolveCandidates_FallsBackFromRdToFichierAndCachesResult()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("real-debrid.com"))
            {
                return new HttpResponseMessage(HttpStatusCode.UnavailableForLegalReasons)
                {
                    Content = new StringContent("{\"error\":\"infringing_file\"}", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"status\":\"OK\",\"url\":\"https://cdn.example.net/video.mkv\",\"filename\":\"video.mkv\",\"size\":123456}",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var svc = new NebulaResolverService(
            new StubHttpClientFactory(handler),
            NullLogger<NebulaResolverService>.Instance);

        var cfg = new PluginConfiguration
        {
            RealDebridApiKey = "rd-test-key",
            FichierApiKey = "fichier-test-key",
            FichierMinIntervalSeconds = 1,
            ResolverOrder = "rd,fichier",
        };
        var dbPath = Path.Combine(_tempDir, "proxy.db");

        var first = await svc.ResolveCandidatesAsync(cfg, dbPath, new[] { "https://1fichier.com/?xyz123" });
        Assert.Equal("fichier", first.Resolver);
        Assert.Equal("https://cdn.example.net/video.mkv", first.DownloadUrl);
        Assert.Equal(2, handler.Calls);

        // Segunda llamada debe salir de caché sin invocar HTTP
        var second = await svc.ResolveCandidatesAsync(cfg, dbPath, new[] { "https://1fichier.com/?xyz123" });
        Assert.Equal("https://cdn.example.net/video.mkv", second.DownloadUrl);
        Assert.Equal(2, handler.Calls);
    }
}
