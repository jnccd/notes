using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotesAvalonia.ViewModels;

namespace NotesAvalonia.Views;

// Keeps the note TextBox the user is typing in focused, and keeps its caret where the user left it.
//
// The problem: a soft line wrap grows the row, the list re-measures, and VirtualizingStackPanel can
// recycle/re-realize that row's container. The focused TextBox is torn down with it, so focus is lost
// and the caret is reset - notably during the first wraps after a row was realized (startup, or after
// the row was scrolled out of view and back).
//
// Two layers deal with that:
//   * prevention - a generous realization cache, so the row being edited is not recycled;
//   * recovery  - the editing watchdog below re-asserts focus and caret after a layout pass that
//                  dropped them anyway.
//
// The TextBox height is deliberately NOT constrained (unlike the mobile freeze in OnNoteGotFocus),
// and the scroll position is deliberately never touched, so the user can scroll freely while writing.
//
// Caret sampling is the delicate part. TextChanged fires BEFORE Avalonia assigns the caret for that
// edit, and by the time a layout pass or a focus event runs, the box may already be recycled and
// reporting 0. So the caret is sampled from the box's own CaretIndex notifications (which fire after
// the caret is committed but while the box is still alive), plus one deferred sample posted above the
// render priority - after the input job, before the layout pass that can tear the row down.
public partial class MainView
{
    // A relayout-driven focus drop must not be confused with the user clicking somewhere else, so the
    // watchdog backs off for a moment after any pointer press.
    DateTime lastPointerPressedAt = DateTime.MinValue;

    Guid? editingNoteId;
    TextBox? editingTextBox;
    int editingCaret;
    bool editingCaretAtEnd;
    bool reassertScheduled;
    int reassertAttempts;

    // True while the caret changes caused by a pointer or key press are still being handled. Those
    // changes are the user's own doing, so a caret at position 0 is real and must be remembered;
    // without this the watchdog keeps treating 0 as "lost caret" and restores the previous position,
    // which makes the start of a note unreachable on desktop (see RememberCaret / ReassertEditingState).
    bool caretInputInProgress;

    // Wires up the focus/caret handling. Called once from the Loaded handler.
    void InitTextboxFocusFix()
    {
        // Remember what was last written when a note stops being edited (all platforms): a deferred
        // payload can lag the last keystrokes, and must not regress that content.
        this.AddHandler(InputElement.LostFocusEvent, OnNoteLostFocus, RoutingStrategies.Bubble);
        this.AddHandler(InputElement.GotFocusEvent, OnNoteGotFocus, RoutingStrategies.Bubble);

        // Letting go of the caret: pressing anything that is not an editable note, and the window
        // losing activation (desktop: clicking another app; mobile: sending the app to the background).
        this.AddHandler(InputElement.PointerPressedEvent, OnDefocusPointerPressed, RoutingStrategies.Tunnel);
        if (window != null)
            window.Deactivated += OnWindowDeactivated;

        if (!Globals.IsDesktop)
            return;

        this.AddHandler(TextBox.TextChangedEvent, OnNoteTextChanged, RoutingStrategies.Bubble);
        this.AddHandler(InputElement.KeyUpEvent, OnNoteKeyUp, RoutingStrategies.Bubble);
        this.AddHandler(InputElement.PointerReleasedEvent, OnNotePointerUp, RoutingStrategies.Bubble);
        // Key presses (arrows, Home/End, ...) move the caret; mark those changes as user input.
        this.AddHandler(InputElement.KeyDownEvent, OnNoteCaretKeyDown, RoutingStrategies.Tunnel);

        bool panelCacheApplied = false;
        LayoutUpdated += (s, e) =>
        {
            if (!panelCacheApplied)
            {
                var panel = this.GetLogicalDescendants().OfType<VirtualizingStackPanel>().FirstOrDefault();
                if (panel != null)
                {
                    panel.CacheLength = 200;
                    panelCacheApplied = true;
                }
            }
            if (editingNoteId != null)
                ScheduleReassertEditing();
        };
    }

    // Called on every pointer press on the view (see MainView_PointerPressed).
    void NotifyPointerPressed() => lastPointerPressedAt = DateTime.Now;

    // A key press aimed at a note's TextBox can move its caret (arrows, Home/End, edits).
    void OnNoteCaretKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox { DataContext: FlattenedNoteViewModel })
            MarkCaretInput();
    }

    // Marks the caret changes made during the current input event as the user's own doing, so position
    // 0 is accepted as a real caret (see RememberCaret). Cleared at Normal priority: after the input
    // event (and the caret assignment it causes, which happens synchronously) but before the next
    // render/layout pass, whose relayout-driven caret resets must not be mistaken for user input.
    void MarkCaretInput()
    {
        caretInputInProgress = true;
        Dispatcher.UIThread.Post(() => caretInputInProgress = false, DispatcherPriority.Normal);
    }

    // Defocusing is not something Avalonia does on its own: a press on the background, the window
    // border or a finished note leaves the focused TextBox focused, and so does clicking away from the
    // window entirely.
    //
    // This runs in the tunnel phase, before the pressed element handles the press, so the focus is
    // cleared before anything downstream can act on it.
    void OnDefocusPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsPressInsideTextBox(e.Source))
            return; // the press itself moves the caret, or starts editing another note

        DefocusFocusedTextBox();
    }

    // The session is ended even if nothing is focused by the time this runs: the platform may drop the
    // focus first, and the watchdog would otherwise re-focus the note on the next layout pass.
    void OnWindowDeactivated(object? sender, EventArgs e)
    {
        EndEditingSession();
        DefocusFocusedTextBox();
    }

    static bool IsPressInsideTextBox(object? source) =>
        source is Visual visual && visual.GetSelfAndVisualAncestors().OfType<TextBox>().Any();

    // The editing session is ended first: the desktop watchdog exists to survive a relayout dropping
    // focus, and would otherwise just focus the note again on the next layout pass.
    void DefocusFocusedTextBox()
    {
        var focusManager = TopLevel.GetTopLevel(this)?.FocusManager;
        if (focusManager?.GetFocusedElement() is not TextBox)
            return;

        EndEditingSession();
        focusManager.Focus(null, NavigationMethod.Unspecified, KeyModifiers.None);
    }

    void OnNoteGotFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: FlattenedNoteViewModel nvm } textBox)
            return;

        // A hidden note is revealed while its text box is being edited (ShowSpoiler is Hidden &&
        // !IsEditing), on both platforms.
        nvm.IsEditing = true;

        // Mobile: freeze the editing height so a soft line wrap cannot relayout the row and make
        // Android drop the input connection.
        if (!Globals.IsDesktop && textBox.Bounds.Height > 0)
        {
            textBox.Tag = textBox.Bounds.Height;
            textBox.Height = textBox.Bounds.Height;
        }

        // Desktop: start/refresh the editing watchdog session.
        if (Globals.IsDesktop)
        {
            if (editingNoteId != nvm.EffectiveNote.Id)
            {
                // A different note: the caret starts from whatever that note has now - never the
                // previous note's position.
                editingNoteId = nvm.EffectiveNote.Id;
                editingCaret = 0;
                editingCaretAtEnd = false;
            }
            SubscribeEditableTextBox(textBox);
            RememberCaret(textBox);
            reassertAttempts = 0;
        }
    }

    void OnNoteLostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: FlattenedNoteViewModel textBoxVm } textBox)
            return;

        // The hidden-note cover comes back once the text box is no longer being edited.
        textBoxVm.IsEditing = false;

        // Restore auto-sizing (mobile freeze from OnNoteGotFocus).
        if (textBox.Tag is double frozenHeight)
        {
            textBox.Height = double.NaN;
            textBox.Tag = null;
        }

        // Capture the exact content/revision at the moment the user stopped editing so an older
        // payload cannot regress it (see ApplyReceivedPayload).
        lastEditedNoteId = nvmIdOf(textBox);
        lastEditedNoteData = textBoxVm is null ? null : CloneNoteData(textBoxVm.EffectiveNote.Data);

        if (!Globals.IsDesktop)
            return;

        // Desktop: distinguish a deliberate defocus (clicked elsewhere / another field focused) from a
        // relayout-driven focus drop; only the latter is re-asserted by the watchdog.
        bool deliberateDefocus = DateTime.Now - lastPointerPressedAt < TimeSpan.FromMilliseconds(400)
            || this.GetLogicalDescendants().OfType<TextBox>().Any(t => t.IsFocused);
        if (deliberateDefocus)
        {
            EndEditingSession();
            return;
        }

        // The box may already be a recycled one here (reporting caret 0 for another note's text), so
        // the caret is only accepted when this really is the box of the note being edited.
        RememberCaret(textBox);
        ScheduleReassertEditing();
    }

    // Subscribes to the caret notifications of the box being edited; a recycled row hands us a new
    // instance, so the previous subscription is dropped first.
    void SubscribeEditableTextBox(TextBox textBox)
    {
        if (ReferenceEquals(editingTextBox, textBox))
            return;
        if (editingTextBox != null)
            editingTextBox.PropertyChanged -= OnEditingTextBoxPropertyChanged;
        editingTextBox = textBox;
        textBox.PropertyChanged += OnEditingTextBoxPropertyChanged;
    }

    void EndEditingSession()
    {
        if (editingTextBox != null)
        {
            editingTextBox.PropertyChanged -= OnEditingTextBoxPropertyChanged;
            editingTextBox = null;
        }
        editingNoteId = null;
    }

    // The caret moved on the box we are editing - this is the fresh position for the keystroke that
    // may have just caused a wrap-driven relayout. A caret the user just moved to (0 included) is
    // authoritative while the input event that caused it is still being handled.
    void OnEditingTextBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextBox.CaretIndexProperty)
            return;
        if (sender is not TextBox { IsFocused: true } textBox)
            return;
        RememberCaret(textBox, trustCaretZero: caretInputInProgress);
    }

    bool IsEditingNote(TextBox textBox) =>
        editingNoteId is Guid noteId
        && textBox.DataContext is FlattenedNoteViewModel vm
        && vm.EffectiveNote.Id == noteId;

    // A caret of 0 is what a box reports once it is torn down or freshly re-realized, so it is not
    // trusted in general; anything else is the user's real position. A 0 the user moved to themselves
    // (Home/End/Left, or a click at the start) passes trustCaretZero and is remembered - otherwise the
    // watchdog would keep restoring the previous position and position 0 would be unreachable.
    // Whether the caret sat at the end of the text is remembered too, so forward typing can follow the
    // end as the text grows.
    void RememberCaret(TextBox textBox, bool trustCaretZero = false)
    {
        if (!IsEditingNote(textBox))
            return;
        int caret = textBox.CaretIndex;
        if (caret < 0 || (caret == 0 && !trustCaretZero))
            return;
        editingCaret = caret;
        editingCaretAtEnd = caret >= (textBox.Text?.Length ?? 0);
    }

    TextBox? FindNoteTextBox(Guid noteId) =>
        this.GetLogicalDescendants().OfType<TextBox>()
            .FirstOrDefault(t => t.DataContext is FlattenedNoteViewModel vm &&
                (vm.EffectiveNote.Id == noteId || vm.FlattenedNote.OriginalNote.Id == noteId));

    // Secondary, cheap samples for caret moves that are not tied to typing (arrow keys, clicks).
    void TrackEditingCaret(object? source)
    {
        if (!Globals.IsDesktop)
            return;
        if (source is not TextBox { IsFocused: true } textBox)
            return;
        RememberCaret(textBox);
        reassertAttempts = 0;
    }

    void OnNoteKeyUp(object? sender, KeyEventArgs e) => TrackEditingCaret(e.Source);

    void OnNotePointerUp(object? sender, PointerReleasedEventArgs e) => TrackEditingCaret(e.Source);

    void OnNoteTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (!Globals.IsDesktop || sender is not TextBox { DataContext: FlattenedNoteViewModel nvm } textBox)
            return;
        if (editingNoteId != nvm.EffectiveNote.Id)
            return; // not the note being edited (or no session)

        // TextChanged itself runs before Avalonia assigns the caret for this edit, and the layout pass
        // that can recycle the row runs after this job - so sample the caret in between, at a priority
        // above the render pass, where the new position is committed but the box is still alive.
        Dispatcher.UIThread.Post(() =>
        {
            if (textBox.IsFocused)
                RememberCaret(textBox);
        }, DispatcherPriority.Normal);

        reassertAttempts = 0;

        ScheduleReassertEditing();
    }

    void ScheduleReassertEditing()
    {
        if (reassertScheduled)
            return;
        reassertScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            reassertScheduled = false;
            ReassertEditingState();
        }, DispatcherPriority.Loaded);
    }

    // Makes sure the note being edited really has focus and the caret stays where the user is typing -
    // Avalonia drops both on the first height changes of a freshly realized row. The scroll position is
    // deliberately never touched so the user can scroll freely while writing.
    void ReassertEditingState()
    {
        if (!Globals.IsDesktop || editingNoteId is not Guid noteId)
            return;
        if (DateTime.Now - lastPointerPressedAt < TimeSpan.FromMilliseconds(400))
            return; // user is interacting (click/drag) - never fight that

        var target = FindNoteTextBox(noteId);
        if (target == null)
        {
            bool noteStillExists = (DataContext as MainViewModel)?.FlattenedNoteVMs
                .Any(vm => vm.EffectiveNote.Id == noteId) == true;
            if (!noteStillExists || reassertAttempts++ > 30)
                EndEditingSession(); // deleted or not materializing - stop watching
            return;
        }

        reassertAttempts = 0;

        if (target.IsFocused)
        {
            // Focus survived - only repair a caret that a recycle reset to 0.
            if (target.CaretIndex == 0 && editingCaret > 0)
                target.CaretIndex = DesiredCaret(target);
            SubscribeEditableTextBox(target);
            return;
        }

        if (this.GetLogicalDescendants().OfType<TextBox>()
                .Any(t => t.IsFocused && t.DataContext is FlattenedNoteViewModel vm && vm.EffectiveNote.Id != noteId))
            return; // another note is focused on purpose

        // Measure the control's own caret before focusing: focusing a text box that was just
        // re-realized resets it to 0, and it is the only caret this box still knows about.
        int caretBeforeFocus = target.CaretIndex;

        target.Focusable = true;
        target.Focus();

        // Restore the caret the user was typing at, then re-subscribe: focusing a recycled row hands us
        // a different TextBox instance than the one the session was tracking.
        int desired = DesiredCaret(target, caretBeforeFocus);
        if (desired > 0 && target.CaretIndex != desired)
            target.CaretIndex = desired;

        SubscribeEditableTextBox(target);
    }

    // Where the caret should be in `target`. "Was at the end" follows the end as the text grows, so
    // forward typing never lands behind the character the user just wrote; everything else is the last
    // position actually observed, clamped to the text.
    int DesiredCaret(TextBox target, int fallback = 0)
    {
        int length = target.Text?.Length ?? 0;
        if (editingCaretAtEnd)
            return length;
        int desired = editingCaret > 0 ? editingCaret : fallback;
        return Math.Min(desired, length);
    }

    static Guid? nvmIdOf(TextBox textBox) =>
        textBox.DataContext is FlattenedNoteViewModel vm ? vm.EffectiveNote.Id : null;
}
