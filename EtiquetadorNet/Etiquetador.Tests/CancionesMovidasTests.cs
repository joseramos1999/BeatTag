using System.Reflection;
using System.Text.Json;
using Etiquetador.App.Services;
using Etiquetador.Core;
using Etiquetador.Core.Dj;

namespace Etiquetador.Tests;

/// <summary>
/// Canciones movidas por fuera de BeatTag, con el Explorador o Finder. Todo lo que se sabe de ellas va por
/// su ruta, y para la aplicación eran canciones nuevas: sin ficha, sin huella, sin la ganancia ya aplicada
/// y con lo aplicado o descartado otra vez como propuesta.
/// </summary>
public class CancionesMovidasTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();
    private readonly string _musica;
    private readonly AppPaths _paths;

    public CancionesMovidasTests()
    {
        _musica = Directory.CreateDirectory(Path.Combine(_dir, "Musica")).FullName;
        _paths = new AppPaths(Directory.CreateDirectory(Path.Combine(_dir, "datos")).FullName);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Una canción en una carpeta de la biblioteca. Todas las que tienen los mismos «marcos» pesan lo mismo.</summary>
    private string Cancion(string carpeta, string nombre, int marcos = 25)
    {
        var ruta = Path.Combine(Directory.CreateDirectory(Path.Combine(_musica, carpeta)).FullName, nombre);
        Mp3Fixture.WriteMinMp3(ruta, marcos);
        File.SetLastWriteTimeUtc(ruta, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        return ruta;
    }

    private string Destino(string carpeta, string nombre)
        => Path.Combine(Directory.CreateDirectory(Path.Combine(_musica, carpeta)).FullName, nombre);

    private LibraryStore Biblioteca(Func<string, CarpetaRecorrida>? recorrer = null, params string[] carpetas)
        => new(new AppConfig { Folders = carpetas.Length > 0 ? carpetas.ToList() : new() { _musica } }, () => { },
               new ScanCache(_paths.ScanCachePath), recorrer);

    /// <summary>El motor con esa biblioteca, conectados como en la aplicación, y todo lo que se puede saber de la canción.</summary>
    private AppEngine Motor(LibraryStore biblioteca, params string[] conocidas)
    {
        void Escribir(string archivo, Func<SelloArchivo, object> entrada)
        {
            if (conocidas.Length > 0)   // sin ninguna, es otra sesión: con lo que haya guardado la anterior
                File.WriteAllText(archivo, JsonSerializer.Serialize(conocidas.ToDictionary(r => r, r => entrada(SelloArchivo.De(r)))));
        }
        Escribir(_paths.LoudnessCachePath, s => new { s.M, s.S, Lufs = -12.0, Peak = -3.0, G = -3.0 });
        Escribir(_paths.FingerprintCachePath, s => new { s.M, s.S, D = 200.0, F = new[] { 1, 2, 3 } });
        Escribir(_paths.IdentificacionCachePath, s => new { s.M, s.S, A = "Artista", T = "Tema" });
        var motor = MotorDePrueba.Crear(_paths.DataDir, new Logger(), biblioteca);
        typeof(AppEngine).GetField("<Fichas>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                         .SetValue(motor, new AlmacenFichas(_paths.FichasDjPath));
        biblioteca.AlEscanear = motor.TrasEscanear;
        foreach (var r in conocidas)
        {
            motor.Applied.Add(r);
            motor.Ignored.Add(r);
            motor.Marks.Set(r, true);
            motor.AudioAceptadas.Add(r);
            motor.Fichas.Poner(r, new FichaDj { Energia = 7 });
            motor.Config.VolumenCancionesExcluidas.Add(r);
        }
        return motor;
    }

    /// <summary>Lo que se sabe de una canción está en esa ruta (o no está nada de ello).</summary>
    private static void Comprobar(AppEngine motor, string ruta, bool esta)
    {
        Assert.Equal(esta, motor.Applied.Contains(ruta));
        Assert.Equal(esta, motor.Ignored.Contains(ruta));
        Assert.Equal(esta, motor.Marks.Get(ruta) == true);
        Assert.Equal(esta, motor.AudioAceptadas.Contains(ruta));
        Assert.Equal(esta, motor.Fichas.Obtener(ruta)?.Energia == 7);
        Assert.Equal(esta, motor.Config.VolumenCancionesExcluidas.Contains(ruta));
        Assert.Equal(esta, motor.Loudness.Get(ruta)?.GananciaAplicada == -3);
        Assert.Equal(esta, motor.Identificacion.TieneRespuesta(ruta));
        Assert.Equal(esta, motor.Fingerprints.Get(ruta) is { Length: 3 });
    }

    [Fact]
    public async Task Una_cancion_movida_conserva_todo_y_antes_de_que_se_enteren_las_paginas()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var b = Destino(Path.Combine("Pop", "2026"), "Tema.mp3");
        File.Move(a, b);
        var alAvisar = false;
        biblioteca.Changed += () => alAvisar = motor.Applied.Contains(b) && motor.Fichas.Obtener(b) != null;

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Assert.True(alAvisar);
        Assert.Equal(b, Assert.Single(biblioteca.Tracks).FilePath);
        Comprobar(motor, b, true);
        Comprobar(motor, a, false);
        // Y guardado: otra sesión lo encuentra en su sitio.
        Assert.True(new Etiquetador.Core.Pipeline.IgnoreList(_paths.AppliedPath).Contains(b));
        Assert.Equal(7, new AlmacenFichas(_paths.FichasDjPath).Obtener(b)!.Energia);
        Assert.Equal(b, new ScanCache(_paths.ScanCachePath).Guardadas(_ => _musica).Single().FilePath);
        var huellas = new FingerprintScanner(_paths.FingerprintCachePath, "");
        Assert.NotNull(huellas.Get(b));
    }

    // Lo ya leído también la sigue: repartir miles de canciones no obliga a leerlas otra vez.
    [Fact]
    public async Task Una_cancion_movida_no_se_vuelve_a_leer()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var s = SelloArchivo.De(a);
        File.WriteAllText(_paths.ScanCachePath, JsonSerializer.Serialize(new Dictionary<string, ScanCache.Entry>
        {
            [a] = new() { M = s.M, S = s.S, Ti = "De la caché", Du = 200, Sr = 44100, Bp = 95 },
        }));
        File.Move(a, Destino("Pop", "Tema.mp3"));
        var biblioteca = Biblioteca();

        await biblioteca.ScanAsync();

        Assert.Equal("De la caché", Assert.Single(biblioteca.Tracks).Title);
    }

    [Fact]
    public async Task Al_cambiar_el_nombre_de_una_carpeta_la_siguen_todas_sus_canciones()
    {
        var antes = Enumerable.Range(0, 30).Select(i => Cancion(Path.Combine("House", "CD " + i % 3), $"Tema {i:00}.mp3")).ToArray();
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, antes);
        Directory.Move(Path.Combine(_musica, "House"), Path.Combine(_musica, "House clásico"));

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Assert.Equal(30, biblioteca.Tracks.Count);
        Assert.All(biblioteca.Tracks, t => Comprobar(motor, t.FilePath, true));
        Assert.All(antes, r => Comprobar(motor, r, false));
    }

    // Ajustar el volumen, guardar en el Editor o llevar la ficha al comentario cambia la fecha del archivo sin
    // que se vuelva a escanear. Repartir después las canciones con el Explorador es justo lo que se hace a
    // continuación.
    [Theory]
    [InlineData("volumen", "Tema.mp3")]
    [InlineData("comentario", "Tema.mp3")]
    [InlineData("Editor", "Tema.mp3")]
    [InlineData("Editor", "Tema nuevo.mp3")]
    public async Task Tambien_si_BeatTag_ha_escrito_en_ella_despues_del_ultimo_escaneo(string con, string nombre)
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        if (con == "Editor")
        {
            var editor = new Etiquetador.App.ViewModels.EditorViewModel(motor) { SelectedTrack = biblioteca.Tracks.Single() };
            editor.Artist = "Artista nuevo";
            editor.FileName = nombre;
            await editor.SaveCommand.ExecuteAsync(null);
        }
        else if (con == "comentario")
            Assert.Equal(1, motor.VolcarFichasAlComentario(new[] { a }).Escritas);
        else
        {
            var antes = SelloArchivo.De(a);
            File.SetLastWriteTimeUtc(a, new DateTime(2026, 6, 6, 0, 0, 0, DateTimeKind.Utc));   // como Mp3Gain
            motor.VolumenAjustado(a, antes);
        }
        var b = Destino("Pop", nombre);
        File.Move(Path.Combine(Path.GetDirectoryName(a)!, nombre), b);

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Assert.True(motor.Applied.Contains(b));
        Assert.Equal(7, motor.Fichas.Obtener(b)?.Energia);
        if (con == "Editor") Assert.Equal("Artista nuevo", Assert.Single(biblioteca.Tracks).Artist);
    }

    // Al cerrar se guarda la caché de escaneo. Con la ruta de antes dentro, la biblioteca se abría con la
    // canción repetida y Duplicados la daba por copia hasta que terminaba la comprobación.
    [Fact]
    public async Task Al_abrir_despues_de_renombrarla_no_reaparece_la_de_antes()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var editor = new Etiquetador.App.ViewModels.EditorViewModel(motor) { SelectedTrack = biblioteca.Tracks.Single() };
        editor.FileName = "Tema nuevo.mp3";
        await editor.SaveCommand.ExecuteAsync(null);
        Cerrar(motor);

        var otra = Biblioteca();

        Assert.True(await otra.CargarDesdeCacheAsync());
        Assert.Equal("Tema nuevo.mp3", Assert.Single(otra.Tracks).FileName);
        Assert.Equal(7, new AlmacenFichas(_paths.FichasDjPath).Obtener(otra.Tracks[0].FilePath)?.Energia);
    }

    private static IReadOnlyList<string> Cerrar(AppEngine motor)
    {
        typeof(AppEngine).GetField("<Listo>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(motor, true);
        return motor.GuardarTodo("al cerrar");
    }

    // La fecha cambia al moverla a un USB en FAT32 (de dos en dos segundos) o exFAT (centésimas), que es donde
    // la llevan muchos DJs: sus medidas también tienen que valer con la fecha nueva.
    [Theory]
    [InlineData(6, 0)]
    [InlineData(5, 120)]
    public async Task Al_moverla_a_un_disco_que_redondea_la_fecha_conserva_todo(int segundo, int milesima)
    {
        var a = Cancion("Descargas", "Tema.mp3");
        File.SetLastWriteTimeUtc(a, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567));
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var b = Destino("USB", "Tema.mp3");
        File.Move(a, b);
        File.SetLastWriteTimeUtc(b, new DateTime(2026, 1, 2, 3, 4, segundo, milesima, DateTimeKind.Utc));

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Comprobar(motor, b, true);
        Comprobar(motor, a, false);
    }

    // «Mover y reemplazar»: la versión buena de Descargas, sobre la antigua. En esa ruta ya había una canción
    // conocida, y se quedaba con la ficha de la reemplazada.
    [Fact]
    public async Task La_que_reemplaza_a_otra_llega_con_lo_suyo()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var b = Cancion("Pop", "Tema.mp3", marcos: 40);
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        motor.Fichas.Poner(b, new FichaDj { Energia = 2 });
        File.Move(a, b, overwrite: true);

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Comprobar(motor, b, true);
        Comprobar(motor, a, false);
        // Puede que la reemplazada siga existiendo con otro nombre: su ficha no se pierde.
        var guardadas = new AlmacenFichas(_paths.FichasDjPath);
        Assert.Equal(2, guardadas.Obtener(guardadas.Rutas.Single(r => r != b))?.Energia);

        // Y la siguiente versión que se descargue con ese nombre no la hereda, ni se la pasa a la buena.
        Cancion("Descargas", "Tema.mp3", marcos: 50);
        await biblioteca.ScanAsync();
        Assert.Null(motor.Fichas.Obtener(a));
        File.Move(a, b, overwrite: true);
        await biblioteca.ScanAsync();
        Assert.Equal(7, motor.Fichas.Obtener(b)?.Energia);
    }

    // Se archiva la versión antigua y se pone la nueva en su lugar; con tres, además se archiva otra. Emparejar
    // solo la que deja un hueco escribía su ficha encima de la de una canción que sigue en la biblioteca.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Al_poner_una_en_el_sitio_de_otra_que_se_ha_movido_cada_una_sigue_con_lo_suyo(int cuantas)
    {
        var sitios = new[] { "Descargas", "Pop", "Antiguas", "Baúl" };
        var antes = Enumerable.Range(0, cuantas).Select(i => Cancion(sitios[i], "Tema.mp3", marcos: 25 + i)).ToArray();
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, antes);
        for (var i = 0; i < cuantas; i++) motor.Fichas.Poner(antes[i], new FichaDj { Energia = i + 1 });
        for (var i = cuantas - 1; i >= 0; i--) File.Move(antes[i], Destino(sitios[i + 1], "Tema.mp3"));

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        var guardadas = new AlmacenFichas(_paths.FichasDjPath);
        Assert.Equal(cuantas, guardadas.Count);
        for (var i = 0; i < cuantas; i++)
        {
            var ahora = Destino(sitios[i + 1], "Tema.mp3");
            Assert.Equal(i + 1, guardadas.Obtener(ahora)?.Energia);
            Assert.Equal(-3, motor.Loudness.Get(ahora)?.GananciaAplicada);
            Assert.True(motor.Applied.Contains(ahora));
            Assert.Contains(ahora, motor.Config.VolumenCancionesExcluidas);
        }
        Assert.False(motor.Applied.Contains(antes[0]));
        // Y al moverlas otra vez, también: lo leído de cada una tiene que haber quedado en su sitio.
        for (var i = 0; i < cuantas; i++) File.Move(Destino(sitios[i + 1], "Tema.mp3"), Destino("Final " + i, "Tema.mp3"));
        await biblioteca.ScanAsync();
        for (var i = 0; i < cuantas; i++) Assert.Equal(i + 1, motor.Fichas.Obtener(Destino("Final " + i, "Tema.mp3"))?.Energia);
    }

    // Y si no se sabe adónde ha ido la que estaba (hay dos copias suyas), no se toca nada de ninguna de las dos.
    [Fact]
    public async Task No_se_escribe_encima_de_una_que_sigue_ahi_sin_saber_donde()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var b = Cancion("Pop", "Tema.mp3", marcos: 40);
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        motor.Fichas.Poner(b, new FichaDj { Energia = 2 });
        File.Copy(b, Destino("Antiguas", "Tema.mp3"));
        File.Copy(b, Destino("Copia", "Tema.mp3"));
        File.Move(a, b, overwrite: true);

        await biblioteca.ScanAsync();

        Assert.Equal(7, motor.Fichas.Obtener(a)?.Energia);
        Assert.Equal(2, motor.Fichas.Obtener(b)?.Energia);
        Assert.True(motor.Applied.Contains(a));
        Assert.False(motor.Applied.Contains(b));
    }

    // El guardado de un escaneo va en segundo plano y puede terminar cuando el siguiente ya ha encontrado otras
    // movidas: dar por guardadas también estas dejaba sus fichas en la ruta de antes para siempre.
    [Fact]
    public async Task El_guardado_de_un_escaneo_no_da_por_guardadas_las_del_siguiente()
    {
        var (uno, dos) = (Cancion("Descargas", "Uno.mp3"), Cancion("Descargas", "Dos.mp3"));
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, uno, dos);
        File.Move(uno, Destino("Pop", "Uno.mp3"));
        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;
        var primero = biblioteca.AvisosConMovidas;
        File.Move(dos, Destino("Pop", "Dos.mp3"));
        biblioteca.AlEscanear = e =>
        {
            biblioteca.MovidasGuardadas(primero);   // lo último que hace el guardado del primero
            motor.TrasEscanear(e);
        };

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;
        Assert.Empty(Cerrar(motor));

        var guardadas = new AlmacenFichas(_paths.FichasDjPath);
        Assert.Equal(7, guardadas.Obtener(Destino("Pop", "Uno.mp3"))?.Energia);
        Assert.Equal(7, guardadas.Obtener(Destino("Pop", "Dos.mp3"))?.Energia);
    }

    // OneDrive o un antivirus tienen cogido fichas-dj.json justo cuando se detecta la movida. Si se guardase la
    // caché de escaneo, no se volvería a emparejar, y la ficha se quedaría en la ruta de antes para siempre.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_la_ficha_no_se_puede_guardar_no_se_pierde(bool libreAlCerrar)
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        Assert.Equal("", motor.Fichas.Guardar());
        var b = Destino("Pop", "Tema.mp3");
        File.Move(a, b);
        // Con una carpeta en su sitio no se puede escribir en ningún sistema.
        File.Move(_paths.FichasDjPath, _paths.FichasDjPath + ".aparte");
        Directory.CreateDirectory(_paths.FichasDjPath);
        void Liberar()
        {
            Directory.Delete(_paths.FichasDjPath);
            File.Move(_paths.FichasDjPath + ".aparte", _paths.FichasDjPath);
        }

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;
        await biblioteca.RefrescarAsync(new[] { b });   // otro guardado de la caché de escaneo en la misma sesión
        await motor.GuardadoDeMovidas;
        if (libreAlCerrar) Liberar();
        Assert.Equal(libreAlCerrar, Cerrar(motor).Count == 0);
        if (!libreAlCerrar) Liberar();

        var otra = Biblioteca();
        var siguiente = Motor(otra);
        await otra.ScanAsync();
        Assert.Equal(7, siguiente.Fichas.Obtener(b)?.Energia);
        Assert.True(siguiente.Applied.Contains(b));
    }

    // Lo mismo si lo que está bloqueado, desde que se abre, es el archivo que hay que leer. Cada uno por separado: el
    // de las fichas ya da error al guardar, y el de las aplicadas no tiene nada que guardar.
    [Theory]
    [InlineData("fichas-dj.json")]
    [InlineData("aplicadas.json")]
    [InlineData("identificacion.json")]
    public async Task Si_no_se_pudieron_leer_se_emparejan_la_proxima_vez(string bloqueado)
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var primera = Motor(biblioteca, a);
        Assert.Equal("", primera.Fichas.Guardar());
        Cerrar(primera);
        var b = Destino("Pop", "Tema.mp3");
        File.Move(a, b);

        biblioteca = Biblioteca();
        using (new FileStream(Path.Combine(_paths.DataDir, bloqueado), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var bloqueada = Motor(biblioteca);
            await biblioteca.ScanAsync();
            await bloqueada.GuardadoDeMovidas;
            Cerrar(bloqueada);
        }

        var otra = Biblioteca();
        var siguiente = Motor(otra);
        await otra.ScanAsync();
        Assert.Equal(7, siguiente.Fichas.Obtener(b)?.Energia);
        Assert.True(siguiente.Applied.Contains(b));
        Assert.True(siguiente.Identificacion.TieneRespuesta(b));
    }

    // Lo que mueve BeatTag no se vuelve a emparejar: si el archivo de respuestas estaba bloqueado al abrir, hay que
    // leerlo antes de mover, o la respuesta, quizá pagada, se queda en la ruta de antes.
    [Fact]
    public async Task Lo_que_mueve_BeatTag_conserva_su_respuesta_aunque_no_se_pudiera_leer_al_abrir()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        Cerrar(Motor(biblioteca, a));

        AppEngine motor;
        using (new FileStream(_paths.IdentificacionCachePath, FileMode.Open, FileAccess.Read, FileShare.None)) motor = Motor(Biblioteca());
        var (b, antes) = (Destino("Pop", "Tema.mp3"), SelloArchivo.De(a));
        File.Move(a, b);
        motor.SeguirTraslado(a, b, antes);
        Cerrar(motor);

        var guardadas = Motor(Biblioteca()).Identificacion;
        Assert.Equal((false, true), (guardadas.TieneRespuesta(a), guardadas.TieneRespuesta(b)));
    }

    // Volver a emparejarlas en la sesión siguiente, porque un archivo de datos estuviera bloqueado, no puede cruzar lo
    // de la nueva y lo de la que ocupaba su sitio, ni quitarles la ganancia.
    [Theory]
    [InlineData("fichas-dj.json", "al abrir")]
    [InlineData("aplicadas.json", "al abrir")]
    [InlineData("marcas-aplicar.json", "al abrir")]
    [InlineData("identificacion.json", "al abrir")]
    [InlineData("aplicadas.json", "hasta cerrar")]
    [InlineData("identificacion.json", "hasta cerrar")]
    [InlineData("descartadas.json", "al guardar")]
    public async Task Al_abrir_otra_vez_no_se_cruza_lo_de_una_y_la_que_ocupaba_su_sitio(string nombre, string bloqueado)
    {
        var (a, b) = (Cancion("Descargas", "Tema.mp3"), Cancion("Pop", "Tema.mp3", marcos: 40));
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a, b);
        motor.Fichas.Poner(b, new FichaDj { Energia = 2 });
        Assert.Equal("", motor.Fichas.Guardar());
        Cerrar(motor);
        var c = Destino("Antiguas", "Tema.mp3");
        File.Move(b, c);
        File.Move(a, b);

        var archivo = Path.Combine(_paths.DataDir, nombre);
        biblioteca = Biblioteca();
        using (var retenido = bloqueado == "al guardar" ? null : new FileStream(archivo, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            motor = Motor(biblioteca);
            if (bloqueado == "al abrir") retenido!.Dispose();
            if (bloqueado == "al guardar") { File.Move(archivo, archivo + ".aparte"); Directory.CreateDirectory(archivo); }
            await motor.Fingerprints.CargarAsync();
            await biblioteca.ScanAsync();
            await motor.GuardadoDeMovidas;
            Cerrar(motor);
        }
        if (bloqueado == "al guardar") { Directory.Delete(archivo); File.Move(archivo + ".aparte", archivo); }

        var enLaRutaDeAntes = bloqueado == "al abrir" ? "" : nombre;
        for (var sesion = 0; sesion < 2; sesion++)
        {
            biblioteca = Biblioteca();
            motor = Motor(biblioteca);
            await biblioteca.ScanAsync();
            await motor.GuardadoDeMovidas;
            Cerrar(motor);
            Assert.Equal(7, motor.Fichas.Obtener(b)?.Energia);
            Assert.Equal(2, motor.Fichas.Obtener(c)?.Energia);
            Assert.All(new[] { b, c }, r =>
            {
                Assert.Equal(-3, motor.Loudness.Get(r)?.GananciaAplicada);
                Assert.NotNull(motor.Fingerprints.Get(r));
                Assert.True(motor.Marks.Get(r));
                Assert.True(motor.Applied.Contains(r) || enLaRutaDeAntes == "aplicadas.json");
                Assert.True(motor.Ignored.Contains(r) || enLaRutaDeAntes == "descartadas.json");
            });
        }
    }

    // «Favoritas» enlaza a «House», y cada canción salía dos veces. Ahora solo sale la de House: la ficha puesta
    // en la otra fila tiene que pasar a ella, sin quitar la que ya tuviera.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_puesto_en_la_fila_de_un_enlace_pasa_a_la_que_queda(bool conFicha)
    {
        var real = Cancion("House", "Tema.mp3");
        LibraryScannerTests.EnlazarCarpeta(Path.Combine(_musica, "Favoritas"), Path.Combine(_musica, "House"));
        var porEnlace = Path.Combine(_musica, "Favoritas", "Tema.mp3");
        var s = SelloArchivo.De(real);
        File.WriteAllText(_paths.ScanCachePath, JsonSerializer.Serialize(new[] { real, porEnlace }.ToDictionary(r => r,
            _ => new ScanCache.Entry { M = s.M, S = s.S, Ti = "Tema", Du = 200, Sr = 44100, Bp = 95 })));
        var biblioteca = Biblioteca();
        var motor = Motor(biblioteca, porEnlace);
        if (conFicha) motor.Fichas.Poner(real, new FichaDj { Energia = 3 });

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Assert.Equal(real, Assert.Single(biblioteca.Tracks).FilePath);
        Assert.True(motor.Applied.Contains(real));
        Assert.True(motor.Ignored.Contains(real));
        Assert.True(motor.AudioAceptadas.Contains(real));
        Assert.Contains(real, motor.Config.VolumenCancionesExcluidas);
        Assert.Equal(-3, motor.Loudness.Get(real)?.GananciaAplicada);
        Assert.True(motor.Identificacion.TieneRespuesta(real));
        Assert.NotNull(motor.Fingerprints.Get(real));
        Assert.Equal(conFicha ? 3 : 7, motor.Fichas.Obtener(real)?.Energia);
        Assert.Equal(conFicha ? 7 : null, motor.Fichas.Obtener(porEnlace)?.Energia);
        Assert.Equal(conFicha ? 3 : 7, new AlmacenFichas(_paths.FichasDjPath).Obtener(real)?.Energia);
    }

    // La carpeta se ha movido y se ha dejado un enlace en su sitio, para lo que la busque por la ruta de antes. El
    // archivo se sigue viendo por ella, pero las canciones están en la nueva.
    [Fact]
    public async Task Al_mover_una_carpeta_y_dejar_un_enlace_en_su_sitio_conservan_todo()
    {
        var a = Cancion("House", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var b = Destino("Generos", "House");
        Directory.Move(Path.Combine(_musica, "House"), b);
        LibraryScannerTests.EnlazarCarpeta(Path.Combine(_musica, "House"), b);

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        b = Path.Combine(b, "Tema.mp3");
        Assert.Equal(b, Assert.Single(biblioteca.Tracks).FilePath);
        Comprobar(motor, b, true);
        Comprobar(motor, a, false);
    }

    // Las dos filas de un archivo pueden saber cosas distintas de su volumen: una se ajustó y la otra se midió
    // después. Se queda la medida que vale y la ganancia que se conozca, esté en la que esté.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Al_quedarse_con_una_ruta_no_se_pierde_la_ganancia(bool valeLaQueQueda)
    {
        var real = Cancion("House", "Tema.mp3");
        var porEnlace = Path.Combine(_musica, "Favoritas", "Tema.mp3");
        var s = SelloArchivo.De(real);
        object Medida(bool vale) => vale ? new { s.M, s.S, Lufs = -12.0, Peak = -3.0 } : new { M = 1L, s.S, Lufs = -9.0, Peak = 0.0, G = -3.0 };
        File.WriteAllText(_paths.LoudnessCachePath, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [real] = Medida(valeLaQueQueda), [porEnlace] = Medida(!valeLaQueQueda),
        }));
        var medidas = new LoudnessScanner(_paths.LoudnessCachePath);

        medidas.Juntar(porEnlace, real);

        Assert.Equal(-12, medidas.Get(real)?.Lufs);
        Assert.Equal(-3, medidas.Get(real)?.GananciaAplicada);
    }

    // Y si BeatTag se cierra entre medias, que es cuando se suele ordenar la música por fuera.
    [Fact]
    public async Task Al_cerrar_queda_guardado_lo_que_permite_reconocerlas()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var antes = SelloArchivo.De(a);
        File.SetLastWriteTimeUtc(a, new DateTime(2026, 6, 6, 0, 0, 0, DateTimeKind.Utc));
        motor.VolumenAjustado(a, antes);
        Assert.Empty(Cerrar(motor));
        var b = Destino("Pop", "Tema.mp3");
        File.Move(a, b);

        var movidas = new ScanCache(_paths.ScanCachePath).SeguirMovidas(new HashSet<string> { b }, new[] { _musica });

        Assert.Equal((a, b, null), Assert.Single(movidas));
    }

    [Fact]
    public async Task Una_copia_no_se_lleva_lo_del_original()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        var b = Destino("Pop", "Tema.mp3");
        File.Copy(a, b);   // conserva la fecha

        await biblioteca.ScanAsync();

        Assert.Equal(2, biblioteca.Tracks.Count);
        Comprobar(motor, a, true);
        Comprobar(motor, b, false);
    }

    // Dos archivos iguales con el mismo nombre: no se puede saber cuál es cuál, ni al llegar ni al irse.
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task Con_dos_candidatas_iguales_no_se_toca_nada(int antes, int despues)
    {
        var origenes = Enumerable.Range(0, antes).Select(i => Cancion("Antes " + i, "Tema.mp3")).ToArray();
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, origenes[0]);
        var destinos = Enumerable.Range(0, despues).Select(i => Destino("Después " + i, "Tema.mp3")).ToArray();
        foreach (var d in destinos) File.Copy(origenes[0], d);
        foreach (var o in origenes) File.Delete(o);

        await biblioteca.ScanAsync();

        Assert.True(motor.Applied.Contains(origenes[0]));
        Assert.All(destinos, d => Assert.False(motor.Applied.Contains(d)));
    }

    // Mismo nombre, pero otro archivo: otra versión (tamaño) u otra fecha, más allá de lo que redondea un disco.
    [Theory]
    [InlineData(26, 0)]
    [InlineData(25, 3)]
    public async Task Otro_archivo_con_el_mismo_nombre_no_es_la_movida(int marcos, int segundosDespues)
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var fecha = File.GetLastWriteTimeUtc(a);
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        File.Delete(a);
        var b = Cancion("Pop", "Tema.mp3", marcos);
        File.SetLastWriteTimeUtc(b, fecha.AddSeconds(segundosDespues));

        await biblioteca.ScanAsync();

        Assert.True(motor.Applied.Contains(a));
        Assert.False(motor.Applied.Contains(b));
    }

    // El disco externo sin conectar y su copia de seguridad recién añadida a la biblioteca: cuando vuelva,
    // sus canciones tienen que seguir con lo suyo. También si se llega a él por un enlace de la biblioteca.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lo_de_un_disco_desconectado_no_se_da_por_movido(bool porEnlace)
    {
        var usb = Directory.CreateDirectory(Path.Combine(_dir, "USB")).FullName;
        var u = Path.Combine(usb, "Tema.mp3");
        Mp3Fixture.WriteMinMp3(u);
        if (porEnlace) LibraryScannerTests.EnlazarCarpeta(Path.Combine(_musica, "Externo"), usb);
        var a = porEnlace ? Path.Combine(_musica, "Externo", "Tema.mp3") : u;
        var biblioteca = porEnlace ? Biblioteca() : Biblioteca(null, _musica, usb);
        await biblioteca.ScanAsync();
        Assert.Equal(a, Assert.Single(biblioteca.Tracks).FilePath);
        var motor = Motor(biblioteca, a);
        var b = Destino("Copia", "Tema.mp3");
        File.Copy(u, b);
        Directory.Move(usb, usb + "_desenchufado");

        await biblioteca.ScanAsync();
        Assert.True(motor.Applied.Contains(a));
        Assert.False(motor.Applied.Contains(b));

        Directory.Move(usb + "_desenchufado", usb);
        await biblioteca.ScanAsync();
        Comprobar(motor, a, true);
    }

    // El disco se desconecta mientras se está mirando qué falta: lo que no se encontró no se puede dar por borrado.
    [Fact]
    public void Lo_de_un_disco_que_se_desconecta_al_mirarlo_no_se_da_por_borrado()
    {
        var a = Path.Combine(Path.GetDirectoryName(Cancion("Pop", "Otra.mp3"))!, "Tema.mp3");
        IEnumerable<string> Buscadas(bool desconectar)
        {
            yield return a;
            if (desconectar) Directory.Move(_musica, _musica + "_desenchufado");   // con «a» ya mirada
        }

        Assert.Equal(a, Assert.Single(Etiquetador.Core.Rutas.YaNoExisten(Buscadas(false), new[] { _musica })));
        Assert.Empty(Etiquetador.Core.Rutas.YaNoExisten(Buscadas(true), new[] { _musica }));
    }

    // Una carpeta a la que se le quita el permiso: sus canciones no se ven, pero siguen ahí.
    [Fact]
    public void Lo_de_una_carpeta_sin_permiso_no_se_da_por_borrado()
    {
        var a = Cancion("Privada", "Tema.mp3");
        using var _ = LibraryScannerTests.SinPermiso(Path.GetDirectoryName(a)!);
        // Con una cuenta de administrador (los equipos de integración continua) la denegación puede no surtir
        // efecto; ahí no se puede reproducir el caso y la prueba no tiene nada que comprobar.
        if (File.Exists(a)) return;

        Assert.Empty(Etiquetador.Core.Rutas.YaNoExisten(new[] { a }, new[] { _musica }));
    }

    // Las huellas de lo que ya no existe se quitan tras escanear, pero no las de un disco sin conectar ni la de
    // una canción movida, que primero la sigue.
    [Fact]
    public async Task Las_huellas_de_canciones_borradas_se_quitan_y_las_demas_se_quedan()
    {
        var usb = Directory.CreateDirectory(Path.Combine(_dir, "USB")).FullName;
        var enUsb = Path.Combine(usb, "En el USB.mp3");
        Mp3Fixture.WriteMinMp3(enUsb);
        var fuera = Path.Combine(_dir, "De una carpeta ya quitada.mp3");
        Mp3Fixture.WriteMinMp3(fuera);
        var (borrada, movida, sigue) = (Cancion("Pop", "Borrada.mp3"), Cancion("Pop", "Movida.mp3"), Cancion("Pop", "Sigue.mp3"));
        var biblioteca = Biblioteca(null, _musica, usb);
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, borrada, movida, sigue, enUsb, fuera);
        await motor.Fingerprints.CargarAsync();
        File.Delete(borrada);
        File.Delete(fuera);
        var destino = Destino("House", "Movida.mp3");
        File.Move(movida, destino);
        Directory.Move(usb, usb + "_desenchufado");

        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        var guardadas = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(_paths.FingerprintCachePath))!;
        Assert.Equal(new[] { destino, sigue, enUsb, fuera }.Order(), guardadas.Keys.Order());
    }

    // Leerlas solo para podar serían más de cien megas en cada escaneo.
    [Fact]
    public async Task Quitar_huellas_no_obliga_a_leerlas()
    {
        var a = Cancion("Pop", "Borrada.mp3");
        var biblioteca = Biblioteca();
        await biblioteca.ScanAsync();
        var motor = Motor(biblioteca, a);
        File.Delete(a);

        await biblioteca.ScanAsync();
        Privado(motor, "EsperarColaDeHuellas");

        Assert.False(motor.Fingerprints.EstaCargada);
    }

    private static void Privado(AppEngine motor, string metodo)
        => typeof(AppEngine).GetMethod(metodo, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(motor, null);

    // Las carpetas cambian a mitad de un escaneo y lo leído se descarta: la segunda vuelta ya encuentra la
    // caché al día, así que las parejas de la primera no se pueden perder con ella. Y entre las dos se vuelve a
    // mover, a discos que redondean la fecha: sus medidas tienen que seguirla en los dos pasos.
    [Fact]
    public async Task Un_escaneo_descartado_a_mitad_no_pierde_las_movidas()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        var otra = Directory.CreateDirectory(Path.Combine(_dir, "Otra")).FullName;
        LibraryStore biblioteca = null!;
        AppEngine motor = null!;
        var (b, c) = (Destino("Pop", "Tema.mp3"), Destino("House", "Tema.mp3"));
        void Mover(string de, string a)
        {
            File.Move(de, a);
            File.SetLastWriteTimeUtc(a, File.GetLastWriteTimeUtc(a).AddSeconds(1));
        }
        var cambiar = false;
        CarpetaRecorrida Recorrer(string r)
        {
            if (cambiar) { cambiar = false; biblioteca.AddFolder(otra); }
            else if (File.Exists(b))   // la segunda vuelta
            {
                Privado(motor, "EsperarColaDeHuellas");   // su huella la sigue en segundo plano
                Mover(b, c);
            }
            return LibraryScanner.Recorrer(r);
        }
        biblioteca = Biblioteca(Recorrer);
        await biblioteca.ScanAsync();
        motor = Motor(biblioteca, a);
        Mover(a, b);

        cambiar = true;
        await biblioteca.ScanAsync();
        await motor.GuardadoDeMovidas;

        Comprobar(motor, c, true);
        Comprobar(motor, b, false);
        Comprobar(motor, a, false);
    }

    // La aplicación se cierra a la fuerza justo después de escanear, sin haber guardado lo que las sigue: la
    // caché de escaneo tampoco se ha guardado, y el siguiente arranque las vuelve a emparejar.
    [Fact]
    public async Task Si_se_cierra_sin_guardar_el_siguiente_arranque_las_encuentra_otra_vez()
    {
        var a = Cancion("Descargas", "Tema.mp3");
        await Biblioteca().ScanAsync();
        var b = Destino("Pop", "Tema.mp3");
        File.Move(a, b);
        var cortada = Biblioteca();
        cortada.AlEscanear = _ => { };   // no llega a guardar nada
        await cortada.ScanAsync();

        var biblioteca = Biblioteca();
        var motor = Motor(biblioteca, b);   // solo para conectarlo: lo de «a» se pone ahora
        motor.Applied.Remove(b);
        motor.Applied.Add(a);
        await biblioteca.ScanAsync();

        Assert.True(motor.Applied.Contains(b));
        Assert.False(motor.Applied.Contains(a));
    }
}
