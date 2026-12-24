using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Cerrar BeatTag con un proceso que escribe en la música lo para entre una canción y la siguiente.
/// Sin cancelación, el cierre esperaba 15 s y cortaba el guardado de una canción, que quedaba con el
/// audio dañado (y eso deshacer no lo repara).
/// </summary>
public class CerrarSinDanarTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppPaths _paths;

    public CerrarSinDanarTests()
    {
        _paths = new AppPaths(Path.Combine(_dir, "datos"));
        _paths.EnsureDirectories();
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private (string Ruta, string Nombre)[] Canciones(int cuantas)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "musica"));
        return Enumerable.Range(1, cuantas).Select(i =>
        {
            var ruta = Path.Combine(_dir, "musica", $"Tema {i}.mp3");
            Mp3Fixture.WriteMinMp3(ruta);
            return (ruta, Path.GetFileName(ruta));
        }).ToArray();
    }

    private string Coleccion(IEnumerable<(string Ruta, string Nombre)> canciones)
    {
        var xml = Path.Combine(_dir, "coleccion.xml");
        File.WriteAllText(xml, "<DJ_PLAYLISTS Version=\"1.0.0\"><COLLECTION>" + string.Concat(canciones.Select(c =>
            $"""<TRACK Name="{c.Nombre}" AverageBpm="124.00" Tonality="8A" Location="{RekordboxRelocator.PathToLocation(c.Ruta)}"/>"""))
            + "</COLLECTION></DJ_PLAYLISTS>");
        return xml;
    }

    private static List<byte[]> Bytes(IEnumerable<(string Ruta, string Nombre)> canciones) => canciones.Select(c => File.ReadAllBytes(c.Ruta)).ToList();

    [Fact]
    public void Cancelar_la_importacion_de_rekordbox_deja_intactas_las_que_faltan()
    {
        var canciones = Canciones(5);
        var xml = Coleccion(canciones);
        var antes = Bytes(canciones);
        using var cts = new CancellationTokenSource();
        var escritas = 0;
        var avances = new List<(int, int)>();
        var manifiesto = _paths.NuevoManifiesto();

        var r = LibraryViewModel.ImportarConHistorial(xml, canciones, overwrite: true, manifiesto,
            (_, _) => { if (++escritas == 2) cts.Cancel(); }, cts.Token, new Anotador(avances));

        Assert.True(r.Cancelada);
        Assert.Equal((5, 2), (r.Coincidencias, r.Actualizadas));
        Assert.Equal(new[] { (1, 5), (2, 5) }, avances);
        Assert.Equal(new[] { false, false, true, true, true }, Bytes(canciones).Zip(antes, (a, b) => a.SequenceEqual(b)));
        Assert.Equal("Importación cancelada. rekordbox: 5 canciones encontradas · 2 actualizadas. Se puede deshacer desde Enriquecer.",
                     LibraryViewModel.TextoImportacionRekordbox(r.Entradas, r.Coincidencias, r.Actualizadas, r.Fallos.Count, r.Detenido, r.Cancelada));
        Assert.Equal(2, new UndoEngine(_paths).UndoLastRun(manifiesto).Reverted);
    }

    private sealed class Anotador(List<(int, int)> avances) : IProgress<(int Hechas, int Total)>
    {
        public void Report((int Hechas, int Total) p) => avances.Add(p);
    }

    [Fact]
    public void Cancelar_la_escritura_en_el_comentario_deja_intactas_las_que_faltan()
    {
        var canciones = Canciones(4);
        var antes = Bytes(canciones);
        using var cts = new CancellationTokenSource();
        using var historial = ManifiestoDeshacer.Abrir(_paths.NuevoManifiesto(), out var error);

        var r = AppEngine.VolcarComentarios(canciones.Select(c => c.Ruta).ToList(), _ => new FichaDj { Energia = 7 },
                                            historial, error, (_, _, _) => cts.Cancel(), null, cts.Token);

        Assert.True(r.Cancelado);
        Assert.Equal(1, r.Escritas);
        Assert.Equal(new[] { false, true, true, true }, Bytes(canciones).Zip(antes, (a, b) => a.SequenceEqual(b)));
        Assert.Equal("Escritura cancelada. Comentario actualizado en 1 canción(es). Se puede deshacer desde Enriquecer.", FichasViewModel.TextoVolcado(r));
    }

    // El recorrido entero: la página se ocupa, el cierre la cancela por su PaginaNav y la página para
    // antes de tocar una canción. Cada caso falla si a esa página le falta el Cancelar.
    [Theory]
    [InlineData("importar")]
    [InlineData("ficha")]
    [InlineData("bandeja")]
    [InlineData("sugerencias")]
    [InlineData("deshacer")]
    public Task El_cierre_para_todo_lo_que_escribe_en_lotes(string proceso) => UnSoloHilo.Ejecutar(async () =>
    {
        var canciones = Canciones(3);
        var antes = Bytes(canciones);
        var store = new LibraryStore(new AppConfig(), () => { }, new ScanCache(_paths.ScanCachePath));
        store.AddFolder(Path.Combine(_dir, "musica"));
        await store.ScanAsync();
        var motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(), store);
        var fichas = store.Tracks.Select(t => (Cancion: t, Ficha: new FichaDj { Energia = 7 })).ToList();
        foreach (var (t, ficha) in fichas) motor.Fichas.Poner(t.FilePath, ficha);
        var manifiesto = _paths.NuevoManifiesto();
        File.WriteAllLines(manifiesto, canciones.Select(c => System.Text.Json.JsonSerializer.Serialize(new UndoRecord
        {
            OrigPath = c.Ruta, FinalPath = c.Ruta, Fields = new() { ["Title"] = FieldChange.Str("Antes", "") },
        })));
        var vm = new MainViewModel(motor);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Busy) && vm.Busy) vm.CancelarPorApagado(TimeSpan.Zero);
        };

        string estado;
        switch (proceso)
        {
            case "importar":
                await vm.Library.ImportRekordboxAsync(Coleccion(canciones));
                estado = vm.Library.Status;
                break;
            case "ficha":
                vm.Fichas.Seleccionar(fichas.Select(f => new FichaRow(f.Cancion, f.Ficha)));
                await vm.Fichas.VolcarAlComentarioAsync();
                estado = vm.Fichas.Status;
                break;
            case "bandeja":
                vm.Bandeja.Seleccionar(fichas.Select(f => new BandejaRow(f.Cancion, f.Ficha, new EntradaBandeja())));
                await vm.Bandeja.VolcarAlComentarioAsync();
                estado = vm.Bandeja.Status;
                break;
            case "sugerencias":
                vm.NotFound.SetSelection(canciones.Select(c => new NotFoundRow
                {
                    FilePath = c.Ruta, FileName = c.Nombre, Suggestion = "Artista - " + c.Nombre, AiArtist = "Artista", AiTitle = "Título",
                }));
                await vm.NotFound.AcceptSuggestionCommand.ExecuteAsync(null);
                estado = vm.NotFound.Status;
                break;
            default:
                await vm.Enrich.DeshacerUltimaAsync(_ => Task.FromResult(true));
                estado = vm.Enrich.Status;
                Assert.Equal(3, File.ReadAllLines(manifiesto).Length);   // todo sigue pendiente
                break;
        }

        Assert.Contains("cancelad", estado, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(antes, Bytes(canciones));
        Assert.False(vm.Busy);
    });
}
