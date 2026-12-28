using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Text.Style;
using Android.Views;
using Android.Widget;
using Notes.Interface;
using Notes.Interface.DTO;
using System;
using System.Collections.Generic;

namespace NotesAvalonia.Android
{
    /// <summary>
    /// Backs the widget's ListView: bound by the launcher with BIND_REMOTEVIEWS, runs in this app's
    /// process and serves one RemoteViews per visible note row. Rows are read from the widget's
    /// cached note tree (WidgetDataRepository.GetRows) each time the launcher asks for data.
    /// </summary>
    [Service(Permission = "android.permission.BIND_REMOTEVIEWS", Exported = false)]
    public class WidgetListService : RemoteViewsService
    {
        public override IRemoteViewsFactory OnGetViewFactory(Intent? intent)
            => new WidgetListFactory(ApplicationContext!, intent);
    }

    /// <summary>
    /// Row factory of the widget list. Each row shows: the expand/collapse toggle, the done toggle
    /// (open/done/canceled icons), and the note text (struck through while done/canceled, a black bar
    /// while hidden). Every clickable part sets a fill-in intent (action + note id) that the
    /// collection's PendingIntent template (see WidgetDataRepository.BuildWidgetViews) combines with;
    /// the template's receiver is <see cref="WidgetActionReceiver"/>. Tapping the text (hidden notes
    /// included - tapping the black bar is how a spoiler is revealed and edited, like the app's
    /// reveal) opens the text editor overlay.
    /// </summary>
    public class WidgetListFactory : Java.Lang.Object, RemoteViewsService.IRemoteViewsFactory
    {
        readonly Context context;
        readonly int widgetId;
        List<NoteRow> rows = [];
        int rowHeightPx;

        public WidgetListFactory(Context context, Intent? intent)
        {
            this.context = context;
            widgetId = intent?.GetIntExtra(AppWidgetManager.ExtraAppwidgetId, AppWidgetManager.InvalidAppwidgetId)
                ?? AppWidgetManager.InvalidAppwidgetId;
        }

        public int Count => rows.Count;
        public bool HasStableIds => false;
        public int ViewTypeCount => 1;
        public RemoteViews? LoadingView => null;
        public long GetItemId(int position) => position;

        public void OnCreate() => Reload();
        public void OnDataSetChanged() => Reload();
        public void OnDestroy() => rows.Clear();

        void Reload()
        {
            try
            {
                rows = WidgetDataRepository.GetRows(context);
                // Same numbers BuildWidgetViews used for the list's height: the viewport is a whole
                // number of rows, so a row is never cut in half at the bottom.
                rowHeightPx = WidgetDataRepository.ComputeRowMetrics(context, widgetId).RowHeightPx;
            }
            catch (Exception ex)
            {
                rows = [];
                WidgetDataRepository.Log($"could not load widget rows: {ex}");
            }
        }

        public RemoteViews? GetViewAt(int position)
        {
            if (position < 0 || position >= rows.Count)
                return null;

            var row = rows[position];
            var views = new RemoteViews(context.PackageName, Resource.Layout.widget_item);
            float density = context.Resources?.DisplayMetrics?.Density ?? 1f;

            // Exact row height (see WidgetDataRepository.ComputeRowMetrics): the list's viewport is a
            // whole number of these, so the bottom row is never cut in half. Indentation matching the
            // app's proportions; no vertical padding - the row height is the whole row.
            if (rowHeightPx > 0 && OperatingSystem.IsAndroidVersionAtLeast(31))
                views.SetViewLayoutHeight(Resource.Id.widgetItem, rowHeightPx, (int)global::Android.Util.ComplexUnitType.Px);
            int side = (int)(4 * density);
            int left = side + (int)(row.Depth * 18 * density);
            // Right padding stays even though the list itself now reaches the widget's right edge: it
            // is the column of the floating notes icon, so a long row's text wraps before it instead
            // of running underneath it (the scrollbar is outside, at the list's right edge).
            int right = (int)(26 * density);
            views.SetViewPadding(Resource.Id.widgetItem, left, 0, right, 0);

            // Expand/collapse triangle: always shown like the app's row triangle (the note's
            // expansion state). Only a note with children can be toggled.
            views.SetImageViewResource(Resource.Id.widgetExpand,
                row.Expanded ? Resource.Drawable.widget_expand_open : Resource.Drawable.widget_expand_closed);
            if (row.HasChildren)
                views.SetOnClickFillInIntent(Resource.Id.widgetExpand, ActionIntent(WidgetDataRepository.ActionToggleExpand, row.NoteId));

            // Done toggle: the app's three checkbox states (open box, blue check, gray dash).
            views.SetImageViewResource(Resource.Id.widgetDone,
                row.Done ? Resource.Drawable.widget_check_done
                : row.Canceled ? Resource.Drawable.widget_check_canceled
                : Resource.Drawable.widget_check_open);
            views.SetOnClickFillInIntent(Resource.Id.widgetDone, ActionIntent(WidgetDataRepository.ActionToggleDone, row.ContentNoteId));

            // Note text: strikethrough while done/canceled, a solid #242424 bar while hidden (the same
            // colour the app's spoiler rectangle has). A tap opens the text editor overlay; for a
            // hidden note that reveals it in the editor, the widget equivalent of tapping the app's
            // spoiler rectangle.
            views.SetCharSequence(Resource.Id.widgetText, "setText", BuildStyledText(row));
            views.SetOnClickFillInIntent(Resource.Id.widgetText, ActionIntent(WidgetDataRepository.ActionEditText, row.ContentNoteId));

            return views;
        }

        static Intent ActionIntent(string action, Guid noteId)
        {
            var intent = new Intent();
            intent.PutExtra(WidgetDataRepository.ExtraAction, action);
            intent.PutExtra(WidgetDataRepository.ExtraNoteId, noteId.ToString());
            return intent;
        }

        static Java.Lang.ICharSequence BuildStyledText(NoteRow row)
        {
            var text = row.Text ?? "";
            if (!row.Hidden && !row.Done && !row.Canceled)
                return new Java.Lang.String(text);

            var spannable = new SpannableString(text);
            if (row.Done || row.Canceled)
                spannable.SetSpan(new StrikethroughSpan(), 0, spannable.Length(), SpanTypes.ExclusiveExclusive);
            if (row.Hidden)
            {
                // Solid bar over the mask text: foreground and background in the app's spoiler colour
                // so the block glyphs and the gaps between them read as one black rectangle.
                var bar = new Color(0x24, 0x24, 0x24);
                spannable.SetSpan(new ForegroundColorSpan(bar), 0, spannable.Length(), SpanTypes.ExclusiveExclusive);
                spannable.SetSpan(new BackgroundColorSpan(bar), 0, spannable.Length(), SpanTypes.ExclusiveExclusive);
            }
            return spannable;
        }
    }
}
