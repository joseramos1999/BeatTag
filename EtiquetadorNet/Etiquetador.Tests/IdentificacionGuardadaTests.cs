using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// identificacion.json guarda respuestas que pueden haberse pagado. Si al arrancar estaba bloqueado
/// (OneDrive, el antivirus) o dañado, se daba por vacío y el siguiente guardado lo pisaba.
/// </summary>
public class IdentificacionGuardadaTests : IDisposable
{
    private readonly MontajeApi _m = new();
    private readonly string _archivo;
    private readonly string _vieja;
    private readonly string _nueva;

    public IdentificacionGuardadaTests()
    {
        _m.Paths.EnsureDirectories();
        _m.Red.Responde("api.audd.io", """{"status":"success","result":{"artist":"Karol G","title":"Provenza"}}""");
        _archivo = _m.Paths.IdentificacionCachePath;
        _vieja = Cancion("Quevedo - Columbia.mp3");
        _nueva = Cancion("Karol G - Provenza.mp3");
        var fi = new FileInfo(_vieja);
        File.WriteAllText(_archivo, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [_vieja] = new { M = fi.LastWriteTimeUtc.Ticks, S = fi.Length, A = "Quevedo", T = "Columbia", L = "", F = "AudD", Sin = false, P = true, O = 0.30 },
        }));
    }

    public void Dispose() => _m.Dispose();

    private string Cancion(string nombre)
    {
        var f = Path.Combine(_m.Dir, nombre);
        Mp3Fixture.WriteMinMp3(f, frames: 100);
        return f;
    }

    private IdentificationScanner Escaner()
        => new(_archivo, new Etiquetador.Core.Fingerprint(_m.Paths), new AcoustIdProvider(_m.Api), new AuddProvider(_m.Http), _m.Http);

    /// <summary>Paga la consulta de una canción; al terminar, el escáner guarda.</summary>
    private static async Task PagarAsync(IdentificationScanner escaner, string ruta)
        => Assert.Equal(1, (await escaner.ScanAsync(new[] { ruta }, new("", "token-de-prueba", UsarPago: true, MaxPago: 10), force: false, progreso: null)).PorPago);

    /// <summary>Otro programa tiene el archivo abierto.</summary>
    private FileStream Bloquear() => new(_archivo, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private string[] EnDisco() => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(_archivo))!.Keys.Order().ToArray();
    private string[] Las(params string[] rutas) => rutas.Order().ToArray();

    [Fact]
    public async Task Bloqueado_al_arrancar_se_junta_lo_guardado_con_lo_de_la_sesion()
    {
        IdentificationScanner escaner;
        using (Bloquear())
        {
            escaner = Escaner();
            Assert.Contains("identificacion.json", escaner.AvisoCarga);
            await PagarAsync(escaner, _nueva);   // se guarda, pero todavía no se puede
        }
        Assert.Equal(Las(_vieja), EnDisco());

        Assert.Equal("", escaner.Save());

        Assert.Equal(Las(_vieja, _nueva), EnDisco());
        Assert.Equal("Columbia", escaner.Get(_vieja)?.Title);
        Assert.Equal("Provenza", escaner.Get(_nueva)?.Title);
    }

    // Lo que ya está respondido no se vuelve a pagar por haber arrancado con el archivo bloqueado.
    [Fact]
    public async Task Al_preparar_la_lista_se_vuelve_a_intentar_leer_lo_respondido()
    {
        IdentificationScanner escaner;
        using (Bloquear()) escaner = Escaner();

        var pendientes = await IdentifyViewModel.PendientesAsync(new[] { _vieja, _nueva }, escaner, pagoEfectivo: true, force: false);

        Assert.Equal(new[] { _nueva }, pendientes);
    }

    [Fact]
    public async Task Un_archivo_danado_se_aparta_en_vez_de_pisarse()
    {
        var mitad = File.ReadAllText(_archivo)[..60];
        File.WriteAllText(_archivo, mitad);

        var escaner = Escaner();
        await PagarAsync(escaner, _nueva);

        Assert.Contains("apartado", escaner.AvisoCarga);
        Assert.Equal(Las(_nueva), EnDisco());
        var apartado = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_archivo)!, "identificacion.json.ilegible_*"));
        Assert.Equal(mitad, File.ReadAllText(apartado));
    }

    // Una carpeta en el sitio del temporal hace fallar la escritura en Windows y en macOS.
    [Fact]
    public async Task Un_guardado_que_falla_se_repite_en_el_siguiente()
    {
        var escaner = Escaner();
        var estorbo = Directory.CreateDirectory(_archivo + ".tmp");
        await PagarAsync(escaner, _nueva);
        Assert.NotEqual("", escaner.Save());
        Assert.Equal(Las(_vieja), EnDisco());

        estorbo.Delete();
        Assert.Equal("", escaner.Save());

        Assert.Equal(Las(_vieja, _nueva), EnDisco());
    }

    [Fact]
    public void Lo_olvidado_con_el_archivo_bloqueado_no_reaparece()
    {
        IdentificationScanner escaner;
        using (Bloquear())
        {
            escaner = Escaner();
            escaner.Olvidar(new[] { _vieja });
        }

        escaner.Save();

        Assert.Null(escaner.Get(_vieja));
        Assert.Empty(EnDisco());
    }
}
