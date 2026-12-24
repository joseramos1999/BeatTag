namespace Etiquetador.Core.Analysis;

/// <summary>Criterio para considerar dos canciones duplicadas.</summary>
public enum DuplicateMode
{
    /// <summary>Mismo título (ignora el artista). El más agresivo.</summary>
    TitleOnly,
    /// <summary>Mismo artista y título (por defecto).</summary>
    ArtistTitle,
    /// <summary>Mismo artista, título y duración parecida (≤5 s de diferencia). El más estricto.</summary>
    ArtistTitleDuration,
    /// <summary>Mismo AUDIO, por huella acústica. Ignora nombres y tags por completo.</summary>
    Fingerprint,
}

/// <summary>Un grupo de posibles duplicados (misma canción según el criterio elegido).</summary>
/// <param name="Version">La versión de sus copias («clean»), o "" si no la nombran o el criterio no la mira.</param>
public sealed record DuplicateGroup(string Key, string Artist, string Title, IReadOnlyList<Track> Tracks, string Version = "");

/// <summary>Detecta canciones duplicadas por clave normalizada, con distintos criterios.</summary>
public static class DuplicateFinder
{
    private const int DurationToleranceSec = 5;

    /// <summary>Clave de comparación (para TitleOnly / ArtistTitle). Los descriptores cuentan como título.</summary>
    public static string KeyOf(Track t, DuplicateMode mode = DuplicateMode.ArtistTitle)
        => mode == DuplicateMode.TitleOnly
            ? TextUtils.NkSinPerderLetras(t.Title)
            : TextUtils.NkArtista(t.Artist) + "|" + TextUtils.NkSinPerderLetras(t.Title);

    /// <summary>Agrupa los tracks con la misma clave (2+ copias) según <paramref name="mode"/>.</summary>
    public static IReadOnlyList<DuplicateGroup> Find(IEnumerable<Track> tracks, DuplicateMode mode = DuplicateMode.ArtistTitle)
    {
        var withTitle = tracks.Where(t => TextUtils.NkSinPerderLetras(t.Title).Length > 0).ToList();

        if (mode == DuplicateMode.ArtistTitleDuration)
            return FindByDuration(withTitle);

        return (mode == DuplicateMode.TitleOnly ? withTitle.GroupBy(t => KeyOf(t, mode)) : PorVersion(withTitle))
            .Where(g => g.Count() > 1)
            .Select(g => { var f = g.First(); return new DuplicateGroup(KeyOf(f, mode), f.Artist ?? "", f.Title ?? "", g.ToList(), mode == DuplicateMode.TitleOnly ? "" : g.Key); })
            .OrderByDescending(g => g.Tracks.Count)
            .ThenBy(g => g.Artist)
            .ToList();
    }

    // Los pools publican la clean, la dirty y la extended con el mismo artista y título en las etiquetas, y no
    // son copias: «Marcar sobrantes» mandaba dos de las tres a la papelera. La versión solo se mira dentro de
    // las que ya comparten clave, porque sale del nombre del archivo y con toda la biblioteca tarda.
    private static IEnumerable<IGrouping<string, Track>> PorVersion(List<Track> withTitle)
        => withTitle.GroupBy(t => KeyOf(t)).Where(g => g.Count() > 1).SelectMany(g => g.GroupBy(t => Dj.RevisionBandeja.GrabacionDe(t).Version));

    // Dentro de cada grupo artista|título, agrupa por CERCANÍA de duración (enlace por diferencia ≤ tolerancia),
    // no por bloques fijos: así "diferencia < 5 s" se respeta sin artefactos de frontera.
    private static IReadOnlyList<DuplicateGroup> FindByDuration(List<Track> withTitle)
    {
        var result = new List<DuplicateGroup>();
        foreach (var g in PorVersion(withTitle))
        {
            var sorted = g.OrderBy(t => t.DurationSeconds).ToList();
            int i = 0;
            while (i < sorted.Count)
            {
                int j = i + 1;
                while (j < sorted.Count && sorted[j].DurationSeconds - sorted[j - 1].DurationSeconds <= DurationToleranceSec) j++;
                if (j - i > 1)
                {
                    var run = sorted.GetRange(i, j - i);
                    result.Add(new DuplicateGroup(KeyOf(run[0]), run[0].Artist ?? "", run[0].Title ?? "", run, $"{g.Key} {run[0].Duration}".Trim()));
                }
                i = j;
            }
        }
        return result.OrderByDescending(x => x.Tracks.Count).ThenBy(x => x.Artist).ToList();
    }
}
