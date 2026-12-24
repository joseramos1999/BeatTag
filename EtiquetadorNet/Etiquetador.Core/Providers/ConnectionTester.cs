using System.Text;
using System.Text.Json.Nodes;
using Etiquetador.Core.Ai;

namespace Etiquetador.Core.Providers;

/// <summary>Prueba de credenciales y servicios (port de btnTest). Devuelve un informe multilínea.</summary>
public sealed class ConnectionTester
{
    private readonly ApiClient _api;
    private readonly SpotifyProvider _sp;
    private readonly OllamaClient _ai;

    public ConnectionTester(ApiClient api, SpotifyProvider sp, OllamaClient ai) { _api = api; _sp = sp; _ai = ai; }

    public async Task<string> RunAsync(AppConfig cfg, CancellationToken ct = default)
    {
        var sb = new StringBuilder();

        // Deezer (sin clave)
        var dz = await PedirAsync("https://api.deezer.com/search?q=bad%20bunny&limit=1", null, ct);
        sb.AppendLine("Deezer: " + (Fallo(dz) ?? (J.A(J.P(dz.Json(), "data")) is { Count: > 0 } ? "OK" : "responde pero sin datos")));

        // Apple Music / iTunes (sin clave)
        sb.AppendLine("Apple Music/iTunes: " + (Fallo(await PedirAsync("https://itunes.apple.com/search?term=bad+bunny&limit=1&entity=song", null, ct)) ?? "OK"));

        // MusicBrainz (requiere User-Agent)
        sb.AppendLine("MusicBrainz: " + (Fallo(await PedirAsync("https://musicbrainz.org/ws/2/recording?query=gasolina&fmt=json&limit=1",
            new Dictionary<string, string> { ["User-Agent"] = AppInfo.MusicBrainzUserAgent }, ct)) ?? "OK"));

        // Discogs (token): sin él, la búsqueda responde siempre 401.
        var tk = cfg.DiscogsToken.Trim();
        if (tk.Length > 0)
        {
            var dc = await PedirAsync("https://api.discogs.com/database/search?q=test&per_page=1",
                new Dictionary<string, string> { ["User-Agent"] = "Tagger/1.0", ["Authorization"] = "Discogs token=" + tk }, ct);
            sb.AppendLine("Discogs: " + (dc.Codigo == 401 ? "token RECHAZADO" : Fallo(dc) ?? "OK (con token)"));
        }
        else sb.AppendLine("Discogs: sin token");

        // Spotify (credenciales)
        var id = cfg.SpotifyId.Trim(); var sec = cfg.SpotifySecret.Trim();
        if (id.Length > 0 && sec.Length > 0)
        {
            // Siempre un token NUEVO: comprobar con el guardado decía «OK» aunque las credenciales
            // recién escritas en Ajustes estuvieran mal copiadas.
            var tok = await _sp.GetTokenAsync(id, sec, ct, forzarNuevo: true);
            if (tok != null)
            {
                var r = await _api.GetAsync($"https://api.spotify.com/v1/search?type=track&limit=1&q={TextUtils.UrlEnc("Bad Bunny Titi")}", new Dictionary<string, string> { ["Authorization"] = "Bearer " + tok }, 0, ct, useCache: false);
                var items = J.A(J.P(J.P(r, "tracks"), "items"));
                sb.AppendLine(items is { Count: > 0 } ? "Spotify: OK (token + búsqueda)" : "Spotify: token OK pero la búsqueda falló. " + _api.LastApiError);
            }
            else sb.AppendLine("Spotify: NO se obtuvo token. " + _api.LastApiError);
        }
        else sb.AppendLine("Spotify: sin credenciales");

        // AcoustID (clave)
        var ak = cfg.AcoustIdKey.Trim();
        if (ak.Length > 0)
        {
            var r = await PedirAsync($"https://api.acoustid.org/v2/lookup?format=json&client={TextUtils.UrlEnc(ak)}&duration=120&fingerprint=AQAAAA", null, ct);
            var err = _api.LastApiError;
            if (r.FalloDeRed) sb.AppendLine("AcoustID: " + Fallo(r));
            else if (J.S(J.P(r.Json(), "status")) == "ok") sb.AppendLine("AcoustID: OK (clave aceptada)");
            else if (err.Contains("invalid api key", StringComparison.OrdinalIgnoreCase)) sb.AppendLine("AcoustID: clave RECHAZADA");
            else if (err.Contains("invalid fingerprint", StringComparison.OrdinalIgnoreCase)) sb.AppendLine("AcoustID: OK (clave aceptada; huella de prueba inválida, esperado)");
            else sb.AppendLine("AcoustID: respuesta inesperada. " + err);
        }
        else sb.AppendLine("AcoustID: sin clave");

        // IA local (Ollama): no hay clave que validar, solo disponibilidad del servicio y del modelo.
        var ia = await _ai.ComprobarModeloAsync(cfg.AiModel, ct);
        sb.AppendLine("IA local: " + (!ia.Disponible ? ia.Motivo
            : cfg.AiModel.Trim().Length > 0 ? $"OK — modelo {ia.Modelo}"
            : $"OK — {ia.Instalados.Count} modelo(s) disponible(s). Sin modelo seleccionado; se usará «{ia.Modelo}»."));

        return sb.ToString().TrimEnd();
    }

    private Task<RespuestaApi> PedirAsync(string url, Dictionary<string, string>? cabeceras, CancellationToken ct)
        => _api.GetRespuestaAsync(url, cabeceras, 0, ct, useCache: false);

    /// <summary>Por qué no hay una respuesta válida, o null si la hay. Con código, el servicio sí ha contestado.</summary>
    private string? Fallo(RespuestaApi r)
        => r.Codigo == 0 ? "no responde o no hay conexión. " + _api.LastApiError
         : r.FalloDeRed && r.Codigo == 200 ? "no disponible en este momento. " + _api.LastApiError
         : r.FalloDeRed ? $"no disponible en este momento (HTTP {r.Codigo})"
         : r.Codigo != 200 ? $"responde con un error (HTTP {r.Codigo})"
         : null;
}
