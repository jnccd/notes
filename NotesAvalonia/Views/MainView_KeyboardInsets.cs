using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Threading;

namespace NotesAvalonia.Views;

/// <summary>
/// Mobile soft-keyboard handling. The window itself is not resized by the keyboard (see
/// MainActivity: resizing the window used to drop the active IME connection), so the platform
/// reports the keyboard as an occluded rectangle instead. This moves the notes layout above that
/// rectangle - otherwise the keyboard overlays the bottom rows and the note being edited disappears
/// behind it.
/// </summary>
public partial class MainView
{
    IInputPane? inputPane;

    void HookKeyboardInsets()
    {
        if (inputPane != null)
            return;

        var pane = TopLevel.GetTopLevel(this)?.InputPane;
        if (pane == null)
            return; // desktop: there is no soft keyboard to make room for

        inputPane = pane;
        pane.StateChanged += InputPane_StateChanged;
        ApplyKeyboardInset(pane.State == InputPaneState.Open ? pane.OccludedRect.Height : 0);
    }

    void InputPane_StateChanged(object? sender, InputPaneStateEventArgs e)
    {
        // Read the pane instead of using NewState: during the keyboard animation the reported state
        // can be one step behind, while OccludedRect already describes the keyboard on screen.
        var pane = inputPane;
        if (pane == null)
            return;
        ApplyKeyboardInset(pane.State == InputPaneState.Open ? pane.OccludedRect.Height : 0);
    }

    void ApplyKeyboardInset(double height)
    {
        // Only the app UI (top bar + list) makes room; the window background keeps painting behind
        // the keyboard, so the area below the lifted list does not flash a platform color.
        if (rootGrid == null)
            return;

        rootGrid.Margin = new Thickness(0, 0, 0, height / Globals.LayoutScale);

        if (height <= 0)
            return;

        // The viewport just became shorter; make sure the note being edited stays above the keyboard.
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control focused)
                focused.BringIntoView();
        }, DispatcherPriority.Loaded);
    }
}
