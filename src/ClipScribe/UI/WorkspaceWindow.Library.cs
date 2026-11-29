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
    private UIElement DictationsPage()
    {
        var items = workspace.Library.Dictations();
        return LibrarySection("Dictations", "Search dictations", items, record => record.Id, record => record.ListLabel,
            record => record.Text + "\n" + record.Result + "\n" + record.App,
            dictationSearch, value => dictationSearch = value, dictationId, id => dictationId = id, DictationDetail,
            "Dictate from the tray or use your global shortcut. Your transcripts appear here.");
    }

    private UIElement DictationDetail(Dictation record)
    {
        var body = Body("Dictation", $"{record.Created.ToLocalTime():f}  ·  {record.App}  ·  {record.Transcription}");
        var actions = Choice(workspace.Settings.Actions.Where(action => action.Matches(record.App)),
            workspace.Settings.Actions.FirstOrDefault(action => action.Id == workspace.Settings.SelectedAction && action.Matches(record.App)));
        if (actions.SelectedIndex < 0) actions.SelectedIndex = 0;
        var actionRow = Row(CopyButton("Copy transcript", () => record.Text), Button("Save to Journal", () =>
        {
            workspace.Library.Save(new JournalEntry(Guid.NewGuid(), DateTimeOffset.Now, record.Result ?? record.Text, record.Id));
            workspace.NotifyLibrary();
            workspace.SetStatus("Saved to Journal");
        }));
        if (record.AudioPath is { } path && File.Exists(path))
            actionRow.Children.Add(AsyncButton("Play recording", () => workspace.PlayFileAsync(path)));
        actionRow.Children.Add(Button("Read aloud", () => workspace.Safe(() => workspace.SpeakAsync(record.Result ?? record.Text))));
        actionRow.Children.Add(Button("Delete…", () =>
        {
            if (!Confirm(this, "Delete this dictation and any retained audio?")) return;
            workspace.Safe(() =>
            {
                DeleteDictation(record);
                dictationId = null;
                workspace.NotifyLibrary();
                return Task.CompletedTask;
            });
        }));
        body.Children.Add(actionRow);
        body.Children.Add(Gap(8));
        body.Children.Add(Result(record.Text));
        if (record.Result is { } answer)
        {
            body.Children.Add(Gap(12));
            body.Children.Add(Text(record.Action ?? "AI result", 18, "Iris", FontWeights.SemiBold));
            if (record.ActionRoute is not null) body.Children.Add(Dim(record.ActionRoute.ToString()));
            body.Children.Add(Result(answer));
            body.Children.Add(CopyButton("Copy AI result", () => answer));
        }
        body.Children.Add(Gap(9));
        body.Children.Add(Card(Stack(Field("AI action", actions), AsyncButton("Run action", async () =>
        {
            if (actions.SelectedItem is not AiAction action) return;
            workspace.SetStatus($"Running {action.Title}…");
            try
            {
                var processed = await workspace.RunActionAsync(record, action);
                await TextDelivery.CopyAsync(processed.Result!);
                workspace.SetStatus($"{action.Title} completed · result copied");
            }
            catch { workspace.SetStatus("The AI action failed. The transcript is saved."); throw; }
        }, "Iris"))));
        return Scroll(body);
    }

    private void DeleteDictation(Dictation record) => workspace.DeleteDictation(record);

    private UIElement JournalPage()
    {
        var entries = workspace.Library.Journal();
        var panel = LibrarySection("Journal", "Search Journal", entries, entry => entry.Id, entry => entry.ListLabel,
            entry => entry.Text, journalSearch, value => journalSearch = value, journalId, id => journalId = id, JournalDetail,
            "Save a dictation to Journal or add a note.");
        var container = new DockPanel();
        var actions = Row(Button("New note", () => EditJournal(null), "Iris"));
        actions.Margin = new Thickness(24, 14, 12, 0);
        DockPanel.SetDock(actions, Dock.Top);
        container.Children.Add(actions);
        container.Children.Add(panel);
        return container;
    }

    private UIElement JournalDetail(JournalEntry entry)
    {
        var row = Row(CopyButton("Copy", () => entry.Text), Button("Edit", () => EditJournal(entry)),
            Button("Export day…", () =>
            {
                var day = entry.Created.ToLocalTime().Date;
                var records = workspace.Library.Journal().Where(note => note.Created.ToLocalTime().Date == day).OrderBy(note => note.Created);
                var markdown = "# Journal · " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\n\n" +
                    string.Join("\n\n", records.Select(note => $"## {note.Created.ToLocalTime():t}\n\n{note.Text}"));
                ExportText("Journal-" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), markdown);
            }), Button("Delete…", () =>
            {
                if (!Confirm(this, "Delete this Journal entry?")) return;
                workspace.Library.Delete(entry);
                journalId = null;
                workspace.NotifyLibrary();
            }));
        if (entry.DictationId is { } sourceId && workspace.Library.Dictations().Any(record => record.Id == sourceId))
            row.Children.Add(Button("Open dictation", () => { dictationId = sourceId; Navigate("Dictations"); }));
        var body = Body("Journal entry", entry.Created.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        body.Children.Add(row);
        body.Children.Add(Result(entry.Text));
        return Scroll(body);
    }

    private void EditJournal(JournalEntry? entry)
    {
        var field = Input(entry?.Text ?? "", true);
        if (!Editors.Dialog(this, entry is null ? "New Journal note" : "Edit Journal note", Field("Note", field),
            () => !string.IsNullOrWhiteSpace(field.Text))) return;
        workspace.Safe(() =>
        {
            var saved = entry is null ? new JournalEntry(Guid.NewGuid(), DateTimeOffset.Now, field.Text.Trim()) : entry with { Text = field.Text.Trim() };
            workspace.Library.Save(saved);
            journalId = saved.Id;
            workspace.NotifyLibrary();
            return Task.CompletedTask;
        });
    }

    private UIElement ActionsPage()
    {
        var settings = workspace.Settings;
        var body = Body("AI actions", action: Button("New AI action", () => EditAction(null), "Iris"));
        var enabled = Check("Run the default AI action after dictation", settings.ActionEnabled);
        enabled.Checked += (_, _) => SetEnabled(true);
        enabled.Unchecked += (_, _) => SetEnabled(false);
        void SetEnabled(bool value) => workspace.Safe(() =>
        {
            settings.ActionEnabled = value;
            SaveChanges();
            return Task.CompletedTask;
        });
        body.Children.Add(enabled);
        foreach (var action in settings.Actions)
        {
            var route = (action.Override ?? settings.Action).Resolve(Job.Action);
            var detail = Stack(Text(action.Title, 18, "Text", FontWeights.SemiBold));
            if (!string.IsNullOrWhiteSpace(action.Subtitle)) detail.Children.Add(Dim(action.Subtitle));
            detail.Children.Add(Dim((settings.SelectedAction == action.Id ? "Default action · " : "") +
                (action.Override is null ? "Follows default model · " : "") + route));
            detail.Children.Add(Gap(6));
            detail.Children.Add(Text(action.Instructions));
            detail.Children.Add(Gap(8));
            if (!string.IsNullOrWhiteSpace(action.SelectionShortcut)) detail.Children.Add(Dim("Run on selection · " + action.SelectionShortcut));
            if (!string.IsNullOrWhiteSpace(action.OnlyInApps)) detail.Children.Add(Dim("Only in " + action.OnlyInApps));
            var buttons = Row(Button("Edit…", () => EditAction(action)));
            if (settings.SelectedAction != action.Id)
                buttons.Children.Add(Button("Make default", () => workspace.Safe(() =>
                {
                    settings.SelectedAction = action.Id;
                    SaveChanges(refresh: true);
                    return Task.CompletedTask;
                })));
            if (action.Id is not (AiAction.Translate or AiAction.PromptReady))
                buttons.Children.Add(Button("Delete…", () =>
                {
                    if (!Confirm(this, $"Delete {action.Title}?")) return;
                    workspace.Safe(() =>
                    {
                        settings.Actions.Remove(action);
                        if (settings.SelectedAction == action.Id) settings.SelectedAction = AiAction.PromptReady;
                        settings.Profiles = settings.Profiles.Select(profile => profile.ActionId == action.Id ? profile with { ActionId = null } : profile).ToList();
                        workspace.SaveSettings(shortcutsChanged: true);
                        RefreshPage();
                        return Task.CompletedTask;
                    });
                }));
            detail.Children.Add(buttons);
            body.Children.Add(Card(detail));
        }
        body.Children.Add(Gap(12));
        body.Children.Add(Text("Meeting templates", 22, "Text", FontWeights.SemiBold));
        foreach (var template in settings.MeetingTemplates)
        {
            var detail = Stack(Text(template.Title, 16, "Text", FontWeights.SemiBold));
            if (!string.IsNullOrWhiteSpace(template.Subtitle)) detail.Children.Add(Dim(template.Subtitle));
            if (!string.IsNullOrWhiteSpace(template.Instructions)) detail.Children.Add(Text(template.Instructions));
            var buttons = Row(Button("Edit template…", () => EditTemplate(template)));
            if (template.Id == settings.DefaultMeetingTemplate) detail.Children.Add(Dim("Default template"));
            else buttons.Children.Add(Button("Make default", () => workspace.Safe(() =>
            {
                settings.DefaultMeetingTemplate = template.Id;
                SaveChanges(refresh: true);
                return Task.CompletedTask;
            })));
            if (settings.MeetingTemplates.Count > 1)
                buttons.Children.Add(Button("Delete template…", () =>
                {
                    if (!Confirm(this, $"Delete {template.Title}?")) return;
                    workspace.Safe(() =>
                    {
                        settings.MeetingTemplates.Remove(template);
                        if (settings.DefaultMeetingTemplate == template.Id) settings.DefaultMeetingTemplate = settings.MeetingTemplates[0].Id;
                        SaveChanges(refresh: true);
                        return Task.CompletedTask;
                    });
                }));
            detail.Children.Add(Gap(8));
            detail.Children.Add(buttons);
            body.Children.Add(Card(detail));
        }
        body.Children.Add(Button("New meeting template", () => EditTemplate(null), "Iris"));
        return Scroll(body);
    }

    private void EditTemplate(MeetingTemplate? existing)
    {
        var settings = workspace.Settings;
        var name = Input(existing?.Title ?? "");
        var subtitle = Input(existing?.Subtitle ?? "");
        var instructions = Input(existing?.Instructions ?? "", true);
        var routeOverride = Check("Use a specific model", existing?.Override is not null);
        var route = new RouteEditor(workspace, Job.Summary, existing?.Override ?? settings.For(Job.Summary));
        route.View.Visibility = routeOverride.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        routeOverride.Checked += (_, _) => route.View.Visibility = Visibility.Visible;
        routeOverride.Unchecked += (_, _) => route.View.Visibility = Visibility.Collapsed;
        if (Editors.Dialog(this, "Meeting template", Stack(Field("Name", name), Field("Description", subtitle), Field("Template focus", instructions),
            routeOverride, route.View), () => !string.IsNullOrWhiteSpace(name.Text)))
            workspace.Safe(() =>
            {
                var entry = new MeetingTemplate(existing?.Id ?? $"meeting.{Guid.NewGuid():N}", name.Text.Trim(), instructions.Text.Trim(),
                    routeOverride.IsChecked == true ? route.Read() : null, subtitle.Text.Trim());
                if (existing is null) settings.MeetingTemplates.Add(entry);
                else settings.MeetingTemplates[settings.MeetingTemplates.IndexOf(existing)] = entry;
                SaveChanges(refresh: true);
                return Task.CompletedTask;
            });
    }

    private void EditAction(AiAction? action)
    {
        var settings = workspace.Settings;
        var title = Input(action?.Title ?? "");
        var subtitle = Input(action?.Subtitle ?? "");
        var instructions = Input(action?.Instructions ?? "", true);
        var appNames = Input(action?.OnlyInApps ?? "");
        var chord = Input(action?.SelectionShortcut ?? "");
        var modelOverride = Check("Use a specific service or model", action?.Override is not null);
        var route = new RouteEditor(workspace, Job.Action, action?.Override ?? settings.Action);
        route.View.Visibility = modelOverride.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        modelOverride.Checked += (_, _) => route.View.Visibility = Visibility.Visible;
        modelOverride.Unchecked += (_, _) => route.View.Visibility = Visibility.Collapsed;
        var fields = Stack(Field("Name", title), Field("Description", subtitle), Field("Instructions", instructions), Field("Only in these apps · optional process names", appNames),
            Field("Run on selected text · optional global shortcut", chord), modelOverride, route.View);
        if (Editors.Dialog(this, action is null ? "New AI action" : "Edit AI action", fields, () =>
        {
            if (string.IsNullOrWhiteSpace(title.Text) || string.IsNullOrWhiteSpace(instructions.Text))
                throw new InvalidOperationException("Enter a name and instructions.");
            var saved = new AiAction(action?.Id ?? Guid.NewGuid().ToString("N"), title.Text.Trim(), instructions.Text.Trim(),
                modelOverride.IsChecked == true ? route.Read() : null, chord.Text.Trim(), appNames.Text.Trim(), subtitle.Text.Trim());
            var live = workspace.Settings.Actions;
            if (action is null) live.Add(saved);
            else live[live.FindIndex(item => item.Id == action.Id)] = saved;
            workspace.SaveSettings(shortcutsChanged: true);
            return true;
        })) RefreshPage();
    }

    private UIElement DictionaryPage()
    {
        var settings = workspace.Settings;
        var body = Body("Dictionary");
        var vocabulary = Input(string.Join(Environment.NewLine, settings.Vocabulary), true);
        body.Children.Add(Card(Stack(Field("Recognition vocabulary · one entry per line", vocabulary),
            Dim("Names, identifiers and exact spellings are sent to services that accept recognition hints."), Gap(7),
            Button("Save vocabulary", () => workspace.Safe(() =>
            {
                settings.Vocabulary = vocabulary.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
                vocabulary.Text = string.Join(Environment.NewLine, settings.Vocabulary);
                SaveChanges();
                return Task.CompletedTask;
            }), "Iris"))));
        body.Children.Add(Text("Exact replacements and snippets", 19, "Text", FontWeights.SemiBold));
        body.Children.Add(Gap(8));
        for (var index = 0; index < settings.Replacements.Count; index++)
        {
            var position = index;
            var rule = settings.Replacements[index];
            body.Children.Add(Card(Stack(Text(rule.Spoken, 16, "Text", FontWeights.SemiBold), Text(rule.Output),
                Row(Button("Edit", () => EditReplacement(position)), Button("Remove", () => workspace.Safe(() =>
                {
                    settings.Replacements.RemoveAt(position);
                    SaveChanges(refresh: true);
                    return Task.CompletedTask;
                }))))));
        }
        body.Children.Add(Button("New replacement", () => EditReplacement(null), "Iris"));
        return Scroll(body);
    }

    private void EditReplacement(int? index)
    {
        var settings = workspace.Settings;
        var rule = index.HasValue ? settings.Replacements[index.Value] : new Replacement("", "");
        var spoken = Input(rule.Spoken);
        var output = Input(rule.Output, true);
        if (!Editors.Dialog(this, "Exact replacement", Stack(Field("Spoken form", spoken), Field("Replacement text", output)),
            () => !string.IsNullOrWhiteSpace(spoken.Text))) return;
        workspace.Safe(() =>
        {
            var value = new Replacement(spoken.Text.Trim(), output.Text);
            if (index.HasValue) settings.Replacements[index.Value] = value; else settings.Replacements.Add(value);
            SaveChanges(refresh: true);
            return Task.CompletedTask;
        });
    }

    private UIElement LibrarySection<T>(string title, string placeholder, IEnumerable<T> records,
        Func<T, Guid> id, Func<T, string> label, Func<T, string> text, string query, Action<string> setQuery,
        Guid? selectedId, Action<Guid?> select, Func<T, UIElement> detail, string empty) where T : class
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(278) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new DockPanel { Margin = new Thickness(20, 18, 14, 14) };
        var search = Input(query);
        var header = Stack(Text(title, 26, "Text", FontWeights.SemiBold), Gap(8), Field(placeholder, search));
        DockPanel.SetDock(header, Dock.Top);
        left.Children.Add(header);
        var list = new ListBox
        {
            Background = Theme.Brush("Sheet"), Foreground = Theme.Brush("Text"), BorderThickness = new Thickness(0),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var template = new DataTemplate(typeof(ListEntry<T>));
        var item = new FrameworkElementFactory(typeof(TextBlock));
        item.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(ListEntry<T>.Label)));
        item.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        item.SetValue(TextBlock.MarginProperty, new Thickness(5, 7, 4, 7));
        template.VisualTree = item;
        list.ItemTemplate = template;
        left.Children.Add(list);
        grid.Children.Add(left);
        var right = new Border { BorderThickness = new Thickness(1, 0, 0, 0), BorderBrush = Theme.Brush("Line") };
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        void Update()
        {
            if (list.SelectedItem is ListEntry<T> found)
            {
                selectedId = id(found.Record);
                select(selectedId);
                right.Child = detail(found.Record);
            }
            else right.Child = Scroll(Body(title, records.Any() ? "No matching items." : empty));
        }
        void Filter()
        {
            var filter = search.Text.Trim();
            var items = records.Where(record => text(record).Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Select(record => new ListEntry<T>(record, label(record))).ToArray();
            list.ItemsSource = items;
            list.SelectedItem = items.FirstOrDefault(entry => id(entry.Record) == selectedId) ?? items.FirstOrDefault();
            if (list.SelectedItem is null) Update();
        }
        list.SelectionChanged += (_, _) => Update();
        search.TextChanged += (_, _) => { setQuery(search.Text); Filter(); };
        Filter();
        return grid;
    }

    private sealed record ListEntry<T>(T Record, string Label);

    private void ExportText(string name, string text)
    {
        name = string.Concat(name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        var dialog = new SaveFileDialog { FileName = name, Filter = "Markdown (*.md)|*.md", DefaultExt = ".md", AddExtension = true };
        if (dialog.ShowDialog(this) == true) workspace.Safe(async () =>
        {
            await File.WriteAllTextAsync(dialog.FileName, text);
            workspace.SetStatus("Markdown exported");
        });
    }
}
