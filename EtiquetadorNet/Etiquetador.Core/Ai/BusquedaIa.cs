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

    // Rangos cerrados, con guion o con «a», «al», «y», «hasta» o «to» (ver Normalizar).
    private static readonly Regex BpmRango = new(@"\b(\d{2,3})(?: bpm)?(?:-| (?:al|a|y|hasta|to) )(?:los )?(\d{2,3}) bpm\b|\bentre (\d{2,3}) y (\d{2,3})(?: bpm)?\b", IC);
    private static readonly Regex BpmSuelto = new(@"\b(?:a )?(\d{2,3}) bpm\b", IC);

    /// <summary>Un año («2010») o una década entera («los 90», «los 2000», «años 80»). Ver <see cref="LeerEpoca"/>.</summary>
    private const string Epoca = @"(?<epoca>(?:los |anos )+(?:\d0|(?:19|20)\d0)s?|(?:19|20)\d\ds?)\b";
    private static readonly Regex AniosRango = new($@"\b{Epoca}(?:-| (?:al|a|y|hasta) )(?:el )?{Epoca}", IC);

    /// <summary>Detrás de un número, dice que no es una década: «los 50 mejores», «los 90 bpm», «los 30 minutos».</summary>
    private const string NoEsEpoca =
        @"(?! (?:bpm|mejores|peores|primer[oa]s|ultim[oa]s|temas?|temazos|canciones|tracks?|exitos|hits|principales|minutos|anos|invitados|personas)\b)";

    // Una o varias: «de los 80», «años 90», «1980s», «los 80 y los 90».
    private static readonly Regex Decada = new(
        @"\b(?:de )?(?:los )?(?:anos )?(?<d>\d{2}|(?:19|20)\d0)s?\b" + NoEsEpoca +
        @"(?:(?:-|(?: ,)?(?: (?:y|o|a|hasta))? )(?:los )?(?:anos )?(?<d>\d0|(?:19|20)\d0)s?\b" + NoEsEpoca + ")*", IC);

    // --- Lo que la frase niega ---
    //
    // «Latino sin reggaeton» daba una colección con Reggaeton, y «reggaeton no explícito», letra
    // explícita. Las colecciones no saben excluir: lo negado se deja sin poner, salvo si lo contrario
    // también es una condición («no explícito» es letra limpia, «sin vocales» es instrumental).
    // Ante la duda, negado: una condición que falta se ve; una al revés se da por buena.

    /// <summary>
    /// Niega lo que viene detrás. No niegan «más o menos», «al menos», «nada más que» (sí «nada más
    /// rápido que») ni «otra cosa que no sea».
    /// </summary>
    private const string Niega =
        @"(?:\b(?:sin|ni|ningun[oa]?|tampoco|nunca|cero|0(?! a )|salvo|excepto|exceptuando|excepcion|excluir|excluye(?:ndo)?|(?:evita|quita|descarta|elimina)(?:r|ndo)?|en (?:vez|lugar))" +
        @"|\bnada(?! mas (?!de |rapid|lent|viej|antigu|nuev|modern|recient))|(?<!\b(?:mas o|al|por lo|poco) )\bmenos|(?<!\b(?:nada|otra cosa) que )\bno) ";

    /// <summary>Lo que puede ir entre la negación y lo negado: «no quiero nada de…», «que no sea…», «sin temas en…».</summary>
    private const string Enlace =
        @"(?:(?:el|la|los|las|un[oa]?s?(?: sol[oa])?|ningun[oa]?|nada|que|de|del|a|al|para|me|nos|le|les|sean?|ser|es|son|est[ae]n?|hay|haya|quiero|queremos|quieras?" +
        @"|pon(?:er|gas?)?|met(?:er|as?)|llev(?:ar|en?)|teng(?:a|an)|tener|incluy(?:as?|an)|incluir|contar|vay(?:a|an)|suenen?|sonar|gust(?:e|en|a|an)|llegar" +
        @"|musica|temas?|temazos|canciones|tracks?|letras?(?= (?:en|con|que|muy|tan|nada|explicit|limpi))|lenguaje|contenido|artistas?|genero|estilo|rollo|version(?:es)?|cosas) )*";

    private const string Grado = @"(?:(?:muy|tan|mas(?! que)|demasiad[oa]s?|much[oa]s?|tant[oa]s?) )";

    /// <summary>«Sin afro house» no puede acabar en House porque la biblioteca no tenga Afro House.</summary>
    private const string Estilo = @"(?:\b(?:afro|deep|hard|tech|latin|melodic|minimal|progressive|old school|acid|electro|euro|dark|funky|organic|tropical|future|tribal|jackin|bass|uk|g) )?";

    private static string Alguna(params Regex[] reglas) => $"(?:{string.Join("|", reglas.Select(r => r.ToString()))})";
    private static readonly string Idioma = Alguna(Idiomas.Select(i => i.Re).ToArray());

    private static readonly Regex SinPalabrotas = new(
        Niega + Enlace + @"(?:con )?(?:explicit[ao]s?|dirty|palabrotas|groserias|tacos|insultos|palabras (?:feas|malsonantes))\b", IC);
    private static readonly Regex SinVoz = new(
        Niega + Enlace + @"(?:con )?(?:voz|voces|vocal(?:es)?|cantad[ao]s?|cantar|letra)\b" +
        $"(?! (?:explicit|con |{Idioma}))", IC);   // «sin voz en inglés» no es instrumental
    private static readonly Regex NoInstrumental = new(Niega + Enlace + @"instrumental(?:es)?\b", IC);

    /// <summary>Uno o varios seguidos: «reggaeton, trap ni dembow». Una coma sola no basta: «sin reggaeton, house».</summary>
    private static string Lista(string termino)
    {
        const string articulo = "(?:(?:el|la|los|las|de|del|en|para|muy|tan) )*";
        // Atómico: sin esto, una lista larga de décadas prueba todas las formas de partirla y no acaba.
        return $"(?>{termino}(?:(?: , {articulo}{termino})*(?: ,)? (?:y|e|o|u|ni) {articulo}{termino})*)";
    }

    private static readonly string Cualidad = $"(?:{Idioma}|{Alguna(LetraLimpia, LetraExplicita, VozInstrumental, VozVocal, EnergiaBaja, EnergiaAlta)})";

    private static readonly string Negable = string.Join("|", new[]
    {
        Alguna(EnergiaBaja, EnergiaAlta), Alguna(Momentos.Select(m => m.Re).ToArray()), Idioma, Alguna(LetraLimpia, LetraExplicita),
        $@"(?:{Alguna(VozInstrumental, VozVocal)}|vo(?:z|ces)\b)(?: {Idioma})?", Alguna(BpmRango, BpmSuelto), Alguna(AniosRango, Decada),
    }.Select(Lista));

    /// <summary>La frase con lo que niega tapado por «|», para que ninguna regla lo lea como pedido.</summary>
    private static string SinLoNegado(string texto, VocabularioBiblioteca voc)
    {
        static string DeLaLista(IEnumerable<string> claves)
            => claves.Any() ? $@"\b(?:{string.Join("|", claves)})\b" : "(?!)";

        var claves = voc.ClavesEn(texto);
        var conNegacion = DeLaLista(claves.Where(k => Regex.IsMatch(k, Niega, IC)));   // «Sin Bandera» es un artista
        var nombre = $"{Estilo}{DeLaLista(claves)}(?: {Grado}*{Cualidad})*";
        return Regex.Replace(texto,
            $@"(?<artista>{conNegacion})|(?:{Lista(nombre)}|{Negable}) no(?= ,|$)|(?:{Niega}|(?<!\bun )\bpoc[oa]s? (?!mas |menos ))(?:{Enlace}{Grado})*{Enlace}(?:{Lista(nombre)}|{Negable})",
            m => m.Groups["artista"].Success ? m.Value : "|", IC);
    }

    private static readonly Regex RangoNegado = new(
        $@"{Niega}{Enlace}(?:desde )?(?:{BpmRango}|{AniosRango})", IC);

    // --- Límites sueltos ---
    //
    // «Por encima de 130 bpm» daba 128-132, y «antes de los 90», 1990-1999. Una negación delante les da
    // la vuelta: «no más de 120» es hasta 120.

    private static readonly Regex LimiteBpm = new(
        $@"(?<no>{Niega}{Enlace})?\b(?:" +
        @"(?<desde>(?:por )?(?:encima|arriba) de|(?<!\bpoco )mas (?:rapid[oa]s? )?(?:de|que)|desde|al menos|por lo menos|como (?:minimo|poco)|min(?:imo)?(?: de)?|a partir de" +
        @"|(?:superior|mayor)(?:es)? (?:a|de|que)|pas(?:ar|en?) de|sub(?:ir|an?) de|super(?:ar|en?))" +
        @"|(?<hasta>(?:sin|no) lleg(?:ar|uen?) a|(?:por )?(?:de|a)bajo de|(?<!\b(?:mas o|poco) )menos de|mas lent[oa]s? (?:de|que)|hasta|como (?:maximo|mucho)|max(?:imo)?(?: de)?" +
        @"|(?:inferior|menor)(?:es)? (?:a|de|que)|baj(?:ar|en?) de)" +
        // En «de más de 120 y menos de 130 bpm», el primero no lleva la unidad.
        @") (?:(?:los|unos|a) )*(?<n>\d{2,3})(?: bpm\b|(?=(?: ,)? (?:y|e|o|pero) \D{1,30}\d{2,3} bpm\b))" +
        @"|\b(?<n>\d{2,3})(?<bpm> bpm)? (?:(?<desde>o (?:mas|superior)|en adelante|(?:para|hacia) arriba|(?:como )?min(?:imo)?)" +
        @"|(?<hasta>o (?:menos|inferior)|(?:para|hacia) abajo|(?:como )?max(?:imo)?|como mucho))(?(bpm)| bpm)\b", IC);

    private static readonly Regex LimiteAnio = new(
        $@"(?<no>{Niega}{Enlace})?\b(?:(?<desde>a partir de|desde)|(?<despues>despues de|posterior(?:es)? a|mas (?:nuev[oa]s?|modern[oa]s?|recientes?) (?:de|que))" +
        @"|(?<hasta>hasta)|(?<antes>antes de|anterior(?:es)? a|mas (?:antigu|viej)[oa]s? (?:de|que)))l? (?:el )?(?:ano )?(?:(?:(?:principios|mediados|finales)|la decada) de )*" +
        Epoca + NoEsEpoca +
        $@"|\b{Epoca} (?:(?<desde>en adelante|para aca|(?:para|hacia) arriba|hasta (?:hoy|ahora|la actualidad)|[oy] posterior(?:es)?)|(?<hasta>(?:para|hacia) atras|[oy] anterior(?:es)?))\b", IC);

    /// <summary>
    /// El rango que dejan los límites, juntos; un cero es «sin límite». null si no forman uno: «menos de
    /// 100 o más de 130» no es de 100 a 130.
    /// </summary>
    /// <param name="paso">Lo que se aparta un límite que no se incluye: un año en «antes de 2010»; nada en los BPM.</param>
    private static string? RangoAbierto(MatchCollection limites, int paso, Func<Match, (int Inicio, int Fin)?> leer)
    {
        int min = 0, max = int.MaxValue;
        foreach (Match m in limites)
        {
            if (leer(m) is not { } v) continue;
            // «Desde» y «antes de» cortan donde empieza la década; «hasta» y «después de», donde acaba.
            var alInicio = m.Groups["desde"].Success || m.Groups["antes"].Success;
            var esMinimo = (m.Groups["desde"].Success || m.Groups["despues"].Success) != m.Groups["no"].Success;
            if (esMinimo) min = Math.Max(min, alInicio ? v.Inicio : v.Fin + paso);
            else max = Math.Min(max, alInicio ? v.Inicio - paso : v.Fin);
        }
        if (min > max || (min == 0 && max == int.MaxValue)) return null;
        return $"{min}-{(max == int.MaxValue ? 0 : max)}";
    }

    /// <summary>
    /// La frase como la leen las reglas: sin acentos ni signos, salvo las comas (« , ») y el guion entre
    /// números, que Clave() quita: «120-124 bpm» se leía como «124 bpm» suelto. Los rangos cerrados que
    /// niega se tapan aquí, para que «que no sea de 2010 hasta 2015» no se lea «hasta 2015».
    /// </summary>
    private static string Normalizar(string peticion)
    {
        var t = TextUtils.RemoveDiacritics(peticion).ToLowerInvariant();
        t = Regex.Replace(t, @"(?<=\d)\s*[-–—/]\s*(?=\d)", "-");
        t = Regex.Replace(t, @"(?<=\d)\s*bpms?\b", " bpm");
        t = t.Replace(">", " mas de ").Replace("<", " menos de ");
        t = Regex.Replace(t, @"(?<=\d|bpm)\s*\+(?!\s*\d)", " o mas ");
        t = Regex.Replace(t, @"\+\s*(?:de\s+)?(?=\d)", " mas de ");
        t = Regex.Replace(t, @"[,;]", " , ");
        t = Regex.Replace(t, @"[^a-z0-9,-]|(?<!\d)-|-(?!\d)", " ");
        return RangoNegado.Replace(Regex.Replace(t, @"\s+", " ").Trim(), "|");
    }

    /// <summary>Lo que se puede leer en la frase sin interpretar nada.</summary>
    public static List<FiltroPropuesto> DesdeFrase(string peticion, VocabularioBiblioteca voc)
    {
        var res = new List<FiltroPropuesto>();
        var completo = Normalizar(peticion);
        if (completo.Length == 0) return res;
        var texto = SinLoNegado(completo, voc);

        void Anadir(string campo, string valor, string cita) => res.Add(new FiltroPropuesto(campo, valor, cita.Trim(), OrigenFiltro.Frase));
        static string Citas(MatchCollection ms) => string.Join(", ", ms.Select(m => m.Value.Trim()));

        var generos = voc.GenerosEn(texto);
        if (generos.Count > 0) Anadir("genero", string.Join(", ", generos), string.Join(", ", generos).ToLowerInvariant());

        foreach (var a in voc.ArtistasEn(texto).Take(1)) Anadir("artista", a, a);

        if (BpmRango.Match(texto) is { Success: true } br)
        {
            var a = int.Parse(br.Groups[1].Success ? br.Groups[1].Value : br.Groups[3].Value, CultureInfo.InvariantCulture);
            var b = int.Parse(br.Groups[2].Success ? br.Groups[2].Value : br.Groups[4].Value, CultureInfo.InvariantCulture);
            if (BpmValido(a) && BpmValido(b)) Anadir("bpm", $"{Math.Min(a, b)}-{Math.Max(a, b)}", br.Value);
        }
        else if (LimiteBpm.Matches(completo) is { Count: > 0 } lb)
        {
            if (RangoAbierto(lb, 0, m => int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture) is var n && BpmValido(n) ? (n, n) : null) is { } rango)
                Anadir("bpm", rango, Citas(lb));
        }
        else if (BpmSuelto.Match(texto) is { Success: true } bs && int.TryParse(bs.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bpm) && BpmValido(bpm))
            Anadir("bpm", $"{bpm - 2}-{bpm + 2}", bs.Value);   // «a 128 bpm» admite el margen de un pitch pequeño

        if (AniosRango.Match(texto) is { Success: true } ar)
        {
            var epocas = ar.Groups["epoca"].Captures.Select(c => LeerEpoca(c.Value)).OfType<(int Inicio, int Fin)>().ToList();
            if (epocas.Count == 2) Anadir("anio", $"{epocas.Min(e => e.Inicio)}-{epocas.Max(e => e.Fin)}", ar.Value);
        }
        else if (LimiteAnio.Matches(completo) is { Count: > 0 } la)
        {
            if (RangoAbierto(la, 1, m => LeerEpoca(m.Groups["epoca"].Value)) is { } rango) Anadir("anio", rango, Citas(la));
        }
        else
            foreach (Match d in Decada.Matches(texto))
            {
                // Solo cuenta como década si la frase lo dice como década: «de los 80», «años 90», «1980s».
                if (!Regex.IsMatch(d.Value, @"\blos\b|\banos\b|\ds\b", IC)) continue;
                // «Los 50 más pinchados» son cincuenta; «temas de los 90 más conocidos», la década.
                if (!d.Value.StartsWith("de ", StringComparison.Ordinal) && texto[(d.Index + d.Length)..].StartsWith(" mas ", StringComparison.Ordinal)) continue;
                var decadas = d.Groups["d"].Captures.Select(c => RangoDecada(c.Value)).OfType<string>().Select(Rango).ToList();
                if (decadas.Count == 0) continue;
                Anadir("anio", $"{decadas.Min(r => r.Item1)}-{decadas.Max(r => r.Item2)}", d.Value);
                break;
            }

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
        Par("letra", (SinPalabrotas, completo, "limpia"), (LetraLimpia, texto, "limpia"), (LetraExplicita, texto, "explicita"));
        Par("voz", (SinVoz, completo, "instrumental"), (VozInstrumental, texto, "instrumental"), (NoInstrumental, completo, "vocal"), (VozVocal, texto, "vocal"));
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
        var loQuePide = VocabularioBiblioteca.Clave(SinLoNegado(Normalizar(peticion), voc));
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
