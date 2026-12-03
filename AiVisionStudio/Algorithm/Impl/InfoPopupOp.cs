using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AiVisionStudio.Algorithm.Impl;

public sealed class InfoPopupOp : IOperator
{
    public string Driver => "Info Popup";

    public bool Run(OpContext ctx, ParamBag p)
    {
        var kind = p.Str("Popup Type", "Notice");
        var caption = kind switch
        {
            "Notice" => "提示", "Warning" => "警告", "Exception" => "异常", "Input" => "输入",
            _ => throw new ArgumentException("未知弹窗类型：" + kind)
        };
        var inputType = p.Str("Input Type", "String");
        if (kind == "Input" && inputType is not ("String" or "Int" or "Float"))
            throw new ArgumentException("未知输入类型：" + inputType);
        int? timeout = null;
        if (p.Bool("Timeout Enable"))
        {
            if (!int.TryParse(p.Str("Timeout", "2000"), out int ms) || ms < 0)
                throw new ArgumentException("弹窗超时必须为非负整数毫秒");
            timeout = ms;
        }
        var title = p.Str("Title");
        var content = p.Str("Content");
        var token = ctx.CancellationToken;
        var dispatcher = Application.Current?.Dispatcher ?? throw new InvalidOperationException("提示弹窗需要桌面应用正在运行");
        bool modal = dispatcher.CheckAccess();
        Task<object> Open() => Show(caption, title, content, kind == "Input" ? inputType : null, timeout, token, modal);
        var task = modal ? Open() : dispatcher.InvokeAsync(Open, DispatcherPriority.Normal, token).Task.Unwrap();
        var value = task.GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        if (kind == "Input")
        {
            if (value == null) throw new InvalidOperationException("弹窗关闭或超时，未收到输入");
            ctx.Vars.Set("Value", value);
        }
        return true;
    }

    private static async Task<object> Show(string caption, string title, string message, string inputType,
        int? timeout, CancellationToken token, bool modal)
    {
        token.ThrowIfCancellationRequested();
        var owner = Application.Current.MainWindow;
        var window = new Window
        {
            Title = string.IsNullOrEmpty(title) ? caption : title + " · " + caption,
            Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Owner = owner?.IsVisible == true ? owner : null,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new ScrollViewer { MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap } });
        var input = new TextBox();
        var error = new TextBlock();
        if (inputType != null)
        {
            panel.Children.Add(input);
            panel.Children.Add(error);
            window.ContentRendered += (_, _) => input.Focus();
        }
        var button = new Button { Content = "确定", IsDefault = true, MinWidth = 72,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(button);
        window.Content = panel;
        object value = null;
        button.Click += (_, _) =>
        {
            switch (inputType)
            {
                case "Int" when int.TryParse(input.Text, out var integer): value = integer; break;
                case "Float" when double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) && double.IsFinite(number):
                    value = number; break;
                case "String": value = input.Text; break;
                case null: break;
                default: error.Text = inputType == "Int" ? "请输入整数" : "请输入有效数值"; return;
            }
            window.Close();
        };
        var closed = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult(value);
        void CloseIfVisible() { if (window.IsVisible) window.Close(); }
        using var registration = token.Register(() => window.Dispatcher.InvokeAsync(CloseIfVisible));
        var timer = new DispatcherTimer();
        if (timeout.HasValue)
        {
            timer.Interval = TimeSpan.FromMilliseconds(timeout.Value);
            timer.Tick += (_, _) => { timer.Stop(); CloseIfVisible(); };
            window.Loaded += (_, _) => timer.Start();
        }
        try
        {
            if (modal) window.ShowDialog(); else window.Show();
            return await closed.Task;
        }
        finally { timer.Stop(); }
    }
}
