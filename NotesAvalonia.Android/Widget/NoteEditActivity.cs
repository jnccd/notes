using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using NotesAvalonia.Configuration;
using System;

namespace NotesAvalonia.Android
{
    /// <summary>
    /// The widget's note text box. A home-screen widget cannot contain an EditText (RemoteViews does
    /// not support it), so tapping a note's text in the widget opens this translucent activity over
    /// the launcher: the note's text in a normal EditText, with Save / Cancel. Saving applies the
    /// change to the note in the widget's cached tree, queues the Update change the app would queue,
    /// re-renders the widget and schedules a sync - then closes straight back to the home screen.
    /// </summary>
    [Activity(
        Theme = "@style/NoteEditOverlay",
        Exported = false,
        LaunchMode = LaunchMode.SingleTop,
        // Own, empty task affinity: started with NewTask from the widget's broadcast the editor gets a
        // task of its own instead of being pushed onto the notes app's task. Without this the app's
        // task came to the front and closed the editor revealed MainActivity (the old task showed up
        // again) - finishing the overlay now returns straight to the home screen.
        TaskAffinity = "",
        NoHistory = true,
        ExcludeFromRecents = true,
        WindowSoftInputMode = SoftInput.AdjustResize | SoftInput.StateVisible,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden)]
    public class NoteEditActivity : Activity
    {
        Guid noteId;
        EditText? editText;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.note_edit_layout);
            Window?.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateVisible);

            editText = FindViewById<EditText>(Resource.Id.noteEditText);
            var scrim = FindViewById<View>(Resource.Id.noteEditScrim);
            var panel = FindViewById<View>(Resource.Id.noteEditPanel);
            var cancel = FindViewById<Button>(Resource.Id.noteEditCancel);
            var save = FindViewById<Button>(Resource.Id.noteEditSave);

            if (!Guid.TryParse(Intent?.GetStringExtra(WidgetDataRepository.ExtraNoteId), out noteId))
            {
                Finish();
                return;
            }

            var note = WidgetDataRepository.FindCachedNote(this, noteId);
            if (note == null)
            {
                // Gone (deleted on the server since the last refresh).
                WidgetDataRepository.Log($"note {noteId} cannot be edited from the widget (missing)");
                Finish();
                return;
            }

            editText!.Text = note.Data.DecodedText;
            editText.SetSelection(editText.Text?.Length ?? 0);
            editText.RequestFocus();

            // Tapping the dimmed area behind the panel closes without saving; taps on the panel
            // itself must not fall through to the scrim.
            scrim?.Click += (_, _) => Finish();
            panel?.Click += (_, _) => { };
            cancel?.Click += (_, _) => Finish();
            save?.Click += (_, _) => Save();
        }

        void Save()
        {
            try
            {
                var newText = editText?.Text ?? "";
                WidgetDataRepository.ApplyNoteAction(this, noteId, note =>
                {
                    if (note.Data.DecodedText == newText)
                        return false;
                    note.Data.DecodedText = newText;
                    return true;
                });
            }
            catch (Exception ex)
            {
                WidgetDataRepository.Log($"widget text save failed: {ex}");
            }

            Finish();
        }
    }
}
