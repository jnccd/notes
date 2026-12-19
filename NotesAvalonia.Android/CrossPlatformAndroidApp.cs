using System;
using Android.App;
using Android.Util;
using Avalonia;
using Avalonia.Android;
using Android.Runtime;

namespace NotesAvalonia.Android;

[Application]
public class CrossPlatformAndroidApp : AvaloniaAndroidApplication<CrossPlatformAvaloniaApp>
{
    protected CrossPlatformAndroidApp(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();

        // Mirror the shared log to logcat: on a release build the log file is only reachable through
        // the app's "Show Logs" view, while `adb logcat -s NotesApp` works from the PC. Logcat
        // truncates long lines, so exception traces are split into chunks.
        Notes.Interface.Logger.OnLog = (message, level) =>
        {
            try
            {
                const int maxChunk = 3000;
                for (int i = 0; i < Math.Max(message.Length, 1); i += maxChunk)
                {
                    string chunk = message.Length == 0 ? "" : message.Substring(i, Math.Min(maxChunk, message.Length - i));
                    if (level == Notes.Interface.LogLevel.Warn)
                        Log.Warn("NotesApp", chunk);
                    else if (level == Notes.Interface.LogLevel.Error || level == Notes.Interface.LogLevel.Fatal)
                        Log.Error("NotesApp", chunk);
                    else
                        Log.Info("NotesApp", chunk);
                }
            }
            catch { }
        };
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}