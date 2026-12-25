using System.Text.Json.Nodes;
using Etiquetador.Core;
using Etiquetador.Core.Pipeline;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// Puntuación de los catálogos con los casos reales de los registros: MusicBrainz sin mirar el
/// título (C1), la instrumental o la acapella tomada por la canción (C2), el respaldo aproximado
/// que rescataba lo rechazado (C3) e iTunes con los umbrales viejos (C5).
/// </summary>
public class CatalogosPuntuacionTests
{
    /// <summary>Umbral de revisión de Enriquecer: por debajo, la propuesta sale marcada para revisar.</summary>
    private const double UmbralRevision = 2;

    private static JsonArray Deezer(params (string Artista, string Titulo, int Dur)[] items)
    {
        var arr = new JsonArray();
        var id = 100;
        foreach (var (a, t, d) in items)
            arr.Add(new JsonObject
            {
                ["id"] = id++, ["title"] = t, ["duration"] = d,
                ["artist"] = new JsonObject { ["name"] = a },
                ["album"] = new JsonObject { ["title"] = "Album", ["id"] = 1, ["cover_big"] = "http://c/big.jpg" },
            });
        return arr;
    }

    private static JsonArray Itunes(params (string Artista, string Titulo, int Ms)[] items)
    {
        var arr = new JsonArray();
        foreach (var (a, t, ms) in items)
            arr.Add(new JsonObject
            {
                ["artistName"] = a, ["trackName"] = t, ["collectionName"] = "Album", ["trackTimeMillis"] = ms,
                ["releaseDate"] = "2010-01-01T00:00:00Z", ["primaryGenreName"] = "Pop",
            });
        return arr;
    }

    private static JsonArray Spotify(params (string Artista, string Titulo, int Ms)[] items)
    {
        var arr = new JsonArray();
        foreach (var (a, t, ms) in items)
            arr.Add(new JsonObject
            {
                ["name"] = t, ["duration_ms"] = ms,
                ["artists"] = new JsonArray { new JsonObject { ["name"] = a, ["id"] = "aid" } },
                ["album"] = new JsonObject { ["name"] = "Album", ["release_date"] = "2010-01-01" },
            });
        return arr;
    }

    private static JsonNode Mb(params (int Score, string Titulo, string[] Creditos)[] grabaciones)
    {
        var recs = new JsonArray();
        foreach (var (s, t, cr) in grabaciones)
        {
            var credito = new JsonArray();
            foreach (var c in cr) credito.Add(new JsonObject { ["name"] = c });
            recs.Add(new JsonObject
            {
                ["score"] = s, ["title"] = t, ["artist-credit"] = credito,
                ["releases"] = new JsonArray { new JsonObject { ["title"] = "Disco", ["date"] = "2008-05-01" } },
            });
        }
        return new JsonObject { ["recordings"] = recs };
    }

    // ------------------------------------------------------------------ C1 · MusicBrainz

    [Fact]
    public void MusicBrainz_no_acepta_otra_cancion_del_mismo_artista_aunque_saque_100()
    {
        // Consulta libre «Ñengo Flow Bellaqueo 4 Life» (cache/c7/c7736a74…): la primera, con 100,
        // era «Yomo con Ñengo»; las demás, 81. Se proponía con la casilla de aplicar marcada.
        var r = Mb((100, "Yomo con Ñengo", new[] { "Ñengo Flow", "Yomo" }),
                   (81, "Hoy Te Vi", new[] { "Ñengo Flow" }),
                   (81, "Dale Gas", new[] { "Ñengo Flow" }));
        Assert.Null(MusicBrainzProvider.PickBest(r, "Ñengo Flow", "Bellaqueo 4 Life", consultaLibre: true));
    }

    [Fact]
    public void MusicBrainz_en_la_consulta_libre_gana_la_que_casa_aunque_no_sea_la_primera()
    {
        // La puntuación de la consulta libre es relativa: no dice nada. Lo que decide es el título.
        var r = Mb((100, "Yomo con Ñengo", new[] { "Ñengo Flow", "Yomo" }),
                   (81, "Bellaqueo 4 Life", new[] { "Ñengo Flow" }));
        var pick = MusicBrainzProvider.PickBest(r, "Ñengo Flow", "Bellaqueo 4 Life", consultaLibre: true);
        Assert.NotNull(pick);
        Assert.Equal("Bellaqueo 4 Life", pick!.Title);
        Assert.True(pick.Score >= UmbralRevision);
    }

    [Theory]
    [InlineData("Garmiani", "Watch out for fogo", "Fogo", "Garmiani,Julimar Santos")]
    [InlineData("Gayle x Eric Prydz", "abcdepjanoo", "Eric Prydz", "Eric Prydz")]
    [InlineData("Tom Tyger", "Papi Bongo", "Coco Bongo (Mashup)", "Tom Tyger,Nico de Andrea")]
    [InlineData("Kartashow", "Золото (Rakurs & Ramirez Remix)", "(Rakurs & Ramirez Remix)", "KARTASHOW")]
    public void MusicBrainz_casos_reales_que_se_aplicaban_mal(string artista, string titulo, string titMb, string creditos)
    {
        var r = Mb((100, titMb, creditos.Split(',')));
        Assert.Null(MusicBrainzProvider.PickBest(r, artista, titulo, consultaLibre: true));
        Assert.Null(MusicBrainzProvider.PickBest(r, artista, titulo));
    }

    [Fact]
    public void MusicBrainz_sin_credito_de_artista_no_se_acepta()
    {
        // Con el crédito vacío, «nka.Contains("")» era cierto y pasaba la comprobación.
        var r = Mb((100, "Gasolina", Array.Empty<string>()));
        Assert.Null(MusicBrainzProvider.PickBest(r, "Daddy Yankee", "Gasolina"));
    }

    [Fact]
    public void MusicBrainz_el_corte_de_85_sigue_valiendo_en_la_consulta_estricta()
    {
        var r = Mb((84, "Gasolina", new[] { "Daddy Yankee" }));
        Assert.Null(MusicBrainzProvider.PickBest(r, "Daddy Yankee", "Gasolina"));
        Assert.NotNull(MusicBrainzProvider.PickBest(r, "Daddy Yankee", "Gasolina", consultaLibre: true));
    }

    [Fact]
    public void MusicBrainz_acepta_la_version_con_sufijo_del_mismo_tema()
    {
        var r = Mb((97, "Gasolina (DJ Buddha remix)", new[] { "Daddy Yankee" }));
        Assert.NotNull(MusicBrainzProvider.PickBest(r, "Daddy Yankee", "Gasolina"));
    }

    [Theory]
    [InlineData("Watch out for fogo", "Fogo", false)]     // «fogo» es menos de la mitad: otra canción
    [InlineData("Gasolina", "Gasolina (Remix)", true)]   // el limpiado deja los dos iguales
    [InlineData("Cuenta Regresiva", "CUENTA REGREVISA", true)]  // errata (0,987)
    [InlineData("Fie", "Fiel", false)]                     // demasiado corto para fiarse
    public void Titulo_verificado(string archivo, string catalogo, bool casa)
        => Assert.Equal(casa, ReglasCatalogo.TituloVerificado(archivo, catalogo, out _));

    // Un lanzamiento sin fecha ordenaba antes que cualquiera: se perdían el año y el álbum original.
    [Fact]
    public void MusicBrainz_elige_el_lanzamiento_mas_antiguo_entre_los_que_tienen_fecha()
    {
        static JsonNode Grabacion(params (string Disco, string Fecha)[] lanzamientos)
        {
            var r = Mb((100, "Gasolina", new[] { "Daddy Yankee" }));
            r["recordings"]![0]!["releases"] = new JsonArray(lanzamientos
                .Select(l => (JsonNode)new JsonObject { ["title"] = l.Disco, ["date"] = l.Fecha }).ToArray());
            return r;
        }

        var conFechas = MusicBrainzProvider.PickBest(
            Grabacion(("Recopilatorio", ""), ("Now 50", "2005"), ("Barrio Fino", "2004-07-13"), ("Otro recopilatorio", "")), "Daddy Yankee", "Gasolina");
        Assert.Equal(("Barrio Fino", "2004"), (conFechas!.Album, conFechas.Year));

        var sinFechas = MusicBrainzProvider.PickBest(Grabacion(("Uno", ""), ("Dos", "")), "Daddy Yankee", "Gasolina");
        Assert.Equal(("Uno", ""), (sinFechas!.Album, sinFechas.Year));
    }

    // ------------------------------------------------------------------ C2 · instrumental / acapella

    [Fact]
    public void Deezer_Shut_Up_vocal_no_pierde_contra_la_instrumental()
    {
        // Traza real: «Shut Up» = 8 [titulo exacto +10, dur Δ15s -2] frente a «Shut Up
        // (Instrumental)» = 12,64 [titulo exacto sin el sufijo +8, largo -0,36, dur =2s +5].
        var data = Deezer(("Black Eyed Peas", "Shut Up", 311), ("Black Eyed Peas", "Shut Up (Instrumental)", 298));
        var pick = DeezerProvider.SelectBest(data, "Black Eyed Peas", "Shut Up", false, false, 296, false, out var sc);
        Assert.Equal("Shut Up", pick?["title"]?.ToString());
        Assert.Equal(8, sc, 2);
    }

    [Fact]
    public void Deezer_si_el_archivo_es_la_instrumental_gana_la_instrumental()
    {
        var data = Deezer(("Black Eyed Peas", "Shut Up", 311), ("Black Eyed Peas", "Shut Up (Instrumental)", 298));
        var pick = DeezerProvider.SelectBest(data, "Black Eyed Peas", "Shut Up", false, false, 296, false, out _, wantTool: true);
        Assert.Equal("Shut Up (Instrumental)", pick?["title"]?.ToString());
        // Y si el título que llega aún lo dice, se deduce solo.
        pick = DeezerProvider.SelectBest(data, "Black Eyed Peas", "Shut Up (Instrumental)", false, false, 296, false, out _);
        Assert.Equal("Shut Up (Instrumental)", pick?["title"]?.ToString());
    }

    [Fact]
    public void Deezer_Mal_De_Amores_la_acapella_sola_queda_para_revisar()
    {
        // «Juan Magan - Mal De Amores (Extended).mp3» -> «… (Acapella) (Extended)» con confianza 12,8.
        var data = Deezer(("Juan Magan", "Mal De Amores (Acapella)", 240));
        DeezerProvider.SelectBest(data, "Juan Magan", "Mal De Amores", false, false, 240, false, out var sc);
        Assert.True(sc < UmbralRevision, $"la acapella no debería aplicarse sola: {sc}");

        var conVocal = Deezer(("Juan Magan", "Mal De Amores (Acapella)", 240), ("Juan Magan", "Mal De Amores", 236));
        var pick = DeezerProvider.SelectBest(conVocal, "Juan Magan", "Mal De Amores", false, false, 240, false, out _);
        Assert.Equal("Mal De Amores", pick?["title"]?.ToString());
    }

    [Fact]
    public void Deezer_Timberland_el_respaldo_aproximado_tampoco_coge_la_instrumental()
    {
        // «Timberland» (errata de Timbaland) entra por el respaldo aproximado del artista.
        var soloInstrumental = Deezer(("Timbaland", "The Way I Are (Instrumental)", 0));
        Assert.Null(DeezerProvider.SelectBest(soloInstrumental, "Timberland", "The Way I Are", false, false, 0, false, out _));

        var ambas = Deezer(("Timbaland", "The Way I Are (Instrumental)", 0), ("Timbaland", "The Way I Are", 0));
        var pick = DeezerProvider.SelectBest(ambas, "Timberland", "The Way I Are", false, false, 0, false, out _);
        Assert.Equal("The Way I Are", pick?["title"]?.ToString());
    }

    // El «Live» del propio título no pide un directo; el de «(Live)» sí.
    [Theory]
    [InlineData("Who Wants To Live Forever", "Who Wants To Live Forever")]
    [InlineData("Who Wants To Live Forever (Live)", "Who Wants To Live Forever (Live in Budapest)")]
    public void Deezer_y_Spotify_distinguen_el_Live_del_titulo(string buscado, string elegido)
    {
        var dz = Deezer(("Queen", "Who Wants To Live Forever (Live in Budapest)", 240), ("Queen", "Who Wants To Live Forever", buscado == elegido ? 297 : 700));
        Assert.Equal(elegido, DeezerProvider.SelectBest(dz, "Queen", buscado, false, false, 240, false, out _)?["title"]?.ToString());
        var sp = Spotify(("Queen", "Who Wants To Live Forever (Live in Budapest)", 240_000));
        SpotifyProvider.SelectBest(sp, "Queen", buscado, false, false, 240, false, out var sc);
        Assert.Equal(buscado != elegido, sc >= UmbralRevision);
    }

    // «Hotel California Live», sin paréntesis, sí pide el directo.
    [Fact]
    public void Un_Live_al_final_de_la_etiqueta_pide_un_directo()
    {
        DeezerProvider.SelectBest(Deezer(("Eagles", "Hotel California (Live On MTV, 1994)", 430)), "Eagles", "Hotel California Live", false, false, 430, false, out var sc);
        Assert.True(sc >= UmbralRevision, $"Deezer: {sc}");
    }

    [Theory]
    [InlineData("One Kiss (Valentino Khan Extended Remix)", "valentinokhan")]
    [InlineData("One Kiss (Ozuna & Mora Remix)", "ozunamora")]
    [InlineData("Satisfaction (Dimitri Vegas & Like Mike Remix)", "dimitrivegaslikemike")]
    [InlineData("One Kiss (2024 Remix)", "")]
    [InlineData("One Kiss (El Remix)", "")]
    [InlineData("One Kiss (Remix)", "")]
    public void De_quien_es_el_remix_que_nombra_un_titulo(string titulo, string esperado)
        => Assert.Equal(esperado, TextUtils.Nk(ReglasCatalogo.RemixerDelTitulo(titulo)));

    // Cada fuente une las firmas a su manera, y el mismo remix pasaba por el de otro.
    [Theory]
    [InlineData("One Kiss (R3HAB & Henry Fong Remix)", "One Kiss (R3hab vs Henry Fong Remix)", "Calvin Harris", false)]
    [InlineData("One Kiss (DJ Tiesto Remix)", "One Kiss (Tiësto Remix)", "Calvin Harris", false)]
    [InlineData("Te Bote (Oficial Remix)", "Te Bote (Remix)", "Nio Garcia", false)]
    [InlineData("Te Bote (Ozuna, Bad Bunny Remix)", "Te Bote (Remix)", "Nio Garcia, Casper Magico, Bad Bunny, Ozuna", false)]
    [InlineData("Get Up (R3HAB Remix)", "Get Up (KSHMR Remix)", "R3HAB", true)]
    [InlineData("One Kiss (R3HAB Remix)", "One Kiss (Remix)", "Calvin Harris", true)]
    [InlineData("One Kiss (R3HAB Remix)", "One Kiss", "Calvin Harris", true)]
    [InlineData("Levitating (Dua Lipa Remix)", "Levitating - Boys Noize Remix", "Dua Lipa", true)]
    [InlineData("Levitating (Dua Lipa Remix)", "Levitating - Remix", "Dua Lipa", false)]
    [InlineData("One Kiss", "One Kiss (Jauz Remix)", "Calvin Harris", false)]
    public void Cuando_el_catalogo_da_otro_remix(string titulo, string enCatalogo, string artista, bool cambia)
        => Assert.Equal(cambia, ReglasCatalogo.CambiaElRemix(titulo, enCatalogo, artista));

    // De un nombre sin paréntesis se lee el propio título como firma, y cualquier versión más larga ganaba a la original.
    [Theory]
    [InlineData("Luis Fonsi - Despacito Extended.mp3", "Despacito", "Despacito (Version Salsa)")]
    [InlineData("Tiesto - The Business Extended.mp3", "The Business", "The Business, Pt. II")]
    [InlineData("Daft Punk - One More Time Intro.mp3", "One More Time", "One More Time (Short Radio Edit)")]
    public void Lo_que_se_lee_del_propio_titulo_no_es_quien_firma_el_remix(string archivo, string original, string otra)
    {
        var n = FileNameParser.Parse(archivo);
        var firma = RemixParser.PrimeraFirma(Path.GetFileNameWithoutExtension(archivo)).Remixer ?? "";
        var data = Deezer((n.FnArtist, otra, 240), (n.FnArtist, original, 230));
        Assert.Equal(original, DeezerProvider.SelectBest(data, n.FnArtist, n.QTitle, false, false, 290, true, out _, expectedRemixer: firma)?["title"]?.ToString());
    }

    // El desempate es para la versión que se pide, no para otra que se le parece.
    [Theory]
    [InlineData("Alok", true, "Lullaby (Alok Remix)", true)]
    [InlineData("Alok", true, "Lullaby (Alok VIP Mix)", false)]
    [InlineData("Alok", false, "Lullaby (Alok VIP Mix)", true)]   // el archivo es una edición, no un remix
    [InlineData("Rob", true, "Lullaby (Robin Schulz Remix)", false)]
    public void El_remix_de_quien_firma_gana_a_la_original(string firma, bool pideRemix, string version, bool gana)
    {
        var data = Deezer(("R3HAB", "Lullaby", 180), ("R3HAB", version, 300));
        Assert.Equal(gana ? version : "Lullaby", DeezerProvider.SelectBest(data, "R3HAB", "Lullaby", pideRemix, false, 200, true, out _, expectedRemixer: firma)?["title"]?.ToString());
    }

    // Seguido de otra palabra, «Live» es del título; al final es la versión, y sin quitarlo no se encontraba la canción.
    [Theory]
    [InlineData("Guns N' Roses - Live And Let Die.mp3", "Live And Let Die")]
    [InlineData("Guns N' Roses - Live And Let Die (Live).mp3", "Live And Let Die")]
    [InlineData("Rainbow - Long Live Rock 'n' Roll.mp3", "Long Live Rock 'n' Roll")]
    [InlineData("Radiohead - Creep Live.mp3", "Creep")]
    [InlineData("Radiohead - Creep Live 1994.mp3", "Creep 1994")]
    [InlineData("Radiohead - Creep Live Intro.mp3", "Creep")]
    [InlineData("BTS - 봄날 Live.mp3", "봄날")]
    [InlineData("Artista - Live.mp3", "Live")]
    public void El_Live_que_se_busca_es_el_del_titulo(string archivo, string buscado)
        => Assert.Equal(buscado, FileNameParser.Parse(archivo).QTitle);

    // «(Live)» se perdía si el título ya llevaba esa palabra, y el directo quedaba con el nombre de la de estudio.
    [Theory]
    [InlineData("Guns N' Roses - Live And Let Die (Live)", "Live And Let Die", true)]
    [InlineData("Guns N' Roses - Live And Let Die", "Live And Let Die", false)]
    [InlineData("Taylor Swift - Long Live", "Long Live", false)]
    [InlineData("Radiohead - Creep (Live)", "Creep (Live)", false)]
    [InlineData("Guns N' Roses - Live And Let Die - Live", "Live And Let Die", true)]
    [InlineData("motley_crue-live_wire-live", "Live Wire", true)]
    [InlineData("Motley Crue - Live Wire", "Livewire", false)]
    [InlineData("Romeo Santos - Propuesta Indecente (Live)", "Propuesta Indecente Live From MetLife Stadium", false)]
    public void El_directo_no_pierde_su_Live(string archivo, string titulo, bool seConserva)
        => Assert.Equal(seConserva, Descriptors.ExtractOtros(archivo, titulo).Contains("Live"));


    [Fact]
    public void Itunes_y_Spotify_aplican_la_misma_regla()
    {
        var it = Itunes(("Black Eyed Peas", "Shut Up (Instrumental)", 298_000));
        ItunesProvider.SelectBest(it, "Black Eyed Peas", "Shut Up", 296, false, out var scIt);
        Assert.True(scIt < UmbralRevision, $"iTunes: {scIt}");

        var sp = Spotify(("Black Eyed Peas", "Shut Up (Instrumental)", 298_000));
        SpotifyProvider.SelectBest(sp, "Black Eyed Peas", "Shut Up", false, false, 296, false, out var scSp);
        Assert.True(scSp < UmbralRevision, $"Spotify: {scSp}");

        var ambas = Itunes(("Black Eyed Peas", "Shut Up (Instrumental)", 298_000), ("Black Eyed Peas", "Shut Up", 311_000));
        Assert.Equal("Shut Up", ItunesProvider.SelectBest(ambas, "Black Eyed Peas", "Shut Up", 296, false, out _)?["trackName"]?.ToString());
    }

    [Theory]
    [InlineData("Shut Up (Instrumental)", true)]
    [InlineData("Mal De Amores (Acapella)", true)]
    [InlineData("Feliz Navidad (A Cappella)", true)]
    [InlineData("Tema (Inst.)", true)]
    [InlineData("Shut Up", false)]
    [InlineData("Instinto", false)]
    [InlineData("Mr. Brightside", false)]
    public void Reconoce_las_versiones_herramienta(string titulo, bool es)
        => Assert.Equal(es, ReglasCatalogo.EsHerramienta(titulo));

    // ------------------------------------------------------------------ C3 · respaldo aproximado

    [Fact]
    public void Beso_a_Beso_el_respaldo_no_rescata_el_remix_rechazado()
    {
        // Traza real: «Beso a Beso (Hot Plug Beats Remix)» = -11,51 [remix no pedido -6, …, dur
        // Δ84s -5] -> RECHAZADO -> y aun así «Deezer=… (5, 247s)» por el respaldo.
        var data = Deezer(("Los Chicanos del Sur", "Beso a Beso (Hot Plug Beats Remix)", 247));
        var pick = DeezerProvider.SelectBest(data, "Los Chicanos del Sur", "Beso a Beso", false, false, 331, false, out _);
        Assert.Null(pick);
    }

    [Fact]
    public void Fie_el_respaldo_no_convierte_un_original_en_Fiel_Remix()
    {
        // «Wisin, Jhay Cortez x Axwell & Ingrosso - Fie.mp3» (229 s) -> «Fiel (Remix)» de 349 s.
        var data = Deezer(("Wisin", "Fiel (Remix)", 349));
        Assert.Null(DeezerProvider.SelectBest(data, "Wisin", "Fie", false, false, 229, false, out _));
    }

    [Fact]
    public void Una_errata_en_el_artista_sigue_entrando_si_la_duracion_cuadra()
    {
        var data = Deezer(("Bad Bunny", "Titi Me Pregunto", 243));
        Assert.NotNull(DeezerProvider.SelectBest(data, "Bad Buny", "Titi Me Pregunto", false, false, 244, false, out var sc));
        Assert.Equal(5, sc);
    }

    [Fact]
    public void Una_errata_en_el_artista_no_basta_si_la_duracion_contradice()
    {
        var data = Deezer(("Bad Bunny", "Titi Me Pregunto", 300));
        Assert.Null(DeezerProvider.SelectBest(data, "Bad Buny", "Titi Me Pregunto", false, false, 243, false, out _));
    }

    [Fact]
    public void El_respaldo_acepta_el_remix_cuando_se_pide()
    {
        var data = Deezer(("Bad Bunny", "Titi Me Pregunto (Remix)", 0));
        Assert.Null(DeezerProvider.SelectBest(data, "Bad Buny", "Titi Me Pregunto", false, false, 0, false, out _));
        Assert.NotNull(DeezerProvider.SelectBest(data, "Bad Buny", "Titi Me Pregunto", true, false, 0, false, out _));
    }

    // ------------------------------------------------------------------ C5 · iTunes

    [Theory]
    [InlineData("Fisher", "Just Feel Right", "FISHER", "Just Feels Tight")]               // 0,9227
    [InlineData("Amaral", "Sin ti no soy Reload", "Amaral", "Sin Ti No Soy Nada")]        // 0,9214
    [InlineData("Stromae", "Alors Danse B", "Stromae", "Alors on danse")]                 // 0,9185
    public void Itunes_ya_no_cuela_canciones_distintas_que_empiezan_igual(string art, string archivo, string artCat, string titCat)
    {
        var res = Itunes((artCat, titCat, 200_000));
        Assert.Null(ItunesProvider.SelectBest(res, art, archivo, 200, false, out _));
    }

    [Theory]
    [InlineData("Cosculluela", "Prrum", "Prrrum")]                     // 0,961
    [InlineData("Alguien", "CUENTA REGREVISA", "Cuenta Regresiva")]    // 0,987
    public void Itunes_sigue_aceptando_las_erratas_de_verdad(string art, string archivo, string catalogo)
    {
        var res = Itunes((art, catalogo, 200_000));
        Assert.NotNull(ItunesProvider.SelectBest(res, art, archivo, 200, false, out var sc));
        Assert.True(sc >= 4);
    }

    [Fact]
    public void Itunes_el_respaldo_tampoco_coge_un_remix_no_pedido()
    {
        var res = Itunes(("Bad Bunny", "Titi Me Pregunto (Remix)", 0));
        Assert.Null(ItunesProvider.SelectBest(res, "Bad Buny", "Titi Me Pregunto", 0, false, out _));
        Assert.NotNull(ItunesProvider.SelectBest(res, "Bad Buny", "Titi Me Pregunto", 0, false, out _, wantRemix: true));
    }

    // Con la original en el archivo y solo el remix en iTunes, salía con confianza 5 y marcado para
    // aplicar. En Deezer y Spotify el mismo candidato ya quedaba por debajo del umbral de revisión.
    [Fact]
    public void Itunes_un_remix_no_pedido_sale_para_revisar_y_el_pedido_no()
    {
        var res = Itunes(("Quevedo", "Columbia (Tiësto Remix)", 200_000));

        Assert.NotNull(ItunesProvider.SelectBest(res, "Quevedo", "Columbia", 200, false, out var sc));
        Assert.True(sc < UmbralRevision, $"iTunes: {sc}");
        ItunesProvider.SelectBest(res, "Quevedo", "Columbia", 200, false, out var pedido, wantRemix: true);
        Assert.True(pedido >= UmbralRevision, $"iTunes, remix pedido: {pedido}");
    }

    // Otro remix, de otra duración: si se propone, ya no se pregunta a Spotify ni a MusicBrainz.
    [Fact]
    public void Itunes_un_remix_no_pedido_de_otra_duracion_no_se_propone()
        => Assert.Null(ItunesProvider.SelectBest(Itunes(("Quevedo", "Columbia (Tiësto Remix)", 230_000)),
                                                 "Quevedo", "Columbia", 200, false, out _));

    // El descarte es solo del remix: la canción buena en un disco «Deluxe» también suma −8 o menos.
    [Fact]
    public void Itunes_la_original_de_un_disco_Deluxe_se_sigue_proponiendo()
    {
        var res = Itunes(("Quevedo", "Columbia (feat. Alguien)", 215_000));
        res[0]!["collectionName"] = "Donde Quiero Estar (Deluxe Edition)";

        Assert.NotNull(ItunesProvider.SelectBest(res, "Quevedo", "Columbia", 200, false, out _));
    }

    // ------------------------------------------------------------------ Títulos sin letras latinas

    // Normalizados quedan vacíos, y un texto vacío está «contenido» en cualquier título: con el mismo
    // artista y casi la misma duración, el archivo tomaba el nombre de otra canción con confianza 5.
    [Theory]
    [InlineData("Золото")]
    [InlineData("???")]
    [InlineData("夜曲")]
    public void Un_titulo_de_catalogo_sin_letras_latinas_no_casa_con_cualquiera(string catalogo)
    {
        Assert.Null(DeezerProvider.SelectBest(Deezer(("Kartashow", catalogo, 200)), "Kartashow", "Leto Forever", false, false, 201, false, out _));
        Assert.Null(ItunesProvider.SelectBest(Itunes(("Kartashow", catalogo, 200_000)), "Kartashow", "Leto Forever", 201, false, out _));
        Assert.Null(SpotifyProvider.SelectBest(Spotify(("Kartashow", catalogo, 200_000)), "Kartashow", "Leto Forever", false, false, 201, false, out _));
    }
}
