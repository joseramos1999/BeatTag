using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;

namespace Etiquetador.Tests;

/// <summary>El aviso de versión nueva: qué cuenta como nueva, cuánto se pregunta y cuándo se calla.</summary>
public class VersionNuevaTests : IDisposable
{
    private const string Servidor = "api.github.com";
    private readonly MontajeApi _m = new(cache: true);
    public void Dispose() => _m.Dispose();

    [Theory]
    [InlineData("v1.10.0", "1.9.0", "1.10.0")]     // como texto, «1.10.0» va antes que «1.9.0»
    [InlineData("1.11.1", "1.11.0", "1.11.1")]
    [InlineData("v1.11.0", "1.11.0", "")]
    [InlineData("v1.9.0", "1.10.0", "")]           // una compilación más nueva que la publicada
    [InlineData("v1.12.0-beta", "1.11.0", "")]
    [InlineData("ultima", "1.11.0", "")]
    [InlineData("", "1.11.0", "")]
    [InlineData(null, "1.11.0", "")]
    public void Solo_cuenta_una_version_posterior(string? etiqueta, string actual, string esperada)
        => Assert.Equal(esperada, VersionNueva.Posterior(etiqueta, actual));

    [Fact]
    public async Task Se_pregunta_una_vez_al_dia_y_sin_mandar_nada_del_usuario()
    {
        HttpRequestMessage? pedida = null;
        _m.Red.Cuando(Servidor, (_, req, _) => { pedida = req; return Task.FromResult(RedFalsa.Respuesta(req, """{"tag_name":"v99.0.0"}""")); });

        Assert.Equal("99.0.0", await VersionNueva.BuscarAsync(_m.Api));
        Assert.Equal("99.0.0", await VersionNueva.BuscarAsync(_m.Api));

        Assert.Equal("https://api.github.com/repos/joseramos1999/BeatTag/releases/latest", Assert.Single(_m.Red.Pedidas));
        Assert.Null(pedida!.Content);
        Assert.Equal($"User-Agent: {AppInfo.UserAgent}", pedida.Headers.ToString().Trim());

        CaducarLaDeHoy();
        await VersionNueva.BuscarAsync(_m.Api);
        Assert.Equal(2, _m.Red.Pedidas.Count);
    }

    // Un error de GitHub no se repite en cada arranque del día; sin conexión no se ha llegado a preguntar.
    [Fact]
    public async Task Si_GitHub_contesta_con_un_error_no_se_insiste_hasta_el_dia_siguiente()
    {
        _m.Red.Responde(Servidor, """{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);
        Assert.Equal("", await VersionNueva.BuscarAsync(_m.Api));
        Assert.Equal("", await VersionNueva.BuscarAsync(_m.Api));
        Assert.Single(_m.Red.Pedidas);
    }

    [Fact]
    public async Task Sin_conexion_no_dice_nada_y_se_pregunta_en_el_siguiente_arranque()
    {
        var hayRed = false;
        _m.Red.Cuando(Servidor, (_, req, _) => hayRed
            ? Task.FromResult(RedFalsa.Respuesta(req, """{"tag_name":"v99.0.0"}"""))
            : throw new HttpRequestException("sin conexión"));
        Assert.Equal("", await VersionNueva.BuscarAsync(_m.Api));
        hayRed = true;
        Assert.Equal("99.0.0", await VersionNueva.BuscarAsync(_m.Api));
    }

    // De punta a punta: el aviso lleva la dirección, la casilla lo quita y, desactivada, no sale nada a
    // internet. La caché de los catálogos desactivada no cambia el límite de una consulta al día.
    [Fact]
    public async Task El_aviso_lleva_la_direccion_y_la_casilla_lo_apaga_del_todo()
    {
        _m.Red.Responde(Servidor, """{"tag_name":"v99.0.0"}""");
        var motor = MotorDePrueba.Crear(_m.Dir, new Logger());
        motor.Config.Cache = false;
        Assert.True(motor.Config.AvisarVersionNueva);

        await motor.AvisarVersionNuevaAsync(_m.Http);
        await motor.AvisarVersionNuevaAsync(_m.Http);
        var texto = Assert.Single(motor.Avisos.Textos);
        Assert.Contains("99.0.0", texto);
        Assert.Contains(VersionNueva.PaginaDescarga, texto);
        Assert.True(motor.Avisos.Tiene(AppEngine.AvisoVersion));
        Assert.Single(_m.Red.Pedidas);

        var ajustes = (SettingsViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SettingsViewModel));
        typeof(SettingsViewModel).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(ajustes, motor);
        ajustes.AvisarVersionNueva = false;
        Assert.Empty(motor.Avisos.Textos);
        Assert.False(AppConfig.Load(motor.Paths).AvisarVersionNueva);

        CaducarLaDeHoy();
        await motor.AvisarVersionNuevaAsync(_m.Http);
        Assert.Empty(motor.Avisos.Textos);
        Assert.Single(_m.Red.Pedidas);
    }

    // El botón «Ir a la descarga» de la banda sale con este aviso, no con los demás.
    [Fact]
    public void El_boton_de_la_descarga_sale_solo_con_el_aviso_de_version()
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetField("<Engine>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, MotorDePrueba.Crear(_m.Dir, new Logger()));
        var refrescar = typeof(MainViewModel).GetMethod("RefrescarAvisos", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bool ConElBoton() { refrescar.Invoke(vm, null); return vm.HayVersionNueva; }

        vm.Engine.Avisos.Poner("otro", "Una carpeta no está disponible.");
        Assert.False(ConElBoton());
        vm.Engine.Avisos.Poner(AppEngine.AvisoVersion, "Hay una versión nueva.");
        Assert.True(ConElBoton());
        vm.Engine.Avisos.Quitar(AppEngine.AvisoVersion);
        Assert.False(ConElBoton());
    }

    private void CaducarLaDeHoy()
    {
        foreach (var f in Directory.EnumerateFiles(_m.Paths.CacheDir, "*.json", SearchOption.AllDirectories))
            File.SetLastWriteTime(f, DateTime.Now.AddHours(-25));
    }
}
