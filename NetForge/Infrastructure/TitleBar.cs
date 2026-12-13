using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NETFORGE;

/// <summary>Makes the Windows title bar of a secondary window dark or light like the rest of the app (MainWindow does the same for itself).</summary>
public static class TitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            int on = AppTheme.IsDark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
        }
        catch (Exception ex) { AppLog.Error("Title bar: " + ex.Message); }
    }
}
