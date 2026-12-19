using EzAuth.Interfaces;
using EzAuth.Keycloak;
using Notes.Interface.DTO;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Notes.Interface;

public enum CommsState
{
    Disconnected,
    Connected,
    Working
}
public class Communicator : IDisposable
{
    const string ROUTE_VERSION_PREFIX = "/v1";

    readonly object lockject = new object();
    readonly Action<CommsState>? stateChanged;
    readonly Action<Exception>? onPayloadRequestError;
    public int RequestLoopInterval { get; set; } = 1000;

    readonly CancellationTokenSource serverToken = new();
    public Task? ServerTask { get => serverTask; private set { } }
    Task? serverTask;

    readonly string serverUri;
    readonly string? initialAuthBackendRefreshToken;
    readonly Action<string> authBackendRefreshTokenChanged;
    readonly IEzAuth auth;
    readonly HttpClient httpClient;
    /// <summary>Dedicated client for token-endpoint calls (refresh) with a longer timeout, created
    /// only when we created <see cref="httpClient"/> ourselves; a caller-supplied client is used for
    /// both. Null when the caller injected the client.</summary>
    readonly HttpClient? refreshHttpClient;
    readonly bool ownsHttpClient;

    readonly object initLock = new();
    EzAuthAddress? authBackendAddress;
    IEzAuthHttpClient? client;
    string? lastReportedError = null;

    /// <summary>Last state reported to the UI; used to avoid hammering a dead server.</summary>
    public CommsState State { get; private set; } = CommsState.Disconnected;
    string? lastReportedSendError = null;
    DateTime lastSendFailureAt = DateTime.MinValue;

    void ReportState(CommsState newState)
    {
        State = newState;
        try { stateChanged?.Invoke(newState); }
        catch (Exception ex) { Logger.WriteLine($"Error on stateChanged: {ex}"); }
    }

    public Communicator(string serverUri, string? initialAuthBackendRefreshToken, Action<string> authBackendRefreshTokenChanged, Action<CommsState>? stateChanged = null, HttpClient? httpClient = null, Action<Exception>? onPayloadRequestError = null)
    {
        this.serverUri = serverUri;
        this.stateChanged = stateChanged;
        this.onPayloadRequestError = onPayloadRequestError;
        this.initialAuthBackendRefreshToken = initialAuthBackendRefreshToken;
        this.authBackendRefreshTokenChanged = authBackendRefreshTokenChanged;
        ownsHttpClient = httpClient is null;
        this.httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // The refresh POST gets a longer timeout than the data requests: if it is aborted while
        // Keycloak is answering, the server has rotated the refresh token but the client never stored
        // the new one, and the next attempt with the old one looks like token reuse (which detaches
        // the session). Only created when we own the main client; a caller-injected client is used
        // for token calls too.
        refreshHttpClient = ownsHttpClient ? new HttpClient { Timeout = TimeSpan.FromSeconds(30) } : null;

        auth = new EzKeycloak();
    }

    public static EzAuthAddress GetAuthBackendAddress(string serverUri, HttpClient httpClient)
    {
        HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, $"{serverUri}{ROUTE_VERSION_PREFIX}/authBackend");
        request.Headers.Add("accept", "*/*");
        HttpResponseMessage response = httpClient.SendAsync(request).Result;
        response.EnsureSuccessStatusCode();
        string responseBody = response.Content.ReadAsStringAsync().Result;
        EzAuthAddress? authBackendAddress = JsonSerializer.Deserialize<EzAuthAddress>(responseBody, NoteJson.Default);
        return authBackendAddress!;
    }

    void EnsureInitialized()
    {
        if (client != null)
            return;
        lock (initLock)
        {
            if (client != null)
                return;
            authBackendAddress = GetAuthBackendAddress(serverUri, httpClient);
            client = new KeyCloakHttpClient(authBackendAddress, authBackendRefreshTokenChanged, initialAuthBackendRefreshToken, httpClient,
                log: message =>
                {
                    // Routine token refreshes are Debug (they happen every few minutes); only failures
                    // are kept at a level that reaches the Release log.
                    var level = message.Contains("failed", StringComparison.OrdinalIgnoreCase) ? LogLevel.Error
                        : message.Contains("incomplete", StringComparison.OrdinalIgnoreCase) ? LogLevel.Warn
                        : LogLevel.Debug;
                    Logger.WriteLine($"[Auth] {message}", level);
                },
                refreshClient: refreshHttpClient);
        }
    }

    public string GetSeparateSessionRefreshToken(string username, string password)
    {
        EnsureInitialized();
        var res = auth.Login(httpClient, authBackendAddress!.RealmUrl!, authBackendAddress!.Client!, username, password);
        return res!.RefreshToken!;
    }

    public void DoNewLogIn(string username, string password)
    {
        EnsureInitialized();
        client!.Login(username, password);
    }

    public void StartRequestLoop(Action<string, Payload?> receivedEvent)
    {
        serverTask = Task.Run(() =>
        {
            Thread.CurrentThread.Name = "Server Thread";

            string last = "";

            while (true)
            {
                if (serverToken.IsCancellationRequested)
                    break;

                try
                {
                    try
                    {
                        var receivedPayload = ReqPayload(out string receivedText);

                        if (receivedText == last)
                        {
                            Task.Delay(RequestLoopInterval).Wait();
                            continue;
                        }

                        Logger.WriteLine($"Received payload from {serverUri}", LogLevel.Debug);

                        receivedEvent(receivedText, receivedPayload);

                        last = receivedText;
                        Task.Delay(RequestLoopInterval).Wait();
                    }
                    catch (OperationCanceledException) { break; }
                }
                catch (Exception e)
                {
                    Debug.WriteLine(e.ToString());
                    Task.Delay(RequestLoopInterval).Wait();
                }
            }
            serverToken.Dispose();
        }, serverToken.Token);
    }

    /// <summary>
    /// Sends a batch of note changes to the server. Only changes the server has
    /// definitively processed are removed in place from <paramref name="noteChanges"/>:
    /// changes that were applied (per-change HTTP 2xx) and changes rejected as
    /// conflicts that can never succeed by re-sending them (per-change HTTP 4xx,
    /// e.g. a note id that already exists on the server, a missing parent note or an
    /// out of bounds insertion index). Changes that could not be delivered (offline,
    /// timeouts, server errors, auth failures) are left in the list so the caller can
    /// retry them later — once the connection is back they are rolled out to the server
    /// on the next call.
    /// </summary>
    /// <param name="noteChanges">List of note changes to send. Settled elements are removed in place; the rest stay queued for a retry.</param>
    public void SendChanges(List<NoteChange> noteChanges)
    {
        if (noteChanges == null || noteChanges.Count == 0)
            return;

        // While we believe the server is unreachable, wait for the request loop to
        // confirm the connection is back instead of hammering the network on every
        // autosave tick.
        if (State == CommsState.Disconnected)
            return;

        // Back off after a failed batch: don't re-attempt faster than one
        // request-loop interval, otherwise a sick server would be hammered at the
        // autosave loop's cadence.
        if (lastSendFailureAt != DateTime.MinValue && DateTime.Now - lastSendFailureAt < TimeSpan.FromMilliseconds(RequestLoopInterval))
            return;

        Logger.WriteLine($"Sending change...", LogLevel.Debug);

        // Work on a snapshot so UI changes made while the request runs are neither
        // sent by this call nor removed by it afterwards.
        List<NoteChange> toSend;
        try { toSend = new List<NoteChange>(noteChanges); }
        catch (Exception e) { Logger.WriteLine($"Could not snapshot unsynced changes: {e}", LogLevel.Error); return; }

        try
        {
            EnsureInitialized();
            var s = JsonSerializer.Serialize(toSend, NoteJson.Default);

            ReportState(CommsState.Working);
            var httpContent = new StringContent(s, Encoding.UTF8, "application/json");
            using var response = client!.PostAsync($"{serverUri}{ROUTE_VERSION_PREFIX}/notes/batch", httpContent).Result;
            ReportState(response.StatusCode != HttpStatusCode.GatewayTimeout ? CommsState.Connected : CommsState.Disconnected);

            Logger.WriteLine(response.StatusCode, LogLevel.Debug);
            string content = response.Content.ReadAsStringAsync().Result;

            // The server answers with one HttpResult per sent change:
            //   2xx -> the change was applied (or was already a no-op on the server),
            //   4xx -> the change is a conflict and will never succeed by re-sending,
            // so neither must be sent again. 5xx/unknown -> keep it queued for retry.
            // The server emits a verdict for every change of a batch (and no per-change
            // 5xx today), so a settled prefix/pattern can be removed without breaking
            // the insertion-index bookkeeping of the changes that stay queued.
            int[]? perChangeStatuses = TryParseBatchStatuses(content, toSend.Count);
            if (perChangeStatuses == null)
            {
                // A bare 400 means the server rejected the request itself and never looked at the
                // individual changes - the same request can never succeed, so keeping it queued would
                // retry it forever. The changes are dropped (loudly, this is not a silent loss):
                // 401/403 are deliberately not treated this way, they start working again after a
                // login, and 5xx/timeouts/408/429 are retried as before.
                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    Logger.WriteLine($"Server rejected the whole batch ({response.StatusCode}) without a per-change result; dropping {toSend.Count} change(s) that can never be applied: {content}");
                    foreach (var change in toSend)
                    {
                        Logger.WriteLine($"  dropped {change.Type} of note {change.NoteId} (parent {change.ParentId}, index {change.ChildInsertionIndex})");
                        try { noteChanges.Remove(change); }
                        catch (Exception e) { Logger.WriteLine($"Could not remove unprocessable change from queue: {e}", LogLevel.Error); }
                    }

                    lastSendFailureAt = DateTime.MinValue; // nothing left to retry
                    string rejectText = $"{response.StatusCode}: {content}";
                    if (rejectText != lastReportedSendError)
                    {
                        lastReportedSendError = rejectText;
                        try { onPayloadRequestError?.Invoke(new Exception(rejectText)); }
                        catch (Exception e) { Logger.WriteLine($"Error on onPayloadRequestError: {e}"); }
                    }
                    return;
                }

                // No usable per-change results (timeout, server error, auth failure,
                // non-JSON body...): keep the whole batch queued for a later retry.
                lastSendFailureAt = DateTime.Now;
                string errorText = $"{response.StatusCode}: {content}";
                if (!response.IsSuccessStatusCode && errorText != lastReportedSendError)
                {
                    lastReportedSendError = errorText;
                    try { onPayloadRequestError?.Invoke(new Exception(errorText)); }
                    catch (Exception e) { Logger.WriteLine($"Error on onPayloadRequestError: {e}"); }
                }
                Logger.WriteLine($"Batch not confirmed; keeping all {toSend.Count} change(s) queued for retry ({response.StatusCode})", LogLevel.Debug);
                return;
            }

            lastReportedSendError = null;          // report the next distinct error again
            int removed = 0;
            for (int i = 0; i < toSend.Count; i++)
            {
                int status = perChangeStatuses[i];
                if (status >= 200 && status < 500)
                {
                    try { noteChanges.Remove(toSend[i]); }
                    catch (Exception e) { Logger.WriteLine($"Could not remove handled change from queue: {e}", LogLevel.Error); }
                    removed++;
                    if (status >= 400)
                        Logger.WriteLine($"Change {i} ({toSend[i].Type} of note {toSend[i].NoteId}) rejected by server (HTTP {status}); dropped from queue so it is not re-sent as a conflict");
                }
                else
                {
                    Logger.WriteLine($"Change {i} ({toSend[i].Type} of note {toSend[i].NoteId}) has unknown status {status}; keeping it queued for retry");
                }
            }
            if (removed < toSend.Count)
                lastSendFailureAt = DateTime.Now; // something stayed queued; back off before retrying it
            else
                lastSendFailureAt = DateTime.MinValue; // the whole batch was settled; connection is usable
            Logger.WriteLine($"SendChanges: {removed}/{toSend.Count} settled and removed from queue, {noteChanges.Count} still queued", LogLevel.Debug);
        }
        catch (Exception e)
        {
            // Network failure / timeout / offline: keep everything queued so it can be
            // rolled out once the connection is back.
            Logger.WriteLine(e, LogLevel.Error);
            lastSendFailureAt = DateTime.Now;
            ReportState(CommsState.Disconnected);
        }
    }

    /// <summary>
    /// Parses the per-change HTTP status codes from a /notes/batch response body
    /// (a NotesBatchPostResult JSON: {"results":[{"statusCode":200,"content":null},...]}).
    /// Returns null when the body does not contain one result per sent change.
    /// </summary>
    static int[]? TryParseBatchStatuses(string content, int expectedCount)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.TryGetProperty("results", out var array) && !root.TryGetProperty("Results", out array))
                return null;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != expectedCount)
                return null;

            int[] statuses = new int[expectedCount];
            int i = 0;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    return null;
                if (!item.TryGetProperty("statusCode", out var statusToken) && !item.TryGetProperty("StatusCode", out statusToken))
                    return null;
                if (!statusToken.TryGetInt32(out int status))
                    return null;
                statuses[i++] = status;
            }
            return statuses;
        }
        catch (Exception e)
        {
            Logger.WriteLine($"Could not parse batch response: {e}", LogLevel.Error);
            return null;
        }
    }
    public Payload? ReqPayload() => ReqPayload(out string _);
    public Payload? ReqPayload(out string receivedText)
    {
        try
        {
            EnsureInitialized();
            ReportState(CommsState.Working);
            receivedText = client!.GetStringAsync($"{serverUri}{ROUTE_VERSION_PREFIX}/notes").Result;

            StringBuilder sb = new StringBuilder(receivedText);
            sb.Replace("\\\n", "");
            sb.Replace("\\n", "");
            sb.Replace("\\\"", "\"");
            sb.Replace("\\\"", "\"");
            sb.Replace("\r", "");
            sb.Replace("\n", "");
            //sb.Replace("\\", "");
            receivedText = sb.ToString();
            receivedText = receivedText.Trim('"');

            //logger.WriteLine($"Recived {receivedText} from {serverUri}");

            if (!string.IsNullOrWhiteSpace(receivedText))
            {
                lock (lockject)
                {
                    lastReportedError = null; // connection recovered; report the next distinct error again
                    Payload? receivedPayload = null;
                    try { receivedPayload = Payload.Parse(receivedText); }
                    catch (Exception e) { Logger.WriteLine($"Error parsing payload: {e}"); }
                    ReportState(CommsState.Connected);
                    return receivedPayload;
                }
            }
        }
        catch (Exception e)
        {
            receivedText = "";

            // Only report a given error once (the request loop retries every few seconds,
            // so without this the "Error Connecting to Server!" popup would spam the UI).
            if (e.ToString() != lastReportedError)
            {
                lastReportedError = e.ToString();
                // Always keep the error in the log file as well: it is what is left to diagnose a
                // failure later, and it is shown in the app's "Show Logs" view.
                Logger.WriteLine($"[Connection] Request failed: {e}", LogLevel.Error);
                if (onPayloadRequestError != null)
                    onPayloadRequestError(e);
            }
            ReportState(CommsState.Disconnected);
        }

        return null;
    }

    /// <summary>
    /// Fetches the user's trash: one entry per deleted note, newest first, with a preview of its data
    /// and the number of notes the deletion removed. Returns null when the list could not be loaded
    /// (offline, not logged in, server error); an empty list means nothing is in the trash.
    /// </summary>
    public List<DeletedNoteInfo>? GetTrash()
    {
        try
        {
            EnsureInitialized();
            ReportState(CommsState.Working);
            string text = client!.GetStringAsync($"{serverUri}{ROUTE_VERSION_PREFIX}/trash").Result;
            ReportState(CommsState.Connected);

            List<DeletedNoteInfo>? trash = JsonSerializer.Deserialize<List<DeletedNoteInfo>>(text, NoteJson.Default);
            return trash ?? new List<DeletedNoteInfo>();
        }
        catch (Exception e)
        {
            Logger.WriteLine($"[Trash] Could not load deleted notes: {e}", LogLevel.Error);
            ReportState(CommsState.Disconnected);
            return null;
        }
    }

    /// <summary>
    /// Restores the notes of one deletion (identified by its trash entry id) into the live notes and
    /// removes them from the trash. The caller still has to fetch the updated payload to see them.
    /// Returns false when the server refused or the request failed.
    /// </summary>
    public bool RestoreDeletedNote(Guid trashRootId)
    {
        try
        {
            EnsureInitialized();
            ReportState(CommsState.Working);
            using var content = new StringContent("", Encoding.UTF8, "application/json");
            using var response = client!.PostAsync($"{serverUri}{ROUTE_VERSION_PREFIX}/trash/{trashRootId}/restore", content).Result;
            ReportState(response.StatusCode != HttpStatusCode.GatewayTimeout ? CommsState.Connected : CommsState.Disconnected);

            if (!response.IsSuccessStatusCode)
            {
                Logger.WriteLine($"[Trash] Restore of {trashRootId} failed: {response.StatusCode} {response.Content.ReadAsStringAsync().Result}");
                return false;
            }

            Logger.WriteLine($"[Trash] Restored deleted notes {trashRootId}");
            return true;
        }
        catch (Exception e)
        {
            Logger.WriteLine($"[Trash] Restore of {trashRootId} failed: {e}", LogLevel.Error);
            ReportState(CommsState.Disconnected);
            return false;
        }
    }
    public void Dispose()
    {
        ReportState(CommsState.Disconnected);
        try { serverToken.Cancel(); } catch { }
        if (serverTask?.Status != TaskStatus.WaitingForActivation)
            serverTask?.Wait();
        (client as IDisposable)?.Dispose();
        if (ownsHttpClient)
        {
            httpClient.Dispose();
            refreshHttpClient?.Dispose();
        }
        //GC.SuppressFinalize(this);
    }
}
