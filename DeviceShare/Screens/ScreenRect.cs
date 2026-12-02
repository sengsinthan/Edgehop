using System.Globalization;

namespace DeviceShare.Screens;

/// <summary>A rectangle in physical pixels (Per-Monitor V2), in virtual-desktop coordinates.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public (int X, int Y) Center => (X + Width / 2, Y + Height / 2);

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height}@{X},{Y}");
}
