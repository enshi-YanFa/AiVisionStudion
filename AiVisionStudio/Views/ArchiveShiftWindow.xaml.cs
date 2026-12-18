using System.Windows;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

public partial class ArchiveShiftWindow : Window
{
    private readonly Dictionary<string, string[]> _drafts = new()
    {
        ["白班"] = ["08:00", "17:00", ""],
        ["两班倒"] = ["08:00", "20:00", ""],
        ["三班倒"] = ["08:00", "16:00", "00:00"]
    };
    private string _mode;
    private ArchiveSchedule _valid;
    public string Schedule => _valid?.ToString();

    public ArchiveShiftWindow(string current)
    {
        InitializeComponent();
        var parts = (current ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string mode = parts.FirstOrDefault() switch { "仅白班" => "白班", var name => name ?? "" };
        if (!_drafts.ContainsKey(mode)) mode = "白班";
        else if (parts.Length >= 3) _drafts[mode] = [parts[1], parts[2], parts.ElementAtOrDefault(3) ?? ""];
        Mode.ItemsSource = _drafts.Keys;
        Mode.SelectionChanged += (_, _) => SelectMode((string)Mode.SelectedItem);
        Mode.SelectedItem = mode;
        foreach (var box in new[] { First, Second, Third })
            box.TextChanged += (_, _) => Refresh();
    }

    private void SelectMode(string mode)
    {
        if (_mode != null) _drafts[_mode] = [First.Text, Second.Text, Third.Text];
        _mode = mode;
        SecondLabel.Text = mode switch
        {
            "三班倒" => "中班开始", "白班" => "白班结束", _ => "夜班开始"
        };
        ThirdLabel.Visibility = Third.Visibility = mode == "三班倒" ? Visibility.Visible : Visibility.Collapsed;
        var times = _drafts[mode];
        First.Text = times[0];
        Second.Text = times[1];
        Third.Text = times[2];
        Refresh();
    }

    private void Refresh()
    {
        try
        {
            var value = $"{_mode} {First.Text.Trim()} {Second.Text.Trim()}";
            if (_mode == "三班倒") value += " " + Third.Text.Trim();
            _valid = ArchiveSchedule.Parse(value);
            ValidationError.Visibility = Visibility.Collapsed;
        }
        catch (ArgumentException ex)
        {
            _valid = null;
            ValidationError.Text = ex.Message;
            ValidationError.Visibility = Visibility.Visible;
        }
        Apply.IsEnabled = _valid != null;
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_valid != null) DialogResult = true;
    }
}
