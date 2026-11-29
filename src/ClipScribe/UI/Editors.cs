using System.Windows;
using System.Windows.Controls;
using ClipScribe.Core;
using static ClipScribe.UI.Controls;

namespace ClipScribe.UI;

internal static class Editors
{
    public static bool Dialog(Window owner, string title, UIElement content, Func<bool>? save = null, string verb = "Save")
    {
        var dialog = new Window
        {
            Title = title, Width = 560, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height * .88,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Theme.Brush("Sheet"), Foreground = Theme.Brush("Text"),
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI")
        };
        if (owner.IsVisible) dialog.Owner = owner;
        var message = Text("", 13, "Coral");
        var accept = Button(verb, () =>
        {
            try { if (save is null || save()) dialog.DialogResult = true; }
            catch (Exception error) { message.Text = error.Message; }
        }, "Iris");
        var cancel = Button("Cancel", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var heading = Text(title, 23, "Text", FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 18);
        var form = Stack(heading, content, message, Row(accept, cancel));
        form.Margin = new Thickness(23);
        dialog.Content = Scroll(form);
        return dialog.ShowDialog() == true;
    }

    public static string? TextDialog(Window owner, string title, string label, string value = "", string? notice = null)
    {
        var text = Input(value);
        var field = Field(label, text);
        if (notice is not null) field.Children.Add(Text(notice, 13, "Coral"));
        return Dialog(owner, title, field, () => !string.IsNullOrWhiteSpace(text.Text)) ? text.Text.Trim() : null;
    }
}

internal sealed class ModelPicker
{
    private static readonly CustomModelOption Custom = new();
    private readonly ComboBox choice = Choice(Array.Empty<string>(), null);
    private readonly TextBox custom = Input();

    public StackPanel View { get; }
    public string Value => ReferenceEquals(choice.SelectedItem, Custom) ? custom.Text.Trim() : choice.SelectedItem as string ?? "";

    public ModelPicker(string label)
    {
        var customField = Field("Custom model ID", custom);
        customField.Visibility = Visibility.Collapsed;
        choice.SelectionChanged += (_, _) => customField.Visibility = ReferenceEquals(choice.SelectedItem, Custom)
            ? Visibility.Visible : Visibility.Collapsed;
        View = Stack(Field(label, choice), customField);
    }

    public void SetModels(IEnumerable<string> models, string selected)
    {
        var options = models.Where(id => id.Length != 0).Distinct().ToArray();
        custom.Text = selected;
        choice.ItemsSource = options.Cast<object>().Append(Custom).ToArray();
        choice.SelectedItem = options.Contains(selected) ? selected : Custom;
    }

    private sealed class CustomModelOption
    {
        public override string ToString() => "Use custom model ID…";
    }
}

internal sealed class RouteEditor
{
    public StackPanel View { get; }
    private readonly ComboBox service;
    private readonly ModelPicker model;
    private readonly ComboBox? effort;
    private readonly Job job;

    public RouteEditor(Workspace workspace, Job job, ModelRoute route)
    {
        this.job = job;
        var selected = Services.For(job).Contains(route.Service) ? route.Service : Services.For(job)[0];
        var services = Services.For(job).Select(value => new ServiceChoice(value)).ToArray();
        service = Choice(services, services.First(option => option.Value == selected));
        model = new ModelPicker("Model");
        if (job is Job.Action or Job.Summary) effort = Choice(Enum.GetValues<Effort>(), route.Thinking);
        View = Stack(Field("Service", service), model.View);
        if (effort is not null) View.Children.Add(Field("Thinking effort", effort));
        service.SelectionChanged += (_, _) =>
        {
            if (service.SelectedItem is not ServiceChoice choice) return;
            var remembered = workspace.Settings.Remembered(job, choice.Value);
            FillModels(workspace, choice.Value, remembered.Model);
            if (effort is not null) effort.SelectedItem = remembered.Thinking;
        };
        FillModels(workspace, selected, (route with { Service = selected }).Resolve(job).Model);
    }

    private void FillModels(Workspace workspace, Service choice, string configured)
    {
        workspace.Settings.Catalogs.TryGetValue(choice.ToString(), out var catalog);
        var defaults = new List<string> { choice.DefaultModel(job) };
        if (choice == Service.XAI && job is Job.Dictation or Job.Meeting)
            defaults.Add("grok-voice-transcribe-2.0");
        if (choice == Service.OpenAI && job == Job.Meeting) defaults.Add("gpt-4o-transcribe-diarize");
        model.SetModels(defaults.Concat((catalog ?? []).Where(IsCandidate)), configured);
    }

    private bool IsCandidate(string id)
    {
        id = id.ToLowerInvariant();
        var stt = id.Contains("transcrib") || id.Contains("whisper") || id.Contains("voxtral") || id.Contains("stt") || id.Contains("parakeet");
        var tts = id.Contains("tts") || id.Contains("voice");
        var gemini = id.Contains("gemini") && !id.Contains("live") && !id.Contains("image") && !tts;
        return job switch
        {
            Job.Dictation or Job.Meeting => stt || gemini,
            Job.Speech => tts && !stt,
            _ => !stt && !tts && !id.Contains("embedding") && !id.Contains("realtime") && !id.Contains("rerank")
        };
    }

    public ModelRoute Read()
    {
        var chosen = ((ServiceChoice)service.SelectedItem).Value;
        return new ModelRoute(chosen, model.Value, effort?.SelectedItem is Effort value ? value : Effort.Automatic).Resolve(job);
    }

    public static ModelRoute? Edit(Window owner, Workspace workspace, Job job, ModelRoute route, string title)
    {
        var editor = new RouteEditor(workspace, job, route);
        return Editors.Dialog(owner, title, editor.View) ? editor.Read() : null;
    }

    private sealed record ServiceChoice(Service Value) { public override string ToString() => Value.Name(); }
}
