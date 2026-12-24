using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Data.Converters;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Etiquetador.App.Services;

namespace Etiquetador.App.ViewModels;

/// <summary>
/// Una entrada de la barra lateral: la pestaña, su nombre y si ahora mismo se puede entrar.
///
/// Lleva también CÓMO saber que está ocupada, y eso quita de encima un problema que existía: antes
/// la lista de nombres para el aviso de «proceso en curso» se escribía aparte y a mano, y su orden
/// tenía que coincidir con el de las pestañas del XAML. Ya se habían quedado tres fuera por ese
/// motivo. Ahora hay una sola lista y no puede desalinearse consigo misma.
/// </summary>
public sealed partial class PaginaNav : ObservableObject
{
    public int Indice { get; init; }
    public string Icono { get; init; } = "";
    public string Nombre { get; init; } = "";

    /// <summary>Está ejecutando algo largo. Null si esta página no tiene procesos propios (Ayuda).</summary>
    public Func<bool>? Ocupada { get; init; }

    /// <summary>Su ViewModel, para poder leerle el estado que se muestra abajo.</summary>
    public ViewModelBase? Vm { get; init; }

    /// <summary>
    /// Cómo se para lo que esté haciendo, si se puede. Lo usa el cierre de la ventana: cancelar deja
    /// que la página guarde lo que lleva hecho antes de que se cierre la aplicación.
    /// </summary>
    public Action? Cancelar { get; init; }

    [ObservableProperty] private bool _habilitada = true;
    [ObservableProperty] private bool _activa;
}

/// <summary>Un bloque de la barra lateral, con su título. Sin título si no lleva encabezado.</summary>
public sealed class GrupoNav
{
    public string Titulo { get; init; } = "";
    public bool TieneTitulo => Titulo.Length > 0;
    public IReadOnlyList<PaginaNav> Paginas { get; init; } = Array.Empty<PaginaNav>();
}

/// <summary>Shell de la app: agrupa las pestañas y comparte el motor (AppEngine).</summary>
public partial class MainViewModel : ViewModelBase
{
    // Índices de los TabItem de MainWindow.axaml.
    private const int LibraryTabIndex = 0;
    private const int EditorTabIndex = 2;
    private const int IdentifyTabIndex = 7;
    private const int TrendsTabIndex = 9;
    private const int SettingsTabIndex = 11;
    private const int HelpTabIndex = 12;
    private const int ColeccionesTabIndex = 15;
    private const int AsistenteTabIndex = 16;

    public AppEngine Engine { get; }

    public LibraryViewModel Library { get; }
    public EnrichViewModel Enrich { get; }
    public EditorViewModel Editor { get; }
    public DuplicatesViewModel Duplicates { get; }
    public QualityViewModel Quality { get; }
    public IncompleteViewModel Incomplete { get; }
    public NotFoundViewModel NotFound { get; }
    public IdentifyViewModel Identify { get; }
    public StatsViewModel Stats { get; }
    public TrendsViewModel Trends { get; }
    public PlaylistViewModel Playlists { get; }
    public LoudnessViewModel Loudness { get; }
    public SettingsViewModel Settings { get; }
    public BandejaViewModel Bandeja { get; }
    public FichasViewModel Fichas { get; }
    public ColeccionesViewModel Colecciones { get; }
    public AsistenteViewModel Asistente { get; }

    /// <summary>Pendientes y listas seguidas (equipo «listas», tanda 3).</summary>
    public PendientesViewModel Pendientes { get; }

    /// <summary>Novedades de los artistas de la biblioteca (equipo «novedades», tanda 4, P5).</summary>
    public NovedadesViewModel Novedades { get; }

    /// <summary>Organizar por género: cada canción a la carpeta de su género (B8).</summary>
    public OrganizarPorGeneroViewModel OrganizarGenero { get; }

    [ObservableProperty] private int _selectedTabIndex;

    /// <summary>
    /// Pestaña que está ejecutando una operación larga, o -1 si no hay ninguna. Mientras vale
    /// distinto de -1 el resto de la aplicación queda bloqueada: no se puede cambiar de pestaña
    /// ni actuar sobre las demás, porque tocar archivos que otro proceso está usando falla.
    /// </summary>
    [ObservableProperty] private int _busyTabIndex = -1;

    /// <summary>Hay una operación larga en curso.</summary>
    public bool Busy => BusyTabIndex >= 0;

    /// <summary>Qué se está haciendo, para explicar al usuario por qué no puede tocar nada.</summary>
    [ObservableProperty] private string _busyWhat = "";

    /// <summary>
    /// La biblioteca está lista: hay alguna carpeta MARCADA y ya se ha escaneado. Hasta entonces el
    /// resto de pestañas no tiene nada sobre lo que trabajar, así que se mantienen fuera de alcance
    /// para no mostrar tablas vacías que hacen pensar que la aplicación no funciona.
    ///
    /// Cuentan las marcadas, no las configuradas: desmarcarlas todas deja la biblioteca igual de
    /// vacía que no tener ninguna, y mirando solo si existían la aplicación se abría entera sobre
    /// una lista sin canciones en lugar de pedir que se marcara una.
    /// </summary>
    public bool LibraryReady => Engine.Library.Folders.Any(f => f.Enabled) && Engine.Library.IsScanned;

    /// <summary>Hay que explicar por qué está casi todo en gris (no basta con deshabilitarlo).</summary>
    public bool ShowSetupHint => !Busy && !LibraryReady;

    /// <summary>Siguiente paso concreto: falta añadir carpetas, falta marcar alguna, o falta escanear.</summary>
    public string SetupHint =>
        Engine.Library.Folders.Count == 0
            ? "Empieza por añadir tus carpetas de música en esta pestaña. El resto de la aplicación se activará en cuanto la biblioteca esté preparada."
        : !Engine.Library.Folders.Any(f => f.Enabled)
            ? "Todas las carpetas están desmarcadas, así que no hay música que analizar. Marca al menos una y pulsa «Escanear»."
            : "Pulsa «Escanear» para preparar la biblioteca. El resto de la aplicación se activará al terminar.";

    /// <summary>
    /// Pestañas disponibles, un bit por pestaña (bit N = pestaña N). Se calcula en un solo sitio
    /// para que las reglas de bloqueo no queden repartidas por el XAML.
    /// </summary>
    [ObservableProperty] private int _enabledTabs = -1;

    private bool _reverting;

    /// <summary>
    /// La barra lateral, por bloques. Trece destinos en una sola fila de pestañas no se leen: se
    /// agrupan por lo que uno viene a hacer -tener la música, etiquetarla, limpiarla, mirarla-, y
    /// Ajustes y Ayuda quedan aparte abajo porque no forman parte de ese recorrido.
    /// </summary>
    public IReadOnlyList<GrupoNav> Grupos { get; }

    /// <summary>Las mismas páginas en plano y ORDENADAS POR ÍNDICE, para consultarlas por número.</summary>
    public IReadOnlyList<PaginaNav> Paginas { get; }

    public MainViewModel() : this(new AppEngine()) { }

    public MainViewModel(AppEngine engine)
    {
        Engine = engine;
        Library = new LibraryViewModel(engine);
        Enrich = new EnrichViewModel(engine);
        Editor = new EditorViewModel(engine);
        Duplicates = new DuplicatesViewModel(engine);
        Quality = new QualityViewModel(engine);
        Incomplete = new IncompleteViewModel(engine);
        NotFound = new NotFoundViewModel(engine);
        Identify = new IdentifyViewModel(engine);
        Stats = new StatsViewModel(engine);
        Trends = new TrendsViewModel(engine);
        Playlists = new PlaylistViewModel(engine);
        Loudness = new LoudnessViewModel(engine);
        Settings = new SettingsViewModel(engine);
        Bandeja = new BandejaViewModel(engine);
        Fichas = new FichasViewModel(engine);
        Colecciones = new ColeccionesViewModel(engine);
        Asistente = new AsistenteViewModel(engine);
        // Nace con el shell y no al abrir su página: las pendientes se tachan al cambiar la biblioteca
        // aunque nadie la abra (equipo «listas», tanda 3).
        Pendientes = new PendientesViewModel(engine);
        // Página rekordbox (equipo «rekordbox», tanda 4): las listas abiertas en otras páginas se las da el shell.
        Rekordbox = new RekordboxViewModel(engine, ListasAbiertasParaRekordbox, PonerAlDiaListasAbiertasAsync);
        Novedades = new NovedadesViewModel(engine);   // equipo «novedades», tanda 4 (P5)
        // Nace con el shell: vigila la biblioteca para avisar de que una vista previa ya no vale (B8).
        OrganizarGenero = new OrganizarPorGeneroViewModel(engine);

        // El ÍNDICE de cada página es su hueco en el contenido de MainWindow.axaml; el ORDEN en que
        // aparecen aquí es el de la barra lateral, y no tiene por qué ser el mismo.
        Grupos = new GrupoNav[]
        {
            new()
            {
                Titulo = "TU MÚSICA",
                Paginas = new PaginaNav[]
                {
                    // Cancelar: el envío a la papelera se detiene entre un archivo y el siguiente al
                    // cerrar, en lugar de esperar 15 s y cortarse a medias (hallazgo rendimiento-3).
                    // En Biblioteca, también la importación de rekordbox; en la Bandeja, el paso a la
                    // biblioteca. Toda página que escriba en un lote de canciones necesita su Cancelar:
                    // sin él, cerrar corta el guardado de una y le daña el audio.
                    new() { Indice = 0,  Icono = "📚", Nombre = "Biblioteca", Vm = Library, Ocupada = () => Library.IsBusy,
                            Cancelar = Library.Cancelar },
                    new() { Indice = 13, Icono = "📥", Nombre = "Bandeja de entrada", Vm = Bandeja, Ocupada = () => Bandeja.IsBusy,
                            Cancelar = Bandeja.Cancelar },
                    new() { Indice = 2,  Icono = "✏",  Nombre = "Editor",     Vm = Editor, Ocupada = () => Editor.IsBusy },
                    // Sin «Ocupada»: solo lee el XML exportado y escribe otros XML y listas, nunca la música,
                    // así que no bloquea el resto de la aplicación (equipo «rekordbox», tanda 4).
                    new() { Indice = 19, Icono = "🎛", Nombre = "rekordbox", Vm = Rekordbox },
                    // Mueve archivos de toda la biblioteca, como la Bandeja: bloquea las demás páginas mientras
                    // dura, y al cerrar se cancela entre un archivo y el siguiente (Organizar por género, B8).
                    new() { Indice = 21, Icono = "📂", Nombre = "Organizar por género", Vm = OrganizarGenero,
                            Ocupada = () => OrganizarGenero.IsBusy, Cancelar = OrganizarGenero.Cancelar },
                },
            },
            new()
            {
                Titulo = "ETIQUETAR",
                Paginas = new PaginaNav[]
                {
                    new() { Indice = 1,  Icono = "✨", Nombre = "Enriquecer",      Vm = Enrich, Ocupada = () => Enrich.IsBusy,
                            Cancelar = () => Enrich.CancelCommand.Execute(null) },
                    new() { Indice = 6,  Icono = "❓", Nombre = "No encontradas",  Vm = NotFound, Ocupada = () => NotFound.IsBusy,
                            Cancelar = () => NotFound.CancelCommand.Execute(null) },
                    new() { Indice = 7,  Icono = "🎤", Nombre = "Comprobar audio", Vm = Identify, Ocupada = () => Identify.IsBusy,
                            Cancelar = () => Identify.CancelCommand.Execute(null) },
                    new() { Indice = 14, Icono = "🎚", Nombre = "Ficha DJ", Vm = Fichas, Ocupada = () => Fichas.IsBusy,
                            Cancelar = Fichas.Cancelar },
                },
            },
            new()
            {
                Titulo = "LIMPIAR",
                Paginas = new PaginaNav[]
                {
                    new() { Indice = 3,  Icono = "👥", Nombre = "Duplicados",  Vm = Duplicates, Ocupada = () => Duplicates.IsBusy,
                            Cancelar = Duplicates.CancelarTodo },   // huellas y papelera (rendimiento-1, equipo catalogo)
                    // Cancelar: el análisis de la calidad real se para entre un archivo y el siguiente al cerrar (P4, equipo audio_medido).
                    new() { Indice = 4,  Icono = "🎧", Nombre = "Calidad",     Vm = Quality, Ocupada = () => Quality.IsBusy,
                            Cancelar = Quality.CancelarEspectro },
                    new() { Indice = 5,  Icono = "⚠",  Nombre = "Incompletas", Vm = Incomplete, Ocupada = () => Incomplete.IsBusy },
                    new() { Indice = 10, Icono = "🔊", Nombre = "Volumen",     Vm = Loudness, Ocupada = () => Loudness.IsBusy,
                            Cancelar = () => Loudness.CancelCommand.Execute(null) },
                },
            },
            new()
            {
                Titulo = "EXPLORAR",
                Paginas = new PaginaNav[]
                {
                    new() { Indice = 15, Icono = "🗂", Nombre = "Colecciones", Vm = Colecciones, Ocupada = () => Colecciones.IsBusy },
                    new() { Indice = 8,  Icono = "📊", Nombre = "Estadísticas", Vm = Stats, Ocupada = () => Stats.IsBusy },
                    // La carga de países no cuenta: es una precarga de fondo, no un proceso del usuario.
                    new() { Indice = 9,  Icono = "🌍", Nombre = "Tendencias", Vm = Trends,
                            Ocupada = () => Trends.IsBusy && !Trends.LoadingCountries,
                            Cancelar = () => Trends.CancelCommand.Execute(null) },
                    new() { Indice = 17, Icono = "🎶", Nombre = "Playlists", Vm = Playlists, Ocupada = () => Playlists.IsBusy,
                            Cancelar = () => Playlists.CancelCommand.Execute(null) },
                    // «Actualizar todas» no cuenta: solo lee de la red y no toca la música (equipo «listas», tanda 3).
                    new() { Indice = 18, Icono = "📝", Nombre = "Pendientes", Vm = Pendientes, Ocupada = () => Pendientes.IsBusy },
                    // La búsqueda de novedades va en segundo plano y no cuenta: solo lee de la red. Sí cuentan copiar
                    // a una carpeta y ordenar para mezclar, como en Playlists (equipo «novedades», tanda 4, P5).
                    new() { Indice = 20, Icono = "🆕", Nombre = "Novedades", Vm = Novedades, Ocupada = () => Novedades.IsBusy,
                            Cancelar = () => Novedades.CancelCommand.Execute(null) },
                },
            },
            new()
            {
                // Bloque propio: la IA atraviesa los demás (fichas, colecciones, géneros) y no pertenece a uno solo.
                Titulo = "ASISTENTE",
                Paginas = new PaginaNav[]
                {
                    new() { Indice = 16, Icono = "🤖", Nombre = "Asistente IA", Vm = Asistente, Ocupada = () => Asistente.IsBusy,
                            Cancelar = () => Asistente.CancelarCommand.Execute(null) },
                },
            },
            new()
            {
                // Sin título: no son parte del recorrido de trabajo, van al pie.
                Paginas = new PaginaNav[]
                {
                    // En Ajustes cuenta también la IA: instalar Ollama o descargar un modelo tarda mucho.
                    new() { Indice = 11, Icono = "⚙", Nombre = "Ajustes", Vm = Settings,
                            Ocupada = () => Settings.IsBusy || Settings.AiBusy },
                    // Ayuda no ejecuta nada: no tiene forma de estar ocupada.
                    new() { Indice = 12, Icono = "ℹ", Nombre = "Ayuda" },
                },
            },
        };

        Paginas = Grupos.SelectMany(g => g.Paginas).OrderBy(p => p.Indice).ToList();

        // Bloqueo global: seguir el estado "ocupado" de todas las pestañas con operación larga.
        foreach (ViewModelBase vm in new ViewModelBase[]
                 { Library, Enrich, Editor, Duplicates, Quality, Incomplete, NotFound, Identify, Stats, Trends, Playlists, Loudness, Settings, Bandeja, Fichas, Colecciones, Asistente })
            vm.PropertyChanged += OnChildChanged;
        Pendientes.PropertyChanged += OnChildChanged;   // equipo «listas», tanda 3
        Novedades.PropertyChanged += OnChildChanged;    // equipo «novedades», tanda 4 (P5)
        OrganizarGenero.PropertyChanged += OnChildChanged;   // Organizar por género (B8)

        // La biblioteca avisa al escanearse y al cambiar las carpetas: es lo que abre el resto de
        // pestañas. Folders es una ObservableCollection, así que también hay que seguirla: quitar
        // todas las carpetas debe volver a bloquear.
        Engine.Library.Changed += RecomputeTabs;
        Engine.Library.Folders.CollectionChanged += (_, _) => RecomputeTabs();
        RecomputeTabs();

        // La página de arranque no pasa por OnSelectedTabIndexChanged (el valor no ha CAMBIADO),
        // así que su estado y su marca de activa se ponen aquí a mano.
        foreach (var p in Paginas) p.Activa = p.Indice == SelectedTabIndex;
        SeguirEstadoDeLaPagina();

        // "Editar esta canción" desde otras pestañas: la selecciona en el Editor y salta a esa pestaña.
        engine.EditRequested += path =>
        {
            Editor.SelectByPath(path);
            SelectedTabIndex = EditorTabIndex;
        };

        // Una colección creada en el Asistente se abre en Colecciones, que es donde se ajusta y se exporta.
        Asistente.ColeccionCreada += c =>
        {
            Colecciones.AnadirColeccion(c);
            SelectedTabIndex = ColeccionesTabIndex;
        };

        // Al terminar un análisis en Enriquecer, las no identificadas pasan a su pestaña.
        Enrich.AnalysisCompleted += () => NotFound.LoadFromCache();

        // Lo que No encontradas o Incompletas encuentran pero no debe aplicarse solo se revisa en
        // Enriquecer, con las demás propuestas.
        NotFound.MostrarParaRevisar = Enrich.MostrarParaRevisar;
        Incomplete.MostrarParaRevisar = Enrich.MostrarParaRevisar;

        // Avisos persistentes (archivos que no se pudieron leer, guardados que fallan, carpetas no
        // disponibles). Pueden llegar desde cualquier hilo: se pasan al de la interfaz.
        Engine.Avisos.Cambiado += () => Dispatcher.UIThread.Post(RefrescarAvisos);
        RefrescarAvisos();

        // Escanear sin bloquear se enseña igual: con una banda que dice que se está comprobando.
        Engine.Library.EscaneoCambiado += () => OnPropertyChanged(nameof(ComprobandoBiblioteca));

        // La reparación de rekordbox está en su página; Ajustes lleva hasta ella (equipo «rekordbox», tanda 4).
        Settings.AbrirRekordboxPedido += () => SelectedTabIndex = RekordboxTabIndex;
        // Y también el resumen de Organizar por género, para reparar las rutas de lo movido (B8).
        OrganizarGenero.AbrirRekordboxPedido += () => SelectedTabIndex = RekordboxTabIndex;

        _ = InitAsync();
    }

    /// <summary>
    /// Lo que se hace nada más abrir. Si algo falla aquí, se registra y se dice en Biblioteca: antes
    /// la excepción se quedaba en esta tarea, que nadie esperaba, y ni se cargaba lo analizado ni
    /// quedaba rastro en el registro (hallazgo M13).
    /// </summary>
    private async Task InitAsync()
    {
        try
        {
            // Primero, que la ventana se pinte: publicar la biblioteca hace recalcular todas las
            // pestañas, y eso no debe retrasar que aparezca.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            if (Engine.Library.Folders.Count > 0)
            {
                // La biblioteca de la última vez se publica ya, desde la caché de escaneo, y se
                // comprueba en segundo plano sin bloquear nada (hallazgo M12). MEDIDO en los
                // registros: el escaneo de arranque dejaba todas las pestañas en gris 1-8 s (7.774 ms
                // con el disco de giro en frío). Si la caché no la tiene entera, se escanea como
                // siempre.
                if (await Engine.Library.CargarDesdeCacheAsync()) _ = ComprobarBibliotecaAsync();
                else await Library.ScanAsync();
            }
            Enrich.LoadCached();      // rellena la previsualización con lo que ya haya analizado
            NotFound.LoadFromCache(); // y las que no se identificaron, a su pestaña
        }
        catch (Exception e)
        {
            Engine.Logger.Error("Error al preparar la biblioteca al arrancar", e);
            CrashLog.Write("Arranque (biblioteca)", e);
            Library.Status = $"No se ha podido preparar la biblioteca al arrancar: {e.Message}. Pulsa «Escanear» para intentarlo de nuevo.";
        }
        _ = Trends.EnsureCountriesAsync();   // la lista de paises, lista para cuando abras Tendencias
        _ = ArrancarIaLocalAsync();          // que Ollama este listo cuando haga falta
        _ = Task.Run(() => Engine.AvisarVersionNuevaAsync());
    }

    /// <summary>
    /// Comprueba en segundo plano que la biblioteca publicada desde la caché sigue al día. Si algo ha
    /// cambiado en las carpetas desde la última vez, se aplica solo eso y se recargan las propuestas
    /// guardadas, que se habían cargado sobre la lista anterior.
    /// </summary>
    private async Task ComprobarBibliotecaAsync()
    {
        var cambio = false;
        void Marcar() => cambio = true;
        Engine.Library.Changed += Marcar;
        try { await Engine.Library.VerificarAsync(); }
        catch (Exception e)
        {
            Engine.Logger.Error("Error al comprobar la biblioteca en segundo plano", e);
            Library.Status = $"No se ha podido comprobar si hay cambios en las carpetas: {e.Message}. Pulsa «Escanear» para intentarlo de nuevo.";
            return;
        }
        finally { Engine.Library.Changed -= Marcar; }

        if (!cambio) return;
        Enrich.LoadCached();
        NotFound.LoadFromCache();
    }

    /// <summary>
    /// Se está comprobando la biblioteca sin bloquear la aplicación: al arrancar, o cuando otra
    /// pestaña pide reescanear. Si hay un proceso en curso ya lo dice su propio aviso.
    /// </summary>
    public bool ComprobandoBiblioteca => Engine.Library.IsScanning && !Busy;

    // --- Avisos persistentes (hallazgos I6, T9, T10 y M7) ---

    /// <summary>Los avisos pendientes, uno por línea.</summary>
    [ObservableProperty] private string _avisos = "";

    [ObservableProperty] private bool _hayAvisos;

    /// <summary>Uno de los avisos es el de versión nueva: la banda enseña el botón de la descarga.</summary>
    [ObservableProperty] private bool _hayVersionNueva;

    private void RefrescarAvisos()
    {
        var textos = Engine.Avisos.Textos;
        Avisos = string.Join("\n", textos);
        HayAvisos = textos.Count > 0;
        HayVersionNueva = Engine.Avisos.Tiene(AppEngine.AvisoVersion);
    }

    /// <summary>Abre en el navegador la página de la última versión. BeatTag no la descarga.</summary>
    [RelayCommand]
    private Task AbrirDescargaAsync() => Shell.OpenUrlAsync(Etiquetador.Core.VersionNueva.PaginaDescarga);

    /// <summary>El usuario los ha leído. Si el problema sigue, el aviso vuelve cuando se repita.</summary>
    [RelayCommand]
    private void DescartarAvisos() => Engine.Avisos.QuitarTodos();

    // --- Cerrar (hallazgos M9 y T3) ---

    /// <summary>Se está cerrando y se espera a que el proceso en curso guarde lo que lleva hecho.</summary>
    [ObservableProperty] private bool _cerrando;

    /// <summary>Lo más que se espera a que un proceso cancelado termine de guardar antes de cerrar igualmente.</summary>
    public static readonly TimeSpan EsperaAlCerrar = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Cierre con un proceso en marcha, ya confirmado: lo cancela, espera a que termine (cada página
    /// guarda lo suyo al cancelar) y después guarda todo lo demás. Si no termina a tiempo, se guarda
    /// igualmente lo que se pueda.
    /// </summary>
    public async Task CancelarParaCerrarAsync()
    {
        Cerrando = true;
        CancelarLoQueEstaEnMarcha();
        if (!await EsperarAQueTermineAsync(() => Busy, EsperaAlCerrar, TimeSpan.FromMilliseconds(100)))
            Engine.Logger.Err($"El proceso no terminó en {EsperaAlCerrar.TotalSeconds:0} s; se cierra guardando lo que haya.");
        GuardarAlCerrar();
    }

    /// <summary>Lo que se espera con el sistema apagándose: da para terminar la canción en curso.</summary>
    public static readonly TimeSpan EsperaAlApagar = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Cierre porque el sistema se apaga: no hay tiempo para preguntar, pero lo que esté en marcha
    /// también se cancela para no cortar el guardado de una canción. La espera BLOQUEA a propósito: al
    /// volver de aquí la ventana se cierra. Por eso escribir en un archivo y anotarlo para deshacer van
    /// siempre juntos en otro hilo: lo que quede detrás de un await ya no llega a ejecutarse.
    /// </summary>
    public void CancelarPorApagado(TimeSpan espera)
    {
        CancelarLoQueEstaEnMarcha();
        Thread.Sleep(espera);
        GuardarAlCerrar();
    }

    private void CancelarLoQueEstaEnMarcha()
    {
        var pagina = Paginas.FirstOrDefault(p => p.Indice == BusyTabIndex);
        Engine.Logger.Head($"Cerrando con un proceso en marcha en «{pagina?.Nombre ?? BusyWhat}»: se cancela y se guarda lo hecho.");
        try { pagina?.Cancelar?.Invoke(); }
        catch (Exception e) { Engine.Logger.Error("No se pudo cancelar el proceso al cerrar", e); }
    }

    /// <summary>
    /// Espera a que <paramref name="ocupado"/> deje de ser cierto, como mucho <paramref name="maximo"/>.
    /// Devuelve si terminó a tiempo. Un proceso que no atiende la cancelación (escribir un archivo a
    /// medias) no puede dejar la ventana sin cerrarse para siempre.
    /// </summary>
    internal static async Task<bool> EsperarAQueTermineAsync(Func<bool> ocupado, TimeSpan maximo, TimeSpan paso)
    {
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        while (ocupado())
        {
            if (reloj.Elapsed >= maximo) return false;
            await Task.Delay(paso);
        }
        return true;
    }

    /// <summary>Guarda todo lo que vive en memoria. Lo llama la ventana al cerrarse.</summary>
    public IReadOnlyList<string> GuardarAlCerrar() => Engine.GuardarTodo("al cerrar");

    /// <summary>
    /// Deja Ollama en marcha desde el principio si está instalado y la IA local está activada.
    /// Arrancarlo tarda unos segundos y cargar el modelo la primera vez bastante más, así que
    /// hacerlo ahora evita esa espera justo cuando el análisis lo necesita.
    ///
    /// Solo si la IA está activada: levantar un servicio que consume memoria a quien la tiene
    /// desactivada sería tomarse una libertad que no toca.
    /// </summary>
    private async Task ArrancarIaLocalAsync()
    {
        try
        {
            if (!Engine.Config.UseAi) return;
            if (await Engine.Ai.IsRunningAsync()) return;
            if (!OllamaInstaller.EstaInstalado()) return;

            Engine.Logger.Detail("IA local: Ollama está instalado pero parado; arrancándolo…");
            if (!OllamaInstaller.Lanzar(m => Engine.Logger.Detail("  " + m))) return;

            if (await Engine.Ai.WaitUntilRunningAsync(TimeSpan.FromSeconds(30)))
            {
                Engine.Ai.Reset();
                Engine.Logger.Detail("IA local: Ollama preparado.");
            }
            else Engine.Logger.Detail("IA local: Ollama no respondió a tiempo; se intentará al usarla.");
        }
        catch { /* que la IA no arranque nunca debe impedir abrir la aplicación */ }
    }

    private void OnChildChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (CambiaLaOcupacion(e.PropertyName)) RecomputeBusy();
    }

    /// <summary>
    /// Las propiedades de una página que pueden cambiar si está ocupada (<see cref="PaginaNav.Ocupada"/>).
    /// El envío a la papelera de Duplicados no necesita una propia: pone IsBusy mientras dura y lo
    /// suelta solo cuando no le queda ninguna tarea (DuplicatesViewModel.SoltarOcupada).
    /// </summary>
    internal static bool CambiaLaOcupacion(string? propiedad)
        => propiedad is "IsBusy" or "AiBusy" or "LoadingCountries";

    private void RecomputeBusy()
    {
        foreach (var p in Paginas)
        {
            if (p.Ocupada?.Invoke() != true) continue;
            BusyWhat = p.Nombre;
            BusyTabIndex = p.Indice;
            return;
        }
        BusyWhat = "";
        BusyTabIndex = -1;
    }

    /// <summary>Nombre de la página abierta, para la barra de estado y el título de la ventana.</summary>
    public string PaginaActual => Paginas.FirstOrDefault(p => p.Indice == SelectedTabIndex)?.Nombre ?? "";

    /// <summary>Salta a una página desde la barra lateral.</summary>
    [RelayCommand]
    private void IrA(PaginaNav? pagina)
    {
        if (pagina != null) SelectedTabIndex = pagina.Indice;
    }

    // --- Barra de estado del pie ---
    //
    // Cada pestaña contaba lo que hacía donde le venía bien: a media altura en unas, bajo los
    // botones en otras. Buscar dónde te está hablando la aplicación no debería ser parte del
    // trabajo, así que el estado de la página abierta sale siempre en el mismo sitio: abajo.

    /// <summary>Lo que dice la página abierta.</summary>
    [ObservableProperty] private string _estadoPagina = "";

    /// <summary>Avance de la página abierta, de 0 a 100.</summary>
    [ObservableProperty] private double _progresoPagina;

    /// <summary>Hay algo que enseñar en la barra de avance (solo si trabaja y sabe por dónde va).</summary>
    [ObservableProperty] private bool _hayBarraProgreso;

    private INotifyPropertyChanged? _paginaSeguida;

    private ViewModelBase? VmActual => Paginas.FirstOrDefault(p => p.Indice == SelectedTabIndex)?.Vm;

    /// <summary>
    /// Escucha a la página abierta y deja de escuchar a la anterior. Sin lo segundo, cambiar de
    /// pestaña iría acumulando suscripciones y el pie acabaría mostrando el estado de la que no es.
    /// </summary>
    private void SeguirEstadoDeLaPagina()
    {
        if (_paginaSeguida != null) _paginaSeguida.PropertyChanged -= OnEstadoPaginaCambiado;
        _paginaSeguida = VmActual;
        if (_paginaSeguida != null) _paginaSeguida.PropertyChanged += OnEstadoPaginaCambiado;
        RefrescarEstadoPagina();
    }

    private void OnEstadoPaginaCambiado(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Status" or "Progress" or "IsBusy" or nameof(IProgresoPagina.ConAvance)) RefrescarEstadoPagina();
    }

    private void RefrescarEstadoPagina()
    {
        var vm = VmActual;
        EstadoPagina = vm is IEstadoPagina estado ? estado.Status : "";
        HayBarraProgreso = HayBarra(vm);
        ProgresoPagina = vm is IProgresoPagina p ? p.Progress : 0;
    }

    /// <summary>
    /// La barra solo aparece si la página está trabajando Y lo que hace sabe decir por dónde va. Una
    /// barra parada en cero mientras algo ocurre es peor que no tener barra.
    /// </summary>
    internal static bool HayBarra(object? vm)
        => vm is IEstadoPagina { IsBusy: true } && vm is IProgresoPagina { ConAvance: true };

    partial void OnBusyTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(ComprobandoBiblioteca));
        RecomputeTabs();
        // «Editar etiquetas de esta canción» de los menús sale desactivada mientras haya un proceso.
        Acciones.AccionesCancion.OcupacionCambiada();
    }

    /// <summary>Decide qué pestañas quedan disponibles. Único sitio donde vive esa regla.</summary>
    private void RecomputeTabs()
    {
        OnPropertyChanged(nameof(LibraryReady));
        OnPropertyChanged(nameof(ShowSetupHint));
        OnPropertyChanged(nameof(SetupHint));

        if (BusyTabIndex >= 0)
            // Proceso en curso: solo la que lo ejecuta, para ver el avance y poder cancelar.
            EnabledTabs = 1 << BusyTabIndex;
        else if (!LibraryReady)
            // Sin biblioteca: solo lo necesario para prepararla y entender cómo empezar.
            EnabledTabs = (1 << LibraryTabIndex) | (1 << SettingsTabIndex) | (1 << HelpTabIndex);
        else
            EnabledTabs = ~0;

        // La barra lateral lee de aquí: la decisión sigue viviendo en un solo sitio.
        foreach (var p in Paginas) p.Habilitada = (EnabledTabs & (1 << p.Indice)) != 0;
        // «Reparar colección de rekordbox» de Ajustes salta a esa página: sale desactivado, y dice por
        // qué, cuando el salto no llegaría a abrirla.
        if (Settings is { } ajustes)
            ajustes.PonerDisponibilidadRekordbox((EnabledTabs & (1 << RekordboxTabIndex)) != 0, BusyTabIndex >= 0);

        // Si la pestaña abierta acaba de quedarse fuera, devolver a una que sí esté disponible.
        if ((EnabledTabs & (1 << SelectedTabIndex)) == 0)
        {
            _reverting = true;
            SelectedTabIndex = BusyTabIndex >= 0 ? BusyTabIndex : LibraryTabIndex;
            _reverting = false;
        }
    }

    // No se puede saltar a una pestaña que está fuera de alcance (por proceso en curso o por no
    // haber biblioteca todavía). Los TabItem ya salen deshabilitados; esto cubre además los saltos
    // hechos desde código, como "Editar esta canción".
    partial void OnSelectedTabIndexChanged(int value)
    {
        // La barra lateral marca la activa por aquí, venga el cambio de un clic o de código
        // ("Editar esta canción" salta al Editor desde otra pestaña).
        foreach (var p in Paginas) p.Activa = p.Indice == value;
        OnPropertyChanged(nameof(PaginaActual));
        SeguirEstadoDeLaPagina();

        if (_reverting || (EnabledTabs & (1 << value)) != 0)
        {
            // Al entrar en Tendencias se cargan los países (una sola vez). Se hace aquí y no en la
            // vista porque el enganche al árbol visual no llegaba a dispararse con las pestañas.
            if (!_reverting && value == TrendsTabIndex) _ = Trends.EnsureCountriesAsync();

            // Al entrar en Comprobar audio se muestra lo que ya se comprobó en su día. No consulta
            // nada ni gasta nada: solo lee lo guardado. Se hace aquí y no en el constructor para no
            // recorrer la biblioteca entera al arrancar por una pestaña que quizá no se abra.
            if (!_reverting && value == IdentifyTabIndex && !Identify.IsBusy) _ = Identify.RecomponerAsync();

            // Al entrar en el Asistente se mira si la IA responde y con qué modelo: pudo arrancarse o
            // pararse desde la última vez, y las colecciones pudieron cambiar.
            if (!_reverting && value == AsistenteTabIndex && !Asistente.IsBusy) _ = Asistente.ComprobarIaAsync();
            return;
        }
        _reverting = true;
        SelectedTabIndex = BusyTabIndex >= 0 ? BusyTabIndex : LibraryTabIndex;
        _reverting = false;
    }

    /// <summary>
    /// Comprueba el bit de esta pestaña en <see cref="EnabledTabs"/>. El parámetro es su índice.
    /// Toda la decisión vive en RecomputeTabs; esto solo la consulta.
    /// </summary>
    public static readonly IValueConverter TabEnabled = new PestanaHabilitada();

    private sealed class PestanaHabilitada : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var mascara = value as int? ?? 0;
            // Ante un parámetro ausente o ilegible, bloquear: nunca dejar accesible por error una
            // pestaña que podría tocar archivos en uso.
            if (!int.TryParse(parameter as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var propia)
                || propia is < 0 or > 31) return false;
            return (mascara & (1 << propia)) != 0;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

    // =================================================================================================
    // Página rekordbox (equipo «rekordbox», tanda 4): cruce con la colección exportada y exportación de
    // las listas de BeatTag a un XML de rekordbox.
    // =================================================================================================

    private const int RekordboxTabIndex = 19;

    public RekordboxViewModel Rekordbox { get; }

    /// <summary>
    /// Lo que hay abierto en otras páginas y se puede llevar a rekordbox: la lista de Tendencias y la de
    /// Playlists (con su orden para mezclar, si se ordenaron) y el orden para mezclar del Asistente.
    /// Se lee en el hilo de la interfaz, que es el único que toca esas filas.
    /// </summary>
    private IReadOnlyList<Etiquetador.Core.ListaParaRekordbox> ListasAbiertasParaRekordbox()
    {
        var res = new List<Etiquetador.Core.ListaParaRekordbox>();
        res.AddRange(RekordboxViewModel.DeListaAbierta(Trends.NombreSugerido, Trends.Rows.ToList(),
                                                        Trends.PasosMezcla.Select(p => p.FilePath).ToList()));
        res.AddRange(RekordboxViewModel.DeListaAbierta(Playlists.NombreSugerido, Playlists.Rows.ToList(),
                                                        Playlists.PasosMezcla.Select(p => p.FilePath).ToList()));
        // Novedades es una lista frente a la biblioteca como Tendencias y Playlists (tanda 4, P5): sus
        // estrenos que ya están en la biblioteca y su orden para mezclar van igual. Se nombra «Novedades».
        res.AddRange(RekordboxViewModel.DeListaAbierta(Novedades.NombreSugerido, Novedades.Rows.ToList(),
                                                        Novedades.PasosMezcla.Select(p => p.FilePath).ToList()));
        if (Asistente.Mezcla.Pasos.Count > 0)
            res.Add(new Etiquetador.Core.ListaParaRekordbox(RekordboxViewModel.CarpetaOrdenes,
                                                            Asistente.Mezcla.Coleccion?.Nombre is { Length: > 0 } c ? c : "Asistente",
                                                            Asistente.Mezcla.Pasos.Select(p => p.FilePath).ToList()));
        return res;
    }

    /// <summary>
    /// Antes de exportarlas, esas listas buscan sus archivos en la biblioteca de ahora: las canciones
    /// renombradas desde que se cargaron se quedaban fuera sin decirlo.
    /// </summary>
    private Task PonerAlDiaListasAbiertasAsync(CancellationToken ct)
        => Task.WhenAll(Trends.PonerAlDiaAsync(ct), Playlists.PonerAlDiaAsync(ct), Novedades.PonerAlDiaAsync(ct));
}
