using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Notes.Interface.DTO;
using NotesAvalonia.Configuration;
using NotesAvalonia.ViewModels;

namespace NotesAvalonia.Views;

public static class DragDropFormats
{
    public static readonly DataFormat<FlattenedNoteViewModel> FlattenedNoteRef =
        DataFormat.CreateInProcessFormat<FlattenedNoteViewModel>("FlattenedNoteRef");
}

// Reordering notes by dragging the handle on the left of a row.
//
// Desktop uses the platform drag & drop: the handle's pointer move starts a drag, and the row under the
// pointer is a drop target (see DragButton_PointerMoved / NoteContainer_OnDrop).
//
// Android has neither a drag source nor a working DragDrop.DoDragDropAsync (it never completes there),
// so mobile drags are tracked by the view itself:
//
//   * a press on the handle arms the drag (see OnDragReordering_PointerPressed). This has to happen on
//     the view and not through an attribute on the handle: Button marks the press handled in its own
//     class handler, so a XAML handler on that same element never runs;
//   * while armed, the view owns the touch - it captures the pointer on itself, tracks it and swallows
//     the moves, and the list's scroll gesture recognizers are put aside for the duration (see
//     SuspendListScrollGestures). Without that the recognizer claims any movement along the scroll
//     axis, which both ends the drag early and scrolls the list out from under it. The capture must
//     not stay on the handle: the list scrolls under the finger (including the drag auto-scroll), so
//     the dragged row - and with it the handle - can be recycled, and a capture held by a recycled
//     element is lost, which used to end the drag in the middle of a scroll;
//   * the drag ends on pointer release, or - since Android can cancel a touch instead of releasing it -
//     on a lost pointer capture or on the next press.
public partial class MainView : UserControl
{
    const string DragHandleName = "DragHandle";

    // Backstop for a scroll that was already running when the drag started: suspending the recognizers
    // stops new scroll gestures, but not an inertia animation that is already in flight.
    bool disableScrolling = false;
    double lockedY = 0;

    FlattenedNoteViewModel? mobileDraggedNote = null;
    IPointer? mobileDragPointer;
    Point mobileDragLastPos;
    readonly List<(InputElement Host, ScrollGestureRecognizer Recognizer)> suspendedScrollGestures = new();

    bool dragInProgress = false;

    // Drag auto-scroll: while a note is dragged, the list scrolls once the pointer comes within
    // DragScrollHeight of the top or bottom of the notes list, faster the closer it gets to the edge.
    // Both drag paths feed it (the mobile pointer tracking and the desktop DragOver events), and the
    // timer keeps it scrolling while the pointer rests inside the band.
    const double DragScrollHeight = 48;             // hot zone at each edge, in pixels
    const double DragScrollMaxSpeed = 1200;         // speed at the very edge, in pixels per second
    const int DragScrollTickMs = 16;
    const double DragScrollMaxStepSeconds = 0.1;    // a stalled tick must not become one huge jump

    DispatcherTimer? dragScrollTimer;
    readonly Stopwatch dragScrollClock = new();
    double dragScrollPointerY;                      // pointer Y, in the notes list's coordinates
    bool dragScrollPointerKnown;
    bool dragScrollActive;

    void InitDragReordering()
    {
        this.AddHandler(InputElement.PointerPressedEvent, OnDragReordering_PointerPressed, RoutingStrategies.Tunnel);
        this.AddHandler(InputElement.PointerMovedEvent, OnDragReordering_PointerMoved, RoutingStrategies.Tunnel);

        // Desktop: the platform drag reports its pointer through the drop targets, so the auto-scroll
        // position comes from every DragOver (rows mark it handled, hence handledEventsToo).
        this.AddHandler(
            DragDrop.DragOverEvent,
            OnDragReordering_DragOver,
            RoutingStrategies.Bubble,
            handledEventsToo: true);
    }

    // Arms a mobile drag as soon as the handle is touched. The desktop drag still starts from the
    // handle's pointer move (DragButton_PointerMoved).
    private void OnDragReordering_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Any press means the previous gesture is over, even if it never reported a release.
        FinishStaleMobileDrag();

        if (Globals.IsDesktop || !e.Properties.IsLeftButtonPressed)
            return;

        var dragHandle = FindDragHandleButton(e.Source);
        if (dragHandle == null || !TryGetNoteOfDragHandle(dragHandle, out var draggedViewModel))
            return;

        mobileDraggedNote = draggedViewModel;
        mobileDragPointer = e.Pointer;
        mobileDragLastPos = e.GetPosition(this);
        disableScrolling = true;
        lockedY = scrollViewer?.Offset.Y ?? 0;

        SuspendListScrollGestures();

        // Capture on the view, not on the handle (the pointer was implicitly captured by whatever was
        // hit): the list scrolls under the finger while dragging - especially with the auto-scroll - so
        // the dragged row, and the handle with it, can be recycled. A capture held by a detached element
        // is lost, which used to abort the drag mid-scroll.
        e.Pointer.Capture(this);

        // PointerCaptureLost is a direct event, so it has to be observed on the element holding the
        // capture - which is now the view.
        this.AddHandler(InputElement.PointerCaptureLostEvent, OnDragPointerCaptureLost);
    }

    static Button? FindDragHandleButton(object? source) =>
        source is Visual visual
            ? visual.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault(b => b.Name == DragHandleName)
            : null;

    static bool TryGetNoteOfDragHandle(Button dragHandle, out FlattenedNoteViewModel? draggedViewModel)
    {
        draggedViewModel = (dragHandle.Parent?.Parent as ContentPresenter)?.Content as FlattenedNoteViewModel;
        return draggedViewModel != null;
    }

    // While a drag is armed the pointer belongs to it: the position is tracked here (the events are
    // swallowed in the tunnel phase, so the handle itself never sees them) and the movement is marked
    // handled so nothing else acts on it.
    private void OnDragReordering_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (mobileDraggedNote == null)
            return;

        mobileDragLastPos = e.GetPosition(this);

        // The first movement starts the auto-scroll (a plain tap on the handle must not scroll), and
        // every movement updates the position the auto-scroll works from.
        if (scrollViewer is { } scroll)
            SetDragScrollPointer(e.GetPosition(scroll).Y);

        e.Handled = true;
    }

    // Android can cancel a touch instead of releasing it, so a lost capture ends the drag too. (A
    // recycled row cannot cause this anymore: the view holds the capture, see OnDragReordering_PointerPressed.)
    private void OnDragPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (mobileDraggedNote == null)
            return;

        FinishMobileDrag(mobileDragLastPos);
    }

    // A press while a drag is still armed means the previous gesture ended without a release or a
    // capture loss: drop where the finger last was instead of leaving the drag (and the list's scroll
    // gestures) in limbo.
    void FinishStaleMobileDrag()
    {
        if (mobileDraggedNote == null)
            return;

        FinishMobileDrag(mobileDragLastPos);
    }

    private void Handle_Reordering_On_MainView_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        dragInProgress = false;

        if (Globals.IsDesktop || mobileDraggedNote == null)
            return;

        // Not marked handled: everything else that reacts to a release (e.g. the window border) still
        // needs to see it. The drag state is cleared here, so the second (bubble) pass is a no-op.
        FinishMobileDrag(e.GetPosition(this));
    }

    // Drops the dragged note onto whatever row sits under `pos` and clears the drag state. Every way a
    // mobile drag can end funnels through here.
    void FinishMobileDrag(Point pos)
    {
        var draggedNote = mobileDraggedNote;
        mobileDraggedNote = null;

        // Unhook before releasing the capture: releasing it raises PointerCaptureLost, which must not
        // re-enter this method.
        UnhookDragPointerCapture();
        mobileDragPointer?.Capture(null);
        mobileDragPointer = null;

        disableScrolling = false;
        EndDragAutoScroll();
        RestoreListScrollGestures();
        if (draggedNote == null)
            return;

        var draggedToNote = NoteUnder(pos);

        // Dropping a note onto its own row is a no-op; without this a plain tap on the handle would
        // enqueue a pointless delete+add pair.
        if (draggedToNote == null || draggedToNote.EffectiveNote.Id == draggedNote.EffectiveNote.Id)
            return;

        MoveNoteFromTo(draggedNote, draggedToNote);
    }

    // The note row under a point, or null when the pointer is somewhere else (e.g. the empty space
    // below the last row). Every element inside a row inherits that row's view model - including
    // template internals such as the drag handle's presenter or the expand button's - so reading the
    // first one found is enough, and is independent of which part of the row was hit.
    FlattenedNoteViewModel? NoteUnder(Point pos) =>
        this.GetInputElementsAt(pos, false)
            .OfType<StyledElement>()
            .Select(element => element.DataContext)
            .OfType<FlattenedNoteViewModel>()
            .FirstOrDefault();

    void UnhookDragPointerCapture() =>
        this.RemoveHandler(InputElement.PointerCaptureLostEvent, OnDragPointerCaptureLost);

    // Takes the notes list's scroll gesture recognizers out of play for the duration of a drag.
    //
    // They are not on the ScrollViewer itself but on the ScrollContentPresenter in its template, and a
    // recognizer only claims movement along its own axis - which is why a vertical drag used to lose
    // the touch (and scroll the list) while a horizontal one kept it.
    void SuspendListScrollGestures()
    {
        foreach (var host in ScrollGestureHosts())
        {
            foreach (var recognizer in host.GestureRecognizers.OfType<ScrollGestureRecognizer>().ToList())
            {
                host.GestureRecognizers.Remove(recognizer);
                suspendedScrollGestures.Add((host, recognizer));
            }
        }
    }

    IEnumerable<InputElement> ScrollGestureHosts()
    {
        if (scrollViewer == null)
            yield break;

        yield return scrollViewer;

        foreach (var presenter in scrollViewer.GetVisualDescendants().OfType<ScrollContentPresenter>())
            yield return presenter;
    }

    void RestoreListScrollGestures()
    {
        foreach (var (host, recognizer) in suspendedScrollGestures)
        {
            if (!host.GestureRecognizers.Contains(recognizer))
                host.GestureRecognizers.Add(recognizer);
        }

        suspendedScrollGestures.Clear();
    }

    // --- Drag auto-scroll ---------------------------------------------------------------------

    // Starts scrolling the list while a note is dragged: the pointer position is the one from the
    // event that started the drag (desktop) or the first movement of the drag (mobile).
    void BeginDragAutoScroll(double pointerY)
    {
        dragScrollPointerY = pointerY;
        dragScrollPointerKnown = true;
        dragScrollActive = true;
        dragScrollClock.Restart();

        if (dragScrollTimer == null)
        {
            dragScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DragScrollTickMs) };
            dragScrollTimer.Tick += (_, _) => UpdateDragAutoScroll();
        }

        dragScrollTimer.Start();
    }

    void EndDragAutoScroll()
    {
        dragScrollActive = false;
        dragScrollPointerKnown = false;
        dragScrollTimer?.Stop();
    }

    // Moves the auto-scroll pointer (list coordinates) and scrolls right away, so entering the band
    // reacts without waiting for the next tick. The first call starts the auto-scroll.
    void SetDragScrollPointer(double pointerY)
    {
        if (!dragScrollActive)
        {
            BeginDragAutoScroll(pointerY);
            return;
        }

        dragScrollPointerY = pointerY;
        dragScrollPointerKnown = true;
        UpdateDragAutoScroll();
    }

    // Scrolls by the speed the pointer's distance to the nearest edge implies, for the time since the
    // previous update. Driven by the timer (so it keeps going while the pointer rests) and by pointer
    // moves / DragOver events (so it reacts immediately).
    void UpdateDragAutoScroll()
    {
        if (!dragScrollActive || !dragScrollPointerKnown || scrollViewer is not { } scroll)
            return;

        double elapsed = dragScrollClock.Elapsed.TotalSeconds;
        dragScrollClock.Restart();
        if (elapsed <= 0)
            return;
        elapsed = Math.Min(elapsed, DragScrollMaxStepSeconds);

        double height = scroll.Bounds.Height;
        if (height <= 0)
            return;

        double speed = DragScrollSpeed(dragScrollPointerY, height);
        if (speed == 0)
            return;

        double maxOffsetY = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        double newOffsetY = Math.Clamp(scroll.Offset.Y + speed * elapsed, 0, maxOffsetY);
        if (Math.Abs(newOffsetY - scroll.Offset.Y) < 0.01)
            return;

        // Mobile pins the list offset while a drag is armed (see MainView_Loaded); move the pin with
        // the auto-scroll so it does not snap the list back.
        lockedY = newOffsetY;
        scroll.Offset = new Vector(scroll.Offset.X, newOffsetY);
    }

    // Pixels per second the list scrolls for a pointer at `pointerY` (negative = up). Zero outside the
    // hot zones at the top and bottom edge; the speed grows linearly as the pointer approaches an edge.
    static double DragScrollSpeed(double pointerY, double viewportHeight)
    {
        if (pointerY < DragScrollHeight)
            return -DragScrollMaxSpeed * EdgeCloseness(pointerY);
        if (pointerY > viewportHeight - DragScrollHeight)
            return DragScrollMaxSpeed * EdgeCloseness(viewportHeight - pointerY);
        return 0;
    }

    // 0 at the inner edge of the hot zone, 1 at the very edge (and beyond it).
    static double EdgeCloseness(double distanceToEdge) =>
        Math.Clamp(1 - Math.Max(0, distanceToEdge) / DragScrollHeight, 0, 1);

    // Desktop: every DragOver reports where the note is being dragged. Rows mark the event handled,
    // so this is registered for handled events too. It only feeds the auto-scroll - the drop effect
    // is left to the rows (and stays "no drop" over the empty space below them).
    void OnDragReordering_DragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DragDropFormats.FlattenedNoteRef))
            return;

        if (scrollViewer is { } scroll)
            SetDragScrollPointer(e.GetPosition(scroll).Y);
    }

    // Desktop: starts a platform drag when the handle is dragged. Mobile never comes here.
    private async void DragButton_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!Globals.IsDesktop || dragInProgress || mobileDraggedNote != null)
            return; // never start a second drag

        if (!e.Properties.IsLeftButtonPressed || sender is not Button dragHandle)
            return;

        if (!TryGetNoteOfDragHandle(dragHandle, out var draggedViewModel))
            return;

        var dataTransfer = new DataTransfer();
        dataTransfer.Add(DataTransferItem.Create(DragDropFormats.FlattenedNoteRef, draggedViewModel));

        dragInProgress = true;
        if (scrollViewer is { } scroll)
            BeginDragAutoScroll(e.GetPosition(scroll).Y);
        try
        {
            await DragDrop.DoDragDropAsync(
                new PointerPressedEventArgs(sender, e.Pointer, this, new Point(), (ulong)DateTime.Now.ToBinary(), new PointerPointProperties(), KeyModifiers.None),
                dataTransfer,
                DragDropEffects.Move);
        }
        finally
        {
            dragInProgress = false;
            EndDragAutoScroll();
        }
    }

    private void NoteContainer_OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void NoteContainer_OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DragDropFormats.FlattenedNoteRef))
            return;

        var draggedFlattenedNote = e.DataTransfer.TryGetValue(DragDropFormats.FlattenedNoteRef);
        if (draggedFlattenedNote == null)
            return;

        var draggedToFlattenedNote = (sender as Grid)?.DataContext as FlattenedNoteViewModel;
        if (draggedToFlattenedNote == null)
            return;

        // Ctrl + drop creates a symlink to the dragged note before the drop target instead of moving
        // it (plain drag & drop needs no modifier keys).
        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            viewModel?.CreateLinkTo(draggedFlattenedNote.EffectiveNote, draggedToFlattenedNote, asChild: false, insertBefore: true);
        else
            MoveNoteFromTo(draggedFlattenedNote, draggedToFlattenedNote);
    }

    // Moves the dragged note in the payload tree - the flattened list is rebuilt from it - and queues
    // the matching server changes.
    void MoveNoteFromTo(FlattenedNoteViewModel draggedFlattenedNote, FlattenedNoteViewModel draggedToFlattenedNote)
    {
        var ogDraggedNote = draggedFlattenedNote.FlattenedNote.OriginalNote;
        var ogDraggedNoteParent = draggedFlattenedNote.FlattenedNote.Parent!.OriginalNote;
        var ogDraggedToNote = draggedToFlattenedNote.FlattenedNote.OriginalNote;
        var ogDraggedToNoteParent = draggedToFlattenedNote.FlattenedNote.Parent!.OriginalNote;
        var ogDraggedToNoteParentIndex = ogDraggedToNoteParent.SubNotes.IndexOf(ogDraggedToNote);

        if (ogDraggedNote.RecursiveSubNotes().Any(n => n.Note == ogDraggedToNote))
            return; // a note cannot be moved into one of its own subnotes

        ogDraggedNoteParent.SubNotes.Remove(ogDraggedNote);
        ogDraggedToNoteParent.SubNotes.Insert(ogDraggedToNoteParentIndex, ogDraggedNote);
        viewModel?.ReFlatten();

        // One Move change instead of delete + add: a delete removes the whole subtree (and keeps it
        // as trash), so re-adding only the dragged note itself would leave its subnotes deleted.
        Config.Data.AddNoteChange(new NoteChange()
        {
            Type = NoteChangeType.Move,
            NoteId = ogDraggedNote.Id,
            ParentId = viewModel!.ServerParentIdOf(ogDraggedToNoteParent),
            ChildInsertionIndex = ogDraggedToNoteParentIndex,
        });
    }
}
