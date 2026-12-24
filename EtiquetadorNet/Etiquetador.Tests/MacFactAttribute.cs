namespace Etiquetador.Tests;

/// <summary>
/// Un [Fact] que solo se ejecuta en macOS, para lo que usa de verdad un programa del sistema que no
/// existe en otro sitio (como <see cref="WindowsFactAttribute"/> con las reglas de Windows). En
/// Windows sale como OMITIDA; en la CI se ejecuta.
/// </summary>
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "Usa un programa que solo trae macOS.";
    }
}
