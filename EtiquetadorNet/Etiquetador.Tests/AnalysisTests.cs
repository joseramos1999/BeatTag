using Etiquetador.Core;
using Etiquetador.Core.Analysis;

namespace Etiquetador.Tests;

public class AnalysisTests
{
    private static Track T(string path, string artist, string title, int bitrate = 320, int dur = 200)
        => new() { FilePath = path, Artist = artist, Title = title, Bitrate = bitrate, DurationSeconds = dur };

    // Con «m\:ss» los minutos eran los de dentro de la hora: una sesión de 75 minutos salía como «15:00».
    [Theory]
    [InlineData(0, "")]
    [InlineData(200, "3:20")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "60:00")]
    [InlineData(4500, "75:00")]
    [InlineData(7384, "123:04")]
    public void La_duracion_no_pierde_las_horas(int segundos, string texto)
    {
        Assert.Equal(texto, T(@"C:\a\1.mp3", "Artista", "Sesión", dur: segundos).Duration);
        Assert.Equal(texto, new Etiquetador.App.ViewModels.FilaRekordbox("1.mp3", "Artista", "Sesión", segundos, null, false).Duracion);
    }

    [Fact]
    public void Duplicados_modo_solo_titulo_ignora_artista()
    {
        var list = new[]
        {
            T(@"C:\a\1.mp3", "Artista X", "Gasolina"),
            T(@"C:\b\2.mp3", "Artista Y", "Gasolina"),   // distinto artista, mismo título
        };
        Assert.Empty(DuplicateFinder.Find(list, DuplicateMode.ArtistTitle));      // por artista+título: no
        Assert.Single(DuplicateFinder.Find(list, DuplicateMode.TitleOnly));       // solo título: sí
    }

    [Fact]
    public void Duplicados_modo_con_duracion_separa_por_longitud()
    {
        var corta = T(@"C:\a\1.mp3", "Quevedo", "Columbia", dur: 180);
        var larga = T(@"C:\b\2.mp3", "Quevedo", "Columbia", dur: 400);   // misma canción, duración muy distinta
        var lista = new[] { corta, larga };
        Assert.Single(DuplicateFinder.Find(lista, DuplicateMode.ArtistTitle));            // sin duración: duplicados
        Assert.Empty(DuplicateFinder.Find(lista, DuplicateMode.ArtistTitleDuration));     // con duración: no
    }

    [Fact]
    public void Duplicados_duracion_agrupa_por_cercania_no_por_bloque()
    {
        // 1 s de diferencia -> duplicados (aunque caigan en "bloques de 5 s" distintos)
        var cerca = new[] { T(@"C:\a\1.mp3", "Q", "Columbia", dur: 204), T(@"C:\b\2.mp3", "Q", "Columbia", dur: 205) };
        Assert.Single(DuplicateFinder.Find(cerca, DuplicateMode.ArtistTitleDuration));
        // 6 s de diferencia -> NO duplicados
        var lejos = new[] { T(@"C:\a\1.mp3", "Q", "Columbia", dur: 200), T(@"C:\b\2.mp3", "Q", "Columbia", dur: 206) };
        Assert.Empty(DuplicateFinder.Find(lejos, DuplicateMode.ArtistTitleDuration));
    }

    [Fact]
    public void Duplicados_agrupa_misma_cancion_variando_grafia()
    {
        var list = new[]
        {
            T(@"C:\a\1.mp3", "Bad Bunny", "Titi Me Pregunto"),
            T(@"C:\b\2.mp3", "BAD BUNNY", "Tití Me Preguntó"),   // acentos/mayúsculas -> misma clave
            T(@"C:\c\3.mp3", "Feid", "Classy 101"),
        };
        var groups = DuplicateFinder.Find(list);
        Assert.Single(groups);
        Assert.Equal(2, groups[0].Tracks.Count);
    }

    [Fact]
    public void Duplicados_original_y_edit_no_son_duplicados()
    {
        var list = new[]
        {
            T(@"C:\a\1.mp3", "Daddy Yankee", "Gasolina"),
            T(@"C:\b\2.mp3", "Daddy Yankee", "Gasolina (Extended)"),
        };
        Assert.Empty(DuplicateFinder.Find(list));
    }

    // Los pools publican todas las versiones con las mismas etiquetas: «Marcar sobrantes» se llevaba la Clean
    // y la Extended a la papelera por ser «copias» de la Dirty.
    [Theory]
    [InlineData(DuplicateMode.ArtistTitle)]
    [InlineData(DuplicateMode.ArtistTitleDuration)]
    public void Duplicados_las_versiones_que_nombra_el_archivo_no_son_copias(DuplicateMode modo)
    {
        Track V(string nombre) => T($@"C:\a\{nombre}.mp3", "Fisher", "Losing It");
        Assert.Empty(DuplicateFinder.Find(new[] { V("Fisher - Losing It (Clean)"), V("Fisher - Losing It (Dirty)"), V("Fisher - Losing It (Extended)"), V("Fisher - Losing It") }, modo));

        var grupos = DuplicateFinder.Find(new[]
        {
            V("Fisher - Losing It"), V("Fisher - Losing It (1)"), V("Fisher - Losing It - copia"), V("Fisher - Losing It (Original Mix)"),
            V("Fisher - Losing It (Clean)"), V("Losing It [clean] - Fisher"),
        }, modo);
        Assert.Equal(new[] { 4, 2 }, grupos.Select(g => g.Tracks.Count));
    }

    // La calidad del archivo no es otra versión, ni «Remastered» otra que «Remaster».
    [Theory]
    [InlineData("Fisher - Losing It (Extended Mix)", "Fisher - Losing It Extended Mix 320kbps")]
    [InlineData("Fisher - Losing It (Extended Mix)", "Fisher - Losing It (Extended Mix) 320 kbps")]
    [InlineData("Fisher - Losing It (Remastered 2011)", "Fisher - Losing It (2011 Remaster)")]
    [InlineData("Fisher - Losing It (Remastered 2011)", "Fisher - Losing It - Remastered 2011")]
    [InlineData("Fisher - Losing It (Extended Mix)", "Fisher - Losing It Extended Mix 96kbps")]
    [InlineData("Fisher - Losing It (Extended Mix)", "Fisher - Losing It Extended Mix 320kb")]
    [InlineData("Fisher - Losing It (Extended Mix)", "2024-12-24 Fisher - Losing It Extended Mix")]
    public void Duplicados_la_misma_version_escrita_de_otra_forma(string a, string b)
        => Assert.Single(DuplicateFinder.Find(new[] { a, b }.Select(n => T($@"C:\a\{n}.mp3", "Fisher", "Losing It"))));

    // El año distingue también fuera de paréntesis, y la «K» de un remezclador no es la de «128k».
    [Theory]
    [InlineData("Fisher - Losing It - Live 1985", "Fisher - Losing It - Live 1986")]
    [InlineData("Fisher - Losing It 128 K-391 Remix", "Fisher - Losing It (Remix)")]
    public void Duplicados_dos_versiones_que_se_escriben_parecido(string a, string b)
        => Assert.Empty(DuplicateFinder.Find(new[] { a, b }.Select(n => T($@"C:\a\{n}.mp3", "Fisher", "Losing It"))));

    // Dos versiones de la misma canción, cada una con su copia: son dos grupos y salían bajo una sola cabecera.
    [Theory]
    [InlineData(DuplicateMode.ArtistTitle, new[] { "clean", "dirty" })]
    [InlineData(DuplicateMode.ArtistTitleDuration, new[] { "clean", "dirty" })]
    [InlineData(DuplicateMode.TitleOnly, new[] { "" })]
    public void Duplicados_cada_grupo_dice_su_version(DuplicateMode modo, string[] versiones)
        => Assert.Equal(versiones, DuplicateFinder.Find(new[] { "(Clean)", "(Clean) (1)", "(Dirty)", "(Dirty) (1)" }.Select(v =>
            new Track { FilePath = $@"C:\a\Fisher - Losing It {v}.mp3", Artist = "Fisher", Title = "Losing It", DurationSeconds = 200 }), modo).Select(g => g.Version).Order());

    [Fact]
    public void Duplicados_ignora_sin_titulo()
    {
        var list = new[] { T(@"C:\a\1.mp3", "X", ""), T(@"C:\b\2.mp3", "X", "") };
        Assert.Empty(DuplicateFinder.Find(list));
    }

    [Theory]
    [InlineData(@"C:\x.flac", 0, QualityTier.Lossless)]
    [InlineData(@"C:\x.wav", 1411, QualityTier.Lossless)]
    [InlineData(@"C:\x.mp3", 320, QualityTier.High)]
    [InlineData(@"C:\x.mp3", 192, QualityTier.Medium)]
    [InlineData(@"C:\x.mp3", 96, QualityTier.Low)]
    [InlineData(@"C:\x.mp3", 0, QualityTier.Unknown)]
    public void Calidad_clasifica(string path, int bitrate, QualityTier expected)
        => Assert.Equal(expected, AudioQuality.Rate(new Track { FilePath = path, Bitrate = bitrate }));

    [Fact]
    public void Calidad_pobre_por_debajo_de_192()
    {
        Assert.True(AudioQuality.IsPoor(new Track { FilePath = "a.mp3", Bitrate = 128 }));
        Assert.False(AudioQuality.IsPoor(new Track { FilePath = "a.mp3", Bitrate = 320 }));
        Assert.False(AudioQuality.IsPoor(new Track { FilePath = "a.flac", Bitrate = 0 }));
    }
}
