using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Aplicar en Enriquecer y aceptar sugerencias en No encontradas no siguen cambiando canciones cuando
/// el historial para deshacer no se puede escribir (sin espacio, sin permiso, retenido por otro programa).
/// </summary>
public class AplicarSinHistorialTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppPaths _paths;
    private readonly AppEngine _motor;
    private readonly List<string> _canciones = new();
    private FileStream? _retenido;

    public AplicarSinHistorialTests()
    {
        _paths = new AppPaths(Path.Combine(_dir, "datos"));
        _paths.EnsureDirectories();
        _motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(),
                                     new LibraryStore(new AppConfig(), () => { }, new ScanCache(_paths.ScanCachePath)));
        for (var i = 1; i <= 4; i++)
        {
            _canciones.Add(Path.Combine(_dir, $"vieja {i}.mp3"));
            Mp3Fixture.WriteMinMp3(_canciones[^1]);
        }
    }

    public void Dispose()
    {
        _retenido?.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>La carpeta del historial deja de servir antes de empezar.</summary>
    private void SinCarpeta()
    {
        Directory.Delete(_paths.UndoDir, true);
        File.WriteAllText(_paths.UndoDir, "x");
    }

    /// <summary>Otro programa retiene el historial justo antes de la segunda canción.</summary>
    private void RetenerTrasLaPrimera()
        => _retenido ??= Directory.GetFiles(_paths.UndoDir, "*.jsonl").Select(f => new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None)).FirstOrDefault();

    private EnrichViewModel Enriquecer()
    {
        var vm = new EnrichViewModel(_motor);
        foreach (var c in _canciones)
        {
            var viejo = Path.GetFileName(c);
            var r = new ProcessResult { FilePath = c, Old = viejo, New = viejo.Replace("vieja", "nueva"), Title = "Nuevo", Found = true };
            vm.Rows.Add(new PreviewRow { Result = r, Old = viejo, New = r.New, Title = r.Title, Apply = true });
        }
        return vm;
    }

    private int Cambiadas => _canciones.Count(c => !File.Exists(c));

    [Fact]
    public Task Sin_poder_crear_el_historial_no_se_aplica_ninguna() => UnSoloHilo.Ejecutar(async () =>
    {
        SinCarpeta();
        var vm = Enriquecer();

        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.Equal(0, Cambiadas);
        Assert.All(_canciones, c => Assert.Equal("", Mp3Fixture.GetTitle(c)));
        Assert.StartsWith("⚠ No se ha tocado ningún archivo: no se pudo crear el historial para deshacer", vm.Status);
        Assert.Equal(4, vm.Rows.Count);
    });

    [Fact]
    public Task Si_el_historial_falla_a_mitad_se_para_y_lo_anterior_se_puede_deshacer() => UnSoloHilo.Ejecutar(async () =>
    {
        var vm = Enriquecer();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Status) && vm.Status.StartsWith("Aplicando 2/4")) RetenerTrasLaPrimera(); };

        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.Equal(1, Cambiadas);
        Assert.StartsWith("Aplicados 1 de 4.", vm.Status);
        Assert.Contains("⚠ Se ha detenido en «vieja 2.mp3»", vm.Status);
        Assert.Contains("Ese archivo y los siguientes se han quedado como estaban; lo anterior sí se puede deshacer", vm.Status);
        Assert.Equal(3, vm.Rows.Count);   // la aplicada sale de la lista; las demás siguen en ella
        Assert.StartsWith("⚠ no se pudo anotar en el historial para deshacer", vm.Rows[0].RowStatus);
        Assert.Contains("el archivo se ha quedado como estaba", vm.Rows[0].RowStatus);   // este, no todo el lote
        _retenido!.Dispose();
        Assert.Equal(1, new UndoEngine(_paths).UndoLastRun().Reverted);
        Assert.Equal(0, Cambiadas);
    });

    // El disco se llena justo al anotar: esa canción ya está cambiada y el texto lo distingue.
    [Fact]
    public void Si_la_ultima_quedo_cambiada_sin_anotar_se_dice()
    {
        var cambiada = new ApplyOneResult("nueva.mp3", true, null, true, "", true, "", "no hay espacio");

        var texto = AppEngine.ParadaAlAplicar(Path.Combine(_dir, "vieja.mp3"), cambiada, esLaPrimera: false, null);

        Assert.StartsWith("Se ha detenido en «vieja.mp3»: ese archivo ya está cambiado", texto);
        Assert.Contains("(no hay espacio) y su cambio NO se puede deshacer", texto);
    }

    [Fact]
    public Task Las_sugerencias_de_la_IA_tampoco_se_escriben_sin_historial() => UnSoloHilo.Ejecutar(async () =>
    {
        SinCarpeta();
        var vm = new NotFoundViewModel(_motor);
        foreach (var c in _canciones)
            vm.Rows.Add(new NotFoundRow { FilePath = c, FileName = Path.GetFileName(c), Suggestion = "Artista - " + Path.GetFileNameWithoutExtension(c), AiArtist = "Artista", AiTitle = "Título" });
        vm.SetSelection(vm.Rows);

        await vm.AcceptSuggestionCommand.ExecuteAsync(null);

        Assert.Equal(0, Cambiadas);
        Assert.StartsWith("⚠ No se ha tocado ningún archivo", vm.Status);
        Assert.Equal(4, vm.Rows.Count);
    });
}
