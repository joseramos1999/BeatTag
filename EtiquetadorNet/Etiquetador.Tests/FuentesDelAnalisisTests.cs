using System.Net;
using System.Text.Json.Nodes;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>Qué fuentes se consultan al analizar una canción, y qué pasa si una no se pudo consultar.</summary>
public class FuentesDelAnalisisTests : IDisposable
{
    private const string Token = """{"access_token":"tok","token_type":"Bearer","expires_in":3600}""";

    private readonly MontajeApi _m = new();

    public void Dispose() => _m.Dispose();

    private FileProcessor Procesador() => new(new DeezerProvider(_m.Api), new ItunesProvider(_m.Api), new SpotifyProvider(_m.Api),
        new MusicBrainzProvider(_m.Api), new DiscogsProvider(_m.Api), new AcoustIdProvider(_m.Api), new OllamaClient(_m.Api, http: _m.Http),
        new Fingerprint(_m.Paths), _m.Http, new ArtistExceptions(null, new ArtistAliases()));

    private string Cancion(string nombre)
    {
        Directory.CreateDirectory(_m.Dir);
        var f = Path.Combine(_m.Dir, nombre);
        Mp3Fixture.WriteMinMp3(f);
        return f;
    }

    // Un enlace de Apple Music pegado en «Reanalizar…» no encontraba nada: de serie solo está marcado
    // Deezer, y elegir una fuente apagaba las demás sin encender la suya.
    [Theory]
    [InlineData("Deezer")]
    [InlineData("iTunes")]
    [InlineData("Spotify")]
    public async Task La_coincidencia_elegida_se_busca_en_su_fuente_aunque_este_desmarcada(string fuente)
    {
        _m.Red.Responde("api.deezer.com/search", CatalogoFalso.DeezerBusqueda(1, "Quevedo", "Columbia", 180).ToJsonString())
              .Responde("itunes.apple.com/search", """{"results":[{"artistName":"Quevedo","trackName":"Columbia","trackTimeMillis":180000}]}""")
              .Responde("accounts.spotify.com/api/token", Token)
              .Responde("api.spotify.com/v1/search", """{"tracks":{"items":[{"name":"Columbia","artists":[{"name":"Quevedo"}],"duration_ms":180000}]}}""");

        var r = await Procesador().ProcessAsync(Cancion("pista 7 final.mp3"), isAcapella: false, new ProcessOptions
        {
            Deezer = false, Itunes = false, Spotify = false, SpotifyId = "id", SpotifySecret = "secreto",
            SearchArtist = "Quevedo", SearchTitle = "Columbia", SearchSource = fuente,
        });

        Assert.True(r.Found);
        Assert.Equal(("Quevedo", "Columbia"), (r.Artist, r.Title));
        Assert.StartsWith(fuente == "Deezer" ? "https://api.deezer.com" : fuente == "iTunes" ? "https://itunes" : "https://accounts.spotify", _m.Red.Pedidas[0]);
        Assert.Equal(fuente == "Spotify" ? "ok" : "off", r.SpDiag);
    }

    // Quien dice que es un remix es la huella de audio o la etiqueta, no el nombre del archivo: se proponía la original,
    // con más puntos por llamarse igual, y al aplicar se perdía de qué versión era.
    [Theory]
    [InlineData("Deezer", true, true)]
    [InlineData("Deezer", false, true)]
    [InlineData("iTunes", true, true)]
    [InlineData("iTunes", false, true)]
    [InlineData("Spotify", false, true)]
    [InlineData("Deezer", true, false)]   // el catálogo solo tiene la original: vale lo que dice la huella
    [InlineData("iTunes", true, false)]
    public async Task El_remix_que_dicen_la_huella_o_la_etiqueta_no_se_cambia_por_la_original(string fuente, bool porHuella, bool estaElRemix)
    {
        var r = await AnalizarOneKissAsync(fuente, porHuella, estaElRemix ? [("One Kiss", 46), ("One Kiss (R3HAB Remix)", 2)] : [("One Kiss", 46)]);

        Assert.Equal("Calvin Harris - One Kiss (R3HAB Remix).mp3", r.New, ignoreCase: true);
        Assert.Equal(!estaElRemix, r.Why.StartsWith("revisar", StringComparison.Ordinal));
    }

    /// <summary>«Track 07.mp3», de 2 segundos, que la etiqueta o la huella llaman «One Kiss (R3HAB Remix)».</summary>
    private async Task<ProcessResult> AnalizarOneKissAsync(string fuente, bool porHuella, IReadOnlyList<(string Titulo, int Seg)> pistas, string titulo = "One Kiss (R3HAB Remix)")
    {
        string Lista(Func<string, int, string> pista) => string.Join(",", pistas.Select(p => pista(p.Titulo, p.Seg)));
        _m.Red.Responde("api.deezer.com/search", "{\"data\":[" + Lista((t, s) => $$"""{"id":1,"title":"{{t}}","duration":{{s}},"artist":{"name":"Calvin Harris"},"album":{"title":"A","id":7} }""") + "]}")
              .Responde("itunes.apple.com/search", "{\"results\":[" + Lista((t, s) => $$"""{"artistName":"Calvin Harris","trackName":"{{t}}","trackTimeMillis":{{s * 1000}} }""") + "]}")
              .Responde("accounts.spotify.com/api/token", Token)
              .Responde("api.spotify.com/v1/search", "{\"tracks\":{\"items\":[" + Lista((t, s) => $$"""{"name":"{{t}}","artists":[{"name":"Calvin Harris"}],"duration_ms":{{s * 1000}} }""") + "]}}")
              .Responde("api.acoustid.org", "{\"status\":\"ok\",\"results\":[{\"score\":0.95,\"recordings\":[{\"title\":\"" + titulo + "\",\"artists\":[{\"name\":\"Calvin Harris\"}]}]}]}");
        var cancion = Path.Combine(Directory.CreateDirectory(_m.Dir).FullName, "Track 07.mp3");
        Mp3Fixture.WriteMinMp3(cancion, frames: 77);   // unos 2 segundos
        if (!porHuella) Mp3Fixture.SetTags(cancion, titulo, "Calvin Harris", null);
        const string huella = "{\"duration\": 2.0, \"fingerprint\": \"AQAAHUELLA\"}";
        var procesador = new FileProcessor(new DeezerProvider(_m.Api), new ItunesProvider(_m.Api), new SpotifyProvider(_m.Api),
            new MusicBrainzProvider(_m.Api), new DiscogsProvider(_m.Api), new AcoustIdProvider(_m.Api), new OllamaClient(_m.Api, http: _m.Http),
            new Fingerprint(_m.Paths) { FpcalcPath = HuellasDuplicadosTests.ProgramaFalso(_m.Dir, "fpcalc", "echo " + huella, "echo '" + huella + "'") },
            _m.Http, new ArtistExceptions(null, new ArtistAliases()));

        return await procesador.ProcessAsync(cancion, isAcapella: false, new ProcessOptions
        {
            Deezer = fuente == "Deezer", Itunes = fuente == "iTunes", Spotify = fuente == "Spotify", SpotifyId = "id", SpotifySecret = "secreto",
            AcoustId = porHuella, AcoustIdKey = "clave-de-prueba",
        });
    }

    // El remix de otro tampoco es el que dicen la huella o la etiqueta: ganaba el primero de la lista, con confianza
    // alta y marcado. Tampoco lo es la original, aunque dure lo mismo.
    [Theory]
    [InlineData("Deezer", true, true)]
    [InlineData("Deezer", false, true)]
    [InlineData("iTunes", true, true)]
    [InlineData("iTunes", false, true)]
    [InlineData("Spotify", false, true)]
    [InlineData("Deezer", true, false)]   // el catálogo no lo tiene
    [InlineData("Deezer", false, false)]
    [InlineData("iTunes", true, false)]
    [InlineData("iTunes", false, false)]
    [InlineData("Spotify", false, false)]
    public async Task El_remix_que_dicen_la_huella_o_la_etiqueta_no_se_cambia_por_el_de_otro(string fuente, bool porHuella, bool estaElSuyo)
    {
        var pistas = new List<(string Titulo, int Seg)> { ("One Kiss (Jauz Remix)", 2) };
        if (estaElSuyo) pistas.Add(("One Kiss (R3HAB Remix)", 2));
        if (fuente == "Deezer") pistas.Insert(0, ("One Kiss", 2));

        var r = await AnalizarOneKissAsync(fuente, porHuella, pistas);

        var suyo = r.New.Equals("Calvin Harris - One Kiss (R3HAB Remix).mp3", StringComparison.OrdinalIgnoreCase);
        var aRevisar = r.Why.StartsWith("revisar", StringComparison.Ordinal);
        Assert.Equal((estaElSuyo || porHuella, !estaElSuyo), (suyo, aRevisar));
    }

    // En iTunes, «(DJ Pepe Remix)» sumaba con el remix oficial de cualquiera, y la edición del DJ pasaba a llamarse como él.
    // Si DJ Pepe solo firma la intro, el remix sí es el publicado.
    [Theory]
    [InlineData("Dua Lipa - Levitating (DJ Pepe Remix).mp3", "Levitating")]
    [InlineData("Dua Lipa - Levitating (Remix) (DJ Pepe Intro).mp3", "Levitating (The Blessed Madonna Remix)")]
    [InlineData("Dua Lipa - Levitating (Remix) (DJ Pepe Remix).mp3", "Levitating (The Blessed Madonna Remix)")]
    [InlineData("Dua Lipa - Levitating (The Blessed Madonna Remix).mp3", "Levitating (The Blessed Madonna Remix)")]
    public async Task En_iTunes_la_edicion_de_un_dj_no_es_el_remix_de_otro(string archivo, string elegida)
    {
        _m.Red.Responde("itunes.apple.com/search", """
            {"results":[{"artistName":"Dua Lipa","trackName":"Levitating","trackTimeMillis":46000,"collectionName":"La original"},
                        {"artistName":"Dua Lipa","trackName":"Levitating (The Blessed Madonna Remix)","trackTimeMillis":1000,"collectionName":"El remix"}]}
            """);

        var r = await Procesador().ProcessAsync(Cancion(archivo), isAcapella: false, new ProcessOptions { Deezer = false, Itunes = true });

        Assert.Equal(elegida == "Levitating" ? "La original" : "El remix", r.Album);
    }

    // «Live» también es parte de títulos: sin él se buscaba «And Let Die», y con él cualquier directo contaba como el pedido.
    [Theory]
    [InlineData("Taylor Swift", "Long Live", "Long Live (Taylor's Version)", false)]
    [InlineData("Taylor Swift", "Long Live", "Long Live (Taylor's Version)", true)]
    [InlineData("Guns N' Roses", "Live And Let Die", "Live And Let Die (Live)", false)]
    [InlineData("Queen", "Who Wants To Live Forever", "Who Wants To Live Forever (Live in Budapest)", true)]
    public async Task Un_titulo_que_lleva_Live_no_pide_un_directo(string artista, string titulo, string otra, bool porEtiqueta)
    {
        // En la última la de estudio no dura lo que el archivo y el directo sí.
        _m.Red.Responde("api.deezer.com/search", $$"""
            {"data":[{"id":1,"title":"{{otra}}","duration":1,"artist":{"name":"{{artista}}"},"album":{"title":"Otra","id":7} },
                     {"id":2,"title":"{{titulo}}","duration":{{(artista == "Queen" ? 46 : 1)}},"artist":{"name":"{{artista}}"},"album":{"title":"La suya","id":8} }]}
            """);
        var cancion = Cancion(porEtiqueta ? "Pista.mp3" : $"{artista} - {titulo}.mp3");
        if (porEtiqueta) Mp3Fixture.SetTags(cancion, titulo, artista, null);

        var r = await Procesador().ProcessAsync(cancion, isAcapella: false, new ProcessOptions { Deezer = true });

        Assert.Equal("La suya", r.Album);
    }

    private async Task<ProcessResult> AnalizarEnDeezerAsync(string archivo, string artista, string titulo, params (string Busqueda, string Artista, string Titulo, int Seg)[] pistas)
    {
        var red = new CatalogoFalso();
        foreach (var (busqueda, a, t, seg) in pistas)
            red.Responde(u => u.Contains("/search?q=" + busqueda, StringComparison.OrdinalIgnoreCase), JsonNode.Parse($$"""
                {"data":[{"id":1,"title":"{{t}}","duration":{{seg}},"artist":{"name":"{{a}}"},"album":{"title":"A","id":7} }]}
                """)!);
        var cancion = Cancion(archivo);
        if (titulo.Length > 0) Mp3Fixture.SetTags(cancion, titulo, artista, null);
        return await red.Procesador(_m.Dir).ProcessAsync(cancion, isAcapella: false, new ProcessOptions { Deezer = true });
    }

    // Con el «Live» no estaba, y el título solo daba la de otro artista.
    [Fact]
    public async Task Si_con_el_Live_no_esta_se_busca_la_cancion_sin_el()
    {
        var r = await AnalizarEnDeezerAsync("Oasis - Wonderwall Live Session.mp3", "", "",
            ("Wonderwall Live Session&", "Ika", "Wonderwall (Live Session)", 1), ("Oasis Wonderwall Session&", "Oasis", "Wonderwall", 1));
        Assert.Equal("Oasis", r.Artist);
    }

    // El «Live» es del título: «Third Party - Again» daba otra canción suya.
    [Fact]
    public async Task El_Live_con_el_que_empieza_el_titulo_no_se_quita_al_buscar()
    {
        var r = await AnalizarEnDeezerAsync("Third Party - Live Again.mp3", "", "",
            ("Live Again&", "HALO", "Live Again", 1), ("Third Party Again&", "Third Party", "Rise Again", 1));
        Assert.Equal("HALO", r.Artist);
    }

    // El nombre no dice de quién es y la etiqueta sí. Pero una etiqueta equivocada no gana a la que cuadra.
    [Theory]
    [InlineData("Oasis", 1, 160, "Oasis")]
    [InlineData("Queen", 160, 1, "Lil Peep")]
    [InlineData("Various Artists", 1, 1, "Lil Peep")]
    public async Task Sin_artista_en_el_nombre_se_mira_tambien_el_de_la_etiqueta(string deLaEtiqueta, int suya, int otra, string elegido)
    {
        var r = await AnalizarEnDeezerAsync("Live Forever.mp3", deLaEtiqueta, "Live Forever",
            ("Live Forever", "Lil Peep", "Live Forever", otra), (deLaEtiqueta, deLaEtiqueta, "Live Forever", suya));
        Assert.Equal(elegido, r.Artist);
    }

    // «Track 07» no dice que sea un directo, y quedaba con el nombre de la de estudio.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_directo_encontrado_por_la_etiqueta_o_la_huella_conserva_su_Live(bool porHuella)
    {
        var r = await AnalizarOneKissAsync("Deezer", porHuella, [("One Kiss (Live in Ibiza)", 2)], "One Kiss (Live in Ibiza)");
        Assert.Contains("Live", r.Title);
        Assert.Contains("Live", r.New);
    }

    // De «Alesso Extended» firma Alesso, y su firma no se repite en el nombre.
    [Fact]
    public async Task El_Extended_del_remix_de_alguien_es_su_remix()
    {
        var r = await AnalizarEnDeezerAsync("J Balvin - Mi Gente (Alesso Extended Remix).mp3", "", "", ("J Balvin Mi Gente", "J Balvin", "Mi Gente (Alesso Remix)", 60));
        Assert.Equal("J Balvin - Mi Gente (Alesso Remix) (Extended).mp3", r.New);
        Assert.Contains("Alesso", r.Why);
    }

    // Sin paréntesis, detrás de otro o de dos espacios, el «Extended» solo quedaba en la firma, y se escribía el ISRC de la corta.
    [Theory]
    [InlineData("J Balvin - Mi Gente (feat. Willy William) Alesso Extended Remix.mp3", "Extended")]
    [InlineData("J Balvin - Mi Gente  Alesso Instrumental Remix.mp3", "Instrumental")]
    public async Task La_firma_que_ya_nombra_el_catalogo_no_se_lleva_su_version(string archivo, string version)
    {
        var r = await AnalizarEnDeezerAsync(archivo, "", "", ("J Balvin Mi Gente", "J Balvin", "Mi Gente (Alesso Remix)", 60));
        Assert.EndsWith($"({version}).mp3", r.New);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(r.New, "Alesso"));
    }

    // iTunes solo tiene el remix y dura lo mismo: se proponía sin preguntar a quien sí tiene la canción.
    [Theory]
    [InlineData("Spotify", "Columbia")]
    [InlineData("MusicBrainz", "Columbia")]
    [InlineData("nadie", "Columbia (Tiesto Remix)")]   // si nadie más la tiene, queda para revisar
    public async Task El_remix_que_no_se_pedia_no_cierra_la_busqueda(string quienLaTiene, string titulo)
    {
        _m.Red.Responde("itunes.apple.com/search", """{"results":[{"artistName":"Quevedo","trackName":"Columbia (Tiesto Remix)","trackTimeMillis":2000}]}""")
              .Responde("accounts.spotify.com/api/token", Token)
              .Responde("api.spotify.com/v1/search", quienLaTiene == "Spotify"
                  ? """{"tracks":{"items":[{"name":"Columbia","artists":[{"name":"Quevedo"}],"duration_ms":2000}]}}""" : """{"tracks":{"items":[]}}""")
              .Responde("musicbrainz.org", quienLaTiene == "MusicBrainz" ? CatalogoFalso.MusicBrainz(100, "Columbia", "Quevedo").ToJsonString() : """{"recordings":[]}""");

        var r = await Procesador().ProcessAsync(Cancion("Quevedo - Columbia.mp3"), isAcapella: false, new ProcessOptions
        {
            Deezer = false, Itunes = true, Spotify = true, SpotifyId = "id", SpotifySecret = "secreto", MusicBrainz = true,
        });

        Assert.Equal(("Quevedo", titulo), (r.Artist, r.Title));
        // Lo que solo encuentra MusicBrainz va siempre a revisión.
        Assert.Equal(quienLaTiene != "Spotify", r.Revisar.Length > 0 || double.Parse(r.Score, System.Globalization.CultureInfo.InvariantCulture) < 0);
    }

    // Con Spotify en pausa por sus 429 no se le pregunta: guardarla como «no encontrada» la cerraba.
    [Fact]
    public async Task Con_Spotify_en_pausa_la_cancion_cuenta_como_no_preguntada()
    {
        _m.Red.Responde("accounts.spotify.com/api/token", Token)
              .Responde("api.spotify.com/v1/search", "{}", HttpStatusCode.TooManyRequests);
        var procesador = Procesador();
        var opciones = new ProcessOptions { Deezer = false, Spotify = true, SpotifyId = "id", SpotifySecret = "secreto" };
        ProcessResult r;
        var n = 0;
        do r = await procesador.ProcessAsync(Cancion($"Artista - Tema {n}.mp3"), isAcapella: false, opciones);
        while (r.SpDiag != "blocked" && ++n < 20);
        Assert.Equal("blocked", r.SpDiag);

        var pedidas = _m.Red.Pedidas.Count;
        r = await procesador.ProcessAsync(Cancion("Otro - Distinta.mp3"), isAcapella: false, opciones);

        Assert.Equal(pedidas, _m.Red.Pedidas.Count);
        Assert.True(r.IncompletoPorLaRed);
    }
}
