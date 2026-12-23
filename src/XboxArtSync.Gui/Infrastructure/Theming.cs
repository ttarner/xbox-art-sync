using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace XboxArtSync.Gui.Infrastructure;

/// <summary>
/// Follows the Windows app theme (light/dark), swaps the token dictionary and applies the DWM title bar
/// color and, on Windows 11 22H2+, the Mica system backdrop.
/// </summary>
internal static class Theming
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly Uri LightTokens = new("Theme/Tokens.Light.xaml", UriKind.Relative);
    private static readonly Uri DarkTokens = new("Theme/Tokens.Dark.xaml", UriKind.Relative);
    private static readonly List<Window> Windows = [];

    public static bool IsDark { get; private set; }

    public static void Initialize()
    {
        Apply(ReadSystemIsDark());
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public static void Shutdown() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

    /// <summary>Registers a window for title bar and backdrop updates. Call before it is shown.</summary>
    public static void Attach(Window window)
    {
        Windows.Add(window);
        window.SourceInitialized += (_, _) => ApplyToWindow(window);
        window.Closed += (_, _) => Windows.Remove(window);
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color)) return;
        var dark = ReadSystemIsDark();
        if (dark == IsDark) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            Apply(dark);
            foreach (var window in Windows) ApplyToWindow(window);
        });
    }

    private static bool ReadSystemIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Apply(bool dark)
    {
        IsDark = dark;
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        var tokens = new ResourceDictionary { Source = dark ? DarkTokens : LightTokens };
        var existing = dictionaries.FirstOrDefault(d => d.Source == LightTokens || d.Source == DarkTokens);
        if (existing is null) dictionaries.Insert(0, tokens);
        else dictionaries[dictionaries.IndexOf(existing)] = tokens;
    }

    private static void ApplyToWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        var build = Environment.OSVersion.Version.Build;
        var dark = IsDark ? 1 : 0;
        if (build >= 18985)
            _ = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        var micaApplied = false;
        if (build >= 22621)
        {
            var backdrop = NativeMethods.DwmsbtMainWindow;
            micaApplied = NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0;
            if (micaApplied)
            {
                var margins = new NativeMethods.Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                micaApplied = NativeMethods.DwmExtendFrameIntoClientArea(hwnd, ref margins) == 0;
            }
        }

        if (micaApplied)
        {
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                target.BackgroundColor = Colors.Transparent;
            window.Background = Brushes.Transparent;
        }
        else
        {
            window.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "Bg");
        }
    }

    private static class NativeMethods
    {
        public const int DwmwaUseImmersiveDarkMode = 20;
        public const int DwmwaSystemBackdropType = 38;
        public const int DwmsbtMainWindow = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct Margins
        {
            public int Left, Right, Top, Bottom;
        }

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    }
}
