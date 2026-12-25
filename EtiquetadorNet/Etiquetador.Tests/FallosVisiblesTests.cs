using Etiquetador.App.Services;
using Etiquetador.App.ViewModels;
using Etiquetador.Core;

namespace Etiquetador.Tests;

/// <summary>Un fallo inesperado se dice en pantalla y no se queda solo en el registro.</summary>
public class FallosVisiblesTests : IDisposable
{
    private readonly string _dir = Mp3Fixture.NewTempDir();

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public Task Un_escaneo_que_falla_no_deja_la_pagina_en_Escaneando() => UnSoloHilo.Ejecutar(async () =>
    {
        var config = new AppConfig();
        var store = new LibraryStore(config, () => { }, new ScanCache(Path.Combine(_dir, "scan.json")),
                                     _ => throw new IOException("disco ocupado"));
        store.AddFolder(_dir);
        var vm = new LibraryViewModel(store);

        await vm.ScanAsync();

        Assert.Equal("No se ha podido escanear la biblioteca: disco ocupado. Pulsa «Escanear» para intentarlo de nuevo.", vm.Status);
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public void El_aviso_de_error_inesperado_no_se_repite_aunque_el_error_sea_otro()
    {
        var avisos = new AvisosApp();
        var veces = 0;
        avisos.Cambiado += () => veces++;

        CrashLog.Avisar(avisos);
        CrashLog.Avisar(avisos);
        CrashLog.Avisar(null);   // antes de que haya motor

        Assert.Contains("es posible que la última acción no se haya completado", Assert.Single(avisos.Textos));
        Assert.Contains(CrashLog.Carpeta, avisos.Textos[0]);
        Assert.Equal(1, veces);
    }

    [Fact]
    public void Los_informes_de_error_antiguos_tambien_se_borran()
    {
        string Crear(string nombre, int dias)
        {
            var ruta = Path.Combine(_dir, nombre);
            File.WriteAllText(ruta, "x");
            File.SetLastWriteTime(ruta, DateTime.Now.AddDays(-dias));
            return nombre;
        }
        Crear("beattag_20260101_100000.log", 40);
        Crear("crash_20260101_100000_000.log", 40);
        var quedan = new[] { Crear("crash_20260201_100000_000.log", 10), Crear("notas.log", 40) };

        Assert.Equal(2, Logger.PruneOldLogs(_dir));

        Assert.Equal(quedan, Directory.GetFiles(_dir).Select(Path.GetFileName).Order());
    }
}
