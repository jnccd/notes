using System;
using Avalonia;

namespace NotesAvalonia.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // This is a WinExe: an unhandled exception on the UI thread kills the process without any
        // console output. Log it to the app's own log file (the same one "Show Logs" opens) so a
        // silent exit leaves a trace behind.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                Notes.Interface.Logger.WriteLine($"[Fatal] Unhandled exception: {e.ExceptionObject}", Notes.Interface.LogLevel.Fatal);
            }
            catch { }
        };

        BuildAvaloniaApp()
            .StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<CrossPlatformAvaloniaApp>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Windows 10 has a startup race in per-monitor DPI mode: the native window can report
                // its client size in physical pixels before the monitor scale is applied, so the UI is
                // laid out for a doubled window and only the top-left quarter is visible until the
                // window gets resized. A single system-wide DPI scale avoids the per-monitor
                // transition entirely (the window is bitmap-scaled instead when moved to a display
                // with a different scale).
                DpiAwareness = Win32DpiAwareness.SystemDpiAware,
            })
            .WithInterFont()
            .LogToTrace();
}
