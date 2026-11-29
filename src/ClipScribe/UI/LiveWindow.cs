using System.Windows;
using System.Windows.Controls;
using ClipScribe.Windows;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal sealed class LiveWindow : Window
{
    private readonly Workspace workspace;
    private readonly TextBox transcript;
    private readonly TextBlock status;
    private readonly Button start;
    private readonly Button pause;
    private readonly CheckBox follow;

    public LiveWindow(Workspace workspace)
    {
        this.workspace = workspace;
        Title = "ClipScribe · Live draft";
        Width = 610;
        Height = 425;
        MinWidth = 390;
        MinHeight = 245;
        ShowActivated = false;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStyle = WindowStyle.ToolWindow;
        Background = Theme.Brush("Sheet");
        var dock = new DockPanel { Margin = new Thickness(15) };
        start = Button("Start live text", () => workspace.Safe(() => { workspace.StartLive(); return Task.CompletedTask; }), "Iris");
        pause = Button("Pause live text", () => workspace.Safe(() => workspace.StopLiveAsync()));
        follow = Check("Follow latest", true);
        status = Text("", 13, "Muted");
        var header = Stack(Text("Live draft", 21, "Text", FontWeights.SemiBold), status, Row(start, pause,
            Button("Copy", () => workspace.Safe(() => TextDelivery.CopyAsync(transcript!.Text))), follow));
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        transcript = Result("");
        dock.Children.Add(transcript);
        Content = dock;
        Closing += (_, args) =>
        {
            if (Application.Current is App { IsExiting: false }) { args.Cancel = true; Hide(); }
        };
    }

    public void Refresh()
    {
        var ongoing = workspace.LiveRunning;
        start.IsEnabled = !ongoing && workspace.ActiveMeeting is not null;
        pause.IsEnabled = ongoing;
        status.Text = workspace.LiveMessage;
        var draft = workspace.LiveTranscript;
        if (transcript.Text != draft)
        {
            transcript.Text = draft;
            if (follow.IsChecked == true) transcript.ScrollToEnd();
        }
    }
}
