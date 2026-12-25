using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Dj;
using Etiquetador.Core.Pipeline;

namespace Etiquetador.Tests;

/// <summary>
/// Las páginas que escriben en la música, de principio a fin: la página, el motor, el historial y archivos
/// de verdad. Cada prueba recorre lo que haría el usuario, con una canción que falla de por medio, y termina
/// deshaciéndolo: si una página dejara de anotar o diera por aplicada la que ha fallado, se vería aquí.
/// </summary>
public class PrincipioAFinTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly string _musica;

    public PrincipioAFinTests() => _musica = Directory.CreateDirectory(Path.Combine(_dir, "Musica")).FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Ruta(string nombre) => Path.Combine(_musica, nombre);

    private string Cancion(string ruta, string titulo, int tramas = 25)
    {
        Mp3Fixture.WriteMinMp3(ruta, tramas);
        Mp3Fixture.SetTags(ruta, titulo, "Fisher", null);
        return ruta;
    }

    private async Task<AppEngine> MotorAsync()
    {
        var biblioteca = new LibraryStore(new AppConfig { Folders = new() { _musica } }, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        await biblioteca.ScanAsync();
        var motor = MotorDePrueba.Crear(Path.Combine(_dir, "datos"), new Logger(), biblioteca);
        motor.Paths.EnsureDirectories();
        return motor;
    }

    private string[] EnLaCarpeta() => Directory.GetFiles(_musica).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
    private static string[] EnLaBiblioteca(AppEngine m) => m.Library.Tracks.Select(t => t.FileName).Order(StringComparer.Ordinal).ToArray();

    /// <summary>«Deshacer última», que es por donde se deshace en la aplicación, sea de la página que sea.</summary>
    private static async Task DeshacerAsync(AppEngine motor, int archivos)
    {
        var enElPlan = 0;
        await new EnrichViewModel(motor).DeshacerUltimaAsync(p => { enElPlan = p.Ejecucion.Archivos; return Task.FromResult(true); });
        Assert.Equal(archivos, enElPlan);
        Assert.Null(motor.Undo.PrimeroConRegistros());   // no queda nada pendiente
    }

    [Fact]
    public Task Aplicar_y_deshacer_en_Enriquecer() => UnSoloHilo.Ejecutar(async () =>
    {
        string[] antes = ["a.mp3", "b.mp3", "c.mp3"];
        foreach (var n in antes) Cancion(Ruta(n), "Viejo");
        Directory.CreateDirectory(Ruta("b nueva.mp3"));   // el nombre propuesto de «b» no se puede ocupar
        var motor = await MotorAsync();
        var vm = new EnrichViewModel(motor);
        foreach (var n in antes)
        {
            var r = new ProcessResult { FilePath = Ruta(n), Old = n, New = n.Replace(".mp3", " nueva.mp3"), Title = "Nuevo", Artist = "Fisher", Found = true };
            var fila = new PreviewRow { Result = r, Old = n, Apply = true };
            fila.UpdateFrom(r);
            vm.Rows.Add(fila);
        }
        vm.Overwrite = true;

        await vm.AplicarMarcadasAsync(soloVisibles: false);

        Assert.StartsWith("Aplicados 2 de 3.", vm.Status);
        Assert.Equal(["a nueva.mp3", "b.mp3", "c nueva.mp3"], EnLaCarpeta());
        Assert.Equal(EnLaCarpeta(), EnLaBiblioteca(motor));
        Assert.Equal("Nuevo", Mp3Fixture.GetTitle(Ruta("a nueva.mp3")));
        var fallida = Assert.Single(vm.Rows);   // la que falla se queda en la lista, con su motivo
        Assert.Equal("b.mp3", fallida.Old);
        Assert.StartsWith("⚠", fallida.RowStatus);
        Assert.True(motor.Applied.Contains(Ruta("a nueva.mp3")));
        Assert.False(motor.Applied.Contains(Ruta("b.mp3")));
        Assert.False(motor.Applied.Contains(Ruta("b nueva.mp3")));

        await DeshacerAsync(motor, archivos: 3);

        Assert.Equal(antes, EnLaCarpeta());
        Assert.Equal(antes, EnLaBiblioteca(motor));
        Assert.All(antes, n => Assert.Equal("Viejo", Mp3Fixture.GetTitle(Ruta(n))));   // también la que se quedó a medias
        Assert.All(antes, n => Assert.False(motor.Applied.Contains(Ruta(n))));
        Assert.False(motor.Applied.Contains(Ruta("a nueva.mp3")));
    });

    // Una canción ocupa el nombre que deja libre otra de la misma ejecución. Al deshacer, cada una vuelve con lo
    // suyo; y si las etiquetas no se dejan escribir, el reintento no puede confundir una con otra.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Deshacer_una_cadena_de_nombres(bool discoLleno) => UnSoloHilo.Ejecutar(async () =>
    {
        var cadena = new[] { ("Dos", "Fisher - Tema.mp3", "Fisher - Tema (Extended).mp3"), ("Uno", "tema.mp3", "Fisher - Tema.mp3") };
        foreach (var (titulo, antes, _) in cadena) Cancion(Ruta(antes), titulo);
        var motor = await MotorAsync();
        var vm = new EnrichViewModel(motor) { Overwrite = true };
        foreach (var (titulo, antes, despues) in cadena)
        {
            motor.Fichas.Poner(Ruta(antes), new FichaDj { Idioma = titulo });
            var r = new ProcessResult { FilePath = Ruta(antes), Old = antes, New = despues, Title = titulo + " nuevo", Artist = "Fisher", Found = true };
            var fila = new PreviewRow { Result = r, Old = antes, Apply = true };
            fila.UpdateFrom(r);
            vm.Rows.Add(fila);
        }
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        Assert.All(cadena, c => Assert.Equal((c.Item1 + " nuevo", c.Item1), (Mp3Fixture.GetTitle(Ruta(c.Item3)), motor.Fichas.Obtener(Ruta(c.Item3))?.Idioma)));

        if (discoLleno)
        {
            var deVerdad = Tagging.EspacioLibre;
            try
            {
                Tagging.EspacioLibre = r => r.StartsWith(_dir, StringComparison.Ordinal) ? 1 : deVerdad(r);   // las demás pruebas corren a la vez
                await new EnrichViewModel(motor).DeshacerUltimaAsync(_ => Task.FromResult(true));
            }
            finally { Tagging.EspacioLibre = deVerdad; }
            Assert.NotNull(motor.Undo.PrimeroConRegistros());
            Assert.All(cadena, c => Assert.Equal(c.Item1 + " nuevo", Mp3Fixture.GetTitle(Ruta(c.Item3))));
        }
        await DeshacerAsync(motor, archivos: 2);

        Assert.Equal(["Fisher - Tema.mp3", "tema.mp3"], EnLaCarpeta());
        Assert.All(cadena, c => Assert.Equal((c.Item1, c.Item1), (Mp3Fixture.GetTitle(Ruta(c.Item2)), motor.Fichas.Obtener(Ruta(c.Item2))?.Idioma)));
        var guardadas = new AlmacenFichas(motor.Paths.FichasDjPath);
        Assert.All(cadena, c => Assert.Equal(c.Item1, guardadas.Obtener(Ruta(c.Item2))?.Idioma));
    });

    // «Uno» se borra antes de deshacer. «Dos» recupera su nombre, que es el que tenía «Uno»: el siguiente «Deshacer última»
    // no puede tomarla por ella.
    [Fact]
    public Task Deshacer_una_cadena_de_nombres_sin_una_de_sus_canciones() => UnSoloHilo.Ejecutar(async () =>
    {
        var motor = await MotorAsync();
        var vm = new EnrichViewModel(motor) { Overwrite = true };
        foreach (var (titulo, antes, despues) in new[] { ("Dos", "Fisher - Tema.mp3", "Fisher - Tema (Extended).mp3"), ("Uno", "tema.mp3", "Fisher - Tema.mp3") })
        {
            Cancion(Ruta(antes), titulo);
            var r = new ProcessResult { FilePath = Ruta(antes), Old = antes, New = despues, Title = "Nuevo", Artist = "Fisher", Found = true };
            var fila = new PreviewRow { Result = r, Old = antes, Apply = true };
            fila.UpdateFrom(r);
            vm.Rows.Add(fila);
        }
        await vm.AplicarMarcadasAsync(soloVisibles: false);
        File.Delete(Ruta("Fisher - Tema.mp3"));

        for (var i = 0; i < 3; i++)
        {
            await new EnrichViewModel(motor).DeshacerUltimaAsync(_ => Task.FromResult(true));
            Assert.Equal(["Fisher - Tema.mp3"], EnLaCarpeta());
            Assert.Equal("Dos", Mp3Fixture.GetTitle(Ruta("Fisher - Tema.mp3")));
        }
    });

    [Fact]
    public Task Aceptar_sugerencias_en_No_encontradas() => UnSoloHilo.Ejecutar(async () =>
    {
        string[] antes = ["track01.mp3", "track02.mp3"];
        foreach (var n in antes) Cancion(Ruta(n), "Viejo");
        Directory.CreateDirectory(Ruta("Fisher - Losing It.mp3"));
        var motor = await MotorAsync();
        var vm = new NotFoundViewModel(motor);
        vm.Rows.Add(new NotFoundRow { FilePath = Ruta("track01.mp3"), FileName = "track01.mp3", Suggestion = "Bad Bunny - MONACO", AiArtist = "Bad Bunny", AiTitle = "MONACO" });
        vm.Rows.Add(new NotFoundRow { FilePath = Ruta("track02.mp3"), FileName = "track02.mp3", Suggestion = "Fisher - Losing It", AiArtist = "Fisher", AiTitle = "Losing It" });
        vm.SetSelection(vm.Rows);

        await vm.AcceptSuggestionCommand.ExecuteAsync(null);

        Assert.StartsWith("Aplicadas 1 de 2 · 1 sin renombrar", vm.Status);
        Assert.Equal(["Bad Bunny - MONACO.mp3", "track02.mp3"], EnLaCarpeta());
        Assert.Equal(EnLaCarpeta(), EnLaBiblioteca(motor));
        Assert.Equal("MONACO", Mp3Fixture.GetTitle(Ruta("Bad Bunny - MONACO.mp3")));
        Assert.Equal("track02.mp3", Assert.Single(vm.Rows).FileName);
        Assert.True(motor.Applied.Contains(Ruta("Bad Bunny - MONACO.mp3")));
        Assert.False(motor.Applied.Contains(Ruta("track02.mp3")));

        // Las dos se aceptaron juntas y se deshacen juntas.
        await DeshacerAsync(motor, archivos: 2);
        Assert.Equal(antes, EnLaCarpeta());
        Assert.All(antes, n => Assert.Equal("Viejo", Mp3Fixture.GetTitle(Ruta(n))));
        Assert.False(motor.Applied.Contains(Ruta("Bad Bunny - MONACO.mp3")));
        Assert.False(motor.Applied.Contains(Ruta("track01.mp3")));
    });

    /// <summary>Una descarga de la bandeja que mejora la copia de la biblioteca, con ficha en las dos.</summary>
    private async Task<(AppEngine Motor, string Nueva, string Vieja)> BandejaAsync()
    {
        var nueva = Cancion(Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "Bandeja")).FullName, "fisher 320.mp3"), "Descarga", 50);
        var vieja = Cancion(Ruta("Fisher - Losing It.mp3"), "Antigua");
        var motor = await MotorAsync();
        motor.Library.Changed += motor.ConciliarSustituciones;   // en la aplicación, el constructor del motor
        motor.Fichas.Poner(vieja, new FichaDj { Energia = 8 });
        motor.Fichas.Poner(nueva, new FichaDj { Etiquetas = new() { "boda" } });
        motor.Applied.Add(vieja);
        return (motor, nueva, vieja);
    }

    private static (BandejaViewModel Vm, BandejaRow Fila) Pagina(AppEngine motor, string nueva, string vieja, Func<string, (bool, string)> papelera)
    {
        var vm = new BandejaViewModel(motor) { EnviarUno = papelera };
        var fila = new BandejaRow(new Track { FilePath = nueva, Artist = "Fisher", Title = "Losing It" }, null, new EntradaBandeja());
        fila.PonerAvisos([], new PropuestaSustitucion(motor.Library.Tracks.Single(t => t.FilePath == vieja), "320 kbps frente a 128"));
        vm.Rows.Add(fila);
        return (vm, fila);
    }

    [Fact]
    public Task Sustituir_en_la_Bandeja_deshacer_y_recuperar_la_copia_antigua() => UnSoloHilo.Ejecutar(async () =>
    {
        var (motor, nueva, vieja) = await BandejaAsync();
        var enPapelera = Path.Combine(_dir, "papelera.mp3");
        var (vm, fila) = Pagina(motor, nueva, vieja, r => { File.Move(r, enPapelera); return (true, ""); });
        Assert.Equal("", vm.MotivoParaNoSustituir(fila));

        await vm.SustituirAsync(fila);

        Assert.False(File.Exists(nueva));
        Assert.Equal("Descarga", Mp3Fixture.GetTitle(vieja));   // la descarga, con el nombre y la carpeta de la antigua
        Assert.Equal("Antigua", Mp3Fixture.GetTitle(enPapelera));
        Assert.Equal((8, "boda"), (motor.Fichas.Obtener(vieja)!.Energia, motor.Fichas.Obtener(vieja)!.Etiquetas.Single()));
        Assert.False(motor.Applied.Contains(vieja));   // se decidió sobre la antigua
        Assert.Empty(vm.Rows);
        Assert.Equal("Descarga", Assert.Single(motor.Library.Tracks).Title);

        await DeshacerAsync(motor, archivos: 1);
        Assert.Equal("Descarga", Mp3Fixture.GetTitle(nueva));
        Assert.False(File.Exists(vieja));
        Assert.Equal((0, "boda"), (motor.Fichas.Obtener(nueva)!.Energia, motor.Fichas.Obtener(nueva)!.Etiquetas.Single()));

        File.Move(enPapelera, vieja);   // el usuario la recupera de la papelera
        await motor.Library.RefrescarAsync([vieja]);
        Assert.Equal(8, motor.Fichas.Obtener(vieja)!.Energia);
        Assert.Empty(motor.Fichas.Obtener(vieja)!.Etiquetas);
        Assert.True(motor.Applied.Contains(vieja));
    });

    [Fact]
    public Task Si_la_papelera_falla_no_cambia_nada_en_la_Bandeja() => UnSoloHilo.Ejecutar(async () =>
    {
        var (motor, nueva, vieja) = await BandejaAsync();
        var (vm, fila) = Pagina(motor, nueva, vieja, _ => (false, "está en uso"));

        await vm.SustituirAsync(fila);

        Assert.Contains("está en uso", vm.Status);
        Assert.Equal(("Descarga", "Antigua"), (Mp3Fixture.GetTitle(nueva), Mp3Fixture.GetTitle(vieja)));
        Assert.Equal(8, motor.Fichas.Obtener(vieja)!.Energia);
        Assert.True(motor.Applied.Contains(vieja));
        Assert.Same(fila, Assert.Single(vm.Rows));
        Assert.Equal(0, motor.Undo.UndoLastRun().Reverted);
        Assert.Equal(["Fisher - Losing It.mp3"], EnLaCarpeta());   // ningún temporal olvidado
    });

    // La aplicación se cierra con la antigua ya en la papelera y la descarga aún con su nombre oculto.
    [Fact]
    public Task Una_sustitucion_cortada_se_recupera_al_arrancar() => UnSoloHilo.Ejecutar(async () =>
    {
        var (motor, nueva, vieja) = await BandejaAsync();
        var diario = SustitucionBandeja.CarpetaDiario(motor.Paths.DataDir);
        var copia = Path.Combine(_dir, "corte");
        var (vm, fila) = Pagina(motor, nueva, vieja, _ =>
        {
            foreach (var f in Directory.GetFiles(diario).Concat(Directory.GetFiles(_musica, "*.tmp")))
                File.Copy(f, Path.Combine(Directory.CreateDirectory(copia).FullName, Path.GetFileName(f)));
            return (false, "corte");
        });
        await vm.SustituirAsync(fila);
        File.Delete(nueva);   // y el disco, como lo habría dejado el cierre
        File.Delete(vieja);
        foreach (var f in Directory.GetFiles(copia))
            File.Move(f, Path.Combine(f.EndsWith(".tmp") ? _musica : diario, Path.GetFileName(f)), overwrite: true);
        Assert.Single(Directory.GetFiles(_musica, "*.tmp"));

        motor.RecuperarSustitucionesCortadas();
        await UnSoloHilo.HastaQue(() => motor.Avisos.Count > 0, "el aviso de la sustitución cortada");

        Assert.Equal("Descarga", Mp3Fixture.GetTitle(nueva));
        Assert.Empty(Directory.GetFiles(_musica));
        Assert.False(SustitucionBandeja.HayQueRecuperar(diario));
        Assert.Contains("ha vuelto a la bandeja", Assert.Single(motor.Avisos.Textos));
    });
}
