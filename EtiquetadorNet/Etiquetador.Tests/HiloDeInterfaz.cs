using System.Collections.Concurrent;
using Avalonia.Threading;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Etiquetador.Tests.MarcoDePruebas", "Etiquetador.Tests")]

namespace Etiquetador.Tests;

/// <summary>Reclama el hilo de la interfaz antes de que empiece ninguna prueba (ver <see cref="HiloDeInterfaz"/>).</summary>
public sealed class MarcoDePruebas : XunitTestFramework
{
    public MarcoDePruebas(IMessageSink mensajes) : base(mensajes) => HiloDeInterfaz.Reclamar();
}

/// <summary>
/// Un hilo fijo para las pruebas que crean controles. Sin plataforma gráfica, Avalonia se queda como hilo de
/// la interfaz con el primero que toca un control o un temporizador, para todo el proceso, y crear un menú en
/// otro lanza una excepción: según qué prueba llegara antes, las que crean vistas pasaban o fallaban.
/// </summary>
internal static class HiloDeInterfaz
{
    private static readonly BlockingCollection<(SendOrPostCallback Que, object? Con)> Cola = new();
    private static readonly Lazy<Thread> Hilo = new(() =>
    {
        using var listo = new ManualResetEventSlim();
        var hilo = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new Contexto());
            _ = Dispatcher.UIThread;
            listo.Set();
            foreach (var (que, con) in Cola.GetConsumingEnumerable()) que(con);
        }) { IsBackground = true, Name = "interfaz de las pruebas" };
        hilo.Start();
        listo.Wait();
        return hilo;
    });

    public static void Reclamar() => _ = Hilo.Value;

    public static Task Ejecutar(Func<Task> prueba)
    {
        var fin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Cola.Add((async _ =>
        {
            try { await prueba(); fin.SetResult(); }
            catch (Exception e) { fin.SetException(e); }
        }, null));
        return fin.Task;
    }

    public static Task Ejecutar(Action prueba) => Ejecutar(() => { prueba(); return Task.CompletedTask; });

    /// <summary>Lo que sigue a cada «await» de la prueba vuelve a este hilo, como en la aplicación.</summary>
    private sealed class Contexto : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => Cola.Add((d, state));
    }
}
