using System.IO;
using System.Windows.Media.Imaging;

namespace YorteImpact.Services;

/// <summary>Loads any image format the editor can place on the canvas.</summary>
public static class ImageFileLoader
{
    public static bool IsSupported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" or ".psd";

    public static BitmapSource Load(string path)
    {
        if (PsdReader.CanRead(path))
            return PsdReader.Load(path).Bitmap;

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
