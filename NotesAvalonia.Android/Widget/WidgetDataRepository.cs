using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Widget;
using Notes.Interface;
using Notes.Interface.DTO;
using NotesAvalonia.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

#pragma warning disable CA1422 // SetRemoteAdapter(int, Intent) and NotifyAppWidgetViewDataChanged are
// obsolete on API 35+ in favour of RemoteViews.RemoteCollectionItems. The service-backed adapter is the
// only option below API 31 (the app supports 23+) and it still works on current Android versions; switch
// the >= 31 path to RemoteCollectionItems if the deprecated calls ever stop working.

namespace NotesAvalonia.Android
{
    /// <summary>
    /// The widget's data and RemoteViews plumbing.
    ///
    /// The widget shows a list of note rows. Its data lives in its own small cache inside
    /// MyWidgetPrefs (the current user's note tree as JSON), which both refresh paths overwrite:
    /// the app (MainActivity, from Config's tree) and WidgetUpdateWorker (from the tree it fetches
    /// from the server). Widget actions (expand, done, text) edit the cached tree and queue the same
    /// Update change the app would queue into Config's unsynced-changes list, so the app's sync
    /// sends them; the cached tree is what the rows render and what a row action works on, so the
    /// widget never renders one tree and acts on another.
    /// </summary>
    public static class WidgetDataRepository
    {
        private const string PREFS_NAME = "MyWidgetPrefs";
        private const string KEY_TREE = "WidgetTree";
        private const string KEY_OLD_TEXT = "WidgetData"; // the old text widget's single blob; dropped on save

        /// <summary>logcat tag every widget decision is written under (`adb logcat -s NotesWidget`).</summary>
        public const string LogTag = "NotesWidget";

        // Extras carried by the widget's action intents (template intent + per-row fill-in intents).
        public const string ExtraAction = "noteswidget.ACTION";
        public const string ExtraNoteId = "noteswidget.NOTE_ID";
        public const string ActionToggleExpand = "toggle_expand";
        public const string ActionToggleDone = "toggle_done";
        public const string ActionEditText = "edit_text";

        /// <summary>
        /// Writes one line to the app's log file (the "Show Logs" popup in the app reads the same
        /// file) and to logcat, so both widget update paths - the periodic worker and the activity
        /// itself - can be followed either way.
        /// </summary>
        public static void Log(string message)
        {
            try { Notes.Interface.Logger.WriteLine($"{DateTime.Now}: [Widget] {message}"); } catch { }
            try { global::Android.Util.Log.Info(LogTag, message); } catch { }
        }

        // ----- the cached note tree ---------------------------------------------------------------

        /// <summary>The note tree the widget currently displays (a private, app-owned cache).</summary>
        public static List<Note> LoadTree(Context context)
        {
            try
            {
                var prefs = context.GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
                var json = prefs?.GetString(KEY_TREE, null);
                if (!string.IsNullOrWhiteSpace(json))
                    return JsonSerializer.Deserialize<List<Note>>(json, NoteJson.Default) ?? [];
            }
            catch (Exception ex)
            {
                Log($"could not read the widget tree cache: {ex}");
            }

            // No cache yet (first run after the widget became a list): fall back to the tree the app
            // edits - the next app or worker refresh writes the cache.
            lock (Config.Data)
            {
                return Config.Data.CurrentUsersNotePayload()?.Notes ?? [];
            }
        }

        /// <summary>Stores a note tree as the widget's data (used by the worker with the server's tree).</summary>
        public static void SaveTree(Context context, List<Note>? notes)
        {
            try
            {
                SaveTreeJson(context, JsonSerializer.Serialize(notes ?? [], NoteJson.Default));
            }
            catch (Exception ex)
            {
                Log($"could not store the widget tree cache: {ex}");
            }
        }

        /// <summary>Stores the app's current note tree as the widget's data (the in-app refresh).</summary>
        public static void SaveTreeFromConfig(Context context)
        {
            try
            {
                string json;
                lock (Config.Data)
                    json = JsonSerializer.Serialize(Config.Data.CurrentUsersNotePayload()?.Notes ?? [], NoteJson.Default);
                SaveTreeJson(context, json);
            }
            catch (Exception ex)
            {
                Log($"could not store the widget tree cache: {ex}");
            }
        }

        static void SaveTreeJson(Context context, string json)
        {
            var prefs = context.GetSharedPreferences(PREFS_NAME, FileCreationMode.Private);
            var editor = prefs?.Edit();
            if (editor == null)
                return;
            editor.PutString(KEY_TREE, json);
            editor.Remove(KEY_OLD_TEXT);
            editor.Apply();
        }

        public static Note? FindNoteById(IEnumerable<Note>? notes, Guid id)
        {
            if (notes == null)
                return null;
            foreach (var note in notes)
            {
                if (note.Id == id)
                    return note;
                var found = FindNoteById(note.SubNotes, id);
                if (found != null)
                    return found;
            }
            return null;
        }

        /// <summary>The note with this id in the widget's own tree (what the widget displays).</summary>
        public static Note? FindCachedNote(Context context, Guid id) => FindNoteById(LoadTree(context), id);

        // ----- rows -------------------------------------------------------------------------------

        /// <summary>
        /// The list rows the widget shows right now: the visible part of the cached note tree (a
        /// collapsed note hides its children), with symlink rows resolving to their target's text and
        /// hidden notes masked to <see cref="Note.HiddenMask"/>. Never throws - an unreadable tree
        /// just yields no rows.
        /// </summary>
        public static List<NoteRow> GetRows(Context context)
        {
            try
            {
                var notes = LoadTree(context);
                if (notes.Count == 0)
                    return [];

                // The tree root is a display construct with no note of its own: give the shared
                // flattener an expanded root to start from and drop its own row afterwards.
                var root = new Note { Data = { Expanded = true }, SubNotes = notes };
                return NoteRows.Flatten(root, id => FindNoteById(root.SubNotes, id), maskHidden: true)
                    .Skip(1)
                    .Select(r => r with { Depth = r.Depth - 1 })
                    .ToList();
            }
            catch (Exception ex)
            {
                Log($"could not build widget rows: {ex}");
                return [];
            }
        }

        // ----- widget actions ---------------------------------------------------------------------

        /// <summary>
        /// Applies a widget action to a note of the widget's cached tree: the note is modified, the
        /// tree saved, the very Update change the app would queue for such an edit is added to
        /// Config's unsynced-changes list (so the app's sync sends it to the server), Config is
        /// saved, the widget is re-rendered and a one-shot sync is scheduled. <paramref name="apply"/>
        /// returns false when it changed nothing (no change is queued then). Returns false when the
        /// note was not found (e.g. deleted on the server since the last refresh).
        /// </summary>
        public static bool ApplyNoteAction(Context context, Guid noteId, Func<Note, bool> apply)
        {
            List<Note> tree;
            Note? note;
            try
            {
                tree = LoadTree(context);
                note = FindNoteById(tree, noteId);
            }
            catch (Exception ex)
            {
                Log($"widget action could not read the note tree: {ex}");
                return false;
            }

            if (note == null)
            {
                Log($"widget action: note {noteId} no longer exists in the widget tree");
                return false;
            }

            if (!apply(note))
                return true; // nothing changed (e.g. the text was saved unchanged)

            lock (Config.Data)
            {
                // AddNoteChange stamps the optimistic-concurrency revision on note.Data (BaseRev =
                // the revision this change builds on, then Rev+1), so the widget tree must be saved
                // after it: the cached tree then carries the bumped revision and a following widget
                // action coalesces with the queued change the same way the app's own edits do.
                Config.Data.AddNoteChange(new NoteChange
                {
                    Type = NoteChangeType.Update,
                    NoteId = note.Id,
                    Data = note.Data,
                });
                Config.Save();
            }

            SaveTree(context, tree);
            UpdateWidget(context);
            WidgetUpdateWorker.SyncNow(context);
            return true;
        }

        // ----- RemoteViews ------------------------------------------------------------------------

        // widget_layout's root padding (must match the XML) and the smallest comfortable row height.
        const int RootPaddingDp = 4;
        const int MinRowHeightDp = 24;
        // The launcher reports the widget height in whole dp; keep a small margin so a rounding
        // difference can never make a sliver of the next row peek out at the bottom.
        const int RowFitSafetyDp = 2;
        const int DefaultRowHeightDp = 28;

        /// <summary>
        /// The row height (px) and list height (px) for one widget instance, chosen so the list's
        /// viewport is a whole number of rows: the launcher's reported height (in portrait
        /// OPTION_APPWIDGET_MAX_HEIGHT, in landscape OPTION_APPWIDGET_MIN_HEIGHT - Android's
        /// documented "current size" keys) is split into as many equal rows as fit at
        /// <see cref="MinRowHeightDp"/> minimum, so no row is cut in half at the bottom. Rows and the
        /// list both use the returned pixel values (the factory computes the same numbers for the
        /// rows). ListHeightPx is 0 when the launcher reported nothing usable: the list then stays at
        /// match_parent and rows use the default height.
        /// </summary>
        public static (int RowHeightPx, int ListHeightPx) ComputeRowMetrics(Context context, int widgetId)
        {
            float density = context.Resources?.DisplayMetrics?.Density ?? 1f;
            int defaultRowPx = (int)(DefaultRowHeightDp * density);
            // Exact heights are set with RemoteViews.SetViewLayoutHeight, which exists from Android 12
            // (API 31). Older versions keep the layout's natural row heights (0 = leave untouched).
            if (!OperatingSystem.IsAndroidVersionAtLeast(31))
                return (0, 0);
            try
            {
                var options = AppWidgetManager.GetInstance(context)?.GetAppWidgetOptions(widgetId);
                if (options != null)
                {
                    bool landscape = context.Resources?.Configuration?.Orientation == global::Android.Content.Res.Orientation.Landscape;
                    int heightDp = options.GetInt(
                        landscape ? AppWidgetManager.OptionAppwidgetMinHeight : AppWidgetManager.OptionAppwidgetMaxHeight,
                        0);
                    int paddingPx = (int)(RootPaddingDp * density) * 2;
                    int availablePx = (int)(heightDp * density) - paddingPx - (int)(RowFitSafetyDp * density);
                    if (heightDp > 0 && availablePx > 0)
                    {
                        int minRowPx = Math.Max(1, (int)(MinRowHeightDp * density));
                        int rows = Math.Max(1, availablePx / minRowPx);
                        int rowPx = availablePx / rows;
                        return (rowPx, rowPx * rows);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"could not read widget size options: {ex}");
            }
            return (defaultRowPx, 0);
        }

        /// <summary>
        /// The RemoteViews of one widget instance: the notes icon that opens the app, the note list
        /// backed by <see cref="WidgetListService"/>, and the click template the row fill-in intents
        /// combine with (see <see cref="WidgetActionReceiver"/>).
        /// </summary>
        public static RemoteViews BuildWidgetViews(Context context, int widgetId)
        {
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_layout);

            // The ListView's rows come from WidgetListService's RemoteViewsFactory, which reads the
            // widget tree cache in this app's process.
            var listIntent = new Intent(context, typeof(WidgetListService));
            listIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
            // Extras are ignored when intents are compared, so make each widget's intent distinct.
            listIntent.SetData(global::Android.Net.Uri.Parse($"noteswidget://list/{widgetId}"));
            views.SetRemoteAdapter(Resource.Id.widgetList, listIntent);
            views.SetEmptyView(Resource.Id.widgetList, Resource.Id.widgetEmpty);

            // Whole number of rows: the list's height is an exact multiple of the row height, so
            // nothing is cut in half at the bottom of the widget (rows get the same px from the
            // factory, which computes these numbers from the widget's size options too).
            var metrics = ComputeRowMetrics(context, widgetId);
            if (metrics.ListHeightPx > 0 && OperatingSystem.IsAndroidVersionAtLeast(31))
                views.SetViewLayoutHeight(Resource.Id.widgetList, metrics.ListHeightPx, (int)global::Android.Util.ComplexUnitType.Px);

            // Collection children cannot carry their own PendingIntents: they set fill-in intents
            // (WidgetListService) that are combined with this template on the ListView. The template
            // must be mutable for the fill-in extras to be merged in.
            var actionIntent = new Intent(context, typeof(WidgetActionReceiver));
            actionIntent.PutExtra(AppWidgetManager.ExtraAppwidgetId, widgetId);
            views.SetPendingIntentTemplate(Resource.Id.widgetList, PendingIntent.GetBroadcast(context, 0, actionIntent, ActionPendingIntentFlags()));

            // Notes icon (top left): opens the app, so the "whole widget opens the app" link the text
            // widget used to have is still reachable from the header.
            var openIntent = new Intent(context, typeof(MainActivity));
            openIntent.SetFlags(ActivityFlags.NewTask);
            views.SetOnClickPendingIntent(Resource.Id.widgetOpenApp, PendingIntent.GetActivity(context, 0, openIntent, PendingIntentFlags.Immutable));

            return views;
        }

        static PendingIntentFlags ActionPendingIntentFlags()
        {
            var flags = PendingIntentFlags.UpdateCurrent;
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                flags |= PendingIntentFlags.Mutable;
            return flags;
        }

        /// <summary>Re-renders every placed widget instance from the widget tree cache.</summary>
        public static void UpdateWidget(Context context)
        {
            try
            {
                var appWidgetManager = AppWidgetManager.GetInstance(context);
                var componentName = new ComponentName(context, Java.Lang.Class.FromType(typeof(MyAppWidgetProvider)));
                var ids = appWidgetManager?.GetAppWidgetIds(componentName);
                if (ids == null || ids.Length == 0)
                    return;

                foreach (var id in ids)
                {
                    appWidgetManager!.UpdateAppWidget(id, BuildWidgetViews(context, id));
                    // Tells the factory the data changed (expand/collapse/reorder change the row set).
                    appWidgetManager.NotifyAppWidgetViewDataChanged(id, Resource.Id.widgetList);
                }
            }
            catch (Exception ex)
            {
                Log($"could not update widget: {ex}");
            }
        }
    }
}
#pragma warning restore CA1422
