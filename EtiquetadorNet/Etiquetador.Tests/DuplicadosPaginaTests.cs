using System.Collections.Specialized;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;
using Etiquetador.Core.Analysis;

namespace Etiquetador.Tests;

/// <summary>
/// La página de Duplicados recorrida de verdad: qué se marca para la papelera cuando hay una búsqueda
/// o una carpeta excluida, y qué dice el estado al cancelar el análisis del audio.
/// </summary>
public class DuplicadosPaginaTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Una biblioteca con copias de «Losing It» en «Uno» y en «Dos» y, si se pide, otro grupo en «Uno».</summary>
    private async Task<(LibraryStore Store, AppConfig Config)> BibliotecaAsync(bool otroGrupo = false)
    {
        var musica = Path.Combine(_dir, "Musica");
        void Copia(string carpeta, string nombre, string titulo, string artista)
        {
            var ruta = Path.Combine(Directory.CreateDirectory(Path.Combine(musica, carpeta)).FullName, nombre);
            Mp3Fixture.WriteMinMp3(ruta);
            Mp3Fixture.SetTags(ruta, titulo, artista, null);
        }
        Copia("Uno", "a.mp3", "Losing It", "Fisher");
        Copia("Uno", "b.mp3", "Losing It", "Fisher");
        Copia("Dos", "c.mp3", "Losing It", "Fisher");
        if (otroGrupo)
        {
            Copia("Uno", "d.mp3", "Tití Me Preguntó", "Bad Bunny");
            Copia("Uno", "e.mp3", "Tití Me Preguntó", "Bad Bunny");
        }
        var config = new AppConfig { Folders = new() { Path.Combine(musica, "Uno"), Path.Combine(musica, "Dos") } };
        var store = new LibraryStore(config, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")));
        await store.ScanAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(otroGrupo ? 5 : 3, store.Tracks.Count);
        return (store, config);
    }

    private DuplicatesViewModel Pagina(LibraryStore store, AppConfig config, Comparador? comparador = null)
    {
        var fpcalc = Path.Combine(_dir, "fpcalc.exe");
        File.WriteAllText(fpcalc, "");   // basta con que exista: ninguna prueba llega a calcular una huella
        var huellas = new FingerprintScanner(Path.Combine(_dir, "huellas.json"), fpcalc);
        return new DuplicatesViewModel(store, config, () => { }, huellas, new AudioPreview())
        {
            AgruparPorAudio = comparador == null ? null : comparador.Agrupar,
            EnviarUno = _ => (true, ""),   // la papelera del sistema no se toca
        };
    }

    /// <summary>Junta en un grupo todo lo que le dan. Retenido, se queda parado hasta que la prueba lo suelta.</summary>
    private sealed class Comparador
    {
        private readonly ManualResetEventSlim _soltar = new(true);
        private readonly SemaphoreSlim _dentro = new(0);
        public int Veces;

        public void Retener() => _soltar.Reset();
        public void Soltar() => _soltar.Set();

        public ResultadoPorAudio Agrupar(List<Track> lista, IProgress<(int Hechas, int Total)> avance, CancellationToken ct)
        {
            Interlocked.Increment(ref Veces);
            if (!_soltar.IsSet)
            {
                _dentro.Release();
                Assert.True(_soltar.Wait(TimeSpan.FromSeconds(20)), "la prueba no soltó la comparación");
            }
            ct.ThrowIfCancellationRequested();
            return new ResultadoPorAudio(new[] { new DuplicateGroup("k", "Fisher", "Losing It", lista) },
                                         new Dictionary<string, AlineacionAudio>(), 0);
        }

        public async Task EsperarDentroAsync()
            => Assert.True(await _dentro.WaitAsync(TimeSpan.FromSeconds(20)), "la comparación no llegó a empezar");
    }

    private static DupModeOption PorAudio(DuplicatesViewModel vm) => vm.ModeOptions.Single(m => m.Value == DuplicateMode.Fingerprint);

    private static string[] Nombres(IEnumerable<DupRow> filas) => filas.Select(r => r.FileName).Order(StringComparer.Ordinal).ToArray();

    // ---------- Con una búsqueda activa ----------

    // Con cientos de grupos, buscar «Bad Bunny», ver 2 archivos y pulsar «Marcar sobrantes» marcaba las
    // copias de TODA la biblioteca, y el aviso previo a la papelera no decía que estaban ocultas.
    [Fact]
    public async Task Marcar_sobrantes_con_una_busqueda_solo_marca_lo_que_se_ve()
    {
        var (store, config) = await BibliotecaAsync(otroGrupo: true);
        var vm = Pagina(store, config);
        Assert.Equal(5, vm.Rows.Count);

        vm.Busqueda = "Bad Bunny";
        vm.MarkAllButBestCommand.Execute(null);

        var marcada = Assert.Single(vm.ParaPapelera());
        Assert.Contains(marcada.FileName, new[] { "d.mp3", "e.mp3" });
        Assert.StartsWith("1 copia marcada. Solo se han marcado los grupos a la vista", vm.Status);
        Assert.Equal(0, vm.MarcadasOcultas);

        // Sin búsqueda, todas las sobrantes, como siempre; y «Quitar marcas» llega también a lo oculto.
        vm.Busqueda = "";
        vm.MarkAllButBestCommand.Execute(null);
        Assert.Equal(3, vm.ParaPapelera().Count);
        Assert.Equal("3 copias marcadas. Se conserva una de cada canción.", vm.Status);
        vm.Busqueda = "Bad Bunny";
        vm.ClearMarksCommand.Execute(null);
        Assert.Empty(vm.ParaPapelera());
    }

    // Lo marcado ANTES de buscar sigue marcado y se envía: el aviso dice cuánto de eso no se ve.
    [Fact]
    public async Task El_aviso_previo_dice_cuantas_marcadas_oculta_la_busqueda()
    {
        var (store, config) = await BibliotecaAsync(otroGrupo: true);
        var vm = Pagina(store, config);
        vm.MarkAllButBestCommand.Execute(null);
        vm.Busqueda = "Bad Bunny";

        Assert.Equal(2, vm.MarcadasOcultas);
        Assert.Equal("Afecta a 2 grupos de duplicados. Atención: 2 de las copias marcadas están en grupos que la búsqueda oculta ahora.",
                     DuplicatesViewModel.CuerpoConfirmarPapelera(vm.Rows, vm.MarcadasOcultas));
        Assert.Contains("Atención: 1 de las copias marcadas está en un grupo que la búsqueda oculta ahora.",
                        DuplicatesViewModel.CuerpoConfirmarPapelera(vm.Rows, 1));

        vm.MarkAllButBestCommand.Execute(null);
        Assert.StartsWith("3 copias marcadas (2 en grupos que la búsqueda oculta).", vm.Status);

        // «De ellas» son todas las marcadas: detrás de las ocultas parecía que la recomendada era una de esas.
        vm.RowsView.Cast<DupRow>().Single(r => r.EsMejor).Marcada = true;
        Assert.StartsWith("Afecta a 2 grupos de duplicados. Atención: 1 de ellas es la copia recomendada de su grupo.",
                          DuplicatesViewModel.CuerpoConfirmarPapelera(vm.Rows, vm.MarcadasOcultas));
    }

    // ---------- Excluir mientras se compara el audio ----------

    // La casilla quedaba marcada y guardada, pero la petición se descartaba: la tabla salía con las
    // copias de la carpeta excluida y «Marcar sobrantes» las marcaba para la papelera.
    [Fact]
    public async Task Excluir_una_carpeta_mientras_se_compara_vuelve_a_comparar_sin_ella()
    {
        var (store, config) = await BibliotecaAsync();
        var comparador = new Comparador();
        await UnSoloHilo.Ejecutar(async () =>
        {
            var vm = Pagina(store, config, comparador);
            var liberada = 0;
            var saleLaExcluida = false;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy) liberada++; };

            comparador.Retener();
            try
            {
                vm.SelectedMode = PorAudio(vm);
                await comparador.EsperarDentroAsync();
                vm.Folders.Single(f => f.Nombre == "Dos").Excluida = true;
                vm.ExcluirEdicionesDj = true;   // otra petición en el mismo rato: basta con repetir una vez
                vm.Rows.CollectionChanged += (_, _) => saleLaExcluida |= vm.Rows.Any(r => r.Folder.EndsWith("Dos"));
            }
            finally { comparador.Soltar(); }
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "termina la comparación con las opciones nuevas");

            Assert.Equal(2, comparador.Veces);
            Assert.Equal(1, liberada);   // la página no se suelta entre una comparación y la siguiente
            Assert.False(saleLaExcluida);   // ni se enseña entre medias el resultado que ya no vale
            Assert.Equal(new[] { "a.mp3", "b.mp3" }, Nombres(vm.Rows));
            Assert.False(vm.Desactualizada);
            vm.MarkAllButBestCommand.Execute(null);
            Assert.All(vm.ParaPapelera(), r => Assert.EndsWith("Uno", r.Folder));
        });
    }

    // Si mientras tanto se cambia de criterio, no se repite nada: repintar borraría las marcas nuevas.
    [Fact]
    public async Task Al_cambiar_de_criterio_no_se_repite_la_comparacion()
    {
        var (store, config) = await BibliotecaAsync();
        var comparador = new Comparador();
        await UnSoloHilo.Ejecutar(async () =>
        {
            var vm = Pagina(store, config, comparador);
            comparador.Retener();
            try
            {
                vm.SelectedMode = PorAudio(vm);
                await comparador.EsperarDentroAsync();
                vm.Folders.Single(f => f.Nombre == "Dos").Excluida = true;
                vm.SelectedMode = vm.ModeOptions[0];
                vm.MarkAllButBestCommand.Execute(null);
            }
            finally { comparador.Soltar(); }
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "termina la comparación que ya no hace falta");

            Assert.Equal(1, comparador.Veces);
            Assert.Equal(1, vm.Marcadas);
        });
    }

    // La comparación acababa con la lista de antes y volvía a poner en la tabla, y hasta de recomendada, la
    // copia ya enviada: «Marcar sobrantes» marcaba entonces las únicas que quedaban.
    [Fact]
    public async Task Lo_enviado_a_la_papelera_mientras_se_compara_no_vuelve_a_la_tabla()
    {
        var (store, config) = await BibliotecaAsync();
        var comparador = new Comparador();
        await UnSoloHilo.Ejecutar(async () =>
        {
            var vm = Pagina(store, config, comparador);
            vm.SelectedMode = PorAudio(vm);
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "la primera comparación");

            comparador.Retener();
            var enviada = vm.Rows.Single(r => r.EsMejor);
            try
            {
                vm.ExcluirEdicionesDj = true;
                await comparador.EsperarDentroAsync();
                vm.SelectedRow = enviada;
                await vm.SendToRecycleBinCommand.ExecuteAsync(null);
            }
            finally { comparador.Soltar(); }
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "termina la comparación sin la copia enviada");

            Assert.Equal(2, vm.Rows.Count);
            Assert.DoesNotContain(vm.Rows, r => r.FilePath == enviada.FilePath);
            vm.MarkAllButBestCommand.Execute(null);
            Assert.Single(vm.ParaPapelera());   // de las dos que quedan, una se conserva
        });
    }

    // La comparación con la carpeta excluida no llega a terminar: la tabla sigue enseñando sus copias, y
    // hay que decir que está desfasada antes de que nadie marque nada en ella.
    [Fact]
    public async Task Si_se_cancela_la_comparacion_la_tabla_que_queda_avisa_de_que_esta_desfasada()
    {
        var (store, config) = await BibliotecaAsync();
        var comparador = new Comparador();
        await UnSoloHilo.Ejecutar(async () =>
        {
            var vm = Pagina(store, config, comparador);
            vm.SelectedMode = PorAudio(vm);
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "la primera comparación");
            Assert.False(vm.Desactualizada);

            comparador.Retener();
            try
            {
                vm.Folders.Single(f => f.Nombre == "Dos").Excluida = true;
                await comparador.EsperarDentroAsync();
                vm.ExcluirEdicionesDj = true;   // con el token cancelado no se vuelve a lanzar
                vm.CancelarTodo();
            }
            finally { comparador.Soltar(); }
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "se cancela");

            Assert.Equal(2, comparador.Veces);
            Assert.Equal(3, vm.Rows.Count);   // la de antes, con «Dos»
            Assert.True(vm.Desactualizada);
        });
    }

    // ---------- Cancelar «Analizar audio» ----------

    // «Lo calculado queda guardado» desaparecía al instante: se lanzaba una comparación con el token ya
    // cancelado, que acababa en «Comparación cancelada.» y quitaba el aviso de tabla desfasada.
    [Fact]
    public async Task Cancelar_el_analisis_del_audio_deja_dicho_que_lo_calculado_se_guarda()
    {
        var (store, config) = await BibliotecaAsync();
        var comparador = new Comparador();
        await UnSoloHilo.Ejecutar(async () =>
        {
            var vm = Pagina(store, config, comparador);
            vm.SelectedMode = PorAudio(vm);
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "la primera comparación");
            store.RemoveTracks(new[] { store.Tracks[0].FilePath });   // otra pestaña: la tabla queda desfasada
            Assert.True(vm.Desactualizada);

            // Sin los archivos quedan huellas pendientes, pero no se llega a lanzar el fpcalc de mentira.
            foreach (var t in store.Tracks) File.Delete(t.FilePath);
            var analisis = vm.ScanFingerprintsCommand.ExecuteAsync(null);
            vm.CancelFingerprintsCommand.Execute(null);
            await analisis;

            Assert.Equal("Análisis interrumpido. Lo calculado queda guardado; puedes retomarlo cuando quieras.", vm.Status);
            Assert.True(vm.Desactualizada);
            Assert.False(vm.IsBusy);
            Assert.Equal(1, comparador.Veces);

            await vm.AnalyzeCommand.ExecuteAsync(null);   // y «Analizar» compara después con lo guardado
            await UnSoloHilo.HastaQue(() => !vm.IsBusy, "la comparación pedida");
            Assert.Equal(2, comparador.Veces);
            Assert.False(vm.Desactualizada);
        });
    }

    // ---------- La tabla se rehace de una vez ----------

    // Fila a fila, 8.000 filas en 3.800 grupos eran más de un segundo de ventana parada.
    [Fact]
    public async Task Cambiar_el_criterio_avisa_a_la_tabla_una_sola_vez()
    {
        var (store, config) = await BibliotecaAsync(otroGrupo: true);
        var vm = Pagina(store, config);
        var avisos = new List<NotifyCollectionChangedAction>();
        vm.Rows.CollectionChanged += (_, e) => avisos.Add(e.Action);

        vm.SelectedMode = vm.ModeOptions[1];

        Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, avisos);
        Assert.Equal(5, vm.RowsView.Cast<DupRow>().Count());
    }

    // «Enviar a la papelera» del menú va sobre la fila elegida y no pregunta. Al desaparecer esa fila, la
    // tabla elegía sola la primera: repetir la orden enviaba una copia que nadie había elegido.
    [Fact]
    public async Task Si_la_fila_elegida_desaparece_la_tabla_no_elige_otra()
    {
        var (store, config) = await BibliotecaAsync(otroGrupo: true);
        var vm = Pagina(store, config);
        void Elegir(string nombre) => Assert.True(vm.RowsView.MoveCurrentTo(vm.Rows.Single(r => r.FileName == nombre)));

        Elegir("e.mp3");
        vm.SelectedMode = vm.ModeOptions[1];   // la tabla se rehace
        Assert.Null(vm.RowsView.CurrentItem);

        Elegir("e.mp3");
        vm.Busqueda = "Bad Bunny";             // sigue a la vista: sigue elegida
        Assert.Equal("e.mp3", ((DupRow)vm.RowsView.CurrentItem!).FileName);
        vm.Busqueda = "Fisher";                // la búsqueda la oculta
        Assert.Null(vm.RowsView.CurrentItem);
    }
}
