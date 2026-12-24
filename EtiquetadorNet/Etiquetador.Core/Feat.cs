using System.Text.RegularExpressions;

namespace Etiquetador.Core;

/// <summary>Gestión de "feat." redundante: quita invitados que ya están en el artista, conserva los nuevos.</summary>
public static class Feat
{
    private const RegexOptions IC = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly string SepRe = @"(?i)\s*(?:,|&| y | and | x )\s*";

    // Reconstruye el "feat." dejando solo los nombres que NO están ya en el artista.
    // palabras = las del artista completo; artistNames = cada artista por separado.
    private static string FeatKeep(string namesStr, string[] palabras, IReadOnlyList<string> artistNames, string fmt)
    {
        var names = TextUtils.Rx(SepRe).Split(namesStr);
        var remain = new List<string>();
        foreach (var raw in names)
        {
            var nm = raw.Trim();
            if (nm.Length == 0) continue;

            // Caso simple: el invitado entero ya está en el artista.
            var k = string.Concat(Palabras(nm));
            if (k.Length > 0 && SonPalabrasSeguidas(palabras, k)) continue;

            // Caso real del material DJ: los invitados vienen pegados por espacios
            // ("feat. Natasja Alex Gaudino"), así que hay que quitar del trozo los nombres
            // que ya figuran en el artista y quedarse solo con lo nuevo.
            foreach (var a in artistNames.OrderByDescending(x => x.Length))
            {
                if (a.Length < 3) continue;
                var pat = Regex.Escape(a).Replace("\\ ", @"\s+");
                nm = Regex.Replace(nm, $@"\b{pat}\b", " ", IC);
            }
            nm = TextUtils.Rx(@"\s{2,}").Replace(nm, " ").Trim().Trim(',', '&', '-').Trim();

            if (Palabras(nm).Length > 0) remain.Add(nm);
        }
        if (remain.Count == 0) return "";
        return string.Format(fmt, string.Join(", ", remain));
    }

    /// <summary>Las palabras de un nombre, normalizadas. Con NkClave: Nk deja en blanco un nombre en cirílico, y se perdía el invitado.</summary>
    private static string[] Palabras(string? s)
        => TextUtils.Rx(@"[^\p{L}\p{N}]+").Split(TextUtils.RemoveDiacritics(s)).Select(TextUtils.NkClave).Where(x => x.Length > 0).ToArray();

    /// <summary>
    /// Una o varias palabras seguidas forman justo la clave. Buscarla dentro del artista entero daba por
    /// repetido a «Rema» en «Remady, Manu-L»; con las palabras juntas, «Jay Z» sigue siendo «JAY-Z» y «JayZ».
    /// </summary>
    private static bool SonPalabrasSeguidas(string[] palabras, string clave)
    {
        for (var i = 0; i < palabras.Length; i++)
        {
            var junto = "";
            for (var j = i; j < palabras.Length && junto.Length < clave.Length; j++)
                if ((junto += palabras[j]) == clave) return true;
        }
        return false;
    }

    /// <summary>Quita del título los "feat." (entre paréntesis o sueltos) que ya figuran en el artista.</summary>
    public static string RemoveRedundantFeat(string? title, string? artists)
    {
        if (string.IsNullOrEmpty(title)) return title ?? "";
        var palabras = Palabras(artists);
        var artistNames = TextUtils.Rx(SepRe).Split(artists ?? "")
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();

        // feat entre paréntesis/corchetes: "(feat. X, Y)"
        title = TextUtils.Rx(@"(?i)\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with|con)\s+([^\)\]]+)[\)\]]", IC)
            .Replace(title, m => FeatKeep(m.Groups[1].Value, palabras, artistNames, " (feat. {0})"));
        // feat SUELTO (sin paréntesis): "... feat. X, Y" hasta un paréntesis/corchete o el final
        title = TextUtils.Rx(@"(?i)\s+(?:feat\.?|ft\.?|featuring)\s+([^\(\[]+?)(?=\s*[\(\[]|$)", IC)
            .Replace(title, m => FeatKeep(m.Groups[1].Value, palabras, artistNames, " feat. {0}"));
        return TextUtils.Rx(@"\s{2,}").Replace(title, " ").Trim();
    }
}
