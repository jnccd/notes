using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotesAvalonia.ViewModels;

/// <summary>
/// One entry of the trash flyout: a note that was deleted (with its subtree), as returned by the
/// server. <see cref="Id"/> identifies the deletion, which is what the server restores.
/// </summary>
public partial class TrashEntryViewModel : ViewModelBase
{
    public TrashEntryViewModel(Guid id, string preview, string details)
    {
        Id = id;
        Preview = preview;
        Details = details;
    }

    /// <summary>Id of the trash entry, i.e. the root of the deleted subtree.</summary>
    public Guid Id { get; }

    /// <summary>First line of the deleted note's text, shown as the preview.</summary>
    public string Preview { get; }

    /// <summary>How many notes the deletion removed, and when it happened.</summary>
    public string Details { get; }

    /// <summary>True while a restore request for this entry is in flight (the button is disabled).</summary>
    [ObservableProperty]
    private bool _restoring;
}
