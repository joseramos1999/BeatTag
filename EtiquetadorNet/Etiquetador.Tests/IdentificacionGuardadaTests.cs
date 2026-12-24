using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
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

    /// <summary>Hace que falle la escritura, en Windows y en macOS: una carpeta ocupa el sitio del temporal.</summary>
    private DirectoryInfo Estorbar() => Directory.CreateDirectory(_archivo + ".tmp");

    private string[] EnDisco() => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(_archivo))!.Keys.Order().ToArray();
    private string[] Las(params string[] rutas) => rutas.Order().ToArray();

    // Sin saber lo ya respondido se pagaría otra vez por ello, y lo nuevo tampoco se podría guardar.
    [Fact]
    public async Task Bloqueado_al_arrancar_no_se_gasta_nada_hasta_poder_leer_lo_guardado()
    {
        IdentificationScanner escaner;
        using (Bloquear())
        {
            escaner = Escaner();
            Assert.Contains("identificacion.json", escaner.AvisoCarga);
            var r = await escaner.ScanAsync(new[] { _vieja, _nueva }, new("", "token-de-prueba", UsarPago: true, MaxPago: 10), force: true, progreso: null);
            Assert.Contains("identificacion.json", r.Error);
            Assert.Equal(0, _m.Red.Cuantas("api.audd.io"));
        }

        await PagarAsync(escaner, _nueva);

        Assert.Equal(Las(_vieja, _nueva), EnDisco());
        Assert.Equal("Columbia", escaner.Get(_vieja)?.Title);
        Assert.Equal("Provenza", escaner.Get(_nueva)?.Title);
    }

    // El diálogo previo contaría la biblioteca entera como pendiente: antes de enseñarlo, se dice.
    [Fact]
    public async Task Con_el_archivo_bloqueado_la_pestana_no_empieza_y_dice_por_que()
        => await UnSoloHilo.Ejecutar(async () =>
        {
            using var bloqueo = Bloquear();
            var vm = new IdentifyViewModel(MotorDePrueba.Crear(_m.Dir, new Logger(),
                new LibraryStore(new AppConfig(), () => { }, new ScanCache(Path.Combine(_m.Dir, "escaneo.json")))));

            Assert.Null(await vm.PrepararComprobacionAsync(force: false));

            Assert.StartsWith("No se ha empezado la comprobación", vm.Status);
        });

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

    // Los dos sitios donde el usuario se entera: al cerrar la aplicación y al hacer una copia de seguridad.
    [Fact]
    public async Task Si_no_se_pueden_guardar_se_dice_al_cerrar_y_al_hacer_la_copia()
    {
        static void Poner(object objeto, string campo, object valor)
            => objeto.GetType().GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(objeto, valor);
        var motor = MotorDePrueba.Crear(_m.Dir, new Logger());
        Poner(motor, "<Listo>k__BackingField", true);
        Assert.True(motor.Identificacion.Mover(_vieja, _nueva));   // hay algo que guardar
        Estorbar();

        Assert.Contains(motor.GuardarTodo("prueba"), f => f.StartsWith("las identificaciones por audio", StringComparison.Ordinal));

        // Sin su constructor, que usa el hilo de la ventana.
        var ajustes = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        Poner(ajustes, "_engine", motor);
        await ajustes.HacerCopiaAsync(Path.Combine(_m.Dir, "copia.zip"));
        Assert.Contains("las identificaciones por audio", ajustes.Status);
    }

    [Fact]
    public async Task Un_guardado_que_falla_se_repite_en_el_siguiente()
    {
        var escaner = Escaner();
        var estorbo = Estorbar();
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
