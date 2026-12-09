using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using System.Linq;
using Avalonia.Markup.Xaml;
using NotesAvalonia.ViewModels;
using NotesAvalonia.Views;
using System;
using System.IO;
using Avalonia.Controls;
using NotesAvalonia.Configuration;
using Notes.Interface;
using System.Collections.Generic;

namespace NotesAvalonia;

public partial class CrossPlatformAvaloniaApp : Application
{
    public MainViewModel MainViewModel { get; private set; } = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Init config
        Config.Load();

        // Init platform specific wrapper element
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new MainView
            {
                DataContext = MainViewModel
            };
            MainViewModel.MainView = (MainView)singleViewPlatform.MainView;
        }
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window
            {
                Content = new MainView
                {
                    DataContext = MainViewModel
                },
                Position = Config.Data.Pos ?? new PixelPoint(100, 100),
                Width = Config.Data.Width ?? Globals.InitialWindowSize.X,
                Height = Config.Data.Height ?? Globals.InitialWindowSize.Y,
                ShowInTaskbar = false,
                Title = "Notes",
                ExtendClientAreaToDecorationsHint = true,
                ExtendClientAreaTitleBarHeightHint = -1,
                WindowDecorations = WindowDecorations.None,
                Clip = new Avalonia.Media.RectangleGeometry
                {
                    Rect = new Avalonia.Rect(0, 0, Config.Data.Width ?? Globals.InitialWindowSize.X, Config.Data.Height ?? Globals.InitialWindowSize.Y),
                    RadiusX = Globals.WindowBorderRadius,
                    RadiusY = Globals.WindowBorderRadius
                }
            };
            MainViewModel.MainView = (MainView)desktop.MainWindow.Content;
        }
        else
        {
            File.AppendAllText("error.log", "ApplicationLifetime start failed!\n");
            throw new NotSupportedException("ApplicationLifetime start failed!");
        }

        base.OnFrameworkInitializationCompleted();

#if DEBUG
        // Avalonia 12 developer tools: AvaloniaUI.DiagnosticsSupport bridges F12 to the separate
        // AvaloniaUI Developer Tools process (`dotnet tool install --global AvaloniaUI.DeveloperTools`).
        // The old Avalonia.Diagnostics/AttachDevTools pair is Avalonia 11 only and crashes on F12 here.
        // Attach after the lifetime and main window exist: when this ran in Initialize(), the support
        // library saw no lifetime yet and F12 stayed dead.
        // The support library is silent by default, so log it to diagnostics.log next to the app: that
        // is what explains a F12 that does nothing (tool missing, port conflict, failed handshake).
        var diagnosticsWriter = new StreamWriter(
            Path.Combine(Notes.Interface.Logger.PersonalPath, "diagnostics.log"), append: true)
        {
            AutoFlush = true
        };
        this.AttachDeveloperTools(options =>
        {
            options.DiagnosticLogger = AvaloniaUI.DiagnosticsProtocol.DiagnosticLogger.CreateTextWriter(
                diagnosticsWriter, AvaloniaUI.DiagnosticsProtocol.Application.LogEntryVerbosity.Verbose);
        });
        Notes.Interface.Logger.WriteLine("[DevTools] AvaloniaUI.DiagnosticsSupport attached; press F12 to connect", Notes.Interface.LogLevel.Info);
#endif
    }
}