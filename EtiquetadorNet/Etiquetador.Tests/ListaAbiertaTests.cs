using System.Reflection;
using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// La lista abierta en Tendencias, Playlists o Novedades mientras la biblioteca y los selectores cambian:
/// lo que se exporta, se copia y se apunta en Pendientes es lo de ahora, con el nombre de la lista que se ve.
/// </summary>
public class ListaAbiertaTests : IDisposable
{
    private readonly MontajeApi _m = new();
    private readonly string _musica = Mp3Fixture.NewTempDir();
    private readonly LibraryStore _biblioteca;
    private readonly AppEngine _motor;

    public ListaAbiertaTests()
    {
        _biblioteca = new LibraryStore(new AppConfig { Folders = { _musica } }, () => { }, new ScanCache(Path.Combine(_m.Dir, "scan.json")));
        _motor = MotorDePrueba.Crear(_m.Dir, new Logger(), _biblioteca);
        Poner("Api", _m.Api);
        Poner("Charts", new ChartsProvider(_m.Api));
        Poner("Playlists", new PlaylistProvider(_m.Api, _m.Http));
        Poner("Fichas", new AlmacenFichas(_m.Paths.FichasDjPath));
    }

    public void Dispose()
    {
        _m.Dispose();
        try { Directory.Delete(_musica, true); } catch { }
    }

    private void Poner(string propiedad, object valor)
        => typeof(AppEngine).GetField($"<{propiedad}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_motor, valor);

    private string Mp3(string nombre)
    {
        var ruta = Path.Combine(_musica, nombre);
        Mp3Fixture.WriteMinMp3(ruta);
        return ruta;
    }

    /// <summary>Una playlist de Deezer con esas canciones, «Artista - Título».</summary>
    private string Enlace(int id, string nombre, params string[] canciones)
    {
        _m.Red.Responde($"playlist/{id}/tracks", JsonSerializer.Serialize(new
        {
            data = canciones.Select(c => c.Split(" - ", 2)).Select(c => new { title = c[1], artist = new { name = c[0] }, duration = 200, link = "" }),
        }));
        _m.Red.Responde($"playlist/{id}", JsonSerializer.Serialize(new { title = nombre, nb_tracks = canciones.Length }));
        return $"https://www.deezer.com/playlist/{id}";
    }

    private async Task<PlaylistViewModel> Abierta(params string[] canciones)
    {
        await _biblioteca.ScanAsync();
        var vm = new PlaylistViewModel(_motor) { Enlace = Enlace(1001, "Mi lista", canciones) };
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.Equal(canciones.Length, vm.Rows.Count);
        return vm;
    }

    private void RenombrarComoElEditor(string antes, string ahora)
    {
        var (a, b) = (Path.Combine(_musica, antes), Path.Combine(_musica, ahora));
        File.Move(a, b);
        _biblioteca.Tracks.Single(t => t.FilePath == a).FilePath = b;
    }

    // El Editor renombra la canción en memoria sin avisar de que la biblioteca ha cambiado: el M3U8 llevaba
    // la ruta que ya no existía y decía «Lista guardada».
    [Fact]
    public Task Exportar_sigue_a_un_archivo_renombrado() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");
        RenombrarComoElEditor("Karol G - Provenza.mp3", "KAROL G - Provenza (Extended Mix).mp3");

        var lista = Path.Combine(_m.Dir, "lista.m3u8");
        Assert.Equal("", await vm.ExportarM3uAsync(lista));
        var escrito = File.ReadAllText(lista);
        Assert.Contains("KAROL G - Provenza (Extended Mix).mp3", escrito);
        Assert.DoesNotContain("Karol G - Provenza.mp3", escrito);
    });

    [Fact]
    public Task Copiar_a_carpeta_sigue_a_un_archivo_renombrado() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");
        RenombrarComoElEditor("Karol G - Provenza.mp3", "KAROL G - Provenza (Extended Mix).mp3");

        var usb = Path.Combine(_m.Dir, "usb");
        await vm.CopyToFolderAsync(usb);
        Assert.True(File.Exists(Path.Combine(usb, "01 - KAROL G - Provenza (Extended Mix).mp3")), vm.Status);
    });

    // La exportación a rekordbox también: la canción renombrada desaparecía de la lista sin decirlo. El
    // orden para mezclar no se rehace: lo que ya no está en la biblioteca se queda fuera, y se dice.
    [Fact]
    public Task Llevar_a_rekordbox_sigue_a_un_archivo_renombrado() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        Mp3("Bad Bunny - Monaco.mp3");
        var vm = await Abierta("Karol G - Provenza", "Bad Bunny - Monaco");
        RenombrarComoElEditor("Karol G - Provenza.mp3", "KAROL G - Provenza (Extended Mix).mp3");
        var orden = new[] { Path.Combine(_musica, "retirada.mp3") };
        var rekordbox = new RekordboxViewModel(_motor, () => RekordboxViewModel.DeListaAbierta(vm.NombreSugerido, vm.Rows, orden).ToList(), vm.PonerAlDiaAsync)
        {
            ExportarColecciones = false, ExportarSeguidas = false, ExportarPendientes = false,
        };

        var xml = Path.Combine(_m.Dir, "bt.xml");
        await rekordbox.ExportarAsync(xml);

        Assert.StartsWith("1 lista exportada con 2 canciones a «bt.xml»", rekordbox.Status);
        Assert.Contains(" 1 canción se ha quedado fuera porque su archivo se ha movido, renombrado o retirado de la biblioteca.", rekordbox.Status);
        Assert.Contains("Extended", File.ReadAllText(xml));
    });

    // Leer las listas seguidas puede tardar: lo que llega entretanto entra en la exportación, y no se cuenta
    // como que se ha quedado fuera.
    [Fact]
    public Task Llevar_a_rekordbox_incluye_lo_que_llega_mientras_se_prepara() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza", "Bad Bunny - Monaco");
        var rekordbox = new RekordboxViewModel(_motor, () => RekordboxViewModel.DeListaAbierta(vm.NombreSugerido, vm.Rows, Array.Empty<string>()).ToList(), async ct =>
        {
            Mp3("Bad Bunny - Monaco.mp3");
            await _biblioteca.ScanAsync();
            await vm.PonerAlDiaAsync(ct);
        })
        {
            ExportarColecciones = false, ExportarSeguidas = false, ExportarPendientes = false,
        };

        await rekordbox.ExportarAsync(Path.Combine(_m.Dir, "bt.xml"));

        Assert.StartsWith("1 lista exportada con 2 canciones a «bt.xml»", rekordbox.Status);
        Assert.DoesNotContain("fuera", rekordbox.Status);
    });

    // Mientras la lista se pone al día, la página está ocupada: ni empieza otra acción ni «Cancelar» se
    // pierde (al cerrar la ventana se cancela una sola vez, y la copia arrancaba después).
    [Fact]
    public Task Mientras_se_prepara_una_accion_no_empieza_otra() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza", "Bad Bunny - Monaco");
        Task? segunda = null;
        vm.PropertyChanged += (_, _) => { if (vm.IsBusy) segunda ??= vm.AnadirAPendientesAsync(vm.Rows.ToList(), todasLasQueFaltan: true); };

        Assert.Equal("", await vm.ExportarM3uAsync(Path.Combine(_m.Dir, "lista.m3u8")));

        Assert.NotNull(segunda);
        await segunda!;
        Assert.Equal(0, SeguimientoListas.De(_motor).Pendientes.Count);
    });

    [Fact]
    public Task Cancelar_mientras_se_prepara_la_copia_impide_que_empiece() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");
        var usb = Path.Combine(_m.Dir, "usb");
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsBusy) && vm.IsBusy) vm.CancelCommand.Execute(null); };

        await vm.CopyToFolderAsync(usb);

        Assert.Equal("Cancelado: no se ha hecho nada.", vm.Status);
        Assert.False(Directory.Exists(usb));
        Assert.False(vm.IsBusy);
    });

    // La búsqueda de Novedades no ocupa la página: se puede exportar a la vez, y «Cancelar» tiene que seguir
    // deteniéndola después.
    [Fact]
    public Task Exportar_mientras_se_buscan_novedades_no_impide_cancelar_la_busqueda() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        Mp3("Karol G - Bichota.mp3");
        await _biblioteca.ScanAsync();
        _m.Red.Cuelga("api.deezer.com");
        var vm = new NovedadesViewModel(_motor);
        var busqueda = vm.BuscarCommand.ExecuteAsync(null);
        await UnSoloHilo.HastaQue(() => _m.Red.Cuantas("api.deezer.com") > 0, "la búsqueda pregunta a Deezer");

        await vm.ExportarM3uAsync(Path.Combine(_m.Dir, "lista.m3u8"));
        Assert.True(vm.Buscando);
        vm.CancelCommand.Execute(null);

        await UnSoloHilo.HastaQue(() => busqueda.IsCompleted, "la búsqueda se detiene");
        Assert.StartsWith("Búsqueda cancelada.", vm.Status);
    });

    // El aviso de la biblioteca llegaba con la tabla todavía vacía, no hacía nada, y la lista se pintaba con
    // la biblioteca de antes.
    [Fact]
    public Task Un_cambio_de_la_biblioteca_mientras_se_cruza_se_aplica_a_la_lista_nueva() => UnSoloHilo.Ejecutar(async () =>
    {
        var ruta = Mp3("Karol G - Provenza.mp3");
        Mp3("Bad Bunny - Monaco.mp3");
        await _biblioteca.ScanAsync();
        var vm = new PlaylistViewModel(_motor) { Enlace = Enlace(1001, "Mi lista", "Karol G - Provenza") };
        vm.PropertyChanged += (_, _) => { if (vm.Status.StartsWith("Cruzando", StringComparison.Ordinal)) _biblioteca.RemoveTrack(ruta); };

        await vm.LoadCommand.ExecuteAsync(null);

        await UnSoloHilo.HastaQue(() => !vm.Rows.Single().Tengo, "la canción retirada deja de salir como disponible");
        Assert.EndsWith("0 de 1 en la biblioteca (0 %). Falta 1.", vm.Status);
    });

    // «Ordenar para mezclar» cruza con la biblioteca de ahora: con la ruta antigua la dejaba fuera del orden.
    [Fact]
    public Task Ordenar_para_mezclar_sigue_a_un_archivo_renombrado() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");
        var t = _biblioteca.Tracks.Single();
        t.FilePath = Path.Combine(_musica, "KAROL G - Provenza (Extended Mix).mp3");
        t.Bpm = 111;

        await vm.OrdenarParaMezclarCommand.ExecuteAsync(null);

        Assert.True(vm.PasosMezcla.Count == 1, vm.Status);
        Assert.Equal(t.FilePath, vm.PasosMezcla[0].FilePath);
    });

    // Lo que llega después de abrir la lista pasa a estar disponible sin volver a cargarla, en la misma
    // fila (conserva la selección y la columna Novedad) y con los filtros puestos.
    [Fact]
    public Task Al_cambiar_la_biblioteca_la_lista_abierta_se_pone_al_dia() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza", "Bad Bunny - Monaco");
        vm.SoloLasQueTengo = true;
        Assert.Single(vm.RowsView);
        var fila = vm.Rows[1];
        var avisos = new List<string?>();
        fila.PropertyChanged += (_, e) => avisos.Add(e.PropertyName);

        var llegada = Mp3("Bad Bunny - Monaco.mp3");
        await _biblioteca.ScanAsync();
        await UnSoloHilo.HastaQue(() => vm.RowsView.Count == 2, "la canción que ha llegado sale como disponible");

        Assert.Same(fila, vm.Rows[1]);
        Assert.Equal(llegada, fila.FilePath);
        Assert.Equal("2 de 2 en la biblioteca (100 %)", vm.Resumen);
        Assert.EndsWith("2 de 2 en la biblioteca (100 %). No falta ninguna.", vm.Status);   // decía «Falta 1.»
        Assert.Superset(new HashSet<string?> { "FileName", "Tengo", "Estado", "Version", "StateBrush" }, avisos.ToHashSet());
    });

    // Lo mismo antes de añadir a Pendientes: con la etiqueta corregida en el Editor, la canción ya está.
    [Fact]
    public Task No_se_anade_a_pendientes_lo_que_ya_esta() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("pista 01.mp3");
        var vm = await Abierta("Bad Bunny - Monaco");
        Assert.False(vm.Rows[0].Tengo);
        var t = _biblioteca.Tracks.Single();
        (t.Artist, t.Title) = ("Bad Bunny", "Monaco");

        await vm.AnadirAPendientesAsync(vm.Rows.ToList(), todasLasQueFaltan: true);

        Assert.Equal("Todas las canciones de esta lista están en la biblioteca.", vm.Status);
        Assert.Equal(0, SeguimientoListas.De(_motor).Pendientes.Count);
    });

    // Sin carpetas o sin escanear no hay con qué comparar: la lista no pasa entera a «No disponible».
    [Fact]
    public Task Sin_biblioteca_la_lista_se_queda_como_estaba() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");

        _biblioteca.ClearFolders();

        Assert.Equal("", await vm.ExportarM3uAsync(Path.Combine(_m.Dir, "lista.m3u8")));
        Assert.True(vm.Rows[0].Tengo);
    });

    [Fact]
    public Task El_orden_para_mezclar_aparta_lo_que_ha_salido_de_la_biblioteca() => UnSoloHilo.Ejecutar(async () =>
    {
        Mp3("Karol G - Provenza.mp3");
        var vm = await Abierta("Karol G - Provenza");
        var salida = new Track { FilePath = Path.Combine(_musica, "Bad Bunny - Monaco.mp3"), Artist = "Bad Bunny", Title = "Monaco" };
        vm.PasosMezcla.Add(new PasoListaFila(new PasoMezcla(1, _biblioteca.Tracks.Single(), null, EncajeTono.Igual, 0), 1));
        vm.PasosMezcla.Add(new PasoListaFila(new PasoMezcla(2, salida, null, EncajeTono.Igual, 0), 2));

        var lista = Path.Combine(_m.Dir, "orden.m3u8");
        Assert.Equal("", vm.ExportarOrdenM3u(lista));
        Assert.DoesNotContain("Monaco", File.ReadAllText(lista));
        Assert.StartsWith("Lista guardada con 1 canción en el orden para mezclar: orden.m3u8. 1 se ha quedado fuera", vm.Status);

        vm.PasosMezcla.RemoveAt(0);
        Assert.Equal("vacio", vm.ExportarOrdenM3u(Path.Combine(_m.Dir, "nada.m3u8")));
        Assert.False(File.Exists(Path.Combine(_m.Dir, "nada.m3u8")));
    });

    // Todas las listas abiertas y Pendientes piden el índice a la vez tras cada cambio: se construye uno.
    [Fact]
    public async Task El_indice_se_construye_una_vez_aunque_lo_pidan_varios_a_la_vez()
    {
        var compartido = IndiceBibliotecaCompartido.De(_biblioteca);
        var canciones = Enumerable.Range(0, 300).Select(i => new Track { FilePath = Rutas.Archivo($"Artista {i} - Tema {i}.mp3") }).ToList();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => compartido.ObtenerAsync(canciones)));
        Assert.Equal(1, compartido.Construcciones);
    }

    // --- El nombre es el de la lista que se ve, no el de lo que haya en los selectores ---

    private static readonly ChartCountry Spain = new("Spain", 0, "es"), France = new("France", 0, "fr");

    [Fact]
    public Task Tendencias_propone_el_nombre_del_pais_cargado() => UnSoloHilo.Ejecutar(async () =>
    {
        _m.Red.Responde("country/es_daily", CatalogosTendenciasTests.KworbReal());
        var vm = new TrendsViewModel(_motor) { Countries = { Spain, France }, SelectedCountry = Spain };
        await vm.LoadCommand.ExecuteAsync(null);
        Assert.NotEmpty(vm.Rows);

        vm.SelectedCountry = France;   // sin pulsar «Ver tendencias»

        Assert.StartsWith("Tendencias Spain ", vm.NombreSugerido);
    });

    [Fact]
    public Task Una_playlist_cancelada_al_cruzarla_no_da_su_nombre_a_la_que_se_ve() => UnSoloHilo.Ejecutar(async () =>
    {
        var vm = await Abierta("Karol G - Provenza");
        vm.Enlace = Enlace(2002, "Otra lista", "Bad Bunny - Monaco");
        vm.PropertyChanged += (_, _) => { if (vm.Status.StartsWith("Cruzando", StringComparison.Ordinal)) vm.CancelCommand.Execute(null); };

        await vm.LoadCommand.ExecuteAsync(null);

        Assert.Equal("Consulta cancelada.", vm.Status);
        Assert.Equal("Provenza", vm.Rows.Single().Title);
        Assert.StartsWith("Mi lista ", vm.NombreSugerido);
    });

    // «Selecciona antes un país.» tapaba el motivo, con el desplegable vacío.
    [Fact]
    public Task Sin_conexion_ver_tendencias_dice_que_no_hay_paises() => UnSoloHilo.Ejecutar(async () =>
    {
        _m.Red.SinConexion("kworb.net");
        var vm = new TrendsViewModel(_motor);

        await vm.LoadCommand.ExecuteAsync(null);

        Assert.Equal("No se recibió ningún país. ¿Hay conexión a internet?", vm.Status);
        Assert.False(vm.IsBusy);
    });
}
