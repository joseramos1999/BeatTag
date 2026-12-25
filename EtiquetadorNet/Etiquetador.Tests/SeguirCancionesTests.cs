using System.Reflection;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Qué se entera de que una canción se ha corregido, renombrado o movido. Cada página que escribe tiene
/// que dejar en su sitio lo decidido en Enriquecer (aplicada, descartada, casillas), la ficha y los avisos
/// de audio aceptados, y retirar las propuestas calculadas con lo de antes. Con las páginas, los archivos y
/// el deshacer de verdad.
/// </summary>
public class SeguirCancionesTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly string _musica;
    private readonly AppPaths _paths;

    public SeguirCancionesTests()
    {
        _musica = Directory.CreateDirectory(Path.Combine(_dir, "Musica")).FullName;
        _paths = new AppPaths(Path.Combine(_dir, "datos"));
        _paths.EnsureDirectories();
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // El catálogo simulado la encuentra y propone «… (Fast & Furious) (Sam Collins Remix)».
    private const string Nombre = "Teriyaki Boyz - Tokyo Drift (Sam Collins Remix).mp3";

    private string Cancion(string nombre = Nombre, string? carpeta = null)
    {
        var p = Path.Combine(Directory.CreateDirectory(carpeta ?? _musica).FullName, nombre);
        Mp3Fixture.WriteMinMp3(p);
        return p;
    }

    /// <summary>El motor de prueba con la biblioteca ya leída, las fichas, el deshacer y un catálogo simulado.</summary>
    private async Task<AppEngine> MotorAsync()
    {
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { _musica } }, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        await biblioteca.ScanAsync();
        var motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(), biblioteca);
        void Poner(string campo, object valor) => typeof(AppEngine).GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, valor);
        Poner("<Fichas>k__BackingField", new AlmacenFichas(_paths.FichasDjPath));
        Poner("<Apply>k__BackingField", new ApplyEngine());
        var seguirDeshecho = typeof(AppEngine).GetMethod("SeguirDeshecho", BindingFlags.Instance | BindingFlags.NonPublic, new[] { typeof(ArchivoDeshecho) })!;
        Poner("<Undo>k__BackingField", new UndoEngine(_paths) { AlDeshacer = a => seguirDeshecho.Invoke(motor, new object[] { a }) });
        Poner("<Processor>k__BackingField", new CatalogoFalso()
            .Responde(CatalogoFalso.BusquedaDeezer("Teriyaki", "Tokyo Drift"), CatalogoFalso.DeezerBusqueda(10, "Teriyaki Boyz", "Tokyo Drift (Fast & Furious)", 1))
            .Responde(CatalogoFalso.PistaDeezer(10), CatalogoFalso.DeezerPista(0, "2006-06-20", "Teriyaki Boyz"))
            .Responde(CatalogoFalso.AlbumDeezer(77), CatalogoFalso.DeezerAlbum("Rap/Hip Hop"))
            .Procesador(_paths.DataDir));
        var c = motor.Config;
        c.UseDeezer = true;
        c.UseItunes = c.UseSpotify = c.UseDiscogs = c.UseMusicBrainz = c.UseAcoustId = c.UseAi = c.CleanOnly = false;
        return motor;
    }

    private static PreviewRow Propuesta(string ruta)
    {
        var r = new ProcessResult { FilePath = ruta, Old = Path.GetFileName(ruta), New = "Artista Equivocado - Otra Cancion.mp3", Found = true };
        var fila = new PreviewRow { Result = r, Old = r.Old, Apply = true };
        fila.UpdateFrom(r);
        return fila;
    }

    private static async Task Editar(AppEngine motor, string ruta, Action<EditorViewModel> cambio)
    {
        var editor = new EditorViewModel(motor);
        editor.SelectByPath(ruta);
        cambio(editor);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Guardado", editor.Status);
    }

    private static Task Deshacer(EnrichViewModel enriquecer) => enriquecer.DeshacerUltimaAsync(_ => Task.FromResult(true));

    /// <summary>Renombra o mueve la canción desde esa página.</summary>
    private async Task Cambiar(string pagina, AppEngine motor, string ruta)
    {
        var fila = new NotFoundRow { FilePath = ruta, FileName = Path.GetFileName(ruta), Suggestion = "Teriyaki Boyz - Nuevo", AiArtist = "Teriyaki Boyz", AiTitle = "Nuevo" };
        var noEncontradas = new NotFoundViewModel(motor);
        switch (pagina)
        {
            case "Editor":
                await Editar(motor, ruta, e => e.FileName = "Teriyaki Boyz - Nuevo.mp3");
                break;
            case "Asistente":
                Assert.Single((await Task.Run(() => motor.RenombrarArchivos(new[] { (ruta, "Teriyaki Boyz - Nuevo") }, null, default))).Hechos);
                break;
            case "Incompletas":
                var incompletas = new IncompleteViewModel(motor);
                incompletas.SelectedRow = incompletas.Rows.Single(r => r.FilePath == ruta);
                await incompletas.ReanalyzeThisCommand.ExecuteAsync(null);
                Assert.StartsWith("Actualizada", incompletas.Status);
                break;
            case "No encontradas, sugerencia":
                noEncontradas.Rows.Add(fila);
                noEncontradas.SelectedRow = fila;
                await noEncontradas.AcceptSuggestionCommand.ExecuteAsync(null);
                Assert.StartsWith("Aplicada", noEncontradas.Status);
                break;
            case "No encontradas, reanalizar":
                await noEncontradas.ReanalyzeRowAsync(fila);
                Assert.StartsWith("¡Encontrada", noEncontradas.Status);
                break;
            case "Enriquecer":
                var enriquecer = new EnrichViewModel(motor) { CoverMode = "keep" };
                var propuesta = Propuesta(ruta);
                enriquecer.Rows.Add(propuesta);
                motor.Marks.Set(EnrichViewModel.ClaveMarca(ruta, propuesta.Huella), true);
                await enriquecer.AplicarMarcadasAsync(soloVisibles: false);
                Assert.StartsWith("Aplicada", enriquecer.Status);
                Assert.Null(motor.Marks.Get(EnrichViewModel.ClaveMarca(propuesta.Result.FilePath, propuesta.Huella)));   // ya aplicada
                Assert.Null(motor.Marks.Get(EnrichViewModel.ClaveMarca(Destino(pagina), propuesta.Huella)));
                break;
            case "Organizar por género":
                var plan = new PlanOrganizar { Movimientos = new[] { new MovimientoOrganizar(ruta, Path.Combine(_musica, "Pop", Path.GetFileName(ruta)), "Pop", "Pop") } };
                Assert.Equal(1, (await Task.Run(() => motor.OrganizarPorGenero(plan, null, default))).Movidas);
                break;
            case "Bandeja":
                var carpeta = Directory.CreateDirectory(Path.Combine(_musica, "Nuevas")).FullName;
                Assert.Equal(1, (await Task.Run(() => motor.PasarABiblioteca(new[] { ruta }, carpeta, null, default))).Movidas);
                break;
        }
    }

    [Theory]
    [InlineData("Editor")]
    [InlineData("Asistente")]
    [InlineData("Incompletas")]
    [InlineData("No encontradas, sugerencia")]
    [InlineData("No encontradas, reanalizar")]
    [InlineData("Enriquecer")]
    [InlineData("Organizar por género")]
    [InlineData("Bandeja")]
    public Task Lo_decidido_sigue_a_la_cancion_y_su_propuesta_se_retira(string pagina) => UnSoloHilo.Ejecutar(async () =>
    {
        var vieja = Cancion();
        var motor = await MotorAsync();
        motor.Applied.Add(vieja);
        motor.Ignored.Add(vieja);
        motor.AudioAceptadas.Add(vieja);
        motor.Marks.Set(EnrichViewModel.ClaveMarca(vieja, "h"), false);
        motor.Fichas.Poner(vieja, new FichaDj { Energia = 7 });
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(vieja));
        var noEncontradas = new NotFoundViewModel(motor);
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = vieja });

        await Cambiar(pagina, motor, vieja);

        Assert.False(File.Exists(vieja));
        var nueva = Assert.Single(Directory.GetFiles(_musica, "*.mp3", SearchOption.AllDirectories));
        Assert.Equal((true, false), (motor.Applied.Contains(nueva), motor.Applied.Contains(vieja)));
        Assert.Equal((true, false), (motor.Ignored.Contains(nueva), motor.Ignored.Contains(vieja)));
        Assert.Equal((true, false), (motor.AudioAceptadas.Contains(nueva), motor.AudioAceptadas.Contains(vieja)));
        Assert.False(motor.Marks.Get(EnrichViewModel.ClaveMarca(nueva, "h")));
        Assert.Null(motor.Marks.Get(EnrichViewModel.ClaveMarca(vieja, "h")));
        Assert.Equal(7, motor.Fichas.Obtener(nueva)?.Energia);
        // Guardado en disco, no solo en memoria.
        Assert.True(new IgnoreList(_paths.AppliedPath).Contains(nueva));
        Assert.True(new IgnoreList(_paths.IgnoredPath).Contains(nueva));
        Assert.False(new ApplyMarks(_paths.ApplyMarksPath).Get(EnrichViewModel.ClaveMarca(nueva, "h")));
        Assert.Equal(7, new AlmacenFichas(_paths.FichasDjPath).Obtener(nueva)?.Energia);

        Assert.Empty(enriquecer.Rows);
        Assert.StartsWith("Se retira 1 propuesta de la lista porque su archivo ha cambiado", enriquecer.Status);
        Assert.Empty(noEncontradas.Rows);

        // Al deshacer, todo vuelve con ella, y se retira lo propuesto entretanto.
        enriquecer.Rows.Add(Propuesta(nueva));
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = nueva });
        await Deshacer(enriquecer);

        Assert.True(File.Exists(vieja));
        Assert.Equal((false, true), (motor.Ignored.Contains(nueva), motor.Ignored.Contains(vieja)));
        Assert.False(motor.Marks.Get(EnrichViewModel.ClaveMarca(vieja, "h")));
        Assert.Null(motor.Marks.Get(EnrichViewModel.ClaveMarca(nueva, "h")));
        Assert.True(new IgnoreList(_paths.IgnoredPath).Contains(vieja));
        Assert.Empty(enriquecer.Rows);
        Assert.Contains("Se retira 1 propuesta", enriquecer.Status);
        Assert.Empty(noEncontradas.Rows);
    });

    [Fact]
    public Task Cambiar_solo_las_mayusculas_conserva_lo_decidido() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion("artista - tema.mp3");
        var motor = await MotorAsync();
        motor.Applied.Add(ruta);
        motor.AudioAceptadas.Add(ruta);
        motor.Marks.Set(EnrichViewModel.ClaveMarca(ruta, "h"), false);

        Assert.Single(motor.RenombrarArchivos(new[] { (ruta, "Artista - Tema") }, null, default).Hechos);

        var nueva = Path.Combine(_musica, "Artista - Tema.mp3");
        Assert.Contains(nueva, motor.Applied.Items);
        Assert.True(motor.AudioAceptadas.Contains(nueva));
        Assert.False(motor.Marks.Get(EnrichViewModel.ClaveMarca(nueva, "h")));
    });

    // «Artista - Tema.mp3», ya aplicada, se envía a la papelera, y días después llega otra con ese mismo
    // nombre: Enriquecer se la saltaba como «ya aplicada», también con «Reanalizar todo».
    [Theory]
    [InlineData("Bandeja")]
    [InlineData("Asistente")]
    [InlineData("No encontradas, sugerencia")]
    [InlineData("Enriquecer")]
    public Task La_que_llega_no_hereda_lo_decidido_sobre_la_que_hubo_con_ese_nombre(string pagina) => UnSoloHilo.Ejecutar(async () =>
    {
        var llega = Cancion();
        var destino = Destino(pagina);
        var motor = await MotorAsync();
        motor.Applied.Add(destino);
        motor.Ignored.Add(destino);
        motor.Marks.Set(destino, false);
        motor.Marks.Set(EnrichViewModel.ClaveMarca(destino, "h"), false);
        motor.Marks.Set(EnrichViewModel.ClaveMarca(llega, "suya"), false);

        await Cambiar(pagina, motor, llega);

        Assert.True(File.Exists(destino));
        Assert.Equal(pagina is "No encontradas, sugerencia" or "Enriquecer", motor.Applied.Contains(destino));   // estas sí la dan por aplicada
        Assert.False(motor.Ignored.Contains(destino));
        Assert.Null(motor.Marks.Get(destino));
        Assert.Null(motor.Marks.Get(EnrichViewModel.ClaveMarca(destino, "h")));
        Assert.False(motor.Marks.Get(EnrichViewModel.ClaveMarca(destino, "suya")));
    });

    /// <summary>La ruta en la que <see cref="Cambiar"/> deja la canción.</summary>
    private string Destino(string pagina) => pagina switch
    {
        "Bandeja" => Path.Combine(_musica, "Nuevas", Nombre),
        "Organizar por género" => Path.Combine(_musica, "Pop", Nombre),
        "Enriquecer" => Path.Combine(_musica, "Artista Equivocado - Otra Cancion.mp3"),
        "Incompletas" or "No encontradas, reanalizar" => Path.Combine(_musica, "Teriyaki Boyz - Tokyo Drift (Fast & Furious) (Sam Collins Remix).mp3"),
        _ => Path.Combine(_musica, "Teriyaki Boyz - Nuevo.mp3"),
    };

    [Theory]
    [InlineData("Bandeja")]
    [InlineData("Enriquecer")]
    public Task La_que_llega_no_hereda_el_aviso_de_audio_aceptado(string pagina) => UnSoloHilo.Ejecutar(async () =>
    {
        var llega = Cancion();
        var motor = await MotorAsync();
        motor.AudioAceptadas.Add(Destino(pagina));

        await Cambiar(pagina, motor, llega);

        Assert.True(File.Exists(Destino(pagina)));
        Assert.False(motor.AudioAceptadas.Contains(Destino(pagina)));
    });

    // La que había en esa ruta se borró fuera de BeatTag: su propuesta seguía en la lista, y «Aplicar
    // marcadas» le ponía a la que llega el nombre y las etiquetas de la otra.
    [Theory]
    [InlineData("Editor")]
    [InlineData("Asistente")]
    [InlineData("Incompletas")]
    [InlineData("No encontradas, sugerencia")]
    [InlineData("No encontradas, reanalizar")]
    [InlineData("Enriquecer")]
    [InlineData("Organizar por género")]
    [InlineData("Bandeja")]
    public Task La_que_llega_no_hereda_la_propuesta_de_la_que_hubo_en_esa_ruta(string pagina) => UnSoloHilo.Ejecutar(async () =>
    {
        var llega = Cancion();
        var motor = await MotorAsync();
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(Destino(pagina)));
        var noEncontradas = new NotFoundViewModel(motor);
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = Destino(pagina) });

        await Cambiar(pagina, motor, llega);

        Assert.True(File.Exists(Destino(pagina)));
        Assert.Empty(enriquecer.Rows);
        Assert.Empty(noEncontradas.Rows);
    });

    [Fact]
    public Task Enviar_a_la_papelera_retira_la_propuesta() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var motor = await MotorAsync();
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(ruta));
        var noEncontradas = new NotFoundViewModel(motor);
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = ruta });

        await new LibraryViewModel(motor.Library) { EnviarUno = _ => (true, "") }.EnviarAPapeleraAsync(new[] { ruta });

        Assert.Empty(enriquecer.Rows);
        Assert.Equal("Se retira 1 propuesta de la lista porque su archivo ha cambiado o ya no está: «Analizar» calcula las que falten.", enriquecer.Status);
        Assert.Empty(noEncontradas.Rows);
    });

    // «Artista - Tema.mp3», descartada, se envió a la papelera. Enriquecer le pone ese nombre a otra y se
    // deshace: el descarte volvía con ella, y «Analizar» se la saltaba sin que nadie la hubiera descartado.
    [Fact]
    public Task Deshacer_no_le_deja_a_la_cancion_lo_decidido_sobre_otra() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var motor = await MotorAsync();
        motor.Ignored.Add(Destino("Enriquecer"));
        motor.Marks.Set(Destino("Enriquecer"), false);
        motor.AudioAceptadas.Add(Destino("Enriquecer"));

        await Cambiar("Enriquecer", motor, ruta);
        await Deshacer(new EnrichViewModel(motor));

        Assert.True(File.Exists(ruta));
        Assert.False(motor.Ignored.Contains(ruta));
        Assert.Null(motor.Marks.Get(ruta));
        Assert.False(motor.AudioAceptadas.Contains(ruta));
        Assert.False(new IgnoreList(_paths.IgnoredPath).Contains(ruta));
    });

    // La canción es la misma y sigue sin encontrar: quitarla obligaba a consultarla otra vez.
    [Fact]
    public Task Deshacer_un_cambio_de_genero_no_la_quita_de_No_encontradas() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var motor = await MotorAsync();
        var noEncontradas = new NotFoundViewModel(motor);
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = ruta });
        Assert.Equal(1, motor.AplicarGeneros(new[] { (ruta, "Pop") }, null, default).Escritas);

        var enriquecer = new EnrichViewModel(motor);
        await Deshacer(enriquecer);

        Assert.StartsWith("Deshecho: 1 revertido", enriquecer.Status);
        Assert.Single(noEncontradas.Rows);
    });

    // Lo que escribe la propia página: la que no se ha podido renombrar «Sigue en la lista para reintentarlo».
    [Fact]
    public Task No_encontradas_no_retira_por_el_aviso_las_que_esta_escribiendo_ella() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var motor = await MotorAsync();
        var noEncontradas = new NotFoundViewModel(motor) { IsBusy = true };
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = ruta });

        motor.AvisarArchivosSustituidos(new[] { ruta });

        Assert.Single(noEncontradas.Rows);
    });

    // La tabla sigue a la fila actual de su vista. Al rehacer la lista de una vez, la vista pasaba sola a la
    // primera fila, y «Reanalizar» escribe en la elegida.
    [Fact]
    public Task Rehacer_la_lista_no_elige_otra_cancion() => UnSoloHilo.Ejecutar(async () =>
    {
        var a = Cancion("a.mp3");
        var b = Cancion("b.mp3");
        var motor = await MotorAsync();
        var incompletas = new IncompleteViewModel(motor);
        var noEncontradas = new NotFoundViewModel(motor);
        foreach (var ruta in new[] { a, b }) noEncontradas.Rows.Add(new NotFoundRow { FilePath = ruta });

        incompletas.RowsView.MoveCurrentTo(incompletas.Rows[1]);
        motor.Library.AvisarCambio();
        Assert.Null(incompletas.RowsView.CurrentItem);

        noEncontradas.RowsView.MoveCurrentTo(noEncontradas.Rows[0]);
        motor.AvisarArchivosSustituidos(new[] { b });
        Assert.Equal(a, (noEncontradas.RowsView.CurrentItem as NotFoundRow)?.FilePath);   // la elegida sigue: se queda
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = b });
        motor.AvisarArchivosSustituidos(new[] { a });
        Assert.Null(noEncontradas.RowsView.CurrentItem);
    });

    // La propuesta se calculó con las etiquetas de antes: con «Sobrescribir», aplicarla pisaba lo corregido,
    // y sin él le ponía al archivo el nombre equivocado.
    [Fact]
    public Task Corregir_las_etiquetas_en_el_Editor_retira_la_propuesta() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var otra = Cancion("Otra - Que no cambia.mp3");
        var motor = await MotorAsync();
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(ruta));
        enriquecer.Rows.Add(Propuesta(otra));
        var noEncontradas = new NotFoundViewModel(motor);
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = ruta });
        noEncontradas.Rows.Add(new NotFoundRow { FilePath = otra });

        await Editar(motor, ruta, e => { e.Artist = "Corregido"; e.Title = "Corregido"; });

        Assert.Equal(otra, Assert.Single(enriquecer.Rows).Result.FilePath);
        Assert.StartsWith("Se retira 1 propuesta de la lista", enriquecer.Status);
        Assert.Equal(otra, Assert.Single(noEncontradas.Rows).FilePath);
        Assert.Equal("Se retira 1 canción de la lista porque su archivo ha cambiado o ya no está.", noEncontradas.Status);
    });

    // «Limpiar publicidad de packs» deja escribir a mano el artista: la propuesta se buscó con el de antes.
    // Cambiar solo el álbum no la retira, porque la canción es la misma.
    [Theory]
    [InlineData(CampoPublicidad.Artista, 0)]
    [InlineData(CampoPublicidad.Album, 1)]
    public Task Corregir_el_artista_en_Limpiar_packs_retira_la_propuesta(CampoPublicidad campo, int quedan) => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        using (var f = TagLib.File.Create(ruta)) { f.Tag.Performers = new[] { "@djpack" }; f.Tag.Album = "@djpack"; f.Save(); }
        var motor = await MotorAsync();
        typeof(AppEngine).GetField("<Colecciones>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, new AlmacenColecciones(_paths.ColeccionesPath));
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(ruta));
        var asistente = new AsistenteViewModel(motor);
        asistente.Packs.Filas.Add(new PublicidadFila(new PropuestaPublicidad(ruta, campo, "@djpack", "Corregido", "", Marcada: true), alComentario: false));

        await asistente.Packs.AplicarAsync();

        Assert.StartsWith("Etiquetas limpiadas en 1 canción", asistente.Status);
        Assert.Equal(quedan, enriquecer.Rows.Count);
    });

    // Al salir del Editor tras guardar se rehace la página a la que se va, y contar la biblioteca entera
    // dejaba la ventana parada.
    [Fact]
    public Task Las_estadisticas_se_calculan_sin_parar_la_ventana() => UnSoloHilo.Ejecutar(async () =>
    {
        Cancion();
        var estadisticas = new StatsViewModel(await MotorAsync());

        estadisticas.Visible = true;
        Assert.Equal("Calculando las estadísticas…", estadisticas.Status);

        await UnSoloHilo.HastaQue(() => estadisticas.Status == "Estadísticas de 1 canciones.", "el recuento");
        Assert.StartsWith("1 canciones", estadisticas.Summary);
    });

    [Fact]
    public Task Guardar_en_el_Editor_sin_cambiar_nada_no_retira_la_propuesta() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Cancion();
        var motor = await MotorAsync();
        var enriquecer = new EnrichViewModel(motor);
        enriquecer.Rows.Add(Propuesta(ruta));
        var editor = new EditorViewModel(motor);
        editor.SelectByPath(ruta);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Single(enriquecer.Rows);
    });

    // Se rellenaba el género que faltaba, se guardaba, y la canción seguía en Incompletas con «Género» y con
    // la ruta de antes; «Editar esta canción» dejaba entonces abierta la que hubiera.
    [Fact]
    public Task Al_salir_del_Editor_las_demas_paginas_se_ponen_al_dia_una_vez() => UnSoloHilo.Ejecutar(async () =>
    {
        var renombrada = Cancion("a.mp3");
        var completada = Cancion("b.mp3");
        using (var f = TagLib.File.Create(completada)) { f.Tag.Title = "Tema"; f.Tag.Performers = new[] { "Artista" }; f.Tag.Year = 2020; f.Save(); }
        var motor = await MotorAsync();
        var incompletas = new IncompleteViewModel(motor);
        Assert.Equal(2, incompletas.Rows.Count);
        var editor = new EditorViewModel(motor) { Visible = true };
        var avisos = 0;
        motor.Library.Changed += () => avisos++;

        editor.SelectByPath(completada);
        editor.Genre = "Pop";
        await editor.SaveCommand.ExecuteAsync(null);
        editor.SelectByPath(renombrada);
        editor.FileName = "c.mp3";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal(0, avisos);   // con cada guardado se rehacían páginas que nadie está viendo

        // Al salir no se rehace la tabla del Editor: recargaría el formulario, con lo escrito sin guardar.
        ((System.Collections.Specialized.INotifyCollectionChanged)editor.TracksView).CollectionChanged += (_, _) => Assert.Fail("la tabla del Editor se ha rehecho");
        editor.Visible = false;
        editor.Visible = true;
        editor.Visible = false;

        Assert.Equal(1, avisos);
        var nueva = Path.Combine(_musica, "c.mp3");
        Assert.Equal(nueva, Assert.Single(incompletas.Rows).FilePath);
        Assert.Equal("1 incompletas de 2 en la biblioteca.", incompletas.Status);

        editor.SelectByPath(nueva);
        Assert.Equal(nueva, editor.SelectedTrack?.FilePath);
        editor.SelectByPath(renombrada);
        Assert.Null(editor.SelectedTrack);
        Assert.False(editor.CanEdit);
        Assert.Equal("", editor.FileName);   // con los datos de la anterior, parecerían los de la que se ha pedido
        Assert.Contains("«a.mp3» ya no está en la biblioteca", editor.Status);
    });

    // La tabla de Avalonia anula la selección de una fila que el filtro esconde: el formulario se quedaba
    // vacío con «Selecciona una canción de la lista.».
    [Fact]
    public Task Editar_una_cancion_que_la_busqueda_esconde_quita_la_busqueda() => UnSoloHilo.Ejecutar(async () =>
    {
        var a = Cancion("aaa.mp3");
        var b = Cancion("bbb.mp3");
        var editor = new EditorViewModel(await MotorAsync()) { Search = "aaa" };

        editor.SelectByPath(a);
        Assert.Equal("aaa", editor.Search);   // la deja ver: se queda

        editor.SelectByPath(b);
        Assert.Equal("", editor.Search);
        Assert.Null(editor.TracksView.Filter);
        Assert.Equal(b, editor.SelectedTrack?.FilePath);
    });

    // La comprobación de la biblioteca al arrancar va en segundo plano, con el Editor a mano: lo que leyó
    // antes de guardar devolvía a la lista el nombre y las etiquetas viejos.
    // Tras un renombrado el Editor espera a que se guarde lo que sigue al archivo, y el escaneo puede acabar ahí.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Guardar_con_un_escaneo_en_marcha_no_devuelve_lo_de_antes(bool acabaMientrasGuarda) => UnSoloHilo.Ejecutar(async () =>
    {
        var a = Cancion("a.mp3");
        var otra = Directory.CreateDirectory(Path.Combine(_dir, "Musica, otra")).FullName;
        TaskCompletionSource? leida = null;
        using var seguir = new ManualResetEventSlim();
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { _musica, otra } }, () => { }, new ScanCache(Path.Combine(_dir, "scan2.json")), carpeta =>
        {
            // La segunda carpeta se recorre con «a.mp3», de la primera, ya leída.
            if (carpeta == otra && leida is { } aviso) { aviso.TrySetResult(); seguir.Wait(TimeSpan.FromSeconds(30)); }
            return LibraryScanner.Recorrer(carpeta, recursive: true);
        });
        await biblioteca.ScanAsync();
        var motor = await MotorAsync();
        typeof(AppEngine).GetField("<Library>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, biblioteca);

        leida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var escaneo = biblioteca.ScanAsync();
        await leida.Task;
        if (acabaMientrasGuarda)
        {
            // Las aplicadas no se pueden guardar (una carpeta ocupa su nombre), y ese aviso marca el momento.
            Directory.CreateDirectory(_paths.AppliedPath);
            motor.Applied.Add(a);
            motor.Avisos.Cambiado += () => { seguir.Set(); escaneo.Wait(TimeSpan.FromSeconds(30)); };
        }
        await Editar(motor, a, e => { e.FileName = "b.mp3"; e.Title = "Corregido"; });
        seguir.Set();
        await escaneo;

        var t = Assert.Single(biblioteca.Tracks);
        Assert.Equal(("b.mp3", "Corregido"), (t.FileName, t.Title));
    });
}
