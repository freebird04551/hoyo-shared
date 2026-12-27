using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace HoYoShared.App;

internal static class WindowAppearance
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    internal static void Initialize(Window window)
    {
        var workArea = SystemParameters.WorkArea;
        window.Width = Math.Clamp(workArea.Width - 32, 1, 610);
        window.Height = Math.Clamp(workArea.Height - 32, 1, 480);
        window.MinWidth = Math.Min(560, window.Width);
        window.MinHeight = Math.Min(360, window.Height);
        window.Left = workArea.Left + (workArea.Width - window.Width) / 2;
        window.Top = workArea.Top + (workArea.Height - window.Height) / 2;
        window.SourceInitialized += (_, _) => Apply(window);
    }

    static void Apply(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        int dark = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        var color = ((SolidColorBrush)window.Background).Color;
        int caption = color.R | color.G << 8 | color.B << 16;
        _ = DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
        // Older Windows versions ignore unsupported caption color attributes.
    }
}
