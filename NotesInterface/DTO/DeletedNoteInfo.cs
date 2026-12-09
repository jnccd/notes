using System;

namespace Notes.Interface.DTO;

/// <summary>
/// One entry of a user's trash: the note that was actually deleted (the root of the deleted subtree),
/// its content at deletion time, and how many notes that deletion removed in total.
///
/// The subtree itself is not sent with the list - it can be arbitrarily large, and the client only
/// needs a preview. Restoring is done by the trash entry's <see cref="Id"/> on the server.
/// </summary>
public class DeletedNoteInfo
{
    /// <summary>Identifier of the trash entry (the root row of that deletion).</summary>
    public Guid Id { get; set; }

    /// <summary>Id the note had in the active tree at deletion time.</summary>
    public Guid NoteId { get; set; }

    /// <summary>When the deletion happened (UTC).</summary>
    public DateTime DeletedAt { get; set; }

    /// <summary>The deleted note's data at deletion time; used for the preview in the trash list.</summary>
    public NoteData Data { get; set; } = new();

    /// <summary>Number of notes the deletion removed, including the deleted note itself.</summary>
    public int TotalNotes { get; set; }
}
