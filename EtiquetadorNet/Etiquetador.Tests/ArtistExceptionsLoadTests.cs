using System.Text.Json;
using Etiquetador.Core;

namespace Etiquetador.Tests;

public class ArtistExceptionsLoadTests
{
    [Fact]
    public void Carga_grafias_personalizadas_del_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etq-artex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var json = Path.Combine(dir, "ArtistsExceptions.json");
        try
        {
            File.WriteAllText(json, JsonSerializer.Serialize(new[] { "eLeGaNtE JR" }));
            var exc = ArtistExceptions.Load(json);
            Assert.Equal("eLeGaNtE JR", exc.NormalizeArtists("ELEGANTE JR"));   // usa la grafía del usuario
            Assert.Equal("DJ Snake", exc.NormalizeArtists("DJ SNAKE"));         // y sigue la lista por defecto
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Crea_archivo_de_arranque_si_no_existe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etq-artex-" + Guid.NewGuid().ToString("N"));
        var json = Path.Combine(dir, "ArtistsExceptions.json");
        try
        {
            var exc = ArtistExceptions.Load(json);
            Assert.True(File.Exists(json));   // se crea la plantilla
            Assert.Contains("DJ Snake", File.ReadAllText(json));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Una_coma_final_no_anula_la_lista_y_una_errata_se_avisa()
    {
        var dir = Mp3Fixture.NewTempDir();
        var json = Path.Combine(dir, "ArtistsExceptions.json");
        try
        {
            File.WriteAllText(json, "[\n  \"MC YOSHI\",\n]");
            var bien = ArtistExceptions.Load(json);
            Assert.Equal("MC YOSHI", bien.NormalizeArtists("mc yoshi"));
            Assert.Equal("", bien.AvisoCarga);

            File.WriteAllText(json, "[\n  \"MC YOSHI\",\n  \"otro\n]");   // sin cerrar las comillas
            var mal = ArtistExceptions.Load(json);
            Assert.StartsWith("ArtistsExceptions.json tiene un error cerca de la línea 3 ", mal.AvisoCarga);
            Assert.Equal("DJ Snake", mal.NormalizeArtists("DJ SNAKE"));   // los de fábrica
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
