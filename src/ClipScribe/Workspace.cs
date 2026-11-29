using System.Diagnostics;
using System.Windows.Threading;
using ClipScribe.Core;
using ClipScribe.Windows;

namespace ClipScribe;

internal enum CapturePhase { Idle, Starting, Recording, Processing }

internal sealed partial class Workspace : IAsyncDisposable
{
    private sealed record Session(Guid Id, DateTimeOffset Created, string Audio, Target Target, Workflow Workflow, TextSelection? Selection);

    private readonly GlobalShortcuts shortcuts = new();
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? dictationOperation;
    private CancellationTokenSource? player;
    private AudioCapture? audio;
    private Session? current;
    private Session? retry;
    private bool stopWhenStarted;
    private bool closing;
    private readonly HashSet<Task> pendingWork = [];
    private readonly HashSet<Guid> runningActions = [];
    private long recordingAt;

    public LocalFiles Files { get; }
    public Library Library { get; }
    public Credentials Keys { get; }
    public Diagnostics Diagnostics { get; }
    public ProviderClient Providers { get; }
    public Meetings Meetings { get; }
    public Preferences Settings { get; private set; }
    public List<Meeting> MeetingItems { get; }
    public CapturePhase Phase { get; private set; }
    public string CaptureMessage { get; private set; } = "";
    public Dictation? Result { get; private set; }
    public float Level => audio?.Peak ?? activeMeeting?.Peak ?? 0;
    public TimeSpan DictationElapsed => Phase == CapturePhase.Recording ? Stopwatch.GetElapsedTime(recordingAt) : TimeSpan.Zero;
    public bool HasRetry => retry is { Selection: null } && File.Exists(retry.Audio);
    public bool ShowCapture { get; private set; }
    public string Status { get; private set; } = "";
    public Target LastTarget { get; set; }
    public event Action? StateChanged;
    public event Action? LibraryChanged;
    public event Action? PreferencesChanged;
    public event Action<CallSession>? CallSuggested;

    public Workspace(LocalFiles files, ProviderClient? providers = null)
    {
        Files = files;
        Settings = Files.Load();
        Keys = new Credentials(files);
        Providers = providers ?? new ProviderClient(Keys.Get);
        Library = new Library(files);
        Diagnostics = new Diagnostics(files);
        Diagnostics.Write("appStarted");
        Meetings = new Meetings(files, Providers);
        MeetingItems = Meetings.Load();

        try { shortcuts.Configure(ShortcutCommands(Settings)); }
        catch (Exception error) { Status = error.Message; }

        shortcuts.Pressed += (command, shortcut) => Safe(() => RunShortcutAsync(command, shortcut));
        shortcuts.Released += elapsed => { if (elapsed.TotalMilliseconds >= 350) Safe(StopDictationAsync); };
        clock.Tick += (_, _) =>
        {
            if (Phase == CapturePhase.Recording && DictationElapsed.TotalSeconds >= 600) Safe(StopDictationAsync);
            if (Phase == CapturePhase.Recording || activeMeeting is not null) StateChanged?.Invoke();
            TickCalls();
        };
        clock.Start();
    }

    private static IEnumerable<(string Command, string Chord)> ShortcutCommands(Preferences settings) =>
        settings.Shortcuts.Select(pair => (pair.Key.ToString(), pair.Value))
            .Concat(settings.Actions.Select(action => ("action:" + action.Id, action.SelectionShortcut)));

    public void SaveSettings(bool shortcutsChanged = false)
    {
        try
        {
            if (shortcutsChanged) shortcuts.Configure(ShortcutCommands(Settings));
            Files.Save(Settings);
        }
        catch
        {
            Settings = Files.Load();
            if (shortcutsChanged) shortcuts.Configure(ShortcutCommands(Settings));
            throw;
        }
        PreferencesChanged?.Invoke();
    }

    public void SaveKey(Service service, string value)
    {
        Keys.Save(service, value);
        if (Keys.Has(service))
        {
            if (!Keys.Has(Settings.Dictation.Service) && Services.For(Job.Dictation).Contains(service)) Settings.Dictation = new(service, "");
            if (!Keys.Has(Settings.Action.Service) && Services.For(Job.Action).Contains(service)) Settings.Action = new(service, "");
            if (!Keys.Has(Settings.Meeting.Service) && Services.For(Job.Meeting).Contains(service)) Settings.Meeting = new(service, "");
            if (!Keys.Has(Settings.Speech.Service) && Services.For(Job.Speech).Contains(service)) Settings.Speech = new(service, "");
        }
        SaveSettings();
    }

    public async void Safe(Func<Task> operation)
    {
        if (closing) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingWork.Add(completion.Task);
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { SetStatus(error.Message); }
        finally { completion.SetResult(); pendingWork.Remove(completion.Task); }
    }

    public void SetStatus(string status) { Status = status; StateChanged?.Invoke(); }
    public void NotifyLibrary() => LibraryChanged?.Invoke();

    private Target TargetApp()
    {
        var target = DesktopInput.Foreground();
        return target.ProcessId != Environment.ProcessId && target.Window != 0 && target.App is { Length: > 0 } &&
            !target.App.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? LastTarget = target : LastTarget;
    }

    private async Task RunShortcutAsync(string command, Shortcut shortcut)
    {
        if (command == "Cancel") { await CancelDictationAsync(); return; }
        if (command.StartsWith("action:", StringComparison.Ordinal))
        {
            if (Settings.Actions.Find(action => action.Id == command[7..]) is { } action)
                await RunSelectionActionAsync(action, shortcut);
            return;
        }
        if (!Enum.TryParse<Intent>(command, out var intent)) return;
        switch (intent)
        {
            case Intent.ToggleAction: ToggleAction(); break;
            case Intent.Speak: await SpeakSelectionAsync(shortcut); break;
            case Intent.StopSpeech: StopPlayback(); break;
            default: await ToggleDictationAsync(intent, shortcut); break;
        }
    }

    public void ToggleAction()
    {
        Settings.ActionEnabled = !Settings.ActionEnabled;
        SaveSettings();
        var title = Settings.Actions.Find(action => action.Id == Settings.SelectedAction)?.Title ?? "AI action";
        SetStatus(Settings.ActionEnabled ? $"{title} enabled" : "Plain dictation");
    }

    public async Task ToggleDictationAsync(Intent intent = Intent.Automatic, Shortcut shortcut = default)
    {
        if (Phase is CapturePhase.Recording or CapturePhase.Starting) { await StopDictationAsync(); return; }
        if (Phase != CapturePhase.Idle) { SetStatus("Finish or cancel the current dictation first."); return; }
        var target = TargetApp();
        var workflow = Settings.WorkflowFor(target.App ?? "", intent);
        var device = Settings.MicrophoneId;
        var id = Guid.NewGuid();
        var path = Path.Combine(Files.Cache, id.ToString("N") + ".wav");
        var operation = new CancellationTokenSource();
        dictationOperation = operation;
        Phase = CapturePhase.Starting;
        Result = null;
        Status = "";
        CaptureMessage = "Starting microphone…";
        stopWhenStarted = false;
        ShowCapture = !workflow.EditsSelection;
        shortcuts.SetEscape(true);
        if (Settings.HoldToTalk && shortcut.Key != 0) shortcuts.WatchRelease(shortcut);
        StateChanged?.Invoke();

        try
        {
            TextSelection? selection = null;
            if (workflow.EditsSelection)
            {
                if (!Keys.Has(workflow.ActionRoute.Service))
                    throw new ProviderException($"Connect {workflow.ActionRoute.Service.Name()} before editing a selection.");
                selection = await TextDelivery.CaptureAsync(target, shortcut, operation.Token);
            }
            if (workflow.AutoPaste && selection is null) target = await TextDelivery.SnapshotTargetAsync(target, operation.Token);
            current = new Session(id, DateTimeOffset.Now, path, target, workflow, selection);
            audio = await AudioCapture.StartAsync(path, device);
            operation.Token.ThrowIfCancellationRequested();
            recordingAt = Stopwatch.GetTimestamp();
            Phase = CapturePhase.Recording;
            CaptureMessage = workflow.Action is null ? "Listening…" : $"Listening · {workflow.Action.Title}";
            ShowCapture = true;
            StateChanged?.Invoke();
            _ = ObserveAudioAsync(audio);
            if (stopWhenStarted) await StopDictationAsync();
        }
        catch (Exception error)
        {
            await DisposeAudioAsync();
            DeleteTransient(path);
            ResetPhase(error is OperationCanceledException ? "Recording cancelled" : error.Message, error is not OperationCanceledException);
        }
        finally
        {
            if (ReferenceEquals(dictationOperation, operation)) dictationOperation = null;
            operation.Dispose();
        }
    }

    private async Task ObserveAudioAsync(AudioCapture capture)
    {
        if (await capture.Stopped is { } failure && ReferenceEquals(audio, capture) && Phase == CapturePhase.Recording)
            await StopDictationAsync(failure);
    }

    private Task StopDictationAsync() => StopDictationAsync(null);

    private async Task StopDictationAsync(Exception? interrupted)
    {
        shortcuts.StopWatching();
        if (Phase == CapturePhase.Starting) { stopWhenStarted = true; return; }
        if (Phase != CapturePhase.Recording || current is not { } session || audio is not { } capture) return;
        await RunDictationProcessingAsync(async ct =>
        {
            CaptureMessage = "Preparing recording…";
            StateChanged?.Invoke();
            try { await capture.StopAsync(); }
            catch (IOException) when (interrupted is not null) { }
            finally { await DisposeAudioAsync(); }

            if (new FileInfo(session.Audio).Length <= 80)
                throw new InvalidOperationException("No audio was recorded. Check the microphone and try again.");
            if (retry is { } old && old.Id != session.Id) DeleteTransient(old.Audio);
            retry = session;
            await ProcessAsync(session, ct);
            if (interrupted is not null) SetStatus("The audio device disconnected. Processed the available recording.");
        });
        if (retry?.Id != session.Id) DeleteTransient(session.Audio);
    }

    private async Task RunDictationProcessingAsync(Func<CancellationToken, Task> action)
    {
        using var operation = new CancellationTokenSource();
        dictationOperation = operation;
        Phase = CapturePhase.Processing;
        shortcuts.SetEscape(true);
        try { await action(operation.Token); }
        catch (OperationCanceledException) { ResetPhase("Processing cancelled", Result is not null); }
        catch (Exception error) { ResetPhase(error.Message, true); }
        finally { if (ReferenceEquals(dictationOperation, operation)) dictationOperation = null; }
    }

    private async Task ProcessAsync(Session session, CancellationToken ct)
    {
        var workflow = session.Workflow;
        CaptureMessage = $"Transcribing with {workflow.Transcription.Service.Name()}…";
        StateChanged?.Invoke();
        ct.ThrowIfCancellationRequested();
        var transcription = await Providers.TranscribeAsync(workflow.Transcription, session.Audio, workflow.Language,
            workflow.Vocabulary, workflow.RemoveFillerWords, ct);
        var text = VoiceText.ApplyReplacements(transcription.Text, workflow.Replacements);
        var retain = workflow.KeepAudio ? Path.Combine(Files.Recordings, session.Id.ToString("N") + ".wav") : null;
        if (retain is not null && !string.Equals(retain, session.Audio, StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(session.Audio, retain, true);
            DeleteTransient(session.Audio);
            session = session with { Audio = retain };
            retry = session;
        }
        var record = new Dictation(session.Id, session.Created, session.Target.App ?? "", text,
            transcription.Language, workflow.Transcription, retain);
        Library.Save(record);
        Result = record;
        NotifyLibrary();
        ct.ThrowIfCancellationRequested();

        string? actionFailure = null;
        if (workflow.Action is not null || session.Selection is not null)
        {
            var title = session.Selection is not null ? "Edit selection" : workflow.Action!.Title;
            CaptureMessage = $"Running {title}…";
            StateChanged?.Invoke();
            try
            {
                var payload = session.Selection is { } selection
                    ? VoiceText.SelectionPayload(selection.Text, text)
                    : VoiceText.ActionPayload(workflow.Action!.Instructions, text);
                var transformed = await Providers.ActionAsync(workflow.ActionRoute, payload, ct);
                record = record with { Action = title, Result = transformed, ActionRoute = workflow.ActionRoute };
                if (!Library.Update(record)) { ResetPhase("The dictation was deleted.", false); return; }
                Result = record;
            }
            catch (Exception error) when (error is not OperationCanceledException) { actionFailure = error.Message; }
        }

        ct.ThrowIfCancellationRequested();
        var delivered = record.Result ?? record.Text;
        if (workflow.SaveToJournal) Library.Save(new JournalEntry(record.Id, DateTimeOffset.Now, delivered, record.Id));
        NotifyLibrary();
        DeliveryResult delivery;
        if (session.Selection is { } selectionResult)
        {
            if (record.Result is null) { ResetPhase(actionFailure ?? "The selection could not be edited.", true); return; }
            delivery = await TextDelivery.ReplaceAsync(delivered, selectionResult, workflow.KeepClipboard, workflow.ShowInClipboardHistory, ct);
            retry = null;
            DeleteTransient(session.Audio);
        }
        else
        {
            delivery = await TextDelivery.DeliverAsync(delivered, session.Target, workflow.AutoPaste,
                workflow.KeepClipboard, workflow.ShowInClipboardHistory, ct);
        }
        var message = delivery.Pasted ? (delivery.ClipboardRestored ? "Pasted · clipboard restored" : "Pasted") : "Copied to clipboard";
        if (actionFailure is not null) message = $"{actionFailure} Original transcript {(delivery.Pasted ? "pasted" : "copied")}.";
        ResetPhase(message, !workflow.HideResult || actionFailure is not null);
    }

    public Task RetryAsync(ModelRoute route)
    {
        if (Phase != CapturePhase.Idle || !HasRetry || retry is not { } session) return Task.CompletedTask;
        var next = session with { Workflow = session.Workflow with { Transcription = route.Resolve(Job.Dictation) } };
        ShowCapture = true;
        return RunDictationProcessingAsync(ct => ProcessAsync(next, ct));
    }

    public async Task CancelDictationAsync()
    {
        dictationOperation?.Cancel();
        if (Phase != CapturePhase.Recording) return;
        var session = current;
        Phase = CapturePhase.Processing;
        try { await DisposeAudioAsync(); }
        finally
        {
            if (session is not null) DeleteTransient(session.Audio);
            ResetPhase("Recording cancelled", false);
        }
    }

    private async Task DisposeAudioAsync()
    {
        var running = audio;
        audio = null;
        if (running is not null) await running.DisposeAsync();
    }

    private void ResetPhase(string message, bool show)
    {
        current = null;
        Phase = CapturePhase.Idle;
        CaptureMessage = message;
        Status = message;
        ShowCapture = show;
        shortcuts.StopWatching();
        shortcuts.SetEscape(false);
        StateChanged?.Invoke();
    }

    public void DismissCapture() { ShowCapture = false; StateChanged?.Invoke(); }

    public async Task<Dictation> RunActionAsync(Dictation record, AiAction action, CancellationToken ct = default)
    {
        if (!action.Matches(record.App)) throw new InvalidOperationException("This AI action is limited to other applications.");
        if (!runningActions.Add(record.Id)) throw new InvalidOperationException("An AI action is already running on this dictation.");
        try
        {
            var route = (action.Override ?? Settings.Action).Resolve(Job.Action);
            var result = await Providers.ActionAsync(route, VoiceText.ActionPayload(action.Instructions, record.Text), ct);
            var updated = record with { Result = result, Action = action.Title, ActionRoute = route };
            if (!Library.Update(updated)) throw new InvalidOperationException("The dictation was deleted while the action was running.");
            if (Result?.Id == updated.Id) Result = updated;
            NotifyLibrary();
            StateChanged?.Invoke();
            return updated;
        }
        finally { runningActions.Remove(record.Id); }
    }

    private Task RunSelectionActionAsync(AiAction action, Shortcut shortcut)
    {
        if (Phase != CapturePhase.Idle) return Task.CompletedTask;
        var target = TargetApp();
        if (!action.Matches(target.App ?? "")) { SetStatus("This AI action is limited to other applications."); return Task.CompletedTask; }
        var route = (action.Override ?? Settings.Action).Resolve(Job.Action);
        if (!Keys.Has(route.Service)) { SetStatus($"Connect {route.Service.Name()} in Models & keys."); return Task.CompletedTask; }
        ShowCapture = false;
        return RunDictationProcessingAsync(async ct =>
        {
            var selection = await TextDelivery.CaptureAsync(target, shortcut, ct);
            var updated = await Providers.ActionAsync(route, VoiceText.ActionPayload(action.Instructions, selection.Text), ct);
            var record = new Dictation(Guid.NewGuid(), DateTimeOffset.Now, target.App ?? "", selection.Text, null, route,
                Result: updated, Action: action.Title, ActionRoute: route);
            Library.Save(record);
            Result = record;
            NotifyLibrary();
            var delivery = await TextDelivery.ReplaceAsync(updated, selection, Settings.KeepClipboard, Settings.ShowInClipboardHistory, ct);
            ResetPhase(delivery.Pasted ? "Selection updated" : "Result copied to clipboard", !Settings.HideResult);
        });
    }

    public Task SpeakSelectionAsync(Shortcut shortcut = default) => PlayAsync(async ct =>
    {
        var selected = await TextDelivery.CaptureAsync(TargetApp(), shortcut, ct);
        await ReadAloudAsync(selected.Text, ct);
    });
    public Task SpeakAsync(string text) => PlayAsync(ct => ReadAloudAsync(text, ct));
    public Task PlayFileAsync(string path, double position = 0) => PlayAsync(ct => Playback.FileAsync(path, TimeSpan.FromSeconds(position), ct));
    public void StopPlayback() => player?.Cancel();

    private async Task PlayAsync(Func<CancellationToken, Task> play)
    {
        player?.Cancel();
        using var operation = new CancellationTokenSource();
        player = operation;
        try { await play(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        finally { if (ReferenceEquals(player, operation)) player = null; }
    }

    private async Task ReadAloudAsync(string text, CancellationToken ct)
    {
        var route = Settings.For(Job.Speech);
        var settings = Settings.ReadAloud;
        var chunks = SpeechText.Chunks(text, settings).ToArray();
        if (chunks.Length == 0) return;
        if (chunks.Sum(chunk => chunk.Length) > 60_000)
            throw new InvalidOperationException("Select up to 60,000 characters to read aloud.");
        using var queue = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<SpeechAudio>? pending = null;
        try
        {
            for (var index = 0; index < chunks.Length; index++)
            {
                SetStatus($"Read aloud · part {index + 1} of {chunks.Length}");
                var sound = await (pending ?? Providers.SpeechAsync(route, settings, chunks[index], queue.Token));
                pending = settings.Prefetch && index + 1 < chunks.Length
                    ? Providers.SpeechAsync(route, settings, chunks[index + 1], queue.Token) : null;
                await Playback.MemoryAsync(sound, queue.Token);
            }
            SetStatus("Finished reading");
        }
        finally
        {
            queue.Cancel();
            if (pending is not null)
                _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public void DeleteDictation(Dictation record)
    {
        if (current?.Id == record.Id) dictationOperation?.Cancel();
        if (retry?.Id == record.Id) { DeleteTransient(retry.Audio); retry = null; }
        if (record.AudioPath is { } path &&
            string.Equals(Path.GetDirectoryName(path), Files.Recordings, StringComparison.OrdinalIgnoreCase)) File.Delete(path);
        Library.Delete(record);
        if (Result?.Id == record.Id) { Result = null; DismissCapture(); }
    }

    private void DeleteTransient(string path)
    {
        if (!string.Equals(Path.GetDirectoryName(path), Files.Cache, StringComparison.OrdinalIgnoreCase)) return;
        try { File.Delete(path); }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        closing = true;
        clock.Stop();
        dictationOperation?.Cancel();
        player?.Cancel();
        meetingOperation?.Cancel();
        try { await Task.WhenAll(pendingWork.ToArray()).WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (TimeoutException) { }
        await DisposeAudioAsync();
        shortcuts.Dispose();
        if (activeMeeting is not null) await StopMeetingAsync(autoProcess: false);
        if (liveOperation is not null) await StopLiveAsync(finalized: true);
        if (retry is { } pending) DeleteTransient(pending.Audio);
        Providers.Dispose();
        Diagnostics.Write("appStopped");
        await Diagnostics.DisposeAsync();
    }
}
