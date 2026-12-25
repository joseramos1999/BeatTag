using Etiquetador.App.Views;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Etiquetador.App.Services;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.App.ViewModels;

public sealed partial class NotFoundRow : ObservableObject, IFilaBuscable
{
    [ObservableProperty] private string _rowStatus = "";

    private string? _textoBusqueda;

    /// <summary>Lo que encuentra el cuadro «Buscar…». Los campos no cambian: se prepara una sola vez.</summary>
    public string TextoBusqueda => _textoBusqueda ??= ConsultaTabla.Preparar(FileName, Query, Suggestion, Folder);

    public string FileName { get; init; } = "";
    public string Query { get; init; } = "";
    public string Folder { get; init; } = "";
    public string FilePath { get; init; } = "";

    /// <summary>Nombre que propone la IA local (sin extensión), o "" si no propuso nada aprovechable.</summary>
    public string Suggestion { get; init; } = "";
    public string AiArtist { get; init; } = "";
    public string AiTitle { get; init; } = "";
    public string AiVersion { get; init; } = "";
    public bool HasSuggestion => Suggestion.Length > 0;
}

/// <summary>Pestaña No encontradas: procesa la biblioteca y lista las que ninguna fuente identifica.</summary>
public partial class NotFoundViewModel : ViewModelBase, IEstadoPagina, IProgresoPagina
{
    private readonly AppEngine _engine;
    private CancellationTokenSource? _cts;

    private readonly ListaEnBloque<NotFoundRow> _rows = new();
    public ObservableCollection<NotFoundRow> Rows => _rows;
    public DataGridCollectionView RowsView { get; }

    [ObservableProperty] private NotFoundRow? _selectedRow;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _status = "Pulsa Analizar para buscar las que ninguna fuente identifica.";

    /// <summary>Cuadro de búsqueda de la tabla: filtra lo ya listado, sin volver a analizar nada.</summary>
    [ObservableProperty] private string _busqueda = "";

    /// <summary>Cuántas quedan a la vista mientras hay búsqueda. Vacío si no se está filtrando.</summary>
    [ObservableProperty] private string _filtroInfo = "";

    /// <summary>Cuántas hay seleccionadas, para que se vea que hay acciones para el bloque entero.</summary>
    [ObservableProperty] private string _seleccionadasInfo = "";

    private IReadOnlyList<NotFoundRow> _seleccion = Array.Empty<NotFoundRow>();

    public NotFoundViewModel(AppEngine engine)
    {
        _engine = engine;
        RowsView = new DataGridCollectionView(Rows);
        RowsView.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(NotFoundRow.Folder)));
        _filtroDiferido = new BusquedaDiferida(AplicarFiltro);
        engine.ArchivosSustituidos += AlCambiarOtraPagina;
        engine.Library.Quitadas += AlCambiarOtraPagina;
    }

    /// <summary>
    /// Otra página ha corregido, renombrado, movido o enviado a la papelera esas canciones («Editar esta
    /// canción», por ejemplo), o se ha deshecho un cambio suyo: su fila apuntaría al archivo de antes.
    /// </summary>
    private void AlCambiarOtraPagina(IReadOnlyCollection<string> rutas)
    {
        // Las que escribe esta página las quita ella, que deja en la lista las que no se han podido
        // renombrar. Mientras trabaja, las demás están bloqueadas: el aviso es suyo.
        if (IsBusy) return;
        var cambiadas = new HashSet<string>(rutas, StringComparer.OrdinalIgnoreCase);
        var quitar = Rows.Where(r => cambiadas.Contains(r.FilePath)).ToList();
        if (quitar.Count == 0) return;
        // Sin la fila elegida, la tabla elegiría sola la primera, y «Reanalizar…» escribe en la elegida.
        if (RowsView.CurrentItem is NotFoundRow actual && quitar.Contains(actual)) RowsView.MoveCurrentToPosition(-1);
        // De una vez: MEDIDO, fila a fila en la tabla agrupada, de 1 a 4 s con unos miles; así, unos ms.
        _rows.Reemplazar(Rows.Except(quitar).ToList());
        Status = quitar.Count == 1
            ? "Se retira 1 canción de la lista porque su archivo ha cambiado o ya no está."
            : $"Se retiran {quitar.Count} canciones de la lista porque su archivo ha cambiado o ya no está.";
    }

    private readonly BusquedaDiferida _filtroDiferido;

    partial void OnBusquedaChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) _filtroDiferido.Ahora();
        else _filtroDiferido.Pedir();   // se filtra al dejar de teclear, no en cada pulsación
    }

    private void AplicarFiltro()
    {
        var consulta = ConsultaTabla.De(Busqueda);
        // Asignar el filtro ya rehace la vista; no hace falta otro Refresh().
        RowsView.Filter = consulta.Vacia ? null : o => o is NotFoundRow r && consulta.Coincide(r);
        FiltroInfo = consulta.Vacia ? "" : $"{RowsView.Count} de {Rows.Count}";
    }

    /// <summary>
    /// Filas seleccionadas en la tabla, que mantiene al día la vista: el DataGrid de Avalonia no
    /// permite enlazar SelectedItems.
    /// </summary>
    public void SetSelection(IEnumerable<NotFoundRow> filas)
    {
        _seleccion = filas.ToList();
        SeleccionadasInfo = _seleccion.Count > 1 ? $"{_seleccion.Count} seleccionadas" : "";
    }

    /// <summary>Sobre qué actúa una acción: lo seleccionado, y si no hay nada, la fila en curso.</summary>
    private List<NotFoundRow> Objetivo()
        => _seleccion.Count > 0 ? _seleccion.ToList()
         : SelectedRow != null ? new List<NotFoundRow> { SelectedRow }
         : new List<NotFoundRow>();

    [RelayCommand]
    private Task AnalyzeAsync() => RunAnalyzeAsync(force: false);

    [RelayCommand]
    private Task ReanalyzeAllAsync() => RunAnalyzeAsync(force: true);

    /// <summary>
    /// Rellena la lista con lo que YA hay en la caché de análisis, sin volver a consultar la red.
    /// Es lo que se llama al terminar un análisis en Enriquecer y al abrir la app: las no
    /// encontradas aparecen aquí solas, sin tener que reanalizar toda la biblioteca otra vez.
    /// </summary>
    public void LoadFromCache()
    {
        if (IsBusy) return;
        if (_engine.Library.Tracks.Count == 0) return;
        var sig = _engine.BuildOptions().Signature();
        Rows.Clear();
        foreach (var t in _engine.Library.PistasDisponibles())
        {
            if (_engine.Ignored.Contains(t.FilePath)) continue;
            var r = _engine.Analysis.Get(t.FilePath, sig, _engine.Library.Sello(t.FilePath));
            if (r == null || r.Skip) continue;
            if (!r.Found && !r.CleanOnly)
                Rows.Add(MakeRow(r, t));
        }
        RowsView.Refresh();
        if (Rows.Count > 0) Status = $"{Rows.Count} sin identificar (del último análisis).";
    }

    private async Task RunAnalyzeAsync(bool force)
    {
        if (_engine.Library.Folders.Count == 0) { Status = "Añade carpetas en Biblioteca o Enriquecer."; return; }
        if (IsBusy) return;
        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        // Spotify y la IA local, si se desactivaron solos en un análisis anterior, vuelven a probarse.
        TiradaAnalisis.Empezar(_engine.Spotify, _engine.Ai, _engine.Config.UseAi);
        try
        {
            if (!_engine.Library.IsScanned) { Status = "Escaneando biblioteca…"; await _engine.Library.ScanAsync(); }
            Rows.Clear();
            var opts = _engine.BuildOptions();
            var sig = opts.Signature();
            var tracks = _engine.Library.Tracks.ToList();
            var tiempo = new TiempoParaPreguntar { Queda = _engine.TopeParaPreguntar };
            int i = 0;
            foreach (var t in tracks)
            {
                ct.ThrowIfCancellationRequested();
                i++;
                if (_engine.Ignored.Contains(t.FilePath)) continue;   // descartada por el usuario
                Progress = tracks.Count == 0 ? 0 : (double)i / tracks.Count * 100;
                Status = $"{(force ? "Reanalizando" : "Analizando")} {i}/{tracks.Count}…  {t.FileName}";
                ProcessResult r;
                try { r = await Task.Run(() => _engine.AnalyzeCachedAsync(t.FilePath, opts, sig, force, ct, tiempo), ct); }
                catch (OperationCanceledException) { throw; }
                catch { continue; }
                // Restos de la tanda 2: como en Enriquecer, lo analizado se guarda cada ~200
                // canciones o 5 minutos; un cierre a la fuerza ya no tira la pasada entera.
                await _engine.PuntoDeControlAsync();
                if (r.Skip) continue;
                if (!r.Found && !r.CleanOnly)
                    Rows.Add(MakeRow(r, t));
            }
            _engine.Analysis.Save();
            RowsView.Refresh();
            var avisoIa = TiradaAnalisis.AvisoIa(_engine.Ai, _engine.Config.UseAi);
            if (avisoIa.Length > 0) _engine.Logger.Err(avisoIa);
            Status = $"{Rows.Count} no encontradas de {tracks.Count} analizadas."
                   + tiempo.Aviso
                   + (avisoIa.Length > 0 ? "  ⚠ " + avisoIa : "");
        }
        catch (OperationCanceledException) { _engine.Analysis.Save(); RowsView.Refresh(); Status = $"Cancelado ({Rows.Count} no encontradas hasta ahora)."; }
        catch (Exception e)
        {
            _engine.Analysis.Save(); RowsView.Refresh();
            Status = "Error durante el análisis: " + e.Message;
            _engine.Logger.Error("No encontradas: fallo al analizar", e);
        }
        finally { IsBusy = false; _cts.Dispose(); _cts = null; }
    }

    /// <summary>Una fila de la tabla, con la sugerencia de la IA local si la hubo.</summary>
    private static NotFoundRow MakeRow(ProcessResult r, Track t) => new()
    {
        FileName = r.Old,
        Query = r.Kw,
        Folder = t.Folder,
        FilePath = t.FilePath,
        Suggestion = AiSuggestion.For(r),
        AiArtist = r.AiArtist,
        AiTitle = r.AiTitle,
        AiVersion = r.AiVersion,
    };

    /// <summary>
    /// Acepta la propuesta de la IA local: renombra el archivo y escribe artista y título.
    ///
    /// Estas propuestas NO están confirmadas por ningún catálogo, y por eso la aplicación no las
    /// escribe sola en ningún momento. Aquí las escribe porque el usuario acaba de leerlas en la
    /// tabla y ha pulsado el botón: es él quien las verifica. Como cualquier otro cambio, queda
    /// registrado en el historial y se puede deshacer.
    /// </summary>
    [RelayCommand]
    private async Task AcceptSuggestionAsync()
    {
        var filas = Objetivo().Where(f => f.HasSuggestion).ToList();
        if (filas.Count == 0)
        {
            Status = Objetivo().Count == 0
                ? "Selecciona antes una o varias canciones."
                : "Ninguna de las seleccionadas tiene sugerencia de la IA.";
            return;
        }
        if (IsBusy) { Status = "Hay un proceso en curso; espera a que termine."; return; }

        _engine.ReleaseAudio();   // el reproductor mantiene el archivo abierto y el renombrado fallaría
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsBusy = true;
        Status = filas.Count == 1 ? $"Aplicando «{filas[0].Suggestion}»…" : $"Aplicando {filas.Count} sugerencias…";
        _engine.Logger.Head($"Sugerencias de la IA aceptadas por el usuario: {filas.Count}");

        // Un solo manifiesto para todo el lote: deshacerlo devuelve las mismas canciones que se
        // aceptaron juntas, en vez de obligar a deshacer una por una.
        var undo = _engine.Paths.NuevoManifiesto();
        var campos = new FieldFlags { Title = true, Artist = true, Album = false, Genre = false, Year = false, Bpm = false };
        int total = filas.Count, hechas = 0, sinRenombrar = 0, fallidas = 0;
        var primera = filas[0];   // la primera que se trata: las descartadas a mitad no cuentan
        var detenido = "";   // por qué se paró al no poder anotar en el historial para deshacer
        ApplyOneResult? ultimo = null;
        var tocadas = new List<string>();   // origen y destino de cada una: lo que se relee en la biblioteca
        var escritas = new List<string>();

        try
        {
            foreach (var row in filas)
            {
                // Solo entre una canción y la siguiente: lo empezado se termina y se anota.
                if (ct.IsCancellationRequested) break;
                // Descartada mientras se aplicaban las anteriores: ya no se toca.
                if (!Rows.Contains(row)) { total--; continue; }
                if (ultimo == null) primera = row;
                tocadas.Add(row.FilePath);
                var titulo = row.AiVersion.Trim().Length > 0 ? $"{row.AiTitle} ({row.AiVersion.Trim()})" : row.AiTitle;
                var info = new ProcessResult
                {
                    FilePath = row.FilePath,
                    Old = row.FileName,
                    New = row.Suggestion + Path.GetExtension(row.FilePath),
                    Artist = row.AiArtist,
                    Title = titulo,
                    Found = true,
                    Source = "IA (aceptada)",
                };

                // Solo artista y título: lo demás (álbum, año, género, BPM) no lo sabe la IA, y
                // sobrescribir a ciegas se pisa: el usuario ha aceptado un NOMBRE, no una ficha entera.
                var res = await Task.Run(() => _engine.AplicarUnoAsync(info, over: true, campos, "keep", null, undo, _engine.Paths.DoneLog, aplicada: true));
                ultimo = res;
                tocadas.Add(res.FinalPath);
                _engine.SeguirDecisiones(row.FilePath, res.FinalPath);   // antes de darla por aplicada en su ruta nueva
                if (res.TagOk) escritas.AddRange(new[] { row.FilePath, res.FinalPath });

                // Aceptar la sugerencia es sobre todo RENOMBRAR: si el renombrado falla (el Explorador,
                // rekordbox o el antivirus tienen el archivo abierto), la canción NO está aplicada.
                // Antes bastaba con haber escrito las etiquetas: la fila desaparecía, el estado decía
                // «Aplicada la sugerencia» y la canción quedaba en aplicadas.json con su nombre viejo.
                switch (ResultadoAplicacion.Clasificar(res))
                {
                    case DesenlaceAplicacion.Aplicada:
                        hechas++;
                        Rows.Remove(row);
                        _engine.Applied.Add(res.FinalPath);   // ya aplicada: no reaparecerá al analizar
                        _engine.Logger.Detail($"    '{row.FileName}' -> '{row.Suggestion}'");
                        break;
                    case DesenlaceAplicacion.SinRenombrar:
                        sinRenombrar++;
                        row.RowStatus = ResultadoAplicacion.EstadoFila(res);
                        _engine.Logger.Err($"Sugerencia en '{row.FileName}': artista y título escritos, pero no se pudo renombrar: {res.RenErr}");
                        break;
                    default:
                        fallidas++;
                        row.RowStatus = ResultadoAplicacion.EstadoFila(res);
                        _engine.Logger.Err($"No se pudo aplicar la sugerencia en '{row.FileName}': {res.TagErr}{res.RenErr}");
                        break;
                }
                // Con la fila ya asentada: no se siguen cambiando canciones que no se podrían deshacer.
                if (res.UndoErr.Length > 0)
                {
                    detenido = AppEngine.ParadaAlAplicar(row.FilePath, res, ReferenceEquals(row, primera), _engine.Logger);
                    break;
                }
                await _engine.PuntoDeControlAsync();   // lo dado por aplicado se guarda también a mitad de un lote largo
            }

            await Task.Run(_engine.GuardarLoQueSigueAlArchivo);
            _engine.AvisarArchivosSustituidos(escritas);
            RowsView.Refresh();
            SetSelection(Array.Empty<NotFoundRow>());
            // M12: se releen solo los archivos tocados (nombre de antes y de después), no todas las carpetas.
            await _engine.Library.RefrescarAsync(tocadas);

            var sinEmpezar = total - hechas - sinRenombrar - fallidas;
            var resumen = ResumenSugerencias(total, hechas, sinRenombrar, fallidas, primera, ultimo);
            Status = detenido.Length > 0 ? (hechas + sinRenombrar > 0 ? resumen + "  ⚠ " : "⚠ ") + detenido
                   : sinEmpezar > 0 ? resumen + $" · Cancelado: {(sinEmpezar == 1 ? "1 sigue" : $"{sinEmpezar} siguen")} en la lista sin cambios"
                   : resumen;
        }
        catch (Exception e) { Status = "Error al aplicar la sugerencia: " + e.Message; }
        finally { IsBusy = false; _cts.Dispose(); _cts = null; }
    }

    /// <summary>
    /// Estado tras aceptar sugerencias. Las que se quedaron sin renombrar se cuentan aparte: no
    /// están aplicadas, siguen en la lista y se pueden reintentar cuando se cierre el programa que
    /// tenía el archivo abierto.
    /// </summary>
    public static string ResumenSugerencias(int total, int hechas, int sinRenombrar, int fallidas,
                                            NotFoundRow primera, ApplyOneResult? ultimo)
    {
        if (total == 1)
            return hechas == 1 ? $"Aplicada la sugerencia: {primera.Suggestion}"
                 : sinRenombrar == 1 ? $"Se escribieron artista y título en «{primera.FileName}», pero no se pudo renombrar"
                                       + $" ({ultimo?.RenErr}). Sigue en la lista para reintentarlo."
                 : $"No se pudo aplicar la sugerencia en «{primera.FileName}»: {(ultimo == null ? "" : (ultimo.TagErr + " " + ultimo.RenErr).Trim())}";

        return $"Aplicadas {hechas} de {total}"
             + (sinRenombrar > 0 ? $" · {sinRenombrar} sin renombrar (siguen en la lista; tienen ya artista y título)" : "")
             + (fallidas > 0 ? $" · {fallidas} sin poder escribir" : "");
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void EditThis() { if (SelectedRow != null) _engine.RequestEdit(SelectedRow.FilePath); }

    /// <summary>
    /// Descarta la canción: no volverá a aparecer ni aquí ni en Enriquecer. Útil para lo que nunca
    /// se va a identificar (himnos, sintonías, grabaciones propias). Se recupera desde Ajustes.
    /// </summary>
    [RelayCommand]
    private void DiscardSelected()
    {
        var filas = Objetivo();
        if (filas.Count == 0) { Status = "Selecciona antes una o varias canciones."; return; }

        _engine.IgnoreTracks(filas.Select(f => f.FilePath));
        foreach (var f in filas) Rows.Remove(f);
        RowsView.Refresh();
        SetSelection(Array.Empty<NotFoundRow>());

        _engine.Logger.Log($"Descartadas {filas.Count} (total descartadas: {_engine.Ignored.Count})");
        foreach (var f in filas) _engine.Logger.Detail($"    descartada '{f.FileName}'");

        Status = filas.Count == 1
            ? $"Descartada «{filas[0].FileName}». No volverá a aparecer (puedes recuperarlas en Ajustes)."
            : $"Descartadas {filas.Count} canciones. No volverán a aparecer (puedes recuperarlas en Ajustes).";
    }

    [RelayCommand]
    private void PlayPreview()
    {
        var path = SelectedRow?.FilePath;
        if (string.IsNullOrEmpty(path)) return;
        try { _engine.Preview.Toggle(path); }
        catch (Exception e) { Status = "No se pudo reproducir: " + e.Message; }
    }

    /// <summary>
    /// Lleva a Enriquecer, para revisarla allí, una propuesta que no debe aplicarse sola. Devuelve si
    /// ha entrado en la lista. Lo conecta MainViewModel; sin conectar, la propuesta queda en la caché.
    /// </summary>
    public Func<ProcessResult, bool>? MostrarParaRevisar { get; set; }

    /// <summary>Servicios del diálogo "Reanalizar…" (los mismos que en Enriquecer).</summary>
    public SearchServices SearchServicesFor(string filePath)
        => new(_engine.FindCandidatesAsync, _engine.ResolveLinkAsync,
               () => _engine.IdentifyByFingerprintAsync(filePath));

    /// <summary>
    /// Reanaliza una fila con los términos que dicte el usuario (mismo diálogo que Enriquecer) y,
    /// si aparece, aplica el cambio. La fila llega por parámetro: el diálogo es modal y la tabla
    /// puede perder la selección mientras está abierto.
    /// </summary>
    public async Task ReanalyzeRowAsync(NotFoundRow? row, string searchArtist = "", string searchTitle = "",
        string searchSource = "")
    {
        row ??= SelectedRow;
        if (row == null) { Status = "Selecciona antes una canción de la lista."; return; }
        if (IsBusy) { Status = "Hay un proceso en curso; espera a que termine."; return; }
        _engine.ReleaseAudio();   // el reproductor mantiene el archivo abierto y el renombrado fallaría
        IsBusy = true;
        var manual = searchArtist.Length > 0 || searchTitle.Length > 0;
        Status = manual ? $"Buscando «{searchArtist} - {searchTitle}»…" : "Reanalizando " + row.FileName + "…";
        _engine.Logger.Head($"Reanalizar (no encontradas) '{row.FileName}'"
            + (manual ? $" · buscando '{searchArtist} - {searchTitle}'"
                      + (searchSource.Length > 0 ? $" solo en {searchSource}" : "") : ""));
        try
        {
            var opts = _engine.BuildOptions();
            opts.SearchArtist = searchArtist;
            opts.SearchTitle = searchTitle;
            opts.SearchSource = searchSource;
            var r = await Task.Run(() => _engine.ReanalizarAsync(row.FilePath, opts));
            if (r.Skip || !r.Found) { row.RowStatus = "sigue sin encontrarse"; Status = "Sigue sin encontrarse."; return; }
            if (r.Revisar.Length > 0)
            {
                // Lo que solo identificó MusicBrainz o AcoustID, o un nombre con huellas de una regla
                // fallida, no se escribe sin que lo veas: antes se aplicaba aquí directamente. Se
                // guarda como propuesta y se revisa en Enriquecer, desmarcada y con el motivo.
                _engine.Analysis.Set(row.FilePath, opts.Signature(), r);
                _engine.Analysis.Save();
                var enLista = MostrarParaRevisar?.Invoke(r) ?? false;
                row.RowStatus = "⚠ revisar: " + r.Revisar;
                Status = $"Encontrada, pero no se aplica automáticamente: {r.Revisar}. Propuesta: «{r.New}»."
                       + (enLista ? " Está en Enriquecer, desmarcada, pendiente de revisión." : "");
                _engine.Logger.Detail($"    no se aplica sola ({r.Revisar}): '{row.FileName}' -> '{r.New}'");
                return;
            }
            var fields = _engine.BuildFields();
            var undo = _engine.Paths.NuevoManifiesto();
            var res = await Task.Run(() => _engine.AplicarUnoAsync(r, _engine.Config.Overwrite, fields, "keep", null, undo, _engine.Paths.DoneLog, aplicada: true));
            _engine.SeguirDecisiones(row.FilePath, res.FinalPath);
            await Task.Run(_engine.GuardarLoQueSigueAlArchivo);
            if (res.TagOk) _engine.AvisarArchivosSustituidos(new[] { row.FilePath, res.FinalPath });
            await _engine.Library.RefrescarAsync(new[] { row.FilePath, res.FinalPath });   // M12: solo este archivo
            var sinAnotar = res.UndoErr.Length > 0
                ? $"  ⚠ el cambio NO quedó anotado, no se podrá deshacer ({res.UndoErr})"
                : "";
            switch (ResultadoAplicacion.Clasificar(res))
            {
                case DesenlaceAplicacion.Aplicada:
                    Rows.Remove(row);   // solo se quita si de verdad se escribió y se renombró
                    RowsView.Refresh();
                    _engine.Applied.Add(res.FinalPath);   // ya aplicada: no reaparecerá al analizar
                    _engine.Applied.Save();
                    Status = $"¡Encontrada y actualizada!: {row.FileName}" + sinAnotar;
                    break;
                case DesenlaceAplicacion.SinRenombrar:
                    // Las etiquetas ya están escritas, pero el nombre es el viejo: no se da por aplicada.
                    row.RowStatus = ResultadoAplicacion.EstadoFila(res);
                    Status = $"Encontrada: se escribieron las etiquetas de «{row.FileName}», pero no se pudo renombrar ({res.RenErr}). Sigue en la lista." + sinAnotar;
                    break;
                default:
                    row.RowStatus = ResultadoAplicacion.EstadoFila(res);
                    Status = "Encontrada pero NO se pudo escribir: " + row.FileName;
                    break;
            }
        }
        catch (Exception e) { Status = "Error al reanalizar: " + e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task OpenContainingFolderAsync()
    {
        var path = SelectedRow?.FilePath;
        if (string.IsNullOrEmpty(path)) return;
        await Shell.OpenContainingFolderAsync(path);
    }
}
