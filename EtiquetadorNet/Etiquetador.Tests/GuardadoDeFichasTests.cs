using System.Reflection;
using System.Runtime.CompilerServices;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Copias;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Las fichas de DJ se guardan con cada cambio, desde la interfaz y desde el hilo que las recoloca tras
/// un renombrado. Son trabajo hecho a mano: un guardado que falla no puede perderlas ni pasar inadvertido.
/// Para que un archivo no se pueda escribir (en Windows y en macOS) se pone una carpeta con su nombre.
/// </summary>
public class GuardadoDeFichasTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppPaths _paths;
    private readonly Logger _log = new();
    public GuardadoDeFichasTests() => _paths = new AppPaths(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly CambiosFicha Energia8 = new() { Energia = 8 };

    private AppEngine Motor(string noSePuedeEscribir)
    {
        Directory.CreateDirectory(noSePuedeEscribir);
        var motor = MotorDePrueba.Crear(_dir, _log, new LibraryStore(new AppConfig(), () => { }, new ScanCache(_paths.ScanCachePath)));
        Poner(motor, "<Fichas>k__BackingField", new AlmacenFichas(_paths.FichasDjPath));
        Poner(motor, "<Colecciones>k__BackingField", new AlmacenColecciones(_paths.ColeccionesPath));
        Poner(motor, "<Bandeja>k__BackingField", new AlmacenBandeja(_paths.BandejaPath));
        Poner(motor, "<Listo>k__BackingField", true);
        return motor;
    }

    private static void Poner(AppEngine motor, string campo, object valor)
        => typeof(AppEngine).GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, valor);

    [Fact]
    public void Dos_guardados_a_la_vez_no_chocan_y_queda_lo_ultimo()
    {
        var almacen = new AlmacenFichas(_paths.FichasDjPath);
        for (var i = 0; i < 3000; i++) almacen.Poner($"tema {i}.mp3", new FichaDj { Energia = 5 });

        for (var vuelta = 0; vuelta < 5; vuelta++)
        {
            using var salida = new Barrier(2);
            var errores = new string[2];
            var hilos = Enumerable.Range(0, 2).Select(n => new Thread(() =>
            {
                almacen.Poner($"nueva {vuelta} {n}.mp3", new FichaDj { Energia = 9 });
                salida.SignalAndWait();
                errores[n] = almacen.Guardar();
            })).ToList();
            hilos.ForEach(h => h.Start());
            hilos.ForEach(h => h.Join());

            Assert.Equal(new[] { "", "" }, errores);
            var enDisco = new AlmacenFichas(_paths.FichasDjPath);
            Assert.NotNull(enDisco.Obtener($"nueva {vuelta} 0.mp3"));
            Assert.NotNull(enDisco.Obtener($"nueva {vuelta} 1.mp3"));
        }
    }

    [Fact]
    public void Al_cerrar_se_vuelve_a_intentar_lo_que_no_se_pudo_guardar()
    {
        var motor = Motor(noSePuedeEscribir: _paths.FichasDjPath);
        Assert.NotEqual("", motor.GuardarFichas(new[] { "a.mp3" }, Energia8));
        Assert.True(motor.Fichas.SinGuardar);

        Directory.Delete(_paths.FichasDjPath);   // el otro programa ha soltado el archivo
        Assert.Empty(motor.GuardarTodo("al cerrar"));

        Assert.Equal(8, new AlmacenFichas(_paths.FichasDjPath).Obtener("a.mp3")!.Energia);
        Assert.False(motor.Fichas.SinGuardar);
        Assert.Empty(motor.Avisos.Textos);   // se puede cancelar el cierre, y el aviso ya no es cierto
    }

    // La energía con el teclado guarda con cada pulsación: esperar al disco detenía la ventana. El aviso del
    // fallo se retiene para que el guardado no pueda terminar hasta que la prueba lo diga.
    [Theory]
    [InlineData("Ficha DJ")]
    [InlineData("Bandeja")]
    public async Task La_energia_con_el_teclado_no_espera_al_disco(string pagina)
    {
        var motor = Motor(noSePuedeEscribir: _paths.FichasDjPath);
        using var disco = new ManualResetEventSlim();
        motor.Avisos.Cambiado += () => disco.Wait(TimeSpan.FromSeconds(30));
        var tema = new Track { FilePath = Path.Combine(_dir, "a.mp3") };
        ViewModelBase vm;
        Func<string> estado;
        Action<int> pulsar;
        if (pagina == "Bandeja")
        {
            var b = new BandejaViewModel(motor);
            b.Seleccionar(new[] { new BandejaRow(tema, null, new EntradaBandeja()) });
            (vm, estado, pulsar) = (b, () => b.Status, b.PonerEnergiaRapida);
        }
        else
        {
            var f = new FichasViewModel(motor);
            f.Seleccionar(new[] { new FichaRow(tema, null) });
            (vm, estado, pulsar) = (f, () => f.Status, f.PonerEnergiaRapida);
        }
        var avisado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, _) => { if (estado().StartsWith("⚠ No se pudo guardar en disco")) avisado.TrySetResult(); };

        pulsar(8);

        Assert.Equal(8, motor.Fichas.Obtener(tema.FilePath)!.Energia);   // la página ya la enseña
        Assert.False(avisado.Task.IsCompleted);
        disco.Set();
        await avisado.Task;
        Assert.Contains("fichas de DJ", Assert.Single(motor.Avisos.Textos));
    }

    [Fact]
    public void Sin_cambios_desde_el_ultimo_guardado_no_se_vuelve_a_escribir()
    {
        var almacen = new AlmacenFichas(_paths.FichasDjPath);
        almacen.Poner("a.mp3", new FichaDj { Energia = 5 });
        Assert.Equal("", almacen.Guardar());
        File.WriteAllText(_paths.FichasDjPath, "intacto");

        Assert.Equal("", almacen.Guardar());

        Assert.Equal("intacto", File.ReadAllText(_paths.FichasDjPath));
    }

    [Fact]
    public async Task La_copia_de_seguridad_lleva_las_fichas_que_no_se_pudieron_guardar()
    {
        var motor = Motor(noSePuedeEscribir: _paths.FichasDjPath);
        Assert.NotEqual("", motor.GuardarFichas(new[] { "a.mp3" }, Energia8));
        Directory.Delete(_paths.FichasDjPath);
        var ajustes = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        typeof(SettingsViewModel).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ajustes, motor);
        var zip = Path.Combine(_dir, "copia.zip");

        await ajustes.HacerCopiaAsync(zip);

        var copia = CopiaSeguridad.Leer(zip, _paths, out var error);
        Assert.True(copia != null, error);
        Assert.Contains("a.mp3", RutasJson.Texto(copia!.Archivos["fichas-dj.json"]));
    }

    // Cada forma de cambiar las fichas cuenta como pendiente, y nada más: sin cambios no se reescribe.
    [Fact]
    public void Todo_cambio_de_fichas_queda_pendiente_hasta_que_se_guarda()
    {
        var almacen = new AlmacenFichas(_paths.FichasDjPath);
        Assert.False(almacen.SinGuardar);
        void Pendiente(Action cambio)
        {
            cambio();
            Assert.True(almacen.SinGuardar);
            Assert.Equal("", almacen.Guardar());
            Assert.False(almacen.SinGuardar);
        }
        Pendiente(() => almacen.Poner("a.mp3", new FichaDj { Energia = 5 }));
        Pendiente(() => almacen.Mover("a.mp3", "b.mp3"));
        Pendiente(() => almacen.Reubicar(new Dictionary<string, string> { ["b.mp3"] = "c.mp3" }, r => r == "c.mp3"));
        Pendiente(() => almacen.Quitar("c.mp3"));

        almacen.Quitar("no-tiene.mp3");
        almacen.Mover("no-tiene.mp3", "d.mp3");
        Assert.False(almacen.SinGuardar);
    }

    [WindowsFact]
    public void Lo_que_cambia_mientras_se_escribe_sigue_pendiente()
    {
        var almacen = new AlmacenFichas(_paths.FichasDjPath);
        almacen.Poner("a.mp3", new FichaDj { Energia = 5 });
        Assert.Equal("", almacen.Guardar());

        var lector = new FileStream(_paths.FichasDjPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        ArchivoJson.TrasIntentoFallido = (_, _) => { almacen.Poner("b.mp3", new FichaDj { Energia = 9 }); lector.Dispose(); };
        almacen.Poner("a.mp3", new FichaDj { Energia = 6 });
        try { Assert.Equal("", almacen.Guardar()); }   // a mitad de este guardado llega la ficha de b
        finally { ArchivoJson.TrasIntentoFallido = null; lector.Dispose(); }

        Assert.True(almacen.SinGuardar);
    }

    // Quien cierra en ese momento tiene que ver que falta algo y esperar: si no, el proceso termina antes
    // que el guardado.
    [WindowsFact]
    public void Mientras_se_escribe_sigue_contando_como_pendiente()
    {
        var almacen = new AlmacenFichas(_paths.FichasDjPath);
        almacen.Poner("a.mp3", new FichaDj { Energia = 5 });
        File.WriteAllText(_paths.FichasDjPath, "{}");
        var pendiente = false;
        var lector = new FileStream(_paths.FichasDjPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        ArchivoJson.TrasIntentoFallido = (_, _) => { pendiente = almacen.SinGuardar; lector.Dispose(); };
        try { Assert.Equal("", almacen.Guardar()); }
        finally { ArchivoJson.TrasIntentoFallido = null; lector.Dispose(); }

        Assert.True(pendiente);
        Assert.False(almacen.SinGuardar);
    }

    // El que recoloca las fichas ponía su aviso con una clave que ningún guardado correcto quitaba.
    [Fact]
    public void El_aviso_de_las_fichas_recolocadas_se_quita_al_guardarse_bien()
    {
        var motor = Motor(noSePuedeEscribir: _paths.FichasDjPath);
        var ahora = Path.Combine(_dir, "ahora.mp3");
        File.WriteAllText(ahora, "");
        motor.Fichas.Poner(Path.Combine(_dir, "antes.mp3"), new FichaDj { Energia = 7 });
        using (var m = ManifiestoDeshacer.Abrir(_paths.NuevoManifiesto(), out _)!)
            m.Anotar(new UndoRecord { OrigPath = Path.Combine(_dir, "antes.mp3"), FinalPath = ahora, Renamed = true });
        Poner(motor, "_cerrojoReubicar", new object());
        Poner(motor, "_huerfanasConocidas", new HashSet<string>());
        Poner(motor, "_reubicarCon", new HashSet<string>());

        typeof(AppEngine).GetMethod("BucleReubicar", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(motor, new object?[] { null });

        Assert.Equal(7, motor.Fichas.Obtener(ahora)!.Energia);
        Assert.Contains("fichas de DJ", Assert.Single(motor.Avisos.Textos));

        Directory.Delete(_paths.FichasDjPath);
        Assert.Equal("", motor.GuardarFichas(new[] { "otra.mp3" }, Energia8));
        Assert.Empty(motor.Avisos.Textos);
    }

    [Fact]
    public void El_aviso_de_las_fichas_se_quita_tambien_al_renombrar()
    {
        var motor = Motor(noSePuedeEscribir: _paths.FichasDjPath);
        Assert.NotEqual("", motor.GuardarFichas(new[] { "otra.mp3" }, Energia8));
        Assert.Single(motor.Avisos.Textos);

        Directory.Delete(_paths.FichasDjPath);
        var cancion = Path.Combine(_dir, "Tema.mp3");
        Mp3Fixture.WriteMinMp3(cancion);
        Assert.Single(motor.RenombrarArchivos(new[] { (cancion, "Otro tema.mp3") }, null, CancellationToken.None).Hechos);

        Assert.Empty(motor.Avisos.Textos);
    }

    // El estado de la página lo sustituye enseguida el siguiente mensaje: el fallo tiene que quedar en la
    // banda de avisos hasta que se guarde bien.
    [Fact]
    public void Un_fallo_al_guardar_las_colecciones_sigue_a_la_vista()
    {
        var motor = Motor(noSePuedeEscribir: _paths.ColeccionesPath);
        var vm = new ColeccionesViewModel(motor) { Visible = true };

        vm.NuevaCommand.Execute(null);

        Assert.StartsWith("Define al menos una condición", vm.Status);
        Assert.Contains("colecciones", Assert.Single(motor.Avisos.Textos));

        Directory.Delete(_paths.ColeccionesPath);
        vm.DuplicarCommand.Execute(null);
        Assert.Empty(motor.Avisos.Textos);
        Assert.Equal(2, new AlmacenColecciones(_paths.ColeccionesPath).Todas.Count);
    }

    [Fact]
    public void Un_fallo_al_guardar_las_marcas_de_la_bandeja_sigue_a_la_vista()
    {
        var motor = Motor(noSePuedeEscribir: _paths.BandejaPath);
        var vm = new BandejaViewModel(motor);
        var ruta = Path.Combine(_dir, "bandeja", "Tema.mp3");
        var fila = new BandejaRow(new Track { FilePath = ruta }, null, motor.Bandeja.Registrar(ruta, DateTime.Now));
        vm.Rows.Add(fila);
        vm.Seleccionar(new[] { fila });

        vm.MarcarPreparadasCommand.Execute(null);

        Assert.Equal("1 canción marcada como preparada.", vm.Status);
        Assert.Contains("bandeja", Assert.Single(motor.Avisos.Textos));

        Directory.Delete(_paths.BandejaPath);
        vm.MarcarPreparadasCommand.Execute(null);
        Assert.Empty(motor.Avisos.Textos);
        Assert.Equal(EstadoBandeja.Preparada, new AlmacenBandeja(_paths.BandejaPath).Obtener(ruta)!.Estado);
    }
}
