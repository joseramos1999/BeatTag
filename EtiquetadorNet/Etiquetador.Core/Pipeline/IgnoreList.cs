using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Etiquetador.Core.Pipeline;

/// <summary>
/// Canciones que el usuario ha descartado a mano ("Quitar de la lista"). Se guardan por ruta y se
/// excluyen del análisis y de la carga de la caché, para que no vuelvan a aparecer en Enriquecer.
/// </summary>
public sealed class IgnoreList
{
    private readonly string _file;
    private HashSet<string> _set = new(System.StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    // Se toca desde la interfaz, el hilo de un lote y el de deshacer.
    private readonly System.Threading.Lock _cerrojo = new();

    // El archivo existe pero no se pudo leer ni apartar: guardar encima lo sustituiría por lo poco
    // que haya en memoria. Mientras dure, Save no escribe.
    private bool _noSobrescribir;

    public IgnoreList(string file) { _file = file; Load(); }

    public int Count { get { lock (_cerrojo) return _set.Count; } }

    /// <summary>
    /// "" si se cargó con normalidad; si no, qué pasó con el archivo (apartado por ilegible, o
    /// bloqueado). Son decisiones hechas a mano: quien lo use debe enseñarlo, no callarlo.
    /// </summary>
    public string AvisoCarga { get; private set; } = "";

    /// <summary>Las rutas descartadas, ordenadas por nombre de archivo. Para poder elegir cual recuperar.</summary>
    public IReadOnlyList<string> Items { get { lock (_cerrojo) return _set.OrderBy(System.IO.Path.GetFileName, System.StringComparer.OrdinalIgnoreCase).ToList(); } }

    public bool Contains(string path) { lock (_cerrojo) return _set.Contains(path); }

    public void Add(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        using var _ = _cerrojo.EnterScope();
        if (_set.Add(path)) _dirty = true;
    }

    public void Remove(string path)
    {
        using var _ = _cerrojo.EnterScope();
        if (_set.Remove(path)) _dirty = true;
        if (_noSobrescribir) _quitadas.Add(path);
    }

    // Lo que se recuperó a mano mientras el archivo no se podía leer: al juntar con lo guardado
    // (ver Save) no puede volver.
    private readonly HashSet<string> _quitadas = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// El archivo se ha movido o renombrado (o se ha deshecho): si estaba en la lista, pasa a su
    /// ruta nueva. Devuelve si estaba. Sin esto, MEDIDO en una biblioteca real, se perdían 296
    /// aplicadas (Enriquecer las volvía a proponer) y 80 descartadas al organizarla.
    /// </summary>
    public bool Mover(string origen, string destino)
    {
        if (string.IsNullOrWhiteSpace(destino) || string.Equals(origen, destino, System.StringComparison.Ordinal)) return false;
        using var _ = _cerrojo.EnterScope();
        if (!_set.Remove(origen)) return false;
        if (_noSobrescribir) _quitadas.Add(origen);
        _set.Add(destino);
        _quitadas.Remove(destino);
        _dirty = true;
        return true;
    }

    /// <summary>Olvida las descartadas cuyos archivos ya no existen en la biblioteca.</summary>
    public void Prune(ISet<string> livePaths)
    {
        using var _ = _cerrojo.EnterScope();
        foreach (var k in _set.Where(k => !livePaths.Contains(k)).ToList()) { _set.Remove(k); _dirty = true; }
    }

    public void Clear()
    {
        using var _ = _cerrojo.EnterScope();
        _set.Clear();
        _dirty = false;
        try { if (File.Exists(_file)) File.Delete(_file); } catch { }
    }

    /// <summary>
    /// Guarda si hubo cambios, de forma atómica (temporal + sustitución). Devuelve "" si fue bien o
    /// no había nada que guardar, o el motivo del fallo; en ese caso los cambios siguen pendientes
    /// y el siguiente Save lo vuelve a intentar.
    /// </summary>
    public string Save()
    {
        using var _ = _cerrojo.EnterScope();
        if (!_dirty) return "";
        if (!Releer()) return AvisoCarga;
        var error = ArchivoDatos.EscribirJson(_file, _set);
        if (error.Length == 0) _dirty = false;
        return error;
    }

    /// <summary>
    /// Vuelve a intentar leer el archivo que al arrancar no se pudo leer, y si ya se puede, junta lo
    /// guardado con lo de esta sesión. Devuelve true si ya se puede guardar.
    ///
    /// Visto en revisión (T10): si descartadas.json estaba bloqueado un momento al arrancar (OneDrive,
    /// el antivirus), no se volvía a intentar nunca y todas las decisiones de la sesión se perdían
    /// al cerrar, sin aviso en la interfaz.
    /// </summary>
    public bool Releer()
    {
        using var _ = _cerrojo.EnterScope();
        if (!_noSobrescribir) return true;
        var leido = ArchivoDatos.LeerJson<HashSet<string>>(_file);
        AvisoCarga = leido.Aviso;
        if (leido.NoSobrescribir) return false;
        if (leido.Datos != null)
            foreach (var p in leido.Datos)
                if (!_quitadas.Contains(p)) _set.Add(p);
        _noSobrescribir = false;
        _quitadas.Clear();
        return true;
    }

    private void Load()
    {
        var leido = ArchivoDatos.LeerJson<HashSet<string>>(_file);
        AvisoCarga = leido.Aviso;
        _noSobrescribir = leido.NoSobrescribir;
        if (leido.Datos != null) _set = new HashSet<string>(leido.Datos, System.StringComparer.OrdinalIgnoreCase);
    }
}
