using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Etiquetador.Core;

namespace Etiquetador.App.Views;

/// <summary>Comportamientos compartidos para los DataGrid.</summary>
public static class GridBehaviors
{
    /// <summary>Despliega o cierra TODOS los grupos (carpetas) del DataGrid agrupado.</summary>
    public static void SetAllGroups(DataGrid? grid, bool expand)
    {
        if (grid?.ItemsSource is not DataGridCollectionView view || view.Groups is null) return;
        try { grid.CommitEdit(); } catch { }
        grid.SelectedItem = null;

        // CLAVE: ir arriba del todo antes de colapsar. Si no, el DataGrid intenta pintar un slot
        // que ya no existe tras colapsar y peta en el layout (InsertDisplayedElement fuera de rango).
        // El DataGrid no lleva ScrollViewer dentro (comprobado): se mueve su barra vertical.
        try
        {
            var bar = grid.GetVisualDescendants().OfType<ScrollBar>()
                          .FirstOrDefault(b => b.Orientation == Orientation.Vertical);
            if (bar != null) bar.Value = 0;
        }
        catch { }

        // Colapsar de abajo a arriba (no desplaza los slots aún por procesar); expandir de arriba a abajo.
        var groups = view.Groups.OfType<DataGridCollectionViewGroup>().ToList();
        if (!expand) groups.Reverse();
        foreach (var g in groups)
        {
            try { if (expand) grid.ExpandRowGroup(g, true); else grid.CollapseRowGroup(g, true); }
            catch { }
        }
    }

    /// <summary>
    /// El contenido de <paramref name="hueco"/> ocupa todo su alto y, si el hueco mide menos que el
    /// Height que trae del XAML, se desplaza en vez de aplastarse (las tablas se quedaban a 0 píxeles).
    /// En una ventana estrecha ese mínimo sube: los textos y las barras de botones ocupan más líneas.
    /// El alto es siempre concreto, también en la primera medida: con MinHeight, el ScrollViewer daría
    /// alto infinito a las tablas y crearían todas sus filas de golpe (3.000 filas, 5 s).
    /// </summary>
    public static void DesplazarSiNoCabe(ScrollViewer hueco)
    {
        var contenido = (Control)hueco.Content!;
        var minimo = contenido.Height;
        hueco.SizeChanged += (_, e) => contenido.Height = Math.Max(e.NewSize.Height, e.NewSize.Width < 700 ? minimo + 120 : minimo);

        // Solo se trae a la vista lo que coge el foco con el teclado. Una tabla también lo coge al pincharla,
        // al volver a la ventana o al cerrarse su menú, y se quería enseñar entera: la página saltaba bajo el
        // puntero y el siguiente clic caía en otra canción. El ScrollViewer lee esto después, al subir el evento.
        contenido.GotFocus += (_, e) => hueco.BringIntoViewOnFocusChange = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;

        // Dentro de una tabla el foco no cambia al pasar de fila, así que la página sigue a la celda o a la
        // cabecera de carpeta en la que está. Solo con las teclas que cambian de fila: con Ctrl a secas, al ir
        // eligiendo varias con el ratón, volvería el salto. La tabla se busca antes de que atienda la tecla:
        // Intro quita del árbol la caja que se estaba editando, y desde ella ya no se llegaría.
        DataGrid? tabla = null;
        contenido.AddHandler(InputElement.KeyDownEvent, (_, e) => tabla = (e.Source as Visual)?.FindAncestorOfType<DataGrid>(includeSelf: true), RoutingStrategies.Tunnel);
        contenido.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (tabla == null || e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Enter)) return;
            tabla.UpdateLayout();   // la fila recién sacada aún no tiene sitio
            tabla.GetVisualDescendants().OfType<Control>()
                 .FirstOrDefault(c => c is DataGridCell or DataGridRowGroupHeader && c.IsEffectivelyVisible && c.Classes.Contains(":current"))?.BringIntoView();
        }, handledEventsToo: true);
    }

    /// <summary>
    /// Activa la memoria de anchos en una tabla o en la primera de una vista (se llama en su
    /// constructor, tras InitializeComponent). La tabla se busca en el árbol lógico, que ya está
    /// completo: en AttachedToVisualTree el contenido de la vista aún no ha entrado en el visual, y en
    /// una ventana ese evento no vuelve a dispararse después del constructor.
    /// </summary>
    public static void EnableWidthMemory(Control view, string tableId)
    {
        if (Services.AppEngine.Current is not { } engine) return;
        RememberColumnWidths(view.GetSelfAndLogicalDescendants().OfType<DataGrid>().FirstOrDefault(), tableId, engine.Config, engine.SaveConfig);
    }

    /// <summary>
    /// Recuerda el ancho de cada columna que el usuario ajusta a mano, moviendo su borde o con doble clic
    /// en su cabecera, y lo restaura al abrir la tabla. Solo el de esa columna: las demás siguen
    /// repartiéndose el sitio que queda, también en una ventana de otro tamaño.
    /// Se identifica cada tabla por <paramref name="tableId"/> y cada columna por su cabecera.
    /// </summary>
    public static void RememberColumnWidths(DataGrid? grid, string tableId, AppConfig config, Action saveConfig)
    {
        if (grid == null) return;

        // Los anchos guardados con los esquemas anteriores no valen: se escribían en CUALQUIER clic
        // sobre la tabla, así que reflejan el momento en que se pinchó una fila, no una preferencia, y
        // en «/v2» se guardaban todas las columnas al mover una sola.
        // Respetarlos impediría el ajuste automático al ancho de la ventana. Cambiando la clave se
        // ignoran de una vez, sin tener que tocar la configuración del usuario por fuera.
        tableId += "/v3";

        if (config.ColumnWidths.TryGetValue(tableId, out var saved))
        {
            foreach (var col in grid.Columns)
            {
                var key = col.Header?.ToString();
                if (key != null && saved.TryGetValue(key, out var w) && w > 20) FijarAncho(col, w);
            }
        }

        // Con alguna columna «*», el DataGrid reparte el ancho de la ventana: una columna solo crece si otra
        // cede, y cuando la tabla no cabe no deja mover ningún borde. Mientras el puntero está en la
        // cabecera, todas tienen su ancho fijo y el borde va donde se lleve; al soltarlo se fija esa
        // columna y las demás vuelven a repartirse lo que queda.
        var reparto = new Dictionary<DataGridColumn, (DataGridLength Ancho, double Minimo, double Medida)>();
        var ajustando = false;

        // Los anchos nuevos no se conocen hasta que la tabla se vuelve a medir.
        void TrasMedir(Action hacer)
        {
            void Medida(object? s, EventArgs _)
            {
                grid.LayoutUpdated -= Medida;
                hacer();
            }
            grid.LayoutUpdated += Medida;
        }

        void Soltar(DataGridColumn? menos = null)
        {
            if (reparto.Count > 0) return;
            // Una columna sin MinWidth propio dice 0, aunque rija el de la tabla.
            foreach (var c in grid.Columns.Where(c => c.IsVisible)) reparto[c] = (c.Width, c.MinWidth > 0 ? c.MinWidth : grid.MinColumnWidth, c.ActualWidth);
            // Primero todos los anchos y luego los mínimos: mientras quede una «*», bajar un mínimo mueve las demás.
            foreach (var (c, antes) in reparto) if (c != menos) c.Width = new DataGridLength(antes.Medida);
            foreach (var (c, antes) in reparto) c.MinWidth = Math.Min(30, antes.Medida);
        }

        void Recoger()
        {
            if (ajustando || reparto.Count == 0) return;
            var movida = reparto.Where(r => Math.Abs(r.Key.ActualWidth - r.Value.Medida) >= 1).Select(r => r.Key).FirstOrDefault();
            if (movida != null) FijarAncho(movida, Math.Round(movida.ActualWidth));
            foreach (var (c, antes) in reparto) if (c != movida) c.MinWidth = antes.Minimo;
            foreach (var (c, antes) in reparto) if (c != movida) c.Width = antes.Ancho;
            reparto.Clear();
            // La barra horizontal se calcula con los anchos de paso y se quedaba a la vista sin hacer falta.
            TrasMedir(grid.InvalidateMeasure);

            if (movida?.Header?.ToString() is not { } key || movida.ActualWidth <= 20) return;
            var anchos = config.ColumnWidths.TryGetValue(tableId, out var prev) ? new Dictionary<string, double>(prev) : new();
            anchos[key] = movida.ActualWidth;
            config.ColumnWidths[tableId] = anchos;
            try { saveConfig(); } catch { /* recordar anchos nunca debe molestar */ }
        }

        void Seguir(object? s, PointerEventArgs e)
        {
            if (Cabecera(e.Source) != null) Soltar();
            else if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) Recoger();
        }

        // Al bajar, antes de que la cabecera decida si el borde se puede mover.
        grid.AddHandler(InputElement.PointerMovedEvent, Seguir, RoutingStrategies.Tunnel);
        grid.AddHandler(InputElement.PointerPressedEvent, Seguir, RoutingStrategies.Tunnel);
        grid.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Recoger(), RoutingStrategies.Bubble, handledEventsToo: true);
        grid.PointerExited += (_, e) => { if (!e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) Recoger(); };

        // El ajuste al contenido por doble clic (AutoFitOnHeaderDoubleTap) también se recuerda. Si el botón se
        // suelta antes de que la tabla se mida, la columna aún está en su mínimo: se espera a la medida.
        grid.DoubleTapped += (_, e) =>
        {
            if (ColumnaDeCabecera(grid, e.Source) is not { } columna) return;
            Soltar(menos: columna);
            ajustando = true;
            TrasMedir(() => { ajustando = false; Recoger(); });
        };
    }

    // El mínimo es también ese ancho: si no, cuando la tabla no cabe, el DataGrid la encoge para hacer
    // sitio. Después del ancho: al revés, al abrir encogía las demás.
    private static void FijarAncho(DataGridColumn columna, double ancho)
    {
        columna.Width = new DataGridLength(ancho);
        columna.MinWidth = ancho;
    }

    private static DataGridColumnHeader? Cabecera(object? origen)
        => (origen as Control)?.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true);

    // DataGridColumnHeader no expone su columna públicamente, pero su contenido es la cabecera
    // declarada en el XAML, y dentro de una tabla no se repiten.
    private static DataGridColumn? ColumnaDeCabecera(DataGrid grid, object? origen)
        => Cabecera(origen)?.Content?.ToString() is { } texto
            ? grid.Columns.FirstOrDefault(col => col.Header?.ToString() == texto)
            : null;

    /// <summary>
    /// Doble clic en una cabecera: auto-ajusta al contenido SOLO esa columna. Antes las ajustaba
    /// todas, de modo que arreglar una columna estrecha descolocaba el resto de la tabla.
    /// </summary>
    public static bool AutoFitOnHeaderDoubleTap(object? sender, TappedEventArgs e)
    {
        if (sender is not DataGrid grid || ColumnaDeCabecera(grid, e.Source) is not { } columna) return false;
        columna.Width = new DataGridLength(1, DataGridLengthUnitType.Auto);
        return true;
    }

    /// <summary>
    /// Quita de todas las tablas la barra horizontal que sobra (se llama una vez, al arrancar). El DataGrid
    /// calcula si hace falta con el ancho que tenían las columnas antes de salir la barra vertical, y no lo
    /// corrige hasta que se vuelve a medir: quedaba una barra de 20 píxeles encima de la última fila.
    /// </summary>
    public static void QuitarBarraSobrante()
        => Visual.IsVisibleProperty.Changed.AddClassHandler<ScrollBar>((barra, _) =>
        {
            if (barra is not { IsVisible: true, Name: "PART_HorizontalScrollbar", TemplatedParent: DataGrid tabla }) return;
            // Con Post: dentro del mismo diseño, volver a pedir la medida no cambia nada.
            tabla.Dispatcher.Post(() =>
            {
                // Una página oculta no se mide: la barra se quita ya y, si hace falta, sale al volver a ella.
                if (!tabla.IsEffectivelyVisible) barra.IsVisible = false;
                tabla.InvalidateMeasure();
            });
        });
}
