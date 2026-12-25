using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Etiquetador.App.Views;

namespace Etiquetador.Tests;

/// <summary>
/// Arrastrar carpetas y canciones a Biblioteca y a Enriquecer. Las vistas no se crean: el primer control
/// que se crea sin plataforma gráfica fija el hilo de la interfaz para todo el proceso de pruebas.
/// </summary>
public class SoltarCarpetasTests
{
    private int _pedidos;

    /// <summary>Un arrastre con los formatos que da Windows; cuenta cuántas veces se pide la lista de archivos.</summary>
    private DataTransfer Arrastre(string formatos)
    {
        var item = new DataTransferItem();
        foreach (var f in formatos.Split('|'))
            if (f == "File") item.Set(DataFormat.File, () => { _pedidos++; return (IStorageItem?)null; });
            else item.Set(DataFormat.CreateBytesPlatformFormat(f), Array.Empty<byte>());
        var datos = new DataTransfer();
        datos.Add(item);
        return datos;
    }

    // Los formatos son los que da el Explorador de Windows 11. Lo de dentro de un .zip llega como archivos
    // pero sin ruta: no se puede añadir, y pedir la lista lo descomprime entero con la ventana parada.
    [Theory]
    [InlineData("File|FileName|FileNameW", true)]                                      // una carpeta
    [InlineData("File|FileName|FileContents|FileNameW|FileGroupDescriptorW", true)]    // una canción
    [InlineData("File", true)]                                                         // otros programas y macOS
    [InlineData("FileGroupDescriptorW|FileContents|File", false)]                      // dentro de un .zip
    [InlineData("Text", false)]
    public void Solo_se_admite_lo_que_esta_en_el_disco(string formatos, bool seAdmite)
    {
        foreach (var vista in new[] { typeof(LibraryView), typeof(EnrichView) })
        {
            var e = new DragEventArgs(DragDrop.DragOverEvent, Arrastre(formatos), null!, default, KeyModifiers.None);
            vista.GetMethod("OnDragOver", BindingFlags.Instance | BindingFlags.NonPublic)!
                 .Invoke(RuntimeHelpers.GetUninitializedObject(vista), [null, e]);
            Assert.Equal(seAdmite ? DragDropEffects.Copy : DragDropEffects.None, e.DragEffects);
        }
        Assert.Equal(0, _pedidos);   // pasar por encima no pide nada

        Assert.Empty(FolderListView.CarpetasSoltadas(Arrastre(formatos)));
        Assert.Equal(seAdmite, _pedidos > 0);
    }

    // Sin fondo, los huecos y la tabla vacía no reciben el ratón: la primera carpeta solo se podía soltar
    // encima de un texto.
    [Theory]
    [InlineData("LibraryView")]
    [InlineData("EnrichView")]
    public void Se_puede_soltar_en_cualquier_punto_de_la_pagina(string vista)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Etiquetador.App", "Views"))) dir = dir.Parent;
        Assert.True(dir != null, "no se encontró el árbol de fuentes desde " + AppContext.BaseDirectory);

        Assert.NotNull(XDocument.Load(Path.Combine(dir!.FullName, "Etiquetador.App", "Views", vista + ".axaml")).Root!.Attribute("Background"));
    }
}
