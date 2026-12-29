using System;
using System.Data;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using NotesAvalonia.ViewModels;

namespace NotesAvalonia.Views;

public partial class MainView : UserControl
{
    Window? window => TopLevel.GetTopLevel(this) as Window;
    ScrollViewer? scrollViewer;
    LayoutTransformControl? layoutTransformControl;
    Grid? rootGrid;
    MainViewModel? viewModel => DataContext as MainViewModel;
    Helper.Popup? popupManager;

    public MainView()
    {
        InitializeComponent();
        Loaded += MainView_Loaded;

        try
        {
            InitCommunicatorBasedOnConfig();
        }
        catch (Exception ex)
        {
            Notes.Interface.Logger.WriteLine($"Failed to initialize communicator: {ex.ToString()}");
        }

        // Set platform ui scale
        layoutTransformControl = this.GetLogicalDescendants()
            .OfType<LayoutTransformControl>()
            .FirstOrDefault();
        if (layoutTransformControl != null)
            layoutTransformControl.LayoutTransform = new Avalonia.Media.ScaleTransform(Globals.LayoutScale, Globals.LayoutScale);

        // The top bar + notes list. On mobile the keyboard inset moves its lower edge up (the window
        // background stays full-window behind the keyboard, see MainView_KeyboardInsets).
        rootGrid = this.FindControl<Grid>("Root");

        var windowBorder = this.GetLogicalDescendants()
            .OfType<Border>()
            .FirstOrDefault(x => x.Name == "WindowBorder");

        // The rounded window background is its own borderless layer ("WindowBackground"): the
        // Window.Clip is not honoured on every compositor path, and a Border's Background is inset
        // by its border thickness. The radius is divided by the UI scale because the layout
        // transform scales the layer again.
        var windowBackground = this.GetLogicalDescendants()
            .OfType<Border>()
            .FirstOrDefault(x => x.Name == "WindowBackground");
        if (windowBackground != null)
            windowBackground.CornerRadius = new CornerRadius(Globals.WindowBorderRadius / Globals.LayoutScale);

        // Mobile: don't show the window border's context menu (Close) on long-press
        if (!Globals.IsDesktop && windowBorder != null)
            windowBorder.ContextMenu = null;
    }

    private void MainView_Loaded(object? sender, RoutedEventArgs e)
    {
        Debug.WriteLine("MainView loaded!");
        HookKeyboardInsets();
        popupManager = new(ex =>
        {
            if (DataContext is MainViewModel model)
                model.AddDebugText($"Failed to show popup: {ex} {ex.StackTrace}");
        }, window, this.FindControl<Border>("WindowBorder"));

        // Keep the rounded window clip in sync with the real client size: it is what gives the
        // window its rounded shape, so a stale clip (for example from the size stored in the config)
        // makes the corners square.
        if (window is Window mainWindow)
        {
            mainWindow.PropertyChanged += (_, e) =>
            {
                if (e.Property == TopLevel.ClientSizeProperty)
                    SyncWindowClip(mainWindow);
            };
            SyncWindowClip(mainWindow);
        }

        Handle_Communicator_On_MainView_Loaded(sender, e);

        // Handler
        this.AddHandler(
            InputElement.PointerPressedEvent,
            MainView_PointerPressed,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble
        );
        this.AddHandler(
            InputElement.PointerReleasedEvent,
            MainView_PointerReleased,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble
        );
        this.AddHandler(
            InputElement.KeyDownEvent,
            MainView_KeyDown,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble
        );

        InitTextboxFocusFix();
        InitDragReordering();
        InitTopBar();

        // The notes list. Mobile uses it to pin its scroll offset while a drag is armed, and every
        // platform uses it for the drag auto-scroll near the top/bottom edge.
        //
        // It has to be found by name: every TextBox carries its own PART_ScrollViewer and those are
        // logical descendants too (template internals are parented to their control), so "the first
        // logical ScrollViewer" is one of the login editors rather than the list. The logical-descendant
        // fallback is therefore only safe on mobile, where those editors are not realized yet.
        scrollViewer = this.FindControl<ScrollViewer>("RootScrollViewer");
        if (!Globals.IsDesktop && scrollViewer == null)
            scrollViewer = this.GetLogicalDescendants().OfType<ScrollViewer>().FirstOrDefault();

        if (!Globals.IsDesktop && scrollViewer != null)
        {
            scrollViewer.PropertyChanged += (s, e) =>
            {
                if (e.Property == ScrollViewer.OffsetProperty && disableScrolling)
                    scrollViewer.Offset = new Avalonia.Vector(0, lockedY);
            };
        }
    }

    private void MainView_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        Handle_Reordering_On_MainView_PointerReleased(sender, e);
    }

    private void MainView_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        NotifyPointerPressed();

        // A press inside a note moves the caret to the clicked position (position 0 included), so the
        // caret changes it causes must be treated as the user's own (see RememberCaret).
        if (IsPressInsideTextBox(e.Source))
            MarkCaretInput();

        foreach (var fnvm in viewModel?.FlattenedNoteVMs ?? [])
        {
            fnvm.NotTemporarilyUnHidden = true;
        }
    }

    private void Border_ContextMenu_Close_Click(object? sender, RoutedEventArgs e)
    {
        SaveConfig();
        window?.Close();
    }

    private void Note_Spoiler_Rectangle_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var rect = sender as Rectangle;
        if (rect?.DataContext is not FlattenedNoteViewModel nvm)
            return;

        // Focus the note's text box: focusing it reveals the hidden text (IsEditing) and puts the
        // caret in it, so one click/tap on the cover starts editing the note instead of only peeking.
        var textBox = FindNoteTextBox(nvm.EffectiveNote.Id) ?? FindNoteTextBox(nvm.FlattenedNote.OriginalNote.Id);
        if (textBox == null)
        {
            nvm.NotTemporarilyUnHidden = false;
            return;
        }

        textBox.Focusable = true;
        textBox.Focus();
        textBox.CaretIndex = textBox.Text?.Length ?? 0;
    }
}