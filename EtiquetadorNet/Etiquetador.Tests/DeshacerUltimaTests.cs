using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// «Deshacer última» en la página Enriquecer: dice qué ejecución va a deshacer y a cuántos archivos
/// afecta antes de empezar, deshace esa y no otra, se puede cancelar y, si no puede, dice por qué.
/// </summary>
public class DeshacerUltimaTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppPaths _paths;
    private readonly AppEngine _motor;

    public DeshacerUltimaTests()
    {
        _paths = new AppPaths(Path.Combine(_dir, "datos"));
        _paths.EnsureDirectories();
        _motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(),
                                     new LibraryStore(new AppConfig(), () => { }, new ScanCache(_paths.ScanCachePath)));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Canciones con el título cambiado de «Antes» a «Después», anotadas en un manifiesto.</summary>
    private List<string> Ejecucion(string manifiesto, TipoEjecucion tipo, params string[] nombres)
    {
        var rutas = nombres.Select(n => Path.Combine(_dir, n)).ToList();
        foreach (var r in rutas)
        {
            Mp3Fixture.WriteMinMp3(r);
            Mp3Fixture.SetTags(r, "Después", null, null);
        }
        File.WriteAllText(Path.Combine(_paths.UndoDir, manifiesto), string.Concat(rutas.Select(r => JsonSerializer.Serialize(new UndoRecord
        {
            OrigPath = r, FinalPath = r, Origen = tipo.ToString(), Aplicada = tipo == TipoEjecucion.AplicarPropuestas,
            Fields = new() { ["Title"] = FieldChange.Str("Antes", "Después") },
        }) + "\n")));
        return rutas;
    }

    private static string[] Titulos(IEnumerable<string> rutas) => rutas.Select(r => Mp3Fixture.GetTitle(r) ?? "").ToArray();

    [Fact]
    public Task Dice_que_va_a_deshacer_y_sin_confirmar_no_toca_nada() => UnSoloHilo.Ejecutar(async () =>
    {
        var vieja = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.AplicarPropuestas, "vieja.mp3");
        var ultima = Ejecucion("run_20261002_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3", "b.mp3");
        var vm = new EnrichViewModel(_motor);
        PlanDeshacer? visto = null;

        await vm.DeshacerUltimaAsync(p => { visto = p; return Task.FromResult(false); });

        Assert.Equal("run_20261002_100000", visto!.Ejecucion.Id);
        Assert.StartsWith("2 archivos volverán a como estaban", visto.Cuerpo);
        Assert.Contains("02/10/2026 10:00", visto.Titulo);
        Assert.Equal(new[] { "Después", "Después", "Después" }, Titulos(ultima.Concat(vieja)));
        Assert.Equal("No se ha deshecho nada.", vm.Status);

        await vm.DeshacerUltimaAsync(_ => Task.FromResult(true));

        Assert.Equal(new[] { "Antes", "Antes", "Después" }, Titulos(ultima.Concat(vieja)));
        Assert.StartsWith("Deshecho: 2 revertidos", vm.Status);
        Assert.False(vm.IsBusy);

        // Una sola canción aplicada no pregunta.
        await vm.DeshacerUltimaAsync(_ => throw new InvalidOperationException("no debía preguntar"));
        Assert.Equal(new[] { "Antes" }, Titulos(vieja));

        await vm.DeshacerUltimaAsync(_ => throw new InvalidOperationException("no debía preguntar"));
        Assert.Equal("No hay ninguna ejecución que deshacer.", vm.Status);
    });

    // Lo que se deshace es lo confirmado, aunque mientras se pregunta llegue una ejecución más reciente.
    [Fact]
    public Task Deshace_la_ejecucion_confirmada_y_no_la_que_sea_la_ultima_entonces() => UnSoloHilo.Ejecutar(async () =>
    {
        var confirmada = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3", "b.mp3");
        var posterior = new List<string>();
        var vm = new EnrichViewModel(_motor);

        await vm.DeshacerUltimaAsync(_ =>
        {
            posterior = Ejecucion("run_20261002_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "c.mp3");
            return Task.FromResult(true);
        });

        Assert.Equal(new[] { "Antes", "Antes", "Después" }, Titulos(confirmada.Concat(posterior)));
    });

    // Un manifiesto del que solo quedan líneas ilegibles no puede tapar a las ejecuciones anteriores.
    [Fact]
    public Task Una_ejecucion_que_no_se_deja_leer_no_tapa_a_la_anterior() => UnSoloHilo.Ejecutar(async () =>
    {
        var canciones = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3", "b.mp3");
        File.WriteAllText(Path.Combine(_paths.UndoDir, "run_20261002_100000.jsonl"), "{\"OrigPath\": \"a medio esc\n");

        await new EnrichViewModel(_motor).DeshacerUltimaAsync(_ => Task.FromResult(true));

        Assert.Equal(new[] { "Antes", "Antes" }, Titulos(canciones));
    });

    // Con el historial en uso solo un instante, el análisis lo veía vacío y se deshacía entero sin preguntar.
    [Fact]
    public void Si_el_historial_no_se_deja_leer_no_se_toma_por_ilegible()
    {
        Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3");
        var historial = new HistorialDeshacer(_paths.UndoDir);
        var ejecucion = historial.Leer("run_20261001_100000")!;

        Assert.Throws<IOException>(() => EnrichViewModel.SoloIlegibles(historial, ejecucion));   // la línea es buena
        using (new FileStream(ejecucion.Manifiesto!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => EnrichViewModel.SoloIlegibles(historial, ejecucion));
    }

    [Fact]
    public Task Si_la_ultima_no_se_puede_deshacer_dice_cual_es_y_como_seguir() => UnSoloHilo.Ejecutar(async () =>
    {
        var anterior = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3");
        var final = Path.Combine(_dir, "Artista - Tema.mp3");
        var antes = Path.Combine(_dir, "descarga.mp3");
        Mp3Fixture.WriteMinMp3(final);
        Mp3Fixture.WriteMinMp3(antes);   // otro archivo ocupa el nombre al que volvería
        File.WriteAllText(Path.Combine(_paths.UndoDir, "run_20261002_100000.jsonl"),
                          JsonSerializer.Serialize(new UndoRecord { OrigPath = antes, FinalPath = final, Renamed = true, Origen = nameof(TipoEjecucion.Renombrado) }) + "\n");
        var vm = new EnrichViewModel(_motor);

        await vm.DeshacerUltimaAsync(_ => throw new InvalidOperationException("no hay nada que confirmar"));

        Assert.StartsWith("No se ha podido deshacer «Renombrado» del 02/10/2026 10:00, la ejecución más reciente. 1 archivo no puede volver", vm.Status);
        Assert.EndsWith("no pasa a las anteriores: puedes deshacerlas, o dar esta por perdida, en «Historial de cambios…».", vm.Status);
        Assert.True(File.Exists(final));
        Assert.Equal(new[] { "Después" }, Titulos(anterior));
    });

    // Ya está deshecho: que después no se pueda releer la biblioteca no lo convierte en un fallo al deshacer.
    [Fact]
    public Task Si_tras_deshacer_no_se_puede_releer_la_biblioteca_se_dicen_las_dos_cosas() => UnSoloHilo.Ejecutar(async () =>
    {
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { _dir } }, () => { }, new ScanCache(_paths.ScanCachePath), _ => throw new IOException("disco ocupado"));
        var motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(), biblioteca);
        var canciones = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3");
        var vm = new EnrichViewModel(motor);

        await vm.DeshacerUltimaAsync(_ => Task.FromResult(true));

        Assert.Equal(new[] { "Antes" }, Titulos(canciones));
        Assert.StartsWith("Deshecho: 1 revertido", vm.Status);
        Assert.Contains("no se ha podido releer la biblioteca", vm.Status);
        Assert.False(vm.IsBusy);
    });

    // El historial abierto por otro programa (OneDrive, el antivirus): antes el estado se quedaba en
    // «Deshaciendo la última ejecución…». Tampoco vale pasar a la anterior.
    [Fact]
    public Task Con_el_historial_en_uso_lo_dice_y_no_deshace_otra_ejecucion() => UnSoloHilo.Ejecutar(async () =>
    {
        var anterior = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3");
        Ejecucion("run_20261002_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "b.mp3");
        var ultimo = Path.Combine(_paths.UndoDir, "run_20261002_100000.jsonl");
        var vm = new EnrichViewModel(_motor);
        var ejecucion = new HistorialDeshacer(_paths.UndoDir).Leer("run_20261002_100000")!;

        using (new FileStream(ultimo, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await vm.DeshacerUltimaAsync(_ => Task.FromResult(true));
            Assert.StartsWith("No se ha podido deshacer: ", vm.Status);
            Assert.False(vm.IsBusy);

            // Desde el historial, la ventana y la página de detrás dicen lo mismo.
            vm.Status = "";
            Assert.StartsWith("No se ha podido deshacer: ", await vm.DeshacerDelHistorialAsync(ejecucion, null));
            Assert.StartsWith("No se ha podido deshacer: ", vm.Status);
            Assert.False(vm.IsBusy);
        }
        Assert.Equal(new[] { "Después" }, Titulos(anterior));
    });

    [Fact]
    public Task Cancelar_para_el_deshacer_entre_archivo_y_archivo() => UnSoloHilo.Ejecutar(async () =>
    {
        var canciones = Ejecucion("run_20261001_100000.jsonl", TipoEjecucion.EdicionEtiquetas, "a.mp3", "b.mp3", "c.mp3");
        var vm = new EnrichViewModel(_motor);
        var historial = vm.CrearHistorial();
        await historial.CargarAsync();
        var plan = await historial.PrepararAsync(soloMarcadas: false);
        // El primero que se deshace es el último que se hizo.
        _motor.Undo.AlDeshacer = _ => historial.CancelarCommand.Execute(null);

        await historial.EjecutarAsync(plan!);

        Assert.Equal(new[] { "Después", "Después", "Antes" }, Titulos(canciones));
        Assert.Contains("Cancelado: quedan 2 cambios por deshacer", vm.Status);
        Assert.Equal(vm.Status, historial.Estado);
        Assert.False(historial.Deshaciendo);

        _motor.Undo.AlDeshacer = _ => vm.CancelCommand.Execute(null);   // el de la página y el cierre de la ventana
        await vm.DeshacerUltimaAsync(_ => Task.FromResult(true));
        Assert.Equal(new[] { "Después", "Antes", "Antes" }, Titulos(canciones));
        Assert.Contains("Cancelado: queda 1 cambio por deshacer", vm.Status);
    });
}
