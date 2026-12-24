using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Providers;

namespace Etiquetador.Core.Ai;

public enum OrigenFiltro
{
    /// <summary>Lo ha encontrado una regla fija en lo que escribiste. Es lo fiable.</summary>
    Frase,
    /// <summary>Lo ha propuesto la IA y ha pasado las comprobaciones.</summary>
    Ia,
}

/// <summary>
/// Una condición sacada de la frase. <see cref="Descartado"/> dice por qué NO se usa; vacío si se usa.
/// Los descartados se enseñan igualmente: ver qué propuso la IA y por qué no se le hizo caso es lo
/// que permite fiarse de lo que sí se aceptó.
/// </summary>
public sealed record FiltroPropuesto(string Campo, string Valor, string Cita, OrigenFiltro Origen, string Descartado = "")
{
    public bool Valido => Descartado.Length == 0;

    public string NombreCampo => Campo switch
    {
        "genero" => "Género",
        "artista" => "Artista",
        "bpm" => "BPM",
        "anio" => "Años",
        "energia" => "Energía",
        "momento" => "Momento",
        "voz" => "Voz",
        "letra" => "Letra",
        "idioma" => "Idioma",
        _ => Campo,
    };
}

/// <summary>Los géneros y artistas que hay de verdad en la biblioteca, para no buscar lo que no existe.</summary>
public sealed class VocabularioBiblioteca
{
    /// <summary>Clave normalizada → nombre para mostrar. Solo géneros con varias canciones.</summary>
    private readonly Dictionary<string, string> _generos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _artistas = new(StringComparer.Ordinal);

    public VocabularioBiblioteca(IEnumerable<Track> canciones, int minimoPorGenero = 3)
    {
        var cuenta = new Dictionary<string, (string Nombre, int N)>(StringComparer.Ordinal);
        // Cómo lo escribe la biblioteca, si no es como el nombre unificado: «breaks» en la frase tiene que
        // encontrar el Breakbeat de una biblioteca etiquetada «Breaks».
        var comoSeEscribe = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in canciones)
        {
            var g = GenreNormalizer.Canonical(t.Genre);
            var k = Clave(g);
            if (k.Length > 0)
            {
                cuenta[k] = cuenta.TryGetValue(k, out var v) ? (v.Nombre, v.N + 1) : (g, 1);
                var escrito = Clave(SeparadorGeneros.Split(t.Genre!).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)));
                if (escrito.Length > 0 && escrito != k) comoSeEscribe.TryAdd(escrito, k);
            }

            foreach (var a in PartirArtistas(t.Artist))
            {
                var ka = Clave(a);
                // Nombres muy cortos coinciden con cualquier palabra de la frase («La», «DJ»).
                if (ka.Replace(" ", "").Length >= 4) _artistas.TryAdd(ka, a);
            }
        }
        foreach (var (k, v) in cuenta)
            if (v.N >= minimoPorGenero) _generos[k] = v.Nombre;
        foreach (var (escrito, k) in comoSeEscribe)
            if (_generos.TryGetValue(k, out var nombre)) _generos.TryAdd(escrito, nombre);
    }

    /// <summary>Los mismos separadores con los que <see cref="GenreNormalizer.Canonical"/> parte una lista de géneros.</summary>
    private static readonly Regex SeparadorGeneros = new(@"\s*[/;,|]\s*");

    private static IEnumerable<string> PartirArtistas(string? s)
        => string.IsNullOrWhiteSpace(s)
            ? Array.Empty<string>()
            : Regex.Split(s, @"\s*(?:;|,|&|/|\bfeat\.?\b|\bft\.?\b|\bx\b|\bvs\.?\b)\s*", RegexOptions.IgnoreCase)
                   .Select(x => x.Trim()).Where(x => x.Length > 0);

    /// <summary>Minúsculas, sin acentos ni signos, con las palabras separadas por un espacio.</summary>
    public static string Clave(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var d = TextUtils.RemoveDiacritics(s).ToLowerInvariant();
        return Regex.Replace(Regex.Replace(d, @"[^a-z0-9]+", " "), @"\s+", " ").Trim();
    }

    /// <summary>Contiene la frase entera como palabras sueltas, no como trozo de otra («rap» no está en «trapero»).</summary>
    public static bool ContienePalabras(string claveTexto, string claveBuscada)
        => claveBuscada.Length > 0 && (" " + claveTexto + " ").Contains(" " + claveBuscada + " ", StringComparison.Ordinal);

    /// <summary>Los géneros de la biblioteca que se nombran en el texto, los más largos primero («afro house» antes que «house»).</summary>
    public IReadOnlyList<string> GenerosEn(string texto)
    {
        var clave = Clave(texto);
        var hallados = new List<string>();
        var usado = clave;
        foreach (var (k, nombre) in _generos.OrderByDescending(g => g.Key.Length))
        {
            if (!ContienePalabras(usado, k)) continue;
            if (!hallados.Contains(nombre)) hallados.Add(nombre);   // «breaks breakbeat» es un solo género
            usado = (" " + usado + " ").Replace(" " + k + " ", " | ").Trim();   // «afro house» no cuenta además como «house»
        }
        return hallados;
    }

    /// <summary>Los artistas de la biblioteca que se nombran en el texto, los más largos primero.</summary>
    public IReadOnlyList<string> ArtistasEn(string texto)
    {
        var clave = Clave(texto);
        return _artistas.Where(a => ContienePalabras(clave, a.Key))
                        .OrderByDescending(a => a.Key.Length).Select(a => a.Value).Take(3).ToList();
    }

    /// <summary>Las claves de género y de artista que salen en el texto, las más largas primero.</summary>
    internal IReadOnlyList<string> ClavesEn(string clave)
        => _generos.Keys.Concat(_artistas.Keys).Where(k => ContienePalabras(clave, k)).OrderByDescending(k => k.Length).ToList();

    public string? Genero(string valor)
    {
        var k = Clave(GenreNormalizer.Canonical(valor));
        if (k.Length == 0) return null;
        if (_generos.TryGetValue(k, out var exacto)) return exacto;
        // «reggaeton latino» → «Reggaeton»: el género de la biblioteca contenido en lo propuesto.
        return _generos.Where(g => ContienePalabras(k, g.Key)).OrderByDescending(g => g.Key.Length)
                       .Select(g => g.Value).FirstOrDefault();
    }

    public string? Artista(string valor)
    {
        var k = Clave(valor);
        return k.Length > 0 && _artistas.TryGetValue(k, out var a) ? a : null;
    }
}

/// <summary>
/// «Bachata romántica para cerrar» → una colección inteligente.
///
/// MEDIDO ANTES DE DISEÑAR (llama3.2 3B, 8 peticiones reales): pidiéndole el JSON de filtros sin
/// más, el modelo rellenaba TODOS los campos aunque no se pidieran (a «reggaeton suave» le ponía
/// energía 8-9, idioma «LA» y años 2010-2020). Obligándole a citar las palabras que justifican cada
/// filtro mejoró mucho, pero seguía acertando la mitad: convertía «sin palabrotas» en
/// «instrumental», trataba a Bad Bunny como género y no veía «house» ni «techno».
///
/// Con llama3.1:8b y este mismo prompt la extracción es claramente mejor (género, voz, artista y
/// décadas bien citados); sus errores son otros (niveles de energía escritos con la palabra de la
/// frase), y también se corrigen aquí.
///
/// De ahí el diseño en dos capas:
///   1. <see cref="DesdeFrase"/>: reglas fijas para lo que se puede leer sin interpretar (BPM,
///      décadas, «sin palabrotas», momentos) y para los géneros y artistas que EXISTEN en la
///      biblioteca. Esto es lo fiable, y no necesita la IA.
///   2. <see cref="DesdeIa"/>: lo que la IA añade, solo si cita palabras que están de verdad en la
///      frase, con un valor válido, y con una cita que hable de lo que dice el filtro.
/// </summary>
public static class BusquedaIa
{
    private const RegexOptions IC = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public const string Sistema =
        "Extraes filtros de la peticion de un DJ. Para CADA filtro devuelves el valor y \"cita\": las palabras EXACTAS " +
        "de la peticion que lo justifican. Si ninguna palabra de la peticion lo justifica, NO incluyas ese filtro. " +
        "Es mejor devolver pocos filtros que inventar.\n" +
        "Filtros posibles: \"genero\" (string), \"artista\" (string), \"bpm_min\" (int), \"bpm_max\" (int), " +
        "\"energia\" (\"baja\",\"media\",\"alta\"), \"momento\" (\"apertura\",\"subida\",\"pico\",\"cierre\",\"after\"), " +
        "\"voz\" (\"vocal\",\"instrumental\"), \"letra\" (\"limpia\",\"explicita\"), \"idioma\" (ES, EN, PT, FR, IT), " +
        "\"anio_min\" (int), \"anio_max\" (int).\n" +
        "Formato: {\"filtros\":[{\"campo\":\"...\",\"valor\":...,\"cita\":\"...\"}]}\n" +
        "Ejemplo: peticion \"salsa en ingles para el cierre\" -> {\"filtros\":[{\"campo\":\"genero\",\"valor\":\"salsa\",\"cita\":\"salsa\"}," +
        "{\"campo\":\"idioma\",\"valor\":\"EN\",\"cita\":\"en ingles\"},{\"campo\":\"momento\",\"valor\":\"cierre\",\"cita\":\"para el cierre\"}]}";

    // --- Capa 1: reglas fijas ---

    private static readonly (Regex Re, string Valor)[] Momentos =
    {
        (new(@"\b(abrir|apertura|empezar|arrancar|warm\s*up|inicio de la (noche|sesion|fiesta))\b", IC), "apertura"),
        (new(@"\b(subida|ir subiendo|calentar)\b", IC), "subida"),
        (new(@"\b(pico|peak|hora punta|momento fuerte|lo mas alto|petar(lo|la)?|reventar(lo|la)?)\b", IC), "pico"),
        (new(@"\b(cerrar|cierre|acabar|terminar|despedir|final de la (noche|sesion|fiesta))\b", IC), "cierre"),
        (new(@"\b(after|afterhours?|madrugada)\b", IC), "after"),
    };

    private static readonly (Regex Re, string Valor)[] Idiomas =
    {
        (new(@"\b(en )?(espanol|castellano)(as|es|a)?\b", IC), "ES"),
        (new(@"\b(en )?ingles(as|es|a)?\b|\bin english\b", IC), "EN"),
        (new(@"\b(en )?portugues(as|es|a)?\b", IC), "PT"),
        (new(@"\b(en )?frances(as|es|a)?\b", IC), "FR"),
        (new(@"\b(en )?italian[oa]s?\b", IC), "IT"),
    };

    // Lo que niega («sin palabrotas», «no explícito», «sin voz») va aparte, más abajo.
    private static readonly Regex LetraLimpia = new(@"\b(limpi[ao]s?|clean|apt[ao]s? para (todos|todo el publico|ninos|familias)|para ninos)\b", IC);
    private static readonly Regex LetraExplicita = new(@"\b(explicit[ao]s?|dirty|con palabrotas)\b", IC);
    private static readonly Regex VozInstrumental = new(@"\binstrumental(es)?\b", IC);
    private static readonly Regex VozVocal = new(@"\b(vocal(es)?|con voz|cantad[ao]s?)\b", IC);
    private static readonly Regex EnergiaBaja = new(@"\b(suaves?|tranquil[ao]s?|relajad[ao]s?|chill|calmad[ao]s?)\b", IC);
    private static readonly Regex EnergiaAlta = new(@"\b(mucha energia|dur[ao]s?|potentes?|caner[ao]s?|intens[ao]s?|energetic[ao]s?|a tope)\b", IC);

    // --- Los números: BPM y años ---
    //
    // «Por encima de 130 bpm» daba 128-132, y «antes de los 90», 1990-1999. Se apartan antes de mirar qué
    // niega la frase, para que el «menos» de «menos de 90» no se lea como el de «todo menos». En su sitio
    // queda una marca: «#n0» es un valor o un rango cerrado; «~n0», un límite.

    private const string Valor = @"#n\d+", Limite = @"~n\d+";

    /// <summary>Detrás de un número, dice que cuenta otra cosa: «los 50 mejores», «los 30 minutos».</summary>
    private const string Cosas = "mejores|peores|primer[oa]s|ultim[oa]s|temas?|temazos|canciones|tracks?|exitos|hits|principales|minutos|anos|invitados|personas";

    /// <summary>Qué puede seguir a un BPM escrito sin «bpm» porque el otro ya lo lleva: «más de 120 bpm y menos de 130».</summary>
    private const string SinUnidad = @"(?= ,|$| (?:y|e|o|ni|para|con|sin|en|que|de los|min(?:imo)?|max(?:imo)?|menos|mas|hasta)\b)";

    // Rangos cerrados, con guion o con «a», «al», «y», «hasta» o «to» (ver Normalizar).
    private const string BpmRango =
        @"\b(?:(?:desde|entre) )?(?:(?<a>\d{2,3})(?: bpm)?(?:-| (?:al|a|y|hasta|to) )(?:los )?(?<b>\d{2,3}) bpm\b" +
        @"|los (?<a>\d{2,3})(?: bpm)? (?:a|y|hasta) los (?<b>\d{2,3}) bpm\b|(?<a>\d{2,3}) bpm (?:a|al|hasta) (?:los )?(?<b>\d{2,3})\b" + SinUnidad + ")" +
        @"|\bentre (?<a>\d{2,3})(?: bpm)? y (?<b>\d{2,3})\b(?! (?:" + Cosas + @")\b)";
    private const string BpmSuelto = @"\b(?<a>\d{2,3}) bpm\b";

    private const string Refuerzo = "(?: (?:mucho|demasiado|nada|nunca|jamas))?";   // «que no pase nunca de 128 bpm»
    private const string LimiteBpm =
        @"\b(?:(?<desde>(?:sin|no|nunca) baj(?:ar|e[ns]?)" + Refuerzo + @" (?:a|hasta)|(?:por )?(?:encima|arriba) de|(?<!\bpoco )mas (?:rapid[oa]s? |alla )?(?:de|que)|desde|al menos|por lo menos|como (?:minimo|poco)|min(?:imo)?(?: de)?|a partir de" +
        @"|(?:superior|mayor)(?:es)?(?: o igual(?:es)?)? (?:a|de|que)|(?:pas(?:ar(?:se|nos)?|e[ns]?|emos)|sub(?:ir|a[ns]?)|vayan?)" + Refuerzo + " de|(?:super|sobrepas|rebas)(?:ar|e[ns]?)" + Refuerzo + "|exced(?:er|an?)(?: de)?)" +
        @"|(?<hasta>(?:sin|no|nunca) (?:(?:lleg(?:ar|ue[ns]?)|sub(?:ir|a[ns]?))" + Refuerzo + " (?:a|hasta)|alcan(?:zar|cen?)" + Refuerzo + @")|(?:por )?(?:de|a)bajo de|(?<!\b(?:mas o|poco) )menos de|mas lent[oa]s? (?:de|que)|hasta|como (?:maximo|mucho)|a lo sumo" +
        @"|max(?:imo)?(?: de)?|(?<!\ba )(?:tope|limite)(?: (?:de|en))?|(?:inferior|menor)(?:es)?(?: o igual(?:es)?)? (?:a|de|que)|baj(?:ar|e[ns]?)" + Refuerzo + " de))" +
        @" (?:(?:(?:los|unos|a) )*(?<a>\d{2,3})(?<u> bpm)\b(?! (?:(?:a|al|hasta) \d|o (?:mas|menos)\b(?! (?:de|que) )|en adelante|(?:para|hacia) a(?:rriba|bajo)))|(?<a>\d{2,3})" + SinUnidad + ")" +
        @"|\b(?<a>\d{2,3})(?<u> bpm)? (?:(?<desde>o (?:mas|superior)(?! (?:de|que) )|en adelante|(?:para|hacia) arriba|(?:(?:de|como) )?min(?:imo)?(?! (?:de )?\d))" +
        @"|(?<hasta>o (?:menos|inferior)(?! (?:de|que) )|(?:para|hacia) abajo|(?:(?:de|como) )?max(?:imo)?(?! (?:de )?\d)|como mucho|a lo sumo|de tope))(?(u)|(?:(?<u> bpm)|" + SinUnidad + @"))\b";

    /// <summary>Un año («2010») o una década entera («los 90», «los 2000», «años 80»). Ver <see cref="LeerEpoca"/>.</summary>
    private const string Epoca = @"(?<epoca>(?:los |anos )+(?:\d0|(?:19|20)\d0)s?|(?:19|20)\d\ds?)\b";
    private const string NoEsEpoca = "(?! (?:bpm|" + Cosas + @")\b)";
    private const string AniosRango = @"\b(?:(?:desde|entre) )?" + Epoca + "(?:-| (?:(?<y>y)|al|a|hasta) )(?:el )?" + Epoca + NoEsEpoca;

    // Una o varias: «de los 80», «años 90», «1980s», «los 80 y los 90».
    private const string Decada =
        @"\b(?:los )?(?:anos )?(?<d>\d{2}|(?:19|20)\d0)s?\b" + NoEsEpoca +
        @"(?:(?:-| (?:, (?!los |anos ))?(?:(?:y|o|a|hasta) )?)(?:los )?(?:anos )?(?<d>\d0|(?:19|20)\d0)s?\b" + NoEsEpoca + ")*";

    private const string MasNuevo = "mas (?:nuev[oa]s?|modern[oa]s?|recientes?|actual(?:es)?)", MasViejo = "mas (?:antigu|viej)[oa]s?";
    private const string LimiteAnio =
        @"\b(?:(?<desde>a partir de|desde)|(?<despues>despues de|posterior(?:es)? a|mas alla de|pas(?:ar|en?) de|" + MasNuevo + " (?:de|que))" +
        "|(?<hasta>(?:(?:sin|no|nunca) lleg(?:ar|ue[ns]?) )?hasta)|(?<antes>antes de|baj(?:ar|en?) de|(?:anterior(?:es)?|previ[oa]s?) a|" + MasViejo + " (?:de|que)))l? (?:el )?(?:ano )?(?:(?:(?:principios|mediados|finales)|la decada) de )*" +
        Epoca + NoEsEpoca +
        @"|\b" + Epoca + " (?:(?<desde>en adelante|para aca|(?:para|hacia) (?:arriba|adelante)|hasta (?:hoy|ahora|la actualidad)|[oy] (?:despues|posterior(?:es)?|" + MasNuevo + "))" +
        "|(?<hasta>(?:para|hacia) atras|[oy] (?:antes|anterior(?:es)?|" + MasViejo + @")))\b";

    private static readonly Regex Numeros = new(string.Join("|", BpmRango, LimiteBpm, BpmSuelto, AniosRango, LimiteAnio, Decada), IC);

    /// <summary>
    /// Unos BPM o unos años de la frase. En un límite (<paramref name="EsMinimo"/> no es null), Min y Max
    /// son lo que valdría como mínimo y como máximo: una negación le da la vuelta.
    /// </summary>
    private sealed record Numero(string Campo, int Min, int Max, string Texto, bool? EsMinimo, bool Suelto = false);

    private static string ApartarNumeros(string frase, List<Numero> numeros)
        => Numeros.Replace(frase, m =>
        {
            if (LeerNumero(m, frase) is not { } n) return m.Value;
            numeros.Add(n);
            return $"{(n.EsMinimo is null ? "#" : "~")}n{numeros.Count - 1}";
        });

    private static string Restaurar(string frase, List<Numero> numeros)
        => Regex.Replace(frase, @"[#~]n(\d+)", m => numeros[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)].Texto);

    private static Numero? LeerNumero(Match m, string frase)
    {
        bool Hay(string grupo) => m.Groups[grupo].Success;
        bool? esMinimo = Hay("desde") || Hay("despues") ? true : Hay("hasta") || Hay("antes") ? false : null;
        if (Hay("a"))
        {
            if (esMinimo != null && !Hay("u") && !frase.Contains("bpm", StringComparison.Ordinal)) return null;
            var a = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
            var b = Hay("b") ? int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture) : a;
            if (!BpmValido(a) || !BpmValido(b)) return null;
            return esMinimo is null && !Hay("b")
                ? new("bpm", a - 2, a + 2, m.Value, null, Suelto: true)   // «a 128 bpm» admite el margen de un pitch pequeño
                : new("bpm", Math.Min(a, b), Math.Max(a, b), m.Value, esMinimo);
        }
        if (Hay("d"))
        {
            // Solo cuenta como década si la frase lo dice como década: «de los 80», «años 90», «1980s».
            if (!Regex.IsMatch(m.Value, @"\blos\b|\banos\b|\ds\b", IC)) return null;
            // «Los 50 más pinchados» o «los 50 clásicos del house» son cincuenta; «temas de los 90 más conocidos», la década.
            if (!frase[..m.Index].EndsWith("de ", StringComparison.Ordinal) && Regex.IsMatch(frase[(m.Index + m.Length)..], "^ (?:mas|[a-z]+s del?) ")) return null;
            var decadas = m.Groups["d"].Captures.Select(c => RangoDecada(c.Value)).OfType<string>().Select(Rango).ToList();
            return decadas.Count == 0 ? null : new("anio", decadas.Min(r => r.Item1), decadas.Max(r => r.Item2), m.Value, null);
        }
        var epocas = m.Groups["epoca"].Captures.Select(c => LeerEpoca(c.Value)).OfType<(int Inicio, int Fin)>().ToList();
        if (epocas.Count != m.Groups["epoca"].Captures.Count) return null;
        var (primera, ultima) = (epocas[0], epocas[^1]);
        // «Los 90 y 2000» son dos décadas; «de los 90 a 2000» acaba en ese año.
        if (Hay("y") && !m.Value.StartsWith("entre", StringComparison.Ordinal) && primera.Fin > primera.Inicio && RangoDecada($"{ultima.Inicio}") is { } d) ultima = Rango(d);
        if (esMinimo is null)
        {
            if (primera.Inicio > ultima.Inicio) (primera, ultima) = (ultima, primera);
            return new("anio", primera.Inicio, ultima.Fin, m.Value, null);
        }
        // «Desde» y «antes de» cortan donde empieza la década; «hasta» y «después de», donde acaba.
        return Hay("desde") || Hay("antes")
            ? new("anio", primera.Inicio, primera.Inicio - 1, m.Value, esMinimo)
            : new("anio", primera.Fin + 1, primera.Fin, m.Value, esMinimo);
    }

    // --- Lo que la frase niega ---
    //
    // «Latino sin reggaeton» daba una colección con Reggaeton, y «reggaeton no explícito», letra
    // explícita. Las colecciones no saben excluir: lo negado se deja sin poner, salvo si lo contrario
    // también es una condición («no explícito» es letra limpia, «sin vocales» es instrumental).
    // Ante la duda, negado: una condición que falta se ve; una al revés se da por buena.

    /// <summary>«No comercial» o «no muy conocidos» no dicen nada de lo que viene detrás.</summary>
    private const string Adjetivo = @"(?:(?:sean?|suenen?|es|son|(?:(?:me|se|nos) )?(?:haya[ns]?|he|has|ha|hemos|han)) )?(?:(?:muy|tan|demasiado) )?(?:comercial(?:es)?|(?!cantad|relajad|calmad|demasiad|relacionad|parecid|balad)[a-z]{3,}[ai]d[oa]s?)\b";

    private const string Quitar = "(?:evit|quit|descart|elimin|omit|ignor|ahorr|exclu)";

    /// <summary>
    /// «Quita las que no pasen de 120» no pide «hasta 120»: ese «no» no se cuenta. Sí en «no me pongas salsa
    /// que no soporto la bachata» y donde lo de delante no niega: «al menos que no pase de 125».
    /// </summary>
    private const string NoRepetido = @"(?:(?<!\b(?:(?<!\b(?:no|nunca|sin) (?:quiero )?)" + Quitar + @"(?!siv)[a-z]*|(?:no|nunca|jamas) (?:(?:me|nos) )?(?:quier|quer|pon|met|pinch|hay)[a-z]*(?! (?:mas que|solo|solamente|nada (?:como|mejor))\b))(?: (?!(?:y|e|o|ni)\b)[a-z]+){0,3} que " +
        @"|\b(?:sin|(?<!\b(?:mas o|al|por lo|a) )menos|salvo|excepto|fuera)(?: tod[oa]s?)?(?: l[oa]s?)?(?: temas?| canciones)? que )|(?=no (?:me|nos|quier|quer|soport|aguant)))";

    /// <summary>
    /// Niega lo que viene detrás. No niegan «más o menos», «al menos», «nada más que» (sí «nada más
    /// rápido que»), «no solo», «que no falte», «no quites», «no dejes fuera» ni «otra cosa que no sea».
    /// </summary>
    private const string Niega =
        @"(?:\b(?:sin(?! (?:duda|falta|problemas?|miedo|excepcion|embargo|parar|fin|pausas?|descanso|tregua|prisas?|complejos|(?:re)?mezclar|dejar|olvidar(?:me|nos|se)?|" + Quitar + @"[a-z]*)\b)|ni(?! (?:mas ni )?menos que )|ningun[oa]?|cero|(?<!\d )0(?! a )|salvo|excepto|exceptuando|(?<!\bsin )excepcion" +
        @"|(?<!\b(?:no|nunca|sin) (?:(?:me|te|se|nos|l[oa]s?|les?|quiero|queremos|hay que|hacen? falta) )*)" + Quitar + "(?:y?[aeo]|[ai]r|[iy]?endo|ando|[ai]d|y?[ae][ns])(?:me|nos|les?|l[oa]s?)?" +
        @"|odio|detesto|prohibid[oa]s?|hart[oa]s?|(?<!\bde |\b(?:no|nunca|sin) (?:[a-z]+ ){0,2}dej[a-z]+ )fuera|en (?:vez|lugar)|(?<=\bque )nadie|nadie(?= quiere )" +
        @"|nada(?! (?:como|mejor|igual|que no|menos que|" + Adjetivo + @")\b| mas (?!de |rapid|lent|viej|antigu|nuev|modern|recient|dur|suave|tranquil|potent|intens|caner|relajad))" +
        @"|(?<!\b(?:mas o|al|por lo|poco(?= menos de #)) )menos(?! (?:de \d|que ))" +
        @"|(?<!\b(?:nada|otra cosa) que )" + NoRepetido + @"(?:no|nunca|jamas|tampoco)(?! (?:(?:(?:quiero|sean?|es) )?(?:sol[oa]|solamente|unicamente|necesariamente)|se (?:algo|que)|stop|" + Adjetivo +
        @"|(?:[a-z]+ ){0,2}(?:otra cosa|mas que(?! \d)|nada (?:mas que|como|mejor|igual)|(?<!\bhacen? )falt(?:ar|en?|a)|olvid(?:ar|e[ns]?|o)|cans(?:an?|en?|o)|import(?:an?|e)|(?:dej|par)(?:ar|e[ns]?|o) de|dej[a-z]+ fuera|" + Quitar + @"[a-z]+))\b)) )";

    private const string Grado = @"(?:(?:muy|tan|mas(?! que)|demasiad[oa]s?|much[oa]s?|tant[oa]s?) )";

    private static string Alguna(params Regex[] reglas) => $"(?:{string.Join("|", reglas.Select(r => r.ToString()))})";
    private static readonly string Idioma = Alguna(Idiomas.Select(i => i.Re).ToArray());
    private static readonly string Cualidad = $"(?:{Idioma}|{Alguna(LetraLimpia, LetraExplicita, VozInstrumental, VozVocal, EnergiaBaja, EnergiaAlta)})";

    // «House sin remixes desde 2010» no es «hasta 2009»: solo enlazan con lo que es suyo («sin remixes explícitos»).
    private const string Ediciones = @"(?:version(?:es)?|remix(?:es)?|remezclas?|mashups?|edits?)\b";
    private const string Suyo = @" (?:del? [a-z]|explicit(?:as?|os)\b|dirty\b|(?:vocal|instrumental)es\b)";

    /// <summary>
    /// Lo que puede ir entre la negación y lo negado: «no quiero nada de…», «que no sea…», «sin temas en…».
    /// Los de «pide» alcanzan a todo lo que se diga detrás («no quiero canciones tristes de los 90»); los de
    /// «dice» hablan de la canción que se busca («que no lleve cortes, de los 90»).
    /// </summary>
    private static readonly string Enlace =
        @"(?:(?:el|la|los|las|lo|tan [a-z]+ como|un[oa]?s?(?: sol[oa])?|ningun[oa]?|nada|algo|tod[oa]s?|que|de|del|a|al|con|para|por|entre|me|te|se|nos|le|les" +
        @"|(?<pide>quiero|queremos|quier[ae]s?|quisiera|busc(?:o|amos)|necesit(?:o|amos)|pon(?:er|gas?|gan|gais|me)?|met(?:er|a[ns]?|ais)|pinch(?:ar|es|eis)|toqu?(?:ar|e[ns]?)|anad(?:ir|a[ns]?)|incluir|incluyas" +
        @"|hay|haya|haber|musica|temas?|cancion(?:es)?|tracks?|artistas?|cosas|estilo|rollo|hacen? falta" +
        $"|{Ediciones}(?={Suyo})|(?:exitos|hits|clasicos|temazos)(?={Suyo}| de #))" +
        @"|(?<dice>pinchen?|sean?|ser|es|son|est[ae]n?|suen[ae]n?|sonar|vay(?:a|an)|llev(?:ar|en?)|teng(?:a|an)|tener|contengan?|incluyan?|contar|gust(?:e|en|a|an)|interesan?|apetecen?|valen?|dig(?:a|an)" +
        @"|deb(?:a|e|en|eria|erian)|pued(?:a|e|en|an)|lleg(?:ar|ue[ns]?)|sub(?:ir|a[ns]?)|baj(?:ar|e[ns]?)|pas(?:ar|arse|en?)|caer en|abusar|(?:relacionad[oa]s?|ver) con|momento|caso|tempo|velocidad|ritmo|lenguaje|contenido)" +
        $"|letras?(?= (?:en|con|que|muy|tan|nada|{Cualidad}))) )*";
    private static readonly string EnlaceYGrado = $"(?:{Enlace}{Grado})*{Enlace}";

    /// <summary>Con qué empieza o acaba la sesión no dice nada de toda la colección: «no empezar a más de 110», «no cerrar con techno».</summary>
    private const string Arranque = "(?:abr|empe[cz]|empie[cz]|comen[cz]|comien[cz]|arran[cq]|cerr|cierr|acab|termin)[a-z]*(?: (?:la|el) (?:noche|sesion|fiesta|boda|set|pista))?";

    /// <summary>«Sin afro house» no puede acabar en House porque la biblioteca no tenga Afro House.</summary>
    private const string Estilo = @"(?:\b(?:afro|deep|hard|tech|latin|melodic|minimal|progressive|old school|acid|electro|euro|dark|funky|organic|tropical|future|tribal|jackin|bass|uk|g) )?";

    private const string Palabrotas = @"(?:con )?(?:explicit[ao]s?|dirty|palabrotas|groserias|tacos|insultos|palabras (?:feas|malsonantes))\b";
    private static readonly Regex SinPalabrotas = new(Niega + Enlace + Palabrotas, IC);

    // «Sin voz en inglés» o «sin voces femeninas» no es instrumental, ni «sin letra vulgar».
    private static readonly Regex SinVoz = new(
        Niega + Enlace + $@"(?:con )?(?:(?:voz|vocal|cantad[ao]s?|cantar)\b(?! (?:{Idioma}|(?:en|de|con) (?![#~])|muy |tan |femenin|masculin|infantil|robotic|agud|grave|ronc|rasgad|human))" +
        @"|(?:voces|vocales|letras?)(?=$| [,/]| (?:(?:de|con) )?[#~]| (?:y|e|o|u|ni|para|que|a)\b))", IC);
    private static readonly Regex NoInstrumental = new(Niega + Enlace + @"instrumental(?:es)?\b", IC);

    /// <summary>Uno o varios seguidos: «reggaeton, trap ni dembow». Una coma sola no basta: «sin reggaeton, house».</summary>
    private static string Lista(string termino)
    {
        const string articulo = "(?:(?:el|la|los|las|de|del|en|para|muy|tan) )*";
        // Atómico: sin esto, una lista larga de décadas prueba todas las formas de partirla y no acaba.
        return $"(?>{termino}(?:(?: , {articulo}{termino})*(?: ,)? (?:y|e|o|u|ni|/) {articulo}{termino})*)";
    }

    private static readonly string Negable = "(?:" + string.Join("|", new[]
    {
        Alguna(EnergiaBaja, EnergiaAlta), Alguna(Momentos.Select(m => m.Re).ToArray()), Idioma, Alguna(LetraLimpia, LetraExplicita), Palabrotas,
        $@"(?:{Alguna(VozInstrumental, VozVocal)}|vo(?:z|ces)\b)(?: {Idioma})?", Valor, @"(?:19|20)\d\d\b",
    }.Select(Lista)) + ")";

    /// <summary>La negación detrás: «reggaeton no, techno sí», «techno no quiero».</summary>
    private const string NoDetras =
        " (?:prohibid[oa]s?|fuera|ni (?:hablar|loc[oa]|[a-z]+rl[oa]s?|de (?:broma|cona|lejos))|nada(?: de nada)?|nadie (?:l[oa]s? )?(?:quier|bail|aguant|soport)[ae]n?|sobran?|" + Quitar + @"(?:y?[ae]|[ai]d|y?[ae]n)(?:me|nos)?l[oa]s?" +
        "|(?:no|nunca|jamas|tampoco)(?: (?:gracias|por favor|hacen? falta|(?:(?:l[oa]s?|me|nos|se|les?) )?(?:quiero|queremos|pong(?:as?|an)|metas|toca|procede|(?:gust|interes|peg|encaj|funcion|entr|mol|bail|soport|aguant)(?:an?|o)|(?:apetec|convenc|val|sirv)en?)(?: nada| nadie| (?:en|con)(?: (?!(?:y|pero) )[a-z]+){1,3})?))?)(?= ,|$| (?:y|pero) )";

    /// <summary>La frase con lo que niega tapado por «|», para que ninguna regla lo lea como pedido.</summary>
    private static string SinLoNegado(string frase, List<Numero> numeros, VocabularioBiblioteca voc)
    {
        static string DeLaLista(IEnumerable<string> claves)
            // «Drum & Bass», «Dr. Dre»: Normalizar deja una marca donde estaba el signo.
            => claves.Any() ? $@"\b(?:{string.Join("|", claves).Replace(" ", "(?: [,/])? ")})\b" : "(?!)";

        var claves = voc.ClavesEn(VocabularioBiblioteca.Clave(frase));
        var conocido = DeLaLista(claves);
        var conNegacion = DeLaLista(claves.Where(k => Regex.IsMatch(k, Niega, IC)));   // «Sin Bandera» es un artista
        // «Techno de más de 140 bpm», «techno que pase de 140 bpm».
        const string suNumero = $"(?: (?:(?:de|del|a|con|en|que(?: (?:no|nunca|se|sean?|son|est[ae]n?|vayan?|tengan?|a|de))*) )?(?:{Valor}|{Limite}))";
        var nombre = $"(?<nombre>{Lista($"{Estilo}{conocido}(?: {conocido})*(?: (?:que (?:sean?|suenen?|est[ae]n?) )?{Grado}*{Cualidad})*{suNumero}*")})";
        // Con una palabra que no está en Enlace («no escuches techno»). Si la sigue una preposición, lo de detrás se
        // pide: «sin cortes para cerrar». Con «pide», hasta cinco: «no quiero canciones tristes de techno».
        const string palabra = @"(?!(?:para|al?|en|de|del|con|desde|hasta|que|y|e|o|u|ni|por|entre|como|sino|solo|si)\b)[a-z]+";
        const string otra = palabra + @"(?! (?:para|en|de|del|con|desde|hasta|que|y|e|o|u|ni|por|entre|como|sino|solo|si)\b) ";
        // Lo que es de la palabra se va con ella: «sin baladas de Bad Bunny», «sin baladas en inglés». No en «que no
        // aburra de…» ni en «poco conocidos de…», que hablan de la canción que se busca, ni en «sin salir de…».
        var suyo = @"(?(ajeno)(?!)|(?:(?!salg|(?:ano|genero|titulo|caratula|bpm|letra|horas?|lejos)\b)" +
                   $@"{palabra}(?<![aei]r(?:se|nos|me)?) ){{1,2}}(?:(?:del?|(?<=\bcolabor[a-z]* )con) (?:el |la |los |las )?(?:{nombre}|(?<suelto>{Valor}))|en {Idioma}))";
        var otras = $"(?:{otra}){{1,2}}(?:{EnlaceYGrado}(?:{nombre}|{Cualidad}|(?(pide){Valor}|(?!)))|(?<suelto>{Valor}))" +
                    $@"|(?:{otra}{EnlaceYGrado})?(?:(?!(?:y|sino|solo|si|para|quiero|busco|pon|ponme|dame)\b)[a-z]+ ){{1,5}}" +
                    $"(?(pide)(?:{nombre}|{Cualidad}|(?<suelto>{Valor}|{Idioma}))|(?(dice){nombre}|(?!)))|{suyo}";

        return Regex.Replace(frase,
            $@"(?<artista>{conNegacion})|(?:{nombre}|{Negable})(?:{NoDetras}| no(?= (?:(?:el|la|los|en|de|con|para) )*(?:{conocido}|{Negable}) si\b))" +
            $@"|(?<arranque>{Niega}{Enlace}(?<!\bpara ){Arranque}(?: (?:con|en|a|por) (?:(?!(?:y|e|o|ni|sin|para|sino|solo|pero)\b)[a-z]+ ){{0,5}}?| {Grado}*(?={Cualidad}|~))(?:{nombre}|{Negable}|{Limite})(?<numero>{suNumero}*))" +
            $@"|(?>(?<ajeno>(?<=\bque )|(?=(?:menos|poc[oa]s?) (?!l[oa]s? )))?)(?:{Niega}|(?<!\b(?:un|poco a) )\bpoc[oa]s? (?!mas |menos |a poco )){EnlaceYGrado}(?:(?:{nombre}|{Negable})(?<numero>{suNumero}*)|(?<otras>{otras})(?<numero>{suNumero}*))",
            m =>
            {
                if (m.Groups["artista"].Success) return m.Value;
                bool nombrado = m.Groups["nombre"].Success, arranque = m.Groups["arranque"].Success, pide = m.Groups["pide"].Success;
                var numero = nombrado && !arranque ? Regex.Match(m.Value, $"{suNumero}*$").Value : m.Groups["numero"].Value;
                // «Latino sin reggaeton de los 90» pide los 90 de lo que va delante; «no quiero latino de los 90», no.
                var antes = frase[..m.Index].Replace(" , pero ", " pero ");
                antes = antes[(antes.LastIndexOf(',') + 1)..].Trim();
                bool Es(string negacion) => Regex.IsMatch(m.Value, $"^(?:{negacion}) ");
                var sin = Es("sin|poc[oa]s?") && (nombrado || !Es("sin (?:nada|algo|lo)"));
                // «House y nada duro a más de 130» empieza otra parte.
                if (!sin && Regex.IsMatch(antes, Es("nada|ni") ? @"\b(?:[yeo]|pero|todo)$" : @"\b(?:[yeo](?: que)?|todo)$")) antes = "";
                if (m.Groups["suelto"].Success) return sin && antes.Length > 0 ? m.Value : "|";

                bool hayDelante = Regex.IsMatch(antes, conocido, IC), que = antes.EndsWith(" que", StringComparison.Ordinal);
                var a = numero.StartsWith(" a ", StringComparison.Ordinal);   // «a 122 bpm» habla de la canción que se busca
                bool deLoAnterior;
                if ((nombrado || arranque) && sin)
                    // «House sin techno que pase de 140» habla del techno.
                    deLoAnterior = hayDelante && (a || !pide && !Regex.IsMatch(numero, "^ que (?!no )"));
                else if (nombrado || arranque)
                    // «Latino que no sea reggaeton desde 2010» habla del latino; «latino pero no reggaeton anterior a 2010», del reggaeton.
                    deLoAnterior = hayDelante && !pide && (numero.Contains('~')
                        ? que && !m.Value.Contains(" nada ", StringComparison.Ordinal) && Regex.IsMatch(Restaurar(numero, numeros), "^ (?:a |desde|hasta|m[ai][nx])")
                        : a || que);
                else if (m.Groups["otras"].Success)
                    deLoAnterior = sin && a;
                else
                    // «House no muy duro a menos de 122» habla del house, y «no explícito desde 2010» es letra limpia; «nada en inglés
                    // anterior a 2010» o «no me gusta lo duro a más de 130» hablan de lo que niegan.
                    deLoAnterior = !pide && (sin || Es("(?:no|ni|nada|menos)(?! (?:(?:(?!sea)[a-z]+ ){0,2}nada|l[oa]s?|en|con|de|me|nos) )")
                        && (hayDelante || Regex.IsMatch(antes, @"^(?!(?:en|para|por|con|que)\b).")
                            || Es("no") && (SinPalabrotas.IsMatch(m.Value) || SinVoz.IsMatch(m.Value) || NoInstrumental.IsMatch(m.Value))));
                return deLoAnterior ? "|" + numero : "|";
            }, IC);
    }

    private static readonly Regex LimiteNegado = new($@"{Niega}{EnlaceYGrado}(?:{Limite} o {EnlaceYGrado})*(?<!\bmucho de |\bse [a-z]+ mucho (?:a )?)$", IC);

    /// <summary>«Que no he pinchado desde 2020» dice cuándo se pinchó, no de qué año es la canción.</summary>
    private static readonly Regex SonoDesde = new(
        @"\b(?:(?:no|nunca) (?:[a-z]+ ){0,2}(?:(?:pinch|escuch|us|toc|pong)(?:o|an?)|suenan?)|sin (?:pinchar|poner|tocar|usar|escuchar|sonar)(?:l[oa]s?)?" +
        @"|(?:pinch|escuch|son|us|toc|compr|descarg)(?:ad[oa]s?|ando)|puest[oa]s?|poniendo|anadid[oa]s?)(?: (?:(?:en|por) )?[a-z]+(?: [a-z]+)?)? $", IC);

    /// <summary>
    /// Lo que piden juntos los BPM o los años de la frase; un cero es «sin límite». null si no dejan un
    /// solo rango: «menos de 100 o más de 130» no es de 100 a 130.
    /// </summary>
    private static (string Valor, string Cita)? RangoPedido(string campo, string pedido, List<Numero> numeros)
    {
        var marcas = Regex.Matches(pedido, @"[#~]n(\d+)").Select(m => (m, n: numeros[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]))
                          .Where(x => x.n.Campo == campo).ToLookup(x => x.n.EsMinimo != null);
        var (min, max) = (0, int.MaxValue);
        var citas = new List<string>();

        // Las décadas se suman («los 80, los 90 y los 2000»); de los BPM manda el primer rango o, si no hay, el primer valor.
        var valores = marcas[false].Select(x => x.n).ToList();
        if (campo == "bpm") valores = valores.OrderBy(v => v.Suelto).Take(1).ToList();
        if (valores.Count > 0)
        {
            (min, max) = (valores.Min(v => v.Min), valores.Max(v => v.Max));
            citas.AddRange(valores.Select(v => v.Texto.Trim()));
        }

        foreach (var (m, n) in marcas[true])
        {
            var esMinimo = n.EsMinimo == true;
            var antes = pedido[..m.Index];
            antes = antes[(antes.LastIndexOfAny([',', '|']) + 1)..];
            if (campo == "anio" && esMinimo && SonoDesde.IsMatch(antes)) continue;
            var negado = LimiteNegado.Match(antes);
            var despues = pedido[(m.Index + m.Length)..];
            // «Que no baje el ritmo a más de 120» habla del ritmo, no del límite.
            if (Regex.IsMatch(negado.Value, campo == "anio" ? @"\b(?:baj|sub)" : esMinimo ? @"\bbaj" : @"\bsub")) continue;
            // «No más de 128» es hasta 128.
            if (negado.Success || Regex.IsMatch(despues, "^" + NoDetras, IC)) esMinimo = !esMinimo;
            else if (Regex.IsMatch(despues, $"^ no (?!{Adjetivo}|{Ediciones}|(?:muy|tan|demasiado) )", IC)) continue;   // «más de 130 bpm no bailan ni locos»
            else if (Regex.IsMatch(antes, Niega, IC) && !Regex.IsMatch(antes, @"\bsin [a-z]+(?<![aei]r) a $"))   // «house sin cortes a más de 120 bpm»
            {
                // Una negación que no se sabe a qué va: no se pone, para no poner lo contrario.
                var otro = antes.LastIndexOf('~') + 1;
                if (otro == 0 || Regex.IsMatch(antes[otro..], Niega, IC)) continue;
                // Tras otro límite no se sabe si sigue («no baje de 120 y hasta 128», «no más de 128 y menos de 120»): pone el extremo que falta.
                if (min > 0 != max < int.MaxValue) esMinimo = min == 0;
            }
            if (esMinimo) min = Math.Max(min, n.Min); else max = Math.Min(max, n.Max);
            citas.Add((Restaurar(negado.Value, numeros) + n.Texto).Trim());
        }
        return citas.Count == 0 || min > max ? null : ($"{min}-{(max == int.MaxValue ? 0 : max)}", string.Join(", ", citas));
    }

    /// <summary>
    /// La frase como la leen las reglas: sin acentos ni signos, salvo el guion entre números («120-124 bpm»
    /// se leía como «124 bpm» suelto), las comas (« , »), que también valen por el punto y los demás signos
    /// que separan partes, y la barra (« / »), que une: «sin house/techno».
    /// </summary>
    private static string Normalizar(string peticion)
    {
        var t = TextUtils.RemoveDiacritics(peticion).ToLowerInvariant();
        t = Regex.Replace(t, @"(?<=\d)\s*[-–—/]\s*(?=\d)", "-");
        t = Regex.Replace(t, @"(?<=\d)\s*(?:de\s+)?bpms?\b", " bpm");
        t = Regex.Replace(t, @"(?<!\d\s?)\bbpm:?\s+(?:(?:de|a|entre)\s+)?(\d{2,3}(?:(?:-|\s+[ay]\s+)\d{2,3})?)\b(?! bpm)", "$1 bpm");
        t = Regex.Replace(Regex.Replace(t, "[>≥]", " mas de "), "[<≤]", " menos de ");
        t = Regex.Replace(t, @"(?<=\d|bpm)\s*\+(?!\s*\d)", " o mas ");
        t = Regex.Replace(t, @"\+\s*(?:de\s+)?(?=\d)", " mas de ");
        t = Regex.Replace(t, @"\s[-–—/]\s|[,;?!()\[\]\r\n]|:(?!\d)|(?<!\b(?:max|min|aprox))\.(?=\s|$)|\b(?=(?:pero|sino|aunque)\b)", " , ");
        t = Regex.Replace(t, "[/&+]", " / ");
        t = Regex.Replace(t, @"[^a-z0-9,/-]|(?<!\d)-|-(?!\d)", " ");
        return Regex.Replace(Regex.Replace(t, @"(?:\s*,)+", " ,"), @"\s+", " ").Trim();
    }

    /// <summary>La frase con los números apartados, y la misma con lo que niega tapado.</summary>
    private static (string Frase, string Pedido, List<Numero> Numeros) Leer(string peticion, VocabularioBiblioteca voc)
    {
        var numeros = new List<Numero>();
        var frase = ApartarNumeros(Normalizar(peticion), numeros);
        return (frase, SinLoNegado(frase, numeros, voc), numeros);
    }

    /// <summary>Lo que se puede leer en la frase sin interpretar nada.</summary>
    public static List<FiltroPropuesto> DesdeFrase(string peticion, VocabularioBiblioteca voc)
    {
        var res = new List<FiltroPropuesto>();
        var (frase, pedido, numeros) = Leer(peticion, voc);
        var texto = Restaurar(pedido, numeros);

        void Anadir(string campo, string valor, string cita) => res.Add(new FiltroPropuesto(campo, valor, cita.Trim(), OrigenFiltro.Frase));

        var generos = voc.GenerosEn(texto);
        if (generos.Count > 0) Anadir("genero", string.Join(", ", generos), string.Join(", ", generos).ToLowerInvariant());

        foreach (var a in voc.ArtistasEn(texto).Take(1)) Anadir("artista", a, a);

        foreach (var campo in new[] { "bpm", "anio" })
            if (RangoPedido(campo, pedido, numeros) is { } r) Anadir(campo, r.Valor, r.Cita);

        foreach (var (re, valor) in Momentos)
            if (re.Match(texto) is { Success: true } m) Anadir("momento", valor, m.Value);

        foreach (var (re, valor) in Idiomas)
            if (re.Match(texto) is { Success: true } m) { Anadir("idioma", valor, m.Value); break; }

        // De cada par, primero la negación, que se lee en la frase completa.
        void Par(string campo, params (Regex Re, string Texto, string Valor)[] reglas)
        {
            foreach (var (re, donde, valor) in reglas)
                if (re.Match(donde) is { Success: true } m) { Anadir(campo, valor, m.Value); return; }
        }
        Par("letra", (SinPalabrotas, frase, "limpia"), (LetraLimpia, texto, "limpia"), (LetraExplicita, texto, "explicita"));
        Par("voz", (SinVoz, frase, "instrumental"), (VozInstrumental, texto, "instrumental"), (NoInstrumental, frase, "vocal"), (VozVocal, texto, "vocal"));
        Par("energia", (EnergiaBaja, texto, "baja"), (EnergiaAlta, texto, "alta"));

        return res;
    }

    /// <summary>«2010» es ese año; «los 2010», «2010s» y «los 90», la década.</summary>
    private static (int Inicio, int Fin)? LeerEpoca(string epoca)
    {
        if (int.TryParse(epoca, NumberStyles.None, CultureInfo.InvariantCulture, out var anio)) return (anio, anio);
        return RangoDecada(Regex.Match(epoca, @"\d+").Value) is { } d ? Rango(d) : null;
    }

    private static bool BpmValido(int bpm) => bpm is >= 50 and <= 220;

    /// <summary>
    /// «80» → 1980-1989; «2000» → 2000-2009; «10» → 2010-2019; «40» → 1940-1949.
    ///
    /// Con dos cifras se toma el siglo XXI solo si esa década ya ha empezado. Antes el corte era fijo
    /// en 50, y «boleros de los 40» creaba una colección de 2040-2049: siempre vacía.
    /// </summary>
    /// <param name="anioActual">El año de hoy; 0 para tomarlo del reloj. Se pasa en las pruebas.</param>
    public static string? RangoDecada(string d, int anioActual = 0)
    {
        if (anioActual <= 0) anioActual = DateTime.Now.Year;
        if (!int.TryParse(d, out var n)) return null;
        int inicio;
        if (d.Length == 4) inicio = n;
        else if (n % 10 != 0) return null;
        else inicio = 2000 + n <= anioActual ? 2000 + n : 1900 + n;
        if (inicio % 10 != 0 || inicio < 1900 || inicio > anioActual) return null;
        return $"{inicio}-{inicio + 9}";
    }

    // --- Capa 2: lo que propone la IA, validado ---

    private static readonly HashSet<string> Energias = new(StringComparer.Ordinal) { "baja", "media", "alta" };
    private static readonly HashSet<string> MomentosValidos = new(StringComparer.Ordinal) { "apertura", "subida", "pico", "cierre", "after" };
    private static readonly HashSet<string> IdiomasValidos = new(StringComparer.Ordinal) { "ES", "EN", "PT", "FR", "IT" };

    /// <summary>
    /// Para ciertos campos, la cita tiene que HABLAR de ese campo. Es la comprobación que caza el
    /// fallo medido: «sin palabrotas» propuesto como voz instrumental cita palabras que están en la
    /// frase, pero no dicen nada de la voz.
    /// </summary>
    private static readonly Dictionary<string, Regex> CitaDebeHablarDe = new()
    {
        ["voz"] = new(@"instrumental|vocal|\bvoz\b|cantad|canta", IC),
        ["letra"] = new(@"palabrot|groser|limpi|clean|explicit|dirty|ninos|publico|familia", IC),
        ["idioma"] = new(@"espanol|castellan|ingles|english|portugu|frances|italian", IC),
    };

    public static List<FiltroPropuesto> DesdeIa(JsonNode? json, string peticion, VocabularioBiblioteca voc)
    {
        var res = new List<FiltroPropuesto>();
        if (J.A(J.P(json, "filtros")) is not { } lista) return res;
        var textoFrase = VocabularioBiblioteca.Clave(peticion);
        var (_, pedido, numeros) = Leer(peticion, voc);
        var loQuePide = VocabularioBiblioteca.Clave(Restaurar(pedido, numeros));
        int? bpmMin = null, bpmMax = null, anioMin = null, anioMax = null;
        string citaBpm = "", citaAnio = "";

        foreach (var nodo in lista)
        {
            var campo = J.S(J.P(nodo, "campo")).Trim().ToLowerInvariant();
            var valor = ValorTexto(J.P(nodo, "valor"));
            var cita = J.S(J.P(nodo, "cita")).Trim();
            if (campo.Length == 0 || valor.Length == 0) continue;

            FiltroPropuesto Fuera(string motivo, string c = "") => new(c.Length > 0 ? c : campo, valor, cita, OrigenFiltro.Ia, motivo);
            FiltroPropuesto Dentro(string c, string v) => new(c, v, cita, OrigenFiltro.Ia);

            var claveCita = VocabularioBiblioteca.Clave(cita);
            if (claveCita.Length == 0 || !VocabularioBiblioteca.ContienePalabras(textoFrase, claveCita))
            {
                res.Add(Fuera("No lo justifica con palabras de tu frase."));
                continue;
            }
            // «Sin reggaeton» no es pedir reggaeton, aunque la palabra esté en la frase.
            var excluido = !VocabularioBiblioteca.ContienePalabras(loQuePide, VocabularioBiblioteca.Clave(Normalizar(cita)));
            if (excluido && campo != "energia")
            {
                res.Add(Fuera("Tu frase lo excluye.", campo.Split('_')[0]));   // «bpm_min» se enseña como «bpm»
                continue;
            }
            if (CitaDebeHablarDe.TryGetValue(campo, out var re) && !re.IsMatch(claveCita))
            {
                res.Add(Fuera($"«{cita}» no dice nada de {campo}."));
                continue;
            }

            switch (campo)
            {
                case "genero":
                    if (voc.Genero(valor) is { } g) res.Add(Dentro("genero", g));
                    else if (voc.Artista(valor) is { } comoArtista) res.Add(Dentro("artista", comoArtista));
                    else res.Add(Fuera("No hay ese género en tu biblioteca."));
                    break;
                case "artista":
                    if (voc.Artista(valor) is { } a) res.Add(Dentro("artista", a));
                    else res.Add(Fuera("No hay ese artista en tu biblioteca."));
                    break;
                case "energia":
                    // llama3.1:8b devuelve a veces la palabra de la frase («suave», «duro») en vez del
                    // nivel. Es la respuesta correcta mal escrita: se traduce con las mismas reglas.
                    var e = VocabularioBiblioteca.Clave(valor);
                    if (!Energias.Contains(e))
                        e = EnergiaBaja.IsMatch(e) ? "baja" : EnergiaAlta.IsMatch(e) ? "alta" : e;
                    // «Nada cañero» como energía baja está bien leído; como alta, es lo que la frase excluye.
                    if (excluido && ((e == "alta" && EnergiaAlta.IsMatch(claveCita)) || (e == "baja" && EnergiaBaja.IsMatch(claveCita))))
                        res.Add(Fuera("Tu frase lo excluye."));
                    else
                        res.Add(Energias.Contains(e) ? Dentro("energia", e) : Fuera("Valor de energía no válido."));
                    break;
                case "momento":
                    var mo = VocabularioBiblioteca.Clave(valor);
                    res.Add(MomentosValidos.Contains(mo) ? Dentro("momento", mo) : Fuera("No es un momento de la sesión."));
                    break;
                case "voz":
                    var vz = VocabularioBiblioteca.Clave(valor);
                    res.Add(vz is "vocal" or "instrumental" ? Dentro("voz", vz) : Fuera("Valor de voz no válido."));
                    break;
                case "letra":
                    var le = VocabularioBiblioteca.Clave(valor);
                    res.Add(le is "limpia" or "explicita" ? Dentro("letra", le) : Fuera("Valor de letra no válido."));
                    break;
                case "idioma":
                    var id = valor.Trim().ToUpperInvariant();
                    res.Add(IdiomasValidos.Contains(id) ? Dentro("idioma", id) : Fuera("Idioma no válido."));
                    break;
                case "bpm_min" or "bpm_max":
                    if (int.TryParse(valor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) && BpmValido(b))
                    {
                        if (campo == "bpm_min") bpmMin = b; else bpmMax = b;
                        citaBpm = cita;
                    }
                    else res.Add(Fuera("BPM no válido.", "bpm"));
                    break;
                case "anio_min" or "anio_max":
                    if (int.TryParse(valor, out var y))
                    {
                        // El modelo devuelve «80» para «de los 80»: es una década, no el año 80.
                        if (y < 100 && RangoDecada(y.ToString("00")) is { } rango)
                        {
                            var p = rango.Split('-');
                            if (campo == "anio_min") anioMin = int.Parse(p[0]); else anioMax = int.Parse(p[1]);
                            if (campo == "anio_min" && anioMax == null) anioMax = int.Parse(p[1]);
                        }
                        else if (y is >= 1900 and <= 2100) { if (campo == "anio_min") anioMin = y; else anioMax = y; }
                        citaAnio = cita;
                    }
                    break;
                default:
                    res.Add(Fuera("Campo desconocido."));
                    break;
            }
        }

        // El modelo puede devolver el mínimo y el máximo al revés: con 128-120 la colección salía vacía.
        if (bpmMin > bpmMax) (bpmMin, bpmMax) = (bpmMax, bpmMin);
        if (anioMin > anioMax) (anioMin, anioMax) = (anioMax, anioMin);

        if (bpmMin != null || bpmMax != null)
            res.Add(new FiltroPropuesto("bpm", $"{bpmMin ?? 0}-{bpmMax ?? 0}", citaBpm, OrigenFiltro.Ia));
        if (anioMin != null || anioMax != null)
            res.Add(new FiltroPropuesto("anio", $"{anioMin ?? 0}-{anioMax ?? 0}", citaAnio, OrigenFiltro.Ia));
        return res;
    }

    private static string ValorTexto(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<int>(out var i) => i.ToString(CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<double>(out var d) => ((int)Math.Round(d)).ToString(CultureInfo.InvariantCulture),
        _ => J.S(n).Trim(),
    };

    /// <summary>
    /// Junta las dos capas. Lo que encontró la regla fija manda: si la frase ya dice el género, lo
    /// que proponga la IA para el género no se añade (tampoco se enseña, sería ruido). La IA solo
    /// aporta campos que la regla no cubrió, más los descartes, para que se vea qué se ignoró.
    /// </summary>
    public static List<FiltroPropuesto> Combinar(IReadOnlyList<FiltroPropuesto> frase, IReadOnlyList<FiltroPropuesto> ia)
    {
        var res = new List<FiltroPropuesto>(frase);
        var cubiertos = new HashSet<string>(frase.Select(f => f.Campo), StringComparer.Ordinal);
        foreach (var f in ia)
        {
            if (cubiertos.Contains(f.Campo)) continue;
            // Varios momentos válidos se suman; del resto, uno por campo.
            if (f.Valido && f.Campo != "momento") cubiertos.Add(f.Campo);
            if (res.Any(x => x.Campo == f.Campo && x.Valor == f.Valor)) continue;
            res.Add(f);
        }
        return res;
    }

    /// <summary>La colección que resulta de los filtros aceptados.</summary>
    public static ColeccionInteligente AColeccion(IEnumerable<FiltroPropuesto> aceptados, string nombre)
    {
        var c = new ColeccionInteligente { Nombre = nombre };
        var generos = new List<string>();
        foreach (var f in aceptados.Where(f => f.Valido))
        {
            switch (f.Campo)
            {
                case "genero": generos.AddRange(Fichas.PartirLista(f.Valor)); break;
                case "artista": c.Texto = f.Valor; break;
                case "bpm": (c.BpmMin, c.BpmMax) = Rango(f.Valor); break;
                case "anio": (c.AnioMin, c.AnioMax) = Rango(f.Valor); break;
                case "energia":
                    (c.EnergiaMin, c.EnergiaMax) = f.Valor switch { "baja" => (1, 4), "media" => (4, 7), _ => (7, 10) };
                    break;
                case "momento":
                    c.Momentos |= f.Valor switch
                    {
                        "apertura" => MomentoSet.Apertura, "subida" => MomentoSet.Subida, "pico" => MomentoSet.Pico,
                        "cierre" => MomentoSet.Cierre, _ => MomentoSet.After,
                    };
                    break;
                case "voz": c.Voz = f.Valor == "instrumental" ? TipoVoz.Instrumental : TipoVoz.Vocal; break;
                case "letra": c.Letra = f.Valor == "limpia" ? TipoLetra.Limpia : TipoLetra.Explicita; break;
                case "idioma": c.Idioma = f.Valor; break;
            }
        }
        c.Genero = string.Join(", ", generos.Distinct(StringComparer.OrdinalIgnoreCase));
        return c;
    }

    private static (int, int) Rango(string valor)
    {
        var p = valor.Split('-');
        int.TryParse(p.ElementAtOrDefault(0), out var a);
        int.TryParse(p.ElementAtOrDefault(1), out var b);
        return (a, b);
    }

    /// <summary>Los campos que solo encuentran canciones con ficha rellenada.</summary>
    public static bool DependeDeFicha(string campo) => campo is "energia" or "momento" or "voz" or "idioma";
}
