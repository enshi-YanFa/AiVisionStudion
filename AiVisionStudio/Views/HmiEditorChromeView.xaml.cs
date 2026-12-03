using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AiVisionStudio.Views;

/// <summary>HMI 设计器固定布局；将用户操作转交宿主，文档状态仍由 HmiEditorSession 管理。</summary>
public sealed partial class HmiEditorChromeView : DockPanel
{
    internal event Action<string> CommandInvoked;
    internal event MouseButtonEventHandler HeaderPointerDown;

    public HmiEditorChromeView() => InitializeComponent();

    /// <summary>使用明确的命令标识分发按钮和菜单，不在视图层执行文档修改。</summary>
    private void OnCommand(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string command })
            CommandInvoked?.Invoke(command);
    }

    /// <summary>交由宿主窗口处理标题栏拖动和双击最大化。</summary>
    private void OnHeaderPointerDown(object sender, MouseButtonEventArgs e)
        => HeaderPointerDown?.Invoke(sender, e);
}
