using System.Text.RegularExpressions;

namespace Etiquetador.Core;

/// <summary>Valores de tag de un archivo (para el editor manual).</summary>
public sealed record TagValues(string Title, string Artist, string Album, string Genre, uint Year, uint Bpm, string Comment);

/// <summary>Lectura/escritura manual de tags de un archivo (editor). Escribe exactamente lo indicado.</summary>
public static class TagEditor
{
    public static TagValues Read(string path)
    {
        try
        {
            using var f = TagLib.File.Create(path);
            return new TagValues(
                f.Tag.Title ?? "",
                string.Join(", ", f.Tag.Performers ?? System.Array.Empty<string>()),   // coma como separador (coherente con la app)
                f.Tag.Album ?? "",
                f.Tag.JoinedGenres ?? "",
                f.Tag.Year,
                BpmEtiqueta.Leer(f.Tag),
                f.Tag.Comment ?? "");
        }
        catch { return new TagValues("", "", "", "", 0, 0, ""); }
    }

    /// <summary>Escribe los tags tal cual (siempre sobrescribe). Vacíos = se limpian.</summary>
    public static void Write(string path, string? title, string? artist, string? album,
        string? genre, uint year, uint bpm, string? comment)
    {
        ErroresDeArchivo.ExigirEscribible(path);
        using var f = Pipeline.Tagging.AbrirParaEscribir(path);   // TagLib no escribe AIFF-C: así el motivo sale en español
        f.Tag.Title = string.IsNullOrEmpty(title) ? null : title;
        f.Tag.Performers = SplitArtists(artist);
        f.Tag.Album = string.IsNullOrEmpty(album) ? null : album;
        f.Tag.Genres = string.IsNullOrWhiteSpace(genre) ? System.Array.Empty<string>() : new[] { genre };
        f.Tag.Year = year;
        f.Tag.BeatsPerMinute = bpm;
        f.Tag.Comment = string.IsNullOrEmpty(comment) ? null : comment;
        f.Save();
    }

    private static string[] SplitArtists(string? a)
        => string.IsNullOrWhiteSpace(a) ? System.Array.Empty<string>() : Regex.Split(a, @",\s*");

    /// <summary>Escribe solo BPM y clave musical (para importar de rekordbox). Devuelve true si tocó algo.</summary>
    public static bool WriteBpmKey(string path, uint bpm, string? key, bool overwrite)
        => ImportBpmKey(path, bpm, key, overwrite).Count > 0;

    /// <summary>
    /// Escribe BPM y clave (InitialKey) devolviendo los cambios por campo (valor anterior + escrito),
    /// para poder anotarlos en el manifiesto reversible. Vacío si no tocó nada.
    /// </summary>
    public static Dictionary<string, Pipeline.FieldChange> ImportBpmKey(string path, uint bpm, string? key, bool overwrite)
    {
        using var f = Pipeline.Tagging.AbrirParaEscribir(path);
        var log = PonerBpmKey(f, bpm, key, overwrite);
        if (log.Count == 0) return log;
        ErroresDeArchivo.ExigirEscribible(path);
        f.Save();
        return log;
    }

    /// <summary>
    /// Pone BPM y clave en la etiqueta de un archivo ya abierto, SIN guardarlo, y devuelve los cambios
    /// por campo. Va aparte para que quien escribe en miles de archivos (importar de rekordbox) pueda
    /// anotar el cambio en el historial para deshacer ANTES de guardar, y no guardar si no se pudo
    /// anotar: guardar primero y anotar después deja el archivo cambiado sin forma de deshacerlo
    /// cuando la anotación falla (hallazgo M10).
    /// </summary>
    public static Dictionary<string, Pipeline.FieldChange> PonerBpmKey(TagLib.File f, uint bpm, string? key, bool overwrite)
    {
        var log = new Dictionary<string, Pipeline.FieldChange>();
        var bpmActual = BpmEtiqueta.Leer(f.Tag);
        // Lo que ya está igual no se reescribe: repetir una importación no toca los archivos.
        if (bpm > 0 && bpm != bpmActual && (overwrite || bpmActual == 0))
        {
            log["Bpm"] = Pipeline.FieldChange.Num(bpmActual, bpm);
            f.Tag.BeatsPerMinute = bpm;
        }
        var tag = Pipeline.Tagging.SinAgrupar(f.Tag);
        var claveActual = tag.InitialKey ?? "";
        if (!string.IsNullOrWhiteSpace(key) && key != claveActual && (overwrite || string.IsNullOrWhiteSpace(claveActual)))
        {
            tag.InitialKey = key;
            // Hay formatos sin ese campo (WMA): solo se anota lo que de verdad ha quedado escrito.
            if (tag.InitialKey == key) log["Key"] = Pipeline.FieldChange.Str(claveActual, key);
        }
        return log;
    }
}
