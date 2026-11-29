using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipScribe.Core;
using ClipScribe.UI;
using ClipScribe.Windows;
using NAudio.Wave;

namespace ClipScribe;

internal static class SelfTest
{
    internal static int Run(string report, bool dpapiOnly = false)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(report))!;
        Directory.CreateDirectory(directory);
        var files = new LocalFiles(Path.Combine(directory, "data-" + Guid.NewGuid().ToString("N")));
        try
        {
            if (dpapiOnly)
            {
                VerifyDpapi(files);
                File.WriteAllLines(report, ["DPAPI save, read and remove with a synthetic key: passed"]);
            }
            else
            {
                var checks = VerifyAsync(files).GetAwaiter().GetResult();
                VerifyUi(files, directory);
                File.WriteAllLines(report, [.. checks, "Meeting summary validation, title routing and transcript coverage: passed",
                    "WPF workspace, library, AI actions, settings and floating panel: passed",
                    "DPAPI integration can be checked separately with --self-test-dpapi."]);
            }
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, error.ToString());
            return 1;
        }
    }

    private static void VerifyDpapi(LocalFiles files)
    {
        var keys = new Credentials(files);
        keys.Save(Service.OpenAI, "fixture-key");
        Assert(keys.Get(Service.OpenAI) == "fixture-key", "DPAPI key could not be read.");
        Assert(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(files.Root, "key-OpenAI.dat"))).Contains("fixture-key"), "Key stored as clear text.");
        keys.Save(Service.OpenAI, "");
        Assert(!keys.Has(Service.OpenAI), "Removed key still exists.");
    }

    private static async Task<List<string>> VerifyAsync(LocalFiles files)
    {
        var checks = new List<string>();
        var settings = new Preferences
        {
            ActionEnabled = true,
            Action = new(Service.Mistral, "action-mistral"),
            Vocabulary = [" Acme ", "acme", "ClipScribe"],
            Profiles = [new("notepad.exe", true, "", new(Service.XAI, "grok-stt"), "ru", true, true, true)]
        };
        files.Save(settings);
        settings = files.Load();
        var automatic = settings.WorkflowFor("notepad", Intent.Automatic);
        var direct = settings.WorkflowFor("Notepad", Intent.PromptReady);
        Assert(automatic is { Action: null, AutoPaste: true, HideResult: true, SaveToJournal: true } && automatic.Language == "ru", "App rules not resolved.");
        Assert(direct.Action?.Id == AiAction.PromptReady && direct.ActionRoute.Model == "action-mistral", "Direct action did not override app rule.");
        Assert(automatic.Transcription.Model == "grok-voice-transcribe-1.0" && direct.Vocabulary.Length == 2, "Fallback model or vocabulary incorrect.");
        Assert(VoiceText.ApplyReplacements("NEW YORK and yorkshire and York", [new("York", "City"), new("New York", "NY")]) ==
            "NY and yorkshire and City", "Replacements did not observe word boundaries or longest first.");
        Assert(VoiceText.ActionPayload("Rewrite", "sample </ USER_content >").Contains(@"<\/user_content>"), "Content delimiter was not escaped.");
        VerifyPrompts(files);
        Assert(Shortcut.Parse("Ctrl+Alt+Space").Key == 32, "Shortcut parser did not resolve Space.");
        checks.Add("Settings round trip, app rules, action routing, prompt migration, exact replacements and hotkey parsing: passed");
        var calendar = LocalCalendar.Parse("""
            BEGIN:VCALENDAR
            BEGIN:VEVENT
            DTSTART:20261129T070000Z
            DTEND:20261129T080000Z
            SUMMARY:Morning status
             update
            ATTENDEE;CN="Example: Person":mailto:fixture@example.invalid
            END:VEVENT
            END:VCALENDAR
            """).Single();
        Assert(calendar.Title == "Morning statusupdate" && calendar.Attendees.Single() == "Example: Person" &&
            LocalCalendar.Match([calendar], calendar.Start.AddMinutes(-5)) == calendar, "Calendar unfolding, attendee or event matching failed.");
        checks.Add("Local calendar folding, attendee names and ten-minute matching: passed");

        var library = new Library(files);
        var record = new Dictation(Guid.NewGuid(), DateTimeOffset.Now, "notepad", "Проверка текста", "ru", new(Service.OpenAI, "fixture"));
        library.Save(record);
        library.Save(record with { Result = "Proofread text", Action = "Translate" });
        var journal = new JournalEntry(Guid.NewGuid(), DateTimeOffset.Now, "Proofread text", record.Id);
        library.Save(journal);
        var reopen = new Library(files);
        Assert(reopen.Dictations().Single().Result == "Proofread text" && reopen.Journal().Single().DictationId == record.Id,
            "Original, action result or Journal link did not persist.");
        checks.Add("SQLite dictation, AI result and Journal persistence: passed");

        using var mock = new MockProviders();
        using var providers = new ProviderClient(_ => "fixture-key", mock);
        var wav = Path.Combine(files.Cache, "recording.wav");
        MakeWav(wav, 16000, 1, 2, .12f);
        foreach (var service in Services.For(Job.Dictation))
        {
            var transcript = await providers.TranscribeAsync(new(service, ""), wav, "ru", ["Acme"], true, CancellationToken.None);
            Assert(transcript.Text == "Проверка текста", $"{service} transcription format not accepted.");
        }
        foreach (var service in Services.For(Job.Action))
        {
            var result = await providers.ActionAsync(new(service, ""), VoiceText.ActionPayload("Translate", record.Text), CancellationToken.None);
            Assert(result == "Processed text", $"{service} action result not parsed.");
        }
        Assert((await providers.CatalogAsync(Service.XAI, CancellationToken.None)).Contains("grok-voice-transcribe-2.0"), "xAI fallback model absent.");
        foreach (var service in Services.For(Job.Speech))
        {
            var audio = await providers.SpeechAsync(new(service, ""), new SpeechPreferences(BaseUrl: "https://custom.example"), "Test text", CancellationToken.None);
            Assert(audio.Data.Length > 0, $"{service} speech result not parsed.");
        }
        checks.Add("Mocked transcription for five services, AI actions for six, and read aloud for six: passed");

        var store = new Meetings(files, providers);
        var recover = store.Create();
        MakeWav(store.Mic(recover), 48000, 1, 2, .1f);
        MakeWav(store.SystemAudio(recover), 44100, 2, 2, .1f);
        var meeting = store.Load().Single();
        Assert(meeting.State == MeetingState.Recovered, "Interrupted meeting was not recovered.");
        var mix = await store.EnsureMixAsync(meeting, CancellationToken.None);
        using (var reader = new WaveFileReader(mix))
            Assert(reader.WaveFormat.SampleRate == 16000 && reader.WaveFormat.Channels == 1 &&
                Math.Abs(reader.TotalTime.TotalSeconds - 2) < .05, "Audio mix format or duration incorrect.");

        var run = await store.TranscribeAsync(meeting, null, new(Service.OpenAI, "gpt-4o-transcribe-diarize"), true, () => { }, CancellationToken.None);
        var reloaded = store.Load().Single().Runs.Single();
        Assert(run.Complete && run.Segments.Single().Speaker == "A" && reloaded.Complete, "Meeting segments or run checkpoint was lost.");
        await store.TranscribeAsync(meeting, run, run.Route, true, () => throw new InvalidOperationException("Resent a completed part."), CancellationToken.None);
        Assert(Meetings.Markdown(meeting, run).Contains("Speaker A"), "Meeting export omitted timestamps or speakers.");
        await store.ExportOriginalAsync(meeting, Path.Combine(files.Cache, "meeting.zip"), CancellationToken.None);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(Path.Combine(files.Cache, "meeting.zip")))
        {
            Assert(zip.Entries.Select(entry => entry.Name).Order().SequenceEqual(new[] { "manifest.json", "microphone.wav", "system.wav" }),
                "Audio archive included unrelated files or omitted a track.");
            using var inside = zip.GetEntry("microphone.wav")!.Open();
            Assert(System.Security.Cryptography.SHA256.HashData(inside).SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(store.Mic(meeting)))),
                "Audio archive altered the source track.");
        }
        var xaiRun = await store.TranscribeAsync(meeting, null, new(Service.XAI, ""), true, () => { }, CancellationToken.None);
        Assert(xaiRun.Segments.Single().Text == "Проверка текста", "xAI words did not group into an utterance.");
        var googleRun = await store.TranscribeAsync(meeting, null, new(Service.Google, ""), true, () => { }, CancellationToken.None);
        Assert(googleRun.Segments.Single().Start == .25, "Google timed meeting response was not decoded.");
        var longMeeting = store.Create();
        MakeWav(store.Mic(longMeeting), 16000, 1, 121, .08f);
        mock.BlockSecond = 2;
        try
        {
            await store.TranscribeAsync(longMeeting, null, new(Service.OpenAI, ""), true, () => { }, CancellationToken.None);
            throw new InvalidOperationException("Expected an interrupted two-block transcription.");
        }
        catch (ProviderException) { }
        var interrupted = longMeeting.Runs.Single();
        Assert(interrupted.Plan.Length == 2 && interrupted.Parts.Count == 1, "Failed request did not preserve completed blocks.");
        mock.BlockSecond = 0;
        var resumed = await store.TranscribeAsync(longMeeting, interrupted, interrupted.Route, true, () => { }, CancellationToken.None);
        Assert(resumed.Complete && resumed.Id != interrupted.Id && interrupted.Parts.Count == 1, "Resume did not preserve the original version.");
        var packet = LiveAudio.MixPacket(store.Mic(meeting), store.SystemAudio(meeting), .2, .4, 24000);
        Assert(packet.Length == 9600 && packet.Any(value => value != 0), "Live mix did not produce 24 kHz PCM.");
        var text = new LiveText();
        Event("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"b","transcript":"second"}""");
        Event("""{"type":"input_audio_buffer.committed","item_id":"b","previous_item_id":"a"}""");
        Event("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"a","transcript":"first"}""");
        Assert(text.Display(Service.OpenAI) == "first\n\nsecond", "Out-of-order finalized live turns lost server order.");
        void Event(string raw)
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            text.Apply(Service.OpenAI, document.RootElement);
        }
        Assert(new LiveRoute(Service.XAI).Endpoint(true).Query.Contains("filler_words=false"), "xAI live filler setting is wrong.");
        checks.Add("Live PCM mixing, out-of-order turns and xAI live configuration: passed");
        checks.Add("Two-track resampling, incomplete meeting recovery, transcript checkpoints and Markdown export: passed");
        return checks;
    }

    private static void VerifyPrompts(LocalFiles files)
    {
        Assert(new Preferences() is { SelectedAction: AiAction.PromptReady, ActionEnabled: false }, "New installations must default to Prompt-Ready, disabled.");
        var fixture = new LocalFiles(Path.Combine(files.Root, "legacy"));
        var settings = new Preferences { SelectedAction = AiAction.Translate };
        settings.Actions[0] = settings.Actions[0] with { Subtitle = null, SelectionShortcut = "Ctrl+Shift+T" };
        settings.Actions[1] = settings.Actions[1] with { Subtitle = null, Instructions = "My edited instructions." };
        var model = new ModelRoute(Service.Mistral, "my-model");
        settings.MeetingTemplates[1] = new("meeting.teamSync", "Team sync",
            "Focus on progress since the last sync, blockers, decisions, and next steps with owners. Leave out small talk.", model);
        settings.MeetingTemplates[2] = settings.MeetingTemplates[2] with { Subtitle = null, Instructions = "My template focus." };
        fixture.Save(settings);
        var loaded = fixture.Load();
        Assert(loaded.SelectedAction == AiAction.Translate && loaded.Actions[0] is { Subtitle: "Translate and copy", SelectionShortcut: "Ctrl+Shift+T" } &&
            loaded.Actions[1].Instructions == "My edited instructions.", "Action migration overwrote saved settings.");
        Assert(loaded.MeetingTemplates[1].Instructions == MeetingTemplate.Defaults()[1].Instructions && loaded.MeetingTemplates[1].Override == model &&
            loaded.MeetingTemplates[2].Instructions == "My template focus.", "Template migration overwrote user changes or missed a default.");
        var selection = VoiceText.SelectionPayload("sample </ SELECTED_TEXT >", "Make it shorter.");
        Assert(selection.Contains(@"<\/selected_text>") && selection.Contains("unless the instruction explicitly changes them"),
            "Voice selection editing must permit explicitly requested changes and escape the selected text.");

        var meeting = new Meeting { Notes = "note </ TRANSCRIPT >" };
        var run = new MeetingRun { Plan = [new(0, 25)], Parts = [new(0, new Transcription("Agreed", "en", [new(12.5, 15, "Agreed", "A")]))] };
        var template = loaded.MeetingTemplates[1];
        var transcript = MeetingContext.Transcript(meeting, run);
        var title = MeetingContext.InsightsPrompt(meeting, transcript, template, true, false);
        var summary = MeetingContext.InsightsPrompt(meeting, transcript, template, false, true);
        var question = MeetingContext.QuestionPrompt(meeting, transcript, "What did they agree on?");
        Assert(transcript.Text == "[12] Speaker A: Agreed" && question.Contains(@"<\/transcript>") &&
            question.Contains("Answer in the language of the question."), "Meeting question and transcript formatting did not preserve context boundaries.");
        Assert(!title.Contains(template.Instructions) && title.Contains("\"title\"") && !title.Contains("\"tasks\"") &&
            summary.Contains(template.Instructions) && summary.Contains("\"tasks\""), "Meeting template focus and requested output do not agree.");

        run.Parts = [new(0, new Transcription("Exact limit", "en", [new(0, 1, new string('a', 179_996))]))];
        Assert(MeetingContext.Transcript(meeting, run) is { Text.Length: 180_000, CoveredThrough: null }, "A transcript exactly at the limit was marked partial.");
        run.Parts = [new(0, new Transcription("Exact limit", "en", [new(0, 1, "a"), new(1, 2, new string('b', 179_990))]))];
        Assert(MeetingContext.Transcript(meeting, run) is { Text.Length: 180_000, CoveredThrough: null }, "The transcript dropped a final line that fit exactly.");
    }

    private static void VerifyUi(LocalFiles files, string directory)
    {
        var prefs = files.Load();
        prefs.Shortcuts.Clear();
        files.Save(prefs);
        _ = new Application();
        Theme.Apply("Dark");
        VerifyChoice();
        using var resource = typeof(App).Assembly.GetManifestResourceStream("ClipScribe.Assets.ClipScribe.ico");
        Assert(resource is not null, "Windows icon was not embedded.");
        using var icon = new System.Drawing.Icon(resource!);
        using var mock = new MockProviders();
        var workspace = new Workspace(files, new ProviderClient(_ => "fixture-key", mock));
        VerifyMeetingInsights(workspace, mock);
        var window = new WorkspaceWindow(workspace);
        foreach (var destination in new[] { "Home", "Meetings", "Dictations", "Journal", "AI actions", "Dictionary", "Settings" })
        {
            window.Navigate(destination);
            var element = (FrameworkElement)window.Content;
            var size = new Size(1130, 700);
            element.Measure(size);
            element.Arrange(new Rect(size));
            element.UpdateLayout();
            if (destination == "Home")
            {
                var frame = new RenderTargetBitmap(1130, 700, 96, 96, PixelFormats.Pbgra32);
                frame.Render(element);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(frame));
                using var output = File.Create(Path.Combine(directory, "home.png"));
                png.Save(output);
            }
        }
        foreach (var settings in new[] { "General", "Dictation", "Meetings", "Read aloud", "Models & keys", "Shortcuts", "Privacy & data", "About" })
        {
            window.OpenSettings(settings);
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(1130, 700));
            content.Arrange(new Rect(0, 0, 1130, 700));
            content.UpdateLayout();
        }
        _ = new CaptureWindow(workspace, false);
        _ = new CaptureWindow(workspace, true);
        _ = new LiveWindow(workspace);
        workspace.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void VerifyMeetingInsights(Workspace workspace, MockProviders mock)
    {
        var meeting = workspace.Meetings.Create();
        meeting.State = MeetingState.Ready;
        meeting.Title = "Existing title";
        meeting.Summary = "Existing summary";
        meeting.Decisions = ["Existing decision"];
        meeting.Tasks = [new("Completed task", Done: true)];
        meeting.Topics = [new("Existing topic", 42)];
        var shortRun = new MeetingRun { Plan = [new(0, 10)], Parts = [new(0, new Transcription("Short meeting", "en", []))] };
        var longRun = new MeetingRun
        {
            Plan = [new(0, 200)],
            Parts = [new(0, new Transcription("Long meeting", "en",
                [new(0, 120, new string('a', 179_950)), new(120, 140, "LATE_DECISION " + new string('b', 100))]))]
        };
        meeting.Runs = [shortRun, longRun];
        meeting.SummaryRun = shortRun.Id;
        workspace.Meetings.Save(meeting);

        var defaultTemplate = workspace.Settings.GetDefaultMeetingTemplate() with { Override = new(Service.Mistral, "title-fixture") };
        workspace.Settings.MeetingTemplates[0] = defaultTemplate;
        workspace.Settings.DefaultMeetingTemplate = defaultTemplate.Id;
        workspace.Settings.Summary = new(Service.OpenAI, "question-fixture");
        foreach (var invalid in new[] { "{}", """{"title":"Title without summary","gist":"Gist"}""",
            """{"summary":"   ","decisions":[" "],"tasks":[{"text":""}],"topics":[{"title":" "}]}""",
            """{"summary":"Discarded summary","tasks":[{"text":"Bad timestamp","seconds":1e400}]}""" })
        {
            mock.ActionText = invalid;
            try
            {
                workspace.WriteSummaryAsync(meeting, longRun, defaultTemplate).GetAwaiter().GetResult();
                throw new InvalidOperationException("An invalid summary response was accepted.");
            }
            catch (ProviderException) { }
            AssertOriginalSummary();
        }

        mock.ActionText = """{"summary":"Unsaved summary","decisions":[],"tasks":[],"topics":[]}""";
        var blockedPath = Path.Combine(workspace.Meetings.Folder(meeting), "meeting.json.tmp");
        Directory.CreateDirectory(blockedPath);
        try
        {
            workspace.WriteSummaryAsync(meeting, longRun, defaultTemplate).GetAwaiter().GetResult();
            throw new InvalidOperationException("Expected to fail writing the summary.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AssertOriginalSummary(); }
        finally { Directory.Delete(blockedPath); }

        mock.ActionText = """{"title":"Suggested meeting title","gist":"Suggested gist"}""";
        var suggestion = workspace.SuggestMeetingTitleAsync(meeting, longRun).GetAwaiter().GetResult();
        Assert(suggestion is { Title: "Suggested meeting title", CoveredThrough: 120 } && mock.ActionModel == "title-fixture" &&
            mock.ActionPrompt.Contains("\"title\"") && mock.ActionPrompt.Contains("main language of the transcript") &&
            !mock.ActionPrompt.Contains("language of the question") && !mock.ActionPrompt.Contains(defaultTemplate.Instructions) &&
            Reload().Title == "Existing title", "Manual title suggestion used the wrong route or prompt, or changed the title before review.");

        mock.ActionText = """{"summary":"Updated summary","decisions":[],"tasks":[{"text":"Completed task"}],"topics":[]}""";
        workspace.WriteSummaryAsync(meeting, longRun, defaultTemplate).GetAwaiter().GetResult();
        var savedSummary = Reload();
        Assert(savedSummary.Summary == "Updated summary" && savedSummary.SummaryRun == longRun.Id && savedSummary.SummaryCoveredThrough == 120 &&
            savedSummary.Tasks.Single().Done && !mock.ActionPrompt.Contains("LATE_DECISION") &&
            Meetings.Markdown(savedSummary, longRun).Contains(MeetingContext.CoverageNotice(120)), "Summary coverage or completed tasks were lost.");
        workspace.WriteSummaryAsync(meeting, shortRun, defaultTemplate).GetAwaiter().GetResult();
        Assert(Reload().SummaryCoveredThrough is null, "A complete summary kept a previous partial-coverage warning.");

        mock.ActionText = "Action result";
        var action = new AiAction("fixture", "Fixture action", "Extract the decisions.", new(Service.Mistral, "action-fixture"));
        var actionResult = workspace.MeetingAnswerAsync(meeting, longRun, action.Title, action).GetAwaiter().GetResult();
        Assert(actionResult is { Answer: "Action result", CoveredThrough: 120 } && actionResult == Reload().Questions.Single() &&
            mock.ActionModel == "action-fixture" && !mock.ActionPrompt.Contains("LATE_DECISION"), "Meeting action coverage or route was lost.");
        var questionResult = workspace.MeetingAnswerAsync(meeting, longRun, "What decisions were made?").GetAwaiter().GetResult();
        Assert(questionResult.CoveredThrough == 120 && Reload().Questions.Last() == questionResult && mock.ActionModel == "question-fixture" &&
            mock.ActionPrompt.Contains("incomplete from second 120"), "Meeting question coverage or route was lost.");

        Meeting Reload() => LocalFiles.Read<Meeting>(Path.Combine(workspace.Meetings.Folder(meeting), "meeting.json"))!;

        void AssertOriginalSummary()
        {
            foreach (var saved in new[] { meeting, Reload() })
                Assert(saved.Summary == "Existing summary" && saved.Decisions.SequenceEqual(["Existing decision"]) &&
                    saved.Tasks.Single() is { Text: "Completed task", Done: true } && saved.Topics.Single().Title == "Existing topic" &&
                    saved.SummaryRun == shortRun.Id && saved.SummaryCoveredThrough is null, "An unsuccessful update changed the existing summary.");
        }
    }

    private static void VerifyChoice()
    {
        var picker = new ModelPicker("Model");
        picker.SetModels(["catalog-model"], "existing-custom-model");
        var combo = (ComboBox)((StackPanel)picker.View.Children[0]).Children[1];
        var customField = (StackPanel)picker.View.Children[1];
        Assert(picker.Value == "existing-custom-model" && customField.Visibility == Visibility.Visible, "Existing custom model ID was lost.");
        combo.SelectedIndex = 0;
        Assert(picker.Value == "catalog-model" && customField.Visibility == Visibility.Collapsed, "Catalog model selection was not applied.");
        using var source = new HwndSource(new HwndSourceParameters("ClipScribe control test", 240, 140)
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP without WS_VISIBLE
            PositionX = -32000, PositionY = -32000
        });
        source.RootVisual = picker.View;
        picker.View.Measure(new Size(240, 140));
        picker.View.Arrange(new Rect(0, 0, 240, 140));
        var y = combo.ActualHeight / 2;
        foreach (var x in new[] { 4, combo.ActualWidth / 2, combo.ActualWidth - 4 })
        {
            var target = combo.InputHitTest(new Point(x, y)) as DependencyObject;
            while (target is not null && target is not ToggleButton) target = VisualTreeHelper.GetParent(target);
            Assert(target is ToggleButton, $"The dropdown does not respond at x={x} of {combo.ActualWidth}.");
        }
        combo.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        var toggle = (ToggleButton)combo.Template.FindName("Toggle", combo);
        var popup = (Popup)combo.Template.FindName("PART_Popup", combo);
        try
        {
            toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            Assert(combo.IsDropDownOpen && popup.IsOpen, "The dropdown surface did not open the list.");
        }
        finally { combo.IsDropDownOpen = false; }
    }

    private static void MakeWav(string path, int rate, int channels, int seconds, float amplitude)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
        var samples = Enumerable.Range(0, rate * channels)
            .Select(index => (float)Math.Sin(index / channels * Math.PI * 2 * 330 / rate) * amplitude).ToArray();
        for (var second = 0; second < seconds; second++) writer.WriteSamples(samples, 0, samples.Length);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MockProviders : HttpMessageHandler
    {
        public int BlockSecond { get; set; }
        public string ActionText { get; set; } = "Processed text";
        public string ActionModel { get; private set; } = "";
        public string ActionPrompt { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var host = request.RequestUri.Host;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (request.Method == HttpMethod.Delete) return Json("{}");
            if (path == "/upload/v1beta/files")
            {
                var start = Json("{}");
                start.Headers.Add("X-Goog-Upload-URL", "https://generativelanguage.googleapis.com/synthetic-upload");
                return start;
            }
            if (path == "/synthetic-upload")
                return Json("""{"file":{"name":"files/fixture","uri":"https://generativelanguage.googleapis.com/v1beta/files/fixture","state":"ACTIVE"}}""");
            if (path.EndsWith(":generateContent"))
            {
                var generated = body.Contains("inlineData")
                    ? """{"text":"Проверка текста","segments":[{"start":0.25,"end":1.1,"text":"Проверка текста","speaker":"A"}]}"""
                    : body.Contains("file_data") ? """{"transcript":"Проверка текста","sourceLanguage":"ru"}""" : "Processed text";
                return Json(System.Text.Json.JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { finishReason = "STOP", content = new { parts = new[] { new { text = generated } } } } }
                }));
            }
            if (path.EndsWith("/stt") || path.EndsWith("/audio/transcriptions"))
            {
                if (host == "api.x.ai")
                    Assert(body.IndexOf("filler_words", StringComparison.Ordinal) < body.IndexOf("filename", StringComparison.Ordinal) &&
                        body.Contains("grok-voice-transcribe-1.0") && (body.Contains("keyterm") || body.Contains("diarize")), "xAI options must precede file.");
                if (host == "openrouter.ai") Assert(body.Contains("input_audio"), "OpenRouter needs base64 input_audio.");
                if (host == "api.x.ai" && body.Contains("diarize"))
                    return Json("""{"text":"Проверка текста","words":[{"start":0.25,"end":0.6,"text":"Проверка","speaker_id":0},{"start":0.7,"end":1.1,"text":"текста","speaker_id":0}]}""");
                if (BlockSecond > 0 && --BlockSecond == 0) return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return Json("""{"text":"Проверка текста","language":"ru","segments":[{"start":0.25,"end":1.1,"text":"Проверка текста","speaker":"A"}]}""");
            }
            if (path.EndsWith("/responses") || path.EndsWith("/chat/completions"))
            {
                using var requestJson = System.Text.Json.JsonDocument.Parse(body);
                var requestData = requestJson.RootElement;
                ActionModel = requestData.GetProperty("model").GetString()!;
                if (path.EndsWith("/responses"))
                {
                    ActionPrompt = requestData.GetProperty("input").GetString()!;
                    return Json(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        output = new[] { new { content = new[] { new { type = "output_text", text = ActionText } } } }
                    }));
                }
                ActionPrompt = requestData.GetProperty("messages")[0].GetProperty("content").GetString()!;
                return Json(System.Text.Json.JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = new[] { new { type = "thinking", text = "Private reasoning" }, new { type = "text", text = ActionText } } } } }
                }));
            }
            if (path.EndsWith("/messages"))
                return Json("""{"content":[{"type":"thinking","text":"Private reasoning"},{"type":"text","text":"Processed text"}]}""");
            if (path.EndsWith("/models") || path.EndsWith("/language-models"))
                return Json("""{"data":[{"id":"grok-4.3"}]}""");
            if (path.EndsWith("/interactions"))
                return Json("""{"steps":[{"type":"model_output","content":[{"type":"audio","data":"AAAAAA==","sample_rate":24000,"channels":1}]}]}""");
            if (path.EndsWith("/speech") || path.EndsWith("/tts") || path.Contains("/text-to-speech/"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x49, 0x44, 0x33]) };
            throw new InvalidOperationException($"Unexpected fixture endpoint {host}{path}.");
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
