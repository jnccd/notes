using Notes.Interface.DTO;

namespace Notes.Interface;

/// <summary>
/// One display row of a note tree: what a flattened list shows for a note (the app's note list,
/// the Android home-screen widget).
/// </summary>
/// <param name="NoteId">The note that sits at this position. A symlink row is the link note itself,
/// so expand/collapse and structural actions use this id.</param>
/// <param name="ContentNoteId">The note whose text and state this row shows: the resolved target
/// for a symlink row, otherwise the same note as <paramref name="NoteId"/>. Done/canceled, hidden
/// and text edits go to this id (the app's FlattenedNoteViewModel.EffectiveNote).</param>
/// <param name="Depth">Indentation level: 0 for the note the flattening started at.</param>
/// <param name="Text">Decoded text of the content note; replaced by <see cref="Note.HiddenMask"/>
/// when hidden and the flattening asked for masking.</param>
/// <param name="Done">Content note is done.</param>
/// <param name="Canceled">Content note is canceled.</param>
/// <param name="Hidden">Content note is hidden ("spoiler").</param>
/// <param name="Expanded">The note at this position (the link, for a symlink row) is expanded.</param>
/// <param name="HasChildren">There are children to reveal when this row is expanded.</param>
/// <param name="IsLink">The note at this position is a symlink.</param>
public sealed record NoteRow(
    Guid NoteId,
    Guid ContentNoteId,
    int Depth,
    string Text,
    bool Done,
    bool Canceled,
    bool Hidden,
    bool Expanded,
    bool HasChildren,
    bool IsLink);

/// <summary>
/// Flattens a note tree into the rows a list displays, in the order the app shows them and
/// <see cref="Note.SubtreeToStyledString"/> prints them. Kept next to the DTO so the app's list,
/// the export and the Android widget all agree on what a row is (collapse, symlinks, hidden notes).
/// </summary>
public static class NoteRows
{
    /// <summary>
    /// Flattens <paramref name="root"/> (its own row first, at depth 0). A collapsed note's children
    /// are skipped unless <paramref name="includeCollapsedChildren"/> is set. With a
    /// <paramref name="derefResolver"/> a symlink row shows its resolved target's text/state and,
    /// when it is expanded, the target's children. With <paramref name="maskHidden"/> a hidden
    /// note's text is replaced by <see cref="Note.HiddenMask"/>.
    /// </summary>
    public static List<NoteRow> Flatten(Note root, Func<Guid, Note?>? derefResolver = null, bool includeCollapsedChildren = false, bool maskHidden = false)
    {
        var rows = new List<NoteRow>();
        var path = new HashSet<Guid>();
        Append(root, 0, derefResolver, includeCollapsedChildren, maskHidden, rows, path);
        return rows;
    }

    static void Append(Note node, int depth, Func<Guid, Note?>? derefResolver, bool includeCollapsedChildren, bool maskHidden, List<NoteRow> rows, HashSet<Guid> path)
    {
        if (!path.Add(node.Id))
            return; // cycle guard (should not happen for a plain tree)
        try
        {
            bool isLink = node.Data.LinkTargetId != null;
            string text;
            bool done = false, canceled = false, hidden = false, expanded = false, hasChildren = false;
            Guid contentNoteId = node.Id;
            List<Note> children = [];

            if (isLink && derefResolver != null)
            {
                var target = ResolveTarget(node.Data.LinkTargetId!.Value, derefResolver, path);
                if (target != null && !path.Contains(target.Id))
                {
                    contentNoteId = target.Id;
                    text = target.Data.DecodedText ?? "";
                    done = target.Data.Done;
                    canceled = target.Data.Canceled;
                    hidden = target.Data.Hidden;
                    expanded = node.Data.Expanded;               // per-link expansion
                    hasChildren = target.SubNotes.Count > 0;
                    children = (expanded || includeCollapsedChildren) ? target.SubNotes : []; // children come from the target
                }
                else
                {
                    // Unresolvable link: the row falls back to the link note itself, so does the mask.
                    text = "";
                    hidden = node.Data.Hidden;
                }
            }
            else
            {
                text = node.Data.DecodedText ?? "";
                done = node.Data.Done;
                canceled = node.Data.Canceled;
                hidden = node.Data.Hidden;
                expanded = node.Data.Expanded;
                hasChildren = node.SubNotes.Count > 0;
                children = (expanded || includeCollapsedChildren) ? node.SubNotes : [];
            }

            if (maskHidden && hidden)
                text = Note.HiddenMask;

            rows.Add(new NoteRow(node.Id, contentNoteId, depth, text, done, canceled, hidden, expanded, hasChildren, isLink));

            foreach (var child in children)
                Append(child, depth + 1, derefResolver, includeCollapsedChildren, maskHidden, rows, path);
        }
        finally
        {
            path.Remove(node.Id);
        }
    }

    static Note? ResolveTarget(Guid targetId, Func<Guid, Note?> derefResolver, HashSet<Guid> path)
    {
        var seen = new HashSet<Guid>();
        Guid current = targetId;
        while (seen.Add(current))
        {
            if (path.Contains(current))
                return null; // would inline an ancestor - treat as unresolvable here
            var target = derefResolver(current);
            if (target == null)
                return null;
            if (target.Data.LinkTargetId is Guid next)
            {
                current = next;
                continue;
            }
            return target;
        }
        return null; // link-to-link cycle
    }
}
