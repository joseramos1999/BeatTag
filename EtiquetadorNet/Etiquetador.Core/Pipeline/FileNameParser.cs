using System.Net;
using System.Text.RegularExpressions;

namespace Etiquetador.Core.Pipeline;

/// <summary>Resultado de parsear un nombre de archivo sucio en sus partes.</summary>
public readonly record struct FileNameParseResult(string Base, string RawForOtros, string FnArtist, string FnTitle, string QTitle);

/// <summary>
/// Parsea el nombre de archivo (limpieza de pools/editores/URLs, normalización de separadores,
/// split artista - título). Port 1:1 del bloque inicial de Process-File. Puro y testeable.
/// </summary>
public static class FileNameParser
{
    private const RegexOptions IC = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // Patrones fijos: van a la caché de TextUtils.Rx (ver allí la medición).
    private static string Rep(string s, string pat, string rep) => TextUtils.Rx(pat, IC).Replace(s, rep);

    public static FileNameParseResult Parse(string fileName)
    {
        var b = Path.GetFileNameWithoutExtension(fileName ?? "");
        b = Rep(b, @"\s*DUPLICADA\s*$", "");
        try { b = WebUtility.HtmlDecode(b); } catch { /* deja b */ }
        b = Rep(b, @"^\s*\[?\s*(discogs|spotify|apple\s*music|applemusic|deezer|musicbrainz|tidal|beatport)\s*\]?\s*", "");
        // Los corchetes que son una VERSIÓN se conservan como paréntesis; el resto -marcas de pool,
        // webs, alias de quien lo subió- se quita como siempre. Antes se quitaban todos, y con
        // ellos «[Intro Clean]», «[Remix]» o «[Extended Mix]»: medido en 300 renombrados reales,
        // una intro o un remix acababa con nombre de tema original.
        b = TextUtils.Rx(@"\[([^\]]*)\]").Replace(b, m => EsVersion(m.Groups[1].Value) ? $" ({m.Groups[1].Value.Trim()}) " : " ");
        b = Rep(b, @"\[[^\]]*\]", " ");
        b = Rep(b, @"\[[^\]]*$", " ");
        b = Rep(b, @"[\[\]]", " ");
        b = Descriptors.RemoveEditorTags(b);
        b = Rep(b, @"\s+", " ").Trim();
        b = Rep(b, @"https?://\S+", " ");
        b = Rep(b, @"\bwww\.\S+", " ");
        b = Rep(b, @"\b[\w-]+\.(?:com|net|org|io|kz|to|me|vip|club|info|biz)\b", " ");
        b = Rep(b, @"\bextended\s+latino\b", "Extended");
        // "RemixPack"/"Remix Pack" pegado no casaba con \bremix\b: el pipeline no lo veía como versión
        // y acababa penalizando la duración de un remix legítimo. Se normaliza a "Remix".
        b = Rep(b, @"\b(?:remix|rmx)\s*pack\b", "Remix");
        b = Rep(b, @"\bedit\s*pack\b", "Edit");
        b = Rep(b, Descriptors.PoolRe, " ");
        var rawForOtros = b;
        b = Rep(b, @"\s*\([^()]*$", " ");
        b = Rep(b, @"\s{2,}", " ").Trim();
        // Copia numerada y conector colgando. Visto en una biblioteca real: «Bad Gyal - 44» se leía
        // como título «Bad Gyal» sin artista y Deezer proponía otra canción, y «Nicky Jam - X»,
        // «Britney Spears - 3» o «Anuel AA, Ñengo Flow, Sinfonico - 47» solo se salvaban por los
        // tags. El número o la X que van justo tras el separador SON el título.
        //  · «-1» pegado al número («Dime Si Te Vas Con El (Edit)-1», «… Zion Y Lennox -1») es
        //    siempre la copia numerada: se quita como antes.
        //  · « - 6» con espacios solo es copia si delante queda un «Artista - Título» completo.
        b = Rep(b, @"\s*-\d{1,2}\s*$", "");
        b = Rep(b, @"^(.+?\s[-–—]\s.+?)\s*-\s+\d{1,2}\s*$", "$1");
        b = Rep(b, @"(?<![-–—]\s*)\s+(?:vs\.?|x|&|feat\.?|ft\.?)\s*$", "");
        b = Descriptors.CompleteTruncated(b);
        b = Rep(b, @"\s*[–—]\s*", " - ");
        b = Rep(b, @"_+\s*-\s*_+", " - ");
        b = Rep(b, @"(?<=\S)-\s+", " - ");
        b = Rep(b, @"\s+-(?=\S)", " - ");
        b = Rep(b, @"\s{2,}", " ").Trim();
        b = Rep(b, @"^(.{3,}?) - \1 - ", "$1 - ");

        var parts = b.Split(new[] { " - " }, StringSplitOptions.None);
        string fnArtist, fnTitle;
        if (parts.Length >= 2) { fnArtist = parts[0].Trim(); fnTitle = parts[1].Trim(); }
        else { fnArtist = ""; fnTitle = b.Trim(); }

        // Fuera de un paréntesis, «Live» suele ser del título («Long Live», «Live And Let Die»), y sin él se buscaba otra canción.
        var qTitle = Descriptors.CleanTitle(fnTitle, conLive: true);
        if (qTitle.Length == 0) qTitle = TextUtils.Rx(@"\([^)]*\)").Replace(fnTitle, "").Trim();
        if (qTitle.Length == 0) qTitle = fnTitle;

        return new FileNameParseResult(b, rawForOtros, fnArtist, fnTitle, qTitle);
    }

    /// <summary>
    /// El contenido de un corchete describe la versión («Intro Clean», «Extended Mix», «Remix»)
    /// y no es la firma de un pool o una web («MaxxYsla», «EdmPacks.com», «DJTOOLSVIP»).
    /// </summary>
    private static bool EsVersion(string contenido)
    {
        var c = contenido.Trim();
        if (c.Length == 0) return false;
        if (TextUtils.Rx(@"https?://|www\.|\.\w{2,4}\b", IC).IsMatch(c)) return false;
        if (TextUtils.Rx(Descriptors.PoolRe, IC).IsMatch(c)) return false;
        return TextUtils.Rx(Descriptors.DescRe).IsMatch(c);
    }
}
