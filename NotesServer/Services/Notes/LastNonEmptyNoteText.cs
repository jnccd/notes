using System.Collections.Concurrent;

namespace NotesServer.Services.Notes;

/// <summary>
/// Remembers the last non-empty text of notes that are being emptied, so deleting the now-empty note
/// puts the note's real (pre-backspace) text in the trash instead of an "(empty note)" entry.
///
/// This is only needed for that one flow: a user backspaces a note's text away and then presses
/// backspace once more to delete the note. The server already saw the text in an earlier Update, so
/// it only has to keep it until the Delete arrives.
///
/// The entries live in memory, per server process, for a few minutes and are capped, so a long
/// editing session cannot grow this without bound. A miss only means the trash entry stays empty,
/// which is exactly what happens today.
/// </summary>
public static class LastNonEmptyNoteText
{
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    const int MaxEntries = 2000;

    sealed record Entry(string Text, DateTimeOffset RememberedAt);

    static readonly ConcurrentDictionary<(string UserId, Guid NoteId), Entry> Entries = new();

    /// <summary>
    /// Remembers the text a note currently has when it is not blank. A blank text keeps whatever was
    /// remembered before, which is exactly the text from before the user started backspacing.
    /// </summary>
    public static void Remember(string userId, Guid noteId, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (Entries.TryGetValue((userId, noteId), out var remembered)
            && text.Length < remembered.Text.Length
            && remembered.Text.StartsWith(text, StringComparison.Ordinal))
        {
            // The user is backspacing: the sync sent a shorter prefix of the text we already have.
            // Keep the original text instead of replacing it with the shrinking intermediate snapshot.
            return;
        }

        if (Entries.Count >= MaxEntries)
            Prune();
        if (Entries.Count >= MaxEntries)
            return;

        Entries[(userId, noteId)] = new Entry(text, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Takes the remembered text for a note that is about to be deleted, or null when it is too old.
    /// The entry is consumed, so it can never leak text into a later unrelated note with the same id.
    /// </summary>
    public static string? Take(string userId, Guid noteId)
    {
        if (!Entries.TryRemove((userId, noteId), out var entry))
            return null;

        return DateTimeOffset.UtcNow - entry.RememberedAt <= Lifetime ? entry.Text : null;
    }

    static void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - Lifetime;
        foreach (var (key, entry) in Entries)
            if (entry.RememberedAt < cutoff)
                Entries.TryRemove(key, out _);
    }
}
