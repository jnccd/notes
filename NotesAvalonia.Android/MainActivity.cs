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
            // The widget's cached note tree is refreshed from the app's current tree (Config's
            // payload for the current user - the same objects LoadConfig/ReceivePayload keep in
            // sync with this activity's view model), then every placed widget is re-rendered. This
            // also works right at startup, before the Avalonia view has loaded.
            WidgetDataRepository.SaveTreeFromConfig(this);
            WidgetDataRepository.UpdateWidget(this);
        }
        catch (Exception ex)
        {
            // Never let a widget hiccup disturb the activity lifecycle.
            try { Notes.Interface.Logger.WriteLine(DateTime.Now.ToString() + $": Failed to update widget {ex}\n"); } catch { }
        }
    }
}
