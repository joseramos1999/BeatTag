using System.Collections.Generic;

namespace Etiquetador.Core.Pipeline;

/// <summary>
/// Recuerda qué casillas "Aplicar" ha tocado el usuario en Enriquecer.
///
/// Revisar cientos de propuestas es trabajo de un rato largo, y hasta ahora cerrar la aplicación a
/// media revisión lo tiraba entero: al volver, todas las casillas aparecían otra vez como las dejó
/// el análisis. Aquí se guarda SOLO lo que el usuario ha cambiado a mano, no el estado de todas las
/// filas: si mañana una propuesta cambia de confianza, su valor por defecto vuelve a decidirlo el
/// análisis, que es lo correcto, y solo manda la decisión explícita de la persona.
/// </summary>
public sealed class ApplyMarks
{
    private readonly string _file;
    private Dictionary<string, bool> _map = new(System.StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    // Se toca desde la interfaz, el hilo de un lote y el de deshacer.
    private readonly System.Threading.Lock _cerrojo = new();

    public ApplyMarks(string file) { _file = file; Load(); }

    public int Count { get { lock (_cerrojo) return _map.Count; } }

    /// <summary>Lo que el usuario decidió para este archivo, o null si nunca tocó su casilla.</summary>
    public bool? Get(string path) { lock (_cerrojo) return _map.TryGetValue(path, out var v) ? v : null; }

    public void Set(string path, bool apply)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        using var _ = _cerrojo.EnterScope();
        if (_map.TryGetValue(path, out var v) && v == apply) return;
        _map[path] = apply;
        _dirty = true;
    }

    /// <summary>Olvida la decisión de un archivo (al aplicarlo o descartarlo ya no hace falta).</summary>
    public void Forget(string path)
    {
        using var _ = _cerrojo.EnterScope();
        if (_map.Remove(path)) _dirty = true;
        if (_noSobrescribir) _olvidadas.Add(path);
    }

    /// <summary>
    /// Olvida de una vez las decisiones cuya clave cumpla la condición (para podar las que ya no
    /// sirven sin recorrer el mapa una vez por canción). Devuelve cuántas.
    /// </summary>
    public int OlvidarSi(System.Func<string, bool> condicion)
    {
        using var _ = _cerrojo.EnterScope();
        var fuera = new List<string>();
        foreach (var clave in _map.Keys) if (condicion(clave)) fuera.Add(clave);
        foreach (var clave in fuera) _map.Remove(clave);
        if (fuera.Count > 0) _dirty = true;
        return fuera.Count;
    }

    /// <summary>
    /// Separa la ruta de la huella en la clave de una casilla («ruta␟huella», EnrichViewModel.ClaveMarca).
    /// Las casillas de versiones antiguas se guardaban solo con la ruta.
    /// </summary>
    public const char SeparadorHuella = '\u001F';

    private static bool EsDe(string clave, string ruta)
        => clave.StartsWith(ruta, System.StringComparison.OrdinalIgnoreCase)
           && (clave.Length == ruta.Length || clave[ruta.Length] == SeparadorHuella);

    /// <summary>Olvida todas las casillas de un archivo: la que lleva solo la ruta y las de cada propuesta. Devuelve cuántas.</summary>
    public int OlvidarArchivo(string ruta) => OlvidarSi(clave => EsDe(clave, ruta));

    /// <summary>
    /// El archivo se ha movido o renombrado (o se ha deshecho): sus casillas pasan a la ruta nueva,
    /// la que lleva solo la ruta y las de cada propuesta («ruta␟huella»). Devuelve cuántas. Sin esto,
    /// MEDIDO en una biblioteca real, organizarla perdía 142 decisiones tomadas a mano en Enriquecer.
    /// </summary>
    public int Mover(string origen, string destino) => Mover(new[] { (origen, destino) });

    /// <summary>
    /// Lo mismo con muchos archivos, recorriendo las casillas una sola vez. MEDIDO con 20.000 canciones
    /// movidas y 2.000 casillas: buscarlas archivo por archivo era lo que más tardaba de 14 s.
    /// </summary>
    public int Mover(IEnumerable<(string Origen, string Destino)> movidas)
    {
        var destinos = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var (origen, destino) in movidas)
            if (!string.IsNullOrWhiteSpace(destino) && !string.Equals(origen, destino, System.StringComparison.Ordinal))
                destinos[origen] = destino;
        if (destinos.Count == 0) return 0;

        using var _ = _cerrojo.EnterScope();
        var suyas = new List<(string Clave, string Nueva, bool Valor)>();
        foreach (var (clave, valor) in _map)
        {
            var corte = clave.IndexOf(SeparadorHuella);
            if (destinos.TryGetValue(corte < 0 ? clave : clave[..corte], out var destino))
                suyas.Add((clave, corte < 0 ? destino : destino + clave[corte..], valor));
        }
        foreach (var (clave, _, _) in suyas)
        {
            _map.Remove(clave);
            if (_noSobrescribir) _olvidadas.Add(clave);
        }
        foreach (var (_, nueva, valor) in suyas)
        {
            _map[nueva] = valor;
            _olvidadas.Remove(nueva);
        }
        if (suyas.Count > 0) _dirty = true;
        return suyas.Count;
    }

    public void Clear()
    {
        using var _ = _cerrojo.EnterScope();
        if (_noSobrescribir) { _vaciadas = true; _dirty = true; }
        if (_map.Count == 0) return;
        _map.Clear();
        _dirty = true;
    }

    /// <summary>
    /// "" si se cargó con normalidad; si no, qué pasó con el archivo. Un archivo dañado no impide
    /// arrancar -se empieza sin marcas-, pero ya no se vacía en silencio: se aparta como
    /// «.ilegible_fecha» y aquí queda dicho.
    /// </summary>
    public string AvisoCarga { get; private set; } = "";

    // El archivo existe pero no se pudo leer ni apartar: guardar encima lo sustituiría por lo poco
    // que haya en memoria. Mientras dure, Save no escribe.
    private bool _noSobrescribir;

    public void Load()
    {
        var leido = ArchivoDatos.LeerJson<Dictionary<string, bool>>(_file);
        AvisoCarga = leido.Aviso;
        _noSobrescribir = leido.NoSobrescribir;
        if (leido.Datos != null) _map = new Dictionary<string, bool>(leido.Datos, System.StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Guarda si hubo cambios, de forma atómica (temporal + sustitución): marcas-aplicar.json pesa
    /// unos 84 KB y un corte a media escritura lo dejaba truncado. Devuelve "" si fue bien o no
    /// había nada que guardar, o el motivo del fallo (los cambios siguen pendientes).
    /// </summary>
    public string Save()
    {
        using var _ = _cerrojo.EnterScope();
        if (!_dirty) return "";
        if (!Releer()) return AvisoCarga;
        var error = ArchivoDatos.EscribirJson(_file, _map);
        if (error.Length == 0) _dirty = false;
        return error;
    }

    // Lo que se olvidó (o si se vació todo) mientras el archivo no se podía leer: al juntar con lo
    // guardado no puede volver.
    private readonly HashSet<string> _olvidadas = new(System.StringComparer.OrdinalIgnoreCase);
    private bool _vaciadas;

    /// <summary>
    /// Vuelve a intentar leer el archivo que al arrancar no se pudo leer y, si ya se puede, junta lo
    /// guardado con lo de esta sesión (manda lo de esta sesión). Devuelve true si ya se puede guardar.
    /// Visto en revisión (T10): sin esto, un marcas-aplicar.json bloqueado un momento al arrancar
    /// hacía perder todas las casillas de la sesión al cerrar.
    /// </summary>
    public bool Releer()
    {
        using var _ = _cerrojo.EnterScope();
        if (!_noSobrescribir) return true;
        var leido = ArchivoDatos.LeerJson<Dictionary<string, bool>>(_file);
        AvisoCarga = leido.Aviso;
        if (leido.NoSobrescribir) return false;
        if (leido.Datos != null && !_vaciadas)
            foreach (var (ruta, aplicar) in leido.Datos)
                if (!_olvidadas.Contains(ruta)) _map.TryAdd(ruta, aplicar);
        _noSobrescribir = false;
        _olvidadas.Clear();
        _vaciadas = false;
        return true;
    }
}
