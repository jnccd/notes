using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.OS;

namespace NotesAvalonia.Android
{
    /// <summary>
    /// The widget provider. All display work is in <see cref="WidgetDataRepository.UpdateWidget"/>
    /// (the list itself comes from <see cref="WidgetListService"/>; row interactions go to
    /// <see cref="WidgetActionReceiver"/>).
    /// </summary>
    [BroadcastReceiver(Label = "Notes", Exported = true)]
    [IntentFilter(new string[] { "android.appwidget.action.APPWIDGET_UPDATE" })]
    [MetaData("android.appwidget.provider", Resource = "@xml/widget_info")]
    public class MyAppWidgetProvider : AppWidgetProvider
    {
        public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
        {
            if (context == null)
                return;
            WidgetDataRepository.UpdateWidget(context);
        }

        /// <summary>
        /// The launcher reports the widget's current size here (and on every resize). The list height
        /// and row height are derived from that size (WidgetDataRepository.ComputeRowMetrics), so the
        /// widget has to be re-rendered when it changes - a new size means a new exact number of
        /// whole rows.
        /// </summary>
        public override void OnAppWidgetOptionsChanged(Context? context, AppWidgetManager? appWidgetManager, int appWidgetId, Bundle? newOptions)
        {
            if (context == null)
                return;
            WidgetDataRepository.UpdateWidget(context);
        }
    }
}
