namespace Etiquetador.Core;

/// <summary>
/// Por qué no se puede escribir en un archivo, dicho de forma que se pueda resolver. El sistema da el
/// mismo «Access to the path is denied.», en inglés, si el archivo es de solo lectura y si lo tiene
/// abierto otro programa.
/// </summary>
public static class ErroresDeArchivo
{
    public const string SoloLectura = "El archivo es de solo lectura: quítale esa protección y vuelve a intentarlo";

    /// <summary>¿Tiene la marca de solo lectura? Si no se puede saber, no: lo dirá el intento de escribir.</summary>
    public static bool EsSoloLectura(string ruta)
    {
        try { return (File.GetAttributes(ruta) & FileAttributes.ReadOnly) != 0; }
        catch { return false; }
    }

    /// <summary>
    /// Lanza si el archivo es de solo lectura. TagLib lo abre sin protestar y falla al guardar, así que se
    /// llama cuando ya se sabe que hay algo que escribir y antes de anotarlo para deshacer. No al abrirlo:
    /// uno protegido que no necesita ningún cambio no es un fallo.
    /// </summary>
    public static void ExigirEscribible(string ruta)
    {
        if (EsSoloLectura(ruta)) throw new UnauthorizedAccessException(SoloLectura);
    }

    /// <summary>El sistema no lo deja usar porque otro programa lo tiene abierto (en Windows; macOS sí lo deja).</summary>
    public static bool EsArchivoAbierto(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION

    /// <summary>El motivo de un fallo al sustituir el archivo. Lo que no se reconoce (disco lleno, unidad desconectada…) se deja como lo dice el sistema.</summary>
    public static string Motivo(string ruta, Exception e) => e switch
    {
        UnauthorizedAccessException when EsSoloLectura(ruta) => SoloLectura,
        UnauthorizedAccessException => "Está abierto en otro programa (rekordbox, Serato…) o no tienes permiso para modificarlo",
        IOException io when EsArchivoAbierto(io) => "Está abierto en otro programa",
        _ => e.Message,
    };
}
