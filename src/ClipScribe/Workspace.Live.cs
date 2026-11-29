using System.Diagnostics;
using System.Net.WebSockets;
using System.Windows.Threading;
using ClipScribe.Core;

namespace ClipScribe;

internal sealed partial class Workspace
{
    private CancellationTokenSource? liveOperation;
    private Task? liveTask;
    private LiveAudio? liveFeed;
    private bool endingLive;
    private bool finalizeLive;
    private Meeting? liveMeeting;
    private List<LiveDraft> liveDrafts = [];

    public bool LiveRunning => liveOperation is not null;
    public string LiveMessage { get; private set; } = "Start live text to send meeting audio to the selected service.";
    public string LiveTranscript => string.Join("\n\n", liveDrafts.Select(draft => draft.Text).Where(text => text.Length != 0));
    public event Action? OpenLiveWindow;

    public void ShowLive()
    {
        if (ActiveMeeting is null) { SetStatus("Start recording a meeting before using live text."); return; }
        OpenLiveWindow?.Invoke();
    }

    public void StartLive()
    {
        if (LiveRunning || activeMeeting is not { } capture) return;
        var route = Settings.Live;
        if (Keys.Get(route.Service) is not { Length: > 0 } key)
            throw new ProviderException($"Connect {route.Service.Name()} in Models & keys to start live text.");
        var meeting = capture.Meeting;
        if (!ReferenceEquals(meeting, liveMeeting))
        {
            liveDrafts = LocalFiles.Read<List<LiveDraft>>(LivePath(meeting)) ?? [];
            liveMeeting = meeting;
        }

        endingLive = false;
        finalizeLive = false;
        liveOperation = new CancellationTokenSource();
        liveTask = RunLiveAsync(capture, route, key, Settings.RemoveFillerWords, liveOperation);
    }

    private async Task RunLiveAsync(MeetingCapture capture, LiveRoute route, string key, bool removeFillers, CancellationTokenSource operation)
    {
        await Dispatcher.Yield(DispatcherPriority.Normal);
        var meeting = capture.Meeting;
        try
        {
            for (var attempt = 0; attempt < 4 && !endingLive; attempt++)
            {
                var feed = new LiveAudio(Meetings.Mic(meeting), Meetings.SystemAudio(meeting), capture.Clock);
                liveFeed = feed;
                var draft = new LiveDraft(Guid.NewGuid(), DateTimeOffset.Now, route, "");
                var index = liveDrafts.Count;
                liveDrafts.Add(draft);
                Diagnostics.Write("liveStarting", meeting.Id, draft.Id);
                LiveMessage = attempt == 0 ? $"Connecting to {route.Service.Name()}…" : $"Reconnecting to {route.Service.Name()}…";
                StateChanged?.Invoke();
                var lastSave = Stopwatch.GetTimestamp();
                var dispatch = Dispatcher.CurrentDispatcher;
                try
                {
                    var connection = new LiveConnection(route, key, removeFillers, feed);
                    await Task.Run(() => connection.RunAsync(async text =>
                    {
                        await dispatch.InvokeAsync(() =>
                        {
                            liveDrafts[index] = liveDrafts[index] with { Text = text };
                            LiveMessage = endingLive ? "Finishing live text…" : $"Live draft · {route.Service.Name()}";
                            if (Stopwatch.GetElapsedTime(lastSave).TotalSeconds >= 3)
                            {
                                SaveLive(meeting);
                                lastSave = Stopwatch.GetTimestamp();
                            }
                        });
                    }, operation.Token));
                    Diagnostics.Write("liveFinished", meeting.Id, draft.Id);
                    break;
                }
                catch (Exception error) when (error is WebSocketException or TimeoutException ||
                    error is OperationCanceledException && !operation.IsCancellationRequested)
                {
                    Diagnostics.Write("liveTransportInterrupted", meeting.Id, draft.Id, error.HResult);
                    liveDrafts[index] = liveDrafts[index] with { Interruption = "The live connection was interrupted." };
                    SaveLive(meeting);
                    if (endingLive || attempt == 3)
                        throw new ProviderException("The live connection was interrupted. The original audio is available separately.");
                    LiveMessage = "Live connection interrupted. Trying again…";
                    StateChanged?.Invoke();
                    await Task.Delay(TimeSpan.FromSeconds(1 << attempt), operation.Token);
                }
                catch (ProviderException error)
                {
                    liveDrafts[index] = liveDrafts[index] with { Interruption = error.Message };
                    throw;
                }
                finally { SaveLive(meeting); }
            }
            LiveMessage = "Live text paused. The draft is saved.";
        }
        catch (OperationCanceledException) { LiveMessage = "Live text paused."; }
        catch (Exception error) { LiveMessage = error.Message; }
        finally
        {
            liveOperation = null;
            liveFeed = null;
            operation.Dispose();
            StateChanged?.Invoke();
        }
    }

    public async Task StopLiveAsync(bool finalized = false)
    {
        if (liveOperation is not { } operation || liveTask is not { } task) return;
        endingLive = true;
        finalizeLive |= finalized;
        liveFeed?.Stop(finalizeLive);
        LiveMessage = "Finishing live text…";
        StateChanged?.Invoke();
        try { await task.WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (TimeoutException)
        {
            if (ReferenceEquals(liveOperation, operation)) operation.Cancel();
            await task;
        }
    }

    public string ReadDraft(Meeting meeting) => ReferenceEquals(meeting, liveMeeting) ? LiveTranscript :
        string.Join("\n\n", (LocalFiles.Read<List<LiveDraft>>(LivePath(meeting)) ?? []).Select(draft => draft.Text).Where(text => text.Length != 0));

    private void SaveLive(Meeting meeting)
    {
        try { LocalFiles.Write(LivePath(meeting), liveDrafts); }
        catch (IOException) { LiveMessage = "Could not save the live draft. Local recording continues."; }
    }

    private string LivePath(Meeting meeting) => Path.Combine(Meetings.Folder(meeting), "live-transcript.json");
}
