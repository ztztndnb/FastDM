using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FastDM.Core;

public static class ThemeManager
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkMode { get; private set; }

    public static void ApplyTheme(bool darkMode)
    {
        IsDarkMode = darkMode;
        var app = Application.Current;
        if (app is null)
            return;

        var uri = new Uri(
            darkMode ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml",
            UriKind.Relative);

        var merged = app.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var nextDict = new ResourceDictionary { Source = uri };
        if (existingTheme is not null)
        {
            int idx = merged.IndexOf(existingTheme);
            merged[idx] = nextDict;
        }
        else
        {
            merged.Insert(0, nextDict);
        }

        foreach (Window win in app.Windows)
            ApplyWindowTitleBarTheme(win, darkMode);
    }

    public static void ApplyWindowTitleBarTheme(Window window, bool? darkModeOverride = null)
    {
        try
        {
            bool dark = darkModeOverride ?? IsDarkMode;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                window.SourceInitialized += (_, _) => ApplyWindowTitleBarTheme(window, dark);
                return;
            }
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
        }
        catch
        {
            // 非 Win10/11 环境下忽略 DWM 标题栏暗色属性
        }
    }
}
