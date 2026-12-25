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
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { Musica } }, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")), Ordenada);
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
            motor.Analysis.Set(Ruta(n), motor.BuildOptions().Signature(), Propuesta(n, nuevo, "Un Verano Sin Ti"));
        }
        var vm = new EnrichViewModel(motor);
        vm.LoadCached();
        Assert.Equal(nombres.Length, vm.Rows.Count);
        return (vm, motor);
    }

    private ProcessResult Propuesta(string archivo, string titulo, string album, int segundos = 1) => new()
    {
        FilePath = Ruta(archivo), Old = Path.GetFileName(archivo), New = titulo + ".mp3", Title = titulo, Artist = "Bad Bunny", Album = album,
        Genre = "Reggaeton", Year = "2022", Bpm = "107", BpmCatalogo = "107", Found = true, Source = "Deezer", Score = "12", DurLocal = segundos,
    };

    // El sistema de archivos no promete ningún orden, y qué canción va primero importa en varias pruebas.
    private static CarpetaRecorrida Ordenada(string carpeta)
    {
        var c = LibraryScanner.Recorrer(carpeta);
        return c with { Archivos = c.Archivos.Order(StringComparer.Ordinal).ToList() };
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

    // Lo que no se entiende se descartaba en silencio, y la canción se daba por aplicada sin ello.
    [Fact]
    public Task Un_anio_o_un_bpm_que_no_se_entienden_no_se_dan_por_aplicados() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3", "b.mp3", "c.mp3");
        (Fila(vm, "a.mp3").Year, Fila(vm, "a.mp3").Bpm) = ("2021 ", " 128");   // con un espacio al pegar
        Fila(vm, "b.mp3").Year = "21";
        Fila(vm, "c.mp3").Bpm = "128 bpm";

        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.StartsWith("Aplicados 1 de 3.", vm.Status);
        Assert.Equal("titi | bad bunny | un verano | Latin | 2021 | 128", Etiquetas("a nueva.mp3"));
        Assert.StartsWith("⚠ No se ha escrito nada: el año «21» no es válido.", Fila(vm, "b.mp3").RowStatus);
        Assert.StartsWith("⚠ No se ha escrito nada: el BPM «128 bpm» no es válido.", Fila(vm, "c.mp3").RowStatus);
        Assert.Equal(new[] { "a nueva.mp3", "b.mp3", "c.mp3" }, EnDisco());
        Assert.Equal("titi | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("b.mp3"));

        // Con el campo desactivado en Opciones no se iba a escribir: no estorba.
        vm.WriteYear = false;
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        Assert.Equal(new[] { "a nueva.mp3", "b nueva.mp3", "c.mp3" }, EnDisco());
    });

    // La caché guardaba lo escrito a mano como si lo hubiera propuesto el catálogo.
    [Fact]
    public Task Un_intento_fallido_no_cambia_la_propuesta_guardada() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3");
        var fila = Fila(vm, "a.mp3");
        (fila.Title, fila.New) = ("A MANO", "un/nombre imposible.mp3");
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        Assert.StartsWith("⚠", fila.RowStatus);

        Assert.Equal("", motor.Analysis.Save());
        var guardada = new AnalysisCache(motor.Paths.AnalysisCachePath).Get(Ruta("a.mp3"), motor.BuildOptions().Signature())!;

        Assert.Equal(("a nueva", "a nueva.mp3", null), (guardada.Title, guardada.New, guardada.Editados));
    });

    // El primer intento no pasa de validar el nombre: al corregirlo y volver a aplicar, el título
    // sigue contando como escrito a mano.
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

    // ---------------------------------------------------------------- cambiar el umbral y volver a analizar

    [Fact]
    public Task Cambiar_el_umbral_conserva_lo_escrito_a_mano_y_no_mira_el_disco() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3", "b.mp3");
        File.Delete(Ruta("b.mp3"));   // si se mirara el disco, no volvería a salir
        var fila = Fila(vm, "a.mp3");
        fila.Title = "A MANO";
        fila.New = "Mi nombre.mp3";
        fila.Apply = false;

        vm.MinChangeIndex = 8;   // por encima de las dos propuestas

        Assert.Same(fila, Assert.Single(vm.Rows));   // la editada se queda aunque no llegue al umbral
        Assert.Equal(("A MANO", "Mi nombre.mp3", false), (fila.Title, fila.New, fila.Apply));
        Assert.Equal((0, 0), (vm.Marcadas, vm.RenombradosPendientes));

        vm.MinChangeIndex = 0;
        Assert.Equal(new[] { "a.mp3", "b.mp3" }, vm.Rows.Select(r => r.Old));
        Assert.Equal("A MANO", Fila(vm, "a.mp3").Title);

        fila.Apply = true;
        Assert.Equal((2, 2), (vm.Marcadas, vm.RenombradosPendientes));
    });

    // Ver solo una carpeta deja fuera lo escrito en las demás: vuelve al verlas todas.
    [Fact]
    public Task Limitar_la_lista_a_una_carpeta_no_pierde_lo_escrito_en_otra() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3", Path.Combine("sub", "b.mp3"));
        Fila(vm, "a.mp3").Title = "A MANO";
        var solo = new AmbitoAnalisis(Path.Combine(Musica, "sub"), Musica);

        await vm.AnalizarAmbitoAsync(solo, marcarRaiz: false);
        Assert.Equal("b.mp3", Assert.Single(vm.Rows).Old);
        vm.VerTodasCommand.Execute(null);
        Assert.Equal("A MANO", Fila(vm, "a.mp3").Title);

        // Si entretanto se sustituye el archivo, lo escrito era para el anterior.
        await vm.AnalizarAmbitoAsync(solo, marcarRaiz: false);
        vm.RetirarFilasDe(new[] { Ruta("a.mp3") });
        vm.VerTodasCommand.Execute(null);
        Assert.Equal("a nueva", Fila(vm, "a.mp3").Title);
    });

    // Con la caché, analizar otra vez da la misma propuesta: lo corregido a mano no se tira.
    [Fact]
    public Task Analizar_otra_vez_conserva_lo_escrito_a_mano() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, _) = await MontarAsync("a.mp3", "b.mp3");
        Fila(vm, "a.mp3").Title = "A MANO";

        await vm.AnalyzeAsync();

        Assert.Equal(new[] { "A MANO", "b nueva" }, vm.Rows.Select(r => r.Title));

        // Tampoco si se cancela antes de llegar a ella.
        Fila(vm, "b.mp3").Title = "TAMBIÉN A MANO";
        vm.Rows.CollectionChanged += (_, e) => { if (e.NewItems != null) vm.CancelCommand.Execute(null); };
        await vm.AnalyzeAsync();

        Assert.StartsWith("Análisis cancelado", vm.Status);
        Assert.Equal(new[] { "A MANO", "TAMBIÉN A MANO" }, vm.Rows.Select(r => r.Title));
    });

    // «Reanalizar todo» consulta también las corregidas a mano: cambia la propuesta, no lo escrito.
    [Fact]
    public Task Reanalizar_todo_consulta_de_nuevo_y_conserva_lo_escrito_a_mano() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("Bad Bunny - Monaco.mp3", "Bad Bunny - Neverita.mp3");
        var catalogo = new CatalogoFalso().Responde(CatalogoFalso.BusquedaDeezer("monaco"), CatalogoFalso.DeezerBusqueda(1, "Bad Bunny", "Monaco", 1, album: "Disco nuevo"));
        typeof(AppEngine).GetField("<Processor>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, catalogo.Procesador(_dir));
        foreach (var f in vm.Rows) f.Title = "A MANO " + f.Old;

        await vm.ReanalyzeAllCommand.ExecuteAsync(null);

        Assert.StartsWith("Analizadas 2 · propuestas 2", vm.Status);
        var monaco = Fila(vm, "Bad Bunny - Monaco.mp3");
        Assert.Equal(("A MANO Bad Bunny - Monaco.mp3", "Disco nuevo", "Bad Bunny - Monaco.mp3"), (monaco.Title, monaco.Album, monaco.New));
        // Esta vez no se ha encontrado: lo escrito no se pierde por eso.
        var neverita = Fila(vm, "Bad Bunny - Neverita.mp3");
        Assert.Equal(("A MANO Bad Bunny - Neverita.mp3", "Un Verano Sin Ti"), (neverita.Title, neverita.Album));
    });

    // Otro programa ha cambiado el archivo: la propuesta de antes se marcaba para aplicarla al nuevo.
    [Fact]
    public Task Si_el_archivo_cambia_se_rehace_la_propuesta_y_solo_queda_lo_escrito_a_mano() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3");
        async Task CambiarArchivoAsync(ProcessResult propuesta)
        {
            using (var f = TagLib.File.Create(Ruta("a.mp3"))) { f.Tag.Comment = (f.Tag.Comment ?? "") + new string('x', 5000); f.Save(); }
            await motor.Library.ScanAsync();
            vm.LoadCached();
            Assert.Empty(vm.Rows);   // hasta que se analice, no se propone nada
            motor.Analysis.Set(Ruta("a.mp3"), motor.BuildOptions().Signature(), propuesta);
            await vm.AnalyzeAsync();
        }
        Fila(vm, "a.mp3").Title = "A MANO";

        await CambiarArchivoAsync(Propuesta("a.mp3", "otra", "Otro disco"));
        Assert.Equal(("A MANO", "Otro disco", "otra.mp3"), (Fila(vm, "a.mp3").Title, Fila(vm, "a.mp3").Album, Fila(vm, "a.mp3").New));

        // Con otra duración es otra grabación: lo escrito no era para ella.
        await CambiarArchivoAsync(Propuesta("a.mp3", "distinta", "Otro disco", segundos: 200));
        Assert.Equal("distinta", Fila(vm, "a.mp3").Title);

        // El catálogo propone ahora justo lo que se escribió: sigue siendo lo escrito a mano, y se escribe.
        Fila(vm, "a.mp3").Title = "A MANO";
        await CambiarArchivoAsync(Propuesta("a.mp3", "A MANO", "Otro disco", segundos: 200));
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        Assert.Equal("A MANO | bad bunny | un verano | Latin | 2020 | 100", Etiquetas("A MANO.mp3"));
    });

    // ---------------------------------------------------------------- lo guardado y el disco

    // La biblioteca conserva las canciones de un disco sin enchufar. Se proponían sus cambios, ya marcados,
    // y al aplicarlos fallaban todos.
    [Fact]
    public Task Con_el_disco_sin_conectar_no_se_propone_nada() => UnSoloHilo.Ejecutar(async () =>
    {
        var (vm, motor) = await MontarAsync("a.mp3", "b.mp3");
        motor.Analysis.Set(Ruta("b.mp3"), motor.BuildOptions().Signature(), new ProcessResult { FilePath = Ruta("b.mp3"), Old = "b.mp3" });
        var sinEncontrar = new NotFoundViewModel(motor);
        Fila(vm, "a.mp3").Title = "A MANO";
        Directory.Move(Musica, Musica + "_fuera");

        vm.LoadCached();
        sinEncontrar.LoadFromCache();

        Assert.Equal(2, motor.Library.Tracks.Count);
        Assert.Empty(vm.Rows);
        Assert.Empty(sinEncontrar.Rows);

        Directory.Move(Musica + "_fuera", Musica);
        vm.LoadCached();
        sinEncontrar.LoadFromCache();
        Assert.Equal("A MANO", Assert.Single(vm.Rows).Title);
        Assert.Equal("b.mp3", Assert.Single(sinEncontrar.Rows).FileName);

        // Archivo por archivo, en cambio, no se mira: con toda la biblioteca pararía la ventana.
        File.Delete(Ruta("b.mp3"));
        sinEncontrar.LoadFromCache();
        Assert.Single(sinEncontrar.Rows);
    });
}
