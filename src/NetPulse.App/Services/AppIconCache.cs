using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetPulse.App.Services;

public sealed class AppIconCache
{
    private readonly ConcurrentDictionary<string, ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    private ImageSource? _defaultIcon;

    public ImageSource GetIcon(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) ||
            exePath.StartsWith("System::", StringComparison.Ordinal) ||
            exePath.StartsWith("pid://", StringComparison.Ordinal) ||
            exePath.StartsWith("process://", StringComparison.Ordinal))
        {
            return GetDefaultIcon();
        }

        if (_cache.TryGetValue(exePath, out var cached))
        {
            return cached;
        }

        ImageSource? resolved = null;
        if (File.Exists(exePath))
        {
            try
            {
                using var icon = Icon.ExtractAssociatedIcon(exePath);
                if (icon is not null)
                {
                    var source = Imaging.CreateBitmapSourceFromHIcon(
                        icon.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    resolved = source;
                }
            }
            catch
            {
                // Fallback to app icon.
            }
        }

        resolved ??= GetDefaultIcon();
        if (_cache.Count > 512)
        {
            _cache.Clear();
        }
        _cache[exePath] = resolved;
        return resolved;
    }

    public ImageSource GetDefaultIcon()
    {
        if (_defaultIcon is not null)
        {
            return _defaultIcon;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/Assets/NetPulseIcon.png", UriKind.Absolute);
            bmp.DecodePixelWidth = 32;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            _defaultIcon = bmp;
            return _defaultIcon;
        }
        catch
        {
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 0 }, 4);
            empty.Freeze();
            _defaultIcon = empty;
            return _defaultIcon;
        }
    }
}
