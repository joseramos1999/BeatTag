namespace Etiquetador.Tests;

/// <summary>Un [Theory] que solo se ejecuta en Windows; ver <see cref="WindowsFactAttribute"/>.</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Regla propia de Windows: en otros sistemas no aplica.";
    }
}
