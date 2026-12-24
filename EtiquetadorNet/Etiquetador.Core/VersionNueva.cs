using System.Text.Json.Nodes;

namespace Etiquetador.Core;

/// <summary>
/// ¿Hay una versión de BeatTag posterior a esta? Se lo pregunta a GitHub, que es donde se publica. Solo
/// lo mira: no descarga ni instala nada.
/// </summary>
public static class VersionNueva
{
    /// <summary>La página de descarga: siempre lleva a la última versión publicada.</summary>
    public const string PaginaDescarga = "https://github.com/joseramos1999/BeatTag/releases/latest";

    private const string Consulta = "https://api.github.com/repos/joseramos1999/BeatTag/releases/latest";

    /// <summary>
    /// La versión publicada si es posterior a esta, o "" si no lo es o no se ha podido saber. Con la
    /// caché de <paramref name="api"/>, GitHub recibe como mucho una consulta al día.
    /// </summary>
    public static async Task<string> BuscarAsync(ApiClient api, CancellationToken ct = default)
    {
        var r = await api.GetRespuestaAsync(Consulta, new Dictionary<string, string> { ["User-Agent"] = AppInfo.UserAgent },
                                            ct: ct, maxAge: TimeSpan.FromDays(1)).ConfigureAwait(false);
        // ApiClient solo guarda las respuestas buenas; un error de GitHub también es la consulta de hoy.
        if (r.Texto == null && r.Codigo > 0 && api.CachePath(Consulta) is { } ruta) api.CacheStore(ruta, "{}");
        return Posterior((r.Json() as JsonObject)?["tag_name"]?.ToString(), AppInfo.Version);
    }

    /// <summary>
    /// La versión de una etiqueta («v1.10.0» → «1.10.0») si es posterior a <paramref name="actual"/>.
    /// "" si es la misma, si es anterior (una compilación más nueva que la publicada) o si no se entiende.
    /// </summary>
    public static string Posterior(string? etiqueta, string actual)
        => Version.TryParse(etiqueta?.TrimStart('v'), out var publicada) && publicada > Version.Parse(actual)
            ? publicada.ToString() : "";
}
