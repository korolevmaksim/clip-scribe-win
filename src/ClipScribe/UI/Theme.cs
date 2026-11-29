using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ClipScribe.UI;

internal static class Theme
{
    public static Brush Brush(string name) => (Brush)Application.Current.Resources[name];
    public static void Apply(string mode)
    {
        var resources = Application.Current.Resources;
        if (resources.MergedDictionaries.Count == 0)
            resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/ClipScribe;component/UI/ControlStyles.xaml", UriKind.Relative) });
        var dark = mode == "Dark" || mode == "System" && WindowsDark();
        Set("Backdrop", dark ? "#19191D" : "#EDECF0");
        Set("Sheet", dark ? "#202025" : "#FAF9FC");
        Set("Raised", dark ? "#2B2A31" : "#FFFFFF");
        Set("Text", dark ? "#F5F1F7" : "#211C29");
        Set("Muted", dark ? "#BCB3C4" : "#5F5669");
        Set("Line", dark ? "#48434F" : "#D9D4E0");
        Set("Hover", dark ? "#38353F" : "#F2EEF6");
        Set("Iris", dark ? "#C3A8FF" : "#6845B0");
        Set("IrisFill", dark ? "#403358" : "#EDE1FF");
        Set("Coral", dark ? "#FF9985" : "#A83826");
        Set("CoralFill", dark ? "#53362F" : "#FFE5DE");
    }

    private static bool WindowsDark()
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is int value && value == 0;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        { return false; }
    }

    private static void Set(string name, string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        Application.Current.Resources[name] = brush;
    }
}

internal static class Controls
{
    public static TextBlock Text(string text, double size = 14, string color = "Text", FontWeight? weight = null) => new()
    {
        Text = text, FontSize = size, Foreground = Theme.Brush(color), TextWrapping = TextWrapping.Wrap,
        FontWeight = weight ?? FontWeights.Normal, LineHeight = size * 1.35
    };

    public static Button Button(string text, Action pressed, string? emphasis = null)
    {
        var button = new Button
        {
            Content = text, Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(0, 0, 7, 7),
            MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center
        };
        button.SetResourceReference(Control.BackgroundProperty, emphasis == "Coral" ? "CoralFill" : emphasis == "Iris" ? "IrisFill" : "Raised");
        button.SetResourceReference(Control.ForegroundProperty, emphasis ?? "Text");
        button.Click += (_, _) => pressed();
        return button;
    }

    public static TextBox Input(string text = "", bool multiline = false)
    {
        return new TextBox
        {
            Text = text, Padding = new Thickness(8, 6, 8, 6), TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            AcceptsReturn = multiline, MinHeight = multiline ? 96 : 31, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
            Background = Theme.Brush("Raised"), Foreground = Theme.Brush("Text"), CaretBrush = Theme.Brush("Text"), BorderBrush = Theme.Brush("Line")
        };
    }

    public static TextBox Result(string text)
    {
        var field = Input(text, true);
        field.IsReadOnly = true;
        field.BorderThickness = new Thickness(0);
        field.Background = Theme.Brush("Sheet");
        field.FontFamily = new FontFamily("Georgia");
        field.FontSize = 16;
        return field;
    }

    public static CheckBox Check(string label, bool value) => new()
    {
        Content = label, IsChecked = value
    };

    public static ComboBox Choice<T>(IEnumerable<T> items, T? selected, string? display = null)
    {
        var combo = new ComboBox { ItemsSource = items.ToArray(), SelectedItem = selected };
        if (display is not null) combo.DisplayMemberPath = display;
        return combo;
    }

    public static StackPanel Stack(params UIElement[] elements)
    {
        var stack = new StackPanel();
        foreach (var element in elements) stack.Children.Add(element);
        return stack;
    }

    public static WrapPanel Row(params UIElement[] elements)
    {
        var row = new WrapPanel();
        foreach (var element in elements) row.Children.Add(element);
        return row;
    }

    public static StackPanel Field(string label, FrameworkElement input)
    {
        System.Windows.Automation.AutomationProperties.SetName(input, label);
        var title = new Label
        {
            Content = label, Target = input, Padding = new Thickness(0, 0, 0, 4),
            Foreground = Theme.Brush("Muted"), FontSize = 13
        };
        var stack = Stack(title, input);
        stack.Margin = new Thickness(0, 0, 0, 12);
        return stack;
    }

    public static Border Card(UIElement child) => new()
    {
        Child = child, Padding = new Thickness(17), Margin = new Thickness(0, 0, 0, 12),
        CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), BorderBrush = Theme.Brush("Line"),
        Background = Theme.Brush("Raised")
    };

    public static ScrollViewer Scroll(UIElement body) => new()
    {
        Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
}
