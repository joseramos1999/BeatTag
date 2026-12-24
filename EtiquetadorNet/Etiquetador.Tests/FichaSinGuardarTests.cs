using System.Reflection;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Lo escrito en el panel de ficha y todavía sin guardar no se pierde ni se ignora: al poner la energía
/// con el teclado, al escribir la ficha en el comentario y cuando otra página cambia fichas. En Ficha DJ
/// y en la Bandeja, con el motor de verdad.
/// </summary>
public class FichaSinGuardarTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppEngine _motor;
    private readonly Track[] _temas;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    public FichaSinGuardarTests()
    {
        _temas = new[] { "a.mp3", "b.mp3" }.Select(n =>
        {
            var ruta = Path.Combine(_dir, n);
            Mp3Fixture.WriteMinMp3(ruta);
            return new Track { FilePath = ruta, Artist = "Fisher", Title = n };
        }).ToArray();

        var paths = new AppPaths(Path.Combine(_dir, "datos"));
        var biblioteca = new LibraryStore(new AppConfig(), () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        foreach (var t in _temas) biblioteca.Tracks.Add(t);
        _motor = MotorDePrueba.Crear(paths.DataDir, new Logger(), biblioteca);
        void Poner(string campo, object valor) => typeof(AppEngine).GetField(campo, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_motor, valor);
        Poner("<Fichas>k__BackingField", new AlmacenFichas(paths.FichasDjPath));
        Poner("<Bandeja>k__BackingField", new AlmacenBandeja(paths.BandejaPath));
    }

    /// <summary>Lo que las dos páginas tienen en común para estas pruebas, con las dos canciones seleccionadas.</summary>
    private sealed record Pagina(FichaEditorViewModel Editor, Action<int> Energia, Func<Task> Volcar, Func<string> Estado, Func<int> Seleccionadas);

    private Pagina Abrir(string cual, string filtro = "Todas")
    {
        if (cual == "Ficha DJ")
        {
            var f = new FichasViewModel(_motor) { Visible = true };
            f.Seleccionar(f.Rows);
            f.Filtro = filtro;
            // Como la tabla de verdad: al salir una fila del filtro, sale también de la selección.
            f.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(f.FiltroInfo)) f.Seleccionar(f.RowsView.OfType<FichaRow>().ToList());
            };
            return new(f.Editor, f.PonerEnergiaRapida, f.VolcarAlComentarioAsync, () => f.Status, () => f.CuantasSeleccionadas);
        }
        var b = new BandejaViewModel(_motor);
        foreach (var t in _temas) b.Rows.Add(new BandejaRow(t, null, new EntradaBandeja()));
        b.Visible = true;
        b.Seleccionar(b.Rows);
        return new(b.Editor, b.PonerEnergiaRapida, b.VolcarAlComentarioAsync, () => b.Status, () => b.CuantasSeleccionadas);
    }

    private static string Comentario(string ruta)
    {
        using var f = TagLib.File.Create(ruta);
        return f.Tag.Comment ?? "";
    }

    [Theory]
    [InlineData("Ficha DJ", "Todas")]
    [InlineData("Ficha DJ", "Sin energía")]   // al guardar, las dos salen del filtro
    [InlineData("Bandeja", "Todas")]
    public void Poner_la_energia_con_el_teclado_guarda_tambien_lo_escrito(string pagina, string filtro)
    {
        var p = Abrir(pagina, filtro);
        p.Editor.Pico = true;
        p.Editor.Etiquetas = "boda, público mayor";

        p.Energia(8);

        Assert.All(_temas, t =>
        {
            var f = _motor.Fichas.Obtener(t.FilePath)!;
            Assert.Equal(8, f.Energia);
            Assert.Equal(MomentoSet.Pico, f.Momentos);
            Assert.Equal(new[] { "boda", "público mayor" }, f.Etiquetas);
        });
        var guardada = pagina == "Bandeja" ? "Ficha guardada." : "Ficha guardada en 2 canciones.";
        SpinWait.SpinUntil(() => p.Estado() == guardada, TimeSpan.FromSeconds(30));   // se escribe en segundo plano
        Assert.Equal(guardada, p.Estado());
        if (filtro != "Todas") return;
        Assert.True(p.Editor.Pico);   // y el panel lo sigue enseñando
        Assert.Equal("boda, público mayor", p.Editor.Etiquetas);
    }

    // El archivo recibía la ficha anterior mientras el panel enseñaba la nueva.
    [Theory]
    [InlineData("Ficha DJ", "Todas")]
    [InlineData("Ficha DJ", "Sin ficha")]   // al guardar, la selección se queda vacía: se escribe igual
    [InlineData("Bandeja", "Todas")]
    public async Task Escribir_la_ficha_en_el_comentario_usa_lo_que_se_ve_en_el_panel(string pagina, string filtro)
    {
        var p = Abrir(pagina, filtro);
        p.Editor.Energia = p.Editor.OpcionesEnergia.Single(o => o.Valor == 9);
        p.Editor.Pico = true;

        await p.Volcar();

        Assert.All(_temas, t => Assert.Equal("[DJ: E9 · Pico]", Comentario(t.FilePath)));
        Assert.StartsWith("Comentario actualizado en 2", p.Estado());
    }

    [Fact]
    public void Borrar_las_fichas_dice_cuantas_aunque_salgan_del_filtro()
    {
        _motor.GuardarFichas(_temas.Select(t => t.FilePath).ToList(), new CambiosFicha { Energia = 5 });
        var f = new FichasViewModel(_motor) { Visible = true };
        f.Filtro = "Con ficha";
        f.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(f.FiltroInfo)) f.Seleccionar(f.RowsView.OfType<FichaRow>().ToList());
        };
        f.Seleccionar(f.Rows);

        f.BorrarSeleccion();

        Assert.Equal(0, f.CuantasSeleccionadas);
        Assert.Equal("Ficha borrada en 2 canción(es).", f.Status);
    }

    // El Asistente acepta fichas mientras se escribe en el panel: se conserva lo de los dos.
    [Theory]
    [InlineData("Ficha DJ")]
    [InlineData("Bandeja")]
    public void Un_cambio_de_fichas_de_otra_pagina_no_borra_lo_escrito(string pagina)
    {
        var p = Abrir(pagina);
        p.Editor.Etiquetas = "boda";

        _motor.GuardarFichas(new[] { _temas[0].FilePath }, new CambiosFicha { Idioma = "ES" });
        _motor.AvisarFichasCambiadas();

        var f = _motor.Fichas.Obtener(_temas[0].FilePath)!;
        Assert.Equal("ES", f.Idioma);
        Assert.Equal(new[] { "boda" }, f.Etiquetas);
        Assert.Equal("boda", p.Editor.Etiquetas);
        Assert.Contains("para no perder lo escrito", p.Estado());
        Assert.Equal(2, p.Seleccionadas());
    }
}
