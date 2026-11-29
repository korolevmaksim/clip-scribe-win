using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClipScribe.Core;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal sealed class CaptureWindow : Window
{
    private readonly Workspace workspace;
    private readonly bool isMeeting;
    private readonly TextBlock title;
    private readonly TextBlock status;
    private readonly TextBlock preview;
    private readonly ProgressBar waveform;
    private readonly WrapPanel buttons;
    private CallSession? suggested;
    private CapturePhase previousPhase = (CapturePhase)(-1);
    private bool previousMeeting;
    private bool previousGrace;
    private bool buttonsLoaded;
    private Dictation? shownRecord;

    public CaptureWindow(Workspace workspace, bool isMeeting)
    {
        this.workspace = workspace;
        this.isMeeting = isMeeting;
        Title = isMeeting ? "ClipScribe meeting" : "ClipScribe dictation";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Left = Math.Max(12, SystemParameters.WorkArea.Right - Width - 24);
        Top = Math.Max(12, SystemParameters.WorkArea.Bottom - (isMeeting ? 170 : 295));
        Background = Theme.Brush("Backdrop");
        Foreground = Theme.Brush("Text");

        title = Text(isMeeting ? "Meeting recording" : "Dictation", 18, "Text", FontWeights.SemiBold);
        status = Text("", 13, "Muted");
        preview = Text("", 15);
        preview.FontFamily = new FontFamily("Georgia");
        preview.MaxHeight = 125;
        preview.TextTrimming = TextTrimming.CharacterEllipsis;
        waveform = new ProgressBar { Height = 4, Maximum = 1, Margin = new Thickness(0, 8, 0, 12), Foreground = Theme.Brush("Coral") };
        buttons = Row();
        Content = new Border { Padding = new Thickness(16), Child = Stack(title, status, waveform, preview, buttons) };
        Closing += (_, args) =>
        {
            if (Application.Current is App { IsExiting: false })
            {
                args.Cancel = true;
                if (isMeeting)
                {
                    if (suggested is { } call) workspace.DismissCall(call);
                    suggested = null;
                    Hide();
                }
                else workspace.DismissCapture();
            }
        };
    }

    public void Prompt(CallSession call)
    {
        suggested = call;
        buttonsLoaded = false;
        Refresh();
    }

    public void Refresh()
    {
        var active = workspace.ActiveMeeting is not null;
        var show = isMeeting ? active || suggested is not null : workspace.ShowCapture;
        if (!show) { if (IsVisible) Hide(); return; }
        var phase = workspace.Phase;
        var grace = workspace.CanKeepRecording;
        status.Text = isMeeting
            ? active ? $"{workspace.MeetingMessage}  ·  {Meetings.Time(workspace.MeetingElapsed.TotalSeconds)}" :
                $"Audio session in {suggested?.Name}"
            : phase == CapturePhase.Recording ? $"{workspace.CaptureMessage}  ·  {Meetings.Time(workspace.DictationElapsed.TotalSeconds)}" : workspace.CaptureMessage;
        title.Text = isMeeting ? (active ? "Meeting recording" : "Record this call?") : "Dictation";
        preview.Text = isMeeting ? "" : workspace.Result?.Result ?? workspace.Result?.Text ?? "";
        preview.Visibility = preview.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        waveform.Value = workspace.Level;
        waveform.Visibility = (isMeeting ? active : phase == CapturePhase.Recording) ? Visibility.Visible : Visibility.Collapsed;

        if (!buttonsLoaded || phase != previousPhase || active != previousMeeting || grace != previousGrace || shownRecord != workspace.Result)
        {
            buttonsLoaded = true;
            previousPhase = phase;
            previousMeeting = active;
            previousGrace = grace;
            shownRecord = workspace.Result;
            buttons.Children.Clear();
            if (isMeeting && active)
            {
                buttons.Children.Add(Button("Stop and save", () => workspace.Safe(() => workspace.StopMeetingAsync()), "Coral"));
                buttons.Children.Add(Button("Live transcript", workspace.ShowLive));
                if (grace) buttons.Children.Add(Button("Keep recording", workspace.KeepRecording));
            }
            else if (isMeeting && suggested is { } call)
            {
                buttons.Children.Add(Button("Record meeting", () =>
                {
                    suggested = null;
                    workspace.Safe(() => workspace.StartMeetingAsync(call));
                }, "Coral"));
                buttons.Children.Add(Button("Dismiss", () => { workspace.DismissCall(call); suggested = null; Refresh(); }));
            }
            else if (phase is CapturePhase.Starting or CapturePhase.Recording)
            {
                buttons.Children.Add(Button("Finish", () => workspace.Safe(() => workspace.ToggleDictationAsync()), "Coral"));
                buttons.Children.Add(Button("Cancel", () => workspace.Safe(workspace.CancelDictationAsync)));
            }
            else if (phase == CapturePhase.Processing)
                buttons.Children.Add(Button("Cancel", () => workspace.Safe(workspace.CancelDictationAsync)));
            else
            {
                if (workspace.Result is { } record)
                {
                    buttons.Children.Add(Button("Copy", () => workspace.Safe(() => Windows.TextDelivery.CopyAsync(record.Result ?? record.Text)), "Iris"));
                    buttons.Children.Add(Button("Run AI action…", () =>
                    {
                        var actions = workspace.Settings.Actions.Where(action => action.Matches(record.App)).ToArray();
                        var choice = Choice(actions, actions.FirstOrDefault(action => action.Id == workspace.Settings.SelectedAction) ?? actions.FirstOrDefault());
                        if (Editors.Dialog(this, "AI action", Field("Action", choice), () => choice.SelectedItem is AiAction, "Run") &&
                            choice.SelectedItem is AiAction action)
                            workspace.Safe(async () =>
                            {
                                var updated = await workspace.RunActionAsync(record, action);
                                await Windows.TextDelivery.CopyAsync(updated.Result!);
                                workspace.SetStatus($"{action.Title} completed · result copied");
                            });
                    }));
                }
                if (workspace.HasRetry)
                {
                    buttons.Children.Add(Button("Retry", () => workspace.Safe(() => workspace.RetryAsync(workspace.Settings.For(Job.Dictation)))));
                    buttons.Children.Add(Button("Change model…", () => OpenRetry()));
                }
                buttons.Children.Add(Button("Dismiss", workspace.DismissCapture));
            }
        }
        if (!IsVisible) Show();
    }

    private void OpenRetry()
    {
        var route = RouteEditor.Edit(this, workspace, Job.Dictation, workspace.Settings.For(Job.Dictation), "Retry dictation");
        if (route is not null) workspace.Safe(() => workspace.RetryAsync(route));
    }
}
