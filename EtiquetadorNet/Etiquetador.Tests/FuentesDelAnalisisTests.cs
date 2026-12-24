using System.Net;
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
