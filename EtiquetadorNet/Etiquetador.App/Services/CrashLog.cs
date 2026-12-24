using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Etiquetador.Core;

namespace Etiquetador.App.Services;

/// <summary>Registro de crashes/errores no controlados con información para depurar.</summary>
public static class CrashLog
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Etiquetador de Musica", "logs");

    /// <summary>Dónde quedan los informes, para poder decírselo al usuario.</summary>
    public static string Carpeta => Dir;

    /// <summary>Instala los manejadores globales de excepciones no controladas.</summary>
    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Write("UnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write("UnobservedTaskException", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>
    /// Red de seguridad de la interfaz: un fallo al pulsar un botón o una opción del menú se
    /// registra y se avisa, pero NO tumba la aplicación (antes, cualquier excepción en un comando era fatal).
    /// Se llama cuando el Dispatcher ya existe (tras inicializar Avalonia).
    /// </summary>
    public static void InstallUiGuard()
    {
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Write("UI", e.Exception);
            Avisar(AppEngine.Current?.Avisos);
            e.Handled = true;   // la app sigue viva
        };
    }

    /// <summary>
    /// Sin este aviso, el botón que fallaba «no hacía nada». El texto es siempre el mismo: si el fallo
    /// viniera de pintar la ventana, uno distinto cada vez volvería a pintarla, y a fallar, en bucle.
    /// </summary>
    internal static void Avisar(AvisosApp? avisos)
    {
        try
        {
            avisos?.Poner("ui", "Ha ocurrido un error inesperado y es posible que la última acción no se haya completado. "
                              + $"El informe está en {Dir}.");
        }
        catch { /* quien protege de los fallos no puede fallar */ }
    }

    public static void Write(string kind, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var file = Path.Combine(Dir, $"crash_{DateTime.Now:yyyyMMdd_HHmmss_fff}.log");
            var sb = new StringBuilder();
            sb.AppendLine($"BeatTag {AppInfo.Version} — {kind} — {DateTime.Now:O}");
            sb.AppendLine($"OS: {Environment.OSVersion} · .NET: {Environment.Version} · 64-bit: {Environment.Is64BitProcess}");
            sb.AppendLine(new string('-', 60));
            sb.AppendLine(ex.ToString());
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
        }
        catch { /* si ni siquiera podemos registrar, no hay nada que hacer */ }
    }
}
