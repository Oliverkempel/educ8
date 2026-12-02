using System.Runtime.InteropServices;

namespace Educ8.App.Gtk.Ui;

/// <summary>
/// Creates a widget under a different C time locale (<c>LC_TIME</c>), then restores it. <c>Gtk.Calendar</c> reads its first
/// weekday from <c>LC_TIME</c> when it is created and has no setting for it; the app's own formatting uses .NET, not the C locale.
/// Call on the UI thread only (the C locale is process-wide).
/// </summary>
internal static class TimeLocale
{
    private const int LcTime = 2; // glibc

    public static T Under<T>(string? locale, Func<T> create)
    {
        if (locale is null) return create();
        var before = Marshal.PtrToStringUTF8(SetLocale(LcTime, null));
        if (before is null || SetLocale(LcTime, locale) == IntPtr.Zero) return create(); // locale not installed: keep the system's
        try
        {
            return create();
        }
        finally
        {
            SetLocale(LcTime, before);
        }
    }

    // DllImport rather than LibraryImport: the latter needs unsafe code. Ansi strings are UTF-8 on Unix.
    [DllImport("libc", EntryPoint = "setlocale", CharSet = CharSet.Ansi)]
#pragma warning disable SYSLIB1054
    private static extern IntPtr SetLocale(int category, string? locale);
#pragma warning restore SYSLIB1054
}
