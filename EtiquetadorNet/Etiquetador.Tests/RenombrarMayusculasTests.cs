using System.Text.Json;
using Etiquetador.Core;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Cambiar solo las mayúsculas de un nombre es un único renombrado: con un nombre intermedio, un fallo
/// entre los dos pasos dejaba la canción con un nombre que BeatTag no conocía. Los nombres rozan el
/// límite de 255 caracteres para que uno intermedio más largo no quepa, y corre en Windows y en macOS.
/// </summary>
public class RenombrarMayusculasTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private static readonly string Original = "t" + new string('a', 249) + ".mp3";
    private static readonly string Cambiado = "T" + new string('a', 249) + ".mp3";

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string EnDisco() => Path.GetFileName(Assert.Single(Directory.GetFiles(_dir, "*.mp3")));

    [Fact]
    public async Task Se_aplica_y_se_deshace_sin_nombre_intermedio()
    {
        var mp3 = Path.Combine(_dir, Original);
        Mp3Fixture.WriteMinMp3(mp3);
        var paths = new AppPaths(Path.Combine(_dir, "datos"));
        paths.EnsureDirectories();
        var manifiesto = Path.Combine(paths.UndoDir, "run_20261017_120000.jsonl");

        var res = await new ApplyEngine().ApplyOneAsync(new ProcessResult { FilePath = mp3, Old = Original, New = Cambiado },
            true, new FieldFlags(), "keep", null, manifiesto, Path.Combine(_dir, "procesadas.log"));

        Assert.True(res.RenOk, res.RenErr);
        Assert.Equal(Cambiado, EnDisco());
        Assert.Equal(1, new UndoEngine(paths).UndoLastRun(manifiesto).Reverted);
        Assert.Equal(Original, EnDisco());
    }

    // El mismo renombrado cuando el historial de una ejecución posterior no se deja escribir y el
    // archivo tiene que volver a donde estaba.
    [Fact]
    public void La_vuelta_atras_tampoco_usa_un_nombre_intermedio()
    {
        var mp3 = Path.Combine(_dir, Cambiado);
        Mp3Fixture.WriteMinMp3(mp3);
        var paths = new AppPaths(Path.Combine(_dir, "datos"));
        paths.EnsureDirectories();
        string Linea(UndoRecord r) => JsonSerializer.Serialize(r) + "\n";
        var manifiesto = Path.Combine(paths.UndoDir, "run_20261017_120000.jsonl");
        File.WriteAllText(manifiesto, Linea(new UndoRecord { OrigPath = Path.Combine(_dir, Original), FinalPath = mp3, Renamed = true }));
        var posterior = Path.Combine(paths.UndoDir, "run_20261018_120000.jsonl");
        File.WriteAllText(posterior, Linea(new UndoRecord
        {
            OrigPath = mp3, FinalPath = mp3, Fields = new() { ["Genre"] = FieldChange.Arr(new[] { "House" }, new[] { "Techno" }) },
        }));
        var motor = new UndoEngine(paths) { EscribirPosterior = (_, _) => "sin espacio" };

        Assert.Equal(1, motor.UndoLastRun(manifiesto).Pendientes);

        Assert.Equal(Cambiado, EnDisco());
    }
}
