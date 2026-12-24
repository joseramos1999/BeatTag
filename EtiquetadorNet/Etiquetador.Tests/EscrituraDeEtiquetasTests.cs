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

    /// <summary>Un OGG o un Opus de verdad (0,3 s de silencio hechos con ffmpeg).</summary>
    private string Xiph(string extension)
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
