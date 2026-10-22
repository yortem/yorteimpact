using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace YorteImpact.Models;

/// <summary>
/// One ready-made layout shown in the Elements sidebar. Cells are normalized
/// (0..1) rectangles; margins and gaps are applied when the template is used.
/// </summary>
public sealed class LayoutTemplate : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Group { get; init; } = "";
    public IReadOnlyList<Rect> Cells { get; init; } = Array.Empty<Rect>();

    private ImageSource? _preview;

    public ImageSource? Preview
    {
        get => _preview;
        set
        {
            if (ReferenceEquals(_preview, value)) return;
            _preview = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
