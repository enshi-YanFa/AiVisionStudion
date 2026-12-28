using System.IO;
using System.Windows;
using System.Windows.Controls;
using AiVisionStudio.Services;

namespace AiVisionStudio.Views;

/// <summary>编辑独立的系统参数草稿；只有通过验证并确认保存后才更新运行配置。</summary>
public sealed partial class StudioSettingsWindow : Window
{
    private readonly StudioSettings _draft;

    public StudioSettingsWindow()
    {
        InitializeComponent();
        WindowScreenBehavior.Attach(this);
        _draft = StudioSettings.Current.Copy();
        DataContext = _draft;
    }

    /// <summary>选择启动工程，仅更新当前窗口的草稿路径。</summary>
    private void OnBrowseProject(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "视觉工程 (*.aivs)|*.aivs" };
        if (dialog.ShowDialog(this) == true)
            ProjectPathBox.Text = dialog.FileName;
    }

    /// <summary>提交文本绑定并拒绝转换失败的字段，避免旧数值被误保存。</summary>
    private void CommitFields()
    {
        foreach (var field in new[] { ProjectPathBox, ProgramNameBox, StartupDelayBox, DecimalPlacesBox, SharedCapacityBox, ArchiveWarningBox, ArchiveReserveBox })
        {
            field.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            if (Validation.GetHasError(field))
                throw new ArgumentException("请修正标红的参数");
        }
    }

    /// <summary>校验并持久化整份草稿，失败时保留窗口和用户输入。</summary>
    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            CommitFields();
            _draft.Save();
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            ErrorText.Text = ex.Message;
        }
    }
}
