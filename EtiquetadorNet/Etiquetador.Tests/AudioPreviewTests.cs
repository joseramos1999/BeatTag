using Etiquetador.App.Services;
using NAudio.Wave;

namespace Etiquetador.Tests;

/// <summary>
/// El recorte que prepara la vista previa fuera de Windows: decodificar desde el 25 % del tema y
/// escribirlo a un WAV temporal para que `afplay` lo reproduzca.
///
/// `afplay` en sí no se puede probar aquí -no existe fuera de macOS-, pero el recorte que le sirve
/// de entrada es lógica normal y corriente (decodificar + seek + escribir), y NLayer es C# puro:
/// se puede ejercitar en cualquier sistema, Windows incluido.
/// </summary>
public class AudioPreviewTests
{
    [Fact]
    public void El_recorte_produce_un_wav_valido()
    {
        var dir = Mp3Fixture.NewTempDir();
        string? tmp = null;
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3, frames: 60);

            using var origen = AudioSamples.AbrirComoWaveStream(mp3);
            var duracionTotal = origen.TotalTime;

            tmp = AudioPreview.EscribirRecorte(mp3);

            Assert.True(File.Exists(tmp));
            using var salida = new WaveFileReader(tmp);
            Assert.Equal(origen.WaveFormat.SampleRate, salida.WaveFormat.SampleRate);
            Assert.Equal(origen.WaveFormat.Channels, salida.WaveFormat.Channels);

            // Debe faltarle aproximadamente el primer 25%: el seek de un MP3 redondea a tramas, asi
            // que se admite un margen en vez de exigir el segundo exacto.
            var esperado = duracionTotal.TotalSeconds * 0.75;
            Assert.InRange(salida.TotalTime.TotalSeconds, 0, esperado + 0.5);
            Assert.True(salida.TotalTime.TotalSeconds > 0, "el recorte no puede quedar vacio");
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // Cada llamada tiene que ir a su propio archivo: dos vistas previas seguidas no pueden pisarse.
    [Fact]
    public void Cada_recorte_va_a_un_archivo_distinto()
    {
        var dir = Mp3Fixture.NewTempDir();
        string? a = null, b = null;
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3, frames: 40);

            a = AudioPreview.EscribirRecorte(mp3);
            b = AudioPreview.EscribirRecorte(mp3);

            Assert.NotEqual(a, b);
            Assert.True(File.Exists(a));
            Assert.True(File.Exists(b));
        }
        finally
        {
            foreach (var f in new[] { a, b }) if (f != null) { try { File.Delete(f); } catch { } }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // Cancelar a mitad de la decodificacion tiene que abortar, no dejar un WAV a medias sonando raro.
    [Fact]
    public void Cancelar_durante_la_decodificacion_aborta()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3, frames: 40);

            using var cts = new CancellationTokenSource();
            cts.Cancel();   // ya cancelado antes de empezar: el primer ThrowIfCancellationRequested debe saltar

            Assert.Throws<OperationCanceledException>(() => AudioPreview.EscribirRecorte(mp3, cts.Token));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Un formato que no se sabe leer falla con un mensaje claro, no con lo que sea que lance por
    // dentro el intento de abrirlo: lo intenta el decodificador del sistema (en macOS, afconvert) y,
    // si no puede, se dice eso.
    [Fact]
    public void Un_formato_no_soportado_falla_claro()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var flac = Path.Combine(dir, "a.flac");
            File.WriteAllBytes(flac, new byte[] { 0x66, 0x4C, 0x61, 0x43, 0, 0, 0, 0 });

            var ex = Assert.Throws<NotSupportedException>(() => AudioPreview.EscribirRecorte(flac));
            Assert.Contains("no ha podido decodificar este archivo .flac", ex.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------- La vista previa de Windows suelta el archivo ----------

    /// <summary>Una salida de audio que no suena: termina cuando se le dice, o falla al empezar.</summary>
    private sealed class SalidaFalsa(Exception? alEmpezar = null) : IWavePlayer
    {
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; }
        public WaveFormat OutputWaveFormat { get; private set; } = new();
        public void Init(IWaveProvider origen) => OutputWaveFormat = origen.WaveFormat;
        public void Play() { if (alEmpezar != null) throw alEmpezar; PlaybackState = PlaybackState.Playing; }
        public void Pause() { }
        public void Stop() => PlaybackState = PlaybackState.Stopped;
        public void Dispose() { }
        public void Terminar() { Stop(); PlaybackStopped?.Invoke(this, new StoppedEventArgs()); }
    }

    /// <summary>Un AIFF de 1 s: se abre sin códecs, así que vale en los dos sistemas.</summary>
    private static void ConAiff(Action<string> prueba)
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var aiff = Path.Combine(dir, "a.aif");
            using (var w = new AiffFileWriter(aiff, new WaveFormat(8000, 16, 1))) w.Write(new byte[16000], 0, 16000);
            prueba(aiff);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static void AsegurarLibre(string ruta)
    {
        using var _ = File.Open(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    // Antes, al terminar sola la canción, seguía abierta hasta la siguiente reproducción: otro programa
    // que quisiera escribir en ella la encontraba en uso.
    [Fact]
    public void Al_terminar_sola_la_cancion_se_suelta_el_archivo()
        => ConAiff(aiff =>
        {
            var salida = new SalidaFalsa();
            using var preview = new AudioPreview(caminoMac: false, reproductor: null, salida: () => salida);
            preview.Play(aiff);
            Assert.True(preview.IsPlaying);

            salida.Terminar();

            Assert.False(preview.IsPlaying);
            Assert.Null(preview.CurrentPath);
            AsegurarLibre(aiff);
        });

    // El aviso de una reproducción anterior no puede parar la que suena ahora.
    [Fact]
    public void El_final_de_la_anterior_no_para_la_que_suena()
        => ConAiff(aiff =>
        {
            var salidas = new Queue<SalidaFalsa>(new[] { new SalidaFalsa(), new SalidaFalsa() });
            var primera = salidas.Peek();
            using var preview = new AudioPreview(caminoMac: false, reproductor: null, salida: salidas.Dequeue);
            preview.Play(aiff);
            preview.Play(aiff);

            primera.Terminar();

            Assert.True(preview.IsPlaying);
            Assert.Equal(aiff, preview.CurrentPath);
        });

    // Sin dispositivo de audio: se dice, como siempre, y el archivo no se queda abierto.
    [Fact]
    public void Si_falla_la_salida_de_audio_se_dice_y_se_suelta_el_archivo()
        => ConAiff(aiff =>
        {
            var fallo = new InvalidOperationException("sin dispositivo de audio");
            using var preview = new AudioPreview(caminoMac: false, reproductor: null, salida: () => new SalidaFalsa(fallo));

            Assert.Same(fallo, Assert.Throws<InvalidOperationException>(() => preview.Toggle(aiff)));

            Assert.Null(preview.CurrentPath);
            AsegurarLibre(aiff);
        });
}
