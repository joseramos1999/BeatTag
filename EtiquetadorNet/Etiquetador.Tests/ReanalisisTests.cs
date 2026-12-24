using System.Net;
using System.Reflection;
using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// Cuándo «Analizar» y «Reanalizar» vuelven a mirar una canción que salió «no encontrada», con el
/// motor de verdad sobre unos catálogos y un Ollama de mentira.
/// </summary>
public class ReanalisisTests : IDisposable
{
    private readonly MontajeApi _m = new(cache: true);
    private readonly AppEngine _motor;
    private readonly string _cancion;

    public ReanalisisTests()
    {
        _m.Paths.EnsureDirectories();
        _cancion = Path.Combine(_m.Dir, "bichota karol g dvj zoe 95.mp3");
        Mp3Fixture.WriteMinMp3(_cancion);

        _motor = MotorDePrueba.Crear(_m.Dir, new Logger());
        var ia = new OllamaClient(_m.Api, http: _m.Http);
        Poner("Api", _m.Api);
        Poner("Ai", ia);
        Poner("Processor", new FileProcessor(new DeezerProvider(_m.Api), new ItunesProvider(_m.Api), new SpotifyProvider(_m.Api),
            new MusicBrainzProvider(_m.Api), new DiscogsProvider(_m.Api), new AcoustIdProvider(_m.Api), ia,
            new Fingerprint(_m.Paths), _m.Http, new ArtistExceptions(null, new ArtistAliases())));
    }

    public void Dispose() => _m.Dispose();

    private void Poner(string propiedad, object valor)
        => typeof(AppEngine).GetField($"<{propiedad}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_motor, valor);

    private Task<ProcessResult> Analizar(ProcessOptions o, bool force = false)
    {
        // Lo que hace cada tirada al empezar: dar otra oportunidad a la IA.
        TiradaAnalisis.Empezar(new SpotifyProvider(_m.Api), _motor.Ai, o.Ai);
        return _motor.AnalyzeCachedAsync(_cancion, o, o.Signature(), force);
    }

    // ---------- La IA local no estaba ----------

    /// <summary>Deezer solo conoce la canción por su nombre limpio, el que propone la IA.</summary>
    private void DeezerConoceLoQueProponeLaIa()
        => _m.Red.Cuando("api.deezer.com/search", (_, req, _) =>
        {
            var q = Uri.UnescapeDataString(req.RequestUri!.Query);
            return Task.FromResult(RedFalsa.Respuesta(req, q.Contains("zoe", StringComparison.OrdinalIgnoreCase)
                ? """{"data":[]}""" : CatalogoFalso.DeezerBusqueda(1, "KAROL G", "Bichota", 180).ToJsonString()));
        });

    private static readonly string PropuestaIa = JsonSerializer.Serialize(new
    { response = """{"artist":"Karol G","title":"Bichota","version":"","is_mashup":false,"confidence":0.9}""" });

    // El aviso en pantalla pide arrancar Ollama y volver a analizar; las no encontradas salían de la
    // caché y la IA no llegaba a verlas.
    [Theory]
    [InlineData("parado")]
    [InlineData("tarda demasiado")]
    [InlineData("da error")]
    public async Task Las_que_la_ia_no_pudo_mirar_se_vuelven_a_analizar_cuando_funciona(string ollama)
    {
        DeezerConoceLoQueProponeLaIa();
        var funciona = false;
        HttpResponseMessage Falla(HttpRequestMessage req) => ollama switch
        {
            "parado" => throw new HttpRequestException("conexión rechazada"),
            "tarda demasiado" => throw new TaskCanceledException(),
            _ => RedFalsa.Respuesta(req, "", HttpStatusCode.InternalServerError),
        };
        _m.Red.Cuando("/api/tags", (_, req, _) => Task.FromResult(!funciona && ollama == "parado"
                  ? Falla(req) : RedFalsa.Respuesta(req, """{"models":[{"name":"llama3.2:latest"}]}""")))
              .Cuando("/api/generate", (_, req, _) => Task.FromResult(funciona ? RedFalsa.Respuesta(req, PropuestaIa) : Falla(req)));
        var o = new ProcessOptions { Ai = true };

        Assert.False((await Analizar(o)).Found);
        Assert.NotNull(_motor.Analysis.Get(_cancion, o.Signature()));   // «No encontradas» la sigue enseñando

        funciona = true;
        var r = await Analizar(o);

        Assert.True(r.Found);
        Assert.Equal("Bichota", r.Title);
    }

    // Con la IA todavía apagada, o si ya la miró y no supo, no se repite nada en cada análisis.
    [Fact]
    public async Task Si_no_hay_nada_nuevo_que_preguntar_sale_de_la_cache()
    {
        _m.Red.Responde("api.deezer.com/search", """{"data":[]}""")
              .Responde("/api/tags", """{"models":[{"name":"llama3.2:latest"}]}""")
              .Secuencia("/api/generate", (HttpStatusCode.NotFound, ""), (HttpStatusCode.OK, """{"response":"{\"artist\":\"\",\"title\":\"\"}"}"""));
        var o = new ProcessOptions { Ai = true };
        await Analizar(o);
        Assert.True(_motor.Ai.AiBlocked);
        Assert.NotNull(_motor.DeLaCache(_cancion, o, o.Signature()));   // la IA sigue apagada: no hay a quién preguntar

        await Analizar(o);   // otra tirada: la IA contesta que no la conoce
        await Analizar(o);

        Assert.Equal(2, _m.Red.Cuantas("/api/generate"));
    }
}
