using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using NAudio.Wave;
using NLayer.NAudioSupport;
using Etiquetador.Core;

namespace Etiquetador.App.Services;

/// <summary>
/// Abre un archivo de audio en cualquier sistema, para lo que haga falta con él: medir su
/// sonoridad (muestras float) o recortar un fragmento para reproducirlo (bytes PCM con posición).
///
/// El problema que resuelve: NAudio decodifica MP3 apoyándose en códecs de Windows (ACM/DMO y
/// MediaFoundation). Eso compila en macOS y revienta al ejecutarse, así que ni medir el volumen ni
/// escuchar un fragmento funcionarían allí.
///
/// La salida elegida es NLayer, un decodificador de MP3 escrito en C# puro que se enchufa a NAudio.
/// Frente a llamar a ffmpeg como proceso externo -que era la idea inicial- tiene dos ventajas que
/// pesan más que su menor cobertura de formatos: no hay nada que instalar (ffmpeg son unos 80 MB y
/// una instalación aparte en cada equipo), y la biblioteca a la que sirve esto es MP3 en su
/// práctica totalidad: 14.653 MP3 y 21 WAV en la del autor.
///
/// Reparto para medir (<see cref="Abrir"/>):
///   Windows        AudioFileReader, el códec del sistema. IGUAL QUE SIEMPRE, no se toca.
///   macOS  .mp3    NLayer, en C# puro.
///   macOS  .wav    WaveFileReader de NAudio, que ya era código gestionado.
///   los dos .aif(f) AiffFileReader de NAudio, también gestionado, y el lector propio para los AIFF-C
///                  de macOS (M15; ver <see cref="AbrirAiff"/>).
///   macOS  .flac, .m4a y .aac   afconvert, que viene con el sistema (ver <see cref="AbrirConvertido"/>).
///   macOS  resto   no soportado, y se dice claramente.
/// Para recortar (<see cref="AbrirComoWaveStream(string, CancellationToken)"/>), MP3, WAV y AIFF igual en
/// los dos sistemas, y el resto, en Windows, con Media Foundation.
///
/// No se pierde nada respecto a antes: en macOS no funcionaba NADA, y en Windows sigue funcionando
/// exactamente lo mismo, con el mismo decodificador y por tanto los mismos números. Verificado no
/// solo por lectura: comparado contra 60 MP3 reales de la biblioteca del autor, las medidas salen
/// bit a bit idénticas a las de antes del cambio.
/// </summary>
public static class AudioSamples
{
    /// <summary>
    /// Abre el archivo como muestras float de -1 a 1, para medir su sonoridad. Devuelve un recurso
    /// que hay que liberar. Lanza excepción si el formato no se puede decodificar en este sistema;
    /// quien llama ya la trata.
    /// </summary>
    public static ISampleProvider Abrir(string path, out IDisposable recurso, CancellationToken ct = default)
    {
        // En Windows NO se cambia nada. El decodificador del sistema es el que produjo las medidas
        // que el usuario ya tiene guardadas, y el margen de seguridad del ajuste de volumen está
        // calibrado contra ellas. Medido: entre los dos decodificadores el LUFS coincide (peor
        // diferencia 0,007 en 25 canciones reales), pero el pico puede moverse medio decibelio, y
        // eso basta para cambiar una decisión al filo. Esto es un port: en Windows, todo igual.
        // El AIFF va por el lector propio también en Windows (M15): AudioFileReader lo abre con el
        // mismo AiffFileReader de NAudio, pero rechaza los AIFF-C de macOS con un mensaje en inglés.
        // Para un AIFF sin comprimir las muestras salen idénticas por los dos caminos.
        // Y un WAV con cabecera extensible, porque AudioFileReader no lo abre (ver ConFormatoNormal).
        if (OperatingSystem.IsWindows() && !EsAiff(path) && !EsWavExtensible(path))
        {
            var win = new AudioFileReader(path);
            recurso = win;
            return win;
        }

        var stream = AbrirComoWaveStream(path, ct);
        recurso = stream;
        return Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            ? new Recortado(stream.ToSampleProvider())
            : stream.ToSampleProvider();
    }

    /// <summary>
    /// Abre el archivo como <see cref="WaveStream"/>: bytes PCM con posición (CurrentTime, Read),
    /// para lo que necesite saltar a un punto del archivo en vez de leerlo entero.
    ///
    /// MP3 y WAV van por el mismo camino en los dos sistemas, y a diferencia de <see cref="Abrir"/>
    /// eso no es un problema: aquí no se MIDE nada. Lo que sale de aquí se reproduce o se manda a
    /// identificar, y para ambas cosas da igual qué decodificador lo produjo.
    ///
    /// El resto de formatos (FLAC, M4A, AAC, WMA…) se abren en Windows con el decodificador del
    /// sistema, igual que ya hacía la vista previa. Antes se rechazaban en TODOS los sistemas con
    /// «Fuera de Windows solo se pueden leer MP3 y WAV», también en Windows: «Comprobar audio» daba
    /// por fallida cada canción de una biblioteca en FLAC o M4A, y con el motor de pago activo cada
    /// una se contaba como consulta de pago aunque no se enviara nada. En macOS, FLAC, M4A y AAC se
    /// convierten antes a WAV; <paramref name="ct"/> detiene esa conversión.
    /// </summary>
    public static WaveStream AbrirComoWaveStream(string path, CancellationToken ct = default)
        => AbrirComoWaveStream(path, OperatingSystem.IsWindows() ? null : Afconvert, ct);

    /// <param name="conversor">
    /// Cómo se convierte a WAV (origen, destino) lo que no se lee con código gestionado, o null para
    /// usar el decodificador de Windows. Aparte para probar el camino de macOS en cualquier sistema.
    /// </param>
    internal static WaveStream AbrirComoWaveStream(string path, Func<string, string, ProcessStartInfo>? conversor, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();

        if (ext == ".mp3")
            // El decodificador gestionado va como parámetro: sin él, NAudio buscaría el códec del
            // sistema y en macOS no hay ninguno.
            return new Mp3FileReaderBase(path, DescompresorMp3);

        if (ext == ".wav") return ConFormatoNormal(new WaveFileReader(path));

        // AIFF (M15, equipo catalogo_bandeja): el lector de NAudio es código gestionado y vale en los
        // dos sistemas. Media Foundation NO lo abre en Windows. MEDIDO con un AIFF de 16 bits:
        // 0xC00D36C4 («no se admite el tipo de secuencia de bytes»), y Comprobar audio lo daba por
        // «dañado o falta el códec».
        if (EsAiff(path)) return AbrirAiff(path);

        if (conversor == null && OperatingSystem.IsWindows()) return AbrirConMediaFoundation(path, ext);

        if (conversor != null && SeLeeFueraDeWindows(path)) return AbrirConvertido(path, ext, conversor, ct);

        throw new NotSupportedException(TextoNoSeLeeFueraDeWindows(path));
    }

    /// <summary>Los formatos de <see cref="SeLeeFueraDeWindows"/>, para los textos de la aplicación.</summary>
    internal const string FormatosFueraDeWindows = "MP3, WAV, AIFF, FLAC, M4A y AAC";

    internal static bool SeLeeFueraDeWindows(string path)
        => EsAiff(path) || Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".wav" or ".flac" or ".m4a" or ".aac";

    internal static string TextoNoSeLeeFueraDeWindows(string path)
        => $"En este sistema solo se pueden leer archivos {FormatosFueraDeWindows} (este es {Path.GetExtension(path).ToLowerInvariant()}).";

    /// <summary>La conversión de macOS: WAV de 16 bits, como decodifica Windows, con su frecuencia y sus canales.</summary>
    internal static ProcessStartInfo Afconvert(string origen, string destino)
        => new("afconvert") { ArgumentList = { "-f", "WAVE", "-d", "LEI16", origen, destino } };

    /// <summary>Tope para que una conversión colgada no pare el análisis. Convertir una canción lleva segundos.</summary>
    private static readonly TimeSpan PlazoConversion = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Convierte el archivo a un WAV temporal y lo abre. El temporal se borra nada más abrirlo (en
    /// macOS su contenido sigue disponible hasta cerrarlo), así que no queda ninguno pase lo que pase:
    /// ni al cancelar, ni si falla, ni si la aplicación se cierra a la fuerza mientras lo lee.
    /// </summary>
    private static WaveStream AbrirConvertido(string path, string ext, Func<string, string, ProcessStartInfo> conversor, CancellationToken ct)
    {
        using (File.OpenRead(path)) { }   // que falte o no se pueda leer se dice como en los demás formatos
        var tmp = Path.Combine(Path.GetTempPath(), "beattag_audio_" + Guid.NewGuid().ToString("N") + ".wav");
        FileStream? fs = null;
        try
        {
            var r = Fingerprint.EjecutarConLimiteAsync(conversor(path, tmp), PlazoConversion, ct).GetAwaiter().GetResult();
            if (r is not { Codigo: 0 })
                throw new NotSupportedException(r is { Colgado: true }
                    ? $"La lectura de este archivo {ext} se ha detenido porque tardaba demasiado."
                    : $"El sistema no ha podido decodificar este archivo {ext}: está dañado o su formato no se admite"
                      + (r?.Errores.Trim() is { Length: > 0 } detalle ? $" ({detalle})." : "."));
            fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return ConFormatoNormal(new WaveFileReader(fs), fs);
        }
        catch { fs?.Dispose(); throw; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>
    /// NLayer con su tabla de bloques cortos completa. En los golpes, un MP3 puede dar una ganancia propia
    /// a cada una de las tres ventanas del bloque («subblock_gain»), y NLayer busca de qué ventana es cada
    /// coeficiente en una tabla que solo rellena hasta la penúltima banda: a los agudos de la última les
    /// aplica siempre la de la primera ventana. El resultado son picos que no están en la canción. MEDIDO
    /// con LAME V2 y un pico real de −9,0 dB: NLayer daba +1,3; con la tabla completa sale el de ffmpeg de
    /// 11,025 a 48 kHz, en VBR y en CBR. A 8 kHz (voz) no basta: ahí quedan picos falsos por otro fallo. Y
    /// en algunos archivos NLayer sigue saltándose una trama de 26 ms. La 3.0.0 falla igual.
    /// Se rellena por reflexión porque NLayer no la expone; las bandas que ya rellenaba no cambian.
    /// </summary>
    private static IMp3FrameDecompressor DescompresorMp3(WaveFormat formato)
    {
        const BindingFlags privado = BindingFlags.Instance | BindingFlags.NonPublic;
        var descompresor = new Mp3FrameDecompressor(formato);
        var mpeg = typeof(Mp3FrameDecompressor).GetField("_decoder", privado)!.GetValue(descompresor)!;
        var capa3 = mpeg.GetType().GetField("_layerIIIDecoder", privado)!;
        var decodificador = Activator.CreateInstance(capa3.FieldType, nonPublic: true)!;
        var ventanas = (byte[])capa3.FieldType.GetField("_cbwLookupS", privado)!.GetValue(decodificador)!;

        // Dónde empieza la última banda corta en cada ventana (ISO 11172-3 y 13818-3, tabla B.8).
        var inicio = 3 * formato.SampleRate switch
        {
            44100 => 136,
            48000 => 126,
            32000 or 24000 => 180,
            8000 => 166,
            _ => 174,
        };
        var ancho = (ventanas.Length - inicio) / 3;
        for (var i = inicio; i < ventanas.Length; i++) ventanas[i] = (byte)((i - inicio) / ancho);

        capa3.SetValue(mpeg, decodificador);
        return descompresor;
    }

    /// <summary>
    /// Un WAV con la cabecera «extensible» (0xFFFE), con el formato normal al que equivale. La escriben
    /// ffmpeg y otros programas en 24 y 32 bits, y en 16 bits por encima de 48 kHz. El audio es el de
    /// siempre, pero NAudio no convierte ese formato: Volumen y Calidad no podían medir el archivo y
    /// solo lo decía el registro, en inglés. Los demás WAV se devuelven tal cual.
    /// </summary>
    /// <param name="wav">El WAV ya abierto.</param>
    /// <param name="archivo">Lo que haya que cerrar con él, si el lector no lo cierra solo.</param>
    private static WaveStream ConFormatoNormal(WaveFileReader wav, IDisposable? archivo = null)
    {
        var f = wav.WaveFormat;
        if (f.Encoding != WaveFormatEncoding.Extensible) return archivo == null ? wav : new FlujoWav(wav, f, archivo);

        // Tras los bits válidos (2 bytes) y la posición de los canales (4) va el GUID del formato de
        // verdad, que empieza por su número de siempre.
        var tipo = f is WaveFormatExtraData x ? (WaveFormatEncoding)BitConverter.ToUInt16(x.ExtraData, 6) : f.Encoding;
        if (tipo is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat)
            return new FlujoWav(wav, WaveFormat.CreateCustomFormat(tipo, f.SampleRate, f.Channels, f.AverageBytesPerSecond, f.BlockAlign, f.BitsPerSample), archivo);

        wav.Dispose();
        throw new NotSupportedException(
            "Este WAV está comprimido con un tipo que no se puede leer: conviértelo a WAV sin comprimir con tu programa de audio.");
    }

    private static bool EsWavExtensible(string path)
    {
        if (!Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var wav = new WaveFileReader(path);
            return wav.WaveFormat.Encoding == WaveFormatEncoding.Extensible;
        }
        catch { return false; }   // por qué no se puede abrir lo dice quien lo lee de verdad
    }

    /// <summary>El audio de un WAV con el formato que se le diga. RawSourceWaveStream no cierra lo que envuelve, y el archivo se quedaría abierto.</summary>
    private sealed class FlujoWav(WaveStream wav, WaveFormat formato, IDisposable? archivo) : RawSourceWaveStream(wav, formato)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) { wav.Dispose(); archivo?.Dispose(); }
            base.Dispose(disposing);
        }
    }

    /// <summary>¿Es un AIFF (.aif o .aiff)? Se abre con el lector de NAudio en los dos sistemas (M15).</summary>
    internal static bool EsAiff(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".aif" or ".aiff";

    // ---- AIFF-C (revisión de M15, equipo catalogo_bandeja) ----
    //
    // El AiffFileReader de NAudio solo admite el AIFF clásico y el AIFF-C sin compresión («NONE»).
    // Con cualquier otro tipo lanza «Compressed AIFC is not supported.», en inglés, y ese texto llegaba
    // tal cual a «Comprobar audio» y a la vista previa. Los .aif que exporta macOS (QuickTime, Música,
    // Core Audio) suelen ser AIFF-C «sowt»: no es compresión, es el mismo PCM con los bytes en el orden
    // de los procesadores Intel. Se leen aquí, con los otros tipos sin pérdida de Apple; el resto
    // (ulaw, ima4…, compresión con pérdida, raros en música para DJ) se rechaza con un texto claro.

    /// <summary>
    /// Lee la cabecera de un AIFF o AIFF-C, o null si no lo es o le falta el COMM o el SSND. La lectura
    /// está en Core (<see cref="LectorAiff"/>) porque el escáner también la usa: TagLib no abre los AIFF-C.
    /// </summary>
    internal static CabeceraAiff? LeerCabeceraAiff(Stream s) => LectorAiff.LeerCabecera(s);

    /// <summary>
    /// Abre un AIFF. El clásico y el AIFF-C sin compresión, con el lector de NAudio; los AIFF-C sin
    /// pérdida de Apple («sowt», «twos», «in24», «in32», «fl32»), con <see cref="LectorAifc"/>. Lo que
    /// no se puede leer se dice en un texto claro, como con Media Foundation.
    /// </summary>
    internal static WaveStream AbrirAiff(string path)
    {
        CabeceraAiff? cabecera;
        using (var fs = File.OpenRead(path)) cabecera = LeerCabeceraAiff(fs);

        if (cabecera is { EsAifc: true } c && !c.Compresion.Equals("NONE", StringComparison.OrdinalIgnoreCase))
        {
            var formato = FormatoAifc(c);
            if (formato == null) throw new NotSupportedException(TextoAifcNoAdmitido(c.Compresion));
            return new LectorAifc(path, c, formato.Value.Formato, formato.Value.Invertir);
        }

        try { return new AiffFileReader(path); }
        catch (Exception e) when (e is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException)
        {
            throw new NotSupportedException(
                $"No se ha podido leer este archivo AIFF: está dañado o su formato no se admite ({e.Message.Trim()}).", e);
        }
    }

    /// <summary>
    /// El formato de las muestras de un AIFF-C que se sabe leer, y si hay que darles la vuelta a los
    /// bytes (AIFF guarda big-endian; WAV y NAudio esperan little-endian). Null si no se sabe.
    /// </summary>
    internal static (WaveFormat Formato, bool Invertir)? FormatoAifc(CabeceraAiff c)
    {
        // El tamaño de cada muestra se redondea al byte, como lo guarda AIFF (20 bits ocupan 3 bytes,
        // alineados a la izquierda, así que se pueden leer como 24).
        var bits = (c.Bits + 7) / 8 * 8;
        switch (c.Compresion)
        {
            case "sowt" when bits is 8 or 16 or 24 or 32:
                return (new WaveFormat(c.Frecuencia, bits, c.Canales), false);
            case "twos" or "in24" or "in32" when bits is 8 or 16 or 24 or 32:
                return (new WaveFormat(c.Frecuencia, bits, c.Canales), true);
            case "fl32" or "FL32" when bits == 32:
                return (WaveFormat.CreateIeeeFloatWaveFormat(c.Frecuencia, c.Canales), true);
            default:
                return null;
        }
    }

    internal static string TextoAifcNoAdmitido(string compresion)
        => $"Este AIFF está comprimido con «{compresion.Trim()}», un tipo que no se puede leer. Se leen el AIFF sin comprimir y "
         + "los AIFF-C sin pérdida de Apple; conviértelo a AIFF o WAV sin comprimir con tu programa de audio.";

    /// <summary>
    /// Lee las muestras de un AIFF-C sin pérdida directamente del bloque SSND, dando la vuelta a los
    /// bytes cuando hace falta. Admite saltar a cualquier punto (la vista previa empieza al 25 %).
    /// </summary>
    internal sealed class LectorAifc : WaveStream
    {
        private readonly FileStream _fs;
        private readonly long _inicio;
        private readonly long _longitud;
        private readonly int _bytesMuestra;
        private readonly bool _invertir;
        private readonly bool _ochoBits;
        private long _posicion;

        public LectorAifc(string path, CabeceraAiff c, WaveFormat formato, bool invertir)
        {
            _fs = File.OpenRead(path);
            WaveFormat = formato;
            _inicio = c.InicioDatos;
            _bytesMuestra = Math.Max(1, formato.BitsPerSample / 8);
            // Solo muestras enteras y tramas completas: un archivo cortado no puede desalinear los canales.
            _longitud = c.LongitudDatos - c.LongitudDatos % Math.Max(1, formato.BlockAlign);
            _invertir = invertir && _bytesMuestra > 1;
            // AIFF guarda 8 bits con signo y WAV sin signo.
            _ochoBits = formato.Encoding == WaveFormatEncoding.Pcm && formato.BitsPerSample == 8;
        }

        public override WaveFormat WaveFormat { get; }
        public override long Length => _longitud;

        public override long Position
        {
            get => _posicion;
            set
            {
                var v = Math.Clamp(value, 0, _longitud);
                _posicion = v - v % Math.Max(1, WaveFormat.BlockAlign);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count - count % _bytesMuestra, _longitud - _posicion);
            if (n <= 0) return 0;
            _fs.Position = _inicio + _posicion;
            var leidos = 0;
            while (leidos < n)
            {
                var r = _fs.Read(buffer, offset + leidos, n - leidos);
                if (r == 0) break;
                leidos += r;
            }
            leidos -= leidos % _bytesMuestra;
            if (_invertir)
                for (var i = offset; i < offset + leidos; i += _bytesMuestra)
                    Array.Reverse(buffer, i, _bytesMuestra);
            if (_ochoBits)
                for (var i = offset; i < offset + leidos; i++) buffer[i] ^= 0x80;
            _posicion += leidos;
            return leidos;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _fs.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Lo que se le da al reproductor de Windows (WaveOut). Un AIFF de 24 o 32 bits, o en coma
    /// flotante, se pasa a 16 bits: WaveOut no garantiza esos formatos con todos los controladores,
    /// y para escuchar si es la canción buena sobra con 16. Lo demás, tal cual.
    /// </summary>
    internal static IWaveProvider ParaReproducir(WaveStream s)
    {
        var f = s.WaveFormat;
        var tal = f.Encoding == WaveFormatEncoding.Pcm && f.BitsPerSample <= 16;
        return tal ? s : new NAudio.Wave.SampleProviders.SampleToWaveProvider16(s.ToSampleProvider());
    }

    /// <summary>
    /// El decodificador del sistema de Windows (Media Foundation), con un mensaje que se entienda
    /// si no sabe abrir el archivo: el error de origen es un código COM que no dice nada.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static WaveStream AbrirConMediaFoundation(string path, string ext)
    {
        try { return new MediaFoundationReader(path); }
        catch (Exception e) when (e is not FileNotFoundException and not DirectoryNotFoundException and not UnauthorizedAccessException)
        {
            throw new NotSupportedException(
                $"Windows no ha podido decodificar este archivo {ext}: está dañado o falta el códec en este equipo ({e.Message.Trim()}).", e);
        }
    }

    /// <summary>
    /// Un recorte ya escrito en disco, con la duración del tema del que salió.
    ///
    /// La duración del ORIGINAL va aquí porque quien identifica la necesita y ya no la tiene: al
    /// recibir solo la ruta de un WAV de 120 segundos, no hay forma de saber que venía de un tema
    /// de cinco minutos. Y AcoustID espera exactamente eso —comprobado ejecutando fpcalc: el campo
    /// «duration» que emite es siempre el del archivo entero, aunque solo analice los primeros
    /// segundos—, así que mandar la del recorte sería describir mal lo que se envía.
    /// </summary>
    public readonly record struct Recorte(string Ruta, double SegundosOriginal);

    /// <summary>
    /// Escribe un fragmento del audio a un WAV temporal. Quien llama es responsable de borrarlo.
    ///
    /// Lo usan dos cosas distintas y por eso vive aquí: la vista previa de macOS, que necesita un
    /// archivo porque «afplay» no sabe empezar a mitad de tema, y la identificación por audio, que
    /// tiene que enviar unos segundos a un servicio. Reunirlo evita que existan dos recortes con
    /// reglas ligeramente distintas.
    ///
    /// <paramref name="segundos"/> a null significa hasta el final del archivo.
    /// </summary>
    public static Recorte EscribirRecorteWav(string path, double inicioFraccion, double? segundos,
                                             CancellationToken ct = default)
    {
        using var stream = AbrirComoWaveStream(path, ct);
        var duracionOriginal = stream.TotalTime.TotalSeconds;
        try { stream.CurrentTime = TimeSpan.FromSeconds(duracionOriginal * inicioFraccion); } catch { }

        // Cuánto se deja escribir. Sin tope se copia el resto del archivo, que es lo que quiere la
        // vista previa; con tope, los bytes exactos de los segundos pedidos.
        var tope = segundos is double s
            ? (long)(s * stream.WaveFormat.AverageBytesPerSecond)
            : long.MaxValue;

        var tmp = Path.Combine(Path.GetTempPath(), "beattag_recorte_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using var writer = new WaveFileWriter(tmp, stream.WaveFormat);
            var buf = new byte[Math.Max(4096, stream.WaveFormat.AverageBytesPerSecond)];   // ~1s por lectura
            long escritos = 0;
            int n;
            while (escritos < tope && (n = stream.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                var cabe = (int)Math.Min(n, tope - escritos);
                writer.Write(buf, 0, cabe);
                escritos += cabe;
            }
        }
        catch
        {
            // Un recorte a medias no le sirve a nadie y encima queda ocupando disco.
            try { File.Delete(tmp); } catch { }
            throw;
        }
        return new Recorte(tmp, duracionOriginal);
    }

    /// <summary>
    /// Recorta las muestras a ±1, como hacía el camino anterior.
    ///
    /// No es un capricho: el decodificador de Windows pasa por 16 bits y recorta ahí; NLayer
    /// entrega el float tal cual, y un MP3 muy alto puede salirse de la escala. Medido sobre 25
    /// canciones reales, el LUFS coincide (peor diferencia 0,067) pero el PICO no: donde el viejo
    /// decía -0,00 dB, el nuevo llegaba a +3,7 (con el fallo de NLayer que corrige
    /// <see cref="DescompresorMp3"/>, que entonces no se conocía, todavía dentro).
    ///
    /// El pico sin recortar es más fiel a lo que hay dentro del archivo, pero cambiar eso ahora
    /// tendría dos efectos malos: las 6.629 medidas ya guardadas quedarían mezcladas con otras de
    /// significado distinto, y el margen de seguridad del ajuste de volumen está calibrado contra
    /// los números de antes. Esto es un port: tiene que dar lo mismo en Windows y en macOS, no
    /// cambiar lo que se mide. Si algún día interesa el pico real, será una decisión aparte.
    /// </summary>
    private sealed class Recortado : ISampleProvider
    {
        private readonly ISampleProvider _origen;
        public Recortado(ISampleProvider origen) => _origen = origen;
        public WaveFormat WaveFormat => _origen.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var n = _origen.Read(buffer, offset, count);
            for (var i = offset; i < offset + n; i++) buffer[i] = Math.Clamp(buffer[i], -1f, 1f);
            return n;
        }
    }
}
