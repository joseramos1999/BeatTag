using System.Text.Json.Nodes;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Dj;

namespace Etiquetador.Tests;

/// <summary>
/// «Buscar con una frase»: lo que la frase niega y los rangos con un solo límite. Las reglas buscaban
/// palabras sueltas, y «latino sin reggaeton» creaba una colección con Reggaeton, «reggaeton no
/// explícito» una de letra explícita, «más de 135 bpm» una de 133 a 137 y «los 50 mejores temas», una
/// de 1950 a 1959. Salen marcadas y como «Leído en tu frase».
///
/// Cada caso compara TODAS las condiciones que salen, para que una regla nueva no estropee otra.
/// </summary>
public class BusquedaFraseTests
{
    private static VocabularioBiblioteca Voc()
        => new(new[]
        {
            ("Reggaeton", "Bad Bunny"), ("House", "Fisher"), ("Techno", "Amelie Lens"), ("Trap", "Quevedo"),
            ("Bachata", "Romeo Santos"), ("Latino", "Sin Bandera"),
        }.SelectMany(x => Enumerable.Range(0, 3).Select(i => new Track
        {
            Artist = x.Item2, Title = $"Tema {i}", Genre = x.Item1, FilePath = Path.Combine("Musica", $"{x.Item2} - Tema {i}.mp3"),
        })));

    /// <summary>«campo=valor; campo=valor», con los géneros por orden alfabético.</summary>
    private static string Condiciones(string frase)
        => string.Join("; ", BusquedaIa.DesdeFrase(frase, Voc())
            .Select(f => $"{f.Campo}={(f.Campo == "genero" ? string.Join(", ", f.Valor.Split(", ").Order(StringComparer.Ordinal)) : f.Valor)}"));

    [Theory]
    // Lo de siempre: esto no puede cambiar.
    [InlineData("house vocal entre 120 y 124 bpm para el pico de la noche", "genero=House; bpm=120-124; momento=pico; voz=vocal")]
    [InlineData("temas en inglés de los 80 para cerrar", "anio=1980-1989; momento=cierre; idioma=EN")]
    [InlineData("reggaeton suave para abrir una boda, sin palabrotas", "genero=Reggaeton; momento=apertura; letra=limpia; energia=baja")]
    [InlineData("house 120–124 bpm", "genero=House; bpm=120-124")]
    [InlineData("house a 128bpm", "genero=House; bpm=126-130")]
    [InlineData("más o menos 120 bpm", "bpm=118-122")]
    [InlineData("sobre 100 bpm", "bpm=98-102")]
    [InlineData("poco más de 120 bpm", "bpm=118-122")]
    [InlineData("temas de 2010-2015", "anio=2010-2015")]
    [InlineData("temas de los 90 latinos", "anio=1990-1999")]
    [InlineData("temas de los 90 más conocidos", "anio=1990-1999")]
    [InlineData("los mejores de los 80", "anio=1980-1989")]
    [InlineData("1980s house", "genero=House; anio=1980-1989")]
    [InlineData("reggaeton con palabrotas", "genero=Reggaeton; letra=explicita")]
    [InlineData("canciones limpias para niños", "letra=limpia")]
    [InlineData("techno sin voz para el after", "genero=Techno; momento=after; voz=instrumental")]
    [InlineData("algo tranquilo para empezar", "momento=apertura; energia=baja")]
    // Lo negado se deja sin poner.
    [InlineData("latino sin reggaeton", "genero=Latino")]
    [InlineData("todo menos techno", "")]
    [InlineData("canciones sin Bad Bunny", "")]
    [InlineData("bachata que no sea de Romeo Santos ni de Bad Bunny", "genero=Bachata")]
    [InlineData("latino sin reggaeton, trap ni techno", "genero=Latino")]
    [InlineData("sin reggaeton, house para abrir", "genero=House; momento=apertura")]
    [InlineData("no quiero nada de reggaeton, solo house", "genero=House")]
    [InlineData("reggaeton no, techno sí", "genero=Techno")]
    [InlineData("en vez de reggaeton, house", "genero=House")]
    [InlineData("latino sin reggaeton explícito", "genero=Latino")]
    [InlineData("house con poco reggaeton", "genero=House")]
    [InlineData("sin hard techno", "")]
    [InlineData("algo no muy duro", "")]
    [InlineData("house nada suave", "genero=House")]
    [InlineData("que no sea para abrir ni cerrar", "")]
    [InlineData("temas en español, no en inglés", "idioma=ES")]
    [InlineData("no apto para niños", "")]
    [InlineData("nada de los 80 ni de los 90", "")]
    [InlineData("los 80 no, los 90 sí", "anio=1990-1999")]
    [InlineData("que no sea de 2010 hasta 2015", "")]
    [InlineData("que no esté entre 120 y 124 bpm", "")]
    [InlineData("house sin techno a 122 bpm", "genero=House; bpm=120-124")]
    // Lleva una negación, pero pide.
    [InlineData("no solo reggaeton, también house", "genero=House, Reggaeton")]
    [InlineData("nada más que house", "genero=House")]
    [InlineData("no quiero otra cosa que no sea house", "genero=House")]
    [InlineData("que no falte el reggaeton", "genero=Reggaeton")]
    [InlineData("al menos algo de house", "genero=House")]
    [InlineData("latino con un poco de reggaeton", "genero=Latino, Reggaeton")]
    [InlineData("house sin cortes de los 90", "genero=House; anio=1990-1999")]
    [InlineData("house sin voz y techno", "genero=House, Techno; voz=instrumental")]
    [InlineData("algo de Sin Bandera para cerrar", "artista=Sin Bandera; momento=cierre")]
    // Letra y voz: lo contrario también es una condición.
    [InlineData("reggaeton no explícito", "genero=Reggaeton; letra=limpia")]
    [InlineData("reggaeton que no lleve palabrotas", "genero=Reggaeton; letra=limpia")]
    [InlineData("reggaeton sin letras explícitas", "genero=Reggaeton; letra=limpia")]
    [InlineData("reggaeton sin lenguaje explícito", "genero=Reggaeton; letra=limpia")]
    [InlineData("house sin vocales", "genero=House; voz=instrumental")]
    [InlineData("house sin letra para cerrar", "genero=House; momento=cierre; voz=instrumental")]
    [InlineData("house que no sea instrumental", "genero=House; voz=vocal")]
    [InlineData("sin voz ni palabrotas", "letra=limpia; voz=instrumental")]
    [InlineData("house sin voz en inglés", "genero=House")]
    // BPM con un solo límite, o con los dos por separado.
    [InlineData("techno de más de 135 bpm", "genero=Techno; bpm=135-0")]
    [InlineData("house por encima de 130 bpm", "genero=House; bpm=130-0")]
    [InlineData("techno de al menos 130 bpm", "genero=Techno; bpm=130-0")]
    [InlineData("techno desde 130 bpm", "genero=Techno; bpm=130-0")]
    [InlineData("house de 120 bpm o más", "genero=House; bpm=120-0")]
    [InlineData("house 120+ bpm", "genero=House; bpm=120-0")]
    [InlineData("house que no baje de 120 bpm", "genero=House; bpm=120-0")]
    [InlineData("bachata hasta 100 bpm", "genero=Bachata; bpm=0-100")]
    [InlineData("house de menos de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("house por debajo de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("house a no más de 126 bpm", "genero=House; bpm=0-126")]
    [InlineData("house sin pasar de 126 bpm", "genero=House; bpm=0-126")]
    [InlineData("nada más rápido que 126 bpm", "bpm=0-126")]
    [InlineData("house, máximo 126 bpm", "genero=House; bpm=0-126")]
    [InlineData("todo menos bachata y menos de 100 bpm", "bpm=0-100")]
    [InlineData("house de más de 120 y menos de 126 bpm", "genero=House; bpm=120-126")]
    [InlineData("house desde 120 bpm hasta 126 bpm", "genero=House; bpm=120-126")]
    [InlineData("menos de 100 o más de 130 bpm", "")]
    // Años.
    [InlineData("los 50 mejores temas de house", "genero=House")]
    [InlineData("los 20 últimos temas de reggaeton", "genero=Reggaeton")]
    [InlineData("los 50 más pinchados", "")]
    [InlineData("los 30 temas de los 80", "anio=1980-1989")]
    [InlineData("reggaeton a los 90 bpm", "genero=Reggaeton; bpm=88-92")]
    [InlineData("salsa de los 80 y los 90", "anio=1980-1999")]
    [InlineData("de los 70, 80 y 90", "anio=1970-1999")]
    [InlineData("de los 80 hasta los 90", "anio=1980-1999")]
    [InlineData("de los 90 a 2005", "anio=1990-2005")]
    [InlineData("house antes de los 90", "genero=House; anio=0-1989")]
    [InlineData("house desde los 90", "genero=House; anio=1990-0")]
    [InlineData("house hasta los 90", "genero=House; anio=0-1999")]
    [InlineData("house a partir de 2010", "genero=House; anio=2010-0")]
    [InlineData("house después de 2010", "genero=House; anio=2011-0")]
    [InlineData("house anterior a 2010", "genero=House; anio=0-2009")]
    [InlineData("house de 2010 en adelante", "genero=House; anio=2010-0")]
    [InlineData("que no sea anterior a los 2000", "anio=2000-0")]
    [InlineData("a partir de 2010 y hasta 2015", "anio=2010-2015")]
    public void La_frase_da_estas_condiciones_y_ninguna_mas(string frase, string esperado)
        => Assert.Equal(esperado, Condiciones(frase));

    private static JsonNode Ia(string campo, JsonNode valor, string cita) => new JsonObject
    {
        ["filtros"] = new JsonArray { new JsonObject { ["campo"] = campo, ["valor"] = valor, ["cita"] = cita } },
    };

    // La palabra está en la frase, así que la cita se daba por buena: lo que la regla ya no pone lo
    // volvía a proponer la IA.
    [Theory]
    [InlineData("genero", "techno", "techno", "todo menos techno")]
    [InlineData("artista", "Bad Bunny", "Bad Bunny", "canciones sin Bad Bunny")]
    [InlineData("anio_min", "1980", "de los 80", "que no sea de los 80")]
    [InlineData("energia", "alta", "duro", "algo no muy duro")]
    public void La_ia_no_puede_proponer_lo_que_la_frase_excluye(string campo, string valor, string cita, string frase)
    {
        var f = Assert.Single(BusquedaIa.DesdeIa(Ia(campo, valor, cita), frase, Voc()));

        Assert.False(f.Valido);
        Assert.Equal("Tu frase lo excluye.", f.Descartado);
    }

    [Theory]
    [InlineData("energia", "baja", "nada duro", "algo nada duro")]       // bien leído: solo se descarta «alta»
    [InlineData("bpm_min", "120", "128bpm", "house a 128bpm sin techno")]
    public void La_ia_si_puede_proponer_lo_que_la_frase_pide(string campo, string valor, string cita, string frase)
        => Assert.True(Assert.Single(BusquedaIa.DesdeIa(Ia(campo, valor, cita), frase, Voc())).Valido);

    [Fact]
    public void La_coleccion_con_un_solo_limite_deja_el_otro_abierto()
    {
        var c = BusquedaIa.AColeccion(BusquedaIa.DesdeFrase("techno de más de 135 bpm", Voc()), "Rápido");
        static Track T(uint bpm) => new() { Genre = "Techno", Bpm = bpm, FilePath = "a.mp3" };

        Assert.True(FiltroColeccion.Cumple(c, T(135), null));
        Assert.True(FiltroColeccion.Cumple(c, T(150), null));
        Assert.False(FiltroColeccion.Cumple(c, T(134), null));
        Assert.False(FiltroColeccion.Cumple(c, T(0), null));   // sin BPM no se puede afirmar
    }

    [Theory]
    [InlineData("bpm", "135-0", "135 o más")]
    [InlineData("bpm", "0-100", "hasta 100")]
    [InlineData("bpm", "120-124", "120-124")]
    [InlineData("anio", "2010-0", "desde 2010")]
    [InlineData("anio", "0-1989", "hasta 1989")]
    [InlineData("genero", "House", "House")]
    public void El_limite_abierto_no_se_ensena_como_un_cero(string campo, string valor, string esperado)
        => Assert.Equal(esperado, new FiltroFila(new FiltroPropuesto(campo, valor, "", OrigenFiltro.Frase), false, () => { }).Valor);

    // Las reglas se prueban una a una sobre la frase; una mal escrita puede tardar horas en una frase
    // larga con muchas repeticiones. Si esta prueba no acaba, es eso.
    [Fact]
    public void Una_frase_larga_y_repetitiva_se_lee()
        => Assert.Equal("anio=1980-1999", Condiciones(string.Concat(Enumerable.Repeat("los 80 y 90 ", 200))));
}
