using Etiquetador.App.Services;

namespace Etiquetador.Tests;

/// <summary>
/// Apertura de audio multiplataforma (pestaña Volumen).
///
/// NAudio decodifica MP3 con codecs de Windows: compila en macOS y revienta al ejecutarse. La
/// salida es NLayer, un decodificador en C# puro, PERO solo fuera de Windows: alli el codec del
/// sistema es el que produjo las 6.629 medidas que el usuario ya tiene guardadas, y entre
/// decodificadores el pico puede moverse medio decibelio.
/// </summary>
public class AudioSamplesTests
{
    // Un MP3 minimo de verdad: lo que importa es que se ABRA con el camino de esta plataforma.
    [Fact]
    public void Un_mp3_se_abre_en_cualquier_sistema()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3);

            var reader = AudioSamples.Abrir(mp3, out var recurso);
            using (recurso)
            {
                Assert.NotNull(reader.WaveFormat);
                Assert.True(reader.WaveFormat.SampleRate > 0);
                Assert.InRange(reader.WaveFormat.Channels, 1, 2);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Fuera de Windows, un formato que no sabemos decodificar tiene que decirlo claramente en vez de
    // fallar con un error del sistema que no explica nada.
    [Fact]
    public void Lo_que_no_se_puede_leer_se_dice_claro()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var flac = Path.Combine(dir, "a.flac");
            File.WriteAllBytes(flac, new byte[] { 0x66, 0x4C, 0x61, 0x43, 0, 0, 0, 0 });

            var ex = Record.Exception(() => AudioSamples.Abrir(flac, out _));

            // En Windows lo intenta el codec del sistema (falle o no); fuera, se avisa explicitamente.
            if (!OperatingSystem.IsWindows())
            {
                Assert.IsType<NotSupportedException>(ex);
                Assert.Contains("MP3", ex!.Message);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // golpes_vbr.mp3: 2 s sintéticos de bombo y ruido en LAME V2 mono, con el pico en −9,0 dB (0,356).
    // Sus golpes llevan una ganancia distinta en cada ventana del bloque corto, y NLayer los
    // decodificaba con un pico de +11,4 dB (3,7), que Volumen tomaba por falta de margen.
    [Fact]
    public void Un_mp3_con_golpes_no_gana_picos_que_no_tiene()
    {
        using var s = AudioSamples.AbrirComoWaveStream(Path.Combine(AppContext.BaseDirectory, "Fixtures", "golpes_vbr.mp3"));
        var muestras = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(s);
        var buf = new float[44100];
        float pico = 0;
        int n;
        while ((n = muestras.Read(buf, 0, buf.Length)) > 0)
            for (var i = 0; i < n; i++) pico = Math.Max(pico, Math.Abs(buf[i]));

        Assert.InRange(pico, 0.35, 0.36);
    }

    // En Windows manda el codec del sistema: es lo que garantiza que las medidas ya guardadas y las
    // nuevas signifiquen lo mismo. Si alguien cambia eso, esta prueba lo canta.
    [WindowsFact]
    public void En_windows_se_usa_el_codec_del_sistema()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3);

            var reader = AudioSamples.Abrir(mp3, out var recurso);
            using (recurso)
                Assert.IsType<NAudio.Wave.AudioFileReader>(reader);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Un WAV con cabecera WAVE_FORMAT_EXTENSIBLE (la que escribe ffmpeg en 24 bits, por ejemplo).</summary>
    private static void EscribirWavExtensible(string ruta, short tipo, int bits, int fs, byte[] datos)
    {
        using var w = new BinaryWriter(File.Create(ruta));
        var bloque = 2 * bits / 8;
        w.Write("RIFF"u8); w.Write(60 + datos.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(40);
        w.Write(unchecked((short)0xFFFE)); w.Write((short)2); w.Write(fs); w.Write(fs * bloque); w.Write((short)bloque); w.Write((short)bits);
        w.Write((short)22); w.Write((short)bits); w.Write(3);
        w.Write(tipo); w.Write(new byte[] { 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 });
        w.Write("data"u8); w.Write(datos.Length); w.Write(datos);
    }

    // Antes daban «NoDriver calling acmFormatSuggest» en Windows y «Unsupported source encoding» en
    // macOS: Volumen los dejaba fuera de la tabla y Calidad los contaba como ilegibles.
    [Theory]
    [InlineData(1, 16, 96000)]
    [InlineData(1, 24, 44100)]
    [InlineData(1, 32, 44100)]
    [InlineData(3, 32, 48000)]
    public void Un_wav_con_cabecera_extensible_se_mide_y_se_suelta(short tipo, int bits, int fs)
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            // 0 y, desde la mitad, 0,5 en los dos canales.
            const int tramas = 1000;
            var medio = tipo == 3 ? BitConverter.GetBytes(0.5f) : BitConverter.GetBytes(1 << 30)[^(bits / 8)..];
            var datos = new byte[tramas * 2 * medio.Length];
            for (var i = tramas; i < tramas * 2; i++) medio.CopyTo(datos, i * medio.Length);
            var wav = Path.Combine(dir, "a.wav");
            EscribirWavExtensible(wav, tipo, bits, fs, datos);

            var muestras = AudioSamples.Abrir(wav, out var recurso);
            using (recurso)
            {
                Assert.Equal((fs, 2), (muestras.WaveFormat.SampleRate, muestras.WaveFormat.Channels));
                var x = new float[tramas * 2 + 10];
                Assert.Equal(tramas * 2, muestras.Read(x, 0, x.Length));
                Assert.Equal(0f, x[tramas - 1]);
                Assert.Equal(0.5f, x[tramas], 4);
                Assert.Equal(0.5f, x[tramas * 2 - 1], 4);

                // Calidad salta a cada tramo antes de leerlo.
                var flujo = Assert.IsAssignableFrom<NAudio.Wave.WaveStream>(recurso);
                flujo.Position = flujo.Length / 2;
                Assert.Equal(tramas, muestras.Read(x, 0, x.Length));
                Assert.Equal(0.5f, x[0], 4);
            }
            using (File.Open(wav, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }   // no se queda abierto
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Un_wav_extensible_comprimido_se_rechaza_con_un_texto_claro_y_se_suelta()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var wav = Path.Combine(dir, "a.wav");
            EscribirWavExtensible(wav, tipo: 7, bits: 8, fs: 44100, new byte[100]);   // 7 = mu-law

            var e = Assert.Throws<NotSupportedException>(() => AudioSamples.Abrir(wav, out _));

            Assert.Contains("conviértelo a WAV sin comprimir", e.Message);
            using (File.Open(wav, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // El recorte acotado es lo que se envía a identificar. Que respete los segundos pedidos no es
    // un detalle: manda el tamaño de cada envío, y el servicio rechaza lo que pase de 10 MB.
    [Fact]
    public void El_recorte_acotado_no_se_pasa_de_los_segundos_pedidos()
    {
        var dir = Mp3Fixture.NewTempDir();
        string? tmp = null;
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3, frames: 200);

            using (var entero = AudioSamples.AbrirComoWaveStream(mp3))
                Assert.True(entero.TotalTime.TotalSeconds > 2, "el fixture tiene que dar para recortar");

            tmp = AudioSamples.EscribirRecorteWav(mp3, inicioFraccion: 0.30, segundos: 1.0).Ruta;

            using var salida = new NAudio.Wave.WaveFileReader(tmp);
            Assert.InRange(salida.TotalTime.TotalSeconds, 0.5, 1.05);
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // Sin tope se copia hasta el final: es lo que necesita la vista previa, y lo que hacía antes.
    [Fact]
    public void Sin_tope_el_recorte_llega_hasta_el_final()
    {
        var dir = Mp3Fixture.NewTempDir();
        string? tmp = null;
        try
        {
            var mp3 = Path.Combine(dir, "a.mp3");
            Mp3Fixture.WriteMinMp3(mp3, frames: 120);

            double total;
            using (var entero = AudioSamples.AbrirComoWaveStream(mp3)) total = entero.TotalTime.TotalSeconds;

            tmp = AudioSamples.EscribirRecorteWav(mp3, inicioFraccion: 0.25, segundos: null).Ruta;

            using var salida = new NAudio.Wave.WaveFileReader(tmp);
            // Aproximadamente el 75 % restante; el salto en un MP3 redondea a tramas.
            Assert.InRange(salida.TotalTime.TotalSeconds, total * 0.5, total * 0.85);
        }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { } }
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
