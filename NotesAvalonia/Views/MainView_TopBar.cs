using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Notes.Interface;
using Notes.Interface.DTO;
using NotesAvalonia.ViewModels;

namespace NotesAvalonia.Views;

/// <summary>
/// The top bar: the trash and options flyouts either side of the connection button, the connection
/// label that shortens itself on narrow windows, and the note background color.
/// </summary>
public partial class MainView
{
    const string ConnectedPrefix = "Connected to ";

    Button? connectionButton;
    TextBlock? connectionLabel;
    Border? connectionHost;
    MainViewModel? subscribedViewModel;
    bool topBarInitialized;

    void InitTopBar()
    {
        if (topBarInitialized)
        {
            // Loaded can fire again when the view is re-attached; only (re)bind to the current view
            // model, the handlers and control lookups below are set up once.
            SubscribeViewModel();
            return;
        }
        topBarInitialized = true;

        connectionButton = this.FindControl<Button>("ConnectionButton");
        connectionLabel = connectionButton?.Content as TextBlock;
        connectionHost = this.FindControl<Border>("ConnectionHost");

        // The host is what tells the label how much room there is; the button itself is only as wide
        // as its content (a stretched button would show a hover rectangle across the whole top bar).
        if (connectionHost != null)
            connectionHost.SizeChanged += (_, _) => UpdateConnectionLabel();
        else if (connectionButton != null)
            connectionButton.SizeChanged += (_, _) => UpdateConnectionLabel();

        this.DataContextChanged += (_, _) => SubscribeViewModel();
        SubscribeViewModel();
    }

    // The view model notifies the bar about connection state and background color changes.
    void SubscribeViewModel()
    {
        var viewModel = DataContext as MainViewModel;
        if (!ReferenceEquals(viewModel, subscribedViewModel))
        {
            if (subscribedViewModel != null)
                subscribedViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;

            subscribedViewModel = viewModel;

            if (subscribedViewModel != null)
                subscribedViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        }

        ApplyBackgroundColor();
        UpdateConnectionLabel();
    }

    void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.ConnectionState):
                UpdateConnectionLabel();
                break;

            case nameof(MainViewModel.BackgroundColorR):
            case nameof(MainViewModel.BackgroundColorG):
            case nameof(MainViewModel.BackgroundColorB):
            case nameof(MainViewModel.BackgroundColorA):
                ApplyBackgroundColor();
                break;
        }
    }

    // --- Connection label ------------------------------------------------------------------------

    // The connection text is the first thing that runs out of room on a narrow window: "Connected to"
    // is dropped before anything is clipped, and only then does the remaining text get an ellipsis
    // (the TextBlock trims it, see MainView.axaml).
    void UpdateConnectionLabel()
    {
        if (connectionLabel == null || connectionButton == null || DataContext is not MainViewModel viewModel)
            return;

        // The button is content sized (so its hover rectangle hugs the label); MaxWidth keeps it from
        // growing past the space between the side buttons when the text is long.
        double hostWidth = connectionHost?.Bounds.Width ?? 0;
        if (hostWidth > 0)
            connectionButton.MaxWidth = hostWidth;

        string fullText = viewModel.ConnectionState ?? "";
        string text = fullText;

        if (fullText.StartsWith(ConnectedPrefix, StringComparison.Ordinal))
        {
            double available = hostWidth
                - connectionButton.Padding.Left
                - connectionButton.Padding.Right
                - 4; // let a border/rounding eat a couple of pixels instead of trimming needlessly

            // Below the width of the full text, the prefix goes first. If even the shortened text is
            // too wide, it is assigned anyway and trimmed with "..." by the TextBlock.
            if (available > 0 && MeasureTextWidth(connectionLabel, fullText) > available)
                text = fullText[ConnectedPrefix.Length..];
        }

        connectionLabel.Text = text;
    }

    static double MeasureTextWidth(TextBlock reference, string text)
    {
        var typeface = new Typeface(reference.FontFamily, reference.FontStyle, reference.FontWeight, reference.FontStretch);
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            reference.FontSize,
            Brushes.Black);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    // --- Note background color --------------------------------------------------------------------

    void ApplyBackgroundColor()
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        // One brush resource drives both the window frame (BorderBrush) and the note area
        // (Background) in XAML; replacing it updates every DynamicResource reference at once.
        Resources["NoteBackgroundBrush"] = new SolidColorBrush(viewModel.BackgroundColor);
    }

    // --- Icon animations -------------------------------------------------------------------------

    // The gear turns a little while its flyout is open and turns back when it closes; the transition
    // on the icon's RenderTransform (see MainView.axaml) animates the change.
    void OptionsFlyout_Opened(object? sender, EventArgs e)
    {
        SetIconRotation("OptionsIcon", "rotate(28deg)");
    }

    // Sliders repaint live; the value is stored once the flyout closes instead of on every tick.
    void OptionsFlyout_Closed(object? sender, EventArgs e)
    {
        SetIconRotation("OptionsIcon", "rotate(0deg)");
        (DataContext as MainViewModel)?.SaveBackgroundColor();
    }

    // The trash lid swings open/closed with the flyout. The keyframes live in MainView.axaml
    // (the Path.TrashLid.open/.closed styles), so the timing and angles can be tweaked there.
    void TrashFlyout_Opened(object? sender, EventArgs e)
    {
        SetTrashLidState(open: true);
    }

    void TrashFlyout_Closed(object? sender, EventArgs e)
    {
        SetTrashLidState(open: false);
    }

    void SetTrashLidState(bool open)
    {
        if (this.FindControl<Control>("TrashLid") is not { } lid)
            return;

        // Remove the other class first: the close animation's first keyframe is the open angle, so
        // swapping the styles while the lid is at its open pose makes it continue from there.
        if (open)
        {
            lid.Classes.Remove("closed");
            lid.Classes.Add("open");
        }
        else
        {
            lid.Classes.Remove("open");
            lid.Classes.Add("closed");
        }
    }

    // Setting RenderTransform (a TransformOperations value) animates through the icon's
    // TransformOperationsTransition instead of jumping.
    void SetIconRotation(string name, string transform)
    {
        if (this.FindControl<Control>(name) is { } icon)
            icon.RenderTransform = TransformOperations.Parse(transform);
    }

    // --- Trash ------------------------------------------------------------------------------------

    async void TrashButton_Click(object? sender, RoutedEventArgs e)
    {
        await RefreshTrashAsync();
    }

    async Task RefreshTrashAsync()
    {
        if (DataContext is not MainViewModel viewModel)
            return;

        var communicator = this.communicator;
        if (communicator == null)
        {
            viewModel.TrashStatus = "Connect to a server to see deleted notes.";
            return;
        }

        viewModel.TrashStatus = "Loading…";
        viewModel.TrashEntries.Clear();

        List<DeletedNoteInfo>? entries = null;
        try { entries = await Task.Run(communicator.GetTrash); }
        catch (Exception ex) { Logger.WriteLine($"[Trash] Could not load deleted notes: {ex}", LogLevel.Error); }

        if (entries == null)
        {
            viewModel.TrashStatus = "Could not load the deleted notes.";
            return;
        }

        foreach (var entry in entries)
            viewModel.TrashEntries.Add(new TrashEntryViewModel(entry.Id, PreviewOf(entry), DetailsOf(entry)));

        viewModel.TrashStatus = viewModel.TrashEntries.Count == 0 ? "Nothing deleted." : "";
    }

    static string PreviewOf(DeletedNoteInfo entry)
    {
        string text = (entry.Data.DecodedText ?? "").Replace('\n', ' ').Trim();
        return text.Length == 0 ? "(empty note)" : text;
    }

    static string DetailsOf(DeletedNoteInfo entry)
    {
        string count = entry.TotalNotes == 1 ? "1 note" : $"{entry.TotalNotes} notes";
        return $"{count} · deleted {entry.DeletedAt.ToLocalTime():g}";
    }

    async void RestoreTrashEntry_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not TrashEntryViewModel entry
            || DataContext is not MainViewModel viewModel)
            return;

        var communicator = this.communicator;
        if (communicator == null)
        {
            viewModel.TrashStatus = "Connect to a server to restore notes.";
            return;
        }

        entry.Restoring = true;
        viewModel.TrashStatus = "Restoring…";

        bool restored = false;
        try { restored = await Task.Run(() => communicator.RestoreDeletedNote(entry.Id)); }
        catch (Exception ex) { Logger.WriteLine($"[Trash] Restore failed: {ex}", LogLevel.Error); }

        entry.Restoring = false;

        if (!restored)
        {
            viewModel.TrashStatus = "Restore failed - the notes are still in the trash.";
            return;
        }

        // Pull the updated payload right away instead of waiting for the next poll, so the restored
        // notes show up immediately.
        Payload? payload = null;
        try { payload = await Task.Run(communicator.ReqPayload); }
        catch (Exception ex) { Logger.WriteLine($"[Trash] Could not refresh the notes after a restore: {ex}", LogLevel.Error); }

        if (payload != null)
        {
            try { ApplyReceivedPayloadSmart(payload.Notes); }
            catch (Exception ex) { Logger.WriteLine($"[Trash] Could not apply the refreshed notes: {ex}", LogLevel.Error); }
        }

        await RefreshTrashAsync();
    }
}
