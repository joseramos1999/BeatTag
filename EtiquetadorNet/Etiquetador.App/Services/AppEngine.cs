using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using Etiquetador.Core.Dj;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.App.Services;

/// <summary>
/// Cablea toda la capa Core una sola vez y la comparte entre pestañas: rutas, config, API/caché,
/// proveedores, procesador, escritura y deshacer. Es el "backend" de la app.
/// </summary>
public sealed class AppEngine
{
    public AppPaths Paths { get; }
    public AppConfig Config { get; private set; }
    public Logger Logger { get; } = new();
    public ApiClient Api { get; }
    public HttpClient Http { get; } = new();

    public DeezerProvider Deezer { get; }
    public ItunesProvider Itunes { get; }
    public SpotifyProvider Spotify { get; }
    public MusicBrainzProvider MusicBrainz { get; }
    public DiscogsProvider Discogs { get; }
    public AcoustIdProvider AcoustId { get; }
    public OllamaClient Ai { get; }
    public Fingerprint Fingerprint { get; }
    public CoverFetcher Covers { get; }
    public ArtistExceptions ArtistExc { get; }

    public FileProcessor Processor { get; }
    public ApplyEngine Apply { get; }
    public UndoEngine Undo { get; }
    public ConnectionTester Tester { get; }

    /// <summary>Biblioteca compartida por todas las pestañas (carpetas + tracks escaneados).</summary>
    public LibraryStore Library { get; }

    /// <summary>Caché persistente del resultado del análisis (por archivo + firma de opciones).</summary>
    public AnalysisCache Analysis { get; }
    public IgnoreList Ignored { get; }

    /// <summary>Casillas "Aplicar" que el usuario ha tocado: sobreviven a cerrar la aplicacion.</summary>
    public ApplyMarks Marks { get; }

    /// <summary>Canciones ya aplicadas: se omiten en "Analizar" (pero no en "Reanalizar todo").</summary>
    public IgnoreList Applied { get; }
    public CandidateFinder Candidates { get; }

    /// <summary>Medida de sonoridad (EBU R128) con cache propia. Solo mide, no toca archivos.</summary>
    public LoudnessScanner Loudness { get; }
    public FingerprintScanner Fingerprints { get; }

    /// <summary>Identificación por audio al estilo de Shazam. De pago: solo se usa si el usuario lo activa.</summary>
    public AuddProvider Audd { get; }
    public IdentificationScanner Identificacion { get; }

    /// <summary>
    /// Avisos de «Comprobar audio» que el usuario ha revisado y descartado por ser falsos. Lista
    /// PROPIA, aparte de las descartadas de Enriquecer: dar por bueno un aviso de esta pestaña no
    /// puede tener el efecto lateral de sacar la canción del análisis de las demás.
    /// </summary>
    public IgnoreList AudioAceptadas { get; }
    public ChartsProvider Charts { get; }
    /// <summary>Playlists y álbumes de Spotify y Deezer a partir de su enlace (pestaña Playlists).</summary>
    public PlaylistProvider Playlists { get; }
    public LinkResolver Links { get; }

    /// <summary>Fichas de DJ: energía, momento, ambiente… Se guardan en local, no en el archivo.</summary>
    public AlmacenFichas Fichas { get; }

    /// <summary>Colecciones inteligentes guardadas.</summary>
    public AlmacenColecciones Colecciones { get; }

    /// <summary>Estado de cada canción de la bandeja de entrada.</summary>
    public AlmacenBandeja Bandeja { get; }

    /// <summary>
    /// Avisos que la ventana enseña de forma persistente: archivos que no se pudieron leer al
    /// arrancar, guardados que fallan, carpetas no disponibles. Antes solo iban al registro.
    /// </summary>
    public AvisosApp Avisos { get; } = new();

    /// <summary>Clave del aviso de versión nueva.</summary>
    public const string AvisoVersion = "version";

    /// <summary>
    /// Al abrir: si se ha publicado una versión posterior a esta, lo dice en la banda de avisos, con la
    /// dirección de descarga. Si no hay red o GitHub no contesta, no dice nada.
    /// </summary>
    public async Task AvisarVersionNuevaAsync(HttpClient? http = null)
    {
        if (!Config.AvisarVersionNueva) return;
        // Con un cliente propio: el límite de una consulta al día depende de su caché, que el usuario
        // puede tener desactivada para los catálogos, y que GitHub falle no es un fallo de un análisis.
        using var api = new ApiClient(Paths, http) { PodaAutomatica = false, Log = Logger };
        var version = await VersionNueva.BuscarAsync(api).ConfigureAwait(false);
        if (version.Length > 0 && Config.AvisarVersionNueva)
            Avisos.Poner(AvisoVersion, $"Hay una versión nueva de BeatTag, la {version} (esta es la {AppInfo.Version}). Se descarga en {VersionNueva.PaginaDescarga}");
    }

    /// <summary>
    /// Alguna ficha ha cambiado. Las fichas se editan desde dos páginas (Ficha DJ y Bandeja) y se
    /// leen desde una tercera (Colecciones): sin este aviso, una colección seguiría enseñando lo de
    /// antes de guardar.
    /// </summary>
    public event Action? FichasCambiadas;
    public void AvisarFichasCambiadas() => FichasCambiadas?.Invoke();

    /// <summary>Reproductor de vista previa (uno a la vez), compartido entre pestañas.</summary>
    public AudioPreview Preview { get; }

    /// <summary>Petición de "editar esta canción" desde otras pestañas (lo atiende el shell).</summary>
    public event Action<string>? EditRequested;
    public void RequestEdit(string filePath) => EditRequested?.Invoke(filePath);

    /// <summary>
    /// Instancia en uso. La app tiene un único motor compartido; esto permite que detalles de la
    /// interfaz (como recordar el ancho de las columnas) lleguen a la config sin cablearla por
    /// todos los ViewModels. No usar para lógica de negocio: ahí se pasa el motor por constructor.
    /// </summary>
    public static AppEngine? Current { get; private set; }

    /// <summary>
    /// En qué va el arranque. Lo escucha la pantalla de carga para decir qué se está haciendo, en
    /// vez de dejar el escritorio vacío mientras se leen las cachés.
    /// </summary>
    public static Action<string>? Progreso;

    private readonly System.Diagnostics.Stopwatch _arranque = System.Diagnostics.Stopwatch.StartNew();
    private long _faseDesde;
    private string _faseActual = "";

    /// <summary>Cierra la fase anterior en el log (con su duración) y anuncia la siguiente.</summary>
    private void Fase(string texto)
    {
        var ahora = _arranque.ElapsedMilliseconds;
        if (_faseActual.Length > 0) Logger.Detail($"Arranque · {_faseActual}: {ahora - _faseDesde} ms");
        _faseActual = texto;
        _faseDesde = ahora;
        Progreso?.Invoke(texto);
    }

    public AppEngine()
    {
        Current = this;
        Paths = new AppPaths();
        Paths.EnsureDirectories();

        // Log de la sesión a archivo (además del panel en Ajustes).
        Logger.LogFile = Path.Combine(Paths.LogsDir, $"beattag_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        Logger.SessionHeader(AppInfo.Name, AppInfo.Version, Paths.DataDir);
        Logger.Head($"BeatTag {AppInfo.Version} iniciado.");
        var pruned = Logger.PruneOldLogs(Paths.LogsDir);
        if (pruned > 0) Logger.Detail($"Limpieza de logs: {pruned} antiguos borrados (>30 días).");

        // --- Copia de seguridad (equipo «volumen_copias», tanda 4, T15) ---
        // Una restauración preparada en Ajustes se completa AQUÍ, antes de leer ningún archivo de
        // datos; después, la copia automática del estado con que se cerró, en un hilo de fondo.
        CopiasAlArrancar.CompletarRestauracion(Paths, Logger, Avisos);
        CopiasAlArrancar.IniciarCopiaAutomatica(Paths, Logger);

        Fase("Leyendo los ajustes…");
        Config = AppConfig.Load(Paths, out var cfgErr);
        if (cfgErr.Length > 0)
        {
            Logger.Err(cfgErr);
            Avisos.Poner("carga:config", cfgErr);
            // Load aparta el archivo ilegible ANTES de que exista uno nuevo. Si la aplicación se
            // cerrase a la fuerza antes del primer guardado (el Stop-Process de Compilar-BeatTag.ps1
            // -CerrarApp, un corte de luz), el siguiente arranque no encontraría config.net.json y
            // empezaría con los valores de fábrica, con las carpetas solo en el «.ilegible». Por eso
            // lo rescatado se guarda ya.
            if (!Config.GuardadoBloqueado && !File.Exists(Paths.ConfigPath))
            {
                if (Config.Save(Paths, out var errRescate)) Logger.Detail("Configuración: lo rescatado queda guardado como config.net.json.");
                else Logger.Err("Configuración: no se pudo guardar lo rescatado: " + errRescate);
            }
        }
        Preview = new AudioPreview(Logger);
        Api = new ApiClient(Paths) { CacheOn = Config.Cache, Log = Logger };
        Logger.Detail($"Config: caché={Config.Cache} · fuentes: deezer={Config.UseDeezer} itunes={Config.UseItunes} "
                    + $"spotify={Config.UseSpotify} discogs={Config.UseDiscogs} mb={Config.UseMusicBrainz} "
                    + $"acoustid={Config.UseAcoustId} ia={Config.UseAi}");
        var modeloIa = Config.AiModel.Length > 0 ? Config.AiModel : "(automático)";
        Logger.Detail($"Claves presentes: spotify={Config.SpotifyId.Length > 0 && Config.SpotifySecret.Length > 0} "
                    + $"discogs={Config.DiscogsToken.Length > 0} acoustid={Config.AcoustIdKey.Length > 0} ia-local={modeloIa}");

        Fase("Preparando las fuentes de datos…");
        Deezer = new DeezerProvider(Api) { Log = Logger };
        Candidates = new CandidateFinder(Api);
        Charts = new ChartsProvider(Api);
        Playlists = new PlaylistProvider(Api, Http);
        Loudness = new LoudnessScanner(Paths.LoudnessCachePath, Logger, Paths.VolumenAplicadoPath);
        Itunes = new ItunesProvider(Api);
        Spotify = new SpotifyProvider(Api, Logger);
        Links = new LinkResolver(Api, Spotify);
        MusicBrainz = new MusicBrainzProvider(Api);
        Discogs = new DiscogsProvider(Api);
        AcoustId = new AcoustIdProvider(Api);
        Ai = new OllamaClient(Api, Logger);
        if (Config.AiHost.Length > 0) Ai.Host = Config.AiHost;
        Fase("Cargando las huellas de audio…");
        Fingerprint = new Fingerprint(Paths, Logger);
        // Detrás de Fingerprint a propósito: necesita su ruta de fpcalc, y antes estaría a null.
        Fingerprints = new FingerprintScanner(Paths.FingerprintCachePath, Fingerprint.FpcalcPath, Logger);
        Audd = new AuddProvider(Http, Logger);
        // Los dos motores encadenados: AcoustID (gratis) primero, AudD solo para lo que quede.
        Identificacion = new IdentificationScanner(
            Paths.IdentificacionCachePath, Fingerprint, AcoustId, Audd, Http, Logger);
        Covers = new CoverFetcher(Api);
        Fase("Cargando los nombres de artista…");
        // Los alias se cargan ANTES que las excepciones: estas los incorporan para escribir el nombre canónico.
        ArtistAliases.Current = ArtistAliases.Load(Paths.ArtistAliasesPath);
        ArtistExc = ArtistExceptions.Load(Paths.ArtistExceptionsPath);   // + grafías personalizadas del usuario

        Processor = new FileProcessor(Deezer, Itunes, Spotify, MusicBrainz, Discogs, AcoustId, Ai, Fingerprint, Http, ArtistExc, Logger);
        Apply = new ApplyEngine(Covers);
        // Al deshacer, las cachés de audio siguen al archivo igual que al escribir (hallazgo datos-3).
        Undo = new UndoEngine(Paths, Logger) { AlDeshacer = SeguirDeshecho };
        Tester = new ConnectionTester(Api, Spotify, Ai);
        Fase("Cargando la caché de la biblioteca…");
        Library = new LibraryStore(Config, SaveConfig, new ScanCache(Paths.ScanCachePath)) { Log = Logger };
        Fase("Cargando lo ya analizado…");
        Analysis = new AnalysisCache(Paths.AnalysisCachePath);
        PonerLetraDelCatalogo();   // C14 (equipo catalogo_bandeja): la columna «Explícito» con el dato de Deezer
        Ignored = new IgnoreList(Paths.IgnoredPath);
        Applied = new IgnoreList(Paths.AppliedPath);
        Marks = new ApplyMarks(Paths.ApplyMarksPath);
        AudioAceptadas = new IgnoreList(Paths.AudioAceptadasPath);

        Fase("Cargando fichas y colecciones…");
        Fichas = new AlmacenFichas(Paths.FichasDjPath);
        Colecciones = new AlmacenColecciones(Paths.ColeccionesPath);
        Bandeja = new AlmacenBandeja(Paths.BandejaPath);
        // Lo que no se pudo leer al arrancar se dice en la ventana, no solo en el registro: con
        // fichas-dj.json bloqueado por otra ventana de BeatTag el almacén queda en solo lectura, y
        // el usuario seguiría poniendo fichas que no se van a guardar sin nada que lo dijera.
        foreach (var (clave, aviso) in new[]
                 {
                     ("fichas", Fichas.AvisoCarga), ("colecciones", Colecciones.AvisoCarga), ("bandeja", Bandeja.AvisoCarga),
                     ("analisis", Analysis.AvisoCarga), ("descartadas", Ignored.AvisoCarga), ("aplicadas", Applied.AvisoCarga),
                     ("marcas", Marks.AvisoCarga), ("audio-aceptadas", AudioAceptadas.AvisoCarga), ("escaneo", Library.AvisoCache),
                     ("alias", ArtistAliases.Current.AvisoCarga), ("grafias", ArtistExc.AvisoCarga),
                     ("identificacion", Identificacion.AvisoCarga),
                 })
        {
            if (aviso.Length == 0) continue;
            Logger.Err(aviso);
            Avisos.Poner("carga:" + clave, aviso);
        }
        Logger.Detail($"Fichas de DJ: {Fichas.Count} · colecciones: {Colecciones.Todas.Count}");

        Library.AlEscanear = TrasEscanear;

        // Cada vez que la biblioteca se reescanea -típicamente tras aplicar o deshacer renombrados-,
        // las fichas se recolocan con sus archivos. Se suscribe AQUÍ, antes de que existan las
        // páginas, para que cuando estas recalculen las fichas ya estén en su sitio.
        Library.Changed += ConciliarSustituciones;   // I14 (equipo catalogo): ANTES de recolocar las huérfanas
        Library.Changed += ReubicarFichas;

        // Una carpeta marcada que no se ha podido leer (el disco externo sin enchufar) se dice en la
        // ventana, y el aviso se quita solo cuando vuelve a estar (hallazgo M7).
        Library.Changed += () => Avisos.Poner("carpetas", Library.AvisoNoDisponibles());

        // La firma de la caché pasó a distinguir QUÉ credenciales se usan, no solo si las hay. Lo
        // ya analizado con las mismas claves sigue siendo válido, así que se le pone la firma nueva
        // en vez de tirarlo: de otro modo, el primer arranque tras actualizar reanalizaría la
        // biblioteca entera sin que nada hubiera cambiado de verdad.
        var opts = BuildOptions();
        var migradas = Analysis.MigrarFirma(opts.SignatureLegacy(), opts.Signature());
        if (migradas > 0)
        {
            Registrar("la caché de análisis", Analysis.Save());
            Logger.Detail($"Caché de análisis: {migradas} entradas conservadas al cambiar el formato de la firma.");
        }

        IniciarGuardadoPeriodico();
        RecuperarSustitucionesCortadas();   // I14 (equipo catalogo): una descarga que se quedó oculta al cerrarse a mitad

        Fase("");   // cierra la última fase en el log
        Logger.Detail($"Arranque · motor listo en {_arranque.ElapsedMilliseconds} ms");
        Listo = true;
    }

    /// <summary>
    /// El motor terminó de montarse. Si el arranque falló a medias, <see cref="Current"/> ya apunta a
    /// este motor incompleto, y al cerrar no hay que intentar guardar nada con él.
    /// </summary>
    public bool Listo { get; private set; }

    // --- Guardar lo que vive en memoria (hallazgos M9, T3 y T10) ---
    //
    // Visto en los registros: un «Reanalizar todo» del 22-09 llevaba 66 minutos (18:23 → 19:29)
    // cuando se canceló. Cancelado, guardó; cerrado con la X, no habría guardado nada: los análisis,
    // las huellas, las medidas de sonoridad y las respuestas de «Comprobar audio» (algunas de pago)
    // solo estaban en memoria. Al cerrar solo se guardaban las casillas «Aplicar».

    /// <summary>
    /// Guarda todo lo que vive en memoria y tiene cambios: análisis, casillas «Aplicar», aplicadas,
    /// descartadas, avisos aceptados de «Comprobar audio», sonoridad, huellas e identificación, y las
    /// fichas de DJ (se guardan con cada cambio, pero ese guardado puede haber fallado). Cada
    /// uno solo escribe si hay algo nuevo, así que llamarlo de más no cuesta. Los fallos se anotan en
    /// el registro y en los avisos de la ventana, y se devuelven.
    ///
    /// Hay que llamarlo desde el hilo que modifica esas cachés (el de la interfaz) o con todo parado:
    /// las casillas y las listas pequeñas no admiten que se guarden mientras otro hilo las cambia.
    /// </summary>
    public IReadOnlyList<string> GuardarTodo(string cuando)
    {
        var fallos = new List<string>();
        if (!Listo) return fallos;
        void Uno(string que, Func<string> guardar)
        {
            string error;
            try { error = guardar(); }
            catch (Exception e) { error = e.Message; }
            if (error.Length > 0) fallos.Add($"{que}: {error}");
            else Avisos.Quitar("guardar:" + que);   // el que dejara Registrar al fallar antes
        }

        Uno("el análisis", Analysis.Save);
        Uno("las casillas «Aplicar»", Marks.Save);
        Uno("las canciones aplicadas", Applied.Save);
        Uno("las canciones descartadas", Ignored.Save);
        Uno("los avisos aceptados de Comprobar audio", AudioAceptadas.Save);
        // Detrás del guardado de las canciones movidas por fuera (TrasEscanear), que va en otro hilo.
        Uno("las fichas de DJ", () =>
        {
            GuardadoDeMovidas.Wait(TimeSpan.FromSeconds(10));
            return Fichas.SinGuardar ? Fichas.Guardar() : "";
        });
        Uno("las identificaciones por audio", Identificacion.Save);
        // Estas registran por su cuenta lo que les pase al guardar.
        Uno("la sonoridad", () => { Loudness.Save(); return ""; });
        Uno("las huellas", () => { EsperarColaDeHuellas(); Fingerprints.Save(); return ""; });
        Uno("la calidad real", () => { EspectroCargado?.Save(); return ""; });   // P4 (equipo audio_medido)
        // La última: si algo de lo anterior ha fallado, lo de las canciones movidas por fuera queda por guardar,
        // salvo que repetirlo sea peor.
        Uno("la caché de escaneo", () => (fallos.Count == 0 && !_movidasSinLeer) || _sinRepetir > Library.GuardadosHasta
                                         ? Library.MovidasGuardadas(Library.AvisosConMovidas) : Library.GuardarCache());

        foreach (var f in fallos) Logger.Err($"No se pudo guardar ({cuando}) {f}");
        if (fallos.Count > 0) Avisos.Poner("guardar", "No se ha podido guardar " + string.Join(" · ", fallos));
        else Avisos.Quitar("guardar");
        return fallos;
    }

    /// <summary>
    /// Anota en el registro y en los avisos un guardado que ha fallado (antes el error se perdía:
    /// ninguna llamada miraba lo que devolvía Save). Si ahora ha ido bien, quita el aviso que hubiera
    /// de una vez anterior. Devuelve el error. También para las páginas con almacén propio: su estado lo
    /// cambia el siguiente mensaje, y el fallo dejaba de verse al momento.
    /// </summary>
    internal string Registrar(string que, string error)
    {
        if (error.Length == 0) { Avisos.Quitar("guardar:" + que); return error; }
        Logger.Err($"No se pudo guardar {que}: {error}");
        Avisos.Poner("guardar:" + que, $"No se ha podido guardar {que}: {error}");
        return error;
    }

    /// <summary>Cada cuántas canciones guarda un bucle largo lo que lleva hecho.</summary>
    public const int CancionesEntrePuntos = 200;

    /// <summary>Y como mucho cada cuánto tiempo, aunque vaya despacio (una canción puede tardar un minuto en red).</summary>
    public static readonly TimeSpan TiempoEntrePuntos = TimeSpan.FromMinutes(5);

    private int _desdeElUltimoPunto;
    private readonly System.Diagnostics.Stopwatch _relojPunto = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>¿Toca guardar? Cada <see cref="CancionesEntrePuntos"/> canciones o cada <see cref="TiempoEntrePuntos"/>.</summary>
    internal static bool TocaPuntoDeControl(int cancionesDesdeElUltimo, TimeSpan desdeElUltimo)
        => cancionesDesdeElUltimo >= CancionesEntrePuntos || desdeElUltimo >= TiempoEntrePuntos;

    /// <summary>
    /// Punto de control para los bucles largos que van canción a canción (Enriquecer, No
    /// encontradas): se llama tras cada canción y guarda lo hecho cada ~200 canciones o cada 5
    /// minutos. Así un cierre a la fuerza, un corte de luz o un reinicio de Windows Update pierden
    /// como mucho eso, y no la tirada entera. Devuelve si ha guardado.
    ///
    /// Hay que llamarlo desde el bucle, entre canción y canción. El análisis, que es lo que más pesa,
    /// se escribe fuera del hilo de la interfaz mientras el bucle espera.
    /// </summary>
    public async Task<bool> PuntoDeControlAsync()
    {
        _desdeElUltimoPunto++;
        if (!TocaPuntoDeControl(_desdeElUltimoPunto, _relojPunto.Elapsed)) return false;
        _desdeElUltimoPunto = 0;
        _relojPunto.Restart();

        // Lo que pesa (el análisis son varios MB; las huellas, más de cien), fuera del hilo de la
        // interfaz; lo pequeño, que se toca desde la interfaz, aquí.
        var errorAnalisis = await Task.Run(() =>
        {
            var e = Analysis.Save();
            EsperarColaDeHuellas();
            Fingerprints.Save();
            Identificacion.Save();
            Loudness.Save();
            EspectroCargado?.Save();   // sigue al archivo como la sonoridad (SeguirArchivo)
            return e;
        }).ConfigureAwait(true);
        Registrar("la caché de análisis", errorAnalisis);
        Registrar("las casillas «Aplicar»", Marks.Save());
        Registrar("las canciones aplicadas", Applied.Save());
        Registrar("las canciones descartadas", Ignored.Save());
        Logger.Detail("Punto de control: lo hecho hasta ahora queda guardado.");
        return true;
    }

    // Hay que guardar la referencia: un Timer al que no apunta nadie lo recoge el recolector y deja de sonar.
    private Timer? _guardadoPeriodico;
    private int _vueltasGuardado;

    /// <summary>
    /// Las huellas, la identificación y la sonoridad se calculan en bucles en paralelo que no pasan
    /// por la interfaz. Sus cachés admiten que se guarden mientras se calculan, así que un reloj las
    /// guarda cada 30 s (la identificación, con respuestas que pueden haberse pagado, y la
    /// sonoridad, que pesan poco) y cada 5 min las huellas (153 MB en una biblioteca real). Si no
    /// hay nada nuevo, guardar no escribe nada.
    /// </summary>
    private void IniciarGuardadoPeriodico()
    {
        _guardadoPeriodico = new Timer(_ =>
        {
            try
            {
                Identificacion.Save();
                Loudness.Save();
                EspectroCargado?.Save();   // P4 (equipo audio_medido)
                if (++_vueltasGuardado % 10 == 0) Fingerprints.Save();
            }
            catch (Exception e) { Logger.Error("Guardado periódico de las cachés de audio", e); }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Guarda las cachés de audio y los avisos aceptados tras una operación por lotes (fuera del hilo de la interfaz).</summary>
    private void GuardarCachesDeAudio()
    {
        EsperarColaDeHuellas();
        Fingerprints.Save();
        Identificacion.Save();
        Loudness.Save();
        // La calidad real también sigue al archivo (SeguirArchivo): se guarda con la sonoridad, y no
        // solo con el reloj de 30 s, para que un cierre forzado tras un lote no la deje atrás.
        EspectroCargado?.Save();
        Registrar("los avisos aceptados de Comprobar audio", AudioAceptadas.Save());
    }

    // --- Las cachés de audio siguen al archivo (hallazgos A2 y X4) ---

    /// <summary>
    /// La aplicación acaba de escribir SOLO etiquetas en <paramref name="origen"/> y quizá lo ha
    /// renombrado a <paramref name="destino"/>: el audio es el mismo. Las huellas, las respuestas de
    /// «Comprobar audio» (algunas pagadas en AudD), las medidas de sonoridad y los avisos ya
    /// descartados lo siguen, en vez de caducar por la fecha o perderse con la ruta. Visto en los
    /// datos reales: de 15.241 huellas guardadas solo valían 8.205, y unificar el género de 3.000
    /// canciones volvía a mandar a AudD las que AcoustID no reconocía.
    ///
    /// <paramref name="antes"/> es el sello tomado justo antes de escribir: solo se pone al día lo
    /// que valía entonces.
    /// </summary>
    public void SeguirArchivo(string origen, string destino, SelloArchivo antes)
    {
        SeguirExclusionDeVolumen(new[] { (origen, destino) });
        SeguirSustituciones(new[] { (origen, destino) });
        SeguirAudio(origen, destino, antes);
    }

    /// <summary><see cref="SeguirArchivo"/> sin la exclusión de Volumen ni las sustituciones, que con muchos archivos van de una vez.</summary>
    private void SeguirAudio(string origen, string destino, SelloArchivo antes, bool porFuera = false)
    {
        var mueve = !string.Equals(origen, destino, StringComparison.Ordinal);
        try
        {
            if (mueve)
            {
                if (!porFuera) Library.SeguirArchivo(origen, destino);   // a esas ya las ha seguido el escaneo; otra vez se llevaría la entrada de la que ocupa su sitio
                Identificacion.Mover(origen, destino);
                Loudness.Mover(origen, destino);
                AudioAceptadas.Mover(origen, destino);
            }
            if (antes.Existe)
            {
                Identificacion.Retocar(destino, antes.M, antes.S);
                Loudness.Retocar(destino, antes.M, antes.S);
            }
        }
        catch (Exception e) { Logger.Error($"No se pudieron poner al día las cachés de audio de «{Path.GetFileName(destino)}»", e); }
        if (mueve || antes.Existe) SeguirEspectro(origen, destino, antes);   // P4 (equipo audio_medido)

        if (!mueve && !antes.Existe) return;
        EnColaDeHuellas(() =>
        {
            if (mueve) Fingerprints.Mover(origen, destino);
            if (antes.Existe) Fingerprints.Retocar(destino, antes.M, antes.S);
        });
    }

    /// <summary>
    /// Cómo se lleva un cambio de la configuración al hilo de la interfaz, que es donde se lee y se toca
    /// (Volumen añade y quita exclusiones ahí). SeguirArchivo llega también desde hilos de fondo.
    /// </summary>
    internal Action<Action> EnLaInterfaz { get; set; } = a => Avalonia.Threading.Dispatcher.UIThread.Post(a);

    /// <summary>
    /// Una canción excluida del ajuste de volumen sigue excluida al renombrarla o moverla. La exclusión
    /// va por ruta exacta: sin esto, tras renombrarla (Enriquecer, el Editor, la Bandeja…) su medida de
    /// sonoridad pasaba a la ruta nueva, la fila volvía a salir sin excluir y con «Ajustar» marcada, y
    /// el siguiente «Ajustar volumen» la cambiaba en contra de lo que pidió el DJ.
    /// </summary>
    private void SeguirExclusionDeVolumen(IReadOnlyCollection<(string Origen, string Destino)> movidas)
    {
        // Sin exclusiones (lo normal) no se molesta a la interfaz por cada renombrado de un lote.
        if (Config is not { VolumenCancionesExcluidas.Count: > 0 }) return;
        EnLaInterfaz(() =>
        {
            // shortcut: cada excluida se busca en la lista entera, que son decenas; con miles, un diccionario.
            var lista = Config.VolumenCancionesExcluidas;
            var excluidas = new HashSet<string>(lista, StringComparer.OrdinalIgnoreCase);
            var cambiadas = movidas.Where(m => m.Origen != m.Destino && excluidas.Contains(m.Origen)
                                               && CambiarRutaExcluida(lista, m.Origen, m.Destino)).ToList();
            if (cambiadas.Count == 0) return;
            SaveConfig();
            foreach (var (_, destino) in cambiadas)
                Logger.Detail($"Volumen: «{Path.GetFileName(destino)}» sigue excluida del ajuste con su nombre nuevo.");
        });
    }

    /// <summary>
    /// Cambia <paramref name="origen"/> por <paramref name="destino"/> en una lista de rutas excluidas
    /// (sin distinguir mayúsculas, como la compara Volumen). Si el destino ya estaba, solo se quita el
    /// origen. Devuelve si cambió algo.
    /// </summary>
    internal static bool CambiarRutaExcluida(List<string> lista, string origen, string destino)
    {
        var i = lista.FindIndex(r => string.Equals(r, origen, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        // Un cambio solo de mayúsculas encuentra el origen como destino: entonces se sustituye.
        var j = lista.FindIndex(r => string.Equals(r, destino, StringComparison.OrdinalIgnoreCase));
        if (j >= 0 && j != i) lista.RemoveAt(i);
        else if (string.Equals(lista[i], destino, StringComparison.Ordinal)) return false;
        else lista[i] = destino;
        return true;
    }

    /// <summary>
    /// La aplicación acaba de ajustar el volumen del archivo. Eso sí cambia el audio de cara a la
    /// sonoridad (la pone al día quien ajusta, con la ganancia aplicada), pero no la huella ni QUÉ
    /// canción es: esas dos siguen valiendo.
    /// </summary>
    public void VolumenAjustado(string ruta, SelloArchivo antes)
    {
        if (!antes.Existe) return;
        try { Identificacion.Retocar(ruta, antes.M, antes.S); }
        catch (Exception e) { Logger.Error($"No se pudo poner al día la identificación de «{Path.GetFileName(ruta)}»", e); }
        try { Library.Retocar(ruta, antes); }
        catch (Exception e) { Logger.Error($"No se pudo poner al día lo leído de «{Path.GetFileName(ruta)}»", e); }
        SeguirEspectro(ruta, ruta, antes);   // P4 (equipo audio_medido): el volumen no mueve el corte
        EnColaDeHuellas(() => Fingerprints.Retocar(ruta, antes.M, antes.S));
    }

    /// <summary>
    /// Un deshacer acaba de renombrar o reescribir un archivo (lo avisa UndoEngine en el hilo que
    /// deshace). Es lo mismo que al escribir, al revés: el audio de un registro de etiquetas es el
    /// mismo; el de uno de volumen cambia, pero no la canción ni su huella.
    ///
    /// POR QUÉ (hallazgo datos-3). Sin esto, deshacer los géneros por reglas de 2.597 canciones, o una
    /// limpieza de packs, hacía caducar sus huellas y sus respuestas de «Comprobar audio» por la fecha,
    /// y la siguiente comprobación volvía a mandar al servicio de pago las que AcoustID no reconoce.
    /// </summary>
    internal void SeguirDeshecho(ArchivoDeshecho a)
    {
        SeguirDeshecho(a, SeguirArchivo, VolumenDeshecho, TrasladoDeshecho);
        // La ficha, archivo por archivo y en este mismo orden: en una cadena de nombres, moverlas al acabar
        // las dejaría en la canción de al lado. En un traslado ya la ha movido.
        if (a.Desde == a.Hasta || Fichas.Obtener(a.Desde) == null) return;
        Fichas.Mover(a.Desde, a.Hasta);
        Interlocked.Exchange(ref _trasladosSinGuardar, 1);   // TrasDeshacer guarda las fichas
    }

    // --- Lo que sigue a un archivo que cambia de ruta (Organizar por género, B6) ---

    /// <summary>
    /// La aplicación acaba de mover o renombrar un archivo sin tocar su audio (Organizar por género, la
    /// Bandeja, el Editor, el renombrado del Asistente, o deshacer un traslado): además de las cachés de
    /// audio y de lo leído por el escaneo (<see cref="SeguirArchivo"/>), lo siguen su ficha de DJ y lo
    /// decidido sobre él en Enriquecer (<see cref="SeguirDecisiones(string, string)"/>).
    /// <paramref name="antes"/> es el sello tomado justo antes de moverlo.
    ///
    /// POR QUÉ. MEDIDO al organizar una biblioteca real: sin seguir la caché de escaneo, el escaneo de
    /// después releía con TagLib las 13.352 canciones (340.680 ms frente a 7.774 ms); sin lo demás se
    /// perdían 296 aplicadas (Enriquecer las volvía a proponer), 80 descartadas, 142 casillas y las
    /// fichas. Va en un método aparte, y no dentro de SeguirArchivo, porque <see cref="AplicarUnoAsync"/>
    /// llama a ese, y las páginas que lo usan siguen lo decidido por su cuenta. La caché de análisis no se mueve: guarda la ruta dentro de cada resultado, y moverla dejaría
    /// propuestas con la ruta vieja; el coste es que Enriquecer vuelva a consultar las propuestas que
    /// quedaran pendientes.
    ///
    /// Se puede llamar desde un hilo de fondo; no guarda en disco (ver <see cref="GuardarLoQueSigueAlArchivo"/>).
    /// </summary>
    public void SeguirTraslado(string origen, string destino, SelloArchivo antes)
        => SeguirTraslados(new[] { (origen, destino, antes) });

    private void SeguirTraslados(IReadOnlyCollection<(string Origen, string Destino, SelloArchivo Antes)> movidas, bool porFuera = false)
    {
        var rutas = movidas.Select(m => (m.Origen, m.Destino)).ToList();
        SeguirExclusionDeVolumen(rutas);
        SeguirSustituciones(rutas);
        AudioAceptadas.Releer();   // como las listas de SeguirDecisiones
        Identificacion.FaltaLoRespondido();   // también vuelve a intentar leerlo
        foreach (var (origen, destino, antes) in movidas)
        {
            // Antes de que llegue el suyo: ver SeguirDecisiones.
            if (!porFuera && !string.Equals(origen, destino, StringComparison.OrdinalIgnoreCase)) AudioAceptadas.Remove(destino);
            SeguirAudio(origen, destino, antes, porFuera);
        }
        SeguirDecisiones(rutas, porFuera);
    }

    /// <summary>
    /// La parte de <see cref="SeguirTraslado"/> que no son cachés: la ficha de DJ y lo decidido en Enriquecer.
    /// Aparte para las páginas que escriben y renombran con <see cref="AplicarUnoAsync"/> (Enriquecer,
    /// Incompletas, No encontradas).
    ///
    /// Se llama una sola vez por cambio de ruta. Ningún movimiento de BeatTag sobrescribe, así que lo que
    /// hubiera decidido en el destino era de otra canción que ya no está (enviada a la papelera): se olvida, o
    /// la que llega lo heredaría y Enriquecer se la saltaría como «ya aplicada».
    /// </summary>
    public void SeguirDecisiones(string origen, string destino) => SeguirDecisiones(new[] { (origen, destino) }, porFuera: false);

    private void SeguirDecisiones(IReadOnlyCollection<(string Origen, string Destino)> movidas, bool porFuera)
    {
        // Si su archivo estaba bloqueado al abrir, lo de estas canciones aún no está en memoria y no las seguiría.
        Applied.Releer();
        Ignored.Releer();
        Marks.Releer();
        foreach (var (origen, destino) in movidas)
        {
            if (string.Equals(origen, destino, StringComparison.Ordinal)) continue;
            try
            {
                // Por fuera se puede llegar encima de otra canción, y esa quizá siga existiendo con otro nombre o en
                // otra carpeta que no está en la biblioteca: su ficha no se pierde. Se aparta como los archivos
                // ilegibles, donde no pueda haber una canción: en la ruta que queda libre la heredaría la próxima
                // descarga con ese nombre.
                if (porFuera && Fichas.Obtener(origen) != null && Fichas.Obtener(destino) is { } reemplazada)
                    Fichas.Poner($"{destino}.reemplazada_{DateTime.Now:yyyyMMdd_HHmmssfff}", reemplazada);
                Fichas.Mover(origen, destino);
                // Las movidas por fuera no olvidan nada: si algo no se pudo guardar, el siguiente arranque las
                // vuelve a seguir (ver TrasEscanear), y lo del destino ya es lo suyo.
                if (!porFuera && !string.Equals(origen, destino, StringComparison.OrdinalIgnoreCase))
                {
                    Applied.Remove(destino);
                    Ignored.Remove(destino);
                    Marks.OlvidarArchivo(destino);
                }
                Applied.Mover(origen, destino);
                Ignored.Mover(origen, destino);
            }
            catch (Exception e) { Logger.Error($"No se pudo poner al día lo guardado de «{Path.GetFileName(destino)}» tras moverlo", e); }
        }
        try { Marks.Mover(movidas); }
        catch (Exception e) { Logger.Error("No se pudieron poner al día las casillas «Aplicar» tras mover archivos", e); }
    }

    // Un deshacer ha seguido algún traslado y hay que guardar lo que lo sigue (lo mira TrasDeshacer).
    private int _trasladosSinGuardar;

    private void TrasladoDeshecho(string origen, string destino, SelloArchivo antes)
    {
        SeguirTraslado(origen, destino, antes);
        Interlocked.Exchange(ref _trasladosSinGuardar, 1);
    }

    /// <summary>
    /// Guarda lo que <see cref="SeguirDecisiones"/> pone al día en memoria: las fichas, lo decidido en
    /// Enriquecer y la caché de escaneo. Fuera del hilo de la interfaz.
    /// </summary>
    public void GuardarLoQueSigueAlArchivo()
    {
        GuardarFichas();
        Registrar("las canciones aplicadas", Applied.Save());
        Registrar("las canciones descartadas", Ignored.Save());
        Registrar("las casillas «Aplicar»", Marks.Save());
        Registrar("la caché de escaneo", Library.GuardarCache());
    }

    /// <summary>Lo que se está guardando de las canciones movidas por fuera (lo esperan las pruebas).</summary>
    internal Task GuardadoDeMovidas { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Un escaneo acaba de terminar y las páginas aún no lo saben (ver <see cref="LibraryStore.AlEscanear"/>).
    /// Las canciones movidas con el Explorador o Finder conservan lo mismo que si las hubiera movido BeatTag
    /// (<see cref="SeguirTraslado"/>). En el hilo de la interfaz, para que las páginas lo encuentren
    /// ya hecho; por eso casi nunca se mira el disco: solo llevan sello las que han cambiado de fecha al
    /// moverse (a un USB en FAT32 o exFAT).
    /// shortcut: con esas son unas 0,1 ms por canción (MEDIDO: 2,2 s con 20.000 a la vez). Si estorba, traer
    /// también su sello nuevo, que el escaneo ya ha mirado.
    /// </summary>
    internal void TrasEscanear(ArchivosEscaneados e)
    {
        // Si algo no se puede leer o guardar, la próxima vez que se abra se vuelven a emparejar, y no pasa nada: en la
        // ruta de antes ya no queda nada suyo. Salvo si una ha ocupado el sitio de otra también movida: ahí está lo de
        // la nueva, y pasaría a la otra. A esas se las sigue una sola vez; y si las fichas no se pudieron leer al
        // abrir, que no se reintenta, ninguna: se dejan enteras para la próxima.
        var movidas = e.Movidas;
        var ocupados = movidas.Select(m => m.Origen).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ocupados.IntersectWith(movidas.Select(m => m.Destino));
        if (ocupados.Count > 0)
        {
            if (Fichas.SoloLectura) movidas = movidas.Where(m => !ocupados.Contains(m.Origen) && !ocupados.Contains(m.Destino)).ToList();
            else _sinRepetir = Library.AvisosConMovidas;
        }
        if (movidas.Count > 0) SeguirTraslados(movidas, porFuera: true);
        SeguirPorEnlace(e.PorEnlace);
        // Lo de un archivo que sigue sin poderse leer está en el disco con la ruta de antes.
        if (Library.MovidasSinGuardar)
            _movidasSinLeer |= Fichas.SoloLectura || Marks.AvisoCarga.Length > 0 || Identificacion.AvisoCarga.Length > 0
                            || new[] { Applied, Ignored, AudioAceptadas }.Any(l => l.AvisoCarga.Length > 0);
        // Detrás en la cola: la huella de una canción movida ya la ha seguido y no se pierde. Si alguna se ha dejado
        // para la próxima vez, la suya sigue en la ruta de antes.
        if (!_movidasSinLeer) EnColaDeHuellas(() =>
        {
            var quitadas = Fingerprints.Podar(e.Vistas, e.Recorridas);
            if (quitadas > 0) Logger.Detail($"Huellas de audio: se quitan {quitadas} de canciones que ya no existen.");
        });
        if (movidas.Count > 0)
            Logger.Detail($"Biblioteca: {movidas.Count} canción(es) movida(s) fuera de BeatTag conservan su ficha, sus medidas y lo decidido sobre ellas.");
        if (!Library.MovidasSinGuardar) return;

        // Lo pequeño, que se toca desde este hilo, se guarda aquí; lo que pesa, fuera. La caché de escaneo va
        // la última y solo si lo demás ha ido bien: mientras no esté, el siguiente arranque las vuelve a emparejar.
        var fallos = Registrar("las canciones aplicadas", Applied.Save())
                   + Registrar("las canciones descartadas", Ignored.Save())
                   + Registrar("las casillas «Aplicar»", Marks.Save())
                   + Registrar("los avisos aceptados de Comprobar audio", AudioAceptadas.Save());
        var hasta = Library.AvisosConMovidas;
        // Detrás del de un escaneo anterior: dos a la vez chocarían en los mismos archivos.
        GuardadoDeMovidas = GuardadoDeMovidas.ContinueWith(_ =>
        {
            try
            {
                GuardarCachesDeAudio();
                fallos += Registrar("las fichas de DJ", Fichas.Guardar());
                if (fallos.Length == 0 && !_movidasSinLeer) Registrar("la caché de escaneo", Library.MovidasGuardadas(hasta));
            }
            catch (Exception x) { Logger.Error("Guardar lo que sigue a las canciones movidas", x); }
        }, TaskScheduler.Default);
    }

    // Hay canciones movidas cuya ficha, o lo decidido sobre ellas, no se ha podido leer (ver TrasEscanear).
    private bool _movidasSinLeer;

    // El último aviso con una canción en el sitio de otra también movida: emparejarlas otra vez cruzaría lo de las
    // dos, así que al cerrar se guarda la caché de escaneo aunque algo haya fallado. Lo que ha fallado se queda en el
    // disco con la ruta de antes, sin perderse.
    // shortcut: si la aplicación se cierra a la fuerza antes de guardarla (cerca de un segundo tras escanear, con
    // miles de huellas), se repite. Si llega a pasar, anotar en la propia caché lo que queda por seguir.
    private int _sinRepetir;

    /// <summary>
    /// Canciones que estaban en la biblioteca dos veces, por su carpeta y por un enlace a ella, y ahora solo una.
    /// Lo que se sabía por la fila del enlace pasa a la que queda, sin quitar lo que ya tuviera.
    /// shortcut: las casillas «Aplicar» no, porque las dos filas pueden decir cosas distintas; manda la que queda.
    /// </summary>
    private void SeguirPorEnlace(IReadOnlyList<(string Origen, string Destino)> canciones)
    {
        if (canciones.Count == 0) return;
        SeguirExclusionDeVolumen(canciones);
        foreach (var (origen, destino) in canciones)
        {
            if (Fichas.Obtener(destino) == null) Fichas.Mover(origen, destino);
            Applied.Mover(origen, destino);
            Ignored.Mover(origen, destino);
            AudioAceptadas.Mover(origen, destino);
            Loudness.Juntar(origen, destino);
            if (!Identificacion.TieneRespuesta(destino)) Identificacion.Mover(origen, destino);
            EnColaDeHuellas(() => { if (Fingerprints.Get(destino) == null) Fingerprints.Mover(origen, destino); });
        }
        Logger.Detail($"Biblioteca: {canciones.Count} canción(es) que también salían por un enlace de carpeta quedan una sola vez.");
    }

    /// <summary>
    /// Organizar por género: mueve lo que dice el plan, con el historial para deshacer abierto de
    /// principio a fin (si no se puede abrir, no se mueve nada), y deja guardado todo lo que sigue a
    /// los archivos. Hay que llamarlo fuera del hilo de la interfaz y con el reproductor parado
    /// (<see cref="ReleaseAudio"/>); después, la biblioteca se vuelve a escanear (rápido: la caché ya
    /// siguió a cada archivo).
    /// </summary>
    public ResultadoTraslado OrganizarPorGenero(PlanOrganizar plan, IProgress<double>? progreso, CancellationToken ct)
    {
        ResultadoTraslado res;
        using (var manifiesto = ManifiestoDeshacer.Abrir(Paths.NuevoManifiesto(), out var error))
            res = OrganizadorPorGenero.Ejecutar(plan, manifiesto, error, SeguirTraslado, Logger, progreso, ct);
        if (res.Movidas > 0) GuardarLoQueSigueAlArchivo();
        AvisarArchivosSustituidos(res.Hechos.SelectMany(h => new[] { h.Origen, h.Destino }).ToList());
        GuardarCachesDeAudio();
        return res;
    }

    // --- Pasar la Bandeja a la biblioteca ---

    /// <summary>
    /// «Pasar a la biblioteca» (Bandeja de entrada): mueve las descargas a <paramref name="carpeta"/> con
    /// su nombre, con el mismo motor que Organizar por género (<see cref="TrasladoPorLotes"/>), y deja
    /// guardado todo lo que sigue a los archivos. Hay que llamarlo fuera del hilo de la interfaz y con
    /// el reproductor parado (<see cref="ReleaseAudio"/>).
    ///
    /// POR QUÉ (medido al organizar por género). La Bandeja anotaba cada traslado con
    /// File.AppendAllText DESPUÉS de moverlo, seguía moviendo aunque no se pudiera anotar y no se podía
    /// cancelar: con el proceso cortado a mitad, 7 de 18 cortes dejaron archivos movidos sin anotar, que
    /// ya no se podían devolver a la bandeja. Ahora cada lote se anota antes de moverlo, sin historial no
    /// se mueve nada y se para entre un archivo y el siguiente. Además de la ficha, las cachés de audio
    /// y la exclusión de Volumen, que ya lo seguían, sigue al archivo lo decidido en Enriquecer
    /// (<see cref="SeguirTraslado"/>).
    /// </summary>
    public ResultadoTraslado PasarABiblioteca(IReadOnlyList<string> rutas, string carpeta, IProgress<double>? progreso, CancellationToken ct)
    {
        ResultadoTraslado res;
        using (var manifiesto = ManifiestoDeshacer.Abrir(Paths.NuevoManifiesto(), out var error))
            res = PasarABiblioteca(rutas, carpeta, manifiesto, error, SeguirTraslado, Logger, progreso, ct);
        if (res.Movidas > 0) GuardarLoQueSigueAlArchivo();
        AvisarArchivosSustituidos(res.Hechos.SelectMany(h => new[] { h.Origen, h.Destino }).ToList());
        GuardarCachesDeAudio();
        return res;
    }

    /// <summary>Cuando la carpeta de destino ya no está (una unidad desconectada, una carpeta renombrada).</summary>
    public const string SinCarpetaDeDestino = "La carpeta de destino ya no existe: no se ha movido nada. Elige otra.";

    /// <summary>El traslado de <see cref="PasarABiblioteca(IReadOnlyList{string}, string, IProgress{double}?, CancellationToken)"/>, aparte para poder probar qué pasa si el historial falla o se corta.</summary>
    /// <param name="mover">Cómo se mueve un archivo. Por defecto, File.Move sin sobrescribir; las pruebas simulan un corte.</param>
    internal static ResultadoTraslado PasarABiblioteca(IReadOnlyList<string> rutas, string carpeta,
                                                       IHistorialPorLotes? historial, string errorHistorial,
                                                       Action<string, string, SelloArchivo>? seguir, Logger? log,
                                                       IProgress<double>? progreso, CancellationToken ct,
                                                       Action<string, string>? mover = null)
    {
        // La carpeta la eligió el DJ dentro de la biblioteca: si ya no está, no se crea otra con ese
        // nombre en su lugar (como antes, cuando cada traslado fallaba por eso).
        if (!Directory.Exists(carpeta))
        {
            log?.Err($"Bandeja → biblioteca: no existe la carpeta de destino «{carpeta}».");
            return new ResultadoTraslado(Array.Empty<(string, string)>(), Array.Empty<string>(), true, SinCarpetaDeDestino, "");
        }
        var nombre = Path.GetFileName(carpeta.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (nombre.Length == 0) nombre = carpeta;   // la raíz de una unidad
        var movimientos = rutas.Select(r => new MovimientoArchivo(r, Path.Combine(carpeta, Path.GetFileName(r)), nombre)).ToList();
        return TrasladoPorLotes.Ejecutar(movimientos, TipoEjecucion.Traslado, "Bandeja → biblioteca",
                                         historial, errorHistorial, seguir, log, progreso, ct, mover);
    }

    /// <summary>
    /// Un deshacer acaba de devolver el volumen del archivo <paramref name="db"/> dB. Como al ajustar
    /// (<see cref="VolumenAjustado"/>), la huella y la identificación siguen valiendo; y además la
    /// medida de sonoridad se desplaza con los pasos que se conocen, con su ganancia aplicada al día.
    ///
    /// POR QUÉ. Antes la medida solo caducaba por la fecha. La pestaña Volumen seguía con el nivel de
    /// antes del deshacer, y el siguiente análisis tenía que volver a medir el archivo y deducir los
    /// pasos con una tolerancia (ver LoudnessScanner.GananciaTrasMedir).
    ///
    /// Solo <paramref name="dbAnotados"/> se descuenta de la ganancia aplicada: es lo que deshace
    /// ajustes que la anotaron (ver UndoRecord.GananciaAnotada). Un ajuste de BeatTag 1.10 no la anotó,
    /// y descontarlo inventaba una ganancia con el signo cambiado.
    /// </summary>
    private void VolumenDeshecho(string ruta, SelloArchivo antes, double db, double dbAnotados)
    {
        VolumenAjustado(ruta, antes);
        if (!antes.Existe) return;
        try { Loudness.Reajustar(ruta, antes.M, antes.S, db, dbAnotados); }
        catch (Exception e) { Logger.Error($"No se pudo poner al día la medida de volumen de «{Path.GetFileName(ruta)}»", e); }
    }

    /// <summary>La regla de <see cref="SeguirDeshecho(ArchivoDeshecho)"/>, aparte para poder probarla sin el motor.</summary>
    /// <param name="a">Lo que ha hecho el deshacer con el archivo.</param>
    /// <param name="seguir">Las cachés siguen al archivo (renombrado, etiquetas): origen, destino y sello de antes.</param>
    /// <param name="volumen">
    /// Se ha devuelto el volumen: ruta, sello de antes, los dB aplicados y la parte de ellos que deshace
    /// ajustes anotados en la ganancia aplicada.
    /// </param>
    /// <param name="traslado">
    /// Lo mismo que <paramref name="seguir"/> cuando el archivo vuelve a OTRA carpeta (traslados de la
    /// Bandeja, sustituciones, Organizar por género): ahí le siguen además la caché de escaneo, la ficha
    /// y lo decidido en Enriquecer (<see cref="SeguirTraslado"/>). Un renombrado dentro de la misma
    /// carpeta sigue como siempre. Null: siempre <paramref name="seguir"/>.
    /// </param>
    internal static void SeguirDeshecho(ArchivoDeshecho a, Action<string, string, SelloArchivo> seguir,
                                        Action<string, SelloArchivo, double, double> volumen,
                                        Action<string, string, SelloArchivo>? traslado = null)
    {
        if (traslado != null && !Rutas.MismaCarpeta(Path.GetDirectoryName(a.Desde) ?? "", Path.GetDirectoryName(a.Hasta) ?? ""))
            seguir = traslado;
        var sello = a.ExistiaAntes ? new SelloArchivo(a.FechaAntes, a.TamanoAntes, true) : default;
        if (a.Volumen)
        {
            if (!string.Equals(a.Desde, a.Hasta, StringComparison.Ordinal)) seguir(a.Desde, a.Hasta, default);
            volumen(a.Hasta, sello, a.PasosVolumen * Etiquetador.Core.Analysis.Mp3Gain.DbPerStep,
                    a.PasosAnotados * Etiquetador.Core.Analysis.Mp3Gain.DbPerStep);
        }
        // Solo renombrado (sin sello): las entradas se mueven y nada más, porque la fecha no cambia.
        else seguir(a.Desde, a.Hasta, a.Etiquetas ? sello : default);
    }

    /// <summary>
    /// Deshace la ejecución pendiente más reciente, sin preguntar, con las cachés de audio al día al
    /// terminar. La página usa <see cref="DeshacerCambios"/>, con la ejecución que se ha confirmado.
    /// </summary>
    public UndoResult DeshacerUltima() => TrasDeshacer(Undo.UndoLastRun());

    /// <summary>
    /// Deshace los cambios elegidos de una ejecución (null: todos), con las cachés de audio al día al
    /// terminar. Al cancelar se para entre registro y registro. Fuera del hilo de la interfaz.
    /// </summary>
    /// <param name="alDeshacer">Lo que hay que dejar hecho en cuanto se deshace, antes de guardar las cachés (ver TrasDeshacer).</param>
    public UndoResult DeshacerCambios(string manifiesto, IReadOnlyCollection<string>? huellas, CancellationToken ct = default,
                                      Action<UndoResult>? alDeshacer = null)
    {
        var res = Undo.DeshacerCambios(manifiesto, huellas, ct);
        alDeshacer?.Invoke(res);
        return TrasDeshacer(res);
    }

    /// <summary>
    /// Guarda lo ligero (identificación, que puede llevar respuestas pagadas, y sonoridad) si el
    /// deshacer tocó algo. Las huellas (más de 150 MB en una biblioteca grande) las guarda el reloj
    /// cada cinco minutos y el cierre, como tras las herramientas del Asistente. Lo ligero va al final: puede
    /// tener que esperar a que se lean las huellas, y con el sistema apagándose eso ya no da tiempo.
    /// </summary>
    private UndoResult TrasDeshacer(UndoResult res)
    {
        if (res.None || res.Tocadas.Count == 0) return res;
        // Un traslado deshecho movió en memoria la ficha, lo decidido en Enriquecer y la caché de escaneo.
        if (Interlocked.Exchange(ref _trasladosSinGuardar, 0) == 1) GuardarLoQueSigueAlArchivo();
        GuardarCachesLigeras();
        return res;
    }

    /// <summary>
    /// Guarda las cachés de audio que pesan poco (identificación, que puede llevar respuestas pagadas,
    /// sonoridad y calidad real) y los avisos aceptados, tras una escritura por lotes que las ha hecho
    /// seguir al archivo: deshacer, o importar BPM y tonalidad de rekordbox. Las huellas las guardan el
    /// reloj y el cierre. Fuera del hilo de la interfaz.
    /// </summary>
    public void GuardarCachesLigeras()
    {
        try
        {
            Identificacion.Save();
            Loudness.Save();
            // Los seguimientos del espectro pueden esperar aún en la cola de las huellas (SeguirEspectro).
            bool enCola;
            lock (_cerrojoEspectro) enCola = _espectroEnCola > 0;
            if (enCola) EsperarColaDeHuellas();
            EspectroCargado?.Save();
            Registrar("los avisos aceptados de Comprobar audio", AudioAceptadas.Save());
        }
        catch (Exception e) { Logger.Error("Guardar las cachés de audio tras escribir por lotes", e); }
    }

    private readonly object _cerrojoHuellas = new();
    private Task _colaHuellas = Task.CompletedTask;

    /// <summary>
    /// Las huellas se ponen al día en segundo plano y en orden. Su caché se lee del disco la primera
    /// vez que hace falta, y MEDIDO: 153 MB, ~1,3 s (hallazgo A3); el Editor, Volumen y la Bandeja
    /// llaman desde el hilo de la interfaz, y la ventana no puede quedarse parada por eso.
    /// </summary>
    private void EnColaDeHuellas(Action accion)
    {
        lock (_cerrojoHuellas)
            _colaHuellas = _colaHuellas.ContinueWith(_ =>
            {
                try { accion(); }
                catch (Exception e) { Logger.Error("No se pudieron poner al día las huellas de audio", e); }
            }, TaskScheduler.Default);
    }

    /// <summary>Espera (como mucho un rato) a que las huellas pendientes de poner al día lo estén, antes de guardarlas.</summary>
    private void EsperarColaDeHuellas()
    {
        Task cola;
        lock (_cerrojoHuellas) cola = _colaHuellas;
        try { cola.Wait(TimeSpan.FromSeconds(10)); } catch { /* lo que falte se pone al día la próxima vez */ }
    }

    /// <summary>
    /// Aplica una propuesta (etiquetas, carátula y nombre) igual que <see cref="ApplyEngine.ApplyOneAsync"/>,
    /// y además hace que las cachés de audio sigan al archivo. Es lo que deben llamar Enriquecer, No
    /// encontradas e Incompletas en lugar de ir directamente a <see cref="Apply"/>.
    ///
    /// Si el historial para deshacer no se puede escribir, no toca el archivo y lo dice en
    /// <see cref="ApplyOneResult.UndoErr"/>: quien aplica un lote tiene que parar ahí (hallazgo M10).
    /// </summary>
    public async Task<ApplyOneResult> AplicarUnoAsync(ProcessResult info, bool over, FieldFlags fields,
        string coverMode, TagLib.Picture? pngPic, string? undoFile, string doneLogPath, CancellationToken ct = default,
        bool aplicada = false, string? origen = null)
    {
        if (undoFile != null)
        {
            // Se comprueba y se cierra: ApplyEngine lo abre por su cuenta para anotar, después de escribir.
            using var historial = ManifiestoDeshacer.Abrir(undoFile, out var error);
            if (historial == null)
                return new ApplyOneResult(info.FilePath, false, null, false,
                    $"no se pudo anotar en el historial para deshacer ({error}); el archivo se ha quedado como estaba. " +
                    "Revisa que la carpeta de datos tenga espacio libre y permiso de escritura.", true, "", error);
        }
        var antes = SelloArchivo.De(info.FilePath);
        var res = await Apply.ApplyOneAsync(info, over, fields, coverMode, pngPic, undoFile, doneLogPath, ct, aplicada, origen).ConfigureAwait(false);
        // El aviso aceptado que hubiera en la ruta nueva era de otra canción: ver SeguirDecisiones.
        if (!string.Equals(info.FilePath, res.FinalPath, StringComparison.OrdinalIgnoreCase)) AudioAceptadas.Remove(res.FinalPath);
        SeguirArchivo(info.FilePath, res.FinalPath, antes);
        return res;
    }

    /// <summary>
    /// Devuelve a su archivo las fichas cuyo archivo ha cambiado de nombre o de sitio.
    ///
    /// Se hace FUERA del hilo de la interfaz y solo cuando aparecen fichas huérfanas NUEVAS
    /// (hallazgo I8). Antes, una sola ficha de una canción enviada a la papelera dejaba la condición
    /// «hay huérfanas» a true para siempre (las huérfanas no se borran, a propósito), y cada escaneo,
    /// cada envío a la papelera y cada renombrado volvían a leer TODOS los manifiestos de deshacer en
    /// el hilo de la interfaz. Datos reales: 177 manifiestos, 15 MB, 27.173 líneas y 7.761
    /// renombrados, y creciendo con cada ejecución.
    ///
    /// Aquí solo se copian las rutas de la biblioteca (unos milisegundos con 15.000 canciones);
    /// mirar el disco y leer los manifiestos va en segundo plano. Si llega otro cambio mientras tanto,
    /// se atiende al terminar, una sola vez y con la biblioteca más reciente.
    /// </summary>
    private void ReubicarFichas()
    {
        if (Fichas.Count == 0 || !Library.IsScanned) return;
        var enBiblioteca = new HashSet<string>(Library.Tracks.Select(t => t.FilePath), StringComparer.OrdinalIgnoreCase);
        var hiloInterfaz = SynchronizationContext.Current;
        lock (_cerrojoReubicar)
        {
            _reubicarCon = enBiblioteca;
            if (_reubicando) return;
            _reubicando = true;
        }
        _ = Task.Run(() => BucleReubicar(hiloInterfaz));
    }

    private readonly object _cerrojoReubicar = new();
    private HashSet<string>? _reubicarCon;
    private bool _reubicando;

    /// <summary>Huérfanas que ya se buscaron en los manifiestos sin encontrar adónde fueron.</summary>
    private IReadOnlySet<string> _huerfanasConocidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private void BucleReubicar(SynchronizationContext? hiloInterfaz)
    {
        while (true)
        {
            HashSet<string> enBiblioteca;
            lock (_cerrojoReubicar)
            {
                if (_reubicarCon == null) { _reubicando = false; return; }
                enBiblioteca = _reubicarCon;
                _reubicarCon = null;
            }
            try
            {
                var r = ReubicarHuerfanas(Fichas, ruta => enBiblioteca.Contains(ruta) || File.Exists(ruta),
                                          () => RekordboxRelocator.ReadRenames(Paths.UndoDir), _huerfanasConocidas);
                _huerfanasConocidas = r.Huerfanas;
                if (r.Movidas == 0) continue;

                Logger.Detail($"Fichas de DJ: {r.Movidas} recolocada(s) tras renombrar archivos.");
                GuardarFichas();
                // Las páginas ya se recalcularon con el escaneo: hay que decirles que las fichas se movieron.
                if (hiloInterfaz != null) hiloInterfaz.Post(_ => AvisarFichasCambiadas(), null);
                else AvisarFichasCambiadas();
            }
            catch (Exception e) { Logger.Error("Error al recolocar las fichas de DJ", e); }
        }
    }

    /// <summary>Lo que dio buscar adónde fueron las fichas huérfanas.</summary>
    /// <param name="Movidas">Fichas devueltas a su archivo.</param>
    /// <param name="Huerfanas">Las que siguen sin archivo (para no volver a buscarlas mientras no cambie nada).</param>
    /// <param name="LeyoManifiestos">Si hizo falta leer los manifiestos de deshacer, que es lo caro.</param>
    internal sealed record Reubicacion(int Movidas, IReadOnlySet<string> Huerfanas, bool LeyoManifiestos);

    /// <summary>
    /// La regla de <see cref="ReubicarFichas"/>, aparte para poder probarla: solo se leen los
    /// manifiestos si hay alguna huérfana que no se hubiera buscado ya. Una huérfana ya buscada no
    /// puede aparecer de repente en un manifiesto nuevo: la aplicación solo anota renombrados de
    /// archivos que existen, y si su archivo volviera a existir ya no sería huérfana.
    /// </summary>
    internal static Reubicacion ReubicarHuerfanas(AlmacenFichas fichas, Func<string, bool> existe,
        Func<IReadOnlyDictionary<string, string>> leerRenombres, IReadOnlySet<string> conocidas)
    {
        var huerfanas = new HashSet<string>(fichas.Rutas.Where(r => !existe(r)), StringComparer.OrdinalIgnoreCase);
        if (huerfanas.Count == 0 || huerfanas.All(conocidas.Contains))
            return new Reubicacion(0, huerfanas, false);

        var movidas = fichas.Reubicar(leerRenombres(), existe);
        var quedan = movidas == 0
            ? huerfanas
            : new HashSet<string>(fichas.Rutas.Where(r => !existe(r)), StringComparer.OrdinalIgnoreCase);
        return new Reubicacion(movidas, quedan, true);
    }

    // --- Fichas de DJ: lo comparten la página de fichas y la bandeja ---

    /// <summary>
    /// Guarda las fichas en disco. Por aquí pasa todo el que las guarda: con una sola clave de aviso, el
    /// de un fallo se quita en cuanto otro guardado va bien. Devuelve "" o el error.
    /// </summary>
    public string GuardarFichas() => Registrar("las fichas de DJ", Fichas.Guardar());

    /// <summary>Aplica unos cambios a la ficha de cada archivo y lo guarda en disco. Devuelve "" o el error.</summary>
    public string GuardarFichas(IReadOnlyList<string> rutas, CambiosFicha cambios)
    {
        foreach (var r in rutas) Fichas.Poner(r, cambios.AplicarA(Fichas.Obtener(r)));
        return GuardarFichas();
    }

    /// <summary>
    /// Lo mismo, pero escribe en segundo plano: al volver, las fichas ya están cambiadas en memoria. Es
    /// para la energía con el teclado, que guarda con cada pulsación: en un disco duro ocupado, cada una
    /// podía detener la ventana unas décimas de segundo. Si se cierra antes de que termine,
    /// <see cref="GuardarTodo"/> lo espera.
    /// </summary>
    public Task<string> GuardarFichasEnSegundoPlano(IReadOnlyList<string> rutas, CambiosFicha cambios)
    {
        foreach (var r in rutas) Fichas.Poner(r, cambios.AplicarA(Fichas.Obtener(r)));
        return Task.Run(GuardarFichas);
    }

    /// <summary>
    /// Aplica a cada archivo SU cambio de ficha y guarda en disco una sola vez. Es lo que usa aceptar
    /// propuestas de la IA: cada canción trae la suya, y guardar el archivo por cada una serían cientos
    /// de escrituras.
    /// </summary>
    public string GuardarFichas(IEnumerable<(string Ruta, CambiosFicha Cambios)> cambios)
    {
        foreach (var (r, c) in cambios) Fichas.Poner(r, c.AplicarA(Fichas.Obtener(r)));
        return GuardarFichas();
    }

    /// <param name="UndoErr">Cambios que están en disco y NO quedaron anotados para deshacer ("" si ninguno).</param>
    /// <param name="Detenido">
    /// Por qué se paró antes de terminar porque el historial para deshacer no se podía escribir, o ""
    /// (hallazgo M10). Lo que no se llegó a anotar no se ha tocado.
    /// </param>
    public sealed record ResultadoGeneros(int Escritas, int SinCambio, IReadOnlyList<string> Fallos, string UndoErr, bool Cancelado,
                                          string Detenido = "");

    /// <summary>
    /// Escribe el género nuevo en cada archivo («» lo quita). Como toda escritura de etiquetas, queda
    /// anotada para deshacer, así que cancelar a medias deja reversible lo ya escrito; y si el
    /// historial no se puede escribir, no se toca ningún archivo más. Hay que llamarla fuera del hilo
    /// de la interfaz y con el reproductor parado.
    /// </summary>
    public ResultadoGeneros AplicarGeneros(IReadOnlyList<(string Ruta, string Genero)> cambios,
                                           IProgress<double>? progreso, CancellationToken ct)
    {
        ResultadoGeneros res;
        using (var manifiesto = ManifiestoDeshacer.Abrir(Paths.NuevoManifiesto(), out var error))
            res = EscribirGeneros(cambios, manifiesto, error, SeguirArchivo, Logger, progreso, ct);
        GuardarCachesDeAudio();
        return res;
    }

    /// <summary>
    /// Un género propuesto como lista se escribe como VARIOS géneros, uno por valor (hallazgo I11).
    /// «Unificar géneros» propone «Hip Hop; Latino» para una etiqueta que tenía dos, y antes se
    /// escribía como un único valor con ese texto: BeatTag lo leía igual, pero rekordbox, Serato o el
    /// Explorador veían un solo género llamado «Hip Hop; Latino».
    /// </summary>
    internal static string[] GenerosAEscribir(string genero)
        => GenerosIa.ValoresParaEscribir(genero);   // la misma regla que propone «Unificar géneros»

    /// <summary>
    /// El bucle de <see cref="AplicarGeneros"/>, aparte para poder probar qué pasa si el historial
    /// falla. <paramref name="historial"/> null significa que no se pudo abrir (el motivo, en
    /// <paramref name="errorHistorial"/>): entonces no se toca nada.
    /// </summary>
    internal static ResultadoGeneros EscribirGeneros(IReadOnlyList<(string Ruta, string Genero)> cambios,
        IHistorialDeshacer? historial, string errorHistorial, Action<string, string, SelloArchivo>? seguir,
        Logger? log, IProgress<double>? progreso, CancellationToken ct)
    {
        int escritas = 0, sinCambio = 0;
        var fallos = new List<string>();
        if (historial == null)
            return new ResultadoGeneros(0, 0, fallos, "", true, SinHistorial(errorHistorial, log));

        for (var i = 0; i < cambios.Count; i++)
        {
            if (ct.IsCancellationRequested)
                return new ResultadoGeneros(escritas, sinCambio, fallos, "", true);

            var (ruta, genero) = cambios[i];
            try
            {
                SelloArchivo? sello = null;
                string[] antes = Array.Empty<string>(), despues = Array.Empty<string>(), previstos = Array.Empty<string>();
                using (var f = Tagging.AbrirParaEscribir(ruta))   // TagLib no escribe AIFF-C: así el motivo sale en español
                {
                    antes = f.Tag.Genres ?? Array.Empty<string>();
                    despues = GenerosAEscribir(genero);
                    // Lo que se leerá después de escribir: en ID3v2.3 «Dance/Electrónica» vuelve
                    // como dos géneros (ver Relectura). Si ya es lo que tiene, no hay nada que escribir.
                    previstos = Relectura.Generos(f, despues);
                    if (antes.SequenceEqual(despues, StringComparer.Ordinal) || antes.SequenceEqual(previstos, StringComparer.Ordinal)) sinCambio++;
                    else
                    {
                        ErroresDeArchivo.ExigirEscribible(ruta);
                        // Se anota ANTES de tocar el archivo: si el historial ya no se puede escribir,
                        // este archivo y los siguientes se quedan como estaban. Que quede anotado un
                        // cambio que luego falle no estorba: deshacer solo devuelve un campo si sigue
                        // teniendo lo que escribió la aplicación. Se anota lo que se LEERÁ, que es con
                        // lo que deshacer lo compara.
                        var anotado = historial.Anotar(new UndoRecord
                        {
                            OrigPath = ruta, FinalPath = ruta, Renamed = false,
                            Fields = new Dictionary<string, FieldChange> { ["Genre"] = FieldChange.Arr(antes, previstos) },
                            Origen = nameof(TipoEjecucion.Generos),
                        });
                        if (anotado.Length > 0)
                            return new ResultadoGeneros(escritas, sinCambio, fallos, "", true, Parada(ruta, anotado, log));

                        sello = SelloArchivo.De(ruta);
                        f.Tag.Genres = despues;
                        f.Save();
                        escritas++;
                    }
                }
                // Con el archivo ya cerrado, que es cuando su fecha queda al día.
                if (sello is { } s)
                {
                    seguir?.Invoke(ruta, ruta, s);

                    // La predicción se comprueba: si el archivo guardó otra cosa, se anota un segundo
                    // registro con lo que de verdad quedó, que deshacer procesa primero (la misma
                    // solución que EtiquetasPorReglas.Corregidos para el Asistente).
                    if (Relectura.DebeReleerse(despues, previstos))
                    {
                        string[]? quedo = null;
                        try { using var releido = TagLib.File.Create(ruta); quedo = releido.Tag.Genres ?? Array.Empty<string>(); }
                        catch (Exception e) { log?.Log($"Género: {Path.GetFileName(ruta)} se escribió, pero no se pudo volver a leer para comprobarlo: {e.Message}", LogKind.Err); }
                        if (quedo != null && !quedo.SequenceEqual(previstos, StringComparer.Ordinal))
                        {
                            var corregido = historial.Anotar(new UndoRecord
                            {
                                OrigPath = ruta, FinalPath = ruta, Renamed = false,
                                Fields = new Dictionary<string, FieldChange> { ["Genre"] = FieldChange.Arr(antes, quedo) },
                                Origen = nameof(TipoEjecucion.Generos),
                            });
                            if (corregido.Length > 0)
                            {
                                var sinAnotar = $"«{Path.GetFileName(ruta)}» quedó escrito, pero lo que guardó el archivo no se pudo anotar tal cual ({corregido}): deshacerlo no lo devolverá";
                                log?.Err("Género: " + sinAnotar);
                                return new ResultadoGeneros(escritas, sinCambio, fallos, sinAnotar, true, Parada(ruta, corregido, log));
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                fallos.Add(Path.GetFileName(ruta) + ": " + e.Message);
                log?.Log($"Género: {Path.GetFileName(ruta)}: {e.Message}", LogKind.Err);
            }
            progreso?.Report(100.0 * (i + 1) / cambios.Count);
        }
        log?.Detail($"Géneros unificados: {escritas} escritos · {sinCambio} ya estaban · {fallos.Count} fallos.");
        return new ResultadoGeneros(escritas, sinCambio, fallos, "", false);
    }

    /// <summary>El historial no se pudo ni abrir: no se ha tocado nada.</summary>
    internal static string SinHistorial(string error, Logger? log)
    {
        var texto = $"No se ha tocado ningún archivo: no se pudo crear el historial para deshacer ({error}). " +
                    "Revisa que la carpeta de datos tenga espacio libre y permiso de escritura.";
        log?.Err(texto);
        return texto;
    }

    /// <summary>El historial dejó de poder escribirse a mitad: se para en ese archivo.</summary>
    internal static string Parada(string ruta, string error, Logger? log)
    {
        var texto = $"Se ha detenido en «{Path.GetFileName(ruta)}»: no se pudo anotar en el historial para deshacer ({error}). " +
                    "Ese archivo y los siguientes se han quedado como estaban; lo anterior sí se puede deshacer. " +
                    "Revisa que la carpeta de datos tenga espacio libre y permiso de escritura.";
        log?.Err(texto);
        return texto;
    }

    /// <summary>
    /// Por qué se para un lote de <see cref="AplicarUnoAsync"/> en una canción con UndoErr. Si llegó a
    /// cambiarse (el disco se llenó justo al anotarla), se dice: es la única que no se puede deshacer.
    /// </summary>
    internal static string ParadaAlAplicar(string ruta, ApplyOneResult res, bool esLaPrimera, Logger? log)
    {
        if (!res.TagOk) return esLaPrimera ? SinHistorial(res.UndoErr, log) : Parada(ruta, res.UndoErr, log);
        var texto = $"Se ha detenido en «{Path.GetFileName(ruta)}»: ese archivo ya está cambiado, pero no se pudo anotar en el " +
                    $"historial para deshacer ({res.UndoErr}) y su cambio NO se puede deshacer. Los siguientes se han quedado como " +
                    "estaban. Revisa que la carpeta de datos tenga espacio libre y permiso de escritura.";
        log?.Err(texto);
        return texto;
    }

    /// <param name="UndoErr">Renombrados que están hechos y NO quedaron anotados para deshacer ("" si ninguno).</param>
    /// <param name="Detenido">Por qué se paró porque el historial no se podía escribir, o "" (hallazgo M10).</param>
    public sealed record ResultadoRenombrado(IReadOnlyList<(string Origen, string Destino)> Hechos, IReadOnlyList<string> Fallos,
                                             string UndoErr, bool Cancelado, string Detenido = "");

    /// <summary>
    /// Renombra archivos dentro de su carpeta. Cada renombrado queda anotado para deshacer en cuanto
    /// se hace, y con eso también sirve para reparar la colección de rekordbox. La ficha de DJ, lo
    /// decidido en Enriquecer y las cachés de audio siguen al archivo. Si el historial no se puede
    /// escribir, el que no quedó anotado vuelve a su nombre y no se renombra ninguno más.
    ///
    /// A diferencia de Enriquecer, si el nombre ya existe NO se añade «(2)»: dos archivos que acaban
    /// llamándose igual suelen ser la misma canción, y eso se dice en vez de esconderlo.
    /// Hay que llamarla fuera del hilo de la interfaz y con el reproductor parado.
    /// </summary>
    public ResultadoRenombrado RenombrarArchivos(IReadOnlyList<(string Ruta, string NuevoNombre)> cambios,
                                                 IProgress<double>? progreso, CancellationToken ct)
    {
        ResultadoRenombrado res;
        using (var manifiesto = ManifiestoDeshacer.Abrir(Paths.NuevoManifiesto(), out var error))
            res = Renombrar(cambios, manifiesto, error,
                            (de, a) => SeguirTraslado(de, a, default),   // renombrar no cambia ni la fecha ni el tamaño
                            Logger, progreso, ct);

        if (res.Hechos.Count > 0) GuardarLoQueSigueAlArchivo();
        AvisarArchivosSustituidos(res.Hechos.SelectMany(h => new[] { h.Origen, h.Destino }).ToList());
        GuardarCachesDeAudio();
        return res;
    }

    /// <summary>El bucle de <see cref="RenombrarArchivos"/>, aparte para poder probar qué pasa si el historial falla.</summary>
    internal static ResultadoRenombrado Renombrar(IReadOnlyList<(string Ruta, string NuevoNombre)> cambios,
        IHistorialDeshacer? historial, string errorHistorial, Action<string, string>? alRenombrar,
        Logger? log, IProgress<double>? progreso, CancellationToken ct)
    {
        var hechos = new List<(string, string)>();
        var fallos = new List<string>();
        if (historial == null)
            return new ResultadoRenombrado(hechos, fallos, "", true, SinHistorial(errorHistorial, log));

        for (var i = 0; i < cambios.Count; i++)
        {
            if (ct.IsCancellationRequested) return new ResultadoRenombrado(hechos, fallos, "", true);
            var (ruta, nuevo) = cambios[i];
            var nombre = Path.GetFileName(ruta);
            var t = Etiquetador.Core.Ai.RenombradoIa.RenombrarArchivo(ruta, nuevo);
            if (t.Ok)
            {
                // El destino solo se sabe después de renombrar, así que aquí se anota después; si no
                // se puede, se le devuelve su nombre y se para.
                var anotado = historial.Anotar(new UndoRecord
                {
                    OrigPath = t.Origen, FinalPath = t.Destino, Renamed = true, Origen = nameof(TipoEjecucion.Renombrado),
                });
                if (anotado.Length > 0)
                {
                    try { File.Move(t.Destino, t.Origen); }
                    catch (Exception e)
                    {
                        hechos.Add((t.Origen, t.Destino));
                        alRenombrar?.Invoke(t.Origen, t.Destino);
                        var sinVuelta = $"«{Path.GetFileName(t.Destino)}» se renombró, pero no quedó anotado ni se pudo devolver a su nombre ({e.Message})";
                        log?.Err("Renombrado con IA: " + sinVuelta);
                        return new ResultadoRenombrado(hechos, fallos, sinVuelta, true, Parada(ruta, anotado, log));
                    }
                    return new ResultadoRenombrado(hechos, fallos, "", true, Parada(ruta, anotado, log));
                }
                hechos.Add((t.Origen, t.Destino));
                alRenombrar?.Invoke(t.Origen, t.Destino);
                log?.Detail($"Renombrado con IA: «{nombre}» → «{Path.GetFileName(t.Destino)}»");
            }
            else
            {
                fallos.Add($"{nombre}: {t.Error}");
                log?.Log($"Renombrado con IA: {nombre}: {t.Error}", LogKind.Err);
            }
            progreso?.Report(100.0 * (i + 1) / cambios.Count);
        }
        return new ResultadoRenombrado(hechos, fallos, "", false);
    }

    /// <summary>Borra la ficha de cada archivo. Devuelve "" o el error.</summary>
    public string BorrarFichas(IReadOnlyList<string> rutas)
    {
        foreach (var r in rutas) Fichas.Quitar(r);
        return GuardarFichas();
    }

    /// <param name="UndoErr">Cambios que están en disco y NO quedaron anotados para deshacer ("" si ninguno).</param>
    /// <param name="Detenido">Por qué se paró porque el historial no se podía escribir, o "" (hallazgo M10).</param>
    /// <param name="Cancelado">Se paró a petición del usuario antes de llegar a la última.</param>
    public sealed record ResultadoVolcado(int Escritas, int SinCambio, IReadOnlyList<string> Fallos, string UndoErr,
                                          string Detenido = "", bool Cancelado = false);

    /// <summary>
    /// Copia la ficha de cada archivo a su comentario, conservando lo que el comentario ya tenía.
    ///
    /// Es la única acción de las fichas que toca la música, y por eso queda anotada para deshacer
    /// como cualquier otra escritura: cada cambio se anota ANTES de hacerlo, y si el historial no se
    /// puede escribir no se toca ningún archivo más. Hay que llamarla fuera del hilo de la interfaz y
    /// con el reproductor parado (<see cref="ReleaseAudio"/>). <paramref name="ct"/> se mira solo entre
    /// un archivo y el siguiente: cortar un guardado a mitad (al cerrar la ventana) daña el audio.
    /// </summary>
    public ResultadoVolcado VolcarFichasAlComentario(IReadOnlyList<string> rutas, CancellationToken ct = default)
    {
        ResultadoVolcado res;
        using (var manifiesto = ManifiestoDeshacer.Abrir(Paths.NuevoManifiesto(), out var error))
            res = VolcarComentarios(rutas, r => Fichas.Obtener(r), manifiesto, error, (de, a, sello) =>
            {
                SeguirArchivo(de, a, sello);
                Library.Retocar(a, sello);   // aquí no se vuelve a escanear
            }, Logger, ct);
        GuardarCachesDeAudio();
        return res;
    }

    /// <summary>El bucle de <see cref="VolcarFichasAlComentario"/>, aparte para poder probar qué pasa si el historial falla.</summary>
    internal static ResultadoVolcado VolcarComentarios(IReadOnlyList<string> rutas, Func<string, FichaDj?> fichaDe,
        IHistorialDeshacer? historial, string errorHistorial, Action<string, string, SelloArchivo>? seguir, Logger? log,
        CancellationToken ct = default)
    {
        int escritas = 0, sinCambio = 0;
        var fallos = new List<string>();
        if (historial == null)
            return new ResultadoVolcado(0, 0, fallos, "", SinHistorial(errorHistorial, log));

        var cancelado = false;
        foreach (var ruta in rutas)
        {
            if (ct.IsCancellationRequested) { cancelado = true; break; }
            try
            {
                SelloArchivo? sello = null;
                var ficha = fichaDe(ruta) ?? new FichaDj();
                using (var f = Tagging.AbrirParaEscribir(ruta))   // TagLib no escribe AIFF-C: así el motivo sale en español
                {
                    var antes = f.Tag.Comment ?? "";
                    var despues = Etiquetador.Core.Dj.Fichas.ComentarioCombinado(antes, ficha);
                    if (despues == antes) sinCambio++;
                    else
                    {
                        ErroresDeArchivo.ExigirEscribible(ruta);
                        // Antes de tocar el archivo, como en los géneros.
                        var anotado = historial.Anotar(new UndoRecord
                        {
                            OrigPath = ruta, FinalPath = ruta, Renamed = false,
                            Fields = new Dictionary<string, FieldChange> { ["Comment"] = FieldChange.Str(antes, despues) },
                            Origen = nameof(TipoEjecucion.Comentario),
                        });
                        if (anotado.Length > 0)
                            return new ResultadoVolcado(escritas, sinCambio, fallos, "", Parada(ruta, anotado, log));

                        sello = SelloArchivo.De(ruta);
                        f.Tag.Comment = despues.Length == 0 ? null : despues;
                        f.Save();
                        escritas++;
                    }
                }
                if (sello is { } s) seguir?.Invoke(ruta, ruta, s);
            }
            catch (Exception e)
            {
                fallos.Add(Path.GetFileName(ruta) + ": " + e.Message);
                log?.Log($"Ficha al comentario: {Path.GetFileName(ruta)}: {e.Message}", LogKind.Err);
            }
        }
        log?.Detail($"Fichas al comentario: {escritas} escritas · {sinCambio} ya estaban al día · {fallos.Count} fallos{(cancelado ? " · cancelado" : "")}.");
        return new ResultadoVolcado(escritas, sinCambio, fallos, "", Cancelado: cancelado);
    }

    /// <summary>Opciones de proceso a partir de la config actual.</summary>
    public ProcessOptions BuildOptions() => new()
    {
        Deezer = Config.UseDeezer,
        Itunes = Config.UseItunes,
        Spotify = Config.UseSpotify,
        MusicBrainz = Config.UseMusicBrainz,
        Discogs = Config.UseDiscogs,
        AcoustId = Config.UseAcoustId,
        Ai = Config.UseAi,
        SpotifyId = Config.SpotifyId,
        SpotifySecret = Config.SpotifySecret,
        DiscogsToken = Config.DiscogsToken,
        AcoustIdKey = Config.AcoustIdKey,
        AiModel = Config.AiModel,
        CleanOnly = Config.CleanOnly,
    };

    public FieldFlags BuildFields() => new()
    {
        Title = Config.WriteTitle,
        Artist = Config.WriteArtist,
        Album = Config.WriteAlbum,
        Genre = Config.WriteGenre,
        Year = Config.WriteYear,
        Bpm = Config.WriteBpm,
        Isrc = Config.WriteIsrc,   // C14 (equipo catalogo_bandeja): opción de Ajustes, desactivada por defecto
    };

    /// <summary>Guarda la config informando del resultado (para la pantalla de Ajustes).</summary>
    public bool SaveConfig(out string error)
    {
        Api.CacheOn = Config.Cache;
        var ok = Config.Save(Paths, out error);
        if (!ok) Logger.Log("Configuración: " + error, LogKind.Err);
        return ok;
    }

    /// <summary>Guardado best-effort para auto-guardados (opciones, carpetas): registra el fallo pero no lanza.</summary>
    public void SaveConfig() => SaveConfig(out _);

    /// <summary>
    /// El resultado guardado de un archivo, o null si hay que analizarlo. Un «no encontrada» que la IA
    /// local no llegó a mirar deja de valer en cuanto la IA vuelve a estar disponible.
    /// </summary>
    public ProcessResult? DeLaCache(string filePath, ProcessOptions opts, string sig)
    {
        var r = Analysis.Get(filePath, sig);
        return r is { Found: false, SinIa: true } && opts.Ai && !Ai.AiBlocked ? null : r;
    }

    /// <summary>Cuánto puede alargarse cada tirada volviendo a preguntar por las no encontradas (ver <see cref="ReanalizarAsync"/>).</summary>
    public TimeSpan TopeParaPreguntar { get; set; } = TimeSpan.FromMinutes(TiempoParaPreguntar.Minutos);

    /// <summary>
    /// Analiza de nuevo una canción porque el usuario lo ha pedido. Las respuestas de los catálogos
    /// guardadas valen 30 días, también las que no traen nada: si con ellas la canción sale no
    /// encontrada, se vuelve a preguntar lo que tenga más de un día, por si se ha publicado después.
    ///
    /// Repetirlas todas alargaría «Reanalizar todo» en una biblioteca grande. Medido con el limitador
    /// de ApiClient: cada no encontrada son de 3 a 5 peticiones a Deezer (45 cada 5 s, unos 0,5 s por
    /// canción) y, si está marcado, otras tantas a iTunes (20 por minuto, de 9 a 15 s). Con 3.000
    /// serían unos 25 minutos, o de 7 a 12 horas; por eso las tiradas pasan un
    /// <paramref name="tiempo"/> y las canciones sueltas no.
    /// </summary>
    public async Task<ProcessResult> ReanalizarAsync(string filePath, ProcessOptions opts, TiempoParaPreguntar? tiempo = null, CancellationToken ct = default)
    {
        using var respuestas = Api.VigilarCache();
        var r = await Processor.ProcessAsync(filePath, isAcapella: false, opts, ct).ConfigureAwait(false);
        if (r.Found || r.Skip || r.CleanOnly || !respuestas.HuboViejas) return r;
        if (tiempo != null && tiempo.Queda <= TimeSpan.Zero) { tiempo.SinTurno++; return r; }

        Logger.Detail($"    {Path.GetFileName(filePath)}: no encontrada con respuestas guardadas hace más de un día; se vuelve a preguntar.");
        respuestas.SoloRecientes = true;
        var inicio = System.Diagnostics.Stopwatch.GetTimestamp();
        var otra = await Processor.ProcessAsync(filePath, isAcapella: false, opts, ct).ConfigureAwait(false);
        otra.SinIa = r.SinIa;   // en la repetición no se le pregunta: vale lo que pasó la primera vez
        if (tiempo != null)
        {
            // shortcut: el tiempo se lo llevan las primeras de la lista; repetir la tirada el mismo día
            // sigue por las siguientes, y el estado lo dice (Aviso). Si no basta, ordenar antes por las
            // añadidas hace poco.
            tiempo.Queda -= System.Diagnostics.Stopwatch.GetElapsedTime(inicio);
            if (tiempo.Queda <= TimeSpan.Zero)
                Logger.Detail("    Se ha agotado el tiempo de esta tirada para volver a preguntar por las no encontradas; las demás usan las respuestas guardadas.");
        }
        // Si la red falla en la repetición, vale lo que se sabía.
        return otra.Found || !otra.IncompletoPorLaRed ? otra : r;
    }

    /// <summary>
    /// Procesa un archivo usando la caché de análisis (si <paramref name="force"/>, la ignora y
    /// recalcula; ver <see cref="ReanalizarAsync"/>, que explica <paramref name="tiempo"/>).
    /// </summary>
    public async Task<ProcessResult> AnalyzeCachedAsync(string filePath, ProcessOptions opts, string sig, bool force, CancellationToken ct = default, TiempoParaPreguntar? tiempo = null)
    {
        if (!force)
        {
            var cached = DeLaCache(filePath, opts, sig);
            if (cached != null) return cached;
        }
        var r = force
            ? await ReanalizarAsync(filePath, opts, tiempo, ct).ConfigureAwait(false)
            : await Processor.ProcessAsync(filePath, isAcapella: false, opts, ct).ConfigureAwait(false);
        if (!SeGuardaEnCache(r, r.FallosDeRed))
        {
            Logger.Detail($"    {Path.GetFileName(filePath)}: no encontrada con {r.FallosDeRed} fallo(s) de red; no se guarda, se volverá a buscar.");
            return r;
        }
        Analysis.Set(filePath, sig, r);
        AnotarLetraDelCatalogo(filePath, r);   // C14 (equipo catalogo_bandeja)
        return r;
    }

    /// <summary>
    /// ¿Se guarda este resultado en la caché de análisis? Un «no encontrada» al que le fallaron
    /// peticiones (sin conexión, tiempo agotado, 503, cuota agotada) no dice nada de la canción: no
    /// se pudo preguntar. Guardarlo la dejaba como no encontrada para siempre, porque «Analizar» no
    /// vuelve a mirar lo que ya está en la caché (hallazgo C8). Visto en los registros: 98 respuestas
    /// «musicbrainz.org HTTP 503» y 23 «se abandona tras 2 intentos», todas en canciones que acabaron
    /// guardadas como no encontradas.
    /// </summary>
    internal static bool SeGuardaEnCache(ProcessResult r, int fallosDeRed)
        => r.Found || r.Skip || r.CleanOnly || fallosDeRed == 0;

    /// <summary>Progreso dentro de la canción en curso (fase, 0..1) para la barra secundaria.</summary>
    public IProgress<(string Phase, double Fraction)>? StepProgress
    {
        get => Processor.StepProgress;
        set => Processor.StepProgress = value;
    }

    public void ClearAnalysisCache() => Analysis.Clear();

    // --- Servicios del diálogo "Reanalizar…" (los usan Enriquecer y No encontradas por igual) ---

    /// <summary>Coincidencias del catálogo para que el usuario elija a mano.</summary>
    public async Task<IReadOnlyList<Candidate>> FindCandidatesAsync(string artist, string title)
    {
        // Si el usuario tiene ambas fuentes apagadas se usa Deezer (no necesita clave) para poder listar.
        var dz = Config.UseDeezer || !Config.UseItunes;
        using var respuestas = Api.VigilarCache();
        using var red = Api.MedirFallos();
        respuestas.SoloRecientes = true;   // busca una canción concreta: que salga también lo publicado hace poco
        var lista = await Candidates.FindAsync(artist, title, dz, Config.UseItunes);
        if (!red.HuboFallos || !respuestas.HuboViejas) return lista;
        // Sin conexión, o con un catálogo caído, vale más lo guardado hace días que decir que no hay nada.
        respuestas.SoloRecientes = false;
        return await Candidates.FindAsync(artist, title, dz, Config.UseItunes);
    }

    /// <summary>Resuelve un enlace de Deezer/Spotify/Apple Music a la canción concreta.</summary>
    public Task<LinkResolver.Result> ResolveLinkAsync(string url)
        => Links.ResolveAsync(url, Config.SpotifyId, Config.SpotifySecret);

    /// <summary>
    /// Identifica por HUELLA ACÚSTICA (AcoustID): no depende del nombre del archivo, así que es la
    /// última bala para las pistas cuyo nombre no dice nada. Necesita la clave de AcoustID.
    /// </summary>
    public async Task<LinkResolver.Result> IdentifyByFingerprintAsync(string filePath)
    {
        var key = Config.AcoustIdKey;
        if (string.IsNullOrWhiteSpace(key))
            return new LinkResolver.Result(null, "Para identificar por huella hace falta tu clave de AcoustID (pestaña Ajustes).");
        try
        {
            var fp = await Task.Run(() => Fingerprint.GetAsync(filePath, Http)).ConfigureAwait(false);
            if (fp is not FingerprintResult f || f.Fingerprint.Length == 0)
                return new LinkResolver.Result(null, "No se pudo calcular la huella de este archivo.");

            var (hit, error, _) = await AcoustId.LookupAsync(f.Duration, f.Fingerprint, key).ConfigureAwait(false);
            if (error.Length > 0) return new LinkResolver.Result(null, error + ".");
            if (hit == null)
                return new LinkResolver.Result(null, "La huella no coincide con ninguna canción conocida.");

            return new LinkResolver.Result(
                new Candidate("AcoustID", hit.Artist, hit.Title, hit.Album, hit.Year, (int)f.Duration), "");
        }
        catch (Exception e) { return new LinkResolver.Result(null, "Error al identificar por huella: " + e.Message); }
    }

    /// <summary>
    /// Suelta el archivo que esté sonando. OBLIGATORIO antes de escribir tags o renombrar: el
    /// reproductor mantiene el archivo abierto y, si no, la escritura o el renombrado fallan.
    /// </summary>
    public void ReleaseAudio()
    {
        try { Preview.Stop(); } catch { }
    }

    /// <summary>Descarta una canción: la olvida del análisis y la excluye de futuras pasadas.</summary>
    public void IgnoreTrack(string filePath)
    {
        Analysis.Remove(filePath);
        Registrar("la caché de análisis", Analysis.Save());
        Ignored.Add(filePath);
        Registrar("las canciones descartadas", Ignored.Save());
    }

    /// <summary>
    /// Descarta VARIAS canciones de una vez. Igual que IgnoreTrack, pero guardando los dos ficheros
    /// una sola vez al final: descartar cincuenta filas seleccionadas no puede costar cien
    /// escrituras en disco.
    /// </summary>
    public void IgnoreTracks(IEnumerable<string> filePaths)
    {
        var n = 0;
        foreach (var p in filePaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            Analysis.Remove(p);
            Ignored.Add(p);
            n++;
        }
        if (n == 0) return;
        Registrar("la caché de análisis", Analysis.Save());
        Registrar("las canciones descartadas", Ignored.Save());
    }

    /// <summary>Vuelve a tener en cuenta todas las canciones descartadas.</summary>
    public void ClearIgnored() => Ignored.Clear();

    /// <summary>Vuelve a tener en cuenta SOLO las canciones indicadas.</summary>
    public void RestoreIgnored(IEnumerable<string> filePaths)
    {
        foreach (var p in filePaths) Ignored.Remove(p);
        Registrar("las canciones descartadas", Ignored.Save());
    }

    // --- Letra según el catálogo (C14, equipo catalogo_bandeja) ---
    //
    // Deezer dice si cada pista tiene letra explícita, y el análisis lo guarda en la caché. La columna
    // «Explícito», las estadísticas y la letra de la ficha (cuando el DJ no la ha indicado) lo usan a
    // través de ExplicitDetector, que solo mira en memoria: aquí se le da al arrancar y se le pone al
    // día con cada canción analizada. Visto en revisión: sin esto el dato no llegaba a ninguna parte.

    /// <summary>
    /// Todo lo que dice la caché de análisis. Solo al arrancar, recién cargada: recorre la caché entera.
    /// </summary>
    private void PonerLetraDelCatalogo()
    {
        try { Etiquetador.Core.Analysis.ExplicitDetector.PonerCatalogo(Analysis.LetraDelCatalogo()); }
        catch (Exception e) { Logger.Error("No se pudo leer la letra explícita guardada en la caché de análisis", e); }
    }

    /// <summary>Lo que acaba de decir el catálogo de una canción analizada (también para el nombre que tendrá al aplicarla).</summary>
    private static void AnotarLetraDelCatalogo(string ruta, ProcessResult r)
    {
        var primera = true;
        foreach (var p in AnalysisCache.RutasDeLaLetra(ruta, r))
        {
            Etiquetador.Core.Analysis.ExplicitDetector.AnotarCatalogo(p, r.Explicit, sustituir: primera);
            primera = false;
        }
    }

    // --- Sustituir desde la Bandeja (I14, equipo catalogo) ---

    /// <summary>
    /// Al arrancar: si la aplicación se cerró a mitad de una sustitución, la descarga se quedó con un
    /// nombre oculto («.beattag-sustituir-…») en la carpeta de la biblioteca, donde el escáner no la
    /// ve. Antes solo se recogía al analizar la bandeja; quien no volvía a ella no la encontraba. Se
    /// devuelve ahora a la bandeja y se dice en la ventana. En segundo plano (mover entre dos discos
    /// puede tardar), y sin coste en el caso de siempre: la carpeta de lo apuntado está vacía.
    /// </summary>
    internal void RecuperarSustitucionesCortadas()
    {
        var diario = SustitucionBandeja.CarpetaDiario(Paths.DataDir);
        if (!SustitucionBandeja.HayQueRecuperar(diario)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var avisos = SustitucionBandeja.Recuperar(diario);
                foreach (var a in avisos) Logger.Err("Bandeja: " + a);
                if (avisos.Count > 0) Avisos.Poner("bandeja:sustitucion-cortada", string.Join(" ", avisos));
            }
            catch (Exception e) { Logger.Error("No se pudo revisar si quedó alguna sustitución a medias", e); }
        });
    }

    private AlmacenSustituciones? _sustituciones;
    private readonly object _cerrojoSustituciones = new();

    /// <summary>
    /// Las sustituciones hechas desde la Bandeja, con lo que había de la copia antigua (ver
    /// <see cref="AlmacenSustituciones"/>). Se lee la primera vez que hace falta: casi siempre está
    /// vacío y no merece la pena retrasar el arranque. Con cerrojo: también lo usa
    /// <see cref="SeguirArchivo"/>, que llega desde los hilos de fondo de aplicar y deshacer.
    /// </summary>
    public AlmacenSustituciones Sustituciones
    {
        get
        {
            if (Volatile.Read(ref _sustituciones) is { } ya) return ya;
            lock (_cerrojoSustituciones)
            {
                if (_sustituciones != null) return _sustituciones;
                var leido = new AlmacenSustituciones(AlmacenSustituciones.RutaEn(Paths.DataDir));
                if (leido.AvisoCarga.Length > 0)
                {
                    Logger.Err(leido.AvisoCarga);
                    Avisos.Poner("carga:sustituciones", leido.AvisoCarga);
                }
                Volatile.Write(ref _sustituciones, leido);
                return leido;
            }
        }
    }

    /// <summary>
    /// Archivos que BeatTag acaba de mover o renombrar: el destino de las sustituciones hechas los
    /// sigue, y si es la descarga que deshacer devuelve a la bandeja, la sustitución queda deshecha
    /// (<see cref="AlmacenSustituciones.Seguir"/>). Solo se guarda si cambia algo, que es raro, y una vez.
    /// </summary>
    private void SeguirSustituciones(IReadOnlyCollection<(string Origen, string Destino)> movidas)
    {
        try
        {
            if (SeguirSustituciones(Sustituciones, movidas) is { } error)
                Registrar("las sustituciones de la bandeja", error);
        }
        catch (Exception e) { Logger.Error("No se pudo poner al día una sustitución de la bandeja tras mover su archivo", e); }
    }

    /// <summary>
    /// La regla de <see cref="SeguirSustituciones(IReadOnlyCollection{ValueTuple{string, string}})"/>, aparte para poder probarla sin
    /// el motor (que solo se construye sobre la carpeta de datos real de Documentos): el almacén sigue
    /// el traslado y, si ha cambiado algo, se guarda. Devuelve null si no había nada que seguir, o lo
    /// que devolvió el guardado ("" si fue bien).
    /// </summary>
    internal static string? SeguirSustituciones(AlmacenSustituciones almacen, IReadOnlyCollection<(string Origen, string Destino)> movidas)
        => almacen.Count > 0 && movidas.Count(m => almacen.Seguir(m.Origen, m.Destino)) > 0 ? almacen.Guardar() : null;

    /// <summary>
    /// En esas rutas ya no está el archivo que había, o se ha corregido a mano: se ha sustituido una copia,
    /// o una página la ha renombrado, movido o identificado (Enriquecer, Editor, Incompletas, No encontradas,
    /// renombrado del Asistente, Organizar por género, Bandeja, deshacer) o le ha corregido el artista
    /// (Limpiar packs). Lo calculado sobre ellas (una propuesta de Enriquecer con su casilla marcada, una fila
    /// de No encontradas) se hizo con lo de antes y ya no vale. Van la ruta de antes y la de después: en la de
    /// después pudo haber otra canción, y su propuesta se le aplicaría a la que llega. Llega en el hilo de la
    /// interfaz. Las enviadas a la papelera las avisa la biblioteca (<see cref="LibraryStore.Quitadas"/>).
    ///
    /// No avisan los lotes que solo cambian género, álbum, BPM, comentario o volumen: el archivo sigue en su
    /// sitio y la propuesta es de la misma canción. Retirarla solo obligaría a consultarla otra vez.
    /// </summary>
    public event Action<IReadOnlyCollection<string>>? ArchivosSustituidos;

    /// <summary>Lanza <see cref="ArchivosSustituidos"/>. Desde cualquier hilo y, tras un lote, una sola vez con todas las rutas.</summary>
    public void AvisarArchivosSustituidos(IReadOnlyCollection<string> rutas)
    {
        if (rutas.Count > 0) EnLaInterfaz(() => ArchivosSustituidos?.Invoke(rutas));
    }

    /// <summary>
    /// Con cada cambio de la biblioteca, mira si se ha deshecho alguna sustitución o si ha vuelto de
    /// la papelera la copia antigua de una deshecha, y devuelve a cada archivo su ficha y lo decidido
    /// sobre él. Va ANTES que <see cref="ReubicarFichas"/>: si no, esta seguiría la vuelta deshecha
    /// (destino → bandeja) y se llevaría a la descarga la ficha fusionada.
    ///
    /// En el hilo de la interfaz, pero sin nada pesado: sin sustituciones apuntadas no hace nada; con
    /// ellas, recorre una vez la lista de la biblioteca (sin tocar el disco) y solo mira en disco las
    /// pocas cuyo archivo ha dejado de estar (o ha vuelto a estar) en ella.
    /// </summary>
    internal void ConciliarSustituciones()
    {
        if (!Library.IsScanned) return;
        try
        {
            var almacen = Sustituciones;
            if (almacen.Count == 0) return;
            var vigilar = new HashSet<string>(almacen.RutasAVigilar(), StringComparer.OrdinalIgnoreCase);
            var presentes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in Library.Tracks)
                if (vigilar.Contains(t.FilePath)) presentes.Add(t.FilePath);

            var c = almacen.Conciliar(Fichas, presentes.Contains, SustitucionesBandeja.Tamano, DateTime.Now);
            if (!c.HayCambios) return;

            var decisiones = SustitucionesBandeja.Asentar(c, Applied, Ignored, Marks, AudioAceptadas,
                                                         (de, a) => SeguirArchivo(de, a, default));
            foreach (var texto in SustitucionesBandeja.TextosRegistro(c)) Logger.Detail(texto);
            Registrar("las sustituciones de la bandeja", almacen.Guardar());
            if (c.Deshechas.Count == 0 && c.Recuperadas.Count == 0) return;

            GuardarFichas();
            if (decisiones)
            {
                Registrar("las canciones aplicadas", Applied.Save());
                Registrar("las canciones descartadas", Ignored.Save());
                Registrar("las casillas «Aplicar»", Marks.Save());
                Registrar("los avisos aceptados de Comprobar audio", AudioAceptadas.Save());
            }
            // Las páginas recalculan con este mismo cambio de la biblioteca; el aviso les llega después.
            if (SynchronizationContext.Current is { } hilo) hilo.Post(_ => AvisarFichasCambiadas(), null);
            else AvisarFichasCambiadas();
        }
        catch (Exception e) { Logger.Error("Error al devolver las fichas de una sustitución deshecha de la bandeja", e); }
    }

    // --- P4 (tanda 4, equipo audio_medido): calidad real por espectro ---
    //
    // La caché de los cortes medidos (espectro.json) se carga la primera vez que hace falta y no en el
    // arranque: quien nunca abre esa función no paga nada. Sigue al archivo igual que la sonoridad
    // (SeguirArchivo y VolumenAjustado llaman a SeguirEspectro) y se guarda con las demás cachés de
    // audio (GuardarTodo y el reloj de 30 s).

    private readonly object _cerrojoEspectro = new();
    private EspectroScanner? _espectro;

    /// <summary>
    /// Solo para cargar la caché: que dos peticiones a la vez no la lean dos veces. Va aparte de
    /// <see cref="_cerrojoEspectro"/> porque la carga (leer y deserializar de 1,5 a 3 MB) tarda, y ese
    /// otro cerrojo lo toman SeguirEspectro y EspectroCargado, a los que llama el Editor y Volumen desde
    /// el hilo de la interfaz: con un solo cerrojo, un seguimiento que llegara justo durante la carga
    /// dejaba la ventana esperando a que terminase.
    /// </summary>
    private readonly object _cerrojoCargaEspectro = new();

    /// <summary>Medidas del espectro (calidad real) con su caché. Se carga al pedirla por primera vez.</summary>
    public EspectroScanner Espectro
    {
        get
        {
            if (EspectroCargado is { } ya) return ya;
            lock (_cerrojoCargaEspectro)
            {
                if (EspectroCargado is { } otraYa) return otraYa;   // la cargó otro mientras se esperaba
                var cargada = new EspectroScanner(EspectroScanner.RutaCache(Paths), Logger);   // fuera de _cerrojoEspectro
                lock (_cerrojoEspectro) _espectro = cargada;
                return cargada;
            }
        }
    }

    /// <summary>La caché del espectro si ya se cargó; null si nadie la ha pedido aún (no hay nada que guardar).</summary>
    private EspectroScanner? EspectroCargado { get { lock (_cerrojoEspectro) return _espectro; } }

    /// <summary>Seguimientos del espectro que esperan en la cola de las huellas (bajo <see cref="_cerrojoEspectro"/>).</summary>
    private int _espectroEnCola;

    /// <summary>
    /// La medida del espectro acompaña al archivo que la aplicación acaba de renombrar, etiquetar o
    /// ajustar de volumen: nada de eso cambia hasta dónde llega el audio. Se carga la caché si existe
    /// en disco, aunque nadie la haya pedido en esta sesión: si no, una medida guardada ayer se quedaría
    /// apuntando al nombre antiguo.
    ///
    /// Con la caché ya en memoria se sigue al momento. Sin cargar, cargarla es leer y deserializar de
    /// 1,5 a 3 MB, y el Editor y Volumen llaman desde el hilo de la interfaz: eso va a la cola serie de
    /// las huellas, que conserva el orden de los traslados y que GuardarTodo espera antes de guardar.
    /// Mientras quede alguno en esa cola, los siguientes van detrás para no adelantarlo (un A→B en
    /// cola y un B→C directo dejarían la medida en B).
    /// </summary>
    private void SeguirEspectro(string origen, string destino, SelloArchivo antes)
    {
        EspectroScanner? cache;
        lock (_cerrojoEspectro)
        {
            cache = _espectroEnCola == 0 ? _espectro : null;
            if (cache == null) _espectroEnCola++;
        }
        if (cache != null)
        {
            try { cache.Seguir(origen, destino, antes); }
            catch (Exception e) { Logger.Error($"No se pudo poner al día la calidad real de «{Path.GetFileName(destino)}»", e); }
            return;
        }
        EnColaDeHuellas(() =>
        {
            try
            {
                if (EspectroCargado != null || File.Exists(EspectroScanner.RutaCache(Paths)))
                    Espectro.Seguir(origen, destino, antes);
            }
            catch (Exception e) { Logger.Error($"No se pudo poner al día la calidad real de «{Path.GetFileName(destino)}»", e); }
            finally { lock (_cerrojoEspectro) _espectroEnCola--; }
        });
    }
}

/// <summary>
/// Lo que le queda a un «Reanalizar todo» para volver a preguntar a los catálogos por las canciones que
/// siguen sin encontrarse (ver <see cref="AppEngine.ReanalizarAsync"/>).
/// </summary>
public sealed class TiempoParaPreguntar
{
    public const int Minutos = 5;
    public required TimeSpan Queda { get; set; }

    /// <summary>Las que siguen sin encontrarse y se han quedado sin volver a preguntar.</summary>
    public int SinTurno { get; set; }

    /// <summary>Lo que se añade al estado final: sin ello, el usuario daría por buscadas las que faltan.</summary>
    public string Aviso => SinTurno == 0 ? ""
        : (SinTurno == 1 ? " 1 sin encontrar no se ha vuelto a consultar" : $" {SinTurno} sin encontrar no se han vuelto a consultar")
          + " por falta de tiempo: pulsa otra vez «Reanalizar todo» para seguir.";
}
