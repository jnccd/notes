using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using EzAuth;
using Notes.Interface;
using Notes.Interface.DTO;
using NotesAvalonia.Configuration;
using NotesAvalonia.ViewModels;

namespace NotesAvalonia.Views;

public record OpenUrlActionOnSystem(bool IsCurrentOperatingSystem, Action<string> OpenUrl);

public partial class MainView : UserControl
{
    public Communicator? communicator { get; private set; } = null;
    DateTime lastSaveTime = DateTime.MinValue;

    // Incoming payloads are applied without tearing down an active edit (see
    // ApplyReceivedPayloadSmart): data-only changes merge into the live tree in place, structural
    // changes reload but preserve the note being edited.
    //
    // The note that was last being edited (or is being edited during a structural reload), with the
    // exact content/revision at that moment. A payload can lag the last keystrokes (server fetches
    // lag the ~500ms autosave cadence), so applying it must not regress this note.
    Guid? lastEditedNoteId;
    NoteData? lastEditedNoteData;

    // Every field of NoteData has to be listed here: data-only merges replace a local note's Data with
    // this copy, so a field missing from the list is silently lost whenever the server sends newer
    // data for that note (that is how DueFrom/DueTo used to disappear). The Done/Canceled flags must
    // stay copies - the same state must never look like a state change.
    static NoteData CloneNoteData(NoteData data) => new()
    {
        Done = data.Done,
        Canceled = data.Canceled,
        StateLastChanged = data.StateLastChanged,
        Text = data.Text,
        Expanded = data.Expanded,
        Hidden = data.Hidden,
        Prio = data.Prio,
        Created = data.Created,
        LinkTargetId = data.LinkTargetId,
        DueFrom = data.DueFrom,
        DueTo = data.DueTo,
        Rev = data.Rev
    };

    static Note? FindNoteInTree(List<Note> notes, Guid id)
    {
        foreach (var note in notes)
        {
            if (note.Id == id)
                return note;
            var found = FindNoteInTree(note.SubNotes, id);
            if (found != null)
                return found;
        }
        return null;
    }

    void OnPayloadReceived(string receivedText, Payload? payload)
    {
        // Accept every server payload. Staleness/regression protection no longer relies on the
        // SaveTime gate (typing bumps the local SaveTime, which made remote changes - including
        // deletes - only apply seconds after you stopped typing): revision-aware merging in
        // ApplyReceivedPayloadSmart decides what actually wins.
        if (payload == null)
            return;

        var notes = payload.Notes;
        Dispatcher.UIThread.Post(() => ApplyReceivedPayloadSmart(notes));
    }

    void ApplyReceivedPayload(List<Note> notes)
    {
        lock (Config.Data)
        {
            var currentPayload = Config.Data.CurrentUsersNotePayload();
            if (currentPayload == null)
                return;

            currentPayload.Notes = notes;

            // Keep the exact content of the note the user just finished editing: the payload can
            // lag the last keystrokes (fetch cadence vs ~500ms autosave), so only a strictly newer
            // revision is allowed to replace it.
            if (lastEditedNoteId is Guid editedId && lastEditedNoteData is { } editedData)
            {
                var editedNode = FindNoteInTree(currentPayload.Notes, editedId);
                if (editedNode != null && editedNode.Data.Rev <= editedData.Rev)
                    editedNode.Data = CloneNoteData(editedData);
                lastEditedNoteId = null;
                lastEditedNoteData = null;
            }
        }
        LoadConfig();
        SaveConfig(false);
    }

    // Notes that exist only locally (never created on the server, e.g. the seeded empty note):
    // their presence must not make every payload look like a structural change (which forced a
    // full reload - losing focus and scroll on desktop). We try to create them server-side once.
    readonly HashSet<Guid> localOnlyAddAttempts = new();

    /// <summary>Queues Adds for a whole tree, parents before their children, so the server can build it.</summary>
    void QueueMigrationAdds(List<Note> notes, Guid? parentId = null)
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var note = notes[i];
            Config.Data.AddNoteChange(new NoteChange
            {
                Type = NoteChangeType.Add,
                NoteId = note.Id,
                Data = note.Data,
                ParentId = parentId,
                ChildInsertionIndex = i,
            });
            QueueMigrationAdds(note.SubNotes, note.Id);
        }
    }

    // Applies an incoming server payload without disturbing an active edit:
    //  - tree structure unchanged -> merge changed note data in place (no row rebuild, focus/IME
    //    and the E3 height freeze stay untouched);
    //  - structure changed (notes added/removed/moved) -> full reload, but the note currently
    //    being edited keeps its content and gets focus (and caret) back afterwards.
    void ApplyReceivedPayloadSmart(List<Note> incomingNotes)
    {
        var focusedTextBox = this.GetLogicalDescendants().OfType<TextBox>()
            .FirstOrDefault(tb => tb.IsFocused && tb.DataContext is FlattenedNoteViewModel);
        var focusedVm = focusedTextBox?.DataContext as FlattenedNoteViewModel;

        List<Note> localNotes;
        lock (Config.Data)
        {
            var currentPayload = Config.Data.CurrentUsersNotePayload();
            if (currentPayload == null)
                return;
            localNotes = currentPayload.Notes;
        }

        var incomingIds = new List<Guid>();
        FlattenNoteIds(incomingNotes, incomingIds);
        var incomingIdSet = incomingIds.ToHashSet();

        // Notes the server does not have are only uploaded while they are still being created, i.e.
        // while an Add for them is queued. Anything else that is missing from the payload was deleted on
        // the server and is dropped locally instead - uploading it would undo that deletion, which is
        // how a deleted note used to come back and need deleting twice. Notes already on the server are
        // never touched.
        var plan = LocalNoteSync.PlanLocalOnlyNotes(localNotes, incomingIdSet, PendingAddIds(), localOnlyAddAttempts);
        foreach (var change in plan.Adds)
            Config.Data.AddNoteChange(change);

        bool droppedDeletedNotes = false;
        lock (Config.Data)
            droppedDeletedNotes = LocalNoteSync.RemoveNotes(localNotes, plan.RemovedOnServer);

        // Local-only notes are ignored by the structure comparison (otherwise they would make every
        // payload look structural).
        var prunedLocalIds = new List<Guid>();
        FlattenNoteIdsSkippingLocalOnly(localNotes, incomingIdSet, prunedLocalIds);

        if (prunedLocalIds.SequenceEqual(incomingIds))
        {
            if (droppedDeletedNotes)
            {
                // Notes vanished from the tree but the payload still matches: refresh the rows and
                // persist the pruned payload (ApplyDataOnlyMerge does not rebuild anything).
                SaveConfig(false);
                viewModel?.ReFlatten();
            }
            ApplyDataOnlyMerge(localNotes, incomingNotes, focusedVm?.EffectiveNote);
            return;
        }

        // Structure changed: full reload. Protect the edited note from regressing and restore both
        // focus/caret and the scroll position afterwards.
        var scrollOffset = this.GetLogicalDescendants().OfType<ScrollViewer>().FirstOrDefault()?.Offset;
        if (focusedVm != null)
        {
            lastEditedNoteId = focusedVm.EffectiveNote.Id;
            lastEditedNoteData = CloneNoteData(focusedVm.EffectiveNote.Data);
        }
        ApplyReceivedPayload(incomingNotes);
        if (focusedVm != null && focusedTextBox != null)
            RestoreFocusedNote(focusedVm.EffectiveNote.Id, focusedTextBox.CaretIndex, scrollOffset);
    }

    static void FlattenNoteIdsSkippingLocalOnly(List<Note> notes, HashSet<Guid> serverIds, List<Guid> ids)
    {
        foreach (var note in notes)
        {
            if (!serverIds.Contains(note.Id))
                continue; // local-only subtree - not part of the server structure
            ids.Add(note.Id);
            FlattenNoteIdsSkippingLocalOnly(note.SubNotes, serverIds, ids);
        }
    }

    // Notes whose creation is still queued: a change of their own is on its way to the server, so they
    // (and anything below them) are not missing because the server removed them.
    HashSet<Guid> PendingAddIds()
    {
        var ids = new HashSet<Guid>();
        lock (Config.Data)
        {
            foreach (var pending in Config.Data.CurrentUsersUnsyncedChanges ?? [])
            {
                if (pending.Type == NoteChangeType.Add)
                    ids.Add(pending.NoteId);
            }
        }
        return ids;
    }

    static void FlattenNoteIds(List<Note> notes, List<Guid> ids)
    {
        foreach (var note in notes)
        {
            ids.Add(note.Id);
            FlattenNoteIds(note.SubNotes, ids);
        }
    }

    // Merges changed note data into the live tree without rebuilding any row. Matched by note id
    // (local-only notes would misalign index pairing). The note currently being edited keeps its
    // local content (a strictly newer revision from elsewhere will win on a later reload).
    static bool MergeDataInPlace(List<Note> incoming, Dictionary<Guid, Note> localById, Note? editingNote,
        HashSet<Note> expandedChanged, ref bool linkTargetsChanged)
    {
        bool changed = false;
        foreach (var incomingNote in incoming)
        {
            if (!localById.TryGetValue(incomingNote.Id, out var localNote))
                continue; // server-side addition: not handled by the data-only merge
            if (!ReferenceEquals(localNote, editingNote) && incomingNote.Data.Rev > localNote.Data.Rev)
            {
                if (localNote.Data.Expanded != incomingNote.Data.Expanded)
                    expandedChanged.Add(localNote);
                if (localNote.Data.LinkTargetId != incomingNote.Data.LinkTargetId)
                    linkTargetsChanged = true;
                localNote.Data = CloneNoteData(incomingNote.Data);
                changed = true;
            }
            changed |= MergeDataInPlace(incomingNote.SubNotes, localById, editingNote, expandedChanged, ref linkTargetsChanged);
        }
        return changed;
    }

    static void IndexNotesById(List<Note> notes, Dictionary<Guid, Note> byId)
    {
        foreach (var note in notes)
        {
            byId[note.Id] = note;
            IndexNotesById(note.SubNotes, byId);
        }
    }

    void ApplyDataOnlyMerge(List<Note> localNotes, List<Note> incomingNotes, Note? editingNote)
    {
        var localById = new Dictionary<Guid, Note>();
        IndexNotesById(localNotes, localById);

        var expandedChanged = new HashSet<Note>();
        bool linkTargetsChanged = false;
        bool changed = MergeDataInPlace(incomingNotes, localById, editingNote, expandedChanged, ref linkTargetsChanged);
        if (!changed)
            return;

        var viewModel = DataContext as MainViewModel;

        // Rows read their note's data directly - refresh all bindings (except the note being
        // edited, whose content we deliberately did not touch).
        foreach (var fnvm in viewModel?.FlattenedNoteVMs ?? [])
        {
            if (editingNote != null && ReferenceEquals(fnvm.EffectiveNote, editingNote))
                continue;
            fnvm.RefreshBindings();
        }

        if (linkTargetsChanged)
        {
            // A link whose target changed resolves differently and may show different children: only a
            // full flatten rebuilds those rows.
            viewModel?.ReFlatten();
        }
        else if (viewModel != null)
        {
            // The Expanded flag arrived from another client (the Android widget, another device): the
            // arrow refreshed above, but the rows of the children have to be added/removed too.
            foreach (var note in expandedChanged)
                viewModel.SyncExpandedRows(note);
        }

        SaveConfig(false);
    }

    // Re-focuses the note's row after a full reload (with a couple of retries, since the row is
    // realized on the next layout pass) and restores the scroll position.
    void RestoreFocusedNote(Guid noteId, int caretIndex, Avalonia.Vector? scrollOffset)
    {
        int attempts = 0;

        void TryRestore()
        {
            var scrollViewer = this.GetLogicalDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var textBox = this.GetLogicalDescendants().OfType<TextBox>()
                .FirstOrDefault(tb => tb.DataContext is FlattenedNoteViewModel fnvm &&
                    (fnvm.EffectiveNote.Id == noteId || fnvm.FlattenedNote.OriginalNote.Id == noteId));

            if (textBox == null && attempts++ < 3)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(TryRestore, Avalonia.Threading.DispatcherPriority.Loaded);
                return;
            }

            if (scrollOffset is { } offset && scrollViewer != null)
                scrollViewer.Offset = offset;

            if (textBox == null)
                return;

            textBox.Focusable = true;
            textBox.Focus();
            if (caretIndex >= 0)
                textBox.CaretIndex = Math.Min(caretIndex, textBox.Text?.Length ?? 0);
            // On mobile the GotFocus handler re-freezes the editing height (E3).
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(TryRestore, Avalonia.Threading.DispatcherPriority.Loaded);
    }    public List<OpenUrlActionOnSystem> OpenUrlActionsOnSystem { get; private set; } = [
        new(OperatingSystem.IsWindows(), (url) =>
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            })),
        new(OperatingSystem.IsLinux(), (url) =>
            Process.Start(new ProcessStartInfo
            {
                FileName = "xdg-open",
                Arguments = url,
                UseShellExecute = true
            }))
    ];

    private void InitCommunicatorBasedOnConfig(string? password = null)
    {
        if (Config.Data.ServerUri != null && Config.Data.Username != null)
        {
            if (communicator != null)
                communicator.Dispose();
            communicator = new Communicator(
                Config.Data.ServerUri,
                Config.Data.AuthBackendRefreshToken, (string authBackendRefreshToken) =>
                {
                    // A save failure must not abort the request that just refreshed its token: the new
                    // token stays in memory and the failure is logged rather than hiding as a
                    // connection error. The next Save() writes it to disk.
                    Config.Data.AuthBackendRefreshToken = authBackendRefreshToken;
                    try
                    {
                        Config.Save();
                    }
                    catch (Exception ex)
                    {
                        Notes.Interface.Logger.WriteLine($"[Auth] Could not persist the refreshed session token: {ex}", Notes.Interface.LogLevel.Error);
                    }
                },
                stateChanged: state =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        var connectionBar = this.GetLogicalDescendants()
                                .OfType<Rectangle>()
                                .FirstOrDefault(x => x.Name == "ConnectionBar");
                        if (connectionBar == null)
                            return;
                        if (state == CommsState.Connected)
                        {
                            connectionBar.Fill = Avalonia.Media.Brushes.Green;
                        }
                        else if (state == CommsState.Disconnected)
                        {
                            connectionBar.Fill = Avalonia.Media.Brushes.Red;
                        }
                        if (viewModel != null)
                            viewModel.ConnectionState = state == CommsState.Disconnected ? "Disconnected" : $"Connected to {Config.Data.Username}@{Config.Data.ServerUri.Split("//").Last()}";
                    });
                },
                onPayloadRequestError: e =>
                {
                    Dispatcher.UIThread.Invoke(() =>
                    {
                        popupManager?.Show("Error Connecting to Server!", e.Message, TakeFocus: false, AlwaysAsFlyout: true);
                    });
                }
            );
            if (password != null)
            {
                communicator.DoNewLogIn(Config.Data.Username, password);
                Config.Data.AuthBackendRefreshTokenForAndroidWidget = communicator.GetSeparateSessionRefreshToken(Config.Data.Username, password);
            }
            communicator.RequestLoopInterval = 5000;
            communicator.StartRequestLoop(OnPayloadReceived);
        }
    }

    private void Handle_Communicator_On_MainView_Loaded(object? sender, RoutedEventArgs e)
    {
        LoadConfig();

        Task.Run(() =>
        {
            Thread.CurrentThread.Name = "Autosave Thread";
            int lastPersistedQueueCount = 0;
            DateTime lastPersistTime = DateTime.Now;
            while (true)
            {
                Task.Delay(500).Wait();
                try
                {
                    var unsyncedChanges = Config.Data.CurrentUsersUnsyncedChanges;
                    if (unsyncedChanges == null || unsyncedChanges.Count == 0)
                    {
                        // Queue drained (e.g. after a successful send): persist the now
                        // empty queue so a restart does not re-send old changes. Don't
                        // bump SaveTime here - the server state is at least as new as
                        // ours after a successful sync, and bumping would make the
                        // request loop reject the server's payload as stale.
                        if (lastPersistedQueueCount != 0)
                        {
                            SaveConfig(false);
                            lastPersistedQueueCount = 0;
                        }
                        continue;
                    }

                    // Persist whenever the queue changed (new offline changes were added,
                    // or the previous send removed delivered ones). While a backlog just
                    // sits there (offline wait), only do a slow safety save instead of
                    // rewriting config.json every 500 ms. SaveTime is only bumped when
                    // the queue grew (fresh local edits); after a send or while idling
                    // the server state is at least as new, so we don't claim otherwise.
                    bool queueGrew = unsyncedChanges.Count > lastPersistedQueueCount;
                    bool queueChanged = unsyncedChanges.Count != lastPersistedQueueCount;
                    bool safetySaveDue = DateTime.Now - lastPersistTime > TimeSpan.FromSeconds(10);
                    if (queueChanged || safetySaveDue)
                    {
                        SaveConfig(queueGrew);
                        lastPersistedQueueCount = unsyncedChanges.Count;
                        lastPersistTime = DateTime.Now;
                    }

                    if (communicator == null)
                    {
                        // Not logged in / not configured yet: there is nothing to send to, but the
                        // changes were already persisted above. This is the normal state for an
                        // anonymous (offline) workspace - not an error, and it would spam popups
                        // every 500ms tick if we surfaced it.
                        continue;
                    }
                    communicator.SendChanges(unsyncedChanges);
                }
                catch (Exception e)
                {
                    // Never let one bad tick kill the autosave/retry loop.
                    Notes.Interface.Logger.WriteLine(e, Notes.Interface.LogLevel.Error);
                }
            }
        });
    }

    private void PasswordTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            LoginButton_Click(sender, e);
        }
    }

    private void LoginButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var server = viewModel?.LoginServerUri;
            var username = viewModel?.LoginServerUsername;
            var password = viewModel?.LoginPassword;
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                popupManager?.Show("Login Error", "Please fill in all fields.");
                return;
            }

            var previousUser = Config.Data.Username;

            Config.Data.ServerUri = server;
            Config.Data.Username = username;

            InitCommunicatorBasedOnConfig(password);

            Config.Save();

            // The view still shows (and edits) the previous user's notes at this point while every
            // change is already queued for the new user: move the UI onto the new user's payload
            // immediately, then apply the server payload once it has been fetched. Without this,
            // edits/deletes were applied to the old notes, queued under the new user, matched
            // nothing on the server, and the notes disappeared on the next start.
            LoadConfig();
            SaveConfig(false);

            if (!string.Equals(previousUser, username, StringComparison.Ordinal))
                SwitchToUser(previousUser, username);
        }
        catch (Exception ex)
        {
            if (viewModel != null)
                viewModel.AddDebugText(ex.ToString());
            popupManager?.Show("Login Error", ex.ToString());
        }
    }

    /// <summary>
    /// Fetches the new user's server payload, then rebuilds the UI from it on the UI thread. When a
    /// brand-new account has no notes on the server yet, the notes from the "no user" workspace are
    /// moved into that account instead of being stranded there.
    /// </summary>
    void SwitchToUser(string? previousUser, string newUser)
    {
        bool wasAnonymous = string.IsNullOrWhiteSpace(previousUser);

        Task.Run(() =>
        {
            Payload? serverPayload = null;
            for (int attempt = 0; attempt < 3 && serverPayload == null && communicator != null; attempt++)
            {
                try
                {
                    serverPayload = communicator.ReqPayload();
                }
                catch (Exception e)
                {
                    Notes.Interface.Logger.WriteLine($"[Login] Could not fetch the notes of {newUser}: {e}", Notes.Interface.LogLevel.Error);
                }

                if (serverPayload == null)
                    Thread.Sleep(500);
            }

            Dispatcher.UIThread.Post(() => ApplyUserSwitch(wasAnonymous, serverPayload));
        });
    }

    void ApplyUserSwitch(bool wasAnonymous, Payload? serverPayload)
    {
        lock (Config.Data)
        {
            var anonymous = Config.Data.NotePayloadOfUser.TryGetValue(ConfigData.AnonymousUserKey, out var entry)
                ? entry
                : null;

            if (wasAnonymous
                && serverPayload != null
                && serverPayload.Notes.Count == 0
                && anonymous != null
                && anonymous.NotePayload.Notes.Count > 0)
            {
                // First login for an account that has no notes on the server yet: the notes typed
                // before logging in become that account's notes. They are queued as Adds (parents
                // before their children) so the request loop uploads the whole tree.
                var targetPayload = Config.Data.CurrentUsersNotePayload();
                if (targetPayload != null)
                {
                    targetPayload.Notes = anonymous.NotePayload.Notes;
                    targetPayload.SaveTime = DateTime.Now;
                    anonymous.NotePayload.Notes = [];
                    anonymous.UnsyncedChanges.Clear();
                    Notes.Interface.Logger.WriteLine(
                        $"[Login] Adopted {targetPayload.Notes.Count} note(s) from the no-user workspace into {Config.Data.Username}",
                        Notes.Interface.LogLevel.Info);
                    QueueMigrationAdds(targetPayload.Notes);
                }
            }
        }

        // Rebuild from the new user's payload before applying anything from the server: the view is
        // still showing the previous user's notes, and merging a server payload into that tree would
        // treat the old notes as locally-created ones.
        LoadConfig();
        SaveConfig(false);

        if (serverPayload != null)
            ApplyReceivedPayloadSmart(serverPayload.Notes);
    }

    private void LogoutButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Stop the request loop before the identity is gone: it still syncs with the previous
            // user's token and would keep writing changes into that account.
            communicator?.Dispose();
            communicator = null;

            Config.Data.Username = null;
            // Refresh tokens belong to a user; keeping them would let the next login reuse the old
            // account's session.
            Config.Data.AuthBackendRefreshToken = null;
            Config.Data.AuthBackendRefreshTokenForAndroidWidget = null;
            Config.Save();

            // Back to the "no user" workspace: rebuild the view from that payload.
            LoadConfig();
            SaveConfig(false);

            if (viewModel != null)
            {
                viewModel.LoginPassword = "";
                viewModel.ConnectionState = "Disconnected";
            }

            var connectionBar = this.GetLogicalDescendants()
                .OfType<Rectangle>()
                .FirstOrDefault(x => x.Name == "ConnectionBar");
            if (connectionBar != null)
                connectionBar.Fill = Avalonia.Media.Brushes.Red;
        }
        catch (Exception ex)
        {
            popupManager?.Show("Logout Error", ex.ToString());
        }
    }

    private void RegisterButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var server = viewModel?.LoginServerUri;
            if (string.IsNullOrWhiteSpace(server))
                throw new Exception("You need to set the Connect URL of the note server first!");
            var authBackendAddress = Communicator.GetAuthBackendAddress(server!, new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) });
            var url = authBackendAddress.RealmUrl + "/account";

            var action = OpenUrlActionsOnSystem.FirstOrDefault(x => x.IsCurrentOperatingSystem);

            if (action != null)
            {
                action.OpenUrl(url);
            }
            else
            {
                popupManager?.Show("Platform not supported", "This platform cant show links :(\nPlease open " + url);
            }
        }
        catch (Exception ex)
        {
            popupManager?.Show("Registration Error", ex.Message);
        }
    }
    private void ShowLogsTextBlock_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var lines = File.ReadAllLines(Config.PersonalPath + "log.txt");
            lines.Reverse();
            popupManager?.Show("Logs", string.Join(Environment.NewLine, lines), SelectableText: true);
        }
        catch (Exception ex)
        {
            if (viewModel != null)
                viewModel.AddDebugText(ex.ToString());
            popupManager?.Show("Error Showing Logs", "Could not read log file: " + ex.Message);
        }
    }

    void SaveConfig(bool updateSaveTime = true)
    {
        lock (Config.Data)
        {
            var window = this.Parent as Window;
            var windowPos = window?.Position;
            if (windowPos != null)
                Config.Data.Pos = window!.Position;
            if (window != null)
            {
                // ClientSize is in DIPs, the same unit the window is created with; FrameSize is the
                // frame in platform units and saved a doubled size on high-DPI screens.
                Config.Data.Width = window.ClientSize.Width;
                Config.Data.Height = window.ClientSize.Height;
            }

            var currentPayload = Config.Data.CurrentUsersNotePayload();
            if (updateSaveTime && currentPayload != null)
                currentPayload.SaveTime = DateTime.Now;

            Config.Save();

            lastSaveTime = DateTime.Now;
        }
    }
    void LoadConfig()
    {
        lock (Config.Data)
        {
            if (viewModel == null)
                return;
            var currentPayload = Config.Data.CurrentUsersNotePayload();
            var notes = currentPayload?.Notes;
            if (notes == null || notes.Count == 0)
            {
                // No notes yet - either not logged in yet (fresh config, no user payload) or the
                // current user has no notes on the server. Seed the UI with one empty note so it
                // is immediately usable; once a payload arrives it replaces this seed.
                //
                // The seed is created locally like any other note, so it is queued as an Add: a note
                // that the server does not have and that nothing local is creating is treated as one the
                // server removed, and would be dropped instead of uploaded.
                var seedNote = Note.EmptyNote();
                notes = [seedNote];
                if (currentPayload != null)
                    currentPayload.Notes = notes;
                Config.Data.AddNoteChange(new NoteChange()
                {
                    Type = NoteChangeType.Add,
                    NoteId = seedNote.Id,
                    Data = seedNote.Data,
                    ParentId = null,
                    ChildInsertionIndex = 0,
                });
            }
            viewModel.LoadNew(notes);
        }
    }
}