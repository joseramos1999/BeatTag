using Etiquetador.Core;

namespace Etiquetador.Tests;

public class ScanCacheTests
{
    [Fact]
    public void Sirve_de_cache_si_no_cambia_y_relee_si_cambia()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "s.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            Mp3Fixture.SetTags(mp3, "Titulo A", "Artista", "Album");
            var cacheFile = Path.Combine(dir, "cache.json");

            var c1 = new ScanCache(cacheFile);
            Assert.Equal("Titulo A", c1.Read(mp3).Title);   // miss -> lee
            c1.Save();

            // Nueva instancia carga la caché; sin cambios -> sirve el valor cacheado
            var c2 = new ScanCache(cacheFile);
            Assert.Equal("Titulo A", c2.Read(mp3).Title);

            // Cambia el archivo (nuevo tag) -> se re-lee.
            //
            // La fecha se adelanta a mano a propósito: «Titulo A» y «Titulo B» ocupan lo mismo, y en
            // una máquina rápida las dos escrituras pueden caer en la misma marca de tiempo del
            // sistema de archivos. Entonces la caché da el archivo por intacto y la prueba falla sin
            // que haya nada roto: pasó en la CI de Windows. Lo que se quiere comprobar es que un
            // archivo MODIFICADO se relee, y eso es justo lo que queda escrito así.
            Mp3Fixture.SetTags(mp3, "Titulo B", "Artista", "Album");
            File.SetLastWriteTimeUtc(mp3, File.GetLastWriteTimeUtc(mp3).AddSeconds(2));
            Assert.Equal("Titulo B", c2.Read(mp3).Title);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Prune_quita_los_que_faltan_dentro_de_las_carpetas_escaneadas()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "borrada.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            var cacheFile = Path.Combine(Path.GetDirectoryName(dir)!, Path.GetFileName(dir) + "-cache.json");
            var c = new ScanCache(cacheFile);
            c.Read(mp3);
            c.Prune(new HashSet<string>(), new[] { dir });   // se escaneó su carpeta y ya no estaba
            c.Save();

            Assert.DoesNotContain("borrada.mp3", File.ReadAllText(cacheFile));
            File.Delete(cacheFile);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // scan-cache.json pesa unos 4 MB; un corte a media escritura lo dejaba inservible y, al
    // ignorarse, el siguiente guardado lo pisaba. MEDIDO: releer sin caché, 340.680 ms para 13.464
    // canciones. Ahora se escribe con temporal y, si aun así llega dañado, se aparta con aviso.
    [Fact]
    public void Una_cache_danada_se_aparta_y_la_nueva_se_escribe_entera()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "Rosalia - Malamente.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            Mp3Fixture.SetTags(mp3, "Malamente", "Rosalía", "El Mal Querer");
            var cacheFile = Path.Combine(dir, "scan-cache.json");
            File.WriteAllText(cacheFile, "");   // a cero bytes, como queda tras un corte

            var c = new ScanCache(cacheFile);
            Assert.NotEqual("", c.AvisoCarga);
            Assert.Single(Directory.GetFiles(dir, "scan-cache.json.ilegible_*"));

            Assert.Equal("Malamente", c.Read(mp3).Title);
            Assert.Equal("", c.Save());
            Assert.False(File.Exists(cacheFile + ".tmp"));
            Assert.Equal("Malamente", new ScanCache(cacheFile).Read(mp3).Title);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Una caché ya guardada con esa entrada, con la fecha y el tamaño de ahora del archivo.</summary>
    private static string CacheCon(string dir, string mp3, ScanCache.Entry e)
    {
        var fi = new FileInfo(mp3);
        e.M = fi.LastWriteTimeUtc.Ticks;
        e.S = fi.Length;
        var archivo = Path.Combine(dir, "scan-cache.json");
        File.WriteAllText(archivo, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, ScanCache.Entry> { [mp3] = e }));
        return archivo;
    }

    // Otro programa (rekordbox, un antivirus) la tenía abierta al escanear: se guardaba vacía con la
    // fecha y el tamaño buenos, y seguía sin artista ni duración hasta que el archivo cambiase.
    [Fact]
    public void Una_cancion_bloqueada_un_momento_no_se_guarda_vacia()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "Rosalia - Malamente.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            Mp3Fixture.SetTags(mp3, "Malamente", "Rosalía", "El Mal Querer");
            var cacheFile = Path.Combine(dir, "scan-cache.json");
            var c = new ScanCache(cacheFile);

            using (new FileStream(mp3, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.True(string.IsNullOrEmpty(c.Read(mp3).Title));
            c.Save();

            Assert.Equal("Malamente", c.Read(mp3).Title);
            Assert.Equal("Malamente", new ScanCache(cacheFile).Read(mp3).Title);   // y tras reiniciar
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Peor: una entrada buena con el BPM por releer, bloqueada justo entonces, se cambiaba por una vacía.
    [Fact]
    public void Si_al_releerla_esta_bloqueada_se_queda_lo_que_habia()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "Rosalia - Malamente.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            Mp3Fixture.SetTags(mp3, "Malamente", "Rosalía", "El Mal Querer");
            var c = new ScanCache(CacheCon(dir, mp3, new ScanCache.Entry { Ti = "Malamente", Ar = "Rosalía", Du = 150, Sr = 44100, Bp = 955 }));

            using (new FileStream(mp3, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var t = c.Read(mp3);
                Assert.Equal(("Malamente", 150), (t.Title, t.DurationSeconds));
                Assert.Equal(0u, t.Bpm);   // el BPM dudoso no se enseña
            }
            Assert.Equal("Malamente", c.Guardadas(_ => dir).Single().Title);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Las que versiones anteriores ya guardaron vacías se recuperan solas en el siguiente escaneo.
    [Fact]
    public void Una_entrada_vacia_de_antes_se_relee()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "Rosalia - Malamente.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            Mp3Fixture.SetTags(mp3, "Malamente", "Rosalía", "El Mal Querer");
            var c = new ScanCache(CacheCon(dir, mp3, new ScanCache.Entry { Bi = true }));

            Assert.Equal("Malamente", c.Read(mp3).Title);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Un archivo dañado no va a dar otra cosa: releerlo en cada escaneo obligaría a reescribir la caché entera.
    [Fact]
    public void Un_archivo_danado_se_relee_una_sola_vez()
    {
        var dir = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "danado.flac");
            File.WriteAllText(mp3, "esto no es audio");
            var cacheFile = CacheCon(dir, mp3, new ScanCache.Entry { Bi = true });
            var c = new ScanCache(cacheFile);
            c.Read(mp3);
            Assert.Equal("", c.Save());

            var otra = new ScanCache(cacheFile);
            File.Delete(cacheFile);
            otra.Read(mp3);
            otra.Save();
            Assert.False(File.Exists(cacheFile));   // no había nada nuevo que guardar
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // Visto en una biblioteca real: la biblioteca se quedó un rato con otra carpeta, el escaneo
    // borró las 15.000 entradas de la de siempre y volver a ella costó 331 s en vez de ~4 s.
    [Fact]
    public void Prune_conserva_lo_de_carpetas_que_no_se_han_escaneado()
    {
        var dir = Mp3Fixture.NewTempDir();
        var otra = Mp3Fixture.NewTempDir();
        try
        {
            var mp3 = Path.Combine(dir, "de-la-biblioteca.mp3");
            Mp3Fixture.WriteMinMp3(mp3);
            var cacheFile = Path.Combine(Path.GetDirectoryName(dir)!, Path.GetFileName(dir) + "-cache.json");
            var c = new ScanCache(cacheFile);
            c.Read(mp3);
            c.Prune(new HashSet<string>(), new[] { otra });   // solo se escaneó OTRA carpeta
            c.Save();

            Assert.Contains("de-la-biblioteca.mp3", File.ReadAllText(cacheFile));
            File.Delete(cacheFile);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
            try { Directory.Delete(otra, true); } catch { }
        }
    }
}
