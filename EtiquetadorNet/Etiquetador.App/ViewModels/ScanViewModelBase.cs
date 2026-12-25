using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Etiquetador.App.Services;

namespace Etiquetador.App.ViewModels;

/// <summary>
/// Base para las pestañas de análisis: trabajan sobre la biblioteca compartida (LibraryStore).
/// Al escanearse la biblioteca (desde cualquier pestaña) se recalcula la vista automáticamente.
/// </summary>
public abstract partial class ScanViewModelBase : ViewModelBase, IEstadoPagina
{
    protected readonly LibraryStore Store;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "Pulsa Analizar (usa la biblioteca compartida).";

    protected ScanViewModelBase(LibraryStore store)
    {
        Store = store;
        Store.Changed += RecomputeReactive;
    }

    /// <summary>Reconstruye las filas a partir de <c>Store.Tracks</c>. Se llama tras cada escaneo.</summary>
    protected abstract void Recompute();

    /// <summary>
    /// Lo que se hace cuando la biblioteca cambia POR SU CUENTA: casi siempre porque el usuario
    /// aplicó algo en otra pestaña y hubo que reescanear.
    ///
    /// Para casi todas las pestañas es lo mismo que recalcular, porque es barato. Existe como punto
    /// aparte para las que no lo son: una pestaña no puede ponerse a trabajar -ni marcarse como
    /// ocupada, que bloquea la interfaz entera- a raíz de una acción que el usuario hizo en otro
    /// sitio y sobre otra cosa.
    /// </summary>
    protected virtual void RecomputeReactive() => Recompute();

    /// <summary>Si la biblioteca aún no está escaneada, la escanea (compartida); si ya lo está, recalcula.</summary>
    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        if (IsBusy) return;
        if (Store.Folders.Count == 0) { Status = "No hay carpetas. Añádelas en Biblioteca o Enriquecer."; return; }
        IsBusy = true;
        try
        {
            if (Store.IsScanned) { Recompute(); return; }
            Status = "Escaneando biblioteca…";
            try { await Store.ScanAsync(); }   // Changed -> Recompute
            // El registro ya lo anota LibraryStore. Sin esto, el estado se quedaba en «Escaneando biblioteca…».
            catch (System.Exception e) { Status = "No se ha podido escanear la biblioteca: " + e.Message; }
        }
        finally { SoltarOcupacion(); }
    }

    /// <summary>
    /// Deja la página libre al terminar «Analizar». Para casi todas, IsBusy a false. Duplicados lo
    /// cambia: en el modo por audio, Recompute lanza la comparación de huellas aparte y vuelve en el
    /// acto, y la página tiene que seguir ocupada mientras esa comparación siga en marcha.
    /// </summary>
    protected virtual void SoltarOcupacion() => IsBusy = false;
}
