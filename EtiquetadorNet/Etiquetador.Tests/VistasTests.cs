using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.App.Views;
using Etiquetador.Core;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// Lo que se ve: que nada quede fuera de la ventana, que los colores se lean y que las vistas hagan lo
/// que prometen. Las que se pueden crear sin plataforma gráfica se crean de verdad; las que llevan un
/// separador o son ventanas la necesitan, y de esas se lee el XAML.
/// </summary>
public class VistasTests : IDisposable
{
    private static readonly XNamespace Av = "https://github.com/avaloniaui";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-vistas-" + Guid.NewGuid().ToString("N"));
    private readonly LibraryStore _biblioteca;
    private readonly AppEngine _motor;

    public VistasTests()
    {
        _biblioteca = new LibraryStore(new AppConfig(), () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        _motor = MotorDePrueba.Crear(_dir, new Logger(), _biblioteca);
    }

    public void Dispose()
    {
        PonerMotorActual(null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static void PonerMotorActual(AppEngine? motor)
        => typeof(AppEngine).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, motor);

    private static string Carpeta(params string[] tramos)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Etiquetador.App", "Views", "MainWindow.axaml"))) dir = dir.Parent;
        Assert.True(dir != null, "no se encontró el árbol de fuentes desde " + AppContext.BaseDirectory);
        return Path.Combine(dir!.FullName, "Etiquetador.App", Path.Combine(tramos));
    }

    private static XDocument Xaml(string vista) => XDocument.Load(Carpeta("Views", vista + ".axaml"), LoadOptions.SetLineInfo);

    private static string Nombre(XElement e) => (string?)e.Attribute("Name") ?? (string?)e.Attribute(X + "Name") ?? "";

    // --- Anchos de las tablas ---

    public static TheoryData<string, Type, string> TablasConAnchos => new()
    {
        { "Biblioteca", typeof(LibraryView), "Archivo" },
        { "Enriquecer", typeof(EnrichView), "Archivo propuesto" },
        { "Duplicados", typeof(DuplicatesView), "Archivo" },
        { "Volumen", typeof(LoudnessView), "Archivo" },
        { "OrganizarDestinos", typeof(OrganizarPorGeneroView), "Estado" },
        { "OrganizarOmitidas", typeof(OrganizarPorGeneroView), "Motivo" },
    };

    // Se buscaba la tabla cuando la vista entra en la ventana, y entonces su contenido aún no está: no se
    // encontraba, así que los anchos ni se aplicaban ni se volvían a guardar.
    [Theory]
    [MemberData(nameof(TablasConAnchos))]
    public Task El_ancho_que_se_ajusto_vuelve_al_abrir_la_vista(string tabla, Type vista, string columna) => HiloDeInterfaz.Ejecutar(() =>
    {
        _motor.Config.ColumnWidths[tabla + "/v2"] = new() { [columna] = 333 };
        PonerMotorActual(_motor);

        var control = (Control)Activator.CreateInstance(vista)!;

        Assert.Contains(control.GetLogicalDescendants().OfType<DataGrid>().SelectMany(t => t.Columns),
                        c => c.Header?.ToString() == columna && c.Width is { IsAbsolute: true, Value: 333 });
    });

    // Con el resto de columnas también fijadas, la tabla dejaba de adaptarse a otra ventana; y si no cabía,
    // no se podía mover ningún borde: el DataGrid no lo permite mientras quede una columna «*».
    [Fact]
    public Task Mover_un_borde_guarda_solo_esa_columna_y_las_demas_siguen_repartiendose_el_ancho() => HiloDeInterfaz.Ejecutar(() =>
    {
        var estrella = new DataGridLength(2, DataGridLengthUnitType.Star);
        var tabla = new DataGrid
        {
            MinColumnWidth = 70,
            Columns =
            {
                new DataGridTextColumn { Header = "Archivo", Width = estrella, MinWidth = 100 },
                new DataGridTextColumn { Header = "Año", Width = new DataGridLength(80), MinWidth = 60 },
                new DataGridTextColumn { Header = "Título", Width = estrella },   // el mínimo es el de la tabla
            },
        };
        var cabecera = new DataGridColumnHeader { Content = "Año" };
        Hijos(tabla).Add(cabecera);
        var guardados = 0;
        GridBehaviors.RememberColumnWidths(tabla, "Prueba", _motor.Config, () => guardados++);

        // Un clic en la cabecera, para ordenar, no guarda nada.
        cabecera.RaiseEvent(Pulsar(cabecera));
        Assert.DoesNotContain(tabla.Columns, c => c.Width.IsStar || c.MinWidth > 30);
        cabecera.RaiseEvent(Soltar(cabecera));
        Assert.Equal(0, guardados);

        cabecera.RaiseEvent(Pulsar(cabecera));
        tabla.Columns[1].Width = new DataGridLength(140);
        cabecera.RaiseEvent(Soltar(cabecera));

        Assert.Equal(1, guardados);
        Assert.Equal(new() { ["Año"] = 140 }, _motor.Config.ColumnWidths["Prueba/v2"]);
        Assert.Equal((140, 140), (tabla.Columns[1].Width.Value, tabla.Columns[1].MinWidth));   // con un mínimo menor, encogería cuando la tabla no cabe
        Assert.All([tabla.Columns[0], tabla.Columns[2]], c => Assert.True(c.Width is { IsStar: true, Value: 2 }));
        Assert.Equal((100, 70), (tabla.Columns[0].MinWidth, tabla.Columns[2].MinWidth));
    });

    // Si el botón se soltaba antes de que la tabla se midiera, se guardaba el mínimo rebajado: 30 píxeles.
    [Fact]
    public Task El_doble_clic_en_la_cabecera_guarda_el_ancho_del_contenido() => HiloDeInterfaz.Ejecutar(() =>
    {
        var tabla = new DataGrid { Columns = { new DataGridTextColumn { Header = "Título", Width = new DataGridLength(100), MinWidth = 80 } } };
        var cabecera = new DataGridColumnHeader { Content = "Título" };
        Hijos(tabla).Add(cabecera);
        tabla.DoubleTapped += (s, e) => GridBehaviors.AutoFitOnHeaderDoubleTap(s, e);
        GridBehaviors.RememberColumnWidths(tabla, "Prueba", _motor.Config, () => { });
        var pulsar = Pulsar(cabecera);

        cabecera.RaiseEvent(pulsar);
        cabecera.RaiseEvent(new TappedEventArgs(InputElement.DoubleTappedEvent, pulsar));
        cabecera.RaiseEvent(Soltar(cabecera));
        Assert.Empty(_motor.Config.ColumnWidths);

        tabla.Columns[0].Width = new DataGridLength(240);   // lo que mide el contenido
        TerminarMedida(tabla);

        Assert.Equal(new() { ["Título"] = 240 }, _motor.Config.ColumnWidths["Prueba/v2"]);
    });

    // La tabla calcula la barra horizontal con los anchos de paso: al sacar el puntero de la cabecera se
    // quedaba a la vista, tapando la última fila, aunque todo cupiera.
    [Fact]
    public Task Al_salir_de_la_cabecera_la_tabla_se_vuelve_a_medir() => HiloDeInterfaz.Ejecutar(() =>
    {
        var tabla = new DataGrid { Columns = { new DataGridTextColumn { Header = "Título", Width = new DataGridLength(1, DataGridLengthUnitType.Star) } } };
        var cabecera = new DataGridColumnHeader { Content = "Título" };
        Hijos(tabla).Add(cabecera);
        GridBehaviors.RememberColumnWidths(tabla, "Prueba", _motor.Config, () => { });

        cabecera.RaiseEvent(Pulsar(cabecera));
        cabecera.RaiseEvent(Soltar(cabecera));
        Medir();
        Assert.False(tabla.IsMeasureValid);

        Medir();
        tabla.RaiseEvent(Soltar(tabla));   // en una fila, lejos de la cabecera
        Medir();
        Assert.True(tabla.IsMeasureValid);   // una vez, no en cada medida ni en cada clic

        void Medir()
        {
            for (var i = 0; i < 2; i++) tabla.Measure(new Size(500, 300));   // la primera coloca las columnas y pide otra
            Assert.True(tabla.IsMeasureValid);
            TerminarMedida(tabla);
        }
    });

    /// <summary>El aviso de que la ventana ha terminado de medirse, que sin ventana no llega.</summary>
    private static void TerminarMedida(Control c)
        => ((EventHandler?)typeof(Avalonia.Layout.Layoutable).GetField("_layoutUpdated", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(c))?.Invoke(c, EventArgs.Empty);

    private static IList<Visual> Hijos(Visual v)
        => (IList<Visual>)typeof(Visual).GetProperty("VisualChildren", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(v)!;

    private static PointerPressedEventArgs Pulsar(Control c) => new(c, new Avalonia.Input.Pointer(1, PointerType.Mouse, true), c, default, 0,
        new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None);

    private static PointerReleasedEventArgs Soltar(Control c) => new(c, new Avalonia.Input.Pointer(1, PointerType.Mouse, true), c, default, 0,
        new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left);

    // La Ayuda dice que el ancho ajustado se recuerda, sin distinguir tablas.
    [Fact]
    public void Todas_las_tablas_recuerdan_sus_anchos_desde_que_se_crea_la_vista()
    {
        foreach (var archivo in Directory.GetFiles(Carpeta("Views"), "*.axaml"))
        {
            var tablas = XDocument.Load(archivo).Descendants(Av + "DataGrid").Count();
            if (tablas == 0) continue;
            var codigo = File.ReadAllText(archivo + ".cs");
            var llamadas = codigo.Split("GridBehaviors.EnableWidthMemory(").Length - 1;
            var todas = codigo.Contains("foreach (var tabla in ") && codigo.Contains("GridBehaviors.EnableWidthMemory(tabla, ");

            Assert.True(todas || llamadas == tablas, $"{Path.GetFileName(archivo)}: {tablas} tablas y {llamadas} llamadas a EnableWidthMemory");
        }
    }

    // Diecisiete columnas no caben en una ventana normal. Con algún ancho «*» la tabla llena la ventana si
    // puede; si no, el mínimo de cada columna la mantiene legible y sale la barra horizontal.
    [Fact]
    public Task Las_columnas_de_Enriquecer_no_bajan_de_un_ancho_legible() => HiloDeInterfaz.Ejecutar(() =>
    {
        var columnas = new EnrichView().GetLogicalDescendants().OfType<DataGrid>().First().Columns;

        Assert.Contains(columnas, c => c.Width.IsStar);
        foreach (var c in columnas)
        {
            var minimo = c.Header?.ToString() is "Artista" or "Título" or "Álbum" or "Género" or "Archivo (original)" or "Archivo propuesto" or "Por qué" ? 80 : 45;
            Assert.True(c.MinWidth >= minimo, $"«{c.Header}» puede quedarse en {c.MinWidth} píxeles");
        }
    });

    // --- Páginas y barras que no caben ---

    // Con MinHeight, el ScrollViewer mide el contenido con alto infinito y la tabla crea todas sus filas.
    [Theory]
    [InlineData(1000, 900, 900)]
    [InlineData(1000, 300, 600)]
    [InlineData(600, 300, 720)]
    public Task Un_contenido_que_no_cabe_se_desplaza_con_un_alto_concreto(double ancho, double alto, double esperado) => HiloDeInterfaz.Ejecutar(() =>
    {
        var contenido = new Grid { Height = 600 };
        var hueco = new ScrollViewer { Content = contenido };
        GridBehaviors.DesplazarSiNoCabe(hueco);

        hueco.RaiseEvent(new SizeChangedEventArgs(Control.SizeChangedEvent, hueco, default, new Size(ancho, alto)));

        Assert.Equal(esperado, contenido.Height);
        Assert.Equal(0, contenido.MinHeight);
    });

    [Theory]
    [InlineData("MainWindow", "Hueco", 600)]
    [InlineData("AsistenteView", "GeneroScroll", 620)]
    public void Las_paginas_con_tablas_tienen_un_alto_minimo_que_se_desplaza(string vista, string hueco, double alMenos)
    {
        var scroll = Assert.Single(Xaml(vista).Descendants(Av + "ScrollViewer"), e => Nombre(e) == hueco);
        var contenido = Assert.Single(scroll.Elements());

        Assert.True((double?)contenido.Attribute("Height") >= alMenos, $"{vista}: el contenido de {hueco} no fija su alto");
        Assert.Null(contenido.Attribute("MinHeight"));
        Assert.Contains($"GridBehaviors.DesplazarSiNoCabe({hueco});", File.ReadAllText(Carpeta("Views", vista + ".axaml.cs")));
        Assert.Empty(contenido.Descendants(Av + "Expander"));   // el alto es fijo: al abrirse, les quitaba el sitio a las tablas
    }

    // Al coger el foco, la tabla se trae entera a la vista: la página se movía bajo el puntero y el siguiente
    // clic marcaba otra canción. «Unspecified» es al volver a la ventana o al cerrarse el menú del clic derecho.
    [Theory]
    [InlineData(NavigationMethod.Pointer, false)]
    [InlineData(NavigationMethod.Unspecified, false)]
    [InlineData(NavigationMethod.Tab, true)]
    [InlineData(NavigationMethod.Directional, true)]
    public Task La_pagina_solo_se_desplaza_a_lo_que_coge_el_foco_con_el_teclado(NavigationMethod como, bool seTraeALaVista) => HiloDeInterfaz.Ejecutar(() =>
    {
        var tabla = new DataGrid();
        var contenido = new Grid { Height = 600, Children = { tabla } };
        var hueco = new ScrollViewer { Content = contenido };
        Hijos(hueco).Add(contenido);   // lo pone la plantilla, y por ahí suben los eventos
        GridBehaviors.DesplazarSiNoCabe(hueco);
        var peticiones = 0;
        hueco.AddHandler(Control.RequestBringIntoViewEvent, (_, _) => peticiones++);
        tabla.Measure(new Size(500, 300));   // sin tamaño, la petición se deja para más tarde
        tabla.Arrange(new Rect(0, 0, 500, 300));

        tabla.RaiseEvent(new FocusChangedEventArgs(InputElement.GotFocusEvent) { NavigationMethod = como });

        Assert.Equal(seTraeALaVista ? 1 : 0, peticiones);
    });

    // Tras pinchar una canción, las flechas llevaban la elegida por debajo del borde de la ventana. Con otra
    // tecla la página no se mueve: Ctrl a secas es elegir varias con el ratón.
    [Theory]
    [InlineData(Key.Down, true)]
    [InlineData(Key.PageUp, true)]
    [InlineData(Key.Enter, true)]
    [InlineData(Key.LeftCtrl, false)]
    [InlineData(Key.A, false)]
    public Task La_pagina_sigue_a_la_fila_al_moverse_con_el_teclado(Key tecla, bool seTraeALaVista) => HiloDeInterfaz.Ejecutar(() =>
    {
        var tabla = new DataGrid();
        var editando = new TextBox();
        DataGridCell anterior = new(), actual = new();
        foreach (Control c in new Control[] { editando, anterior, actual }) Hijos(tabla).Add(c);
        ((IPseudoClasses)actual.Classes).Set(":current", true);
        tabla.KeyDown += (_, _) => Hijos(tabla).Remove(editando);   // lo que hace Intro con la celda que se edita
        var contenido = new Grid { Height = 600, Children = { tabla } };
        var hueco = new ScrollViewer { Content = contenido };
        Hijos(hueco).Add(contenido);
        GridBehaviors.DesplazarSiNoCabe(hueco);
        var traidas = new List<object?>();
        hueco.AddHandler(Control.RequestBringIntoViewEvent, (_, e) => traidas.Add(e.TargetObject));
        actual.Measure(new Size(500, 30));
        actual.Arrange(new Rect(0, 0, 500, 30));

        editando.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = tecla });

        Assert.Equal(seTraeALaVista ? [actual] : [], traidas);
    });

    // Un StackPanel horizontal ni pasa de línea ni deja que el texto lo haga: lo que no cabe se queda fuera
    // de la ventana, sin barra para llegar. Las barras largas van en un WrapPanel.
    [Fact]
    public void Ninguna_barra_larga_ni_texto_con_salto_van_en_una_fila_que_no_pasa_de_linea()
    {
        string[] controles = ["Button", "CheckBox", "ComboBox", "TextBox", "NumericUpDown", "RadioButton", "ToggleSwitch"];
        var malas = new List<string>();
        foreach (var archivo in Directory.GetFiles(Carpeta("Views"), "*.axaml"))
        foreach (var fila in XDocument.Load(archivo, LoadOptions.SetLineInfo).Descendants(Av + "StackPanel")
                                      .Where(e => (string?)e.Attribute("Orientation") == "Horizontal"))
        {
            var hijos = fila.Elements().ToList();
            var linea = ((System.Xml.IXmlLineInfo)fila).LineNumber;
            if (hijos.Count(h => controles.Contains(h.Name.LocalName)) >= 5) malas.Add($"{Path.GetFileName(archivo)}:{linea} (barra larga)");
            if (hijos.Any(h => h.Name.LocalName == "TextBlock" && (string?)h.Attribute("TextWrapping") == "Wrap")) malas.Add($"{Path.GetFileName(archivo)}:{linea} (texto con salto)");
        }

        Assert.True(malas.Count == 0, string.Join("\n", malas));
    }

    // Barras más cortas que las de arriba, pero con textos largos: tampoco cabían.
    [Theory]
    [InlineData("SettingsView", "Limpiar")]
    [InlineData("SettingsView", "Probar")]
    [InlineData("SettingsView", "Instalar Ollama")]
    [InlineData("SettingsView", "Probar conexión")]
    [InlineData("IdentifyView", "Usar también AudD (de pago) con las que el gratuito no reconozca")]
    [InlineData("QualityView", "Analizar calidad real")]
    [InlineData("DuplicatesView", "🗑 Enviar marcadas a la papelera")]
    [InlineData("ColeccionesView", "Guardar como lista (M3U8)")]
    public void Estos_controles_van_en_una_barra_que_pasa_de_linea(string vista, string texto)
    {
        var control = Assert.Single(Xaml(vista).Descendants(), e => (string?)e.Attribute("Content") == texto || (string?)e.Attribute("Text") == texto);

        Assert.DoesNotContain(control.Ancestors(Av + "StackPanel"), a => (string?)a.Attribute("Orientation") == "Horizontal");
    }

    // El aviso de que falta la clave de AcoustID mide 446 píxeles más que el hueco que le quedaba junto a los botones.
    [Fact]
    public void El_estado_de_Reanalizar_se_lee_entero()
    {
        var estado = Assert.Single(Xaml("SearchDialog").Descendants(Av + "TextBlock"), e => Nombre(e) == "SearchStatus");

        Assert.Equal("Wrap", (string?)estado.Attribute("TextWrapping"));
        Assert.DoesNotContain(estado.Ancestors(Av + "StackPanel"), a => (string?)a.Attribute("Orientation") == "Horizontal");
    }

    // «Cancelar», «Todas las marcadas (1.234)» y «Solo las visibles (98)» miden 475 píxeles y con 480 de ancho el hueco era de 440.
    [Fact]
    public void La_confirmacion_tiene_sitio_para_sus_tres_botones()
        => Assert.True((double?)Xaml("ConfirmDialog").Root!.Attribute("Width") >= 560);

    // --- Diálogos ---

    [Fact]
    public void Todos_los_dialogos_se_cierran_con_Escape()
    {
        foreach (var archivo in Directory.GetFiles(Carpeta("Views"), "*Dialog.axaml"))
            Assert.True(XDocument.Load(archivo).Descendants(Av + "Button").Count(b => (string?)b.Attribute("IsCancel") == "True") == 1,
                        Path.GetFileName(archivo) + " no se cierra con Escape desde cualquier control");
    }

    // Con 3.000 descartadas, crear todas las casillas eran 2,4 s al abrir y 2,7 s por letra en el buscador.
    [Fact]
    public void Recuperar_descartadas_solo_crea_las_casillas_a_la_vista()
    {
        var lista = Assert.Single(Xaml("RestoreIgnoredDialog").Descendants(Av + "ItemsControl"), e => Nombre(e) == "List");

        Assert.Single(lista.Element(Av + "ItemsControl.ItemsPanel")!.Descendants(Av + "VirtualizingStackPanel"));
    }

    // Se abre buscando el nombre del archivo; si se corrige y se pulsa Intro antes de que responda, no puede
    // quedar elegida una canción de lo que había antes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Lo_que_se_escribe_durante_la_busqueda_inicial_tambien_se_busca(bool fallaLaInicial) => HiloDeInterfaz.Ejecutar(async () =>
    {
        var pedidas = new List<string>();
        var primera = new TaskCompletionSource();
        var d = Reanalizar(pedidas, primera.Task);

        var inicial = d.RunSearchAsync();
        d.TitleBox.Text = "Tití Me Preguntó";
        await d.RunSearchAsync();
        if (fallaLaInicial) primera.SetException(new HttpRequestException("sin conexión")); else primera.SetResult();
        await inicial;

        Assert.Equal(["pista01", "Tití Me Preguntó"], pedidas);
        Assert.Equal("Tití Me Preguntó", Assert.Single(d.Results.ItemsSource!.Cast<Candidate>()).Title);
        Assert.StartsWith("1 coincidencias", d.SearchStatus.Text);
    });

    // Mientras corría esa búsqueda, «Usar enlace» y «Identificar por huella» no hacían nada ni lo decían.
    [Fact]
    public Task El_enlace_y_la_huella_no_esperan_a_la_busqueda_inicial() => HiloDeInterfaz.Ejecutar(async () =>
    {
        var pedidas = new List<string>();
        var primera = new TaskCompletionSource();
        var huella = new TaskCompletionSource<LinkResolver.Result>();
        var enlaces = new List<string>();
        var d = Reanalizar(pedidas, primera.Task, url => { enlaces.Add(url); return Task.FromResult(new LinkResolver.Result(null, "No es una canción.")); }, () => huella.Task);
        var inicial = d.RunSearchAsync();

        d.LinkBox.Text = "https://www.deezer.com/track/1";
        await d.UseLinkAsync();
        Assert.Equal(["https://www.deezer.com/track/1"], enlaces);
        Assert.Equal("⚠ No es una canción.", d.LinkStatus.Text);

        var identificar = d.IdentificarAsync();
        primera.SetResult();
        await inicial;
        Assert.StartsWith("Analizando el audio", d.SearchStatus.Text);   // la inicial ha terminado; la huella, no

        huella.SetResult(new(new Candidate("AcoustID", "Bad Bunny", "Tití Me Preguntó", "", "", 0), ""));
        await identificar;
        Assert.Equal(["pista01", "Tití Me Preguntó"], pedidas);
        Assert.StartsWith("1 coincidencias", d.SearchStatus.Text);
    });

    [Fact]
    public Task La_busqueda_inicial_no_tapa_el_aviso_de_la_huella() => HiloDeInterfaz.Ejecutar(async () =>
    {
        var primera = new TaskCompletionSource();
        var d = Reanalizar([], primera.Task, huella: () => Task.FromResult(new LinkResolver.Result(null, "No se reconoce.")));

        var inicial = d.RunSearchAsync();
        await d.IdentificarAsync();
        primera.SetResult();
        await inicial;

        Assert.Equal("⚠ No se reconoce.", d.SearchStatus.Text);
        Assert.Single(d.Results.ItemsSource!.Cast<Candidate>());
    });

    // La ventana de verdad pide plataforma gráfica: se crea sin constructor y con los controles que usa.
    private static SearchDialog Reanalizar(List<string> pedidas, Task primera, Func<string, Task<LinkResolver.Result>>? enlace = null, Func<Task<LinkResolver.Result>>? huella = null)
    {
        var d = (SearchDialog)RuntimeHelpers.GetUninitializedObject(typeof(SearchDialog));
        d.ArtistBox = new TextBox();
        d.TitleBox = new TextBox { Text = "pista01" };
        d.LinkBox = new TextBox();
        (d.SearchBtn, d.FpBtn, d.LinkBtn, d.UseSelectedBtn) = (new Button(), new Button(), new Button(), new Button());
        (d.SearchStatus, d.LinkStatus) = (new TextBlock(), new TextBlock());
        d.Results = new ListBox();
        typeof(SearchDialog).GetField("_svc", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(d, new SearchServices(
            async (_, titulo) =>
            {
                pedidas.Add(titulo);
                if (pedidas.Count == 1) await primera;
                return [new Candidate("Deezer", "", titulo, "", "", 0)];
            }, enlace!, huella!));
        return d;
    }

    // --- Lectores de pantalla ---

    [Theory]
    [InlineData("EditorView")]
    [InlineData("SettingsView")]
    public void Cada_caja_de_texto_dice_que_dato_es(string vista)
    {
        foreach (var caja in Xaml(vista).Descendants(Av + "TextBox"))
            Assert.False(string.IsNullOrWhiteSpace((string?)caja.Attribute("AutomationProperties.Name")),
                         $"{vista}: la caja {(string?)caja.Attribute("Text")} se anuncia sin nombre");
    }

    [Fact]
    public void El_boton_de_quitar_carpeta_no_se_lee_como_una_equis()
        => Assert.Equal("Quitar esta carpeta", (string?)QuitarCarpeta().Attribute("AutomationProperties.Name"));

    private static XElement QuitarCarpeta()
        => Assert.Single(Xaml("FolderListView").Descendants(Av + "Button"), b => (string?)b.Attribute("Content") == "✕");

    // --- Contraste ---

    /// <summary>Los colores de un tema de Tema.axaml, por clave.</summary>
    private static Dictionary<string, string> Colores(string tema)
        => XDocument.Load(Carpeta("Tema.axaml")).Descendants(Av + "ResourceDictionary")
                    .Single(d => (string?)d.Attribute(X + "Key") == tema).Elements(Av + "SolidColorBrush")
                    .ToDictionary(b => (string)b.Attribute(X + "Key")!, b => (string)b.Attribute("Color")!);

    private static double Contraste(string a, string b)
    {
        static double Luz(string hex)
        {
            double Canal(int i)
            {
                var c = int.Parse(hex.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber) / 255.0;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Canal(0) + 0.7152 * Canal(1) + 0.0722 * Canal(2);
        }
        var (x, y) = (Luz(a), Luz(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    // 4,5:1 es el mínimo recomendado para texto normal (WCAG AA). Los fondos son los de la lista del registro.
    [Theory]
    [InlineData("Light", "#F2F2F2")]
    [InlineData("Dark", "#2B2B2B")]
    public void El_registro_y_los_titulos_de_la_barra_lateral_se_leen(string tema, string fondoRegistro)
    {
        var colores = Colores(tema);

        Assert.True(Contraste(colores["NavGrupo"], colores["NavFondo"]) >= 4.5, "títulos de la barra lateral");
        foreach (var tipo in Enum.GetValues<LogKind>())
            Assert.True(Contraste(colores[LogLine.Clave(tipo)], fondoRegistro) >= 4.5, $"línea «{tipo}» del registro, tema {tema}");
    }

    // Si el enlace se pierde, las líneas salen todas del mismo color y nada más lo dice.
    [Fact]
    public void Cada_linea_del_registro_toma_el_color_de_su_tipo_y_del_tema()
    {
        var mensaje = Assert.Single(Xaml("SettingsView").Descendants(Av + "TextBlock"), t => (string?)t.Attribute("Text") == "{Binding Message}");
        var color = Assert.Single(mensaje.Elements(Av + "TextBlock.Foreground").Elements(Av + "MultiBinding"));

        Assert.Equal("{x:Static vm:LogLine.Pincel}", (string?)color.Attribute("Converter"));
        Assert.Equal(["Kind", "$parent[ListBox].ActualThemeVariant"], color.Elements(Av + "Binding").Select(b => (string?)b.Attribute("Path")));
    }

    // --- Vaciar carpetas ---

    [Theory]
    [InlineData("LibraryView")]
    [InlineData("EnrichView")]
    public void Vaciar_carpetas_pregunta_y_espera_a_que_no_haya_un_proceso(string vista)
    {
        var boton = Assert.Single(Xaml(vista).Descendants(Av + "Button"), b => (string?)b.Attribute("Content") == "Vaciar carpetas");

        Assert.Null(boton.Attribute("Command"));   // sin pasar por la confirmación
        Assert.Equal("ClearFolders_Click", (string?)boton.Attribute("Click"));
        Assert.Equal("{Binding !IsBusy}", (string?)boton.Attribute("IsEnabled"));
        Assert.Contains("ConfirmarVaciarAsync", File.ReadAllText(Carpeta("Views", vista + ".axaml.cs")));
        Assert.Contains("!DataContext.IsBusy", (string?)QuitarCarpeta().Attribute("IsEnabled"));
    }

    [Fact]
    public void Vaciar_carpetas_dice_cuantas_se_quitan()
    {
        Assert.Equal("Quitar la carpeta de la lista", FolderListView.TextosVaciar(1).Titulo);
        Assert.Contains("las 3 carpetas", FolderListView.TextosVaciar(3).Titulo);
        Assert.Contains("No se borra ningún archivo de música", FolderListView.TextosVaciar(3).Nota);
    }

    // Soltar una carpeta no pasa por ningún botón apagado: el escaneo que venía detrás daba por terminado el
    // proceso en marcha y desbloqueaba el resto de la aplicación.
    [Fact]
    public void Una_carpeta_que_se_suelta_durante_un_proceso_no_se_anade()
    {
        Directory.CreateDirectory(_dir);
        var biblioteca = new LibraryViewModel(_motor) { IsBusy = true };
        var enriquecer = new EnrichViewModel(_motor) { IsBusy = true };

        Assert.False(biblioteca.AddFolder(_dir));
        enriquecer.AddFolder(_dir);

        Assert.Empty(_biblioteca.Folders);
        Assert.Contains("Espera", biblioteca.Status);
        Assert.Contains("Espera", enriquecer.Status);

        biblioteca.IsBusy = false;
        Assert.True(biblioteca.AddFolder(_dir));
    }
}
