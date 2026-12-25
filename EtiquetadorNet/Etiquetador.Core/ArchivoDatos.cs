using System.Text;
using System.Text.Json;

namespace Etiquetador.Core;

/// <summary>
/// Escritura y lectura de los archivos de datos de la aplicación -decisiones del usuario y cachés-
/// sin que un corte a media escritura ni un archivo dañado se lleven por delante lo guardado.
///
/// POR QUÉ. IgnoreList, ApplyMarks, AnalysisCache y ScanCache escribían directamente encima del
/// archivo, y al leer trataban cualquier error como «vacío». Si el proceso muere justo mientras se
/// guarda aplicadas.json (63 KB) o marcas-aplicar.json (84 KB) -un corte de luz, o el
/// Stop-Process -Force de Compilar-BeatTag.ps1 -CerrarApp-, el archivo queda truncado; el siguiente
/// arranque lo leía como vacío sin decir nada y el siguiente guardado lo pisaba: volvían a
/// proponerse canciones ya aplicadas y se perdían las 84 descartadas a mano.
///
/// Es la misma receta que ya usaban Dj/ArchivoJson y AppConfig: se escribe a un temporal y se
/// intercambia de golpe, y lo que no se entiende se aparta con otro nombre en vez de pisarlo. No se
/// reutiliza ArchivoJson porque serializa los enums como texto, y cambiaría el formato de unas
/// cachés que ya existen en disco.
/// </summary>
public static class ArchivoDatos
{
    /// <summary>
    /// Escribe <paramref name="contenido"/> en un temporal y lo intercambia con el archivo de una
    /// vez: un corte a media escritura deja el archivo anterior intacto. Devuelve "" si fue bien, o
    /// el motivo del fallo.
    /// </summary>
    public static string Escribir(string archivo, string contenido)
    {
        try
        {
            Sustituir(archivo, ConMarca(contenido));
            return "";
        }
        catch (Exception e) { return e.Message; }
    }

    /// <summary>
    /// UTF-8 con la marca de orden de bytes, como lo escribe File.WriteAllText con Encoding.UTF8: es el
    /// formato que ya tienen estos archivos en disco. Los del DJ (Dj/ArchivoJson) van sin ella.
    /// </summary>
    internal static byte[] ConMarca(string texto) => [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(texto)];

    /// <summary>Cuántas veces se intenta el intercambio si otro programa tiene abierto el archivo.</summary>
    private const int IntentosIntercambio = 3;

    /// <summary>Lo que se espera entre un intento y el siguiente. Corto: muchos guardados van en el hilo de la interfaz.</summary>
    private static readonly TimeSpan EsperaIntercambio = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Pone <paramref name="bytes"/> en lugar del archivo, de una vez: se escriben en un temporal, se
    /// vuelcan a disco y se intercambia. Si no se puede, lanza el motivo, el archivo se queda como
    /// estaba y no deja el temporal. Es la única receta de guardado de los datos: la usan
    /// <see cref="Escribir"/>, Dj/ArchivoJson y AppConfig, cada uno con su formato.
    ///
    ///   · Se vuelca ANTES de intercambiar: si se va la luz justo después, NTFS puede haber guardado el
    ///     renombrado y no los datos, y el archivo quedaría sin contenido (como en Mp3Gain.Apply).
    ///     MEDIDO por guardado: en un SSD añade entre 0 y 2 ms; en un disco duro, entre 25 y 90, y más de
    ///     300 si está ocupado con otra cosa.
    ///   · El intercambio se reintenta un par de veces: un antivirus o un programa de sincronización que
    ///     está leyendo el archivo lo impide, y suele ser cosa de un momento. Solo ante IOException: sin
    ///     permiso o de solo lectura (UnauthorizedAccessException) esperar no arregla nada.
    /// </summary>
    internal static void Sustituir(string archivo, byte[] bytes)
    {
        var tmp = archivo + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(archivo);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            Intercambiar(tmp, archivo);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Pone el temporal ya escrito en lugar del archivo, con los reintentos de <see cref="Sustituir"/>.
    /// Aparte para las huellas de audio, que se escriben sin montar antes cientos de megas en memoria.
    /// </summary>
    public static void Intercambiar(string tmp, string archivo)
    {
        for (var intento = 1; ; intento++)
        {
            try
            {
                if (File.Exists(archivo)) File.Replace(tmp, archivo, null);
                else File.Move(tmp, archivo);
                return;
            }
            catch (IOException) when (intento < IntentosIntercambio)
            {
                Dj.ArchivoJson.TrasIntentoFallido?.Invoke(archivo, intento);
                Thread.Sleep(EsperaIntercambio);
            }
        }
    }

    /// <summary>Serializa y escribe con <see cref="Escribir"/>. Devuelve "" si fue bien, o el motivo.</summary>
    public static string EscribirJson<T>(string archivo, T datos, JsonSerializerOptions? opciones = null)
    {
        string json;
        try { json = JsonSerializer.Serialize(datos, opciones); }
        catch (Exception e) { return e.Message; }
        return Escribir(archivo, json);
    }

    /// <summary>
    /// Lo leído de un archivo de datos.
    /// </summary>
    /// <param name="Datos">El contenido, o default si no existía o no se pudo leer.</param>
    /// <param name="Aviso">"" si todo fue normal; si no, qué ha pasado, para el registro.</param>
    /// <param name="NoSobrescribir">
    /// El archivo existe pero no se ha podido leer NI apartar. Quien llama no debe guardar encima:
    /// perdería un archivo que quizá está bien y solo estaba bloqueado por otro programa.
    /// </param>
    public sealed record Lectura<T>(T? Datos, string Aviso, bool NoSobrescribir);

    /// <summary>
    /// Lee un JSON.
    ///   - No existe: Datos = default, sin aviso.
    ///   - Existe pero su contenido no se entiende (truncado, a cero bytes, dañado): se aparta como
    ///     «archivo.ilegible_fecha» y se devuelve default con un aviso. El siguiente guardado empieza
    ///     de cero SIN destruir lo que había.
    ///   - No se puede ni abrir (bloqueado, sin permiso), o no se puede apartar: NoSobrescribir.
    /// </summary>
    public static Lectura<T> LeerJson<T>(string archivo, JsonSerializerOptions? opciones = null)
    {
        var nombre = Path.GetFileName(archivo);
        string texto;
        try
        {
            if (!File.Exists(archivo)) return new(default, "", false);
            texto = File.ReadAllText(archivo, Encoding.UTF8);
        }
        catch (Exception e)
        {
            // No se ha podido mirar dentro: no hay motivo para creer que esté dañado, así que ni se
            // aparta ni se deja pisar.
            return new(default, $"No se pudo leer {nombre} ({e.Message}); no se guardará encima mientras no se pueda leer.", true);
        }

        string motivo;
        try
        {
            var datos = JsonSerializer.Deserialize<T>(texto, opciones);
            if (datos != null) return new(datos, "", false);
            motivo = "contenido vacío";
        }
        catch (Exception e)   // lo que sea del contenido: un archivo dañado no puede impedir arrancar
        {
            motivo = e.Message;
        }

        var apartado = Apartar(archivo);
        return apartado.Length > 0
            ? new(default, $"{nombre} no se pudo leer ({motivo}); se ha apartado como {Path.GetFileName(apartado)} y se empieza de cero.", false)
            : new(default, $"{nombre} no se pudo leer ({motivo}) ni apartar; no se guardará encima.", true);
    }

    /// <summary>
    /// Lee una lista que el usuario edita a mano (alias y grafías de artista); si no existe, la crea con
    /// <paramref name="deFabrica"/>. Nunca lanza: si no se entiende devuelve default y, en
    /// <paramref name="aviso"/>, en qué línea está el error. Se toleran la coma final y los comentarios,
    /// como en la configuración.
    ///
    /// NO se aparta como en <see cref="LeerJson"/>: el usuario la está editando, y el siguiente arranque
    /// pondría en su lugar una de fábrica.
    /// </summary>
    internal static T? LeerEditable<T>(string archivo, T deFabrica, out string aviso)
    {
        const string mientras = "Mientras tanto solo se usan los nombres de fábrica.";
        var nombre = Path.GetFileName(archivo);
        aviso = "";
        try
        {
            if (File.Exists(archivo)) return JsonSerializer.Deserialize<T>(File.ReadAllText(archivo, Encoding.UTF8), AppConfig.JsonLectura);
            EscribirJson(archivo, deFabrica, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException e)
        {
            var linea = e.LineNumber is { } n ? $" cerca de la línea {n + 1}" : "";
            aviso = $"{nombre} tiene un error{linea} y no se ha podido leer (suele ser una coma o unas comillas que faltan). "
                  + $"{mientras} Corrígelo y vuelve a abrir BeatTag.";
        }
        catch (Exception e) { aviso = $"No se ha podido leer {nombre} ({e.Message}). {mientras}"; }
        return default;
    }

    /// <summary>
    /// Aparta un archivo que no se puede leer, con el sufijo «.ilegible_fecha» (el mismo que usa
    /// Dj/ArchivoJson). Devuelve la ruta nueva, o "" si no se pudo moverlo.
    /// </summary>
    public static string Apartar(string archivo)
    {
        var destino = archivo + $".ilegible_{DateTime.Now:yyyyMMdd_HHmmss}";
        try
        {
            if (File.Exists(destino)) destino += "_" + Guid.NewGuid().ToString("N")[..6];
            File.Move(archivo, destino);
            return destino;
        }
        catch { return ""; }
    }

    /// <summary>
    /// Como <see cref="Apartar"/>, pero COPIANDO: el original se queda donde estaba hasta que quien
    /// llama haya escrito algo mejor encima. Devuelve la ruta de la copia, o "" si no se pudo hacer.
    ///
    /// Es lo que necesita la configuración: si se mueve el original y el proceso muere antes de
    /// guardar lo rescatado, el siguiente arranque no encuentra nada y empieza de fábrica sin avisar.
    /// </summary>
    public static string CopiarApartado(string archivo)
    {
        var destino = archivo + $".ilegible_{DateTime.Now:yyyyMMdd_HHmmss}";
        try
        {
            if (File.Exists(destino)) destino += "_" + Guid.NewGuid().ToString("N")[..6];
            File.Copy(archivo, destino, overwrite: false);
            return destino;
        }
        catch { return ""; }
    }
}
