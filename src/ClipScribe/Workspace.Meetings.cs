using System.Diagnostics;
using ClipScribe.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace ClipScribe;

internal sealed record CallSession(uint Pid, string Name, bool HasMicrophone = true);

internal sealed partial class Workspace
{
    private MeetingCapture? activeMeeting;
    private bool meetingStarting;
    private CancellationTokenSource? meetingOperation;
    private long lastCallCheck;
    private bool checkingCalls;
    private CallSession? previousCall;
    private uint dismissedCall;
    private long callQuietSince;
    private bool ignoreAutoStop;
    private sealed record QueuedMeeting(Meeting Meeting, ModelRoute Route, MeetingOptions Options, bool RemoveFillers, string[] Vocabulary);
    private readonly Queue<QueuedMeeting> meetingQueue = new();

    public Meeting? ActiveMeeting => activeMeeting?.Meeting;
    public TimeSpan MeetingElapsed => activeMeeting is { } capture ? Stopwatch.GetElapsedTime(capture.Clock) : TimeSpan.Zero;
    public bool MeetingBusy => meetingStarting || meetingOperation is not null;
    public string MeetingMessage { get; private set; } = "";
    public bool IsQueued(Meeting meeting) => meetingQueue.Any(item => item.Meeting.Id == meeting.Id);
    public int QueuedMeetings => meetingQueue.Count;
    public void RemoveQueued(Meeting meeting)
    {
        var keep = meetingQueue.Where(item => item.Meeting.Id != meeting.Id).ToArray();
        meetingQueue.Clear();
        foreach (var item in keep) meetingQueue.Enqueue(item);
        NotifyLibrary();
    }
    public bool CanKeepRecording => callQuietSince != 0 && !ignoreAutoStop;

    public async Task StartMeetingAsync(CallSession? call = null)
    {
        if (activeMeeting is not null || meetingStarting) return;
        if (Phase is CapturePhase.Starting or CapturePhase.Recording)
            throw new InvalidOperationException("Stop dictating before starting a meeting.");
        meetingStarting = true;
        MeetingMessage = "Starting meeting recording…";
        StateChanged?.Invoke();
        Meeting? meeting = null;
        try
        {
            var microphoneOnly = Settings.MicrophoneOnly;
            if (!microphoneOnly && call is null && (Settings.AutoStopMeetings || Settings.CaptureCallAudioOnly))
            {
                var names = CallNames();
                var only = Settings.OnlyListedCalls;
                var sessions = (await Task.Run(() => AudioSessions.Find(names, only)))?.Where(session => session.HasMicrophone).ToArray();
                if (sessions is { Length: 1 }) call = sessions[0];
            }
            meeting = Meetings.Create(call?.Name ?? "", microphoneOnly ? 0 : call?.Pid ?? 0);
            var calendar = Settings.CalendarFile;
            if (calendar.Length > 0)
            {
                try
                {
                    var events = await Task.Run(() => LocalCalendar.Today(calendar, meeting.Started));
                    if (LocalCalendar.Match(events, meeting.Started) is { } match)
                    {
                        meeting.Title = match.Title;
                        meeting.Attendees = match.Attendees;
                        Meetings.Save(meeting);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
                { SetStatus("The calendar file could not be read. Recording can continue."); }
            }
            MeetingItems.Insert(0, meeting);
            NotifyLibrary();
            Diagnostics.Write("meetingStarting", meeting.Id);
            var scope = Settings.CaptureCallAudioOnly;
            var unavailableScope = scope && call is null && !microphoneOnly;
            var capture = await MeetingCapture.StartAsync(Meetings, meeting, Settings.MicrophoneId,
                microphoneOnly || unavailableScope, scope);
            activeMeeting = capture;
            Diagnostics.Write("meetingRecording", meeting.Id);
            MeetingMessage = unavailableScope ? "Recording microphone only · no linked audio session" : "Recording meeting";
            callQuietSince = 0;
            ignoreAutoStop = false;
            _ = ObserveMeetingAsync(capture, capture.MicrophoneStopped);
            if (capture.SystemStopped is { } stopped) _ = ObserveMeetingAsync(capture, stopped);
            if (Settings.AutoStartLive) Safe(() => { StartLive(); return Task.CompletedTask; });
        }
        catch
        {
            if (meeting is not null)
            {
                Diagnostics.Write("meetingStartFailed", meeting.Id);
                meeting.State = MeetingState.Recovered;
                meeting.Ended = DateTimeOffset.Now;
                Meetings.Save(meeting);
            }
            MeetingMessage = "Could not start meeting recording";
            throw;
        }
        finally
        {
            meetingStarting = false;
            StateChanged?.Invoke();
            NotifyLibrary();
        }
    }

    private async Task ObserveMeetingAsync(MeetingCapture capture, Task<Exception?> stop)
    {
        if (await stop is not null && ReferenceEquals(activeMeeting, capture))
            Safe(async () =>
            {
                await StopMeetingAsync(autoProcess: false);
                SetStatus("An audio device disconnected. The available meeting audio was kept.");
            });
    }

    public async Task StopMeetingAsync(bool autoProcess = true)
    {
        if (activeMeeting is not { } capture) return;
        activeMeeting = null;
        liveFeed?.Stop();
        meetingStarting = true;
        var meeting = capture.Meeting;
        MeetingMessage = "Saving meeting audio…";
        StateChanged?.Invoke();
        try
        {
            await capture.StopAsync();
            meeting.State = MeetingState.Ready;
        }
        catch (Exception error) when (error is IOException or TimeoutException)
        {
            meeting.State = MeetingState.Recovered;
            SetStatus(error.Message);
        }
        finally
        {
            try { await capture.DisposeAsync(); }
            finally
            {
                meeting.Ended = DateTimeOffset.Now;
                Meetings.Save(meeting);
                Diagnostics.Write(meeting.State == MeetingState.Ready ? "meetingSaved" : "meetingRecovered", meeting.Id);
                MeetingMessage = meeting.State == MeetingState.Ready ? "Meeting saved" : "Meeting audio recovered";
                meetingStarting = false;
                StateChanged?.Invoke();
                NotifyLibrary();
            }
        }
        await StopLiveAsync(finalized: true);
        if (autoProcess && Settings.AutoTranscribeMeeting)
        {
            meetingQueue.Enqueue(new QueuedMeeting(meeting, Settings.For(Job.Meeting), Settings.MeetingTranscription,
                Settings.RemoveFillerWords, Settings.WorkflowFor("", Intent.Plain).Vocabulary));
            NotifyLibrary();
            DispatchNextMeeting();
        }
    }

    public async Task<Meeting> ImportMeetingAsync(string path)
    {
        if (MeetingBusy) throw new InvalidOperationException("Finish the current meeting operation first.");
        using var operation = new CancellationTokenSource();
        meetingOperation = operation;
        MeetingMessage = "Importing audio…";
        StateChanged?.Invoke();
        try
        {
            var meeting = await Meetings.ImportAsync(path, operation.Token);
            MeetingItems.Insert(0, meeting);
            NotifyLibrary();
            MeetingMessage = "Audio imported";
            return meeting;
        }
        finally { meetingOperation = null; StateChanged?.Invoke(); DispatchNextMeeting(); }
    }

    public async Task<MeetingRun?> TranscribeMeetingAsync(Meeting meeting, MeetingRun? run, ModelRoute route,
        MeetingOptions? options = null, bool? removeFillers = null, string[]? vocabulary = null)
    {
        if (meetingOperation is not null || meeting.State == MeetingState.Recording) return null;
        var chosen = run?.Route ?? route.Resolve(Job.Meeting);
        if (!Keys.Has(chosen.Service)) throw new ProviderException($"Connect {chosen.Service.Name()} in Models & keys.");
        using var operation = new CancellationTokenSource();
        meetingOperation = operation;
        MeetingMessage = $"Transcribing with {chosen.Service.Name()}…";
        StateChanged?.Invoke();
        try
        {
            run = await Meetings.TranscribeAsync(meeting, run, chosen, removeFillers ?? Settings.RemoveFillerWords,
                NotifyLibrary, operation.Token, options ?? Settings.MeetingTranscription, vocabulary ?? Settings.WorkflowFor("", Intent.Plain).Vocabulary);
            MeetingMessage = "Meeting transcript ready";
            try
            {
                var title = Settings.AutoNameMeeting && (meeting.Title.Length == 0 || meeting.AutoTitle);
                var summary = Settings.AutoSummarizeMeeting;
                var template = Settings.GetDefaultMeetingTemplate();
                var model = template.Override ?? Settings.For(Job.Summary);
                if ((title || summary) && Keys.Has(model.Service))
                    await GenerateInsightsAsync(meeting, run, template, title, summary, operation.Token);
                if (!string.IsNullOrWhiteSpace(Settings.NotesFolder))
                    await ExportMeetingNoteAsync(meeting, run, operation.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { SetStatus("Transcript saved. " + error.Message); }
            return run;
        }
        catch (OperationCanceledException) { MeetingMessage = "Transcription paused"; return null; }
        catch { MeetingMessage = "Transcription interrupted"; throw; }
        finally { meetingOperation = null; NotifyLibrary(); StateChanged?.Invoke(); DispatchNextMeeting(); }
    }

    public void CancelMeetingWork() => meetingOperation?.Cancel();

    private void DispatchNextMeeting()
    {
        if (closing || meetingOperation is not null || !meetingQueue.TryDequeue(out var item)) return;
        Safe(async () =>
        {
            try { await TranscribeMeetingAsync(item.Meeting, null, item.Route, item.Options, item.RemoveFillers, item.Vocabulary); }
            finally { NotifyLibrary(); DispatchNextMeeting(); }
        });
    }

    public Task<MeetingQuestion> MeetingAnswerAsync(Meeting meeting, MeetingRun run, string question, AiAction? action = null) =>
        RunMeetingTextAsync(run, "Processing meeting text…", async ct =>
        {
            var route = action is null ? Settings.For(Job.Summary) : action.Override ?? Settings.For(Job.Action);
            var transcript = MeetingContext.Transcript(meeting, run);
            var payload = action is null
                ? MeetingContext.QuestionPrompt(meeting, transcript, question)
                : VoiceText.ActionPayload(action.Instructions, transcript.Text);
            var answer = await Providers.ActionAsync(route, payload, ct);
            ct.ThrowIfCancellationRequested();
            var entry = new MeetingQuestion(run.Id, action?.Title ?? question, answer, DateTimeOffset.Now, transcript.CoveredThrough);
            meeting.Questions.Add(entry);
            try { Meetings.Save(meeting); }
            catch { meeting.Questions.RemoveAt(meeting.Questions.Count - 1); throw; }
            MeetingMessage = "Answer ready";
            NotifyLibrary();
            return entry;
        });

    public Task<(string Title, double? CoveredThrough)> SuggestMeetingTitleAsync(Meeting meeting, MeetingRun run) =>
        RunMeetingTextAsync(run, "Suggesting a title…", async ct =>
        {
            var (notes, coveredThrough) = await RequestMeetingInsightsAsync(meeting, run, Settings.GetDefaultMeetingTemplate(), title: true, summary: false, ct);
            return (notes.Title!, coveredThrough);
        });

    private async Task<T> RunMeetingTextAsync<T>(MeetingRun run, string message, Func<CancellationToken, Task<T>> work)
    {
        if (meetingOperation is not null) throw new InvalidOperationException("Finish the current meeting operation first.");
        if (!run.Complete || string.IsNullOrWhiteSpace(run.Text)) throw new InvalidOperationException("Choose a completed transcript first.");
        using var operation = new CancellationTokenSource();
        meetingOperation = operation;
        MeetingMessage = message;
        StateChanged?.Invoke();
        try { return await work(operation.Token); }
        finally { meetingOperation = null; StateChanged?.Invoke(); DispatchNextMeeting(); }
    }

    public async Task WriteSummaryAsync(Meeting meeting, MeetingRun run, MeetingTemplate template)
    {
        if (meetingOperation is not null || !run.Complete) throw new InvalidOperationException("Choose a completed transcript first.");
        using var operation = new CancellationTokenSource();
        meetingOperation = operation;
        MeetingMessage = "Writing summary…";
        StateChanged?.Invoke();
        try { await GenerateInsightsAsync(meeting, run, template, false, true, operation.Token); }
        finally { meetingOperation = null; StateChanged?.Invoke(); DispatchNextMeeting(); }
    }

    private async Task GenerateInsightsAsync(Meeting meeting, MeetingRun run, MeetingTemplate template, bool title, bool summary,
        CancellationToken ct)
    {
        var (notes, coveredThrough) = await RequestMeetingInsightsAsync(meeting, run, template, title, summary, ct);
        var previous = (meeting.Title, meeting.AutoTitle, meeting.Gist, meeting.Summary, meeting.Decisions,
            meeting.Topics, meeting.Tasks, meeting.SummaryRun, meeting.SummaryCoveredThrough);
        if (summary)
        {
            var old = meeting.Tasks.Where(task => task.Done).Select(task => task.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var overview = notes.Summary?.Trim() ?? "";
            var decisions = (notes.Decisions ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
            var topics = (notes.Topics ?? []).Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Title)).ToList();
            var tasks = (notes.Tasks ?? []).Where(task => task is not null && !string.IsNullOrWhiteSpace(task.Text))
                .Select(task => task with { Done = old.Contains(task.Text) }).ToList();
            if (overview.Length == 0 && decisions.Count == 0 && topics.Count == 0 && tasks.Count == 0)
                throw new ProviderException("The service did not return a meeting summary. Retry or choose a different model.");
            if (tasks.Any(task => InvalidTimestamp(task.Seconds)) || topics.Any(topic => InvalidTimestamp(topic.Seconds)))
                throw new ProviderException("The service returned an invalid meeting timestamp. Retry or choose a different model.");
            meeting.Summary = overview;
            meeting.Decisions = decisions;
            meeting.Topics = topics;
            meeting.Tasks = tasks;
            meeting.SummaryRun = run.Id;
            meeting.SummaryCoveredThrough = coveredThrough;
        }
        if (title && (meeting.Title.Length == 0 || meeting.AutoTitle) && notes.Title is { } generatedTitle)
        {
            meeting.Title = generatedTitle;
            meeting.AutoTitle = true;
            meeting.Gist = notes.Gist?.Trim() ?? "";
        }
        try { Meetings.Save(meeting); }
        catch
        {
            (meeting.Title, meeting.AutoTitle, meeting.Gist, meeting.Summary, meeting.Decisions,
                meeting.Topics, meeting.Tasks, meeting.SummaryRun, meeting.SummaryCoveredThrough) = previous;
            throw;
        }
        NotifyLibrary();

        static bool InvalidTimestamp(double? seconds) => seconds is { } value && (!double.IsFinite(value) || value < 0);
    }

    private async Task<(MeetingInsights Insights, double? CoveredThrough)> RequestMeetingInsightsAsync(
        Meeting meeting, MeetingRun run, MeetingTemplate template, bool title, bool summary, CancellationToken ct)
    {
        var transcript = MeetingContext.Transcript(meeting, run);
        if (transcript.Text.Length == 0) throw new InvalidOperationException("Choose a transcript with text first.");
        var route = template.Override ?? Settings.For(Job.Summary);
        var response = await Providers.ActionAsync(route, MeetingContext.InsightsPrompt(meeting, transcript, template, title, summary), ct);
        ct.ThrowIfCancellationRequested();
        var notes = MeetingContext.DecodeInsights(response);
        var generatedTitle = notes.Title?.ReplaceLineEndings(" ").Trim().Trim(' ', '"', '“', '”', '`', '*', '.');
        if (string.IsNullOrWhiteSpace(generatedTitle))
        {
            if (title && !summary) throw new ProviderException("The service did not return a meeting title. Retry or choose a different model.");
            generatedTitle = null;
        }
        return (notes with { Title = generatedTitle }, transcript.CoveredThrough);
    }

    public async Task ExportMeetingNoteAsync(Meeting meeting, MeetingRun? run, CancellationToken ct = default)
    {
        var directory = Settings.NotesFolder;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The configured notes folder is not available.");
        var path = Path.Combine(directory, $"ClipScribe-{meeting.Started:yyyy-MM-dd}-{meeting.Id:N}.md");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, Meetings.Markdown(meeting, run), ct);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public void DismissCall(CallSession call) => dismissedCall = call.Pid;

    public void KeepRecording()
    {
        ignoreAutoStop = true;
        callQuietSince = 0;
        MeetingMessage = "Recording meeting";
        StateChanged?.Invoke();
    }

    private void TickCalls()
    {
        if (checkingCalls || (!Settings.SuggestMeetings && !Settings.AutoStopMeetings) ||
            Stopwatch.GetElapsedTime(lastCallCheck).TotalSeconds < 2) return;
        lastCallCheck = Stopwatch.GetTimestamp();
        Safe(CheckCallsAsync);
    }

    private string[] CallNames() => Settings.MeetingApps.Split([',', ';', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private async Task CheckCallsAsync()
    {
        checkingCalls = true;
        try
        {
            var names = CallNames();
            var only = Settings.OnlyListedCalls;
            var sessions = await Task.Run(() => AudioSessions.Find(names, only));
            if (activeMeeting is { } capture)
            {
                var source = capture.Meeting;
                if (!Settings.AutoStopMeetings || source.SourceProcess == 0 || ignoreAutoStop) return;
                if (sessions is null || sessions.Any(session => session.Name.Equals(source.App, StringComparison.OrdinalIgnoreCase)))
                {
                    if (callQuietSince != 0) { callQuietSince = 0; MeetingMessage = "Recording meeting"; }
                }
                else
                {
                    if (callQuietSince == 0) callQuietSince = Stopwatch.GetTimestamp();
                    var remaining = 30 - Stopwatch.GetElapsedTime(callQuietSince).TotalSeconds;
                    MeetingMessage = $"Audio inactive · stops in {Math.Max(0, (int)Math.Ceiling(remaining))}s";
                    if (remaining <= 0) await StopMeetingAsync();
                }
                StateChanged?.Invoke();
            }
            else if (Settings.SuggestMeetings && sessions is not null)
            {
                if (!sessions.Any(session => session.Pid == dismissedCall)) dismissedCall = 0;
                var matching = sessions.Where(session => session.HasMicrophone).ToArray();
                var candidate = matching.Length == 1 ? matching[0] : null;
                if (!meetingStarting && !Settings.MicrophoneOnly && candidate is not null &&
                    candidate.Pid != dismissedCall && candidate.Pid == previousCall?.Pid && Phase == CapturePhase.Idle)
                {
                    CallSuggested?.Invoke(candidate);
                    dismissedCall = candidate.Pid;
                }
                previousCall = candidate;
            }
        }
        finally { checkingCalls = false; }
    }
}

internal static class AudioSessions
{
    public static List<CallSession>? Find(string[] names, bool only)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var result = new Dictionary<string, CallSession>(StringComparer.OrdinalIgnoreCase);
            foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var index = 0; index < sessions.Count; index++)
                    {
                        using var session = sessions[index];
                        if (session.State != AudioSessionState.AudioSessionStateActive || session.GetProcessID == 0) continue;
                        try
                        {
                            using var process = Process.GetProcessById((int)session.GetProcessID);
                            if (process.Id == Environment.ProcessId || process.SessionId == 0) continue;
                            var name = process.ProcessName;
                            if (names.Any(rule => AppProfile.MatchesName(rule, name)) != only) continue;
                            var microphone = flow == DataFlow.Capture || result.TryGetValue(name, out var prior) && prior.HasMicrophone;
                            result[name] = new CallSession((uint)process.Id, name, microphone);
                        }
                        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
                }
            }
            return result.Values.ToList();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        { return null; }
    }
}
