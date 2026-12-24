using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Etiquetador.Core.Providers;

namespace Etiquetador.App.Views;

/// <summary>
/// Términos que el usuario dicta para reanalizar una canción concreta. <paramref name="Source"/>
/// va informado solo si eligió una coincidencia de la lista o pegó un enlace: entonces se busca
/// solo en esa fuente.
/// </summary>
public sealed record SearchTerms(string Artist, string Title, string Source = "");

/// <summary>Servicios que el diálogo necesita del ViewModel (búsqueda y resolución de enlaces).</summary>
public sealed record SearchServices(
    Func<string, string, Task<IReadOnlyList<Candidate>>> Find,
    Func<string, Task<LinkResolver.Result>> ResolveLink,
    Func<Task<LinkResolver.Result>> IdentifyByFingerprint);

/// <summary>
/// Diálogo previo a "Reanalizar": permite afinar qué se busca, ELEGIR entre las coincidencias del
/// catálogo, o pegar directamente el enlace de la canción (lo más exacto).
/// </summary>
public partial class SearchDialog : Window
{
    private readonly SearchServices? _svc;
    private SearchTerms? _result;
    private bool _busy;
    private bool _repetir;   // se pidió otra búsqueda con una en marcha
    private const string Buscando = "Buscando…";

    public SearchDialog() => InitializeComponent();

    public SearchDialog(string fileName, string artist, string title, SearchServices svc) : this()
    {
        _svc = svc;
        FileText.Text = fileName;
        ArtistBox.Text = artist;
        TitleBox.Text = title;
        Opened += async (_, _) =>
        {
            TitleBox.Focus();
            TitleBox.SelectAll();
            await RunSearchAsync();   // ya trae coincidencias al abrir
        };
    }

    /// <summary>Muestra el diálogo; devuelve null si el usuario cancela.</summary>
    public static async Task<SearchTerms?> AskAsync(Window owner, string fileName, string artist, string title,
        SearchServices svc)
    {
        var dlg = new SearchDialog(fileName, artist, title, svc);
        await dlg.ShowDialog(owner);
        return dlg._result;
    }

    // --- Búsqueda por texto ---

    internal async Task RunSearchAsync()
    {
        if (_svc == null) return;
        // Al abrir ya se busca sola con el nombre del archivo: si mientras tanto se corrige y se pulsa
        // Intro, se busca también lo escrito y solo se enseña eso. Antes no se hacía nada y quedaba
        // elegida la primera coincidencia de lo que había antes.
        SearchStatus.Text = Buscando;
        if (_busy) { _repetir = true; return; }
        _busy = true;
        SearchBtn.IsEnabled = false;
        Results.ItemsSource = null;
        UseSelectedBtn.IsEnabled = false;
        try
        {
            IReadOnlyList<Candidate> items = [];
            do
            {
                _repetir = false;
                try { items = await _svc.Find(ArtistBox.Text ?? "", TitleBox.Text ?? ""); }
                catch when (_repetir) { }   // era la búsqueda de antes; falta la de lo escrito
            } while (_repetir);
            Results.ItemsSource = items;
            // Si la huella ha escrito algo entretanto (que analiza, o que no la reconoce), se deja a la vista.
            if (SearchStatus.Text == Buscando)
                SearchStatus.Text = items.Count == 0
                    ? "Sin coincidencias. Prueba otra grafía."
                    : $"{items.Count} coincidencias — elige una o usa lo escrito.";
            if (items.Count > 0) Results.SelectedIndex = 0;
        }
        catch (Exception e) { SearchStatus.Text = "Error al buscar: " + e.Message; }
        finally { _busy = false; SearchBtn.IsEnabled = true; }
    }

    private async void Search_Click(object? sender, RoutedEventArgs e) => await RunSearchAsync();

    // Identifica por el AUDIO: no depende del nombre, ideal para las pistas imposibles.
    private async void Fingerprint_Click(object? sender, RoutedEventArgs e) => await IdentificarAsync();

    internal async Task IdentificarAsync()
    {
        if (_svc == null) return;
        FpBtn.IsEnabled = false;
        SearchStatus.Text = "Analizando el audio… (puede tardar unos segundos)";
        try
        {
            var res = await _svc.IdentifyByFingerprint();
            if (res.Candidate is { } c)
            {
                // Se rellenan los campos con lo identificado y se relanza la búsqueda para
                // que puedas ver y elegir la versión concreta.
                ArtistBox.Text = c.Artist;
                TitleBox.Text = c.Title;
                await RunSearchAsync();
                return;
            }
            SearchStatus.Text = "⚠ " + res.Error;
        }
        catch (Exception ex) { SearchStatus.Text = "⚠ " + ex.Message; }
        finally { FpBtn.IsEnabled = true; }
    }

    // --- Enlace directo ---

    // Ni el enlace ni la huella esperan a la búsqueda por nombre: al abrir hay siempre una en marcha, y
    // pulsarlos entonces no hacía nada.
    internal async Task UseLinkAsync()
    {
        if (_svc == null || !LinkBtn.IsEnabled) return;   // ya se está leyendo uno (con Intro no lo impide el botón)
        var url = (LinkBox.Text ?? "").Trim();
        if (url.Length == 0) { LinkStatus.Text = "Pega primero un enlace."; return; }

        LinkBtn.IsEnabled = false;
        LinkStatus.Text = "Leyendo el enlace…";
        try
        {
            var res = await _svc.ResolveLink(url);
            if (res.Candidate is { } c)
            {
                // Un enlace es inequívoco: se acepta directamente con su fuente.
                _result = new SearchTerms(c.Artist, c.Title, c.Source);
                Close();
                return;
            }
            LinkStatus.Text = "⚠ " + res.Error;
        }
        catch (Exception e) { LinkStatus.Text = "⚠ No se pudo leer el enlace: " + e.Message; }
        finally { LinkBtn.IsEnabled = true; }
    }

    private async void UseLink_Click(object? sender, RoutedEventArgs e) => await UseLinkAsync();

    private async void OnLinkKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await UseLinkAsync(); }
        else if (e.Key == Key.Escape) Cancel_Click(sender, e);
    }

    // --- Elegir / aceptar ---

    private void Results_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        => UseSelectedBtn.IsEnabled = Results.SelectedItem is Candidate;

    private void Results_DoubleTapped(object? sender, TappedEventArgs e) => UseSelected_Click(sender, e);

    // Elegir de la lista: se buscan EXACTAMENTE el artista y el título de esa coincidencia.
    private void UseSelected_Click(object? sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Candidate c) return;
        _result = new SearchTerms(c.Artist, c.Title, c.Source);   // se respeta la fuente elegida
        Close();
    }

    // Usar lo escrito, sin elegir de la lista.
    private void Ok_Click(object? sender, RoutedEventArgs e)
    {
        _result = new SearchTerms((ArtistBox.Text ?? "").Trim(), (TitleBox.Text ?? "").Trim());
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) { _result = null; Close(); }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await RunSearchAsync(); }   // Enter = buscar
        else if (e.Key == Key.Escape) Cancel_Click(sender, e);
    }
}
