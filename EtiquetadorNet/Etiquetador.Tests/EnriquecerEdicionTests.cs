using System.Reflection;
using System.Runtime.CompilerServices;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// Lo que el usuario decide en la tabla de Enriquecer se respeta: lo escrito a mano en las celdas se
/// escribe en el archivo y no se pierde al rehacer la lista, y lo que descarta o desmarca mientras se
/// aplica ya no se toca. Con la página, el motor y archivos de verdad.
/// </summary>
public class EnriquecerEdicionTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private string Musica => Path.Combine(_dir, "musica");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>La página con una propuesta en la caché («X nueva.mp3», título «X nueva») por cada archivo.</summary>
    private async Task<(EnrichViewModel Vm, AppEngine Motor)> MontarAsync(params string[] nombres)
    {
        foreach (var n in nombres)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Ruta(n))!);
            Mp3Fixture.WriteMinMp3(Ruta(n));
            using var f = TagLib.File.Create(Ruta(n));
            f.Tag.Title = "titi"; f.Tag.Performers = new[] { "bad bunny" }; f.Tag.Album = "un verano";
            f.Tag.Genres = new[] { "Latin" }; f.Tag.Year = 2020; f.Tag.BeatsPerMinute = 100;
            f.Save();
        }
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { Musica } }, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        await biblioteca.ScanAsync();
        var motor = MotorDePrueba.Crear(Path.Combine(_dir, "datos"), new Logger(), biblioteca);
        void Poner(string campo, object valor) => typeof(AppEngine).GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, valor);
        Poner("<Apply>k__BackingField", new ApplyEngine());
        // Solo para «Analizar», que con todo en la caché no consulta nada.
        Poner("<Spotify>k__BackingField", new SpotifyProvider(motor.Api));
        Poner("<Processor>k__BackingField", RuntimeHelpers.GetUninitializedObject(typeof(FileProcessor)));
        motor.Paths.EnsureDirectories();
        motor.Config.SaltarYaCorrectas = false;
        motor.Config.MinChangeIndex = 0;
        foreach (var n in nombres)
        {
            var nuevo = Path.GetFileNameWithoutExtension(n) + " nueva";
            motor.Analysis.Set(Ruta(n), motor.BuildOptions().Signature(), new ProcessResult
            {
                FilePath = Ruta(n), Old = Path.GetFileName(n), New = nuevo + ".mp3", Title = nuevo, Artist = "Bad Bunny", Album = "Un Verano Sin Ti",
                Genre = "Reggaeton", Year = "2022", Bpm = "107", BpmCatalogo = "107", Found = true, Source = "Deezer", Score = "12",
            });
        }
        var vm = new EnrichViewModel(motor);
        vm.LoadCached();
        Assert.Equal(nombres.Length, vm.Rows.Count);
        return (vm, motor);
    }

    private string Ruta(string nombre) => Path.Combine(Musica, nombre);
    private static PreviewRow Fila(EnrichViewModel vm, string nombre) => vm.Rows.Single(r => r.Old == nombre);

    private string Etiquetas(string nombre)
    {
        using var f = TagLib.File.Create(Ruta(nombre));
        return string.Join(" | ", f.Tag.Title, f.Tag.JoinedPerformers, f.Tag.Album, f.Tag.JoinedGenres, f.Tag.Year, BpmEtiqueta.Leer(f.Tag));
    }

    // ---------------------------------------------------------------- lo escrito a mano se escribe

    // «Sobrescribir» desmarcado, como viene de fábrica: el archivo ya tenía todas las etiquetas, lo
    // corregido en la tabla se quedaba sin escribir y la fila salía como aplicada.
    [Fact]
    public Task Lo_escrito_a_mano_se_escribe_aunque_la_cancion_ya_tuviera_esa_etiqueta() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3", "b.mp3");
        Assert.False(motor.Config.Overwrite);
        var fila = Fila(vm, "a.mp3");
        (fila.Title, fila.Artist, fila.Album, fila.Genre, fila.Year, fila.Bpm) = ("A MANO", "Yo", "Mi disco", "Dembow", "2021", "128");

        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.Equal("A MANO | Yo | Mi disco | Dembow | 2021 | 128", Etiquetas("a nueva.mp3"));
        // Lo que propuso el análisis y nadie ha tocado sigue sin pisar lo que había.
        Assert.Equal("titi | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("b nueva.mp3"));
        Assert.Empty(vm.Rows);

        // Y se deshace como todo lo demás.
        var res = new UndoEngine(motor.Paths).UndoLastRun();
        Assert.Equal((2, 0), (res.Reverted, res.Manual));
        Assert.Equal("titi | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("a.mp3"));
    });

    // El primer intento no pasa de validar el nombre: al corregirlo y volver a aplicar, el título
    // sigue contando como escrito a mano aunque la propuesta ya se quedara con él.
    [Fact]
    public Task Lo_escrito_a_mano_sigue_valiendo_en_el_segundo_intento() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3");
        var fila = Fila(vm, "a.mp3");
        fila.Title = "A MANO";
        fila.New = "un/nombre imposible.mp3";
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        Assert.StartsWith("⚠", fila.RowStatus);
        Assert.Equal("titi | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("a.mp3"));

        fila.New = "bueno.mp3";
        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.Equal("A MANO | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("bueno.mp3"));
    });

    // ---------------------------------------------------------------- descartar o desmarcar mientras se aplica

    /// <summary>Aplica las marcadas y hace algo justo cuando termina la primera.</summary>
    private static async Task AplicarYTrasLaPrimera(EnrichViewModel vm, Action hacer)
    {
        vm.Rows[0].PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PreviewRow.RowStatus)) hacer(); };
        await vm.AplicarMarcadasAsync(soloVisibles: false);
    }

    private string[] EnDisco() => Directory.GetFiles(Musica).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public Task Lo_que_se_descarta_mientras_se_aplica_ya_no_se_toca() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3", "b.mp3", "c.mp3");

        await AplicarYTrasLaPrimera(vm, () =>
        {
            vm.SetSelection(new[] { Fila(vm, "b.mp3") });
            vm.RemoveSelectedCommand.Execute(null);
        });

        Assert.Equal(new[] { "a nueva.mp3", "b.mp3", "c nueva.mp3" }, EnDisco());
        Assert.StartsWith("Aplicados 2 de 2.", vm.Status);
        Assert.True(motor.Ignored.Contains(Ruta("b.mp3")));
        Assert.Empty(vm.Rows);
    });

    [Fact]
    public Task Lo_que_se_desmarca_mientras_se_aplica_ya_no_se_toca_y_sigue_en_la_lista() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3", "b.mp3");

        await AplicarYTrasLaPrimera(vm, () => Fila(vm, "b.mp3").Apply = false);

        Assert.Equal(new[] { "a nueva.mp3", "b.mp3" }, EnDisco());
        Assert.Equal("b.mp3", Assert.Single(vm.Rows).Old);
        Assert.StartsWith("Aplicada «a.mp3».", vm.Status);
    });

    // «Aplicar esta canción» aplica la elegida esté marcada o no.
    [Fact]
    public Task Aplicar_esta_cancion_no_mira_la_casilla() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3");
        vm.SelectedRow = Fila(vm, "a.mp3");
        vm.SelectedRow.Apply = false;

        await vm.ApplySelectedCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "a nueva.mp3" }, EnDisco());
    });

    // La misma pregunta en No encontradas: el lote de sugerencias aceptadas también es una lista fija.
    [Fact]
    public Task En_no_encontradas_lo_descartado_a_mitad_tampoco_se_toca() => UnSoloHilo.Ejecutar(async () =>
    {
        var (_, motor) = await MontarAsync("a.mp3", "b.mp3", "c.mp3");
        var vm = new NotFoundViewModel(motor);
        foreach (var n in new[] { "a", "b", "c" })
            vm.Rows.Add(new NotFoundRow { FileName = n + ".mp3", FilePath = Ruta(n + ".mp3"), Suggestion = n + " sugerida", AiArtist = "X", AiTitle = n });
        var (primera, segunda) = (vm.Rows[0], vm.Rows[1]);
        vm.SetSelection(vm.Rows);
        File.Delete(Ruta("a.mp3"));   // la primera falla, y su aviso en la fila es la señal para descartar la segunda
        primera.PropertyChanged += (_, _) =>
        {
            vm.SetSelection(new[] { segunda });
            vm.DiscardSelectedCommand.Execute(null);
        };

        await vm.AcceptSuggestionCommand.ExecuteAsync(null);

        Assert.Equal(new[] { "b.mp3", "c sugerida.mp3" }, EnDisco());
        Assert.Equal("Aplicadas 1 de 2 · 1 sin poder escribir", vm.Status);
    });
}
