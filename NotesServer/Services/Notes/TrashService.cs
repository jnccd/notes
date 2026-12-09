using Microsoft.EntityFrameworkCore;
using Notes.Interface.DTO;

namespace NotesServer.Services.Notes;

/// <summary>
/// Reads a user's trash and puts deletions back into the live notes.
///
/// Trash rows are only ever queried through <see cref="NotesDbContext.DeletedNotesOf"/>, which is
/// scoped to one user, so a deletion can never be listed or restored by somebody else.
/// </summary>
public static class TrashService
{
    /// <summary>
    /// Lists the user's deletions, newest first - one entry per note that was deleted, with a preview
    /// of its data and the number of notes that deletion removed in total.
    /// </summary>
    public static List<DeletedNoteInfo> List(User user, NotesDbContext notesDbContext)
    {
        var rows = notesDbContext.DeletedNotesOf(user.UserId).AsNoTracking().ToList();
        var childrenOf = ChildrenByDeletedParent(rows);

        int CountNotes(Guid deletedNoteId) =>
            1 + childrenOf[deletedNoteId].Sum(child => CountNotes(child.Id));

        return rows
            .Where(row => row.ParentDeletedNoteId == null)
            .OrderByDescending(row => row.DeletedAt)
            .Select(row => new DeletedNoteInfo
            {
                Id = row.Id,
                NoteId = row.NoteId,
                DeletedAt = row.DeletedAt,
                Data = row.Data,
                TotalNotes = CountNotes(row.Id),
            })
            .ToList();
    }

    /// <summary>
    /// Puts the notes of one deletion back into the live payload - under the parent it was deleted
    /// from, at the position it had, with the subtree restored in its original order - and removes the
    /// deletion from the trash. Returns null on success, or the status/message to report.
    /// </summary>
    public static (int Status, string Message)? Restore(User user, NotesDbContext notesDbContext, Guid trashRootId)
    {
        var payload = user.NotesPayload;
        if (payload == null)
            return (StatusCodes.Status404NotFound, "No notes payload exists for this user.");

        var rows = notesDbContext.DeletedNotesOf(user.UserId).ToList();
        var root = rows.FirstOrDefault(row => row.Id == trashRootId && row.ParentDeletedNoteId == null);
        if (root == null)
            return (StatusCodes.Status404NotFound, "That deleted note was not found (it may have been restored already).");

        var childrenOf = ChildrenByDeletedParent(rows);

        Note BuildNote(DeletedNote row) => new()
        {
            Id = row.NoteId,
            Data = row.Data,
            SubNotes = childrenOf[row.Id]
                .OrderBy(child => child.ChildIndex)
                .ThenBy(child => child.NoteId)
                .Select(BuildNote)
                .ToList(),
        };
        var restoredRoot = BuildNote(root);

        // Restoring must never duplicate a note id: the payload's ids have to stay unique for links
        // and sync to keep working. If one of them lives again, refuse instead of corrupting the tree.
        var liveIds = payload.GetAllNotes().Select(position => position.Note.Id).ToHashSet();
        if (restoredRoot.RecursiveSubNotes().Any(position => liveIds.Contains(position.Note.Id)))
            return (StatusCodes.Status409Conflict,
                "At least one note of this deletion exists in the notes again, so it cannot be restored without duplicate note ids.");

        // Back where it was rooted: the original parent, at the original position. The parent may be
        // gone by now (deleted in the meantime) - then the subtree comes back at the top level, which
        // is the only place that definitely still exists.
        var originalParent = root.OriginalParentId is Guid parentId
            ? payload.GetAllNotes().FirstOrDefault(position => position.Note.Id == parentId)?.Note
            : null;
        if (originalParent != null)
            originalParent.SubNotes.Insert(Math.Clamp(root.ChildIndex, 0, originalParent.SubNotes.Count), restoredRoot);
        else
            payload.Notes.Add(restoredRoot);

        // The whole deletion goes with the restore: its root and every row reachable from it.
        var deletionRows = new List<DeletedNote>();
        void Collect(DeletedNote row)
        {
            deletionRows.Add(row);
            foreach (var child in childrenOf[row.Id])
                Collect(child);
        }
        Collect(root);
        notesDbContext.DeletedNotes.RemoveRange(deletionRows);

        payload.Checksum = payload.GenerateChecksum();
        payload.SaveTime = DateTime.Now;
        notesDbContext.SaveChanges();
        return null;
    }

    static ILookup<Guid, DeletedNote> ChildrenByDeletedParent(List<DeletedNote> rows) =>
        rows.Where(row => row.ParentDeletedNoteId != null)
            .ToLookup(row => row.ParentDeletedNoteId!.Value);
}
