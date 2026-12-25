using System.Text;
using Etiquetador.Core;
using Etiquetador.Core.Dj;

namespace Etiquetador.Tests;

/// <summary>
/// La escritura de los archivos de datos. La carpeta está en Documentos, donde es normal que un
/// antivirus o un programa de sincronización tenga abierto un archivo justo cuando BeatTag lo guarda.
/// Que los datos se vuelquen a disco antes del intercambio no se puede probar aquí: haría falta un corte
/// de luz.
/// </summary>
public class EscrituraDeDatosTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Los tres que escriben datos: decisiones y cachés, lo del DJ y la configuración.</summary>
    private (string Archivo, Func<string> Guardar) Escritor(string cual)
    {
        var p = new AppPaths(_dir);
        return cual switch
        {
            "datos" => (p.AppliedPath, () => ArchivoDatos.Escribir(p.AppliedPath, "nuevo")),
            "dj" => (p.ColeccionesPath, () => ArchivoJson.Escribir(p.ColeccionesPath, "nuevo")),
            _ => (p.ConfigPath, () => new AppConfig { Theme = "nuevo" }.Save(p, out var e) ? "" : e),
        };
    }

    /// <summary>Guarda contando los intentos que han fallado; <paramref name="alFallar"/> se llama en cada uno.</summary>
    private static (string Error, List<int> Fallos) Contando(string archivo, Func<string> guardar, Action? alFallar = null)
    {
        var fallos = new List<int>();
        ArchivoJson.TrasIntentoFallido = (ruta, intento) =>
        {
            if (ruta != archivo) return;
            fallos.Add(intento);
            alFallar?.Invoke();
        };
        try { return (guardar(), fallos); }
        finally { ArchivoJson.TrasIntentoFallido = null; }
    }

    // Las huellas de audio tienen su propio guardado (se escriben sin montar antes el texto en memoria): si
    // coincidía con el cierre, se perdían horas de cálculo.
    [WindowsFact]
    public void Las_huellas_tambien_esperan_a_que_se_suelte_el_archivo()
    {
        var archivo = new AppPaths(_dir).FingerprintCachePath;
        var borrada = Path.Combine(_dir, "ya no está.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(archivo)!);
        File.WriteAllText(archivo, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { [borrada] = new { M = 1L, S = 1L, F = new[] { 1, 2, 3 } } }));
        var huellas = new Etiquetador.App.Services.FingerprintScanner(archivo, "");
        huellas.Get(borrada);   // la carga
        Assert.Equal(1, huellas.Podar(new HashSet<string>(), new[] { _dir }));
        using var lector = new FileStream(archivo, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var (_, fallos) = Contando(archivo, () => { huellas.Save(); return ""; }, lector.Dispose);

        Assert.Equal(new[] { 1 }, fallos);
        Assert.DoesNotContain("ya no", File.ReadAllText(archivo));
    }

    // El bloqueo se suelta tras el primer intento fallido, no tras una espera: no depende de la velocidad
    // de la máquina. En macOS los bloqueos de archivo son orientativos y el intercambio no falla.
    [WindowsTheory]
    [InlineData("datos")]
    [InlineData("dj")]
    [InlineData("config")]
    public void Si_otro_programa_esta_leyendo_el_archivo_se_espera_y_se_guarda(string cual)
    {
        var (archivo, guardar) = Escritor(cual);
        File.WriteAllText(archivo, "viejo");
        using var lector = new FileStream(archivo, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var (error, fallos) = Contando(archivo, guardar, lector.Dispose);

        Assert.Equal("", error);
        Assert.Equal(new[] { 1 }, fallos);
        Assert.Contains("nuevo", File.ReadAllText(archivo));
        Assert.False(File.Exists(archivo + ".tmp"));
    }

    [WindowsFact]
    public void Un_bloqueo_que_no_se_suelta_deja_el_archivo_como_estaba_y_dice_por_que()
    {
        var (archivo, guardar) = Escritor("datos");
        File.WriteAllText(archivo, "viejo");
        using (new FileStream(archivo, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var (error, fallos) = Contando(archivo, guardar);
            Assert.NotEqual("", error);
            Assert.Equal(new[] { 1, 2 }, fallos);   // tres intentos: el último ya no espera
        }
        Assert.Equal("viejo", File.ReadAllText(archivo));
        Assert.False(File.Exists(archivo + ".tmp"));
    }

    // Un archivo de solo lectura no se arregla esperando, y casi todo se guarda en el hilo de la interfaz.
    [WindowsFact]
    public void Un_archivo_de_solo_lectura_no_se_reintenta()
    {
        var (archivo, guardar) = Escritor("datos");
        File.WriteAllText(archivo, "viejo");
        File.SetAttributes(archivo, FileAttributes.ReadOnly);
        try
        {
            var (error, fallos) = Contando(archivo, guardar);
            Assert.NotEqual("", error);
            Assert.Empty(fallos);
        }
        finally { File.SetAttributes(archivo, FileAttributes.Normal); }
        Assert.Equal("viejo", File.ReadAllText(archivo));
    }

    // Cada uno conserva el formato que ya tiene en disco: las decisiones, las cachés y la configuración,
    // con marca de orden de bytes; lo del DJ, sin ella.
    [Theory]
    [InlineData("")]
    [InlineData("[\"Rosalía · Ñengo · 日本\"]\r\n")]
    public void El_formato_en_disco_no_cambia(string texto)
    {
        var como = Path.Combine(_dir, "como.json");
        var archivo = Path.Combine(_dir, "nueva", "x.json");   // la carpeta se crea

        File.WriteAllText(como, texto, Encoding.UTF8);
        Assert.Equal("", ArchivoDatos.Escribir(archivo, texto));
        Assert.Equal(File.ReadAllBytes(como), File.ReadAllBytes(archivo));

        File.WriteAllText(como, System.Text.Json.JsonSerializer.Serialize(texto, ArchivoJson.Opciones), new UTF8Encoding(false));
        Assert.Equal("", ArchivoJson.Escribir(archivo, texto));
        Assert.Equal(File.ReadAllBytes(como), File.ReadAllBytes(archivo));

        var p = new AppPaths(_dir);
        Assert.True(new AppConfig().Save(p, out _));
        Assert.Equal(Encoding.UTF8.GetPreamble(), File.ReadAllBytes(p.ConfigPath).Take(3));
    }
}
