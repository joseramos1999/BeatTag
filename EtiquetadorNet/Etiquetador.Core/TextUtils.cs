using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Etiquetador.Core;

/// <summary>
/// Utilidades de texto puras portadas 1:1 desde Enriquecer-App.ps1.
/// Nada de I/O ni de red: todo determinista y testeable (contrato = pruebas Pester).
/// </summary>
public static class TextUtils
{
    // Mapa de caracteres latinos no descomponibles por FormD (equivalente al $map de To-Ascii).
    // La «ı» turca sin punto tampoco se descompone: sin ella, un nombre turco perdía letras al pasar
    // a ASCII y acababa conservándose entero en Unicode (ver AsciiSinPerderLetras).
    private static readonly (char From, string To)[] AsciiMap =
    {
        ('ø', "o"), ('Ø', "O"), ('ł', "l"), ('Ł', "L"),
        ('đ', "d"), ('Đ', "D"), ('æ', "ae"), ('Æ', "AE"),
        ('œ', "oe"), ('Œ', "OE"), ('ß', "ss"), ('þ', "th"),
        ('ð', "d"), ('ı', "i"),
    };

    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> RxCache = new();

    /// <summary>
    /// La expresión regular de un patrón FIJO, construida una sola vez y guardada para siempre.
    ///
    /// MEDIDO sobre 13.545 nombres reales de una biblioteca: FileNameParser.Parse tardaba 5,2 s en
    /// total y con las expresiones guardadas aquí tarda 0,5 s; la cadena completa de la limpieza
    /// (lectura del nombre, consulta, versión, descriptores y título del catálogo) pasa de 11,3 s a
    /// 2,8 s. Los métodos estáticos de Regex guardan solo los 15 últimos patrones (Regex.CacheSize),
    /// y una sola lectura de un nombre recorre unos 30 distintos: la caché fallaba siempre y cada
    /// llamada volvía a analizar y construir el patrón, PoolRe y DescRe incluidos, que son
    /// alternancias largas. Eso pasa una vez por canción al cruzar la biblioteca en Tendencias y
    /// Playlists, en el hilo de la interfaz.
    ///
    /// Solo para patrones constantes: uno que dependa de los datos (un nombre de artista) llenaría
    /// esta caché sin límite.
    /// </summary>
    public static Regex Rx(string pattern, RegexOptions options = RegexOptions.None)
        => RxCache.GetOrAdd((pattern, options), k => new Regex(k.Pattern, k.Options));

    /// <summary>Descompone (FormD) y elimina las marcas diacríticas, conservando la base.</summary>
    public static string RemoveDiacritics(string? t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        var n = t.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(n.Length);
        foreach (var c in n)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Convierte a ASCII puro: mapea latinas especiales, quita acentos y descarta lo no imprimible ASCII.</summary>
    public static string ToAscii(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = SinMarcas(s);
        return Rx(@"[^\x20-\x7E]").Replace(s, "");
    }

    /// <summary>Lo que hace ToAscii antes de descartar: latinas especiales mapeadas y sin acentos.</summary>
    private static string SinMarcas(string s)
    {
        foreach (var (from, to) in AsciiMap) s = s.Replace(from.ToString(), to);
        return RemoveDiacritics(s);
    }

    /// <summary>
    /// ¿Pasar este texto a ASCII le borra letras? Las latinas con acento no cuentan (se quedan sin
    /// el acento, pero se quedan); sí cuentan las de escrituras sin equivalente: cirílico, griego,
    /// hebreo, árabe, CJK…
    ///
    /// Los ordinales «ª» y «º» tampoco cuentan: Unicode los tiene por letras, pero son abreviaturas
    /// («5ª», «30ºC») y sin ellos el campo se entiende igual. Contándolos, «La 5ª Estación» se quedaba
    /// entera en Unicode, acentos incluidos, cuando siempre se había propuesto «La 5 Estacion». Ni las
    /// letras modificadoras (U+02B0 a U+02FF): en «Donʼt» o «Hawaiʻi» hacen de apóstrofo.
    /// </summary>
    public static bool PierdeLetrasEnAscii(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var c in SinMarcas(s))
            if (c > '\x7E' && char.IsLetter(c) && c is not ('ª' or 'º' or (>= '\u02B0' and <= '\u02FF'))) return true;
        return false;
    }

    /// <summary>
    /// Un campo del nombre de archivo (artista, título, versión) en ASCII, como siempre, salvo que
    /// el paso a ASCII le borre letras: entonces se conserva tal cual, en Unicode, que NTFS y APFS
    /// admiten sin problema.
    ///
    /// Visto en una biblioteca real: «Kartashow - Золото (Rakurs &amp; Ramirez Remix)» se proponía
    /// como «KARTASHOW, - (Rakurs &amp; Ramirez Remix)» y «Damso - Ε. Signaler» como
    /// «Damso - . Signaler». Un tema entero en cirílico o en japonés quedaba en «-». Se decide campo a
    /// campo para que el resto del nombre siga normalizado como antes.
    /// </summary>
    public static string AsciiSinPerderLetras(string? campo)
    {
        if (string.IsNullOrEmpty(campo)) return "";
        return PierdeLetrasEnAscii(campo) ? campo.Normalize(NormalizationForm.FormC) : ToAscii(campo);
    }

    /// <summary>NK: minúsculas + sin acentos + solo [a-z0-9]. Base del matching por igualdad/inclusión.</summary>
    public static string Nk(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = RemoveDiacritics(s).ToLowerInvariant();
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// Como <see cref="Nk"/>, pero cuando el texto solo tiene letras de otros alfabetos (cirílico,
    /// griego, CJK…) no lo deja vacío: conserva esas letras, en minúscula y sin diacríticos.
    ///
    /// Nk descarta todo lo que no sea a-z/0-9, y para comparar «Золото» con «Золото» eso da "" frente
    /// a "", que no casa con nada. Visto al unir las comprobaciones de título de MusicBrainz con los
    /// nombres en cirílico: «KARTASHOW - Золото» dejaba de identificarse. Solo se usa donde comparar
    /// vacío con vacío haría rechazar algo válido; el resto del programa sigue con Nk.
    /// </summary>
    public static string NkClave(string? s)
    {
        var n = Nk(s);
        if (n.Length > 0 || string.IsNullOrEmpty(s)) return n;
        var d = RemoveDiacritics(s).ToLowerInvariant();
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// Clave para decidir si dos textos son EL MISMO: <see cref="Nk"/>, salvo que el texto pierda letras
    /// al quedarse en ASCII (ver <see cref="PierdeLetrasEnAscii"/>); entonces conserva todas las letras y
    /// cifras, de cualquier alfabeto.
    ///
    /// <see cref="NkClave"/> no basta aquí: solo recurre a los otros alfabetos si no queda ninguna letra
    /// latina, y de «봄날 (Remix)» y «불타오르네 (Remix)» quedaba «remix» en las dos.
    ///
    /// Los acentos se quitan (cirílico y griego incluidos), pero no las marcas que en otras escrituras son
    /// parte de la letra: sin ellas «ガラス» (cristal) sería «カラス» (cuervo), y el tailandés o el hindi se
    /// quedarían sin vocales. La sigma griega del final de palabra es la misma letra que las demás: en
    /// mayúsculas no se distinguen.
    /// </summary>
    public static string NkSinPerderLetras(string? s)
        => PierdeLetrasEnAscii(s)
            ? Rx(@"[^\p{L}\p{N}\p{Mn}\p{Mc}]|[\u02B0-\u036F\uFE00-\uFE0F]")
                .Replace(s!.Normalize(NormalizationForm.FormKD).ToLowerInvariant(), "").Replace('ς', 'σ')
            : Nk(s);

    /// <summary>
    /// <see cref="NkSinPerderLetras"/> de un artista. Las tiendas coreanas y japonesas lo escriben en los
    /// dos alfabetos, «BTS (방탄소년단)», y es el mismo «BTS»: lo de los paréntesis no cuenta. En un título
    /// sí cuenta, porque ahí va la versión.
    /// </summary>
    public static string NkArtista(string? s)
    {
        if (!PierdeLetrasEnAscii(s)) return Nk(s);
        var fuera = NkSinPerderLetras(Rx(@"[(（\[][^)）\]]*[)）\]]").Replace(s!, " "));
        return fuera.Length > 0 ? fuera : NkSinPerderLetras(s);
    }

    /// <summary>Limpia un texto para usarlo como nombre de archivo (quita ilegales, colapsa espacios).</summary>
    public static string Sanitize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = Rx("[\"<>|?*]").Replace(s, "");
        s = Rx(@"[:/\\]").Replace(s, " ");
        s = Rx("_+").Replace(s, " ");
        s = Rx(@"\s+").Replace(s, " ").Trim();
        return s.TrimEnd('.', ' ').Trim();
    }

    public static string UrlEnc(string? s) => Uri.EscapeDataString(s ?? "");

    /// <summary>Formato Título respetando el estilo (se pre-minusculiza como en la app PS).</summary>
    public static string TitleCase(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
    }

    /// <summary>
    /// Des-grita un texto TODO EN MAYÚSCULAS a Formato Título, pero respeta:
    /// estilos con minúsculas (TiK ToK), palabras sueltas/siglas (RVFV) y textos sin mayúsculas.
    /// </summary>
    public static string UnScream(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        if (Rx(@"\p{Ll}").IsMatch(s)) return s;      // ya hay minúsculas -> respeta el estilo
        if (!Rx(@"\s").IsMatch(s)) return s;         // una sola palabra -> respeta siglas
        if (!Rx(@"\p{Lu}").IsMatch(s)) return s;     // no hay mayúsculas -> nada que hacer
        return TitleCase(s);
    }

    /// <summary>
    /// Un campo listo para un CSV de los informes: entrecomillado, con las comillas internas
    /// dobladas y sin saltos de línea.
    ///
    /// Va entrecomillado SIEMPRE, y no solo cuando hace falta, porque el separador de estos
    /// informes es «;» -que es lo que espera Excel en español- y un punto y coma dentro del nombre
    /// de un archivo partiría la fila en dos columnas sin avisar de nada.
    /// </summary>
    public static string CsvField(string? s)
        => "\"" + (s ?? "").Replace("\"", "\"\"").Replace('\n', ' ').Replace('\r', ' ') + "\"";

    /// <summary>ETA legible: "2m 5s", "1h 3m", "45s".</summary>
    public static string FormatEta(double sec)
    {
        if (sec <= 0 || double.IsInfinity(sec)) return "--";
        var ts = TimeSpan.FromSeconds(Math.Round(sec));
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m {ts.Seconds}s";
        return $"{ts.Seconds}s";
    }
}
