using System.Diagnostics;
using Etiquetador.App.Services;
using Etiquetador.Core;
using NAudio.Wave;

namespace Etiquetador.Tests;

/// <summary>
/// FLAC, M4A y AAC en macOS: se convierten a un WAV temporal con `afconvert`, que viene con el sistema.
/// Antes no se podían medir ni escuchar, y al escucharlos el botón se apagaba sin decir nada.
///
/// El camino se ejercita en cualquier sistema cambiando `afconvert` por un programa que copia un WAV ya
/// preparado; con el de verdad, solo en macOS. tono.flac y tono.m4a son 1 s de 441 Hz a −6,0 dB (en el
/// AAC de 32 kbps el pico sube a −2,9 al arrancar).
/// </summary>
public class AudioConvertidoMacTests
{
    private static string Muestra(string nombre) => Path.Combine(AppContext.BaseDirectory, "Fixtures", nombre);

    /// <summary>Un «afconvert» que copia <paramref name="wav"/>. <paramref name="destino"/> recibe dónde se le ha pedido.</summary>
    private static Func<string, string, ProcessStartInfo> Copia(string wav, Action<string> destino)
        => (_, tmp) =>
        {
            destino(tmp);
            return OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe") { Arguments = $"/c copy /y \"{wav}\" \"{tmp}\"" }
                : new ProcessStartInfo("/bin/cp") { ArgumentList = { wav, tmp } };
        };

    [Fact]
    public void Lo_convertido_se_lee_entero_y_el_temporal_se_borra()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var wav = Path.Combine(dir, "convertido.wav");
            using (var w = new WaveFileWriter(wav, new WaveFormat(8000, 16, 1)))
                for (var i = 0; i < 8000; i++) w.WriteSample(i < 4000 ? 0f : 0.5f);
            var tmp = "";

            using (var s = AudioSamples.AbrirComoWaveStream(Muestra("tono.flac"), Copia(wav, t => tmp = t), default))
            {
                Assert.Equal(1.0, s.TotalTime.TotalSeconds, 3);
                s.CurrentTime = TimeSpan.FromSeconds(0.5);   // Calidad y la vista previa empiezan a mitad
                var x = new float[8000];
                Assert.Equal(4000, s.ToSampleProvider().Read(x, 0, x.Length));
                Assert.Equal(0.5f, x[0], 3);
            }

            Assert.NotEqual("", tmp);
            Assert.False(File.Exists(tmp), "queda el WAV temporal de la conversión");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Un archivo dañado: el programa termina con error y puede haber dejado algo escrito.
    [Fact]
    public void Si_la_conversion_falla_se_dice_claro_y_no_queda_el_temporal()
    {
        var tmp = "";
        var e = Assert.Throws<NotSupportedException>(() => AudioSamples.AbrirComoWaveStream(Muestra("tono.m4a"), (_, t) =>
        {
            File.WriteAllText(tmp = t, "a medias");
            return OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe") { Arguments = "/c exit 1" }
                : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "exit 1" } };
        }, default));

        Assert.Contains(".m4a: está dañado", e.Message);
        Assert.False(File.Exists(tmp));
    }

    [Fact]
    public void Cancelar_detiene_la_conversion_y_no_deja_el_temporal()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var tmp = "";
            var programa = new ProgramaQueEspera(dir, "conversion");
            using var cts = new CancellationTokenSource();

            Assert.ThrowsAny<OperationCanceledException>(() => AudioSamples.AbrirComoWaveStream(Muestra("tono.flac"), (_, t) =>
            {
                File.WriteAllText(tmp = t, "a medias");
                cts.Cancel();   // el usuario cancela con la conversión en marcha
                return programa.Arranque();
            }, cts.Token));

            Assert.NotEqual("", tmp);
            Assert.False(File.Exists(tmp));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Lo que macOS tampoco sabe leer ni se intenta: se dice qué formatos se admiten.
    [Fact]
    public void Un_formato_que_no_se_admite_no_lanza_ninguna_conversion()
    {
        var e = Assert.Throws<NotSupportedException>(
            () => AudioSamples.AbrirComoWaveStream("tema.ogg", (_, _) => throw new InvalidOperationException("no debía convertir"), default));

        Assert.Equal("En este sistema solo se pueden leer archivos MP3, WAV, AIFF, FLAC, M4A y AAC (este es .ogg).", e.Message);
    }

    // Con el afconvert de verdad: lo que se mide y se escucha en un Mac.
    [MacFact]
    public void En_macos_un_flac_y_un_m4a_se_miden_y_se_recortan()
    {
        foreach (var nombre in new[] { "tono.flac", "tono.m4a" })
        {
            var tmp = "";
            using (var s = AudioSamples.AbrirComoWaveStream(Muestra(nombre), (o, t) => AudioSamples.Afconvert(o, tmp = t), default))
            {
                Assert.Equal((44100, 1, 16), (s.WaveFormat.SampleRate, s.WaveFormat.Channels, s.WaveFormat.BitsPerSample));
                Assert.InRange(s.TotalTime.TotalSeconds, 0.95, 1.1);
            }
            Assert.False(File.Exists(tmp));

            var dir = Mp3Fixture.NewTempDir();
            try
            {
                var m = new LoudnessScanner(Path.Combine(dir, "sonoridad.json")).Measure(Muestra(nombre));
                Assert.NotNull(m);
                Assert.InRange(m!.Value.PeakDb, -6.5, -1.5);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }

            var recorte = AudioPreview.EscribirRecorte(Muestra(nombre));
            try
            {
                using var wav = new WaveFileReader(recorte);
                Assert.InRange(wav.TotalTime.TotalSeconds, 0.6, 0.9);
            }
            finally { try { File.Delete(recorte); } catch { } }
        }
    }

    // ---------- La vista previa lo dice ----------

    [Fact]
    public void Escuchar_un_formato_que_no_se_admite_en_macos_lo_dice()
    {
        using var preview = new AudioPreview(caminoMac: true, reproductor: _ => throw new InvalidOperationException("no debía sonar"));

        var e = Assert.Throws<NotSupportedException>(() => preview.Toggle(Path.Combine("musica", "tema.wma")));

        Assert.Contains("solo se pueden leer archivos MP3", e.Message);
        Assert.Null(preview.CurrentPath);
        Assert.False(preview.IsPlaying);
    }

    // Un archivo dañado se descubre ya decodificando, en otro hilo: queda el motivo en el registro.
    [Fact]
    public async Task Si_un_archivo_danado_no_se_puede_escuchar_queda_en_el_registro()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var roto = Path.Combine(dir, "roto.wav");
            File.WriteAllText(roto, "esto no es un WAV");
            var log = new Logger();
            var anotado = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            log.OnLog += x => anotado.TrySetResult(x.Message);
            using var preview = new AudioPreview(caminoMac: true, reproductor: null, log);

            preview.Toggle(roto);

            Assert.StartsWith("No se pudo reproducir 'roto.wav': ", await anotado.Task.WaitAsync(TimeSpan.FromMinutes(1)));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------- Volumen dice cuántas faltan y por qué ----------

    [Fact]
    public void El_analisis_de_volumen_dice_cuantas_no_ha_podido_medir()
    {
        var texto = Etiquetador.App.ViewModels.AjusteVolumenSeleccion.TextoSinMedir;
        Assert.Equal("", texto(0, 0));
        Assert.StartsWith(" 1 no se ha podido medir: está en silencio", texto(1, 0));
        Assert.StartsWith(" 5 no se han podido medir: están en silencio", texto(5, 0));
        Assert.Equal(" En este sistema solo se miden archivos MP3, WAV, AIFF, FLAC, M4A y AAC: 1 archivo de otro formato queda sin medir.", texto(0, 1));
        Assert.EndsWith(": 3 archivos de otros formatos quedan sin medir.", texto(2, 3));
    }
}
