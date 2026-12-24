using System.Globalization;
using System.Text.Json.Nodes;

namespace Etiquetador.Core.Providers;

/// <summary>AcoustID: identifica por huella acústica cuando el nombre no sirve. Port de Get-AcoustID.</summary>
public sealed class AcoustIdProvider
{
    private readonly ApiClient _api;
    public AcoustIdProvider(ApiClient api) => _api = api;

    /// <summary>El Error de <see cref="LookupAsync"/> cuando el que falla es el servicio, no esta huella.</summary>
    public const string NoResponde = "AcoustID no responde en este momento; revisa la conexión o inténtalo de nuevo más tarde";

    /// <summary>
    /// Pregunta por una huella. Hit es null tanto si no la conoce como si no se pudo preguntar, y por
    /// eso hay que mirar Error: "" significa que contestó, y solo entonces es un dato de la canción.
    /// Detener: ha rechazado la clave, así que fallará en todas.
    /// </summary>
    public async Task<(ProviderResult? Hit, string Error, bool Detener)> LookupAsync(double dur, string fp, string key, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(fp) || string.IsNullOrEmpty(key) || dur <= 0) return (null, "", false);

        var cacheKey = "acoustid|" + fp;
        var r = ApiClient.ParseJson(_api.ReadCache(cacheKey, catalogo: true));
        // Una entrada ilegible (escritura cortada), o un error guardado como si fuera la respuesta,
        // cuentan como ausentes: se vuelve a preguntar en vez de dar la huella por «no encontrada»
        // durante un mes.
        if (!HaContestado(r))
        {
            var body = $"client={TextUtils.UrlEnc(key)}&duration={(int)Math.Round(dur)}&fingerprint={TextUtils.UrlEnc(fp)}&meta=recordings";
            // El ritmo (3 por segundo, lo que publica AcoustID) lo pone ApiClient, también con varios hilos.
            var raw = await _api.PostFormAsync("https://api.acoustid.org/v2/lookup", body, null, ct: ct).ConfigureAwait(false);
            if (raw == null) return Fallo(_api.LastApiError);
            r = ApiClient.ParseJson(raw);
            if (!HaContestado(r))
            {
                MedicionFallos.Anotar();   // un 200 que no trae respuesta: ApiClient lo da por bueno
                return Fallo(raw);
            }
            var cp = _api.CachePath(cacheKey);
            if (cp != null) _api.CacheStore(cp, raw);
        }

        // El de más puntuación puede venir sin título ni artista (una huella que nadie ha enlazado con
        // una grabación): se sigue con el siguiente que se parezca lo bastante.
        foreach (var x in (J.A(J.P(r, "results")) ?? new JsonArray())
                          .Where(x => J.D(J.P(x, "score")) >= 0.5).OrderByDescending(x => J.D(J.P(x, "score"))))
            foreach (var rec in J.A(J.P(x, "recordings")) ?? new JsonArray())
            {
                var t = J.S(J.P(rec, "title"));
                var names = (J.A(J.P(rec, "artists")) ?? new JsonArray())
                    .Select(a => J.S(J.P(a, "name"))).Where(n => n.Length > 0).ToList();
                if (t.Length == 0 || names.Count == 0) continue;
                return (new ProviderResult
                {
                    Artist = string.Join(", ", names),
                    Title = t,
                    Score = Math.Round(J.D(J.P(x, "score")), 3),
                }, "", false);
            }
        return (null, "", false);
    }

    private static bool HaContestado(JsonNode? r) => J.S(J.P(r, "status")) == "ok";

    // El error se enseña en pantalla: lo que ha contestado el servidor va solo al registro.
    private (ProviderResult?, string, bool) Fallo(string detalle)
    {
        var enUnaLinea = detalle.ReplaceLineEndings(" ");
        _api.Log?.Detail("    AcoustID sin respuesta útil: " + (enUnaLinea.Length > 200 ? enUnaLinea[..200] + "…" : enUnaLinea));
        if (detalle.Contains("invalid api key", StringComparison.OrdinalIgnoreCase))
            return (null, "AcoustID no acepta la clave (revísala en la pestaña Ajustes)", true);
        if (detalle.Contains("invalid fingerprint", StringComparison.OrdinalIgnoreCase))
            return (null, "AcoustID no admite la huella de esta canción", false);
        return (null, NoResponde, false);
    }
}
