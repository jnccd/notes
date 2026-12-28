using Android.Content;
using Notes.Interface.DTO;
using System;

namespace NotesAvalonia.Android
{
    /// <summary>
    /// Receives the widget's row actions (expand/collapse, done, edit) that the collection's
    /// PendingIntent template combines with the row fill-in intents (see WidgetListFactory).
    ///
    /// Runs in this app's process. An action edits the note in the widget's cached tree (what the
    /// widget displays), queues the same Update change the app would queue for that edit into
    /// Config's unsynced-changes list, and re-renders the widget; WidgetDataRepository.ApplyNoteAction
    /// schedules a one-shot sync (the app's request loop does not run while the app is not open).
    /// The text edit hands over to NoteEditActivity, because a widget cannot host an EditText - the
    /// editor is a translucent activity floating over the launcher and saves through the same path.
    /// </summary>
    [BroadcastReceiver(Exported = false)]
    public class WidgetActionReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context == null || intent == null)
                return;

            try
            {
                var action = intent.GetStringExtra(WidgetDataRepository.ExtraAction);
                if (!Guid.TryParse(intent.GetStringExtra(WidgetDataRepository.ExtraNoteId), out var noteId))
                    return;

                switch (action)
                {
                    case WidgetDataRepository.ActionToggleExpand:
                        WidgetDataRepository.ApplyNoteAction(context, noteId, ToggleExpanded);
                        break;
                    case WidgetDataRepository.ActionToggleDone:
                        WidgetDataRepository.ApplyNoteAction(context, noteId, ToggleDone);
                        break;
                    case WidgetDataRepository.ActionEditText:
                        StartEditor(context, noteId);
                        break;
                }
            }
            catch (Exception ex)
            {
                WidgetDataRepository.Log($"widget action {intent.GetStringExtra(WidgetDataRepository.ExtraAction)} failed: {ex}");
            }
        }

        static bool ToggleExpanded(Note note)
        {
            note.Data.Expanded = !note.Data.Expanded;
            return true;
        }

        static bool ToggleDone(Note note)
        {
            // Same meaning as a checkbox click in the app (NoteViewModel.ToggleDone): open <-> done,
            // and clicking a canceled note reopens it. SetState stamps StateLastChanged.
            if (note.Data.Done)
                note.Data.SetState(done: false, canceled: note.Data.Canceled);
            else if (note.Data.Canceled)
                note.Data.SetState(done: false, canceled: false);
            else
                note.Data.SetState(done: true, canceled: note.Data.Canceled);
            return true;
        }

        static void StartEditor(Context context, Guid noteId)
        {
            var note = WidgetDataRepository.FindCachedNote(context, noteId);
            if (note == null)
            {
                WidgetDataRepository.Log($"widget text edit: note {noteId} no longer exists in the widget tree");
                return;
            }

            var intent = new Intent(context, typeof(NoteEditActivity));
            intent.PutExtra(WidgetDataRepository.ExtraNoteId, noteId.ToString());
            intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ExcludeFromRecents);
            context.StartActivity(intent);
        }
    }
}
