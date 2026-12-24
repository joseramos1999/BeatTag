using System.Net;
using System.Reflection;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// AcoustID no contesta, rechaza la clave o contesta a medias. Se leía como «no la conoce»: la canción
/// quedaba respondida para siempre, se pagaba en AudD lo que AcoustID habría reconocido gratis y, al
/// repasarla, se perdía la respuesta buena que ya tenía.
/// </summary>
public class AcoustIdServicioTests : IDisposable
{
    private const string Reconocida =
        """{"status":"ok","results":[{"score":0.95,"recordings":[{"title":"Gasolina","artists":[{"name":"Daddy Yankee"}]}]}]}""";
    private const string ClaveRechazada = """{"error":{"code":4,"message":"invalid API key"},"status":"error"}""";
    private const string AuddNoLaConoce = """{"status":"success","result":null}""";

    private readonly MontajeApi _m = new();

    public AcoustIdServicioTests() => _m.Paths.EnsureDirectories();
    public void Dispose() => _m.Dispose();

    /// <summary>La huella la da un programa de mentira: aquí solo importa lo que conteste el servicio.</summary>
    private Fingerprint Huellas(string json = "{\"duration\": 200.0, \"fingerprint\": \"AQAAHUELLA\"}")
        => new(_m.Paths)
        {
            FpcalcPath = HuellasDuplicadosTests.ProgramaFalso(_m.Dir, "fpcalc", "echo " + json, "echo '" + json + "'"),
        };

    private IdentificationScanner Escaner(Fingerprint? huellas = null)
        => new(_m.Paths.IdentificacionCachePath, huellas ?? Huellas(), new AcoustIdProvider(_m.Api), new AuddProvider(_m.Http), _m.Http);

    private static IdentificationScanner.Opciones Motores(bool pago)
        => new(AcoustIdKey: "clave-de-prueba", AuddToken: "token-de-prueba", UsarPago: pago, MaxPago: 10);

    private string Cancion()
    {
        var f = Path.Combine(_m.Dir, "Tema.mp3");
        Mp3Fixture.WriteMinMp3(f, frames: 100);
        return f;
    }

    /// <summary>AcoustID falla mientras <c>caido()</c> sea cierto y luego reconoce lo que se le pregunte.</summary>
    private void AcoustIdFalla(string como, Func<bool> caido)
        => _m.Red.Cuando("api.acoustid.org", (_, req, _) => Task.FromResult(!caido() ? RedFalsa.Respuesta(req, Reconocida) : como switch
        {
            "sin conexión" => throw new HttpRequestException("sin conexión"),
            "caído" => RedFalsa.Respuesta(req, "", HttpStatusCode.ServiceUnavailable),
            "en mantenimiento" => RedFalsa.Respuesta(req, "<html>Volvemos enseguida</html>"),
            _ => RedFalsa.Respuesta(req, ClaveRechazada, HttpStatusCode.BadRequest),
        }));

    [Theory]
    [InlineData("sin conexión", false)]
    [InlineData("sin conexión", true)]
    [InlineData("caído", false)]
    [InlineData("caído", true)]
    [InlineData("en mantenimiento", true)]
    [InlineData("clave rechazada", false)]
    [InlineData("clave rechazada", true)]
    public async Task Si_AcoustID_falla_no_se_da_nada_por_respondido_ni_se_paga(string como, bool pago)
    {
        var caido = true;
        AcoustIdFalla(como, () => caido);
        _m.Red.Responde("api.audd.io", AuddNoLaConoce);
        var cancion = Cancion();
        var escaner = Escaner();

        var r = await escaner.ScanAsync(new[] { cancion }, Motores(pago), force: false, progreso: null);

        Assert.Equal(0, _m.Red.Cuantas("api.audd.io"));
        Assert.Equal(0, r.ConsultasDePago);
        Assert.False(escaner.TieneRespuesta(cancion));
        if (como == "clave rechazada") Assert.Contains("clave", r.Error);   // fallaría en todas: se para y se dice
        else { Assert.Equal("", r.Error); Assert.Equal(1, r.Fallidas); }

        // Con el servicio ya bien, la siguiente pasada vuelve a preguntar por ella.
        caido = false;
        var otra = await escaner.ScanAsync(new[] { cancion }, Motores(pago), force: false, progreso: null);
        Assert.Equal(1, otra.PorGratis);
    }

    [Theory]
    [InlineData("sin conexión", false)]
    [InlineData("caído", true)]
    [InlineData("clave rechazada", true)]
    public async Task Repasar_una_identificada_con_AcoustID_caido_conserva_lo_que_tenia(string como, bool pago)
    {
        var caido = false;
        AcoustIdFalla(como, () => caido);
        _m.Red.Responde("api.audd.io", AuddNoLaConoce);
        var cancion = Cancion();
        var escaner = Escaner();
        await escaner.ScanAsync(new[] { cancion }, Motores(pago: false), force: false, progreso: null);

        caido = true;
        await escaner.ScanAsync(new[] { cancion }, Motores(pago), force: true, progreso: null, otraParte: true);

        Assert.Equal("Gasolina", escaner.Get(cancion)?.Title);
    }

    // Con AudD desactivado, repasar cambiaba lo que AudD ya había respondido por el «no» de AcoustID, que
    // es el que había llevado la canción a AudD: se perdía la respuesta y luego se volvía a pagar.
    [Theory]
    [InlineData("""{"status":"success","result":{"artist":"Daddy Yankee","title":"Gasolina"}}""", "Gasolina")]
    [InlineData(AuddNoLaConoce, null)]
    public async Task Un_no_del_gratuito_no_borra_lo_que_respondio_el_de_pago(string audd, string? titulo)
    {
        _m.Red.Responde("api.acoustid.org", """{"status":"ok","results":[]}""").Responde("api.audd.io", audd);
        var cancion = Cancion();
        var escaner = Escaner();
        await escaner.ScanAsync(new[] { cancion }, Motores(pago: true), force: false, progreso: null);

        await escaner.ScanAsync(new[] { cancion }, Motores(pago: false), force: true, progreso: null);
        await escaner.ScanAsync(new[] { cancion }, Motores(pago: false), force: true, progreso: null, otraParte: true);

        Assert.Equal(3, _m.Red.Cuantas("api.acoustid.org"));
        Assert.Equal(titulo, escaner.Get(cancion)?.Title);
        Assert.True(escaner.Consultado(cancion, usarPago: true));
    }

    // AcoustID contesta, y lo que rechaza es la huella de esta canción: la próxima vez dirá lo mismo.
    [Fact]
    public async Task Una_huella_que_AcoustID_no_admite_pasa_al_motor_de_pago()
    {
        _m.Red.Responde("api.acoustid.org", """{"error":{"code":3,"message":"invalid fingerprint"},"status":"error"}""", HttpStatusCode.BadRequest)
              .Responde("api.audd.io", AuddNoLaConoce);

        var r = await Escaner().ScanAsync(new[] { Cancion() }, Motores(pago: true), force: false, progreso: null);

        Assert.Equal((1, 0, 0), (r.ConsultasDePago, r.Fallidas, r.SinAcoustId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_estado_de_la_pasada_dice_que_AcoustID_no_responde(bool otroFragmento)
        => await UnSoloHilo.Ejecutar(async () =>
        {
            AcoustIdFalla("caído", () => true);
            var cancion = Cancion();
            var config = new AppConfig { Folders = new() { Path.GetDirectoryName(cancion)! } };
            var motor = MotorDePrueba.Crear(_m.Dir, new Logger(),
                new LibraryStore(config, () => { }, new ScanCache(Path.Combine(_m.Dir, "escaneo.json"))));
            motor.Config.AcoustIdKey = "clave-de-prueba";
            Poner(motor, ("Identificacion", Escaner()));
            var vm = new IdentifyViewModel(motor);

            await (otroFragmento
                ? vm.ReanalizarOtroFragmentoAsync(new[] { new IdentifyRow { FilePath = cancion } })
                : vm.RunAsync(force: false));

            Assert.Contains("(1 porque AcoustID no responde", vm.Status);
        });

    private static void Poner(AppEngine motor, params (string Nombre, object Valor)[] piezas)
    {
        foreach (var (nombre, valor) in piezas)
            typeof(AppEngine).GetField($"<{nombre}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, valor);
    }

    // Que esta canción no dé huella no dice nada del servicio: ahí sí decide el motor de pago.
    [Fact]
    public async Task Si_lo_que_falla_es_la_huella_se_pregunta_al_motor_de_pago()
    {
        _m.Red.Responde("api.audd.io", AuddNoLaConoce);

        var r = await Escaner(Huellas("{}")).ScanAsync(new[] { Cancion() }, Motores(pago: true), force: false, progreso: null);

        Assert.Equal(1, r.ConsultasDePago);
        Assert.Equal(0, r.Fallidas);
    }

    // Una huella que nadie ha enlazado con una grabación llega sin «recordings», o con una sin título.
    [Fact]
    public async Task Se_salta_el_mejor_resultado_si_no_trae_titulo_y_artista()
    {
        _m.Red.Responde("api.acoustid.org", """
            {"status":"ok","results":[
              {"score":0.95,"recordings":[{"title":"Gasolina","artists":[{"name":"Daddy Yankee"}]}]},
              {"score":0.98},
              {"score":0.97,"recordings":[{"id":"sin-titulo"}]},
              {"score":0.40,"recordings":[{"title":"Otra","artists":[{"name":"Otro"}]}]}]}
            """);

        var (hit, error, _) = await new AcoustIdProvider(_m.Api).LookupAsync(200, "AQAAHUELLA", "clave-de-prueba");

        Assert.Equal("", error);
        Assert.Equal(("Daddy Yankee", "Gasolina", 0.95), (hit?.Artist, hit?.Title, hit?.Score));
    }

    // Por debajo de 0,5 no es la misma grabación: se ha contestado, y la respuesta es que no la conoce.
    [Fact]
    public async Task Un_parecido_bajo_es_una_respuesta_sin_coincidencia()
    {
        _m.Red.Responde("api.acoustid.org",
            """{"status":"ok","results":[{"score":0.40,"recordings":[{"title":"Otra","artists":[{"name":"Otro"}]}]}]}""");

        var (hit, error, detener) = await new AcoustIdProvider(_m.Api).LookupAsync(200, "AQAAHUELLA", "clave-de-prueba");

        Assert.Null(hit);
        Assert.Equal("", error);
        Assert.False(detener);
    }

    // Enriquecer: la canción sigue en la tabla, y sin respuesta no se da por buscada.
    [Theory]
    [InlineData("caído", 1)]
    [InlineData("en mantenimiento", 1)]
    [InlineData("clave rechazada", 0)]   // no es la red: con otra clave cambia la firma y se vuelve a buscar
    public async Task Enriquecer_anota_que_AcoustID_no_contesto_y_sigue(string como, int fallosDeRed)
    {
        AcoustIdFalla(como, () => true);
        var log = new Logger { LogFile = Path.Combine(_m.Dir, "registro.txt") };
        var procesador = new FileProcessor(new DeezerProvider(_m.Api), new ItunesProvider(_m.Api), new SpotifyProvider(_m.Api),
            new MusicBrainzProvider(_m.Api), new DiscogsProvider(_m.Api), new AcoustIdProvider(_m.Api), new OllamaClient(_m.Api),
            Huellas(), _m.Http, new ArtistExceptions(null, new ArtistAliases()), log);

        var r = await procesador.ProcessAsync(Cancion(), isAcapella: false,
            new ProcessOptions { AcoustId = true, AcoustIdKey = "clave-de-prueba" });

        Assert.False(r.Found);
        Assert.Equal(fallosDeRed, r.FallosDeRed);
        var registro = File.ReadAllText(log.LogFile);
        Assert.DoesNotContain("no tiene esta grabación", registro);
        Assert.Contains("huella: calculada, pero AcoustID", registro);
    }

    // El diálogo «Reanalizar…» decía «La huella no coincide con ninguna canción conocida» sin red. Lo que
    // conteste el servidor, que puede ser una página entera, va al registro y no a la pantalla.
    [Fact]
    public async Task Identificar_una_cancion_dice_que_AcoustID_no_contesto()
    {
        _m.Red.Responde("api.acoustid.org", "<html><title>503 Service Unavailable</title></html>", HttpStatusCode.ServiceUnavailable);
        var registro = Path.Combine(_m.Dir, "registro.txt");
        _m.Api.Log = new Logger { LogFile = registro };
        var motor = MotorDePrueba.Crear(_m.Dir, new Logger());
        motor.Config.AcoustIdKey = "clave-de-prueba";
        Poner(motor, ("Fingerprint", Huellas()), ("Http", _m.Http), ("AcoustId", new AcoustIdProvider(_m.Api)));

        var r = await motor.IdentifyByFingerprintAsync(Cancion());

        Assert.Equal(AcoustIdProvider.NoResponde + ".", r.Error);
        Assert.Contains("HTTP 503 <html>", File.ReadAllText(registro));
    }
}
