using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;

namespace Etiquetador.App.Views;

/// <summary>Lista de carpetas reutilizable (cabecera con recuento + ✕ por carpeta). Hereda el DataContext del VM.</summary>
public partial class FolderListView : UserControl
{
    public FolderListView() => InitializeComponent();

    /// <summary>
    /// «Vaciar carpetas» (Biblioteca y Enriquecer) pregunta antes: está entre «Añadir carpeta…» y
    /// «Escanear», y un clic equivocado obligaba a volver a añadirlas una a una y a escanear.
    /// </summary>
    internal static async Task<bool> ConfirmarVaciarAsync(Control vista, int carpetas)
    {
        if (carpetas == 0 || TopLevel.GetTopLevel(vista) is not Window owner) return false;
        var (titulo, cuerpo, nota) = TextosVaciar(carpetas);
        return await ConfirmDialog.AskAsync(owner, titulo, cuerpo, nota, "Vaciar carpetas");
    }

    internal static (string Titulo, string Cuerpo, string Nota) TextosVaciar(int carpetas) =>
        (carpetas == 1 ? "Quitar la carpeta de la lista" : $"Quitar las {carpetas:N0} carpetas de la lista",
         "La biblioteca quedará vacía y las demás páginas, bloqueadas hasta que añadas alguna carpeta y la escanees.",
         "No se borra ningún archivo de música. No se puede deshacer: para recuperarlas hay que volver a añadirlas.");

    // --- F1: analizar una carpeta sin desmarcar las demás ---

    /// <summary>
    /// Enseña en cada carpeta «Analizar solo esta» y «Subcarpeta…». Solo lo pide Enriquecer: la
    /// misma lista sale en Biblioteca, donde no hay nada que analizar por carpeta.
    /// </summary>
    public static readonly StyledProperty<bool> PermiteAnalizarProperty =
        AvaloniaProperty.Register<FolderListView, bool>(nameof(PermiteAnalizar));

    public bool PermiteAnalizar
    {
        get => GetValue(PermiteAnalizarProperty);
        set => SetValue(PermiteAnalizarProperty, value);
    }

    private async void AnalizarCarpeta_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FolderItem carpeta) await AnalizarAsync(carpeta.Path);
    }

    // La subcarpeta se elige con el selector del sistema, abierto ya en esa carpeta. Lo que se elija
    // fuera de las carpetas de la lista se rechaza con su motivo (lo comprueba PrepararAmbito).
    private async void AnalizarSubcarpeta_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not FolderItem carpeta || DataContext is not EnrichViewModel { IsBusy: false } vm) return;
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        IStorageFolder? inicio = null;
        try { inicio = await top.StorageProvider.TryGetFolderFromPathAsync(carpeta.Path); } catch { /* sin carpeta inicial */ }
        var nombre = Path.GetFileName(carpeta.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var elegidas = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Elige la carpeta de «{nombre}» que quieres analizar",
            AllowMultiple = false,
            SuggestedStartLocation = inicio,
        });
        if (elegidas.Count == 0) return;
        var ruta = elegidas[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(ruta)) { vm.Status = "Esa carpeta no está en este equipo; elige una carpeta local."; return; }
        await AnalizarAsync(ruta);
    }

    /// <summary>
    /// Analiza solo <paramref name="ruta"/>. Si su carpeta de la lista está desmarcada, pregunta antes
    /// de marcarla (ver <see cref="EnrichViewModel.PrepararAmbito(System.Collections.Generic.IEnumerable{FolderItem}, string)"/>).
    /// </summary>
    private async Task AnalizarAsync(string ruta)
    {
        if (DataContext is not EnrichViewModel { IsBusy: false } vm) return;
        var prep = vm.PrepararAmbito(ruta);
        if (prep.Ambito == null) { vm.Status = prep.Motivo; return; }
        if (prep.RaizDesmarcada)
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var c = EnrichViewModel.ConfirmacionCarpetaDesmarcada(prep.Ambito);
            if (!await ConfirmDialog.AskAsync(owner, c.Titulo, c.Cuerpo, c.Nota, c.Aceptar)) return;
        }
        await vm.AnalizarAmbitoAsync(prep.Ambito, marcarRaiz: prep.RaizDesmarcada);
    }

    // --- Soltar carpetas o canciones (Biblioteca y Enriquecer) ---

    /// <summary>
    /// Si lo que se arrastra está en el disco. En Windows, lo de dentro de un .zip, un correo o un
    /// teléfono también llega como archivos, pero sin ruta: no se puede añadir, y solo pedir la lista lo
    /// extrae entero en el hilo de la interfaz (unos 6 s con un .zip de 480 MB).
    /// </summary>
    internal static bool TraeRutas(IDataTransfer datos)
    {
        bool Hay(string formato) => datos.Formats.Any(f => f.Identifier == formato);
        return datos.Contains(DataFormat.File) && (Hay("FileNameW") || !Hay("FileGroupDescriptorW"));
    }

    /// <summary>Las carpetas que se han soltado; de una canción, la carpeta en la que está.</summary>
    internal static IEnumerable<string> CarpetasSoltadas(IDataTransfer datos)
    {
        if (!TraeRutas(datos) || datos.TryGetFiles() is not { } archivos) yield break;
        foreach (var a in archivos)
        {
            var ruta = a.TryGetLocalPath();
            var carpeta = Directory.Exists(ruta) ? ruta : Path.GetDirectoryName(ruta);
            if (!string.IsNullOrEmpty(carpeta)) yield return carpeta;
        }
    }
}
