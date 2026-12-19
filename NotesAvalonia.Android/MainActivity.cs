using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Uri = Android.Net.Uri;

namespace NotesAvalonia.Android;

[Activity(
    Label = "Notes",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/Icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        WidgetUpdateWorker.Init(this);

        // The keyboard must neither resize nor pan the window: resizing it relayouted the focused row
        // and Android dropped the active input connection (IME/focus loss), and the window panning
        // pushed the top of the app off-screen. The shared view moves the notes layout above the
        // keyboard itself (see MainView_KeyboardInsets), so the window can stay as it is.
        Window?.SetSoftInputMode(SoftInput.AdjustNothing);
    }

    protected override void OnResume()
    {
        base.OnResume();
        UpdateWidget();

        // Add url open action
        var app = (CrossPlatformAvaloniaApp)Avalonia.Application.Current!;
        var mainView = ViewModels.ViewModelBase.MainView;
        mainView!.OpenUrlActionsOnSystem.Clear();
        mainView!.OpenUrlActionsOnSystem.Add(new(true, (url) =>
        {
            var intent = new Intent(Intent.ActionView, Uri.Parse(url));
            StartActivity(intent);
        }));
    }

    override protected void OnPause()
    {
        base.OnPause();
        UpdateWidget();
    }

    void UpdateWidget()
    {
        try
        {
            var app = (CrossPlatformAvaloniaApp)Avalonia.Application.Current!;
            if (app.MainViewModel.VirtualRoot == null)
                return;

            var widgetText = WidgetDataRepository.BuildWidgetText(app.MainViewModel.VirtualRoot);
            if (widgetText == null)
            {
                // Nothing to show yet (typical right after startup, before the view is loaded and
                // the config is read); keep whatever the widget currently displays. Logged so the
                // app log tells this apart from a worker that could not fetch anything at all.
                Notes.Interface.Logger.WriteLine($"[Widget] in-app update had no displayable notes ({app.MainViewModel.VirtualRoot.SubNotes?.Count ?? 0} top level) - keeping the displayed text", Notes.Interface.LogLevel.Debug);
                return;
            }

            WidgetDataRepository.SaveData(this, widgetText);
            WidgetDataRepository.RequestUpdate(this);
            Notes.Interface.Logger.WriteLine($"[Widget] in-app update from {app.MainViewModel.VirtualRoot.SubNotes?.Count ?? 0} top level note(s), {widgetText.Length} chars", Notes.Interface.LogLevel.Debug);
        }
        catch (Exception ex)
        {
            // Never let a widget hiccup disturb the activity lifecycle.
            try { Notes.Interface.Logger.WriteLine(DateTime.Now.ToString() + $": Failed to update widget {ex}\n"); } catch { }
        }
    }
}
