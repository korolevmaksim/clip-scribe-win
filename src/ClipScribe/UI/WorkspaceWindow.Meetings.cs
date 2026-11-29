using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ClipScribe.Windows;
using ClipScribe.Core;
using Microsoft.Win32;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal sealed partial class WorkspaceWindow
{
    private UIElement MeetingPage()
    {
        var items = workspace.MeetingItems;
        var panel = LibrarySection("Meetings", "Search meetings", items, meeting => meeting.Id, meeting => meeting.ListLabel,
            meeting => meeting.DisplayTitle + "\n" + meeting.Summary + "\n" + meeting.Notes + "\n" +
                string.Join("\n", meeting.Runs.Select(run => run.Text)),
            meetingSearch, value => meetingSearch = value, meetingId, SelectMeeting, MeetingDetail,
            "Record a meeting or import an audio file to start.");
        var container = new DockPanel();
        var actions = Row(Button("Record meeting", () => workspace.Safe(() => workspace.StartMeetingAsync()), "Coral"),
            Button("Import audio…", ImportAudio));
        actions.Margin = new Thickness(24, 14, 12, 0);
        DockPanel.SetDock(actions, Dock.Top);
        container.Children.Add(actions);
        container.Children.Add(panel);
        return container;
    }

    private void SelectMeeting(Guid? id)
    {
        if (meetingId == id) return;
        meetingId = id;
        runId = null;
        question = "";
    }

    private void ImportAudio()
    {
        var open = new OpenFileDialog { Filter = "Audio files|*.wav;*.mp3;*.m4a;*.aac;*.wma;*.flac;*.mp4|All files|*.*" };
        if (open.ShowDialog(this) == true) workspace.Safe(async () =>
        {
            var meeting = await workspace.ImportMeetingAsync(open.FileName);
            SelectMeeting(meeting.Id);
            RefreshPage();
        });
    }

    private UIElement MeetingDetail(Meeting meeting)
    {
        var body = Body(meeting.DisplayTitle, $"{meeting.Started.ToLocalTime():f}  ·  {meeting.State}" +
            (meeting.App.Length == 0 ? "" : $"  ·  {meeting.App}"));
        if (meeting.State == MeetingState.Recording)
        {
            body.Children.Add(Text("Recording microphone and configured audio tracks."));
            body.Children.Add(Gap(7));
            body.Children.Add(Row(AsyncButton("Stop and save", () => workspace.StopMeetingAsync(), "Coral"),
                Button("Live transcript", workspace.ShowLive)));
            return Scroll(body);
        }

        if (workspace.IsQueued(meeting)) body.Children.Add(Row(Dim("Waiting to transcribe"), Button("Cancel queued transcription", () => workspace.RemoveQueued(meeting))));
        var run = meeting.Runs.Find(item => item.Id == runId) ?? meeting.Runs.LastOrDefault();
        var tools = Row(Button("Rename…", () =>
        {
            if (Editors.TextDialog(this, "Rename meeting", "Title", meeting.DisplayTitle) is not { } title) return;
            workspace.Safe(() => { meeting.Title = title; meeting.AutoTitle = false; SaveMeeting(meeting); return Task.CompletedTask; });
        }), Button("Export Markdown…", () => ExportText(meeting.DisplayTitle, Meetings.Markdown(meeting, run))),
            CopyButton("Copy transcript", () => run?.Text ?? ""), Button("More", () => ShowMeetingFiles(meeting, run)));
        body.Children.Add(tools);
        var tabs = Row();
        var liveDraft = workspace.ReadDraft(meeting);
        var availableTabs = liveDraft.Length == 0 ? new[] { "Summary", "Transcript", "Ask", "My notes" } :
            new[] { "Summary", "Transcript", "Ask", "My notes", "Live draft" };
        foreach (var title in availableTabs)
            tabs.Children.Add(Button(title, () => { meetingTab = title; RefreshPage(); }, meetingTab == title ? "Iris" : null));
        body.Children.Add(tabs);
        body.Children.Add(Gap(9));

        if (meeting.Runs.Count > 0)
        {
            var runs = Choice(meeting.Runs.AsEnumerable().Reverse(), run, nameof(MeetingRun.Label));
            runs.SelectionChanged += (_, _) =>
            {
                if (runs.SelectedItem is not MeetingRun selected || selected.Id == runId) return;
                runId = selected.Id;
                RefreshPage();
            };
            body.Children.Add(Field("Transcript version", runs));
        }

        var hasAudio = workspace.Meetings.HasAudio(meeting);
        if (!hasAudio) body.Children.Add(Dim("There is no saved audio for this meeting."));
        var transcription = Row(Button("New transcription…", () =>
        {
            if (workspace.MeetingBusy || !hasAudio) return;
            var route = new RouteEditor(workspace, Job.Meeting, workspace.Settings.For(Job.Meeting));
            var options = workspace.Settings.MeetingTranscription;
            var minutes = Choice(new[] { 2, 5, 10 }, options.Minutes);
            var separate = Check("Transcribe tracks separately", options.SeparateTracks);
            if (Editors.Dialog(this, "Transcribe meeting", Stack(route.View, Field("Context in minutes", minutes), separate), verb: "Transcribe")) workspace.Safe(async () =>
            {
                meetingTab = "Transcript";
                var next = await workspace.TranscribeMeetingAsync(meeting, null, route.Read(),
                    new MeetingOptions(minutes.SelectedItem is int context ? context : 5, separate.IsChecked == true));
                if (next is not null && meetingId == meeting.Id) { runId = next.Id; RefreshPage(); }
            });
        }, "Iris"), Button("Pause processing", workspace.CancelMeetingWork));
        if (run is { Complete: false })
            transcription.Children.Add(AsyncButton("Resume as new version", async () =>
            {
                var resumed = await workspace.TranscribeMeetingAsync(meeting, run, run.Route);
                if (resumed is not null && meetingId == meeting.Id) { runId = resumed.Id; RefreshPage(); }
            }));
        if (run is not null && meeting.Runs.Count > 1)
            transcription.Children.Add(Button("Compare versions…", () => CompareVersions(meeting, run)));
        if (hasAudio) body.Children.Add(transcription);
        if (run?.Error is { } error) body.Children.Add(Text(error, 13, "Coral"));
        body.Children.Add(Gap(8));

        switch (meetingTab)
        {
            case "Transcript": AddTranscript(body, meeting, run); break;
            case "Ask": AddAsk(body, meeting, run); break;
            case "My notes": AddNotes(body, meeting); break;
            case "Live draft" when liveDraft.Length > 0:
                body.Children.Add(CopyButton("Copy live draft", () => liveDraft));
                body.Children.Add(Result(liveDraft));
                break;
            default: AddSummary(body, meeting, run); break;
        }

        var container = new DockPanel();
        var player = Row(AsyncButton("Play", () => PlayMeetingAsync(meeting)), Button("Stop", workspace.StopPlayback),
            Button("Add bookmark…", () => AddBookmark(meeting)));
        player.Margin = new Thickness(24, 10, 16, 9);
        DockPanel.SetDock(player, Dock.Bottom);
        if (hasAudio) container.Children.Add(player);
        container.Children.Add(Scroll(body));
        return container;
    }

    private void AddSummary(StackPanel body, Meeting meeting, MeetingRun? run)
    {
        body.Children.Add(Text("Summary", 20, "Text", FontWeights.SemiBold));
        body.Children.Add(Gap(7));
        if (meeting.SummaryCoveredThrough is { } covered)
            body.Children.Add(Text(MeetingContext.CoverageNotice(covered), 13, "Coral"));
        if (meeting.Summary.Length != 0) body.Children.Add(Result(meeting.Summary));
        else body.Children.Add(Dim(run is null ? "Transcribe this meeting to generate a summary." : "Generate a summary from the selected transcript version."));
        if (meeting.SummaryRun is { } source && run is not null && source != run.Id)
            body.Children.Add(Dim("The summary was written from a different transcript version."));
        if (meeting.Decisions.Count != 0)
        {
            body.Children.Add(Text("Decisions", 16, "Text", FontWeights.SemiBold));
            foreach (var decision in meeting.Decisions) body.Children.Add(Text("• " + decision));
        }
        if (meeting.Tasks.Count != 0)
        {
            body.Children.Add(Text("Action items", 16, "Text", FontWeights.SemiBold));
            for (var index = 0; index < meeting.Tasks.Count; index++)
            {
                var position = index;
                var task = meeting.Tasks[position];
                var check = Check(task.Text + (task.Owner is { Length: > 0 } owner ? " · " + owner : ""), task.Done);
                check.Checked += (_, _) => { meeting.Tasks[position] = task with { Done = true }; workspace.Meetings.Save(meeting); };
                check.Unchecked += (_, _) => { meeting.Tasks[position] = task with { Done = false }; workspace.Meetings.Save(meeting); };
                AddTimedRow(body, meeting, check, task.Seconds);
            }
        }
        if (meeting.Topics.Count != 0)
        {
            body.Children.Add(Text("Topics", 16, "Text", FontWeights.SemiBold));
            foreach (var topic in meeting.Topics) AddTimedRow(body, meeting, Text(topic.Title), topic.Seconds);
        }
        if (run is not { Complete: true }) return;

        var settings = workspace.Settings;
        var templates = settings.MeetingTemplates.Count == 0 ? MeetingTemplate.Defaults() : settings.MeetingTemplates.ToArray();
        var selected = Choice(templates, settings.GetDefaultMeetingTemplate());
        body.Children.Add(Gap(7));
        body.Children.Add(Field("Summary template", selected));
        body.Children.Add(AsyncButton("Generate summary", async () =>
        {
            if (selected.SelectedItem is MeetingTemplate template)
                await workspace.WriteSummaryAsync(meeting, run, template);
        }, "Iris"));
        body.Children.Add(AsyncButton("Suggest title…", async () =>
        {
            var suggestion = await workspace.SuggestMeetingTitleAsync(meeting, run);
            if (section != "Meetings" || meetingId != meeting.Id) return;
            var notice = suggestion.CoveredThrough is { } seconds ? MeetingContext.CoverageNotice(seconds) : null;
            var title = Editors.TextDialog(this, "Review suggested title", "Title", suggestion.Title, notice);
            if (title is not null) { meeting.Title = title; meeting.AutoTitle = false; SaveMeeting(meeting); }
        }));
    }

    private void AddTimedRow(StackPanel body, Meeting meeting, UIElement content, double? seconds)
    {
        if (seconds is double offset && double.IsFinite(offset) && offset >= 0 && offset < TimeSpan.FromDays(1).TotalSeconds)
            body.Children.Add(Row(AsyncButton(Meetings.Time(offset), () => PlayMeetingAsync(meeting, offset)), content));
        else body.Children.Add(content);
    }

    private void CompareVersions(Meeting meeting, MeetingRun current)
    {
        var alternatives = meeting.Runs.Where(run => run.Id != current.Id).Reverse().ToArray();
        if (alternatives.Length == 0) return;
        var picker = Choice(alternatives, alternatives[0], nameof(MeetingRun.Label));
        var alternative = Result(alternatives[0].Text);
        var first = Result(current.Text);
        alternative.MaxHeight = first.MaxHeight = 285;
        picker.SelectionChanged += (_, _) => alternative.Text = (picker.SelectedItem as MeetingRun)?.Text ?? "";
        Editors.Dialog(this, "Compare transcript versions", Stack(Field(current.Label, first),
            Field("Compare with", picker), alternative), verb: "Done");
    }

    private void AddTranscript(StackPanel body, Meeting meeting, MeetingRun? run)
    {
        if (run is null) { body.Children.Add(Dim("No transcript yet.")); return; }
        if (run.Route.Service == Service.Google) body.Children.Add(Dim("Timestamps and speaker labels are model estimates."));
        var segments = run.Segments.ToArray();
        if (segments.Length == 0) { body.Children.Add(Result(run.Text)); return; }
        var speakers = segments.Select(segment => segment.Speaker).OfType<string>().Distinct().ToArray();
        if (speakers.Length > 0)
            body.Children.Add(Button("Rename speakers…", () =>
            {
                var fields = speakers.ToDictionary(id => id, id => Input(meeting.SpeakersFor(run).GetValueOrDefault(id, "")));
                if (!Editors.Dialog(this, "Rename speakers", Stack(fields.Select(pair => Field("Speaker " + pair.Key, pair.Value)).ToArray()))) return;
                foreach (var (id, field) in fields)
                    if (string.IsNullOrWhiteSpace(field.Text)) meeting.SpeakersFor(run).Remove(id); else meeting.SpeakersFor(run)[id] = field.Text.Trim();
                SaveMeeting(meeting);
            }));
        var represented = run.Parts.Count(part => part.Transcript.Segments.Length > 0);
        if (represented != run.Parts.Count) body.Children.Add(Result(run.Text));
        body.Children.Add(CopyButton("Copy with timestamps", () => Meetings.Markdown(meeting, run)));
        var list = new ListBox
        {
            ItemsSource = segments.Select(segment => new SegmentItem(segment, $"{Meetings.Time(segment.Start)}  ·  " +
                (segment.Speaker is { } id ? meeting.SpeakersFor(run).GetValueOrDefault(id, $"Speaker {id}") + "  ·  " : "") + segment.Text)).ToArray(),
            MaxHeight = 370
        };
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(SegmentItem.Label)));
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        list.ItemTemplate = new DataTemplate { VisualTree = label };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.MouseDoubleClick += (_, _) =>
        {
            if (list.SelectedItem is SegmentItem item) workspace.Safe(() => PlayMeetingAsync(meeting, item.Segment.Start));
        };
        body.Children.Add(list);
        body.Children.Add(Dim("Double-click a line to play from its timestamp."));
    }

    private sealed record SegmentItem(Segment Segment, string Label);

    private void AddAsk(StackPanel body, Meeting meeting, MeetingRun? run)
    {
        var field = Input(question, true);
        field.TextChanged += (_, _) => question = field.Text;
        body.Children.Add(Field("Question about this transcript", field));
        body.Children.Add(AsyncButton("Ask", async () =>
        {
            if (run is not { Complete: true } || string.IsNullOrWhiteSpace(field.Text))
                throw new InvalidOperationException("Choose a completed transcript and type a question.");
            await workspace.MeetingAnswerAsync(meeting, run, field.Text.Trim());
        }, "Iris"));
        if (run is { Complete: true })
        {
            var actions = workspace.Settings.Actions.Where(action => action.Matches(meeting.App)).ToArray();
            var selected = Choice(actions, actions.FirstOrDefault());
            body.Children.Add(Gap(9));
            body.Children.Add(Card(Stack(Field("Run an AI action on this transcript", selected), AsyncButton("Run action", async () =>
            {
                if (selected.SelectedItem is not AiAction action) return;
                var result = await workspace.MeetingAnswerAsync(meeting, run, action.Title, action);
                await TextDelivery.CopyAsync(result.Answer);
                workspace.SetStatus(result.CoveredThrough is { } covered
                    ? "Result copied. " + MeetingContext.CoverageNotice(covered) : "Result copied");
            }))));
        }
        var questions = meeting.Questions.Where(item => item.RunId == run?.Id).OrderByDescending(item => item.Created).ToArray();
        if (questions.Length > 0)
        {
            body.Children.Add(Button("Clear answers…", () =>
            {
                if (!Confirm(this, "Remove the saved questions and answers for this transcript?")) return;
                meeting.Questions.RemoveAll(item => item.RunId == run?.Id);
                SaveMeeting(meeting);
            }));
            foreach (var saved in questions)
            {
                var detail = Stack(Text(saved.Question, 16, "Text", FontWeights.SemiBold));
                if (saved.CoveredThrough is { } covered)
                    detail.Children.Add(Text(MeetingContext.CoverageNotice(covered), 13, "Coral"));
                detail.Children.Add(Result(saved.Answer));
                var times = MeetingContext.Timestamps(saved.Answer).Distinct().ToArray();
                if (times.Length > 0) detail.Children.Add(Row(times.Select(seconds =>
                    (UIElement)AsyncButton(Meetings.Time(seconds), () => PlayMeetingAsync(meeting, seconds))).ToArray()));
                body.Children.Add(Card(detail));
            }
        }
    }

    private void AddNotes(StackPanel body, Meeting meeting)
    {
        var notes = Input(meeting.Notes, true);
        body.Children.Add(Field("Meeting notes", notes));
        body.Children.Add(Button("Save notes", () => workspace.Safe(() =>
        {
            meeting.Notes = notes.Text;
            SaveMeeting(meeting);
            workspace.SetStatus("Meeting notes saved");
            return Task.CompletedTask;
        }), "Iris"));
        if (meeting.Bookmarks.Count == 0) return;
        body.Children.Add(Text("Bookmarks", 19, "Text", FontWeights.SemiBold));
        foreach (var bookmark in meeting.Bookmarks.OrderBy(item => item.Seconds))
            body.Children.Add(Row(AsyncButton($"{Meetings.Time(bookmark.Seconds)} · {bookmark.Title}",
                () => PlayMeetingAsync(meeting, bookmark.Seconds)), Button("Remove", () =>
                {
                    meeting.Bookmarks.Remove(bookmark);
                    SaveMeeting(meeting);
                })));
    }

    private void AddBookmark(Meeting meeting)
    {
        var label = Input();
        var seconds = Input("0");
        if (Editors.Dialog(this, "Add bookmark", Stack(Field("Label", label), Field("Time in seconds", seconds)), () =>
        {
            if (!double.TryParse(seconds.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var offset) ||
                !double.IsFinite(offset) || offset < 0 || offset > TimeSpan.FromDays(1).TotalSeconds ||
                string.IsNullOrWhiteSpace(label.Text))
                throw new InvalidOperationException("Enter a label and a valid time in seconds.");
            meeting.Bookmarks.Add(new Bookmark(offset, label.Text.Trim()));
            SaveMeeting(meeting);
            return true;
        })) workspace.SetStatus("Bookmark added");
    }

    private async Task PlayMeetingAsync(Meeting meeting, double position = 0)
    {
        var path = await workspace.Meetings.EnsureMixAsync(meeting, CancellationToken.None);
        await workspace.PlayFileAsync(path, position);
    }

    private void ShowMeetingFiles(Meeting meeting, MeetingRun? run)
    {
        var menu = new ContextMenu();
        void Item(string text, Action activate)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => activate();
            menu.Items.Add(item);
        }
        if (workspace.Meetings.HasAudio(meeting)) Item("Export original audio archive…", () => ExportAudioArchive(meeting));
        if (workspace.Meetings.HasAudio(meeting)) Item("Export conversation audio…", () => ExportMeetingAudio(meeting, () => workspace.Meetings.EnsureMixAsync(meeting, CancellationToken.None), "conversation"));
        if (File.Exists(workspace.Meetings.Mic(meeting))) Item("Export microphone audio…",
            () => ExportMeetingAudio(meeting, () => Task.FromResult(workspace.Meetings.Mic(meeting)), "microphone"));
        if (File.Exists(workspace.Meetings.SystemAudio(meeting))) Item("Export system audio…",
            () => ExportMeetingAudio(meeting, () => Task.FromResult(workspace.Meetings.SystemAudio(meeting)), "system"));
        if (File.Exists(workspace.Meetings.Imported(meeting))) Item("Export imported audio…",
            () => ExportMeetingAudio(meeting, () => Task.FromResult(workspace.Meetings.Imported(meeting)), "imported"));
        if (!string.IsNullOrWhiteSpace(workspace.Settings.NotesFolder))
            Item("Save Markdown to notes folder", () => workspace.Safe(async () =>
            {
                await workspace.ExportMeetingNoteAsync(meeting, run);
                workspace.SetStatus("Meeting saved to notes folder");
            }));
        Item("Delete meeting…", () =>
        {
            if (workspace.MeetingBusy || workspace.IsQueued(meeting)) { workspace.SetStatus("Finish or cancel processing before deleting the meeting."); return; }
            if (!Confirm(this, "Delete this meeting, its recordings, and all transcript versions?")) return;
            workspace.Safe(() =>
            {
                Directory.Delete(workspace.Meetings.Folder(meeting), true);
                workspace.MeetingItems.Remove(meeting);
                SelectMeeting(null);
                workspace.NotifyLibrary();
                return Task.CompletedTask;
            });
        });
        menu.IsOpen = true;
    }

    private void ExportMeetingAudio(Meeting meeting, Func<Task<string>> source, string track)
    {
        var save = new SaveFileDialog { FileName = $"Meeting-{meeting.Started:yyyy-MM-dd}-{track}", Filter = "WAV audio (*.wav)|*.wav", DefaultExt = ".wav" };
        if (save.ShowDialog(this) == true) workspace.Safe(async () =>
        {
            var path = await source();
            await workspace.Meetings.ExportTrackAsync(meeting, path, save.FileName, CancellationToken.None);
            workspace.SetStatus("Audio exported");
        });
    }

    private void ExportAudioArchive(Meeting meeting)
    {
        var dialog = new SaveFileDialog { FileName = $"Meeting-{meeting.Started:yyyy-MM-dd}-originals", Filter = "Audio archive (*.zip)|*.zip",
            DefaultExt = ".zip", AddExtension = true };
        if (dialog.ShowDialog(this) == true) workspace.Safe(async () =>
        {
            await workspace.Meetings.ExportOriginalAsync(meeting, dialog.FileName, CancellationToken.None);
            workspace.SetStatus("Original audio archive exported");
        });
    }

    private void SaveMeeting(Meeting meeting)
    {
        workspace.Meetings.Save(meeting);
        workspace.NotifyLibrary();
    }
}
