namespace Etiquetador.Core;

/// <summary>
/// Caché de escaneo: recuerda los tags/propiedades leídos de cada archivo, validados por
/// fecha de modificación + tamaño. En re-escaneos, los archivos que no han cambiado se sirven
/// de la caché sin volver a leerlos con TagLib (mucho más rápido). Se persiste en disco (JSON).
/// </summary>
public sealed class ScanCache
{
    /// <summary>Entrada de caché por archivo (M = mtime ticks, S = tamaño; resto = tags/audio).</summary>
    public sealed class Entry
    {
        public long M { get; set; }
        public long S { get; set; }
        public string? Ti { get; set; }
        public string? Ar { get; set; }
        public string? Al { get; set; }
        public string? Ge { get; set; }
        public uint Yr { get; set; }
        public uint Bp { get; set; }
        public string? Ke { get; set; }
        public int Du { get; set; }
        public int Br { get; set; }
        public int Sr { get; set; }
        public int Ch { get; set; }

        /// <summary>
        /// Un AIFF ya leído con el lector de cabecera (<see cref="LectorAiff"/>), saliera o no su
        /// frecuencia. Uno dañado, o que no es AIFF de verdad, sigue con frecuencia 0: sin esta marca
        /// se releía en cada escaneo y obligaba a reescribir entera la caché (15-20k entradas). Las
        /// guardadas antes de ese lector no la llevan, y esas sí se releen, una vez.
        /// En un OGG o un Opus, que ya se leyó su tonalidad (antes salía siempre vacía, ver
        /// <see cref="Pipeline.Tagging.SinAgrupar"/>): sin la marca y sin tonalidad, se relee una vez.
        /// Solo se escribe en esos formatos, para no engordar el archivo.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool La { get; set; }

        /// <summary>
        /// El BPM ya se leyó con <see cref="BpmEtiqueta"/>, sin la configuración regional. Solo se escribe
        /// cuando es 0 o pasa de <see cref="BpmAltoDudoso"/>, los valores que en una entrada anterior a
        /// ese lector pueden ser una etiqueta mal leída (ver <see cref="BpmDudoso"/>): esas no la llevan
        /// y se releen, una vez. Sin la marca, una canción sin BPM o con un tempo alto de verdad
        /// (speedcore) se releería en cada escaneo. En las demás no se escribe, para no engordar el archivo.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Bi { get; set; }

        /// <summary>
        /// Se leyó y no dio nada (ver <see cref="Vacia"/>): un archivo dañado. Las guardadas antes de
        /// distinguirlo de uno bloqueado por otro programa no la llevan, y esas se releen, una vez. Sin la
        /// marca, los dañados se releerían en cada escaneo y obligarían a reescribir entera la caché.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool Va { get; set; }
    }

    /// <summary>Una entrada sin nada: ni título, ni artista, ni duración, ni frecuencia.</summary>
    private static bool Vacia(Entry e) => e.Du == 0 && e.Sr == 0 && string.IsNullOrEmpty(e.Ti) && string.IsNullOrEmpty(e.Ar);

    /// <summary>
    /// Por encima de esto, un BPM guardado sin <see cref="Entry.Bi"/> no se da por bueno sin releerlo: un
    /// tempo real casi nunca pasa de 250, y uno con un decimal mal leído (ver <see cref="BpmDudoso"/>) sí,
    /// en cuanto el tempo supera los 25 BPM. El alto de verdad se relee una sola vez y queda marcado.
    /// </summary>
    private const uint BpmAltoDudoso = 250;

    /// <summary>
    /// Un BPM guardado antes del lector invariable que puede ser una etiqueta mal leída: se relee una vez
    /// (ver Read) y al arrancar no se enseña.
    ///
    /// POR QUÉ. TagLib leía el texto del BPM a su manera. MEDIDO con TagLib 2.3.0 y «95.5», «95,5» y
    /// «102.000000» en 12 culturas:
    /// - ID3v2 y APE, con la configuración regional. Si el decimal de la etiqueta era el separador de
    ///   miles del sistema (el punto en es-ES, de-DE, it-IT o pt-BR; la coma en en-US), lo multiplicaba:
    ///   «95.5» quedaba como 955 y «90.0» como 900, tempos habituales en reggaeton y dembow. Con dos o
    ///   más decimales pasaba de 999, pero con uno, un tempo de más de 25 y menos de 100 BPM daba entre
    ///   251 y 999. Y si no le valía ni como decimal ni como miles (el punto en fr-FR o ru-RU, la coma
    ///   en de-CH), daba 0.
    /// - Xiph (FLAC, OGG, Opus), con la cultura invariable: «95,5» daba 0 con cualquier configuración.
    /// - El BPM de texto de WMA: con cualquier decimal daba 0.
    /// Un 0 no se distingue de una canción sin BPM, así que se relee toda entrada con 0 sin la marca.
    /// MEDIDO en una biblioteca real (14.477 entradas): 389 con 0, que se releen una vez (unos 10 s, a
    /// los 25 ms por archivo que costó releerla entera); ninguna entre 251 y 999, y 3 por encima de 999.
    /// </summary>
    private static bool BpmDudoso(Entry e) => !e.Bi && (e.Bp == 0 || e.Bp > BpmAltoDudoso);

    private static bool EsOgg(string ruta) => Path.GetExtension(ruta).ToLowerInvariant() is ".ogg" or ".opus";

    private readonly string _file;
    private Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    // Organizar por género mueve archivos desde un hilo de fondo (Mover) mientras la biblioteca puede
    // estar leyendo o guardando la caché en otro: todo lo que toca el mapa pasa por aquí.
    private readonly object _cerrojo = new();

    public ScanCache(string file)
    {
        _file = file;
        Load();
    }

    /// <summary>La canción de una entrada. Un BPM que puede estar mal leído (ver <see cref="BpmDudoso"/>) no se enseña.</summary>
    private static Track Pista(string path, Entry e) => new()
    {
        FilePath = path,
        Title = e.Ti, Artist = e.Ar, Album = e.Al, Genre = e.Ge,
        Year = e.Yr, Bpm = BpmDudoso(e) ? 0 : e.Bp, Key = e.Ke, DurationSeconds = e.Du,
        Bitrate = e.Br, SampleRate = e.Sr, Channels = e.Ch,
    };

    /// <summary>
    /// Devuelve el Track del archivo, desde caché si coincide fecha+tamaño; si no, lo lee y cachea.
    ///
    /// Si no se ha podido abrir (lo tiene otro programa, o el disco se ha desconectado), no se guarda nada
    /// y se devuelve lo que hubiera: el siguiente escaneo lo vuelve a intentar. Antes se guardaba vacío con
    /// la fecha y el tamaño buenos, y la canción seguía sin artista ni duración hasta que el archivo
    /// cambiase; también encima de una entrada buena que solo se releía por el BPM.
    /// </summary>
    public Track Read(string path)
    {
        var (m, s) = EnDisco(path);

        // Un AIFF guardado sin frecuencia y sin la marca del lector de cabecera es uno que TagLib no pudo
        // abrir (un AIFF-C de macOS) antes de que el escáner supiera leer su cabecera: se vuelve a leer
        // en lugar de seguir vacío. Con la marca ya se intentó, y releerlo no daría otra cosa.
        // Un BPM de 0 o de más de 250 sin la marca del lector invariable puede ser una etiqueta que TagLib
        // leyó mal («102.000000» quedaba como 102.000.000, y «95.5» como 955 o como 0; ver BpmDudoso):
        // se relee una vez y la entrada se corrige, o se marca si el BPM era bueno.
        Entry? e;
        lock (_cerrojo) _map.TryGetValue(path, out e);
        if (e != null && e.M == m && e.S == s && !(e.Sr == 0 && !e.La && LectorAiff.EsAiff(path))
            && !(string.IsNullOrEmpty(e.Ke) && !e.La && EsOgg(path)) && !BpmDudoso(e) && !(Vacia(e) && !e.Va))
            return Pista(path, e);

        // Leer el archivo, fuera del cerrojo: es lo que tarda.
        var t = LibraryScanner.ReadTrack(path, out var pasajero);
        if (pasajero) return e != null ? Pista(path, e) : t;
        var nueva = new Entry
        {
            M = m, S = s, Ti = t.Title, Ar = t.Artist, Al = t.Album, Ge = t.Genre,
            Yr = t.Year, Bp = t.Bpm, Ke = t.Key, Du = t.DurationSeconds, Br = t.Bitrate, Sr = t.SampleRate, Ch = t.Channels,
            La = LectorAiff.EsAiff(path) || EsOgg(path),   // ReadTrack ya prueba el lector de cabecera con los AIFF
            Bi = t.Bpm == 0 || t.Bpm > BpmAltoDudoso,   // y el BPM con BpmEtiqueta: ya no hay que releerlo
        };
        nueva.Va = Vacia(nueva);
        lock (_cerrojo)
        {
            _map[path] = nueva;
            _dirty = true;
        }
        return t;
    }

    /// <summary>La fecha y el tamaño que tenía el archivo al leerlo, sin mirar el disco; null si no está en la caché.</summary>
    public (long M, long S)? Sello(string path)
    {
        lock (_cerrojo) return _map.TryGetValue(path, out var e) ? (e.M, e.S) : null;
    }

    /// <summary>La fecha y el tamaño con que se valida una entrada; (0, 0) si no se pueden saber.</summary>
    private static (long M, long S) EnDisco(string path)
    {
        try { var fi = new FileInfo(path); return (fi.LastWriteTimeUtc.Ticks, fi.Length); }
        catch { return (0, 0); }
    }

    /// <summary>
    /// Lo que puede cambiar la fecha de un archivo al moverlo a otro disco: FAT32 la guarda de dos en dos
    /// segundos y exFAT en centésimas, y son los formatos habituales de un USB para pinchar.
    /// </summary>
    private const long RedondeoDeFecha = 2 * TimeSpan.TicksPerSecond;

    /// <summary>
    /// Las canciones que alguien ha movido por fuera de la aplicación (con el Explorador o Finder): han
    /// desaparecido de las carpetas recorridas y han aparecido en otro sitio de ellas con el mismo nombre, el
    /// mismo tamaño y la misma fecha (ver <see cref="RedondeoDeFecha"/>). Su entrada pasa a la ruta nueva, y se
    /// devuelven para que las siga todo lo demás, con la fecha y el tamaño que tenían si la fecha ha cambiado.
    /// Hay que llamarlo con el recorrido hecho, ANTES de leer (así no se releen) y de podar.
    ///
    /// Solo las inequívocas: una sola desaparecida y una sola aparecida iguales. Una copia no cuenta, porque el
    /// original sigue ahí; tampoco una que quizá siga en un disco desconectado (ver <see cref="Rutas.YaNoExisten"/>).
    ///
    /// Si llega al sitio de otra con su mismo nombre, se mira también adónde ha ido esa: se archiva la versión
    /// antigua y se pone la nueva en su lugar. Va antes en la lista, para que lo suyo ya no esté cuando llegue lo
    /// de la nueva. Si no se puede saber cuál es, no se mueve ninguna de las dos.
    ///
    /// POR QUÉ. Todo lo que se sabe de una canción va por su ruta, y antes solo la seguía si la movía BeatTag.
    /// Repartir la música con el Explorador la hacía nueva: había que repetir su huella y su medida de volumen,
    /// Enriquecer volvía a proponer lo ya aplicado o descartado, su ficha dejaba de verse, y sin la ganancia
    /// aplicada el siguiente «Ajustar» podía volver a tocar lo mismo.
    /// </summary>
    /// <param name="vistas">Los archivos que hay ahora en las carpetas recorridas.</param>
    /// <param name="raices">Las carpetas recorridas de verdad.</param>
    public List<(string Origen, string Destino, (long M, long S)? Antes)> SeguirMovidas(ISet<string> vistas, IReadOnlyCollection<string> raices)
    {
        var parejas = new List<(string Origen, string Destino, (long M, long S)? Antes)>();
        var perdidas = new List<(string Ruta, long M, long S)>();
        var conEseNombre = new List<(string Ruta, (long M, long S)? Guardado)>();
        lock (_cerrojo)
        {
            foreach (var ruta in NoVistas(vistas, raices)) perdidas.Add((ruta, _map[ruta].M, _map[ruta].S));
            if (perdidas.Count == 0) return parejas;
            // El nombre, primero: solo se mira el disco de las que pueden casar.
            var nombres = perdidas.Select(p => Path.GetFileName(p.Ruta)).ToHashSet();
            foreach (var v in vistas.Where(v => nombres.Contains(Path.GetFileName(v))))
                conEseNombre.Add((v, _map.TryGetValue(v, out var e) ? (e.M, e.S) : null));
        }

        // Ha aparecido la que no estaba guardada, y también la que ha ocupado el sitio de otra con su mismo
        // nombre («Mover y reemplazar» la versión buena sobre la antigua): en el disco ya no es la guardada.
        var aparecidas = conEseNombre.Select(v => (v.Ruta, v.Guardado, Sello: EnDisco(v.Ruta)))
                                     .Where(v => v.Guardado != v.Sello).ToList();
        var porNombre = aparecidas.ToLookup(v => (Path.GetFileName(v.Ruta), v.Sello.S), v => (v.Ruta, v.Sello.M));
        (long M, long S, List<(string Ruta, long M)> Destinos) Buscar(string ruta, long m, long s)
            => (m, s, porNombre[(Path.GetFileName(ruta), s)].Where(a => a.Ruta != ruta && Math.Abs(a.M - m) <= RedondeoDeFecha).ToList());

        var candidatas = perdidas.ToDictionary(p => p.Ruta, p => Buscar(p.Ruta, p.M, p.S));
        var idas = Rutas.YaNoExisten(perdidas.Select(p => p.Ruta).Where(r => candidatas[r].Destinos.Count > 0), raices);
        var origenes = idas.ToDictionary(r => r, r => candidatas[r]);
        foreach (var (ruta, guardado, _) in aparecidas)
            if (guardado is { } g && Buscar(ruta, g.M, g.S) is { Destinos.Count: > 0 } desalojada) origenes[ruta] = desalojada;

        var pretendidas = origenes.Values.SelectMany(o => o.Destinos).ToLookup(d => d.Ruta);
        foreach (var ida in idas)
        {
            // Con la que ocupaba el sitio al que llega, y así hasta uno que estuviera libre: todas o ninguna.
            var cadena = new List<(string Origen, string Destino, (long M, long S)? Antes)>();
            for (var ruta = ida; origenes.TryGetValue(ruta, out var o); ruta = o.Destinos[0].Ruta)
            {
                var (destino, m) = o.Destinos[0];
                if (o.Destinos.Count > 1 || pretendidas[destino].Count() > 1) { cadena.Clear(); break; }
                cadena.Insert(0, (ruta, destino, m == o.M ? null : (o.M, o.S)));
            }
            parejas.AddRange(cadena);
        }

        foreach (var (origen, destino, antes) in parejas)
        {
            Mover(origen, destino);
            if (antes is { } a) Retocar(destino, a.M, a.S);
        }
        return parejas;
    }

    /// <summary>
    /// Las guardadas dentro de esas carpetas que no están entre las <paramref name="vistas"/>: borradas, movidas,
    /// o de un enlace que ya no se recorre.
    /// </summary>
    public List<string> NoVistas(ISet<string> vistas, IReadOnlyCollection<string> raices)
    {
        lock (_cerrojo) return _map.Keys.Where(k => !vistas.Contains(k) && raices.Any(r => Rutas.EstaDentroDe(k, r))).ToList();
    }

    /// <summary>Hay una entrada para esta ruta, valga o no todavía.</summary>
    public bool Contiene(string ruta) { lock (_cerrojo) return _map.ContainsKey(ruta); }

    /// <summary>
    /// La entrada de un archivo que la aplicación acaba de mover (Organizar por género) pasa a su ruta
    /// nueva, con su fecha y su tamaño: mover un archivo dentro de la misma unidad no cambia ninguno de
    /// los dos, así que sigue valiendo. Devuelve si había entrada.
    ///
    /// POR QUÉ. Sin esto, el escaneo de después veía 10.896 archivos nuevos y volvía a leerlos con
    /// TagLib: MEDIDO en una biblioteca real, releerla entera costó 340.680 ms frente a 7.774 ms con la caché.
    /// </summary>
    public bool Mover(string origen, string destino)
    {
        if (string.Equals(origen, destino, StringComparison.Ordinal)) return false;
        lock (_cerrojo)
        {
            if (!_map.Remove(origen, out var e)) return false;
            _map[destino] = e;
            _dirty = true;
            return true;
        }
    }

    /// <summary>
    /// La aplicación acaba de escribir en el archivo algo que esta caché no guarda (el volumen, el comentario).
    /// Si la entrada valía justo antes (fecha y tamaño <paramref name="mAntes"/> y <paramref name="sAntes"/>), se le ponen
    /// los de ahora. Devuelve si la puso al día.
    /// </summary>
    public bool Retocar(string ruta, long mAntes, long sAntes)
    {
        var (m, s) = EnDisco(ruta);
        lock (_cerrojo)
        {
            if (m == 0 || !_map.TryGetValue(ruta, out var e) || e.M != mAntes || e.S != sAntes) return false;
            if (e.M == m && e.S == s) return true;
            e.M = m;
            e.S = s;
            _dirty = true;
            return true;
        }
    }

    /// <summary>
    /// Las canciones tal como quedaron guardadas, SIN ir al disco: ni se recorre la carpeta ni se
    /// mira la fecha de cada archivo. Es lo que permite abrir la aplicación con la biblioteca ya
    /// puesta y comprobar los cambios después, en segundo plano (hallazgo M12). MEDIDO en los
    /// registros: el escaneo de arranque costaba 7.774 ms con la caché y el disco de giro en frío,
    /// con todas las pestañas en gris mientras tanto.
    /// </summary>
    /// <param name="raizDe">
    /// A qué carpeta raíz pertenece cada ruta guardada, o null si a ninguna de las que cuentan: lo
    /// de fuera se queda en la caché pero no sale en la lista.
    /// </param>
    public List<Track> Guardadas(Func<string, string?> raizDe)
    {
        var lista = new List<Track>();
        lock (_cerrojo)
        {
            foreach (var (path, e) in _map)
            {
                var raiz = raizDe(path);
                if (raiz == null) continue;
                var t = Pista(path, e);
                t.Folder = raiz;
                lista.Add(t);
            }
        }
        return lista;
    }

    /// <summary>
    /// Elimina de la caché los archivos que ya no existen DENTRO de las carpetas escaneadas.
    ///
    /// Lo de fuera se conserva. Antes se borraba todo lo que no estuviera en el escaneo, y medido
    /// en una biblioteca real: al dejar la biblioteca un rato con otra carpeta, se tiraron las
    /// 15.000 entradas de la de siempre, y volver a añadirla costó 331 s releyendo cada archivo en
    /// vez de ~4 s. Tampoco se mira si el archivo existe: con un disco externo desconectado todo
    /// parecería borrado.
    /// </summary>
    public void Prune(ISet<string> livePaths, IReadOnlyCollection<string> raices)
    {
        lock (_cerrojo)
        {
            foreach (var k in NoVistas(livePaths, raices)) { _map.Remove(k); _dirty = true; }
        }
    }

    /// <summary>Vacía la caché en memoria Y borra el archivo (para "Vaciar caché" en caliente).</summary>
    public void Clear()
    {
        lock (_cerrojo)
        {
            _map.Clear();
            _dirty = false;
            try { if (File.Exists(_file)) File.Delete(_file); } catch { /* best-effort */ }
        }
    }

    /// <summary>"" si se cargó con normalidad; si no, qué pasó con el archivo (apartado por ilegible…).</summary>
    public string AvisoCarga { get; private set; } = "";

    // El archivo existe pero no se pudo leer ni apartar: no se guarda encima.
    private bool _noSobrescribir;

    /// <summary>
    /// Guarda si hubo cambios, de forma atómica (temporal + sustitución). scan-cache.json pesa unos
    /// 4 MB, y MEDIDO: releer la biblioteca sin caché costó 340.680 ms para 13.464 canciones frente
    /// a 7.774 ms con ella; un corte a media escritura no puede tirarla. Devuelve "" si fue bien o
    /// no había nada que guardar, o el motivo del fallo.
    /// </summary>
    public string Save()
    {
        lock (_cerrojo)
        {
            if (!_dirty) return "";
            if (_noSobrescribir && !Releer()) return AvisoCarga;
            var error = ArchivoDatos.EscribirJson(_file, _map);
            if (error.Length == 0) _dirty = false;
            return error;
        }
    }

    /// <summary>
    /// Si al arrancar el archivo no se pudo leer (bloqueado un momento), se vuelve a intentar al
    /// guardar y se junta lo guardado con lo de esta sesión, que manda. Antes no se reintentaba
    /// nunca y la caché de la sesión se perdía al cerrar (T10).
    /// </summary>
    private bool Releer()
    {
        var leido = ArchivoDatos.LeerJson<Dictionary<string, Entry>>(_file);
        AvisoCarga = leido.Aviso;
        if (leido.NoSobrescribir) return false;
        if (leido.Datos != null)
            foreach (var (ruta, entrada) in leido.Datos) _map.TryAdd(ruta, entrada);
        _noSobrescribir = false;
        return true;
    }

    private void Load()
    {
        // Una caché dañada se aparta como «.ilegible_fecha» en vez de ignorarse y pisarse.
        var leido = ArchivoDatos.LeerJson<Dictionary<string, Entry>>(_file);
        AvisoCarga = leido.Aviso;
        _noSobrescribir = leido.NoSobrescribir;
        if (leido.Datos != null) _map = new Dictionary<string, Entry>(leido.Datos, StringComparer.OrdinalIgnoreCase);
    }
}
