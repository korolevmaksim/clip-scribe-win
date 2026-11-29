using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ClipScribe.Core;
using ClipScribe.Windows;
using Microsoft.Win32;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal sealed partial class WorkspaceWindow
{
    private UIElement SettingsPage() => settingsPage switch
    {
        "Dictation" => DictationSettings(),
        "Meetings" => MeetingSettings(),
        "Read aloud" => SpeechSettings(),
        "Models & keys" => ModelsSettings(),
        "Shortcuts" => ShortcutSettings(),
        "Privacy & data" => PrivacySettings(),
        "About" => Scroll(Body("About ClipScribe", "ClipScribe for Windows · voice workspace")),
        _ => GeneralSettings()
    };

    private UIElement GeneralSettings()
    {
        var settings = workspace.Settings;
        var appearance = Choice(new[] { "System", "Light", "Dark" }, settings.Appearance);
        var launch = Check("Launch in the tray when I sign in", settings.LaunchAtLogin);
        var body = Body("General");
        body.Children.Add(Card(Stack(Field("Appearance", appearance), launch, Button("Save changes", () => workspace.Safe(() =>
        {
            var enabled = launch.IsChecked == true;
            if (settings.LaunchAtLogin != enabled)
            {
                using var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)
                    ?? throw new InvalidOperationException("Windows startup settings could not be opened.");
                if (enabled) startup.SetValue("ClipScribe", $"\"{Environment.ProcessPath}\" --tray");
                else startup.DeleteValue("ClipScribe", false);
            }
            settings.Appearance = appearance.SelectedItem as string ?? "System";
            settings.LaunchAtLogin = enabled;
            SaveChanges();
            return Task.CompletedTask;
        }), "Iris"))));
        return Scroll(body);
    }

    private UIElement DictationSettings()
    {
        var settings = workspace.Settings;
        var language = Input(settings.Language);
        IReadOnlyList<AudioDevice> devices;
        try { devices = AudioCapture.Microphones(); }
        catch (Exception) { devices = [new("", "Windows default")]; }
        if (devices.All(device => device.Id != settings.MicrophoneId))
            devices = [.. devices, new(settings.MicrophoneId, "Saved microphone · unavailable")];
        var mic = Choice(devices, devices.First(device => device.Id == settings.MicrophoneId));
        var hold = Check("Hold to talk · quick tap keeps recording", settings.HoldToTalk);
        var autoPaste = Check("Paste into the original text field", settings.AutoPaste);
        var keepClipboard = Check("Keep what I had copied", settings.KeepClipboard);
        var clipboardHistory = Check("Show auto-pasted text in clipboard history", settings.ShowInClipboardHistory);
        var hide = Check("Hide the result panel when finished", settings.HideResult);
        var retained = Check("Keep successful recordings", settings.KeepAudio);
        var enabled = Check("Run the default AI action after dictation", settings.ActionEnabled);
        var actions = Choice(settings.Actions, settings.Actions.FirstOrDefault(action => action.Id == settings.SelectedAction) ?? settings.Actions.FirstOrDefault());
        var body = Body("Dictation");
        body.Children.Add(Card(Stack(Field("Microphone", mic), Field("Language hint · optional ISO code, such as en or ru", language),
            hold, autoPaste, keepClipboard, clipboardHistory, hide, retained, enabled, Field("Default AI action", actions),
            Row(Button("Save changes", () =>
            {
                settings.MicrophoneId = ((AudioDevice?)mic.SelectedItem)?.Id ?? "";
                settings.Language = language.Text.Trim();
                settings.HoldToTalk = hold.IsChecked == true;
                settings.AutoPaste = autoPaste.IsChecked == true;
                settings.KeepClipboard = keepClipboard.IsChecked == true;
                settings.ShowInClipboardHistory = clipboardHistory.IsChecked == true;
                settings.HideResult = hide.IsChecked == true;
                settings.KeepAudio = retained.IsChecked == true;
                settings.ActionEnabled = enabled.IsChecked == true;
                if (actions.SelectedItem is AiAction selected) settings.SelectedAction = selected.Id;
                workspace.Safe(() => { SaveChanges(); return Task.CompletedTask; });
            }, "Iris"), Button("Models & keys", () => OpenSettings("Models & keys"))))));
        body.Children.Add(Text("Per-app rules", 19, "Text", FontWeights.SemiBold));
        body.Children.Add(Gap(8));
        foreach (var profile in settings.Profiles)
            body.Children.Add(Card(Stack(Text(profile.Application, 16, "Text", FontWeights.SemiBold), Dim(profile.Enabled ? "Enabled" : "Disabled"),
                Row(Button("Edit", () => EditProfile(profile)), Button("Remove", () => workspace.Safe(() =>
                {
                    settings.Profiles.Remove(profile);
                    SaveChanges(refresh: true);
                    return Task.CompletedTask;
                }))))));
        body.Children.Add(Button("Add app rule", () => EditProfile(null)));
        return Scroll(body);
    }

    private void EditProfile(AppProfile? existing)
    {
        var settings = workspace.Settings;
        var name = Input(existing?.Application ?? "");
        var enabled = Check("Enable this rule", existing?.Enabled ?? true);
        var models = Check("Override the dictation route", existing?.Route is not null);
        var editor = new RouteEditor(workspace, Job.Dictation, existing?.Route ?? settings.Dictation);
        editor.View.Visibility = models.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        models.Checked += (_, _) => editor.View.Visibility = Visibility.Visible;
        models.Unchecked += (_, _) => editor.View.Visibility = Visibility.Collapsed;
        var available = new[] { new ActionChoice(null, "Use default"), new ActionChoice("", "Plain dictation") }
            .Concat(settings.Actions.Select(action => new ActionChoice(action.Id, action.Title))).ToArray();
        var actions = Choice(available, available.FirstOrDefault(choice => choice.Id == existing?.ActionId) ?? available[0]);
        var overrideLang = Check("Override language hint", existing?.Language is not null);
        var language = Input(existing?.Language ?? "");
        var copyModes = new[] { "Use default", "Yes", "No" };
        static string Mode(bool? value) => value is null ? "Use default" : value.Value ? "Yes" : "No";
        static bool? Bool(ComboBox choice) => choice.SelectedIndex == 0 ? null : choice.SelectedIndex == 1;
        var paste = Choice(copyModes, Mode(existing?.AutoPaste));
        var hide = Choice(copyModes, Mode(existing?.HideResult));
        var journal = Check("Save results to Journal", existing?.SaveToJournal ?? false);
        var body = Stack(Field("Windows process name, e.g. notepad.exe", name), enabled, Field("AI action", actions),
            models, editor.View, overrideLang, Field("Language hint · empty means automatic", language),
            Field("Auto-paste", paste), Field("Hide result panel", hide), journal);
        if (Editors.Dialog(this, existing is null ? "Add app rule" : "Edit app rule", body, () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new InvalidOperationException("Enter the application process name.");
            var item = new AppProfile(name.Text.Trim(), enabled.IsChecked == true, (actions.SelectedItem as ActionChoice)?.Id,
                models.IsChecked == true ? editor.Read() : null, overrideLang.IsChecked == true ? language.Text.Trim() : null,
                Bool(paste), Bool(hide), journal.IsChecked == true);
            if (existing is null) settings.Profiles.Add(item); else settings.Profiles[settings.Profiles.IndexOf(existing)] = item;
            return true;
        })) workspace.Safe(() => { SaveChanges(refresh: true); return Task.CompletedTask; });
    }

    private UIElement MeetingSettings()
    {
        var settings = workspace.Settings;
        var suggest = Check("Suggest recording when a configured app opens an audio session", settings.SuggestMeetings);
        var apps = Input(settings.MeetingApps);
        var callFilter = Choice(new[] { "Only listed apps", "All except listed apps" }, settings.OnlyListedCalls ? "Only listed apps" : "All except listed apps");
        var scoped = Check("Capture only audio from the linked app", settings.CaptureCallAudioOnly);
        var calendar = Input(settings.CalendarFile);
        var browseCalendar = Button("Choose calendar file…", () =>
        {
            var open = new OpenFileDialog { Filter = "iCalendar (*.ics)|*.ics" };
            if (open.ShowDialog(this) == true) calendar.Text = open.FileName;
        });
        var micOnly = Check("Record microphone only", settings.MicrophoneOnly);
        var liveOn = Check("Start live text with new meetings", settings.AutoStartLive);
        var autoStop = Check("Stop a linked recording after the app's audio becomes inactive", settings.AutoStopMeetings);
        var autoTranscribe = Check("Transcribe automatically after saving a recording", settings.AutoTranscribeMeeting);
        var autoName = Check("Name untitled meetings from their transcript", settings.AutoNameMeeting);
        var autoSummary = Check("Write a summary after transcription", settings.AutoSummarizeMeeting);
        var context = Choice(new[] { 2, 5, 10 }, settings.MeetingTranscription.Minutes);
        var separate = Check("Transcribe microphone and system tracks separately", settings.MeetingTranscription.SeparateTracks);
        var notesFolder = Input(settings.NotesFolder);
        var body = Body("Meetings");
        body.Children.Add(Card(Stack(Text("Before recording", 17, "Text", FontWeights.SemiBold), Gap(8), suggest, Field("Call detection filter", callFilter), Field("App process names", apps),
            Field("Read-only local calendar file · optional", calendar), browseCalendar)));
        body.Children.Add(Card(Stack(Text("During recording", 17, "Text", FontWeights.SemiBold), Gap(8), micOnly, scoped, autoStop, liveOn,
            Dim("Live text streams meeting audio to its configured service. Local recording is saved separately."))));
        body.Children.Add(Card(Stack(Text("After recording", 17, "Text", FontWeights.SemiBold), Gap(8), autoTranscribe, autoName, autoSummary,
            Field("Transcript context in minutes", context), separate,
            Field("Notes folder · optional", notesFolder), Row(Button("Save changes", () => workspace.Safe(() =>
            {
                settings.SuggestMeetings = suggest.IsChecked == true;
                settings.MeetingApps = apps.Text.Trim();
                settings.OnlyListedCalls = callFilter.SelectedIndex == 0;
                settings.CaptureCallAudioOnly = scoped.IsChecked == true;
                settings.CalendarFile = calendar.Text.Trim();
                settings.MicrophoneOnly = micOnly.IsChecked == true;
                settings.AutoStopMeetings = autoStop.IsChecked == true;
                settings.AutoStartLive = liveOn.IsChecked == true;
                settings.AutoTranscribeMeeting = autoTranscribe.IsChecked == true;
                settings.AutoNameMeeting = autoName.IsChecked == true;
                settings.AutoSummarizeMeeting = autoSummary.IsChecked == true;
                settings.MeetingTranscription = new MeetingOptions(context.SelectedItem is int minutes ? minutes : 5, separate.IsChecked == true);
                settings.NotesFolder = notesFolder.Text.Trim();
                SaveChanges();
                return Task.CompletedTask;
            }), "Iris"), Button("Models & keys", () => OpenSettings("Models & keys"))))));
        return Scroll(body);
    }

    private UIElement SpeechSettings()
    {
        var settings = workspace.Settings;
        var speech = settings.ReadAloud;
        var voice = Input(speech.Voice);
        var language = Input(speech.Language);
        var style = Input(speech.Style, true);
        var speed = Input(speech.Speed.ToString(CultureInfo.InvariantCulture));
        var timeout = Input(speech.TimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        var size = Input(speech.ChunkSize.ToString(CultureInfo.InvariantCulture));
        var prefetch = Check("Prepare the next part during playback", speech.Prefetch);
        var markdown = Check("Read Markdown as plain text", speech.StripMarkdown);
        var endpoint = Input(speech.BaseUrl);
        var path = Input(speech.SpeechPath);
        var body = Body("Read aloud");
        body.Children.Add(Card(Stack(Field("Voice ID · default " + settings.Speech.Service.DefaultVoice(), voice),
            Field("Language hint · optional", language), Field("Reading style", style), Field("Playback speed · 0.5 to 2", speed),
            Field("Characters per part · 100 to 3000", size), Field("Request timeout in seconds · 10 to 900", timeout),
            prefetch, markdown, Field("Custom service base URL", endpoint), Field("Custom speech endpoint path", path),
            Row(Button("Save changes", () => workspace.Safe(() =>
            {
                if (!double.TryParse(speed.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ||
                    !double.IsFinite(rate) || rate is < .5 or > 2 || !int.TryParse(size.Text, out var limit) || limit is < 100 or > 3000 ||
                    !int.TryParse(timeout.Text, out var seconds) || seconds is < 10 or > 900)
                    throw new InvalidOperationException("Check the ranges for speed, part size and timeout.");
                settings.ReadAloud = new SpeechPreferences(voice.Text.Trim(), language.Text.Trim(), style.Text, rate, limit,
                    seconds, prefetch.IsChecked == true, markdown.IsChecked == true, endpoint.Text.Trim(), path.Text.Trim());
                SaveChanges();
                return Task.CompletedTask;
            }), "Iris"), Button("Models & keys", () => OpenSettings("Models & keys"))))));
        return Scroll(body);
    }

    private UIElement ModelsSettings()
    {
        var settings = workspace.Settings;
        var body = Body("Models & keys");
        foreach (var (job, label) in new[]
        {
            (Job.Dictation, "Dictation"), (Job.Action, "AI actions"), (Job.Meeting, "Meeting transcript"),
            (Job.Summary, "Titles & summaries"), (Job.Speech, "Read aloud")
        })
        {
            var route = settings.For(job);
            var line = Stack(Text(label, 16, "Text", FontWeights.SemiBold),
                Dim((job == Job.Summary && settings.Summary is null ? "Follows AI actions · " : "") + route));
            var change = Button("Change…", () =>
            {
                var result = RouteEditor.Edit(this, workspace, job, route, "Model for " + label);
                if (result is null) return;
                workspace.Safe(() => { SetRoute(job, result); SaveChanges(refresh: true); return Task.CompletedTask; });
            });
            if (job == Job.Summary && settings.Summary is not null)
                line.Children.Add(Row(change, Button("Follow AI actions", () => workspace.Safe(() =>
                {
                    settings.Summary = null;
                    SaveChanges(refresh: true);
                    return Task.CompletedTask;
                }))));
            else line.Children.Add(change);
            body.Children.Add(Card(line));
        }

        body.Children.Add(Card(Stack(Text("Live captions", 16, "Text", FontWeights.SemiBold),
            Dim($"{settings.Live.Service.Name()} · {settings.Live.ModelId}"), Button("Change…", EditLiveRoute))));
        body.Children.Add(Text("Service credentials", 19, "Text", FontWeights.SemiBold));
        body.Children.Add(Gap(8));
        foreach (var service in Enum.GetValues<Service>())
        {
            var connected = workspace.Keys.Has(service);
            var catalog = settings.Catalogs.GetValueOrDefault(service.ToString(), []);
            var controls = Row(Button(connected ? "Replace key…" : "Connect…", () => EditKey(service)));
            if (connected && service is not (Service.Custom or Service.ElevenLabs))
                controls.Children.Add(AsyncButton("Refresh models", async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    settings.Catalogs[service.ToString()] = await workspace.Providers.CatalogAsync(service, timeout.Token);
                    workspace.SaveSettings();
                    workspace.SetStatus($"Verified {service.Name()} and refreshed {settings.Catalogs[service.ToString()].Length} models.");
                    RefreshPage();
                }));
            if (connected)
                controls.Children.Add(Button("Remove key", () => workspace.Safe(() =>
                {
                    if (Confirm(this, $"Remove the saved {service.Name()} key?"))
                    {
                        workspace.SaveKey(service, "");
                        RefreshPage();
                    }
                    return Task.CompletedTask;
                })));
            body.Children.Add(Card(Stack(Text(service.Name(), 16, "Text", FontWeights.SemiBold),
                Dim(connected ? $"Key saved{(catalog.Length > 0 ? $" · {catalog.Length} models" : "")}" : "No key saved"), Gap(6), controls)));
        }
        var fillers = Check("Remove xAI filler words", settings.RemoveFillerWords);
        fillers.Checked += (_, _) => SaveFillers(true);
        fillers.Unchecked += (_, _) => SaveFillers(false);
        body.Children.Add(fillers);
        return Scroll(body);
    }

    private void EditLiveRoute()
    {
        var settings = workspace.Settings;
        var options = LiveRoute.Services.Select(service => new LiveService(service)).ToArray();
        var choice = Choice(options, options.FirstOrDefault(item => item.Service == settings.Live.Service) ?? options[0]);
        var model = new ModelPicker("Model");
        void Models(string selected)
        {
            var service = ((LiveService)choice.SelectedItem).Service;
            var fallback = LiveRoute.DefaultModel(service);
            model.SetModels(service == Service.XAI ? [fallback, "grok-voice-transcribe-1.0"] : [fallback],
                selected.Length == 0 ? fallback : selected);
        }
        choice.SelectionChanged += (_, _) => Models("");
        Models(settings.Live.ModelId);
        if (Editors.Dialog(this, "Live captions model", Stack(Field("Service", choice), model.View)))
            workspace.Safe(() =>
            {
                settings.Live = new LiveRoute(((LiveService)choice.SelectedItem).Service, model.Value);
                SaveChanges(refresh: true);
                return Task.CompletedTask;
            });
    }

    private sealed record LiveService(Service Service) { public override string ToString() => Service.Name(); }

    private void SaveFillers(bool enabled) => workspace.Safe(() =>
    {
        workspace.Settings.RemoveFillerWords = enabled;
        SaveChanges();
        return Task.CompletedTask;
    });

    private void SetRoute(Job job, ModelRoute route)
    {
        var settings = workspace.Settings;
        settings.Remember(job, settings.For(job));
        settings.Remember(job, route);
        switch (job)
        {
            case Job.Dictation: settings.Dictation = route; break;
            case Job.Action: settings.Action = route; break;
            case Job.Meeting: settings.Meeting = route; break;
            case Job.Summary: settings.Summary = route; break;
            case Job.Speech:
                if (settings.Speech.Service != route.Service) settings.ReadAloud = settings.ReadAloud with { Voice = "" };
                settings.Speech = route;
                break;
        }
    }

    private void EditKey(Service service)
    {
        var password = new PasswordBox { MinHeight = 31, Padding = new Thickness(6) };
        if (Editors.Dialog(this, $"Connect {service.Name()}", Field("API key", password), () =>
        {
            if (string.IsNullOrWhiteSpace(password.Password)) throw new InvalidOperationException("Enter the service key.");
            workspace.SaveKey(service, password.Password);
            password.Clear();
            return true;
        }, "Save key")) RefreshPage();
    }

    private UIElement ShortcutSettings()
    {
        var settings = workspace.Settings;
        var body = Body("Shortcuts", "Enter key names such as Ctrl+Alt+Space, Ctrl+Shift+R or F9. Clear a field to disable its shortcut.");
        var fields = new Dictionary<Intent, TextBox>();
        foreach (var (intent, label) in new[]
        {
            (Intent.Automatic, "Dictate"), (Intent.Plain, "Plain dictation"), (Intent.Translate, "Translate"),
            (Intent.PromptReady, "Prompt-Ready"), (Intent.SelectedAction, "Run selected AI action"), (Intent.EditSelection, "Edit selection by voice"),
            (Intent.ToggleAction, "Toggle default AI action"), (Intent.Speak, "Speak selection"), (Intent.StopSpeech, "Stop speaking")
        })
        {
            var field = Input(settings.Shortcuts.GetValueOrDefault(intent, ""));
            fields.Add(intent, field);
            body.Children.Add(Field(label, field));
        }
        body.Children.Add(Button("Save shortcuts", () => workspace.Safe(() =>
        {
            settings.Shortcuts = fields.ToDictionary(item => item.Key, item => item.Value.Text.Trim());
            try { workspace.SaveSettings(shortcutsChanged: true); }
            catch { RefreshPage(); throw; }
            workspace.SetStatus("Shortcuts saved");
            RefreshPage();
            return Task.CompletedTask;
        }), "Iris"));
        body.Children.Add(Dim("Escape cancels dictation while recording or processing. Selection shortcuts for individual actions are configured in AI actions."));
        return Scroll(body);
    }

    private UIElement PrivacySettings()
    {
        var body = Body("Privacy & data");
        body.Children.Add(Card(Stack(Text("Local storage", 17, "Text", FontWeights.SemiBold), Dim(workspace.Files.Root), Gap(8),
            Dim("Recordings and history are stored here. Cloud services receive data when you start transcription, an AI action, or speech playback."))));
        body.Children.Add(Card(Stack(Text("Windows permissions", 17, "Text", FontWeights.SemiBold), Gap(8),
            Button("Open microphone privacy settings", () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true })))));
        body.Children.Add(Card(Stack(Text("Clear local history", 17, "Text", FontWeights.SemiBold), Gap(8),
            Row(Button("Clear dictations…", () =>
            {
                if (!Confirm(this, "Delete all dictations and their retained audio?")) return;
                workspace.Safe(() =>
                {
                    foreach (var record in workspace.Library.Dictations()) DeleteDictation(record);
                    workspace.NotifyLibrary();
                    workspace.SetStatus("Dictation history cleared");
                    return Task.CompletedTask;
                });
            }), Button("Clear Journal…", () =>
            {
                if (!Confirm(this, "Delete all Journal entries?")) return;
                workspace.Safe(() =>
                {
                    foreach (var entry in workspace.Library.Journal()) workspace.Library.Delete(entry);
                    workspace.NotifyLibrary();
                    workspace.SetStatus("Journal cleared");
                    return Task.CompletedTask;
                });
            })))));
        return Scroll(body);
    }

    private void SaveChanges(bool refresh = false)
    {
        workspace.SaveSettings();
        workspace.SetStatus("Settings saved");
        if (refresh) RefreshPage();
    }

    private sealed record ActionChoice(string? Id, string Title) { public override string ToString() => Title; }
}
