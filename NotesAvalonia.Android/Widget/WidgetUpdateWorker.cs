using System;
using Android.Content;
using AndroidX.Work;
using Notes.Interface;
using Notes.Interface.DTO;
using NotesAvalonia.Configuration;

namespace NotesAvalonia.Android
{
    /// <summary>
    /// Keeps the widget's note list current with the server and flushes changes the widget itself
    /// queued. Runs as the periodic work ("WidgetUpdateWork", every 30 minutes) and as a one-shot
    /// sync (see <see cref="SyncNow"/>) right after a widget action - expand/collapse, done or a text
    /// edit. The work uses the separate widget login session (AuthBackendRefreshTokenForAndroidWidget):
    /// the app's own session token is deliberately never touched from here, because two holders of
    /// one refresh token would rotate it against each other.
    /// </summary>
    public class WidgetUpdateWorker : Worker
    {
        public WidgetUpdateWorker(Context context, WorkerParameters workerParams)
            : base(context, workerParams) { }

        // The periodic run and a one-shot sync can overlap in the process and both redeem the same
        // widget refresh token (Keycloak rotates it, and a second redemption detaches the session).
        // One lock serializes all widget-session use inside the process.
        static readonly object WorkLock = new();

        public static void Init(Context context)
        {
            var workRequest = PeriodicWorkRequest.Builder.From<WidgetUpdateWorker>(TimeSpan.FromMinutes(30)).Build();
            WorkManager.GetInstance(context).EnqueueUniquePeriodicWork(
                "WidgetUpdateWork",
                ExistingPeriodicWorkPolicy.Keep!,
                workRequest);
        }

        /// <summary>
        /// Schedules a one-shot run of this worker after a widget action: sends the queued changes to
        /// the server and refreshes the widget list. Appended to its own unique chain so consecutive
        /// actions do not run two syncs at once (and the static lock covers a run overlapping the
        /// periodic work).
        /// </summary>
        public static void SyncNow(Context context)
        {
            try
            {
                var request = OneTimeWorkRequest.Builder.From<WidgetUpdateWorker>().Build();
                WorkManager.GetInstance(context).EnqueueUniqueWork("WidgetSyncWork", ExistingWorkPolicy.Append!, request);
            }
            catch (Exception ex)
            {
                Log($"could not schedule a widget sync: {ex}");
            }
        }

        /// <summary>
        /// Writes one line to the app's log file (the "Show Logs" popup in the app reads the same
        /// file) and to logcat, so everything this worker decides can be seen either way:
        /// `adb logcat -s NotesWidget` on the phone, or the log file when the app is not running.
        /// </summary>
        static void Log(string message) => WidgetDataRepository.Log(message);

        /// <summary>
        /// Whether a failure message says the widget's own login session is gone for good.
        ///
        /// Keycloak answers a refresh with `invalid_grant` (e.g. "Session doesn't have required
        /// client") once the session behind the stored refresh token is gone - idle/max lifetime
        /// reached, client changed, session revoked. No amount of retrying brings it back (the
        /// password is deliberately not stored), so this has to be told apart from a normal
        /// network/HTTP failure.
        /// </summary>
        static bool IsDeadSession(string? message) =>
            message != null &&
            (message.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("required client", StringComparison.OrdinalIgnoreCase));

        public override Result DoWork()
        {
            lock (WorkLock)
            {
                return DoWorkCore();
            }
        }

        Result DoWorkCore()
        {
            try
            {
                // Never logged in / no separate widget session configured: there is nothing to
                // fetch or display. Report success so the periodic worker does not churn on a
                // guaranteed failure; the widget only becomes meaningful after the user logs in
                // inside the app (which provisions AuthBackendRefreshTokenForAndroidWidget).
                if (string.IsNullOrWhiteSpace(Config.Data.ServerUri) ||
                    string.IsNullOrWhiteSpace(Config.Data.AuthBackendRefreshTokenForAndroidWidget))
                {
                    Log("no server/widget session configured yet - skipping until the app logs in");
                    return Result.InvokeSuccess();
                }

                // ReqPayload() does not throw on a failed request: it reports the error through this
                // callback and answers null. Without collecting it here the worker could not tell a
                // dead session from a plain network failure (which is exactly why the
                // invalid_grant handling below used to be unreachable dead code).
                Exception? fetchError = null;
                var communicator = new Communicator(
                    Config.Data.ServerUri!,
                    Config.Data.AuthBackendRefreshTokenForAndroidWidget, newAuthBackendRefreshToken =>
                    {
                        Config.Data.AuthBackendRefreshTokenForAndroidWidget = newAuthBackendRefreshToken;
                        try { Config.Save(); }
                        catch (Exception ex) { Log($"could not persist the refreshed widget session token: {ex.Message}"); }
                    },
                    stateChanged: (CommsState state) => { },
                    onPayloadRequestError: e => fetchError = e
                );

                try
                {
                    var payload = communicator.ReqPayload(out string receivedText);
                    if (payload == null)
                        return HandleFetchFailure(fetchError, receivedText);

                    // Flush the changes the widget's own actions queued (expand/collapse, done, text):
                    // the app's autosave loop only runs while the app is open. This is the app's own
                    // SendChanges - settled changes leave the queue, the rest stay for a retry.
                    bool sentQueuedChanges = false;
                    if (Config.Data.CurrentUsersUnsyncedChanges is { Count: > 0 } pending)
                    {
                        communicator.SendChanges(pending);
                        if (Config.Data.CurrentUsersUnsyncedChanges is { Count: > 0 } stillQueued)
                        {
                            // Not settled (server error/timeout while sending): the widget's own
                            // tree keeps the changes and the payload fetched above predates them,
                            // so the widget is left as it is (its cached tree) and the next run
                            // retries. Persist the queue as it is now: whatever did reach the server
                            // has left it and must not be sent a second time.
                            try { lock (Config.Data) Config.Save(); } catch { }
                            WidgetDataRepository.UpdateWidget(ApplicationContext);
                            Log($"widget keeps its current tree; {stillQueued.Count} queued change(s) not sent yet, retrying later");
                            return Result.InvokeFailure();
                        }

                        sentQueuedChanges = true;

                        // Everything is on the server now. Fetch the post-change tree so what gets
                        // stored below is the server's result - storing the pre-change payload would
                        // undo the just-sent change in the widget's tree.
                        var after = communicator.ReqPayload(out receivedText);
                        if (after == null)
                        {
                            WidgetDataRepository.UpdateWidget(ApplicationContext);
                            Log($"queued changes were sent, but the follow-up fetch failed ({fetchError?.Message ?? $"{receivedText.Length} chars received, no payload"}) - the widget keeps its current tree until the next run");
                            return Result.InvokeSuccess();
                        }
                        payload = after;
                    }

                    // The server's tree becomes the widget's data (its cached tree is what the rows
                    // render and what the widget's own actions edit).
                    WidgetDataRepository.SaveTree(ApplicationContext, payload.Notes);
                    WidgetDataRepository.UpdateWidget(ApplicationContext);
                    Log($"updated widget from {payload.Notes?.Count ?? 0} top level note(s){(sentQueuedChanges ? " after sending queued changes" : "")}");

                    return Result.InvokeSuccess();
                }
                finally
                {
                    communicator.Dispose();
                }
            }
            catch (Exception ex)
            {
                // Transient failure (network, auth/session expired, server error): log it and let
                // WorkManager retry on the next period.
                Log($"failed to update widget: {ex}");

                // A dead/expired widget session can never recover on its own (the password is not
                // stored), so drop the stale token: later runs will short-circuit instead of
                // failing against the auth server on every period until the user logs in again.
                if (IsDeadSession(ex.Message))
                {
                    Log("widget session is dead (invalid_grant) - log in again in the app to provision a new one");
                    try
                    {
                        Config.Data.AuthBackendRefreshTokenForAndroidWidget = "";
                        Config.Save();
                    }
                    catch { }
                    return Result.InvokeSuccess();
                }

                return Result.InvokeFailure();
            }
        }

        static Result HandleFetchFailure(Exception? fetchError, string receivedText)
        {
            if (IsDeadSession(fetchError?.Message))
            {
                Log($"widget session is dead ({fetchError!.Message}) - log in again in the app to provision a new one");
                try
                {
                    Config.Data.AuthBackendRefreshTokenForAndroidWidget = "";
                    Config.Save();
                }
                catch { }
                return Result.InvokeSuccess();
            }

            string reason = fetchError?.Message ?? $"{receivedText.Length} chars received, no payload";
            Log($"could not fetch a payload ({reason}) - keeping the displayed notes, retrying later");
            return Result.InvokeFailure();
        }

    }
}
