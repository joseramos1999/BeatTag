using System.Net;
using System.Text.Json;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// El informe de «Probar conexión»: tiene que decir lo que pasa. Sin internet decía «responde pero
/// sin datos», y con la IA en automático nombraba el primer modelo de la lista, no el que se usa.
/// </summary>
public class ProbarConexionTests
{
    private static async Task<string[]> Informe(MontajeApi m, AppConfig? cfg = null)
    {
        var ia = new OllamaClient(m.Api, http: m.Http);
        var texto = await new ConnectionTester(m.Api, new SpotifyProvider(m.Api), ia).RunAsync(cfg ?? new AppConfig());
        return texto.Split(Environment.NewLine);
    }

    private static string Linea(string[] informe, string servicio) => Assert.Single(informe, l => l.StartsWith(servicio + ":"));

    [Fact]
    public async Task Sin_conexion_no_dice_que_el_servicio_responde()
    {
        using var m = new MontajeApi();
        m.Red.SinConexion("http");

        var informe = await Informe(m, new AppConfig { AcoustIdKey = "clave-de-prueba", DiscogsToken = "token-de-prueba" });

        foreach (var s in new[] { "Deezer", "Apple Music/iTunes", "MusicBrainz", "Discogs", "AcoustID" })
            Assert.Contains("no responde o no hay conexión", Linea(informe, s));
    }

    [Fact]
    public async Task Distingue_la_respuesta_correcta_del_error_del_servicio()
    {
        using var m = new MontajeApi();
        m.Red.Responde("api.deezer.com", """{"data":[{"title":"Monaco"}]}""")
             .Responde("itunes.apple.com", "{}", HttpStatusCode.ServiceUnavailable)
             .Responde("musicbrainz.org", """{"recordings":[]}""")
             .Responde("api.discogs.com", "{}", HttpStatusCode.Unauthorized);

        var informe = await Informe(m, new AppConfig { DiscogsToken = "token-de-prueba" });

        Assert.Equal("Deezer: OK", Linea(informe, "Deezer"));
        Assert.Contains("HTTP 503", Linea(informe, "Apple Music/iTunes"));
        Assert.DoesNotContain("no hay conexión", Linea(informe, "Apple Music/iTunes"));
        Assert.Equal("MusicBrainz: OK", Linea(informe, "MusicBrainz"));
        Assert.Contains("token RECHAZADO", Linea(informe, "Discogs"));
    }

    // Discogs responde 401 a toda búsqueda sin token: parecía un fallo suyo, y lo que falta es el token.
    [Fact]
    public async Task Sin_token_no_dice_que_Discogs_falla()
    {
        using var m = new MontajeApi();
        m.Red.Responde("api.discogs.com", "{}", HttpStatusCode.Unauthorized);

        Assert.Equal("Discogs: sin token", Linea(await Informe(m), "Discogs"));
    }

    [Theory]
    [InlineData("", "se usará «llama3.2:latest»")]              // no el primero de la lista
    [InlineData("llama3.1:8b", "OK — modelo llama3.1:8b")]
    [InlineData("llama3.1", "no está descargado")]              // «llama3.1:8b» es otro modelo
    public async Task La_IA_informa_del_modelo_que_se_usara(string elegido, string esperado)
    {
        using var m = new MontajeApi();
        m.Red.Responde("/api/tags", JsonSerializer.Serialize(new { models = new[] { new { name = "llama3.1:8b" }, new { name = "llama3.2:latest" } } }));

        Assert.Contains(esperado, Linea(await Informe(m, new AppConfig { AiModel = elegido }), "IA local"));
    }
}
