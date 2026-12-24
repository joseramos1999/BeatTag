using System.Text.Json;
using Etiquetador.Core;
using Etiquetador.Core.Analysis;
using Etiquetador.Core.Copias;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Un deshacer que no llega al final, porque se cancela o porque se corta de golpe (cierre de
/// Windows, cuelgue, apagón): repetirlo termina lo que faltaba y no vuelve a tocar lo ya devuelto.
///
/// Reproducido con 60 MP3 bajados 4,5 dB y el proceso terminado a mitad: el siguiente «Deshacer
/// última» dejaba 27 canciones 4,5 dB por encima del original y decía «60 revertidos, 0 errores».
/// </summary>
public class DeshacerCortadoTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly AppPaths _paths;

    public DeshacerCortadoTests()
    {
        _paths = new AppPaths(Path.Combine(_dir, "datos"));
        Directory.CreateDirectory(_paths.UndoDir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Manifiesto(string nombre) => Path.Combine(_paths.UndoDir, nombre);

    /// <summary>Un MP3 bajado <paramref name="pasos"/> pasos como en Volumen, sus bytes de antes y su registro.</summary>
    private (string Ruta, byte[] Original, UndoRecord Registro) Bajado(string nombre, int pasos = 3)
    {
        var ruta = Path.Combine(_dir, nombre);
        File.WriteAllBytes(ruta, Mp3GainSintetico.Tramas(10, _ => 150));
        var original = File.ReadAllBytes(ruta);
        Assert.True(Mp3Gain.Apply(ruta, -pasos).Ok);
        Assert.NotEqual(original, File.ReadAllBytes(ruta));
        return (ruta, original, new UndoRecord
        {
            OrigPath = ruta, FinalPath = ruta, GananciaAnotada = true,
            Fields = new() { [UndoEngine.VolumeField] = FieldChange.Num((uint)pasos, 0) },
        });
    }

    private static void Escribir(string manifiesto, IEnumerable<UndoRecord> registros)
        => File.WriteAllText(manifiesto, string.Concat(registros.Select(r => JsonSerializer.Serialize(r) + "\n")));

    /// <summary>
    /// Deshace y se queda con el disco tal como está tras el archivo número <paramref name="tras"/>:
    /// es lo que se encuentra la aplicación al volver a abrirse si el proceso muere justo ahí.
    /// </summary>
    private void DeshacerYCortar(int tras, Func<UndoEngine, UndoResult>? deshacer = null)
    {
        var foto = new Dictionary<string, byte[]>();
        var hechos = 0;
        var undo = new UndoEngine(_paths);
        undo.AlDeshacer = _ =>
        {
            if (++hechos != tras) return;
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) foto[f] = File.ReadAllBytes(f);
        };
        (deshacer ?? (u => u.UndoLastRun()))(undo);
        Assert.NotEmpty(foto);
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.Delete(f);
        foreach (var (f, datos) in foto) File.WriteAllBytes(f, datos);
    }

    private string[] Hechas() => Directory.GetFiles(_paths.UndoDir, "*.hechas");

    /// <summary>El corte, un instante antes: la última canción ya estaba cambiada y aún no se había anotado.</summary>
    private void SinLaUltimaAnotacion()
    {
        var hechas = Assert.Single(Hechas());
        File.WriteAllLines(hechas, File.ReadAllLines(hechas)[..^1]);
    }

    [Fact]
    public void Tras_un_corte_repetir_no_devuelve_el_volumen_dos_veces()
    {
        var temas = Enumerable.Range(1, 5).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        Escribir(Manifiesto("run_20261009_210831.jsonl"), temas.Select(t => t.Registro));

        DeshacerYCortar(tras: 3);
        Assert.Equal(3, temas.Count(t => t.Original.SequenceEqual(File.ReadAllBytes(t.Ruta))));

        // La sonoridad solo se descuenta de lo que se devuelve ahora: lo otro ya se descontó.
        var pasos = 0;
        var res = new UndoEngine(_paths) { AlDeshacer = a => pasos += a.PasosVolumen }.UndoLastRun();

        foreach (var t in temas) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
        Assert.Equal((5, 0, true, ""), (res.Reverted, res.Errors, res.Clean, res.Aviso));
        Assert.Equal(1 + 2, pasos);
        Assert.Empty(Hechas());
        Assert.True(new UndoEngine(_paths).UndoLastRun().None);
    }

    // El corte con una canción a medias, antes o después de sustituirla. Aunque entre medias se le
    // escriban etiquetas y se deshaga otra parte, se sabe si llegó a cambiarse.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Un_corte_con_una_cancion_a_medias_no_repite_ni_olvida_su_volumen(bool llegoACambiar)
    {
        var temas = Enumerable.Range(1, 5).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, temas.Select(t => t.Registro));
        var (ruta, original, _) = temas[4];   // la primera que se deshace
        var bajada = File.ReadAllBytes(ruta);
        DeshacerYCortar(tras: 1);
        SinLaUltimaAnotacion();
        if (!llegoACambiar) File.WriteAllBytes(ruta, bajada);
        Mp3Fixture.SetTags(ruta, "Título puesto después", null, null);

        var undo = new UndoEngine(_paths);
        Assert.Equal(1, undo.DeshacerCambios(mf, new[] { UndoEngine.HuellaLinea(JsonSerializer.Serialize(temas[0].Registro)) }).Reverted);
        var res = undo.UndoLastRun();

        Assert.Equal((4, 0, true), (res.Reverted, res.Errors, res.Clean));
        Assert.True(File.ReadAllBytes(ruta).AsSpan().IndexOf(original) > 0, "el audio no ha vuelto a ser el original");
        Assert.Equal("Título puesto después", Mp3Fixture.GetTitle(ruta));
        foreach (var t in temas.Where(t => t.Ruta != ruta)) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
        Assert.Empty(Hechas());
    }

    // Todo devuelto, pero el historial no se deja reescribir (aquí, porque hay una carpeta con su
    // nombre): pedir que se repita solo vale si repetir no cambia el volumen otra vez.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_el_historial_no_se_reescribe_solo_pide_repetir_cuando_es_seguro(bool sePuedeAnotar)
    {
        var temas = Enumerable.Range(1, 3).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, temas.Select(t => t.Registro));
        var texto = File.ReadAllText(mf);
        if (!sePuedeAnotar) Directory.CreateDirectory(UndoEngine.RutaHechas(mf));
        var undo = new UndoEngine(_paths);
        undo.AlDeshacer = _ => { File.Delete(mf); Directory.CreateDirectory(mf); undo.AlDeshacer = null; };

        var res = undo.UndoLastRun();

        Assert.Equal(3, res.Reverted);
        Assert.Contains(sePuedeAnotar ? "Vuelve a deshacer esa ejecución" : "NO la vuelvas a deshacer", res.Aviso);
        if (!sePuedeAnotar) return;

        Directory.Delete(mf);
        File.WriteAllText(mf, texto);
        res = undo.UndoLastRun();
        Assert.Equal((3, ""), (res.Reverted, res.Aviso));
        foreach (var t in temas) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
        Assert.Empty(Hechas());
    }

    // Elegir en el historial solo una parte tras el corte no puede olvidar lo ya devuelto del resto.
    [Fact]
    public void Tras_un_corte_se_puede_deshacer_por_partes_sin_repetir_el_volumen()
    {
        var temas = Enumerable.Range(1, 5).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, temas.Select(t => t.Registro));
        DeshacerYCortar(tras: 3);   // del último al primero: devueltos el 5, el 4 y el 3

        var undo = new UndoEngine(_paths);
        string Huella(int i) => UndoEngine.HuellaLinea(JsonSerializer.Serialize(temas[i].Registro));
        Assert.Equal(1, undo.DeshacerCambios(mf, new[] { Huella(0) }).Reverted);
        Assert.NotEmpty(Hechas());   // el 3, el 4 y el 5 siguen pendientes y ya están devueltos
        Assert.Equal(1, undo.DeshacerCambios(mf, new[] { Huella(4) }).Reverted);
        Assert.Equal(3, undo.UndoLastRun().Reverted);

        foreach (var t in temas) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
        Assert.Empty(Hechas());
    }

    // Al deshacer una ejecución anterior, las líneas de la posterior cambian de ruta para seguir a su
    // archivo: lo ya devuelto de ellas, o a medias, se tiene que seguir reconociendo.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lo_ya_devuelto_se_reconoce_aunque_el_archivo_cambie_de_nombre_entre_medias(bool aMedias)
    {
        var (final, original, volumen) = Bajado("Rosalia - Despecha.mp3");
        var antes = Path.Combine(_dir, "descarga01.mp3");
        var renombrado = Manifiesto("run_20261001_100000.jsonl");
        Escribir(renombrado, new[] { new UndoRecord { OrigPath = antes, FinalPath = final, Renamed = true } });
        var otra = Bajado("Otra.mp3");
        Escribir(Manifiesto("run_20261002_100000.jsonl"), new[] { otra.Registro, volumen });
        DeshacerYCortar(tras: 1);
        if (aMedias) SinLaUltimaAnotacion();

        var undo = new UndoEngine(_paths);
        Assert.Equal(1, undo.DeshacerCambios(renombrado, null).Reverted);
        Assert.Equal(2, undo.UndoLastRun().Reverted);

        Assert.Equal(original, File.ReadAllBytes(antes));
        Assert.Equal(otra.Original, File.ReadAllBytes(otra.Ruta));
        Assert.Empty(Hechas());
    }

    // Y también si el renombrado va en la misma ejecución y se deshace antes, él solo.
    [Fact]
    public void Lo_ya_devuelto_se_reconoce_aunque_su_linea_cambie_de_ruta_en_la_misma_ejecucion()
    {
        var (final, original, volumen) = Bajado("Rosalia - Despecha.mp3");
        var antes = Path.Combine(_dir, "descarga01.mp3");
        var renombrado = new UndoRecord { OrigPath = antes, FinalPath = final, Renamed = true };
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, new[] { renombrado, volumen });
        DeshacerYCortar(tras: 1);   // del último al primero: el volumen, devuelto; el nombre, aún no

        var undo = new UndoEngine(_paths);
        Assert.Equal(1, undo.DeshacerCambios(mf, new[] { UndoEngine.HuellaLinea(JsonSerializer.Serialize(renombrado)) }).Reverted);
        Assert.Equal(1, undo.UndoLastRun().Reverted);

        Assert.Equal(original, File.ReadAllBytes(antes));
        Assert.Empty(Hechas());
    }

    // Mientras existe, la anotación no se confunde con una ejecución ni entra en las copias.
    [Fact]
    public void La_anotacion_no_se_toma_por_una_ejecucion()
    {
        var temas = new[] { Bajado("A.mp3"), Bajado("B.mp3") };
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, temas.Select(t => t.Registro));
        DeshacerYCortar(tras: 1);
        Assert.Single(Hechas());

        var undo = new UndoEngine(_paths);
        Assert.Equal(new[] { mf }, undo.ManifiestosPendientes());
        Assert.Equal(2, Assert.Single(new HistorialDeshacer(_paths.UndoDir).Listar()).Pendientes);
        Assert.Empty(RekordboxRelocator.ReadRenames(_paths.UndoDir));
        Assert.DoesNotContain(CopiaSeguridad.ArchivosAIncluir(_paths), a => a.Contains(".hechas"));

        Assert.True(undo.DarPorPerdidos(mf).Ok);
        Assert.Empty(Hechas());
    }

    // ------------------------------------------------------------------ Cancelar

    [Fact]
    public void Cancelar_deja_pendiente_lo_que_falta_y_repetir_lo_termina()
    {
        var temas = Enumerable.Range(1, 5).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        var mf = Manifiesto("run_20261009_210831.jsonl");
        Escribir(mf, temas.Select(t => t.Registro));

        using var cts = new CancellationTokenSource();
        var hechos = 0;
        var undo = new UndoEngine(_paths);
        undo.AlDeshacer = _ => { if (++hechos == 2) cts.Cancel(); };
        var res = undo.UndoLastRun(ct: cts.Token);

        Assert.Equal((2, 0, 3, false, false), (res.Reverted, res.Pendientes, res.SinProcesar, res.Clean, res.SinAvance));
        Assert.Equal("", res.Aviso);
        Assert.Equal(3, File.ReadAllLines(mf).Length);
        Assert.True(File.Exists(Manifiesto("run_20261009_210831.deshecho.jsonl")));
        Assert.Empty(Hechas());   // lo devuelto ya no está en el manifiesto: no hace falta recordarlo

        res = undo.UndoLastRun();
        Assert.Equal((3, 0, true), (res.Reverted, res.SinProcesar, res.Clean));
        foreach (var t in temas) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
    }

    // Cancelado antes de llegar a lo que devolvió la pasada que se cortó: la anotación tiene que seguir.
    [Fact]
    public void Cancelar_el_reintento_de_un_corte_no_olvida_lo_ya_devuelto()
    {
        var temas = Enumerable.Range(1, 4).Select(i => Bajado($"Tema {i}.mp3", i)).ToList();
        Escribir(Manifiesto("run_20261009_210831.jsonl"), temas.Select(t => t.Registro));
        DeshacerYCortar(tras: 2);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var undo = new UndoEngine(_paths);
        var res = undo.UndoLastRun(ct: cts.Token);
        Assert.Equal((0, 4, false), (res.Reverted, res.SinProcesar, res.SinAvance));
        Assert.Single(Hechas());

        Assert.Equal(4, undo.UndoLastRun().Reverted);
        foreach (var t in temas) Assert.Equal(t.Original, File.ReadAllBytes(t.Ruta));
    }
}
