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
    [InlineData("subir poco a poco de 100 a 120 bpm", "bpm=100-120")]
    [InlineData("poco a poco house suave", "genero=House; energia=baja")]
    [InlineData("house 2.0 a 125 bpm", "genero=House; bpm=123-127")]
    [InlineData("de los 90 a 120 bpm", "bpm=118-122; anio=1990-1999")]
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
    [InlineData("no busco techno, busco house", "genero=House")]
    [InlineData("no pinches techno", "")]
    [InlineData("no pongan reggaeton", "")]
    [InlineData("que no contenga reggaeton", "")]
    [InlineData("no debe haber reggaeton", "")]
    [InlineData("no me interesa el techno", "")]
    [InlineData("no soporto el techno", "")]
    [InlineData("que no huela a techno", "")]
    [InlineData("sin el típico reggaeton", "")]
    [InlineData("techno no quiero", "")]
    [InlineData("reggaeton jamás", "")]
    [InlineData("fuera reggaeton", "")]
    [InlineData("reggaeton fuera, house", "genero=House")]
    [InlineData("prohibido el reggaeton", "")]
    [InlineData("todo menos lo duro", "")]
    [InlineData("house sin lo más suave", "genero=House")]
    [InlineData("house sin bajos potentes", "genero=House")]
    [InlineData("sin house/techno", "")]
    [InlineData("house sin techno-trap", "genero=House")]
    [InlineData("no quiero canciones tristes de reggaeton", "")]
    [InlineData("no quiero canciones tristes de los 90", "")]
    [InlineData("no soporto los 90", "")]
    [InlineData("que no sean tan antiguas como los 80", "")]
    [InlineData("quítame el reggaeton", "")]
    [InlineData("ponme house y quítame el techno", "genero=House")]
    [InlineData("quítame los de Bad Bunny", "")]
    [InlineData("omite el techno", "")]
    [InlineData("el reggaeton quítalo y pon house", "genero=House")]
    [InlineData("reggaeton no pega en bodas y house sí", "genero=House")]
    [InlineData("nadie quiere reggaeton", "")]
    [InlineData("de reggaeton nada, house", "genero=House")]
    [InlineData("no hace falta reggaeton", "")]
    [InlineData("house un poco menos duro", "genero=House")]
    [InlineData("un poco menos de reggaeton", "")]
    // «Sin baladas de Bad Bunny» no pide a Bad Bunny.
    [InlineData("latino sin baladas de Romeo Santos", "genero=Latino")]
    [InlineData("nada de baladas de Bad Bunny", "")]
    [InlineData("no baladas de Bad Bunny", "")]
    [InlineData("house sin mezclas de techno", "genero=House")]
    [InlineData("latino sin baladas en inglés", "genero=Latino")]
    [InlineData("sin baladas de los 90", "")]
    [InlineData("house, nada de baladas de los 90", "genero=House")]
    [InlineData("house sin clásicos de los 90", "genero=House")]
    // Lo que acompaña a lo negado se va con ello, salvo que hable de lo que se ha pedido delante.
    [InlineData("no quiero techno a más de 140 bpm", "")]
    [InlineData("sin techno de más de 140 bpm", "")]
    [InlineData("no quiero reggaeton anterior a 2010", "")]
    [InlineData("no quiero latino de los 90", "")]
    [InlineData("latino sin reggaeton de los 90", "genero=Latino; anio=1990-1999")]
    [InlineData("latino sin reggaeton de más de 100 bpm", "genero=Latino; bpm=100-0")]
    [InlineData("house que no sea techno a 122 bpm", "genero=House; bpm=120-124")]
    // El punto y los demás signos cierran una parte de la frase, como la coma.
    [InlineData("Reggaeton no. House sí.", "genero=House")]
    [InlineData("reggaeton no / house sí", "genero=House")]
    [InlineData("reggaeton no - house sí", "genero=House")]
    [InlineData("reggaeton no: house sí", "genero=House")]
    [InlineData("reggaeton no house sí", "genero=House")]
    [InlineData("reggaeton no pero house sí", "genero=House")]
    [InlineData("reggaeton no y house sí", "genero=House")]
    [InlineData("En inglés no. En español sí", "idioma=ES")]
    [InlineData("Con voz no. Instrumental", "voz=instrumental")]
    [InlineData("Explícito no. Limpio", "letra=limpia")]
    [InlineData("Para abrir no. Para cerrar", "momento=cierre")]
    [InlineData("House (sin techno) para abrir", "genero=House; momento=apertura")]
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
    [InlineData("temas de Sin Bandera suaves", "artista=Sin Bandera; energia=baja")]
    [InlineData("nada que no sea house", "genero=House")]
    [InlineData("no hay nada mejor que el techno", "genero=Techno")]
    [InlineData("no necesariamente house", "genero=House")]
    [InlineData("sin olvidar el reggaeton", "genero=Reggaeton")]
    [InlineData("temas no muy conocidos de Quevedo", "artista=Quevedo")]
    [InlineData("house no comercial para abrir", "genero=House; momento=apertura")]
    [InlineData("house no comercial de más de 120 bpm", "genero=House; bpm=120-0")]
    [InlineData("house sin cortes a más de 120 bpm", "genero=House; bpm=120-0")]
    [InlineData("house sin palabrotas de más de 120 bpm", "genero=House; bpm=120-0; letra=limpia")]
    [InlineData("no dejes fuera el reggaeton", "genero=Reggaeton")]
    [InlineData("no quiero dejar fuera el reggaeton", "genero=Reggaeton")]
    [InlineData("sin quitar el reggaeton", "genero=Reggaeton")]
    [InlineData("no me quites el reggaeton", "genero=Reggaeton")]
    [InlineData("nada menos que house", "genero=House")]
    [InlineData("ni más ni menos que house", "genero=House")]
    [InlineData("temas poco conocidos de Quevedo", "artista=Quevedo")]
    [InlineData("los temas menos famosos de Bad Bunny", "artista=Bad Bunny")]
    [InlineData("canciones que no aburran de Bad Bunny", "artista=Bad Bunny")]
    [InlineData("temas sin publicar de Bad Bunny", "artista=Bad Bunny")]
    [InlineData("temas sin año de house", "genero=House")]
    [InlineData("una hora sin descanso de techno", "genero=Techno")]
    [InlineData("menos de una hora de house", "genero=House")]
    [InlineData("sin salir de los 90", "anio=1990-1999")]
    [InlineData("no salgas del house", "genero=House")]
    // «Sin remixes» no habla de lo que viene detrás, salvo que sea suyo.
    [InlineData("house sin remixes desde 2010", "genero=House")]
    [InlineData("house sin remixes, desde 2010", "genero=House; anio=2010-0")]
    [InlineData("house sin remixes a menos de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("house sin edits a más de 120 bpm", "genero=House; bpm=120-0")]
    [InlineData("house sin mashups máximo 125 bpm", "genero=House")]
    [InlineData("house sin remixes a 122 bpm", "genero=House; bpm=120-124")]
    [InlineData("house sin remixes de los 90", "genero=House; anio=1990-1999")]
    [InlineData("house sin remixes para cerrar", "genero=House; momento=cierre")]
    [InlineData("house sin remixes vocal", "genero=House")]
    [InlineData("house sin remixes de techno", "genero=House")]
    [InlineData("house de más de 120 bpm no remixes", "genero=House; bpm=120-0")]
    // Con qué empieza o acaba la sesión no dice nada de toda la colección.
    [InlineData("house, no empezar a más de 110 bpm", "genero=House")]
    [InlineData("quiero house y no empezar a más de 110 bpm", "genero=House")]
    [InlineData("house, no empezar a 110 bpm", "genero=House")]
    [InlineData("no acabar por debajo de 120 bpm", "")]
    [InlineData("no empieces por encima de 110 bpm", "")]
    [InlineData("no abrir con temas de más de 110 bpm", "")]
    [InlineData("no quiero empezar suave", "")]
    [InlineData("house, no empezar con techno", "genero=House")]
    [InlineData("que no empiece con techno", "")]
    [InlineData("no abrir con los 90", "")]
    [InlineData("no quiero cerrar con temas de Bad Bunny", "")]
    [InlineData("house, no cerrar con voz", "genero=House")]
    [InlineData("house que no empiece con voz a 122 bpm", "genero=House; bpm=120-124")]
    [InlineData("quiero abrir con house, no con techno", "genero=House; momento=apertura")]
    [InlineData("quiero abrir con house y cerrar con techno", "genero=House, Techno; momento=apertura; momento=cierre")]
    [InlineData("house que no sea para abrir a 122 bpm", "genero=House; bpm=120-124")]
    // El límite de lo que se niega se va con ello: «nada en inglés anterior a 2010» no pide «hasta 2009».
    [InlineData("nada en inglés anterior a 2010", "")]
    [InlineData("house y nada en inglés anterior a 2010", "genero=House")]
    [InlineData("nada duro por encima de 130 bpm", "")]
    [InlineData("en la boda nada duro por encima de 130 bpm", "")]
    [InlineData("nada con voz por encima de 130 bpm", "voz=instrumental")]
    [InlineData("todo menos lo duro por encima de 130 bpm", "")]
    [InlineData("sin nada en inglés anterior a 2010", "")]
    [InlineData("no quiero baladas en inglés anteriores a 2010", "")]
    [InlineData("no me gusta lo duro a más de 130 bpm", "")]
    [InlineData("no quiero escuchar nada duro posterior a 2010", "")]
    [InlineData("quita el techno que pase de 140 bpm", "")]
    [InlineData("house, nada de techno que supere los 140 bpm", "genero=House")]
    [InlineData("house y nada de techno a más de 140 bpm", "genero=House")]
    [InlineData("house pero no me gusta el techno a más de 140 bpm", "genero=House")]
    [InlineData("latino pero no reggaeton anterior a 2010", "genero=Latino")]
    [InlineData("no quiero reggaeton que sea explícito", "")]
    [InlineData("latino sin colaboraciones con Bad Bunny", "genero=Latino")]
    [InlineData("house no muy duro a menos de 122 bpm", "genero=House; bpm=0-122")]
    [InlineData("house no explícito desde 2010", "genero=House; anio=2010-0; letra=limpia")]
    [InlineData("no explícito desde 2010", "anio=2010-0; letra=limpia")]
    [InlineData("latino que no sea en inglés desde 2010", "genero=Latino; anio=2010-0")]
    [InlineData("latino que no sea reggaeton desde 2010", "genero=Latino; anio=2010-0")]
    [InlineData("house sin voz por encima de 125 bpm", "genero=House; bpm=125-0; voz=instrumental")]
    [InlineData("reggaeton sin palabrotas que no pase de 100 bpm", "genero=Reggaeton; bpm=0-100; letra=limpia")]
    // Dos negaciones seguidas no son una.
    [InlineData("quita las que no pasen de 120 bpm", "")]
    [InlineData("no me pongas temas que no pasen de 120 bpm", "")]
    [InlineData("house, menos los que no pasen de 120 bpm", "genero=House")]
    [InlineData("quita lo que no sea posterior a 2010", "")]
    [InlineData("quita el techno que no pase de 140 bpm", "")]
    [InlineData("descarta las que no tengan voz", "")]
    [InlineData("quita las que no sean instrumentales", "")]
    [InlineData("quita las que no lleguen a 120 bpm", "bpm=120-0")]
    [InlineData("nada que no pase de 120 bpm", "bpm=120-0")]
    [InlineData("no me pongas techno que no soporto a Bad Bunny", "")]
    [InlineData("no quiero que suba de 128 bpm ni que baje de 120", "bpm=120-128")]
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
    [InlineData("todo menos lo explícito", "letra=limpia")]
    [InlineData("reggaeton que no contenga letra explícita", "genero=Reggaeton; letra=limpia")]
    [InlineData("reggaeton sin versiones explícitas", "genero=Reggaeton; letra=limpia")]
    [InlineData("reggaeton sin letra vulgar", "genero=Reggaeton")]
    [InlineData("reggaeton sin letra de odio", "genero=Reggaeton")]
    [InlineData("house sin voces femeninas", "genero=House")]
    [InlineData("house sin vocales masculinas", "genero=House")]
    [InlineData("house sin voz a 122 bpm", "genero=House; bpm=120-124; voz=instrumental")]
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
    [InlineData("menos de 100 bpm o más de 130 bpm", "")]
    // La unidad una sola vez.
    [InlineData("más de 120 bpm y menos de 130", "bpm=120-130")]
    [InlineData("más de 120 bpm pero menos de 130", "bpm=120-130")]
    [InlineData("mínimo 120, máximo 128 bpm", "bpm=120-128")]
    [InlineData("mínimo 120 bpm y máximo 128", "bpm=120-128")]
    [InlineData("mínimo 120 máximo 128 bpm", "bpm=120-128")]
    [InlineData("house de 126 bpm máximo, 120 mínimo", "genero=House; bpm=120-126")]
    [InlineData("desde 120 bpm hasta 128", "bpm=120-128")]
    [InlineData("house de 120 bpm hasta 128", "genero=House; bpm=120-128")]
    [InlineData("por encima de 120 bpm y por debajo de 128", "bpm=120-128")]
    [InlineData("que no baje de 120 bpm ni suba de 128", "bpm=120-128")]
    [InlineData("ni menos de 120 ni más de 128 bpm", "bpm=120-128")]
    [InlineData("no baje de 120 y hasta 128 bpm", "bpm=120-128")]
    [InlineData("no más de 128 y menos de 120 bpm", "bpm=120-128")]
    [InlineData("más de 120 bpm y menos de 60 minutos", "bpm=120-0")]
    [InlineData("100 o más temas a 120 bpm", "bpm=118-122")]
    [InlineData("house a 125 bpm sin pasar de 128 bpm", "genero=House; bpm=123-127")]
    [InlineData("house con bpm entre 120 y 126", "genero=House; bpm=120-126")]
    // Una negación da la vuelta al límite, y si no se sabe a qué va, no se pone.
    [InlineData("que no se pase de 128 bpm", "bpm=0-128")]
    [InlineData("no debe pasar de 128 bpm", "bpm=0-128")]
    [InlineData("no puede superar los 128 bpm", "bpm=0-128")]
    [InlineData("en ningún momento supere los 128 bpm", "bpm=0-128")]
    [InlineData("en ningún caso baje de 120 bpm", "bpm=120-0")]
    [InlineData("que no tengan un tempo superior a 128 bpm", "bpm=0-128")]
    [InlineData("que no vaya muy por encima de 128 bpm", "bpm=0-128")]
    [InlineData("no mucho más de 128 bpm", "bpm=0-128")]
    [InlineData("quita lo que pase de 128 bpm", "bpm=0-128")]
    [InlineData("que no suba a más de 128 bpm", "bpm=0-128")]
    [InlineData("sin subir por encima de 128 bpm", "bpm=0-128")]
    [InlineData("que no baje a menos de 130 bpm", "bpm=130-0")]
    [InlineData("que no pase nunca de 128 bpm", "bpm=0-128")]
    [InlineData("que no llegue hasta 130 bpm", "bpm=0-130")]
    [InlineData("ninguna canción de más de 128 bpm", "bpm=0-128")]
    [InlineData("house que no se pinche mucho de más de 120 bpm", "genero=House")]
    [InlineData("que no vaya de 130 bpm para arriba", "bpm=0-130")]
    [InlineData("nada de 130 bpm para arriba", "bpm=0-130")]
    [InlineData("nada de 130 bpm o más", "bpm=0-130")]
    [InlineData("más de 130 bpm no", "bpm=0-130")]
    [InlineData("más de 130 bpm no me sirve", "bpm=0-130")]
    [InlineData("lo que pase de 130 bpm no me vale", "bpm=0-130")]
    [InlineData("por encima de 130 bpm no quiero nada", "bpm=0-130")]
    [InlineData("más de 130 bpm no bailan ni locos", "")]
    [InlineData("a 130 bpm no me sirve", "")]
    [InlineData("más de 120 bpm no muy largos", "bpm=120-0")]
    [InlineData("quítame los de más de 130 bpm", "bpm=0-130")]
    [InlineData("que no baje el ritmo a menos de 120 bpm", "bpm=120-0")]
    [InlineData("house que no baje el ritmo a más de 120 bpm", "genero=House")]
    [InlineData("no quiero temas lentos de menos de 100 bpm", "")]
    [InlineData("sin baladas de menos de 90 bpm", "")]
    [InlineData("sin voz, más de 120 bpm", "bpm=120-0; voz=instrumental")]
    [InlineData("sin duda más de 140 bpm", "bpm=140-0")]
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
    [InlineData("música de los 90 y 2000", "anio=1990-2009")]
    [InlineData("los 80, los 90 y los 2000", "anio=1980-2009")]
    [InlineData("de los 90 al 2000", "anio=1990-2000")]
    [InlineData("de los 90 hasta 1997", "anio=1990-1997")]
    [InlineData("nada de los 80, los 90 sí", "anio=1990-1999")]
    [InlineData("los 50 clásicos del house", "genero=House")]
    [InlineData("reggaeton de los 2000, nada posterior a 2006", "genero=Reggaeton; anio=2000-2006")]
    [InlineData("temas de los 90 más nuevos que 1995", "anio=1996-1999")]
    [InlineData("de los 90 pero no antes de 1995", "anio=1995-1999")]
    [InlineData("que no sea de 2010 en adelante", "anio=0-2009")]
    [InlineData("nada de los 2000 en adelante", "anio=0-1999")]
    [InlineData("sin temas viejos anteriores a 2000", "")]
    [InlineData("quítame lo anterior a 2010", "anio=2010-0")]
    [InlineData("house que no baje el ritmo desde 2010", "genero=House")]
    // Cuándo se pinchó no es de qué año es la canción.
    [InlineData("temas que no he pinchado desde 2020", "")]
    [InlineData("house sin pinchar desde 2010", "genero=House")]
    [InlineData("que no haya sonado desde 2010", "")]
    [InlineData("temas que no suenan en la radio desde 2010", "")]
    [InlineData("temas añadidos desde 2020", "")]
    [InlineData("no pongas nada desde 2010", "anio=0-2009")]
    [InlineData("temas para pinchar desde 2010", "anio=2010-0")]
    [InlineData("música que sonaba antes de 2010", "anio=0-2009")]
    [InlineData("no he pinchado house desde 2020", "genero=House")]
    // «Al menos», «más o menos», «exclusivamente» y «no quiero más que» no niegan lo que sigue.
    [InlineData("house, al menos que no pase de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("reggaeton, por lo menos que no sea explícito", "genero=Reggaeton; letra=limpia")]
    [InlineData("house más o menos que no pase de 128 bpm", "genero=House; bpm=0-128")]
    [InlineData("exclusivamente house que no pase de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("no quiero más que house que no pase de 125 bpm", "genero=House; bpm=0-125")]
    [InlineData("no empezar la noche a más de 110 bpm", "")]
    [InlineData("no quiero cerrar la noche con reggaeton", "")]
    [InlineData("sesión sin cortes con house y techno", "genero=House, Techno")]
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
    [InlineData("genero", "techno", "techno", "no pinches techno")]
    [InlineData("artista", "Bad Bunny", "Bad Bunny", "sin baladas de Bad Bunny")]
    [InlineData("bpm_min", "140", "más de 140 bpm", "no quiero techno a más de 140 bpm")]
    [InlineData("anio_max", "2009", "anterior a 2010", "nada en inglés anterior a 2010")]
    public void La_ia_no_puede_proponer_lo_que_la_frase_excluye(string campo, string valor, string cita, string frase)
    {
        var f = Assert.Single(BusquedaIa.DesdeIa(Ia(campo, valor, cita), frase, Voc()));

        Assert.False(f.Valido);
        Assert.Equal("Tu frase lo excluye.", f.Descartado);
    }

    [Theory]
    [InlineData("energia", "baja", "nada duro", "algo nada duro")]       // bien leído: solo se descarta «alta»
    [InlineData("bpm_min", "120", "128bpm", "house a 128bpm sin techno")]
    [InlineData("bpm_max", "90", "menos de 90", "bachata de menos de 90")]          // no es la década de los 90
    [InlineData("bpm_max", "95", "no más de 95", "reggaeton de no más de 95")]
    [InlineData("bpm_max", "120", "de 100 a 120", "subir poco a poco de 100 a 120")]
    [InlineData("anio_min", "2010", "desde 2010", "house sin remixes desde 2010")]   // la regla no la pone, pero la frase no la excluye
    [InlineData("bpm_min", "120", "que no pasen de 120 bpm", "quita las que no pasen de 120 bpm")]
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
