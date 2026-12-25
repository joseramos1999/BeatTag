using System.Text.Json;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Lo que se escribe en los archivos y lo que de él se puede deshacer: el disco casi lleno, los valores
/// que ya estaban, los campos que TagLib no da en OGG y Opus y la copia de la carátula anterior.
/// </summary>
public class EscrituraDeEtiquetasTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly FieldFlags Todos = new();

    private string Mp3(string nombre = "a.mp3")
    {
        var p = Path.Combine(_dir, nombre);
        Mp3Fixture.WriteMinMp3(p);
        return p;
    }

    /// <summary>Un OGG, un Opus o un WMA de verdad (0,3 s de silencio hechos con ffmpeg).</summary>
    private string Silencio(string extension)
    {
        var p = Path.Combine(_dir, "a" + extension);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "silencio" + extension), p, true);
        return p;
    }

    private static T Leer<T>(string ruta, Func<TagLib.File, T> que) { using var f = TagLib.File.Create(ruta); return que(f); }
    private static void Escribir(string ruta, Action<TagLib.File> que) { using var f = TagLib.File.Create(ruta); que(f); f.Save(); }

    private async Task<(ApplyOneResult Res, string Manifiesto)> AplicarAsync(ProcessResult info, bool over)
    {
        var man = Path.Combine(_dir, $"run_{Guid.NewGuid():N}.jsonl");
        return (await new ApplyEngine().ApplyOneAsync(info, over, Todos, "keep", null, man, Path.Combine(_dir, "done.log")), man);
    }

    private UndoResult Deshacer(string manifiesto) => new UndoEngine(new AppPaths(_dir)).UndoLastRun(manifiesto);

    // ---------------------------------------------------------------- disco casi lleno

    // TagLib mueve el audio dentro del archivo para hacer sitio a la etiqueta: con el disco lleno a
    // mitad, la canción perdía el final. El disco lleno es simulado: solo cambia lo que dice que queda.
    [Fact]
    public async Task Con_el_disco_casi_lleno_la_cancion_no_se_toca()
    {
        var p = Mp3();
        var antes = File.ReadAllBytes(p);
        var info = new ProcessResult { FilePath = p, Old = "a.mp3", New = "b.mp3", Title = "Nuevo" };
        var deVerdad = Tagging.EspacioLibre;
        try
        {
            // Solo para este archivo: las demás pruebas corren a la vez.
            Tagging.EspacioLibre = r => r == p ? 3 * 1024 * 1024 : deVerdad(r);
            var (res, man) = await AplicarAsync(info, over: true);

            Assert.False(res.TagOk);
            Assert.Equal("No hay espacio suficiente en el disco (quedan 3 MB libres). Las etiquetas no se han cambiado.", res.TagErr);
            Assert.Equal(antes, File.ReadAllBytes(p));   // ni la etiqueta ni el nombre
            Assert.False(File.Exists(man));

            // Lo que solo cambia el nombre no necesita espacio.
            var soloNombre = await AplicarAsync(new ProcessResult { FilePath = p, Old = "a.mp3", New = "c.mp3" }, over: true);
            Assert.True(soloNombre.Res is { TagOk: true, DidRename: true });
            File.Move(soloNombre.Res.FinalPath, p);

            // Al importar, corregir o deshacer se comprueba al abrir el archivo.
            Assert.Throws<IOException>(() => TagEditor.ImportBpmKey(p, 128, "8A", overwrite: true));

            // Una carátula más grande que el margen cuenta aparte.
            Tagging.EspacioLibre = r => r == p ? Tagging.MargenDeEspacio + 100 : deVerdad(r);
            var imagen = new TagLib.Picture(new TagLib.ByteVector(new byte[200]));
            Assert.Throws<IOException>(() => Tagging.ApplyTags(info, true, Todos, imagen, _dir));
            Assert.Equal(antes, File.ReadAllBytes(p));

            // Si no se puede consultar (una carpeta de red), se escribe como siempre.
            Tagging.EspacioLibre = r => r == p ? throw new ArgumentException("ruta de red") : deVerdad(r);
            Assert.True((await AplicarAsync(info, over: true)).Res.TagOk);
            Assert.Equal("Nuevo", Leer(Path.Combine(_dir, "b.mp3"), f => f.Tag.Title));
        }
        finally { Tagging.EspacioLibre = deVerdad; }
    }

    // ---------------------------------------------------------------- varios géneros en la celda

    // «Hip Hop; Latino» es como se ven dos géneros en la tabla. Se escribía como uno solo, volvía partido al
    // leerlo y deshacer lo daba por cambiado a mano, diciendo que lo había revertido.
    [Fact]
    public async Task Dos_generos_escritos_en_la_celda_son_dos_y_se_deshacen()
    {
        var p = Mp3();
        Escribir(p, f => f.Tag.Genres = new[] { "Reggaeton" });

        var (res, man) = await AplicarAsync(new ProcessResult { FilePath = p, Old = "a.mp3", New = "a.mp3", Genre = "Hip Hop; Latino" }, over: true);

        Assert.True(res.TagOk);
        Assert.Equal(new[] { "Hip Hop", "Latino" }, Leer(p, f => f.Tag.Genres));
        Deshacer(man);
        Assert.Equal(new[] { "Reggaeton" }, Leer(p, f => f.Tag.Genres));

        // Una celda con solo el separador no borra el que hay.
        await AplicarAsync(new ProcessResult { FilePath = p, Old = "a.mp3", New = "a.mp3", Genre = ";" }, over: true);
        Assert.Equal(new[] { "Reggaeton" }, Leer(p, f => f.Tag.Genres));
    }

    // Un M4A parte también el artista: basta con que lo anotado sea lo que se lee.
    [Fact]
    public async Task Un_artista_con_punto_y_coma_se_deshace_en_un_m4a()
    {
        var p = Path.Combine(_dir, "a.m4a");
        File.WriteAllBytes(p, DeshacerRepetibleTests.M4aMinimo());
        Escribir(p, f => f.Tag.Performers = new[] { "Viejo" });

        var (_, man) = await AplicarAsync(new ProcessResult { FilePath = p, Old = "a.m4a", New = "a.m4a", Artist = "Uno; Dos" }, over: true);
        Assert.Equal(2, Leer(p, f => f.Tag.Performers.Length));
        Deshacer(man);

        Assert.Equal(new[] { "Viejo" }, Leer(p, f => f.Tag.Performers));
    }

    // ---------------------------------------------------------------- lo que ya estaba no se reescribe

    private static string? Fecha(TagLib.File f)
        => f.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3 ? id3.GetTextAsString("TDRC")
         : ((TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph)).GetFirstField("DATE");

    // Con «Sobrescribir» y el mismo año, la fecha completa quedaba en «2019» y deshacer decía que la
    // había devuelto. Lo mismo con el BPM que declara el nombre («127.85» pasaba a «128»).
    [Theory]
    [InlineData(".mp3")]
    [InlineData(".ogg")]
    public async Task El_mismo_anio_no_recorta_la_fecha_completa(string extension)
    {
        var p = extension == ".mp3" ? Mp3() : Silencio(extension);
        Escribir(p, f =>
        {
            f.Tag.Title = "viejo";
            if (f.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3)
            {
                id3.Version = 4;
                TagLib.Id3v2.TextInformationFrame.Get(id3, "TDRC", true).Text = new[] { "2019-05-23" };
                TagLib.Id3v2.TextInformationFrame.Get(id3, "TBPM", true).Text = new[] { "127.85" };
            }
            else ((TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph)).SetField("DATE", "2019-05-23");
        });

        var (res, man) = await AplicarAsync(new ProcessResult
        {
            FilePath = p, Old = Path.GetFileName(p), New = Path.GetFileName(p), Title = "Nuevo", Year = "2019", Bpm = extension == ".mp3" ? "128" : "",
        }, over: true);

        Assert.Equal(new[] { "Title" }, res.Fields!.Keys);
        Assert.Equal(("Nuevo", "2019-05-23"), Leer(p, f => (f.Tag.Title, Fecha(f))));
        if (extension == ".mp3") Assert.Equal("127.85", Leer(p, f => ((TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2)).GetTextAsString("TBPM")));

        Assert.Equal(1, Deshacer(man).Reverted);
        Assert.Equal(("viejo", "2019-05-23"), Leer(p, f => (f.Tag.Title, Fecha(f))));
    }

    // Sin nada que cambiar no se reescribe el archivo: ni crece ni cambia de fecha.
    [Fact]
    public async Task Sin_nada_que_escribir_el_archivo_no_se_toca()
    {
        var p = Mp3();
        var antes = File.ReadAllBytes(p);

        var (res, _) = await AplicarAsync(new ProcessResult { FilePath = p, Old = "a.mp3", New = "b.mp3" }, over: true);

        Assert.True(res is { TagOk: true, DidRename: true });
        Assert.Equal(antes, File.ReadAllBytes(res.FinalPath));
    }

    [Fact]
    public void Importar_dos_veces_lo_mismo_de_rekordbox_no_vuelve_a_escribir()
    {
        var p = Mp3();
        Assert.Equal(new[] { "Bpm", "Key" }, TagEditor.ImportBpmKey(p, 128, "8A", overwrite: true).Keys);
        Assert.Empty(TagEditor.ImportBpmKey(p, 128, "8A", overwrite: true));
        Assert.Equal(new[] { "Key" }, TagEditor.ImportBpmKey(p, 128, "9A", overwrite: true).Keys);
    }

    // ---------------------------------------------------------------- tonalidad, remixer e ISRC en OGG y Opus

    [Theory]
    [InlineData(".ogg")]
    [InlineData(".opus")]
    public async Task En_ogg_y_opus_se_escriben_se_leen_y_se_deshacen_tonalidad_remixer_e_isrc(string extension)
    {
        var p = Silencio(extension);
        Assert.Null(LibraryScanner.ReadTrack(p).Key);

        // Tonalidad: importación de rekordbox, lectura de la biblioteca y copia de etiquetas de la Bandeja.
        var importado = TagEditor.ImportBpmKey(p, 128, "8A", overwrite: false);
        Assert.Equal(new[] { "Bpm", "Key" }, importado.Keys);
        Assert.Equal((128u, "8A"), (LibraryScanner.ReadTrack(p).Bpm, LibraryScanner.ReadTrack(p).Key));
        Assert.Equal("8A", SustitucionBandeja.LeerEtiquetasDj(p)!.Tonalidad);
        Assert.Empty(TagEditor.ImportBpmKey(p, 128, "9A", overwrite: false));   // ya tiene una: sin «sobrescribir» se respeta
        var copiado = new List<UndoRecord>();
        Assert.Equal((1, ""), SustitucionBandeja.CopiarEtiquetasDj(p, new EtiquetasDj("", "10A", 0), r => { copiado.Add(r); return ""; }));
        Assert.Equal("10A", LibraryScanner.ReadTrack(p).Key);

        // Remixer e ISRC: aplicar una propuesta.
        var info = new ProcessResult
        {
            FilePath = p, Old = Path.GetFileName(p), New = Path.GetFileName(p), Artist = "Fisher", Title = "Losing It (Bayne Remix)",
            RemixerTag = "Bayne", Isrc = "USUYG1017706", IsrcDe = ProcessResult.ClaveIsrc("Fisher", "Losing It (Bayne Remix)"),
        };
        var man = Path.Combine(_dir, "run_aplicar.jsonl");
        var res = await new ApplyEngine().ApplyOneAsync(info, false, new FieldFlags { Isrc = true }, "keep", null, man, Path.Combine(_dir, "done.log"));
        Assert.Contains("Remixer", res.Fields!.Keys);
        Assert.Contains(Tagging.IsrcField, res.Fields!.Keys);
        Assert.Equal(("Bayne", "USUYG1017706", "10A"), Leer(p, DeXiph));

        // Y todo vuelve, de lo último a lo primero.
        var deshecho = Deshacer(man);
        Assert.Equal((1, 0), (deshecho.Reverted, deshecho.Manual));
        foreach (var campos in new[] { copiado.Single().Fields!, importado })
        {
            var m = Path.Combine(_dir, $"run_{Guid.NewGuid():N}.jsonl");
            File.WriteAllText(m, JsonSerializer.Serialize(new UndoRecord { OrigPath = p, FinalPath = p, Fields = campos }) + "\n");
            Assert.Equal(1, Deshacer(m).Reverted);
        }
        Assert.Equal((null, null, null), Leer(p, DeXiph));
    }

    // Quitar del título un remix equivocado escribía igualmente su autor en el campo Remixer.
    [Theory]
    [InlineData("Losing It", null)]
    [InlineData("Losing It (BAYNE Edit)", "Bayne")]
    public void Un_titulo_corregido_que_ya_no_nombra_al_remixer_no_lo_escribe(string titulo, string? remixer)
    {
        var p = Mp3();
        Escribir(p, f => f.Tag.Title = "titi");

        Tagging.ApplyTags(new ProcessResult { FilePath = p, Title = titulo, RemixerTag = "Bayne", Editados = new() { "Title" } }, false, Todos, null);

        Assert.Equal((titulo, remixer), Leer(p, f => (f.Tag.Title, f.Tag.RemixedBy)));
    }

    private static (string?, string?, string?) DeXiph(TagLib.File f)
    {
        var x = (TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph);
        return (x.GetFirstField("REMIXEDBY"), x.GetFirstField("ISRC"), x.GetFirstField("INITIALKEY"));
    }

    // TagLib no guarda la tonalidad en WMA y no avisa: la importación la daba por escrita, y repetirla
    // volvía a escribir el archivo.
    [Fact]
    public void En_wma_no_se_da_por_escrita_una_tonalidad_que_no_queda()
    {
        var p = Silencio(".wma");
        Assert.Equal(new[] { "Bpm" }, TagEditor.ImportBpmKey(p, 128, "8A", overwrite: true).Keys);
        Assert.Equal((128u, null), (LibraryScanner.ReadTrack(p).Bpm, LibraryScanner.ReadTrack(p).Key));
        Assert.Empty(TagEditor.ImportBpmKey(p, 128, "8A", overwrite: true));
    }

    // Lo escaneado por una versión anterior quedó guardado sin tonalidad: se relee, una sola vez.
    [Fact]
    public void Un_ogg_guardado_sin_tonalidad_se_relee_una_vez()
    {
        var p = Silencio(".ogg");
        Escribir(p, f => { ((TagLib.Ogg.XiphComment)f.GetTag(TagLib.TagTypes.Xiph)).SetField("INITIALKEY", "8A"); f.Tag.BeatsPerMinute = 128; });
        var fi = new FileInfo(p);
        var archivo = Path.Combine(_dir, "scan.json");
        void Guardar(object entrada) => File.WriteAllText(archivo, JsonSerializer.Serialize(new Dictionary<string, object> { [p] = entrada }));

        Guardar(new { M = fi.LastWriteTimeUtc.Ticks, S = fi.Length, Bp = 128, Sr = 8000 });
        var cache = new ScanCache(archivo);
        Assert.Equal("8A", cache.Read(p).Key);
        Assert.Equal("", cache.Save());
        Assert.Contains("\"Ke\":\"8A\"", File.ReadAllText(archivo));

        // Con la marca de ya leído, un OGG que de verdad no tiene tonalidad sale de la caché.
        Guardar(new { M = fi.LastWriteTimeUtc.Ticks, S = fi.Length, Bp = 128, Sr = 8000, Ti = "de la caché", La = true });
        Assert.Equal("de la caché", new ScanCache(archivo).Read(p).Title);
    }

    // ---------------------------------------------------------------- la copia de la carátula anterior

    // El disco se llenó, o la aplicación se cerró, al guardar la copia: el archivo a medias se queda, y
    // la siguiente canción del álbum lo daba por bueno. Al deshacer recibía la imagen cortada.
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void Una_copia_a_medias_se_vuelve_a_escribir(int bytes)
    {
        var datos = new byte[500];
        datos[0] = 0xFF; datos[1] = 0xD8; datos[2] = 0xFF;
        var imagen = new TagLib.Picture(new TagLib.ByteVector(datos)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" };
        var carpeta = Path.Combine(_dir, "portadas");
        var ruta = Tagging.GuardarCaratula(imagen, carpeta);
        File.WriteAllBytes(ruta, datos[..bytes]);

        Assert.Equal(ruta, Tagging.GuardarCaratula(imagen, carpeta));

        Assert.Equal(datos, File.ReadAllBytes(ruta));
    }
}
