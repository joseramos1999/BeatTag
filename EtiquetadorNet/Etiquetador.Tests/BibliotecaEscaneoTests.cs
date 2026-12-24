using System.Collections.Specialized;
using Etiquetador.App.Services;
using Etiquetador.Core;

namespace Etiquetador.Tests;

/// <summary>
/// El escaneo de la biblioteca frente a lo que pasa MIENTRAS escanea (hallazgos M6, E5 y T5), las
/// carpetas que no están (M7) y el arranque sin bloquear (M12).
///
/// Visto en los registros: un primer escaneo real tardó 340.680 ms (25-09, 19:48). En ese rato la
/// pestaña Biblioteca seguía abierta, con «Vaciar carpetas», la ✕ y la casilla de cada carpeta y el
/// soltar carpetas activos. Al terminar se publicaba la lista que se había empezado a leer, sin
/// mirar si las carpetas seguían siendo las mismas.
/// </summary>
public class BibliotecaEscaneoTests : IDisposable
{
    private readonly string _raiz;
    private readonly string _a;
    private readonly string _b;

    public BibliotecaEscaneoTests()
    {
        _raiz = Mp3Fixture.NewTempDir();
        _a = Path.Combine(_raiz, "Acapellas");
        _b = Path.Combine(_raiz, "Hits Mashups TOP");
        Directory.CreateDirectory(_a);
        Directory.CreateDirectory(_b);
        Mp3Fixture.WriteMinMp3(Path.Combine(_a, "a1.mp3"));
        Mp3Fixture.WriteMinMp3(Path.Combine(_a, "a2.mp3"));
        Mp3Fixture.WriteMinMp3(Path.Combine(_b, "b1.mp3"));
    }

    public void Dispose() { try { Directory.Delete(_raiz, true); } catch { } }

    private string CacheFile => Path.Combine(_raiz, "scan.json");

    /// <summary>Un recorrido que se queda parado en la primera carpeta hasta que la prueba lo suelta.</summary>
    private sealed class Retenido
    {
        public readonly SemaphoreSlim Dentro = new(0);
        public readonly ManualResetEventSlim Soltar = new(false);
        public int Llamadas;
        private int _retenidas;

        public CarpetaRecorrida Recorrer(string root)
        {
            Interlocked.Increment(ref Llamadas);
            if (Interlocked.Increment(ref _retenidas) == 1)
            {
                Dentro.Release();
                Soltar.Wait(TimeSpan.FromSeconds(20));
            }
            return LibraryScanner.Recorrer(root);
        }

        public async Task EsperarDentroAsync()
            => Assert.True(await Dentro.WaitAsync(TimeSpan.FromSeconds(20)), "el escaneo no llegó a empezar");
    }

    private LibraryStore Montar(Func<string, CarpetaRecorrida>? recorrer, params string[] carpetas)
    {
        var config = new AppConfig { Folders = carpetas.ToList() };
        return new LibraryStore(config, () => { }, new ScanCache(CacheFile), recorrer);
    }

    private static async Task Terminar(Task t) => await t.WaitAsync(TimeSpan.FromSeconds(30));

    // --- Tocar las carpetas a mitad de escaneo (M6/E5/T5) ---

    [Fact]
    public async Task Desmarcar_una_carpeta_a_mitad_no_la_devuelve_al_terminar()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a, _b);
        var escaneo = store.ScanAsync();
        await r.EsperarDentroAsync();

        store.Folders.First(f => f.Path == _a).Enabled = false;   // «Acapellas», fuera
        r.Soltar.Set();
        await Terminar(escaneo);

        Assert.Single(store.Tracks);
        Assert.All(store.Tracks, t => Assert.Equal(_b, t.Folder));
        Assert.True(store.IsScanned);
    }

    [Fact]
    public async Task Quitar_una_carpeta_a_mitad_no_la_devuelve_al_terminar()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a, _b);
        var escaneo = store.ScanAsync();
        await r.EsperarDentroAsync();

        store.RemoveFolder(_a);
        r.Soltar.Set();
        await Terminar(escaneo);

        Assert.All(store.Tracks, t => Assert.Equal(_b, t.Folder));
    }

    // «Vaciar carpetas» a mitad: la tabla enseñaba miles de canciones con el estado «Añade una o
    // varias carpetas», y la aplicación entera se abría sobre ellas.
    [Fact]
    public async Task Vaciar_las_carpetas_a_mitad_deja_la_biblioteca_vacia_y_sin_preparar()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a, _b);
        var escaneo = store.ScanAsync();
        await r.EsperarDentroAsync();

        store.ClearFolders();
        r.Soltar.Set();
        await Terminar(escaneo);

        Assert.Empty(store.Tracks);
        Assert.False(store.IsScanned);
    }

    // Soltar una carpeta a mitad: la segunda llamada volvía al instante, la pestaña dejaba de estar
    // ocupada y se desbloqueaba toda la aplicación con el escaneo aún en marcha; al terminar, la
    // carpeta nueva se daba por escaneada sin sus canciones.
    [Fact]
    public async Task Soltar_una_carpeta_a_mitad_espera_al_escaneo_y_la_incluye()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a);
        var primero = store.ScanAsync();
        await r.EsperarDentroAsync();

        Assert.True(store.AddFolder(_b).Anadida);
        var delSoltado = store.ScanAsync();   // lo que hace LibraryView al soltar
        Assert.False(delSoltado.IsCompleted);  // no vuelve como si ya hubiera escaneado

        r.Soltar.Set();
        await Terminar(delSoltado);
        await Terminar(primero);

        Assert.Equal(3, store.Tracks.Count);
        Assert.Contains(store.Tracks, t => t.Folder == _b);
        Assert.True(store.IsScanned);
        Assert.False(store.IsScanning);
    }

    [Fact]
    public async Task Marcar_una_carpeta_a_mitad_del_primer_escaneo_la_incluye()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a, _b);
        store.Folders.First(f => f.Path == _b).Enabled = false;
        var escaneo = store.ScanAsync();
        await r.EsperarDentroAsync();

        store.Folders.First(f => f.Path == _b).Enabled = true;
        r.Soltar.Set();
        await Terminar(escaneo);

        Assert.Equal(3, store.Tracks.Count);
        Assert.True(store.IsScanned);
    }

    // Quien pide escanear mientras se escanea (tras renombrar desde otra pestaña, por ejemplo)
    // necesita un escaneo que empiece después de su petición: el que estaba en marcha pudo pasar
    // por sus archivos antes del cambio.
    [Fact]
    public async Task Pedir_escanear_mientras_se_escanea_da_otra_vuelta()
    {
        var r = new Retenido();
        var store = Montar(r.Recorrer, _a);
        var primero = store.ScanAsync();
        await r.EsperarDentroAsync();

        var segundo = store.ScanAsync();
        r.Soltar.Set();
        await Terminar(segundo);

        Assert.Same(primero, segundo);
        Assert.Equal(2, r.Llamadas);   // dos vueltas sobre la única carpeta
    }

    // --- Carpetas que no están (M7) ---

    // El disco externo desconectado: antes el escaneo devolvía 0 canciones, podaba su caché y daba
    // la biblioteca por escaneada.
    [Fact]
    public async Task Una_carpeta_desconectada_conserva_sus_canciones_y_su_cache()
    {
        var externo = Path.Combine(_raiz, "USB");
        Directory.CreateDirectory(externo);
        Mp3Fixture.WriteMinMp3(Path.Combine(externo, "u1.mp3"));
        var store = Montar(null, _a, externo);
        await store.ScanAsync();
        Assert.Equal(3, store.Tracks.Count);

        Directory.Move(externo, externo + "_desenchufado");   // se desconecta el disco
        await store.ScanAsync();

        Assert.Equal(3, store.Tracks.Count);                  // sus canciones siguen
        Assert.True(store.IsScanned);
        var caida = Assert.Single(store.NoDisponibles);
        Assert.Equal(externo, caida.Raiz);
        Assert.Equal(1, caida.Conservadas);
        Assert.Contains("USB", store.AvisoNoDisponibles());

        // Y su caché no se ha podado: al volver a conectarlo no hay que releer todo.
        var cache = new ScanCache(CacheFile);
        Assert.Single(cache.Guardadas(p => Etiquetador.Core.Rutas.EstaDentroDe(p, externo) ? externo : null));
    }

    [Fact]
    public async Task Si_no_llega_nada_porque_no_hay_carpetas_disponibles_no_se_da_por_escaneada()
    {
        var store = Montar(null, Path.Combine(_raiz, "no-conectado"));

        await store.ScanAsync();

        Assert.Empty(store.Tracks);
        Assert.False(store.IsScanned);
        Assert.Single(store.NoDisponibles);
    }

    [Fact]
    public async Task Cuando_vuelve_a_estar_disponible_el_aviso_desaparece()
    {
        var externo = Path.Combine(_raiz, "USB");
        var store = Montar(null, _a, externo);
        await store.ScanAsync();
        Assert.Single(store.NoDisponibles);

        Directory.CreateDirectory(externo);
        Mp3Fixture.WriteMinMp3(Path.Combine(externo, "u1.mp3"));
        await store.ScanAsync();

        Assert.Empty(store.NoDisponibles);
        Assert.Equal("", store.AvisoNoDisponibles());
        Assert.Equal(3, store.Tracks.Count);
    }

    // Una carpeta de la biblioteca con un enlace a otra que también está en la lista.
    [Fact]
    public async Task Un_enlace_a_otra_carpeta_de_la_lista_no_repite_sus_canciones()
    {
        LibraryScannerTests.EnlazarCarpeta(Path.Combine(_a, "Los mashups"), _b);
        var store = Montar(null, _a, _b);

        await store.ScanAsync();

        Assert.Equal(3, store.Tracks.Count);
        Assert.Equal(_b, store.Tracks.Single(t => t.FileName == "b1.mp3").Folder);
    }

    // Dos rutas para el mismo archivo son dos copias para Duplicados, y enviar una a la papelera se lleva el
    // único que hay. Ninguna de estas disposiciones se ve mirando los enlaces de una sola carpeta.
    [Theory]
    [InlineData("dos carpetas de la lista con un enlace al mismo sitio de fuera")]
    [InlineData("un enlace a una carpeta que contiene otra de la lista")]
    [InlineData("dos enlaces, uno a una carpeta que contiene la del otro")]
    [InlineData("una carpeta de la lista que es un enlace a otra")]
    public async Task Una_cancion_a_la_que_se_llega_por_dos_rutas_entra_una_sola_vez(string caso)
    {
        // Sobre la ruta real: en macOS la carpeta temporal cuelga de un enlace (/var), y «Disco» no podría ser la
        // que no pasa por ninguno.
        var fuera = Path.Combine(Etiquetador.Core.Rutas.RutaReal(_raiz), "Disco");
        var house = Directory.CreateDirectory(Path.Combine(fuera, "House")).FullName;
        var y = Path.Combine(house, "y.mp3");
        Mp3Fixture.WriteMinMp3(y);
        var (carpetas, esperada) = (new[] { _a, _b }, "");
        switch (caso)
        {
            case "dos carpetas de la lista con un enlace al mismo sitio de fuera":
                LibraryScannerTests.EnlazarCarpeta(Path.Combine(_a, "Ext"), fuera);
                LibraryScannerTests.EnlazarCarpeta(Path.Combine(_b, "Ext"), fuera);
                esperada = Path.Combine(_a, "Ext", "House", "y.mp3");
                break;
            case "un enlace a una carpeta que contiene otra de la lista":
                LibraryScannerTests.EnlazarCarpeta(Path.Combine(_a, "Todo"), fuera);
                (carpetas, esperada) = (new[] { _a, house }, y);
                break;
            case "dos enlaces, uno a una carpeta que contiene la del otro":
                LibraryScannerTests.EnlazarCarpeta(Path.Combine(_a, "A House"), house);
                LibraryScannerTests.EnlazarCarpeta(Path.Combine(_a, "B Todo"), fuera);
                break;
            default:
                var enlace = Path.Combine(_raiz, "D");
                LibraryScannerTests.EnlazarCarpeta(enlace, fuera);
                (carpetas, esperada) = (new[] { _a, enlace, fuera }, y);
                break;
        }
        var store = Montar(null, carpetas);

        await store.ScanAsync();

        var unica = Assert.Single(store.Tracks, t => t.FileName == "y.mp3");
        if (esperada.Length > 0) Assert.Equal(esperada, unica.FilePath);   // la que no pasa por un enlace, o la primera
        Assert.Contains(store.Tracks, t => t.FileName == "a1.mp3");
        // Y al abrir la próxima vez, sin escanear entero: que una carpeta no tenga nada a su nombre no quiere decir que falte.
        var otra = Montar(null, carpetas);
        Assert.True(await otra.CargarDesdeCacheAsync());
        Assert.Equal(store.Tracks.Count, otra.Tracks.Count);
    }

    // El disco se desconecta con la lista de archivos ya hecha y las canciones a medio leer: se
    // publicaban vacías, sin aviso, y la caché buena se quedaba también vacía.
    [Fact]
    public async Task Si_el_disco_se_desconecta_mientras_se_lee_se_conserva_lo_de_antes()
    {
        var externo = Path.Combine(_raiz, "USB");
        Directory.CreateDirectory(externo);
        var u1 = Path.Combine(externo, "u1.mp3");
        Mp3Fixture.WriteMinMp3(u1);
        Mp3Fixture.SetTags(u1, "Provenza", "Karol G", null);
        var desconectar = false;
        CarpetaRecorrida Recorrer(string r)
        {
            var leida = LibraryScanner.Recorrer(r);
            if (desconectar && r == externo) Directory.Move(externo, externo + "_desenchufado");
            return leida;
        }
        var store = Montar(Recorrer, _a, externo);
        await store.ScanAsync();
        Assert.Equal("Provenza", store.Tracks.Single(t => t.FilePath == u1).Title);

        desconectar = true;
        await store.ScanAsync();

        Assert.Equal("Provenza", store.Tracks.Single(t => t.FilePath == u1).Title);
        Assert.Equal(externo, Assert.Single(store.NoDisponibles).Raiz);
        Assert.Equal(3, store.Tracks.Count);
        Assert.Equal("Provenza", new ScanCache(CacheFile).Guardadas(p => p == u1 ? externo : null).Single().Title);
    }

    // --- Arranque sin bloquear (M12) ---

    [Fact]
    public async Task Al_arrancar_se_publica_desde_la_cache_sin_tocar_el_disco()
    {
        await Montar(null, _a, _b).ScanAsync();   // la sesión anterior

        var llamadas = 0;
        var store = Montar(r => { llamadas++; return LibraryScanner.Recorrer(r); }, _a, _b);
        Assert.True(await store.CargarDesdeCacheAsync());

        Assert.Equal(3, store.Tracks.Count);
        Assert.True(store.IsScanned);
        Assert.Equal(0, llamadas);
        Assert.All(store.Tracks, t => Assert.False(string.IsNullOrEmpty(t.Folder)));
    }

    [Fact]
    public async Task Si_una_carpeta_no_tiene_nada_en_la_cache_se_escanea_como_siempre()
    {
        await Montar(null, _a).ScanAsync();   // «Hits Mashups TOP» no se había escaneado nunca

        var store = Montar(null, _a, _b);

        Assert.False(await store.CargarDesdeCacheAsync());
        Assert.Empty(store.Tracks);
        Assert.False(store.IsScanned);
    }

    // La carpeta de descargas ya repartida, o una borrada o en un disco sin conectar: no le falta nada a la
    // biblioteca, y cada arranque escaneaba entera con las demás pestañas en gris.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_carpeta_vacia_o_que_no_esta_no_obliga_a_escanear_al_arrancar(bool existe)
    {
        await Montar(null, _a).ScanAsync();
        var descargas = Path.Combine(_raiz, "Descargas");
        if (existe) Directory.CreateDirectory(descargas);

        var store = Montar(null, _a, descargas);

        Assert.True(await store.CargarDesdeCacheAsync());
        Assert.Equal(2, store.Tracks.Count);
        Assert.True(store.IsScanned);
    }

    // De antes de que no se pudieran añadir solapadas: las canciones de la de dentro van a nombre de la de fuera.
    [Fact]
    public async Task Una_carpeta_dentro_de_otra_no_obliga_a_escanear_al_arrancar()
    {
        var carpetas = new[] { _raiz, _a, _b };
        await Montar(null, carpetas).ScanAsync();

        var store = Montar(null, carpetas);

        Assert.True(await store.CargarDesdeCacheAsync());
        Assert.Equal(3, store.Tracks.Count);
    }

    // Mientras se mira el disco, el usuario añade otra carpeta: lo que se iba a publicar ya no es la biblioteca.
    [Fact]
    public async Task Si_las_carpetas_cambian_mientras_se_mira_el_disco_no_se_publica_lo_de_antes()
    {
        await Montar(null, _a).ScanAsync();
        LibraryStore store = null!;
        store = Montar(r => { store.AddFolder(_b); return LibraryScanner.Recorrer(r); }, _a, Path.Combine(_raiz, "Descargas"));

        Assert.False(await store.CargarDesdeCacheAsync());
        Assert.Empty(store.Tracks);
        Assert.False(store.IsScanned);
    }

    // Con todas vacías no hay nada que publicar: una biblioteca «escaneada» y sin canciones abriría la
    // aplicación entera sobre nada.
    [Fact]
    public async Task Si_no_hay_nada_en_la_cache_no_se_publica_una_biblioteca_vacia()
    {
        var descargas = Path.Combine(_raiz, "Descargas");
        Directory.CreateDirectory(descargas);

        var store = Montar(null, descargas);

        Assert.False(await store.CargarDesdeCacheAsync());
        Assert.False(store.IsScanned);
    }

    // Lo normal al arrancar: no ha cambiado nada. La comprobación no debe hacer recalcular todas
    // las pestañas ni cambiar las filas que ya se están viendo.
    [Fact]
    public async Task La_comprobacion_sin_cambios_no_molesta_a_las_pestanas()
    {
        await Montar(null, _a, _b).ScanAsync();
        var store = Montar(null, _a, _b);
        await store.CargarDesdeCacheAsync();
        var antes = store.Tracks.ToList();
        var avisos = 0;
        store.Changed += () => avisos++;

        await store.VerificarAsync();

        Assert.Equal(0, avisos);
        Assert.Equal(antes, store.Tracks.ToList());   // los mismos objetos: la selección se conserva
    }

    [Fact]
    public async Task La_comprobacion_aplica_solo_lo_que_ha_cambiado()
    {
        await Montar(null, _a, _b).ScanAsync();
        var store = Montar(null, _a, _b);
        await store.CargarDesdeCacheAsync();
        var b1 = store.Tracks.Single(t => t.FileName == "b1.mp3");
        File.Move(Path.Combine(_a, "a2.mp3"), Path.Combine(_a, "a2 (Intro).mp3"));   // renombrado fuera
        var avisos = 0;
        var cambiosDeLista = new List<NotifyCollectionChangedAction>();
        store.Changed += () => avisos++;
        store.Tracks.CollectionChanged += (_, e) => cambiosDeLista.Add(e.Action);

        await store.VerificarAsync();

        Assert.Equal(1, avisos);
        Assert.Contains(store.Tracks, t => t.FileName == "a2 (Intro).mp3");
        Assert.DoesNotContain(store.Tracks, t => t.FileName == "a2.mp3");
        Assert.Same(b1, store.Tracks.Single(t => t.FileName == "b1.mp3"));
        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, cambiosDeLista);   // dos cambios, en su sitio
    }

    // Tras renombrar unas canciones desde el Asistente se volvía a recorrer la biblioteca entera
    // (1-8 s en los registros). Releer solo lo tocado no pasa por las carpetas.
    [Fact]
    public async Task Refrescar_tras_un_renombrado_no_recorre_las_carpetas()
    {
        var recorridos = 0;
        var store = Montar(r => { recorridos++; return LibraryScanner.Recorrer(r); }, _a, _b);
        await store.ScanAsync();
        recorridos = 0;
        var b1 = store.Tracks.Single(t => t.FileName == "b1.mp3");
        var antes = Path.Combine(_a, "a1.mp3");
        var despues = Path.Combine(_a, "Bad Bunny - Tití Me Preguntó.mp3");
        File.Move(antes, despues);
        var avisos = 0;
        store.Changed += () => avisos++;

        await store.RefrescarAsync(new[] { antes, despues });

        Assert.Equal(0, recorridos);
        Assert.Equal(1, avisos);
        Assert.Equal(3, store.Tracks.Count);
        Assert.Contains(store.Tracks, t => t.FilePath == despues && t.Folder == _a);
        Assert.DoesNotContain(store.Tracks, t => t.FilePath == antes);
        Assert.Same(b1, store.Tracks.Single(t => t.FileName == "b1.mp3"));
    }

    [Fact]
    public async Task Refrescar_relee_las_etiquetas_que_se_acaban_de_escribir()
    {
        var store = Montar(null, _a);
        await store.ScanAsync();
        var ruta = Path.Combine(_a, "a2.mp3");
        Mp3Fixture.SetTags(ruta, "Provenza", "Karol G", null);

        await store.RefrescarAsync(new[] { ruta });

        var t = store.Tracks.Single(x => x.FilePath == ruta);
        Assert.Equal("Provenza", t.Title);
        Assert.Equal(2, store.Tracks.Count);
    }

    // Renombrar cambiando solo mayúsculas: en Windows las dos rutas son el mismo archivo, y la
    // canción tiene que quedar con el nombre nuevo, no con el de antes.
    [WindowsFact]
    public async Task Refrescar_un_cambio_solo_de_mayusculas_deja_el_nombre_nuevo()
    {
        var store = Montar(null, _a);
        await store.ScanAsync();
        var antes = Path.Combine(_a, "a1.mp3");
        var despues = Path.Combine(_a, "A1.mp3");
        File.Move(antes, despues);

        await store.RefrescarAsync(new[] { antes, despues });

        Assert.Contains(store.Tracks, t => string.Equals(t.FilePath, despues, StringComparison.Ordinal));
        Assert.Equal(2, store.Tracks.Count);
    }

    // Sin biblioteca escaneada no hay nada que poner al día: se escanea entera.
    [Fact]
    public async Task Refrescar_sin_escanear_hace_un_escaneo_completo()
    {
        var store = Montar(null, _a, _b);

        await store.RefrescarAsync(new[] { Path.Combine(_a, "a1.mp3") });

        Assert.True(store.IsScanned);
        Assert.Equal(3, store.Tracks.Count);
    }

    // Escanear de la forma de siempre sigue avisando aunque no cambie nada: hay pestañas que ponen
    // «Escaneando…» y esperan ese aviso para volver a su estado.
    [Fact]
    public async Task Escanear_avisa_siempre_aunque_no_haya_cambios()
    {
        var store = Montar(null, _a);
        await store.ScanAsync();
        var avisos = 0;
        store.Changed += () => avisos++;

        await store.ScanAsync();

        Assert.Equal(1, avisos);
    }

    // Antes se vaciaba la lista y se añadían las canciones una a una: 13.500 avisos a dos tablas
    // agrupadas en el hilo de la interfaz. Ahora una carga grande es un solo aviso.
    [Fact]
    public async Task Una_carga_grande_llega_a_las_tablas_de_una_sola_vez()
    {
        CarpetaRecorrida Falsa(string root) => new(
            Enumerable.Range(0, 450).Select(i => Path.Combine(root, $"Tema {i:000}.mp3")).ToList(), true, "");
        var store = Montar(Falsa, _a);
        var avisos = new List<NotifyCollectionChangedAction>();
        store.Tracks.CollectionChanged += (_, e) => avisos.Add(e.Action);

        await store.ScanAsync();

        Assert.Equal(450, store.Tracks.Count);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, avisos);
    }
}
