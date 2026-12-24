using Etiquetador.Core;
using Etiquetador.Core.Analysis;
using Etiquetador.Core.Dj;

namespace Etiquetador.Tests;

/// <summary>
/// Títulos y artistas en cirílico, hangul o japonés en la Bandeja y en Duplicados, que comparten
/// criterio. Comparando solo a-z/0-9, de «봄날 (Remix)» y «불타오르네 (Remix)» quedaba «remix» en las
/// dos y la Bandeja proponía sustituir una por la otra; y dos copias de «Группа крови» no se veían.
/// </summary>
public class OtrosAlfabetosTests
{
    private static Track Tema(string carpeta, string artista, string titulo, int kbps = 320) => new()
    {
        FilePath = Path.Combine(Path.GetTempPath(), carpeta, "tema.mp3"), Artist = artista, Title = titulo,
        Bitrate = kbps, DurationSeconds = 200, Genre = "Pop", Year = 2024,
    };

    private static readonly DuplicateMode[] PorNombre =
        { DuplicateMode.TitleOnly, DuplicateMode.ArtistTitle, DuplicateMode.ArtistTitleDuration };

    [Theory]
    [InlineData("BTS", "봄날 (Remix)", "불타오르네 (Remix)")]
    [InlineData("Miyagi", "Капитан (Remix)", "Минор (Remix)")]
    [InlineData("YOASOBI", "夜に駆ける (Extended Mix)", "群青 (Extended Mix)")]
    [InlineData("YOASOBI", "カラス (Remix)", "ガラス (Remix)")]   // en japonés, la marca cambia la palabra: «cuervo» y «cristal»
    [InlineData("Кино", "Intro", "Outro")]
    public void Dos_canciones_distintas_no_se_dan_por_la_misma(string artista, string una, string otra)
    {
        var enBiblioteca = Tema("Musica", artista, una, 128);
        var descarga = Tema("Bandeja", artista, otra);
        var biblioteca = new IndiceCanciones(new[] { enBiblioteca });

        Assert.Empty(RevisionBandeja.Revisar(descarga, biblioteca, IndiceCanciones.Vacio, "", _ => false));
        Assert.Null(SustitucionBandeja.Proponer(descarga, biblioteca));
        Assert.All(PorNombre, m => Assert.Empty(DuplicateFinder.Find(new[] { enBiblioteca, descarga }, m)));
    }

    [Fact]
    public void El_mismo_titulo_de_dos_artistas_no_es_la_misma_cancion()
        => Assert.Empty(DuplicateFinder.Find(new[] { Tema("a", "Кино", "Intro"), Tema("b", "Баста", "Intro") }));

    [Theory]
    [InlineData("Кино", "Группа крови", "ГРУППА КРОВИ")]
    [InlineData("아이유", "좋은 날", "좋은 날")]
    [InlineData("米津玄師", "Lemon", "ＬＥＭＯＮ")]   // letras latinas de ancho completo, habituales en japonés
    [InlineData("MØ", "La 5ª Estación", "La 5 Estacion")]   // lo latino, como siempre
    [InlineData("MØ", "Donʼt Stop", "Don't Stop")]
    [InlineData("Πυξ Λαξ", "Ο Χρόνος", "Ο ΧΡΟΝΟΣ")]   // la sigma final solo existe en minúscula
    public void Dos_copias_de_la_misma_cancion_se_reconocen(string artista, string una, string otra)
    {
        var enBiblioteca = Tema("Musica", artista, una);
        var descarga = Tema("Bandeja", artista, otra);

        var aviso = Assert.Single(RevisionBandeja.Revisar(descarga, new IndiceCanciones(new[] { enBiblioteca }), IndiceCanciones.Vacio, "", _ => false));
        Assert.Equal(TipoAviso.YaEnBiblioteca, aviso.Tipo);
        Assert.All(PorNombre, m => Assert.Single(DuplicateFinder.Find(new[] { enBiblioteca, descarga }, m)));
    }

    // Como lo escriben las tiendas coreanas y japonesas.
    [Theory]
    [InlineData("BTS (방탄소년단)", "BTS")]
    [InlineData("YOASOBI（ヨアソビ）", "YOASOBI")]
    [InlineData("Кино (Виктор Цой)", "Кино")]
    public void El_artista_en_dos_alfabetos_es_el_mismo(string uno, string otro)
    {
        var (enBiblioteca, descarga) = (Tema("Musica", uno, "Dynamite"), Tema("Bandeja", otro, "Dynamite"));
        var aviso = Assert.Single(RevisionBandeja.Revisar(descarga, new IndiceCanciones(new[] { enBiblioteca }), IndiceCanciones.Vacio, "", _ => false));
        Assert.Equal(TipoAviso.YaEnBiblioteca, aviso.Tipo);
        Assert.All(PorNombre, m => Assert.Single(DuplicateFinder.Find(new[] { enBiblioteca, descarga }, m)));

        var remix = Tema("Musica", uno, "Dynamite (Remix)");
        aviso = Assert.Single(RevisionBandeja.Revisar(descarga, new IndiceCanciones(new[] { remix }), IndiceCanciones.Vacio, "", _ => false));
        Assert.Equal(TipoAviso.OtraVersion, aviso.Tipo);
    }

    // «Otra versión» y «Ver sus versiones» parten del mismo título.
    [Fact]
    public void Otra_version_en_otro_alfabeto_se_reconoce_y_otra_cancion_no()
    {
        var original = Tema("Musica", "Мияги", "Капитан 2 часть");
        var otra = Tema("Musica2", "Мияги", "Минор 2 часть");
        var remix = Tema("Bandeja", "Мияги", "Капитан 2 часть (Remix)");

        var aviso = Assert.Single(RevisionBandeja.Revisar(remix, new IndiceCanciones(new[] { original, otra }), IndiceCanciones.Vacio, "", _ => false));
        Assert.Equal(TipoAviso.OtraVersion, aviso.Tipo);
        Assert.DoesNotContain("más", aviso.Texto);   // solo la original, no «y 1 más»

        var piezas = new IndiceVersiones(new[] { original, otra, remix }).De(remix);
        Assert.Equal(new[] { original.FilePath, remix.FilePath }.Order(), piezas.Select(p => p.Track.FilePath).Order());
    }
}
