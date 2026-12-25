using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;

namespace Etiquetador.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        GridBehaviors.DesplazarSiNoCabe(Hueco);
        Restaurar();
        Closing += AlCerrar;
        DataContextChanged += (_, _) => SeguirPaginaActiva();
    }

    // --- Cerrar (hallazgos M9 y T3) ---
    //
    // Antes, al cerrar solo se guardaban el tamaño de la ventana y las casillas «Aplicar», y no se
    // preguntaba nada aunque hubiera un proceso en marcha. Visto en los registros: un «Reanalizar
    // todo» del 22-09 llevaba 66 minutos cuando se canceló; cerrado con la X en vez de cancelado, no
    // habría guardado nada. Lo mismo las horas de la primera pasada de huellas y las respuestas de
    // «Comprobar audio», algunas pagadas.

    private bool _cierreConfirmado;
    private bool _preguntando;

    private async void AlCerrar(object? sender, WindowClosingEventArgs e)
    {
        Guardar();
        if (DataContext is not MainViewModel vm) return;

        // Sin nada en marcha se guarda todo y se cierra. Con Windows apagándose no hay tiempo para
        // preguntar, pero lo que esté en marcha también se para.
        if (_cierreConfirmado || !vm.Busy)
        {
            vm.GuardarAlCerrar();
            return;
        }
        if (LoCierraElSistema(e.CloseReason))
        {
            vm.CancelarPorApagado(MainViewModel.EsperaAlApagar);
            return;
        }

        e.Cancel = true;
        // Ya se está preguntando o cerrando: otro clic en la X no abre otra pregunta.
        if (_preguntando || vm.Cerrando) return;
        bool cerrar;
        _preguntando = true;
        try
        {
            cerrar = await ConfirmDialog.AskAsync(this,
                "¿Cerrar BeatTag con un proceso en marcha?",
                $"«{vm.BusyWhat}» todavía está trabajando. Si cierras ahora, el proceso se detendrá.",
                "Antes de cerrar se guarda lo que lleve hecho: análisis, huellas, respuestas de «Comprobar audio» y medidas de volumen.",
                "Cerrar de todos modos");
        }
        finally { _preguntando = false; }
        if (!cerrar) return;

        await vm.CancelarParaCerrarAsync();
        _cierreConfirmado = true;
        Close();
    }

    /// <summary>
    /// Avalonia solo da por apagado (OSShutdown) apagar o reiniciar: al cerrar la sesión de Windows llega
    /// ApplicationShutdown, que BeatTag no usa con la ventana abierta. En macOS sí es un cierre normal (Cmd+Q).
    /// </summary>
    internal static bool LoCierraElSistema(WindowCloseReason motivo)
        => motivo == WindowCloseReason.OSShutdown || (motivo == WindowCloseReason.ApplicationShutdown && OperatingSystem.IsWindows());

    // --- Páginas perezosas ---
    //
    // MEDIDO: construir las 17 páginas de golpe costaba entre 1,3 y 1,7 s del arranque, más que leer
    // todas las cachés juntas, para enseñar luego una sola. Ahora cada página nace la primera vez que
    // se abre. El índice es el mismo que usa la barra lateral (PaginaNav.Indice).

    private static readonly Dictionary<int, (Func<Control> Vista, Func<MainViewModel, object?> Vm)> Fabricas = new()
    {
        [0]  = (() => new LibraryView(),     vm => vm.Library),
        [1]  = (() => new EnrichView(),      vm => vm.Enrich),
        [2]  = (() => new EditorView(),      vm => vm.Editor),
        [3]  = (() => new DuplicatesView(),  vm => vm.Duplicates),
        [4]  = (() => new QualityView(),     vm => vm.Quality),
        [5]  = (() => new IncompleteView(),  vm => vm.Incomplete),
        [6]  = (() => new NotFoundView(),    vm => vm.NotFound),
        [7]  = (() => new IdentifyView(),    vm => vm.Identify),
        [8]  = (() => new StatsView(),       vm => vm.Stats),
        [9]  = (() => new TrendsView(),      vm => vm.Trends),
        [10] = (() => new LoudnessView(),    vm => vm.Loudness),
        [11] = (() => new SettingsView(),    vm => vm.Settings),
        [12] = (() => new HelpView(),        vm => vm),          // Ayuda lee directamente del principal
        [13] = (() => new BandejaView(),     vm => vm.Bandeja),
        [14] = (() => new FichasView(),      vm => vm.Fichas),
        [15] = (() => new ColeccionesView(), vm => vm.Colecciones),
        [16] = (() => new AsistenteView(),   vm => vm.Asistente),
        [17] = (() => new PlaylistView(),    vm => vm.Playlists),
        [18] = (() => new PendientesView(),  vm => vm.Pendientes),   // equipo «listas», tanda 3
        [19] = (() => new RekordboxView(),   vm => vm.Rekordbox),    // equipo «rekordbox», tanda 4
        [20] = (() => new NovedadesView(),   vm => vm.Novedades),    // equipo «novedades», tanda 4 (P5)
        [21] = (() => new OrganizarPorGeneroView(), vm => vm.OrganizarGenero),   // Organizar por género (B8)
    };

    private readonly Dictionary<int, Control> _creadas = new();
    private MainViewModel? _vm;

    private void SeguirPaginaActiva()
    {
        if (_vm != null) _vm.PropertyChanged -= AlCambiarPagina;
        _vm = DataContext as MainViewModel;
        if (_vm == null) return;
        _vm.PropertyChanged += AlCambiarPagina;
        Mostrar(_vm.SelectedTabIndex);
    }

    private void AlCambiarPagina(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex) && _vm != null) Mostrar(_vm.SelectedTabIndex);
    }

    private void Mostrar(int indice)
    {
        if (_vm == null) return;
        if (!_creadas.ContainsKey(indice) && Fabricas.TryGetValue(indice, out var f))
        {
            // El DataContext se pone ANTES de meterla en el árbol, para que sus enlaces se resuelvan
            // una sola vez y ya contra su ViewModel.
            var vista = f.Vista();
            vista.DataContext = f.Vm(_vm);
            _creadas[indice] = vista;
            Contenido.Children.Add(vista);
        }
        foreach (var (i, vista) in _creadas) vista.IsVisible = i == indice;
        Hueco.Offset = default;   // cada página se abre por arriba
    }

    /// <summary>
    /// Devuelve la ventana al tamaño y sitio en que se dejó.
    ///
    /// Con una comprobación que no es paranoia: si la ventana se cerró en un segundo monitor que ya
    /// no está conectado, sus coordenadas guardadas caen fuera de toda pantalla y la aplicación
    /// abriría invisible, sin forma evidente de recuperarla. En ese caso se ignora la posición
    /// guardada y se centra.
    /// </summary>
    private void Restaurar()
    {
        var cfg = AppEngine.Current?.Config;
        if (cfg == null) return;

        if (cfg.WindowWidth >= MinWidth && cfg.WindowHeight >= MinHeight)
        {
            Width = cfg.WindowWidth;
            Height = cfg.WindowHeight;
        }

        if (cfg.WindowX != int.MinValue && cfg.WindowY != int.MinValue && CabeEnAlgunaPantalla(cfg))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(cfg.WindowX, cfg.WindowY);
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (cfg.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>¿La esquina guardada cae dentro de alguna pantalla conectada ahora mismo?</summary>
    private bool CabeEnAlgunaPantalla(Etiquetador.Core.AppConfig cfg)
    {
        try
        {
            var punto = new PixelPoint(cfg.WindowX, cfg.WindowY);
            foreach (var pantalla in Screens.All)
                if (pantalla.Bounds.Contains(punto)) return true;
            return false;
        }
        catch { return false; }   // ante la duda, centrar: es recuperable, quedarse fuera no
    }

    private void Guardar()
    {
        var engine = AppEngine.Current;
        if (engine == null) return;

        // Lo escrito en el panel de ficha (Ficha DJ, Bandeja) y no guardado, igual que al cambiar de fila.
        try
        {
            _vm?.Fichas.GuardarAlCerrar();
            _vm?.Bandeja.GuardarAlCerrar();
        }
        catch { /* no poder guardarlo no puede impedir cerrar la aplicación */ }

        try
        {
            var cfg = engine.Config;
            cfg.WindowMaximized = WindowState == WindowState.Maximized;

            // Maximizada, el tamaño que interesa guardar es el que tenía ANTES: al restaurarla se
            // vuelve a ese, no a la pantalla entera.
            if (WindowState == WindowState.Normal)
            {
                cfg.WindowWidth = Width;
                cfg.WindowHeight = Height;
                cfg.WindowX = Position.X;
                cfg.WindowY = Position.Y;
            }

            engine.SaveConfig();
        }
        catch { /* no poder recordar el tamaño no puede impedir cerrar la aplicación */ }
    }
}
