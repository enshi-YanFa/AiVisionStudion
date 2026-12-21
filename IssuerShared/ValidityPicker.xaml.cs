using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace EnshiVision.Licensing;

public partial class ValidityPicker : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public ValidityPicker()
    {
        InitializeComponent();
        Hour.ItemsSource = Enumerable.Range(0, 24).Select(n => n.ToString("D2"));
        Minute.ItemsSource = Enumerable.Range(0, 60).Select(n => n.ToString("D2"));
        Day.DisplayDateStart = DateTime.Today;
        Day.SelectedDate = DateTime.Today.AddDays(1);
        Day.DateValidationError += (_, _) => Day.SelectedDate = null;
        Hour.SelectedIndex = 0;
        Minute.SelectedIndex = 0;
        Day.SelectedDateChanged += (_, _) => Refresh();
        Hour.SelectionChanged += (_, _) => Refresh();
        Minute.SelectionChanged += (_, _) => Refresh();
        Term.SelectionChanged += (_, _) => Refresh();
        Term.SelectedIndex = 0;
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();
    }

    private string Selection => (string)(Term.SelectedItem as ComboBoxItem)?.Tag;

    internal bool ConfirmRecovery(Window owner, string request, DateTimeOffset? until)
    {
        if (until == null) throw new FormatException("恢复请求必须选择限时授权，请核对客户剩余期限。");
        return MessageBox.Show(owner,
            $"将为机器 {request[..32]} 签发新的限时授权，并解除本次时间锁定。\n" +
            $"预计{LicenseFormat.Describe(until)}。\n请确认客户已校准时间、期限正确。是否继续？",
            "确认时间恢复", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    internal DateTimeOffset? Deadline(DateTimeOffset now)
    {
        if (Selection == "permanent") return null;
        if (Selection != "custom")
        {
            if (!int.TryParse(Selection, CultureInfo.InvariantCulture, out int days) || days <= 0)
                throw new FormatException("请选择有效期。");
            return now.ToUniversalTime().AddDays(days);
        }
        if (Day.SelectedDate is not { } day || Hour.SelectedIndex < 0 || Minute.SelectedIndex < 0)
            throw new FormatException("请选择截止日期、小时和分钟。");
        var local = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified)
            .AddHours(Hour.SelectedIndex).AddMinutes(Minute.SelectedIndex);
        if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
            throw new FormatException("此时间处于夏令时切换区间，请重新选择。");
        var deadline = new DateTimeOffset(local);
        if (deadline <= now) throw new FormatException("截止时间必须晚于当前时间。");
        return deadline;
    }

    private void Refresh()
    {
        Custom.Visibility = Selection == "custom" ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            var until = Deadline(DateTimeOffset.UtcNow);
            var prefix = Selection is "custom" or "permanent" ? "" : "按保存时刻起算，每天 24 小时。预计";
            Preview.Text = prefix + LicenseFormat.Describe(until);
        }
        catch (FormatException ex) { Preview.Text = ex.Message; }
    }
}
