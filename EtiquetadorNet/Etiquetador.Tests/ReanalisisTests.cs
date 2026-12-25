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
    private readonly string _musica;
    private string _cancion;
    private Func<HttpRequestMessage, string> _deezer = _ => SinResultados;

    private const string SinResultados = """{"data":[]}""";
    private static readonly string ConLaCancion = CatalogoFalso.DeezerBusqueda(1, "KAROL G", "Bichota", 180).ToJsonString();

    public ReanalisisTests()
    {
        _m.Red.Cuando("api.deezer.com/search", (_, req, _) => Task.FromResult(RedFalsa.Respuesta(req, _deezer(req))));
        _m.Paths.EnsureDirectories();
        _musica = Directory.CreateDirectory(Path.Combine(_m.Dir, "Música")).FullName;
        _cancion = Cancion("KAROL G - Bichota.mp3");

        var config = new AppConfig { Folders = new() { _musica } };
        _motor = MotorDePrueba.Crear(_m.Dir, new Logger(),
            new LibraryStore(config, () => { }, new ScanCache(Path.Combine(_m.Dir, "escaneo.json"))));
        var ia = new OllamaClient(_m.Api, http: _m.Http);
        Poner("Config", config);
        Poner("Api", _m.Api);
        Poner("Ai", ia);
        Poner("Spotify", new SpotifyProvider(_m.Api));
        Poner("Processor", new FileProcessor(new DeezerProvider(_m.Api), new ItunesProvider(_m.Api), new SpotifyProvider(_m.Api),
            new MusicBrainzProvider(_m.Api), new DiscogsProvider(_m.Api), new AcoustIdProvider(_m.Api), ia,
            new Fingerprint(_m.Paths), _m.Http, new ArtistExceptions(null, new ArtistAliases())));
    }

    public void Dispose() => _m.Dispose();

    private void Poner(string propiedad, object valor)
        => typeof(AppEngine).GetField($"<{propiedad}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_motor, valor);

    private string Cancion(string nombre)
    {
        var f = Path.Combine(_musica, nombre);
        Mp3Fixture.WriteMinMp3(f);
        return f;
    }

    private Task<ProcessResult> Analizar(ProcessOptions o, bool force = false)
    {
        // Lo que hace cada tirada al empezar: dar otra oportunidad a la IA.
        TiradaAnalisis.Empezar(new SpotifyProvider(_m.Api), _motor.Ai, o.Ai);
        return _motor.AnalyzeCachedAsync(_cancion, o, o.Signature(), force);
    }

    // La página se quedaba en «Escaneando biblioteca…» para siempre.
    [Theory]
    [InlineData("Incompletas")]
    [InlineData("No encontradas")]
    [InlineData("Enriquecer")]
    public Task Si_el_escaneo_falla_la_pagina_lo_dice(string pagina) => UnSoloHilo.Ejecutar(async () =>
    {
        Poner("Library", new LibraryStore(_motor.Config, () => { }, new ScanCache(Path.Combine(_m.Dir, "otro.json")), _ => throw new IOException("disco ocupado")));

        var (estado, ocupada) = pagina switch
        {
            "Incompletas" => await Analizar(new IncompleteViewModel(_motor), v => v.AnalyzeCommand.ExecuteAsync(null), v => (v.Status, v.IsBusy)),
            "No encontradas" => await Analizar(new NotFoundViewModel(_motor), v => v.AnalyzeCommand.ExecuteAsync(null), v => (v.Status, v.IsBusy)),
            _ => await Analizar(new EnrichViewModel(_motor), v => v.AnalyzeAsync(), v => (v.Status, v.IsBusy)),
        };

        Assert.EndsWith("disco ocupado", estado);
        Assert.False(ocupada);

        static async Task<(string, bool)> Analizar<T>(T vm, Func<T, Task> analizar, Func<T, (string, bool)> leer)
        {
            await analizar(vm);
            return leer(vm);
        }
    });

    // ---------- La IA local no estaba ----------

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
        // Deezer solo conoce la canción por su nombre limpio, el que propone la IA.
        _cancion = Cancion("bichota karol g dvj zoe 95.mp3");
        _deezer = req => req.RequestUri!.Query.Contains("zoe", StringComparison.OrdinalIgnoreCase) ? SinResultados : ConLaCancion;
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
        _m.Red.Responde("/api/tags", """{"models":[{"name":"llama3.2:latest"}]}""")
              .Secuencia("/api/generate", (HttpStatusCode.NotFound, ""), (HttpStatusCode.OK, """{"response":"{\"artist\":\"\",\"title\":\"\"}"}"""));
        var o = new ProcessOptions { Ai = true };
        await Analizar(o);
        Assert.True(_motor.Ai.AiBlocked);
        Assert.NotNull(_motor.DeLaCache(_cancion, o, o.Signature()));   // la IA sigue apagada: no hay a quién preguntar

        await Analizar(o);   // otra tirada: la IA contesta que no la conoce
        await Analizar(o);

        Assert.Equal(2, _m.Red.Cuantas("/api/generate"));
    }

    private void ConModeloEnOllama() => _m.Red.Responde("/api/tags", """{"models":[{"name":"llama3.2:latest"}]}""");

    // Lo mismo, como lo hace el usuario: ve el aviso, arranca Ollama y pulsa «Analizar» otra vez.
    [Theory]
    [InlineData("Enriquecer")]
    [InlineData("No encontradas")]
    public async Task Pulsar_Analizar_tras_arrancar_Ollama_mira_las_que_quedaron(string pagina)
    {
        File.Delete(_cancion);
        Cancion("bichota karol g dvj zoe 95.mp3");
        _deezer = req => req.RequestUri!.Query.Contains("zoe", StringComparison.OrdinalIgnoreCase) ? SinResultados : ConLaCancion;
        var enMarcha = false;
        _m.Red.Cuando("/api/tags", (_, req, _) => enMarcha
                  ? Task.FromResult(RedFalsa.Respuesta(req, """{"models":[{"name":"llama3.2:latest"}]}"""))
                  : throw new HttpRequestException("conexión rechazada"))
              .Responde("/api/generate", PropuestaIa);
        _motor.Config.UseAi = true;

        await UnSoloHilo.Ejecutar(async () =>
        {
            var p = Pagina(pagina);
            await p.Analizar();
            Assert.Equal(1, p.NoEncontradas());
            Assert.Contains("Ollama no responde", p.Estado());

            enMarcha = true;
            await p.Analizar();
            Assert.Equal(0, p.NoEncontradas());
        });
    }

    // Lo típico es un modelo que no cabe en la memoria: Ollama está en marcha y falla con todas. Sin
    // desactivar la IA, cada «Analizar» volvía a mirar una a una todas las no encontradas, y nadie lo decía.
    [Theory]
    [InlineData("Enriquecer")]
    [InlineData("No encontradas")]
    public async Task Si_Ollama_da_error_siempre_se_desactiva_y_el_resto_sale_de_la_cache(string pagina)
    {
        for (var i = 1; i < OllamaClient.FallosSeguidosParaPausar + 3; i++) Cancion($"Alguien - Tema {i}.mp3");
        ConModeloEnOllama();
        _m.Red.Responde("/api/generate", """{"error":"model requires more system memory"}""", HttpStatusCode.InternalServerError);
        _motor.Config.UseAi = true;

        await UnSoloHilo.Ejecutar(async () =>
        {
            var p = Pagina(pagina);
            for (var pasada = 1; pasada <= 2; pasada++)
            {
                await p.Analizar();
                Assert.Equal(pasada * OllamaClient.FallosSeguidosParaPausar, _m.Red.Cuantas("/api/generate"));
                Assert.Contains("prueba con otro más pequeño", p.Estado());
            }
        });
    }

    // ---------- La canción se publicó después ----------

    /// <summary>Una página con lo que hace el usuario en ella: «Analizar», «Reanalizar todo» y leer el resultado.</summary>
    private (Func<Task> Analizar, Func<Task> ReanalizarTodo, Func<int> NoEncontradas, Func<string> Estado) Pagina(string cual)
    {
        if (cual == "No encontradas")
        {
            var nf = new NotFoundViewModel(_motor);
            return (() => nf.AnalyzeCommand.ExecuteAsync(null), () => nf.ReanalyzeAllCommand.ExecuteAsync(null), () => nf.Rows.Count, () => nf.Status);
        }
        var en = new EnrichViewModel(_motor, _motor.Config, _ => { });
        return (() => en.AnalyzeCommand.ExecuteAsync(null), () => en.ReanalyzeAllCommand.ExecuteAsync(null),
                () => _motor.Library.Tracks.Count - en.Rows.Count, () => en.Status);
    }

    [Theory]
    [InlineData("Enriquecer")]
    [InlineData("No encontradas")]
    public async Task Reanalizar_todo_pregunta_por_las_no_encontradas_y_dice_cuantas_se_quedan_sin_turno(string pagina)
        => await UnSoloHilo.Ejecutar(async () =>
        {
            var p = Pagina(pagina);
            await p.Analizar();
            Assert.Equal(1, p.NoEncontradas());
            PasanDias(2);
            _deezer = _ => ConLaCancion;

            _motor.TopeParaPreguntar = TimeSpan.Zero;
            var pedidas = PedidasADeezer;
            await p.ReanalizarTodo();
            Assert.Equal(pedidas, PedidasADeezer);
            Assert.Contains("1 sin encontrar no se ha vuelto a consultar por falta de tiempo", p.Estado());

            _motor.TopeParaPreguntar = TimeSpan.FromHours(1);
            await p.ReanalizarTodo();
            Assert.Equal(0, p.NoEncontradas());
            Assert.DoesNotContain("falta de tiempo", p.Estado());
        });

    // «Reanalizar» una canción suelta, desde las cuatro páginas que lo ofrecen.
    [Theory]
    [InlineData("Enriquecer")]
    [InlineData("No encontradas")]
    [InlineData("Editor")]
    [InlineData("Incompletas")]
    public async Task Reanalizar_una_cancion_vuelve_a_preguntar_por_ella(string pagina)
        => await UnSoloHilo.Ejecutar(async () =>
        {
            await NoEncontradaHace(2, _motor.BuildOptions());
            await _motor.Library.ScanAsync();
            var pedidas = PedidasADeezer;

            switch (pagina)
            {
                case "Enriquecer":
                    var fila = new PreviewRow { Result = new ProcessResult { FilePath = _cancion } };
                    await new EnrichViewModel(_motor, _motor.Config, _ => { }).ReanalyzeRowAsync(fila);
                    break;
                case "No encontradas":
                    await new NotFoundViewModel(_motor).ReanalyzeRowAsync(new NotFoundRow { FilePath = _cancion });
                    break;
                case "Editor":
                    await new EditorViewModel(_motor).ReanalyzeIntoFormAsync(_motor.Library.Tracks.Single());
                    break;
                default:
                    var incompletas = new IncompleteViewModel(_motor) { SelectedRow = new IncRow { FilePath = _cancion } };
                    await incompletas.ReanalyzeThisCommand.ExecuteAsync(null);
                    break;
            }

            Assert.True(PedidasADeezer > pedidas);
        });

    /// <summary>Analiza la canción sin resultado y deja las respuestas guardadas como si fueran de hace unos días.</summary>
    private async Task NoEncontradaHace(double dias, ProcessOptions o)
    {
        Assert.False((await Analizar(o)).Found);
        PasanDias(dias);
    }

    private void PasanDias(double dias)
    {
        foreach (var f in Directory.EnumerateFiles(_m.Paths.CacheDir, "*", SearchOption.AllDirectories))
            File.SetLastWriteTime(f, DateTime.Now.AddDays(-dias));
    }

    private int PedidasADeezer => _m.Red.Cuantas("api.deezer.com/search");

    [Fact]
    public async Task Al_reanalizar_se_vuelve_a_preguntar_por_la_que_no_se_encontro_dias_atras()
    {
        _m.Red.Responde("/api/tags", """{"models":[{"name":"llama3.2:latest"}]}""")
              .Responde("/api/generate", PropuestaIa);
        var o = new ProcessOptions { Ai = true };
        await NoEncontradaHace(2, o);
        _deezer = _ => ConLaCancion;
        var pedidas = PedidasADeezer;

        // El análisis normal no la repite, ni siquiera sin su resultado guardado (al cambiar una opción).
        _motor.Analysis.Clear();
        Assert.False((await Analizar(o)).Found);
        Assert.Equal(pedidas, PedidasADeezer);

        Assert.True((await Analizar(o, force: true)).Found);
        Assert.True(_motor.Analysis.Get(_cancion, o.Signature())!.Found);
        Assert.Equal(1, _m.Red.Cuantas("/api/generate"));   // la IA no es un catálogo: no se le repite la pregunta
    }

    // La repetición es para los catálogos. A la IA se le acaba de preguntar: volvería a tardar lo mismo,
    // y ese tiempo saldría del que hay para las demás canciones.
    [Theory]
    [InlineData(HttpStatusCode.OK, false)]                    // contesta que no la conoce
    [InlineData(HttpStatusCode.InternalServerError, true)]    // no contesta
    public async Task Al_repetir_una_cancion_no_se_vuelve_a_preguntar_a_la_IA(HttpStatusCode codigo, bool sinIa)
    {
        ConModeloEnOllama();
        _m.Red.Responde("/api/generate", """{"response":"{\"artist\":\"\",\"title\":\"\"}"}""", codigo);
        var o = new ProcessOptions { Ai = true };
        await NoEncontradaHace(2, o);
        var pedidas = PedidasADeezer;

        var r = await Analizar(o, force: true);

        Assert.True(PedidasADeezer > pedidas);
        Assert.Equal(2, _m.Red.Cuantas("/api/generate"));   // una por análisis
        Assert.Equal(sinIa, r.SinIa);
    }

    [Fact]
    public async Task Lo_preguntado_hoy_no_se_repite_ni_tampoco_lo_ya_encontrado()
    {
        var o = new ProcessOptions();
        await NoEncontradaHace(0.5, o);
        var pedidas = PedidasADeezer;
        Assert.False((await Analizar(o, force: true)).Found);
        Assert.Equal(pedidas, PedidasADeezer);

        PasanDias(2);
        _deezer = _ => ConLaCancion;
        Assert.True((await Analizar(o, force: true)).Found);
        PasanDias(2);
        pedidas = PedidasADeezer;
        Assert.True((await Analizar(o, force: true)).Found);
        Assert.Equal(pedidas, PedidasADeezer);
    }

    // Con miles sin encontrar, volver a preguntar por todas añadiría horas a la tirada.
    [Fact]
    public async Task La_tirada_deja_de_volver_a_preguntar_cuando_agota_su_tiempo()
    {
        var o = new ProcessOptions();
        await NoEncontradaHace(2, o);
        _deezer = _ => ConLaCancion;
        var pedidas = PedidasADeezer;

        var tiempo = new TiempoParaPreguntar { Queda = TimeSpan.Zero };
        Assert.False((await _motor.AnalyzeCachedAsync(_cancion, o, o.Signature(), force: true, tiempo: tiempo)).Found);
        Assert.Equal(pedidas, PedidasADeezer);

        tiempo.Queda = TimeSpan.FromHours(1);
        Assert.True((await _motor.AnalyzeCachedAsync(_cancion, o, o.Signature(), force: true, tiempo: tiempo)).Found);
        Assert.True(tiempo.Queda < TimeSpan.FromHours(1));   // lo que tarda se descuenta
    }

    [Fact]
    public async Task Sin_conexion_al_repetir_se_conserva_lo_que_se_sabia()
    {
        var o = new ProcessOptions();
        await NoEncontradaHace(2, o);
        _deezer = _ => throw new HttpRequestException("sin conexión");
        var pedidas = PedidasADeezer;

        var r = await Analizar(o, force: true);

        Assert.True(PedidasADeezer > pedidas);
        Assert.False(r.IncompletoPorLaRed);
        Assert.NotNull(_motor.Analysis.Get(_cancion, o.Signature()));
    }

    // Con la red caída decía «Sin coincidencias. Prueba otra grafía.» teniendo la lista de hace dos días.
    [Fact]
    public async Task Sin_conexion_la_lista_de_coincidencias_ensena_la_guardada()
    {
        Poner("Candidates", new CandidateFinder(_m.Api));
        _deezer = _ => ConLaCancion;
        Assert.Single(await _motor.FindCandidatesAsync("KAROL G", "Bichota"));
        PasanDias(2);
        _deezer = _ => throw new HttpRequestException("sin conexión");

        Assert.Single(await _motor.FindCandidatesAsync("KAROL G", "Bichota"));
    }

    [Fact]
    public async Task La_lista_de_coincidencias_y_AcoustID_tambien_vuelven_a_preguntar()
    {
        _m.Red.Responde("api.acoustid.org", """{"status":"ok","results":[]}""");
        var acoustId = new AcoustIdProvider(_m.Api);
        Poner("Candidates", new CandidateFinder(_m.Api));
        Assert.Empty(await _motor.FindCandidatesAsync("KAROL G", "Bichota"));
        await acoustId.LookupAsync(200, "AQAAHUELLA", "clave-de-prueba");
        PasanDias(2);
        _deezer = _ => ConLaCancion;

        Assert.Single(await _motor.FindCandidatesAsync("KAROL G", "Bichota"));

        using var respuestas = _m.Api.VigilarCache();
        await acoustId.LookupAsync(200, "AQAAHUELLA", "clave-de-prueba");
        Assert.True(respuestas.HuboViejas);
        Assert.Equal(1, _m.Red.Cuantas("api.acoustid.org"));
        respuestas.SoloRecientes = true;
        await acoustId.LookupAsync(200, "AQAAHUELLA", "clave-de-prueba");
        Assert.Equal(2, _m.Red.Cuantas("api.acoustid.org"));
    }
}
