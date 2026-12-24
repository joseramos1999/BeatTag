using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Etiquetador.Core.Pipeline;

/// <summary>Escritura de tags con captura del valor ANTERIOR y el ESCRITO por campo (para deshacer con seguridad).</summary>
public static class Tagging
{
    /// <summary>
    /// Escribe los tags de <paramref name="info"/> según <paramref name="fields"/> y overwrite.
    /// Devuelve, por cada campo tocado, su valor anterior y el valor escrito.
    ///
    /// La carátula anterior se guarda como archivo en <paramref name="carpetaPortadas"/> (la carpeta
    /// «portadas» del directorio de deshacer) y su ruta queda anotada: ver <see cref="SustituirCaratula"/>.
    /// </summary>
    public static Dictionary<string, FieldChange> ApplyTags(ProcessResult info, bool overwrite, FieldFlags fields, TagLib.Picture? coverPic,
        string? carpetaPortadas = null)
    {
        var anioValido = TextUtils.Rx(@"^\d{4}$").IsMatch(info.Year);
        // Un año o un BPM escritos a mano que no se entienden: no se escribe nada y se dice, como en el
        // Editor. Descartarlos en silencio daba la canción por aplicada sin ellos.
        if (fields.Year && info.Year.Length > 0 && !anioValido && info.EsEditado(nameof(info.Year)))
            throw new FormatException($"No se ha escrito nada: el año «{info.Year}» no es válido. Escribe uno de cuatro cifras, como 2004, o deja la celda vacía.");
        if (fields.Bpm && info.Bpm.Length > 0 && BpmEtiqueta.DeTexto(info.Bpm) == 0 && info.EsEditado(nameof(info.Bpm)))
            throw new FormatException($"No se ha escrito nada: el BPM «{info.Bpm}» no es válido. Escribe uno como 128 o 127,5, o deja la celda vacía.");

        // Con «using»: si algo falla a mitad, el archivo no se queda abierto (y bloqueado en Windows).
        using var f = AbrirParaEscribir(info.FilePath, conEspacio: false);
        var tag = f.Tag;
        var log = new Dictionary<string, FieldChange>();
        // Lo que el usuario ha escrito a mano en la tabla se escribe siempre: «Sobrescribir» decide
        // sobre lo que propone el catálogo.
        bool Pisa(string campo) => overwrite || info.EsEditado(campo);

        if (fields.Genre && Ai.GenerosIa.ValoresParaEscribir(info.Genre) is { Length: > 0 } generos
            && (Pisa(nameof(info.Genre)) || string.IsNullOrEmpty(tag.JoinedGenres)))
        {
            var old = tag.Genres.ToList();
            log["Genre"] = FieldChange.Arr(old, generos);
            tag.Genres = generos;
        }
        if (fields.Album && info.Album.Length > 0 && (Pisa(nameof(info.Album)) || string.IsNullOrEmpty(tag.Album)))
        {
            log["Album"] = FieldChange.Str(tag.Album ?? "", info.Album);
            tag.Album = info.Album;
        }
        // El mismo año no se reescribe: TagLib dejaría una fecha completa («2019-05-23») en «2019», y
        // deshacer solo puede devolver el año.
        if (fields.Year && anioValido && (Pisa(nameof(info.Year)) || tag.Year == 0)
            && uint.Parse(info.Year) is var ny && ny != tag.Year)
        {
            log["Year"] = FieldChange.Num(tag.Year, ny);
            tag.Year = ny;
        }
        if (fields.Artist && info.Artist.Length > 0 && (Pisa(nameof(info.Artist)) || string.IsNullOrEmpty(tag.JoinedPerformers)))
        {
            var old = tag.Performers.ToList();
            var neu = PartirInterpretes(info.Artist).ToList();
            log["Artist"] = FieldChange.Arr(old, neu);
            tag.Performers = neu.ToArray();
        }
        if (fields.Title && info.Title.Length > 0 && (Pisa(nameof(info.Title)) || string.IsNullOrEmpty(tag.Title)))
        {
            log["Title"] = FieldChange.Str(tag.Title ?? "", info.Title);
            tag.Title = info.Title;

            // Quién firma la versión, en su propio campo (TPE4 en ID3, REMIXEDBY en Vorbis):
            // rekordbox y Serato lo enseñan en su columna y dejan filtrar y ordenar por él. Hasta
            // ahora solo acababa como texto dentro del título, y para reunir todas las ediciones de
            // «Miguel Roma» o «Alex Cortes» había que buscar dentro de los títulos. Va con el título
            // porque es la misma información: si el título no se escribe, esto tampoco.
            // Sale de RemixerTag y no de Remixer: lo que guardó en la caché una versión anterior no
            // lo trae, y su Remixer en bruto no debe acabar en el tag (ver ProcessResult.RemixerTag).
            // Si el usuario ha corregido el título y ya no lo nombra, ha descartado esa versión.
            var remixer = info.RemixerTag ?? "";
            var conRemixer = SinAgrupar(tag);
            if (remixer.Length > 0 && (overwrite || string.IsNullOrEmpty(conRemixer.RemixedBy))
                && (!info.EsEditado(nameof(info.Title)) || info.Title.Contains(remixer, StringComparison.OrdinalIgnoreCase)))
            {
                var antes = conRemixer.RemixedBy ?? "";
                conRemixer.RemixedBy = remixer;
                // Hay formatos sin ese campo: solo se anota lo que de verdad ha quedado escrito.
                if ((conRemixer.RemixedBy ?? "") == remixer) log["Remixer"] = FieldChange.Str(antes, remixer);
            }
        }
        var bpmActual = BpmEtiqueta.Leer(tag);
        if (fields.Bpm && BpmEtiqueta.DeTexto(info.Bpm) is var nb and > 0 && nb != bpmActual && EscribeBpm(info, bpmActual, overwrite))
        {
            try
            {
                log["Bpm"] = FieldChange.Num(bpmActual, nb);
                tag.BeatsPerMinute = nb;
            }
            catch { /* algunos formatos no admiten BPM */ }
        }
        if (coverPic != null)
        {
            var cambio = SustituirCaratula(tag, coverPic, overwrite, carpetaPortadas);
            if (cambio != null) log["Cover"] = cambio;
        }
        EscribirIsrc(SinAgrupar(tag), info, fields, log);
        if (log.Count == 0) return log;   // nada que escribir: el archivo se queda como está

        ErroresDeArchivo.ExigirEscribible(info.FilePath);
        // Aquí y no al abrirlo: una propuesta que solo cambia el nombre no necesita espacio.
        ComprobarEspacio(info.FilePath, coverPic?.Data?.Count ?? 0);
        f.Save();
        f.Dispose();
        AnotarLoReleido(info.FilePath, log);
        return log;
    }

    /// <summary>
    /// Pone en el registro lo que de verdad quedó escrito en las listas (artista y género).
    ///
    /// POR QUÉ. MEDIDO con TagLib# 2.3: en ID3v2.3 una lista se guarda en un solo texto y al leerla se
    /// parte por «/». Un género del catálogo como «Rap/Hip Hop» o un artista como «AC/DC» vuelven
    /// como dos valores, y deshacer, que compara lo que hay en el archivo con lo anotado, los daba por
    /// cambiados a mano y no los devolvía. Es lo mismo que resuelven Unificar géneros (Relectura) y el
    /// Asistente (EtiquetasPorReglas.Corregidos); aquí basta con corregir el registro, porque
    /// ApplyEngine lo anota después de escribir. Solo se relee si hay alguna barra o algún «;».
    /// </summary>
    internal static void AnotarLoReleido(string ruta, Dictionary<string, FieldChange> log)
    {
        if (!Dj.EtiquetasPorReglas.HayQueReleer(log)) return;
        try
        {
            using var releido = TagLib.File.Create(ruta);
            foreach (var (campo, cambio) in Dj.EtiquetasPorReglas.Corregidos(releido.Tag, log)) log[campo] = cambio;
        }
        catch { /* sin releer se anota lo pedido: deshacer lo dará por cambiado a mano y no lo tocará */ }
    }

    /// <summary>
    /// Abre el archivo con TagLib para cambiar sus etiquetas. Un AIFF-C, que TagLib no sabe abrir,
    /// se rechaza con un texto claro (<see cref="LectorAiff.TextoNoSeEscribe"/>): antes llegaba a la
    /// lista de Enriquecer el «File form type is not AIFF» de TagLib, en inglés y sin decir qué hacer.
    /// Lo demás lanza lo mismo que TagLib. Uno de solo lectura se abre: antes de escribir en él hay que
    /// llamar a <see cref="ErroresDeArchivo.ExigirEscribible"/>.
    ///
    /// Con el disco casi lleno también se rechaza (ver <see cref="ComprobarEspacio"/>).
    /// </summary>
    /// <param name="conEspacio">false si quien llama comprueba el espacio por su cuenta antes de guardar.</param>
    public static TagLib.File AbrirParaEscribir(string ruta, bool conEspacio = true)
    {
        if (conEspacio) ComprobarEspacio(ruta);

        try { return TagLib.File.Create(ruta); }
        catch (Exception e) when (e is not IOException and not UnauthorizedAccessException && LectorAiff.EsAifc(ruta))
        {
            throw new NotSupportedException(LectorAiff.TextoNoSeEscribe, e);
        }
    }

    /// <summary>
    /// Falla si no queda sitio para guardar las etiquetas. TagLib se lo hace a la etiqueta moviendo el
    /// audio dentro del propio archivo: si el disco se llena a mitad, el guardado falla y la canción pierde
    /// el final sin copia de la que recuperarlo. MEDIDO en canciones de 60 s con una carátula de 200 KB y
    /// el disco lleno (simulado): el MP3 se quedaba en 54,9 s, el FLAC en 56,9 y el OGG en 30,4.
    /// </summary>
    /// <param name="crece">Bytes que se van a añadir y pueden pasar del margen (una carátula).</param>
    private static void ComprobarEspacio(string ruta, long crece = 0)
    {
        long libre;
        try { libre = EspacioLibre(ruta); }
        catch { return; }   // no se puede consultar (una carpeta de red): se sigue
        if (libre < MargenDeEspacio + crece)
            throw new IOException($"No hay espacio suficiente en el disco (quedan {libre / (1024 * 1024)} MB libres). Las etiquetas no se han cambiado.");
    }

    /// <summary>Lo que debe quedar libre para escribir: más de lo que crece cualquier etiqueta normal.</summary>
    internal const long MargenDeEspacio = 20L * 1024 * 1024;

    /// <summary>Bytes libres en el disco de un archivo. Las pruebas ponen aquí un disco lleno.</summary>
    internal static Func<string, long> EspacioLibre = ruta => new DriveInfo(ruta).AvailableFreeSpace;

    /// <summary>
    /// La etiqueta en la que leer y escribir la tonalidad, el remixer y el ISRC. En OGG y Opus la que
    /// da TagLib agrupa los comentarios de todos los flujos y no tiene esos tres campos: los lee vacíos y
    /// al escribirlos no hace nada, sin avisar. El comentario del primer flujo, donde TagLib escribe
    /// también los demás campos, sí los tiene. En el resto de formatos es la misma etiqueta.
    /// </summary>
    public static TagLib.Tag SinAgrupar(TagLib.Tag tag)
        => tag is TagLib.Ogg.GroupedComment ogg ? ogg.Comments.FirstOrDefault() ?? tag : tag;

    /// <summary>Clave del ISRC en el manifiesto de deshacer (la restaura UndoEngine).</summary>
    public const string IsrcField = "Isrc";

    /// <summary>
    /// Escribe el ISRC (TSRC en ID3, también en AIFF y WAV con ID3; ISRC en Vorbis; su átomo en MP4)
    /// si el usuario lo ha activado en Ajustes (C14). Solo rellena: un ISRC que el archivo ya trae no
    /// se sustituye ni con «Sobrescribir», porque suele venir de la tienda y es el de ESE archivo,
    /// mientras que el del catálogo es el de la pista que se encontró. Tampoco se escribe si el usuario
    /// ha cambiado a mano el artista o el título de la propuesta (ver ProcessResult.IsrcVigente).
    /// Queda anotado para deshacer; un formato sin ese campo no anota nada.
    /// </summary>
    private static void EscribirIsrc(TagLib.Tag tag, ProcessResult info, FieldFlags fields, Dictionary<string, FieldChange> log)
    {
        var isrc = info.IsrcVigente;
        if (!fields.Isrc || isrc.Length == 0 || !string.IsNullOrEmpty(tag.ISRC)) return;
        try { tag.ISRC = isrc; }
        catch { return; /* el formato no lo admite */ }
        if ((tag.ISRC ?? "") == isrc) log[IsrcField] = FieldChange.Str("", isrc);
    }

    // Artistas cuyo nombre lleva una coma. Partir el crédito por comas los rompía en dos intérpretes
    // («Tyler, The Creator» → «Tyler» y «The Creator»), y rekordbox y Serato, que leen cada valor
    // del tag como un artista, los separaban. Pendiente anotado por el equipo «nombres» en la tanda 1
    // (que el catálogo diera los artistas como lista); esta lista cubre los casos conocidos sin tener
    // que cambiar todos los proveedores.
    private static readonly HashSet<string> NombresConComa = new(StringComparer.Ordinal)
    {
        TextUtils.Nk("Tyler, The Creator"), TextUtils.Nk("Earth, Wind & Fire"), TextUtils.Nk("Crosby, Stills & Nash"),
        TextUtils.Nk("Crosby, Stills, Nash & Young"), TextUtils.Nk("Emerson, Lake & Palmer"),
        TextUtils.Nk("Blood, Sweat & Tears"), TextUtils.Nk("Peter, Paul and Mary"), TextUtils.Nk("Now, Now"),
    };

    /// <summary>
    /// Los intérpretes de un crédito «A, B, C» para escribirlos como valores separados del tag,
    /// sin partir los nombres que llevan coma («Tyler, The Creator, Kali Uchis» → «Tyler, The
    /// Creator» y «Kali Uchis»).
    /// </summary>
    public static IReadOnlyList<string> PartirInterpretes(string? credito)
    {
        var trozos = TextUtils.Rx(@",\s*").Split(credito ?? "");
        var partes = new List<string>();
        for (var i = 0; i < trozos.Length; i++)
        {
            var hasta = i;
            for (var j = trozos.Length - 1; j > i; j--)
                if (NombresConComa.Contains(TextUtils.Nk(string.Join(" ", trozos[i..(j + 1)])))) { hasta = j; break; }
            partes.Add(string.Join(", ", trozos[i..(hasta + 1)]));
            i = hasta;
        }
        return partes;
    }

    /// <summary>
    /// Pone <paramref name="nueva"/> como carátula frontal. Devuelve el cambio para el registro de
    /// deshacer, o null si no se ha tocado nada.
    ///
    /// Antes se sustituían TODAS las imágenes del archivo aunque «Sobrescribir» estuviera desactivado,
    /// y deshacer no la devolvía: un DJ con portadas propias que aplicaba 2.000 canciones con
    /// carátula del catálogo las perdía todas. Ahora:
    ///   · solo se pone si «Sobrescribir» está activado o el archivo no tenía carátula;
    ///   · solo se cambia la frontal (la que lleva ese tipo o, si ninguna lo lleva, la primera de
    ///     tipo «Otro», que es como la guardan muchos programas); contraportada, artista y demás se
    ///     quedan;
    ///   · la anterior se guarda ANTES como archivo, con el SHA-1 de sus bytes por nombre, y el
    ///     cambio se anota con su ruta absoluta (o "" si no había carátula) para que deshacer la
    ///     restaure. Si no se puede guardar, la carátula no se toca: sin copia no hay marcha atrás.
    /// </summary>
    public static FieldChange? SustituirCaratula(TagLib.Tag tag, TagLib.IPicture nueva, bool overwrite, string? carpetaPortadas)
    {
        var imagenes = (tag.Pictures ?? Array.Empty<TagLib.IPicture>()).ToList();
        var idx = IndiceCaratula(tag, imagenes);
        if (idx >= 0 && !overwrite) return null;

        var anterior = "";
        if (idx >= 0)
        {
            anterior = GuardarCaratula(imagenes[idx], carpetaPortadas);
            if (anterior.Length == 0) return null;
        }

        // Copia propia: la imagen descargada se comparte entre todos los archivos de la tirada.
        var pic = new TagLib.Picture(nueva) { Type = TagLib.PictureType.FrontCover };
        if (idx >= 0) imagenes[idx] = pic;
        else imagenes.Insert(0, pic);
        tag.Pictures = imagenes.ToArray();
        // Con la huella de la que se pone: deshacer solo la quita si sigue siendo esta. La marca es
        // la del contrato de UndoEngine (antes había aquí una constante duplicada).
        return FieldChange.Portada(anterior, pic.Data?.Data);
    }

    /// <summary>
    /// Posición de la primera imagen que es portada, o -1. Un M4A no guarda qué es cada imagen porque todas
    /// son portadas, y TagLib lo deduce de sus bytes: a un JPEG con bytes de más al final no le da ningún
    /// tipo. Solo en M4A: en un MP3, lo que llega sin tipo no es una imagen (los datos de Serato).
    /// </summary>
    internal static int IndicePortada(TagLib.Tag tag, IReadOnlyList<TagLib.IPicture> imagenes)
    {
        if (tag.TagTypes.HasFlag(TagLib.TagTypes.Apple)) return imagenes.Count > 0 ? 0 : -1;
        for (int i = 0; i < imagenes.Count; i++)
            if (imagenes[i].Type == TagLib.PictureType.FrontCover) return i;
        return -1;
    }

    /// <summary>Posición de la carátula frontal (<see cref="IndicePortada"/>) o, si no hay, la primera de tipo «Otro». -1 si no hay.</summary>
    private static int IndiceCaratula(TagLib.Tag tag, IReadOnlyList<TagLib.IPicture> imagenes)
    {
        if (IndicePortada(tag, imagenes) is >= 0 and var portada) return portada;
        for (int i = 0; i < imagenes.Count; i++)
            if (imagenes[i].Type == TagLib.PictureType.Other) return i;
        return -1;
    }

    /// <summary>
    /// Guarda la imagen en la carpeta dada con un nombre único (SHA-1 de los bytes + extensión según
    /// su contenido o su tipo MIME) y devuelve la ruta absoluta, o "" si no se ha podido. Si ya existe
    /// un archivo con esos bytes se reutiliza: la misma portada en cien canciones se guarda una vez.
    /// </summary>
    public static string GuardarCaratula(TagLib.IPicture imagen, string? carpeta)
    {
        if (string.IsNullOrEmpty(carpeta)) return "";
        try
        {
            var datos = imagen.Data?.Data ?? Array.Empty<byte>();
            if (datos.Length == 0) return "";
            var nombre = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(datos)).ToLowerInvariant()
                       + ExtensionImagen(datos, imagen.MimeType);
            Directory.CreateDirectory(carpeta);
            var ruta = Path.GetFullPath(Path.Combine(carpeta, nombre));
            // Con otro tamaño es una copia que se quedó a medias (disco lleno, cierre a mitad): se rehace.
            if (new FileInfo(ruta) is not { Exists: true } copia || copia.Length != datos.Length) File.WriteAllBytes(ruta, datos);
            // Reutilizada: se le pone la fecha de hoy. La poda (UndoEngine.PodarPortadas) respeta las
            // copias recientes porque la línea del manifiesto que la cita se escribe DESPUÉS; con la
            // fecha vieja, una copia reutilizada podría borrarse justo en ese hueco.
            else File.SetLastWriteTime(ruta, DateTime.Now);
            return ruta;
        }
        catch { return ""; }
    }

    /// <summary>Extensión por el contenido (los primeros bytes mandan: el MIME declarado a veces miente) y si no, por el MIME.</summary>
    private static string ExtensionImagen(byte[] d, string? mime)
    {
        if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return ".jpg";
        if (d.Length >= 4 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) return ".png";
        if (d.Length >= 3 && d[0] == 0x47 && d[1] == 0x49 && d[2] == 0x46) return ".gif";
        if (d.Length >= 2 && d[0] == 0x42 && d[1] == 0x4D) return ".bmp";
        if (d.Length >= 12 && d[0] == 0x52 && d[1] == 0x49 && d[2] == 0x46 && d[3] == 0x46
            && d[8] == 0x57 && d[9] == 0x45 && d[10] == 0x42 && d[11] == 0x50) return ".webp";
        return (mime ?? "").ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/bmp" => ".bmp",
            "image/webp" => ".webp",
            _ => ".jpg",
        };
    }

    /// <summary>
    /// ¿Aplicar esta propuesta cambiaría algo de verdad? Si no, no merece la pena enseñarla: en una
    /// biblioteca ya ordenada la lista se llena de filas que dejan el archivo exactamente igual.
    ///
    /// Replica las mismas condiciones que <see cref="ApplyTags"/>: un campo solo cuenta si se iba a
    /// escribir. Con "Sobrescribir" desactivado, una diferencia en un campo que YA tiene valor no se
    /// llega a aplicar, así que tampoco es un cambio.
    ///
    /// Va aquí, junto a ApplyTags, para que las dos reglas se lean de un vistazo y no se separen.
    /// </summary>
    public static bool WouldChange(ProcessResult info, Track actual, bool overwrite, FieldFlags fields)
    {
        // Renombrado: lo que se compara es el nombre, no la ruta.
        var nombreActual = Path.GetFileName(actual.FilePath);
        if (info.New.Length > 0 && !string.Equals(info.New.Trim(), nombreActual, StringComparison.Ordinal))
            return true;

        if (Escribe(fields.Title, info.Title, actual.Title, overwrite)
            && !string.Equals(info.Title, actual.Title ?? "", StringComparison.Ordinal)) return true;

        if (Escribe(fields.Artist, info.Artist, actual.Artist, overwrite)
            && !string.Equals(info.Artist, actual.Artist ?? "", StringComparison.Ordinal)) return true;

        if (Escribe(fields.Album, info.Album, actual.Album, overwrite)
            && !string.Equals(info.Album, actual.Album ?? "", StringComparison.Ordinal)) return true;

        if (Escribe(fields.Genre, info.Genre, actual.Genre, overwrite)
            && !string.Equals(info.Genre, actual.Genre ?? "", StringComparison.Ordinal)) return true;

        if (fields.Year && TextUtils.Rx(@"^\d{4}$").IsMatch(info.Year) && (overwrite || actual.Year == 0)
            && uint.Parse(info.Year) != actual.Year) return true;

        if (fields.Bpm && BpmEtiqueta.DeTexto(info.Bpm) is var bpm and > 0 && EscribeBpm(info, actual.Bpm, overwrite)
            && bpm != actual.Bpm) return true;

        return false;
    }

    /// <summary>
    /// Cuánto cambia el archivo si se aplica la propuesta, de 0 a 10. Sirve para apartar de la
    /// lista los retoques cosméticos y dejar a la vista lo que de verdad merece una revisión.
    ///
    /// Cómo se reparte:
    ///   · Nombre del archivo — hasta 6 puntos, según lo distinto que sea, de modo que un renombrado
    ///     completo supera el umbral por sí solo. Corregir un acento o un
    ///     espacio apenas suma; pasar de "pista01.mp3" a "Artista - Título.mp3" suma casi todo.
    ///   · Rellenar un tag vacío — 2 puntos. Es información nueva, lo que más aporta.
    ///   · Corregir un tag que ya tenía valor — hasta 1,5, según lo distinto que sea el valor.
    ///
    /// Solo cuentan los campos que se llegarían a escribir, con las mismas condiciones que
    /// <see cref="ApplyTags"/>: un campo apagado en las opciones, o uno que ya tiene valor con
    /// "Sobrescribir" desactivado, no suman porque no se van a tocar.
    /// </summary>
    public static double ChangeIndex(ProcessResult info, Track actual, bool overwrite, FieldFlags fields)
    {
        double p = 0;

        // El nombre es lo más visible y lo que más molesta si está mal, así que pesa lo que más.
        // Se compara en crudo, no normalizado: así un acento o una mayúscula suman algo, poco.
        var nombreActual = Path.GetFileName(actual.FilePath);
        if (info.New.Length > 0 && !string.Equals(info.New.Trim(), nombreActual, StringComparison.Ordinal))
            p += 6.0 * Distancia(nombreActual, info.New.Trim());

        p += PuntosTag(fields.Title, info.Title, actual.Title, overwrite);
        p += PuntosTag(fields.Artist, info.Artist, actual.Artist, overwrite);
        p += PuntosTag(fields.Album, info.Album, actual.Album, overwrite);
        p += PuntosTag(fields.Genre, info.Genre, actual.Genre, overwrite);

        // Año y BPM son un número: o está o no está, no hay medias tintas.
        if (fields.Year && TextUtils.Rx(@"^\d{4}$").IsMatch(info.Year) && (overwrite || actual.Year == 0)
            && uint.Parse(info.Year) != actual.Year)
            p += actual.Year == 0 ? 2.0 : 1.5;

        if (fields.Bpm && BpmEtiqueta.DeTexto(info.Bpm) is var bpm and > 0 && EscribeBpm(info, actual.Bpm, overwrite)
            && bpm != actual.Bpm)
            p += actual.Bpm == 0 ? 2.0 : 1.5;

        return Math.Round(Math.Min(10.0, p), 1);
    }

    /// <summary>Puntos de un tag: 2 si se rellena uno vacío, hasta 1,5 si se corrige uno existente.</summary>
    private static double PuntosTag(bool activado, string propuesto, string? actual, bool overwrite)
    {
        if (!Escribe(activado, propuesto, actual, overwrite)) return 0;
        if (string.IsNullOrEmpty(actual)) return 2.0;                     // información nueva
        if (string.Equals(propuesto, actual, StringComparison.Ordinal)) return 0;
        return 1.5 * Distancia(actual, propuesto);
    }

    /// <summary>
    /// Lo distinto que son dos textos, de 0 (iguales) a 1 (nada que ver).
    ///
    /// Se miran DOS cosas y se toma la mayor, porque cada una ve lo que a la otra se le escapa:
    ///
    ///   · Caracteres (Jaro-Winkler). Capta las erratas y los retoques finos, pero no se entera de
    ///     que falte una palabra: si las letras son casi las mismas, le da igual.
    ///   · Palabras. Capta lo estructural: añadir "(Extended)" o el artista invitado cambia poco el
    ///     texto y mucho el significado. Medido sobre renombrados reales, sin esto un
    ///     "Limbo" -> "Limbo (Extended)" se quedaba en 0,2 y se filtraba.
    ///
    /// La similitud de Jaro-Winkler no llega a 0 con textos reales: dos nombres sin ninguna
    /// relación rondan 0,3, no 0. Por eso se reescala: a partir de 0,45 de diferencia se considera
    /// "otro nombre" y puntúa el máximo, y por debajo de 0,05 -un acento, un espacio- no puntúa.
    /// </summary>
    private static double Distancia(string a, string b)
    {
        var porCaracter = 1.0 - Matching.JaroWinkler(a ?? "", b ?? "");
        var d = Math.Max(porCaracter, PorPalabras(a, b));

        const double minimo = 0.05, tope = 0.45;
        return Math.Clamp((d - minimo) / (tope - minimo), 0.0, 1.0);
    }

    /// <summary>Proporción de palabras que no comparten los dos textos.</summary>
    private static double PorPalabras(string? a, string? b)
    {
        var pa = Palabras(a);
        var pb = Palabras(b);
        if (pa.Count == 0 && pb.Count == 0) return 0;

        var comunes = pa.Intersect(pb).Count();
        var union = pa.Union(pb).Count();
        return union == 0 ? 0 : 1.0 - (double)comunes / union;
    }

    private static HashSet<string> Palabras(string? s)
        => TextUtils.Rx(@"[^a-z0-9]+").Split(TextUtils.ToAscii(s ?? "").ToLowerInvariant())
                .Where(w => w.Length > 1)
                .ToHashSet();

    /// <summary>
    /// Si el BPM se llegaría a escribir. Un BPM que ya tiene el archivo no se sustituye por el del
    /// catálogo ni con «Sobrescribir» activado: el del archivo suele salir de analizar el audio
    /// (rekordbox, Serato), y el del catálogo es el de la pista que se encontró, que en una edición de
    /// DJ ni siquiera es la misma. Con «Sobrescribir» sí se sustituye por el que declara el nombre, y
    /// siempre por el que el usuario haya escrito a mano en la tabla.
    /// </summary>
    private static bool EscribeBpm(ProcessResult info, uint actual, bool overwrite)
    {
        if (actual == 0 || info.EsEditado(nameof(info.Bpm))) return true;
        if (!overwrite) return false;
        return info.BpmCatalogo.Length == 0 || info.Bpm != info.BpmCatalogo;
    }

    /// <summary>Si ese campo se llegaría a escribir, con las mismas reglas que ApplyTags.</summary>
    private static bool Escribe(bool activado, string propuesto, string? actual, bool overwrite)
        => activado && propuesto.Length > 0 && (overwrite || string.IsNullOrEmpty(actual));
}
