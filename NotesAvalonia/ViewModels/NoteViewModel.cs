using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Notes.Interface.DTO;
using NotesAvalonia.Configuration;

namespace NotesAvalonia.ViewModels;

/// <summary>
/// This is a ViewModel which represents a <see cref="Models.ToDoItem"/>
/// </summary>
public partial class NoteViewModel : ViewModelBase
{
    public NoteViewModel(Note item)
    {
        BaseNote = item;

        Done = item.Data.Done;
        Expanded = item.Data.Expanded;
        Text = item.Data.DecodedText;

        SubNotes = new ObservableCollection<NoteViewModel>(
            item.SubNotes.Select(n => new NoteViewModel(n))
        );
    }

    public Note BaseNote { get; set; }
    public ObservableCollection<NoteViewModel> SubNotes { get; }

    // NOTE: This property is made without source generator. Uncomment the line below to use the source generator
    // [ObservableProperty] 
    private bool _done;
    public bool Done
    {
        get { return _done; }
        set
        {
            SetProperty(ref _done, value);
            BaseNote.Data.SetState(value, BaseNote.Data.Canceled);
        }
    }

    private bool _expanded;
    public bool Expanded
    {
        get { return _expanded; }
        set
        {
            SetProperty(ref _expanded, value);
            BaseNote.Data.Expanded = value;
        }
    }

    [ObservableProperty]
    private string? _text;
}

public partial class FlattenedNoteViewModel : ViewModelBase
{
    public FlattenedNoteViewModel(FlattenedNote item)
    {
        FlattenedNote = item;
    }

    public FlattenedNote FlattenedNote { get; set; }

    public uint Depth => FlattenedNote.Depth;

    /// <summary>True when this row is a symlink to another note.</summary>
    public bool IsLink => FlattenedNote.OriginalNote.Data.LinkTargetId != null;

    /// <summary>
    /// The note whose content this row displays and edits. For symlink rows that is the resolved
    /// target (set during flatten); for regular notes it is the note itself. Structural operations
    /// (move/delete/insert sibling) still use <see cref="FlattenedNote"/>.OriginalNote - the link
    /// that lives in this position.
    /// </summary>
    public Note EffectiveNote => FlattenedNote.DereferencedNote ?? FlattenedNote.OriginalNote;

    // Text box left padding grows on symlink rows to make room for the 🔗 marker.
    public Thickness TextPadding => IsLink ? new Thickness(20, 5, 2, 5) : new Thickness(2, 5);

    /// <summary>Re-reads every bound value from the underlying note (used after external data
    /// changes were merged in place).</summary>
    public void RefreshBindings() => OnPropertyChanged(string.Empty);

    // The same canonical note can be displayed in several rows at once (a note under an expanded
    // symlink and its own place in the backlog). Data changes are shared, but each row has its own
    // bindings - so after editing content, tell every other row showing the same note to re-read
    // its values. (Edits through a link must show up on the canonical row and vice versa.)
    void NotifySharedContentRows()
    {
        if (mainView?.DataContext is not MainViewModel model)
            return;
        var effective = EffectiveNote;
        foreach (var fnvm in model.FlattenedNoteVMs)
        {
            if (ReferenceEquals(fnvm, this))
                continue;
            if (fnvm.EffectiveNote == effective)
                fnvm.OnPropertyChanged(string.Empty); // refresh all bindings of the shared note
        }
    }

    public string NumRecursiveTodoChildren
    {
        get
        {
            var effectiveNote = EffectiveNote;
            var children = effectiveNote.RecursiveSubNotes().Where(x => x.Note != effectiveNote && !string.IsNullOrWhiteSpace(x.Note.Data.DecodedText));
            var undoneChildren = children.Where(x => !x.Note.Data.Done && !x.Note.Data.Canceled);

            var childCount = children.Count();
            var undoneChildCount = undoneChildren.Count();

            if (childCount <= 0 || FlattenedNote.OriginalNote.Data.Expanded)
                return "";
            if (undoneChildCount >= 10)
                return "✹";
            return undoneChildCount.ToString();
        }
    }

    private bool _done;
    public bool Done
    {
        get { return EffectiveNote.Data.Done; }
        set
        {
            // SetState stamps StateLastChanged when the state really changes (and leaves it alone for
            // a write that changes nothing).
            EffectiveNote.Data.SetState(value, EffectiveNote.Data.Canceled);
            if (mainView != null)
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Update,
                    NoteId = EffectiveNote.Id,
                    Data = EffectiveNote.Data
                });
            SetProperty(ref _done, value);
            OnPropertyChanged(nameof(Closed));
            OnPropertyChanged(nameof(ShowCanceledGlyph));
            NotifySharedContentRows();
            NotifyAncestorTodoCounts();
        }
    }

    private bool _canceled;
    public bool Canceled
    {
        get { return EffectiveNote.Data.Canceled; }
        set
        {
            EffectiveNote.Data.SetState(EffectiveNote.Data.Done, value);
            if (mainView != null)
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Update,
                    NoteId = EffectiveNote.Id,
                    Data = EffectiveNote.Data
                });
            SetProperty(ref _canceled, value);
            OnPropertyChanged(nameof(Closed));
            OnPropertyChanged(nameof(ShowCanceledGlyph));
            NotifySharedContentRows();
            NotifyAncestorTodoCounts();
        }
    }

    // Canceled should behave exactly like Done everywhere in the UI (crossed through text, no
    // editing, ...), so bind the Done-based styling to this combined flag instead.
    public bool Closed => Done || Canceled;

    // Show the custom canceled checkbox (gray box with a dash) instead of the platform checkbox.
    // Done wins if both flags are somehow set, so never show the gray box over the done check.
    public bool ShowCanceledGlyph => Canceled && !Done;

    /// <summary>Primary click on the checkbox: open &lt;-&gt; done; clicking a canceled note reopens it.</summary>
    public void ToggleDone()
    {
        if (Done)
            Done = false;
        else if (Canceled)
            Canceled = false;
        else
            Done = true;
    }

    /// <summary>Middle click / menu: toggle canceled. Done takes precedence while both are set,
    /// so canceling a done note clears done first to make the canceled state visible.</summary>
    public void ToggleCanceled()
    {
        if (Canceled)
            Canceled = false;
        else
        {
            Done = false;
            Canceled = true;
        }
    }

    // Info-menu display: when this note was created. New notes are stamped at creation
    // (Note.EmptyNote), old notes without the value get backfilled on load (MainViewModel.LoadNew).
    public string CreatedInfo
    {
        get
        {
            var created = EffectiveNote.Data.Created;
            return $"Created: {(created.HasValue ? created.Value.ToString("yyyy-MM-dd HH:mm") : "—")}";
        }
    }

    // Info-menu display: when the note's state (Done/Canceled, see NoteData.SetState) last changed.
    // "—" while the state never changed since that field existed, and for notes whose state was last
    // changed before it did: unlike Created, this is never backfilled - the change time of an old note
    // is simply unknown, and guessing "now" would be a wrong answer instead of a missing one.
    public string StateChangedInfo
    {
        get
        {
            var changed = EffectiveNote.Data.StateLastChanged;
            return $"State changed: {(changed.HasValue ? changed.Value.ToString("yyyy-MM-dd HH:mm") : "—")}";
        }
    }

    // --- Due timeframe ---

    /// <summary>The timeframe this note is due in; either end may be unset. Setting one queues an
    /// Update change like the other note flags, so it reaches the server with the note's data.</summary>
    public DateTimeOffset? DueFrom
    {
        get { return EffectiveNote.Data.DueFrom; }
        set
        {
            EffectiveNote.Data.DueFrom = value;
            QueueNoteUpdate();
        }
    }

    public DateTimeOffset? DueTo
    {
        get { return EffectiveNote.Data.DueTo; }
        set
        {
            EffectiveNote.Data.DueTo = value;
            QueueNoteUpdate();
        }
    }

    public bool HasDueTimeframe => DueTimeframe.Has(EffectiveNote.Data.DueFrom, EffectiveNote.Data.DueTo);

    /// <summary>True while the current time is inside the note's timeframe - the row shows its alarm
    /// then. Re-evaluated by the view model's timer (see <see cref="RefreshDueState"/>).</summary>
    public bool IsDueNow => DueTimeframe.IsDue(EffectiveNote.Data.DueFrom, EffectiveNote.Data.DueTo, DateTimeOffset.Now);

    public string DueInfo => $"Due: {DueTimeframe.Describe(EffectiveNote.Data.DueFrom, EffectiveNote.Data.DueTo)}";

    bool lastDueState;

    /// <summary>Re-reads the due state and tells the UI when it changed. Called from the timer, so it
    /// stays quiet (and the rows stay unrendered) while nothing changes.</summary>
    public void RefreshDueState()
    {
        bool due = IsDueNow;
        if (due == lastDueState)
            return;

        lastDueState = due;
        OnPropertyChanged(nameof(IsDueNow));
    }

    // Queues the note's data (including the timeframe) as an Update and refreshes the bindings that
    // depend on it, on every row showing this note.
    void QueueNoteUpdate()
    {
        if (mainView != null)
            Config.Data.AddNoteChange(new NoteChange()
            {
                Type = NoteChangeType.Update,
                NoteId = EffectiveNote.Id,
                Data = EffectiveNote.Data
            });

        OnPropertyChanged(nameof(DueFrom));
        OnPropertyChanged(nameof(DueTo));
        OnPropertyChanged(nameof(HasDueTimeframe));
        OnPropertyChanged(nameof(IsDueNow));
        OnPropertyChanged(nameof(DueInfo));
        NotifySharedContentRows();
    }

    private bool _hidden;
    public bool Hidden
    {
        get { return EffectiveNote.Data.Hidden; }
        set
        {
            EffectiveNote.Data.Hidden = value;
            if (mainView != null)
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Update,
                    NoteId = EffectiveNote.Id,
                    Data = EffectiveNote.Data
                });
            SetProperty(ref _hidden, value);
            OnPropertyChanged(nameof(ShowSpoiler));
            NotifySharedContentRows();
        }
    }
    [ObservableProperty]
    private bool _notTemporarilyUnHidden = true;

    // True while this row's text box has focus. A hidden note is revealed (and editable) while its
    // text box is being edited, and covered again when the focus leaves.
    [ObservableProperty]
    private bool _isEditing;

    partial void OnIsEditingChanged(bool value) => OnPropertyChanged(nameof(ShowSpoiler));

    /// <summary>Whether the spoiler cover (the dark rectangle over the text) is shown: only for a
    /// hidden note that is not currently being edited.</summary>
    public bool ShowSpoiler => Hidden && !IsEditing;

    // Expansion state stays on the row's own note (per-link for symlinks, shared for the note
    // itself), so it is NOT routed through EffectiveNote.
    private bool _expanded;
    public bool Expanded
    {
        get { return FlattenedNote.OriginalNote.Data.Expanded; }
        set
        {
            FlattenedNote.OriginalNote.Data.Expanded = value;
            if (mainView != null)
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Update,
                    NoteId = FlattenedNote.OriginalNote.Id,
                    Data = FlattenedNote.OriginalNote.Data
                });
            _expanded = value;

            // Always notify: the backing field can disagree with the note data (the data survives
            // re-flattens/loads while this instance's field starts out false).
            NotifyExpansionRows();
        }
    }

    // The arrow and the blue "incomplete children" badge both depend on the expansion flag, so only
    // those two bindings are refreshed - on this row and on every other row showing the same note -
    // instead of every binding (text, recursive counts) which is noticeably slow on mobile.
    void NotifyExpansionRows()
    {
        OnPropertyChanged(nameof(Expanded));
        OnPropertyChanged(nameof(NumRecursiveTodoChildren));

        if (mainView?.DataContext is not MainViewModel model)
            return;
        var note = FlattenedNote.OriginalNote;
        foreach (var fnvm in model.FlattenedNoteVMs)
        {
            if (ReferenceEquals(fnvm, this))
                continue;
            if (ReferenceEquals(fnvm.FlattenedNote.OriginalNote, note))
            {
                fnvm.OnPropertyChanged(nameof(Expanded));
                fnvm.OnPropertyChanged(nameof(NumRecursiveTodoChildren));
            }
        }
    }

    // A collapsed ancestor's blue badge counts the undone notes below it, so it has to re-read the
    // count when a descendant's done/canceled state changes. The ancestor can be displayed in several
    // rows (expanded symlink mirrors), so all of them are refreshed.
    void NotifyAncestorTodoCounts()
    {
        if (mainView?.DataContext is not MainViewModel model)
            return;

        var ancestors = new HashSet<Note>();
        for (var ancestor = FlattenedNote.Parent; ancestor != null; ancestor = ancestor.Parent)
            ancestors.Add(ancestor.OriginalNote);
        if (ancestors.Count == 0)
            return;

        foreach (var fnvm in model.FlattenedNoteVMs)
            if (ancestors.Contains(fnvm.FlattenedNote.OriginalNote))
                fnvm.OnPropertyChanged(nameof(NumRecursiveTodoChildren));
    }

    private string _text = "";
    public string Text
    {
        get { return EffectiveNote.Data.DecodedText ?? ""; }
        set
        {
            // The text before this edit seeds the trash history: a note whose text was loaded from
            // another device (or that was never typed here) must still keep its full text when the
            // user backspaces it away on this one.
            var previousText = EffectiveNote.Data.DecodedText;

            EffectiveNote.Data.DecodedText = value;
            if (mainView != null)
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Update,
                    NoteId = EffectiveNote.Id,
                    Data = EffectiveNote.Data
                });
            SetProperty(ref _text, value);
            NotifySharedContentRows();

            // Remember the text from before the user starts backspacing, so deleting the emptied note
            // can still put the real text in the trash (see MainViewModel.RememberNoteText).
            if (mainView?.DataContext is MainViewModel model)
            {
                model.RememberNoteText(EffectiveNote.Id, previousText);
                model.RememberNoteText(EffectiveNote.Id, value);
            }
        }
    }
}