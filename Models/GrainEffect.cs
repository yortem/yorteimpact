using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace YorteImpact.Models;

/// <summary>Grain textures available on a shape or image.</summary>
public enum GrainStyle
{
    Fine,
    Film,
    Coarse,
}

/// <summary>
/// Non-destructive grain overlay. The texture brushes are generated once and
/// shared; only the enabled state, type and intensity are persisted.
/// </summary>
public sealed class GrainEffect : INotifyPropertyChanged
{
    private bool _enabled;
    private GrainStyle _style = GrainStyle.Fine;
    private double _intensity = 35;

    private static readonly Brush FineBrush = BuildBrush(160, 1, false, 17);
    private static readonly Brush FilmBrush = BuildBrush(160, 1, true, 31);
    private static readonly Brush CoarseBrush = BuildBrush(144, 3, false, 53);

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (Set(ref _enabled, value)) Raise(nameof(IsEnabled));
        }
    }

    public bool IsEnabled => _enabled;

    public GrainStyle Style
    {
        get => _style;
        set
        {
            if (!Set(ref _style, value)) return;
            Raise(nameof(Brush));
        }
    }

    /// <summary>Grain strength in percent.</summary>
    public double Intensity
    {
        get => _intensity;
        set
        {
            if (Set(ref _intensity, Math.Clamp(value, 0, 100)))
                Raise(nameof(Opacity));
        }
    }

    public Brush Brush => _style switch
    {
        GrainStyle.Film => FilmBrush,
        GrainStyle.Coarse => CoarseBrush,
        _ => FineBrush,
    };

    public double Opacity => Math.Clamp(_intensity / 100.0 * 0.55, 0, 0.55);

    public void CopyFrom(GrainEffect other)
    {
        Enabled = other.Enabled;
        Style = other.Style;
        Intensity = other.Intensity;
    }

    public GrainEffect Clone()
    {
        var copy = new GrainEffect();
        copy.CopyFrom(this);
        return copy;
    }

    private static Brush BuildBrush(int size, int cell, bool colored, int seed)
    {
        var pixels = new byte[size * size * 4];
        var random = new Random(seed);
        for (int top = 0; top < size; top += cell)
        {
            for (int left = 0; left < size; left += cell)
            {
                int alpha = random.Next(0, 256);
                int baseValue = random.Next(0, 2) == 0 ? 255 : 0;
                int r = colored ? ClampChannel(baseValue + random.Next(-40, 41)) : baseValue;
                int g = colored ? ClampChannel(baseValue + random.Next(-40, 41)) : baseValue;
                int b = colored ? ClampChannel(baseValue + random.Next(-40, 41)) : baseValue;
                byte a = (byte)alpha;
                byte pb = (byte)(b * alpha / 255);
                byte pg = (byte)(g * alpha / 255);
                byte pr = (byte)(r * alpha / 255);
                for (int y = top; y < top + cell && y < size; y++)
                {
                    for (int x = left; x < left + cell && x < size; x++)
                    {
                        int i = (y * size + x) * 4;
                        pixels[i] = pb;
                        pixels[i + 1] = pg;
                        pixels[i + 2] = pr;
                        pixels[i + 3] = a;
                    }
                }
            }
        }

        var bitmap = BitmapSource.Create(size, size, 96, 96,
            PixelFormats.Pbgra32, null, pixels, size * 4);
        bitmap.Freeze();
        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size, size),
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    private static int ClampChannel(int value) => Math.Clamp(value, 0, 255);

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        Raise(name ?? string.Empty);
        return true;
    }

    private void Raise(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
