using System.Drawing;
using System.Windows;
using System.Windows.Threading;
using ClipScribe.Core;
using ClipScribe.UI;
using ClipScribe.Windows;
using Forms = System.Windows.Forms;

namespace ClipScribe;

internal sealed class App : Application
{
    private Workspace? workspace;
    private WorkspaceWindow? window;
    private CaptureWindow? dictation;
    private CaptureWindow? meeting;
    private Forms.NotifyIcon? tray;
    private LiveWindow? live;
    private DispatcherTimer? focus;
    private bool exiting;
    private Icon? icon;
    internal bool IsExiting => exiting;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--self-test", var report]) return SelfTest.Run(report);
        if (args is ["--self-test-dpapi", var credentialReport]) return SelfTest.Run(credentialReport, dpapiOnly: true);
        using var mutex = new Mutex(true, @"Local\ClipScribe.Windows", out var first);
        using var reopen = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipScribe.Windows.Open");
        if (!first) { reopen.Set(); return 0; }

        using var updateClose = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipScribe.Windows.CloseForUpdate");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += (_, _) => app.Start(args.Contains("--tray", StringComparer.OrdinalIgnoreCase));
        var waiting = ThreadPool.RegisterWaitForSingleObject(reopen, (_, _) =>
            app.Dispatcher.BeginInvoke(() => { if (!app.exiting) app.Open(); }), null, Timeout.Infinite, false);
        var closingForUpdate = ThreadPool.RegisterWaitForSingleObject(updateClose, (_, _) =>
            app.Dispatcher.BeginInvoke(app.ExitAsync), null, Timeout.Infinite, true);
        try { return app.Run(); }
        finally
        {
            closingForUpdate.Unregister(null);
            waiting.Unregister(null);
        }
    }

    private void Start(bool trayOnly)
    {
        try
        {
            workspace = new Workspace(new LocalFiles());
            Theme.Apply(workspace.Settings.Appearance);
            window = new WorkspaceWindow(workspace);
            MainWindow = window;
            dictation = new CaptureWindow(workspace, false);
            meeting = new CaptureWindow(workspace, true);
            window.Closing += (_, args) => { if (!exiting) { args.Cancel = true; window.Hide(); } };
            workspace.StateChanged += Update;
            workspace.PreferencesChanged += Update;
            workspace.CallSuggested += ShowCallSuggestion;
            workspace.OpenLiveWindow += () => { live ??= new LiveWindow(workspace); live.Refresh(); live.Show(); };

            using var source = typeof(App).Assembly.GetManifestResourceStream("ClipScribe.Assets.ClipScribe.ico")!;
            using var loadedIcon = new Icon(source);
            icon = (Icon)loadedIcon.Clone();
            var menu = new Forms.ContextMenuStrip();
            var open = menu.Items.Add("Open ClipScribe", null, (_, _) => Open());
            open.Font = new Font(open.Font, System.Drawing.FontStyle.Bold);
            menu.Items.Add("Start / stop dictation", null, (_, _) => workspace.Safe(() => workspace.ToggleDictationAsync()));
            menu.Items.Add("Start / stop meeting", null, (_, _) => workspace.Safe(() =>
                workspace.ActiveMeeting is null ? workspace.StartMeetingAsync() : workspace.StopMeetingAsync()));
            menu.Items.Add("Live transcript", null, (_, _) => workspace.ShowLive());
            menu.Items.Add("Toggle AI action", null, (_, _) => workspace.Safe(() => { workspace.ToggleAction(); return Task.CompletedTask; }));
            menu.Items.Add("Read selection aloud", null, (_, _) => workspace.Safe(() => workspace.SpeakSelectionAsync()));
            menu.Items.Add("Stop speech", null, (_, _) => workspace.StopPlayback());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Dictations", null, (_, _) => Open("Dictations"));
            menu.Items.Add("Meetings", null, (_, _) => Open("Meetings"));
            menu.Items.Add("Settings", null, (_, _) => Open("Settings"));
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => ExitAsync());
            tray = new Forms.NotifyIcon { Icon = icon, Text = "ClipScribe", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (_, _) => Open();
            tray.BalloonTipClicked += (_, _) => Open("Meetings");

            focus = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            focus.Tick += (_, _) =>
            {
                var target = DesktopInput.Foreground();
                if (target.Window != 0 && target.ProcessId != Environment.ProcessId && target.App is { Length: > 0 } &&
                    !target.App.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    workspace.LastTarget = target;
            };
            focus.Start();
            if (!trayOnly) Open();
            Update();
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "ClipScribe", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private void ShowCallSuggestion(CallSession call)
    {
        meeting?.Prompt(call);
        if (tray is not null)
            tray.ShowBalloonTip(7000, "Audio session detected", $"Record the call in {call.Name} from the ClipScribe panel.", Forms.ToolTipIcon.Info);
    }

    private void Update()
    {
        if (workspace is null || exiting) return;
        dictation?.Refresh();
        meeting?.Refresh();
        if (live is { IsVisible: true }) live.Refresh();
        if (tray is not null)
            tray.Text = workspace.ActiveMeeting is not null ? "ClipScribe · recording meeting" :
                workspace.Phase == CapturePhase.Recording ? "ClipScribe · dictating" : "ClipScribe";
    }

    private void Open(string? section = null)
    {
        if (window is null) return;
        if (section is not null) window.Navigate(section);
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private async void ExitAsync()
    {
        if (exiting) return;
        exiting = true;
        focus?.Stop();
        tray?.Dispose();
        icon?.Dispose();
        try { if (workspace is not null) await workspace.DisposeAsync(); }
        finally { Shutdown(); }
    }
}
