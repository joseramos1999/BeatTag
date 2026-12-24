using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Ai;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Providers;

namespace Etiquetador.Tests;

/// <summary>
/// Asistente: cancelar es dejar de preguntar a la IA, no tirar lo que ya está resuelto; y tras aplicar
/// a medias, lo pendiente sigue en la tabla.
/// </summary>
public class AsistenteCancelarTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private string Musica => Directory.CreateDirectory(Path.Combine(_dir, "Musica")).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Un Ollama de mentira: contesta lo que se le diga a cada pregunta. También hace de Deezer parado.</summary>
    private sealed class OllamaFalso(Func<int, CancellationToken, Task<string>> responder) : HttpMessageHandler
    {
        public int Preguntas;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath == "/api/tags") return Json("""{"models":[{"name":"llama3.2:latest"}]}""");
            var texto = await responder(Interlocked.Increment(ref Preguntas), ct);
            return Json(JsonSerializer.Serialize(new { response = texto, done = true }));
        }

        private static HttpResponseMessage Json(string cuerpo)
            => new(HttpStatusCode.OK) { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
    }

    private void Cancion(string nombre, string artista, string titulo, string? genero = null)
    {
        var ruta = Path.Combine(Musica, nombre);
        Mp3Fixture.WriteMinMp3(ruta);
        using var f = TagLib.File.Create(ruta);
        f.Tag.Title = titulo;
        f.Tag.Performers = new[] { artista };
        if (genero != null) f.Tag.Genres = new[] { genero };
        f.Save();
    }

    /// <param name="deezer">Quién responde por Deezer. Sin él, desactivado: las pruebas no salen a internet.</param>
    private async Task<AsistenteViewModel> AsistenteAsync(OllamaFalso? ollama = null, HttpMessageHandler? deezer = null)
    {
        var datos = Directory.CreateDirectory(Path.Combine(_dir, "datos")).FullName;
        var store = new LibraryStore(new AppConfig { Folders = new() { Musica } }, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        await store.ScanAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var motor = MotorDePrueba.Crear(datos, new Logger(), store);
        void Poner(string propiedad, object valor)
            => typeof(AppEngine).GetField($"<{propiedad}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, valor);
        Poner("Fichas", new AlmacenFichas(motor.Paths.FichasDjPath));
        Poner("Colecciones", new AlmacenColecciones(motor.Paths.ColeccionesPath));
        Poner("Deezer", new DeezerProvider(deezer == null ? motor.Api : new ApiClient(motor.Paths, new HttpClient(deezer))));
        motor.Config.UseDeezer = deezer != null;
        if (ollama != null) Poner("Ai", new OllamaClient(motor.Api, http: new HttpClient(ollama)));
        return new AsistenteViewModel(motor) { IaDisponible = ollama != null, Modelo = "llama3.2" };
    }

    // ---------- Completar nombres cortados ----------

    // Los que se completan con sus etiquetas están resueltos desde el principio; al cancelar mientras
    // se preguntaba por el resto, la tabla se quedaba vacía y solo decía «Cancelado.».
    [Fact]
    public async Task Cancelar_completar_nombres_ensena_lo_ya_resuelto_y_lo_que_queda_por_consultar()
    {
        Cancion("Dubloadz - Night Mode  Shade K Bootleg 130Bp.mp3", "Dubloadz", "Night Mode (Shade K Bootleg 130Bpm)");
        for (var i = 1; i <= 3; i++) Cancion($"Artista {i} - Tema (Intro Privad.mp3", "", "");
        AsistenteViewModel vm = null!;
        var ollama = new OllamaFalso(async (n, ct) =>
        {
            if (n == 1) return """{"artist":"","title":"Tema","version":"Intro Privado","is_mashup":false,"confidence":0.9}""";
            vm.CancelarCommand.Execute(null);   // la segunda pregunta se queda a medias
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        });
        vm = await AsistenteAsync(ollama);

        await UnSoloHilo.Ejecutar(() => vm.Completar.BuscarCommand.ExecuteAsync(null));

        Assert.Equal(2, ollama.Preguntas);   // cancelado, no se pregunta nada más
        Assert.Equal(new[] { OrigenCompletado.Etiquetas, OrigenCompletado.IaSinConfirmar, OrigenCompletado.SinPropuesta, OrigenCompletado.SinPropuesta },
                     vm.Completar.Filas.Select(f => f.Completado.Origen));
        Assert.All(vm.Completar.Filas.Skip(2), f => Assert.EndsWith("cancelaste antes de preguntar a la IA", f.Detalle));
        Assert.Single(vm.Completar.Marcadas);
        Assert.StartsWith("Cancelado: quedan 2 nombres sin consultar a la IA. ", vm.Status);
        Assert.True(vm.IaDisponible);   // cancelar no es que la IA haya fallado
        Assert.False(vm.IsBusy);
    }

    // La otra espera del bucle: la IA ya ha contestado y se está contrastando su propuesta con Deezer.
    [Fact]
    public async Task Cancelar_mientras_se_contrasta_con_Deezer_conserva_lo_que_dijo_la_ia()
    {
        for (var i = 1; i <= 3; i++) Cancion($"Artista {i} - Tema (Intro Privad.mp3", "", "");
        AsistenteViewModel vm = null!;
        var ollama = new OllamaFalso((_, _) => Task.FromResult("""{"artist":"","title":"Tema","version":"Intro Privado","is_mashup":false,"confidence":0.9}"""));
        var deezer = new OllamaFalso(async (_, ct) =>
        {
            vm.CancelarCommand.Execute(null);   // la consulta al catálogo se queda a medias
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        });
        vm = await AsistenteAsync(ollama, deezer);

        await UnSoloHilo.Ejecutar(() => vm.Completar.BuscarCommand.ExecuteAsync(null));

        Assert.Equal((1, 1), (ollama.Preguntas, deezer.Preguntas));
        Assert.Equal(new[] { OrigenCompletado.IaSinConfirmar, OrigenCompletado.SinPropuesta, OrigenCompletado.SinPropuesta },
                     vm.Completar.Filas.Select(f => f.Completado.Origen));
        Assert.EndsWith("Tema (Intro Privado)", vm.Completar.Filas[0].Propuesto);
        Assert.StartsWith("Cancelado: quedan 2 nombres sin consultar a la IA. ", vm.Status);
    }

    // El primer sondeo a Ollama se traga la cancelación: parecía que no respondía, y la cabecera daba
    // la IA por perdida.
    [Fact]
    public async Task Cancelar_en_el_primer_sondeo_no_da_la_ia_por_caida()
    {
        using var cts = new CancellationTokenSource();
        var ia = new OllamaClient(new ApiClient(new AppPaths(_dir)), http: new HttpClient(new OllamaFalso((_, _) => Task.FromResult("{}"))));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ia.ParseAsync("Artista - Tema (Intr", "", "", "llama3.2", cts.Token));

        Assert.False(ia.AiBlocked);
    }

    // ---------- Unificar géneros ----------

    [Fact]
    public async Task Cancelar_unificar_generos_ensena_las_reglas_y_lo_contestado_sin_perder_la_tabla_de_antes()
    {
        Cancion("a.mp3", "A", "Uno", "electronica");             // lo resuelven las reglas
        for (var i = 0; i < 3; i++) Cancion($"r{i}.mp3", "R", $"Rara {i}", "Elektronische muziek");
        for (var i = 0; i < 2; i++) Cancion($"l{i}.mp3", "L", $"Otra {i}", "Latijnse muziek");
        AsistenteViewModel vm = null!;
        var cancelarEn = 2;
        var ollama = new OllamaFalso(async (n, ct) =>
        {
            if (n < cancelarEn) return """{"propuesto":"Electrónica"}""";
            vm.CancelarCommand.Execute(null);
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        });
        vm = await AsistenteAsync(ollama);

        await UnSoloHilo.Ejecutar(() => vm.Generos.AnalizarCommand.ExecuteAsync(null));

        Assert.Equal(new[] { "Elektronische muziek", "electronica" }, vm.Generos.Filas.Select(f => f.Original));
        Assert.Equal(new[] { false, true }, vm.Generos.Filas.Select(f => f.Aplicar));   // lo de la IA, desmarcado
        Assert.StartsWith("Cancelado: queda 1 género sin consultar a la IA. ", vm.Status);

        // Volver a analizar y cancelar antes de la primera respuesta: lo revisado no se pierde.
        vm.Generos.Filas[0].Aplicar = true;
        cancelarEn = 0;
        await UnSoloHilo.Ejecutar(() =>
        {
            var tarea = vm.Generos.AnalizarCommand.ExecuteAsync(null);
            vm.CancelarCommand.Execute(null);
            return tarea;
        });

        Assert.Equal(new[] { "Elektronische muziek", "electronica" }, vm.Generos.Filas.Select(f => f.Original));
        Assert.All(vm.Generos.Filas, f => Assert.True(f.Aplicar));
        Assert.StartsWith("Cancelado: ", vm.Status);
    }

    [Fact]
    public async Task Cancelar_sin_ninguna_propuesta_no_dice_que_no_haya_nada_que_unificar()
    {
        Cancion("a.mp3", "A", "Uno", "Latijnse muziek");
        AsistenteViewModel vm = null!;
        vm = await AsistenteAsync(new OllamaFalso(async (_, ct) =>
        {
            vm.CancelarCommand.Execute(null);
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }));

        await UnSoloHilo.Ejecutar(() => vm.Generos.AnalizarCommand.ExecuteAsync(null));

        Assert.Equal("Cancelado: queda 1 género sin consultar a la IA. De momento no hay ninguna propuesta.", vm.Status);
    }

    // Sin historial para deshacer no se escribe nada («No se ha tocado ningún archivo»), pero la tabla
    // se vaciaba igual y había que volver a analizar y a revisar.
    [Fact]
    public async Task Lo_que_no_se_ha_escrito_sigue_en_la_tabla()
    {
        Cancion("a.mp3", "A", "Uno", "electronica");
        Cancion("b.mp3", "B", "Dos", "reguetón");
        var vm = await AsistenteAsync();
        await UnSoloHilo.Ejecutar(() => vm.Generos.AnalizarCommand.ExecuteAsync(null));
        Assert.Equal(2, vm.Generos.Marcadas.Count);

        // El historial no se puede crear: en el sitio de su carpeta hay un archivo.
        var deshacer = vm.Engine.Paths.UndoDir;
        if (Directory.Exists(deshacer)) Directory.Delete(deshacer, true);
        File.WriteAllText(deshacer, "");
        await UnSoloHilo.Ejecutar(vm.Generos.AplicarAsync);

        Assert.Contains("No se ha tocado ningún archivo", vm.Status);
        Assert.Equal(2, vm.Generos.Marcadas.Count);

        File.Delete(deshacer);
        await UnSoloHilo.Ejecutar(vm.Generos.AplicarAsync);
        Assert.Empty(vm.Generos.Filas);
        Assert.StartsWith("Género actualizado en 2 canciones", vm.Status);
    }

    // Cancelado o con un archivo que falla, se queda solo el género que aún lleva alguna canción, y con
    // las que le quedan: es la cifra que da la confirmación al volver a aplicar.
    [Fact]
    public async Task Tras_aplicar_a_medias_queda_solo_lo_pendiente_con_sus_canciones()
    {
        Cancion("a.mp3", "A", "Uno", "electronica");
        Cancion("b.mp3", "B", "Dos", "reguetón");
        Cancion("c.mp3", "C", "Tres", "reguetón");
        var vm = await AsistenteAsync();
        await UnSoloHilo.Ejecutar(() => vm.Generos.AnalizarCommand.ExecuteAsync(null));
        Assert.Equal(new[] { 2, 1 }, vm.Generos.Filas.Select(f => f.Canciones));

        var rota = Path.Combine(Musica, "c.mp3");
        File.SetAttributes(rota, FileAttributes.ReadOnly);
        try { await UnSoloHilo.Ejecutar(vm.Generos.AplicarAsync); }
        finally { File.SetAttributes(rota, FileAttributes.Normal); }

        Assert.StartsWith("Género actualizado en 2 canciones · 1 no se pudieron escribir", vm.Status);
        var queda = Assert.Single(vm.Generos.Filas);
        Assert.Equal(("reguetón", 1, true), (queda.Original, queda.Canciones, queda.Aplicar));
    }
}
