using Edgehop.UI;

namespace Edgehop.Tests;

/// <summary>Reading Windows' app mode (AppsUseLightTheme).</summary>
public sealed class AppThemeTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void AppsUseLightTheme_ZeroMeansDark(int value, bool dark)
    {
        Assert.Equal(dark, AppTheme.IsDarkValue(value));
    }

    [Fact]
    public void MissingOrOddValue_MeansLight()
    {
        Assert.False(AppTheme.IsDarkValue(null));     // older Windows: no app mode
        Assert.False(AppTheme.IsDarkValue("0"));      // not a DWORD
    }
}
