using MediaBrowser.Model.Plugins;

namespace Nebula.Jellyfin.Plugin.Configuration;

/// <summary>
/// Configuración persistente del plugin Nebula en Jellyfin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Ruta donde se exportan las carpetas movies/ y tvshows/ con los .strm.
    /// </summary>
    public string StrmOutputPath { get; set; } = string.Empty;

    /// <summary>
    /// Ruta del fichero SQLite del catálogo (vacío = automático en DataPath del plugin).
    /// </summary>
    public string DatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// Ruta del directorio de caché de objetos cifrados (vacío = automático en DataPath del plugin).
    /// </summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>
    /// Token API de Real-Debrid.
    /// </summary>
    public string RealDebridApiKey { get; set; } = string.Empty;

    /// <summary>
    /// API key opcional de 1fichier premium como respaldo.
    /// </summary>
    public string FichierApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Intervalo mínimo en segundos entre peticiones a 1fichier.
    /// </summary>
    public int FichierMinIntervalSeconds { get; set; } = 8;

    /// <summary>
    /// Orden de resolvers separados por coma (rd,fichier).
    /// </summary>
    public string ResolverOrder { get; set; } = "rd,fichier";

    /// <summary>
    /// Modo de reproducción: "stream" (proxy por Jellyfin) o "redirect" (HTTP 302 al CDN).
    /// </summary>
    public string DeliveryMode { get; set; } = "stream";

    /// <summary>
    /// URL base opcional para escribir dentro de los .strm (vacío = http://127.0.0.1:&lt;HttpPort&gt;).
    /// </summary>
    public string ServerBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Versión preferida sin sufijo en los nombres de .strm (ej. "1080p ESP").
    /// </summary>
    public string PreferredQuality { get; set; } = "1080p ESP";

    /// <summary>
    /// Filtro opcional de calidad exacta (ej. "1080p").
    /// </summary>
    public string QualityFilter { get; set; } = string.Empty;

    /// <summary>
    /// Filtro opcional de audio separado por coma (ej. "ESP,LAT").
    /// </summary>
    public string AudioFilter { get; set; } = string.Empty;

    /// <summary>
    /// Número máximo de mirrors incluidos en cada .strm (0 = sin límite).
    /// </summary>
    public int MaxMirrors { get; set; } = 8;

    /// <summary>
    /// Intervalo automático de sincronización en horas (usado como referencia/trigger por defecto).
    /// </summary>
    public int SyncIntervalHours { get; set; } = 2;

    /// <summary>
    /// Dispara un escaneo de biblioteca en Jellyfin al terminar la exportación.
    /// </summary>
    public bool RefreshLibraryAfterSync { get; set; } = true;

    /// <summary>
    /// Código diario manual opcional (vacío = descarga automática desde key.json firmado).
    /// </summary>
    public string DailyCodeOverride { get; set; } = string.Empty;

    /// <summary>
    /// Mirrors del catálogo separados por coma o salto de línea.
    /// </summary>
    public string MirrorUrls { get; set; } =
        "https://gitlab.com/NoSoyManiac/mipal2027/-/raw/main/";

    /// <summary>
    /// URLs de key.json firmadas separadas por coma o salto de línea.
    /// </summary>
    public string KeyUrls { get; set; } =
        "https://gitlab.com/NoSoyManiac/nebula-kodi-addon/-/raw/keys/key.json";

    /// <summary>
    /// Tamaño de lectura/streaming en KB.
    /// </summary>
    public int StreamChunkSizeKb { get; set; } = 256;
}
