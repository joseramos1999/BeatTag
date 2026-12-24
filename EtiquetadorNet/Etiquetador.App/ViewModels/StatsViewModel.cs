using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Etiquetador.App.Services;
using Etiquetador.Core.Analysis;

namespace Etiquetador.App.ViewModels;

/// <summary>Una barra del gráfico: etiqueta, recuento y ancho proporcional en píxeles.</summary>
public sealed class StatBarItem
{
    public string Label { get; init; } = "";
    public int Count { get; init; }
    public double BarWidth { get; init; }
}

/// <summary>Pestaña Estadísticas: reparto de la biblioteca por BPM, género, calidad, década y explícito.</summary>
public partial class StatsViewModel : ScanViewModelBase, IPaginaVisible
{
    private const double MaxBar = 240;

    /// <summary>
    /// Las estadísticas recorren la biblioteca entera (incluida la detección de letra explícita, que lee
    /// cada nombre): solo se rehacen con la página a la vista, y si no, al volver a ella.
    /// </summary>
    private readonly RecalculoDiferido _recalculo;

    public ObservableCollection<StatBarItem> ByBpm { get; } = new();
    public ObservableCollection<StatBarItem> ByGenre { get; } = new();
    public ObservableCollection<StatBarItem> ByQuality { get; } = new();
    public ObservableCollection<StatBarItem> ByDecade { get; } = new();
    public ObservableCollection<StatBarItem> ByExplicit { get; } = new();

    [ObservableProperty] private string _summary = "Pulsa Analizar para ver las estadísticas.";

    public StatsViewModel(AppEngine engine) : base(engine.Library)
    {
        // Sin recálculo aquí: se hace la primera vez que la página se muestra.
        _recalculo = new RecalculoDiferido(Recompute);
    }

    /// <summary>Lo avisa la vista.</summary>
    public bool Visible
    {
        get => _recalculo.Visible;
        set => _recalculo.CambiarVisible(value);
    }

    protected override void RecomputeReactive() => _recalculo.Pedir();

    protected override void Recompute()
        => _ = SinEsperar.Lanzar(CalcularAsync, e => Status = "No se pudieron calcular las estadísticas: " + e.Message);

    private int _vuelta;

    // El recuento va en segundo plano: MEDIDO con 20.000 canciones, dejaba la ventana parada entre 0,6 y 1 s.
    private async Task CalcularAsync()
    {
        var vuelta = ++_vuelta;
        Status = "Calculando las estadísticas…";
        var canciones = Store.Tracks.ToList();
        var s = await Task.Run(() => LibraryStats.Compute(canciones));
        if (vuelta != _vuelta) return;   // la biblioteca ha vuelto a cambiar: vale el último recuento
        Summary = $"{s.Total} canciones · {s.Incomplete} incompletas · {FormatDuration(s.TotalSeconds)} de música";
        Fill(ByBpm, s.ByBpm);
        Fill(ByGenre, s.ByGenre);
        Fill(ByQuality, s.ByQuality);
        Fill(ByDecade, s.ByDecade);
        Fill(ByExplicit, s.ByExplicit);
        Status = $"Estadísticas de {s.Total} canciones.";
    }

    private static void Fill(ObservableCollection<StatBarItem> dst, IReadOnlyList<StatItem> src)
    {
        dst.Clear();
        var max = src.Count == 0 ? 0 : src.Max(x => x.Count);
        foreach (var it in src)
            dst.Add(new StatBarItem { Label = it.Label, Count = it.Count, BarWidth = max == 0 ? 0 : (double)it.Count / max * MaxBar });
    }

    private static string FormatDuration(long sec)
    {
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" : $"{ts.Minutes}m";
    }
}
