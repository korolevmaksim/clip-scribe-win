using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipScribe.Core;
using ClipScribe.Windows;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal sealed partial class WorkspaceWindow : Window
{
    private static readonly string[] Sections = ["Home", "Meetings", "Dictations", "Journal", "AI actions", "Dictionary"];
    private static readonly string[] SettingsPages = ["General", "Dictation", "Meetings", "Read aloud", "Models & keys", "Shortcuts", "Privacy & data", "About"];
    private readonly Workspace workspace;
    private Grid shell = null!;
    private ContentControl page = null!;
    private StackPanel navigation = null!;
    private TextBlock status = null!;
    private Button dictate = null!;
    private Button record = null!;
    private string section = "Home";
    private string settingsPage = "General";
    private Guid? dictationId;
    private Guid? meetingId;
    private Guid? runId;
    private Guid? journalId;
    private string dictationSearch = "";
    private string meetingSearch = "";
    private string journalSearch = "";
    private string meetingTab = "Summary";
    private string question = "";
    private string? theme;

    public WorkspaceWindow(Workspace workspace)
    {
        this.workspace = workspace;
        Title = "ClipScribe";
        Width = Math.Min(1150, SystemParameters.WorkArea.Width);
        Height = Math.Min(750, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(820, SystemParameters.WorkArea.Width);
        MinHeight = Math.Min(550, SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        BuildShell();

        workspace.StateChanged += RefreshStatus;
        workspace.LibraryChanged += () =>
        {
            if (section is "Home" or "Dictations" or "Meetings" or "Journal") RefreshPage();
        };
        workspace.PreferencesChanged += () =>
        {
            if (theme != workspace.Settings.Appearance) { Theme.Apply(workspace.Settings.Appearance); BuildShell(); }
            RefreshStatus();
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                args.Handled = true;
                SearchWorkspace();
            }
        };
    }

    private void BuildShell()
    {
        theme = workspace.Settings.Appearance;
        Background = Theme.Brush("Backdrop");
        Foreground = Theme.Brush("Text");
        shell = new Grid { Margin = new Thickness(10), Background = Theme.Brush("Backdrop") };
        shell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(209) });
        shell.ColumnDefinitions.Add(new ColumnDefinition());
        var sidebar = new DockPanel { LastChildFill = true, Margin = new Thickness(11, 10, 14, 7) };

        var badge = Text("ClipScribe", 25, "Text", FontWeights.SemiBold);
        badge.Margin = new Thickness(7, 0, 0, 15);
        DockPanel.SetDock(badge, Dock.Top);
        sidebar.Children.Add(badge);
        var search = Button("Search · Ctrl+K", SearchWorkspace);
        search.HorizontalContentAlignment = HorizontalAlignment.Left;
        search.Margin = new Thickness(4, 0, 4, 17);
        DockPanel.SetDock(search, Dock.Top);
        sidebar.Children.Add(search);

        dictate = Button("Dictate", () => workspace.Safe(() => workspace.ToggleDictationAsync()), "Coral");
        record = Button("Record meeting", () => workspace.Safe(() =>
            workspace.ActiveMeeting is null ? workspace.StartMeetingAsync() : workspace.StopMeetingAsync()), "Coral");
        var settings = Button("Settings", () => Navigate(section == "Settings" ? "Home" : "Settings"));
        foreach (var button in new[] { dictate, record, settings }) button.HorizontalContentAlignment = HorizontalAlignment.Left;
        var dock = Stack(dictate, record, settings);
        DockPanel.SetDock(dock, Dock.Bottom);
        sidebar.Children.Add(dock);
        navigation = Stack();
        sidebar.Children.Add(Scroll(navigation));
        shell.Children.Add(sidebar);

        var right = new DockPanel { LastChildFill = true };
        status = Text("", 12, "Muted");
        status.Margin = new Thickness(13, 7, 4, 2);
        status.MaxHeight = 38;
        DockPanel.SetDock(status, Dock.Bottom);
        right.Children.Add(status);
        page = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        right.Children.Add(new Border
        {
            Background = Theme.Brush("Sheet"), BorderBrush = Theme.Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = page
        });
        Grid.SetColumn(right, 1);
        shell.Children.Add(right);
        Content = shell;
        RefreshPage();
        RefreshStatus();
    }

    public void Navigate(string destination)
    {
        section = destination;
        RefreshPage();
    }

    internal void OpenSettings(string name)
    {
        settingsPage = name;
        Navigate("Settings");
    }

    private void RefreshPage()
    {
        navigation.Children.Clear();
        if (section == "Settings") Nav("Back to ClipScribe", false, () => Navigate("Home"));
        foreach (var name in section == "Settings" ? SettingsPages : Sections)
        {
            var current = section == "Settings" ? name == settingsPage : name == section;
            Nav(name, current, () => { if (section == "Settings") settingsPage = name; else section = name; RefreshPage(); });
        }
        page.Content = section switch
        {
            "Meetings" => MeetingPage(),
            "Dictations" => DictationsPage(),
            "Journal" => JournalPage(),
            "AI actions" => ActionsPage(),
            "Dictionary" => DictionaryPage(),
            "Settings" => SettingsPage(),
            _ => HomePage()
        };
    }

    private void Nav(string title, bool selected, Action click)
    {
        var button = Button(title, click, selected ? "Iris" : null);
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        if (!selected) { button.Background = Brushes.Transparent; button.BorderBrush = Brushes.Transparent; }
        navigation.Children.Add(button);
    }

    private void RefreshStatus()
    {
        var names = new[] { workspace.Status, workspace.MeetingBusy ? workspace.MeetingMessage : "" }.Where(value => value.Length > 0);
        status.Text = string.Join("  ·  ", names);
        dictate.Content = workspace.Phase == CapturePhase.Recording ? "Finish dictation" : "Dictate";
        dictate.IsEnabled = workspace.Phase != CapturePhase.Processing;
        record.Content = workspace.ActiveMeeting is not null ? "Stop and save meeting" : "Record meeting";
    }

    private UIElement HomePage()
    {
        var home = Body("Home", "Voice workspace");
        var shortcut = workspace.Settings.Shortcuts.GetValueOrDefault(Intent.Automatic, "");
        var choices = Row(
            Button("Dictate", () => workspace.Safe(() => workspace.ToggleDictationAsync()), "Coral"),
            Button("Record meeting", () => workspace.Safe(() => workspace.StartMeetingAsync()), "Coral"));
        var intro = Stack(Text("Turn speech into text", 32, "Text", FontWeights.SemiBold),
            Text(shortcut.Length == 0 ? "Pick a global shortcut in Settings to dictate from another app." :
                $"Press {shortcut} from any app to start or finish a dictation.", 14, "Muted"), Gap(13), choices);
        home.Children.Add(Card(intro));
        if (!workspace.Keys.Has(workspace.Settings.Dictation.Service))
        {
            home.Children.Add(Card(Stack(Text("Connect a service to start dictating", 17, "Text", FontWeights.SemiBold),
                Text("Your key is stored under your Windows account. Meeting recording works offline.", 14, "Muted"),
                Gap(11), Button("Open Models & keys", () => OpenSettings("Models & keys"), "Iris"))));
        }
        var calendar = workspace.Settings.CalendarFile;
        if (calendar.Length != 0)
        {
            try
            {
                var today = LocalCalendar.Today(calendar, DateTimeOffset.Now).Where(item => item.Start >= DateTimeOffset.Now).Take(5).ToArray();
                if (today.Length > 0)
                    home.Children.Add(Card(Stack([Text("Later today", 17, "Text", FontWeights.SemiBold),
                        .. today.Select(item => Text($"{item.Start.ToLocalTime():t}  ·  {item.Title}"))])));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            { home.Children.Add(Dim("The selected calendar file could not be read.")); }
        }
        var recent = workspace.Library.Dictations().Take(5).ToArray();
        if (recent.Length > 0)
        {
            home.Children.Add(Text("Recent dictations", 19, "Text", FontWeights.SemiBold));
            home.Children.Add(Gap(7));
            foreach (var item in recent)
                home.Children.Add(Button(item.ListLabel, () => { dictationId = item.Id; Navigate("Dictations"); }));
        }
        var meetings = workspace.MeetingItems.Take(3).ToArray();
        if (meetings.Length > 0)
        {
            home.Children.Add(Gap(12));
            home.Children.Add(Text("Recent meetings", 19, "Text", FontWeights.SemiBold));
            home.Children.Add(Gap(7));
            foreach (var item in meetings)
                home.Children.Add(Button(item.DisplayTitle, () => { meetingId = item.Id; runId = null; Navigate("Meetings"); }));
        }
        return Scroll(home);
    }

    private void SearchWorkspace()
    {
        var search = Input();
        var list = new ListBox { MinHeight = 145, MaxHeight = 330, DisplayMemberPath = "Title" };
        SearchEntry[] entries = Sections.Select(name => new SearchEntry(name, () => Navigate(name)))
            .Concat(SettingsPages.Select(name => new SearchEntry("Settings · " + name, () => OpenSettings(name))))
            .Concat(workspace.Library.Dictations().Select(record => new SearchEntry("Dictation · " + record.Preview,
                () => { dictationId = record.Id; Navigate("Dictations"); }, record.Text + " " + record.Result)))
            .Concat(workspace.MeetingItems.Select(meeting => new SearchEntry("Meeting · " + meeting.DisplayTitle,
                () => { meetingId = meeting.Id; runId = null; Navigate("Meetings"); },
                meeting.Summary + " " + meeting.Notes + " " + string.Join(" ", meeting.Runs.Select(run => run.Text)))))
            .Concat(workspace.Library.Journal().Select(entry => new SearchEntry("Journal · " + entry.ListLabel,
                () => { journalId = entry.Id; Navigate("Journal"); }, entry.Text))).ToArray();
        void Filter()
        {
            var query = search.Text.Trim();
            list.ItemsSource = entries.Where(entry => entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(80).ToArray();
            list.SelectedIndex = 0;
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        if (Editors.Dialog(this, "Search ClipScribe", Stack(Field("Search", search), list), () => list.SelectedItem is SearchEntry, "Open") &&
            list.SelectedItem is SearchEntry selected) selected.Open();
    }

    private sealed record SearchEntry(string Title, Action Open, string SearchText = "");

    private static StackPanel Body(string title, string? description = null, Button? action = null)
    {
        var heading = Text(title, 29, "Text", FontWeights.SemiBold);
        var body = Stack();
        body.Margin = new Thickness(26, 21, 26, 17);
        if (action is null) body.Children.Add(heading);
        else
        {
            var header = new DockPanel();
            action.Margin = new Thickness(12, 0, 0, 0);
            action.VerticalAlignment = VerticalAlignment.Center;
            heading.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(action, Dock.Right);
            header.Children.Add(action);
            header.Children.Add(heading);
            body.Children.Add(header);
        }
        if (description is not null) body.Children.Add(Text(description, 14, "Muted"));
        body.Children.Add(Gap(16));
        return body;
    }

    private static Border Gap(double height) => new() { Height = height };
    private static TextBlock Dim(string text) => Text(text, 13, "Muted");
    private Button CopyButton(string label, Func<string> value) => Button(label, () => workspace.Safe(async () =>
    {
        await TextDelivery.CopyAsync(value());
        workspace.SetStatus("Copied to clipboard");
    }), "Iris");

    private Button AsyncButton(string label, Func<Task> work, string? emphasis = null)
    {
        Button? button = null;
        button = Button(label, () => workspace.Safe(async () =>
        {
            button!.IsEnabled = false;
            try { await work(); }
            finally { button.IsEnabled = true; }
        }), emphasis);
        return button;
    }

    private static bool Confirm(Window owner, string question) => MessageBox.Show(owner, question, "ClipScribe",
        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
}
